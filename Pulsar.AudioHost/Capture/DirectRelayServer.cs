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
    private readonly HttpListener listener = new();
    private readonly string expectedPath;
    private readonly ConcurrentDictionary<Guid, WebSocket> subscribers = new();
    private readonly CancellationTokenSource cts = new();
    private Task? acceptLoop;

    public int SubscriberCount => subscribers.Count;

    public DirectRelayServer(int port, string roomId)
    {
        expectedPath = $"/sub/{roomId}";
        // Bind localhost by default if wildcard bind fails (e.g. without URL ACL), trying wildcard first.
        try
        {
            listener.Prefixes.Add($"http://+:{port}/");
            listener.Start();
            Log.Information("DirectRelayServer listening on http://+:{port}{path}", port, expectedPath);
        }
        catch (HttpListenerException ex)
        {
            Log.Warning(ex, "Wildcard HttpListener bind failed on port {port}; falling back to localhost only (works with cloudflared/FRP)", port);
            listener.Prefixes.Clear();
            listener.Prefixes.Add($"http://localhost:{port}/");
            listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            listener.Start();
            Log.Information("DirectRelayServer listening on http://127.0.0.1:{port}{path}", port, expectedPath);
        }

        acceptLoop = Task.Run(() => AcceptLoopAsync(cts.Token));
    }

    public async Task BroadcastAsync(byte[] payload, CancellationToken ct)
    {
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
