using System.Net;
using System.Net.WebSockets;

namespace Pulsar.Common.Api;

/// <summary>
/// Builds and applies HTTP / SOCKS5 / System / Direct proxy settings for outbound live WebSocket connections
/// (both broadcaster publish and listener subscribe) and connectivity tests.
/// </summary>
public static class LiveProxyHelper
{
    public static bool TryNormalizeProxyUrl(string? raw, out Uri? uri, out string? error)
    {
        uri = null;
        error = null;

        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "Proxy address is empty.";
            return false;
        }

        var trimmed = raw.Trim();
        if (!trimmed.Contains("://", StringComparison.Ordinal))
            trimmed = "http://" + trimmed;

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed))
        {
            error = $"Invalid proxy URI: {raw}";
            return false;
        }

        var scheme = parsed.Scheme.ToLowerInvariant();
        if (scheme is not ("http" or "https" or "socks5" or "socks5h" or "socks4" or "socks4a"))
        {
            error = $"Unsupported proxy scheme '{parsed.Scheme}'. Use http:// or socks5://.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(parsed.Host) || parsed.Port <= 0)
        {
            error = $"Proxy URI must include host and port: {raw}";
            return false;
        }

        uri = parsed;
        return true;
    }

    public static IWebProxy? CreateWebProxy(LiveProxyConfig? config)
    {
        if (config is null || config.Mode == LiveProxyMode.System)
            return WebRequest.DefaultWebProxy;

        if (config.Mode == LiveProxyMode.Direct)
            return null;

        if (!TryNormalizeProxyUrl(config.ProxyUrl, out var proxyUri, out _) || proxyUri is null)
            return WebRequest.DefaultWebProxy;

        var webProxy = new WebProxy(proxyUri)
        {
            BypassProxyOnLocal = true,
        };

        if (!string.IsNullOrEmpty(config.Username))
        {
            webProxy.Credentials = new NetworkCredential(config.Username, config.Password ?? string.Empty);
        }
        else if (!string.IsNullOrEmpty(proxyUri.UserInfo))
        {
            var sep = proxyUri.UserInfo.IndexOf(':');
            var user = sep >= 0 ? Uri.UnescapeDataString(proxyUri.UserInfo[..sep]) : Uri.UnescapeDataString(proxyUri.UserInfo);
            var pass = sep >= 0 ? Uri.UnescapeDataString(proxyUri.UserInfo[(sep + 1)..]) : string.Empty;
            webProxy.Credentials = new NetworkCredential(user, pass);
        }

        return webProxy;
    }

    public static void ApplyToWebSocket(ClientWebSocketOptions options, LiveProxyConfig? config)
    {
        options.Proxy = CreateWebProxy(config);
    }

    public static bool HasNonDirectSystemProxy(Uri targetUri)
    {
        try
        {
            var sys = WebRequest.DefaultWebProxy;
            if (sys is null) return false;
            if (sys.IsBypassed(targetUri)) return false;
            var proxyUri = sys.GetProxy(targetUri);
            return proxyUri is not null && proxyUri != targetUri;
        }
        catch
        {
            return false;
        }
    }

    public static async Task<(ClientWebSocket Socket, bool UsedDirectFallback)> ConnectWebSocketAsync(
        Uri uri, LiveProxyConfig? config, TimeSpan connectTimeout, CancellationToken ct)
    {
        var primary = new ClientWebSocket();
        primary.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
        ApplyToWebSocket(primary.Options, config);

        try
        {
            using var connectCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectCts.CancelAfter(connectTimeout);
            await primary.ConnectAsync(uri, connectCts.Token);
            return (primary, false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            primary.Dispose();
            throw;
        }
        catch
        {
            primary.Dispose();

            // In System mode, if a system proxy was configured (e.g. stale Clash/v2rayN port)
            // and failed to connect, immediately fall back to direct connection.
            var isSystemMode = config is null || config.Mode == LiveProxyMode.System;
            if (!isSystemMode || !HasNonDirectSystemProxy(uri))
                throw;

            var direct = new ClientWebSocket();
            direct.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
            direct.Options.Proxy = null;
            try
            {
                using var fallbackCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                fallbackCts.CancelAfter(connectTimeout);
                await direct.ConnectAsync(uri, fallbackCts.Token);
                return (direct, true);
            }
            catch
            {
                direct.Dispose();
                throw;
            }
        }
    }

    public static string DescribeForLog(LiveProxyConfig? config)
    {
        if (config is null || config.Mode == LiveProxyMode.System)
            return "System";
        if (config.Mode == LiveProxyMode.Direct)
            return "Direct";
        if (TryNormalizeProxyUrl(config.ProxyUrl, out var uri, out _) && uri is not null)
            return $"Custom({uri.Scheme}://{uri.Host}:{uri.Port})";
        return "Custom(invalid->System)";
    }
}
