using System;
using System.Windows;
using System.Windows.Interop;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Input.KeyboardAndMouse;

namespace AntigravityAutomation.Services;

/// <summary>
/// 基于 Microsoft.Windows.CsWin32 原生 PInvoke.RegisterHotKey 的全局快捷键服务实现。
/// 允许用户在 Windows 任何窗口下，通过全局热键随时唤起终端并一键批准。
/// </summary>
public sealed class GlobalHotkeyService : IGlobalHotkeyService, IDisposable
{
    private const int HOTKEY_ID = 9001;
    private const uint VK_A = 0x41; // 'A'

    private readonly ILoggingService _loggingService;
    private IntPtr _hwnd = IntPtr.Zero;
    private HwndSource? _hwndSource;
    private Action? _callback;

    public bool IsRegistered { get; private set; }

    public GlobalHotkeyService(ILoggingService loggingService)
    {
        ArgumentNullException.ThrowIfNull(loggingService);
        _loggingService = loggingService;
    }

    public bool Register(Window window, Action callback)
    {
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(callback);
        _callback = callback;

        Unregister();

        try
        {
            _hwnd = new WindowInteropHelper(window).EnsureHandle();
            _hwndSource = HwndSource.FromHwnd(_hwnd);
            _hwndSource?.AddHook(HwndHook);

            // 注册 Ctrl + Alt + A (MOD_NOREPEAT 避免长按连击)
            var modifiers = HOT_KEY_MODIFIERS.MOD_CONTROL | HOT_KEY_MODIFIERS.MOD_ALT | HOT_KEY_MODIFIERS.MOD_NOREPEAT;
            var success = PInvoke.RegisterHotKey((HWND)_hwnd, HOTKEY_ID, modifiers, VK_A);
            if (success)
            {
                IsRegistered = true;
                _loggingService.LogInfo("✓ 全局快捷键 [Ctrl + Alt + A] 注册成功！在任何窗口下均可一键激活并批准 Kimi 指令", "全局快捷键");
                return true;
            }
            else
            {
                // 回退尝试不带 MOD_NOREPEAT
                modifiers = HOT_KEY_MODIFIERS.MOD_CONTROL | HOT_KEY_MODIFIERS.MOD_ALT;
                success = PInvoke.RegisterHotKey((HWND)_hwnd, HOTKEY_ID, modifiers, VK_A);
                if (success)
                {
                    IsRegistered = true;
                    _loggingService.LogInfo("✓ 全局快捷键 [Ctrl + Alt + A] 注册成功", "全局快捷键");
                    return true;
                }
                else
                {
                    _loggingService.LogWarning("注册全局快捷键 [Ctrl + Alt + A] 失败（可能已被其他应用占用）", "全局快捷键");
                    return false;
                }
            }
        }
        catch (Exception ex)
        {
            _loggingService.LogError($"注册全局快捷键异常: {ex.Message}", "全局快捷键", ex);
            return false;
        }
    }

    public void Unregister()
    {
        if (IsRegistered && _hwnd != IntPtr.Zero)
        {
            try
            {
                PInvoke.UnregisterHotKey((HWND)_hwnd, HOTKEY_ID);
                _hwndSource?.RemoveHook(HwndHook);
            }
            catch
            {
                // 忽略注销异常
            }
            finally
            {
                IsRegistered = false;
            }
        }
    }

    private IntPtr HwndHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == (int)PInvoke.WM_HOTKEY && wParam.ToInt32() == HOTKEY_ID)
        {
            _callback?.Invoke();
            handled = true;
        }
        return IntPtr.Zero;
    }

    public void Dispose()
    {
        Unregister();
    }
}
