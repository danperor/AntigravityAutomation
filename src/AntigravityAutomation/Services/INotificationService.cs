using System;

namespace AntigravityAutomation.Services;

/// <summary>
/// 系统级通知与 Toast 提醒服务接口。
/// 负责在高危敏感命令拦截阻塞、关键自动化事件等场景向操作系统发送 Toast 通知与托盘提醒。
/// </summary>
public interface INotificationService
{
    /// <summary>
    /// 发送高危敏感命令被安全拦截、阻塞等待人工审核的系统 Toast 通知。
    /// 包含标题、规则原因、命令/上下文摘要，并播放提醒音，支持点击直接激活目标应用窗口。
    /// </summary>
    /// <param name="targetName">目标应用名称（如 "Antigravity" 或 "Antigravity IDE"）。</param>
    /// <param name="blockReason">命中的拦截规则（如 "format " 或 "rm "）。</param>
    /// <param name="requestContext">拦截到的上下文或命令内容。</param>
    void NotifyBlockedCommand(string targetName, string blockReason, string requestContext);

    /// <summary>
    /// 发送通用的系统通知（优先使用 Windows Toast，降级为托盘气泡）。
    /// </summary>
    /// <param name="title">通知标题。</param>
    /// <param name="message">通知内容。</param>
    /// <param name="isWarning">是否为警告级别（警告图标与提示音）。</param>
    void ShowNotification(string title, string message, bool isWarning = false);
}
