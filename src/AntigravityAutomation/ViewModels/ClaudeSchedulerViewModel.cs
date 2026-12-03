using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Reactive;
using System.Threading.Tasks;
using System.Windows;
using AntigravityAutomation.Models;
using AntigravityAutomation.Services;
using ReactiveUI;

namespace AntigravityAutomation.ViewModels;

/// <summary>
/// CLI 终端定时调度与智能审批子窗口 ViewModel。
/// 支持 Claude 与 Kimi Code 的速率限制定时唤醒，以及 Kimi CLI 选项打断的实时自动应答与一键审批。
/// </summary>
public sealed class ClaudeSchedulerViewModel : ReactiveObject
{
    private readonly ITerminalFinderService _terminalFinder;
    private readonly IClaudeSchedulerService _schedulerService;
    private readonly ITrayService _trayService;
    private readonly IKimiTerminalWatcherService _kimiWatcher;
    private readonly IClaudeCodeWatcherService _claudeWatcher;

    private TerminalProcessInfo? _selectedTerminal;
    private TargetCliType _selectedCliType = TargetCliType.KimiCode; // 默认倾向 Kimi Code 或当前工具
    private bool _enableKimiAutoWatch = true; // 默认开启 Kimi 终端打断自动守护
    private bool _enableClaudeAutoWatch = true; // 默认开启 Claude Code 终端阻断自动守护
    private bool _isCountdownMode = true;
    private bool _isSpecificTimeMode;
    private int _countdownHours = 5;
    private int _countdownMinutes = 0;
    private int _countdownSeconds = 0;
    private static DateTime GetDefaultTargetTime() => DateTime.Now.AddHours(5);
    private DateTime _specificDate = GetDefaultTargetTime().Date;
    private int _specificHour = GetDefaultTargetTime().Hour;
    private int _specificMinute = GetDefaultTargetTime().Minute;
    private string _commandText = "继续";
    private int _multiCommandIntervalSeconds = 2;
    private ScheduledCommandItem? _activeCommandItem;
    private bool _autoPressEnter = true;
    private bool _minimizeToTray = true;
    private bool _isRunning;
    private string _remainingTimeString = "05:00:00";
    private string _statusMessage = "就绪，等待设置定时任务";
    private string _kimiWatcherStatus = "就绪，可随时一键执行或开启自动监控";
    private string _claudeWatcherStatus = "就绪，可随时开启自动监控或一键批准";
    private string _lastClaudeInterceptedCommand = "（暂无阻断记录）";

    public ObservableCollection<TerminalProcessInfo> TerminalProcesses { get; } = new();
    public ObservableCollection<ScheduledCommandItem> CommandItems { get; } = new();

    private TerminalProcessInfo? _lastKimiTerminal;
    private TerminalProcessInfo? _lastClaudeTerminal;

    /// <summary>
    /// 当前选中的目标 AI CLI 工具（Claude 或 Kimi Code）。
    /// </summary>
    public TargetCliType SelectedCliType
    {
        get => _selectedCliType;
        set
        {
            this.RaiseAndSetIfChanged(ref _selectedCliType, value);
            this.RaisePropertyChanged(nameof(IsClaudeTarget));
            this.RaisePropertyChanged(nameof(IsKimiTarget));
            RefreshTerminals();

            // 切换 CLI 选项卡绝不打断在后台运行的 Kimi/Claude 审批守护。
            // 实时通知 UI 重新计算各状态展示。
            this.RaisePropertyChanged(nameof(IsKimiWatching));
            this.RaisePropertyChanged(nameof(IsKimiNotWatching));
            this.RaisePropertyChanged(nameof(EnableKimiAutoWatch));
            this.RaisePropertyChanged(nameof(IsClaudeWatching));
            this.RaisePropertyChanged(nameof(IsClaudeNotWatching));
            this.RaisePropertyChanged(nameof(EnableClaudeAutoWatch));
            this.RaisePropertyChanged(nameof(ClaudeWatcherStatus));
            this.RaisePropertyChanged(nameof(LastClaudeInterceptedCommand));
        }
    }

    public bool IsClaudeTarget
    {
        get => _selectedCliType == TargetCliType.Claude;
        set
        {
            if (value && _selectedCliType != TargetCliType.Claude)
            {
                SelectedCliType = TargetCliType.Claude;
            }
        }
    }

    public bool IsKimiTarget
    {
        get => _selectedCliType == TargetCliType.KimiCode;
        set
        {
            if (value && _selectedCliType != TargetCliType.KimiCode)
            {
                SelectedCliType = TargetCliType.KimiCode;
            }
        }
    }

    public TerminalProcessInfo? SelectedTerminal
    {
        get => _selectedTerminal;
        set
        {
            this.RaiseAndSetIfChanged(ref _selectedTerminal, value);
            this.RaisePropertyChanged(nameof(IsKimiWatching));
            this.RaisePropertyChanged(nameof(IsKimiNotWatching));
            this.RaisePropertyChanged(nameof(IsClaudeWatching));
            this.RaisePropertyChanged(nameof(IsClaudeNotWatching));

            if (value != null)
            {
                if (IsKimiTarget)
                {
                    _lastKimiTerminal = value;
                }
                else
                {
                    _lastClaudeTerminal = value;
                }
            }

            // 仅在用户手动切换了下拉框终端、且守护正在运行时，才平滑迁移守护目标
            if (IsKimiTarget && _kimiWatcher.IsWatching && value != null)
            {
                _kimiWatcher.StartWatching(value);
            }
            else if (IsClaudeTarget && _claudeWatcher.IsWatching && value != null)
            {
                _claudeWatcher.StartWatching(value);
            }
        }
    }

    #region Kimi 智能审批与打断应答属性

    public bool IsKimiOption2Selected
    {
        get => _kimiWatcher.SelectedOption == KimiApprovalOption.ApproveForSession;
        set
        {
            if (value)
            {
                _kimiWatcher.SelectedOption = KimiApprovalOption.ApproveForSession;
                this.RaisePropertyChanged(nameof(IsKimiOption2Selected));
                this.RaisePropertyChanged(nameof(IsKimiOption1Selected));
            }
        }
    }

    public bool IsKimiOption1Selected
    {
        get => _kimiWatcher.SelectedOption == KimiApprovalOption.ApproveOnce;
        set
        {
            if (value)
            {
                _kimiWatcher.SelectedOption = KimiApprovalOption.ApproveOnce;
                this.RaisePropertyChanged(nameof(IsKimiOption2Selected));
                this.RaisePropertyChanged(nameof(IsKimiOption1Selected));
            }
        }
    }

    public bool RestorePreviousFocus
    {
        get => _kimiWatcher.RestorePreviousFocus;
        set
        {
            _kimiWatcher.RestorePreviousFocus = value;
            this.RaisePropertyChanged(nameof(RestorePreviousFocus));
        }
    }

    public bool IsKimiWatching => _kimiWatcher.IsWatching;
    public bool IsKimiNotWatching => !_kimiWatcher.IsWatching;

    public bool EnableKimiAutoWatch
    {
        get => _enableKimiAutoWatch;
        set
        {
            this.RaiseAndSetIfChanged(ref _enableKimiAutoWatch, value);
            if (value)
            {
                if (SelectedTerminal != null)
                {
                    _kimiWatcher.StartWatching(SelectedTerminal);
                }
                else
                {
                    RefreshTerminals();
                    if (SelectedTerminal != null)
                    {
                        _kimiWatcher.StartWatching(SelectedTerminal);
                    }
                }
            }
            else
            {
                _kimiWatcher.StopWatching();
            }
            this.RaisePropertyChanged(nameof(IsKimiWatching));
        }
    }

    public string KimiWatcherStatus
    {
        get => _kimiWatcherStatus;
        private set => this.RaiseAndSetIfChanged(ref _kimiWatcherStatus, value);
    }

    #endregion

    #region Claude Code 智能审批与阻断应答属性

    public bool IsClaudeWatching => _claudeWatcher.IsWatching;
    public bool IsClaudeNotWatching => !_claudeWatcher.IsWatching;

    public bool EnableClaudeAutoWatch
    {
        get => _enableClaudeAutoWatch;
        set
        {
            this.RaiseAndSetIfChanged(ref _enableClaudeAutoWatch, value);
            if (value)
            {
                if (SelectedTerminal != null)
                {
                    _claudeWatcher.StartWatching(SelectedTerminal);
                }
                else
                {
                    RefreshTerminals();
                    if (SelectedTerminal != null)
                    {
                        _claudeWatcher.StartWatching(SelectedTerminal);
                    }
                }
            }
            else
            {
                _claudeWatcher.StopWatching();
            }
            this.RaisePropertyChanged(nameof(IsClaudeWatching));
            this.RaisePropertyChanged(nameof(IsClaudeNotWatching));
        }
    }

    public string ClaudeWatcherStatus
    {
        get => _claudeWatcherStatus;
        private set => this.RaiseAndSetIfChanged(ref _claudeWatcherStatus, value);
    }

    public string LastClaudeInterceptedCommand
    {
        get => _lastClaudeInterceptedCommand;
        private set => this.RaiseAndSetIfChanged(ref _lastClaudeInterceptedCommand, value);
    }

    public bool EnableClaudeStallWakeup
    {
        get => _claudeWatcher.EnableStallAutoWakeup;
        set
        {
            _claudeWatcher.EnableStallAutoWakeup = value;
            this.RaisePropertyChanged(nameof(EnableClaudeStallWakeup));
        }
    }

    public int ClaudeStallTimeoutSeconds
    {
        get => _claudeWatcher.StallTimeoutSeconds;
        set
        {
            var clamped = Math.Clamp(value, 5, 120);
            _claudeWatcher.StallTimeoutSeconds = clamped;
            this.RaisePropertyChanged(nameof(ClaudeStallTimeoutSeconds));
        }
    }

    #endregion

    #region 定时模式属性

    public bool IsCountdownMode
    {
        get => _isCountdownMode;
        set
        {
            if (_isCountdownMode == value) return;
            this.RaiseAndSetIfChanged(ref _isCountdownMode, value);
            if (value && _isSpecificTimeMode)
            {
                IsSpecificTimeMode = false;
            }
            UpdateStaticRemainingTimeIfIdle();
        }
    }

    public bool IsSpecificTimeMode
    {
        get => _isSpecificTimeMode;
        set
        {
            if (_isSpecificTimeMode == value) return;
            this.RaiseAndSetIfChanged(ref _isSpecificTimeMode, value);
            if (value)
            {
                if (_isCountdownMode)
                {
                    IsCountdownMode = false;
                }
                this.RaisePropertyChanged(nameof(SpecificTimePreview));
            }
        }
    }

    public int CountdownHours
    {
        get => _countdownHours;
        set
        {
            this.RaiseAndSetIfChanged(ref _countdownHours, Math.Max(0, value));
            UpdateStaticRemainingTimeIfIdle();
        }
    }

    public int CountdownMinutes
    {
        get => _countdownMinutes;
        set
        {
            this.RaiseAndSetIfChanged(ref _countdownMinutes, Math.Clamp(value, 0, 59));
            UpdateStaticRemainingTimeIfIdle();
        }
    }

    public int CountdownSeconds
    {
        get => _countdownSeconds;
        set
        {
            this.RaiseAndSetIfChanged(ref _countdownSeconds, Math.Clamp(value, 0, 59));
            UpdateStaticRemainingTimeIfIdle();
        }
    }

    private void UpdateStaticRemainingTimeIfIdle()
    {
        if (!IsRunning && IsCountdownMode)
        {
            RemainingTimeString = $"{CountdownHours:D2}:{CountdownMinutes:D2}:{CountdownSeconds:D2}";
        }
        this.RaisePropertyChanged(nameof(MultiCommandHintText));
    }

    public DateTime SpecificDate
    {
        get => _specificDate;
        set
        {
            this.RaiseAndSetIfChanged(ref _specificDate, value);
            this.RaisePropertyChanged(nameof(SpecificTimePreview));
            this.RaisePropertyChanged(nameof(MultiCommandHintText));
        }
    }

    public int SpecificHour
    {
        get => _specificHour;
        set
        {
            this.RaiseAndSetIfChanged(ref _specificHour, Math.Clamp(value, 0, 23));
            this.RaisePropertyChanged(nameof(SpecificTimePreview));
            this.RaisePropertyChanged(nameof(MultiCommandHintText));
        }
    }

    public int SpecificMinute
    {
        get => _specificMinute;
        set
        {
            this.RaiseAndSetIfChanged(ref _specificMinute, Math.Clamp(value, 0, 59));
            this.RaisePropertyChanged(nameof(SpecificTimePreview));
            this.RaisePropertyChanged(nameof(MultiCommandHintText));
        }
    }

    public string SpecificTimePreview
    {
        get
        {
            var target = new DateTime(SpecificDate.Year, SpecificDate.Month, SpecificDate.Day, SpecificHour, SpecificMinute, 0);
            while (target <= DateTime.Now)
            {
                target = target.AddDays(1);
            }
            var span = target - DateTime.Now;
            var days = span.Days > 0 ? $"{span.Days} 天 " : "";
            return $"预计将在 {days}{span.Hours} 小时 {span.Minutes} 分钟后执行 (目标时刻: {target:yyyy-MM-dd HH:mm})";
        }
    }

    public string CommandText
    {
        get => CommandItems.Count > 0 ? CommandItems[0].Text : _commandText;
        set
        {
            this.RaiseAndSetIfChanged(ref _commandText, value);
            if (CommandItems.Count > 0 && CommandItems[0].Text != value)
            {
                CommandItems[0].Text = value;
            }
        }
    }

    /// <summary>
    /// 当前聚焦或最近编辑的指令条目（点击预设胶囊时写入该条目）。
    /// </summary>
    public ScheduledCommandItem? ActiveCommandItem
    {
        get => _activeCommandItem;
        set => this.RaiseAndSetIfChanged(ref _activeCommandItem, value);
    }

    /// <summary>
    /// 多条指令连续注入时的间隔秒数（默认 2 秒）。
    /// </summary>
    public int MultiCommandIntervalSeconds
    {
        get => _multiCommandIntervalSeconds;
        set
        {
            var clamped = Math.Clamp(value, 1, 300);
            this.RaiseAndSetIfChanged(ref _multiCommandIntervalSeconds, clamped);
            this.RaisePropertyChanged(nameof(MultiCommandHintText));
        }
    }

    /// <summary>
    /// 是否配置了多条指令（> 1 条）。
    /// </summary>
    public bool HasMultipleCommands => CommandItems.Count > 1;

    /// <summary>
    /// 多阶段链式执行计划的实时时间轴说明文案。
    /// </summary>
    public string MultiCommandHintText
    {
        get
        {
            if (CommandItems.Count <= 1)
            {
                return string.Empty;
            }

            var sb = new System.Text.StringBuilder();
            sb.Append($"📋 Quartz.NET 链式续接执行计划（共 {CommandItems.Count} 个阶段，支持失火补偿防漏触发）：");
            for (int i = 0; i < CommandItems.Count; i++)
            {
                var item = CommandItems[i];
                var cmdPreview = string.IsNullOrWhiteSpace(item.Text) ? "(未填写指令)" : item.Text.Trim();
                if (cmdPreview.Length > 30)
                {
                    cmdPreview = cmdPreview[..27] + "...";
                }

                sb.AppendLine();
                if (i == 0)
                {
                    string firstMode;
                    if (IsCountdownMode)
                    {
                        firstMode = $"倒计时 {CountdownHours}时{CountdownMinutes:D2}分{CountdownSeconds:D2}秒 后";
                    }
                    else
                    {
                        var target = new DateTime(SpecificDate.Year, SpecificDate.Month, SpecificDate.Day, SpecificHour, SpecificMinute, 0);
                        while (target <= DateTime.Now)
                        {
                            target = target.AddDays(1);
                        }
                        firstMode = $"定点 {target:MM-dd HH:mm} 准时";
                    }
                    sb.Append($"  ① [指令 1 · 首条触发] {firstMode}执行 → 注入 \"{cmdPreview}\"");
                }
                else
                {
                    var delayDesc = ScheduledCommandStage.FormatDelaySummary(item.DelayHours, item.DelayMinutes, item.DelaySeconds);
                    var numCircle = (i + 1) switch
                    {
                        2 => "②",
                        3 => "③",
                        4 => "④",
                        5 => "⑤",
                        6 => "⑥",
                        7 => "⑦",
                        8 => "⑧",
                        9 => "⑨",
                        10 => "⑩",
                        _ => $"({i + 1})"
                    };
                    sb.Append($"  {numCircle} [指令 {i + 1} · 续接阶段] 第 {i} 条完成后间隔 {delayDesc} → 注入 \"{cmdPreview}\"");
                }
            }
            return sb.ToString();
        }
    }

    public bool AutoPressEnter
    {
        get => _autoPressEnter;
        set => this.RaiseAndSetIfChanged(ref _autoPressEnter, value);
    }

    public bool MinimizeToTray
    {
        get => _minimizeToTray;
        set => this.RaiseAndSetIfChanged(ref _minimizeToTray, value);
    }

    public bool IsRunning
    {
        get => _isRunning;
        private set
        {
            this.RaiseAndSetIfChanged(ref _isRunning, value);
            this.RaisePropertyChanged(nameof(IsNotRunning));
        }
    }

    public bool IsNotRunning => !IsRunning;

    public string RemainingTimeString
    {
        get => _remainingTimeString;
        private set => this.RaiseAndSetIfChanged(ref _remainingTimeString, value);
    }

    public string StatusMessage
    {
        get => _statusMessage;
        private set => this.RaiseAndSetIfChanged(ref _statusMessage, value);
    }

    #endregion

    #region 命令定义

    public ReactiveCommand<Unit, Unit> RefreshTerminalsCommand { get; }
    public ReactiveCommand<Unit, Unit> FlashTargetCommand { get; }
    public ReactiveCommand<Unit, Unit> StartScheduleCommand { get; }
    public ReactiveCommand<Unit, Unit> CancelScheduleCommand { get; }
    public ReactiveCommand<Unit, Unit> AddCommandItemCommand { get; }
    public ReactiveCommand<Unit, Unit> AddQuotaRenewalCommandItemCommand { get; }
    public ReactiveCommand<ScheduledCommandItem, Unit> RemoveCommandItemCommand { get; }

    // Kimi 自动守护总开关命令
    public ReactiveCommand<Unit, Unit> ToggleKimiWatchingCommand { get; }

    // Kimi 快捷审批命令
    public ReactiveCommand<Unit, Unit> QuickApproveOption2Command { get; }
    public ReactiveCommand<Unit, Unit> QuickApproveOption1Command { get; }

    // Claude 自动守护总开关命令
    public ReactiveCommand<Unit, Unit> ToggleClaudeWatchingCommand { get; }

    // Claude 手动应急审批命令（选项 1: Yes）
    public ReactiveCommand<Unit, Unit> QuickApproveClaudeYesCommand { get; }

    // Claude 手动回车唤醒命令（Enter）
    public ReactiveCommand<Unit, Unit> SendClaudeEnterWakeupCommand { get; }

    public Action? RequestCloseWindow { get; set; }

    #endregion

    public ClaudeSchedulerViewModel(
        ITerminalFinderService terminalFinder,
        IClaudeSchedulerService schedulerService,
        ITrayService trayService,
        IKimiTerminalWatcherService kimiWatcher,
        IClaudeCodeWatcherService claudeWatcher)
    {
        _terminalFinder = terminalFinder ?? throw new ArgumentNullException(nameof(terminalFinder));
        _schedulerService = schedulerService ?? throw new ArgumentNullException(nameof(schedulerService));
        _trayService = trayService ?? throw new ArgumentNullException(nameof(trayService));
        _kimiWatcher = kimiWatcher ?? throw new ArgumentNullException(nameof(kimiWatcher));
        _claudeWatcher = claudeWatcher ?? throw new ArgumentNullException(nameof(claudeWatcher));

        // 订阅定时调度器状态
        _schedulerService.CountdownTick += (s, remaining) =>
        {
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                if (!IsRunning || !_schedulerService.IsRunning)
                {
                    return;
                }

                var remStr = $"{(int)Math.Max(0, remaining.TotalHours):D2}:{Math.Max(0, remaining.Minutes):D2}:{Math.Max(0, remaining.Seconds):D2}";
                RemainingTimeString = _schedulerService.TotalStagesCount > 1
                    ? $"阶段 {_schedulerService.CurrentStageIndex}/{_schedulerService.TotalStagesCount} · {remStr}"
                    : remStr;
            });
        };

        _schedulerService.StatusChanged += (s, status) =>
        {
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                StatusMessage = status;
                IsRunning = _schedulerService.IsRunning;
                if (!IsRunning)
                {
                    UpdateStaticRemainingTimeIfIdle();
                }
            });
        };

        _schedulerService.ExecutionCompleted += (s, e) =>
        {
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                IsRunning = false;
                var totalStages = _schedulerService.TotalStagesCount;
                StatusMessage = e.Success
                    ? (totalStages > 1 ? $"已成功完成全部 {totalStages} 阶段执行" : "已成功执行")
                    : "执行失败";
                UpdateStaticRemainingTimeIfIdle();
            });
        };

        // 订阅 Kimi 监控守护状态
        _kimiWatcher.StatusChanged += (s, msg) =>
        {
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                KimiWatcherStatus = msg;
                this.RaisePropertyChanged(nameof(IsKimiWatching));
            });
        };

        _kimiWatcher.WatchingStateChanged += (s, watching) =>
        {
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                if (_enableKimiAutoWatch != watching)
                {
                    _enableKimiAutoWatch = watching;
                    this.RaisePropertyChanged(nameof(EnableKimiAutoWatch));
                }
                this.RaisePropertyChanged(nameof(IsKimiWatching));
                this.RaisePropertyChanged(nameof(IsKimiNotWatching));

                // 仅在开启或关闭 Kimi 自动审批守护的重要节点向用户发送 Windows 系统通知
                if (watching)
                {
                    var targetName = SelectedTerminal?.DisplayText ?? "目标终端";
                    _trayService.ShowNotification(
                        "Kimi 自动审批守护已开启",
                        $"已进入后台守护，正在自动监控并响应打断审批\n目标: {targetName}");
                }
                else
                {
                    _trayService.ShowNotification(
                        "Kimi 自动审批守护已关闭",
                        "后台守护已停止，不再自动执行终端审批。");
                }
            });
        };

        _kimiWatcher.OptionApproved += (s, opt) =>
        {
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                var optDesc = opt == 2 ? "选项 2 (会话批准)" : "选项 1 (单次批准)";
                StatusMessage = $"[Kimi] 已自动执行 {optDesc} ({DateTime.Now:HH:mm:ss})";
                // 每次自动审批已静默记录至审计日志与界面历史，不再弹出高频系统通知打扰用户
            });
        };

        // 订阅 Claude Code 监控守护状态
        _claudeWatcher.StatusChanged += (s, msg) =>
        {
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                ClaudeWatcherStatus = msg;
                this.RaisePropertyChanged(nameof(IsClaudeWatching));
                this.RaisePropertyChanged(nameof(IsClaudeNotWatching));
            });
        };

        _claudeWatcher.WatchingStateChanged += (s, watching) =>
        {
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                if (_enableClaudeAutoWatch != watching)
                {
                    _enableClaudeAutoWatch = watching;
                    this.RaisePropertyChanged(nameof(EnableClaudeAutoWatch));
                }
                this.RaisePropertyChanged(nameof(IsClaudeWatching));
                this.RaisePropertyChanged(nameof(IsClaudeNotWatching));

                if (watching)
                {
                    var targetName = SelectedTerminal?.DisplayText ?? "目标终端";
                    _trayService.ShowNotification(
                        "Claude Code 自动审批守护已开启",
                        $"已进入后台守护，检测到 Do you want to proceed? 时将自动选择 1 (Yes)\n目标: {targetName}");
                }
                else
                {
                    _trayService.ShowNotification(
                        "Claude Code 自动审批守护已关闭",
                        "后台守护已停止，不再自动执行 Claude 阻断审批。");
                }
            });
        };

        _claudeWatcher.OptionApproved += (s, opt) =>
        {
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                StatusMessage = $"[Claude] 已自动执行 选项 1: Yes ({DateTime.Now:HH:mm:ss})";
            });
        };

        _claudeWatcher.StallWakeupTriggered += (s, msg) =>
        {
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                StatusMessage = $"[Claude停滞唤醒] {msg} ({DateTime.Now:HH:mm:ss})";
            });
        };

        _claudeWatcher.ApprovalRecorded += (s, record) =>
        {
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                if (!string.IsNullOrWhiteSpace(record.RequestContent))
                {
                    LastClaudeInterceptedCommand = record.RequestContent;
                }
            });
        };

        RefreshTerminalsCommand = ReactiveCommand.Create(RefreshTerminals);

        FlashTargetCommand = ReactiveCommand.Create(() =>
        {
            if (SelectedTerminal != null)
            {
                _terminalFinder.FlashWindow(SelectedTerminal.MainWindowHandle);
            }
        });

        // Kimi 自动审批守护总开关命令
        ToggleKimiWatchingCommand = ReactiveCommand.Create(() =>
        {
            if (_kimiWatcher.IsWatching)
            {
                _kimiWatcher.StopWatching();
                EnableKimiAutoWatch = false;
                StatusMessage = "[Kimi] 已停止后台监控守护";
            }
            else
            {
                if (SelectedTerminal == null)
                {
                    RefreshTerminals();
                }

                if (SelectedTerminal != null)
                {
                    _kimiWatcher.StartWatching(SelectedTerminal);
                    EnableKimiAutoWatch = true;
                    StatusMessage = $"[Kimi] 已启动后台自动审批守护 (目标: {SelectedTerminal.DisplayText})";
                }
                else
                {
                    StatusMessage = "[Kimi] 未检测到可用的终端窗口，请先打开终端后点击刷新重试";
                }
            }

            this.RaisePropertyChanged(nameof(IsKimiWatching));
            this.RaisePropertyChanged(nameof(IsKimiNotWatching));
        });

        // Claude Code 自动审批守护总开关命令
        ToggleClaudeWatchingCommand = ReactiveCommand.Create(() =>
        {
            if (_claudeWatcher.IsWatching)
            {
                _claudeWatcher.StopWatching();
                EnableClaudeAutoWatch = false;
                StatusMessage = "[Claude] 已停止后台监控守护";
            }
            else
            {
                if (SelectedTerminal == null)
                {
                    RefreshTerminals();
                }

                if (SelectedTerminal != null)
                {
                    _claudeWatcher.StartWatching(SelectedTerminal);
                    EnableClaudeAutoWatch = true;
                    StatusMessage = $"[Claude] 已启动后台自动审批守护 (目标: {SelectedTerminal.DisplayText})";
                }
                else
                {
                    StatusMessage = "[Claude] 未检测到可用的终端窗口，请先打开终端后点击刷新重试";
                }
            }

            this.RaisePropertyChanged(nameof(IsClaudeWatching));
            this.RaisePropertyChanged(nameof(IsClaudeNotWatching));
        });

        StartScheduleCommand = ReactiveCommand.Create(
            StartSchedule,
            this.WhenAnyValue(x => x.IsRunning, running => !running));

        CancelScheduleCommand = ReactiveCommand.Create(
            CancelSchedule,
            this.WhenAnyValue(x => x.IsRunning));

        AddCommandItemCommand = ReactiveCommand.Create(() =>
        {
            // 第 2 条默认间隔 300 秒 (5分钟)，第 3 条起若继续追加默认推荐 5 小时续额度（用户均可随时自由调整时/分/秒与指令内容）
            if (CommandItems.Count == 1)
            {
                AddCommandItem(initialText: "继续", delayHours: 0, delayMinutes: 0, delaySeconds: 300);
            }
            else
            {
                AddCommandItem(initialText: "继续", delayHours: 5, delayMinutes: 0, delaySeconds: 0);
            }
        });

        AddQuotaRenewalCommandItemCommand = ReactiveCommand.Create(() =>
        {
            AddCommandItem(initialText: "继续", delayHours: 5, delayMinutes: 0, delaySeconds: 0);
        });

        RemoveCommandItemCommand = ReactiveCommand.Create<ScheduledCommandItem>(RemoveCommandItem);

        // 初始化默认第 1 条注入指令（"继续"）
        AddCommandItem(_commandText, delayHours: 0, delayMinutes: 0, delaySeconds: 0);

        // Kimi 手动应急审批命令
        QuickApproveOption2Command = ReactiveCommand.CreateFromTask(async () =>
        {
            var success = await _kimiWatcher.QuickApproveAsync(SelectedTerminal, 2);
            if (success)
            {
                StatusMessage = $"[Kimi] 手动已执行 选项 2 (会话级批准) ({DateTime.Now:HH:mm:ss})";
            }
        });

        QuickApproveOption1Command = ReactiveCommand.CreateFromTask(async () =>
        {
            var success = await _kimiWatcher.QuickApproveAsync(SelectedTerminal, 1);
            if (success)
            {
                StatusMessage = $"[Kimi] 手动已执行 选项 1 (单次批准) ({DateTime.Now:HH:mm:ss})";
            }
        });

        // Claude Code 手动应急审批命令（选项 1: Yes）
        QuickApproveClaudeYesCommand = ReactiveCommand.CreateFromTask(async () =>
        {
            var success = await _claudeWatcher.QuickApproveAsync(SelectedTerminal);
            if (success)
            {
                StatusMessage = $"[Claude] 手动已执行 选项 1 (Yes) ({DateTime.Now:HH:mm:ss})";
            }
            else
            {
                StatusMessage = $"[Claude] 手动审批投递未确认成功，请查看日志 ({DateTime.Now:HH:mm:ss})";
            }
        });

        // Claude Code 手动回车唤醒命令（Enter）
        SendClaudeEnterWakeupCommand = ReactiveCommand.CreateFromTask(async () =>
        {
            var success = await _claudeWatcher.SendEnterWakeupSilentlyAsync(SelectedTerminal);
            if (success)
            {
                StatusMessage = $"[Claude] 已向终端发送后台回车唤醒 ({DateTime.Now:HH:mm:ss})";
            }
            else
            {
                StatusMessage = $"[Claude] 发送回车未确认成功，请查看日志 ({DateTime.Now:HH:mm:ss})";
            }
        });

        // 初始仅刷新终端列表供界面下拉展示，不自动启动守护（由主界面总开关或用户手动开启触发）
        RefreshTerminals();
    }

    public void RefreshTerminals()
    {
        if (!IsRunning && _specificDate.Date < DateTime.Today)
        {
            SpecificDate = DateTime.Today;
        }

        var preferredTarget = (SelectedCliType == TargetCliType.KimiCode) ? _lastKimiTerminal : _lastClaudeTerminal;
        var preferredPid = preferredTarget?.ProcessId ?? _selectedTerminal?.ProcessId;

        var list = _terminalFinder.FindTerminalProcesses(SelectedCliType);

        TerminalProcesses.Clear();
        foreach (var item in list)
        {
            TerminalProcesses.Add(item);
        }

        // 优先保留对应 CLI 类型原先选中的终端（避免切换工具类型时把原终端弄丢）
        var matched = (preferredPid.HasValue ? list.FirstOrDefault(t => t.ProcessId == preferredPid.Value) : null)
                      ?? TerminalProcesses.FirstOrDefault();
        SelectedTerminal = matched;
        this.RaisePropertyChanged(nameof(IsKimiWatching));
        this.RaisePropertyChanged(nameof(IsKimiNotWatching));
        this.RaisePropertyChanged(nameof(IsClaudeWatching));
        this.RaisePropertyChanged(nameof(IsClaudeNotWatching));
    }

    public void SetPresetCountdown(int hours, int minutes, int seconds = 0)
    {
        IsCountdownMode = true;
        CountdownHours = hours;
        CountdownMinutes = minutes;
        CountdownSeconds = seconds;
        UpdateStaticRemainingTimeIfIdle();
    }

    public void SetPresetCommand(string command)
    {
        var target = (ActiveCommandItem != null && CommandItems.Contains(ActiveCommandItem))
            ? ActiveCommandItem
            : CommandItems.LastOrDefault();

        if (target != null)
        {
            target.Text = command;
        }
        else
        {
            CommandText = command;
        }
        AutoPressEnter = true;
    }

    public void AddCommandItem(string initialText = "", int delayHours = 0, int delayMinutes = 0, int delaySeconds = 300)
    {
        var item = new ScheduledCommandItem(
            CommandItems.Count + 1,
            initialText,
            delayHours,
            delayMinutes,
            delaySeconds,
            () =>
            {
                if (CommandItems.Count > 0 && _commandText != CommandItems[0].Text)
                {
                    _commandText = CommandItems[0].Text;
                    this.RaisePropertyChanged(nameof(CommandText));
                }
                this.RaisePropertyChanged(nameof(MultiCommandHintText));
            });

        CommandItems.Add(item);
        ActiveCommandItem = item;
        RefreshCommandItemsMetadata();
    }

    public void RemoveCommandItem(ScheduledCommandItem? item)
    {
        if (item == null || CommandItems.Count <= 1)
        {
            return;
        }

        CommandItems.Remove(item);
        if (ReferenceEquals(ActiveCommandItem, item))
        {
            ActiveCommandItem = CommandItems.LastOrDefault();
        }
        RefreshCommandItemsMetadata();
        if (CommandItems.Count > 0)
        {
            _commandText = CommandItems[0].Text;
            this.RaisePropertyChanged(nameof(CommandText));
        }
    }

    private void RefreshCommandItemsMetadata()
    {
        var canRemove = CommandItems.Count > 1;
        for (int i = 0; i < CommandItems.Count; i++)
        {
            CommandItems[i].Index = i + 1;
            CommandItems[i].CanRemove = canRemove;
        }
        this.RaisePropertyChanged(nameof(HasMultipleCommands));
        this.RaisePropertyChanged(nameof(MultiCommandHintText));
    }

    private void StartSchedule()
    {
        if (SelectedTerminal == null)
        {
            MessageBox.Show(
                "请先在下拉列表中选择一个目标终端窗口！",
                "提示",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        var emptyItem = CommandItems.FirstOrDefault(c => string.IsNullOrWhiteSpace(c.Text));
        if (emptyItem != null && CommandItems.Count > 1)
        {
            ActiveCommandItem = emptyItem;
            MessageBox.Show(
                $"第 {emptyItem.Index} 条指令内容为空！\n请填写指令内容（如：继续），或点击该行右侧的「✕」删除该空白阶段后再启动。",
                "提示",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        var validStages = CommandItems
            .Where(c => !string.IsNullOrWhiteSpace(c.Text))
            .Select((c, idx) => new ScheduledCommandStage
            {
                StageIndex = idx + 1,
                CommandText = c.Text.Trim(),
                DelayHours = Math.Max(0, c.DelayHours),
                DelayMinutes = Math.Max(0, c.DelayMinutes),
                DelaySeconds = Math.Max(0, c.DelaySeconds)
            })
            .ToList();

        if (validStages.Count == 0 && string.IsNullOrWhiteSpace(CommandText))
        {
            MessageBox.Show(
                "请至少输入一条要注入的指令内容（例如：继续）！",
                "提示",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        if (validStages.Count == 0)
        {
            validStages.Add(new ScheduledCommandStage
            {
                StageIndex = 1,
                CommandText = CommandText.Trim(),
                DelayHours = 0,
                DelayMinutes = 0,
                DelaySeconds = 0
            });
        }

        var validCommands = validStages.Select(s => s.CommandText).ToList();

        // 若当前为 Kimi 目标且开启了自动守护，确保守护监控立即处于活跃状态
        if (IsKimiTarget && _enableKimiAutoWatch && !_kimiWatcher.IsWatching)
        {
            _kimiWatcher.StartWatching(SelectedTerminal);
        }

        var config = new ClaudeScheduleConfig
        {
            TargetProcessId = SelectedTerminal.ProcessId,
            TargetHwnd = SelectedTerminal.MainWindowHandle,
            TargetDisplayName = SelectedTerminal.DisplayText,
            TargetCli = SelectedCliType,
            TimingMode = IsCountdownMode ? ScheduleTimingMode.Countdown : ScheduleTimingMode.SpecificTime,
            CountdownHours = CountdownHours,
            CountdownMinutes = CountdownMinutes,
            CountdownSeconds = CountdownSeconds,
            SpecificDateTime = new DateTime(
                SpecificDate.Year, SpecificDate.Month, SpecificDate.Day,
                SpecificHour, SpecificMinute, 0),
            CommandText = validCommands[0],
            CommandList = validCommands,
            CommandStages = validStages,
            MultiCommandIntervalSeconds = MultiCommandIntervalSeconds,
            AutoPressEnter = AutoPressEnter,
            MinimizeToTray = MinimizeToTray
        };

        _schedulerService.StartSchedule(config);
        IsRunning = true;

        if (MinimizeToTray)
        {
            RequestCloseWindow?.Invoke();
            _trayService.MinimizeToTray();
        }
    }

    private void CancelSchedule()
    {
        _schedulerService.CancelSchedule();
        IsRunning = false;
        StatusMessage = "任务已取消";
        UpdateStaticRemainingTimeIfIdle();
    }
}

/// <summary>
/// 定时调度中的单条待注入指令条目（支持第 2..N 条指令各自配置独立的 时/分/秒 间隔，实现多阶段链式续接）。
/// </summary>
public sealed class ScheduledCommandItem : ReactiveObject
{
    private int _index;
    private string _text;
    private int _delayHours;
    private int _delayMinutes;
    private int _delaySeconds;
    private string _delayHoursText;
    private string _delayMinutesText;
    private string _delaySecondsText;
    private bool _canRemove;
    private readonly Action? _onChanged;

    public ScheduledCommandItem(
        int index,
        string text = "",
        int delayHours = 0,
        int delayMinutes = 0,
        int delaySeconds = 300,
        Action? onChanged = null)
    {
        _index = index;
        _text = text;
        _delayHours = Math.Max(0, delayHours);
        _delayMinutes = Math.Max(0, delayMinutes);
        _delaySeconds = Math.Max(0, delaySeconds);
        _delayHoursText = _delayHours.ToString();
        _delayMinutesText = _delayMinutes.ToString();
        _delaySecondsText = _delaySeconds.ToString();
        _onChanged = onChanged;
    }

    public int Index
    {
        get => _index;
        set
        {
            this.RaiseAndSetIfChanged(ref _index, value);
            this.RaisePropertyChanged(nameof(SequenceLabel));
            this.RaisePropertyChanged(nameof(PlaceholderHint));
            this.RaisePropertyChanged(nameof(IsFollowUpCommand));
            this.RaisePropertyChanged(nameof(DelayPrefixLabel));
        }
    }

    /// <summary>
    /// 是否为第 2 条及之后的后续续接指令（展示各自独立的间隔时间设置行）。
    /// </summary>
    public bool IsFollowUpCommand => Index > 1;

    public string SequenceLabel => Index == 1 ? "指令 1 (首条)" : $"指令 {Index}";

    public string DelayPrefixLabel => $"⏱️ 第 {Math.Max(1, Index - 1)} 条完成后等待：";

    public string PlaceholderHint => Index == 1
        ? "第 1 条注入指令（如：继续），随上方“2. 定时触发方式”到点立即发送"
        : $"第 {Index} 条续接指令：在第 {Index - 1} 条指令执行完成后，按本条上方设定的间隔时间（如 300 秒或 5 小时）准时发送";

    public string Text
    {
        get => _text;
        set
        {
            if (_text == value) return;
            this.RaiseAndSetIfChanged(ref _text, value);
            _onChanged?.Invoke();
        }
    }

    public int DelayHours
    {
        get => _delayHours;
        set
        {
            var clamped = Math.Max(0, value);
            var textVal = clamped.ToString();
            bool changed = _delayHours != clamped;
            _delayHours = clamped;
            _delayHoursText = textVal;
            if (changed)
            {
                this.RaisePropertyChanged(nameof(DelayHours));
                this.RaisePropertyChanged(nameof(DelaySummaryText));
                _onChanged?.Invoke();
            }
            this.RaisePropertyChanged(nameof(DelayHoursText));
        }
    }

    public string DelayHoursText
    {
        get => _delayHoursText;
        set
        {
            var raw = value ?? string.Empty;
            if (_delayHoursText == raw) return;
            _delayHoursText = raw;
            this.RaisePropertyChanged(nameof(DelayHoursText));

            var parsed = int.TryParse(raw.Trim(), out var v) ? Math.Max(0, v) : 0;
            if (_delayHours != parsed)
            {
                _delayHours = parsed;
                this.RaisePropertyChanged(nameof(DelayHours));
                this.RaisePropertyChanged(nameof(DelaySummaryText));
                _onChanged?.Invoke();
            }
        }
    }

    public int DelayMinutes
    {
        get => _delayMinutes;
        set
        {
            var clamped = Math.Max(0, value);
            var textVal = clamped.ToString();
            bool changed = _delayMinutes != clamped;
            _delayMinutes = clamped;
            _delayMinutesText = textVal;
            if (changed)
            {
                this.RaisePropertyChanged(nameof(DelayMinutes));
                this.RaisePropertyChanged(nameof(DelaySummaryText));
                _onChanged?.Invoke();
            }
            this.RaisePropertyChanged(nameof(DelayMinutesText));
        }
    }

    public string DelayMinutesText
    {
        get => _delayMinutesText;
        set
        {
            var raw = value ?? string.Empty;
            if (_delayMinutesText == raw) return;
            _delayMinutesText = raw;
            this.RaisePropertyChanged(nameof(DelayMinutesText));

            var parsed = int.TryParse(raw.Trim(), out var v) ? Math.Max(0, v) : 0;
            if (_delayMinutes != parsed)
            {
                _delayMinutes = parsed;
                this.RaisePropertyChanged(nameof(DelayMinutes));
                this.RaisePropertyChanged(nameof(DelaySummaryText));
                _onChanged?.Invoke();
            }
        }
    }

    public int DelaySeconds
    {
        get => _delaySeconds;
        set
        {
            var clamped = Math.Max(0, value);
            var textVal = clamped.ToString();
            bool changed = _delaySeconds != clamped;
            _delaySeconds = clamped;
            _delaySecondsText = textVal;
            if (changed)
            {
                this.RaisePropertyChanged(nameof(DelaySeconds));
                this.RaisePropertyChanged(nameof(DelaySummaryText));
                _onChanged?.Invoke();
            }
            this.RaisePropertyChanged(nameof(DelaySecondsText));
        }
    }

    public string DelaySecondsText
    {
        get => _delaySecondsText;
        set
        {
            var raw = value ?? string.Empty;
            if (_delaySecondsText == raw) return;
            _delaySecondsText = raw;
            this.RaisePropertyChanged(nameof(DelaySecondsText));

            var parsed = int.TryParse(raw.Trim(), out var v) ? Math.Max(0, v) : 0;
            if (_delaySeconds != parsed)
            {
                _delaySeconds = parsed;
                this.RaisePropertyChanged(nameof(DelaySeconds));
                this.RaisePropertyChanged(nameof(DelaySummaryText));
                _onChanged?.Invoke();
            }
        }
    }

    /// <summary>
    /// 当前条目等待间隔的实时格式化回显（如 "⇒ 5分钟 (300秒) 后执行" 或 "⇒ 5小时 后执行"）。
    /// </summary>
    public string DelaySummaryText =>
        $"⇒ {ScheduledCommandStage.FormatDelaySummary(DelayHours, DelayMinutes, DelaySeconds)}后执行";

    public void SetDelayPreset(int hours, int minutes, int seconds)
    {
        DelayHours = hours;
        DelayMinutes = minutes;
        DelaySeconds = seconds;
    }

    public bool CanRemove
    {
        get => _canRemove;
        set => this.RaiseAndSetIfChanged(ref _canRemove, value);
    }
}
