using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;

namespace Serve100.Host;

public readonly record struct LocalPartyRelayMember(Guid SessionId, IPAddress Address, uint NetworkKey,
    ushort SourcePort = 0, uint Mtu = 1500, bool RequireSourcePort = false, IPAddress? SecondaryAddress = null);

// Each client sends to and receives from its own dedicated leg port. In particular, a NAT mapping
// learned on one leg is never reused for a different peer of the same client.
public sealed class LocalPartyUdpRelay : IAsyncDisposable
{
    public const int MaximumPorts = 1024;
    private const int MaximumDatagram = 65507; // IPv4 maximum UDP payload, including loopback.
    private const int DefaultReceiveBufferBytes = 8192;
    private const int PacketsPerSecond = 1024;
    private const int BytesPerSecond = 512 * 1024;
    private const int SocketBufferBytes = 256 * 1024;
    private const int RelockBudget = 3;
    private const long RelockWindowMs = 60_000;
    private const int OccupancyAlarmPercent = 70;
    private const int OccupancyRearmPercent = 60;
    private const int SioUdpConnReset = unchecked((int)0x9800000C);
    private static readonly TimeSpan DefaultPortRoamingIdle = TimeSpan.FromSeconds(2);

    private readonly object _gate;
    private readonly LocalPartyRelaySourceDirectory? _sources;
    private readonly ILogger? _logger;
    private readonly TimeSpan _portRoamingIdle;
    private readonly Dictionary<(Guid Party, Guid Low, Guid High), Pair> _pairs = [];
    private readonly HashSet<Task> _workers = [];
    private readonly HashSet<int> _ports = [];
    private readonly IPAddress _bindAddress;
    private readonly int _firstPort, _portCount;
    private int _nextOffset;
    private bool _occupancyAlarmed;
    private Task? _shutdown;

    public int ActivePortCount
    {
        get { lock (_gate) return _ports.Count; }
    }

    private sealed class Leg(LocalPartyRelayMember member, Socket socket)
    {
        public LocalPartyRelayMember Member { get; private set; } = member;
        public Socket Socket { get; } = socket;
        public ushort Port { get; } = checked((ushort)((IPEndPoint)socket.LocalEndPoint!).Port);
        public IPEndPoint? Learned;
        public bool LearnedViaPrimary;
        public long LastReceivedTimestamp;
        public readonly DirectionWatch Flow=new();
        private long _window = Stopwatch.GetTimestamp();
        private long _lastRateLimitLog;
        private int _packets, _bytes;
        private long _relock0, _relock1, _relock2;

        public void Update(LocalPartyRelayMember member)
        {
            if (Member.SourcePort != member.SourcePort
                || !Equals(Member.SecondaryAddress, member.SecondaryAddress)
                || (member.RequireSourcePort && Learned != null && Learned.Port != member.SourcePort))
            {
                Learned = null;
                LearnedViaPrimary = false;
                LastReceivedTimestamp = 0;
                Flow.Reset();
            }
            Member = member;
        }

        public bool SameIdentity(LocalPartyRelayMember member) =>
            Member.SessionId == member.SessionId && Member.Address.Equals(member.Address) && Member.NetworkKey == member.NetworkKey;

        public bool TryConsumeRelockBudget(long nowMs)
        {
            // Keep a 3-slot sliding window of relock timestamps (60s window).
            if (_relock0 == 0 || nowMs - _relock0 >= RelockWindowMs)
            {
                _relock0 = nowMs;
                return true;
            }
            if (_relock1 == 0 || nowMs - _relock1 >= RelockWindowMs)
            {
                _relock1 = nowMs;
                return true;
            }
            if (_relock2 == 0 || nowMs - _relock2 >= RelockWindowMs)
            {
                _relock2 = nowMs;
                return true;
            }
            return false;
        }

        public bool Admit(int bytes, out bool shouldLogLimit)
        {
            shouldLogLimit = false;
            long now = Stopwatch.GetTimestamp();
            if (Stopwatch.GetElapsedTime(_window, now) >= TimeSpan.FromSeconds(1))
            {
                _window = now;
                _packets = _bytes = 0;
            }
            if (_packets >= PacketsPerSecond || _bytes + bytes > BytesPerSecond)
            {
                if (_lastRateLimitLog == 0 || Stopwatch.GetElapsedTime(_lastRateLimitLog, now) >= TimeSpan.FromSeconds(30))
                {
                    _lastRateLimitLog = now;
                    shouldLogLimit = true;
                }
                return false;
            }
            _packets++;
            _bytes += bytes;
            return true;
        }
    }

    // Only admitted traffic counts. A loading pause, an idle lobby or initial
    // NAT learning must not look like an established peer that stopped sending.
    internal sealed class DirectionWatch
    {
        private long _start, _last;
        private int _count;
        public void Reset() { _start=_last=0; _count=0; }
        public void Observe(long now)
        {
            if(_last==0 || now-_last>2*Stopwatch.Frequency) { _start=now; _count=0; }
            _last=now;
            if(_count<16)_count++;
        }
        public bool MissingReverse(long now,DirectionWatch other) =>
            _count>=16 && other._last!=0 && now-_last<=2*Stopwatch.Frequency
            && now-Math.Max(_start,other._last)>=8*Stopwatch.Frequency;
    }

    internal bool NeedsRaidRefresh(Guid party, Guid session, Guid peer)
    {
        var key=session.CompareTo(peer)<0?(party,session,peer):(party,peer,session);
        Pair? pair;
        lock(_gate) if(!_pairs.TryGetValue(key,out pair))return false;
        lock(pair.Sync)
        {
            if(pair.Closed)return false;
            long now=Stopwatch.GetTimestamp();
            return pair.First.Flow.MissingReverse(now,pair.Second.Flow)
                ||pair.Second.Flow.MissingReverse(now,pair.First.Flow);
        }
    }

    private sealed class Pair((Guid, Guid, Guid) key, Leg first, Leg second, Func<bool> current)
    {
        public object Sync { get; } = new();
        public (Guid, Guid, Guid) Key { get; } = key;
        public Leg First { get; } = first;
        public Leg Second { get; } = second;
        public Func<bool> Current { get; set; } = current;
        public bool Closed;
    }

    // A zero base uses OS-assigned ports under the same socket budget as a fixed range.
    public LocalPartyUdpRelay(IPAddress bindAddress, int firstPort, int portCount, LocalPartyRelaySourceDirectory? sources = null,
        ILogger? logger = null, TimeSpan? portRoamingIdle = null)
    {
        ArgumentNullException.ThrowIfNull(bindAddress);
        if (bindAddress.AddressFamily != AddressFamily.InterNetwork) throw new ArgumentException("IPv4 required", nameof(bindAddress));
        if (portCount is < 2 or > MaximumPorts) throw new ArgumentOutOfRangeException(nameof(portCount));
        if (firstPort < 0 || firstPort > 65536 - portCount) throw new ArgumentOutOfRangeException(nameof(firstPort));
        _bindAddress = bindAddress;
        _firstPort = firstPort;
        _portCount = portCount;
        _nextOffset = RandomNumberGenerator.GetInt32(portCount);
        _sources = sources;
        _logger = logger;
        _portRoamingIdle = portRoamingIdle ?? DefaultPortRoamingIdle;
        _gate = sources?.Gate ?? new();
    }

    // isCurrent verifies authenticated member identities and the current party. It is
    // called from both request and UDP receive threads, and must never call into the relay.
    public bool TryGetPorts(Guid partyId, LocalPartyRelayMember first, LocalPartyRelayMember second,
        Func<bool> isCurrent, out ushort firstPort, out ushort secondPort)
    {
        ArgumentNullException.ThrowIfNull(isCurrent);
        firstPort = secondPort = 0;
        if (partyId == Guid.Empty || !Valid(first) || !Valid(second) ||
            first.SessionId == second.SessionId || first.NetworkKey == second.NetworkKey) return false;
        if (_sources == null && first.Address.Equals(second.Address) &&
            (first.SourcePort == 0 || second.SourcePort == 0 || first.SourcePort == second.SourcePort)) return false;
        var key = first.SessionId.CompareTo(second.SessionId) < 0
            ? (partyId, first.SessionId, second.SessionId) : (partyId, second.SessionId, first.SessionId);
        lock (_gate)
        {
            if (_shutdown != null || !isCurrent()) return false;
            if (_pairs.TryGetValue(key, out var existing))
            {
                var forward = existing.First.Member.SessionId == first.SessionId;
                Leg owner = forward ? existing.First : existing.Second;
                Leg peer = forward ? existing.Second : existing.First;
                if (owner.SameIdentity(first) && peer.SameIdentity(second) && existing.Current())
                {
                    lock (existing.Sync)
                    {
                        owner.Update(first);
                        peer.Update(second);
                        existing.Current = isCurrent;
                    }
                    firstPort = owner.Port;
                    secondPort = peer.Port;
                    return true;
                }
                Retire(existing);
            }
            if (_sources != null && (!_sources.CanAllocate(first) || !_sources.CanAllocate(second))) return false;
            _workers.RemoveWhere(t => t.IsCompleted);
            // Retired sockets can still be unwinding an outstanding receive on another thread.
            if (_ports.Count + 2 > _portCount || _workers.Count + 2 > 2 * _portCount) return false;
            var firstLeg = Bind(first);
            if (firstLeg is null) return false;
            Leg? secondLeg = null;
            try { secondLeg = Bind(second); }
            finally { if (secondLeg is null) Close(firstLeg); }
            if (secondLeg is null) return false;

            var pair = new Pair(key, firstLeg, secondLeg, isCurrent);
            _pairs.Add(key, pair);
            _workers.Add(Receive(pair, firstLeg, secondLeg));
            _workers.Add(Receive(pair, secondLeg, firstLeg));
            CheckOccupancyLocked();
            firstPort = firstLeg.Port;
            secondPort = secondLeg.Port;
            return true;
        }
    }

    private static bool Valid(LocalPartyRelayMember member)
    {
        if (member.SessionId == Guid.Empty || member.NetworkKey == 0 || member.Mtu is < 68 or > MaximumDatagram ||
            (member.RequireSourcePort && member.SourcePort == 0) ||
            member.Address?.AddressFamily != AddressFamily.InterNetwork) return false;
        byte firstOctet = member.Address.GetAddressBytes()[0];
        return firstOctet is > 0 and < 224;
    }

    private Leg? Bind(LocalPartyRelayMember member)
    {
        for (int attempt = 0; attempt < _portCount; attempt++)
        {
            int port = _firstPort == 0 ? 0 : _firstPort + _nextOffset;
            _nextOffset = (_nextOffset + 1) % _portCount;
            if (_ports.Contains(port)) continue;
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                socket.ExclusiveAddressUse = true;
                socket.Blocking = false;
                DisableWindowsConnectionReset(socket);
                try
                {
                    socket.ReceiveBufferSize = SocketBufferBytes;
                    socket.SendBufferSize = SocketBufferBytes;
                }
                catch (SocketException) { /* Keep OS default buffer budget when constrained. */ }
                socket.Bind(new IPEndPoint(_bindAddress, port));
                var leg = new Leg(member, socket);
                _ports.Add(leg.Port);
                return leg;
            }
            catch (SocketException e) when (e.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
            {
                socket.Dispose();
                if (_firstPort == 0) return null;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
        return null;
    }

    private async Task Receive(Pair pair, Leg owner, Leg peer)
    {
        await Task.Yield();
        int initialSize = owner.Member.Mtu > DefaultReceiveBufferBytes || peer.Member.Mtu > DefaultReceiveBufferBytes
            ? MaximumDatagram
            : DefaultReceiveBufferBytes;
        var buffer = new byte[initialSize];
        var any = new IPEndPoint(IPAddress.Any, 0);
        long lastDelayLog = 0, lastSilentLog = 0;
        try
        {
            while (true)
            {
                // Grow buffer only if a later C2 negotiated MTU beyond the default 8KB fast buffer.
                uint neededMtu = Math.Max(owner.Member.Mtu, peer.Member.Mtu);
                if (neededMtu > (uint)buffer.Length && buffer.Length < MaximumDatagram)
                    buffer = new byte[MaximumDatagram];

                SocketReceiveFromResult received;
                try { received = await owner.Socket.ReceiveFromAsync(buffer.AsMemory(), SocketFlags.None, any); }
                catch (SocketException e) when (e.SocketErrorCode is SocketError.MessageSize or SocketError.ConnectionReset or SocketError.ConnectionRefused)
                { continue; }
                long receivedAt = Environment.TickCount64;
                int count = received.ReceivedBytes;
                var source = (IPEndPoint)received.RemoteEndPoint;
                if (count == 0) continue;

                LocalPartyRelayMember ownerMember;
                LocalPartyRelayMember peerMember;
                IPEndPoint? prevLearned;
                Func<bool> currentCheck;
                bool isPrimary;
                lock (pair.Sync)
                {
                    if (pair.Closed) return;
                    ownerMember = owner.Member;
                    peerMember = peer.Member;
                    if (count > ownerMember.Mtu || count > peerMember.Mtu) continue;
                    isPrimary = source.Address.Equals(ownerMember.Address);
                    bool isSecondary = !isPrimary
                        && ownerMember.SecondaryAddress is not null
                        && source.Address.Equals(ownerMember.SecondaryAddress);
                    if (!isPrimary && !isSecondary) continue;
                    prevLearned = owner.Learned;
                    currentCheck = pair.Current;
                }

                // Hot-path zero global lock: only touch _sources when RequireSourcePort is explicitly active,
                // or enforce same-IP port discrimination in standalone (no-directory) mode.
                if (!ValidPort(ownerMember, peerMember, source.Port)) continue;
                bool prevLearnedValid = prevLearned != null && ValidPort(ownerMember, peerMember, prevLearned.Port);
                if (!currentCheck())
                {
                    lock (_gate) Retire(pair);
                    return;
                }

                IPEndPoint? targetDestination = null;
                bool shouldLogLimit = false;
                bool relearned = false;
                bool relockLimited = false;
                long silentMs = 0;
                IPEndPoint? oldLearned = null;
                lock (pair.Sync)
                {
                    if (pair.Closed) return;
                    long now = Stopwatch.GetTimestamp();
                    if (owner.Learned != null && !owner.Learned.Equals(source) && prevLearnedValid && owner.Learned.Equals(prevLearned))
                    {
                        // Primary authenticated TCP IP immediately supersedes a secondary STUN-source mapping without
                        // spending relock budget, preventing hijack while supporting multi-homing/accelerators.
                        bool primarySupersedesSecondary = isPrimary && !owner.LearnedViaPrimary;
                        if (!primarySupersedesSecondary)
                        {
                            if (owner.LastReceivedTimestamp == 0 || Stopwatch.GetElapsedTime(owner.LastReceivedTimestamp, now) < _portRoamingIdle)
                                continue;
                            if (!owner.TryConsumeRelockBudget(Environment.TickCount64))
                            {
                                relockLimited = true;
                                oldLearned = owner.Learned;
                                goto AfterPairLock;
                            }
                        }
                        relearned = true;
                        oldLearned = owner.Learned;
                    }
                    if (!owner.Admit(count, out shouldLogLimit))
                    {
                        if (shouldLogLimit)
                            _logger?.LogWarning("PartyUdpRelayRateLimited Session={Session} LegPort={Port} Remote={Remote}",
                                ownerMember.SessionId, owner.Port, source);
                        continue;
                    }
                    owner.Learned = source;
                    owner.LearnedViaPrimary = isPrimary;
                    owner.LastReceivedTimestamp = now;
                    owner.Flow.Observe(now);
                    if ((lastSilentLog==0 || now-lastSilentLog>=30*Stopwatch.Frequency)
                        && owner.Flow.MissingReverse(now,peer.Flow))
                    {
                        lastSilentLog=now;
                        silentMs=(long)Stopwatch.GetElapsedTime(peer.LastReceivedTimestamp,now).TotalMilliseconds;
                    }
                    targetDestination = peer.Learned;
                    peerMember = peer.Member;
                    ownerMember = owner.Member;
                }

            AfterPairLock:
                if (relockLimited)
                {
                    _logger?.LogWarning("PartyUdpRelayRelockLimited Session={Session} LegPort={Port} Old={Old} Rejected={New}",
                        ownerMember.SessionId, owner.Port, oldLearned, source);
                    continue;
                }
                if (relearned)
                    _logger?.LogInformation("PartyUdpRelayPortRelearned Session={Session} LegPort={Port} Old={Old} New={New} Primary={Primary}",
                        ownerMember.SessionId, owner.Port, oldLearned, source, isPrimary);
                if (silentMs>0)
                    _logger?.LogWarning("PartyUdpRelayOneWay ActivePort={ActivePort} SilentPort={SilentPort} SilentMs={SilentMs}",
                        owner.Port,peer.Port,silentMs);
                if (targetDestination == null || !ValidPort(peerMember, ownerMember, targetDestination.Port)) continue;
                // Nonblocking UDP send runs outside both _gate and pair.Sync to avoid cross-party head-of-line lock contention.
                try { peer.Socket.SendTo(buffer, 0, count, SocketFlags.None, targetDestination); }
                catch (SocketException) { /* Datagram delivery is best effort. */ }
                catch (ObjectDisposedException) { return; }
                long finishedAt = Environment.TickCount64;
                if (finishedAt - receivedAt >= 100 && (lastDelayLog == 0 || finishedAt - lastDelayLog >= 5000))
                {
                    lastDelayLog = finishedAt;
                    _logger?.LogWarning("PartyUdpRelayDelay ProcessingMs={ProcessingMs} LegPort={Port}",
                        finishedAt - receivedAt, owner.Port);
                }
            }
        }
        catch (ObjectDisposedException) { }
        catch (SocketException) { }
        finally { lock (_gate) Retire(pair); }
    }

    private bool ValidPort(LocalPartyRelayMember owner, LocalPartyRelayMember peer, int port)
    {
        if (port is < 1 or > 65535) return false;
        if (_sources != null)
            return !owner.RequireSourcePort || _sources.Validate(owner, port);
        return (!owner.RequireSourcePort && !owner.Address.Equals(peer.Address)) ||
            port == owner.SourcePort;
    }

    private void CheckOccupancyLocked()
    {
        int used = _ports.Count;
        int percent = used * 100 / _portCount;
        if (!_occupancyAlarmed && percent >= OccupancyAlarmPercent)
        {
            _occupancyAlarmed = true;
            _logger?.LogWarning("PartyUdpRelayPortPoolHigh Used={Used} Capacity={Capacity} Percent={Percent}%",
                used, _portCount, percent);
        }
        else if (_occupancyAlarmed && percent < OccupancyRearmPercent)
        {
            _occupancyAlarmed = false;
        }
    }

    public void ResetLearnedPort(Guid sessionId)
    {
        lock (_gate)
        {
            foreach (var pair in _pairs.Values)
            {
                lock (pair.Sync)
                {
                    if (pair.First.Member.SessionId == sessionId) { pair.First.Learned = null; pair.First.LearnedViaPrimary = false; pair.First.LastReceivedTimestamp = 0; pair.First.Flow.Reset(); }
                    if (pair.Second.Member.SessionId == sessionId) { pair.Second.Learned = null; pair.Second.LearnedViaPrimary = false; pair.Second.LastReceivedTimestamp = 0; pair.Second.Flow.Reset(); }
                }
            }
        }
    }

    public void RetireSession(Guid sessionId)
    {
        lock (_gate)
            foreach (var pair in _pairs.Values.Where(p => p.First.Member.SessionId == sessionId ||
                p.Second.Member.SessionId == sessionId).ToArray()) Retire(pair);
    }

    public void RetireStale()
    {
        lock (_gate)
            foreach (var pair in _pairs.Values.Where(p => !p.Current()).ToArray()) Retire(pair);
    }

    private void Retire(Pair pair)
    {
        lock (pair.Sync)
        {
            if (pair.Closed) return;
            pair.Closed = true;
        }
        _pairs.Remove(pair.Key);
        Close(pair.First);
        Close(pair.Second);
        CheckOccupancyLocked();
    }

    private void Close(Leg leg)
    {
        _ports.Remove(leg.Port);
        leg.Socket.Dispose(); // Cancels the pending receive even on an idle leg.
    }

    private static void DisableWindowsConnectionReset(Socket socket)
    {
        if (!OperatingSystem.IsWindows()) return;
        try { socket.IOControl(SioUdpConnReset, new byte[4], null); }
        catch (SocketException) { }
        catch (PlatformNotSupportedException) { }
    }

    public ValueTask DisposeAsync()
    {
        lock (_gate)
        {
            if (_shutdown == null)
            {
                foreach (var pair in _pairs.Values.ToArray()) Retire(pair);
                _shutdown = Task.WhenAll(_workers);
                _workers.Clear();
            }
            return new(_shutdown);
        }
    }
}
