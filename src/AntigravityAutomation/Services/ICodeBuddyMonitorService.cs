// 文件用途：CodeBuddy CN 额度重置自动重试监控服务接口 ICodeBuddyMonitorService。
// 该服务与 Antigravity / Kimi / Claude 的监控完全独立：有自己的启停、配置文件与执行队列。

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using AntigravityAutomation.Models;

namespace AntigravityAutomation.Services;

/// <summary>
/// 一个待执行的重试触发项。
/// </summary>
public sealed class CodeBuddyPendingTrigger
{
    /// <summary>服务器给出的额度重置时间（本地时间）；兜底触发时为空。</summary>
    public DateTime? ResetTime { get; init; }

    /// <summary>计划执行时间（本地时间）。</summary>
    public DateTime DueTime { get; set; }

    /// <summary>来源描述，如 "20261010T203650/window2 (ime)"。</summary>
    public string Source { get; set; } = string.Empty;

    /// <summary>从日志识别出的工作区文件夹名（如 "ime"），用于多开时优先匹配对应窗口标题。</summary>
    public string? WorkspaceHint { get; set; }

    /// <summary>当前已尝试次数。</summary>
    public int Attempt { get; set; }

    public string DisplayText =>
        $"{DueTime:MM-dd HH:mm:ss} 执行  ·  {(ResetTime.HasValue ? $"重置 {ResetTime:HH:mm:ss}" : "手动/兜底")}  ·  {Source}" +
        (Attempt > 0 ? $"  ·  第 {Attempt + 1} 次尝试" : string.Empty);
}

/// <summary>
/// 一次执行（点击重试）的结果。
/// </summary>
public sealed class CodeBuddyExecutionResult
{
    public int WindowCount { get; init; }
    public int FoundCount { get; init; }
    public int ClickedCount { get; init; }
    public string Message { get; init; } = string.Empty;
    public bool Success => ClickedCount > 0;
}

/// <summary>
/// CodeBuddy CN 监控服务契约。
/// </summary>
public interface ICodeBuddyMonitorService : IDisposable
{
    /// <summary>监控是否运行中。</summary>
    bool IsRunning { get; }

    /// <summary>是否正在执行点击重试流程。</summary>
    bool IsExecuting { get; }

    /// <summary>累计成功点击重试次数。</summary>
    int SuccessCount { get; }

    /// <summary>最近一次执行结果描述。</summary>
    string LastResult { get; }

    /// <summary>当前生效的配置快照。</summary>
    CodeBuddyMonitorConfig Config { get; }

    /// <summary>待执行触发项快照（按执行时间升序）。</summary>
    IReadOnlyList<CodeBuddyPendingTrigger> GetPendingTriggers();

    /// <summary>最近的计划执行时间。</summary>
    DateTime? NextDueTime { get; }

    /// <summary>运行状态 / 队列 / 计数变化时触发（可能来自后台线程）。</summary>
    event EventHandler? StateChanged;

    /// <summary>人类可读的状态文字更新（可能来自后台线程）。</summary>
    event EventHandler<string>? StatusChanged;

    /// <summary>以指定配置启动监控。</summary>
    void Start(CodeBuddyMonitorConfig config);

    /// <summary>停止监控并清空队列。</summary>
    void Stop();

    /// <summary>运行中热更新配置。</summary>
    void UpdateConfig(CodeBuddyMonitorConfig config);

    /// <summary>清空待执行队列。</summary>
    void ClearPending();

    /// <summary>手动添加一个触发项（倒计时方式）。</summary>
    void AddManualTrigger(TimeSpan delay);

    /// <summary>手动添加一个指定时间点的触发项。</summary>
    void AddManualTrigger(DateTime dueTime, string? source = null);

    /// <summary>立即执行一次：调到前台 → 点击重试 → 恢复现场。</summary>
    Task<CodeBuddyExecutionResult> ExecuteNowAsync(CodeBuddyMonitorConfig? config = null);

    /// <summary>只探测弹框与重试按钮，不点击、不切换窗口。</summary>
    Task<string> ProbeAsync(CodeBuddyMonitorConfig? config = null);

    /// <summary>列出当前 CodeBuddy 窗口。</summary>
    IReadOnlyList<CodeBuddyWindowInfo> GetWindows(string? exePath = null);
}
