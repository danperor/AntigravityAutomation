using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using AntigravityAutomation.Models;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Diagnostics.ToolHelp;
using Windows.Win32.UI.WindowsAndMessaging;

namespace AntigravityAutomation.Services;

/// <summary>
/// 终端进程探测服务实现。
/// 使用 Windows API 枚举可见控制台窗口，并通过进程快照嗅探子进程（如 node.exe / claude.exe）以精准甄别 Claude 终端。
/// </summary>
public sealed class TerminalFinderService : ITerminalFinderService
{
    private static readonly HashSet<string> TargetProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "powershell",
        "pwsh",
        "WindowsTerminal",
        "cmd"
    };

    public IReadOnlyList<TerminalProcessInfo> FindTerminalProcesses(TargetCliType? preferredTarget = null)
    {
        var result = new List<TerminalProcessInfo>();
        var parentChildMap = BuildProcessParentMap();

        // 枚举系统中所有顶级可见窗口
        PInvoke.EnumWindows((HWND hwnd, LPARAM lParam) =>
        {
            if (!PInvoke.IsWindowVisible(hwnd))
            {
                return true;
            }

            PInvoke.GetWindowThreadProcessId(hwnd, out var pid);
            if (pid <= 0)
            {
                return true;
            }

            try
            {
                using var proc = Process.GetProcessById((int)pid);
                var procName = proc.ProcessName;

                if (!TargetProcessNames.Contains(procName))
                {
                    return true;
                }

                // 获取窗口标题
                string title;
                unsafe
                {
                    Span<char> buffer = stackalloc char[256];
                    fixed (char* p = buffer)
                    {
                        int len = PInvoke.GetWindowText(hwnd, p, buffer.Length);
                        title = len > 0 ? new string(p, 0, len).Trim() : string.Empty;
                    }
                }

                // 排除没有标题或系统保留窗口
                if (string.IsNullOrWhiteSpace(title) && procName != "WindowsTerminal")
                {
                    return true;
                }

                // 嗅探是否运行 Claude 或 Kimi Code：
                TargetCliType? cliType = null;
                var cliName = string.Empty;
                var detail = string.Empty;

                // 1. 优先从窗口标题特征检测
                if (title.Contains("kimi", StringComparison.OrdinalIgnoreCase))
                {
                    cliType = TargetCliType.KimiCode;
                    cliName = "Kimi Code";
                    detail = "窗口标题包含 'kimi'";
                }
                else if (title.Contains("claude", StringComparison.OrdinalIgnoreCase))
                {
                    cliType = TargetCliType.Claude;
                    cliName = "Claude Code";
                    detail = "窗口标题包含 'claude'";
                }
                // 2. 从父子进程链快照嗅探
                else if (parentChildMap.TryGetValue((int)pid, out var children))
                {
                    var kimiChild = children.FirstOrDefault(c =>
                        c.ProcessName.Contains("kimi", StringComparison.OrdinalIgnoreCase));

                    if (kimiChild != null)
                    {
                        cliType = TargetCliType.KimiCode;
                        cliName = "Kimi Code";
                        detail = $"检测到 Kimi 子进程: {kimiChild.ProcessName}.exe (PID:{kimiChild.ProcessId})";
                    }
                    else
                    {
                        var claudeChild = children.FirstOrDefault(c =>
                            c.ProcessName.Contains("claude", StringComparison.OrdinalIgnoreCase) ||
                            IsNodeProcessName(c.ProcessName));

                        if (claudeChild != null)
                        {
                            cliType = TargetCliType.Claude;
                            cliName = "Claude Code";
                            detail = $"检测到 Claude 子进程: {claudeChild.ProcessName}.exe (PID:{claudeChild.ProcessId})";
                        }
                    }
                }

                result.Add(new TerminalProcessInfo
                {
                    ProcessId = (int)pid,
                    ProcessName = procName,
                    MainWindowTitle = string.IsNullOrWhiteSpace(title) ? procName : title,
                    MainWindowHandle = (IntPtr)hwnd,
                    DetectedCliType = cliType,
                    DetectedCliName = cliName,
                    DetailDescription = detail
                });
            }
            catch
            {
                // 忽略没有权限访问的系统进程
            }

            return true;
        }, 0);

        // 去重
        var uniqueList = result
            .GroupBy(p => p.MainWindowHandle)
            .Select(g => g.First());

        // 依据当前偏好的 CLI 类型进行动态加权排序：目标工具优先排在第一位
        if (preferredTarget == TargetCliType.KimiCode)
        {
            return uniqueList
                .OrderByDescending(p => p.DetectedCliType == TargetCliType.KimiCode)
                .ThenByDescending(p => p.DetectedCliType == TargetCliType.Claude)
                .ThenByDescending(p => p.ProcessId)
                .ToList();
        }
        else if (preferredTarget == TargetCliType.Claude)
        {
            return uniqueList
                .OrderByDescending(p => p.DetectedCliType == TargetCliType.Claude)
                .ThenByDescending(p => p.DetectedCliType == TargetCliType.KimiCode)
                .ThenByDescending(p => p.ProcessId)
                .ToList();
        }

        return uniqueList
            .OrderByDescending(p => p.DetectedCliType.HasValue)
            .ThenByDescending(p => p.ProcessId)
            .ToList();
    }

    public void FlashWindow(IntPtr hwnd)
    {
        var h = (HWND)hwnd;
        if (hwnd == IntPtr.Zero || !PInvoke.IsWindow(h))
        {
            return;
        }

        // 短暂置顶激活以供肉眼确认
        PInvoke.ShowWindow(h, SHOW_WINDOW_CMD.SW_RESTORE);
        PInvoke.SetForegroundWindow(h);

        // 闪烁窗口边框和任务栏图标 4 次
        var fInfo = new FLASHWINFO
        {
            cbSize = (uint)Marshal.SizeOf<FLASHWINFO>(),
            hwnd = h,
            dwFlags = FLASHWINFO_FLAGS.FLASHW_ALL | FLASHWINFO_FLAGS.FLASHW_TIMERNOFG,
            uCount = 4,
            dwTimeout = 0
        };
        PInvoke.FlashWindowEx(in fInfo);
    }

    public IReadOnlyList<int> FindConsoleProcessIds(int targetProcessId, TargetCliType? preferredCli = null)
    {
        var (directPids, crossTreePids) = ResolveConsoleTargets(targetProcessId, preferredCli);
        if (crossTreePids.Count == 0)
        {
            return directPids;
        }

        // 若目标进程树无直接控制台子孙（Windows Terminal -Embedding 托管），
        // 且跨树匹配到唯一 CLI 进程时合并返回，便于 QuickEdit 关闭与文本兜底探测使用。
        var merged = new List<int>(directPids.Count + crossTreePids.Count);
        merged.AddRange(crossTreePids);
        foreach (var pid in directPids)
        {
            if (!merged.Contains(pid))
            {
                merged.Add(pid);
            }
        }
        return merged;
    }

    public (IReadOnlyList<int> DirectPids, IReadOnlyList<int> CrossTreeCliPids) ResolveConsoleTargets(
        int targetProcessId,
        TargetCliType? preferredCli = null)
    {
        if (targetProcessId <= 0)
        {
            return (Array.Empty<int>(), Array.Empty<int>());
        }

        var (parentChildMap, allProcesses) = BuildProcessSnapshot();

        // 广度优先递归遍历目标进程的所有后代进程
        var allDescendants = new List<ProcessInfoSnapshot>();
        var queue = new Queue<int>();
        queue.Enqueue(targetProcessId);

        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            if (parentChildMap.TryGetValue(cur, out var children))
            {
                foreach (var child in children)
                {
                    allDescendants.Add(child);
                    queue.Enqueue(child.ProcessId);
                }
            }
        }

        // 智能优先级排序：
        // 1. 直接运行的匹配目标 CLI 进程（kimi.exe、claude.exe）最高优先级
        // 2. 宿主控制台 Shell（powershell.exe、pwsh.exe、cmd.exe）
        // 3. node.exe 进程
        // 4. 其他后代进程
        // 5. 目标进程 targetProcessId 本身
        var orderedDirect = allDescendants
            .OrderByDescending(p => MatchesCliName(p.ProcessName, preferredCli))
            .ThenByDescending(p => p.ProcessName.Contains("kimi", StringComparison.OrdinalIgnoreCase) ||
                                   p.ProcessName.Contains("claude", StringComparison.OrdinalIgnoreCase))
            .ThenByDescending(p => IsShellProcessName(p.ProcessName))
            .ThenByDescending(p => IsNodeProcessName(p.ProcessName))
            .Select(p => p.ProcessId)
            .ToList();

        orderedDirect.Add(targetProcessId);
        var directPids = orderedDirect.Distinct().ToList();

        allProcesses.TryGetValue(targetProcessId, out var targetProc);
        bool isWindowsTerminal = targetProc != null &&
            targetProc.ProcessName.Contains("WindowsTerminal", StringComparison.OrdinalIgnoreCase);

        if (!isWindowsTerminal)
        {
            return (directPids, Array.Empty<int>());
        }

        // 检测 Windows Terminal 进程树内是否已直接包含目标 CLI 进程（避免混合多标签页场景：
        // 标签 1 是 COM -Embedding 托管的 claude.exe，标签 2 是 WT 内部新建的普通 powershell.exe，
        // 若仅以存在 powershell.exe 就提前返回，会漏掉真正的 claude.exe 并误投到标签 2！）
        bool hasDirectPreferredCli = preferredCli.HasValue
            ? allDescendants.Any(p => MatchesCliName(p.ProcessName, preferredCli))
            : allDescendants.Any(p =>
                p.ProcessName.Contains("claude", StringComparison.OrdinalIgnoreCase) ||
                p.ProcessName.Contains("kimi", StringComparison.OrdinalIgnoreCase));

        if (hasDirectPreferredCli)
        {
            return (directPids, Array.Empty<int>());
        }

        // Windows 11 默认终端 COM (-Embedding) 托管模式兼容（含混合多标签页场景）：
        // 在全局快照中寻找匹配目标 CLI 类型的独立控制台进程，交给调用方优先按缓冲区校验后走 WriteConsoleInput。
        var crossTreeCli = allProcesses.Values
            .Where(p => p.ProcessId != targetProcessId && MatchesCliName(p.ProcessName, preferredCli))
            .OrderByDescending(p => p.ProcessId)
            .Select(p => p.ProcessId)
            .Distinct()
            .ToList();

        // 若找到了独立的跨树目标 CLI 进程，但进程树里只有无关普通 Shell（非目标 CLI），
        // 则不在 DirectPids 里保留那些无关 Shell，防止误向其他标签页发送按键。
        if (crossTreeCli.Count > 0 && preferredCli.HasValue)
        {
            return (new[] { targetProcessId }, crossTreeCli);
        }

        return (directPids, crossTreeCli);
    }

    private static bool MatchesCliName(string processName, TargetCliType? preferredCli)
    {
        if (string.IsNullOrEmpty(processName)) return false;
        return preferredCli switch
        {
            TargetCliType.Claude => processName.Contains("claude", StringComparison.OrdinalIgnoreCase),
            TargetCliType.KimiCode => processName.Contains("kimi", StringComparison.OrdinalIgnoreCase),
            _ => processName.Contains("claude", StringComparison.OrdinalIgnoreCase) ||
                 processName.Contains("kimi", StringComparison.OrdinalIgnoreCase)
        };
    }

    private static bool IsShellProcessName(string processName) =>
        processName.Contains("powershell", StringComparison.OrdinalIgnoreCase) ||
        processName.Contains("pwsh", StringComparison.OrdinalIgnoreCase) ||
        processName.Equals("cmd", StringComparison.OrdinalIgnoreCase) ||
        processName.Equals("cmd.exe", StringComparison.OrdinalIgnoreCase);

    private static bool IsNodeProcessName(string processName) =>
        processName.Equals("node", StringComparison.OrdinalIgnoreCase) ||
        processName.Equals("node.exe", StringComparison.OrdinalIgnoreCase);

    #region 进程树快照分析

    private sealed record ProcessInfoSnapshot(int ProcessId, int ParentId, string ProcessName);

    /// <summary>
    /// 构建全系统进程的 父PID -> 子进程列表 映射表。
    /// 使用 Toolhelp32 快照，耗时极短 (<2ms)，安全且不需要管理员权限。
    /// </summary>
    private static Dictionary<int, List<ProcessInfoSnapshot>> BuildProcessParentMap()
    {
        return BuildProcessSnapshot().ParentChildMap;
    }

    private static (Dictionary<int, List<ProcessInfoSnapshot>> ParentChildMap, Dictionary<int, ProcessInfoSnapshot> AllProcesses) BuildProcessSnapshot()
    {
        var map = new Dictionary<int, List<ProcessInfoSnapshot>>();
        var all = new Dictionary<int, ProcessInfoSnapshot>();
        var snapshot = PInvoke.CreateToolhelp32Snapshot(CREATE_TOOLHELP_SNAPSHOT_FLAGS.TH32CS_SNAPPROCESS, 0);

        if (snapshot.IsNull || (IntPtr)snapshot == new IntPtr(-1))
        {
            return (map, all);
        }

        try
        {
            unsafe
            {
                var entry = new PROCESSENTRY32W { dwSize = (uint)sizeof(PROCESSENTRY32W) };
                if (PInvoke.Process32FirstW(snapshot, &entry))
                {
                    do
                    {
                        var pid = (int)entry.th32ProcessID;
                        var parentId = (int)entry.th32ParentProcessID;
                        var name = entry.szExeFile.ToString();
                        var snap = new ProcessInfoSnapshot(pid, parentId, name);
                        all[pid] = snap;

                        if (!map.TryGetValue(parentId, out var list))
                        {
                            list = new List<ProcessInfoSnapshot>();
                            map[parentId] = list;
                        }

                        list.Add(snap);
                    } while (PInvoke.Process32NextW(snapshot, &entry));
                }
            }
        }
        finally
        {
            PInvoke.CloseHandle(snapshot);
        }

        return (map, all);
    }

    #endregion
}
