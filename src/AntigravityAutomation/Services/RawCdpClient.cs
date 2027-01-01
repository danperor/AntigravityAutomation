// 文件用途：轻量级原生 CDP WebSocket 客户端 RawCdpClient。
// 职责：
//   1. 直连 Chromium/Electron 暴露的 CDP WebSocket 端点（目标级 /devtools/page/<id>
//      或浏览器级 /devtools/browser/<id>），用于接入 Playwright context.Pages 无法覆盖的
//      跨源 OOPIF（iframe / webview）目标，以及监听浏览器级 Target 生命周期事件。
//   2. 强制禁用系统代理（ClientWebSocket.Options.Proxy = null），防止本机 Clash/V2Ray 等
//      系统代理拦截 127.0.0.1 / [::1] 回环 WebSocket 握手。
//   3. 支持多路复用并发 CDP RPC 调用（如长挂起的 Runtime.evaluate(awaitPromise: true) 与
//      并行取消脚本同时在飞），并通过后台接收循环派发命令响应与 CDP 事件通知。
//   4. 断线/销毁时幂等清理全部未决调用并触发 Closed 事件，不泄漏连接与任务异常。

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AntigravityAutomation.Services;

/// <summary>
/// 原生 CDP 通道已关闭异常（对应目标 iframe/webview 销毁或 WebSocket 断开）。
/// </summary>
internal sealed class CdpTargetClosedException : Exception
{
    public CdpTargetClosedException(string message)
        : base(message)
    {
    }

    public CdpTargetClosedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// 原生 CDP 命令执行返回协议级 error 响应时抛出的异常。
/// </summary>
internal sealed class CdpCommandException : Exception
{
    public int ErrorCode { get; }

    public CdpCommandException(int errorCode, string message)
        : base(message)
    {
        ErrorCode = errorCode;
    }
}

/// <summary>
/// 轻量级原生 Chrome DevTools Protocol (CDP) WebSocket 客户端。
/// </summary>
internal sealed class RawCdpClient : IAsyncDisposable
{
    private readonly ClientWebSocket _ws;
    private readonly SemaphoreSlim _sendLock = new(1, 1);
    private readonly ConcurrentDictionary<int, TaskCompletionSource<JsonElement?>> _pending = new();
    private readonly CancellationTokenSource _receiveCts = new();
    private readonly Task _receiveTask;

    private int _nextId;
    private int _closedFlag;
    private int _disposedFlag;

    private RawCdpClient(ClientWebSocket ws)
    {
        _ws = ws;
        _receiveTask = Task.Run(ReceiveLoopAsync);
    }

    /// <summary>
    /// 指示底层 WebSocket 会话是否已关闭。
    /// </summary>
    public bool IsClosed => Volatile.Read(ref _closedFlag) != 0 || _ws.State != WebSocketState.Open;

    /// <summary>
    /// 收到 CDP 事件通知时触发（参数为 method 名称与克隆后的 params JSON 对象）。
    /// </summary>
    public event Action<string, JsonElement?>? EventReceived;

    /// <summary>
    /// 底层连接断开或被关闭时触发（最多触发一次）。
    /// </summary>
    public event Action? Closed;

    /// <summary>
    /// 建立到指定 CDP WebSocket URL 的直连会话（禁用系统代理）。
    /// </summary>
    public static async Task<RawCdpClient> ConnectAsync(
        string webSocketUrl,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(webSocketUrl))
        {
            throw new ArgumentException("CDP WebSocket URL 不能为空", nameof(webSocketUrl));
        }

        var ws = new ClientWebSocket();
        // 关键：禁用系统代理，避免 Clash/V2Ray 拦截本机回环调试端口。
        ws.Options.Proxy = null;
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);

        using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        connectCts.CancelAfter(timeout);

        try
        {
            await ws.ConnectAsync(new Uri(webSocketUrl), connectCts.Token).ConfigureAwait(false);
            return new RawCdpClient(ws);
        }
        catch
        {
            try { ws.Dispose(); } catch { }
            throw;
        }
    }

    /// <summary>
    /// 发送一条 CDP 命令并异步等待匹配的 JSON 响应（返回响应中的 result 字段克隆）。
    /// </summary>
    public async Task<JsonElement?> SendAsync(
        string method,
        IReadOnlyDictionary<string, object>? parameters = null,
        CancellationToken cancellationToken = default)
    {
        if (IsClosed)
        {
            throw new CdpTargetClosedException($"CDP 会话已关闭，无法执行 {method}");
        }

        var id = Interlocked.Increment(ref _nextId);
        var tcs = new TaskCompletionSource<JsonElement?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;

        if (IsClosed)
        {
            _pending.TryRemove(id, out _);
            throw new CdpTargetClosedException($"CDP 会话已关闭，无法执行 {method}");
        }

        CancellationTokenRegistration cancelReg = default;
        if (cancellationToken.CanBeCanceled)
        {
            cancelReg = cancellationToken.Register(() =>
            {
                if (_pending.TryRemove(id, out var removed))
                {
                    removed.TrySetCanceled(cancellationToken);
                }
            });
        }

        try
        {
            byte[] payloadBytes;
            using (var ms = new MemoryStream(256))
            {
                using (var writer = new Utf8JsonWriter(ms))
                {
                    writer.WriteStartObject();
                    writer.WriteNumber("id", id);
                    writer.WriteString("method", method);
                    if (parameters is not null && parameters.Count > 0)
                    {
                        writer.WritePropertyName("params");
                        JsonSerializer.Serialize(writer, parameters);
                    }
                    writer.WriteEndObject();
                }
                payloadBytes = ms.ToArray();
            }

            try
            {
                await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (ObjectDisposedException ex)
            {
                throw new CdpTargetClosedException($"CDP 会话已释放，无法发送 {method}", ex);
            }
            try
            {
                if (IsClosed)
                {
                    throw new CdpTargetClosedException($"CDP 会话已关闭，无法发送 {method}");
                }

                await _ws.SendAsync(
                    new ArraySegment<byte>(payloadBytes),
                    WebSocketMessageType.Text,
                    endOfMessage: true,
                    cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or InvalidOperationException)
            {
                MarkClosed($"发送 CDP 命令 {method} 失败：{ex.Message}", ex);
                throw new CdpTargetClosedException($"发送 CDP 命令 {method} 失败：{ex.Message}", ex);
            }
            finally
            {
                try { _sendLock.Release(); } catch (ObjectDisposedException) { }
            }

            return await tcs.Task.ConfigureAwait(false);
        }
        catch
        {
            _pending.TryRemove(id, out _);
            throw;
        }
        finally
        {
            cancelReg.Dispose();
        }
    }

    private async Task ReceiveLoopAsync()
    {
        var buffer = new byte[16 * 1024];
        using var messageStream = new MemoryStream(16 * 1024);

        try
        {
            while (!_receiveCts.IsCancellationRequested && _ws.State == WebSocketState.Open)
            {
                messageStream.SetLength(0);
                WebSocketReceiveResult result;
                do
                {
                    result = await _ws.ReceiveAsync(
                        new ArraySegment<byte>(buffer),
                        _receiveCts.Token).ConfigureAwait(false);

                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        MarkClosed("CDP WebSocket 收到远端关闭帧");
                        return;
                    }

                    if (result.Count > 0)
                    {
                        messageStream.Write(buffer, 0, result.Count);
                    }
                }
                while (!result.EndOfMessage);

                if (result.MessageType != WebSocketMessageType.Text || messageStream.Length == 0)
                {
                    continue;
                }

                ProcessIncomingMessage(messageStream.GetBuffer(), (int)messageStream.Length);
            }

            MarkClosed("CDP WebSocket 接收循环正常结束");
        }
        catch (OperationCanceledException)
        {
            MarkClosed("CDP WebSocket 已取消关闭");
        }
        catch (Exception ex)
        {
            MarkClosed($"CDP WebSocket 连接异常断开：{ex.Message}", ex);
        }
    }

    private void ProcessIncomingMessage(byte[] buffer, int length)
    {
        try
        {
            using var doc = JsonDocument.Parse(new ReadOnlyMemory<byte>(buffer, 0, length));
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return;
            }

            // 命令响应消息（携带整数 id）
            if (root.TryGetProperty("id", out var idElem) && idElem.TryGetInt32(out var id))
            {
                if (!_pending.TryRemove(id, out var tcs))
                {
                    return;
                }

                if (root.TryGetProperty("error", out var errorElem) && errorElem.ValueKind == JsonValueKind.Object)
                {
                    var code = errorElem.TryGetProperty("code", out var cElem) && cElem.TryGetInt32(out var c)
                        ? c
                        : -1;
                    var msg = errorElem.TryGetProperty("message", out var mElem) && mElem.ValueKind == JsonValueKind.String
                        ? mElem.GetString() ?? "CDP error"
                        : errorElem.GetRawText();

                    if (IsClosedErrorMessage(msg))
                    {
                        tcs.TrySetException(new CdpTargetClosedException(msg));
                    }
                    else
                    {
                        tcs.TrySetException(new CdpCommandException(code, msg));
                    }
                    return;
                }

                if (root.TryGetProperty("result", out var resultElem))
                {
                    tcs.TrySetResult(resultElem.Clone());
                }
                else
                {
                    tcs.TrySetResult(null);
                }
                return;
            }

            // 事件推送消息（携带 method）
            if (root.TryGetProperty("method", out var methodElem) && methodElem.ValueKind == JsonValueKind.String)
            {
                var method = methodElem.GetString();
                if (string.IsNullOrEmpty(method))
                {
                    return;
                }

                JsonElement? eventParams = null;
                if (root.TryGetProperty("params", out var paramsElem))
                {
                    eventParams = paramsElem.Clone();
                }

                try
                {
                    EventReceived?.Invoke(method, eventParams);
                }
                catch
                {
                    // 订阅方回调异常不影响接收循环。
                }
            }
        }
        catch
        {
            // 单条畸形消息忽略，避免中断接收循环。
        }
    }

    private static bool IsClosedErrorMessage(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return false;
        }

        return message.Contains("Target closed", StringComparison.OrdinalIgnoreCase)
            || message.Contains("Session closed", StringComparison.OrdinalIgnoreCase)
            || message.Contains("No target with given id", StringComparison.OrdinalIgnoreCase)
            || message.Contains("Inspected target crashed", StringComparison.OrdinalIgnoreCase)
            || message.Contains("Target crashed", StringComparison.OrdinalIgnoreCase);
    }

    private void MarkClosed(string reason, Exception? inner = null)
    {
        var firstClose = Interlocked.Exchange(ref _closedFlag, 1) == 0;

        foreach (var kvp in _pending)
        {
            if (_pending.TryRemove(kvp.Key, out var tcs))
            {
                var ex = inner is not null
                    ? new CdpTargetClosedException(reason, inner)
                    : new CdpTargetClosedException(reason);
                tcs.TrySetException(ex);
            }
        }

        if (firstClose)
        {
            try
            {
                Closed?.Invoke();
            }
            catch
            {
                // 忽略回调异常。
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposedFlag, 1) != 0)
        {
            return;
        }

        MarkClosed("CDP 客户端已主动释放");

        try
        {
            _receiveCts.Cancel();
        }
        catch
        {
        }

        if (_ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
        {
            try
            {
                using var closeCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
                await _ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "dispose", closeCts.Token)
                    .ConfigureAwait(false);
            }
            catch
            {
                // best-effort
            }
        }

        try
        {
            await Task.WhenAny(_receiveTask, Task.Delay(TimeSpan.FromMilliseconds(500))).ConfigureAwait(false);
        }
        catch
        {
        }

        try { _ws.Dispose(); } catch { }
        try { _receiveCts.Dispose(); } catch { }
        try { _sendLock.Dispose(); } catch { }
    }
}
