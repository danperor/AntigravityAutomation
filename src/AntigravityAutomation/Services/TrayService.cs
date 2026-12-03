using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Shell;
using Windows.Win32.UI.WindowsAndMessaging;

namespace AntigravityAutomation.Services;

/// <summary>
/// 基于原生 Win32 Shell_NotifyIcon 的系统托盘服务实现。
/// 零第三方依赖、零命名空间冲突，支持悬停提示动态更新、气泡通知与深色右键菜单。
/// </summary>
public sealed class TrayService : ITrayService
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string lpString);

    private const uint WM_USER = 0x0400;
    private const uint WM_TRAYICON = WM_USER + 1024;
    private const uint TRAY_ICON_ID = 1001;

    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_LBUTTONDBLCLK = 0x0203;

    private const string DefaultTooltip = "Antigravity 自动确认工具 - 就绪";

    private readonly IClaudeSchedulerService _schedulerService;
    private readonly IKimiTerminalWatcherService _kimiWatcherService;
    private readonly List<Window> _hiddenOwnedWindows = new();
    private Window? _mainWindow;
    private Action? _openClaudeSchedulerAction;
    private Action? _exitApplicationAction;
    private IntPtr _hwnd;
    private HwndSource? _hwndSource;
    private DestroyIconSafeHandle? _iconHandle;
    private HICON _hIcon = HICON.Null;
    private uint _taskbarCreatedMessage;
    private string _lastTooltip = DefaultTooltip;
    private WindowState _restoreWindowState = WindowState.Normal;
    private bool _isInitialized;
    private bool _isIconAdded;
    private bool _hasShownTrayHint;
    private bool _disposed;
    private ContextMenu? _trayContextMenu;

    public TrayService(
        IClaudeSchedulerService schedulerService,
        IKimiTerminalWatcherService kimiWatcherService)
    {
        _schedulerService = schedulerService ?? throw new ArgumentNullException(nameof(schedulerService));
        _kimiWatcherService = kimiWatcherService ?? throw new ArgumentNullException(nameof(kimiWatcherService));

        // 订阅调度器每秒倒计时更新，同步托盘 Tooltip
        _schedulerService.CountdownTick += OnSchedulerCountdownTick;
        _schedulerService.ExecutionCompleted += OnSchedulerExecutionCompleted;
    }

    public void Initialize(Window mainWindow, Action openClaudeSchedulerAction, Action? exitApplicationAction = null)
    {
        if (_isInitialized)
        {
            return;
        }

        _mainWindow = mainWindow ?? throw new ArgumentNullException(nameof(mainWindow));
        _openClaudeSchedulerAction = openClaudeSchedulerAction;
        _exitApplicationAction = exitApplicationAction;
        _isInitialized = true;

        if (_mainWindow.WindowState != WindowState.Minimized)
        {
            _restoreWindowState = _mainWindow.WindowState;
        }
        _mainWindow.StateChanged += OnMainWindowStateChanged;
        _mainWindow.Closed += OnMainWindowClosed;

        _hwnd = new WindowInteropHelper(_mainWindow).EnsureHandle();
        _hwndSource = HwndSource.FromHwnd(_hwnd);
        _hwndSource?.AddHook(WndProc);
        _taskbarCreatedMessage = RegisterWindowMessage("TaskbarCreated");

        // 提取应用程序默认图标（优先从编译产物 exe 提取嵌入的 ApplicationIcon，无需 System.Drawing.Common 依赖）
        var candidateExe = Path.Combine(AppContext.BaseDirectory, "AntigravityAutomation.exe");
        var exePath = File.Exists(candidateExe) ? candidateExe : Environment.ProcessPath;
        if (!string.IsNullOrEmpty(exePath) && File.Exists(exePath))
        {
            _iconHandle = PInvoke.ExtractIcon(exePath, 0);
            if (_iconHandle != null && !_iconHandle.IsInvalid)
            {
                _hIcon = (HICON)_iconHandle.DangerousGetHandle();
            }
        }
        if (_hIcon.IsNull)
        {
            _hIcon = PInvoke.LoadIcon(HINSTANCE.Null, PInvoke.IDI_APPLICATION);
        }

        // 构建深色主题托盘右键菜单
        BuildTrayContextMenu();

        // 注册系统托盘图标
        AddNotifyIcon(_lastTooltip);
    }

    public void UpdateTooltip(string tipText)
    {
        _lastTooltip = string.IsNullOrWhiteSpace(tipText) ? DefaultTooltip : tipText;

        if (!_isIconAdded || _hwnd == IntPtr.Zero)
        {
            return;
        }

        var data = CreateNotifyData();
        data.uFlags = NOTIFY_ICON_DATA_FLAGS.NIF_TIP;
        data.szTip = _lastTooltip.Length > 120 ? string.Concat(_lastTooltip.AsSpan(0, 117), "...") : _lastTooltip;

        PInvoke.Shell_NotifyIcon(NOTIFY_ICON_MESSAGE.NIM_MODIFY, in data);
    }

    public void ShowNotification(string title, string message, bool isWarning = false)
    {
        if (!_isIconAdded || _hwnd == IntPtr.Zero)
        {
            return;
        }

        var data = CreateNotifyData();
        data.uFlags = NOTIFY_ICON_DATA_FLAGS.NIF_INFO;
        data.szInfoTitle = title.Length > 60 ? string.Concat(title.AsSpan(0, 57), "...") : title;
        data.szInfo = message.Length > 250 ? string.Concat(message.AsSpan(0, 247), "...") : message;
        data.dwInfoFlags = isWarning ? NOTIFY_ICON_INFOTIP_FLAGS.NIIF_WARNING : NOTIFY_ICON_INFOTIP_FLAGS.NIIF_INFO;

        PInvoke.Shell_NotifyIcon(NOTIFY_ICON_MESSAGE.NIM_MODIFY, in data);
    }

    public void MinimizeToTray()
    {
        if (_mainWindow == null)
        {
            return;
        }

        if (!_mainWindow.Dispatcher.CheckAccess())
        {
            _mainWindow.Dispatcher.Invoke(MinimizeToTray);
            return;
        }

        if (!_isIconAdded && _hwnd != IntPtr.Zero)
        {
            AddNotifyIcon(_lastTooltip);
        }

        if (_mainWindow.WindowState != WindowState.Minimized)
        {
            _restoreWindowState = _mainWindow.WindowState;
        }

        // 清理已关闭的旧子窗口记录，并将当前仍可见的子窗口一并隐藏到托盘
        _hiddenOwnedWindows.RemoveAll(w => !w.IsLoaded);
        foreach (Window owned in _mainWindow.OwnedWindows)
        {
            if (owned.IsVisible)
            {
                if (!_hiddenOwnedWindows.Contains(owned))
                {
                    _hiddenOwnedWindows.Add(owned);
                }
                owned.Hide();
            }
        }

        // 先 Hide 再取消 ShowInTaskbar：彻底从屏幕和任务栏隐藏，同时避免窗口状态闪烁
        if (_mainWindow.IsVisible)
        {
            _mainWindow.Hide();
        }
        if (_mainWindow.ShowInTaskbar)
        {
            _mainWindow.ShowInTaskbar = false;
        }

        if (_schedulerService.IsRunning)
        {
            var toolName = _schedulerService.ActiveConfig?.TargetCliDisplayName ?? "CLI";
            var remain = _schedulerService.RemainingTime;
            ShowNotification("已转入后台运行", $"{toolName} 定时任务正在执行中 (剩余: {remain:hh\\:mm\\:ss})");
        }
        else if (!_hasShownTrayHint)
        {
            _hasShownTrayHint = true;
            ShowNotification("已最小化到系统托盘", "点击托盘图标可恢复主窗口，右键托盘图标选择“退出程序”可完全退出。");
        }
    }

    public void RestoreFromTray()
    {
        if (_mainWindow == null)
        {
            return;
        }

        if (!_mainWindow.Dispatcher.CheckAccess())
        {
            _mainWindow.Dispatcher.Invoke(RestoreFromTray);
            return;
        }

        if (_trayContextMenu != null && _trayContextMenu.IsOpen)
        {
            _trayContextMenu.IsOpen = false;
        }

        if (!_mainWindow.ShowInTaskbar)
        {
            _mainWindow.ShowInTaskbar = true;
        }
        if (!_mainWindow.IsVisible)
        {
            _mainWindow.Show();
        }
        if (_mainWindow.WindowState == WindowState.Minimized)
        {
            _mainWindow.WindowState = _restoreWindowState;
        }

        if (_hiddenOwnedWindows.Count > 0)
        {
            foreach (var child in _hiddenOwnedWindows)
            {
                if (child.IsLoaded && !child.IsVisible)
                {
                    child.Show();
                }
            }
            _hiddenOwnedWindows.Clear();
        }

        _mainWindow.Activate();
        if (_hwnd != IntPtr.Zero)
        {
            PInvoke.SetForegroundWindow((HWND)_hwnd);
            PInvoke.BringWindowToTop((HWND)_hwnd);
        }
    }

    private void OnMainWindowStateChanged(object? sender, EventArgs e)
    {
        if (_mainWindow != null && _mainWindow.WindowState != WindowState.Minimized)
        {
            _restoreWindowState = _mainWindow.WindowState;
        }
    }

    private void OnMainWindowClosed(object? sender, EventArgs e)
    {
        RemoveNotifyIcon();
    }

    private void AddNotifyIcon(string initialTip)
    {
        var data = CreateNotifyData();
        data.uFlags = NOTIFY_ICON_DATA_FLAGS.NIF_MESSAGE | NOTIFY_ICON_DATA_FLAGS.NIF_ICON | NOTIFY_ICON_DATA_FLAGS.NIF_TIP;
        data.uCallbackMessage = WM_TRAYICON;
        data.hIcon = _hIcon;
        data.szTip = initialTip.Length > 120 ? string.Concat(initialTip.AsSpan(0, 117), "...") : initialTip;

        _isIconAdded = PInvoke.Shell_NotifyIcon(NOTIFY_ICON_MESSAGE.NIM_ADD, in data);
    }

    private void RemoveNotifyIcon()
    {
        if (!_isIconAdded || _hwnd == IntPtr.Zero)
        {
            return;
        }

        var data = CreateNotifyData();
        PInvoke.Shell_NotifyIcon(NOTIFY_ICON_MESSAGE.NIM_DELETE, in data);
        _isIconAdded = false;
    }

    private NOTIFYICONDATAW CreateNotifyData()
    {
        return new NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
            hWnd = (HWND)_hwnd,
            uID = TRAY_ICON_ID,
            szTip = string.Empty,
            szInfo = string.Empty,
            szInfoTitle = string.Empty
        };
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_taskbarCreatedMessage != 0 && (uint)msg == _taskbarCreatedMessage)
        {
            // 资源管理器重启后自动重新注册托盘图标，防止隐藏窗口无法找回
            _isIconAdded = false;
            AddNotifyIcon(_lastTooltip);
            return IntPtr.Zero;
        }

        if (msg == (int)WM_TRAYICON)
        {
            var eventType = (int)(lParam.ToInt64() & 0xFFFF);
            if (eventType == WM_LBUTTONDBLCLK || eventType == WM_LBUTTONUP)
            {
                RestoreFromTray();
                handled = true;
            }
            else if (eventType == WM_RBUTTONUP)
            {
                ShowContextMenu();
                handled = true;
            }
        }

        return IntPtr.Zero;
    }

    private void ShowContextMenu()
    {
        if (_trayContextMenu == null)
        {
            return;
        }

        PInvoke.SetForegroundWindow((HWND)_hwnd);
        _trayContextMenu.IsOpen = false;
        _trayContextMenu.Placement = PlacementMode.MousePoint;
        _trayContextMenu.IsOpen = true;

        // 主窗口隐藏时，将菜单对应的 Popup 窗口设为前台窗口，确保点击菜单外任意位置可自动收起菜单
        if (PresentationSource.FromVisual(_trayContextMenu) is HwndSource popupSource)
        {
            PInvoke.SetForegroundWindow((HWND)popupSource.Handle);
        }
    }

    private void BuildTrayContextMenu()
    {
        var menu = new ContextMenu
        {
            Background = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#2D2D3F")),
            Foreground = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#E0E0E0")),
            BorderBrush = new SolidColorBrush((System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString("#3F3F55")),
            BorderThickness = new Thickness(1),
            FontSize = 13
        };

        var itemRestore = new MenuItem { Header = "🖥️ 显示主控制台" };
        itemRestore.Click += (_, _) => RestoreFromTray();
        menu.Items.Add(itemRestore);

        var itemClaude = new MenuItem { Header = "⏱️ 打开 CLI 终端调度与智能审批" };
        itemClaude.Click += (_, _) =>
        {
            RestoreFromTray();
            _openClaudeSchedulerAction?.Invoke();
        };
        menu.Items.Add(itemClaude);

        var itemCancel = new MenuItem { Header = "⏹️ 取消当前定时任务" };
        itemCancel.Click += (_, _) =>
        {
            var toolName = _schedulerService.ActiveConfig?.TargetCliDisplayName ?? "CLI";
            _schedulerService.CancelSchedule();
            UpdateTooltip(DefaultTooltip);
            ShowNotification("已取消定时", $"{toolName} 终端定时任务已中止。");
        };
        menu.Items.Add(itemCancel);

        menu.Items.Add(new Separator());

        var itemKimiSession = new MenuItem { Header = "⚡ 快速批准 Kimi (选项 2: 会话)" };
        itemKimiSession.Click += async (_, _) =>
        {
            await _kimiWatcherService.QuickApproveAsync(null, 2);
        };
        menu.Items.Add(itemKimiSession);

        var itemKimiOnce = new MenuItem { Header = "⚡ 快速批准 Kimi (选项 1: 单次)" };
        itemKimiOnce.Click += async (_, _) =>
        {
            await _kimiWatcherService.QuickApproveAsync(null, 1);
        };
        menu.Items.Add(itemKimiOnce);

        menu.Items.Add(new Separator());

        var itemExit = new MenuItem { Header = "❌ 退出程序" };
        itemExit.Click += (_, _) =>
        {
            if (_trayContextMenu != null)
            {
                _trayContextMenu.IsOpen = false;
            }

            if (_exitApplicationAction != null)
            {
                _exitApplicationAction.Invoke();
            }
            else
            {
                System.Windows.Application.Current.Shutdown();
            }
        };
        menu.Items.Add(itemExit);

        _trayContextMenu = menu;
    }

    private void OnSchedulerCountdownTick(object? sender, TimeSpan remaining)
    {
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            var toolName = _schedulerService.ActiveConfig?.TargetCliDisplayName ?? "CLI";
            var stagePrefix = _schedulerService.TotalStagesCount > 1
                ? $"[阶段 {_schedulerService.CurrentStageIndex}/{_schedulerService.TotalStagesCount}] "
                : string.Empty;
            var remStr = $"{(int)Math.Max(0, remaining.TotalHours):D2}:{Math.Max(0, remaining.Minutes):D2}:{Math.Max(0, remaining.Seconds):D2}";
            var tip = _schedulerService.IsRunning
                ? $"{toolName} {stagePrefix}剩余 {remStr} (PID: {_schedulerService.ActiveConfig?.TargetProcessId})"
                : DefaultTooltip;
            UpdateTooltip(tip);
        });
    }

    private void OnSchedulerExecutionCompleted(object? sender, (bool Success, string Message) e)
    {
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            var toolName = _schedulerService.ActiveConfig?.TargetCliDisplayName ?? "CLI";
            var title = e.Success ? $"{toolName} 指令注入成功" : $"{toolName} 指令注入失败";
            ShowNotification(title, e.Message);
            UpdateTooltip(DefaultTooltip);
        });
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        _schedulerService.CountdownTick -= OnSchedulerCountdownTick;
        _schedulerService.ExecutionCompleted -= OnSchedulerExecutionCompleted;
        if (_mainWindow != null)
        {
            _mainWindow.StateChanged -= OnMainWindowStateChanged;
            _mainWindow.Closed -= OnMainWindowClosed;
        }
        RemoveNotifyIcon();
        _iconHandle?.Dispose();
        _hwndSource?.RemoveHook(WndProc);
    }
}
