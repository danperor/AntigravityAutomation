using System;
using System.Threading.Tasks;
using AntigravityAutomation.Models;

namespace AntigravityAutomation.Services;

/// <summary>
/// Claude Code 终端阻断自动检测与智能审批服务接口。
/// 持续监控目标终端缓冲区，当检测到 Claude Code 弹出执行或修改确认阻断（如 "Do you want to proceed? > 1. Yes"）时，
/// 提取阻断命令上下文留存审计，并通过后台静默通道自动选择 1 (Yes) 并发送回车。
/// </summary>
public interface IClaudeCodeWatcherService
{
    /// <summary>
    /// 是否正在运行后台监控守护。
    /// </summary>
    bool IsWatching { get; }

    /// <summary>
    /// 自动审批完成后，是否立即将键盘焦点无缝恢复至原工作窗口。默认 true。
    /// </summary>
    bool RestorePreviousFocus { get; set; }

    /// <summary>
    /// 是否开启思考停滞/假死超时自动回车唤醒功能。
    /// 当 Claude Code 处于思考状态（如 "* Mustering... (1h37m 7s · ...)"）但时间停滞不动时，自动投递 Enter 唤醒脱困。
    /// 默认 true。
    /// </summary>
    bool EnableStallAutoWakeup { get; set; }

    /// <summary>
    /// 判定思考停滞的超时时间阈值（秒）。默认 15 秒（可配置 5~120 秒）。
    /// </summary>
    int StallTimeoutSeconds { get; set; }

    /// <summary>
    /// 触发阻断检测事件（参数为终端显示名称与阻断信息）。
    /// </summary>
    event EventHandler<string>? InterruptionDetected;

    /// <summary>
    /// 触发思考停滞自动回车唤醒事件（参数为停滞原因与时间信息）。
    /// </summary>
    event EventHandler<string>? StallWakeupTriggered;

    /// <summary>
    /// 触发自动应答成功事件（参数为选项数字 1）。
    /// </summary>
    event EventHandler<int>? OptionApproved;

    /// <summary>
    /// 监控状态变化事件（消息文本）。
    /// </summary>
    event EventHandler<string>? StatusChanged;

    /// <summary>
    /// 监控运行布尔状态变化事件（true 为正在监控，false 为停止/未运行）。
    /// </summary>
    event EventHandler<bool>? WatchingStateChanged;

    /// <summary>
    /// 审批完成并记入审计事件（供界面审批历史实时更新与事后追溯）。
    /// </summary>
    event EventHandler<ApprovalRecord>? ApprovalRecorded;

    /// <summary>
    /// 启动对指定终端的打断监控守护。
    /// </summary>
    /// <param name="terminal">目标终端进程信息。</param>
    void StartWatching(TerminalProcessInfo terminal);

    /// <summary>
    /// 停止监控守护。
    /// </summary>
    void StopWatching();

    /// <summary>
    /// 立即激活目标终端并执行选项 1 (Yes)（用于手动一键点击或快捷键）。
    /// </summary>
    /// <param name="terminal">目标终端（若为空则自动探测当前运行中的 Claude Code 终端）。</param>
    /// <param name="restorePreviousFocus">是否恢复原工作窗口焦点。</param>
    /// <returns>注入是否成功。</returns>
    Task<bool> QuickApproveAsync(TerminalProcessInfo? terminal = null, bool? restorePreviousFocus = null);

    /// <summary>
    /// 后台静默向目标终端发送回车（Enter）以唤醒挂起或解除停滞（Zero Focus Stealing，不抢前台焦点）。
    /// </summary>
    /// <param name="terminal">目标终端（若为空则使用当前受监控终端）。</param>
    /// <returns>投递是否成功。</returns>
    Task<bool> SendEnterWakeupSilentlyAsync(TerminalProcessInfo? terminal = null);
}
