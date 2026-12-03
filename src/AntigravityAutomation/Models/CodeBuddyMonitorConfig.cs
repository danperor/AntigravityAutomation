// 文件用途：CodeBuddy CN 额度重置自动重试监控的独立配置模型 CodeBuddyMonitorConfig。
// 设计说明：
//   * 本配置与主界面 appsettings.json 完全隔离，持久化到程序目录下独立的 codebuddy-monitor.json，
//     避免主界面"保存配置"整体覆写 appsettings.json 时把 CodeBuddy 配置冲掉，也满足"监控逻辑不与其他监控融合"的要求。
//   * 检测策略：CodeBuddy CN（VS Code 内核）在出现 5 小时额度限制时，会在各窗口的 renderer.log 中写入
//     "You have exceeded the 5-hour usage quota. It will reset at 2026-10-11 14:47:41 +0800 CST" 之类的错误行，
//     日志路径为 &lt;用户数据目录&gt;\logs\&lt;会话时间戳&gt;\window&lt;N&gt;\renderer.log。监控服务尾随读取这些日志即可零侵入获知
//     触发时间与重置时间，无需以调试端口重启 IDE。
//   * 执行策略：到达重置时间后，通过 UI Automation 在所有 CodeBuddy 窗口中定位"请求过于频繁"弹框里的"重试"按钮，
//     把对应窗口调到前台并用物理鼠标点击，然后恢复原前台窗口、鼠标位置与窗口最小化状态（恢复现场）。

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AntigravityAutomation.Models;

/// <summary>
/// 重试按钮的点击方式。
/// </summary>
public enum CodeBuddyClickMode
{
    /// <summary>
    /// 调到前台后使用物理鼠标点击按钮中心（失败时自动回退为 UIA Invoke）。
    /// </summary>
    PhysicalMouse,

    /// <summary>
    /// 直接调用 UI Automation InvokePattern（不移动鼠标，仍会把窗口调到前台）。
    /// </summary>
    UiaInvoke
}

/// <summary>
/// CodeBuddy CN 监控配置。
/// </summary>
public sealed class CodeBuddyMonitorConfig
{
    /// <summary>
    /// 独立配置文件名（位于程序目录）。
    /// </summary>
    public const string ConfigFileName = "codebuddy-monitor.json";

    private static readonly JsonSerializerOptions s_jsonOptions = new()
    {
        WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>
    /// CodeBuddy CN 可执行文件路径（用于识别属于 CodeBuddy 的顶层窗口，支持多开的多个窗口）。
    /// </summary>
    public string ExePath { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Programs", "CodeBuddy CN", "CodeBuddy CN.exe");

    /// <summary>
    /// 用户数据目录列表（每个目录下有 logs 子目录）。默认 %APPDATA%\CodeBuddy CN；
    /// 若以 --user-data-dir 多开了多个独立实例，在此追加对应目录即可同时监控。
    /// </summary>
    public List<string> UserDataDirs { get; set; } = new()
    {
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "CodeBuddy CN")
    };

    /// <summary>
    /// 日志文件名通配（位于 logs\&lt;会话&gt;\window&lt;N&gt;\ 下）。
    /// </summary>
    public string LogFilePattern { get; set; } = "renderer*.log";

    /// <summary>
    /// 日志命中关键词（任一命中即视为触发额度限制，不区分大小写）。
    /// </summary>
    public List<string> DetectKeywords { get; set; } = new()
    {
        "exceeded the 5-hour usage quota"
    };

    /// <summary>
    /// 从命中行中提取重置时间的正则。第 1 组为 "yyyy-MM-dd HH:mm:ss"，第 2 组（可选）为时区偏移如 +0800。
    /// </summary>
    public string ResetTimeRegex { get; set; } =
        @"reset at (\d{4}-\d{2}-\d{2}[ T]\d{2}:\d{2}:\d{2})(?:\s*([+-]\d{2}:?\d{2}))?";

    /// <summary>
    /// 命中关键词但未能解析出重置时间时的兜底等待（分钟）。
    /// </summary>
    public int FallbackRetryMinutes { get; set; } = 10;

    /// <summary>
    /// 到达重置时间后再额外等待的秒数（防止本地与服务器时钟误差导致过早重试）。
    /// </summary>
    public int DelayAfterResetSeconds { get; set; } = 60;

    /// <summary>
    /// 日志扫描间隔（秒）。
    /// </summary>
    public int ScanIntervalSeconds { get; set; } = 5;

    /// <summary>
    /// 弹框标题文字（UIA 精确匹配，用于确认弹框所在窗口并选取最近的重试按钮）。
    /// </summary>
    public string DialogTitleText { get; set; } = "请求过于频繁，请稍后再试";

    /// <summary>
    /// 重试按钮文字。
    /// </summary>
    public string RetryButtonText { get; set; } = "重试";

    /// <summary>
    /// 严格模式：只点击与弹框标题同时出现的重试按钮；关闭时若窗口内仅有一个重试按钮也会点击。
    /// </summary>
    public bool StrictDialogMatch { get; set; } = false;

    /// <summary>
    /// 点击方式。
    /// </summary>
    public CodeBuddyClickMode ClickMode { get; set; } = CodeBuddyClickMode.PhysicalMouse;

    /// <summary>
    /// 执行完成后是否恢复现场（原前台窗口、鼠标位置、CodeBuddy 窗口原最小化状态）。
    /// </summary>
    public bool RestoreScene { get; set; } = true;

    /// <summary>
    /// 执行前等待用户键鼠空闲的秒数（避免与正在打字的用户抢焦点）。0 表示不等待。
    /// </summary>
    public int WaitUserIdleSeconds { get; set; } = 3;

    /// <summary>
    /// 等待用户空闲的最长时间（秒），超时后强制执行。
    /// </summary>
    public int MaxIdleWaitSeconds { get; set; } = 120;

    /// <summary>
    /// 未找到重试按钮时的再次尝试次数。
    /// </summary>
    public int MaxAttempts { get; set; } = 3;

    /// <summary>
    /// 两次尝试之间的间隔（秒）。
    /// </summary>
    public int AttemptIntervalSeconds { get; set; } = 30;

    /// <summary>
    /// UIA 周期巡检间隔（分钟）。0 表示关闭。开启后即使日志未命中，只要窗口里出现弹框也会安排兜底重试。
    /// </summary>
    public int UiaPatrolMinutes { get; set; } = 0;

    /// <summary>
    /// 执行重试时是否发送系统托盘通知。
    /// </summary>
    public bool NotifyOnAction { get; set; } = true;

    /// <summary>
    /// 程序启动后是否自动开启 CodeBuddy 监控。
    /// </summary>
    public bool AutoStartOnLaunch { get; set; } = false;

    /// <summary>
    /// 配置文件完整路径。
    /// </summary>
    public static string ConfigFilePath => Path.Combine(AppContext.BaseDirectory, ConfigFileName);

    /// <summary>
    /// 从独立配置文件加载；文件不存在或损坏时返回默认配置。
    /// </summary>
    public static CodeBuddyMonitorConfig Load()
    {
        try
        {
            if (File.Exists(ConfigFilePath))
            {
                var json = File.ReadAllText(ConfigFilePath);
                var cfg = JsonSerializer.Deserialize<CodeBuddyMonitorConfig>(json, s_jsonOptions);
                if (cfg != null)
                {
                    cfg.Normalize();
                    return cfg;
                }
            }
        }
        catch
        {
            // 配置损坏时回退默认值，不阻断启动。
        }

        return new CodeBuddyMonitorConfig();
    }

    /// <summary>
    /// 保存到独立配置文件。
    /// </summary>
    public void Save()
    {
        Normalize();
        File.WriteAllText(ConfigFilePath, JsonSerializer.Serialize(this, s_jsonOptions));
    }

    /// <summary>
    /// 深拷贝（服务运行时持有快照，避免界面编辑过程中的半成品配置影响运行）。
    /// </summary>
    public CodeBuddyMonitorConfig Clone()
    {
        var json = JsonSerializer.Serialize(this, s_jsonOptions);
        return JsonSerializer.Deserialize<CodeBuddyMonitorConfig>(json, s_jsonOptions) ?? new CodeBuddyMonitorConfig();
    }

    /// <summary>
    /// 规范化数值范围与空列表。
    /// </summary>
    public void Normalize()
    {
        UserDataDirs ??= new List<string>();
        DetectKeywords ??= new List<string>();
        UserDataDirs.RemoveAll(string.IsNullOrWhiteSpace);
        DetectKeywords.RemoveAll(string.IsNullOrWhiteSpace);
        if (string.IsNullOrWhiteSpace(LogFilePattern) ||
            string.Equals(LogFilePattern.Trim(), "renderer.log", StringComparison.OrdinalIgnoreCase))
        {
            LogFilePattern = "renderer*.log";
        }
        if (string.IsNullOrWhiteSpace(RetryButtonText)) RetryButtonText = "重试";
        DialogTitleText ??= string.Empty;
        ResetTimeRegex ??= string.Empty;
        FallbackRetryMinutes = Math.Clamp(FallbackRetryMinutes, 1, 24 * 60);
        DelayAfterResetSeconds = Math.Clamp(DelayAfterResetSeconds, 0, 3600);
        ScanIntervalSeconds = Math.Clamp(ScanIntervalSeconds, 1, 300);
        WaitUserIdleSeconds = Math.Clamp(WaitUserIdleSeconds, 0, 600);
        MaxIdleWaitSeconds = Math.Clamp(MaxIdleWaitSeconds, 0, 3600);
        MaxAttempts = Math.Clamp(MaxAttempts, 1, 20);
        AttemptIntervalSeconds = Math.Clamp(AttemptIntervalSeconds, 5, 600);
        UiaPatrolMinutes = Math.Clamp(UiaPatrolMinutes, 0, 24 * 60);
    }
}
