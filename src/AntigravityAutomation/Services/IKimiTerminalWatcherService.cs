using System;
using System.Threading.Tasks;
using AntigravityAutomation.Models;

namespace AntigravityAutomation.Services;

/// <summary>
/// Kimi 终端打断自动检测与智能应答服务接口。
/// </summary>
public interface IKimiTerminalWatcherService
{
    /// <summary>
    /// 是否正在运行后台监控。
    /// </summary>
    bool IsWatching { get; }

    /// <summary>
    /// 当前选中的自动应答选项（默认 2: Approve for this session）。
    /// </summary>
    KimiApprovalOption SelectedOption { get; set; }

    /// <summary>
    /// 自动审批完成后，是否立即将键盘焦点无缝恢复至原工作窗口（如原正在编辑的 VS Code 或浏览器）。默认 true。
    /// </summary>
    bool RestorePreviousFocus { get; set; }

    /// <summary>
    /// 触发打断检测事件。
    /// </summary>
    event EventHandler<string>? InterruptionDetected;

    /// <summary>
    /// 触发自动应答成功事件。
    /// </summary>
    event EventHandler<int>? OptionApproved;

    /// <summary>
    /// 监控状态变化事件（消息文本）。
    /// </summary>
    event EventHandler<string>? StatusChanged;

    /// <summary>
    /// 监控运行布尔状态变化事件（true 为正在监控，false 为停止/暂停）。
    /// </summary>
    event EventHandler<bool>? WatchingStateChanged;

    /// <summary>
    /// 审批完成并记入审计事件（供界面审批历史实时更新与事后追溯）。
    /// </summary>
    event EventHandler<ApprovalRecord>? ApprovalRecorded;

    /// <summary>
    /// 启动对指定终端的打断监控守护。
    /// </summary>
    void StartWatching(TerminalProcessInfo terminal);

    /// <summary>
    /// 停止监控守护。
    /// </summary>
    void StopWatching();

    /// <summary>
    /// 立即激活目标终端并执行指定选项（用于快捷键或手动一键点击）。
    /// </summary>
    /// <param name="terminal">目标终端（若为空则自动探测当前运行中的 Kimi 终端）。</param>
    /// <param name="optionNumber">选项编号（1 或 2，默认为当前 SelectedOption）。</param>
    /// <param name="restorePreviousFocus">是否恢复原工作窗口焦点（若为空则采用 RestorePreviousFocus 配置）。</param>
    Task<bool> QuickApproveAsync(TerminalProcessInfo? terminal = null, int? optionNumber = null, bool? restorePreviousFocus = null);
}
