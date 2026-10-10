using System;
using System.Windows;

namespace AntigravityAutomation.Services;

/// <summary>
/// 全局快捷键注册与监听服务接口。
/// </summary>
public interface IGlobalHotkeyService
{
    /// <summary>
    /// 全局快捷键是否已成功注册并生效。
    /// </summary>
    bool IsRegistered { get; }

    /// <summary>
    /// 注册全局快捷键（默认 Ctrl + Alt + A）。
    /// </summary>
    /// <param name="window">承载消息钩子的 WPF 窗口。</param>
    /// <param name="callback">快捷键按下时的回调。</param>
    /// <returns>注册是否成功。</returns>
    bool Register(Window window, Action callback);

    /// <summary>
    /// 注销全局快捷键。
    /// </summary>
    void Unregister();
}
