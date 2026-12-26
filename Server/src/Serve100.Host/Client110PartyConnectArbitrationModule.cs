using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Serve100.Game;
using Serve100.Protocol;

namespace Serve100.Host;

/// <summary>
/// 110CN native party P2P/Relay connection arbitration (C2115 -> N2380 / N2381).
/// - Prefers bidirectional local/public P2P direct paths (0 relay bandwidth) and settles
///   immediately once every pair in the party has confirmed bidirectional direct reachability.
/// - Falls back to :11003 TCP relay after a short probe window (default 1.5s) for any pair
///   that failed direct probing or only achieved one-way reachability, allowing mixed direct/relay
///   edges within the same 4-player party.
/// </summary>
public sealed class Client110PartyConnectArbitrationModule(
    LocalPartyWorld? parties,
    Client110BakalRaidModule.Client110BakalRaidCoordinator? bakalRaid = null,
    TimeSpan? settleDelay = null,
    ILogger? logger = null,
    LocalRaidRecruiting? raids = null) : IFrameHandler
{
    public static readonly TimeSpan DefaultSettleDelay = TimeSpan.FromMilliseconds(1500);
    private const int MaxMissingMemberGraceExtensions = 3;
    private static readonly long StaleEntryLifetimeMs = 120_000;

    private readonly TimeSpan _settleDelay = settleDelay is { } d && d > TimeSpan.Zero ? d : DefaultSettleDelay;
    private readonly ConcurrentDictionary<string, ArbitrationState> _states = new(StringComparer.Ordinal);
    private long _lastSweepTicks = Environment.TickCount64;

    private readonly record struct PartyConnectMember(Guid SessionId, byte Slot, long PeerVersion = 0);
    private readonly record struct PartyConnectGroup(string Key, PartyConnectMember[] Members);
    private readonly record struct OutgoingNotice(RouteContext Target, byte[] Frame);

    private sealed class ArbitrationState(string groupKey, PartyConnectMember[] members)
    {
        public object Sync { get; } = new();
        public string GroupKey { get; } = groupKey;
        public PartyConnectMember[] Members { get; } = members;
        public Dictionary<Guid, RouteContext> PeerContexts { get; } = new();
        public byte[,] ObservedDirect { get; } = new byte[Client110PartyPackets.ConnectSlotCapacity, Client110PartyPackets.ConnectSlotCapacity];
        public byte[,] NotifiedDirect { get; } = new byte[Client110PartyPackets.ConnectSlotCapacity, Client110PartyPackets.ConnectSlotCapacity];
        public byte StartedMemberMask;
        public byte ReportedRelayMask;
        public byte LastBroadcastRelayMask;
        public bool Settled;
        public bool TimerScheduled;
        public int GraceExtensions;
        public bool LateProbeWindowGranted;
        public CancellationTokenSource? TimerCts;
        public long CreatedTicks = Environment.TickCount64;
        public long LastMemberFirstReportTicks = Environment.TickCount64;
        public long LastActivityTicks = Environment.TickCount64;
    }

    public IEnumerable<KeyValuePair<RouteKey, IFrameHandler>> Routes()
    {
        yield return new KeyValuePair<RouteKey, IFrameHandler>(
            RouteTableBuilder.GameKey(Client110PartyPackets.ConnectReportOpcode),
            this);
    }

    public ValueTask<RouteResult> HandleAsync(WirePacket packet, RouteContext context, CancellationToken cancellationToken)
        => HandleConnectReportAsync(packet, context, cancellationToken);

    public async ValueTask<RouteResult> HandleConnectReportAsync(
        WirePacket packet,
        RouteContext context,
        CancellationToken token)
    {
        if (!context.Client110Bridge)
            return new("Client110PartyConnectSkipped");

        var report = Client110PartyPackets.ReadConnectReport110(packet.Body);
        if (!TryResolveGroup(context, out var group, out byte senderSlot))
            return new("Client110PartyConnectNoParty");

        long now = Environment.TickCount64;
        MaybeSweepStaleStates(now);

        var state = _states.GetOrAdd(group.Key, _ => CreateArbitrationStateWithCarriedDirect(group));
        var outgoing = new List<OutgoingNotice>();
        CancellationTokenSource? timerToStart = null;
        CancellationTokenSource? timerToDispose = null;
        string? logReason = null;
        byte logRelayMask = 0;
        int logDirectPairs = 0;
        long logElapsedMs = 0;

        lock (state.Sync)
        {
            state.LastActivityTicks = now;
            state.PeerContexts[context.Session.Id] = context;
            RefreshPeerContextsLocked(state, context);

            byte senderBit = (byte)(1 << senderSlot);
            if ((state.StartedMemberMask & senderBit) == 0)
            {
                state.StartedMemberMask |= senderBit;
                state.LastMemberFirstReportTicks = now;
            }

            bool shouldStartTimer = !state.Settled && !state.TimerScheduled;
            bool newlyDirectMutual = false;
            bool newlyRelayReady = false;

            if (report.Kind == Client110PartyPackets.ConnectKindReportPath)
            {
                if ((report.PathBit & Client110PartyPackets.ConnectPathRelayBit) != 0)
                {
                    if ((state.ReportedRelayMask & senderBit) == 0)
                    {
                        state.ReportedRelayMask |= senderBit;
                        newlyRelayReady = true;
                    }
                }

                byte directBits = (byte)(report.PathBit & (Client110PartyPackets.ConnectPathLocalBit | Client110PartyPackets.ConnectPathPublicBit));
                if (directBits != 0
                    && report.Slot < Client110PartyPackets.ConnectSlotCapacity
                    && report.Slot != senderSlot
                    && HasSlot(state.Members, (byte)report.Slot))
                {
                    byte peerSlot = (byte)report.Slot;
                    state.ObservedDirect[senderSlot, peerSlot] |= directBits;

                    byte mutual = (byte)(state.ObservedDirect[senderSlot, peerSlot] & state.ObservedDirect[peerSlot, senderSlot]);
                    byte unnotified = (byte)(mutual & ~state.NotifiedDirect[senderSlot, peerSlot]);
                    if (unnotified != 0)
                    {
                        state.NotifiedDirect[senderSlot, peerSlot] |= unnotified;
                        state.NotifiedDirect[peerSlot, senderSlot] |= unnotified;
                        newlyDirectMutual = true;

                        QueueDirectReadyLocked(state, senderSlot, peerSlot, mutual, outgoing);
                        QueueDirectReadyLocked(state, peerSlot, senderSlot, mutual, outgoing);
                    }
                }
            }

            byte liveRelayMask = ComputeRelayMaskLocked(state);

            if (!state.Settled)
            {
                if (AreAllPairsBidirectionalDirectLocked(state))
                {
                    state.Settled = true;
                    state.LastBroadcastRelayMask = liveRelayMask;
                    timerToDispose = DetachTimerLocked(state);
                    QueueFinishBroadcastLocked(state, liveRelayMask, onlyTargetSession: null, outgoing);
                    logReason = "AllDirectFastPath";
                    logRelayMask = liveRelayMask;
                    logDirectPairs = CountMutualDirectPairsLocked(state);
                    logElapsedMs = now - state.CreatedTicks;
                }
                else if (shouldStartTimer)
                {
                    state.TimerScheduled = true;
                    state.TimerCts = new CancellationTokenSource();
                    timerToStart = state.TimerCts;
                }
            }
            else
            {
                // Idempotent compensation after initial settlement:
                // client N2381 handler skips peers already in UDP_STATE_CONNECT (0), so re-sending
                // finishes late-joining relay/start peers without disrupting connected peers.
                bool relayExpanded = (liveRelayMask & ~state.LastBroadcastRelayMask) != 0;
                if (relayExpanded || newlyRelayReady || newlyDirectMutual)
                {
                    state.LastBroadcastRelayMask = liveRelayMask;
                    int beforeCount = outgoing.Count;
                    QueueFinishBroadcastLocked(state, liveRelayMask, onlyTargetSession: null, outgoing, skipUnstartedMissingRelay: true);
                    if (outgoing.Count > beforeCount)
                    {
                        logReason = newlyDirectMutual ? "LateDirectCompensation" : "LateRelayCompensation";
                        logRelayMask = liveRelayMask;
                        logDirectPairs = CountMutualDirectPairsLocked(state);
                        logElapsedMs = now - state.CreatedTicks;
                    }
                }
                else if (report.Kind == Client110PartyPackets.ConnectKindStart)
                {
                    int beforeCount = outgoing.Count;
                    QueueFinishBroadcastLocked(state, liveRelayMask, onlyTargetSession: context.Session.Id, outgoing, skipUnstartedMissingRelay: true);
                    if (outgoing.Count > beforeCount)
                    {
                        logReason = "LateStartSync";
                        logRelayMask = liveRelayMask;
                        logDirectPairs = CountMutualDirectPairsLocked(state);
                        logElapsedMs = now - state.CreatedTicks;
                    }
                }
            }
        }

        if (timerToDispose is not null)
        {
            try { timerToDispose.Cancel(); }
            catch (ObjectDisposedException) { }
            timerToDispose.Dispose();
        }

        if (timerToStart is not null)
            _ = SettleAfterDelayAsync(state, timerToStart, _settleDelay);

        if (logReason is not null)
        {
            logger?.LogInformation(
                "Client110PartyConnectArbitrated Group={Group} Reason={Reason} Members={Members} DirectPairs={DirectPairs} RelayMask=0x{RelayMask:X2} ElapsedMs={ElapsedMs}",
                state.GroupKey, logReason, state.Members.Length, logDirectPairs, logRelayMask, logElapsedMs);
        }

        await DispatchOutgoingAsync(outgoing);
        return new("Client110PartyConnectRecorded", $"kind={report.Kind}; slot={report.Slot}; path={report.PathBit}");
    }

    private async Task SettleAfterDelayAsync(ArbitrationState state, CancellationTokenSource timerCts, TimeSpan delay)
    {
        try
        {
            await Task.Delay(delay, timerCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        var outgoing = new List<OutgoingNotice>();
        byte logRelayMask = 0;
        int logDirectPairs = 0;
        long logElapsedMs = 0;
        bool settledNow = false;
        bool ownsTimer = false;
        CancellationTokenSource? nextTimer = null;
        TimeSpan nextDelay = _settleDelay;

        lock (state.Sync)
        {
            if (ReferenceEquals(state.TimerCts, timerCts))
            {
                state.TimerCts = null;
                ownsTimer = true;
            }

            if (!state.Settled)
            {
                RouteContext? anchor = FindActiveAnchorLocked(state);
                if (anchor is null || !TryResolveGroup(anchor, out var liveGroup, out _) || liveGroup.Key != state.GroupKey)
                {
                    state.Settled = true;
                }
                else
                {
                    RefreshPeerContextsLocked(state, anchor);
                    long now = Environment.TickCount64;
                    byte relayMask = ComputeRelayMaskLocked(state);
                    bool missingOnlineRelay = HasOnlineMemberMissingRelayOrDirectLocked(state, relayMask);

                    if (missingOnlineRelay && state.GraceExtensions < MaxMissingMemberGraceExtensions)
                    {
                        // 110CN N2381 (0x145216f80) checks BOTH (relayMask & (1<<mySlot)) and (relayMask & (1<<peerSlot)).
                        // Broadcasting a partial relayMask while a slower member has not yet started C2115 / :11003
                        // sentences that peer to State=3 (FAIL) & Route=-1 and permanently halts its C2115 probing.
                        state.GraceExtensions++;
                        state.LastActivityTicks = now;
                        nextTimer = new CancellationTokenSource();
                        state.TimerCts = nextTimer;
                        nextDelay = _settleDelay;
                    }
                    else if (!missingOnlineRelay
                        && !state.LateProbeWindowGranted
                        && state.LastMemberFirstReportTicks > state.CreatedTicks
                        && now - state.LastMemberFirstReportTicks < Math.Max(1L, (long)_settleDelay.TotalMilliseconds / 2))
                    {
                        // A late member just started probing right before the window expired (e.g. 2ms left);
                        // grant one short probe window so bidirectional UDP can still finish cleanly.
                        state.LateProbeWindowGranted = true;
                        state.LastActivityTicks = now;
                        nextTimer = new CancellationTokenSource();
                        state.TimerCts = nextTimer;
                        nextDelay = TimeSpan.FromMilliseconds(Math.Max(20, (long)_settleDelay.TotalMilliseconds / 2));
                    }
                    else
                    {
                        state.Settled = true;
                        state.LastBroadcastRelayMask = relayMask;
                        state.LastActivityTicks = now;
                        RecordTimeoutDirectFailuresLocked(state, anchor);
                        QueueFinishBroadcastLocked(state, relayMask, onlyTargetSession: null, outgoing, skipUnstartedMissingRelay: true);

                        settledNow = true;
                        logRelayMask = relayMask;
                        logDirectPairs = CountMutualDirectPairsLocked(state);
                        logElapsedMs = now - state.CreatedTicks;
                    }
                }
            }
        }

        if (ownsTimer)
            timerCts.Dispose();

        if (nextTimer is not null)
        {
            _ = SettleAfterDelayAsync(state, nextTimer, nextDelay);
            return;
        }

        if (!settledNow)
            return;

        logger?.LogInformation(
            "Client110PartyConnectArbitrated Group={Group} Reason=TimeoutFallback Members={Members} DirectPairs={DirectPairs} RelayMask=0x{RelayMask:X2} ElapsedMs={ElapsedMs}",
            state.GroupKey, state.Members.Length, logDirectPairs, logRelayMask, logElapsedMs);

        await DispatchOutgoingAsync(outgoing).ConfigureAwait(false);
    }

    private bool TryResolveGroup(RouteContext context, out PartyConnectGroup group, out byte senderSlot)
    {
        if (context.ChannelId == Client110BakalRaidPackets.ChannelId
            && bakalRaid is not null
            && bakalRaid.TryGetActivePartyConnectGroup(context.Session.Id, out string bakalKey, out var bakalMembers))
        {
            var members = bakalMembers
                .Select(m =>
                {
                    var peerCtx = m.SessionId == context.Session.Id ? context : context.OnlinePeer(m.SessionId);
                    long peerVer = peerCtx?.Session.Snapshot.Get<LocalPartyPeerState>()?.Version ?? 0;
                    return new PartyConnectMember(m.SessionId, m.Slot, peerVer);
                })
                .ToArray();
            foreach (var m in members)
            {
                if (m.SessionId == context.Session.Id)
                {
                    string peerVerSig = string.Join(',', members.Select(x => $"{x.Slot}:{x.PeerVersion}"));
                    group = new PartyConnectGroup($"{bakalKey}|pv:{peerVerSig}", members);
                    senderSlot = m.Slot;
                    return true;
                }
            }
        }

        if (raids is not null
            && raids.TryGetIdentity(context.Session.Id, out var raidIdentity)
            && raids.FindParty(raidIdentity) is { } raidParty
            && raidParty.Members.Length >= 2)
        {
            var members = raidParty.Members
                .Where(m => m.Slot < Client110PartyPackets.ConnectSlotCapacity)
                .OrderBy(m => m.Slot)
                .Select(m => new PartyConnectMember(
                    m.Identity.Session.Id,
                    m.Slot,
                    m.Identity.Session.Snapshot.Get<LocalPartyPeerState>()?.Version ?? 0))
                .ToArray();
            if (members.Length >= 2)
            {
                foreach (var m in members)
                {
                    if (m.SessionId == context.Session.Id)
                    {
                        string memberSig = string.Join(',', members.Select(x => $"{x.Slot}:{x.SessionId:N}:{x.PeerVersion}"));
                        group = new PartyConnectGroup($"raid:{raidParty.RaidId:N}:p{raidParty.PartyId:N}:v{raidParty.Version}:{memberSig}", members);
                        senderSlot = m.Slot;
                        return true;
                    }
                }
            }
        }

        if (parties is not null)
        {
            var identity = LocalPartyModule.CaptureScope(context.Session, context.ChannelId, ready: false);
            var roster = identity is null ? null : parties.For(identity);
            if (roster is not null && roster.Members.Length >= 2)
            {
                var members = roster.Members
                    .Where(m => m.Slot < Client110PartyPackets.ConnectSlotCapacity)
                    .OrderBy(m => m.Slot)
                    .Select(m => new PartyConnectMember(
                        m.Identity.Session.Id,
                        m.Slot,
                        m.Identity.Session.Snapshot.Get<LocalPartyPeerState>()?.Version ?? 0))
                    .ToArray();
                if (members.Length >= 2)
                {
                    foreach (var m in members)
                    {
                        if (m.SessionId == context.Session.Id)
                        {
                            string memberSig = string.Join(',', members.Select(x => $"{x.Slot}:{x.SessionId:N}:{x.PeerVersion}"));
                            group = new PartyConnectGroup($"party:{roster.Generation:N}:{memberSig}", members);
                            senderSlot = m.Slot;
                            return true;
                        }
                    }
                }
            }
        }

        group = default;
        senderSlot = 0;
        return false;
    }

    private static void RefreshPeerContextsLocked(ArbitrationState state, RouteContext anchor)
    {
        foreach (var member in state.Members)
        {
            RouteContext? live = member.SessionId == anchor.Session.Id ? anchor : anchor.OnlinePeer(member.SessionId);
            if (live is not null)
                state.PeerContexts[member.SessionId] = live;
        }
    }

    private static RouteContext? FindActiveAnchorLocked(ArbitrationState state)
    {
        foreach (var member in state.Members)
        {
            if (state.PeerContexts.TryGetValue(member.SessionId, out var ctx) && ctx.Session.Snapshot.Active)
                return ctx;
        }
        return null;
    }

    private static byte ComputeRelayMaskLocked(ArbitrationState state)
    {
        byte mask = 0;
        foreach (var member in state.Members)
        {
            byte bit = (byte)(1 << member.Slot);
            if (state.PeerContexts.TryGetValue(member.SessionId, out var ctx) && ctx.Session.Snapshot.Active)
            {
                if (ctx.IsNativePartyTcpRegistered is { } liveCheck)
                {
                    // Live :11003 registration is authoritative so a disconnected TCP relay socket
                    // is never advertised as a black-hole relay bit in N2381.
                    if (liveCheck())
                        mask |= bit;
                    continue;
                }
                if ((state.ReportedRelayMask & bit) != 0)
                    mask |= bit;
            }
        }
        return mask;
    }

    private static void RecordTimeoutDirectFailuresLocked(ArbitrationState state, RouteContext anchor)
    {
        var routes = anchor.PeerRoutes;
        if (routes is null) return;
        // A roster refresh or a second timeout in the same raid is not a new sample.
        int end = state.GroupKey.IndexOf(':', state.GroupKey.IndexOf(':') + 1);
        string round = end < 0 ? state.GroupKey : state.GroupKey[..end];
        var members = state.Members;
        for (int i = 0; i < members.Length; i++)
        {
            for (int j = i + 1; j < members.Length; j++)
            {
                var mA = members[i];
                var mB = members[j];
                if ((state.ObservedDirect[mA.Slot, mB.Slot] & state.ObservedDirect[mB.Slot, mA.Slot]) != 0)
                    continue;
                if (!routes.WasPublicDirectCandidate(mA.SessionId, mB.SessionId))
                    continue;
                if (!state.PeerContexts.TryGetValue(mA.SessionId, out var ctxA) || !ctxA.Session.Snapshot.Active)
                    continue;
                if (!state.PeerContexts.TryGetValue(mB.SessionId, out var ctxB) || !ctxB.Session.Snapshot.Active)
                    continue;
                string? accA = !string.IsNullOrWhiteSpace(ctxA.AuthenticatedAccount)
                    ? ctxA.AuthenticatedAccount
                    : ctxA.Session.Snapshot.Get<LocalAccountSnapshot>()?.Account;
                string? accB = !string.IsNullOrWhiteSpace(ctxB.AuthenticatedAccount)
                    ? ctxB.AuthenticatedAccount
                    : ctxB.Session.Snapshot.Get<LocalAccountSnapshot>()?.Account;
                if ((state.StartedMemberMask & (1 << mA.Slot)) != 0 &&
                    (state.StartedMemberMask & (1 << mB.Slot)) != 0)
                    routes.FailureMemory.RecordPairDirectFailure(accA, accB, round);
            }
        }
    }

    private static bool AreAllPairsBidirectionalDirectLocked(ArbitrationState state)
    {
        var members = state.Members;
        for (int i = 0; i < members.Length; i++)
        {
            for (int j = i + 1; j < members.Length; j++)
            {
                byte a = members[i].Slot;
                byte b = members[j].Slot;
                if ((state.ObservedDirect[a, b] & state.ObservedDirect[b, a]) == 0)
                    return false;
            }
        }
        return members.Length >= 2;
    }

    private static int CountMutualDirectPairsLocked(ArbitrationState state)
    {
        int count = 0;
        var members = state.Members;
        for (int i = 0; i < members.Length; i++)
        {
            for (int j = i + 1; j < members.Length; j++)
            {
                byte a = members[i].Slot;
                byte b = members[j].Slot;
                if ((state.ObservedDirect[a, b] & state.ObservedDirect[b, a]) != 0)
                    count++;
            }
        }
        return count;
    }

    private static void QueueDirectReadyLocked(
        ArbitrationState state,
        byte recipientSlot,
        byte peerSlot,
        byte directMask,
        List<OutgoingNotice> outgoing)
    {
        if (!TryFindRecipientContextLocked(state, recipientSlot, out var target))
            return;
        byte[] body = Client110PartyPackets.ConnectDirectReadyNotice110(peerSlot, directMask);
        outgoing.Add(new OutgoingNotice(target, EncodeNotice(Client110PartyPackets.ConnectDirectReadyNoticeOpcode, body)));
    }

    private static bool HasOnlineMemberMissingRelayOrDirectLocked(ArbitrationState state, byte relayMask)
    {
        var members = state.Members;
        for (int i = 0; i < members.Length; i++)
        {
            var member = members[i];
            if (!state.PeerContexts.TryGetValue(member.SessionId, out var ctx) || !ctx.Session.Snapshot.Active)
                continue;

            byte bit = (byte)(1 << member.Slot);
            // 即使该成员已完成 :11003 TCP 中继注册（relayMask 对应位已置 1），只要尚未发来任何 C2115
            // （例如刚退图回营切城中），仍处于未启动探测态，须在宽限次数内等待其启动，避免误判为 UDP 全不通而锁死 TCP 中继。
            if ((state.StartedMemberMask & bit) == 0)
                return true;
            if ((relayMask & bit) != 0)
                continue;

            bool allOtherOnlineDirect = true;
            for (int j = 0; j < members.Length; j++)
            {
                if (i == j)
                    continue;
                var other = members[j];
                if (!state.PeerContexts.TryGetValue(other.SessionId, out var otherCtx) || !otherCtx.Session.Snapshot.Active)
                    continue;
                if ((state.ObservedDirect[member.Slot, other.Slot] & state.ObservedDirect[other.Slot, member.Slot]) == 0)
                {
                    allOtherOnlineDirect = false;
                    break;
                }
            }

            if (!allOtherOnlineDirect)
                return true;
        }
        return false;
    }

    private static void QueueFinishBroadcastLocked(
        ArbitrationState state,
        byte relayMask,
        Guid? onlyTargetSession,
        List<OutgoingNotice> outgoing,
        bool skipUnstartedMissingRelay = false)
    {
        Span<Client110PartyConnectSlotDecision> decisions = stackalloc Client110PartyConnectSlotDecision[Client110PartyPackets.ConnectSlotCapacity];
        foreach (var recipient in state.Members)
        {
            if (onlyTargetSession is { } filter && recipient.SessionId != filter)
                continue;
            if (!state.PeerContexts.TryGetValue(recipient.SessionId, out var target) || !target.Session.Snapshot.Active)
                continue;

            if (skipUnstartedMissingRelay)
            {
                byte selfBit = (byte)(1 << recipient.Slot);
                // DNF.exe 0x145216f80 sentences a recipient to State=3 (FAIL) & halts further C2115 probing
                // whenever N2381 arrives with selfBit==0 and no direct edge. Skip sending a self-bit=0 N2381
                // regardless of whether Start already arrived, preserving LateRelayCompensation once :11003 connects.
                if ((relayMask & selfBit) == 0 && !HasAnyMutualDirectLocked(state, recipient.Slot))
                    continue;
            }

            decisions.Clear();
            foreach (var other in state.Members)
            {
                if (other.Slot == recipient.Slot)
                    continue;
                byte mutual = (byte)(state.ObservedDirect[recipient.Slot, other.Slot] & state.ObservedDirect[other.Slot, recipient.Slot]);
                decisions[other.Slot] = mutual != 0
                    ? new Client110PartyConnectSlotDecision(mutual, 1)
                    : new Client110PartyConnectSlotDecision(0, 0);
            }

            byte[] body = Client110PartyPackets.ConnectFinishNotice110(relayMask, decisions);
            outgoing.Add(new OutgoingNotice(target, EncodeNotice(Client110PartyPackets.ConnectFinishNoticeOpcode, body)));
        }
    }

    private static bool TryFindRecipientContextLocked(ArbitrationState state, byte slot, out RouteContext target)
    {
        foreach (var member in state.Members)
        {
            if (member.Slot == slot
                && state.PeerContexts.TryGetValue(member.SessionId, out var ctx)
                && ctx.Session.Snapshot.Active)
            {
                target = ctx;
                return true;
            }
        }
        target = null!;
        return false;
    }

    private static CancellationTokenSource? DetachTimerLocked(ArbitrationState state)
    {
        var cts = state.TimerCts;
        state.TimerCts = null;
        return cts;
    }

    private ArbitrationState CreateArbitrationStateWithCarriedDirect(PartyConnectGroup group)
    {
        var created = new ArbitrationState(group.Key, group.Members);
        string? scopePrefix = ExtractGroupScopePrefix(group.Key);
        if (string.IsNullOrEmpty(scopePrefix) || group.Members.Length < 2)
            return created;

        // 当分队仅单人掉线重连更换 SessionId 时，未断线老成员对之间在客户端侧已连通且不再重发 C2115；
        // 从同分队前缀的旧仲裁态继承这些仍在线老成员对已确认的双向直连边，避免 1.5s 后误判 TimeoutFallback 踢进 TCP 中继。
        foreach (var kvp in _states)
        {
            if (!kvp.Key.StartsWith(scopePrefix, StringComparison.Ordinal) || kvp.Key == group.Key)
                continue;
            var prev = kvp.Value;
            lock (prev.Sync)
            {
                for (int i = 0; i < group.Members.Length; i++)
                {
                    for (int j = i + 1; j < group.Members.Length; j++)
                    {
                        var mA = group.Members[i];
                        var mB = group.Members[j];
                        if (!TryFindPrevSlotLocked(prev.Members, mA.SessionId, mA.PeerVersion, out byte prevSlotA)
                            || !TryFindPrevSlotLocked(prev.Members, mB.SessionId, mB.PeerVersion, out byte prevSlotB))
                        {
                            continue;
                        }
                        byte mutual = (byte)(prev.ObservedDirect[prevSlotA, prevSlotB] & prev.ObservedDirect[prevSlotB, prevSlotA]);
                        if (mutual != 0)
                        {
                            created.ObservedDirect[mA.Slot, mB.Slot] |= mutual;
                            created.ObservedDirect[mB.Slot, mA.Slot] |= mutual;
                            created.NotifiedDirect[mA.Slot, mB.Slot] |= mutual;
                            created.NotifiedDirect[mB.Slot, mA.Slot] |= mutual;
                        }
                    }
                }
            }
        }
        return created;
    }

    private static string? ExtractGroupScopePrefix(string groupKey)
    {
        if (groupKey.StartsWith("bakal:", StringComparison.Ordinal))
        {
            // bakal:{wireRaidId}:{partyIndex}:{memberSig}
            int first = groupKey.IndexOf(':');
            int second = first >= 0 ? groupKey.IndexOf(':', first + 1) : -1;
            int third = second >= 0 ? groupKey.IndexOf(':', second + 1) : -1;
            return third > 0 ? groupKey[..(third + 1)] : null;
        }
        if (groupKey.StartsWith("party:", StringComparison.Ordinal))
        {
            // party:{generation}:{memberSig}
            int first = groupKey.IndexOf(':');
            int second = first >= 0 ? groupKey.IndexOf(':', first + 1) : -1;
            return second > 0 ? groupKey[..(second + 1)] : null;
        }
        return null;
    }

    private static bool TryFindPrevSlotLocked(PartyConnectMember[] members, Guid sessionId, long peerVersion, out byte slot)
    {
        for (int i = 0; i < members.Length; i++)
        {
            if (members[i].SessionId == sessionId && members[i].PeerVersion == peerVersion)
            {
                slot = members[i].Slot;
                return true;
            }
        }
        slot = 0;
        return false;
    }

    private static bool HasAnyMutualDirectLocked(ArbitrationState state, byte slot)
    {
        foreach (var other in state.Members)
        {
            if (other.Slot == slot) continue;
            if ((state.ObservedDirect[slot, other.Slot] & state.ObservedDirect[other.Slot, slot]) != 0)
                return true;
        }
        return false;
    }

    private static bool HasSlot(PartyConnectMember[] members, byte slot)
    {
        for (int i = 0; i < members.Length; i++)
        {
            if (members[i].Slot == slot)
                return true;
        }
        return false;
    }

    private static byte[] EncodeNotice(ushort opcode, byte[] body)
        => PacketCodec.EncodeGame(PacketDirection.ServerToClient, 0, opcode, 0, body);

    private static async Task DispatchOutgoingAsync(List<OutgoingNotice> outgoing)
    {
        foreach (var item in outgoing)
        {
            var target = item.Target;
            if (!target.Session.Snapshot.Active)
                continue;
            if (target.TrySendBatch is { } queue)
            {
                queue([item.Frame], () => target.Session.Snapshot.Active);
                continue;
            }
            try
            {
                await target.SendAsync(item.Frame, CancellationToken.None).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
        }
    }

    private void MaybeSweepStaleStates(long now)
    {
        long previous = Volatile.Read(ref _lastSweepTicks);
        if (now - previous < 30_000)
            return;
        if (Interlocked.CompareExchange(ref _lastSweepTicks, now, previous) != previous)
            return;

        foreach (var kvp in _states)
        {
            long last = Volatile.Read(ref kvp.Value.LastActivityTicks);
            if (now - last > StaleEntryLifetimeMs && _states.TryRemove(kvp.Key, out var removed))
            {
                CancellationTokenSource? cts;
                lock (removed.Sync)
                {
                    cts = DetachTimerLocked(removed);
                }
                if (cts is not null)
                {
                    try { cts.Cancel(); }
                    catch (ObjectDisposedException) { }
                    cts.Dispose();
                }
            }
        }
    }
}
