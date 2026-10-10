using System;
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
    private static readonly string[] LineSeparators = ["\r\n", "\r", "\n"];
    private string? _lastApprovedFingerprint;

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

        // 阶段 1：首选尝试【后台无打扰静默注入】（零夺焦、零切屏）
        var silentSuccess = await _injectionService.InjectOptionSilentlyAsync(
            target.MainWindowHandle,
            target.ProcessId,
            opt,
            clearPrefix: false);

        bool success = false;
        if (silentSuccess)
        {
            await Task.Delay(400);
            var verifyText = TerminalTextExtractor.ExtractText(target.MainWindowHandle, target.ProcessId, _loggingService);
            if (!string.IsNullOrEmpty(verifyText) && !IsKimiInterruptedPrompt(verifyText))
            {
                success = true;
                _loggingService.LogInfo($"✓ [一键执行-后台静默模式] 成功向终端 (PID: {target.ProcessId}) 注入选项 {opt}，前台焦点毫发未动！", step);
            }
        }

        // 阶段 2：若静默注入未被识别，回退至前台深度避峰安全注入
        if (!success)
        {
            success = await _injectionService.InjectOptionAsync(
                target.MainWindowHandle,
                target.ProcessId,
                opt,
                restorePreviousFocus: restore);
        }

        if (success)
        {
            _lastApprovalTime = DateTime.Now;

            var reqContent = "手动一键执行";
            try
            {
                var extracted = TerminalTextExtractor.ExtractText(target.MainWindowHandle, target.ProcessId, _loggingService);
                if (!string.IsNullOrWhiteSpace(extracted))
                {
                    reqContent = ExtractKimiRequestContent(extracted);
                }
            }
            catch
            {
                // 忽略提取异常
            }

            _lastApprovedFingerprint = reqContent;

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

    private async Task WatchLoopAsync(TerminalProcessInfo target, long taskId, CancellationToken token)
    {
        const string step = "Kimi智能审批";
        int loopCount = 0;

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

                var text = TerminalTextExtractor.ExtractText(target.MainWindowHandle, target.ProcessId, _loggingService);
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

                    // 防重复审批机制：如果当前打断内容的指纹与上一次已批准的指纹完全一致，严禁重复注入！
                    if (!string.IsNullOrWhiteSpace(_lastApprovedFingerprint) &&
                        string.Equals(_lastApprovedFingerprint, reqContent, StringComparison.Ordinal))
                    {
                        continue;
                    }

                    var opt = (int)SelectedOption;
                    var optDesc = opt == 2 ? "选项 2: Approve for this session" : "选项 1: Approve once";

                    _loggingService.LogInfo(
                        $"⚠️ 检测到 Kimi 终端打断提示 (命令执行或代码修改审批)，优先启动【后台无打扰静默注入 (Zero Focus Stealing)】执行 [{optDesc}]...",
                        step);

                    InterruptionDetected?.Invoke(this, target.DisplayText);

                    bool approved = false;
                    string approvalMode = "Zero Focus Stealing (后台无打扰静默)";

                    // ─────────────────────────────────────────────────────────────
                    // 最佳实践 1：后台无打扰静默注入（首选，零夺焦、零切屏、零闪烁）
                    // ─────────────────────────────────────────────────────────────
                    var silentSuccess = await _injectionService.InjectOptionSilentlyAsync(
                        target.MainWindowHandle,
                        target.ProcessId,
                        opt,
                        clearPrefix: false);

                    if (silentSuccess)
                    {
                        // 注入后休眠 500ms 等待控制台响应与屏幕刷新
                        await Task.Delay(500, token);

                        // 轻量闭环探测：检查打断提示是否已被成功响应并解除
                        var probeText = TerminalTextExtractor.ExtractText(target.MainWindowHandle, target.ProcessId, _loggingService);
                        if (!string.IsNullOrEmpty(probeText) && !IsKimiInterruptedPrompt(probeText))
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
                                clearPrefix: true);
                            await Task.Delay(600, token);

                            var retryProbe = TerminalTextExtractor.ExtractText(target.MainWindowHandle, target.ProcessId, _loggingService);
                            if (!string.IsNullOrEmpty(retryProbe) && !IsKimiInterruptedPrompt(retryProbe))
                            {
                                approved = true;
                                _loggingService.LogInfo($"✓ [Zero Focus Stealing 成功] 经前缀退格清理后，后台静默审批成功！", step);
                            }
                        }
                    }

                    // ─────────────────────────────────────────────────────────────
                    // 最佳实践 2：人性化深度避峰协议（若后台静默未生效，安全回退前台兜底）
                    // ─────────────────────────────────────────────────────────────
                    if (!approved)
                    {
                        _loggingService.LogWarning(
                            $"[Kimi智能审批] ⚠️ 后台静默注入未被终端接收，即将回退至【前台深度避峰安全模式】(用户键鼠闲置 >=2.5秒且无IME选词时才安全切入)...",
                            step);

                        // 深度避峰挂起等待：彻底废除 1.2 秒硬超时！只要用户在敲字或输入法选词，无限期避让挂起！
                        await _injectionService.WaitForHumanCentricIdleAsync(target.MainWindowHandle, idleThresholdMs: 2500, cancellationToken: token);

                        var foregroundSuccess = await _injectionService.InjectOptionAsync(
                            target.MainWindowHandle,
                            target.ProcessId,
                            opt,
                            restorePreviousFocus: RestorePreviousFocus);

                        if (foregroundSuccess)
                        {
                            approved = true;
                            approvalMode = "Human-Centric Guard (前台深度避峰)";
                            _loggingService.LogInfo($"✓ [前台深度避峰成功] 已安全完成前台审批，并瞬间切回原工作窗口！", step);
                        }
                    }

                    if (approved)
                    {
                        _lastApprovalTime = DateTime.Now;
                        _lastApprovedFingerprint = reqContent;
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
                        _loggingService.LogWarning(
                            $"[Kimi智能审批] ⚠️ 本轮审批未能完成 (静默未响应且前台被防御机制拦截)，将在下一次守护轮询中重新尝试...",
                            step);
                        await Task.Delay(600, token);
                        continue;
                    }

                    // 注入后稍作休眠等待命令启动与屏幕刷新
                    await Task.Delay(1500, token);
                }
                else
                {
                    // 当离开打断提示界面时（如命令已开始运行或已回到正常聊天输入框），清空指纹缓存
                    // 确保后续同一个命令重新执行时能被正常审批
                    if (_lastApprovedFingerprint != null)
                    {
                        _lastApprovedFingerprint = null;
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
