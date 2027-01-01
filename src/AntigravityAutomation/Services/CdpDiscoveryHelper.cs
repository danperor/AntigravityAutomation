// 文件用途：CDP 调试端口与目标进程统一发现助手 CdpDiscoveryHelper。
// 职责：
//   1. 按可执行文件绝对路径精确查找目标应用的全部运行中进程（使用 QueryFullProcessImageNameW，
//      比 Process.MainModule 更快且更不易触发权限拒访）。
//   2. 多通道发现目标应用的有效 CDP 调试端口（避免仅依赖 DevToolsActivePort 单点失效）：
//      a) 优先读取 %APPDATA%\<UserDataDirectoryName>\DevToolsActivePort，并通过 /json/version
//         校验端口存活与 PID 归属（防止误连残留端口文件或其他应用的同端口实例）。
//      b) 若端口文件不存在或已失效，且目标进程正在运行：
//         - 解析主进程启动命令行中的 --remote-debugging-port 参数；
//         - 通过 Win32 GetExtendedTcpTable（IPv4 + IPv6）枚举该目标全部运行中 PID 监听的
//           本机回环 TCP 端口，并向 /json/version 发起直连探测（禁用系统代理，防止 Clash/V2Ray
//           等系统代理劫持 127.0.0.1），按 webSocketDebuggerUrl 严格验证为 Chromium/Electron CDP。
//   3. 区分"应用未启动"与"进程已运行但未开启调试端口"，向 UI 与日志返回精准诊断结果。
//   4. 从运行中的 Electron 主进程命令行提取用户原有启动参数（如 --disable-quic），
//      供"调试重启"时原样保留（仅剥离旧的 --remote-debugging-port）。

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AntigravityAutomation.Models;

namespace AntigravityAutomation.Services;

/// <summary>
/// 单次 CDP 调试端口与进程状态探测结果。
/// </summary>
public sealed record CdpDiscoveryResult(
    int? Port,
    string EndpointHost,
    bool IsProcessRunning,
    int RunningProcessCount,
    string DiscoverySource,
    IReadOnlyList<int> InspectedPorts,
    string DiagnosticMessage);

/// <summary>
/// 通过 CDP /json/list 枚举到的单个可调试目标描述符（涵盖 page / iframe / webview 等类型）。
/// </summary>
public sealed record CdpTargetDescriptor(
    string Id,
    string Type,
    string Title,
    string Url,
    string WebSocketDebuggerUrl);

/// <summary>
/// 目标进程与 CDP 调试端口统一发现助手。
/// </summary>
public static class CdpDiscoveryHelper
{
    private const string DevToolsPortFileName = "DevToolsActivePort";

    private const uint PROCESS_QUERY_INFORMATION = 0x0400;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint PROCESS_VM_READ = 0x0010;

    private const int AF_INET = 2;
    private const int AF_INET6 = 23;
    private const int TCP_TABLE_OWNER_PID_LISTENER = 3;
    private const uint ERROR_SUCCESS = 0;
    private const uint ERROR_INSUFFICIENT_BUFFER = 122;

    // 直连回环探测专用的共享 HttpClient：强制禁用系统代理（UseProxy = false），
    // 防止本机开启 HTTP 代理（如 Clash/V2Ray）时错误拦截 127.0.0.1 探测请求。
    private static readonly HttpClient LoopbackProbeClient = new(new SocketsHttpHandler
    {
        UseProxy = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        ConnectTimeout = TimeSpan.FromMilliseconds(800)
    })
    {
        Timeout = TimeSpan.FromMilliseconds(1500)
    };

    #region Win32 P/Invoke

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_BASIC_INFORMATION
    {
        public IntPtr Reserved1;
        public IntPtr PebBaseAddress;
        public IntPtr Reserved2_0;
        public IntPtr Reserved2_1;
        public IntPtr UniqueProcessId;
        public IntPtr Reserved3;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(
        IntPtr hProcess,
        uint dwFlags,
        [Out] char[] lpExeName,
        ref uint lpdwSize);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(
        IntPtr processHandle,
        int processInformationClass,
        ref PROCESS_BASIC_INFORMATION processInformation,
        int processInformationLength,
        out int returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ReadProcessMemory(
        IntPtr hProcess,
        IntPtr lpBaseAddress,
        [Out] byte[] lpBuffer,
        int dwSize,
        out IntPtr lpNumberOfBytesRead);

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(
        IntPtr pTcpTable,
        ref int pdwSize,
        [MarshalAs(UnmanagedType.Bool)] bool bOrder,
        int ulAf,
        int tableClass,
        uint reserved);

    #endregion

    private sealed record TcpListenerEntry(int Port, int Pid, bool IsIPv6);

    /// <summary>
    /// 获取目标应用用户数据目录下 DevToolsActivePort 文件的完整路径。
    /// </summary>
    public static string GetPortFilePath(AppTargetProfile profile)
    {
        var appDataPath = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (string.IsNullOrWhiteSpace(appDataPath) || string.IsNullOrWhiteSpace(profile.UserDataDirectoryName))
        {
            return string.Empty;
        }

        return Path.Combine(appDataPath, profile.UserDataDirectoryName, DevToolsPortFileName);
    }

    /// <summary>
    /// 按可执行文件绝对路径精确查找目标应用的全部运行中进程（调用方负责 Dispose 返回的 Process）。
    /// </summary>
    public static Process[] FindMatchingProcesses(AppTargetProfile profile)
    {
        if (profile is null || string.IsNullOrWhiteSpace(profile.ExePath))
        {
            return Array.Empty<Process>();
        }

        var processName = Path.GetFileNameWithoutExtension(profile.ExePath);
        if (string.IsNullOrWhiteSpace(processName))
        {
            return Array.Empty<Process>();
        }

        var normalizedTarget = NormalizePathSafe(profile.ExePath);
        var matched = new List<Process>();

        foreach (var process in Process.GetProcessesByName(processName))
        {
            try
            {
                var imagePath = TryGetProcessImagePath(process);
                if (!string.IsNullOrWhiteSpace(imagePath) &&
                    string.Equals(NormalizePathSafe(imagePath), normalizedTarget, StringComparison.OrdinalIgnoreCase))
                {
                    matched.Add(process);
                }
                else
                {
                    process.Dispose();
                }
            }
            catch
            {
                try { process.Dispose(); } catch { }
            }
        }

        return matched.ToArray();
    }

    /// <summary>
    /// 查找目标应用全部运行中进程的 PID 集合（内部自动释放所有进程句柄）。
    /// </summary>
    public static HashSet<int> FindMatchingProcessIds(AppTargetProfile profile)
    {
        var result = new HashSet<int>();
        var processes = FindMatchingProcesses(profile);
        foreach (var p in processes)
        {
            try
            {
                result.Add(p.Id);
            }
            catch
            {
                // 进程可能已退出，忽略。
            }
            finally
            {
                try { p.Dispose(); } catch { }
            }
        }
        return result;
    }

    /// <summary>
    /// 多通道发现目标应用的活跃 CDP 调试端口，并返回进程运行状态与诊断信息。
    /// </summary>
    public static async Task<CdpDiscoveryResult> DiscoverAsync(
        AppTargetProfile profile,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(profile);

        var hasConfiguredExe = !string.IsNullOrWhiteSpace(profile.ExePath) && File.Exists(profile.ExePath);
        var runningPids = FindMatchingProcessIds(profile);
        var isProcessRunning = runningPids.Count > 0;
        var inspectedPorts = new List<int>();

        var portFilePath = GetPortFilePath(profile);
        var portFileExists = !string.IsNullOrWhiteSpace(portFilePath) && File.Exists(portFilePath);
        var filePort = portFileExists ? TryReadPortFromFile(portFilePath) : null;

        // 预先采集系统本机回环 TCP 监听表，用于：
        //   1. 验证 DevToolsActivePort 端口归属，防止陈旧端口文件误连其他同端口应用；
        //   2. 当 DevToolsActivePort 缺失/失效时，自动扫描目标进程自有监听端口。
        var allListeners = GetAllLoopbackTcpListeners();

        // ===== 通道 1：DevToolsActivePort 文件 =====
        if (filePort is int fp)
        {
            // 若已知目标可执行文件存在但当前无任何进程运行，则该端口文件必为上次残留，直接跳过。
            if (!hasConfiguredExe || isProcessRunning)
            {
                var ownerPids = allListeners
                    .Where(l => l.Port == fp)
                    .Select(l => l.Pid)
                    .Distinct()
                    .ToArray();

                // 若能查到端口所属进程且完全不属于当前目标进程，则说明是残留文件被其他应用占用了端口。
                var ownedByOtherProcess = isProcessRunning &&
                                          ownerPids.Length > 0 &&
                                          !ownerPids.Any(pid => runningPids.Contains(pid));

                if (!ownedByOtherProcess)
                {
                    inspectedPorts.Add(fp);
                    var host = await ProbeCdpEndpointHostAsync(fp, preferIPv6: false, cancellationToken);
                    if (host is not null)
                    {
                        return new CdpDiscoveryResult(
                            Port: fp,
                            EndpointHost: host,
                            IsProcessRunning: true,
                            RunningProcessCount: runningPids.Count,
                            DiscoverySource: "DevToolsActivePort",
                            InspectedPorts: inspectedPorts,
                            DiagnosticMessage: $"从 DevToolsActivePort 发现有效 CDP 端口 {fp}");
                    }
                }
            }
        }

        // 若目标应用未在运行，直接返回未启动状态（避免对陈旧端口文件反复触发 Playwright 连接报错）。
        if (hasConfiguredExe && !isProcessRunning)
        {
            var staleHint = portFileExists
                ? $"已忽略残留端口文件 {DevToolsPortFileName}" + (filePort is int sf ? $"（端口 {sf}）" : string.Empty)
                : $"端口文件 {DevToolsPortFileName} 不存在";

            return new CdpDiscoveryResult(
                Port: null,
                EndpointHost: "127.0.0.1",
                IsProcessRunning: false,
                RunningProcessCount: 0,
                DiscoverySource: "None",
                InspectedPorts: inspectedPorts,
                DiagnosticMessage: $"未检测到目标进程运行（{staleHint}）");
        }

        // ===== 通道 2：从运行中主进程命令行解析 --remote-debugging-port =====
        var candidateQueue = new List<(int Port, bool IsIPv6, string Source, int Priority)>();
        var seenCandidates = new HashSet<(int Port, bool IsIPv6)>();

        if (filePort is int alreadyChecked)
        {
            seenCandidates.Add((alreadyChecked, false));
        }

        var pidRoles = new Dictionary<int, int>(); // 0=主进程/网络服务, 1=其他子进程, 2=Node Sidecar
        foreach (var pid in runningPids)
        {
            var cmdLine = TryGetProcessCommandLine(pid);
            var role = ClassifyElectronProcessRole(cmdLine);
            pidRoles[pid] = role;

            if (role == 0 && !string.IsNullOrWhiteSpace(cmdLine))
            {
                var cliPort = TryParseRemoteDebuggingPort(cmdLine);
                if (cliPort is int cp && seenCandidates.Add((cp, false)))
                {
                    candidateQueue.Add((cp, false, "CommandLine", -1));
                }
            }
        }

        // ===== 通道 3：扫描目标进程自有本机回环监听端口（IPv4 + IPv6） =====
        foreach (var listener in allListeners)
        {
            if (!runningPids.Contains(listener.Pid))
            {
                continue;
            }

            if (seenCandidates.Add((listener.Port, listener.IsIPv6)))
            {
                var priority = pidRoles.TryGetValue(listener.Pid, out var role) ? role : 1;
                candidateQueue.Add((listener.Port, listener.IsIPv6, "ProcessTcpScan", priority));
            }
        }

        // 按优先级排序：命令行显式端口 → Electron 主进程/NetworkService 监听端口 → 其他子进程 → Sidecar。
        candidateQueue.Sort((a, b) =>
        {
            var p = a.Priority.CompareTo(b.Priority);
            if (p != 0) return p;
            var v = a.IsIPv6.CompareTo(b.IsIPv6);
            return v != 0 ? v : a.Port.CompareTo(b.Port);
        });

        foreach (var candidate in candidateQueue)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (!inspectedPorts.Contains(candidate.Port))
            {
                inspectedPorts.Add(candidate.Port);
            }

            var host = await ProbeCdpEndpointHostAsync(candidate.Port, candidate.IsIPv6, cancellationToken);
            if (host is not null)
            {
                return new CdpDiscoveryResult(
                    Port: candidate.Port,
                    EndpointHost: host,
                    IsProcessRunning: isProcessRunning,
                    RunningProcessCount: runningPids.Count,
                    DiscoverySource: candidate.Source,
                    InspectedPorts: inspectedPorts,
                    DiagnosticMessage: $"通过 {candidate.Source} 发现有效 CDP 端口 {candidate.Port}");
            }
        }

        // ===== 未发现有效 CDP 端口：组装精准诊断原因 =====
        string diag;
        if (isProcessRunning)
        {
            var fileNote = portFileExists
                ? $"{DevToolsPortFileName} 文件中的端口" + (filePort is int fp2 ? $" {fp2} " : " ") + "已失效"
                : $"{DevToolsPortFileName} 文件不存在";
            var scannedNote = inspectedPorts.Count > 0
                ? $"已探测进程监听端口 [{string.Join(", ", inspectedPorts)}] 均非 CDP 端点"
                : "进程未监听任何本机 CDP 端口";
            diag = $"{fileNote}，且{scannedNote}";
        }
        else
        {
            diag = portFileExists
                ? $"{DevToolsPortFileName} 端口不可达且未检测到进程运行"
                : $"未找到 {DevToolsPortFileName} 且未检测到进程运行";
        }

        return new CdpDiscoveryResult(
            Port: null,
            EndpointHost: "127.0.0.1",
            IsProcessRunning: isProcessRunning,
            RunningProcessCount: runningPids.Count,
            DiscoverySource: "None",
            InspectedPorts: inspectedPorts,
            DiagnosticMessage: diag);
    }

    /// <summary>
    /// 探测指定端口是否暴露有效的 Chromium/Electron CDP 端点（GET /json/version 返回包含
    /// webSocketDebuggerUrl 的 JSON 对象且非纯 Node.js inspector）。
    /// 成功返回可用主机字符串（"127.0.0.1" 或 "[::1]"），否则返回 null。
    /// </summary>
    public static async Task<string?> ProbeCdpEndpointHostAsync(
        int port,
        bool preferIPv6,
        CancellationToken cancellationToken)
    {
        if (port <= 0 || port > 65535)
        {
            return null;
        }

        var hosts = preferIPv6
            ? new[] { "[::1]", "127.0.0.1" }
            : new[] { "127.0.0.1", "[::1]" };

        foreach (var host in hosts)
        {
            if (await ProbeSingleHostAsync(host, port, cancellationToken))
            {
                return host;
            }
        }

        return null;
    }

    /// <summary>
    /// 通过 CDP HTTP 端点 /json/list 枚举目标浏览器当前暴露的全部可调试目标（含 page、跨源 OOPIF iframe、webview 等）。
    /// 复用禁用系统代理的回环 HttpClient，防止本机代理拦截 127.0.0.1 请求。
    /// </summary>
    public static async Task<IReadOnlyList<CdpTargetDescriptor>> ListTargetsAsync(
        string endpointHost,
        int port,
        CancellationToken cancellationToken)
    {
        var results = new List<CdpTargetDescriptor>();
        if (string.IsNullOrWhiteSpace(endpointHost) || port <= 0 || port > 65535)
        {
            return results;
        }

        try
        {
            using var response = await LoopbackProbeClient.GetAsync(
                $"http://{endpointHost}:{port}/json/list",
                HttpCompletionOption.ResponseContentRead,
                cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return results;
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(body))
            {
                return results;
            }

            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return results;
            }

            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                var id = item.TryGetProperty("id", out var idElem) && idElem.ValueKind == JsonValueKind.String
                    ? idElem.GetString() ?? string.Empty
                    : string.Empty;
                var type = item.TryGetProperty("type", out var typeElem) && typeElem.ValueKind == JsonValueKind.String
                    ? typeElem.GetString() ?? string.Empty
                    : string.Empty;
                var title = item.TryGetProperty("title", out var titleElem) && titleElem.ValueKind == JsonValueKind.String
                    ? titleElem.GetString() ?? string.Empty
                    : string.Empty;
                var url = item.TryGetProperty("url", out var urlElem) && urlElem.ValueKind == JsonValueKind.String
                    ? urlElem.GetString() ?? string.Empty
                    : string.Empty;
                var wsUrl = item.TryGetProperty("webSocketDebuggerUrl", out var wsElem) && wsElem.ValueKind == JsonValueKind.String
                    ? wsElem.GetString() ?? string.Empty
                    : string.Empty;

                if (!string.IsNullOrWhiteSpace(id))
                {
                    results.Add(new CdpTargetDescriptor(id, type, title, url, wsUrl));
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // 查询失败返回空集合，由调用方按瞬态容错处理。
        }

        return results;
    }

    /// <summary>
    /// 通过 CDP HTTP 端点 /json/version 获取浏览器级 WebSocket 调试地址（用于监听 Target 创建/销毁/导航事件）。
    /// </summary>
    public static async Task<string?> GetBrowserWebSocketUrlAsync(
        string endpointHost,
        int port,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(endpointHost) || port <= 0 || port > 65535)
        {
            return null;
        }

        try
        {
            using var response = await LoopbackProbeClient.GetAsync(
                $"http://{endpointHost}:{port}/json/version",
                HttpCompletionOption.ResponseContentRead,
                cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return null;
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(body))
            {
                return null;
            }

            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (doc.RootElement.TryGetProperty("webSocketDebuggerUrl", out var wsElem) &&
                wsElem.ValueKind == JsonValueKind.String)
            {
                var wsUrl = wsElem.GetString();
                if (!string.IsNullOrWhiteSpace(wsUrl) &&
                    (wsUrl.StartsWith("ws://", StringComparison.OrdinalIgnoreCase) ||
                     wsUrl.StartsWith("wss://", StringComparison.OrdinalIgnoreCase)))
                {
                    return wsUrl;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // 忽略瞬态错误，返回 null。
        }

        return null;
    }

    /// <summary>
    /// 从目标运行中进程集合提取主进程的原有用户启动参数（如 --disable-quic），
    /// 自动剔除可执行文件路径与旧的 --remote-debugging-port 参数，供"调试重启"原样保留。
    /// </summary>
    public static string ExtractPreservedUserArgs(IEnumerable<Process> processes)
    {
        if (processes is null)
        {
            return string.Empty;
        }

        string? fallbackCmdLine = null;
        string? mainWindowCmdLine = null;

        foreach (var process in processes)
        {
            try
            {
                if (process.HasExited)
                {
                    continue;
                }

                var cmdLine = TryGetProcessCommandLine(process.Id);
                if (string.IsNullOrWhiteSpace(cmdLine))
                {
                    continue;
                }

                // 仅关注 Electron 主进程（跳过 --type=... 子进程与 Node Sidecar 进程）。
                if (ClassifyElectronProcessRole(cmdLine) != 0 ||
                    cmdLine.Contains("--type=", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (process.MainWindowHandle != IntPtr.Zero)
                {
                    mainWindowCmdLine = cmdLine;
                    break;
                }

                fallbackCmdLine ??= cmdLine;
            }
            catch
            {
                // 进程可能已退出，忽略。
            }
        }

        var selected = mainWindowCmdLine ?? fallbackCmdLine;
        if (string.IsNullOrWhiteSpace(selected))
        {
            return string.Empty;
        }

        return StripExeAndDebugPortArgs(selected);
    }

    /// <summary>
    /// 判断指定本机端口当前是否空闲（未被其他进程占用）。
    /// </summary>
    public static bool IsLoopbackPortAvailable(int port)
    {
        if (port <= 0 || port > 65535)
        {
            return false;
        }

        try
        {
            using var listener = new TcpListener(IPAddress.Loopback, port);
            listener.Start();
            listener.Stop();
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 分配一个系统当前空闲的本机回环 TCP 端口。
    /// </summary>
    public static int AllocateFreeLoopbackPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    /// <summary>
    /// 尝试从命令行字符串解析 --remote-debugging-port 端口号（支持 =port 与空格分隔）。
    /// </summary>
    internal static int? TryParseRemoteDebuggingPort(string commandLine)
    {
        var tokens = SplitCommandLine(commandLine);
        for (var i = 1; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (token.StartsWith("--remote-debugging-port=", StringComparison.OrdinalIgnoreCase))
            {
                var value = token.Substring("--remote-debugging-port=".Length).Trim();
                if (int.TryParse(value, out var port) && port > 0 && port <= 65535)
                {
                    return port;
                }
            }
            else if (string.Equals(token, "--remote-debugging-port", StringComparison.OrdinalIgnoreCase) &&
                     i + 1 < tokens.Count)
            {
                if (int.TryParse(tokens[i + 1].Trim(), out var port) && port > 0 && port <= 65535)
                {
                    return port;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// 从完整命令行移除第 0 项（可执行路径）以及所有 --remote-debugging-port 参数，返回保留的用户参数串。
    /// </summary>
    internal static string StripExeAndDebugPortArgs(string commandLine)
    {
        var tokens = SplitCommandLine(commandLine);
        if (tokens.Count <= 1)
        {
            return string.Empty;
        }

        var kept = new List<string>();
        for (var i = 1; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (token.StartsWith("--remote-debugging-port=", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (string.Equals(token, "--remote-debugging-port", StringComparison.OrdinalIgnoreCase))
            {
                i++; // 跳过紧随其后的端口值
                continue;
            }
            if (token.StartsWith("--type=", StringComparison.OrdinalIgnoreCase))
            {
                // 保险起见，绝不保留子进程标记
                return string.Empty;
            }

            kept.Add(QuoteIfNeeded(token));
        }

        return string.Join(" ", kept);
    }

    /// <summary>
    /// 尝试读取指定 PID 的进程完整命令行（64 位 Windows PEB 读取，零外部依赖）。
    /// </summary>
    internal static string? TryGetProcessCommandLine(int pid)
    {
        if (!Environment.Is64BitProcess || pid <= 0)
        {
            return null;
        }

        var handle = OpenProcess(PROCESS_QUERY_INFORMATION | PROCESS_VM_READ, false, pid);
        if (handle == IntPtr.Zero)
        {
            return null;
        }

        try
        {
            var pbi = new PROCESS_BASIC_INFORMATION();
            var status = NtQueryInformationProcess(
                handle,
                0, // ProcessBasicInformation
                ref pbi,
                Marshal.SizeOf<PROCESS_BASIC_INFORMATION>(),
                out _);
            if (status != 0 || pbi.PebBaseAddress == IntPtr.Zero)
            {
                return null;
            }

            // 64 位 PEB：ProcessParameters 指针位于偏移 0x20。
            var ptrBuf = new byte[8];
            if (!ReadProcessMemory(handle, IntPtr.Add(pbi.PebBaseAddress, 0x20), ptrBuf, ptrBuf.Length, out var read) ||
                read.ToInt64() != ptrBuf.Length)
            {
                return null;
            }

            var processParamsPtr = new IntPtr(BitConverter.ToInt64(ptrBuf, 0));
            if (processParamsPtr == IntPtr.Zero)
            {
                return null;
            }

            // 64 位 RTL_USER_PROCESS_PARAMETERS：CommandLine (UNICODE_STRING, 16 字节) 位于偏移 0x70。
            // 布局：ushort Length (0..1), ushort MaximumLength (2..3), padding (4..7), IntPtr Buffer (8..15)。
            var unicodeStringBuf = new byte[16];
            if (!ReadProcessMemory(handle, IntPtr.Add(processParamsPtr, 0x70), unicodeStringBuf, unicodeStringBuf.Length, out read) ||
                read.ToInt64() != unicodeStringBuf.Length)
            {
                return null;
            }

            var byteLength = BitConverter.ToUInt16(unicodeStringBuf, 0);
            var bufferPtr = new IntPtr(BitConverter.ToInt64(unicodeStringBuf, 8));
            if (byteLength == 0 || byteLength > 65534 || bufferPtr == IntPtr.Zero)
            {
                return null;
            }

            var cmdBytes = new byte[byteLength];
            if (!ReadProcessMemory(handle, bufferPtr, cmdBytes, cmdBytes.Length, out read) ||
                read.ToInt64() <= 0)
            {
                return null;
            }

            var actualBytes = (int)Math.Min(read.ToInt64(), cmdBytes.Length);
            return Encoding.Unicode.GetString(cmdBytes, 0, actualBytes).TrimEnd('\0');
        }
        catch
        {
            return null;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private static async Task<bool> ProbeSingleHostAsync(
        string host,
        int port,
        CancellationToken cancellationToken)
    {
        try
        {
            using var response = await LoopbackProbeClient.GetAsync(
                $"http://{host}:{port}/json/version",
                HttpCompletionOption.ResponseContentRead,
                cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return false;
            }

            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            if (string.IsNullOrWhiteSpace(body))
            {
                return false;
            }

            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            // 必须存在 webSocketDebuggerUrl（Chromium/Electron CDP 浏览器端点特征；Node inspector 不返回此字段）。
            if (!doc.RootElement.TryGetProperty("webSocketDebuggerUrl", out var wsElem) ||
                wsElem.ValueKind != JsonValueKind.String)
            {
                return false;
            }

            var wsUrl = wsElem.GetString();
            if (string.IsNullOrWhiteSpace(wsUrl) ||
                (!wsUrl.StartsWith("ws://", StringComparison.OrdinalIgnoreCase) &&
                 !wsUrl.StartsWith("wss://", StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }

            // 排除纯 Node.js inspector。
            if (doc.RootElement.TryGetProperty("Browser", out var browserElem) &&
                browserElem.ValueKind == JsonValueKind.String)
            {
                var browser = browserElem.GetString() ?? string.Empty;
                if (browser.StartsWith("node.js", StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    private static int? TryReadPortFromFile(string portFilePath)
    {
        try
        {
            using var stream = new FileStream(portFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            var firstLine = reader.ReadLine();
            if (int.TryParse(firstLine?.Trim(), out var port) && port > 0 && port <= 65535)
            {
                return port;
            }
        }
        catch
        {
            // 文件读取异常视为无效。
        }

        return null;
    }

    private static string? TryGetProcessImagePathById(int pid)
    {
        if (pid <= 0)
        {
            return null;
        }

        var handle = IntPtr.Zero;
        try
        {
            handle = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (handle != IntPtr.Zero)
            {
                var buffer = new char[1024];
                var size = (uint)buffer.Length;
                if (QueryFullProcessImageNameW(handle, 0, buffer, ref size) && size > 0)
                {
                    return new string(buffer, 0, (int)size);
                }
            }
        }
        catch
        {
            // 忽略，返回 null。
        }
        finally
        {
            if (handle != IntPtr.Zero)
            {
                CloseHandle(handle);
            }
        }

        return null;
    }

    private static string? TryGetProcessImagePath(Process process)
    {
        var path = TryGetProcessImagePathById(process.Id);
        if (!string.IsNullOrWhiteSpace(path))
        {
            return path;
        }

        try
        {
            return process.MainModule?.FileName;
        }
        catch
        {
            return null;
        }
    }

    private static string NormalizePathSafe(string path)
    {
        try
        {
            return Path.GetFullPath(path).TrimEnd('\\', '/');
        }
        catch
        {
            return path.Trim();
        }
    }

    /// <summary>
    /// 分类 Electron 进程角色用于端口探测排序与主进程识别：
    /// 0 = 主进程或 NetworkService（最可能承载 CDP 调试监听）；
    /// 1 = 其他 Chromium 子进程（renderer / gpu / utility）；
    /// 2 = Node Sidecar / ELECTRON_RUN_AS_NODE 脚本进程。
    /// </summary>
    private static int ClassifyElectronProcessRole(string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            return 1;
        }

        if (commandLine.Contains("--utility-sub-type=network.mojom.NetworkService", StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        if (commandLine.Contains("--type=", StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }

        // Sidecar / ELECTRON_RUN_AS_NODE 进程通常包含 --import= 或直接传入 .js/.cjs/.mjs 脚本。
        if (commandLine.Contains("--import=", StringComparison.OrdinalIgnoreCase))
        {
            return 2;
        }

        var tokens = SplitCommandLine(commandLine);
        for (var i = 1; i < tokens.Count; i++)
        {
            var t = tokens[i];
            if (!t.StartsWith("-", StringComparison.Ordinal) &&
                (t.EndsWith(".js", StringComparison.OrdinalIgnoreCase) ||
                 t.EndsWith(".cjs", StringComparison.OrdinalIgnoreCase) ||
                 t.EndsWith(".mjs", StringComparison.OrdinalIgnoreCase)))
            {
                return 2;
            }
        }

        return 0;
    }

    private static List<TcpListenerEntry> GetAllLoopbackTcpListeners()
    {
        var results = new List<TcpListenerEntry>();
        CollectTcpListeners(AF_INET, isIPv6: false, results);
        CollectTcpListeners(AF_INET6, isIPv6: true, results);
        return results;
    }

    private static void CollectTcpListeners(int addressFamily, bool isIPv6, List<TcpListenerEntry> output)
    {
        var bufferSize = 0;
        var ret = GetExtendedTcpTable(
            IntPtr.Zero,
            ref bufferSize,
            bOrder: false,
            addressFamily,
            TCP_TABLE_OWNER_PID_LISTENER,
            0);

        if (ret != ERROR_INSUFFICIENT_BUFFER && ret != ERROR_SUCCESS)
        {
            return;
        }

        if (bufferSize <= 0)
        {
            return;
        }

        for (var attempt = 0; attempt < 3; attempt++)
        {
            var allocSize = bufferSize + 1024;
            var buffer = Marshal.AllocHGlobal(allocSize);
            try
            {
                var callSize = allocSize;
                ret = GetExtendedTcpTable(
                    buffer,
                    ref callSize,
                    bOrder: false,
                    addressFamily,
                    TCP_TABLE_OWNER_PID_LISTENER,
                    0);

                if (ret == ERROR_INSUFFICIENT_BUFFER)
                {
                    bufferSize = callSize;
                    continue;
                }

                if (ret != ERROR_SUCCESS)
                {
                    return;
                }

                if (callSize < 4)
                {
                    return;
                }

                var count = Marshal.ReadInt32(buffer, 0);
                if (count <= 0)
                {
                    return;
                }

                if (!isIPv6)
                {
                    // MIB_TCPROW_OWNER_PID: 24 字节
                    const int rowSize = 24;
                    for (var i = 0; i < count; i++)
                    {
                        var offset = 4 + i * rowSize;
                        if (offset + rowSize > callSize) break;

                        var localAddr = (uint)Marshal.ReadInt32(buffer, offset + 4);
                        var rawPort = (uint)Marshal.ReadInt32(buffer, offset + 8);
                        var pid = Marshal.ReadInt32(buffer, offset + 20);

                        // 仅关注 127.x.x.x 回环地址或 0.0.0.0 通配地址。
                        if ((localAddr & 0xFF) != 127 && localAddr != 0)
                        {
                            continue;
                        }

                        var port = (int)(((rawPort & 0xFF) << 8) | ((rawPort >> 8) & 0xFF));
                        if (port > 0 && port <= 65535 && pid > 0)
                        {
                            output.Add(new TcpListenerEntry(port, pid, IsIPv6: false));
                        }
                    }
                }
                else
                {
                    // MIB_TCP6ROW_OWNER_PID: 56 字节
                    // +0..15 ucLocalAddr[16], +16 dwLocalScopeId, +20 dwLocalPort,
                    // +24..39 ucRemoteAddr[16], +40 dwRemoteScopeId, +44 dwRemotePort,
                    // +48 dwState, +52 dwOwningPid
                    const int rowSize = 56;
                    var addrBytes = new byte[16];
                    for (var i = 0; i < count; i++)
                    {
                        var offset = 4 + i * rowSize;
                        if (offset + rowSize > callSize) break;

                        Marshal.Copy(IntPtr.Add(buffer, offset), addrBytes, 0, 16);
                        if (!IsIPv6LoopbackOrAny(addrBytes))
                        {
                            continue;
                        }

                        var rawPort = (uint)Marshal.ReadInt32(buffer, offset + 20);
                        var pid = Marshal.ReadInt32(buffer, offset + 52);

                        var port = (int)(((rawPort & 0xFF) << 8) | ((rawPort >> 8) & 0xFF));
                        if (port > 0 && port <= 65535 && pid > 0)
                        {
                            output.Add(new TcpListenerEntry(port, pid, IsIPv6: true));
                        }
                    }
                }

                return;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
    }

    private static bool IsIPv6LoopbackOrAny(byte[] addrBytes)
    {
        for (var i = 0; i < 15; i++)
        {
            if (addrBytes[i] != 0)
            {
                return false;
            }
        }

        // :: (全 0) 或 ::1 (末字节为 1)
        return addrBytes[15] == 0 || addrBytes[15] == 1;
    }

    private static List<string> SplitCommandLine(string commandLine)
    {
        var tokens = new List<string>();
        if (string.IsNullOrWhiteSpace(commandLine))
        {
            return tokens;
        }

        var current = new StringBuilder();
        var inQuotes = false;

        for (var i = 0; i < commandLine.Length; i++)
        {
            var ch = commandLine[i];
            if (ch == '"')
            {
                inQuotes = !inQuotes;
            }
            else if (char.IsWhiteSpace(ch) && !inQuotes)
            {
                if (current.Length > 0)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                }
            }
            else
            {
                current.Append(ch);
            }
        }

        if (current.Length > 0)
        {
            tokens.Add(current.ToString());
        }

        return tokens;
    }

    /// <summary>
    /// 扫描当前用户桌面、开始菜单程序目录与任务栏固定目录中指向目标可执行文件的 .lnk 快捷方式，
    /// 若缺失 --remote-debugging-port 参数，则原样保留原有参数（如 --disable-quic）并追加
    /// --remote-debugging-port=&lt;debugPort&gt;，使后续直接双击快捷方式启动也能自动开启调试端口。
    /// 返回本次实际更新的快捷方式路径列表。
    /// </summary>
    public static IReadOnlyList<string> EnsureShortcutsHaveDebugPort(AppTargetProfile profile, int debugPort)
    {
        var updated = new List<string>();
        if (profile is null || string.IsNullOrWhiteSpace(profile.ExePath) || debugPort is <= 0 or > 65535)
        {
            return updated;
        }

        var normalizedTarget = NormalizePathSafe(profile.ExePath);
        var searchDirs = new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Environment.GetFolderPath(Environment.SpecialFolder.Programs),
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                "Microsoft", "Internet Explorer", "Quick Launch", "User Pinned", "TaskBar")
        };

        var shellType = Type.GetTypeFromProgID("WScript.Shell");
        if (shellType is null)
        {
            return updated;
        }

        object? shellObj = null;
        try
        {
            shellObj = Activator.CreateInstance(shellType);
            if (shellObj is null)
            {
                return updated;
            }

            dynamic shell = shellObj;
            foreach (var dir in searchDirs)
            {
                if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
                {
                    continue;
                }

                IEnumerable<string> links;
                try
                {
                    links = Directory.EnumerateFiles(dir, "*.lnk", SearchOption.AllDirectories);
                }
                catch
                {
                    continue;
                }

                foreach (var linkPath in links)
                {
                    object? shortcutObj = null;
                    try
                    {
                        shortcutObj = shell.CreateShortcut(linkPath);
                        if (shortcutObj is null) continue;
                        dynamic shortcut = shortcutObj;

                        string targetPath = shortcut.TargetPath ?? string.Empty;
                        if (string.IsNullOrWhiteSpace(targetPath) ||
                            !string.Equals(NormalizePathSafe(targetPath), normalizedTarget, StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        string existingArgs = (shortcut.Arguments ?? string.Empty).Trim();
                        if (existingArgs.Contains("--remote-debugging-port", StringComparison.OrdinalIgnoreCase))
                        {
                            continue;
                        }

                        shortcut.Arguments = string.IsNullOrWhiteSpace(existingArgs)
                            ? $"--remote-debugging-port={debugPort}"
                            : $"{existingArgs} --remote-debugging-port={debugPort}";
                        shortcut.Save();
                        updated.Add(linkPath);
                    }
                    catch
                    {
                        // 单个快捷方式受权或损坏时跳过，继续其余快捷方式。
                    }
                    finally
                    {
                        if (shortcutObj is not null && Marshal.IsComObject(shortcutObj))
                        {
                            try { Marshal.ReleaseComObject(shortcutObj); } catch { }
                        }
                    }
                }
            }
        }
        catch
        {
            // COM 初始化失败时静默忽略，不影响主流程。
        }
        finally
        {
            if (shellObj is not null && Marshal.IsComObject(shellObj))
            {
                try { Marshal.ReleaseComObject(shellObj); } catch { }
            }
        }

        return updated;
    }

    private static string QuoteIfNeeded(string token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return "\"\"";
        }

        return token.IndexOfAny([' ', '\t']) >= 0 ? $"\"{token}\"" : token;
    }
}
