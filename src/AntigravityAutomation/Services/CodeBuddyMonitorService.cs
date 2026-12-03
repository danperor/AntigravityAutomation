// 文件用途：CodeBuddy CN 额度重置自动重试监控服务实现 CodeBuddyMonitorService。
// 工作流程：
//   1. 检测：每 ScanIntervalSeconds 秒尾随读取 &lt;用户数据目录&gt;\logs\&lt;最近会话&gt;\window*\renderer*.log 的新增内容，
//      命中关键词（默认 "exceeded the 5-hour usage quota"）时解析 "reset at yyyy-MM-dd HH:mm:ss +0800" 得到重置时间，
//      生成触发项（重置时间 + DelayAfterResetSeconds）。多窗口 / 多实例的日志各自独立读取，重置时间相近的触发项自动合并。
//      启动监控时会回溯最近日志：若已有尚未到期的额度错误（例如工具重启前就已触发），同样会排入队列。
//   2. 等待：到点前只做轻量的文件尾随读取，不触碰 CodeBuddy 窗口。
//   3. 执行：到点后（可选等待用户键鼠空闲）保存现场 → 用 UI Automation 在所有 CodeBuddy 窗口中查找弹框的"重试"按钮 →
//      把对应窗口调到前台并物理点击 → 校验弹框消失（失败自动回退 UIA Invoke）→ 恢复现场。
//      未找到按钮时按 AttemptIntervalSeconds 间隔重试，最多 MaxAttempts 次。
//   4. 若重试后额度仍未恢复，CodeBuddy 会再次写入新的错误日志，服务自然再次排队，形成闭环。
// 防抖：两次自动执行之间至少间隔 MinAutoExecutionGap，避免服务器返回"已过去的重置时间"时陷入连续点击。

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using AntigravityAutomation.Models;

namespace AntigravityAutomation.Services;

/// <summary>
/// CodeBuddy CN 监控服务实现。
/// </summary>
public sealed class CodeBuddyMonitorService : ICodeBuddyMonitorService
{
    private const string Step = "CodeBuddy";

    // 两次自动执行的最小间隔。
    private static readonly TimeSpan MinAutoExecutionGap = TimeSpan.FromMinutes(2);

    // 相近重置时间的合并窗口。
    private static readonly TimeSpan MergeWindow = TimeSpan.FromMinutes(2);

    // 启动回溯时只读取最近这么久内修改过的日志文件。
    private static readonly TimeSpan CatchUpLookback = TimeSpan.FromHours(6);

    // 单个日志文件单次最多读取的字节数（防止异常大文件）。
    private const long MaxReadBytes = 4 * 1024 * 1024;

    private static readonly Regex LineTimeRegex =
        new(@"^(\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2})", RegexOptions.Compiled);

    private static readonly Regex SessionWorkspaceRegex =
        new(@"\[CodeBuddy Session\][^\r\n]*?\bin\s+([a-zA-Z]:[/\\][^,\r\n]+?)(?:,\s*status:|\s*$)", RegexOptions.Compiled);

    private static readonly Regex WorkspaceInfoRegex =
        new(@"Workspace info:\s*path=([^,\r\n]+),\s*name=([^\s,\r\n]+)", RegexOptions.Compiled);

    private static readonly Regex RegisterWindowWorkspaceRegex =
        new(@"Registering window,[^\r\n]*?\bworkspace=([^\s,\r\n]+)", RegexOptions.Compiled);

    private readonly ILoggingService _logger;
    private readonly ITrayService _trayService;
    private readonly object _sync = new();
    private readonly List<CodeBuddyPendingTrigger> _pending = new();
    private readonly Dictionary<string, long> _offsets = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> _fileWorkspaces = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _execLock = new(1, 1);

    private CodeBuddyMonitorConfig _config = CodeBuddyMonitorConfig.Load();
    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private bool _initialScanDone;
    private DateTime _lastAutoExecution = DateTime.MinValue;
    private int _successCount;
    private string _lastResult = "尚未执行";
    private volatile bool _isExecuting;

    public CodeBuddyMonitorService(ILoggingService logger, ITrayService trayService)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _trayService = trayService ?? throw new ArgumentNullException(nameof(trayService));
    }

    public bool IsRunning => _cts != null && !_cts.IsCancellationRequested;

    public bool IsExecuting => _isExecuting;

    public int SuccessCount => _successCount;

    public string LastResult => _lastResult;

    public CodeBuddyMonitorConfig Config => _config;

    public DateTime? NextDueTime
    {
        get
        {
            lock (_sync)
            {
                return _pending.Count == 0 ? null : _pending.Min(p => p.DueTime);
            }
        }
    }

    public event EventHandler? StateChanged;

    public event EventHandler<string>? StatusChanged;

    public IReadOnlyList<CodeBuddyPendingTrigger> GetPendingTriggers()
    {
        lock (_sync)
        {
            return _pending.OrderBy(p => p.DueTime).ToList();
        }
    }

    public void Start(CodeBuddyMonitorConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        if (IsRunning)
        {
            UpdateConfig(config);
            return;
        }

        _config = config.Clone();
        _config.Normalize();

        lock (_sync)
        {
            _pending.Clear();
            _offsets.Clear();
            _fileWorkspaces.Clear();
        }

        _initialScanDone = false;
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _loopTask = Task.Run(() => RunLoopAsync(token), token);

        _logger.LogInfo(
            $"CodeBuddy 监控已启动：监控 {_config.UserDataDirs.Count} 个用户数据目录的日志，" +
            $"关键词 [{string.Join(" | ", _config.DetectKeywords)}]，重置后延迟 {_config.DelayAfterResetSeconds} 秒执行",
            Step);
        RaiseStatus("监控中：等待 CodeBuddy 出现额度限制");
        RaiseState();
    }

    public void Stop()
    {
        var cts = Interlocked.Exchange(ref _cts, null);
        if (cts == null) return;

        try { cts.Cancel(); } catch { }
        cts.Dispose();

        lock (_sync)
        {
            _pending.Clear();
        }

        _logger.LogInfo("CodeBuddy 监控已停止", Step);
        RaiseStatus("已停止");
        RaiseState();
    }

    public void UpdateConfig(CodeBuddyMonitorConfig config)
    {
        ArgumentNullException.ThrowIfNull(config);
        var clone = config.Clone();
        clone.Normalize();
        _config = clone;
        if (IsRunning)
        {
            _logger.LogInfo("CodeBuddy 监控配置已热更新", Step);
        }
    }

    public void ClearPending()
    {
        lock (_sync)
        {
            _pending.Clear();
        }

        _logger.LogInfo("已清空 CodeBuddy 待执行队列", Step);
        RaiseStatus(IsRunning ? "监控中：队列已清空" : "队列已清空");
        RaiseState();
    }

    public void AddManualTrigger(TimeSpan delay)
    {
        if (delay < TimeSpan.Zero) delay = TimeSpan.Zero;
        AddManualTrigger(DateTime.Now + delay, "手动倒计时");
    }

    public void AddManualTrigger(DateTime dueTime, string? source = null)
    {
        if (dueTime < DateTime.Now) dueTime = DateTime.Now;
        var trigger = new CodeBuddyPendingTrigger
        {
            ResetTime = null,
            DueTime = dueTime,
            Source = string.IsNullOrWhiteSpace(source) ? "手动添加" : source!
        };
        lock (_sync)
        {
            _pending.Add(trigger);
        }

        _logger.LogInfo($"已手动添加 CodeBuddy 重试计划：{trigger.DueTime:yyyy-MM-dd HH:mm:ss}（{trigger.Source}）", Step);
        if (!IsRunning)
        {
            _logger.LogWarning("监控当前未启动，正在自动为您开启 CodeBuddy 监控以执行该计划", Step);
            StartWithExistingPending(_config);
            return;
        }

        RaiseStatus($"已添加计划：{trigger.DueTime:MM-dd HH:mm:ss} 自动重试");
        RaiseState();
    }

    private void StartWithExistingPending(CodeBuddyMonitorConfig config)
    {
        _config = config.Clone();
        _config.Normalize();
        _initialScanDone = false;
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _loopTask = Task.Run(() => RunLoopAsync(token), token);
        _logger.LogInfo("CodeBuddy 监控已随手动定时计划自动启动", Step);
        RaiseStatus("监控中：已排入手动定时计划");
        RaiseState();
    }

    public IReadOnlyList<CodeBuddyWindowInfo> GetWindows(string? exePath = null)
    {
        try
        {
            return CodeBuddyWindowAutomation.FindWindows(exePath ?? _config.ExePath);
        }
        catch (Exception ex)
        {
            _logger.LogWarning($"枚举 CodeBuddy 窗口失败：{ex.Message}", Step);
            return Array.Empty<CodeBuddyWindowInfo>();
        }
    }

    public Task<CodeBuddyExecutionResult> ExecuteNowAsync(CodeBuddyMonitorConfig? config = null)
    {
        var cfg = (config ?? _config).Clone();
        cfg.Normalize();
        return ExecuteCoreAsync(cfg, manual: true, workspaceHint: null, CancellationToken.None);
    }

    public async Task<string> ProbeAsync(CodeBuddyMonitorConfig? config = null)
    {
        var cfg = (config ?? _config).Clone();
        cfg.Normalize();
        try
        {
            return await RunOnDedicatedThread(() => ProbeBlocking(cfg))
                .WaitAsync(TimeSpan.FromSeconds(15));
        }
        catch (TimeoutException)
        {
            const string msg = "探测超时（CodeBuddy 窗口无障碍树响应过慢，请点击“立即执行一次”调到前台后再试）";
            _logger.LogWarning($"[探测] {msg}", Step);
            return msg;
        }
    }

    public void Dispose()
    {
        Stop();
        _execLock.Dispose();
    }

    // ───────────────────────── 主循环 ─────────────────────────

    private async Task RunLoopAsync(CancellationToken ct)
    {
        var lastScan = DateTime.MinValue;
        var lastPatrol = DateTime.Now;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                var cfg = _config;

                if ((DateTime.Now - lastScan).TotalSeconds >= cfg.ScanIntervalSeconds)
                {
                    lastScan = DateTime.Now;
                    ScanLogs(cfg);
                }

                if (cfg.UiaPatrolMinutes > 0 && (DateTime.Now - lastPatrol).TotalMinutes >= cfg.UiaPatrolMinutes)
                {
                    lastPatrol = DateTime.Now;
                    await PatrolAsync(cfg);
                }

                CodeBuddyPendingTrigger? due = null;
                lock (_sync)
                {
                    due = _pending.Where(p => p.DueTime <= DateTime.Now).OrderBy(p => p.DueTime).FirstOrDefault();
                    if (due != null)
                    {
                        _pending.Remove(due);
                    }
                }

                if (due != null)
                {
                    RaiseState();
                    await HandleDueAsync(due, cfg, ct);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning($"CodeBuddy 监控循环异常（将继续运行）：{ex.Message}", Step);
            }

            try
            {
                await Task.Delay(1000, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private async Task HandleDueAsync(CodeBuddyPendingTrigger trigger, CodeBuddyMonitorConfig cfg, CancellationToken ct)
    {
        // 防抖：距离上次自动执行太近时顺延。
        var sinceLast = DateTime.Now - _lastAutoExecution;
        if (sinceLast < MinAutoExecutionGap)
        {
            trigger.DueTime = _lastAutoExecution + MinAutoExecutionGap;
            lock (_sync)
            {
                _pending.Add(trigger);
            }

            RaiseState();
            return;
        }

        _logger.LogInfo(
            $"到达计划时间（来源 {trigger.Source}{(trigger.ResetTime.HasValue ? $"，额度重置于 {trigger.ResetTime:HH:mm:ss}" : string.Empty)}），开始执行自动重试",
            Step);

        var result = await ExecuteCoreAsync(cfg, manual: false, trigger.WorkspaceHint, ct);
        _lastAutoExecution = DateTime.Now;

        if (result.Success)
        {
            return;
        }

        trigger.Attempt++;
        if (trigger.Attempt < cfg.MaxAttempts && IsRunning)
        {
            trigger.DueTime = DateTime.Now.AddSeconds(cfg.AttemptIntervalSeconds);
            lock (_sync)
            {
                _pending.Add(trigger);
            }

            _logger.LogWarning(
                $"本次未能点击重试（{result.Message}），将于 {trigger.DueTime:HH:mm:ss} 进行第 {trigger.Attempt + 1}/{cfg.MaxAttempts} 次尝试",
                Step);
            RaiseState();
        }
        else
        {
            _logger.LogWarning($"已达到最大尝试次数 {cfg.MaxAttempts}，放弃本次自动重试：{result.Message}", Step);
            Notify("CodeBuddy 自动重试未完成", $"未能自动点击“{cfg.RetryButtonText}”：{result.Message}\n请手动检查 CodeBuddy 窗口。", true, cfg);
        }
    }

    // ───────────────────────── 日志检测 ─────────────────────────

    private void ScanLogs(CodeBuddyMonitorConfig cfg)
    {
        var catchUp = !_initialScanDone;
        foreach (var udd in cfg.UserDataDirs)
        {
            string logsDir;
            try
            {
                logsDir = Path.Combine(Environment.ExpandEnvironmentVariables(udd.Trim()), "logs");
                if (!Directory.Exists(logsDir)) continue;
            }
            catch
            {
                continue;
            }

            IEnumerable<string> sessions;
            try
            {
                sessions = Directory.GetDirectories(logsDir)
                    .OrderByDescending(d => Path.GetFileName(d), StringComparer.Ordinal)
                    .Take(2)
                    .ToList();
            }
            catch
            {
                continue;
            }

            foreach (var session in sessions)
            {
                string[] windowDirs;
                try
                {
                    windowDirs = Directory.GetDirectories(session, "window*");
                }
                catch
                {
                    continue;
                }

                foreach (var windowDir in windowDirs)
                {
                    var candidateFiles = new List<string>();
                    try
                    {
                        candidateFiles.AddRange(Directory.GetFiles(windowDir, cfg.LogFilePattern));
                    }
                    catch
                    {
                        // 忽略。
                    }

                    // 同时扫描 coding-copilot 扩展日志目录（如 window1\exthost\Tencent-Cloud.coding-copilot\腾讯云代码助手.log）。
                    try
                    {
                        var copilotDir = Path.Combine(windowDir, "exthost", "Tencent-Cloud.coding-copilot");
                        if (Directory.Exists(copilotDir))
                        {
                            candidateFiles.AddRange(Directory.GetFiles(copilotDir, "*.log"));
                        }
                    }
                    catch
                    {
                        // 忽略。
                    }

                    var source = $"{Path.GetFileName(session)}/{Path.GetFileName(windowDir)}";
                    foreach (var file in candidateFiles.Distinct(StringComparer.OrdinalIgnoreCase))
                    {
                        ProcessLogFile(file, windowDir, source, cfg, catchUp);
                    }
                }
            }
        }

        if (!_initialScanDone)
        {
            _initialScanDone = true;
            var count = GetPendingTriggers().Count;
            _logger.LogInfo(
                count > 0
                    ? $"启动回溯完成：发现 {count} 个尚未到期的额度限制，已排入队列"
                    : "启动回溯完成：最近日志中没有尚未到期的额度限制",
                Step);
        }
    }

    private void ProcessLogFile(string file, string windowDir, string source, CodeBuddyMonitorConfig cfg, bool catchUp)
    {
        FileInfo info;
        try
        {
            info = new FileInfo(file);
            if (!info.Exists) return;
        }
        catch
        {
            return;
        }

        bool isCatchUp = false;
        long offset;
        lock (_sync)
        {
            if (!_offsets.TryGetValue(file, out offset))
            {
                if (catchUp)
                {
                    // 启动时：较旧的日志直接跳到末尾；最近修改过的日志从头回溯（仅采纳尚未到期的重置时间）。
                    if (info.LastWriteTime < DateTime.Now - CatchUpLookback)
                    {
                        _offsets[file] = info.Length;
                        return;
                    }

                    offset = 0;
                    isCatchUp = true;
                }
                else
                {
                    // 运行期间新出现的日志（新窗口 / 新会话）：从头读取，按实时事件处理。
                    offset = 0;
                }
            }
        }

        var length = info.Length;
        if (length < offset)
        {
            offset = 0; // 文件被截断或轮转
        }

        if (length == offset) return;

        if (length - offset > MaxReadBytes)
        {
            offset = length - MaxReadBytes;
        }

        string text;
        long consumed;
        try
        {
            using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            fs.Seek(offset, SeekOrigin.Begin);
            var buffer = new byte[length - offset];
            var read = 0;
            while (read < buffer.Length)
            {
                var n = fs.Read(buffer, read, buffer.Length - read);
                if (n <= 0) break;
                read += n;
            }

            // 只处理完整的行，残缺的最后一行留到下次。
            var lastNewLine = Array.LastIndexOf(buffer, (byte)'\n', Math.Max(0, read - 1));
            if (lastNewLine < 0)
            {
                return;
            }

            consumed = lastNewLine + 1;
            text = Encoding.UTF8.GetString(buffer, 0, (int)consumed);
        }
        catch
        {
            return;
        }

        string? workspaceHint;
        lock (_sync)
        {
            _offsets[file] = offset + consumed;
            if (!_fileWorkspaces.TryGetValue(windowDir, out workspaceHint))
            {
                _fileWorkspaces.TryGetValue(file, out workspaceHint);
            }
        }

        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Length == 0) continue;

            var extractedWs = TryExtractWorkspaceName(line);
            if (!string.IsNullOrWhiteSpace(extractedWs))
            {
                workspaceHint = extractedWs;
                lock (_sync)
                {
                    _fileWorkspaces[file] = extractedWs;
                    _fileWorkspaces[windowDir] = extractedWs;
                }
            }

            if (!cfg.DetectKeywords.Any(k => line.Contains(k, StringComparison.OrdinalIgnoreCase))) continue;

            var reset = ParseResetTime(line, cfg.ResetTimeRegex);
            var lineTime = ParseLineTime(line);

            if (isCatchUp)
            {
                if (reset == null || reset.Value <= DateTime.Now) continue;
            }

            var displaySource = string.IsNullOrWhiteSpace(workspaceHint)
                ? source
                : $"{source} ({workspaceHint})";
            OnQuotaDetected(reset, lineTime, displaySource, workspaceHint, cfg, isCatchUp);
        }
    }

    private static string? TryExtractWorkspaceName(string line)
    {
        if (line.Contains("[CodeBuddy Session]", StringComparison.Ordinal))
        {
            var m = SessionWorkspaceRegex.Match(line);
            if (m.Success)
            {
                var wsPath = m.Groups[1].Value.Trim().TrimEnd('/', '\\');
                var wsName = Path.GetFileName(wsPath);
                if (!string.IsNullOrWhiteSpace(wsName)) return wsName;
            }
        }

        if (line.Contains("Workspace info:", StringComparison.Ordinal))
        {
            var m = WorkspaceInfoRegex.Match(line);
            if (m.Success && !string.IsNullOrWhiteSpace(m.Groups[2].Value))
            {
                return m.Groups[2].Value.Trim();
            }
        }

        if (line.Contains("Registering window,", StringComparison.Ordinal))
        {
            var m = RegisterWindowWorkspaceRegex.Match(line);
            if (m.Success && !string.IsNullOrWhiteSpace(m.Groups[1].Value))
            {
                return m.Groups[1].Value.Trim();
            }
        }

        return null;
    }

    private void OnQuotaDetected(
        DateTime? reset,
        DateTime? lineTime,
        string source,
        string? workspaceHint,
        CodeBuddyMonitorConfig cfg,
        bool fromCatchUp)
    {
        var now = DateTime.Now;
        DateTime due;
        if (reset.HasValue)
        {
            due = reset.Value.AddSeconds(cfg.DelayAfterResetSeconds);
            if (due <= now)
            {
                // 服务器给出的重置时间已过（可能是重试后仍未恢复），稍后再试。
                due = now.AddSeconds(Math.Max(60, cfg.DelayAfterResetSeconds));
            }
        }
        else
        {
            due = now.AddMinutes(cfg.FallbackRetryMinutes);
        }

        lock (_sync)
        {
            var existing = _pending.FirstOrDefault(p =>
                (p.ResetTime.HasValue && reset.HasValue && (p.ResetTime.Value - reset.Value).Duration() <= MergeWindow) ||
                (!reset.HasValue && (p.DueTime - due).Duration() <= TimeSpan.FromMinutes(cfg.FallbackRetryMinutes)));
            if (existing != null)
            {
                if (!existing.Source.Contains(source, StringComparison.OrdinalIgnoreCase))
                {
                    existing.Source += $", {source}";
                }

                if (string.IsNullOrWhiteSpace(existing.WorkspaceHint) && !string.IsNullOrWhiteSpace(workspaceHint))
                {
                    existing.WorkspaceHint = workspaceHint;
                }

                if (due > existing.DueTime) existing.DueTime = due;
                return;
            }

            _pending.Add(new CodeBuddyPendingTrigger
            {
                ResetTime = reset,
                DueTime = due,
                Source = source,
                WorkspaceHint = workspaceHint
            });
        }

        var when = lineTime.HasValue ? $"{lineTime:HH:mm:ss} " : string.Empty;
        _logger.LogInfo(
            $"{(fromCatchUp ? "[回溯] " : string.Empty)}检测到 CodeBuddy 额度限制（{source} {when}）：" +
            (reset.HasValue ? $"额度将于 {reset:yyyy-MM-dd HH:mm:ss} 重置，" : "未解析到重置时间，按兜底时长等待，") +
            $"计划于 {due:yyyy-MM-dd HH:mm:ss} 自动点击重试",
            Step);
        RaiseStatus($"已排队：{due:MM-dd HH:mm:ss} 自动重试");
        RaiseState();

        if (!fromCatchUp)
        {
            Notify("CodeBuddy 触发额度限制", $"已记录（{source}），将在 {due:HH:mm:ss} 自动点击重试并恢复现场。", false, cfg);
        }
    }

    private static DateTime? ParseResetTime(string line, string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern)) return null;
        try
        {
            var m = Regex.Match(line, pattern, RegexOptions.IgnoreCase);
            if (!m.Success || m.Groups.Count < 2) return null;

            var dtText = m.Groups[1].Value.Replace('T', ' ');
            if (!DateTime.TryParseExact(dtText, "yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var dt))
            {
                return null;
            }

            if (m.Groups.Count > 2 && m.Groups[2].Success)
            {
                var off = m.Groups[2].Value.Replace(":", string.Empty);
                var sign = off[0] == '-' ? -1 : 1;
                var hh = int.Parse(off.Substring(1, 2), CultureInfo.InvariantCulture);
                var mm = int.Parse(off.Substring(3, 2), CultureInfo.InvariantCulture);
                var dto = new DateTimeOffset(dt, new TimeSpan(sign * hh, sign * mm, 0));
                return dto.LocalDateTime;
            }

            return dt;
        }
        catch
        {
            return null;
        }
    }

    private static DateTime? ParseLineTime(string line)
    {
        var m = LineTimeRegex.Match(line);
        if (m.Success && DateTime.TryParseExact(m.Groups[1].Value, "yyyy-MM-dd HH:mm:ss",
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt))
        {
            return dt;
        }

        return null;
    }

    // ───────────────────────── UIA 巡检 ─────────────────────────

    private async Task PatrolAsync(CodeBuddyMonitorConfig cfg)
    {
        if (_isExecuting) return;
        lock (_sync)
        {
            // 已有待执行计划，或已正常挂载日志文件尾随监控（_offsets.Count > 0）时，
            // 不在后台主动轮询触碰 CodeBuddy 窗口的 UIA 树，保持窗口零干扰。
            if (_pending.Count > 0 || _offsets.Count > 0) return;
        }

        var found = await RunOnDedicatedThread<(string title, string? quotaText)?>(() =>
        {
            using var _ = CodeBuddyWindowAutomation.EnterPerMonitorDpiScope();
            foreach (var w in CodeBuddyWindowAutomation.FindWindows(cfg.ExePath))
            {
                var t = CodeBuddyWindowAutomation.FindRetryTarget(w.Hwnd, cfg.RetryButtonText, cfg.DialogTitleText, true, attempts: 1);
                if (t != null) return (w.Title, t.QuotaErrorText);
            }

            return null;
        });

        if (found is { } item)
        {
            var reset = !string.IsNullOrWhiteSpace(item.quotaText)
                ? ParseResetTime(item.quotaText, cfg.ResetTimeRegex)
                : null;
            _logger.LogInfo(
                $"[UIA 巡检] 在窗口「{item.title}」中发现额度弹框" +
                (reset.HasValue ? $"（解析到重置时间 {reset:yyyy-MM-dd HH:mm:ss}）" : "，按兜底时长排队"),
                Step);
            OnQuotaDetected(reset, DateTime.Now, "UIA 巡检", item.title, cfg, fromCatchUp: false);
        }
    }

    // ───────────────────────── 执行 ─────────────────────────

    private async Task<CodeBuddyExecutionResult> ExecuteCoreAsync(
        CodeBuddyMonitorConfig cfg,
        bool manual,
        string? workspaceHint,
        CancellationToken ct)
    {
        if (!await _execLock.WaitAsync(0, ct))
        {
            return new CodeBuddyExecutionResult { Message = "已有执行流程正在进行" };
        }

        _isExecuting = true;
        RaiseState();
        try
        {
            if (!manual && cfg.WaitUserIdleSeconds > 0)
            {
                var deadline = DateTime.Now.AddSeconds(cfg.MaxIdleWaitSeconds);
                var logged = false;
                while (SafeCursorManager.GetLastInputElapsedMilliseconds() < cfg.WaitUserIdleSeconds * 1000u &&
                       DateTime.Now < deadline)
                {
                    if (!logged)
                    {
                        _logger.LogInfo($"检测到用户正在操作键鼠，等待空闲 {cfg.WaitUserIdleSeconds} 秒后再执行（最长 {cfg.MaxIdleWaitSeconds} 秒）", Step);
                        RaiseStatus("等待用户键鼠空闲…");
                        logged = true;
                    }

                    await Task.Delay(500, ct);
                }
            }

            RaiseStatus("正在执行：保存现场 → 调起窗口 → 点击重试 → 恢复现场…");
            CodeBuddyExecutionResult result;
            try
            {
                result = await RunOnDedicatedThread(() => ExecuteBlocking(cfg, workspaceHint, manual))
                    .WaitAsync(TimeSpan.FromSeconds(22), ct);
            }
            catch (TimeoutException)
            {
                result = new CodeBuddyExecutionResult
                {
                    Message = "执行超时（已自动中断 UIA 扫描，请检查 CodeBuddy 窗口是否无响应）"
                };
            }

            _lastResult = $"{DateTime.Now:MM-dd HH:mm:ss}  {(result.Success ? "✔" : "ℹ")} {result.Message}";
            if (result.Success)
            {
                Interlocked.Add(ref _successCount, result.ClickedCount);
                _logger.LogInfo($"自动重试完成：{result.Message}", Step);
                Notify("CodeBuddy 已自动重试", result.Message, false, cfg);
            }
            else
            {
                _logger.LogInfo($"本次执行结束：{result.Message}", Step);
            }

            RaiseStatus(IsRunning
                ? $"监控中 · 上次执行：{result.Message}"
                : $"已就绪 · 上次执行：{result.Message}");
            return result;
        }
        catch (OperationCanceledException)
        {
            _lastResult = $"{DateTime.Now:MM-dd HH:mm:ss}  ✘ 已取消";
            RaiseStatus(IsRunning ? "监控中 · 已取消" : "已取消");
            return new CodeBuddyExecutionResult { Message = "已取消" };
        }
        catch (Exception ex)
        {
            _logger.LogError("执行 CodeBuddy 自动重试时发生异常", Step, ex);
            _lastResult = $"{DateTime.Now:MM-dd HH:mm:ss}  ✘ 异常：{ex.Message}";
            RaiseStatus($"执行异常：{ex.Message}");
            return new CodeBuddyExecutionResult { Message = $"异常：{ex.Message}" };
        }
        finally
        {
            _isExecuting = false;
            _execLock.Release();
            RaiseState();
        }
    }

    private CodeBuddyExecutionResult ExecuteBlocking(CodeBuddyMonitorConfig cfg, string? workspaceHint, bool manual)
    {
        using var dpi = CodeBuddyWindowAutomation.EnterPerMonitorDpiScope();

        // 若尚未扫描过日志，顺带做一次日志回溯，以便发现尚未到期的重置时间并排入计划。
        try
        {
            ScanLogs(cfg);
        }
        catch
        {
            // 忽略日志扫描异常。
        }

        var windows = CodeBuddyWindowAutomation.FindWindows(cfg.ExePath);
        if (windows.Count == 0)
        {
            return new CodeBuddyExecutionResult { Message = "未发现正在运行的 CodeBuddy 窗口" };
        }

        _logger.LogInfo(
            $"发现 {windows.Count} 个 CodeBuddy 窗口，已保存当前现场，准备调到前台并查找“{cfg.RetryButtonText}”按钮" +
            (!string.IsNullOrWhiteSpace(workspaceHint) ? $"（优先工作区：{workspaceHint}）" : string.Empty),
            Step);

        var snapshot = CodeBuddyWindowAutomation.CaptureScene(windows);
        var touched = new List<IntPtr>();
        var found = 0;
        var clicked = 0;
        var clickedTitles = new List<string>();
        DateTime? detectedFutureReset = null;

        try
        {
            var orderedWindows = windows
                .OrderByDescending(w =>
                    !string.IsNullOrWhiteSpace(workspaceHint) &&
                    w.Title.Contains(workspaceHint, StringComparison.OrdinalIgnoreCase))
                .ThenBy(w => w.IsMinimized)
                .ToList();

            foreach (var w in orderedWindows)
            {
                // 1. 先在后台预热 Chromium 无障碍树并缓存内嵌的 CodeBuddy Document，避免将窗口切到前台后让用户干等 1~2 秒的外层树遍历
                CodeBuddyWindowAutomation.PreWarmWindowAccessibility(w.Hwnd);

                // 2. 将目标 CodeBuddy 窗口调到前台
                CodeBuddyWindowAutomation.BringToFront(w.Hwnd);
                if (!touched.Contains(w.Hwnd)) touched.Add(w.Hwnd);
                Thread.Sleep(180);

                // 3. 在已置于前台的窗口中通过两阶段 UIA 查找“重试”按钮（命中阶段 1 缓存时仅需扫描内嵌聊天面板 ~200ms）
                var target = CodeBuddyWindowAutomation.FindRetryTarget(
                    w.Hwnd, cfg.RetryButtonText, cfg.DialogTitleText, cfg.StrictDialogMatch, attempts: 2, intervalMs: 220);
                if (target == null)
                {
                    _logger.LogInfo($"窗口「{w.Title}」已调到前台检查，当前未发现“{cfg.RetryButtonText}”限额弹框", Step);
                    continue;
                }

                found++;
                if (!string.IsNullOrWhiteSpace(target.QuotaErrorText))
                {
                    var reset = ParseResetTime(target.QuotaErrorText, cfg.ResetTimeRegex);
                    if (reset.HasValue && reset.Value > DateTime.Now)
                    {
                        detectedFutureReset = reset.Value;
                        OnQuotaDetected(reset, DateTime.Now, $"UIA 弹框 ({w.Title})", w.Title, cfg, fromCatchUp: false);
                    }
                }

                _logger.LogInfo(
                    $"窗口「{w.Title}」发现“{cfg.RetryButtonText}”按钮 @({target.Rect.X:F0},{target.Rect.Y:F0}) {target.Rect.Width:F0}×{target.Rect.Height:F0}" +
                    $"{(target.HasDialogTitle ? "（已确认额度弹框）" : "（未匹配到弹框标题）")}，执行点击",
                    Step);

                // 4. 点击 + 校验 + 回退
                var ok = ClickAndVerify(w, target, cfg);
                if (ok)
                {
                    clicked++;
                    clickedTitles.Add(w.Title);
                }
            }
        }
        finally
        {
            if (cfg.RestoreScene)
            {
                Thread.Sleep(200);
                CodeBuddyWindowAutomation.RestoreScene(snapshot, touched, _logger, Step);
            }
        }

        // 若手动执行时发现了尚未到期的 5 小时限额重置计划且监控尚未启动，自动开启监控以确保到点自动执行。
        if (manual && !IsRunning && NextDueTime.HasValue)
        {
            StartWithExistingPending(cfg);
        }

        var restoreNote = cfg.RestoreScene ? "（已恢复原窗口与鼠标现场）" : string.Empty;
        var scheduleNote = detectedFutureReset.HasValue
            ? $"；检测到额度将于 {detectedFutureReset:HH:mm:ss} 重置，已自动排入到点重试计划"
            : string.Empty;
        string message;
        if (clicked > 0)
        {
            message = $"已在 {clicked} 个窗口点击“{cfg.RetryButtonText}”{restoreNote}：{string.Join("、", clickedTitles)}{scheduleNote}";
        }
        else if (found > 0)
        {
            message = $"发现 {found} 个弹框但点击未生效{restoreNote}{scheduleNote}";
        }
        else
        {
            message = $"已调起 {windows.Count} 个 CodeBuddy 窗口检查，当前未发现“{cfg.RetryButtonText}”限额弹框{restoreNote}";
        }

        return new CodeBuddyExecutionResult
        {
            WindowCount = windows.Count,
            FoundCount = found,
            ClickedCount = clicked,
            Message = message
        };
    }

    private bool ClickAndVerify(CodeBuddyWindowInfo w, CodeBuddyRetryTarget target, CodeBuddyMonitorConfig cfg)
    {
        // 点击前再次确认目标窗口处于前台（防止扫描期间焦点被切走导致第一下物理点击仅激活窗口/iframe 而未触发按钮）
        if (SafeCursorManager.GetForegroundWindow() != w.Hwnd)
        {
            CodeBuddyWindowAutomation.BringToFront(w.Hwnd);
            Thread.Sleep(60);
        }

        if (cfg.ClickMode == CodeBuddyClickMode.PhysicalMouse)
        {
            var clicked = CodeBuddyWindowAutomation.ClickPhysical(target, _logger);
            Thread.Sleep(150);
            if (clicked && !CodeBuddyWindowAutomation.IsTargetElementStillAlive(target))
            {
                _logger.LogInfo($"窗口「{w.Title}」物理点击“{cfg.RetryButtonText}”成功", Step);
                return true;
            }

            // 双层嵌套 iframe（webview -> active-frame）首次物理点击可能仅用于激活容器焦点或受用户移动鼠标干扰，
            // 150ms 后若按钮仍在 DOM 中，立即协同触发 UIA Invoke 直接调用渲染进程内的按钮点击事件。
            if (CodeBuddyWindowAutomation.Invoke(target))
            {
                Thread.Sleep(180);
                _logger.LogInfo($"窗口「{w.Title}」物理点击 + UIA Invoke 协同触发“{cfg.RetryButtonText}”成功", Step);
                return true;
            }

            return clicked;
        }
        else
        {
            var invoked = CodeBuddyWindowAutomation.Invoke(target);
            Thread.Sleep(150);
            if (invoked && !CodeBuddyWindowAutomation.IsTargetElementStillAlive(target))
            {
                _logger.LogInfo($"窗口「{w.Title}」UIA Invoke “{cfg.RetryButtonText}”成功", Step);
                return true;
            }

            _logger.LogInfo($"窗口「{w.Title}」UIA Invoke 后回退为物理点击", Step);
            if (CodeBuddyWindowAutomation.ClickPhysical(target, _logger))
            {
                Thread.Sleep(180);
                _logger.LogInfo($"窗口「{w.Title}」物理点击已触发", Step);
                return true;
            }

            return invoked;
        }
    }

    private string ProbeBlocking(CodeBuddyMonitorConfig cfg)
    {
        using var dpi = CodeBuddyWindowAutomation.EnterPerMonitorDpiScope();

        try
        {
            ScanLogs(cfg);
        }
        catch
        {
            // 忽略。
        }

        var windows = CodeBuddyWindowAutomation.FindWindows(cfg.ExePath);
        if (windows.Count == 0)
        {
            var msg = "未发现正在运行的 CodeBuddy 窗口（请检查可执行文件路径）";
            _logger.LogInfo($"[探测] {msg}", Step);
            return msg;
        }

        var sb = new StringBuilder();
        sb.AppendLine($"发现 {windows.Count} 个 CodeBuddy 窗口：");
        foreach (var w in windows)
        {
            var minTag = w.IsMinimized ? " [已最小化]" : string.Empty;
            var t = CodeBuddyWindowAutomation.FindRetryTarget(w.Hwnd, cfg.RetryButtonText, cfg.DialogTitleText, cfg.StrictDialogMatch, attempts: 1);
            if (t == null)
            {
                sb.AppendLine($"• {w.Title}{minTag}：未发现“{cfg.RetryButtonText}”按钮");
            }
            else
            {
                sb.AppendLine(
                    $"• {w.Title}{minTag}：✔ 发现“{cfg.RetryButtonText}”按钮 @({t.Rect.X:F0},{t.Rect.Y:F0}) {t.Rect.Width:F0}×{t.Rect.Height:F0}" +
                    (t.HasDialogTitle ? "，已确认额度弹框" : "，未匹配到弹框标题"));
                if (!string.IsNullOrWhiteSpace(t.QuotaErrorText))
                {
                    sb.AppendLine($"  ↳ 弹框详情：{t.QuotaErrorText}");
                    var reset = ParseResetTime(t.QuotaErrorText, cfg.ResetTimeRegex);
                    if (reset.HasValue && reset.Value > DateTime.Now)
                    {
                        OnQuotaDetected(reset, DateTime.Now, $"UIA 探测 ({w.Title})", w.Title, cfg, fromCatchUp: false);
                    }
                }
            }
        }

        if (!IsRunning && NextDueTime.HasValue)
        {
            StartWithExistingPending(cfg);
        }

        var next = NextDueTime;
        if (next.HasValue)
        {
            sb.AppendLine($"当前待执行计划：将于 {next.Value:yyyy-MM-dd HH:mm:ss} 自动点击重试");
        }

        var text = sb.ToString().TrimEnd();
        _logger.LogInfo($"[探测] {text.Replace(Environment.NewLine, " ")}", Step);
        return text;
    }

    // ───────────────────────── 工具方法 ─────────────────────────

    private static Task<T> RunOnDedicatedThread<T>(Func<T> func)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                tcs.SetResult(func());
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        })
        {
            IsBackground = true,
            Name = "CodeBuddyAutomation"
        };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
        return tcs.Task;
    }

    private void Notify(string title, string message, bool warning, CodeBuddyMonitorConfig cfg)
    {
        if (!cfg.NotifyOnAction) return;
        try
        {
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                try { _trayService.ShowNotification(title, message, warning); } catch { }
            });
        }
        catch
        {
            // 忽略。
        }
    }

    private void RaiseStatus(string status)
    {
        try { StatusChanged?.Invoke(this, status); } catch { }
    }

    private void RaiseState()
    {
        try { StateChanged?.Invoke(this, EventArgs.Empty); } catch { }
    }
}
