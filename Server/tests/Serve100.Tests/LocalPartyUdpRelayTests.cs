using System.Net;
using System.Net.Sockets;
using Serve100.Host;

namespace Serve100.Tests;

internal static class LocalPartyUdpRelayTests
{
    public static IEnumerable<(string, Func<Task>)> Cases()
    {
        yield return ("Party UDP detects a sustained one-way stream only after both peers sent traffic", OneWay);
        yield return ("Party UDP per-peer NAT mappings forward both ways and reject unrelated sources", Directions);
        yield return ("Party UDP shared NAT checks registered ports and preserves legs when one port changes", SharedNat);
        yield return ("Party UDP shared CGNAT exit preserves active symmetric-NAT legs while explicit RequireSourcePort enforces strict port check", GlobalSharedNat);
        yield return ("Party UDP dual-source (accelerator/multi-WAN), primary supersede, and 3-per-60s relock budget", DualSourceAndRelockBudget);
        yield return ("Party UDP smooth NAT port roaming relearns after idle without allowing active hijack", PortRoamingAfterIdle);
        yield return ("Party UDP stale pairs, range exhaustion, bind rollback and shutdown release sockets", Lifecycle);
    }

    private static Task OneWay()
    {
        var a=new LocalPartyUdpRelay.DirectionWatch();
        var b=new LocalPartyUdpRelay.DirectionWatch();
        long tick=System.Diagnostics.Stopwatch.Frequency;
        for(int i=1;i<=20;i++)a.Observe(tick*i);
        Check.True(!a.MissingReverse(20*tick,b));
        b.Observe(20*tick);
        for(int i=21;i<=27;i++)a.Observe(i*tick);
        Check.True(!a.MissingReverse(27*tick,b));
        a.Observe(28*tick);
        Check.True(a.MissingReverse(28*tick,b));
        Check.True(!b.MissingReverse(28*tick,a));
        Check.True(!a.MissingReverse(31*tick,b));
        b.Observe(31*tick);
        Check.True(!a.MissingReverse(31*tick,b));
        a.Observe(60*tick);
        Check.True(!a.MissingReverse(60*tick,b));
        b.Reset();
        for(int i=61;i<=85;i++)a.Observe(tick*i);
        Check.True(!a.MissingReverse(85*tick,b));
        return Task.CompletedTask;
    }

    private static UdpClient Open(string ip, int port = 0)
    {
        var socket = new UdpClient(AddressFamily.InterNetwork);
        try
        {
            socket.ExclusiveAddressUse = true;
            socket.Client.Bind(new IPEndPoint(IPAddress.Parse(ip), port));
            return socket;
        }
        catch { socket.Dispose(); throw; }
    }

    private static IPEndPoint Local(UdpClient client) => (IPEndPoint)client.Client.LocalEndPoint!;
    private static LocalPartyRelayMember Member(UdpClient socket, uint key) =>
        new(Guid.NewGuid(), Local(socket).Address, key, (ushort)Local(socket).Port);

    private static Task Send(UdpClient socket, int port, byte[] bytes) =>
        socket.SendAsync(bytes, bytes.Length, new IPEndPoint(IPAddress.Loopback, port));

    private static async Task Expect(UdpClient socket, int sourcePort, byte[] bytes)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var result = await socket.ReceiveAsync(deadline.Token);
        Check.Equal(new IPEndPoint(IPAddress.Loopback, sourcePort), result.RemoteEndPoint);
        Check.Bytes(bytes, result.Buffer);
    }

    private static async Task ExpectQuiet(UdpClient socket)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(120));
        await Check.ThrowsAsync<OperationCanceledException>(async () => await socket.ReceiveAsync(deadline.Token));
    }

    // The payloads exercise transparent game transport; the relay must not add a TCP header.
    private static readonly byte[] Probe = [2, 0x36, 0xb1, 0, 0, 8, 0, 1, 0, 0x31, 0x32];
    private static readonly byte[] Data = [8, 0x13, 0x37, 0x91, 0x81, 0xf0, 0x04, 0];

    private static async Task LearnBoth(UdpClient first, ushort firstPort, UdpClient second, ushort secondPort)
    {
        // Use distinct payload tags and a bounded retransmission: UDP worker scheduling
        // may receive the second client's first packet before the first client's probe.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        while (true)
        {
            await Send(first, firstPort, Probe);
            await Send(second, secondPort, Data);
            await Task.Delay(10, timeout.Token);
            if (first.Available != 0 && second.Available != 0) break;
        }
        await Expect(first, firstPort, Data);
        await Expect(second, secondPort, Probe);
        while (first.Available != 0) await first.ReceiveAsync(timeout.Token);
        while (second.Available != 0) await second.ReceiveAsync(timeout.Token);
    }

    private static async Task Directions()
    {
        await using var relay = new LocalPartyUdpRelay(IPAddress.Loopback, 0, 6);
        using var alice = Open("127.0.0.2");
        using var aliceOtherMapping = Open("127.0.0.2");
        using var bob = Open("127.0.0.3");
        using var chris = Open("127.0.0.4");
        using var outsider = Open("127.0.0.5");
        var a = Member(alice, 7);
        var b = Member(bob, 8);
        var c = Member(chris, 9);
        var party = Guid.NewGuid();
        Check.True(relay.TryGetPorts(party, a, b, () => true, out var ab, out var ba));
        Check.True(relay.TryGetPorts(party, b, a, () => true, out var reverseBa, out var reverseAb));
        Check.Equal(ab, reverseAb);
        Check.Equal(ba, reverseBa);
        Check.True(relay.TryGetPorts(party, a, c, () => true, out var ac, out var ca));
        Check.Equal(4, new[] { ab, ba, ac, ca }.Distinct().Count());

        await Send(outsider, ab, Probe);
        await Send(bob, ba, Data);
        await ExpectQuiet(outsider);
        await ExpectQuiet(alice);
        await LearnBoth(alice, ab, bob, ba);
        await LearnBoth(aliceOtherMapping, ac, chris, ca);
        await Send(aliceOtherMapping, ab, Probe);
        await Send(outsider, ab, Probe);
        await Send(alice, ab, new byte[2049]);
        await ExpectQuiet(bob);
        await Send(bob, ba, Data);
        await Expect(alice, ab, Data);
        await ExpectQuiet(aliceOtherMapping);
        await Send(chris, ca, Probe);
        await Expect(aliceOtherMapping, ac, Probe);
        var registered = a with { RequireSourcePort = true, Mtu = 6000 };
        Check.True(relay.TryGetPorts(party, registered, c with { Mtu = 4096 }, () => true, out var sameAc, out var sameCa));
        Check.Equal(ac, sameAc);
        Check.Equal(ca, sameCa);
        // A third authenticated client sharing Alice's public IP now requires exact
        // source port even on Alice's leg to Chris, whose address is different.
        await Send(aliceOtherMapping, ac, Data);
        await ExpectQuiet(chris);
        var large = Enumerable.Range(0, 3500).Select(i => (byte)(i % 251)).ToArray();
        await Send(alice, ac, large);
        await Expect(chris, ca, large);
        await Send(chris, ca, large);
        await Expect(alice, ac, large);
        await Send(alice, ac, new byte[4097]);
        await ExpectQuiet(chris);
    }

    private static async Task SharedNat()
    {
        await using var relay = new LocalPartyUdpRelay(IPAddress.Loopback, 0, 2);
        using var alice = Open("127.0.0.1");
        using var bob = Open("127.0.0.1");
        using var outsider = Open("127.0.0.1");
        var party = Guid.NewGuid();
        var a = Member(alice, 17);
        var b = Member(bob, 99);
        Check.True(!relay.TryGetPorts(party, a, b with { SourcePort = 0 }, () => true, out _, out _));
        Check.True(!relay.TryGetPorts(party, a, b with { SourcePort = a.SourcePort }, () => true, out _, out _));
        Check.True(relay.TryGetPorts(party, a, b, () => true, out var ab, out var ba));
        await LearnBoth(alice, ab, bob, ba);
        await Send(outsider, ab, Probe);
        await Send(bob, ab, Probe);
        await ExpectQuiet(bob);
        using var changed = Open("127.0.0.1");
        relay.ResetLearnedPort(a.SessionId);
        Check.True(relay.TryGetPorts(party, a with { SourcePort = (ushort)Local(changed).Port }, b,
            () => true, out var sameAb, out var sameBa));
        Check.Equal(ab, sameAb);
        Check.Equal(ba, sameBa);
        await Send(bob, ba, Data);
        await ExpectQuiet(changed);
        await Send(alice, ab, Probe);
        await ExpectQuiet(bob);
        await Send(changed, ab, Probe);
        await Expect(bob, ba, Probe);
        await Send(bob, ba, Data);
        await Expect(changed, ab, Data);
        await ExpectQuiet(alice);
    }

    private static async Task GlobalSharedNat()
    {
        var sources = new LocalPartyRelaySourceDirectory();
        await using var relay = new LocalPartyUdpRelay(IPAddress.Loopback, 0, 4, sources);
        using var alice = Open("127.0.0.2");
        using var symmetricMapping = Open("127.0.0.2");
        using var chris = Open("127.0.0.2");
        using var bob = Open("127.0.0.3");
        using var dana = Open("127.0.0.4");
        var a = Member(alice, 101);
        var b = Member(bob, 102);
        var c = Member(chris, 103);
        var d = Member(dana, 104);
        foreach (var member in new[] { a, b, d })
        {
            sources.Add(member.SessionId, member.Address);
            sources.Register(member.SessionId, member.SourcePort);
        }
        var party = Guid.NewGuid();
        Check.True(relay.TryGetPorts(party, a, b, () => true, out var ab, out var ba));
        await LearnBoth(symmetricMapping, ab, bob, ba); // Unique public address permits destination-dependent mapping.

        // Another stranger (Chris) logs in behind the same CGNAT/campus public IPv4 (127.0.0.2):
        // Alice's dedicated per-pair symmetric-NAT leg MUST stay alive instead of blackholing mid-dungeon,
        // and Chris can allocate his own pair even if he reports a duplicate source port!
        sources.Add(c.SessionId, c.Address);
        sources.Register(c.SessionId, a.SourcePort);
        Check.True(relay.TryGetPorts(Guid.NewGuid(), c, d, () => true, out var cd, out var dc));
        await LearnBoth(chris, cd, dana, dc);
        await Send(bob, ba, Data);
        await Expect(symmetricMapping, ab, Data);
        await Send(symmetricMapping, ab, Probe);
        await Expect(bob, ba, Probe);
        // While Alice's learned symmetric mapping is active, Chris cannot hijack Alice's dedicated leg port.
        await Send(chris, ab, Data);
        await ExpectQuiet(bob);

        // When RequireSourcePort is explicitly enabled, strict registered-port validation still applies.
        var strictA = a with { RequireSourcePort = true };
        Check.True(!sources.Validate(strictA, Local(alice).Port)); // duplicate port claim rejects strict check
        sources.Register(c.SessionId, c.SourcePort);
        Check.True(sources.Validate(strictA, Local(alice).Port));
        sources.Remove(c.SessionId);
        sources.Register(c.SessionId, a.SourcePort); // Late register after close cannot resurrect Chris.
        sources.Remove(a.SessionId);
        Check.True(!sources.Validate(strictA, Local(alice).Port));
    }

    private static async Task DualSourceAndRelockBudget()
    {
        await using var relay = new LocalPartyUdpRelay(IPAddress.Loopback, 0, 4, portRoamingIdle: TimeSpan.FromMilliseconds(40));
        using var alicePrimary = Open("127.0.0.2");
        using var aliceSecondary = Open("127.0.0.20");
        using var aliceRoam1 = Open("127.0.0.2");
        using var aliceRoam2 = Open("127.0.0.2");
        using var aliceRoam3 = Open("127.0.0.2");
        using var aliceRoam4 = Open("127.0.0.2");
        using var bob = Open("127.0.0.3");
        var a = Member(alicePrimary, 201) with { SecondaryAddress = IPAddress.Parse("127.0.0.20") };
        var b = Member(bob, 202);
        var party = Guid.NewGuid();
        Check.True(relay.TryGetPorts(party, a, b, () => true, out var ab, out var ba));

        // 1) Secondary (STUN/accelerator) source learns & forwards cleanly.
        await LearnBoth(aliceSecondary, ab, bob, ba);
        // 2) Primary TCP IP immediately supersedes secondary source even without waiting idle, without consuming relock budget.
        await Send(alicePrimary, ab, Probe);
        await Expect(bob, ba, Probe);
        await Send(bob, ba, Data);
        await Expect(alicePrimary, ab, Data);

        // 3) Up to 3 NAT port relocks within 60s succeed after idle; the 4th is rejected by relock budget.
        foreach (var roamed in new[] { aliceRoam1, aliceRoam2, aliceRoam3 })
        {
            await Task.Delay(60);
            await Send(roamed, ab, Probe);
            await Expect(bob, ba, Probe);
        }
        await Task.Delay(60);
        await Send(aliceRoam4, ab, Probe);
        await ExpectQuiet(bob);
    }

    private static (int Base, UdpClient Blocker) BlockSecondPort()
    {
        for (int attempt = 0; attempt < 64; attempt++)
        {
            using var first = Open("127.0.0.1");
            int port = Local(first).Port;
            if (port == 65535) continue;
            try { return (port, Open("127.0.0.1", port + 1)); }
            catch (SocketException) { }
        }
        throw new InvalidOperationException("No adjacent loopback test ports");
    }

    private static async Task Lifecycle()
    {
        using var alice = Open("127.0.0.2");
        using var bob = Open("127.0.0.3");
        var a = Member(alice, 1);
        var b = Member(bob, 2);
        var party = Guid.NewGuid();
        var (first, blocker) = BlockSecondPort();
        using var occupied = blocker;
        await using var relay = new LocalPartyUdpRelay(IPAddress.Loopback, first, 2);
        Check.True(!relay.TryGetPorts(party, a, b, () => true, out _, out _));
        using (Open("127.0.0.1", first)) { } // The partial reservation was rolled back.
        occupied.Dispose();

        bool current = true;
        Check.True(relay.TryGetPorts(party, a, b, () => Volatile.Read(ref current), out var ab, out var ba));
        Check.True(!relay.TryGetPorts(Guid.NewGuid(), a, b, () => true, out _, out _));
        await LearnBoth(alice, ab, bob, ba);
        Volatile.Write(ref current, false);
        await Send(alice, ab, Probe);
        await ExpectQuiet(bob);
        relay.RetireStale();
        Check.True(!relay.TryGetPorts(party, a, b, () => false, out _, out _));
        var reconnected = a with { SessionId = Guid.NewGuid(), NetworkKey = 3 };
        Check.True(relay.TryGetPorts(party, b, reconnected, () => true, out var newBa, out var newAb));
        await Send(bob, newBa, Probe);
        await ExpectQuiet(alice); // No inherited endpoint after reconnect or port reuse.
        await LearnBoth(alice, newAb, bob, newBa);
        relay.RetireSession(reconnected.SessionId);
        await relay.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(4));
        await relay.DisposeAsync();
        Check.True(!relay.TryGetPorts(party, a, b, () => true, out _, out _));
        using var returnedFirst = Open("127.0.0.1", first);
        using var returnedSecond = Open("127.0.0.1", first + 1);
    }

    private static async Task PortRoamingAfterIdle()
    {
        await using var relay = new LocalPartyUdpRelay(IPAddress.Loopback, 0, 4, portRoamingIdle: TimeSpan.FromMilliseconds(80));
        using var alice = Open("127.0.0.2");
        using var aliceRoamed = Open("127.0.0.2");
        using var bob = Open("127.0.0.3");
        var a = Member(alice, 101);
        var b = Member(bob, 102);
        var party = Guid.NewGuid();
        Check.True(relay.TryGetPorts(party, a, b, () => true, out var ab, out var ba));
        await LearnBoth(alice, ab, bob, ba);

        // Immediately after activity (<80ms), a competing port from the same IP is rejected.
        await Send(aliceRoamed, ab, Probe);
        await ExpectQuiet(bob);

        // After the old NAT mapping goes silent (>80ms), the roamed port is smoothly relearned.
        await Task.Delay(120);
        await Send(aliceRoamed, ab, Data);
        await Expect(bob, ba, Data);
        await Send(bob, ba, Probe);
        await Expect(aliceRoamed, ab, Probe);
    }
}
