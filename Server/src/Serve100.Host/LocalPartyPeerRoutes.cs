using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using Microsoft.Extensions.Logging;
using Serve100.Game;
using Serve100.Protocol;

namespace Serve100.Host;

internal sealed class LocalPartyPeerRoutes(LocalPartyUdpRelay udpRelay, IPAddress publishedAddress, bool directEnabled,
    Func<bool>? tcpRelayReady, LocalPartyDirectPolicy directPolicy = LocalPartyDirectPolicy.SameOperator, ILogger? logger = null,
    LocalPartyP2pFailureMemory? failureMemory = null)
{
    internal readonly record struct Member(RouteContext Context, LocalPartyPeerEndpoint Endpoint, LocalPartyP2pPeerView Row);

    private readonly uint _published = WireAddress(publishedAddress);
    private readonly ConcurrentDictionary<(Guid Party, Guid Low, Guid High), string> _lastDecision = new();
    private readonly ConcurrentDictionary<(Guid Party, Guid Low, Guid High, long VerLow, long VerHigh), LocalPartyPeerPath> _frozenPaths = new();
    private readonly ConcurrentDictionary<(Guid Low, Guid High), bool> _publicDirectCandidate = new();

    internal LocalPartyP2pFailureMemory FailureMemory { get; } = failureMemory ?? new LocalPartyP2pFailureMemory(logger: logger);

    private static uint WireAddress(IPAddress ip) => BinaryPrimitives.ReadUInt32LittleEndian(ip.GetAddressBytes());

    internal void ResetLearnedPort(Guid sessionId) => udpRelay.ResetLearnedPort(sessionId);

    internal bool NeedsRaidRefresh(Guid party,Guid session,Guid peer) =>
        udpRelay.NeedsRaidRefresh(party,session,peer);

    internal void RetireStale()
    {
        udpRelay.RetireStale();
        if (_lastDecision.Count > 1024) _lastDecision.Clear();
        if (_frozenPaths.Count > 1024) _frozenPaths.Clear();
        if (_publicDirectCandidate.Count > 2048) _publicDirectCandidate.Clear();
    }

    internal bool WasPublicDirectCandidate(Guid sessionA, Guid sessionB)
    {
        var pair = CanonicalSessions(sessionA, sessionB);
        return _publicDirectCandidate.TryGetValue(pair, out bool direct) && direct;
    }

    // First receives Second's row, addressed to the leg owned by First. The reverse direction
    // uses its own port even when the two authenticated game connections share an address.
    internal (LocalPartyP2pPeerView ForFirst, LocalPartyP2pPeerView ForSecond) Pair(
        Guid party, Member first, Member second, Func<bool> current)
    {
        if (first.Context.GamePeerAddress is not { } a || second.Context.GamePeerAddress is not { } b)
            return (second.Row, first.Row);

        bool firstLow = first.Context.Session.Id.CompareTo(second.Context.Session.Id) < 0;
        var lowSession = firstLow ? first.Context.Session.Id : second.Context.Session.Id;
        var highSession = firstLow ? second.Context.Session.Id : first.Context.Session.Id;
        long verLow = (firstLow ? first.Context : second.Context).Session.Snapshot.Get<LocalPartyPeerState>()?.Version ?? 0;
        long verHigh = (firstLow ? second.Context : first.Context).Session.Snapshot.Get<LocalPartyPeerState>()?.Version ?? 0;
        var freezeKey = (party, lowSession, highSession, verLow, verHigh);

        string? guardReason = null;
        if (!_frozenPaths.TryGetValue(freezeKey, out var path))
        {
            bool fallbackReady = first.Context.NativeTcpRelayEndpoint != null
                && second.Context.NativeTcpRelayEndpoint != null
                && tcpRelayReady?.Invoke() == true;
            bool allowPublicNat4 = first.Context.Client110Bridge && second.Context.Client110Bridge;

            bool splitPort = IsSplitPort(first) || IsSplitPort(second);
            int? rttA = first.Context.TcpRttMs?.Invoke();
            int? rttB = second.Context.TcpRttMs?.Invoke();
            int? relayEstimateMs = rttA.HasValue && rttB.HasValue ? rttA.Value + rttB.Value : null;
            bool blockedByMemory = FailureMemory.IsDirectBlocked(
                ResolveAccount(first.Context),
                ResolveAccount(second.Context),
                out string? memoryReason);

            if (splitPort) guardReason = "StunSplitPort";
            else if (blockedByMemory) guardReason = memoryReason;
            else if (relayEstimateMs is >= 0 and < LocalPartyPeerPaths.DirectMinRelayMs) guardReason = $"NearRelay({relayEstimateMs}ms)";

            path = LocalPartyPeerPaths.Choose(
                a, first.Endpoint, b, second.Endpoint,
                directEnabled, fallbackReady, directPolicy,
                allowPublicNat4: allowPublicNat4,
                splitPortDetected: splitPort,
                relayEstimateMs: relayEstimateMs,
                directBlockedByMemory: blockedByMemory);

            if (_frozenPaths.Count > 1024) _frozenPaths.Clear();
            _frozenPaths[freezeKey] = path;
        }

        var sessionKey = (lowSession, highSession);
        bool isPublicDirect = path == LocalPartyPeerPath.Direct && !a.Equals(b)
            && LocalPartyRelaySourceDirectory.IsPublicUnicast(a)
            && LocalPartyRelaySourceDirectory.IsPublicUnicast(b);
        _publicDirectCandidate[sessionKey] = isPublicDirect;

        if (path == LocalPartyPeerPath.Direct)
        {
            LogDecision(party, first, second, "Direct", a, b, guardReason);
            return a.Equals(b) ? (second.Row, first.Row)
                : (second.Row with { InnerAddress = second.Row.OuterAddress }, first.Row with { InnerAddress = first.Row.OuterAddress });
        }

        static LocalPartyRelayMember Bind(Member member, IPAddress ip) => new(
            member.Context.Session.Id,
            ip,
            member.Row.PeerKey,
            member.Endpoint.Port,
            member.Endpoint.Mtu,
            RequireSourcePort: false,
            SecondaryAddress: member.Context.RelaySources?.GetSecondaryAddress(member.Context.Session.Id));

        // NAT5 means UDP is completely blocked (no observed UDP mapping); skip allocating wasted UDP relay legs
        // and fall straight through to :11003 TCP relay (Port=0, NatType=5).
        ushort toSecond = 0, toFirst = 0;
        bool udp = first.Endpoint.NatType != 5 && second.Endpoint.NatType != 5
            && udpRelay.TryGetPorts(party, Bind(first, a), Bind(second, b), current, out toSecond, out toFirst);
        string mode = path == LocalPartyPeerPath.Lan ? (udp ? "Lan+UdpFallback" : "Lan+TcpFallback") : (udp ? "UdpRelay" : "TcpFallback");
        LogDecision(party, first, second, mode, a, b, guardReason);

        LocalPartyP2pPeerView View(Member peer, IPAddress ip, ushort port)
        {
            if (!udp && path == LocalPartyPeerPath.Lan && peer.Row.Port != 0 && peer.Row.NatType != 5)
            {
                // Preserve LAN direct inner address and usable port when shared-NAT UDP legs are temporarily unavailable.
                return peer.Row with { OuterAddress = WireAddress(ip) };
            }
            uint address = udp ? _published : WireAddress(ip);
            return peer.Row with
            {
                InnerAddress = path == LocalPartyPeerPath.Lan ? peer.Row.InnerAddress : address,
                OuterAddress = address,
                Port = udp ? port : (ushort)0,
                NatType = udp ? (byte)0 : (byte)5
            };
        }
        return (View(second, b, toSecond), View(first, a, toFirst));
    }

    private static bool IsSplitPort(Member member)
    {
        if (member.Context.UdpIdentify is not { } identify || member.Endpoint.Port == 0)
            return false;
        Span<byte> raw = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(raw, member.Endpoint.OuterAddress);
        var observedIp = new IPAddress(raw);
        return identify.GetIdentifyVerdict(observedIp, member.Endpoint.Port) == LocalPartyIdentifyVerdict.SplitPort;
    }

    private static string? ResolveAccount(RouteContext context)
        => !string.IsNullOrWhiteSpace(context.AuthenticatedAccount)
            ? context.AuthenticatedAccount
            : context.Session.Snapshot.Get<LocalAccountSnapshot>()?.Account;

    private static (Guid Low, Guid High) CanonicalSessions(Guid a, Guid b)
        => a.CompareTo(b) < 0 ? (a, b) : (b, a);

    private void LogDecision(Guid party, Member first, Member second, string mode, IPAddress a, IPAddress b, string? reason)
    {
        if (logger is null) return;
        var key = first.Context.Session.Id.CompareTo(second.Context.Session.Id) < 0
            ? (party, first.Context.Session.Id, second.Context.Session.Id)
            : (party, second.Context.Session.Id, first.Context.Session.Id);
        if (_lastDecision.TryGetValue(key, out var previous) && previous == mode) return;
        _lastDecision[key] = mode;
        logger.LogInformation("PartyPeerPathSelected Party={Party} Mode={Mode} Policy={Policy} Reason={Reason} First={FirstIp}:nat{FirstNat} Second={SecondIp}:nat{SecondNat}",
            party, mode, directPolicy, reason ?? "-", a, first.Endpoint.NatType, b, second.Endpoint.NatType);
    }
}
