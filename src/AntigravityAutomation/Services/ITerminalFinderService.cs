using System;
using System.Collections.Generic;
using AntigravityAutomation.Models;

namespace AntigravityAutomation.Services;

/// <summary>
/// 终端进程探测服务接口。
/// 负责枚举并智能识别系统中运行的 PowerShell / Windows Terminal 实例，支持识别 Claude 与 Kimi Code。
/// </summary>
public interface ITerminalFinderService
{
    /// <summary>
    /// 枚举当前系统中所有运行中的终端窗口，并标记是否具备 Claude 或 Kimi Code 特征。
    /// </summary>
    /// <param name="preferredTarget">优先推荐排序的目标 CLI 类型（Claude 或 Kimi Code）。</param>
    /// <returns>终端进程信息列表，优先目标排在最前面。</returns>
    IReadOnlyList<TerminalProcessInfo> FindTerminalProcesses(TargetCliType? preferredTarget = null);

    /// <summary>
    /// 激活并闪烁指定窗口，供用户肉眼核验窗口对应关系。
    /// </summary>
    /// <param name="hwnd">目标窗口句柄。</param>
    void FlashWindow(IntPtr hwnd);

    /// <summary>
    /// 根据目标进程 ID（如 Windows Terminal 或 Shell），在进程树中穿透探测其关联的所有底层控制台进程 PID（如 kimi.exe、claude.exe、powershell.exe）。
    /// </summary>
    /// <param name="targetProcessId">根进程或目标窗口进程 ID。</param>
    /// <returns>按执行优先级排序的候选控制台进程 PID 列表。</returns>
    IReadOnlyList<int> FindConsoleProcessIds(int targetProcessId);
}
