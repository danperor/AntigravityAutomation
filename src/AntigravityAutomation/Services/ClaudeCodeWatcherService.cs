using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AntigravityAutomation.Models;
using Windows.Win32;
using Windows.Win32.Foundation;

namespace AntigravityAutomation.Services;

/// <summary>
/// Claude Code 终端阻断自动检测与智能审批服务实现。
/// 结合 UI Automation 实时嗅探终端缓冲区文本特征，在遇到 Claude Code 选项阻断（如 "Do you want to proceed? > 1. Yes"）时，
/// 提取待执行命令上下文留存审计，并通过后台静默通道（Zero Focus Stealing）自动选择 1 (Yes) 并发送回车。
/// 同时支持思考停滞假死自动唤醒（Stall Auto-Rescue）与 QuickEdit 模式主动防御。
/// </summary>
public sealed partial class ClaudeCodeWatcherService : IClaudeCodeWatcherService, IDisposable
{
    private readonly ITerminalInjectionService _injectionService;
    private readonly ITerminalFinderService _terminalFinder;
    private readonly ILoggingService _loggingService;
    private readonly IApprovalAuditService _auditService;

    private CancellationTokenSource? _cts;
    private Task? _watchTask;
    private readonly object _lock = new();
    private long _currentTaskId = 0;
    private TerminalProcessInfo? _targetTerminal;
    private DateTime _lastApprovalTime = DateTime.MinValue;
    private static readonly TimeSpan CooldownPeriod = TimeSpan.FromSeconds(2.0);
    private static readonly TimeSpan FingerprintExpiry = TimeSpan.FromSeconds(12.0);
    private static readonly string[] LineSeparators = ["\r\n", "\r", "\n"];
    private string? _lastApprovedFingerprint;
    private DateTime _lastApprovedFingerprintTime = DateTime.MinValue;

    // 上一轮轮询中已看到但尚未由本工具完成注入的打断提示指纹
    private string? _pendingPromptFingerprint;

    private const uint ENABLE_QUICK_EDIT_MODE = 0x0040;
    private const uint ENABLE_EXTENDED_FLAGS = 0x0080;
    private const int STD_INPUT_HANDLE = -10;
    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint OPEN_EXISTING = 3;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FreeConsole();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetConsoleMode(IntPtr hConsoleHandle, out uint lpMode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetConsoleMode(IntPtr hConsoleHandle, uint dwMode);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [GeneratedRegex(@"(?:(?<verb>[A-Za-z]+)[\.\s]*?)?\(?\s*(?<time>(?:(?:\d+\s*h\s*)?(?:\d+\s*m\s*)?\d+\s*s))\b(?:.*?(?:tokens?|thinking)|(?=\s*[\)\r\n]))", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex ClaudeThinkingTimerRegex();

    [GeneratedRegex(@"(?:Do you want to\s+(?:make this edit|make this editor|edit|create|delete|overwrite|write|apply|run|execute|process|proceed)|Allow\s+(?:this tool|command|access|Claude)|want to proceed|\bDo you want to\b.*?\?)", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex ClaudePromptQuestionRegex();

    public bool IsWatching { get; private set; }
    public bool RestorePreviousFocus { get; set; } = true;
    public bool EnableStallAutoWakeup { get; set; } = true;
    public int StallTimeoutSeconds { get; set; } = 15;

    public event EventHandler<string>? InterruptionDetected;
    public event EventHandler<string>? StallWakeupTriggered;
    public event EventHandler<int>? OptionApproved;
    public event EventHandler<string>? StatusChanged;
    public event EventHandler<bool>? WatchingStateChanged;
    public event EventHandler<ApprovalRecord>? ApprovalRecorded;

    public ClaudeCodeWatcherService(
        ITerminalInjectionService injectionService,
        ITerminalFinderService terminalFinder,
        ILoggingService loggingService,
        IApprovalAuditService auditService)
    {
        ArgumentNullException.ThrowIfNull(injectionService);
        ArgumentNullException.ThrowIfNull(terminalFinder);
        ArgumentNullException.ThrowIfNull(loggingService);
        ArgumentNullException.ThrowIfNull(auditService);

        _injectionService = injectionService;
        _terminalFinder = terminalFinder;
        _loggingService = loggingService;
        _auditService = auditService;
    }

    public void StartWatching(TerminalProcessInfo terminal)
    {
        ArgumentNullException.ThrowIfNull(terminal);

        long taskId;
        CancellationToken token;

        lock (_lock)
        {
            // 如果已经在监控同一个终端进程且监控任务活跃，直接保持监控
            if (IsWatching && _targetTerminal != null &&
                _targetTerminal.ProcessId == terminal.ProcessId &&
                _targetTerminal.MainWindowHandle == terminal.MainWindowHandle &&
                _cts != null && !_cts.IsCancellationRequested)
            {
                StatusChanged?.Invoke(this, "正在监控 Claude Code 终端阻断 (策略: 自动选 1. Yes)");
                return;
            }

            // 终止前一个监控任务
            if (_cts != null)
            {
                try { _cts.Cancel(); _cts.Dispose(); } catch { }
                _cts = null;
            }

            taskId = Interlocked.Increment(ref _currentTaskId);
            _targetTerminal = terminal;
            _cts = new CancellationTokenSource();
            token = _cts.Token;
            IsWatching = true;
            _lastApprovedFingerprint = null;
            _lastApprovedFingerprintTime = DateTime.MinValue;
            _pendingPromptFingerprint = null;
            _watchTask = Task.Run(() => WatchLoopAsync(terminal, taskId, token), token);
        }

        // 主动探测并关闭 Windows 控制台进程的 QuickEdit 快速编辑模式，防止意外鼠标选区导致挂起
        try
        {
            var candidatePids = _terminalFinder.FindConsoleProcessIds(terminal.ProcessId, TargetCliType.Claude);
            foreach (var cpid in candidatePids)
            {
                TryDisableConsoleQuickEdit(cpid, _loggingService);
            }
        }
        catch
        {
        }

        _loggingService.LogInfo(
            $"已开启 Claude Code 终端阻断自动守护监控！目标: {terminal.DisplayText}，检测到阻断自动执行: 选项 1 (Yes)，停滞超时唤醒: {(EnableStallAutoWakeup ? $"{StallTimeoutSeconds}s" : "关闭")}，审批后恢复焦点: {(RestorePreviousFocus ? "是" : "否")}",
            "Claude智能审批");

        WatchingStateChanged?.Invoke(this, true);
        StatusChanged?.Invoke(this, "正在监控 Claude Code 终端阻断 (策略: 自动选 1. Yes)");
    }

    public void StopWatching()
    {
        lock (_lock)
        {
            if (!IsWatching && _cts == null)
            {
                return;
            }

            Interlocked.Increment(ref _currentTaskId);

            try
            {
                _cts?.Cancel();
                _cts?.Dispose();
            }
            catch
            {
                // 忽略已释放异常
            }
            _cts = null;
            IsWatching = false;
            _lastApprovedFingerprint = null;
            _lastApprovedFingerprintTime = DateTime.MinValue;
            _pendingPromptFingerprint = null;
        }

        _loggingService.LogInfo("已停止 Claude Code 终端阻断监控守护", "Claude智能审批");
        WatchingStateChanged?.Invoke(this, false);
        StatusChanged?.Invoke(this, "监控已停止");
    }

    public async Task<bool> QuickApproveAsync(TerminalProcessInfo? terminal = null, bool? restorePreviousFocus = null)
    {
        const string step = "Claude一键审批";
        var restore = restorePreviousFocus ?? RestorePreviousFocus;

        var target = terminal ?? _targetTerminal;
        if (target == null)
        {
            var terminals = _terminalFinder.FindTerminalProcesses(TargetCliType.Claude);
            target = terminals.FirstOrDefault(t => t.DetectedCliType == TargetCliType.Claude)
                     ?? (terminals.Count > 0 ? terminals[0] : null);
        }

        if (target == null || target.MainWindowHandle == IntPtr.Zero)
        {
            _loggingService.LogWarning("未找到有效的 Claude Code 终端窗口，无法执行一键审批", step);
            return false;
        }

        _loggingService.LogInfo($"触发快捷执行 [选项 1: Yes] -> 目标终端: {target.DisplayText} (自动回切原窗口: {restore})", step);

        var fallbackPids = GetSafeConsoleFallbackPids(target.ProcessId);
        var beforeText = await TerminalTextExtractor.ExtractTextAsync(
            target.MainWindowHandle,
            target.ProcessId,
            _loggingService,
            timeoutMs: 3000,
            fallbackConsolePids: fallbackPids);
        var wasInterruptedBefore = !string.IsNullOrWhiteSpace(beforeText) && IsClaudeInterruptedPrompt(beforeText);
        var reqContent = !string.IsNullOrWhiteSpace(beforeText)
            ? ExtractClaudeRequestContent(beforeText)
            : "手动一键执行 选项 1 (Yes)";

        // 阶段 1：首选后台无打扰静默注入数字 1 并回车（手动点击时显式跳过空闲避让等待）
        var silentSuccess = await _injectionService.InjectOptionSilentlyAsync(
            target.MainWindowHandle,
            target.ProcessId,
            1,
            clearPrefix: false,
            skipIdleWait: true,
            targetCli: TargetCliType.Claude,
            consoleBufferVerifier: IsClaudeInterruptedPrompt);

        bool success = false;
        if (silentSuccess)
        {
            await Task.Delay(400);
            var verifyText = await TerminalTextExtractor.ExtractTextAsync(
                target.MainWindowHandle,
                target.ProcessId,
                _loggingService,
                timeoutMs: 3000,
                fallbackConsolePids: fallbackPids);
            bool silentVerified = wasInterruptedBefore
                ? IsPromptResolved(verifyText, reqContent)
                : (!string.IsNullOrWhiteSpace(verifyText) && !string.Equals(verifyText, beforeText, StringComparison.Ordinal));
            if (silentVerified)
            {
                success = true;
                _loggingService.LogInfo($"✅ [一键执行·后台静默模式] 成功向终端 (PID: {target.ProcessId}) 注入选项 1 (Yes)，前台焦点毫发未动！", step);
            }
        }

        // 阶段 2：若静默注入未被识别，回退至前台安全注入（手动点击跳过空闲避让并启用客户区激活）
        if (!success)
        {
            success = await _injectionService.InjectOptionAsync(
                target.MainWindowHandle,
                target.ProcessId,
                1,
                restorePreviousFocus: restore,
                clearPrefix: true,
                skipIdleWait: true);
        }

        if (success)
        {
            _lastApprovalTime = DateTime.Now;
            _lastApprovedFingerprint = reqContent;
            _lastApprovedFingerprintTime = DateTime.Now;

            var record = new ApprovalRecord(
                Timestamp: DateTimeOffset.Now,
                TargetName: $"Claude Code ({target.DisplayText})",
                MatchedText: "[一键执行] 选项 1: Yes",
                RequestContent: reqContent,
                Clicked: true,
                EnterSent: true,
                IsBlocked: false);

            _auditService.Append(record);
            ApprovalRecorded?.Invoke(this, record);
        }
        return success;
    }

    public async Task<bool> SendEnterWakeupSilentlyAsync(TerminalProcessInfo? terminal = null)
    {
        const string step = "Claude停滞回车唤醒";
        var target = terminal ?? _targetTerminal;
        if (target == null)
        {
            var terminals = _terminalFinder.FindTerminalProcesses(TargetCliType.Claude);
            target = terminals.FirstOrDefault(t => t.DetectedCliType == TargetCliType.Claude)
                     ?? (terminals.Count > 0 ? terminals[0] : null);
        }

        if (target == null || target.MainWindowHandle == IntPtr.Zero)
        {
            _loggingService.LogWarning("未找到有效的 Claude Code 终端窗口，无法发送唤醒回车", step);
            return false;
        }

        _loggingService.LogInfo($"触发【后台静默回车唤醒 (Zero Focus Stealing)】-> 目标终端: {target.DisplayText}", step);

        // 阶段 1：首选后台无打扰静默投递 Enter（零夺焦模式，支持 Windows Terminal -Embedding）
        var silentSuccess = await _injectionService.InjectEnterSilentlyAsync(
            target.MainWindowHandle,
            target.ProcessId,
            targetCli: TargetCliType.Claude);
        if (silentSuccess)
        {
            _loggingService.LogInfo($"✅ [后台静默回车成功] 已向 Claude 终端 (PID: {target.ProcessId}) 注入回车确认，前台焦点毫发未动！", step);
            return true;
        }

        if (_injectionService.IsWorkstationLocked(out var lockReason))
        {
            _loggingService.LogWarning($"[Claude停滞唤醒] 系统处于锁屏状态 ({lockReason})，跳过前台回退唤醒。", step);
            return false;
        }

        // 阶段 2：若静默通道未能命中，回退至安全前台唤醒
        _loggingService.LogWarning($"[Claude停滞唤醒] ⚠️ 后台静默回车未确认，回退至前台安全模式投递回车...", step);
        var foregroundSuccess = await _injectionService.InjectCommandAsync(
            target.MainWindowHandle,
            target.ProcessId,
            string.Empty,
            pressEnter: true,
            restorePreviousFocus: RestorePreviousFocus);

        return foregroundSuccess;
    }

    private IReadOnlyList<int> GetSafeConsoleFallbackPids(int targetProcessId)
    {
        try
        {
            var (directPids, crossTreePids) = _terminalFinder.ResolveConsoleTargets(targetProcessId, TargetCliType.Claude);
            var list = new List<int>();
            foreach (var pid in directPids)
            {
                if (pid > 0 && pid != targetProcessId && !list.Contains(pid))
                {
                    list.Add(pid);
                }
            }

            // 仅当跨树匹配到唯一 1 个 Claude CLI 进程时纳入文本兜底读取，防止多实例错读其他终端
            if (crossTreePids.Count == 1 && !list.Contains(crossTreePids[0]))
            {
                list.Add(crossTreePids[0]);
            }

            return list;
        }
        catch
        {
            return Array.Empty<int>();
        }
    }

    private static bool IsPromptResolved(string? probeText, string originalReqContent)
    {
        if (string.IsNullOrWhiteSpace(probeText))
        {
            return false;
        }

        if (!IsClaudeInterruptedPrompt(probeText))
        {
            return true;
        }

        // 若旧阻断已被解除且终端极快进入了下一条不同的阻断命令，也判定本轮原提示已解决
        var nextReq = ExtractClaudeRequestContent(probeText);
        return !string.Equals(nextReq, originalReqContent, StringComparison.Ordinal);
    }

    private async Task WatchLoopAsync(TerminalProcessInfo target, long taskId, CancellationToken token)
    {
        const string step = "Claude智能审批";
        int loopCount = 0;
        string? lastTimerSnapshot = null;
        DateTime lastTimerChangeTime = DateTime.MinValue;
        DateTime lastStallWakeupTime = DateTime.MinValue;
        int consecutiveWakeupCount = 0;
        var stallCooldown = TimeSpan.FromSeconds(10.0);

        string? lastFailedPromptFingerprint = null;
        int consecutiveForegroundFailures = 0;
        DateTime lastLockWarnTime = DateTime.MinValue;

        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(1000, token);

                if (token.IsCancellationRequested)
                {
                    break;
                }

                loopCount++;

                // 冷却期检查
                if (DateTime.Now - _lastApprovalTime < CooldownPeriod)
                {
                    continue;
                }

                var fallbackPids = GetSafeConsoleFallbackPids(target.ProcessId);
                var text = await TerminalTextExtractor.ExtractTextAsync(
                    target.MainWindowHandle,
                    target.ProcessId,
                    _loggingService,
                    timeoutMs: TerminalTextExtractor.DefaultExtractTimeoutMs,
                    cancellationToken: token,
                    fallbackConsolePids: fallbackPids);

                if (string.IsNullOrEmpty(text))
                {
                    if (loopCount % 5 == 0)
                    {
                        _loggingService.LogInfo($"[Claude守护心跳] 终端 (PID:{target.ProcessId}, HWND:{target.MainWindowHandle}) 暂未获取到控制台文本 (已尝试 UIA 超时保护引擎与 Win32 原生控制台缓冲区)", step);
                    }
                    continue;
                }

                var isInterrupted = IsClaudeInterruptedPrompt(text);

                if (isInterrupted)
                {
                    lastTimerSnapshot = null;
                    consecutiveWakeupCount = 0;

                    var reqContent = ExtractClaudeRequestContent(text);

                    // 防重复审批机制（带有效期上限，彻底杜绝同一提示未消掉时的永久静默死锁）
                    if (!string.IsNullOrWhiteSpace(_lastApprovedFingerprint) &&
                        string.Equals(_lastApprovedFingerprint, reqContent, StringComparison.Ordinal))
                    {
                        var fpElapsed = DateTime.Now - _lastApprovedFingerprintTime;
                        if (fpElapsed < FingerprintExpiry)
                        {
                            if (loopCount % 5 == 0)
                            {
                                _loggingService.LogInfo(
                                    $"[Claude守护心跳] 阻断指纹与上次已审批内容一致，等待终端刷新中 ({fpElapsed.TotalSeconds:F1}s/{FingerprintExpiry.TotalSeconds:F0}s)...",
                                    step);
                            }
                            continue;
                        }

                        _loggingService.LogWarning(
                            $"[Claude智能审批] ⚠️ 同一阻断提示在已审批 {fpElapsed.TotalSeconds:F0}s 后仍在屏幕（超过 {FingerprintExpiry.TotalSeconds:F0}s 有效期），自动清除指纹并启用点击客户区重试！",
                            step);
                        _lastApprovedFingerprint = null;
                        _lastApprovedFingerprintTime = DateTime.MinValue;
                        lastFailedPromptFingerprint = reqContent;
                        consecutiveForegroundFailures = Math.Max(1, consecutiveForegroundFailures);
                    }

                    _pendingPromptFingerprint = reqContent;

                    _loggingService.LogInfo(
                        $"⚠️ 检测到 Claude Code 终端执行阻断提示 (Do you want to proceed?)，启动【后台无打扰静默注入】选择 1. Yes 并发送回车...",
                        step);

                    InterruptionDetected?.Invoke(this, target.DisplayText);

                    bool approved = false;
                    string approvalMode = "Zero Focus Stealing (后台无打扰静默)";

                    // 阶段 1：后台静默注入数字 1 并回车（支持 ConDrv + Windows Terminal -Embedding 跨树穿透，锁屏亦生效）
                    var silentSuccess = await _injectionService.InjectOptionSilentlyAsync(
                        target.MainWindowHandle,
                        target.ProcessId,
                        1,
                        clearPrefix: false,
                        skipIdleWait: false,
                        targetCli: TargetCliType.Claude,
                        consoleBufferVerifier: IsClaudeInterruptedPrompt);

                    if (silentSuccess)
                    {
                        await Task.Delay(500, token);

                        // 闭环探测验证
                        var probeText = await TerminalTextExtractor.ExtractTextAsync(
                            target.MainWindowHandle,
                            target.ProcessId,
                            _loggingService,
                            timeoutMs: TerminalTextExtractor.DefaultExtractTimeoutMs,
                            cancellationToken: token,
                            fallbackConsolePids: fallbackPids);

                        if (IsPromptResolved(probeText, reqContent))
                        {
                            approved = true;
                            _loggingService.LogInfo($"✅ [Zero Focus Stealing 成功] Claude Code 阻断已在后台静默解除并继续运行，前台焦点毫发未动！", step);
                        }
                        else
                        {
                            _loggingService.LogWarning($"[Claude智能审批] ⚠️ 首次后台静默注入已投递但提示仍在，正在发送退格清理并重试后台注入...", step);
                            await _injectionService.InjectOptionSilentlyAsync(
                                target.MainWindowHandle,
                                target.ProcessId,
                                1,
                                clearPrefix: true,
                                skipIdleWait: true,
                                targetCli: TargetCliType.Claude,
                                consoleBufferVerifier: IsClaudeInterruptedPrompt);
                            await Task.Delay(600, token);

                            var retryProbe = await TerminalTextExtractor.ExtractTextAsync(
                                target.MainWindowHandle,
                                target.ProcessId,
                                _loggingService,
                                timeoutMs: TerminalTextExtractor.DefaultExtractTimeoutMs,
                                cancellationToken: token,
                                fallbackConsolePids: fallbackPids);

                            if (IsPromptResolved(retryProbe, reqContent))
                            {
                                approved = true;
                                _loggingService.LogInfo($"✅ [Zero Focus Stealing 成功] 经前缀退格清理后，后台静默审批成功！", step);
                            }
                        }
                    }

                    // 阶段 2：前台深度避峰安全注入兜底（单次避峰 + 500ms 闭环校验 + 失败自动切换客户区点击重试 + 锁屏友好退让）
                    if (!approved)
                    {
                        if (_injectionService.IsWorkstationLocked(out var lockReason))
                        {
                            if (DateTime.Now - lastLockWarnTime >= TimeSpan.FromSeconds(15))
                            {
                                lastLockWarnTime = DateTime.Now;
                                _loggingService.LogWarning(
                                    $"[Claude智能审批] 🔒 系统处于锁屏状态 ({lockReason})，后台静默通道暂未解除阻断且前台注入受系统锁屏限制；保持指纹未锁定，继续后台轮询并等待解锁自动续接...",
                                    step);
                                StatusChanged?.Invoke(this, $"锁屏等待中：已尝试后台静默通道，解锁后将自动续接 ({DateTime.Now:HH:mm:ss})");
                            }

                            await Task.Delay(5000, token);
                            continue;
                        }

                        bool useClearPrefixAndClick = consecutiveForegroundFailures > 0 &&
                            string.Equals(lastFailedPromptFingerprint, reqContent, StringComparison.Ordinal);

                        _loggingService.LogWarning(
                            useClearPrefixAndClick
                                ? $"[Claude智能审批] ⚠️ 后台静默注入未被终端接收，回退至【前台深度避峰重试模式】(点击终端客户区 + 前缀退格清理，第 {consecutiveForegroundFailures + 1} 次)..."
                                : $"[Claude智能审批] ⚠️ 后台静默注入未被终端接收，即将回退至【前台深度避峰安全模式】(单次等待键鼠空闲 >=2.5秒且无IME时安全切入)...",
                            step);

                        // 注意：不再在调用前额外重复调用 WaitForHumanCentricIdleAsync，由 InjectOptionAsync 内部统一执行一次避峰等待
                        var foregroundDispatched = await _injectionService.InjectOptionAsync(
                            target.MainWindowHandle,
                            target.ProcessId,
                            1,
                            restorePreviousFocus: RestorePreviousFocus,
                            clearPrefix: useClearPrefixAndClick,
                            skipIdleWait: false,
                            cancellationToken: token);

                        if (foregroundDispatched)
                        {
                            // 阶段 2 闭环验证：等待 500ms 后重读屏幕，确认原阻断提示确实已消失或已切换到新命令
                            await Task.Delay(500, token);
                            var fgProbe = await TerminalTextExtractor.ExtractTextAsync(
                                target.MainWindowHandle,
                                target.ProcessId,
                                _loggingService,
                                timeoutMs: TerminalTextExtractor.DefaultExtractTimeoutMs,
                                cancellationToken: token,
                                fallbackConsolePids: fallbackPids);

                            if (string.IsNullOrWhiteSpace(fgProbe))
                            {
                                await Task.Delay(300, token);
                                fgProbe = await TerminalTextExtractor.ExtractTextAsync(
                                    target.MainWindowHandle,
                                    target.ProcessId,
                                    _loggingService,
                                    timeoutMs: TerminalTextExtractor.DefaultExtractTimeoutMs,
                                    cancellationToken: token,
                                    fallbackConsolePids: fallbackPids);
                            }

                            if (IsPromptResolved(fgProbe, reqContent))
                            {
                                approved = true;
                                approvalMode = useClearPrefixAndClick
                                    ? "Human-Centric Guard (前台深度避峰·客户区激活重试)"
                                    : "Human-Centric Guard (前台深度避峰)";
                                _loggingService.LogInfo(
                                    $"✅ [前台深度避峰闭环成功] 已确认 Claude Code 阻断已解除并继续运行{(useClearPrefixAndClick ? "（经点击客户区 + 退格清理重试）" : "")}！",
                                    step);
                            }
                            else
                            {
                                consecutiveForegroundFailures = string.Equals(lastFailedPromptFingerprint, reqContent, StringComparison.Ordinal)
                                    ? consecutiveForegroundFailures + 1
                                    : 1;
                                lastFailedPromptFingerprint = reqContent;
                                _loggingService.LogWarning(
                                    $"[Claude智能审批] ⚠️ 前台按键已发送，但 500ms 闭环重读显示原阻断提示仍在屏幕（连续未生效第 {consecutiveForegroundFailures} 次），不置 approved/不锁定指纹，下一轮将启用点击客户区 + 退格清理重试！",
                                    step);
                            }
                        }
                    }

                    if (approved)
                    {
                        _lastApprovalTime = DateTime.Now;
                        _lastApprovedFingerprint = reqContent;
                        _lastApprovedFingerprintTime = DateTime.Now;
                        _pendingPromptFingerprint = null;
                        lastFailedPromptFingerprint = null;
                        consecutiveForegroundFailures = 0;
                        OptionApproved?.Invoke(this, 1);
                        StatusChanged?.Invoke(this, $"已自动执行 选项 1: Yes [{approvalMode}] ({DateTime.Now:HH:mm:ss})");

                        var record = new ApprovalRecord(
                            Timestamp: DateTimeOffset.Now,
                            TargetName: $"Claude Code ({target.DisplayText})",
                            MatchedText: $"选项 1: Yes [{approvalMode}]",
                            RequestContent: reqContent,
                            Clicked: true,
                            EnterSent: true,
                            IsBlocked: false);

                        _auditService.Append(record);
                        ApprovalRecorded?.Invoke(this, record);
                    }
                    else
                    {
                        int retryDelayMs = consecutiveForegroundFailures >= 3
                            ? Math.Min(5000, consecutiveForegroundFailures * 1200)
                            : 800;
                        _loggingService.LogWarning(
                            $"[Claude智能审批] ⚠️ 本轮审批尚未确认生效，将在 {retryDelayMs}ms 后的下一轮守护轮询中重新尝试...",
                            step);
                        await Task.Delay(retryDelayMs, token);
                        continue;
                    }

                    await Task.Delay(1500, token);
                }
                else
                {
                    // 人工处理判定
                    if (_pendingPromptFingerprint != null)
                    {
                        var manualContent = _pendingPromptFingerprint;
                        _pendingPromptFingerprint = null;

                        _loggingService.LogInfo(
                            "👤 [人工处理] 此前检测到的 Claude Code 阻断提示已消失且非本工具注入，判定为用户手动处理或已通过，已记入审计。",
                            step);

                        var manualRecord = new ApprovalRecord(
                            Timestamp: DateTimeOffset.Now,
                            TargetName: $"Claude Code ({target.DisplayText})",
                            MatchedText: "（阻断提示已消失）",
                            RequestContent: manualContent,
                            Clicked: false,
                            EnterSent: false,
                            IsBlocked: false,
                            Source: "manual");
                        _auditService.Append(manualRecord);
                        ApprovalRecorded?.Invoke(this, manualRecord);

                        StatusChanged?.Invoke(this, "检测到人工手动处理阻断");
                    }

                    if (_lastApprovedFingerprint != null)
                    {
                        _lastApprovedFingerprint = null;
                        _lastApprovedFingerprintTime = DateTime.MinValue;
                    }

                    if (lastFailedPromptFingerprint != null || consecutiveForegroundFailures > 0)
                    {
                        lastFailedPromptFingerprint = null;
                        consecutiveForegroundFailures = 0;
                    }

                    // 思考停滞/假死自动唤醒检测 (Stall Auto-Rescue)
                    if (EnableStallAutoWakeup && TryExtractClaudeThinkingTimer(text, out var timerSnapshot, out var thinkingDetails))
                    {
                        if (string.Equals(timerSnapshot, lastTimerSnapshot, StringComparison.OrdinalIgnoreCase))
                        {
                            var stagnantDuration = DateTime.Now - lastTimerChangeTime;
                            var timeout = TimeSpan.FromSeconds(Math.Max(5, StallTimeoutSeconds));

                            if (stagnantDuration >= timeout &&
                                DateTime.Now - lastStallWakeupTime >= stallCooldown &&
                                consecutiveWakeupCount < 3)
                            {
                                _loggingService.LogWarning(
                                    $"⚠️ 检测到 Claude Code 思考状态停滞达 {stagnantDuration.TotalSeconds:F0} 秒（时间戳: {timerSnapshot}，详情: \"{thinkingDetails}\"），可能出现终端渲染丢失或输入阻塞，启动【Zero Focus Stealing 后台回车唤醒脱困】...",
                                    step);

                                var sent = await SendEnterWakeupSilentlyAsync(target);
                                lastStallWakeupTime = DateTime.Now;
                                lastTimerChangeTime = DateTime.Now;
                                consecutiveWakeupCount++;

                                if (sent)
                                {
                                    var stallMsg = $"思考停滞超 {stagnantDuration.TotalSeconds:F0}s ({timerSnapshot})，已自动发送后台回车唤醒";
                                    StallWakeupTriggered?.Invoke(this, stallMsg);
                                    StatusChanged?.Invoke(this, $"已发送后台回车唤醒停滞 ({DateTime.Now:HH:mm:ss})");

                                    var record = new ApprovalRecord(
                                        Timestamp: DateTimeOffset.Now,
                                        TargetName: $"Claude Code ({target.DisplayText})",
                                        MatchedText: $"思考停滞超时唤醒 ({timerSnapshot})",
                                        RequestContent: thinkingDetails,
                                        Clicked: false,
                                        EnterSent: true,
                                        IsBlocked: false,
                                        Source: "stall_auto_rescue");
                                    _auditService.Append(record);
                                    ApprovalRecorded?.Invoke(this, record);
                                }
                            }
                            else if (consecutiveWakeupCount == 3 && DateTime.Now - lastStallWakeupTime >= stallCooldown)
                            {
                                _loggingService.LogWarning($"[Claude守护] 思考停滞连续 3 次唤醒仍未推进，暂停自动连击以保护终端输入", step);
                                consecutiveWakeupCount++;
                            }
                        }
                        else
                        {
                            lastTimerSnapshot = timerSnapshot;
                            lastTimerChangeTime = DateTime.Now;
                            consecutiveWakeupCount = 0;
                        }
                    }
                    else
                    {
                        lastTimerSnapshot = null;
                        consecutiveWakeupCount = 0;
                    }

                    if (loopCount % 5 == 0)
                    {
                        var clean = text.TrimEnd();
                        var tail = clean.Length > 100 ? clean.Substring(clean.Length - 100) : clean;
                        tail = tail.Replace("\r", " ").Replace("\n", " ");
                        var thinkingInfo = !string.IsNullOrEmpty(lastTimerSnapshot) ? $" [思考计时: {lastTimerSnapshot}]" : "";
                        _loggingService.LogInfo($"[Claude守护心跳] 正在监控终端 (PID:{target.ProcessId}, 缓冲区字数:{text.Length}){thinkingInfo}，末尾内容: [{tail}]", step);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            // 正常取消
        }
        catch (Exception ex)
        {
            _loggingService.LogError($"Claude Code 终端监控循环异常: {ex.Message}", step, ex);
        }
        finally
        {
            lock (_lock)
            {
                if (_currentTaskId == taskId)
                {
                    IsWatching = false;
                    _cts = null;
                    WatchingStateChanged?.Invoke(this, false);
                    StatusChanged?.Invoke(this, "监控已结束");
                }
            }
        }
    }

    /// <summary>
    /// 判断提取出的终端文本是否命中了当前活跃未处理的 Claude Code 命令执行/脚本/文件编辑阻断。
    /// 支持特征：
    /// 1. 提问行：如 "Do you want to make this edit to ...?"、"Do you want to proceed?"、"Allow this tool..." 等
    /// 2. 选项行：
    ///    - 选项 1: "1. Yes" (或 "> 1. Yes")
    ///    - 选项 2: "2. Yes, and always allow access to ... for this session" (3 选项模式) 或 "2. No"
    ///    - 选项 3: "3. No" (3 选项模式)
    /// </summary>
    public static bool IsClaudeInterruptedPrompt(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var lines = text.Split(LineSeparators, StringSplitOptions.RemoveEmptyEntries)
                        .Select(l => l.Trim())
                        .Where(l => !string.IsNullOrWhiteSpace(l))
                        .ToList();

        if (lines.Count < 2)
        {
            return false;
        }

        // 聚焦终端缓冲区尾部最新 25 行
        var tailLines = lines.TakeLast(25).ToList();

        int proceedIdx = -1;
        int yesIdx = -1;
        int alwaysAllowIdx = -1;
        int noIdx = -1;

        for (int i = 0; i < tailLines.Count; i++)
        {
            var line = tailLines[i];

            if (proceedIdx == -1 && (
                ClaudePromptQuestionRegex().IsMatch(line) ||
                line.Contains("Do you want to", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("want to proceed", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("Allow this tool", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("Allow command", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("Allow access", StringComparison.OrdinalIgnoreCase)))
            {
                proceedIdx = i;
            }

            if (proceedIdx != -1 && yesIdx == -1 && (
                line.Contains("1. Yes", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("1) Yes", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("> 1.", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("1. Yes", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("Yes, allow", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("yes,allow", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("Yes, run", StringComparison.OrdinalIgnoreCase) ||
                (line.Contains("Yes", StringComparison.OrdinalIgnoreCase) && (line.Contains("1") || line.StartsWith(">")))))
            {
                yesIdx = i;
            }

            if (proceedIdx != -1 && alwaysAllowIdx == -1 && (
                line.Contains("always allow", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("always allow access", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("for this session", StringComparison.OrdinalIgnoreCase) ||
                (line.Contains("2.") && line.Contains("allow", StringComparison.OrdinalIgnoreCase))))
            {
                alwaysAllowIdx = i;
            }

            if (proceedIdx != -1 && noIdx == -1 && (
                line.Contains("2. No", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("3. No", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("2) No", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("3) No", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("2. No", StringComparison.OrdinalIgnoreCase) ||
                line.StartsWith("3. No", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("No, don't", StringComparison.OrdinalIgnoreCase) ||
                (line.Contains("No", StringComparison.OrdinalIgnoreCase) && (line.Contains("2") || line.Contains("3") || line.Trim() == "No"))))
            {
                noIdx = i;
            }
        }

        // 必须同时具备提问以及选项 1. Yes
        if (proceedIdx == -1 || yesIdx == -1)
        {
            return false;
        }

        // 选项 1 必须在提问之后
        if (yesIdx <= proceedIdx)
        {
            return false;
        }

        var lastOptionIdx = Math.Max(yesIdx, Math.Max(alwaysAllowIdx, noIdx));

        // 选项距离终端末尾不能太远（未回复时通常只有底栏 Esc to cancel · Tab to amend，一般不超过 12 行）
        int linesAfterPrompt = tailLines.Count - 1 - lastOptionIdx;
        if (linesAfterPrompt > 12)
        {
            return false;
        }

        // 检查选项之后的行：严禁包含已经回到主输入提示符或已完成的标志
        for (int i = lastOptionIdx + 1; i < tailLines.Count; i++)
        {
            var line = tailLines[i];
            if (line.StartsWith("> ") &&
                !line.Contains("1. Yes", StringComparison.OrdinalIgnoreCase) &&
                !line.Contains("2. No", StringComparison.OrdinalIgnoreCase) &&
                !line.Contains("3. No", StringComparison.OrdinalIgnoreCase))
            {
                // 普通用户聊天输入行
                return false;
            }
        }

        // 必须包含确认项（1. Yes）以及至少一个对立/附加选项（2/3. No 或 2. Always allow）或操作引导栏特征
        bool hasFooterOrConfirm = false;
        for (int i = proceedIdx; i < tailLines.Count; i++)
        {
            var line = tailLines[i];
            if (line.Contains("Esc to cancel", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("Tab to amend", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("shift+tab", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("cancel", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("amend", StringComparison.OrdinalIgnoreCase) ||
                alwaysAllowIdx != -1 ||
                noIdx != -1 ||
                yesIdx != -1)
            {
                hasFooterOrConfirm = true;
                break;
            }
        }

        return hasFooterOrConfirm;
    }

    /// <summary>
    /// 从终端文本中提取被拦截阻断的命令或警告上下文，用于审计留存及精确指纹去重。
    /// </summary>
    public static string ExtractClaudeRequestContent(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "（未能提取终端内容）";
        }

        var lines = text.Split(LineSeparators, StringSplitOptions.RemoveEmptyEntries)
                        .Select(l => l.Trim())
                        .Where(l => !string.IsNullOrWhiteSpace(l))
                        .ToList();

        if (lines.Count == 0)
        {
            return "（未能提取终端内容）";
        }

        // 寻找提问所在的行：如 "Do you want to make this edit to ..." 或 "Do you want to proceed?"
        int promptLineIndex = -1;
        for (int i = lines.Count - 1; i >= 0; i--)
        {
            var line = lines[i];
            if (ClaudePromptQuestionRegex().IsMatch(line) ||
                line.Contains("Do you want to", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("want to proceed", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("Allow this tool", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("Allow command", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("Allow access", StringComparison.OrdinalIgnoreCase))
            {
                promptLineIndex = i;
                break;
            }
        }

        if (promptLineIndex >= 0)
        {
            // 向上回溯寻找阻断命令或警告原因
            // 例如：
            // Command contains script block that may execute arbitrary code
            // 或 Bash command / $ ... / Tool ...
            int startIndex = Math.Max(0, promptLineIndex - 4);
            for (int i = promptLineIndex - 1; i >= Math.Max(0, promptLineIndex - 15); i--)
            {
                var line = lines[i];
                if (line.Contains("Command contains", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("arbitrary code", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("Bash command", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("Tool ", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("Allow ", StringComparison.OrdinalIgnoreCase) ||
                    line.StartsWith('$') ||
                    line.StartsWith("cwd:", StringComparison.OrdinalIgnoreCase))
                {
                    startIndex = i;
                    break;
                }
            }

            int count = Math.Min(lines.Count - startIndex, (promptLineIndex - startIndex) + 4);
            var snippet = string.Join(Environment.NewLine, lines.Skip(startIndex).Take(count));
            return snippet.Length > 1000 ? string.Concat(snippet.AsSpan(0, 1000), "...") : snippet;
        }

        int fallbackStart = Math.Max(0, lines.Count - 4);
        var fallbackSnippet = string.Join(Environment.NewLine, lines.Skip(fallbackStart));
        return fallbackSnippet.Length > 1000 ? string.Concat(fallbackSnippet.AsSpan(0, 1000), "...") : fallbackSnippet;
    }

    /// <summary>
    /// 尝试从终端文本末尾提取 Claude Code 正在思考/执行的状态及计时器快照。
    /// 特征为状态行如 "* Mustering... (1h37m 7s · ↓ .7k tokens · thinking some more)" 或 "* Thinking... (25s · ↓ 1.2k tokens)"。
    /// </summary>
    public static bool TryExtractClaudeThinkingTimer(string text, out string timerSnapshot, out string thinkingDetails)
    {
        timerSnapshot = string.Empty;
        thinkingDetails = string.Empty;

        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var lines = text.Split(LineSeparators, StringSplitOptions.RemoveEmptyEntries)
                        .Select(l => l.Trim())
                        .Where(l => !string.IsNullOrWhiteSpace(l))
                        .ToList();

        if (lines.Count == 0)
        {
            return false;
        }

        // 仅在终端末尾 20 行内从后向前扫描，确保只匹配当前最新活跃状态
        var tailLines = lines.TakeLast(20).ToList();

        for (int i = tailLines.Count - 1; i >= 0; i--)
        {
            var line = tailLines[i];

            // 若已经退回到主命令输入行（如 "> " 开头且不含思考特征），跳过该行继续向上查找活跃状态
            if (line.StartsWith("> ") &&
                !line.Contains("thinking", StringComparison.OrdinalIgnoreCase) &&
                !line.Contains("tokens", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var match = ClaudeThinkingTimerRegex().Match(line);
            if (match.Success && match.Groups["time"].Success)
            {
                // 确保该状态行距离终端底部不超过 10 行（排除陈旧历史输出）
                int linesFromBottom = tailLines.Count - 1 - i;
                if (linesFromBottom > 10)
                {
                    continue;
                }

                var rawTime = match.Groups["time"].Value.Trim();
                timerSnapshot = System.Text.RegularExpressions.Regex.Replace(rawTime, @"\s+", " ");
                thinkingDetails = line;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 主动探测并关闭 Windows 控制台进程的 QuickEdit 快速编辑模式。
    /// QuickEdit 模式下用户在终端意外鼠标单击会导致终端被 Windows 内核强制挂起暂停输出。
    /// </summary>
    public static bool TryDisableConsoleQuickEdit(int processId, ILoggingService? logger = null)
    {
        if (processId <= 0) return false;
        lock (TerminalTextExtractor.ConsoleAttachLock)
        {
            try
            {
                FreeConsole();
                if (!AttachConsole((uint)processId))
                {
                    return false;
                }

                IntPtr openedConIn = IntPtr.Zero;
                try
                {
                    IntPtr hStdin = CreateFileW(
                        "CONIN$",
                        GENERIC_READ | GENERIC_WRITE,
                        FILE_SHARE_READ | FILE_SHARE_WRITE,
                        IntPtr.Zero,
                        OPEN_EXISTING,
                        0,
                        IntPtr.Zero);

                    if (hStdin != IntPtr.Zero && hStdin != new IntPtr(-1))
                    {
                        openedConIn = hStdin;
                    }
                    else
                    {
                        hStdin = GetStdHandle(STD_INPUT_HANDLE);
                        if (hStdin == IntPtr.Zero || hStdin == new IntPtr(-1))
                        {
                            return false;
                        }
                    }

                    if (GetConsoleMode(hStdin, out uint mode))
                    {
                        if ((mode & ENABLE_QUICK_EDIT_MODE) != 0)
                        {
                            uint newMode = (mode & ~ENABLE_QUICK_EDIT_MODE) | ENABLE_EXTENDED_FLAGS;
                            bool ok = SetConsoleMode(hStdin, newMode);
                            if (ok)
                            {
                                logger?.LogInfo($"[Claude守护] 已成功为终端控制台 (PID: {processId}) 关闭 QuickEdit 模式，防止意外鼠标选区导致假死暂停", "Claude智能审批");
                                return true;
                            }
                        }
                        else
                        {
                            return true;
                        }
                    }
                }
                finally
                {
                    if (openedConIn != IntPtr.Zero && openedConIn != new IntPtr(-1))
                    {
                        PInvoke.CloseHandle((HANDLE)openedConIn);
                    }
                    FreeConsole();
                }
            }
            catch (Exception ex)
            {
                logger?.LogWarning($"TryDisableConsoleQuickEdit 异常 (PID: {processId}): {ex.Message}", "Claude智能审批");
            }
            return false;
        }
    }

    public void Dispose()
    {
        StopWatching();
    }
}
