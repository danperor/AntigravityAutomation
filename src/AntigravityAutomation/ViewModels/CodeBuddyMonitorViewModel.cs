// 文件用途：CodeBuddy CN 监控配置窗口的视图模型 CodeBuddyMonitorViewModel。
// 负责将 CodeBuddyMonitorConfig 与 ICodeBuddyMonitorService 桥接到 WPF 界面：
//   • 全部配置项的双向绑定、校验与独立持久化（codebuddy-monitor.json，不触碰 appsettings.json）；
//   • 监控启停、立即执行一次（保存现场→调起窗口→点击重试→恢复现场）、探测弹框、清空队列、手动添加倒计时/指定时间计划；
//   • 实时展示已打开的 CodeBuddy 窗口列表、待执行队列、最近倒计时、上次执行结果与累计次数。

using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Reactive;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using AntigravityAutomation.Models;
using AntigravityAutomation.Services;
using ReactiveUI;

namespace AntigravityAutomation.ViewModels;

/// <summary>
/// CodeBuddy CN 监控配置窗口视图模型。
/// </summary>
public sealed class CodeBuddyMonitorViewModel : ReactiveObject, IDisposable
{
    private readonly ICodeBuddyMonitorService _service;
    private readonly ILoggingService _logger;
    private readonly DispatcherTimer _tickTimer;

    // ───────── 配置字段 ─────────
    private string _exePath = string.Empty;
    private string _userDataDirsText = string.Empty;
    private string _logFilePattern = "renderer*.log";
    private string _detectKeywordsText = string.Empty;
    private string _resetTimeRegex = string.Empty;
    private int _fallbackRetryMinutes = 301;
    private int _delayAfterResetSeconds = 60;
    private int _scanIntervalSeconds = 5;
    private string _dialogTitleText = string.Empty;
    private string _retryButtonText = string.Empty;
    private bool _strictDialogMatch = true;
    private bool _isPhysicalMouseMode = true;
    private bool _restoreScene = true;
    private int _waitUserIdleSeconds = 3;
    private int _maxIdleWaitSeconds = 60;
    private int _maxAttempts = 5;
    private int _attemptIntervalSeconds = 30;
    private int _uiaPatrolMinutes = 2;
    private bool _notifyOnAction = true;
    private bool _autoStartOnLaunch;

    // ───────── 手动定时字段（倒计时 / 指定时间点） ─────────
    private bool _isCountdownMode = true;
    private bool _isSpecificTimeMode;
    private int _manualHours = 5;
    private int _manualMinutes;
    private int _manualSeconds;
    private DateTime _specificDate = DateTime.Now.AddHours(5).Date;
    private int _specificHour = DateTime.Now.AddHours(5).Hour;
    private int _specificMinute = DateTime.Now.AddHours(5).Minute;

    // ───────── 状态展示字段 ─────────
    private string _statusText = "就绪（点击“启动 CodeBuddy 监控”或“立即执行一次”）";
    private string _countdownText = "暂无计划";
    private string _probeResultText = string.Empty;
    private bool _isBusy;

    public CodeBuddyMonitorViewModel(ICodeBuddyMonitorService service, ILoggingService logger)
    {
        _service = service ?? throw new ArgumentNullException(nameof(service));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));

        LoadFromConfig(_service.Config);

        ToggleMonitorCommand = ReactiveCommand.Create(ToggleMonitor);
        SaveConfigCommand = ReactiveCommand.Create(SaveConfig);
        RefreshWindowsCommand = ReactiveCommand.Create(RefreshWindows);
        ClearPendingCommand = ReactiveCommand.Create(() => _service.ClearPending());
        AddManualTriggerCommand = ReactiveCommand.Create(AddManualTrigger);
        Set5HoursCommand = ReactiveCommand.Create(() => SetQuickCountdown(5, 0, 0));
        Set1HourCommand = ReactiveCommand.Create(() => SetQuickCountdown(1, 0, 0));
        Set30MinutesCommand = ReactiveCommand.Create(() => SetQuickCountdown(0, 30, 0));
        Set10SecondsCommand = ReactiveCommand.Create(() => SetQuickCountdown(0, 0, 10));
        ExecuteNowCommand = ReactiveCommand.Create(() => { _ = ExecuteNowAsync(); });
        ProbeCommand = ReactiveCommand.Create(() => { _ = ProbeAsync(); });

        _service.StateChanged += OnServiceStateChanged;
        _service.StatusChanged += OnServiceStatusChanged;

        _tickTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _tickTimer.Tick += (_, _) => UpdateCountdownText();
        _tickTimer.Start();

        SyncFromService();
        RefreshWindows();
    }

    // ───────── 集合与命令 ─────────

    public ObservableCollection<CodeBuddyWindowInfo> Windows { get; } = new();

    public ObservableCollection<CodeBuddyPendingTrigger> PendingTriggers { get; } = new();

    public ReactiveCommand<Unit, Unit> ToggleMonitorCommand { get; }
    public ReactiveCommand<Unit, Unit> SaveConfigCommand { get; }
    public ReactiveCommand<Unit, Unit> RefreshWindowsCommand { get; }
    public ReactiveCommand<Unit, Unit> ClearPendingCommand { get; }
    public ReactiveCommand<Unit, Unit> AddManualTriggerCommand { get; }
    public ReactiveCommand<Unit, Unit> Set5HoursCommand { get; }
    public ReactiveCommand<Unit, Unit> Set1HourCommand { get; }
    public ReactiveCommand<Unit, Unit> Set30MinutesCommand { get; }
    public ReactiveCommand<Unit, Unit> Set10SecondsCommand { get; }
    public ReactiveCommand<Unit, Unit> ExecuteNowCommand { get; }
    public ReactiveCommand<Unit, Unit> ProbeCommand { get; }

    // ───────── 运行态只读属性 ─────────

    public bool IsRunning => _service.IsRunning;

    public bool IsExecuting => _service.IsExecuting;

    public bool CanExecuteAction => !_isBusy && !_service.IsExecuting;

    public string ExecuteNowButtonText =>
        (_isBusy || _service.IsExecuting)
            ? "⏳ 正在执行，请稍候..."
            : "⚡ 立即执行一次（测试调起+点重试+恢复现场）";

    public string ProbeButtonText =>
        _isBusy ? "⏳ 探测中..." : "🔍 仅探测弹框";

    public int SuccessCount => _service.SuccessCount;

    public string LastResult => _service.LastResult;

    public int WindowCount => Windows.Count;

    public int PendingCount => PendingTriggers.Count;

    public bool HasPending => PendingTriggers.Count > 0;

    public string ToggleButtonText => IsRunning ? "■ 停止 CodeBuddy 监控" : "● 启动 CodeBuddy 监控";

    public string StatusText
    {
        get => _statusText;
        private set => this.RaiseAndSetIfChanged(ref _statusText, value);
    }

    public string CountdownText
    {
        get => _countdownText;
        private set => this.RaiseAndSetIfChanged(ref _countdownText, value);
    }

    public string ProbeResultText
    {
        get => _probeResultText;
        private set => this.RaiseAndSetIfChanged(ref _probeResultText, value);
    }

    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            this.RaiseAndSetIfChanged(ref _isBusy, value);
            this.RaisePropertyChanged(nameof(CanExecuteAction));
            this.RaisePropertyChanged(nameof(ExecuteNowButtonText));
            this.RaisePropertyChanged(nameof(ProbeButtonText));
        }
    }

    // ───────── 配置可编辑属性 ─────────

    public string ExePath
    {
        get => _exePath;
        set => this.RaiseAndSetIfChanged(ref _exePath, value);
    }

    /// <summary>用户数据目录（每行一个）。</summary>
    public string UserDataDirsText
    {
        get => _userDataDirsText;
        set => this.RaiseAndSetIfChanged(ref _userDataDirsText, value);
    }

    public string LogFilePattern
    {
        get => _logFilePattern;
        set => this.RaiseAndSetIfChanged(ref _logFilePattern, value);
    }

    /// <summary>检测关键词（每行一个，命中任意一个即视为触发额度限制）。</summary>
    public string DetectKeywordsText
    {
        get => _detectKeywordsText;
        set => this.RaiseAndSetIfChanged(ref _detectKeywordsText, value);
    }

    public string ResetTimeRegex
    {
        get => _resetTimeRegex;
        set => this.RaiseAndSetIfChanged(ref _resetTimeRegex, value);
    }

    public int FallbackRetryMinutes
    {
        get => _fallbackRetryMinutes;
        set => this.RaiseAndSetIfChanged(ref _fallbackRetryMinutes, value);
    }

    public int DelayAfterResetSeconds
    {
        get => _delayAfterResetSeconds;
        set => this.RaiseAndSetIfChanged(ref _delayAfterResetSeconds, value);
    }

    public int ScanIntervalSeconds
    {
        get => _scanIntervalSeconds;
        set => this.RaiseAndSetIfChanged(ref _scanIntervalSeconds, value);
    }

    public string DialogTitleText
    {
        get => _dialogTitleText;
        set => this.RaiseAndSetIfChanged(ref _dialogTitleText, value);
    }

    public string RetryButtonText
    {
        get => _retryButtonText;
        set => this.RaiseAndSetIfChanged(ref _retryButtonText, value);
    }

    public bool StrictDialogMatch
    {
        get => _strictDialogMatch;
        set => this.RaiseAndSetIfChanged(ref _strictDialogMatch, value);
    }

    public bool IsPhysicalMouseMode
    {
        get => _isPhysicalMouseMode;
        set
        {
            if (this.RaiseAndSetIfChanged(ref _isPhysicalMouseMode, value) == value)
            {
                this.RaisePropertyChanged(nameof(IsUiaInvokeMode));
            }
        }
    }

    public bool IsUiaInvokeMode
    {
        get => !_isPhysicalMouseMode;
        set
        {
            if (IsPhysicalMouseMode == value)
            {
                IsPhysicalMouseMode = !value;
            }
        }
    }

    public bool RestoreScene
    {
        get => _restoreScene;
        set => this.RaiseAndSetIfChanged(ref _restoreScene, value);
    }

    public int WaitUserIdleSeconds
    {
        get => _waitUserIdleSeconds;
        set => this.RaiseAndSetIfChanged(ref _waitUserIdleSeconds, value);
    }

    public int MaxIdleWaitSeconds
    {
        get => _maxIdleWaitSeconds;
        set => this.RaiseAndSetIfChanged(ref _maxIdleWaitSeconds, value);
    }

    public int MaxAttempts
    {
        get => _maxAttempts;
        set => this.RaiseAndSetIfChanged(ref _maxAttempts, value);
    }

    public int AttemptIntervalSeconds
    {
        get => _attemptIntervalSeconds;
        set => this.RaiseAndSetIfChanged(ref _attemptIntervalSeconds, value);
    }

    public int UiaPatrolMinutes
    {
        get => _uiaPatrolMinutes;
        set => this.RaiseAndSetIfChanged(ref _uiaPatrolMinutes, value);
    }

    public bool NotifyOnAction
    {
        get => _notifyOnAction;
        set => this.RaiseAndSetIfChanged(ref _notifyOnAction, value);
    }

    public bool AutoStartOnLaunch
    {
        get => _autoStartOnLaunch;
        set => this.RaiseAndSetIfChanged(ref _autoStartOnLaunch, value);
    }

    // ───────── 手动定时属性（倒计时 / 指定时间） ─────────

    public bool IsCountdownMode
    {
        get => _isCountdownMode;
        set
        {
            this.RaiseAndSetIfChanged(ref _isCountdownMode, value);
            if (value && _isSpecificTimeMode)
            {
                IsSpecificTimeMode = false;
            }
        }
    }

    public bool IsSpecificTimeMode
    {
        get => _isSpecificTimeMode;
        set
        {
            this.RaiseAndSetIfChanged(ref _isSpecificTimeMode, value);
            if (value && _isCountdownMode)
            {
                IsCountdownMode = false;
            }
        }
    }

    public int ManualHours
    {
        get => _manualHours;
        set => this.RaiseAndSetIfChanged(ref _manualHours, Math.Clamp(value, 0, 48));
    }

    public int ManualMinutes
    {
        get => _manualMinutes;
        set => this.RaiseAndSetIfChanged(ref _manualMinutes, Math.Clamp(value, 0, 59));
    }

    public int ManualSeconds
    {
        get => _manualSeconds;
        set => this.RaiseAndSetIfChanged(ref _manualSeconds, Math.Clamp(value, 0, 59));
    }

    public DateTime SpecificDate
    {
        get => _specificDate;
        set => this.RaiseAndSetIfChanged(ref _specificDate, value.Date);
    }

    public int SpecificHour
    {
        get => _specificHour;
        set => this.RaiseAndSetIfChanged(ref _specificHour, Math.Clamp(value, 0, 23));
    }

    public int SpecificMinute
    {
        get => _specificMinute;
        set => this.RaiseAndSetIfChanged(ref _specificMinute, Math.Clamp(value, 0, 59));
    }

    // ───────── 动作实现 ─────────

    private void ToggleMonitor()
    {
        if (_service.IsRunning)
        {
            _service.Stop();
        }
        else
        {
            var cfg = BuildConfig();
            SaveConfigInternal(cfg, silent: true);
            _service.Start(cfg);
        }
    }

    public void SaveConfig()
    {
        var cfg = BuildConfig();
        SaveConfigInternal(cfg, silent: false);
    }

    private void SaveConfigInternal(CodeBuddyMonitorConfig cfg, bool silent)
    {
        try
        {
            cfg.Save();
            _service.UpdateConfig(cfg);
            if (!silent)
            {
                _logger.LogInfo($"CodeBuddy 监控配置已保存到 {CodeBuddyMonitorConfig.ConfigFilePath}", "CodeBuddy");
                StatusText = _service.IsRunning ? "监控中 · 配置已保存并生效" : "配置已保存";
            }
        }
        catch (Exception ex)
        {
            _logger.LogError("保存 CodeBuddy 监控配置失败", "CodeBuddy", ex);
            if (!silent)
            {
                StatusText = $"保存失败：{ex.Message}";
            }
        }
    }

    public void RefreshWindows()
    {
        RunOnUi(() =>
        {
            var list = _service.GetWindows(ExePath);
            Windows.Clear();
            foreach (var w in list)
            {
                Windows.Add(w);
            }

            this.RaisePropertyChanged(nameof(WindowCount));
        });
    }

    private void SetQuickCountdown(int hours, int minutes, int seconds)
    {
        IsCountdownMode = true;
        ManualHours = hours;
        ManualMinutes = minutes;
        ManualSeconds = seconds;
    }

    private void AddManualTrigger()
    {
        var cfg = BuildConfig();
        SaveConfigInternal(cfg, silent: true);

        if (IsCountdownMode)
        {
            var delay = new TimeSpan(ManualHours, ManualMinutes, ManualSeconds);
            if (delay <= TimeSpan.Zero)
            {
                delay = TimeSpan.FromSeconds(5);
            }

            _service.AddManualTrigger(delay);
        }
        else
        {
            var targetTime = SpecificDate.Date
                .AddHours(SpecificHour)
                .AddMinutes(SpecificMinute);

            if (targetTime <= DateTime.Now)
            {
                targetTime = targetTime.AddDays(1);
                SpecificDate = targetTime.Date;
            }

            _service.AddManualTrigger(targetTime, "手动指定时间");
        }

        UpdateCountdownText();
    }

    private async Task ExecuteNowAsync()
    {
        if (IsBusy || _service.IsExecuting) return;
        RunOnUi(() =>
        {
            IsBusy = true;
            ProbeResultText = $"[{DateTime.Now:HH:mm:ss}] 正在保存当前现场 → 调起 CodeBuddy 窗口 → 查找并点击“{RetryButtonText}” → 恢复原现场...";
        });

        try
        {
            var cfg = BuildConfig();
            SaveConfigInternal(cfg, silent: true);
            var res = await _service.ExecuteNowAsync(cfg).ConfigureAwait(false);
            RunOnUi(() =>
            {
                ProbeResultText = $"[立即执行结果 {DateTime.Now:HH:mm:ss}] {(res.Success ? "✔" : "ℹ")} {res.Message}";
                RefreshWindows();
            });
        }
        catch (Exception ex)
        {
            RunOnUi(() =>
            {
                ProbeResultText = $"[立即执行异常 {DateTime.Now:HH:mm:ss}] ✘ {ex.Message}";
            });
        }
        finally
        {
            RunOnUi(() =>
            {
                IsBusy = false;
                SyncFromService();
            });
        }
    }

    private async Task ProbeAsync()
    {
        if (IsBusy || _service.IsExecuting) return;
        RunOnUi(() =>
        {
            IsBusy = true;
            ProbeResultText = $"[{DateTime.Now:HH:mm:ss}] 正在通过 UIA 探测 CodeBuddy 窗口...";
        });

        try
        {
            var cfg = BuildConfig();
            var text = await _service.ProbeAsync(cfg).ConfigureAwait(false);
            RunOnUi(() =>
            {
                ProbeResultText = $"[探测结果 {DateTime.Now:HH:mm:ss}]\n{text}";
                RefreshWindows();
            });
        }
        catch (Exception ex)
        {
            RunOnUi(() =>
            {
                ProbeResultText = $"[探测异常 {DateTime.Now:HH:mm:ss}] ✘ {ex.Message}";
            });
        }
        finally
        {
            RunOnUi(() =>
            {
                IsBusy = false;
                SyncFromService();
            });
        }
    }

    // ───────── 配置序列化 ─────────

    private void LoadFromConfig(CodeBuddyMonitorConfig cfg)
    {
        cfg.Normalize();
        ExePath = cfg.ExePath;
        UserDataDirsText = string.Join(Environment.NewLine, cfg.UserDataDirs);
        LogFilePattern = cfg.LogFilePattern;
        DetectKeywordsText = string.Join(Environment.NewLine, cfg.DetectKeywords);
        ResetTimeRegex = cfg.ResetTimeRegex;
        FallbackRetryMinutes = cfg.FallbackRetryMinutes;
        DelayAfterResetSeconds = cfg.DelayAfterResetSeconds;
        ScanIntervalSeconds = cfg.ScanIntervalSeconds;
        DialogTitleText = cfg.DialogTitleText;
        RetryButtonText = cfg.RetryButtonText;
        StrictDialogMatch = cfg.StrictDialogMatch;
        IsPhysicalMouseMode = cfg.ClickMode == CodeBuddyClickMode.PhysicalMouse;
        RestoreScene = cfg.RestoreScene;
        WaitUserIdleSeconds = cfg.WaitUserIdleSeconds;
        MaxIdleWaitSeconds = cfg.MaxIdleWaitSeconds;
        MaxAttempts = cfg.MaxAttempts;
        AttemptIntervalSeconds = cfg.AttemptIntervalSeconds;
        UiaPatrolMinutes = cfg.UiaPatrolMinutes;
        NotifyOnAction = cfg.NotifyOnAction;
        AutoStartOnLaunch = cfg.AutoStartOnLaunch;
    }

    public CodeBuddyMonitorConfig BuildConfig()
    {
        var cfg = new CodeBuddyMonitorConfig
        {
            ExePath = ExePath?.Trim() ?? string.Empty,
            UserDataDirs = SplitLines(UserDataDirsText),
            LogFilePattern = string.IsNullOrWhiteSpace(LogFilePattern) ? "renderer*.log" : LogFilePattern.Trim(),
            DetectKeywords = SplitLines(DetectKeywordsText),
            ResetTimeRegex = ResetTimeRegex?.Trim() ?? string.Empty,
            FallbackRetryMinutes = FallbackRetryMinutes,
            DelayAfterResetSeconds = DelayAfterResetSeconds,
            ScanIntervalSeconds = ScanIntervalSeconds,
            DialogTitleText = DialogTitleText?.Trim() ?? string.Empty,
            RetryButtonText = RetryButtonText?.Trim() ?? string.Empty,
            StrictDialogMatch = StrictDialogMatch,
            ClickMode = IsPhysicalMouseMode ? CodeBuddyClickMode.PhysicalMouse : CodeBuddyClickMode.UiaInvoke,
            RestoreScene = RestoreScene,
            WaitUserIdleSeconds = WaitUserIdleSeconds,
            MaxIdleWaitSeconds = MaxIdleWaitSeconds,
            MaxAttempts = MaxAttempts,
            AttemptIntervalSeconds = AttemptIntervalSeconds,
            UiaPatrolMinutes = UiaPatrolMinutes,
            NotifyOnAction = NotifyOnAction,
            AutoStartOnLaunch = AutoStartOnLaunch
        };
        cfg.Normalize();
        return cfg;
    }

    private static System.Collections.Generic.List<string> SplitLines(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return new();
        return text
            .Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(s => s.Trim())
            .Where(s => s.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    // ───────── 事件同步 ─────────

    private void OnServiceStateChanged(object? sender, EventArgs e)
    {
        RunOnUi(SyncFromService);
    }

    private void OnServiceStatusChanged(object? sender, string status)
    {
        RunOnUi(() => StatusText = status);
    }

    private void SyncFromService()
    {
        PendingTriggers.Clear();
        foreach (var item in _service.GetPendingTriggers())
        {
            PendingTriggers.Add(item);
        }

        this.RaisePropertyChanged(nameof(IsRunning));
        this.RaisePropertyChanged(nameof(IsExecuting));
        this.RaisePropertyChanged(nameof(CanExecuteAction));
        this.RaisePropertyChanged(nameof(ExecuteNowButtonText));
        this.RaisePropertyChanged(nameof(ProbeButtonText));
        this.RaisePropertyChanged(nameof(ToggleButtonText));
        this.RaisePropertyChanged(nameof(SuccessCount));
        this.RaisePropertyChanged(nameof(LastResult));
        this.RaisePropertyChanged(nameof(PendingCount));
        this.RaisePropertyChanged(nameof(HasPending));
        UpdateCountdownText();
    }

    private void UpdateCountdownText()
    {
        var next = _service.NextDueTime;
        if (next == null)
        {
            CountdownText = _service.IsRunning ? "等待日志出现 5 小时额度限制…" : "暂无计划";
            return;
        }

        var remain = next.Value - DateTime.Now;
        if (remain <= TimeSpan.Zero)
        {
            CountdownText = "即将执行…";
            return;
        }

        CountdownText = $"{(int)remain.TotalHours:D2}:{remain.Minutes:D2}:{remain.Seconds:D2}（将于 {next.Value:HH:mm:ss} 自动点击重试）";
    }

    private static void RunOnUi(Action action)
    {
        var disp = Application.Current?.Dispatcher;
        if (disp == null || disp.CheckAccess())
        {
            action();
        }
        else
        {
            disp.BeginInvoke(action);
        }
    }

    public void Dispose()
    {
        _tickTimer.Stop();
        _service.StateChanged -= OnServiceStateChanged;
        _service.StatusChanged -= OnServiceStatusChanged;
    }
}
