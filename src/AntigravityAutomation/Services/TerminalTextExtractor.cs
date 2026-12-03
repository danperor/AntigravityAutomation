using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Console;

namespace AntigravityAutomation.Services;

/// <summary>
/// 终端控制台文本提取器。
/// 穿透 Windows Terminal (XAML Islands)、传统控制台 (ConsoleWindowClass / ConHost)、
/// PowerShell 7 (pwsh) 及控制台原生屏幕缓冲区，多通道精准嗅探终端文本。
/// 内置 UIA 超时保护与单飞防堆积守卫，避免同步 COM 调用阻塞监控循环。
/// </summary>
public static class TerminalTextExtractor
{
    /// <summary>
    /// 全局控制台附加互斥锁。
    /// Win32 规定同一进程同一时刻只能 AttachConsole 到一个控制台，所有 AttachConsole / FreeConsole
    /// 操作（文本提取、后台静默注入、关闭 QuickEdit）必须共用此锁串行化，避免跨线程互相摘除控制台。
    /// </summary>
    internal static readonly object ConsoleAttachLock = new();

    /// <summary>
    /// 默认 UIA 提取超时时长（毫秒）。
    /// </summary>
    public const int DefaultExtractTimeoutMs = 3000;

    // 单飞表：防止某个窗口的 UIA COM 调用卡死时，每次轮询重复堆积新的阻塞线程。
    private static readonly ConcurrentDictionary<(IntPtr Hwnd, int Pid), Task<string?>> InFlightUiaExtractions = new();
    private static long _lastTimeoutWarnTicks;

    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint OPEN_EXISTING = 3;

    [StructLayout(LayoutKind.Sequential)]
    private struct COORD
    {
        public short X;
        public short Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SMALL_RECT
    {
        public short Left;
        public short Top;
        public short Right;
        public short Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CONSOLE_SCREEN_BUFFER_INFO
    {
        public COORD dwSize;
        public COORD dwCursorPosition;
        public ushort wAttributes;
        public SMALL_RECT srWindow;
        public COORD dwMaximumWindowSize;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetConsoleScreenBufferInfo(IntPtr hConsoleOutput, out CONSOLE_SCREEN_BUFFER_INFO lpConsoleScreenBufferInfo);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool ReadConsoleOutputCharacterW(IntPtr hConsoleOutput, [Out] StringBuilder lpCharacter, uint nLength, COORD dwReadCoord, out uint lpNumberOfCharsRead);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    /// <summary>
    /// 同步提取终端文本（内置默认超时保护，避免 UIA 同步 COM 调用永久挂死调用线程）。
    /// </summary>
    public static string? ExtractText(
        IntPtr hwnd,
        int processId = 0,
        ILoggingService? loggingService = null,
        int timeoutMs = DefaultExtractTimeoutMs)
    {
        return ExtractTextAsync(hwnd, processId, loggingService, timeoutMs, CancellationToken.None, null)
            .GetAwaiter()
            .GetResult();
    }

    /// <summary>
    /// 异步带超时保护地从指定终端窗口或进程提取文本内容。
    /// 自动协同 UI Automation (TermControl / ConsoleWindowClass / TextPattern) 与 Win32 原生控制台缓冲区两大引擎：
    /// 1. UIA 调用受 <paramref name="timeoutMs"/> 与单飞守卫保护，超时立即返回并尝试 Win32 控制台缓冲区兜底，绝不阻塞监控循环；
    /// 2. 若任一通道嗅探到 Claude Code 或 Kimi 打断提示，立即直接返回该命中缓冲区。
    /// </summary>
    public static async Task<string?> ExtractTextAsync(
        IntPtr hwnd,
        int processId = 0,
        ILoggingService? loggingService = null,
        int timeoutMs = DefaultExtractTimeoutMs,
        CancellationToken cancellationToken = default,
        IReadOnlyList<int>? fallbackConsolePids = null)
    {
        if (hwnd == IntPtr.Zero && processId <= 0 && (fallbackConsolePids == null || fallbackConsolePids.Count == 0))
        {
            return null;
        }

        if (processId <= 0 && hwnd != IntPtr.Zero)
        {
            PInvoke.GetWindowThreadProcessId((HWND)hwnd, out var pid);
            processId = (int)pid;
        }

        int effectiveTimeoutMs = Math.Clamp(timeoutMs, 300, 15000);
        string? uiaFallbackText = null;
        bool uiaTimedOut = false;

        // -------------------------------------------------------------
        // 引擎 1：UI Automation 树穿透探测（单飞 + 超时保护）
        // -------------------------------------------------------------
        if (hwnd != IntPtr.Zero || processId > 0)
        {
            var key = (hwnd, processId);

            // 若上一次单飞任务已结束，先原子清理陈旧条目，确保本轮发起全新抓取
            if (InFlightUiaExtractions.TryGetValue(key, out var existingTask) && existingTask.IsCompleted)
            {
                InFlightUiaExtractions.TryRemove(
                    new KeyValuePair<(IntPtr, int), Task<string?>>(key, existingTask));
            }

            Task<string?> uiaTask;
            if (!InFlightUiaExtractions.TryGetValue(key, out var activeTask) || activeTask.IsCompleted)
            {
                var created = Task.Run(() => ExtractTextViaUiaCore(hwnd, processId, loggingService));
                if (InFlightUiaExtractions.TryAdd(key, created))
                {
                    // 仅对本次新建入表的任务注册一次完成清理，防止超时复用时反复叠加 ContinueWith
                    _ = created.ContinueWith(
                        completed => InFlightUiaExtractions.TryRemove(
                            new KeyValuePair<(IntPtr, int), Task<string?>>(key, completed)),
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                    uiaTask = created;
                }
                else
                {
                    uiaTask = InFlightUiaExtractions.TryGetValue(key, out var winner) ? winner : created;
                }
            }
            else
            {
                uiaTask = activeTask;
            }

            using var uiaDelayCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var delayTask = Task.Delay(effectiveTimeoutMs, uiaDelayCts.Token);
            var finished = await Task.WhenAny(uiaTask, delayTask).ConfigureAwait(false);
            uiaDelayCts.Cancel();
            cancellationToken.ThrowIfCancellationRequested();

            if (finished == uiaTask)
            {
                InFlightUiaExtractions.TryRemove(
                    new KeyValuePair<(IntPtr, int), Task<string?>>(key, uiaTask));
                try
                {
                    uiaFallbackText = await uiaTask.ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    loggingService?.LogWarning($"[TextExtractor] UIA 文本提取异常: {ex.Message}", "文本提取");
                }

                if (!string.IsNullOrWhiteSpace(uiaFallbackText) &&
                    (ClaudeCodeWatcherService.IsClaudeInterruptedPrompt(uiaFallbackText) ||
                     KimiTerminalWatcherService.IsKimiInterruptedPrompt(uiaFallbackText)))
                {
                    return uiaFallbackText;
                }
            }
            else
            {
                uiaTimedOut = true;
                var nowTicks = Environment.TickCount64;
                if (nowTicks - Interlocked.Read(ref _lastTimeoutWarnTicks) >= 10_000)
                {
                    Interlocked.Exchange(ref _lastTimeoutWarnTicks, nowTicks);
                    loggingService?.LogWarning(
                        $"[TextExtractor] ⚠️ UIA 文本提取超时 (>{effectiveTimeoutMs}ms, PID:{processId}, HWND:{hwnd})，已触发超时保护跳过阻塞并尝试控制台缓冲区兜底",
                        "文本提取");
                }
            }
        }

        // -------------------------------------------------------------
        // 引擎 2：Win32 原生控制台屏幕缓冲区嗅探（仅在 UIA 超时或未拿到文本时触发，避免正常轮询频繁 AttachConsole）
        // -------------------------------------------------------------
        if (uiaTimedOut || string.IsNullOrWhiteSpace(uiaFallbackText))
        {
            var consolePids = BuildConsoleProbeList(processId, fallbackConsolePids);
            if (consolePids.Count > 0)
            {
                var consoleTask = Task.Run(() => ExtractTextFromConsoleCandidates(consolePids));
                using var consoleDelayCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var consoleDelay = Task.Delay(Math.Min(1200, effectiveTimeoutMs), consoleDelayCts.Token);
                var consoleFinished = await Task.WhenAny(consoleTask, consoleDelay).ConfigureAwait(false);
                consoleDelayCts.Cancel();
                cancellationToken.ThrowIfCancellationRequested();

                if (consoleFinished == consoleTask)
                {
                    var consoleText = await consoleTask.ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(consoleText))
                    {
                        return consoleText;
                    }
                }
            }
        }

        return uiaFallbackText;
    }

    private static List<int> BuildConsoleProbeList(int processId, IReadOnlyList<int>? fallbackConsolePids)
    {
        var list = new List<int>();
        if (processId > 0)
        {
            list.Add(processId);
        }

        if (fallbackConsolePids != null)
        {
            foreach (var pid in fallbackConsolePids)
            {
                if (pid > 0 && !list.Contains(pid))
                {
                    list.Add(pid);
                }
            }
        }

        return list;
    }

    private static string? ExtractTextFromConsoleCandidates(List<int> candidatePids)
    {
        string? longest = null;
        foreach (var pid in candidatePids)
        {
            var consoleText = ExtractTextFromConsoleApi(pid);
            if (string.IsNullOrWhiteSpace(consoleText))
            {
                continue;
            }

            if (ClaudeCodeWatcherService.IsClaudeInterruptedPrompt(consoleText) ||
                KimiTerminalWatcherService.IsKimiInterruptedPrompt(consoleText))
            {
                return consoleText;
            }

            if (longest == null || consoleText.Length > longest.Length)
            {
                longest = consoleText;
            }
        }

        return longest;
    }

    /// <summary>
    /// 纯 UIA 引擎核心提取逻辑（在后台线程内运行并受外层超时保护）。
    /// </summary>
    private static string? ExtractTextViaUiaCore(IntPtr hwnd, int processId, ILoggingService? loggingService)
    {
        var candidateElements = new List<AutomationElement>();
        var seenHandles = new HashSet<IntPtr>();

        if (hwnd != IntPtr.Zero)
        {
            try
            {
                var rootEl = AutomationElement.FromHandle(hwnd);
                if (rootEl != null)
                {
                    candidateElements.Add(rootEl);

                    // 1. 查找所有显式支持 TextPattern 的控件（覆盖各种终端与文档控件）
                    try
                    {
                        var textCond = new PropertyCondition(AutomationElement.IsTextPatternAvailableProperty, true);
                        var textNodes = rootEl.FindAll(TreeScope.Subtree, textCond);
                        foreach (AutomationElement el in textNodes)
                        {
                            candidateElements.Add(el);
                        }
                    }
                    catch { }

                    // 2. 匹配常见终端类名（TermControl、ConsoleWindowClass 等）
                    try
                    {
                        var classOrCond = new OrCondition(
                            new PropertyCondition(AutomationElement.ClassNameProperty, "TermControl"),
                            new PropertyCondition(AutomationElement.ClassNameProperty, "ConsoleWindowClass"),
                            new PropertyCondition(AutomationElement.ClassNameProperty, "CASCADIA_HOSTING_WINDOW_CLASS"));

                        var classNodes = rootEl.FindAll(TreeScope.Subtree, classOrCond);
                        foreach (AutomationElement el in classNodes)
                        {
                            candidateElements.Add(el);
                        }
                    }
                    catch { }
                }
            }
            catch { }

            // 3. 扫描所有子窗口句柄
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
                    if (!seenHandles.Add(childHwnd)) continue;
                    try
                    {
                        var childEl = AutomationElement.FromHandle(childHwnd);
                        if (childEl != null)
                        {
                            candidateElements.Add(childEl);

                            var textCond = new PropertyCondition(AutomationElement.IsTextPatternAvailableProperty, true);
                            var textNodes = childEl.FindAll(TreeScope.Subtree, textCond);
                            foreach (AutomationElement el in textNodes)
                            {
                                candidateElements.Add(el);
                            }
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        // 4. 兜底从桌面 RootElement 基于 PID 仅扫描顶层窗口（TreeScope.Children），
        //    严禁使用 TreeScope.Descendants 遍历全桌面无关窗口导致 UIA COM 长时间挂起。
        if (processId > 0 && candidateElements.Count <= 1)
        {
            try
            {
                var pidCondition = new PropertyCondition(AutomationElement.ProcessIdProperty, processId);
                var topLevelMatches = AutomationElement.RootElement.FindAll(TreeScope.Children, pidCondition);
                var textCond = new PropertyCondition(AutomationElement.IsTextPatternAvailableProperty, true);
                foreach (AutomationElement winEl in topLevelMatches)
                {
                    candidateElements.Add(winEl);
                    try
                    {
                        var subTextNodes = winEl.FindAll(TreeScope.Subtree, textCond);
                        foreach (AutomationElement subEl in subTextNodes)
                        {
                            candidateElements.Add(subEl);
                        }
                    }
                    catch { }
                }
            }
            catch (Exception ex)
            {
                loggingService?.LogWarning($"[TextExtractor] RootElement 基于 PID 查找异常: {ex.Message}", "文本提取");
            }
        }

        string? uiaFallbackText = null;

        foreach (var el in candidateElements)
        {
            var text = ExtractFromElement(el);
            if (string.IsNullOrWhiteSpace(text)) continue;

            // 优先检测阻断提示特征，一旦命中直接返回
            if (ClaudeCodeWatcherService.IsClaudeInterruptedPrompt(text) ||
                KimiTerminalWatcherService.IsKimiInterruptedPrompt(text))
            {
                return text;
            }

            if (uiaFallbackText == null || text.Length > uiaFallbackText.Length)
            {
                uiaFallbackText = text;
            }
        }

        return uiaFallbackText;
    }

    /// <summary>
    /// 从单个 AutomationElement 尝试通过 TextPattern 或 ValuePattern 提取文本。
    /// </summary>
    private static string? ExtractFromElement(AutomationElement element)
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
            // 优化 1：优先尝试获取屏幕可视区域文本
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
                    if (ClaudeCodeWatcherService.IsClaudeInterruptedPrompt(visText) ||
                        KimiTerminalWatcherService.IsKimiInterruptedPrompt(visText))
                    {
                        return visText;
                    }
                }
            }
            catch { }

            // 优化 2：全量缓冲区提取
            var range = pattern.DocumentRange;
            if (range == null) return null;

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

    /// <summary>
    /// 借助 Win32 原生控制台 API (AttachConsole + CONOUT$ + ReadConsoleOutputCharacter) 直接读取控制台屏幕缓冲区末尾行。
    /// 专用于解决经典控制台、PowerShell 7 (pwsh) 或 ConPTY 进程在 UIA 不可用/超时时的文本提取。
    /// </summary>
    public static string? ExtractTextFromConsoleApi(int processId)
    {
        if (processId <= 0) return null;

        lock (ConsoleAttachLock)
        {
            try
            {
                PInvoke.FreeConsole();
                if (!PInvoke.AttachConsole((uint)processId))
                {
                    return null;
                }

                IntPtr openedConOut = IntPtr.Zero;
                try
                {
                    // 优先直接打开 CONOUT$（始终指向当前活跃屏幕缓冲区，且不受 WinExe 无标准句柄影响）
                    IntPtr hStdout = CreateFileW(
                        "CONOUT$",
                        GENERIC_READ | GENERIC_WRITE,
                        FILE_SHARE_READ | FILE_SHARE_WRITE,
                        IntPtr.Zero,
                        OPEN_EXISTING,
                        0,
                        IntPtr.Zero);

                    if (hStdout != IntPtr.Zero && hStdout != new IntPtr(-1))
                    {
                        openedConOut = hStdout;
                    }
                    else
                    {
                        var std = PInvoke.GetStdHandle(STD_HANDLE.STD_OUTPUT_HANDLE);
                        if (std.IsNull || (IntPtr)std == new IntPtr(-1))
                        {
                            return null;
                        }
                        hStdout = (IntPtr)std;
                    }

                    if (!GetConsoleScreenBufferInfo(hStdout, out var csbi))
                    {
                        return null;
                    }

                    int width = csbi.dwSize.X;
                    if (width <= 0) return null;

                    // 读取最新可见窗口区域以及光标所在行附近的末尾 50 行
                    int bottomRow = Math.Max((int)csbi.srWindow.Bottom, (int)csbi.dwCursorPosition.Y);
                    int topRow = Math.Max(0, bottomRow - 50);

                    var sb = new StringBuilder();
                    var lineBuf = new StringBuilder(width);

                    for (int y = topRow; y <= bottomRow; y++)
                    {
                        lineBuf.Clear();
                        var coord = new COORD { X = 0, Y = (short)y };
                        if (ReadConsoleOutputCharacterW(hStdout, lineBuf, (uint)width, coord, out var charsRead) && charsRead > 0)
                        {
                            var line = lineBuf.ToString().TrimEnd();
                            sb.AppendLine(line);
                        }
                    }

                    var result = sb.ToString();
                    return string.IsNullOrWhiteSpace(result) ? null : result;
                }
                finally
                {
                    if (openedConOut != IntPtr.Zero && openedConOut != new IntPtr(-1))
                    {
                        PInvoke.CloseHandle((HANDLE)openedConOut);
                    }
                    PInvoke.FreeConsole();
                }
            }
            catch
            {
                return null;
            }
        }
    }
}
