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

    private TerminalProcessInfo? _selectedTerminal;
    private TargetCliType _selectedCliType = TargetCliType.KimiCode; // 默认倾向 Kimi Code 或当前工具
    private bool _enableKimiAutoWatch = true; // 默认开启 Kimi 终端打断自动守护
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
    private bool _autoPressEnter = true;
    private bool _minimizeToTray = true;
    private bool _isRunning;
    private string _remainingTimeString = "05:00:00";
    private string _statusMessage = "就绪，等待设置定时任务";
    private string _kimiWatcherStatus = "就绪，可随时一键执行或开启自动监控";

    public ObservableCollection<TerminalProcessInfo> TerminalProcesses { get; } = new();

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

            // 切换 CLI 选项卡绝不打断在后台运行的 Kimi 审批守护。
            // 实时通知 UI 重新计算各状态展示。
            this.RaisePropertyChanged(nameof(IsKimiWatching));
            this.RaisePropertyChanged(nameof(IsKimiNotWatching));
            this.RaisePropertyChanged(nameof(EnableKimiAutoWatch));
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

            // 仅在用户明确在 Kimi 模式下手动切换了下拉框终端、且守护正在运行时，才平滑迁移守护目标
            if (IsKimiTarget && _kimiWatcher.IsWatching && value != null)
            {
                _kimiWatcher.StartWatching(value);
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
    }

    public DateTime SpecificDate
    {
        get => _specificDate;
        set
        {
            this.RaiseAndSetIfChanged(ref _specificDate, value);
            this.RaisePropertyChanged(nameof(SpecificTimePreview));
        }
    }

    public int SpecificHour
    {
        get => _specificHour;
        set
        {
            this.RaiseAndSetIfChanged(ref _specificHour, Math.Clamp(value, 0, 23));
            this.RaisePropertyChanged(nameof(SpecificTimePreview));
        }
    }

    public int SpecificMinute
    {
        get => _specificMinute;
        set
        {
            this.RaiseAndSetIfChanged(ref _specificMinute, Math.Clamp(value, 0, 59));
            this.RaisePropertyChanged(nameof(SpecificTimePreview));
        }
    }

    public string SpecificTimePreview
    {
        get
        {
            var target = new DateTime(SpecificDate.Year, SpecificDate.Month, SpecificDate.Day, SpecificHour, SpecificMinute, 0);
            if (target <= DateTime.Now)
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
        get => _commandText;
        set => this.RaiseAndSetIfChanged(ref _commandText, value);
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

    // Kimi 自动守护总开关命令
    public ReactiveCommand<Unit, Unit> ToggleKimiWatchingCommand { get; }

    // Kimi 快捷审批命令
    public ReactiveCommand<Unit, Unit> QuickApproveOption2Command { get; }
    public ReactiveCommand<Unit, Unit> QuickApproveOption1Command { get; }

    public Action? RequestCloseWindow { get; set; }

    #endregion

    public ClaudeSchedulerViewModel(
        ITerminalFinderService terminalFinder,
        IClaudeSchedulerService schedulerService,
        ITrayService trayService,
        IKimiTerminalWatcherService kimiWatcher)
    {
        _terminalFinder = terminalFinder ?? throw new ArgumentNullException(nameof(terminalFinder));
        _schedulerService = schedulerService ?? throw new ArgumentNullException(nameof(schedulerService));
        _trayService = trayService ?? throw new ArgumentNullException(nameof(trayService));
        _kimiWatcher = kimiWatcher ?? throw new ArgumentNullException(nameof(kimiWatcher));

        // 订阅定时调度器状态
        _schedulerService.CountdownTick += (s, remaining) =>
        {
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                RemainingTimeString = $"{remaining:hh\\:mm\\:ss}";
            });
        };

        _schedulerService.StatusChanged += (s, status) =>
        {
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                StatusMessage = status;
                IsRunning = _schedulerService.IsRunning;
            });
        };

        _schedulerService.ExecutionCompleted += (s, e) =>
        {
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
            {
                IsRunning = false;
                StatusMessage = e.Success ? "已成功执行" : "执行失败";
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

        StartScheduleCommand = ReactiveCommand.Create(
            StartSchedule,
            this.WhenAnyValue(x => x.IsRunning, running => !running));

        CancelScheduleCommand = ReactiveCommand.Create(
            CancelSchedule,
            this.WhenAnyValue(x => x.IsRunning));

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

        // 初始仅刷新终端列表供界面下拉展示，不自动启动守护（由主界面总开关或用户手动开启触发）
        RefreshTerminals();
    }

    public void RefreshTerminals()
    {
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
    }

    public void SetPresetCountdown(int hours, int minutes, int seconds = 0)
    {
        IsCountdownMode = true;
        CountdownHours = hours;
        CountdownMinutes = minutes;
        CountdownSeconds = seconds;
        RemainingTimeString = $"{new TimeSpan(hours, minutes, seconds):hh\\:mm\\:ss}";
    }

    public void SetPresetCommand(string command)
    {
        CommandText = command;
        AutoPressEnter = true;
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
            CommandText = CommandText,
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
    }
}
