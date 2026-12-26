using System.Buffers.Binary;
using System.Net;
using Serve100.Game;
using Serve100.Host;

namespace Serve100.Tests;

internal static class LocalPartyPeerPathTests
{
    public static IEnumerable<(string,Func<Task>)> Cases()
    {
        yield return ("Party P2P chooses public direct, same LAN, or a UDP leg before native binding",Choose);
        yield return ("Party P2P SameOperator policy, NAT0/NAT4/NAT3 rules, CGNAT exclusion, near-relay & virtual-LAN direct",DirectFirstAndVirtualLan);
        yield return ("Party P2P failure memory (short pair cooldown, distinct groups and peers) and STUN per-IP rate limit / SplitPort detection",FailureMemoryAndStunSymmetry);
        yield return ("Gateway signs the actual peer IP and accepts account-only legacy proofs",Gateway);
    }
    private static Task Choose()
    {
        var a=IPAddress.Parse("1.48.0.11");var b=IPAddress.Parse("1.50.0.12");
        uint Raw(IPAddress ip)=>BinaryPrimitives.ReadUInt32LittleEndian(ip.GetAddressBytes());
        var x=new LocalPartyPeerEndpoint(Raw(IPAddress.Parse("10.1.2.3")),Raw(a),21001,2,1472);
        var y=new LocalPartyPeerEndpoint(Raw(IPAddress.Parse("10.1.2.4")),Raw(b),21002,2,1472);
        Check.Equal(LocalPartyPeerPath.Direct,LocalPartyPeerPaths.Choose(a,x,b,y,true,true));
        Check.Equal(LocalPartyPeerPath.Relay,LocalPartyPeerPaths.Choose(a,x,b,y with {NatType=4},true,true));
        foreach(var other in new[]{IPAddress.Parse("1.1.8.9"),IPAddress.Parse("192.0.2.12")})
            Check.Equal(LocalPartyPeerPath.Relay,LocalPartyPeerPaths.Choose(a,x,other,y with {OuterAddress=Raw(other)},true,true));
        Check.Equal(LocalPartyPeerPath.Relay,LocalPartyPeerPaths.Choose(a,x,b,y,false,true));
        Check.Equal(LocalPartyPeerPath.Relay,LocalPartyPeerPaths.Choose(a,x,b,y,true,false));
        Check.Equal(LocalPartyPeerPath.Relay,LocalPartyPeerPaths.Choose(a,x,b,y with {NatType=3},true,true));
        Check.Equal(LocalPartyPeerPath.Relay,LocalPartyPeerPaths.Choose(a,x,b,y with {OuterAddress=Raw(a)},true,true));
        Check.Equal(LocalPartyPeerPath.Lan,LocalPartyPeerPaths.Choose(a,x,a,y with {OuterAddress=Raw(a)},true,true));
        Check.Equal(LocalPartyPeerPath.Relay,LocalPartyPeerPaths.Choose(a,x,a,y with {InnerAddress=Raw(IPAddress.Parse("10.2.3.4"))},true,true));
        return Task.CompletedTask;
    }
    private static Task DirectFirstAndVirtualLan()
    {
        var defaults=new ServerOptions();
        Check.Equal(LocalPartyDirectPolicy.SameOperator,defaults.NativePartyDirectPolicy);
        Check.Equal(256,defaults.NativePartyUdpRelayPortCount);

        uint Raw(IPAddress ip)=>BinaryPrimitives.ReadUInt32LittleEndian(ip.GetAddressBytes());
        var chinanetA=IPAddress.Parse("1.48.0.11");
        var chinanetB=IPAddress.Parse("1.50.0.12");
        var unicom=IPAddress.Parse("1.1.8.9");
        var otherPublic=IPAddress.Parse("192.0.2.12");
        var x=new LocalPartyPeerEndpoint(Raw(IPAddress.Parse("10.1.2.3")),Raw(chinanetA),21001,2,1472);
        var yChinanet=new LocalPartyPeerEndpoint(Raw(IPAddress.Parse("10.1.2.4")),Raw(chinanetB),21002,2,1472);
        var yUnicom=new LocalPartyPeerEndpoint(Raw(IPAddress.Parse("10.1.2.4")),Raw(unicom),21002,2,1472);
        var yOther=new LocalPartyPeerEndpoint(Raw(IPAddress.Parse("10.1.2.5")),Raw(otherPublic),21003,1,1472);

        // SameOperator (default): same-ISP directs, cross-ISP and unknown-ISP route directly to UDP relay.
        Check.Equal(LocalPartyPeerPath.Direct,LocalPartyPeerPaths.Choose(chinanetA,x,chinanetB,yChinanet,true,true,LocalPartyDirectPolicy.SameOperator));
        Check.Equal(LocalPartyPeerPath.Relay,LocalPartyPeerPaths.Choose(chinanetA,x,unicom,yUnicom,true,true,LocalPartyDirectPolicy.SameOperator));
        Check.Equal(LocalPartyPeerPath.Relay,LocalPartyPeerPaths.Choose(chinanetA,x,otherPublic,yOther,true,true,LocalPartyDirectPolicy.SameOperator));
        // Public NatType=0 (direct public host without NAT) is accepted for direct rather than misrouted to relay.
        Check.Equal(LocalPartyPeerPath.Direct,LocalPartyPeerPaths.Choose(chinanetA,x with {NatType=0},chinanetB,yChinanet with {NatType=0},true,true,LocalPartyDirectPolicy.SameOperator));
        // Explicit AnyPublic policy still permits cross-ISP for NAT0/1/2.
        Check.Equal(LocalPartyPeerPath.Direct,LocalPartyPeerPaths.Choose(chinanetA,x,unicom,yUnicom,true,true,LocalPartyDirectPolicy.AnyPublic));
        // Symmetric NAT (3) is ALWAYS routed to UDP relay (even under 110CN allowPublicNat4=true);
        // 110CN permits same-ISP NAT4 probing with C2115/N2381 arbitration, while NAT5 always relays.
        Check.Equal(LocalPartyPeerPath.Relay,LocalPartyPeerPaths.Choose(chinanetA,x,chinanetB,yChinanet with {NatType=3},true,true,LocalPartyDirectPolicy.SameOperator,allowPublicNat4:true));
        Check.Equal(LocalPartyPeerPath.Direct,LocalPartyPeerPaths.Choose(chinanetA,x with {NatType=4},chinanetB,yChinanet with {NatType=4},true,true,LocalPartyDirectPolicy.SameOperator,allowPublicNat4:true));
        Check.Equal(LocalPartyPeerPath.Relay,LocalPartyPeerPaths.Choose(chinanetA,x with {NatType=4},unicom,yUnicom with {NatType=4},true,true,LocalPartyDirectPolicy.SameOperator,allowPublicNat4:true));
        Check.Equal(LocalPartyPeerPath.Relay,LocalPartyPeerPaths.Choose(chinanetA,x with {NatType=4},chinanetB,yChinanet with {NatType=5,Port=0},true,true,LocalPartyDirectPolicy.SameOperator,allowPublicNat4:true));
        Check.Equal(LocalPartyPeerPath.Relay,LocalPartyPeerPaths.Choose(chinanetA,x,chinanetB,yChinanet,true,false,LocalPartyDirectPolicy.SameOperator));
        // S4A21 guards: SplitPort, near-relay RTT (<30ms), and failure memory force UDP relay.
        Check.Equal(LocalPartyPeerPath.Relay,LocalPartyPeerPaths.Choose(chinanetA,x,chinanetB,yChinanet,true,true,LocalPartyDirectPolicy.SameOperator,splitPortDetected:true));
        Check.Equal(LocalPartyPeerPath.Relay,LocalPartyPeerPaths.Choose(chinanetA,x,chinanetB,yChinanet,true,true,LocalPartyDirectPolicy.SameOperator,relayEstimateMs:18));
        Check.Equal(LocalPartyPeerPath.Direct,LocalPartyPeerPaths.Choose(chinanetA,x,chinanetB,yChinanet,true,true,LocalPartyDirectPolicy.SameOperator,relayEstimateMs:45));
        Check.Equal(LocalPartyPeerPath.Relay,LocalPartyPeerPaths.Choose(chinanetA,x,chinanetB,yChinanet,true,true,LocalPartyDirectPolicy.SameOperator,directBlockedByMemory:true));
        // Same public exit IP with CGNAT 100.64.x.* inner subnet must NOT be treated as LAN (could be different households).
        Check.Equal(LocalPartyPeerPath.Relay,LocalPartyPeerPaths.Choose(
            chinanetA,new(Raw(IPAddress.Parse("100.64.10.2")),Raw(chinanetA),21001,2,1472),
            chinanetA,new(Raw(IPAddress.Parse("100.64.10.9")),Raw(chinanetA),21002,2,1472),true,true,LocalPartyDirectPolicy.SameOperator));
        // RelayOnly forces relay regardless of NAT.
        Check.Equal(LocalPartyPeerPath.Relay,LocalPartyPeerPaths.Choose(chinanetA,x,chinanetB,yChinanet,true,true,LocalPartyDirectPolicy.RelayOnly));

        // Virtual LAN / VPN (RFC1918 & RFC6598 100.64.0.0/10 such as ZeroTier/Tailscale/Radmin) with distinct IPs still direct connects.
        var vpnA=IPAddress.Parse("100.64.1.10");
        var vpnB=IPAddress.Parse("100.64.2.20");
        var ztA=IPAddress.Parse("10.147.20.1");
        var ztB=IPAddress.Parse("10.147.20.2");
        Check.Equal(LocalPartyPeerPath.Direct,LocalPartyPeerPaths.Choose(
            vpnA,new(Raw(vpnA),Raw(vpnA),22001,0,1472),
            vpnB,new(Raw(vpnB),Raw(vpnB),22002,0,1472),true,false,LocalPartyDirectPolicy.SameOperator));
        Check.Equal(LocalPartyPeerPath.Direct,LocalPartyPeerPaths.Choose(
            ztA,new(Raw(ztA),Raw(ztA),22003,1,1472),
            ztB,new(Raw(ztB),Raw(ztB),22004,2,1472),true,true,LocalPartyDirectPolicy.SameOperator));
        return Task.CompletedTask;
    }

    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Current { get; set; } = start;
        public override DateTimeOffset GetUtcNow() => Current;
    }

    private static async Task FailureMemoryAndStunSymmetry()
    {
        var clock = new ManualClock(new DateTimeOffset(2026, 11, 29, 8, 0, 0, TimeSpan.Zero));
        var mem = new LocalPartyP2pFailureMemory(clock);
        Check.True(!mem.IsDirectBlocked("accA", "accB", out _));
        mem.RecordPairDirectFailure("accA", "accB", "bakal:1");
        mem.RecordPairDirectFailure("accA", "accC", "bakal:1");
        mem.RecordPairDirectFailure("accB", "accC", "bakal:1");
        Check.True(mem.IsDirectBlocked("ACCB", "accA", out string? r1) && r1 == "PairFail10m");
        foreach (var a in new[] { "accA", "accB", "accC" })
            Check.True(!mem.IsDirectBlocked(a, "accD", out _) && !mem.IsAccountDemoted(a));

        clock.Current += TimeSpan.FromMinutes(10);
        Check.True(!mem.IsDirectBlocked("accA", "accB", out _));
        mem.RecordPairDirectFailure("accA", "accB", "bakal:2");
        Check.True(!mem.IsAccountDemoted("accA")); // Same opponent, even across groups.
        mem.RecordPairDirectFailure("accA", "accD", "bakal:2");
        Check.True(mem.IsDirectBlocked("accA", "accE", out string? r2) && r2 == "AccountDemoted10m");
        Check.True(!mem.IsAccountDemoted("accB"));
        clock.Current += TimeSpan.FromMinutes(10);
        Check.True(!mem.IsDirectBlocked("accA", "accD", out _));
        Check.True(!mem.IsAccountDemoted("accA"));
        clock.Current += TimeSpan.FromMinutes(31);
        mem.RecordPairDirectFailure("accB", "accF", "bakal:3");
        Check.True(!mem.IsAccountDemoted("accB"));

        // Verify per-IP STUN rate limit isolation and SplitPort vs SamePort detection.
        var opts = new ServerOptions { NativeP2pAddress = "127.0.0.1", NativeP2pAdvertisedAddress = "127.0.0.1", NativeP2pPrimaryPort = 0, NativeP2pSecondaryPort = 0 };
        await using var stun = new LocalPartyUdpIdentifyServer(opts, answersPerWindow: 2);
        stun.Start();
        var ep = stun.Endpoint!;
        var ipA = IPAddress.Parse("127.0.0.10");
        var ipB = IPAddress.Parse("127.0.0.11");
        Check.True(stun.PermitForAddress(ipA));
        Check.True(stun.PermitForAddress(ipA));
        Check.True(!stun.PermitForAddress(ipA)); // IP A exhausted
        Check.True(stun.PermitForAddress(ipB));  // IP B unaffected by IP A flood!

        // SamePort client (same UDP socket hits port 1 & port 2)
        using var cone = new System.Net.Sockets.UdpClient(new IPEndPoint(IPAddress.Parse("127.0.0.12"), 0));
        ushort conePort = (ushort)((IPEndPoint)cone.Client.LocalEndPoint!).Port;
        await cone.SendAsync([1], 1, new IPEndPoint(IPAddress.Loopback, ep.PrimaryPort));
        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
            await cone.ReceiveAsync(cts.Token);
        await cone.SendAsync([1], 1, new IPEndPoint(IPAddress.Loopback, ep.SecondaryPort));
        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
            await cone.ReceiveAsync(cts.Token);
        await Check.Eventually(() => stun.GetIdentifyVerdict(IPAddress.Parse("127.0.0.12"), conePort) == LocalPartyIdentifyVerdict.SamePort);

        // SplitPort client (symmetric NAT uses different source port on port 1 vs port 2)
        using var sym1 = new System.Net.Sockets.UdpClient(new IPEndPoint(IPAddress.Parse("127.0.0.13"), 0));
        using var sym2 = new System.Net.Sockets.UdpClient(new IPEndPoint(IPAddress.Parse("127.0.0.13"), 0));
        ushort symPort1 = (ushort)((IPEndPoint)sym1.Client.LocalEndPoint!).Port;
        await sym1.SendAsync([1], 1, new IPEndPoint(IPAddress.Loopback, ep.PrimaryPort));
        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
            await sym1.ReceiveAsync(cts.Token);
        await sym2.SendAsync([1], 1, new IPEndPoint(IPAddress.Loopback, ep.SecondaryPort));
        using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3)))
            await sym2.ReceiveAsync(cts.Token);
        await Check.Eventually(() => stun.GetIdentifyVerdict(IPAddress.Parse("127.0.0.13"), symPort1) == LocalPartyIdentifyVerdict.SplitPort);
    }
    private static Task Gateway()
    {
        byte[] key=System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        var now=DateTimeOffset.UtcNow;var ip=IPAddress.Parse("192.0.2.43");
        var signed=CloudTunnelTicket.Create(key,"cloud:1",now,ip.MapToIPv6());
        Check.Equal(ip,CloudTunnelTicket.VerifyPeer(key,signed,now).PeerAddress!);
        Check.True(CloudTunnelTicket.VerifyPeer(key,CloudTunnelTicket.Create(key,"cloud:1",now),now).PeerAddress is null);
        var changed=System.Text.Encoding.ASCII.GetString(signed).Replace("192.0.2.43","192.0.2.44",StringComparison.Ordinal);
        Check.Throws<InvalidDataException>(()=>CloudTunnelTicket.VerifyPeer(key,System.Text.Encoding.ASCII.GetBytes(changed),now));
        return Task.CompletedTask;
    }
}
