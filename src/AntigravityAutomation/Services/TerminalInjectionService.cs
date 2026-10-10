using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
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

    public TerminalInjectionService(ILoggingService loggingService, ITerminalFinderService terminalFinder)
    {
        _loggingService = loggingService ?? throw new ArgumentNullException(nameof(loggingService));
        _terminalFinder = terminalFinder ?? throw new ArgumentNullException(nameof(terminalFinder));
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

    public async Task<bool> InjectOptionSilentlyAsync(IntPtr hwnd, int processId, int optionNumber, bool clearPrefix = false)
    {
        const string step = "后台静默注入";
        var clearNote = clearPrefix ? " [附带前缀退格清理]" : "";
        _loggingService.LogInfo($"正在尝试【后台无打扰静默注入】选项 [{optionNumber}]{clearNote} (PID: {processId}, HWND: {hwnd})...", step);

        bool consoleInjected = false;
        char optChar = (char)('0' + optionNumber);
        ushort vkDigit = (ushort)(0x30 + optionNumber);

        // 1. 穿透探测并定位目标进程及子进程树中的控制台进程（如 kimi.exe、powershell.exe、cmd.exe）
        var candidatePids = _terminalFinder.FindConsoleProcessIds(processId);
        foreach (var pid in candidatePids)
        {
            if (TryWriteConsoleInputKey(pid, optChar, vkDigit, clearPrefix, pressEnter: true))
            {
                consoleInjected = true;
                _loggingService.LogInfo($"✓ [控制台原生输入通道] 成功向目标进程 (PID: {pid}) 写入选项 '{optionNumber}' 与回车确认 (零夺焦模式)", step);
                break;
            }
        }

        // 2. 双保险：若顶层窗口句柄有效，同时向窗口句柄直接异步投递 Win32 消息 (WM_KEYDOWN + WM_CHAR + WM_KEYUP)
        bool postSuccess = false;
        if (hwnd != IntPtr.Zero && PInvoke.IsWindow((HWND)hwnd))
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

    public async Task<bool> InjectCommandSilentlyAsync(IntPtr hwnd, int processId, string commandText, bool pressEnter)
    {
        const string step = "后台指令静默注入";
        _loggingService.LogInfo($"正在尝试【后台无打扰静默注入】指令 \"{commandText}\" (PID: {processId}, 回车: {pressEnter})...", step);

        bool consoleInjected = false;
        var candidatePids = _terminalFinder.FindConsoleProcessIds(processId);

        foreach (var pid in candidatePids)
        {
            if (TryWriteConsoleInputCommand(pid, commandText, pressEnter))
            {
                consoleInjected = true;
                _loggingService.LogInfo($"✓ [控制台原生输入通道] 成功向目标进程 (PID: {pid}) 写入指令文本与回车 (零夺焦模式)", step);
                break;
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

    private bool TryWriteConsoleInputKey(int targetPid, char c, ushort vk, bool clearPrefix, bool pressEnter)
    {
        try
        {
            PInvoke.FreeConsole();
            if (!PInvoke.AttachConsole((uint)targetPid))
            {
                return false;
            }

            try
            {
                var hStdin = PInvoke.GetStdHandle(STD_HANDLE.STD_INPUT_HANDLE);
                if (hStdin.IsNull || (IntPtr)hStdin == new IntPtr(-1))
                {
                    return false;
                }

                var records = new List<INPUT_RECORD>();

                // 若需要清理前缀脏字符（如误打入的 'c' 或方向键残余）：发送 4 次退格
                if (clearPrefix)
                {
                    for (int i = 0; i < 4; i++)
                    {
                        records.AddRange(CreateKeyRecords('\b', (ushort)VIRTUAL_KEY.VK_BACK));
                    }
                }

                // 写入目标按键（按下 + 抬起）
                records.AddRange(CreateKeyRecords(c, vk));

                // 写入回车确认（按下 + 抬起）
                if (pressEnter)
                {
                    records.AddRange(CreateKeyRecords('\r', (ushort)VIRTUAL_KEY.VK_RETURN));
                }

                var arr = records.ToArray();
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
            finally
            {
                PInvoke.FreeConsole();
            }
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"TryWriteConsoleInputKey 异常 (PID: {targetPid}): {ex.Message}", "后台静默注入");
            return false;
        }
    }

    private bool TryWriteConsoleInputCommand(int targetPid, string commandText, bool pressEnter)
    {
        try
        {
            PInvoke.FreeConsole();
            if (!PInvoke.AttachConsole((uint)targetPid))
            {
                return false;
            }

            try
            {
                var hStdin = PInvoke.GetStdHandle(STD_HANDLE.STD_INPUT_HANDLE);
                if (hStdin.IsNull || (IntPtr)hStdin == new IntPtr(-1))
                {
                    return false;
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
                        else vk = (ushort)PInvoke.VkKeyScan(c);

                        records.AddRange(CreateKeyRecords(c, vk));
                    }
                }

                if (pressEnter)
                {
                    records.AddRange(CreateKeyRecords('\r', (ushort)VIRTUAL_KEY.VK_RETURN));
                }

                var arr = records.ToArray();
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
            finally
            {
                PInvoke.FreeConsole();
            }
        }
        catch (Exception ex)
        {
            _loggingService.LogWarning($"TryWriteConsoleInputCommand 异常 (PID: {targetPid}): {ex.Message}", "后台指令静默注入");
            return false;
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
        var lii = new LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>() };
        if (PInvoke.GetLastInputInfo(ref lii))
        {
            return (uint)Environment.TickCount - lii.dwTime;
        }
        return uint.MaxValue;
    }

    public bool IsForegroundWindowInImeOrEditingMode()
    {
        var fg = PInvoke.GetForegroundWindow();
        if (fg.IsNull || !PInvoke.IsWindow(fg))
        {
            return false;
        }

        var threadId = PInvoke.GetWindowThreadProcessId(fg, out _);
        if (threadId == 0)
        {
            return false;
        }

        // 1. 通过 GetGUIThreadInfo 检查是否有活动光标在进行文本编辑
        var gui = new GUITHREADINFO { cbSize = (uint)Marshal.SizeOf<GUITHREADINFO>() };
        if (PInvoke.GetGUIThreadInfo(threadId, ref gui))
        {
            // 若存在有效 Caret 光标且具有实际尺寸，说明用户当前正处于输入框编辑状态
            if (!gui.hwndCaret.IsNull &&
                (gui.rcCaret.right > gui.rcCaret.left || gui.rcCaret.bottom > gui.rcCaret.top))
            {
                return true;
            }

            // 若有菜单正在打开或处于拖动移动状态
            if (!gui.hwndMenuOwner.IsNull || !gui.hwndMoveSize.IsNull)
            {
                return true;
            }
        }

        // 2. 检查前台活动窗口的输入法 (IME) 上下文是否打开（正在打字或候选词输入）
        try
        {
            var hImc = PInvoke.ImmGetContext(fg);
            if (!hImc.IsNull)
            {
                try
                {
                    if (PInvoke.ImmGetOpenStatus(hImc))
                    {
                        return true;
                    }
                }
                finally
                {
                    PInvoke.ImmReleaseContext(fg, hImc);
                }
            }
        }
        catch
        {
            // 忽略非标准窗口的 IMM 检查异常
        }

        return false;
    }

    public async Task WaitForHumanCentricIdleAsync(IntPtr targetHwnd, uint idleThresholdMs = DefaultHumanIdleThresholdMs, CancellationToken cancellationToken = default)
    {
        const string step = "避峰协议";
        var currentFg = (IntPtr)PInvoke.GetForegroundWindow();
        if (currentFg == targetHwnd)
        {
            // 目标终端本身已处于前台活动状态，无需避让
            return;
        }

        int round = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            // 1. 检查物理键盘鼠标闲置时间（彻底废除 1.2 秒强制超时限制！）
            var idleMs = GetLastInputElapsedMilliseconds();

            // 2. 检查前台是否处于文本光标编辑或 IME 候选词输入中
            bool isImeOrEditing = IsForegroundWindowInImeOrEditingMode();

            // 只有当连续闲置时长达到人类安全认知线（>=2500ms），且不在 IME 选词中，才允许安全切入
            if (idleMs >= idleThresholdMs && !isImeOrEditing)
            {
                if (round > 0)
                {
                    _loggingService.LogInfo($"✓ [深度避峰通过] 用户连续闲置 {idleMs}ms (>= {idleThresholdMs}ms) 且非输入法选词，安全切入时机成熟！", step);
                }
                return;
            }

            if (round % 10 == 0) // 每 1 秒记录一次避让日志，避免刷屏
            {
                var reason = isImeOrEditing
                    ? "检测到前台窗口处于中文输入法(IME)选词或文本编辑状态"
                    : $"用户键鼠操作活跃中 (距上次操作仅 {idleMs}ms < 阈值 {idleThresholdMs}ms)";

                _loggingService.LogInfo($"[深度避峰挂起] {reason}，守护程序无限期静默避让中，绝不强行夺焦破门...", step);
            }

            round++;
            await Task.Delay(100, cancellationToken);
        }
    }

    #endregion

    #region 前台激活与焦点恢复兜底模式

    public async Task<bool> InjectOptionAsync(IntPtr hwnd, int processId, int optionNumber, bool restorePreviousFocus = false, bool clearPrefix = false)
    {
        const string step = "前台选项注入";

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
            // 若用户当前在其他工作窗口（如 Notepad++），执行人性化深度避峰挂起等待（彻底废除 1.2 秒硬超时）
            if (shouldRestore)
            {
                await WaitForHumanCentricIdleAsync(hwnd, DefaultHumanIdleThresholdMs, CancellationToken.None);
            }

            var clearNote = clearPrefix ? " [附带前缀退格清理]" : "";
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
        catch (Exception ex)
        {
            _loggingService.LogError($"向目标终端注入选项 {optionNumber} 时发生错误: {ex.Message}", step, ex);
            return false;
        }
    }

    public async Task<bool> InjectCommandAsync(IntPtr hwnd, int processId, string commandText, bool pressEnter, bool restorePreviousFocus = false)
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
            if (shouldRestore)
            {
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
