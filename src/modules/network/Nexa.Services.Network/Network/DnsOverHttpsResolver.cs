using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

#if NEXA_NETWORK_SERVICE_OWNER
using Nexa.Services.Network;
namespace Nexa.Native.Network.Implementation;
#else
namespace Nexa.Services.Network;
#endif

/// <summary>Bounded HTTPS JSON DNS queries, with system bootstrap and system-DNS fallback.</summary>
/// <remarks>DoH is an enhancement, never a requirement: any DoH failure resolves through the system
/// resolver, a failing endpoint is skipped for a cool-down, and a host whose DoH answer could not be
/// connected keeps using system DNS for a while.</remarks>
internal sealed class DnsOverHttpsResolver : IDisposable
{
    private const int MaximumResponseBytes = 64 * 1024;
    internal static readonly TimeSpan EndpointCooldown = TimeSpan.FromMinutes(2);
    internal static readonly TimeSpan SystemPreference = TimeSpan.FromMinutes(10);
    private readonly HttpClient _client;
    private readonly string[] _endpoints;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _system;
    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<string, CacheEntry> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _endpointCooldowns = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _systemHosts = new(StringComparer.OrdinalIgnoreCase);

    internal DnsOverHttpsResolver(bool mainlandChina, int proxyMode)
        : this(new HttpClient(CreateBootstrapHandler(proxyMode))
        { Timeout = TimeSpan.FromSeconds(4) }, mainlandChina, Dns.GetHostAddressesAsync)
    { }

    internal static SocketsHttpHandler CreateBootstrapHandler(int proxyMode)
    {
        if (proxyMode is not (0 or 1)) throw new ArgumentOutOfRangeException(nameof(proxyMode));
        return new() { UseProxy = proxyMode == 1, AllowAutoRedirect = false, UseCookies = false };
    }

    internal DnsOverHttpsResolver(HttpClient client, bool mainlandChina,
        Func<string, CancellationToken, Task<IPAddress[]>> system, TimeProvider? clock = null)
    {
        _client = client; _system = system; _clock = clock ?? TimeProvider.System;
        _endpoints = mainlandChina ? ["https://cloudflare-dns.com/dns-query", "https://doh.pub/dns-query"]
            : ["https://cloudflare-dns.com/dns-query"];
    }

    internal Task<IPAddress[]> ResolveSystemAsync(string host, CancellationToken token) => _system(host, token);

    /// <summary>Records that <paramref name="host"/>'s DoH answer could not be connected, so it resolves
    /// through system DNS until <see cref="SystemPreference"/> passes.</summary>
    internal void PreferSystem(string host)
    {
        _cache.TryRemove(host, out _);
        if (_systemHosts.Count >= 1024) _systemHosts.Clear();
        _systemHosts[host] = _clock.GetUtcNow() + SystemPreference;
    }

    internal async Task<IPAddress[]> ResolveAsync(string host, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (IPAddress.TryParse(host, out IPAddress? literal)) return [literal];
        DateTimeOffset now = _clock.GetUtcNow();
        if (_systemHosts.TryGetValue(host, out DateTimeOffset preferSystemUntil))
        {
            if (preferSystemUntil > now) return await _system(host, token).ConfigureAwait(false);
            _systemHosts.TryRemove(host, out _);
        }
        if (_cache.TryGetValue(host, out CacheEntry? entry) && entry.Expires > now) return entry.Addresses.ToArray();
        foreach (string endpoint in _endpoints)
        {
            if (_endpointCooldowns.TryGetValue(endpoint, out DateTimeOffset until) && until > _clock.GetUtcNow()) continue;
            var results = await Task.WhenAll(QueryAsync(endpoint, host, 1, token), QueryAsync(endpoint, host, 28, token)).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            // An endpoint that is blocked, times out or answers garbage is skipped for a while
            // instead of delaying every new host by its timeout.
            if (results.All(result => result.Failed)) _endpointCooldowns[endpoint] = _clock.GetUtcNow() + EndpointCooldown;
            else _endpointCooldowns.TryRemove(endpoint, out _);
            IPAddress[] addresses = results.SelectMany(result => result.Addresses).Distinct()
                .OrderBy(address => address.AddressFamily == AddressFamily.InterNetworkV6 ? 0 : 1).ToArray();
            if (addresses.Length == 0) continue;
            int ttl = results.Where(result => result.Addresses.Length != 0).Min(result => result.Ttl);
            if (ttl > 0)
            {
                // Prevent unbounded host growth while retaining active DNS entries.
                if (_cache.Count >= 1024) _cache.Clear();
                _cache[host] = new(addresses.ToArray(), _clock.GetUtcNow().AddSeconds(Math.Min(ttl, 300)));
            }
            return addresses;
        }
        return await _system(host, token).ConfigureAwait(false);
    }

    private async Task<QueryResult> QueryAsync(string endpoint, string host, int type, CancellationToken token)
    {
        try
        {
            // ResponseHeadersRead ends HttpClient's timeout at the headers. Keep the
            // same deadline alive while reading the bounded DNS response body.
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(_client.Timeout);
            CancellationToken requestToken = deadline.Token;
            using var request = new HttpRequestMessage(HttpMethod.Get, endpoint + "?name=" + Uri.EscapeDataString(host) + "&type=" + type);
            request.Headers.Accept.ParseAdd("application/dns-json");
            using HttpResponseMessage response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, requestToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return QueryResult.Failure;
            if (response.Content.Headers.ContentLength > MaximumResponseBytes) return QueryResult.Failure;
            await using Stream stream = await response.Content.ReadAsStreamAsync(requestToken).ConfigureAwait(false);
            using MemoryStream bounded = new();
            byte[] buffer = new byte[4096];
            while (true)
            {
                int read = await stream.ReadAsync(buffer.AsMemory(), requestToken).ConfigureAwait(false);
                if (read == 0) break;
                if (bounded.Length + read > MaximumResponseBytes) return QueryResult.Failure;
                bounded.Write(buffer, 0, read);
            }
            using JsonDocument document = JsonDocument.Parse(bounded.GetBuffer().AsMemory(0, (int)bounded.Length), new() { MaxDepth = 16 });
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("Status", out var status)
                || status.ValueKind != JsonValueKind.Number || !status.TryGetInt32(out int code)) return QueryResult.Failure;
            // A well-formed answer without records (NXDOMAIN, no AAAA) is a healthy endpoint.
            if (code != 0 || !root.TryGetProperty("Answer", out var answers) || answers.ValueKind != JsonValueKind.Array) return new([], 0);
            List<IPAddress> addresses = []; int ttl = 300;
            foreach (JsonElement answer in answers.EnumerateArray())
            {
                if (answer.ValueKind != JsonValueKind.Object || !answer.TryGetProperty("type", out var kind)
                    || kind.ValueKind != JsonValueKind.Number || !kind.TryGetInt32(out int value) || value != type
                    || !answer.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.String
                    || !IPAddress.TryParse(data.GetString(), out IPAddress? address)
                    || address.AddressFamily != (type == 1 ? AddressFamily.InterNetwork : AddressFamily.InterNetworkV6)) continue;
                addresses.Add(address);
                ttl = Math.Min(ttl, answer.TryGetProperty("TTL", out var expiry) && expiry.ValueKind == JsonValueKind.Number
                    && expiry.TryGetInt32(out int seconds) ? Math.Max(0, seconds) : 0);
            }
            return new(addresses.ToArray(), ttl);
        }
        // Any DoH failure (TLS, proxy, socket, timeout, malformed body, disposal race) falls back to
        // system DNS; only the caller's own cancellation propagates.
        catch (Exception) when (!token.IsCancellationRequested) { return QueryResult.Failure; }
    }

    public void Dispose() => _client.Dispose();
    private sealed record CacheEntry(IPAddress[] Addresses, DateTimeOffset Expires);
    private sealed record QueryResult(IPAddress[] Addresses, int Ttl, bool Failed = false)
    {
        internal static readonly QueryResult Failure = new([], 0, true);
    }
}
