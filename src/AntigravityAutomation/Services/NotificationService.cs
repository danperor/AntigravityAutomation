using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Windows.Win32;
using Windows.Win32.Foundation;

namespace AntigravityAutomation.Services;

/// <summary>
/// 系统级 Toast 通知与托盘提醒服务实现。
/// 支持 Windows 10/11 原生 WinRT Toast 通知（带横幅提醒卡片、提示音及点击激活）与 Win32 托盘双通道兜底。
/// </summary>
public sealed class NotificationService : INotificationService
{
    private const string AppId = "AntigravityAutomation";
    private readonly ITrayService _trayService;
    private readonly ILoggingService _loggingService;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastNotifiedTimes = new();
    private static readonly TimeSpan DebounceWindow = TimeSpan.FromSeconds(5);

    public NotificationService(
        ITrayService trayService,
        ILoggingService loggingService)
    {
        _trayService = trayService ?? throw new ArgumentNullException(nameof(trayService));
        _loggingService = loggingService ?? throw new ArgumentNullException(nameof(loggingService));
    }

    /// <summary>
    /// 发送高危敏感命令被安全拦截、阻塞等待人工审核的系统 Toast 通知。
    /// </summary>
    public void NotifyBlockedCommand(string targetName, string blockReason, string requestContext)
    {
        var cleanedTarget = string.IsNullOrWhiteSpace(targetName) ? "Antigravity IDE" : targetName.Trim();
        var cleanedRule = string.IsNullOrWhiteSpace(blockReason) ? "高危指令" : blockReason.Trim();

        // 提取简明命令摘要供 Toast 展示（去除首尾空白与冗余换行，限制在 120 字符以内）
        var preview = CleanContextPreview(requestContext);

        // 防抖：5 秒内针对相同目标和相同规则不重复弹窗打扰用户
        var debounceKey = $"{cleanedTarget}:{cleanedRule}:{preview}";
        var now = DateTimeOffset.UtcNow;
        if (_lastNotifiedTimes.TryGetValue(debounceKey, out var lastTime) && (now - lastTime) < DebounceWindow)
        {
            return;
        }
        _lastNotifiedTimes[debounceKey] = now;

        var title = "⚠️ 高危命令拦截 - 待人工确认";
        var subtitle = $"[{cleanedTarget}] 命中高危规则: '{cleanedRule}'";
        var body = string.IsNullOrWhiteSpace(preview)
            ? "已暂停自动批准，请切换至窗口人工核对！"
            : $"指令: {preview}\n已暂停自动批准，请切回窗口手动检查确认。";

        _loggingService.LogWarning(
            $"[安全通知] 触发系统 Toast 提示：{subtitle} | {body}",
            "安全拦截");

        // 1. 尝试发送 Windows 10/11 现代 WinRT Toast 通知（带交互横幅与提示音）
        var winRtSent = TrySendWinRtToast(title, subtitle, body, cleanedTarget, isWarning: true);

        // 2. 双通道守护：若 WinRT Toast 失败，使用托盘气泡/通知兜底
        if (!winRtSent)
        {
            _trayService.ShowNotification(title, $"{subtitle}\n{body}", isWarning: true);
        }

        // 同步更新系统托盘 Tooltip
        _trayService.UpdateTooltip($"⚠️ 拦截高危操作: {cleanedRule} ({DateTime.Now:HH:mm:ss})");
    }

    /// <summary>
    /// 发送通用的系统通知。
    /// </summary>
    public void ShowNotification(string title, string message, bool isWarning = false)
    {
        var winRtSent = TrySendWinRtToast(title, string.Empty, message, string.Empty, isWarning);
        if (!winRtSent)
        {
            _trayService.ShowNotification(title, message, isWarning);
        }
    }

    private bool TrySendWinRtToast(string title, string subtitle, string body, string targetName, bool isWarning)
    {
        try
        {
            var titleEscaped = SecurityElement.Escape(title) ?? string.Empty;
            var subEscaped = SecurityElement.Escape(subtitle) ?? string.Empty;
            var bodyEscaped = SecurityElement.Escape(body) ?? string.Empty;

            var xml = $@"<toast duration=""long"">
  <visual>
    <binding template=""ToastGeneric"">
      <text>{titleEscaped}</text>
      {(string.IsNullOrWhiteSpace(subEscaped) ? "" : $"<text>{subEscaped}</text>")}
      <text>{bodyEscaped}</text>
    </binding>
  </visual>
  <audio src=""{(isWarning ? "ms-winsoundevent:Notification.Reminder" : "ms-winsoundevent:Notification.Default")}"" />
</toast>";

            var xmlDoc = new global::Windows.Data.Xml.Dom.XmlDocument();
            xmlDoc.LoadXml(xml);

            var toast = new global::Windows.UI.Notifications.ToastNotification(xmlDoc);

            // 当用户点击 Toast 横幅时，自动激活并置顶目标应用窗口（或本工具窗口）
            toast.Activated += (_, _) =>
            {
                Task.Run(() => ActivateTargetWindow(targetName));
            };

            global::Windows.UI.Notifications.ToastNotificationManager.CreateToastNotifier(AppId).Show(toast);
            return true;
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"发送 WinRT Toast 通知异常（将由系统托盘气泡接管）: {ex.Message}", "系统通知");
            return false;
        }
    }

    private void ActivateTargetWindow(string targetName)
    {
        try
        {
            IntPtr candidateHwnd = IntPtr.Zero;

            // 优先查找匹配名称或包含 Antigravity 的可见顶级窗口
            PInvoke.EnumWindows((HWND hwnd, LPARAM lParam) =>
            {
                if (!PInvoke.IsWindowVisible(hwnd) || hwnd.IsNull)
                {
                    return true;
                }

                PInvoke.GetWindowThreadProcessId(hwnd, out var pid);
                if (pid <= 0) return true;

                try
                {
                    using var proc = Process.GetProcessById((int)pid);
                    var pName = proc.ProcessName;

                    if (pName.Equals("AntigravityAutomation", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }

                    if ((!string.IsNullOrWhiteSpace(targetName) && pName.Contains(targetName, StringComparison.OrdinalIgnoreCase)) ||
                        pName.Contains("Antigravity", StringComparison.OrdinalIgnoreCase) ||
                        pName.Contains("code", StringComparison.OrdinalIgnoreCase))
                    {
                        candidateHwnd = (IntPtr)hwnd;
                        return false; // 找到目标，结束枚举
                    }
                }
                catch { }

                return true;
            }, 0);

            if (candidateHwnd != IntPtr.Zero)
            {
                SafeCursorManager.ForceForegroundWindow(candidateHwnd);
            }
            else
            {
                // 若未找到 IDE 窗口，激活本自动化控制台窗口
                _trayService.RestoreFromTray();
            }
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"点击 Toast 激活前台窗口失败: {ex.Message}", "系统通知");
        }
    }

    private static string CleanContextPreview(string? context)
    {
        if (string.IsNullOrWhiteSpace(context))
        {
            return string.Empty;
        }

        var text = context.Trim();
        // 压缩多个连续空白/换行
        text = Regex.Replace(text, @"\s+", " ");
        if (text.Length > 120)
        {
            text = string.Concat(text.AsSpan(0, 117), "...");
        }
        return text;
    }
}
