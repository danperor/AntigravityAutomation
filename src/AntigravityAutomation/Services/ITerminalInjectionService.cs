using System;
using System.Threading.Tasks;

namespace AntigravityAutomation.Services;

/// <summary>
/// 终端输入注入服务接口。
/// 负责激活目标终端窗口，并注入指令文本、选项按键及模拟按下回车，支持注入完成后自动将前台焦点无缝归还至用户原工作窗口。
/// </summary>
public interface ITerminalInjectionService
{
    /// <summary>
    /// 将指定指令注入目标终端窗口，并按回车确认。
    /// </summary>
    /// <param name="hwnd">目标终端窗口句柄。</param>
    /// <param name="processId">目标进程 ID。</param>
    /// <param name="commandText">要输入的指令文本。</param>
    /// <param name="pressEnter">是否输入回车键。</param>
    /// <param name="restorePreviousFocus">执行完毕后是否自动切回用户原先正在操作的工作窗口。</param>
    /// <returns>注入是否成功。</returns>
    Task<bool> InjectCommandAsync(IntPtr hwnd, int processId, string commandText, bool pressEnter, bool restorePreviousFocus = false);

    /// <summary>
    /// 直接向目标终端窗口发送数字选项并回车确认（不经过系统剪贴板，极速可靠且不影响用户剪贴板内容）。
    /// </summary>
    /// <param name="hwnd">目标终端窗口句柄。</param>
    /// <param name="processId">目标进程 ID。</param>
    /// <param name="optionNumber">选项数字编号（如 1 或 2）。</param>
    /// <param name="restorePreviousFocus">执行完毕后是否自动切回用户原先正在操作的工作窗口。</param>
    /// <param name="clearPrefix">注入前是否先发送退格键清理可能存在的残留脏按键（如误触按键）。</param>
    /// <returns>注入是否成功。</returns>
    Task<bool> InjectOptionAsync(IntPtr hwnd, int processId, int optionNumber, bool restorePreviousFocus = false, bool clearPrefix = false);

    /// <summary>
    /// 【最佳实践 1】：后台无打扰静默注入选项（Zero Focus Stealing）。
    /// 完全不调用 ForceForegroundWindow，不抢前台焦点，通过控制台原生 WriteConsoleInput 与 Win32 PostMessage 双通道向目标注入选项数字与回车。
    /// 前台用户当前窗口（如 Notepad++）光标纹丝不动，零切屏、零闪烁。
    /// </summary>
    /// <param name="hwnd">目标终端窗口句柄。</param>
    /// <param name="processId">目标进程 ID。</param>
    /// <param name="optionNumber">选项数字（如 1 或 2）。</param>
    /// <param name="clearPrefix">是否在注入前发送退格清理残留脏字符。</param>
    /// <returns>静默注入通道是否成功投递。</returns>
    Task<bool> InjectOptionSilentlyAsync(IntPtr hwnd, int processId, int optionNumber, bool clearPrefix = false);

    /// <summary>
    /// 【最佳实践 1】：后台无打扰静默注入指令文本与回车（Zero Focus Stealing）。
    /// </summary>
    /// <param name="hwnd">目标终端窗口句柄。</param>
    /// <param name="processId">目标进程 ID。</param>
    /// <param name="commandText">要输入的指令文本。</param>
    /// <param name="pressEnter">是否输入回车。</param>
    /// <returns>静默注入通道是否成功投递。</returns>
    Task<bool> InjectCommandSilentlyAsync(IntPtr hwnd, int processId, string commandText, bool pressEnter);

    /// <summary>
    /// 【最佳实践 2】：人性化深度避峰挂起等待（Human-Centric Guard）。
    /// 彻底废除强制超时，只要检测到用户在实体键鼠打字操作或处于 IME 输入法编辑状态，无限期挂起避让，绝不强行夺焦破门。
    /// 仅当连续 2500ms（2.5秒）完全无键鼠操作且输入法无候选激活时才允许返回。
    /// </summary>
    /// <param name="targetHwnd">目标终端窗口句柄（若当前前台已经是目标终端则直接放行）。</param>
    /// <param name="cancellationToken">取消令牌，支持外部停止监控时安全退出。</param>
    /// <param name="idleThresholdMs">无键鼠操作的空闲阈值（默认 2500ms，2.5秒）。</param>
    Task WaitForHumanCentricIdleAsync(IntPtr targetHwnd, uint idleThresholdMs = 2500, System.Threading.CancellationToken cancellationToken = default);

    /// <summary>
    /// 获取自最后一次物理键鼠操作以来流逝的毫秒数。
    /// </summary>
    uint GetLastInputElapsedMilliseconds();

    /// <summary>
    /// 检查当前系统前台窗口是否处于文本光标编辑或中文输入法（IME）选词状态。
    /// </summary>
    bool IsForegroundWindowInImeOrEditingMode();

    /// <summary>
    /// 将目标窗口强行唤醒并置顶至前台获取输入焦点。
    /// </summary>
    /// <param name="hwnd">目标窗口句柄。</param>
    /// <returns>是否成功执行前台激活。</returns>
    bool FocusWindow(IntPtr hwnd);
}
