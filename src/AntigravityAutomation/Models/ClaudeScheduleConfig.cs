using System;
using System.Collections.Generic;
using System.Linq;

namespace AntigravityAutomation.Models;

/// <summary>
/// 定时执行方式枚举。
/// </summary>
public enum ScheduleTimingMode
{
    /// <summary>
    /// 倒计时模式（如 5小时00分钟后执行）。
    /// </summary>
    Countdown,

    /// <summary>
    /// 定点具体时刻（如 2026-09-27 04:30:00 准时执行）。
    /// </summary>
    SpecificTime
}

/// <summary>
/// Claude 终端定时任务配置模型。
/// </summary>
public sealed class ClaudeScheduleConfig
{
    /// <summary>
    /// 目标终端进程 ID。
    /// </summary>
    public int TargetProcessId { get; set; }

    /// <summary>
    /// 目标终端窗口句柄。
    /// </summary>
    public IntPtr TargetHwnd { get; set; }

    /// <summary>
    /// 目标终端显示名称。
    /// </summary>
    public string TargetDisplayName { get; set; } = string.Empty;

    /// <summary>
    /// 监控的目标 AI CLI 工具类型（Claude 或 Kimi Code）。
    /// </summary>
    public TargetCliType TargetCli { get; set; } = TargetCliType.Claude;

    /// <summary>
    /// 目标 CLI 工具友好名称。
    /// </summary>
    public string TargetCliDisplayName => TargetCli == TargetCliType.KimiCode ? "Kimi Code" : "Claude";

    /// <summary>
    /// 定时方式。
    /// </summary>
    public ScheduleTimingMode TimingMode { get; set; } = ScheduleTimingMode.Countdown;

    /// <summary>
    /// 倒计时：小时。默认 5 小时（匹配 5 小时速率限制）。
    /// </summary>
    public int CountdownHours { get; set; } = 5;

    /// <summary>
    /// 倒计时：分钟。
    /// </summary>
    public int CountdownMinutes { get; set; } = 0;

    /// <summary>
    /// 倒计时：秒。
    /// </summary>
    public int CountdownSeconds { get; set; } = 0;

    /// <summary>
    /// 定点时刻目标时间（绝对时间）。
    /// </summary>
    public DateTime SpecificDateTime { get; set; } = DateTime.Now.AddHours(5);

    /// <summary>
    /// 要注入发送的主命令内容（如：继续、/retry 或自定义 Prompt）。
    /// 保留单字段以向后兼容，当配置了多条指令时以 <see cref="CommandList"/> 为准。
    /// </summary>
    public string CommandText { get; set; } = "继续";

    /// <summary>
    /// 到达定时触发时间后要按顺序依次注入的多条指令列表。
    /// 例如先注入 "继续"，间隔数秒后再注入第二条指令。
    /// </summary>
    public List<string> CommandList { get; set; } = new();

    /// <summary>
    /// 多条指令依次注入之间的等待间隔秒数（默认 2 秒，无需重复等待数小时定时周期）。
    /// </summary>
    public int MultiCommandIntervalSeconds { get; set; } = 2;

    /// <summary>
    /// 多阶段链式指令配置列表（第 1 条随主定时触发，第 2..N 条可各自配置独立的 时/分/秒 间隔，如间隔 300 秒或间隔 5 小时续额度）。
    /// </summary>
    public List<ScheduledCommandStage> CommandStages { get; set; } = new();

    /// <summary>
    /// 获取本次定时任务实际需要按序执行的指令阶段序列（优先使用 CommandStages，兼容 CommandList 与 CommandText）。
    /// </summary>
    public IReadOnlyList<ScheduledCommandStage> GetEffectiveStages()
    {
        if (CommandStages is { Count: > 0 })
        {
            var validStages = CommandStages
                .Where(s => s != null && !string.IsNullOrWhiteSpace(s.CommandText))
                .Select((s, idx) => new ScheduledCommandStage
                {
                    StageIndex = idx + 1,
                    CommandText = s.CommandText.Trim(),
                    DelayHours = Math.Max(0, s.DelayHours),
                    DelayMinutes = Math.Max(0, s.DelayMinutes),
                    DelaySeconds = Math.Max(0, s.DelaySeconds)
                })
                .ToList();

            if (validStages.Count > 0)
            {
                return validStages;
            }
        }

        var commands = GetEffectiveCommands();
        var fallbackInterval = Math.Clamp(MultiCommandIntervalSeconds, 1, 300);
        return commands
            .Select((cmd, idx) => new ScheduledCommandStage
            {
                StageIndex = idx + 1,
                CommandText = cmd,
                DelayHours = 0,
                DelayMinutes = 0,
                DelaySeconds = idx == 0 ? 0 : fallbackInterval
            })
            .ToList();
    }

    /// <summary>
    /// 获取本次定时任务实际需要按序执行的指令序列（过滤空白项，若列表为空则回退至 CommandText）。
    /// </summary>
    public IReadOnlyList<string> GetEffectiveCommands()
    {
        if (CommandStages is { Count: > 0 })
        {
            var stageCmds = CommandStages
                .Where(s => s != null && !string.IsNullOrWhiteSpace(s.CommandText))
                .Select(s => s.CommandText.Trim())
                .ToList();
            if (stageCmds.Count > 0)
            {
                return stageCmds;
            }
        }

        if (CommandList is { Count: > 0 })
        {
            var valid = CommandList
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Select(c => c.Trim())
                .ToList();
            if (valid.Count > 0)
            {
                return valid;
            }
        }

        return new[] { CommandText ?? string.Empty };
    }

    /// <summary>
    /// 注入完成后是否自动按下回车键 (Enter)。默认 true。
    /// </summary>
    public bool AutoPressEnter { get; set; } = true;

    /// <summary>
    /// 启动定时后是否自动最小化至系统托盘。默认 true。
    /// </summary>
    public bool MinimizeToTray { get; set; } = true;

    /// <summary>
    /// 计算该配置的目标触发时间。
    /// </summary>
    public DateTime CalculateTargetTime()
    {
        if (TimingMode == ScheduleTimingMode.SpecificTime)
        {
            return SpecificDateTime;
        }

        var duration = new TimeSpan(CountdownHours, CountdownMinutes, CountdownSeconds);
        if (duration <= TimeSpan.Zero)
        {
            duration = TimeSpan.FromSeconds(5); // 兜底避免负数或零
        }
        return DateTime.Now.Add(duration);
    }
}

/// <summary>
/// 定时调度中的单阶段指令配置（支持第 2..N 条后续指令各自设置独立的等待间隔：时/分/秒）。
/// </summary>
public sealed class ScheduledCommandStage
{
    /// <summary>
    /// 阶段序号（从 1 开始：1 表示首条触发指令，2..N 表示后续链式续接指令）。
    /// </summary>
    public int StageIndex { get; set; } = 1;

    /// <summary>
    /// 本阶段要向终端注入的指令内容（如 "继续" 或具体任务 Prompt）。
    /// </summary>
    public string CommandText { get; set; } = string.Empty;

    /// <summary>
    /// 距上一条指令执行完成后的等待间隔：小时（仅对第 2..N 条指令生效；如设为 5 小时以续接下一轮额度）。
    /// </summary>
    public int DelayHours { get; set; } = 0;

    /// <summary>
    /// 距上一条指令执行完成后的等待间隔：分钟（仅对第 2..N 条指令生效）。
    /// </summary>
    public int DelayMinutes { get; set; } = 0;

    /// <summary>
    /// 距上一条指令执行完成后的等待间隔：秒（仅对第 2..N 条指令生效；支持直接填如 300 秒或 2 秒）。
    /// </summary>
    public int DelaySeconds { get; set; } = 2;

    /// <summary>
    /// 计算本阶段距上一条指令完成后的实际等待时长（最小兜底 1 秒）。
    /// </summary>
    public TimeSpan GetEffectiveDelay()
    {
        var totalSeconds = (long)Math.Max(0, DelayHours) * 3600L
                         + (long)Math.Max(0, DelayMinutes) * 60L
                         + (long)Math.Max(0, DelaySeconds);
        if (totalSeconds <= 0)
        {
            totalSeconds = 1;
        }
        return TimeSpan.FromSeconds(totalSeconds);
    }

    /// <summary>
    /// 格式化展示等待间隔描述（如 "2秒"、"5分00秒 (共300秒)"、"5小时00分00秒"）。
    /// </summary>
    public string FormatDelaySummary()
    {
        return FormatDelaySummary(DelayHours, DelayMinutes, DelaySeconds);
    }

    /// <summary>
    /// 静态格式化等待间隔描述。
    /// </summary>
    public static string FormatDelaySummary(int hours, int minutes, int seconds)
    {
        var totalSec = (long)Math.Max(0, hours) * 3600L
                     + (long)Math.Max(0, minutes) * 60L
                     + (long)Math.Max(0, seconds);
        if (totalSec <= 0)
        {
            totalSec = 1;
        }

        var span = TimeSpan.FromSeconds(totalSec);
        if (totalSec < 60)
        {
            return $"{totalSec}秒";
        }
        if (span.TotalHours < 1)
        {
            return span.Seconds == 0
                ? $"{(int)span.TotalMinutes}分钟 ({totalSec}秒)"
                : $"{(int)span.TotalMinutes}分{span.Seconds:D2}秒 ({totalSec}秒)";
        }

        var totalHours = (int)span.TotalHours;
        if (span.Minutes == 0 && span.Seconds == 0)
        {
            return $"{totalHours}小时";
        }
        if (span.Seconds == 0)
        {
            return $"{totalHours}小时{span.Minutes:D2}分";
        }
        return $"{totalHours}小时{span.Minutes:D2}分{span.Seconds:D2}秒";
    }
}
