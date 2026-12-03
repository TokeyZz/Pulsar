using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using Serilog;

namespace Pulsar.AudioHost.Capture;

/// <summary>
/// Embedded lightweight WebSocket fan-out server for zero-VPS DirectHost mode
/// (e.g., over IPv6, LAN, Tailscale/EasyTier, or cloudflared Quick Tunnel).
/// Serves the exact same `/sub/{roomId}` route as Pulsar.Relay.CfWorker.
/// </summary>
internal sealed class DirectRelayServer : IAsyncDisposable
{
    private readonly HttpListener listener;
    private readonly string expectedPath;
    private readonly ConcurrentDictionary<Guid, WebSocket> subscribers = new();
    private readonly CancellationTokenSource cts = new();
    private volatile byte[]? lastMetadataPacket;
    private Task? acceptLoop;

    public int SubscriberCount => subscribers.Count;

    public DirectRelayServer(int port, string roomId)
    {
        expectedPath = $"/sub/{roomId}";
        listener = StartListenerWithFallback(port, expectedPath);
        acceptLoop = Task.Run(() => AcceptLoopAsync(cts.Token));
    }

    private static HttpListener StartListenerWithFallback(int port, string expectedPath)
    {
        // Note: on Windows, a failed HttpListener.Start() automatically disposes the HttpListener instance,
        // so each fallback attempt must use a brand-new HttpListener.
        string[][] candidates =
        [
            [$"http://+:{port}/"],
            [$"http://127.0.0.1:{port}/", $"http://localhost:{port}/"],
            [$"http://127.0.0.1:{port}/"],
        ];

        Exception? lastError = null;
        for (var i = 0; i < candidates.Length; i++)
        {
            var prefixes = candidates[i];
            var candidate = new HttpListener();
            try
            {
                foreach (var p in prefixes) candidate.Prefixes.Add(p);
                candidate.Start();
                Log.Information("DirectRelayServer listening on {prefixes} (path={path})",
                                string.Join(", ", prefixes), expectedPath);
                return candidate;
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
            {
                lastError = ex;
                try { candidate.Close(); } catch { /* ignore */ }
                Log.Warning(ex, "DirectRelayServer bind failed for {prefixes}; trying fallback ({attempt}/{total})",
                            string.Join(", ", prefixes), i + 1, candidates.Length);
            }
        }

        throw new InvalidOperationException(
            $"Failed to bind DirectHost listener on port {port}: {lastError?.Message}", lastError);
    }

    public async Task BroadcastAsync(byte[] payload, CancellationToken ct)
    {
        if (payload.Length > 0 && payload[0] == Common.Api.LiveStreamProtocol.PacketTypeMetadata)
            lastMetadataPacket = payload;

        if (subscribers.IsEmpty) return;

        var segment = new ArraySegment<byte>(payload);
        foreach (var (id, ws) in subscribers)
        {
            if (ws.State != WebSocketState.Open)
            {
                RemoveSubscriber(id);
                continue;
            }

            try
            {
                await ws.SendAsync(segment, WebSocketMessageType.Binary, true, ct);
            }
            catch
            {
                RemoveSubscriber(id);
            }
        }
    }

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await listener.GetContextAsync().WaitAsync(ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (HttpListenerException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }

            _ = HandleRequestAsync(ctx, ct);
        }
    }

    private async Task HandleRequestAsync(HttpListenerContext ctx, CancellationToken ct)
    {
        var path = ctx.Request.Url?.AbsolutePath ?? "/";
        if (!ctx.Request.IsWebSocketRequest)
        {
            var body = Encoding.UTF8.GetBytes("{\"ok\":true,\"service\":\"pulsar-direct-relay\"}\n");
            ctx.Response.ContentType = "application/json";
            ctx.Response.StatusCode = 200;
            await ctx.Response.OutputStream.WriteAsync(body, ct);
            ctx.Response.Close();
            return;
        }

        if (!string.Equals(path, expectedPath, StringComparison.Ordinal))
        {
            ctx.Response.StatusCode = 404;
            ctx.Response.Close();
            return;
        }

        WebSocketContext wsCtx;
        try
        {
            wsCtx = await ctx.AcceptWebSocketAsync(null);
        }
        catch (Exception ex)
        {
            Log.Debug(ex, "Failed to accept DirectRelay WebSocket");
            ctx.Response.StatusCode = 500;
            ctx.Response.Close();
            return;
        }

        var id = Guid.NewGuid();
        var ws = wsCtx.WebSocket;
        if (lastMetadataPacket is { } meta && ws.State == WebSocketState.Open)
        {
            try
            {
                await ws.SendAsync(new ArraySegment<byte>(meta), WebSocketMessageType.Binary, true, ct);
            }
            catch
            {
                // ignore initial metadata send error; receive loop will clean up if closed
            }
        }

        subscribers[id] = ws;
        Log.Debug("DirectRelay subscriber connected ({count} total)", subscribers.Count);

        var recvBuf = new byte[256];
        try
        {
            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                var res = await ws.ReceiveAsync(recvBuf, ct);
                if (res.MessageType == WebSocketMessageType.Close) break;
            }
        }
        catch
        {
            // disconnected
        }
        finally
        {
            RemoveSubscriber(id);
        }
    }

    private void RemoveSubscriber(Guid id)
    {
        if (!subscribers.TryRemove(id, out var ws)) return;
        try
        {
            if (ws.State is WebSocketState.Open or WebSocketState.CloseReceived)
                ws.Abort();
            ws.Dispose();
        }
        catch
        {
            // ignore
        }
    }

    public async ValueTask DisposeAsync()
    {
        lastMetadataPacket = null;
        cts.Cancel();
        try { listener.Stop(); } catch { /* ignore */ }
        try { listener.Close(); } catch { /* ignore */ }

        foreach (var id in subscribers.Keys.ToList())
            RemoveSubscriber(id);

        if (acceptLoop is not null)
        {
            try { await acceptLoop; } catch { /* ignore */ }
        }

        cts.Dispose();
    }
}
