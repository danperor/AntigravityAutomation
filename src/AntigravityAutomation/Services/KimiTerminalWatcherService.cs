using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using AntigravityAutomation.Models;

namespace AntigravityAutomation.Services;

/// <summary>
/// Kimi 终端打断自动检测与智能应答服务实现。
/// 结合 UI Automation 实时嗅探终端缓冲区文本特征，在遇到选项打断时自动强力置顶终端并注入所选选项。
/// </summary>
public sealed class KimiTerminalWatcherService : IKimiTerminalWatcherService, IDisposable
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
    private static readonly TimeSpan CooldownPeriod = TimeSpan.FromSeconds(2.5);
    private static readonly TimeSpan FingerprintExpiry = TimeSpan.FromSeconds(12.0);
    private static readonly string[] LineSeparators = ["\r\n", "\r", "\n"];
    private string? _lastApprovedFingerprint;
    private DateTime _lastApprovedFingerprintTime = DateTime.MinValue;

    // 上一轮轮询中已看到但尚未由本工具完成注入的打断提示指纹。
    // 用于人工处理判定：提示曾出现、后续轮询发现其已消失且非本工具注入 → 判定为用户手动处理（或代理侧撤销）。
    private string? _pendingPromptFingerprint;

    public bool IsWatching { get; private set; }
    public KimiApprovalOption SelectedOption { get; set; } = KimiApprovalOption.ApproveForSession;
    public bool RestorePreviousFocus { get; set; } = true;

    public event EventHandler<string>? InterruptionDetected;
    public event EventHandler<int>? OptionApproved;
    public event EventHandler<string>? StatusChanged;
    public event EventHandler<bool>? WatchingStateChanged;
    public event EventHandler<ApprovalRecord>? ApprovalRecorded;

    public KimiTerminalWatcherService(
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
            // 如果已经在监控同一个终端进程且监控任务活跃，直接保持监控，避免重复重启引发竞态
            if (IsWatching && _targetTerminal != null &&
                _targetTerminal.ProcessId == terminal.ProcessId &&
                _targetTerminal.MainWindowHandle == terminal.MainWindowHandle &&
                _cts != null && !_cts.IsCancellationRequested)
            {
                StatusChanged?.Invoke(this, $"正在监控 Kimi 终端打断 (策略: {(int)SelectedOption})");
                return;
            }

            // 终止前一个监控任务（使旧任务的 taskId 失效）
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

        var optDesc = SelectedOption == KimiApprovalOption.ApproveForSession
            ? "选项 2: Approve for this session (会话级批准)"
            : "选项 1: Approve once (单次批准)";

        _loggingService.LogInfo(
            $"已开启 Kimi 终端打断自动守护监控！目标: {terminal.DisplayText}，默认策略: {optDesc}，审批后自动归还焦点: {(RestorePreviousFocus ? "是" : "否")}",
            "Kimi智能审批");

        WatchingStateChanged?.Invoke(this, true);
        StatusChanged?.Invoke(this, $"正在监控 Kimi 终端打断 (策略: {(int)SelectedOption})");
    }

    public void StopWatching()
    {
        lock (_lock)
        {
            if (!IsWatching && _cts == null)
            {
                return;
            }

            // 递增 taskId，使所有旧的后台循环线程立即失效并静默退出，严禁篡改状态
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

        _loggingService.LogInfo("已停止 Kimi 终端打断监控守护", "Kimi智能审批");
        WatchingStateChanged?.Invoke(this, false);
        StatusChanged?.Invoke(this, "监控已停止");
    }

    public async Task<bool> QuickApproveAsync(TerminalProcessInfo? terminal = null, int? optionNumber = null, bool? restorePreviousFocus = null)
    {
        const string step = "Kimi一键审批";
        var opt = optionNumber ?? (int)SelectedOption;
        var restore = restorePreviousFocus ?? RestorePreviousFocus;

        var target = terminal ?? _targetTerminal;
        if (target == null)
        {
            // 自动从当前系统中嗅探运行中的 Kimi 终端
            var terminals = _terminalFinder.FindTerminalProcesses(TargetCliType.KimiCode);
            target = terminals.FirstOrDefault(t => t.DetectedCliType == TargetCliType.KimiCode)
                     ?? (terminals.Count > 0 ? terminals[0] : null);
        }

        if (target == null || target.MainWindowHandle == IntPtr.Zero)
        {
            _loggingService.LogWarning("未找到有效的 Kimi 终端窗口，无法执行一键审批", step);
            return false;
        }

        var optDesc = opt == 2 ? "选项 2 (会话级批准)" : "选项 1 (单次批准)";
        _loggingService.LogInfo($"触发快捷执行 [{optDesc}] -> 目标终端: {target.DisplayText} (自动回切原窗口: {restore})", step);

        var fallbackPids = GetSafeConsoleFallbackPids(target.ProcessId);
        var beforeText = await TerminalTextExtractor.ExtractTextAsync(
            target.MainWindowHandle,
            target.ProcessId,
            _loggingService,
            timeoutMs: 3000,
            fallbackConsolePids: fallbackPids);
        var wasInterruptedBefore = !string.IsNullOrWhiteSpace(beforeText) && IsKimiInterruptedPrompt(beforeText);
        var reqContent = !string.IsNullOrWhiteSpace(beforeText)
            ? ExtractKimiRequestContent(beforeText)
            : "手动一键执行";

        // 阶段 1：首选尝试【后台无打扰静默注入】（零夺焦、零切屏）
        var silentSuccess = await _injectionService.InjectOptionSilentlyAsync(
            target.MainWindowHandle,
            target.ProcessId,
            opt,
            clearPrefix: false,
            skipIdleWait: true,
            targetCli: TargetCliType.KimiCode,
            consoleBufferVerifier: IsKimiInterruptedPrompt);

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
                _loggingService.LogInfo($"✓ [一键执行-后台静默模式] 成功向终端 (PID: {target.ProcessId}) 注入选项 {opt}，前台焦点毫发未动！", step);
            }
        }

        // 阶段 2：若静默注入未被识别，回退至前台安全注入（手动点击跳过空闲避让并启用客户区激活）
        if (!success)
        {
            success = await _injectionService.InjectOptionAsync(
                target.MainWindowHandle,
                target.ProcessId,
                opt,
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
                TargetName: $"Kimi CLI ({target.DisplayText})",
                MatchedText: $"[一键执行] {optDesc}",
                RequestContent: reqContent,
                Clicked: true,
                EnterSent: true,
                IsBlocked: false);

            _auditService.Append(record);
            ApprovalRecorded?.Invoke(this, record);
        }
        return success;
    }

    private IReadOnlyList<int> GetSafeConsoleFallbackPids(int targetProcessId)
    {
        try
        {
            var (directPids, crossTreePids) = _terminalFinder.ResolveConsoleTargets(targetProcessId, TargetCliType.KimiCode);
            var list = new List<int>();
            foreach (var pid in directPids)
            {
                if (pid > 0 && pid != targetProcessId && !list.Contains(pid))
                {
                    list.Add(pid);
                }
            }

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

        if (!IsKimiInterruptedPrompt(probeText))
        {
            return true;
        }

        var nextReq = ExtractKimiRequestContent(probeText);
        return !string.Equals(nextReq, originalReqContent, StringComparison.Ordinal);
    }

    private async Task WatchLoopAsync(TerminalProcessInfo target, long taskId, CancellationToken token)
    {
        const string step = "Kimi智能审批";
        int loopCount = 0;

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

                // 检查冷却期：执行审批后至少冷却 2.5 秒，避免命令在执行期间重叠触发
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
                    if (loopCount % 15 == 0)
                    {
                        _loggingService.LogInfo($"[Kimi守护心跳] 终端 (PID:{target.ProcessId}, HWND:{target.MainWindowHandle}) 暂未获取到控制台文本", step);
                    }
                    continue;
                }

                var isInterrupted = IsKimiInterruptedPrompt(text);

                if (isInterrupted)
                {
                    var reqContent = ExtractKimiRequestContent(text);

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
                                    $"[Kimi守护心跳] 阻断指纹与上次已审批内容一致，等待终端刷新中 ({fpElapsed.TotalSeconds:F1}s/{FingerprintExpiry.TotalSeconds:F0}s)...",
                                    step);
                            }
                            continue;
                        }

                        _loggingService.LogWarning(
                            $"[Kimi智能审批] ⚠️ 同一打断提示在已审批 {fpElapsed.TotalSeconds:F0}s 后仍在屏幕（超过 {FingerprintExpiry.TotalSeconds:F0}s 有效期），自动清除指纹并启用点击客户区重试！",
                            step);
                        _lastApprovedFingerprint = null;
                        _lastApprovedFingerprintTime = DateTime.MinValue;
                        lastFailedPromptFingerprint = reqContent;
                        consecutiveForegroundFailures = Math.Max(1, consecutiveForegroundFailures);
                    }

                    // 记录"已看到、待处理"的提示指纹：若后续轮询发现提示消失且非本工具注入，则判定为人工手动处理
                    _pendingPromptFingerprint = reqContent;

                    var opt = (int)SelectedOption;
                    var optDesc = opt == 2 ? "选项 2: Approve for this session" : "选项 1: Approve once";

                    _loggingService.LogInfo(
                        $"⚠️ 检测到 Kimi 终端打断提示 (命令执行或代码修改审批)，优先启动【后台无打扰静默注入 (Zero Focus Stealing)】执行 [{optDesc}]...",
                        step);

                    InterruptionDetected?.Invoke(this, target.DisplayText);

                    bool approved = false;
                    string approvalMode = "Zero Focus Stealing (后台无打扰静默)";

                    // ─────────────────────────────────────────────────────────────
                    // 最佳实践 1：后台无打扰静默注入（首选，零夺焦、零切屏、锁屏兼容）
                    // ─────────────────────────────────────────────────────────────
                    var silentSuccess = await _injectionService.InjectOptionSilentlyAsync(
                        target.MainWindowHandle,
                        target.ProcessId,
                        opt,
                        clearPrefix: false,
                        skipIdleWait: false,
                        targetCli: TargetCliType.KimiCode,
                        consoleBufferVerifier: IsKimiInterruptedPrompt);

                    if (silentSuccess)
                    {
                        // 注入后休眠 500ms 等待控制台响应与屏幕刷新
                        await Task.Delay(500, token);

                        // 轻量闭环探测：检查打断提示是否已被成功响应并解除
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
                            _loggingService.LogInfo($"✓ [Zero Focus Stealing 成功] 目标终端已在后台静默完成审批并开始执行，前台用户工作窗口焦点全程保持未变！", step);
                        }
                        else
                        {
                            _loggingService.LogWarning($"[Kimi智能审批] ⚠️ 首次后台静默注入已投递但提示仍在，正在发送退格清理并重试后台注入...", step);
                            await _injectionService.InjectOptionSilentlyAsync(
                                target.MainWindowHandle,
                                target.ProcessId,
                                opt,
                                clearPrefix: true,
                                skipIdleWait: true,
                                targetCli: TargetCliType.KimiCode,
                                consoleBufferVerifier: IsKimiInterruptedPrompt);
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
                                _loggingService.LogInfo($"✓ [Zero Focus Stealing 成功] 经前缀退格清理后，后台静默审批成功！", step);
                            }
                        }
                    }

                    // ─────────────────────────────────────────────────────────────
                    // 最佳实践 2：前台深度避峰兜底（单次避峰 + 500ms 闭环校验 + 失败客户区点击重试）
                    // ─────────────────────────────────────────────────────────────
                    if (!approved)
                    {
                        if (_injectionService.IsWorkstationLocked(out var lockReason))
                        {
                            if (DateTime.Now - lastLockWarnTime >= TimeSpan.FromSeconds(15))
                            {
                                lastLockWarnTime = DateTime.Now;
                                _loggingService.LogWarning(
                                    $"[Kimi智能审批] 🔒 系统处于锁屏状态 ({lockReason})，后台静默通道暂未解除打断且前台注入受系统锁屏限制；保持指纹未锁定，继续后台轮询并等待解锁自动续接...",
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
                                ? $"[Kimi智能审批] ⚠️ 后台静默注入未被终端接收，回退至【前台深度避峰重试模式】(点击终端客户区 + 前缀退格清理，第 {consecutiveForegroundFailures + 1} 次)..."
                                : $"[Kimi智能审批] ⚠️ 后台静默注入未被终端接收，即将回退至【前台深度避峰安全模式】(单次等待键鼠闲置 >=2.5秒且无IME选词时安全切入)...",
                            step);

                        // 注意：不再在调用前重复调用 WaitForHumanCentricIdleAsync，避免双重 4 秒等待
                        var foregroundDispatched = await _injectionService.InjectOptionAsync(
                            target.MainWindowHandle,
                            target.ProcessId,
                            opt,
                            restorePreviousFocus: RestorePreviousFocus,
                            clearPrefix: useClearPrefixAndClick,
                            skipIdleWait: false,
                            cancellationToken: token);

                        if (foregroundDispatched)
                        {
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
                                _loggingService.LogInfo($"✓ [前台深度避峰闭环成功] 已确认 Kimi 打断已解除并继续执行！", step);
                            }
                            else
                            {
                                consecutiveForegroundFailures = string.Equals(lastFailedPromptFingerprint, reqContent, StringComparison.Ordinal)
                                    ? consecutiveForegroundFailures + 1
                                    : 1;
                                lastFailedPromptFingerprint = reqContent;
                                _loggingService.LogWarning(
                                    $"[Kimi智能审批] ⚠️ 前台按键已发送，但 500ms 闭环重读显示原打断提示仍在屏幕（连续未生效第 {consecutiveForegroundFailures} 次），不置 approved/不锁定指纹，下一轮将启用点击客户区 + 退格清理重试！",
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
                        OptionApproved?.Invoke(this, opt);
                        StatusChanged?.Invoke(this, $"已自动执行 {optDesc} [{approvalMode}] ({DateTime.Now:HH:mm:ss})");

                        var record = new ApprovalRecord(
                            Timestamp: DateTimeOffset.Now,
                            TargetName: $"Kimi CLI ({target.DisplayText})",
                            MatchedText: $"{optDesc} [{approvalMode}]",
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
                            $"[Kimi智能审批] ⚠️ 本轮审批尚未确认生效，将在 {retryDelayMs}ms 后的下一轮守护轮询中重新尝试...",
                            step);
                        await Task.Delay(retryDelayMs, token);
                        continue;
                    }

                    // 注入后稍作休眠等待命令启动与屏幕刷新
                    await Task.Delay(1500, token);
                }
                else
                {
                    // 人工处理判定：此前已看到待处理提示、本轮发现提示已消失且并非本工具注入所致
                    // → 判定为用户在终端里手动批准/拒绝（或代理侧撤销），记入审计以便与自动批准区分。
                    if (_pendingPromptFingerprint != null)
                    {
                        var manualContent = _pendingPromptFingerprint;
                        _pendingPromptFingerprint = null;

                        _loggingService.LogInfo(
                            "👤 [人工处理] 此前检测到的 Kimi 打断提示已消失且非本工具注入，" +
                            "判定为用户手动处理（批准/拒绝）或代理侧撤销，已记入审计。",
                            step);

                        var manualRecord = new ApprovalRecord(
                            Timestamp: DateTimeOffset.Now,
                            TargetName: $"Kimi CLI ({target.DisplayText})",
                            MatchedText: "（打断提示已消失）",
                            RequestContent: manualContent,
                            Clicked: false,
                            EnterSent: false,
                            IsBlocked: false,
                            Source: "manual");
                        _auditService.Append(manualRecord);
                        ApprovalRecorded?.Invoke(this, manualRecord);

                        StatusChanged?.Invoke(this, "检测到人工手动处理审批");
                    }

                    // 当离开打断提示界面时（如命令已开始运行或已回到正常聊天输入框），清空指纹缓存
                    // 确保后续同一个命令重新执行时能被正常审批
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

                    if (loopCount % 15 == 0)
                    {
                        var clean = text.TrimEnd();
                        var tail = clean.Length > 80 ? clean.Substring(clean.Length - 80) : clean;
                        tail = tail.Replace("\r", " ").Replace("\n", " ");
                        _loggingService.LogInfo($"[Kimi守护心跳] 正在监控终端 (PID:{target.ProcessId})，当前末尾内容: [{tail}]", step);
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
            _loggingService.LogError($"Kimi 终端监控循环异常: {ex.Message}", step, ex);
        }
        finally
        {
            lock (_lock)
            {
                // 关键防竞态保护：只有当退出的任务是当前最新的活跃任务时，才允许修改 IsWatching
                // 如果本任务已被新任务替代（_currentTaskId != taskId），严禁篡改新任务的状态！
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
    /// 判断提取出的终端文本是否命中了当前活跃未处理的 Kimi CLI 命令执行或文件修改打断选项。
    /// 严禁将已经批准过的历史记录、正在运行的命令、或已返回普通聊天提示符状态误判为活跃打断。
    /// </summary>
    public static bool IsKimiInterruptedPrompt(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        // 1. 将控制台文本按行拆分，提取非空有效行
        var lines = text.Split(LineSeparators, StringSplitOptions.RemoveEmptyEntries)
                        .Select(l => l.Trim())
                        .Where(l => !string.IsNullOrWhiteSpace(l))
                        .ToList();

        if (lines.Count < 3)
        {
            return false;
        }

        // 2. 聚焦于终端尾部最近 25 行（活跃交互提示必然存在于终端缓冲区最下端）
        var tailLines = lines.TakeLast(25).ToList();

        // 3. 寻找选项 "1. Approve once" 与 "2. Approve for this session"
        int approveOnceIdx = -1;
        int approveSessionIdx = -1;

        for (int i = 0; i < tailLines.Count; i++)
        {
            var line = tailLines[i];

            if (approveOnceIdx == -1 && (
                line.Contains("Approve once", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("单次批准", StringComparison.Ordinal) || line.Contains("批准本次", StringComparison.Ordinal)))
            {
                approveOnceIdx = i;
            }

            if (line.Contains("Approve for this session", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("会话批准", StringComparison.Ordinal) || line.Contains("一直批准", StringComparison.Ordinal))
            {
                approveSessionIdx = i;
            }
        }

        // 必须同时具备选项 1 与 选项 2（Kimi CLI 弹出审批提示时必然呈现完整菜单选项）
        if (approveOnceIdx == -1 || approveSessionIdx == -1 || approveSessionIdx < approveOnceIdx)
        {
            return false;
        }

        // 4. 选项 2 距离终端末尾不能太远（未回复时，其后通常只有 Reject、选择栏及底部状态栏，绝不超过 8 行）
        int linesAfterPrompt = tailLines.Count - 1 - approveSessionIdx;
        if (linesAfterPrompt > 8)
        {
            return false;
        }

        // 5. 检查打断选项之后的行：严禁包含任何已批准、已运行、正在输入或已结束的标志
        for (int i = approveSessionIdx + 1; i < tailLines.Count; i++)
        {
            var line = tailLines[i];

            if (line.Contains("Approved for session", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("Approved once", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("Running:", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("ctrl-s to steer", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("to edit", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("Rejected", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("已批准", StringComparison.Ordinal) ||
                line.StartsWith('>') || line.StartsWith("? ", StringComparison.Ordinal))
            {
                return false;
            }
        }

        // 6. 必须包含选择引导栏（Kimi 的 "↑/↓ select · 1/2/3/4 choose · ↵ confirm"）
        bool hasSelectionFooter = false;
        for (int i = approveOnceIdx; i < tailLines.Count; i++)
        {
            var line = tailLines[i];
            if (line.Contains("choose", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("confirm", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("select", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("选择", StringComparison.Ordinal) || line.Contains("确认", StringComparison.Ordinal))
            {
                hasSelectionFooter = true;
                break;
            }
        }

        return hasSelectionFooter;
    }

    /// <summary>
    /// 从终端文本中提取被批准的命令或编辑内容，用于审计留存及精确指纹去重。
    /// </summary>
    public static string ExtractKimiRequestContent(string text)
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

        // 寻找打断提示行的索引
        int promptLineIndex = -1;
        for (int i = lines.Count - 1; i >= 0; i--)
        {
            var line = lines[i];
            if (line.Contains("Approve once", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("单次批准", StringComparison.Ordinal) || line.Contains("批准本次", StringComparison.Ordinal))
            {
                promptLineIndex = i;
                break;
            }
        }

        if (promptLineIndex >= 0)
        {
            // 向上回溯寻找问题起始行（如 "Run this command?" 或 "Apply these edits?" 或 "$ "）
            int startIndex = Math.Max(0, promptLineIndex - 6);
            for (int i = promptLineIndex - 1; i >= Math.Max(0, promptLineIndex - 10); i--)
            {
                var line = lines[i];
                if (line.Contains("Run this command", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("Apply these edits", StringComparison.OrdinalIgnoreCase) ||
                    line.Contains("Approve this change", StringComparison.OrdinalIgnoreCase) ||
                    line.StartsWith('$') || line.StartsWith("cwd:", StringComparison.OrdinalIgnoreCase))
                {
                    startIndex = i;
                    break;
                }
            }

            int count = Math.Min(lines.Count - startIndex, promptLineIndex - startIndex + 2);
            var snippet = string.Join(Environment.NewLine, lines.Skip(startIndex).Take(count));
            return snippet.Length > 1000 ? string.Concat(snippet.AsSpan(0, 1000), "...") : snippet;
        }

        // 兜底提取末尾 4 行
        int fallbackStart = Math.Max(0, lines.Count - 4);
        var fallbackSnippet = string.Join(Environment.NewLine, lines.Skip(fallbackStart));
        return fallbackSnippet.Length > 1000 ? string.Concat(fallbackSnippet.AsSpan(0, 1000), "...") : fallbackSnippet;
    }

    public void Dispose()
    {
        StopWatching();
    }
}
