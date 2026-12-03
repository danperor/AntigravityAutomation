using System;
using System.Runtime.InteropServices;
using System.Threading;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Input.KeyboardAndMouse;
using Windows.Win32.UI.WindowsAndMessaging;
using AntigravityAutomation.Services;

namespace AntigravityAutomation.Services;

/// <summary>
/// 物理屏幕坐标结构体。
/// </summary>
[StructLayout(LayoutKind.Sequential)]
public struct PhysicalPoint
{
    public int X;
    public int Y;

    public PhysicalPoint(int x, int y)
    {
        X = x;
        Y = y;
    }

    public override string ToString() => $"({X}, {Y})";
}

/// <summary>
/// 工业级物理光标与窗口焦点安全守护器（基于 Microsoft.Windows.CsWin32 现代化重构）。
/// 彻底解决多显示器负坐标、DPI 虚拟化截断归零、(0, 0) 误复原、以及强行拽回用户正在操作鼠标等问题。
/// </summary>
public static class SafeCursorManager
{
    /// <summary>
    /// 获取前台窗口句柄。
    /// </summary>
    public static IntPtr GetForegroundWindow() => (IntPtr)PInvoke.GetForegroundWindow();

    /// <summary>
    /// 设置前台窗口。
    /// </summary>
    public static bool SetForegroundWindow(IntPtr hWnd) => PInvoke.SetForegroundWindow((HWND)hWnd);

    /// <summary>
    /// 校验句柄是否为有效窗口。
    /// </summary>
    public static bool IsWindow(IntPtr hWnd) => PInvoke.IsWindow((HWND)hWnd);

    /// <summary>
    /// 强行将指定窗口置顶并激活到前台获取输入焦点（结合 AttachThreadInput 突破 Windows 前台锁定限制）。
    /// </summary>
    public static void ForceForegroundWindow(IntPtr hwnd)
    {
        var h = (HWND)hwnd;
        if (hwnd == IntPtr.Zero || !PInvoke.IsWindow(h)) return;

        if (PInvoke.IsIconic(h))
        {
            PInvoke.ShowWindow(h, SHOW_WINDOW_CMD.SW_RESTORE);
        }
        else if (!PInvoke.IsWindowVisible(h))
        {
            PInvoke.ShowWindow(h, SHOW_WINDOW_CMD.SW_SHOW);
        }

        var foregroundWindow = PInvoke.GetForegroundWindow();
        var foregroundThreadId = !foregroundWindow.IsNull ? PInvoke.GetWindowThreadProcessId(foregroundWindow, out _) : 0;
        var currentThreadId = PInvoke.GetCurrentThreadId();
        var targetThreadId = PInvoke.GetWindowThreadProcessId(h, out _);

        if (targetThreadId == 0) return;

        bool attachedCurrent = false;
        bool attachedForeground = false;

        try
        {
            if (currentThreadId != targetThreadId)
            {
                attachedCurrent = PInvoke.AttachThreadInput(currentThreadId, targetThreadId, true);
            }
            if (foregroundThreadId != 0 && foregroundThreadId != targetThreadId && foregroundThreadId != currentThreadId)
            {
                attachedForeground = PInvoke.AttachThreadInput(foregroundThreadId, targetThreadId, true);
            }

            PInvoke.SetForegroundWindow(h);
            PInvoke.BringWindowToTop(h);
        }
        finally
        {
            if (attachedForeground)
            {
                PInvoke.AttachThreadInput(foregroundThreadId, targetThreadId, false);
            }
            if (attachedCurrent)
            {
                PInvoke.AttachThreadInput(currentThreadId, targetThreadId, false);
            }
        }
    }

    /// <summary>
    /// 获取由所有显示器组合而成的完整虚拟桌面边界矩形 (Left, Top, Right, Bottom)。
    /// </summary>
    public static (int Left, int Top, int Right, int Bottom) GetVirtualScreenBounds()
    {
        int left = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_XVIRTUALSCREEN);
        int top = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_YVIRTUALSCREEN);
        int width = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_CXVIRTUALSCREEN);
        int height = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_CYVIRTUALSCREEN);

        return (left, top, left + width, top + height);
    }

    /// <summary>
    /// 严密校验物理屏幕坐标的合法性：
    /// 1. 绝对拦截 (0, 0) 原点坐标（绝大多数为 struct 默认值或窗口重绘失焦导致的异常值）；
    /// 2. 必须处于当前多显示器虚拟桌面的实际物理边界矩形内。
    /// </summary>
    public static bool IsValidScreenCoordinate(PhysicalPoint pt)
    {
        // 关键防御 1：坚决封杀 (0, 0)。
        // 正常人操控鼠标极少停留在主屏最左上角的单个像素；(0, 0) 几乎全部来自 default(POINT) 或采信失败
        if (pt.X == 0 && pt.Y == 0)
        {
            return false;
        }

        // 关键防御 2：多屏幕虚拟桌面边界校验
        var (left, top, right, bottom) = GetVirtualScreenBounds();
        if (pt.X < left || pt.X >= right || pt.Y < top || pt.Y >= bottom)
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// 安全采集物理光标位置（优先使用跨 DPI 物理级硬件 API，并校验多屏有效性）。
    /// </summary>
    public static bool TryGetPhysicalCursorPos(out PhysicalPoint pos)
    {
        pos = default;
        try
        {
            // 物理级 API 优先（免疫多显示器跨屏负坐标与不同 DPI 缩放比例干扰）
            if (PInvoke.GetPhysicalCursorPos(out var pt))
            {
                var candidate = new PhysicalPoint(pt.X, pt.Y);
                if (IsValidScreenCoordinate(candidate))
                {
                    pos = candidate;
                    return true;
                }
            }
        }
        catch
        {
            // 降级回退
        }

        try
        {
            if (PInvoke.GetCursorPos(out var pt))
            {
                var candidate = new PhysicalPoint(pt.X, pt.Y);
                if (IsValidScreenCoordinate(candidate))
                {
                    pos = candidate;
                    return true;
                }
            }
        }
        catch
        {
            // 忽略
        }

        return false;
    }

    /// <summary>
    /// 安全设置物理光标位置（若目标坐标无效或越界，坚决拦截以防止甩向主屏左上角）。
    /// </summary>
    public static bool TrySetPhysicalCursorPos(int x, int y, ILoggingService? logger = null)
    {
        var target = new PhysicalPoint(x, y);
        if (!IsValidScreenCoordinate(target))
        {
            logger?.LogWarning($"[SafeCursor] 拦截到不安全的恢复目标坐标 {target}，已拒绝移动以防止光标漂移到主屏角落！", "光标守护");
            return false;
        }

        try
        {
            if (PInvoke.SetPhysicalCursorPos(x, y))
            {
                return true;
            }
        }
        catch
        {
            // 降级回退
        }

        try
        {
            return PInvoke.SetCursorPos(x, y);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 在指定物理屏幕坐标执行安全的物理点击（按下 + 抬起）。
    /// </summary>
    public static bool ClickPhysical(int x, int y, ILoggingService? logger = null)
    {
        if (!TrySetPhysicalCursorPos(x, y, logger))
        {
            return false;
        }

        try
        {
            // 合成鼠标点击会被 GetLastInputInfo 计入"用户活动"，注入前打标以做污染补偿
            UserIdleGuard.MarkSyntheticInput();
            PInvoke.mouse_event(MOUSE_EVENT_FLAGS.MOUSEEVENTF_LEFTDOWN, 0, 0, 0, 0);
            Thread.Sleep(20);
            PInvoke.mouse_event(MOUSE_EVENT_FLAGS.MOUSEEVENTF_LEFTUP, 0, 0, 0, 0);
            return true;
        }
        catch (Exception ex)
        {
            logger?.LogWarning($"[SafeCursor] 物理点击派发异常: {ex.Message}", "光标守护");
            return false;
        }
    }

    /// <summary>
    /// 获取用户自上次物理键盘/鼠标输入以来所经过的毫秒数。
    /// </summary>
    public static uint GetLastInputElapsedMilliseconds()
    {
        // 统一委托 UserIdleGuard：API 失败时保守返回 0（视为"用户刚操作"），
        // 并做合成输入污染补偿，绝不返回 uint.MaxValue 造成静默永久放行。
        return UserIdleGuard.GetEffectiveIdleMilliseconds();
    }

    /// <summary>
    /// 校验指定前台窗口是否为可安全恢复的常规工作窗口（排除任务栏、开始菜单、桌面等系统容器）。
    /// </summary>
    public static bool IsRestorableWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !PInvoke.IsWindow((HWND)hwnd)) return false;

        Span<char> buffer = stackalloc char[256];
        unsafe
        {
            fixed (char* p = buffer)
            {
                int len = PInvoke.GetClassName((HWND)hwnd, p, buffer.Length);
                if (len > 0)
                {
                    var cls = new string(buffer[..len]);
                    if (cls == "Shell_TrayWnd" ||
                        cls == "Progman" ||
                        cls == "WorkerW" ||
                        cls == "Windows.UI.Core.CoreWindow" ||
                        cls == "DV2ControlHost")
                    {
                        return false;
                    }
                }
            }
        }
        return true;
    }

    /// <summary>
    /// 开启一个光标与焦点安全作用域。
    /// </summary>
    public static SafeCursorScope BeginScope(ILoggingService? logger = null, bool forceRestorePosition = true, bool restoreForeground = true)
    {
        return new SafeCursorScope(logger, forceRestorePosition, restoreForeground);
    }
}

/// <summary>
/// 光标与前台窗口焦点守护作用域（IDisposable）。
/// 确保在任何前台调度、跨窗口注入或物理点击操作结束后，光标与焦点能安全精准复原，且绝不漂移。
/// </summary>
public sealed class SafeCursorScope : IDisposable
{
    private readonly ILoggingService? _logger;
    private readonly bool _forceRestorePosition;
    private readonly bool _restoreForeground;
    private readonly PhysicalPoint _initialCursorPos;
    private readonly bool _hasValidInitialPos;
    private readonly IntPtr _initialForegroundWnd;
    private bool _automationMovedCursor;
    private PhysicalPoint _lastAutomationTargetPos;
    private bool _disposed;

    public PhysicalPoint InitialCursorPosition => _initialCursorPos;
    public bool HasValidInitialPosition => _hasValidInitialPos;
    public IntPtr InitialForegroundWindow => _initialForegroundWnd;

    public SafeCursorScope(ILoggingService? logger = null, bool forceRestorePosition = true, bool restoreForeground = true)
    {
        _logger = logger;
        _forceRestorePosition = forceRestorePosition;
        _restoreForeground = restoreForeground;
        _hasValidInitialPos = SafeCursorManager.TryGetPhysicalCursorPos(out _initialCursorPos);
        _initialForegroundWnd = SafeCursorManager.GetForegroundWindow();
    }

    /// <summary>
    /// 自动化主动移动物理鼠标（例如点击终端客户区以激活文本输入光标）。
    /// </summary>
    public bool MoveCursorTo(int x, int y)
    {
        if (SafeCursorManager.TrySetPhysicalCursorPos(x, y, _logger))
        {
            _automationMovedCursor = true;
            _lastAutomationTargetPos = new PhysicalPoint(x, y);
            return true;
        }
        return false;
    }

    /// <summary>
    /// 自动化在指定物理屏幕坐标执行点击（激活窗口或文本输入光标）。
    /// </summary>
    public bool ClickAt(int x, int y)
    {
        if (SafeCursorManager.ClickPhysical(x, y, _logger))
        {
            _automationMovedCursor = true;
            _lastAutomationTargetPos = new PhysicalPoint(x, y);
            return true;
        }
        return false;
    }

    /// <summary>
    /// 安全复原物理鼠标与前台焦点。
    /// </summary>
    public void Restore()
    {
        if (_disposed) return;
        _disposed = true;

        // 1. 物理鼠标光标安全复原
        if (_hasValidInitialPos && SafeCursorManager.IsValidScreenCoordinate(_initialCursorPos))
        {
            if (_automationMovedCursor)
            {
                // 若自动化主动移动过鼠标，核验当前鼠标位置是否仍在目标落点附近（说明用户期间未介入抢夺）
                if (SafeCursorManager.TryGetPhysicalCursorPos(out var curPos))
                {
                    var dx = Math.Abs(curPos.X - _lastAutomationTargetPos.X);
                    var dy = Math.Abs(curPos.Y - _lastAutomationTargetPos.Y);
                    if (dx <= 35 && dy <= 35)
                    {
                        // 用户手没有大幅滑动鼠标，安全将鼠标移回初始位置
                        SafeCursorManager.TrySetPhysicalCursorPos(_initialCursorPos.X, _initialCursorPos.Y, _logger);
                    }
                    else
                    {
                        _logger?.LogInfo($"[SafeCursor] 用户已主动移动鼠标至 {curPos}，取消复原以尊重用户当前操作", "光标守护");
                    }
                }
            }
            else if (_forceRestorePosition)
            {
                // 处于明确要求记录并复原鼠标的流程中（如多任务后台切屏审批）
                if (SafeCursorManager.TryGetPhysicalCursorPos(out var curPos))
                {
                    // 如果当前鼠标就在初始位置附近（例如没有大幅变化），无需画蛇添足
                    var dx = Math.Abs(curPos.X - _initialCursorPos.X);
                    var dy = Math.Abs(curPos.Y - _initialCursorPos.Y);
                    if (dx > 5 || dy > 5)
                    {
                        // 检查这期间用户是否正在剧烈操作键盘鼠标（最近 150ms 内有物理输入）
                        var recentIdle = SafeCursorManager.GetLastInputElapsedMilliseconds();
                        if (recentIdle > 150)
                        {
                            // 用户当前处于静止状态，安全复原到执行前的物理坐标
                            SafeCursorManager.TrySetPhysicalCursorPos(_initialCursorPos.X, _initialCursorPos.Y, _logger);
                        }
                        else
                        {
                            _logger?.LogInfo($"[SafeCursor] 检测到用户当前有实时物理键鼠输入 (闲置: {recentIdle}ms)，跳过鼠标坐标复原以防冲突", "光标守护");
                        }
                    }
                }
            }
        }

        // 2. 窗口前台焦点安全复原
        if (_restoreForeground && _initialForegroundWnd != IntPtr.Zero)
        {
            var curFg = SafeCursorManager.GetForegroundWindow();
            if (curFg != _initialForegroundWnd && SafeCursorManager.IsRestorableWindow(_initialForegroundWnd))
            {
                SafeCursorManager.SetForegroundWindow(_initialForegroundWnd);
            }
        }
    }

    public void Dispose()
    {
        Restore();
    }
}
