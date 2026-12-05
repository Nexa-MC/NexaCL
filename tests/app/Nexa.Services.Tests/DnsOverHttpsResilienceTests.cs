using System.Net;
using System.Net.Sockets;
using Nexa.Services.Network;

namespace Nexa.Services.Tests;

internal static partial class Program
{
    private static async ValueTask DnsOverHttpsFailuresNeverBlockResolution()
    {
        int queries = 0, system = 0;
        bool fail = true; int status = 0;
        var clock = new ManualDnsClock();
        using var resolver = new DnsOverHttpsResolver(new HttpClient(new NetworkDnsTestHandler(_ =>
        {
            queries++;
            // An exception type outside the usual HTTP family must still fall back.
            if (fail) throw new InvalidOperationException("TLS stack unavailable");
            return new(HttpStatusCode.OK) { Content = new StringContent("{\"Status\":" + status + "}") };
        })), false, (_, _) => { system++; return Task.FromResult(new[] { IPAddress.Parse("192.0.2.9") }); }, clock);

        AssertEqual(IPAddress.Parse("192.0.2.9"), (await resolver.ResolveAsync("first.test", default))[0]);
        AssertEqual(2, queries); AssertEqual(1, system);
        // The failing endpoint cools down: the next host goes straight to system DNS.
        AssertEqual(IPAddress.Parse("192.0.2.9"), (await resolver.ResolveAsync("second.test", default))[0]);
        AssertEqual(2, queries); AssertEqual(2, system);
        clock.Now += DnsOverHttpsResolver.EndpointCooldown + TimeSpan.FromSeconds(1);
        fail = false; status = 3;
        await resolver.ResolveAsync("missing.test", default);
        AssertEqual(4, queries);
        // A well-formed NXDOMAIN answer keeps the endpoint healthy.
        await resolver.ResolveAsync("missing-too.test", default);
        AssertEqual(6, queries);
        // A host whose DoH answer could not be connected keeps using system DNS for a while.
        resolver.PreferSystem("filtered.test");
        int before = queries;
        await resolver.ResolveAsync("filtered.test", default);
        AssertEqual(before, queries);
        clock.Now += DnsOverHttpsResolver.SystemPreference + TimeSpan.FromSeconds(1);
        await resolver.ResolveAsync("filtered.test", default);
        AssertEqual(before + 2, queries);
    }

#if NEXA_IN_PROCESS_NETWORK
    private static async ValueTask DnsOverHttpsUnreachableAnswerFallsBackToSystemDns()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        int queries = 0;
        var resolver = new Nexa.Native.Network.Implementation.DnsOverHttpsResolver(new HttpClient(new NetworkDnsTestHandler(request =>
        {
            queries++;
            // DoH answers with a loopback alias nothing listens on: the connection is refused.
            return new(HttpStatusCode.OK)
            {
                Content = new StringContent(request.RequestUri!.Query.Contains("type=1&", StringComparison.Ordinal) || request.RequestUri.Query.EndsWith("type=1", StringComparison.Ordinal)
                    ? "{\"Status\":0,\"Answer\":[{\"type\":1,\"TTL\":60,\"data\":\"127.0.0.2\"}]}" : "{\"Status\":0}")
            };
        })), false, (_, _) => Task.FromResult(new[] { IPAddress.Loopback }));
        using var connector = new Nexa.Native.Network.NetworkConnector(resolver, "auto");
        var accepted = listener.AcceptSocketAsync();
        using (Socket socket = await connector.ConnectAsync("filtered.test", port, true, default))
            AssertTrue(socket.Connected);
        (await accepted).Dispose();
        AssertEqual(2, queries);
        // The next connection resolves through system DNS directly instead of retrying the dead answer.
        accepted = listener.AcceptSocketAsync();
        using (Socket socket = await connector.ConnectAsync("filtered.test", port, true, default))
            AssertTrue(socket.Connected);
        (await accepted).Dispose();
        AssertEqual(2, queries);
    }
#endif

    private sealed class ManualDnsClock : TimeProvider
    {
        public DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
