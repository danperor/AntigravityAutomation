// 文件用途：监控目标运行状态视图模型 TargetStatusItem。
// 职责：
//   1. 承载单个工具（Antigravity / Antigravity IDE）的监控状态数据，
//      包括是否连接、是否监控、监控（确认）次数、CDP 调试端口等。
//   2. 联动高级设置中的 MonitorTargetOption，当启用状态变更时自动更新监控与连接状态。
//   3. 暴露出便捷的"调试重启"命令，允许用户在卡片上一键调试重启对应的工具。

using System;
using System.Reactive.Disposables;
using System.Windows.Input;
using AntigravityAutomation.Models;
using ReactiveUI;

namespace AntigravityAutomation.ViewModels;

/// <summary>
/// 单个工具（Antigravity / Antigravity IDE）的独立状态展示项。
/// 独立展示该工具的是否连接、是否监控、监控（确认）次数等信息。
/// </summary>
public sealed class TargetStatusItem : ReactiveObject, IDisposable
{
    private readonly CompositeDisposable _disposables = new();

    private bool _isEnabled;
    private bool _isRunning;
    private bool _isConnected;
    private bool _isProcessRunning;
    private string _statusHint = string.Empty;
    private int _cdpPort;
    private int _confirmationCount;

    public TargetStatusItem(
        MonitorTargetOption option,
        ICommand? restartTargetCommand = null)
    {
        Option = option ?? throw new ArgumentNullException(nameof(option));
        TargetName = option.Name;
        _isEnabled = option.IsEnabled;

        // 图标设置：Antigravity 为 ✦，Antigravity IDE 为 ⚡
        IconText = TargetName.Contains("IDE", StringComparison.OrdinalIgnoreCase) ? "⚡" : "✦";

        // 绑定调试重启命令：直接将对应的 MonitorTargetOption 传给 MainViewModel 的 RestartTargetCommand
        if (restartTargetCommand != null)
        {
            RestartCommand = ReactiveCommand.Create(() =>
            {
                if (restartTargetCommand.CanExecute(Option))
                {
                    restartTargetCommand.Execute(Option);
                }
            });
        }

        // 联动订阅：当用户在高级设置勾选/取消勾选该目标时，实时更新 IsEnabled
        option.WhenAnyValue(x => x.IsEnabled)
            .Subscribe(enabled =>
            {
                IsEnabled = enabled;
            })
            .DisposeWith(_disposables);
    }

    /// <summary>
    /// 关联的高级设置勾选项。
    /// </summary>
    public MonitorTargetOption Option { get; }

    /// <summary>
    /// 工具名称（如 "Antigravity" 或 "Antigravity IDE"）。
    /// </summary>
    public string TargetName { get; }

    /// <summary>
    /// 工具显示图标（如 ✦ 或 ⚡）。
    /// </summary>
    public string IconText { get; }

    /// <summary>
    /// "以调试模式重启该工具"命令。
    /// </summary>
    public ICommand? RestartCommand { get; }

    /// <summary>
    /// 是否在高级设置中启用了该工具的监控。
    /// </summary>
    public bool IsEnabled
    {
        get => _isEnabled;
        set
        {
            this.RaiseAndSetIfChanged(ref _isEnabled, value);
            this.RaisePropertyChanged(nameof(IsMonitoring));
            this.RaisePropertyChanged(nameof(IsRunningWithoutDebugPort));
            this.RaisePropertyChanged(nameof(MonitoringStatusText));
            this.RaisePropertyChanged(nameof(ConnectionStatusText));
            this.RaisePropertyChanged(nameof(ConnectionStatusToolTip));
        }
    }

    /// <summary>
    /// 全局自动化是否正在运行中。
    /// </summary>
    public bool IsRunning
    {
        get => _isRunning;
        set
        {
            this.RaiseAndSetIfChanged(ref _isRunning, value);
            this.RaisePropertyChanged(nameof(IsMonitoring));
            this.RaisePropertyChanged(nameof(IsRunningWithoutDebugPort));
            this.RaisePropertyChanged(nameof(MonitoringStatusText));
            this.RaisePropertyChanged(nameof(ConnectionStatusText));
            this.RaisePropertyChanged(nameof(ConnectionStatusToolTip));
        }
    }

    /// <summary>
    /// 是否已通过 CDP 成功连接到该工具。
    /// </summary>
    public bool IsConnected
    {
        get => _isConnected;
        set
        {
            this.RaiseAndSetIfChanged(ref _isConnected, value);
            this.RaisePropertyChanged(nameof(IsRunningWithoutDebugPort));
            this.RaisePropertyChanged(nameof(ConnectionStatusText));
            this.RaisePropertyChanged(nameof(ConnectionStatusToolTip));
        }
    }

    /// <summary>
    /// 目标应用进程当前是否已在运行（用于区分"未启动"与"已运行但未开启调试端口"）。
    /// </summary>
    public bool IsProcessRunning
    {
        get => _isProcessRunning;
        set
        {
            this.RaiseAndSetIfChanged(ref _isProcessRunning, value);
            this.RaisePropertyChanged(nameof(IsRunningWithoutDebugPort));
            this.RaisePropertyChanged(nameof(ConnectionStatusText));
            this.RaisePropertyChanged(nameof(ConnectionStatusToolTip));
        }
    }

    /// <summary>
    /// 后台探测返回的附加诊断说明。
    /// </summary>
    public string StatusHint
    {
        get => _statusHint;
        set
        {
            this.RaiseAndSetIfChanged(ref _statusHint, value ?? string.Empty);
            this.RaisePropertyChanged(nameof(ConnectionStatusToolTip));
        }
    }

    /// <summary>
    /// 是否处于"进程已运行但未开启 CDP 调试端口"的异常等待状态（界面以橙色提示并高亮调试重启按钮）。
    /// </summary>
    public bool IsRunningWithoutDebugPort => IsRunning && IsEnabled && !IsConnected && IsProcessRunning;

    /// <summary>
    /// 当前连接的 CDP 端口（未连接时为 0）。
    /// </summary>
    public int CdpPort
    {
        get => _cdpPort;
        set
        {
            this.RaiseAndSetIfChanged(ref _cdpPort, value);
            this.RaisePropertyChanged(nameof(ConnectionStatusText));
            this.RaisePropertyChanged(nameof(ConnectionStatusToolTip));
        }
    }

    /// <summary>
    /// 该工具本次运行累计确认/监控次数。
    /// </summary>
    public int ConfirmationCount
    {
        get => _confirmationCount;
        set => this.RaiseAndSetIfChanged(ref _confirmationCount, value);
    }

    /// <summary>
    /// 是否处于实际监控状态（全局运行中且该工具已启用）。
    /// </summary>
    public bool IsMonitoring => IsRunning && IsEnabled;

    /// <summary>
    /// 监控状态文本描述。
    /// </summary>
    public string MonitoringStatusText
    {
        get
        {
            if (!IsEnabled) return "未启用";
            if (!IsRunning) return "未监控";
            return "监控中";
        }
    }

    /// <summary>
    /// 连接状态文本描述。
    /// </summary>
    public string ConnectionStatusText
    {
        get
        {
            if (!IsEnabled) return "未启用";
            if (!IsRunning) return "未连接";
            if (IsConnected)
            {
                return CdpPort > 0 ? $"已连接 (端口 {CdpPort})" : "已连接";
            }
            if (IsProcessRunning)
            {
                return "已运行 · 未开调试端口";
            }
            return "未启动 (等待启动)";
        }
    }

    /// <summary>
    /// 连接状态悬停详细诊断说明。
    /// </summary>
    public string ConnectionStatusToolTip
    {
        get
        {
            if (IsRunningWithoutDebugPort)
            {
                var port = Option.Profile.DebugPort is > 0 and <= 65535
                    ? Option.Profile.DebugPort
                    : AppTargetProfile.GetDefaultDebugPort(TargetName);
                var detail = string.IsNullOrWhiteSpace(StatusHint) ? string.Empty : $"\n诊断：{StatusHint}";
                return $"检测到 {TargetName} 进程正在运行，但未开启 CDP 远程调试端口。{detail}\n" +
                       $"请点击右上角「调试重启」按钮，或使用 --remote-debugging-port={port} 参数启动。";
            }

            return string.IsNullOrWhiteSpace(StatusHint) ? ConnectionStatusText : $"{ConnectionStatusText}\n{StatusHint}";
        }
    }

    /// <summary>
    /// 更新该目标的连接与统计快照。
    /// </summary>
    public void UpdateStatus(
        bool isConnected,
        int cdpPort,
        int confirmationCount,
        bool isProcessRunning = false,
        string? statusHint = null)
    {
        IsConnected = isConnected;
        CdpPort = cdpPort;
        ConfirmationCount = confirmationCount;
        IsProcessRunning = isProcessRunning;
        StatusHint = statusHint ?? string.Empty;
    }

    /// <summary>
    /// 新一轮启动时重置计数与连接。
    /// </summary>
    public void ResetForNewRun()
    {
        ConfirmationCount = 0;
        IsConnected = false;
        IsProcessRunning = false;
        StatusHint = string.Empty;
        CdpPort = 0;
    }

    /// <summary>
    /// 停止时标记断开连接，保留确认历史计数。
    /// </summary>
    public void SetDisconnected()
    {
        IsConnected = false;
        IsProcessRunning = false;
        StatusHint = string.Empty;
        CdpPort = 0;
    }

    public void Dispose()
    {
        _disposables.Dispose();
    }
}
