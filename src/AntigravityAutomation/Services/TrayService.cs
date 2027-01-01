using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Shell;
using Windows.Win32.UI.WindowsAndMessaging;

namespace AntigravityAutomation.Services;

/// <summary>
/// 基于原生 Win32 Shell_NotifyIcon + TrackPopupMenuEx 的系统托盘服务实现。
/// 零第三方依赖、零命名空间冲突，支持悬停提示动态更新、气泡通知与稳定可靠的原生右键菜单。
/// </summary>
public sealed class TrayService : ITrayService
{
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string lpString);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendMenuW(IntPtr hMenu, uint uFlags, UIntPtr uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint TrackPopupMenuEx(IntPtr hMenu, uint uFlags, int x, int y, IntPtr hwnd, IntPtr lptpm);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EndMenu();

    // Windows 10 1903+ / Windows 11 原生深色右键菜单支持（低版本系统调用失败时静默降级）。
    [DllImport("uxtheme.dll", EntryPoint = "#135")]
    private static extern int SetPreferredAppMode(int preferredAppMode);

    [DllImport("uxtheme.dll", EntryPoint = "#136")]
    private static extern void FlushMenuThemes();

    private const uint WM_NULL = 0x0000;
    private const uint WM_USER = 0x0400;
    private const uint WM_TRAYICON = WM_USER + 1024;
    private const uint TRAY_ICON_ID = 1001;

    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_LBUTTONDBLCLK = 0x0203;

    private const uint MF_STRING = 0x00000000;
    private const uint MF_SEPARATOR = 0x00000800;

    private const uint TPM_LEFTALIGN = 0x0000;
    private const uint TPM_RIGHTBUTTON = 0x0002;
    private const uint TPM_NONOTIFY = 0x0080;
    private const uint TPM_RETURNCMD = 0x0100;

    private const uint CmdRestore = 1001;
    private const uint CmdOpenClaudeScheduler = 1002;
    private const uint CmdCancelSchedule = 1003;
    private const uint CmdKimiApproveSession = 1004;
    private const uint CmdKimiApproveOnce = 1005;
    private const uint CmdExit = 1099;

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
    private bool _isContextMenuOpen;
    private bool _disposed;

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

        // 尝试为原生 Win32 托盘右键菜单启用深色主题（Windows 10 1903+ / Windows 11）。
        TryEnableDarkMenuTheme();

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

        // 注册系统托盘图标
        AddNotifyIcon(_lastTooltip);
    }

    private static void TryEnableDarkMenuTheme()
    {
        try
        {
            // PreferredAppMode.ForceDark = 2
            SetPreferredAppMode(2);
            FlushMenuThemes();
        }
        catch
        {
            // 低版本 Windows 不支持未文档化 uxtheme 入口时静默忽略，退回默认系统菜单样式。
        }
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

        if (_isContextMenuOpen)
        {
            EndMenu();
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
                // 趁外壳刚刚派发点击消息、前台授权尚在有效期内，立即捕获点击坐标并声明前台权限，
                // 再异步投递弹出原生菜单，避免在 WndProc 回调内同步阻塞外壳通知。
                var hasCursorPos = PInvoke.GetCursorPos(out var capturedPos);
                if (_hwnd != IntPtr.Zero)
                {
                    PInvoke.SetForegroundWindow((HWND)_hwnd);
                }
                _mainWindow?.Dispatcher.BeginInvoke(() =>
                    ShowContextMenu(hasCursorPos ? capturedPos : null));
                handled = true;
            }
        }

        return IntPtr.Zero;
    }

    /// <summary>
    /// 使用 Microsoft 官方推荐的 Win32 托盘菜单模式（KB135788）：
    /// SetForegroundWindow(_hwnd) → TrackPopupMenuEx → PostMessage(_hwnd, WM_NULL)。
    /// 无论主窗口处于显示、最小化、隐藏至托盘，还是图标位于系统托盘折叠区（^），
    /// 菜单都不会闪退，且点击菜单外任意位置可稳定自动收起。
    /// </summary>
    private void ShowContextMenu(System.Drawing.Point? capturedPos = null)
    {
        if (_disposed || _hwnd == IntPtr.Zero || _isContextMenuOpen)
        {
            return;
        }

        var hMenu = CreatePopupMenu();
        if (hMenu == IntPtr.Zero)
        {
            return;
        }

        uint selectedCommand = 0;
        _isContextMenuOpen = true;
        try
        {
            AppendMenuW(hMenu, MF_STRING, (UIntPtr)CmdRestore, "🖥️ 显示主控制台");
            AppendMenuW(hMenu, MF_STRING, (UIntPtr)CmdOpenClaudeScheduler, "⏱️ 打开 CLI 终端调度与智能审批");
            AppendMenuW(hMenu, MF_STRING, (UIntPtr)CmdCancelSchedule, "⏹️ 取消当前定时任务");
            AppendMenuW(hMenu, MF_SEPARATOR, UIntPtr.Zero, null);
            AppendMenuW(hMenu, MF_STRING, (UIntPtr)CmdKimiApproveSession, "⚡ 快速批准 Kimi (选项 2: 会话)");
            AppendMenuW(hMenu, MF_STRING, (UIntPtr)CmdKimiApproveOnce, "⚡ 快速批准 Kimi (选项 1: 单次)");
            AppendMenuW(hMenu, MF_SEPARATOR, UIntPtr.Zero, null);
            AppendMenuW(hMenu, MF_STRING, (UIntPtr)CmdExit, "❌ 退出程序");

            System.Drawing.Point cursorPos;
            if (capturedPos.HasValue)
            {
                cursorPos = capturedPos.Value;
            }
            else if (!PInvoke.GetCursorPos(out cursorPos))
            {
                return;
            }

            // 关键（KB135788）：先将托盘所属窗口置前再调用 TrackPopupMenuEx，完成后投递 WM_NULL 刷新菜单切换状态。
            PInvoke.SetForegroundWindow((HWND)_hwnd);
            selectedCommand = TrackPopupMenuEx(
                hMenu,
                TPM_LEFTALIGN | TPM_RIGHTBUTTON | TPM_RETURNCMD | TPM_NONOTIFY,
                cursorPos.X,
                cursorPos.Y,
                _hwnd,
                IntPtr.Zero);
            PInvoke.PostMessage((HWND)_hwnd, WM_NULL, default, default);
        }
        finally
        {
            _isContextMenuOpen = false;
            DestroyMenu(hMenu);
        }

        if (selectedCommand != 0)
        {
            ExecuteContextMenuCommand(selectedCommand);
        }
    }

    private void ExecuteContextMenuCommand(uint commandId)
    {
        switch (commandId)
        {
            case CmdRestore:
                RestoreFromTray();
                break;

            case CmdOpenClaudeScheduler:
                RestoreFromTray();
                _openClaudeSchedulerAction?.Invoke();
                break;

            case CmdCancelSchedule:
            {
                var toolName = _schedulerService.ActiveConfig?.TargetCliDisplayName ?? "CLI";
                _schedulerService.CancelSchedule();
                UpdateTooltip(DefaultTooltip);
                ShowNotification("已取消定时", $"{toolName} 终端定时任务已中止。");
                break;
            }

            case CmdKimiApproveSession:
                _ = QuickApproveKimiSafeAsync(2);
                break;

            case CmdKimiApproveOnce:
                _ = QuickApproveKimiSafeAsync(1);
                break;

            case CmdExit:
                if (_exitApplicationAction != null)
                {
                    _exitApplicationAction.Invoke();
                }
                else
                {
                    System.Windows.Application.Current.Shutdown();
                }
                break;
        }
    }

    private async Task QuickApproveKimiSafeAsync(int option)
    {
        try
        {
            await _kimiWatcherService.QuickApproveAsync(null, option);
        }
        catch
        {
            // 快速批准异常由服务内部记录，避免托盘菜单后台任务触发未观察异常。
        }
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

        if (_isContextMenuOpen)
        {
            EndMenu();
        }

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
