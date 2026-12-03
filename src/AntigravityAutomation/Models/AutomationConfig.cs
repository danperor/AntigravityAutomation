// 文件用途：自动化流程配置模型 AutomationConfig。
// 描述一次 Antigravity 系应用自动化操作所需的全部可调参数，包括应用路径、监控目标列表、
// 交互消息按钮文字等。该模型由 appsettings.json 反序列化填充，
// 也可由 WPF 界面双向绑定后实时修改。所有公共属性采用 PascalCase 命名。

using System;
using System.Collections.Generic;

namespace AntigravityAutomation.Models;

/// <summary>
/// 自动化流程配置。承载 Antigravity 系 Electron 应用自动化交互所需的参数。
/// </summary>
public sealed class AutomationConfig
{
    /// <summary>
    /// Antigravity IDE 可执行文件绝对路径。
    /// 保留用途：界面元素探索服务启动临时实例时使用；监控流程本身不启动应用，
    /// 仅通过 <see cref="Targets"/> 中各目标的用户数据目录发现 CDP 调试端口。
    /// </summary>
    public string AppExecutablePath { get; set; } =
        @"C:\Users\peng\AppData\Local\Programs\antigravity\Antigravity.exe";

    /// <summary>
    /// 默认的目标交互行匹配短语（支持使用分号 ; 或换行分隔多个短语）。
    /// </summary>
    public const string DefaultYesAllowButtonText = "Yes, allow this time; yes,allow this time";

    /// <summary>
    /// 目标交互行文本（匹配时忽略大小写及逗号前后空白，支持用 ; / | / 换行分隔多个短语）。
    /// 默认 "Yes, allow this time; yes,allow this time"。
    /// 当界面出现包含任一短语的交互项时，将自动选中并确认。
    /// </summary>
    public string YesAllowButtonText { get; set; } = DefaultYesAllowButtonText;

    /// <summary>
    /// 解析目标交互行短语列表（按 ;、；、| 或换行分隔，绝不按逗号分隔）。
    /// 若输入为空或不包含有效短语，则回退至 <see cref="DefaultYesAllowButtonText"/>。
    /// </summary>
    public static string[] ParseTargetTexts(string? rawText)
    {
        var source = string.IsNullOrWhiteSpace(rawText)
            ? DefaultYesAllowButtonText
            : rawText;

        var parts = source.Split(
            new[] { ';', '；', '|', '\r', '\n' },
            StringSplitOptions.RemoveEmptyEntries);

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var part in parts)
        {
            var trimmed = part.Trim();
            if (!string.IsNullOrEmpty(trimmed) && seen.Add(trimmed))
            {
                result.Add(trimmed);
            }
        }

        if (result.Count == 0)
        {
            return new[] { "Yes, allow this time", "yes,allow this time" };
        }

        return result.ToArray();
    }

    /// <summary>
    /// 监控目标列表。每个目标对应一个 Antigravity 系 Electron 应用实例，
    /// 监控服务为每个 <see cref="AppTargetProfile.Enabled"/> 为 true 的目标
    /// 启动独立的 CDP 连接与监控循环，并行守护。
    /// 默认为内置双目标（Antigravity 与 Antigravity IDE，均启用）。
    /// </summary>
    public List<AppTargetProfile> Targets { get; set; } = AppTargetProfile.CreateDefaults();

    /// <summary>
    /// 是否开启侧边栏多任务后台调度。若为 true，当后台任务出现待审批/关注指示灯（attention-dot）时，
    /// 自动切换到该任务进行审批，并在处理完成后自动切回原工作会话。默认 true。
    /// </summary>
    public bool EnableBackgroundScheduler { get; set; } = true;

    /// <summary>
    /// 用户输入避让总开关。若为 true，自动切换会话（切入后台任务/切回原会话）与 Enter 兜底确认
    /// 会先等待用户键鼠空闲达 <see cref="UserInputIdleSeconds"/> 秒且不在输入法组词中才执行，
    /// 用户正在打字时绝不自动切换、绝不打断输入。默认 true。
    /// </summary>
    public bool SuspendSwitchWhileTyping { get; set; } = true;

    /// <summary>
    /// 用户输入空闲阈值（秒）：距最后一次键盘/鼠标输入达到该时长后才允许自动切换。
    /// 仅当 <see cref="SuspendSwitchWhileTyping"/> 为 true 时生效。默认 5 秒。
    /// </summary>
    public double UserInputIdleSeconds { get; set; } = 5;

    /// <summary>
    /// 遇到高危敏感命令被拦截阻塞时，是否发送系统 Toast 通知提醒。默认 true。
    /// </summary>
    public bool EnableBlockedNotification { get; set; } = true;

    /// <summary>
    /// 敏感高危命令黑名单列表。若审批卡片正文包含以下任意关键词或模式（忽略大小写），
    /// 则跳过自动批准，交由人工确认，防止误执行破坏性指令。
    /// （注意：format 针对磁盘格式化高危操作，代码/工具格式化如 dotnet format、npm run format、Format-Table 等已智能放行）。
    /// </summary>
    public List<string> BlockedCommands { get; set; } = new()
    {
        "git rm", "git remove",
        "rm ", "rmdir",
        "del ", "erase ",
        "drop database", "drop table",
        "truncate table",
        "format ", "mkfs", "fdisk", "dd if="
    };
}
