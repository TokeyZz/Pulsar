using System;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Pulsar.Common.Api;

namespace Pulsar.Broadcast.LiveCapture;

public sealed record RelayQuotaMetric(double Used, double Limit)
{
    public double Ratio => Limit > 0 ? Math.Clamp(Used / Limit, 0d, 1d) : 0d;
    public double Percent => Limit > 0 ? Math.Min(999.9d, (Used / Limit) * 100d) : 0d;
}

public sealed record RelayQuotaSnapshot(
    bool Configured,
    bool Ok,
    DateTimeOffset? PeriodStartUtc,
    DateTimeOffset? ResetsAtUtc,
    DateTimeOffset? FetchedAtUtc,
    RelayQuotaMetric? WorkersRequests,
    RelayQuotaMetric? DoRequests,
    RelayQuotaMetric? DoDurationGbSeconds,
    string? Error,
    bool IsLegacyRelay = false);

/// <summary>
/// Queries the official Cloudflare Free-plan daily quota endpoint (GET /quota) on the user's
/// Pulsar.Relay.CfWorker relay using the configured smart proxy (with automatic System -> Direct fallback).
/// </summary>
internal sealed class RelayQuotaClient : IDisposable
{
    private static readonly TimeSpan AutoRefreshInterval = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(8);

    private readonly object syncLock = new();
    private CancellationTokenSource? inflightCts;
    private string? lastQueryKey;
    private DateTimeOffset lastAttemptUtc = DateTimeOffset.MinValue;
    private bool disposed;

    private volatile RelayQuotaSnapshot? current;
    private volatile bool isLoading;

    public RelayQuotaSnapshot? Current => current;
    public bool IsLoading => isLoading;

    public void MaybeAutoRefresh(string? relayBaseUrl, string? relayToken, LiveProxyConfig? proxy)
    {
        if (disposed) return;

        var normalized = LiveStreamProtocol.NormalizeBaseUrl(relayBaseUrl ?? "");
        if (string.IsNullOrWhiteSpace(normalized))
        {
            Clear();
            return;
        }

        var key = $"{normalized}|{relayToken ?? ""}";
        var now = DateTimeOffset.UtcNow;

        lock (syncLock)
        {
            if (isLoading && string.Equals(lastQueryKey, key, StringComparison.Ordinal))
                return;

            if (string.Equals(lastQueryKey, key, StringComparison.Ordinal) &&
                now - lastAttemptUtc < AutoRefreshInterval)
                return;

            StartFetchLocked(normalized, relayToken, proxy, key, forceRefresh: false);
        }
    }

    public void RefreshNow(string? relayBaseUrl, string? relayToken, LiveProxyConfig? proxy)
    {
        if (disposed) return;

        var normalized = LiveStreamProtocol.NormalizeBaseUrl(relayBaseUrl ?? "");
        if (string.IsNullOrWhiteSpace(normalized))
        {
            Clear();
            return;
        }

        var key = $"{normalized}|{relayToken ?? ""}";
        lock (syncLock)
        {
            StartFetchLocked(normalized, relayToken, proxy, key, forceRefresh: true);
        }
    }

    public void Clear()
    {
        lock (syncLock)
        {
            inflightCts?.Cancel();
            inflightCts?.Dispose();
            inflightCts = null;
            lastQueryKey = null;
            lastAttemptUtc = DateTimeOffset.MinValue;
            current = null;
            isLoading = false;
        }
    }

    private void StartFetchLocked(
        string normalizedWsBaseUrl,
        string? relayToken,
        LiveProxyConfig? proxy,
        string key,
        bool forceRefresh)
    {
        inflightCts?.Cancel();
        inflightCts?.Dispose();
        inflightCts = new CancellationTokenSource();
        var ct = inflightCts.Token;

        lastQueryKey = key;
        lastAttemptUtc = DateTimeOffset.UtcNow;
        isLoading = true;

        _ = Task.Run(async () =>
        {
            try
            {
                var snap = await FetchQuotaAsync(normalizedWsBaseUrl, relayToken, proxy, forceRefresh, ct);
                if (!ct.IsCancellationRequested)
                    current = snap;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // superseded or disposed
            }
            catch (Exception ex)
            {
                if (!ct.IsCancellationRequested)
                {
                    current = new RelayQuotaSnapshot(
                        Configured: false,
                        Ok: false,
                        PeriodStartUtc: null,
                        ResetsAtUtc: null,
                        FetchedAtUtc: DateTimeOffset.UtcNow,
                        WorkersRequests: null,
                        DoRequests: null,
                        DoDurationGbSeconds: null,
                        Error: ex.Message);
                }
            }
            finally
            {
                if (!ct.IsCancellationRequested)
                    isLoading = false;
            }
        }, ct);
    }

    private static Uri BuildQuotaUri(string normalizedWsBaseUrl, bool forceRefresh)
    {
        string httpBase;
        if (normalizedWsBaseUrl.StartsWith("wss://", StringComparison.OrdinalIgnoreCase))
            httpBase = "https://" + normalizedWsBaseUrl["wss://".Length..];
        else if (normalizedWsBaseUrl.StartsWith("ws://", StringComparison.OrdinalIgnoreCase))
            httpBase = "http://" + normalizedWsBaseUrl["ws://".Length..];
        else
            httpBase = "https://" + normalizedWsBaseUrl;

        var url = $"{httpBase.TrimEnd('/')}/quota{(forceRefresh ? "?refresh=1" : "")}";
        return new Uri(url, UriKind.Absolute);
    }

    private static async Task<RelayQuotaSnapshot> FetchQuotaAsync(
        string normalizedWsBaseUrl,
        string? relayToken,
        LiveProxyConfig? proxy,
        bool forceRefresh,
        CancellationToken ct)
    {
        var uri = BuildQuotaUri(normalizedWsBaseUrl, forceRefresh);

        HttpResponseMessage response;
        try
        {
            response = await SendGetAsync(uri, relayToken, proxy, useDirectFallback: false, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            var isSystemMode = proxy is null || proxy.Mode == LiveProxyMode.System;
            if (!isSystemMode || !LiveProxyHelper.HasNonDirectSystemProxy(uri))
                throw;

            response = await SendGetAsync(uri, relayToken, proxy, useDirectFallback: true, ct);
        }

        using (response)
        {
            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                return new RelayQuotaSnapshot(
                    Configured: false,
                    Ok: true,
                    PeriodStartUtc: null,
                    ResetsAtUtc: null,
                    FetchedAtUtc: DateTimeOffset.UtcNow,
                    WorkersRequests: null,
                    DoRequests: null,
                    DoDurationGbSeconds: null,
                    Error: null,
                    IsLegacyRelay: true);
            }

            if (response.StatusCode == HttpStatusCode.Forbidden)
            {
                return new RelayQuotaSnapshot(
                    Configured: false,
                    Ok: false,
                    PeriodStartUtc: null,
                    ResetsAtUtc: null,
                    FetchedAtUtc: DateTimeOffset.UtcNow,
                    WorkersRequests: null,
                    DoRequests: null,
                    DoDurationGbSeconds: null,
                    Error: L.T("Forbidden (403): check your Relay Token.", "认证失败 (403)：请检查推流密码（RELAY_TOKEN）。"));
            }

            var body = await response.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            var root = doc.RootElement;

            var ok = root.TryGetProperty("ok", out var okEl) && okEl.ValueKind == JsonValueKind.True;
            var configured = root.TryGetProperty("configured", out var cfgEl) && cfgEl.ValueKind == JsonValueKind.True;
            var err = root.TryGetProperty("error", out var errEl) && errEl.ValueKind == JsonValueKind.String
                          ? errEl.GetString()
                          : null;

            return new RelayQuotaSnapshot(
                Configured: configured,
                Ok: ok,
                PeriodStartUtc: TryReadDate(root, "periodStartUtc"),
                ResetsAtUtc: TryReadDate(root, "resetsAtUtc"),
                FetchedAtUtc: TryReadDate(root, "fetchedAtUtc") ?? DateTimeOffset.UtcNow,
                WorkersRequests: TryReadMetric(root, "workersRequests"),
                DoRequests: TryReadMetric(root, "doRequests"),
                DoDurationGbSeconds: TryReadMetric(root, "doDurationGbSeconds"),
                Error: err);
        }
    }

    private static async Task<HttpResponseMessage> SendGetAsync(
        Uri uri,
        string? relayToken,
        LiveProxyConfig? proxy,
        bool useDirectFallback,
        CancellationToken ct)
    {
        using var handler = new SocketsHttpHandler
        {
            ConnectTimeout = RequestTimeout,
            UseProxy = !useDirectFallback && (proxy is null || proxy.Mode != LiveProxyMode.Direct),
            Proxy = useDirectFallback ? null : LiveProxyHelper.CreateWebProxy(proxy),
        };
        using var client = new HttpClient(handler) { Timeout = RequestTimeout };
        using var req = new HttpRequestMessage(HttpMethod.Get, uri);
        if (!string.IsNullOrWhiteSpace(relayToken))
            req.Headers.TryAddWithoutValidation("X-Relay-Token", relayToken.Trim());

        return await client.SendAsync(req, HttpCompletionOption.ResponseContentRead, ct);
    }

    private static DateTimeOffset? TryReadDate(JsonElement root, string name)
    {
        if (root.TryGetProperty(name, out var el) &&
            el.ValueKind == JsonValueKind.String &&
            DateTimeOffset.TryParse(el.GetString(), out var dt))
            return dt;
        return null;
    }

    private static RelayQuotaMetric? TryReadMetric(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var el) || el.ValueKind != JsonValueKind.Object)
            return null;
        var used = el.TryGetProperty("used", out var u) && u.TryGetDouble(out var uv) ? uv : 0d;
        var limit = el.TryGetProperty("limit", out var l) && l.TryGetDouble(out var lv) ? lv : 0d;
        return new RelayQuotaMetric(used, limit);
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        Clear();
    }
}
