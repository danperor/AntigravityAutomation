using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using AntigravityAutomation.Models;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Console;
using Windows.Win32.UI.Input.Ime;
using Windows.Win32.UI.Input.KeyboardAndMouse;
using Windows.Win32.UI.WindowsAndMessaging;

namespace AntigravityAutomation.Services;

/// <summary>
/// 终端输入注入服务实现。
/// 支持两大最佳实践：
/// 1. 【最佳实践 1：后台无打扰静默注入 (Zero Focus Stealing)】
///    向目标终端注入选项或指令时，完全不需要抢夺或切换前台活动焦点。
///    通过控制台原生 WriteConsoleInput 底层通道与 Win32 PostMessage 消息队列双重静默投递，
///    用户在 Notepad++ 或 VS Code 中光标纹丝不动，零切屏、零闪烁完成后台审批。
/// 2. 【最佳实践 2：人性化深度避峰协议 (Human-Centric Guard)】
///    若必须回退到前台激活方式，彻底废除 1.2 秒强制超时，将安全空闲阈值提升至人类认知安全线（2500ms），
///    并结合 GetGUIThreadInfo 与 IMM 输入法探测，检测到打字或选词时坚决无限期避让挂起，绝不强行破门抢焦。
/// </summary>
public sealed class TerminalInjectionService : ITerminalInjectionService
{
    private readonly ILoggingService _loggingService;
    private readonly ITerminalFinderService _terminalFinder;

    private const uint DefaultHumanIdleThresholdMs = 2500;
    private const uint GENERIC_READ = 0x80000000;
    private const uint GENERIC_WRITE = 0x40000000;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint OPEN_EXISTING = 3;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    public TerminalInjectionService(ILoggingService loggingService, ITerminalFinderService terminalFinder)
    {
        _loggingService = loggingService ?? throw new ArgumentNullException(nameof(loggingService));
        _terminalFinder = terminalFinder ?? throw new ArgumentNullException(nameof(terminalFinder));
    }

    public bool IsWorkstationLocked(out string reason)
    {
        reason = string.Empty;
        try
        {
            var fg = PInvoke.GetForegroundWindow();
            if (fg.IsNull)
            {
                reason = "当前无用户交互前台窗口（系统处于锁屏或安全桌面）";
                return true;
            }

            PInvoke.GetWindowThreadProcessId(fg, out var fgPid);
            string title;
            unsafe
            {
                Span<char> buffer = stackalloc char[256];
                fixed (char* p = buffer)
                {
                    int len = PInvoke.GetWindowText(fg, p, buffer.Length);
                    title = len > 0 ? new string(p, 0, len).Trim() : string.Empty;
                }
            }

            if (title.Contains("锁屏", StringComparison.OrdinalIgnoreCase) ||
                title.Contains("Lock Screen", StringComparison.OrdinalIgnoreCase) ||
                title.Contains("Default Lock", StringComparison.OrdinalIgnoreCase))
            {
                reason = $"当前前台为锁屏界面 \"{title}\" (PID:{fgPid})";
                return true;
            }

            if (fgPid > 0)
            {
                try
                {
                    using var proc = Process.GetProcessById((int)fgPid);
                    if (proc.ProcessName.Equals("LockApp", StringComparison.OrdinalIgnoreCase) ||
                        proc.ProcessName.Equals("LogonUI", StringComparison.OrdinalIgnoreCase))
                    {
                        reason = $"当前前台为系统锁屏进程 {proc.ProcessName}.exe (PID:{fgPid})";
                        return true;
                    }
                }
                catch
                {
                    // 忽略无权限访问的系统进程
                }
            }
        }
        catch
        {
            // 保守按未锁屏处理，交由后续焦点校验兜底
        }

        return false;
    }

    public bool FocusWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !PInvoke.IsWindow((HWND)hwnd))
        {
            return false;
        }

        try
        {
            ForceForegroundWindow(hwnd);
            return true;
        }
        catch (Exception ex)
        {
            _loggingService.LogError($"激活窗口失败 (HWND: {hwnd}): {ex.Message}", "窗口聚焦", ex);
            return false;
        }
    }

    #region 最佳实践 1：后台无打扰静默注入 (Zero Focus Stealing)

    public async Task<bool> InjectOptionSilentlyAsync(
        IntPtr hwnd,
        int processId,
        int optionNumber,
        bool clearPrefix = false,
        bool skipIdleWait = false,
        TargetCliType? targetCli = null,
        Func<string, bool>? consoleBufferVerifier = null)
    {
        const string step = "后台静默注入";
        var clearNote = clearPrefix ? " [附带前缀退格清理]" : "";
        _loggingService.LogInfo($"正在尝试【后台无打扰静默注入】选项 [{optionNumber}]{clearNote} (PID: {processId}, HWND: {hwnd})...", step);

        // 后台静默注入（Zero Focus Stealing）完全不抢夺前台焦点，无需打扰前台其它程序！
        // 锁屏时无需避让键鼠；仅在未锁屏且目标终端恰好是当前前台活动窗口时，稍作输入冲突避让。
        if (!skipIdleWait && !IsWorkstationLocked(out _))
        {
            var fg = (IntPtr)PInvoke.GetForegroundWindow();
            if (fg == hwnd && IsForegroundWindowInImeOrEditingMode())
            {
                await WaitForHumanCentricIdleAsync(hwnd, idleThresholdMs: 800, CancellationToken.None);
            }
        }

        bool consoleInjected = false;
        char optChar = (char)('0' + optionNumber);
        ushort vkDigit = (ushort)(0x30 + optionNumber);

        // 1. 穿透探测并定位目标进程及子进程树中的控制台进程（含 Windows Terminal -Embedding 跨树 CLI 兼容）
        var (directPids, crossTreePids) = _terminalFinder.ResolveConsoleTargets(processId, targetCli);
        foreach (var pid in directPids)
        {
            if (TryWriteConsoleInputKey(pid, optChar, vkDigit, clearPrefix, pressEnter: true))
            {
                consoleInjected = true;
                _loggingService.LogInfo($"✓ [控制台原生输入通道] 成功向目标进程 (PID: {pid}) 写入选项 '{optionNumber}' 与回车确认 (零夺焦/锁屏兼容模式)", step);
                break;
            }
        }

        // 若目标为 Windows Terminal COM (-Embedding) 托管导致进程树内无控制台子进程，
        // 则按缓冲区校验规则向匹配的独立 CLI 进程（如 claude.exe / kimi.exe）写入 ConDrv 控制台输入（锁屏同样生效）
        if (!consoleInjected && crossTreePids.Count > 0)
        {
            var verifiedCrossPids = SelectVerifiedCrossTreeConsolePids(crossTreePids, consoleBufferVerifier, step);
            foreach (var pid in verifiedCrossPids)
            {
                if (TryWriteConsoleInputKey(pid, optChar, vkDigit, clearPrefix, pressEnter: true))
                {
                    consoleInjected = true;
                    _loggingService.LogInfo($"✓ [控制台原生输入通道·COM跨树穿透] 成功向独立 CLI 控制台进程 (PID: {pid}) 写入选项 '{optionNumber}' 与回车确认 (零夺焦/锁屏兼容模式)", step);
                    break;
                }
            }
        }

        // 2. 双保险：若控制台原生通道未能写入且顶层窗口句柄有效，向窗口句柄直接异步投递 Win32 消息 (WM_KEYDOWN + WM_CHAR + WM_KEYUP)
        //    注意：当控制台原生通道已成功写入时不再叠加 PostMessage，避免同一个提示收到双份按键。
        bool postSuccess = false;
        if (!consoleInjected && hwnd != IntPtr.Zero && PInvoke.IsWindow((HWND)hwnd))
        {
            try
            {
                PostKeySequence(hwnd, optChar, vkDigit, clearPrefix, pressEnter: true);
                postSuccess = true;
                _loggingService.LogInfo($"✓ [Win32消息队列通道] 已向窗口 (HWND: {hwnd}) 异步投递按键与回车消息", step);
            }
            catch (Exception ex)
            {
                _loggingService.LogWarning($"PostKeySequence 异常: {ex.Message}", step);
            }
        }

        await Task.Yield();
        return consoleInjected || postSuccess;
    }

    public async Task<bool> InjectCommandSilentlyAsync(
        IntPtr hwnd,
        int processId,
        string commandText,
        bool pressEnter,
        TargetCliType? targetCli = null)
    {
        const string step = "后台指令静默注入";
        _loggingService.LogInfo($"正在尝试【后台无打扰静默注入】指令 \"{commandText}\" (PID: {processId}, 回车: {pressEnter})...", step);

        // 锁屏状态下无人输入，直接跳过键鼠避峰等待；未锁屏时遵循避峰守卫
        if (!IsWorkstationLocked(out _))
        {
            await WaitForHumanCentricIdleAsync(hwnd, DefaultHumanIdleThresholdMs, CancellationToken.None);
        }

        bool consoleInjected = false;
        var (directPids, crossTreePids) = _terminalFinder.ResolveConsoleTargets(processId, targetCli);

        foreach (var pid in directPids)
        {
            if (TryWriteConsoleInputCommand(pid, commandText, pressEnter))
            {
                consoleInjected = true;
                _loggingService.LogInfo($"✓ [控制台原生输入通道] 成功向目标进程 (PID: {pid}) 写入指令文本与回车 (零夺焦/锁屏兼容模式)", step);
                break;
            }
        }

        if (!consoleInjected && crossTreePids.Count == 1)
        {
            var pid = crossTreePids[0];
            if (TryWriteConsoleInputCommand(pid, commandText, pressEnter))
            {
                consoleInjected = true;
                _loggingService.LogInfo($"✓ [控制台原生输入通道·COM跨树穿透] 成功向独立 CLI 控制台进程 (PID: {pid}) 写入指令文本与回车 (零夺焦/锁屏兼容模式)", step);
            }
        }

        // Win32 消息通道兜底投递单字符
        if (!consoleInjected && hwnd != IntPtr.Zero && PInvoke.IsWindow((HWND)hwnd) && !string.IsNullOrEmpty(commandText))
        {
            if (commandText.Length == 1 && char.IsDigit(commandText[0]))
            {
                char c = commandText[0];
                PostSingleKey(hwnd, c, (ushort)(0x30 + (c - '0')));
                if (pressEnter)
                {
                    PostSingleKey(hwnd, '\r', (ushort)VIRTUAL_KEY.VK_RETURN);
                }
                return true;
            }
        }

        await Task.Yield();
        return consoleInjected;
    }

    public async Task<bool> InjectEnterSilentlyAsync(IntPtr hwnd, int processId, TargetCliType? targetCli = null)
    {
        const string step = "后台回车静默注入";
        _loggingService.LogInfo($"正在尝试【后台无打扰静默注入】回车确认键 (PID: {processId}, HWND: {hwnd})...", step);

        bool consoleInjected = false;
        var (directPids, crossTreePids) = _terminalFinder.ResolveConsoleTargets(processId, targetCli);
        foreach (var pid in directPids)
        {
            if (TryWriteConsoleInputKey(pid, '\r', (ushort)VIRTUAL_KEY.VK_RETURN, clearPrefix: false, pressEnter: false))
            {
                consoleInjected = true;
                _loggingService.LogInfo($"✓ [控制台原生输入通道] 成功向目标进程 (PID: {pid}) 写入回车按键 (零夺焦/锁屏兼容模式)", step);
                break;
            }
        }

        if (!consoleInjected && crossTreePids.Count == 1)
        {
            var pid = crossTreePids[0];
            if (TryWriteConsoleInputKey(pid, '\r', (ushort)VIRTUAL_KEY.VK_RETURN, clearPrefix: false, pressEnter: false))
            {
                consoleInjected = true;
                _loggingService.LogInfo($"✓ [控制台原生输入通道·COM跨树穿透] 成功向独立 CLI 控制台进程 (PID: {pid}) 写入回车按键 (零夺焦/锁屏兼容模式)", step);
            }
        }

        bool postSuccess = false;
        if (!consoleInjected && hwnd != IntPtr.Zero && PInvoke.IsWindow((HWND)hwnd))
        {
            try
            {
                PostSingleKey(hwnd, '\r', (ushort)VIRTUAL_KEY.VK_RETURN);
                postSuccess = true;
                _loggingService.LogInfo($"✓ [Win32消息队列通道] 已向窗口 (HWND: {hwnd}) 异步投递回车按键消息", step);
            }
            catch (Exception ex)
            {
                _loggingService.LogWarning($"PostSingleKey 回车异常: {ex.Message}", step);
            }
        }

        await Task.Yield();
        return consoleInjected || postSuccess;
    }

    /// <summary>
    /// 对 Windows Terminal (-Embedding) 场景下跨进程树找到的独立 CLI 进程做精准归属校验：
    /// 1. 优先返回控制台屏幕缓冲区直接命中阻断提示（consoleBufferVerifier == true）的进程；
    /// 2. 若系统仅存在唯一 1 个匹配 CLI 进程且缓冲区未能读取到文本（如 ConPTY 特殊渲染），仍允许尝试投递并由上层闭环复检确认；
    /// 3. 若存在多个 CLI 实例且无法从缓冲区唯一区分，宁可跳过跨树投递也不误打其他终端。
    /// </summary>
    private List<int> SelectVerifiedCrossTreeConsolePids(
        IReadOnlyList<int> crossTreePids,
        Func<string, bool>? consoleBufferVerifier,
        string step)
    {
        var verified = new List<int>();
        if (crossTreePids.Count == 0)
        {
            return verified;
        }

        if (consoleBufferVerifier != null)
        {
            foreach (var pid in crossTreePids)
            {
                var buf = TerminalTextExtractor.ExtractTextFromConsoleApi(pid);
                if (!string.IsNullOrWhiteSpace(buf) && consoleBufferVerifier(buf))
                {
                    verified.Add(pid);
                }
            }

            if (verified.Count > 0)
            {
                return verified;
            }
        }

        if (crossTreePids.Count == 1)
        {
            verified.Add(crossTreePids[0]);
        }
        else
        {
            _loggingService.LogInfo(
                $"[后台静默注入] 检测到多个独立 CLI 进程 ({string.Join(",", crossTreePids)}) 且控制台缓冲区未能唯一匹配当前阻断提示，跳过跨树静默投递以避免误投。",
                step);
        }

        return verified;
    }

    private bool TryWriteConsoleInputKey(int targetPid, char c, ushort vk, bool clearPrefix, bool pressEnter)
    {
        lock (TerminalTextExtractor.ConsoleAttachLock)
        {
            try
            {
                PInvoke.FreeConsole();
                if (!PInvoke.AttachConsole((uint)targetPid))
                {
                    return false;
                }

                IntPtr openedConIn = IntPtr.Zero;
                try
                {
                    // 优先直接打开 CONIN$，避免 WinExe 无标准输入句柄导致 GetStdHandle 返回 0
                    IntPtr hStdinRaw = CreateFileW(
                        "CONIN$",
                        GENERIC_READ | GENERIC_WRITE,
                        FILE_SHARE_READ | FILE_SHARE_WRITE,
                        IntPtr.Zero,
                        OPEN_EXISTING,
                        0,
                        IntPtr.Zero);

                    HANDLE hStdin;
                    if (hStdinRaw != IntPtr.Zero && hStdinRaw != new IntPtr(-1))
                    {
                        openedConIn = hStdinRaw;
                        hStdin = (HANDLE)hStdinRaw;
                    }
                    else
                    {
                        hStdin = PInvoke.GetStdHandle(STD_HANDLE.STD_INPUT_HANDLE);
                        if (hStdin.IsNull || (IntPtr)hStdin == new IntPtr(-1))
                        {
                            return false;
                        }
                    }

                    // 1. 若需要清理前缀脏字符：发送 4 次退格后短暂留白
                    if (clearPrefix)
                    {
                        var bsRecords = new List<INPUT_RECORD>(8);
                        for (int i = 0; i < 4; i++)
                        {
                            bsRecords.AddRange(CreateKeyRecords('\b', (ushort)VIRTUAL_KEY.VK_BACK));
                        }
                        if (!WriteConsoleRecords(hStdin, bsRecords.ToArray()))
                        {
                            return false;
                        }
                        Thread.Sleep(35);
                    }

                    // 2. 写入目标按键（按下 + 抬起）
                    if (!WriteConsoleRecords(hStdin, CreateKeyRecords(c, vk)))
                    {
                        return false;
                    }

                    // 3. 写入回车确认（与选项键间隔 40ms，匹配 Ink/Node raw-mode TUI 读取节奏）
                    if (pressEnter)
                    {
                        Thread.Sleep(40);
                        if (!WriteConsoleRecords(hStdin, CreateKeyRecords('\r', (ushort)VIRTUAL_KEY.VK_RETURN)))
                        {
                            return false;
                        }
                    }

                    return true;
                }
                finally
                {
                    if (openedConIn != IntPtr.Zero && openedConIn != new IntPtr(-1))
                    {
                        PInvoke.CloseHandle((HANDLE)openedConIn);
                    }
                    PInvoke.FreeConsole();
                }
            }
            catch (Exception ex)
            {
                _loggingService.LogWarning($"TryWriteConsoleInputKey 异常 (PID: {targetPid}): {ex.Message}", "后台静默注入");
                return false;
            }
        }
    }

    private bool TryWriteConsoleInputCommand(int targetPid, string commandText, bool pressEnter)
    {
        lock (TerminalTextExtractor.ConsoleAttachLock)
        {
            try
            {
                PInvoke.FreeConsole();
                if (!PInvoke.AttachConsole((uint)targetPid))
                {
                    return false;
                }

                IntPtr openedConIn = IntPtr.Zero;
                try
                {
                    IntPtr hStdinRaw = CreateFileW(
                        "CONIN$",
                        GENERIC_READ | GENERIC_WRITE,
                        FILE_SHARE_READ | FILE_SHARE_WRITE,
                        IntPtr.Zero,
                        OPEN_EXISTING,
                        0,
                        IntPtr.Zero);

                    HANDLE hStdin;
                    if (hStdinRaw != IntPtr.Zero && hStdinRaw != new IntPtr(-1))
                    {
                        openedConIn = hStdinRaw;
                        hStdin = (HANDLE)hStdinRaw;
                    }
                    else
                    {
                        hStdin = PInvoke.GetStdHandle(STD_HANDLE.STD_INPUT_HANDLE);
                        if (hStdin.IsNull || (IntPtr)hStdin == new IntPtr(-1))
                        {
                            return false;
                        }
                    }

                    var records = new List<INPUT_RECORD>();
                    if (!string.IsNullOrEmpty(commandText))
                    {
                        foreach (var c in commandText)
                        {
                            ushort vk = 0;
                            if (c >= '0' && c <= '9') vk = (ushort)(0x30 + (c - '0'));
                            else if (c == '\r' || c == '\n') vk = (ushort)VIRTUAL_KEY.VK_RETURN;
                            else if (c == '\b') vk = (ushort)VIRTUAL_KEY.VK_BACK;
                            else
                            {
                                short vkScan = PInvoke.VkKeyScan(c);
                                // VkKeyScan 对中文等 Unicode 字符返回 -1 (0xFFFF)，此时 wVirtualKeyCode 必须设为 0 以纯 Unicode 字符写入控制台；
                                // 对 ASCII 字符仅取低 8 位虚拟键码（高 8 位为 Shift/Ctrl 修饰标志）。
                                vk = (vkScan != -1 && (vkScan & 0xFF) != 0xFF) ? (ushort)(vkScan & 0xFF) : (ushort)0;
                            }

                            records.AddRange(CreateKeyRecords(c, vk));
                        }
                    }

                    if (records.Count > 0 && !WriteConsoleRecords(hStdin, records.ToArray()))
                    {
                        return false;
                    }

                    if (pressEnter)
                    {
                        if (records.Count > 0)
                        {
                            Thread.Sleep(40);
                        }
                        if (!WriteConsoleRecords(hStdin, CreateKeyRecords('\r', (ushort)VIRTUAL_KEY.VK_RETURN)))
                        {
                            return false;
                        }
                    }

                    return records.Count > 0 || pressEnter;
                }
                finally
                {
                    if (openedConIn != IntPtr.Zero && openedConIn != new IntPtr(-1))
                    {
                        PInvoke.CloseHandle((HANDLE)openedConIn);
                    }
                    PInvoke.FreeConsole();
                }
            }
            catch (Exception ex)
            {
                _loggingService.LogWarning($"TryWriteConsoleInputCommand 异常 (PID: {targetPid}): {ex.Message}", "后台指令静默注入");
                return false;
            }
        }
    }

    private static bool WriteConsoleRecords(HANDLE hStdin, INPUT_RECORD[] arr)
    {
        if (arr.Length == 0) return true;
        unsafe
        {
            fixed (INPUT_RECORD* pRecords = arr)
            {
                uint written;
                bool ok = PInvoke.WriteConsoleInput(hStdin, pRecords, (uint)arr.Length, &written);
                return ok && written > 0;
            }
        }
    }

    private static INPUT_RECORD[] CreateKeyRecords(char c, ushort vk)
    {
        var list = new INPUT_RECORD[2];
        ushort scan = (ushort)PInvoke.MapVirtualKey(vk != 0 ? vk : (uint)c, 0);

        // Key Down
        list[0].EventType = 1; // KEY_EVENT
        list[0].Event.KeyEvent = new KEY_EVENT_RECORD
        {
            bKeyDown = true,
            wRepeatCount = 1,
            wVirtualKeyCode = vk,
            wVirtualScanCode = scan,
            uChar = new KEY_EVENT_RECORD._uChar_e__Union { UnicodeChar = c },
            dwControlKeyState = 0
        };

        // Key Up
        list[1].EventType = 1; // KEY_EVENT
        list[1].Event.KeyEvent = new KEY_EVENT_RECORD
        {
            bKeyDown = false,
            wRepeatCount = 1,
            wVirtualKeyCode = vk,
            wVirtualScanCode = scan,
            uChar = new KEY_EVENT_RECORD._uChar_e__Union { UnicodeChar = c },
            dwControlKeyState = 0
        };

        return list;
    }

    private static void PostKeySequence(IntPtr hwnd, char c, ushort vk, bool clearPrefix, bool pressEnter)
    {
        if (clearPrefix)
        {
            for (int i = 0; i < 4; i++)
            {
                PostSingleKey(hwnd, '\b', (ushort)VIRTUAL_KEY.VK_BACK);
            }
        }

        PostSingleKey(hwnd, c, vk);

        if (pressEnter)
        {
            PostSingleKey(hwnd, '\r', (ushort)VIRTUAL_KEY.VK_RETURN);
        }
    }

    private static void PostSingleKey(IntPtr hwnd, char c, ushort vk)
    {
        uint scan = PInvoke.MapVirtualKey(vk, 0);
        var lParamDown = (LPARAM)(nint)(1 | (scan << 16));
        var lParamUp = (LPARAM)(nint)(1 | (scan << 16) | (1 << 30) | (1 << 31));

        PInvoke.PostMessage((HWND)hwnd, PInvoke.WM_KEYDOWN, (WPARAM)vk, lParamDown);
        PInvoke.PostMessage((HWND)hwnd, PInvoke.WM_CHAR, (WPARAM)c, lParamDown);
        PInvoke.PostMessage((HWND)hwnd, PInvoke.WM_KEYUP, (WPARAM)vk, lParamUp);
    }

    #endregion

    #region 最佳实践 2：人性化深度避峰协议 (Human-Centric Guard)

    public uint GetLastInputElapsedMilliseconds()
    {
        // 统一委托 UserIdleGuard：API 失败时保守返回 0（视为"用户刚操作"），
        // 并做合成输入污染补偿，绝不返回 uint.MaxValue 造成静默永久放行。
        return UserIdleGuard.GetEffectiveIdleMilliseconds(_loggingService);
    }

    public bool IsForegroundWindowInImeOrEditingMode()
    {
        var fg = PInvoke.GetForegroundWindow();
        if (fg.IsNull || !PInvoke.IsWindow(fg))
        {
            return false;
        }

        // 核心修正：仅当用户最近有实际键盘/鼠标操作（1000ms内）时，才可能真正处于打字状态。
        // 若用户已离开键盘超过 1 秒，绝不可能处于“正在打字”或“选词中”，杜绝中文输入法常驻模式造成的无限死锁。
        var idleMs = GetLastInputElapsedMilliseconds();
        if (idleMs > 1000)
        {
            return false;
        }

        var threadId = PInvoke.GetWindowThreadProcessId(fg, out _);
        if (threadId == 0)
        {
            return false;
        }

        // 1. 通过 GetGUIThreadInfo 检查是否有活动光标在进行文本编辑或菜单拖拽
        var gui = new GUITHREADINFO { cbSize = (uint)Marshal.SizeOf<GUITHREADINFO>() };
        if (PInvoke.GetGUIThreadInfo(threadId, ref gui))
        {
            if (!gui.hwndMenuOwner.IsNull || !gui.hwndMoveSize.IsNull)
            {
                return true;
            }

            if (!gui.hwndCaret.IsNull &&
                (gui.rcCaret.right > gui.rcCaret.left || gui.rcCaret.bottom > gui.rcCaret.top))
            {
                return true;
            }
        }

        return false;
    }

    public async Task WaitForHumanCentricIdleAsync(IntPtr targetHwnd, uint idleThresholdMs = DefaultHumanIdleThresholdMs, CancellationToken cancellationToken = default)
    {
        const string step = "避峰协议";
        int round = 0;
        const int maxRounds = 40; // 最多避让 4 秒（40 * 100ms），绝不允许无限期死挂

        while (!cancellationToken.IsCancellationRequested && round < maxRounds)
        {
            var idleMs = GetLastInputElapsedMilliseconds();
            bool isImeOrEditing = IsForegroundWindowInImeOrEditingMode();

            if (idleMs >= idleThresholdMs && !isImeOrEditing)
            {
                if (round > 0)
                {
                    _loggingService.LogInfo($"✓ [深度避峰通过] 用户连续闲置 {idleMs}ms (>= {idleThresholdMs}ms)，安全切入时机成熟！", step);
                }
                return;
            }

            if (round % 10 == 0)
            {
                var reason = isImeOrEditing
                    ? "检测到前台窗口处于文本编辑活跃状态"
                    : $"用户键鼠操作活跃中 (距上次操作仅 {idleMs}ms < 阈值 {idleThresholdMs}ms)";

                _loggingService.LogInfo($"[深度避峰挂起] {reason}，守护程序静默避让中 (第 {round / 10 + 1}/4 秒)...", step);
            }

            round++;
            await Task.Delay(100, cancellationToken);
        }

        if (round >= maxRounds)
        {
            _loggingService.LogInfo($"[避峰协议] 已达到最大避让窗口上限 (4s)，安全转入无冲突执行通道。", step);
        }
    }

    #endregion

    #region 前台激活与焦点恢复兜底模式

    public async Task<bool> InjectOptionAsync(
        IntPtr hwnd,
        int processId,
        int optionNumber,
        bool restorePreviousFocus = false,
        bool clearPrefix = false,
        bool skipIdleWait = false,
        CancellationToken cancellationToken = default)
    {
        const string step = "前台选项注入";

        if (hwnd == IntPtr.Zero || !PInvoke.IsWindow((HWND)hwnd))
        {
            _loggingService.LogError($"目标窗口句柄无效或目标窗口已关闭 (HWND: {hwnd}, PID: {processId})", step);
            return false;
        }

        if (IsWorkstationLocked(out var lockReason))
        {
            _loggingService.LogWarning($"[前台选项注入] 检测到系统处于锁屏/安全桌面状态 ({lockReason})，跳过前台抢焦等待解锁或后台通道处理。", step);
            return false;
        }

        try
        {
            // 单次深度避峰挂起等待（上层不再重复调用，避免双重 4 秒等待；支持取消令牌随时终止）
            if (!skipIdleWait)
            {
                await WaitForHumanCentricIdleAsync(hwnd, DefaultHumanIdleThresholdMs, cancellationToken);
                if (cancellationToken.IsCancellationRequested)
                {
                    return false;
                }
            }

            if (IsWorkstationLocked(out var postWaitLockReason))
            {
                _loggingService.LogWarning($"[前台选项注入] 避峰等待后检测到系统已锁屏 ({postWaitLockReason})，取消前台注入。", step);
                return false;
            }

            // 在避峰结束后、切换焦点前再采集原前台窗口与物理光标位置，确保归还焦点准确指向用户当前真实工作窗口
            var previousForeground = (IntPtr)PInvoke.GetForegroundWindow();
            var shouldRestore = restorePreviousFocus &&
                                previousForeground != IntPtr.Zero &&
                                previousForeground != hwnd &&
                                PInvoke.IsWindow((HWND)previousForeground) &&
                                IsRestorableWindow(previousForeground);

            // 核心保障：建立物理光标安全作用域（杜绝坐标漂移至 (0,0) 与多屏 DPI 虚拟化失真）
            using var cursorScope = SafeCursorManager.BeginScope(_loggingService, forceRestorePosition: shouldRestore, restoreForeground: false);

            var clearNote = clearPrefix ? " [点击客户区 + 前缀退格清理]" : "";
            _loggingService.LogInfo($"正在激活目标终端窗口并注入选项 [{optionNumber}]{clearNote} (PID: {processId}, HWND: {hwnd})...", step);

            // 唤醒并置顶目标终端窗口获取焦点
            ForceForegroundWindow(hwnd);

            // 防御性校验 1：严格轮询验证前台焦点是否已切实切换到目标终端
            var focusAcquired = await WaitForTargetForegroundAsync(hwnd, processId, maxWaitMs: 400);
            if (!focusAcquired)
            {
                IsTargetForegroundWindow(hwnd, processId, out var curFg, out var curPid, out var curTitle);
                _loggingService.LogWarning(
                    $"[前台选项注入] ⚠️ 检测到前台焦点未能安全切换至目标终端 (当前前台仍为: \"{curTitle}\" [PID:{curPid}, HWND:{curFg}])，为防止按键泄漏污染用户当前文本，已坚决拦截按键发送！",
                    step);
                return false;
            }

            // 若处于重试阶段（可能终端内部未获取焦点），通过物理光标在终端客户区轻量点击一次，确保激活控制台文本输入光标 (Caret)
            bool hasRect = false;
            RECT termRect = default;
            if (clearPrefix)
            {
                hasRect = PInvoke.GetWindowRect((HWND)hwnd, out termRect);
            }

            if (hasRect)
            {
                var centerX = (termRect.left + termRect.right) / 2;
                var centerY = (termRect.top + termRect.bottom) / 2;
                if (SafeCursorManager.IsValidScreenCoordinate(new PhysicalPoint(centerX, centerY)))
                {
                    _loggingService.LogInfo($"[前台选项注入] 正在通过物理光标轻量激活终端文本光标 (坐标: {centerX},{centerY})...", step);
                    cursorScope.ClickAt(centerX, centerY);
                    await Task.Delay(50);
                }
            }

            await Task.Delay(60);

            // 若需要清理前缀脏字符：使用原子 SendInput 连续发送 Backspace 清理
            if (clearPrefix)
            {
                for (int i = 0; i < 4; i++)
                {
                    if (!IsTargetForegroundWindow(hwnd, processId, out _, out _, out _))
                    {
                        _loggingService.LogWarning("[前台选项注入] ⚠️ 前台焦点在退格清理期间丢失，立即终止操作以保护用户当前输入！", step);
                        return false;
                    }
                    SendKeyPressAtomic((ushort)VIRTUAL_KEY.VK_BACK);
                    await Task.Delay(20);
                }
            }

            // 防御性校验 2：在发送数字按键的瞬时再次核验焦点
            if (!IsTargetForegroundWindow(hwnd, processId, out var activeFg, out var activePid, out var activeTitle))
            {
                _loggingService.LogWarning(
                    $"[前台选项注入] ⚠️ 在发送数字键 [{optionNumber}] 的瞬时前台焦点丢失 (当前前台: \"{activeTitle}\" [PID:{activePid}])，立即终止按键发送以防止误触！",
                    step);
                return false;
            }

            // 使用 SendInput 原子提交选项数字键
            byte vkDigit = (byte)('0' + optionNumber);
            SendKeyPressAtomic(vkDigit);
            await Task.Delay(60);

            // 防御性校验 3：在发送回车键确认前再次核验焦点
            if (!IsTargetForegroundWindow(hwnd, processId, out var enterFg, out var enterPid, out var enterTitle))
            {
                _loggingService.LogWarning(
                    $"[前台选项注入] ⚠️ 在发送 Enter 确认前前台焦点丢失 (当前前台: \"{enterTitle}\" [PID:{enterPid}])，立即终止发送以防止误触！",
                    step);
                return false;
            }

            // 发送原子 Enter 回车键确认
            SendEnterAtomic();
            _loggingService.LogInfo($"✓ 成功向前台终端 (PID: {processId}) 注入选项 {optionNumber} 并按下回车！", step);

            // 若启用原工作窗口恢复：等待终端接收并充分处理（150ms），再将焦点归还给原前台窗口
            if (shouldRestore)
            {
                await Task.Delay(150);
                if (IsTargetForegroundWindow(hwnd, processId, out _, out _, out _))
                {
                    _loggingService.LogInfo($"正在将键盘焦点恢复至原工作窗口 (HWND: {previousForeground})...", step);
                    ForceForegroundWindow(previousForeground);
                }
                else
                {
                    _loggingService.LogInfo("检测到用户已手动切换至其他窗口，取消自动回切焦点以保持用户当前操作上下文", step);
                }
            }

            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception ex)
        {
            _loggingService.LogError($"向目标终端注入选项 {optionNumber} 时发生错误: {ex.Message}", step, ex);
            return false;
        }
    }

    public async Task<bool> InjectCommandAsync(IntPtr hwnd, int processId, string commandText, bool pressEnter, bool restorePreviousFocus = false, bool skipIdleWait = false)
    {
        const string step = "前台CLI指令注入";

        if (hwnd == IntPtr.Zero || !PInvoke.IsWindow((HWND)hwnd))
        {
            _loggingService.LogError($"目标窗口句柄无效或目标窗口已关闭 (HWND: {hwnd}, PID: {processId})", step);
            return false;
        }

        var previousForeground = (IntPtr)PInvoke.GetForegroundWindow();
        var shouldRestore = restorePreviousFocus &&
                            previousForeground != IntPtr.Zero &&
                            previousForeground != hwnd &&
                            PInvoke.IsWindow((HWND)previousForeground) &&
                            IsRestorableWindow(previousForeground);

        // 核心保障：建立物理光标安全作用域（杜绝坐标漂移至 (0,0) 与多屏 DPI 虚拟化失真）
        using var cursorScope = SafeCursorManager.BeginScope(_loggingService, forceRestorePosition: shouldRestore, restoreForeground: false);

        try
        {
            if (!skipIdleWait || !IsTargetForegroundWindow(hwnd, processId, out _, out _, out _))
            {
                // 无条件执行人性化深度避峰挂起等待（理由同 InjectOptionAsync：打字/组词/操作时暂缓注入）
                await WaitForHumanCentricIdleAsync(hwnd, DefaultHumanIdleThresholdMs, CancellationToken.None);
            }

            _loggingService.LogInfo($"正在激活目标终端窗口 (PID: {processId}, HWND: {hwnd})...", step);
            ForceForegroundWindow(hwnd);

            var focusAcquired = await WaitForTargetForegroundAsync(hwnd, processId, maxWaitMs: 400);
            if (!focusAcquired)
            {
                IsTargetForegroundWindow(hwnd, processId, out var curFg, out var curPid, out var curTitle);
                _loggingService.LogWarning(
                    $"[前台CLI指令注入] ⚠️ 检测到前台焦点未能安全切换至目标终端 (当前前台仍在: \"{curTitle}\" [PID:{curPid}, HWND:{curFg}])，为防止指令泄漏，已拦截指令发送！",
                    step);
                return false;
            }

            await Task.Delay(60);

            if (!string.IsNullOrEmpty(commandText))
            {
                if (commandText.Length == 1 && char.IsDigit(commandText[0]))
                {
                    if (!IsTargetForegroundWindow(hwnd, processId, out _, out _, out _))
                    {
                        _loggingService.LogWarning("[前台CLI指令注入] ⚠️ 在发送按键前前台焦点丢失，立即终止操作以保护用户当前输入！", step);
                        return false;
                    }

                    _loggingService.LogInfo($"检测到单字符数字指令 [{commandText}]，直接通过 SendInput 原子击键发送...", step);
                    SendKeyPressAtomic((byte)commandText[0]);
                    await Task.Delay(60);
                }
                else
                {
                    _loggingService.LogInfo($"正在注入指令文本: \"{commandText}\"...", step);

                    var clipboardSet = false;
                    for (var i = 0; i < 3; i++)
                    {
                        try
                        {
                            System.Windows.Application.Current?.Dispatcher.Invoke(() =>
                            {
                                System.Windows.Clipboard.SetText(commandText);
                            });
                            clipboardSet = true;
                            break;
                        }
                        catch
                        {
                            await Task.Delay(50);
                        }
                    }

                    if (clipboardSet)
                    {
                        if (!IsTargetForegroundWindow(hwnd, processId, out _, out _, out _))
                        {
                            _loggingService.LogWarning("[前台CLI指令注入] ⚠️ 在粘贴文本前前台焦点丢失，立即终止粘贴以保护用户当前输入！", step);
                            return false;
                        }

                        SendCtrlVAtomic();
                        await Task.Delay(100);
                    }
                    else
                    {
                        _loggingService.LogError("写入系统剪贴板失败，无法注入文本", step);
                        return false;
                    }
                }
            }

            if (pressEnter)
            {
                if (!IsTargetForegroundWindow(hwnd, processId, out _, out _, out _))
                {
                    _loggingService.LogWarning("[前台CLI指令注入] ⚠️ 在发送 Enter 前前台焦点丢失，立即终止发送以防止误触！", step);
                    return false;
                }

                _loggingService.LogInfo("已发送 Enter (回车) 键确认执行", step);
                SendEnterAtomic();
            }

            _loggingService.LogInfo($"✓ 成功向前台终端 (PID: {processId}) 注入指令！", step);

            if (shouldRestore)
            {
                await Task.Delay(150);
                if (IsTargetForegroundWindow(hwnd, processId, out _, out _, out _))
                {
                    _loggingService.LogInfo($"正在将键盘焦点恢复至原工作窗口 (HWND: {previousForeground})...", step);
                    ForceForegroundWindow(previousForeground);
                }
                else
                {
                    _loggingService.LogInfo("检测到用户已手动切换至其他窗口，取消自动回切焦点以保持用户当前操作上下文", step);
                }
            }

            return true;
        }
        catch (Exception ex)
        {
            _loggingService.LogError($"向目标终端注入指令时发生错误: {ex.Message}", step, ex);
            return false;
        }
    }

    private static bool IsTargetForegroundWindow(
        IntPtr targetHwnd,
        int targetPid,
        out IntPtr currentFg,
        out uint currentPid,
        out string currentTitle)
    {
        var hFg = PInvoke.GetForegroundWindow();
        currentFg = (IntPtr)hFg;
        currentPid = 0;
        currentTitle = string.Empty;

        if (hFg.IsNull || !PInvoke.IsWindow(hFg))
        {
            return false;
        }

        PInvoke.GetWindowThreadProcessId(hFg, out currentPid);

        unsafe
        {
            Span<char> buffer = stackalloc char[256];
            fixed (char* p = buffer)
            {
                int len = PInvoke.GetWindowText(hFg, p, buffer.Length);
                currentTitle = len > 0 ? new string(p, 0, len).Trim() : string.Empty;
            }
        }

        if (currentFg == targetHwnd)
        {
            return true;
        }

        if (targetPid > 0 && currentPid == (uint)targetPid)
        {
            return true;
        }

        var root = PInvoke.GetAncestor(hFg, GET_ANCESTOR_FLAGS.GA_ROOT);
        if (!root.IsNull)
        {
            if ((IntPtr)root == targetHwnd)
            {
                return true;
            }

            PInvoke.GetWindowThreadProcessId(root, out var rootPid);
            if (targetPid > 0 && rootPid == (uint)targetPid)
            {
                return true;
            }
        }

        return false;
    }

    private static async Task<bool> WaitForTargetForegroundAsync(IntPtr hwnd, int processId, int maxWaitMs = 400)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < maxWaitMs)
        {
            if (IsTargetForegroundWindow(hwnd, processId, out _, out _, out _))
            {
                return true;
            }
            await Task.Delay(35);
        }

        return IsTargetForegroundWindow(hwnd, processId, out _, out _, out _);
    }

    private static bool IsRestorableWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || !PInvoke.IsWindow((HWND)hwnd)) return false;
        string cls;
        unsafe
        {
            Span<char> buffer = stackalloc char[64];
            fixed (char* p = buffer)
            {
                int len = PInvoke.GetClassName((HWND)hwnd, p, buffer.Length);
                cls = len > 0 ? new string(p, 0, len) : string.Empty;
            }
        }
        if (cls is "Shell_TrayWnd" or "Progman" or "WorkerW" or "Windows.UI.Core.CoreWindow" or "DV2ControlHost" or "SearchHost")
        {
            return false;
        }
        return true;
    }

    private static void ForceForegroundWindow(IntPtr hwnd) => SafeCursorManager.ForceForegroundWindow(hwnd);

    private static void SendKeyPressAtomic(ushort vkCode)
    {
        ushort scan = (ushort)PInvoke.MapVirtualKey(vkCode, 0);
        var inputs = new INPUT[2];

        inputs[0].type = INPUT_TYPE.INPUT_KEYBOARD;
        inputs[0].Anonymous.ki = new KEYBDINPUT
        {
            wVk = (VIRTUAL_KEY)vkCode,
            wScan = scan,
            dwFlags = 0,
            time = 0,
            dwExtraInfo = 0
        };

        inputs[1].type = INPUT_TYPE.INPUT_KEYBOARD;
        inputs[1].Anonymous.ki = new KEYBDINPUT
        {
            wVk = (VIRTUAL_KEY)vkCode,
            wScan = scan,
            dwFlags = KEYBD_EVENT_FLAGS.KEYEVENTF_KEYUP,
            time = 0,
            dwExtraInfo = 0
        };

        UserIdleGuard.MarkSyntheticInput();
        unsafe
        {
            PInvoke.SendInput(inputs, sizeof(INPUT));
        }
    }

    private static void SendCtrlVAtomic()
    {
        ushort ctrlScan = (ushort)PInvoke.MapVirtualKey((uint)VIRTUAL_KEY.VK_CONTROL, 0);
        ushort vScan = (ushort)PInvoke.MapVirtualKey((uint)VIRTUAL_KEY.VK_V, 0);
        var inputs = new INPUT[4];

        inputs[0].type = INPUT_TYPE.INPUT_KEYBOARD;
        inputs[0].Anonymous.ki = new KEYBDINPUT { wVk = VIRTUAL_KEY.VK_CONTROL, wScan = ctrlScan, dwFlags = 0 };

        inputs[1].type = INPUT_TYPE.INPUT_KEYBOARD;
        inputs[1].Anonymous.ki = new KEYBDINPUT { wVk = VIRTUAL_KEY.VK_V, wScan = vScan, dwFlags = 0 };

        inputs[2].type = INPUT_TYPE.INPUT_KEYBOARD;
        inputs[2].Anonymous.ki = new KEYBDINPUT { wVk = VIRTUAL_KEY.VK_V, wScan = vScan, dwFlags = KEYBD_EVENT_FLAGS.KEYEVENTF_KEYUP };

        inputs[3].type = INPUT_TYPE.INPUT_KEYBOARD;
        inputs[3].Anonymous.ki = new KEYBDINPUT { wVk = VIRTUAL_KEY.VK_CONTROL, wScan = ctrlScan, dwFlags = KEYBD_EVENT_FLAGS.KEYEVENTF_KEYUP };

        UserIdleGuard.MarkSyntheticInput();
        unsafe
        {
            PInvoke.SendInput(inputs, sizeof(INPUT));
        }
    }

    private static void SendEnterAtomic()
    {
        SendKeyPressAtomic((ushort)VIRTUAL_KEY.VK_RETURN);
    }

    #endregion
}
