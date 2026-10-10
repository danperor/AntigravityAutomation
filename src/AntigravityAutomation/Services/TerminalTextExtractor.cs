using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;

using Windows.Win32;
using Windows.Win32.Foundation;

namespace AntigravityAutomation.Services;

/// <summary>
/// 终端控制台文本提取器。
/// 穿透 Windows Terminal (XAML Islands) 与控制台进程树，精准嗅探终端缓冲区文本。
/// </summary>
public static class TerminalTextExtractor
{

    /// <summary>
    /// 从指定终端窗口或进程中提取文本内容。
    /// 会深度扫描所有 TermControl 实例，若检测到 Kimi 打断提示特征则优先直接返回该命中缓冲区。
    /// </summary>
    public static string? ExtractText(IntPtr hwnd, int processId = 0, ILoggingService? loggingService = null)
    {
        if (hwnd == IntPtr.Zero && processId <= 0) return null;

        if (processId <= 0 && hwnd != IntPtr.Zero)
        {
            PInvoke.GetWindowThreadProcessId((HWND)hwnd, out var pid);
            processId = (int)pid;
        }

        var termElements = new List<AutomationElement>();

        // 策略 1: 优先在目标顶级 HWND 及子窗口树中高速定位 TermControl (耗时通常 < 15ms，绝不阻塞桌面全局)
        if (hwnd != IntPtr.Zero)
        {
            try
            {
                var rootEl = AutomationElement.FromHandle(hwnd);
                if (rootEl != null)
                {
                    var termCondition = new PropertyCondition(AutomationElement.ClassNameProperty, "TermControl");
                    var found = rootEl.FindAll(TreeScope.Descendants, termCondition);
                    foreach (AutomationElement el in found)
                    {
                        termElements.Add(el);
                    }
                }
            }
            catch { }

            if (termElements.Count == 0)
            {
                try
                {
                    var childHwnds = new List<IntPtr>();
                    PInvoke.EnumChildWindows((HWND)hwnd, (child, _) =>
                    {
                        childHwnds.Add((IntPtr)child);
                        return true;
                    }, 0);

                    foreach (var childHwnd in childHwnds)
                    {
                        try
                        {
                            var childEl = AutomationElement.FromHandle(childHwnd);
                            if (childEl != null)
                            {
                                var termCondition = new PropertyCondition(AutomationElement.ClassNameProperty, "TermControl");
                                var found = childEl.FindAll(TreeScope.Descendants, termCondition);
                                foreach (AutomationElement el in found)
                                {
                                    termElements.Add(el);
                                }
                            }
                        }
                        catch { }
                    }
                }
                catch { }
            }
        }

        // 策略 2: 兜底从桌面 RootElement 基于 PID 查找 TermControl (穿透极少数孤立的 XAML Islands 渲染树)
        if (processId > 0 && termElements.Count == 0)
        {
            try
            {
                var pidCondition = new PropertyCondition(AutomationElement.ProcessIdProperty, processId);
                var termCondition = new PropertyCondition(AutomationElement.ClassNameProperty, "TermControl");
                var combined = new AndCondition(pidCondition, termCondition);

                var found = AutomationElement.RootElement.FindAll(TreeScope.Descendants, combined);
                foreach (AutomationElement el in found)
                {
                    termElements.Add(el);
                }
            }
            catch (Exception ex)
            {
                loggingService?.LogWarning($"[TextExtractor] RootElement 基于 PID 查找 TermControl 异常: {ex.Message}", "Kimi文本提取");
            }
        }

        if (termElements.Count == 0)
        {
            return null;
        }

        // 核心多标签策略：遍历所有 TermControl
        // 1. 若任何一个标签页命中 Kimi 打断特征（命令执行确认或文件修改确认），立即精准返回该文本供上层秒级自动审批！
        // 2. 否则挑选当前屏幕可见（!IsOffscreen）且长度最长的文本作为心跳兜底
        string? fallbackText = null;
        foreach (var el in termElements)
        {
            var text = ExtractFromTermControl(el);
            if (string.IsNullOrWhiteSpace(text)) continue;

            if (KimiTerminalWatcherService.IsKimiInterruptedPrompt(text))
            {
                return text;
            }

            try
            {
                if (fallbackText == null || (!el.Current.IsOffscreen && text.Length > 100) || text.Length > fallbackText.Length)
                {
                    fallbackText = text;
                }
            }
            catch
            {
                if (fallbackText == null || text.Length > fallbackText.Length)
                {
                    fallbackText = text;
                }
            }
        }

        return fallbackText;
    }

    private static string? ExtractFromTermControl(AutomationElement element)
    {
        try
        {
            if (element.TryGetCurrentPattern(TextPattern.Pattern, out var patternObj) &&
                patternObj is TextPattern textPattern)
            {
                var text = GetTextFromPattern(textPattern);
                if (!string.IsNullOrWhiteSpace(text)) return text;
            }

            if (element.TryGetCurrentPattern(ValuePattern.Pattern, out var valObj) &&
                valObj is ValuePattern valPattern)
            {
                var val = valPattern.Current.Value;
                if (!string.IsNullOrWhiteSpace(val)) return val;
            }
        }
        catch { }

        return null;
    }

    private static string? GetTextFromPattern(TextPattern pattern)
    {
        try
        {
            // 优化 1：优先尝试获取当前屏幕可视范围内的文本（Kimi 交互菜单弹出时必然显示在可视区域）
            // 可视范围仅数十行文本，可在 5ms 内高速提取并完成判定，避免全量缓冲区跨进程序列化与内存压力
            try
            {
                var visibleRanges = pattern.GetVisibleRanges();
                if (visibleRanges != null && visibleRanges.Length > 0)
                {
                    var sb = new StringBuilder();
                    foreach (var vr in visibleRanges)
                    {
                        var vt = vr.GetText(-1);
                        if (!string.IsNullOrEmpty(vt))
                        {
                            sb.AppendLine(vt);
                        }
                    }
                    var visText = sb.ToString();
                    if (KimiTerminalWatcherService.IsKimiInterruptedPrompt(visText))
                    {
                        return visText;
                    }
                }
            }
            catch { }

            var range = pattern.DocumentRange;
            if (range == null) return null;

            // 优化 2：全量缓冲区兜底提取
            try
            {
                var t = range.GetText(-1);
                if (!string.IsNullOrEmpty(t)) return t;
            }
            catch { }

            try
            {
                return range.GetText(1048576);
            }
            catch
            {
                return null;
            }
        }
        catch
        {
            return null;
        }
    }
}
