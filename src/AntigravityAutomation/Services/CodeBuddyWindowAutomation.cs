// 文件用途：CodeBuddy CN 窗口与 UI Automation 操作辅助类 CodeBuddyWindowAutomation。
// 职责：
//   1. 枚举属于 CodeBuddy CN 的全部顶层窗口（按可执行文件路径匹配，天然支持多窗口 / 多开）。
//   2. 通过带优先级剪枝与硬超时的 UI Automation BFS 遍历，在指定窗口内快速查找"请求过于频繁"弹框与"重试"按钮。
//      避免使用 AutomationElement.FindAll(TreeScope.Descendants)，因为后者在 VS Code 打开大文件/长终端时会遍历数万个 DOM 节点导致长时间卡死。
//   3. 以物理鼠标点击（或 UIA Invoke）触发重试，并校验弹框是否消失。
//   4. 保存与恢复现场：原前台窗口、鼠标位置、CodeBuddy 窗口原最小化状态。

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Automation;

namespace AntigravityAutomation.Services;

/// <summary>
/// CodeBuddy 顶层窗口信息。
/// </summary>
public sealed class CodeBuddyWindowInfo
{
    public IntPtr Hwnd { get; init; }
    public int ProcessId { get; init; }
    public string Title { get; init; } = string.Empty;
    public bool IsMinimized { get; init; }

    public string DisplayText =>
        $"{(string.IsNullOrWhiteSpace(Title) ? "(无标题)" : Title)}  [PID {ProcessId}, 0x{Hwnd.ToInt64():X}]{(IsMinimized ? " · 已最小化" : string.Empty)}";
}

/// <summary>
/// 在窗口中找到的重试目标。
/// </summary>
public sealed class CodeBuddyRetryTarget
{
    public required AutomationElement Button { get; init; }
    public required System.Windows.Rect Rect { get; init; }
    public bool HasDialogTitle { get; init; }
    public string? QuotaErrorText { get; init; }
}

/// <summary>
/// 执行前保存的现场快照。
/// </summary>
public sealed class CodeBuddySceneSnapshot
{
    public IntPtr ForegroundWindow { get; init; }
    public PhysicalPoint CursorPos { get; init; }
    public bool HasCursorPos { get; init; }
    public Dictionary<IntPtr, bool> MinimizedStates { get; } = new();
}

/// <summary>
/// CodeBuddy 窗口与 UIA 自动化辅助方法集合。
/// </summary>
public static class CodeBuddyWindowAutomation
{
    private const string ChromiumWindowClass = "Chrome_WidgetWin_1";

    private const int SW_RESTORE = 9;
    private const int SW_SHOWMINNOACTIVE = 7;

    // 第一阶段（定位外层工作台中的 CodeBuddy Webview Document）与第二阶段（在 CodeBuddy Webview 内定位错误横幅与重试按钮）的预算。
    private const int Stage1TimeoutMs = 4000;
    private const int Stage1MaxNodes = 300;
    private const int Stage2TimeoutMs = 4500;
    private const int Stage2MaxNodes = 350;

    private static readonly IntPtr DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2 = new(-4);

    // 缓存每个顶层窗口句柄对应的内嵌 CodeBuddy Webview Document 节点，避免每次扫描都重复遍历外层 VS Code 工作台树（可节省 ~1.2s/次）。
    private static readonly ConcurrentDictionary<IntPtr, AutomationElement> CachedCodeBuddyDocs = new();

    #region Win32

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

    [DllImport("user32.dll")]
    private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr dpiContext);

    [DllImport("user32.dll")]
    private static extern bool EnumChildWindows(IntPtr hWndParent, EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Auto)]
    private static extern IntPtr SendMessageTimeout(
        IntPtr hWnd,
        uint Msg,
        IntPtr wParam,
        IntPtr lParam,
        uint fuFlags,
        uint uTimeout,
        out IntPtr lpdwResult);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, uint pid);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageName(IntPtr hProcess, uint flags, StringBuilder exeName, ref uint size);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint GW_OWNER = 4;
    private const uint WM_GETOBJECT = 0x003D;
    private const uint SMTO_ABORTIFHUNG = 0x0002;
    private const uint OBJID_CLIENT = 0xFFFFFFFC;

    #endregion

    /// <summary>
    /// 仅在目标 Chromium / Electron 窗口尚未开启无障碍树（冷启动）时，发送一次平缓的 WM_GETOBJECT(OBJID_CLIENT) 唤醒信号。
    /// 注意：
    ///   1. 严禁调用 SystemParametersInfo(SPI_SETSCREENREADER, 1) 或发送 WM_SETTINGCHANGE，
    ///      否则会导致 Chromium HWNDMessageHandler 触发窗口/非客户区重置并造成 DirectComposition 合成层黑屏。
    ///   2. 仅通过 WM_GETOBJECT(OBJID_CLIENT) 触发 LegacyRenderWidgetHostHWND::OnGetObject 按需开启 AXMode。
    /// </summary>
    public static void WakeUpChromiumAccessibility(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return;

        try
        {
            EnumChildWindows(hwnd, (child, _) =>
            {
                var cls = new StringBuilder(128);
                GetClassName(child, cls, cls.Capacity);
                if (cls.ToString().StartsWith("Chrome_RenderWidgetHostHWND", StringComparison.Ordinal))
                {
                    SendMessageTimeout(
                        child,
                        WM_GETOBJECT,
                        IntPtr.Zero,
                        unchecked((IntPtr)(int)OBJID_CLIENT),
                        SMTO_ABORTIFHUNG,
                        150,
                        out _);
                }

                return true;
            }, IntPtr.Zero);

            SendMessageTimeout(
                hwnd,
                WM_GETOBJECT,
                IntPtr.Zero,
                unchecked((IntPtr)(int)OBJID_CLIENT),
                SMTO_ABORTIFHUNG,
                150,
                out _);
        }
        catch
        {
            // 忽略。
        }
    }

    /// <summary>
    /// 获取窗口的物理屏幕矩形。
    /// </summary>
    public static bool TryGetWindowBounds(IntPtr hwnd, out RECT rect)
    {
        rect = default;
        return hwnd != IntPtr.Zero && IsWindow(hwnd) && GetWindowRect(hwnd, out rect);
    }

    /// <summary>
    /// 将当前线程切换为 Per-Monitor V2 DPI 感知，返回的 IDisposable 释放时恢复原上下文。
    /// </summary>
    public static IDisposable EnterPerMonitorDpiScope()
    {
        IntPtr old = IntPtr.Zero;
        try
        {
            old = SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
        }
        catch
        {
            // 旧系统不支持时忽略。
        }

        return new ActionDisposable(() =>
        {
            if (old != IntPtr.Zero)
            {
                try { SetThreadDpiAwarenessContext(old); } catch { }
            }
        });
    }

    private static string? GetProcessPath(uint pid)
    {
        var h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            var sb = new StringBuilder(1024);
            uint size = (uint)sb.Capacity;
            return QueryFullProcessImageName(h, 0, sb, ref size) ? sb.ToString() : null;
        }
        finally
        {
            CloseHandle(h);
        }
    }

    /// <summary>
    /// 枚举属于 CodeBuddy 的全部可见顶层主窗口。
    /// </summary>
    public static List<CodeBuddyWindowInfo> FindWindows(string? exePath)
    {
        var result = new List<CodeBuddyWindowInfo>();
        var pathCache = new Dictionary<uint, bool>();
        var expectedName = string.IsNullOrWhiteSpace(exePath)
            ? "CodeBuddy CN.exe"
            : Path.GetFileName(exePath);
        var exactPathMode = !string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath);

        EnumWindows((hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;
            if (GetWindow(hwnd, GW_OWNER) != IntPtr.Zero) return true;

            var cls = new StringBuilder(128);
            GetClassName(hwnd, cls, cls.Capacity);
            if (!string.Equals(cls.ToString(), ChromiumWindowClass, StringComparison.Ordinal)) return true;

            GetWindowThreadProcessId(hwnd, out var pid);
            if (!pathCache.TryGetValue(pid, out var isTarget))
            {
                var path = GetProcessPath(pid);
                if (path == null)
                {
                    isTarget = false;
                }
                else if (exactPathMode)
                {
                    isTarget = string.Equals(path, exePath, StringComparison.OrdinalIgnoreCase);
                }
                else
                {
                    isTarget = string.Equals(Path.GetFileName(path), expectedName, StringComparison.OrdinalIgnoreCase);
                }

                pathCache[pid] = isTarget;
            }

            if (!isTarget) return true;

            var title = new StringBuilder(512);
            GetWindowText(hwnd, title, title.Capacity);
            var titleText = title.ToString();
            if (string.IsNullOrWhiteSpace(titleText)) return true;

            result.Add(new CodeBuddyWindowInfo
            {
                Hwnd = hwnd,
                ProcessId = (int)pid,
                Title = titleText,
                IsMinimized = IsIconic(hwnd)
            });
            return true;
        }, IntPtr.Zero);

        return result;
    }

    /// <summary>
    /// 在指定窗口中查找重试目标。
    /// </summary>
    public static CodeBuddyRetryTarget? FindRetryTarget(
        IntPtr hwnd,
        string retryText,
        string dialogTitle,
        bool strict,
        int attempts = 2,
        int intervalMs = 250)
    {
        var maxAttempts = Math.Clamp(attempts, 1, 2);
        for (var i = 0; i < maxAttempts; i++)
        {
            var target = FindRetryTargetOnce(hwnd, retryText, dialogTitle, strict);
            if (target != null) return target;
            if (i < maxAttempts - 1) Thread.Sleep(intervalMs);
        }

        return null;
    }

    /// <summary>
    /// 预热指定窗口的 Chromium 无障碍树并提前定位缓存内嵌的 CodeBuddy Document（可在窗口调到前台之前调用，减少前台等待时间）。
    /// </summary>
    public static void PreWarmWindowAccessibility(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !IsWindow(hwnd)) return;
        if (IsIconic(hwnd)) return;

        var walker = TreeWalker.ControlViewWalker;
        if (TryGetValidCachedDoc(hwnd, walker, out _)) return;

        try
        {
            var root = AutomationElement.FromHandle(hwnd);
            if (root != null)
            {
                var docs = LocateCodeBuddyDocuments(root, walker);
                if (docs.Count == 0)
                {
                    WakeUpChromiumAccessibility(hwnd);
                    Thread.Sleep(220);
                    docs = LocateCodeBuddyDocuments(root, walker);
                }

                if (docs.Count > 0)
                {
                    CachedCodeBuddyDocs[hwnd] = docs[0];
                }
            }
        }
        catch
        {
            // 忽略预热异常。
        }
    }

    private static bool TryGetValidCachedDoc(IntPtr hwnd, TreeWalker walker, out AutomationElement doc)
    {
        doc = null!;
        if (!CachedCodeBuddyDocs.TryGetValue(hwnd, out var cached)) return false;

        try
        {
            if (cached.Current.ControlType == ControlType.Document &&
                string.Equals((cached.Current.Name ?? string.Empty).Trim(), "CodeBuddy", StringComparison.OrdinalIgnoreCase) &&
                !SafeRect(cached).IsEmpty &&
                walker.GetFirstChild(cached) != null)
            {
                doc = cached;
                return true;
            }
        }
        catch
        {
            // 缓存节点已失效。
        }

        CachedCodeBuddyDocs.TryRemove(hwnd, out _);
        return false;
    }

    /// <summary>
    /// 单次两阶段有界查找重试目标：
    ///   阶段 1：优先复用已缓存的 CodeBuddy Webview <see cref="ControlType.Document"/>；若未命中缓存则从顶层窗口开始仅沿容器节点
    ///           （Pane / Window / Custom / Document）快速下钻，直接定位到 Name == "CodeBuddy" 的内嵌 Document 并缓存。
    ///   阶段 2：在定位到的 CodeBuddy Document 内部按 BFS 扫描（剪枝 TabItem / List / Edit 等无关子树），
    ///           匹配错误横幅特征文字（如 "请求过于频繁"、"复制错误"、"错误类型"、"错误码"、"exceeded" 等）与 "重试" 按钮。
    ///           若内层 active-frame 刚唤醒尚未完成 DOM 序列化（访问节点数过少），直接在该 Document 上短暂等待后重扫阶段 2，无需重跑阶段 1。
    /// </summary>
    public static CodeBuddyRetryTarget? FindRetryTargetOnce(IntPtr hwnd, string retryText, string dialogTitle, bool strict)
    {
        if (!IsWindow(hwnd)) return null;

        var walker = TreeWalker.ControlViewWalker;
        var cbDocs = new List<AutomationElement>();
        var usedCache = false;

        if (TryGetValidCachedDoc(hwnd, walker, out var cachedDoc))
        {
            cbDocs.Add(cachedDoc);
            usedCache = true;
        }
        else
        {
            AutomationElement? root;
            try
            {
                root = AutomationElement.FromHandle(hwnd);
            }
            catch
            {
                return null;
            }

            if (root == null) return null;

            // ── 阶段 1：定位内嵌的 CodeBuddy Webview Document ──
            cbDocs = LocateCodeBuddyDocuments(root, walker);
            if (cbDocs.Count == 0)
            {
                // 仅当未找到 CodeBuddy Document（新进程尚未开启无障碍树）时才发送一次唤醒信号并等待 260ms。
                WakeUpChromiumAccessibility(hwnd);
                Thread.Sleep(260);
                cbDocs = LocateCodeBuddyDocuments(root, walker);
            }

            if (cbDocs.Count > 0)
            {
                CachedCodeBuddyDocs[hwnd] = cbDocs[0];
            }
        }

        // ── 阶段 2：在每个 CodeBuddy Document 内查找错误横幅与重试按钮 ──
        foreach (var cbDoc in cbDocs)
        {
            var target = ScanDocumentForRetry(cbDoc, walker, retryText, dialogTitle, strict, out var visitedNodes);
            if (target != null)
            {
                return target;
            }

            // 若内层 <iframe id="active-frame"> 刚被唤醒、DOM 节点尚未填充完毕（正常聊天面板至少有 40+ 个节点），
            // 直接在当前 cbDoc 上等待 220ms 后重扫一次阶段 2，避免退回外层重跑耗时的阶段 1。
            if (visitedNodes < 35)
            {
                Thread.Sleep(220);
                target = ScanDocumentForRetry(cbDoc, walker, retryText, dialogTitle, strict, out _);
                if (target != null)
                {
                    return target;
                }
            }
        }

        // 若使用了缓存的 cbDoc 但未找到目标，校验一次是否由于新建/切换了其它 Webview Document。
        if (usedCache)
        {
            try
            {
                var root = AutomationElement.FromHandle(hwnd);
                if (root != null)
                {
                    var freshDocs = LocateCodeBuddyDocuments(root, walker);
                    if (freshDocs.Count > 0)
                    {
                        CachedCodeBuddyDocs[hwnd] = freshDocs[0];
                        if (!Equals(freshDocs[0], cbDocs[0]))
                        {
                            var target = ScanDocumentForRetry(freshDocs[0], walker, retryText, dialogTitle, strict, out _);
                            if (target != null) return target;
                        }
                    }
                }
            }
            catch
            {
                // 忽略。
            }
        }

        return null;
    }

    private static List<AutomationElement> LocateCodeBuddyDocuments(AutomationElement root, TreeWalker walker)
    {
        var cbDocs = new List<AutomationElement>();
        var q = new Queue<(AutomationElement el, int depth)>();
        q.Enqueue((root, 0));

        var sw = Stopwatch.StartNew();
        var visited = 0;

        while (q.Count > 0 && visited < Stage1MaxNodes && sw.ElapsedMilliseconds < Stage1TimeoutMs)
        {
            var (cur, depth) = q.Dequeue();
            visited++;

            ControlType? ct;
            try
            {
                ct = cur.Current.ControlType;
            }
            catch
            {
                continue;
            }

            // 仅在节点为 Document 时才读取 Name（避免在 Pane / Custom / Window 容器节点上触发跨进程 UIA Name 计算开销）。
            // 注意：外层主窗口的根 Document 名称为窗口标题（如 "xxx - CodeBuddy CN"），不能在此处停止下钻；
            // 真正的右侧聊天 Webview Document 名称精确为 "CodeBuddy"。找到后即可结束阶段 1。
            if (ct == ControlType.Document)
            {
                string name;
                try
                {
                    name = cur.Current.Name ?? string.Empty;
                }
                catch
                {
                    continue;
                }

                if (string.Equals(name.Trim(), "CodeBuddy", StringComparison.OrdinalIgnoreCase))
                {
                    cbDocs.Add(cur);
                    break;
                }
            }

            // 仅展开通往内嵌 Webview Document 的容器节点（Pane -> Document -> Custom -> Window -> Custom -> Document* -> Document 'CodeBuddy'），
            // 跳过 MenuBar / ToolBar / StatusBar / Group(编辑器正文与预览) / Tree / List / Button / Text。
            if (depth < 22 &&
                (ct == ControlType.Pane ||
                 ct == ControlType.Window ||
                 ct == ControlType.Custom ||
                 ct == ControlType.Document))
            {
                try
                {
                    var child = walker.GetFirstChild(cur);
                    while (child != null && sw.ElapsedMilliseconds < Stage1TimeoutMs)
                    {
                        q.Enqueue((child, depth + 1));
                        child = walker.GetNextSibling(child);
                    }
                }
                catch
                {
                    // 忽略单个节点异常。
                }
            }
        }

        return cbDocs;
    }

    private static CodeBuddyRetryTarget? ScanDocumentForRetry(
        AutomationElement cbDoc,
        TreeWalker walker,
        string retryText,
        string dialogTitle,
        bool strict,
        out int visitedNodes)
    {
        var q = new Queue<(AutomationElement el, int depth)>();
        q.Enqueue((cbDoc, 0));

        var sw = Stopwatch.StartNew();
        var visited = 0;
        var hasBanner = false;
        string? quotaErrorText = null;
        System.Windows.Rect? bannerRect = null;
        var candidates = new List<(AutomationElement el, System.Windows.Rect rect)>();

        while (q.Count > 0 && visited < Stage2MaxNodes && sw.ElapsedMilliseconds < Stage2TimeoutMs)
        {
            var (cur, depth) = q.Dequeue();
            visited++;

            ControlType? ct;
            string name;
            try
            {
                ct = cur.Current.ControlType;
                name = cur.Current.Name ?? string.Empty;
            }
            catch
            {
                continue;
            }

            if (!string.IsNullOrWhiteSpace(name))
            {
                var trimmed = name.Trim();

                // 1. 检查是否命中限额错误横幅特征文字
                //    说明：在 CodeBuddy Webview 的 ControlView 中，外层标题 "请求过于频繁，请稍后再试" 位于非控件容器下可能被折叠，
                //    但同横幅内的 "错误类型"、"错误码"、"复制错误"、"提交反馈" 以及 "exceeded the 5-hour usage quota" 均为可见控件节点。
                if (IsBannerIndicator(trimmed, dialogTitle))
                {
                    hasBanner = true;
                    if (bannerRect == null)
                    {
                        var r = SafeRect(cur);
                        if (!r.IsEmpty && r.Width > 0) bannerRect = r;
                    }
                }

                if (quotaErrorText == null &&
                    (trimmed.Contains("exceeded", StringComparison.OrdinalIgnoreCase) ||
                     trimmed.Contains("reset at", StringComparison.OrdinalIgnoreCase)))
                {
                    quotaErrorText = trimmed;
                }

                // 2. 检查是否匹配重试按钮（如 "重试"）
                var isRetryMatch =
                    (ct == ControlType.Button &&
                     (string.Equals(trimmed, retryText, StringComparison.OrdinalIgnoreCase) ||
                      (trimmed.Length <= retryText.Length + 4 &&
                       trimmed.Contains(retryText, StringComparison.OrdinalIgnoreCase)))) ||
                    string.Equals(trimmed, retryText, StringComparison.OrdinalIgnoreCase);

                if (isRetryMatch)
                {
                    var promoted = PromoteToButton(cur, walker);
                    var btnRect = SafeRect(promoted);
                    if (btnRect.IsEmpty) btnRect = SafeRect(cur);
                    if (!btnRect.IsEmpty && btnRect.Width > 2 && btnRect.Height > 2)
                    {
                        candidates.Add((promoted, btnRect));
                    }
                }
            }

            // 已同时确认错误横幅与重试按钮，立即结束扫描返回！
            if (hasBanner && candidates.Count > 0)
            {
                break;
            }

            // 剪枝：不展开会话标签项 TabItem、弹出列表 List、输入框 Edit、叶子节点，以及在深层（depth >= 7）已滚出可视区域（Rect.IsEmpty）的历史消息块。
            if (depth < 16 &&
                ct != ControlType.TabItem &&
                ct != ControlType.Button &&
                ct != ControlType.Image &&
                ct != ControlType.Text &&
                ct != ControlType.Edit &&
                ct != ControlType.List &&
                ct != ControlType.MenuItem &&
                ct != ControlType.ComboBox)
            {
                if (depth >= 7 && (ct == ControlType.Custom || ct == ControlType.Group) && SafeRect(cur).IsEmpty)
                {
                    continue;
                }

                try
                {
                    var child = walker.GetFirstChild(cur);
                    while (child != null && sw.ElapsedMilliseconds < Stage2TimeoutMs)
                    {
                        q.Enqueue((child, depth + 1));
                        child = walker.GetNextSibling(child);
                    }
                }
                catch
                {
                    // 忽略单个节点异常。
                }
            }
        }

        visitedNodes = visited;
        if (candidates.Count == 0) return null;

        if (hasBanner)
        {
            if (bannerRect is { } br)
            {
                var best = candidates
                    .OrderBy(x => Distance(x.rect, br))
                    .First();
                return new CodeBuddyRetryTarget
                {
                    Button = best.el,
                    Rect = best.rect,
                    HasDialogTitle = true,
                    QuotaErrorText = quotaErrorText
                };
            }

            var firstMatch = candidates[0];
            return new CodeBuddyRetryTarget
            {
                Button = firstMatch.el,
                Rect = firstMatch.rect,
                HasDialogTitle = true,
                QuotaErrorText = quotaErrorText
            };
        }

        if (strict) return null;

        var first = candidates[0];
        return new CodeBuddyRetryTarget
        {
            Button = first.el,
            Rect = first.rect,
            HasDialogTitle = false,
            QuotaErrorText = quotaErrorText
        };
    }

    private static bool IsBannerIndicator(string text, string dialogTitle)
    {
        if (!string.IsNullOrWhiteSpace(dialogTitle) &&
            text.Contains(dialogTitle, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return text.Contains("请求过于频繁", StringComparison.OrdinalIgnoreCase) ||
               text.Equals("复制错误", StringComparison.OrdinalIgnoreCase) ||
               text.Equals("错误类型", StringComparison.OrdinalIgnoreCase) ||
               text.Equals("错误码", StringComparison.OrdinalIgnoreCase) ||
               text.Equals("提交反馈", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("exceeded", StringComparison.OrdinalIgnoreCase) ||
               text.Contains("usage quota", StringComparison.OrdinalIgnoreCase);
    }

    private static AutomationElement PromoteToButton(AutomationElement el, TreeWalker walker)
    {
        try
        {
            if (el.Current.ControlType == ControlType.Button) return el;
            var parent = walker.GetParent(el);
            for (var depth = 0; parent != null && depth < 3; depth++)
            {
                if (parent.Current.ControlType == ControlType.Button) return parent;
                parent = walker.GetParent(parent);
            }
        }
        catch
        {
            // 忽略，返回原元素。
        }

        return el;
    }

    private static System.Windows.Rect SafeRect(AutomationElement el)
    {
        try
        {
            return el.Current.BoundingRectangle;
        }
        catch
        {
            return System.Windows.Rect.Empty;
        }
    }

    private static double Distance(System.Windows.Rect a, System.Windows.Rect b)
    {
        var ax = a.X + a.Width / 2; var ay = a.Y + a.Height / 2;
        var bx = b.X + b.Width / 2; var by = b.Y + b.Height / 2;
        return Math.Sqrt((ax - bx) * (ax - bx) + (ay - by) * (ay - by));
    }

    /// <summary>
    /// 点击重试目标。物理鼠标模式下先通过 UIA SetFocus 激活双层嵌套 iframe 内的按钮焦点，再移动物理光标并点击。
    /// </summary>
    public static bool ClickPhysical(CodeBuddyRetryTarget target, ILoggingService? logger)
    {
        try
        {
            target.Button.SetFocus();
        }
        catch
        {
            // 忽略焦点设置异常。
        }

        var rect = SafeRect(target.Button);
        if (rect.IsEmpty) rect = target.Rect;
        var x = (int)Math.Round(rect.X + rect.Width / 2);
        var y = (int)Math.Round(rect.Y + rect.Height / 2);
        if (!SafeCursorManager.TrySetPhysicalCursorPos(x, y, logger))
        {
            return false;
        }

        Thread.Sleep(30);
        return SafeCursorManager.ClickPhysical(x, y, logger);
    }

    /// <summary>
    /// 通过 UIA InvokePattern 触发按钮。
    /// </summary>
    public static bool Invoke(CodeBuddyRetryTarget target)
    {
        try
        {
            if (target.Button.TryGetCurrentPattern(InvokePattern.Pattern, out var p) && p is InvokePattern ip)
            {
                ip.Invoke();
                return true;
            }
        }
        catch
        {
            // 忽略。
        }

        return false;
    }

    /// <summary>
    /// 快速判断已捕获的目标按钮元素本身是否仍在原处（耗时 &lt; 10ms，无需重新遍历整棵 UIA 树；
    /// 同时避免在额度尚未到点时点击后服务器再次返回新 429 弹框被误判为“点击未生效”而二次点击）。
    /// </summary>
    public static bool IsTargetElementStillAlive(CodeBuddyRetryTarget target)
    {
        try
        {
            if (target.Button.Current.IsOffscreen) return false;
            var r = target.Button.Current.BoundingRectangle;
            return !r.IsEmpty && r.Width > 2 && r.Height > 2;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 判断目标按钮是否仍然存在（用于点击后校验）。
    /// </summary>
    public static bool IsStillPresent(IntPtr hwnd, string retryText, string dialogTitle, bool strict)
    {
        return FindRetryTargetOnce(hwnd, retryText, dialogTitle, strict) != null;
    }

    /// <summary>
    /// 保存现场。
    /// </summary>
    public static CodeBuddySceneSnapshot CaptureScene(IEnumerable<CodeBuddyWindowInfo> windows)
    {
        var has = SafeCursorManager.TryGetPhysicalCursorPos(out var pos);
        var snap = new CodeBuddySceneSnapshot
        {
            ForegroundWindow = SafeCursorManager.GetForegroundWindow(),
            CursorPos = pos,
            HasCursorPos = has
        };
        foreach (var w in windows)
        {
            snap.MinimizedStates[w.Hwnd] = IsIconic(w.Hwnd);
        }

        return snap;
    }

    /// <summary>
    /// 把窗口调到前台（最小化时先还原，随后通过 AttachThreadInput + SetForegroundWindow 激活，
    /// 切勿对 Chromium 窗口连续切换 HWND_TOPMOST / HWND_NOTOPMOST 或调用 RedrawWindow(RDW_FRAME)，
    /// 否则会导致无边框 Chromium 窗口 DirectComposition 合成表面脱落黑屏）。
    /// </summary>
    public static void BringToFront(IntPtr hwnd)
    {
        if (IsIconic(hwnd))
        {
            ShowWindow(hwnd, SW_RESTORE);
        }

        SafeCursorManager.ForceForegroundWindow(hwnd);
    }

    /// <summary>
    /// 窗口当前是否最小化。
    /// </summary>
    public static bool IsMinimized(IntPtr hwnd) => IsIconic(hwnd);

    /// <summary>
    /// 恢复现场：重新最小化原本最小化的 CodeBuddy 窗口、还原原前台窗口与鼠标位置。
    /// </summary>
    public static void RestoreScene(CodeBuddySceneSnapshot snap, IEnumerable<IntPtr> touched, ILoggingService? logger, string step)
    {
        // 1. 原本最小化的窗口恢复为最小化（不激活）。
        foreach (var hwnd in touched)
        {
            if (snap.MinimizedStates.TryGetValue(hwnd, out var wasMin) && wasMin && IsWindow(hwnd) && !IsIconic(hwnd))
            {
                ShowWindow(hwnd, SW_SHOWMINNOACTIVE);
            }
        }

        // 2. 还原原前台窗口。
        if (snap.ForegroundWindow != IntPtr.Zero &&
            SafeCursorManager.IsRestorableWindow(snap.ForegroundWindow) &&
            SafeCursorManager.GetForegroundWindow() != snap.ForegroundWindow)
        {
            SafeCursorManager.ForceForegroundWindow(snap.ForegroundWindow);
            logger?.LogInfo("已恢复原前台窗口", step);
        }

        // 3. 还原鼠标位置（用户正在操作鼠标时不强行拉回）。
        if (snap.HasCursorPos)
        {
            var idle = SafeCursorManager.GetLastInputElapsedMilliseconds();
            if (idle > 300)
            {
                SafeCursorManager.TrySetPhysicalCursorPos(snap.CursorPos.X, snap.CursorPos.Y, logger);
            }
            else
            {
                logger?.LogInfo($"检测到用户正在操作键鼠（闲置 {idle}ms），跳过鼠标位置恢复", step);
            }
        }
    }

    private sealed class ActionDisposable : IDisposable
    {
        private Action? _action;
        public ActionDisposable(Action action) => _action = action;
        public void Dispose()
        {
            Interlocked.Exchange(ref _action, null)?.Invoke();
        }
    }
}
