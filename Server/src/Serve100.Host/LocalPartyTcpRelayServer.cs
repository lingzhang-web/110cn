using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Serve100.Protocol;

namespace Serve100.Host;

public readonly record struct LocalPartyTcpRelayRegistration(string Owner, bool IsPrimarySource);

// Native TCP P2P relay (:11003) with decoupled per-recipient bounded write channels (16 KiB coalescing),
// Linux TCP_QUICKACK, primary/secondary source takeover rules, and optional versioned peer-auth caching.
public sealed class LocalPartyTcpRelayServer : IAsyncDisposable
{
    private static readonly TimeSpan FrameTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan IdleTimeout = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan WriteTimeout = TimeSpan.FromMilliseconds(1500);
    private static readonly TimeSpan DefaultReconnectTakeoverIdle = TimeSpan.FromSeconds(1);
    private const int MaximumFramesPerSecond = 2000;
    private const int OutboundQueueCapacity = 512;
    private const int WriteBatchBytes = 16 * 1024;
    private const int ReadBufferBytes = 8 * 1024;
    private const int AuthorizationCacheLimit = 64;
    private const long AuthorizationCacheTtlMs = 1000;
    private const int LinuxTcpQuickAckOption = 12;

    private readonly TcpListener _listener;
    private readonly int _maximumConnections;
    private readonly Func<uint, IPAddress, LocalPartyTcpRelayRegistration?> _resolveRegistration;
    private readonly Func<uint, string, uint, string, bool> _areCurrentPartyPeers;
    private readonly Func<long>? _authorizationVersion;
    private readonly ILogger? _logger;
    private readonly TimeSpan _reconnectTakeoverIdle;
    private readonly ConcurrentDictionary<uint, Peer> _registrations = new();
    private readonly ConcurrentDictionary<Peer, byte> _clients = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly object _lifecycle = new();
    private Task? _accept;
    private Task? _disposal;
    private long _forwarded;
    private long _droppedWrites;
    private long _acceptedRegistrations;
    private long _lastCapacityLogTicks;

    public int Port { get; private set; }
    public bool IsListening => _accept is not null && !_stop.IsCancellationRequested && Port > 0;
    public bool HasAcceptedRegistration => Interlocked.Read(ref _acceptedRegistrations) > 0;
    public int RegisteredCount => _registrations.Count;
    public long ForwardedFrames => Interlocked.Read(ref _forwarded);
    public long DroppedWrites => Interlocked.Read(ref _droppedWrites);

    private readonly record struct AuthCacheEntry(string TargetOwner, long Version, long ExpiresMs, bool Allowed);

    private readonly record struct QueuedFrame(byte[] Bytes, long EnqueuedAt);

    private sealed class Peer(TcpClient client)
    {
        public TcpClient Client { get; } = client;
        public NetworkStream Stream { get; } = client.GetStream();
        public IPAddress Address { get; } = ((IPEndPoint)client.Client.RemoteEndPoint!).Address.MapToIPv4();
        public Channel<QueuedFrame> Outbound { get; } = Channel.CreateBounded<QueuedFrame>(new BoundedChannelOptions(OutboundQueueCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            // TryWrite stays nonblocking. DropWrite reports success even when it discards a frame.
            FullMode = BoundedChannelFullMode.Wait,
            AllowSynchronousContinuations = false
        });
        public TaskCompletionSource Finished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public uint Key;
        public string Owner = "";
        public bool IsPrimarySource = true;
        public long LastActivityTicks = Environment.TickCount64;
        public long LastForwardedTicks;
    }

    public LocalPartyTcpRelayServer(IPAddress bindAddress, int port, int maximumConnections,
        Func<uint, IPAddress, string?> resolveRegistration, Func<uint, string, uint, string, bool> areCurrentPartyPeers,
        ILogger? logger = null, TimeSpan? reconnectTakeoverIdle = null,
        Func<uint, IPAddress, LocalPartyTcpRelayRegistration?>? resolveRegistrationDetailed = null,
        Func<long>? authorizationVersion = null)
    {
        ArgumentNullException.ThrowIfNull(bindAddress);
        if (bindAddress.AddressFamily != AddressFamily.InterNetwork) throw new ArgumentException("Native relay requires IPv4", nameof(bindAddress));
        ArgumentOutOfRangeException.ThrowIfLessThan(maximumConnections, 1);
        if (resolveRegistrationDetailed is null)
            ArgumentNullException.ThrowIfNull(resolveRegistration);
        _listener = new(bindAddress, port) { ExclusiveAddressUse = true };
        _maximumConnections = maximumConnections;
        _resolveRegistration = resolveRegistrationDetailed ?? ((key, addr) =>
            resolveRegistration(key, addr) is { Length: > 0 } owner
                ? new LocalPartyTcpRelayRegistration(owner, IsPrimarySource: true)
                : null);
        _areCurrentPartyPeers = areCurrentPartyPeers ?? throw new ArgumentNullException(nameof(areCurrentPartyPeers));
        _authorizationVersion = authorizationVersion;
        _logger = logger;
        _reconnectTakeoverIdle = reconnectTakeoverIdle ?? DefaultReconnectTakeoverIdle;
    }

    public void Start()
    {
        lock (_lifecycle)
        {
            ObjectDisposedException.ThrowIf(_disposal is not null, this);
            if (_accept is not null) throw new InvalidOperationException("Native TCP relay already started");
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _accept = AcceptAsync();
        }
    }

    public bool IsRegistered(uint key, string connectionId) =>
        _registrations.TryGetValue(key, out var peer) && peer.Owner == connectionId;

    public void Unregister(uint key, string connectionId)
    {
        if (_registrations.TryGetValue(key, out var peer) && peer.Owner == connectionId
            && _registrations.TryRemove(new KeyValuePair<uint, Peer>(key, peer)))
        {
            peer.Outbound.Writer.TryComplete();
            peer.Client.Dispose();
        }
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_stop.Token);
                if (_clients.Count >= _maximumConnections)
                {
                    long now = Environment.TickCount64;
                    long prev = Volatile.Read(ref _lastCapacityLogTicks);
                    if (prev == 0 || now - prev >= 10_000)
                    {
                        if (Interlocked.CompareExchange(ref _lastCapacityLogTicks, now, prev) == prev)
                            _logger?.LogWarning("PartyTcpRelayCapacityFull Active={Active} Maximum={Maximum}", _clients.Count, _maximumConnections);
                    }
                    client.Dispose();
                    continue;
                }
                try
                {
                    client.NoDelay = true;
                    ConfigureKeepAlive(client.Client);
                    var peer = new Peer(client);
                    _clients.TryAdd(peer, 0);
                    _ = ServeAsync(peer);
                }
                catch (SocketException) { client.Dispose(); }
                catch (IOException) { client.Dispose(); }
            }
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
        catch (SocketException) when (_stop.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (_stop.IsCancellationRequested) { }
    }

    private async Task ServeAsync(Peer peer)
    {
        Task? writerTask = null;
        try
        {
            await Task.Yield();
            using var read = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
            byte[] readBuf = new byte[ReadBufferBytes];
            int bufPos = 0, bufLen = 0;

            async ValueTask FillExactlyAsync(Memory<byte> dest, TimeSpan firstByteTimeout, TimeSpan remainderTimeout)
            {
                int filled = 0;
                while (filled < dest.Length)
                {
                    if (bufPos < bufLen)
                    {
                        int take = Math.Min(bufLen - bufPos, dest.Length - filled);
                        readBuf.AsSpan(bufPos, take).CopyTo(dest.Span.Slice(filled, take));
                        bufPos += take;
                        filled += take;
                        continue;
                    }
                    bufPos = bufLen = 0;
                    read.CancelAfter(filled == 0 ? firstByteTimeout : remainderTimeout);
                    int n = await peer.Stream.ReadAsync(readBuf, read.Token);
                    if (n <= 0) throw new EndOfStreamException();
                    TryEnableQuickAck(peer.Client.Client);
                    bufLen = n;
                }
                read.CancelAfter(Timeout.InfiniteTimeSpan);
            }

            byte[] headerBytes = new byte[LocalPartyTcpRelayPackets.HeaderLength];
            await FillExactlyAsync(headerBytes, FrameTimeout, FrameTimeout);
            if (!LocalPartyTcpRelayPackets.TryReadHeader(headerBytes, out var registration) || !registration.Registration)
            {
                _logger?.LogWarning("PartyTcpRelayRejectedRegister Address={Address} Type={Type} Length={Length} Source={Source} Dest={Destination} Flag={Flag}",
                    peer.Address,
                    BinaryPrimitives.ReadUInt16LittleEndian(headerBytes),
                    BinaryPrimitives.ReadUInt16LittleEndian(headerBytes.AsSpan(2)),
                    BinaryPrimitives.ReadUInt32LittleEndian(headerBytes.AsSpan(4)),
                    BinaryPrimitives.ReadUInt32LittleEndian(headerBytes.AsSpan(8)),
                    headerBytes[12]);
                return;
            }
            var resolved = _resolveRegistration(registration.Source, peer.Address);
            if (resolved is not { Owner.Length: > 0 } reg)
            {
                _logger?.LogWarning("PartyTcpRelayUnresolvedOwner Address={Address} Key={Key}", peer.Address, registration.Source);
                return;
            }
            peer.Key = registration.Source;
            peer.Owner = reg.Owner;
            peer.IsPrimarySource = reg.IsPrimarySource;
            Volatile.Write(ref peer.LastActivityTicks, Environment.TickCount64);
            if (!TryRegisterPeer(peer))
            {
                _logger?.LogWarning("PartyTcpRelayRegisterBusy Address={Address} Key={Key} Owner={Owner} Primary={Primary}",
                    peer.Address, peer.Key, peer.Owner, peer.IsPrimarySource);
                return;
            }
            // Close the race with game disconnect between owner lookup and publication.
            if (_resolveRegistration(peer.Key, peer.Address)?.Owner != peer.Owner)
            {
                _logger?.LogWarning("PartyTcpRelayOwnerChanged Address={Address} Key={Key} Owner={Owner}", peer.Address, peer.Key, peer.Owner);
                return;
            }

            writerTask = WriteLoopAsync(peer);
            Interlocked.Increment(ref _acceptedRegistrations);
            _logger?.LogInformation("PartyTcpRelayRegistered Key={Key} Owner={Owner} Address={Address} Primary={Primary}",
                peer.Key, peer.Owner, peer.Address, peer.IsPrimarySource);

            int count = 0;
            long window = Environment.TickCount64;
            long lastDroppedTargetLogTicks = 0;
            byte[]? discardBuffer = null;
            Dictionary<uint, AuthCacheEntry>? authCache = _authorizationVersion is null ? null : new();

            while (!_stop.IsCancellationRequested)
            {
                await FillExactlyAsync(headerBytes, IdleTimeout, FrameTimeout);
                if (!LocalPartyTcpRelayPackets.TryReadHeader(headerBytes, out var frame) || frame.Registration || frame.Source != peer.Key)
                {
                    ushort rawType = BinaryPrimitives.ReadUInt16LittleEndian(headerBytes);
                    ushort rawLength = BinaryPrimitives.ReadUInt16LittleEndian(headerBytes.AsSpan(2));
                    uint rawSource = BinaryPrimitives.ReadUInt32LittleEndian(headerBytes.AsSpan(4));
                    uint rawDest = BinaryPrimitives.ReadUInt32LittleEndian(headerBytes.AsSpan(8));
                    byte rawFlag = headerBytes[12];
                    // 110CN 客户端在队员切换、退队或迟到同步期间可能持续发送 dest==0 或 dest==source 的合法长度 Type=1 帧；
                    // 直接断开 TCP 会触发客户端 50ms 无限重连风暴，改为读空该帧载荷并静默丢弃以保持连接稳定。
                    if (rawType == LocalPartyTcpRelayPackets.ForwardType
                        && rawLength is > LocalPartyTcpRelayPackets.HeaderLength and <= LocalPartyTcpRelayPackets.MaximumLength
                        && rawSource == peer.Key
                        && rawFlag <= 1
                        && (rawDest == 0 || rawDest == rawSource))
                    {
                        long dropNow = Environment.TickCount64;
                        Volatile.Write(ref peer.LastActivityTicks, dropNow);
                        if (dropNow - window >= 1000) { window = dropNow; count = 0; }
                        if (++count > MaximumFramesPerSecond) return;
                        int remaining = rawLength - LocalPartyTcpRelayPackets.HeaderLength;
                        if (discardBuffer is null || discardBuffer.Length < remaining)
                            discardBuffer = new byte[Math.Max(remaining, 256)];
                        await FillExactlyAsync(discardBuffer.AsMemory(0, remaining), FrameTimeout, FrameTimeout);
                        if (lastDroppedTargetLogTicks == 0 || dropNow - lastDroppedTargetLogTicks >= 30_000)
                        {
                            lastDroppedTargetLogTicks = dropNow;
                            _logger?.LogDebug("PartyTcpRelayDroppedUnroutableForward Key={Key} Owner={Owner} Address={Address} Dest={Destination} Length={Length}",
                                peer.Key, peer.Owner, peer.Address, rawDest, rawLength);
                        }
                        continue;
                    }

                    _logger?.LogWarning("PartyTcpRelayRejectedFrame Key={Key} Owner={Owner} Address={Address} Type={Type} Length={Length} Source={Source} Dest={Destination} Flag={Flag}",
                        peer.Key, peer.Owner, peer.Address, rawType, rawLength, rawSource, rawDest, rawFlag);
                    return;
                }

                long now = Environment.TickCount64;
                Volatile.Write(ref peer.LastActivityTicks, now);
                if (now - window >= 1000) { window = now; count = 0; }
                if (++count > MaximumFramesPerSecond) return;

                var bytes = new byte[frame.Length];
                headerBytes.CopyTo(bytes, 0);
                if (frame.Length > headerBytes.Length)
                    await FillExactlyAsync(bytes.AsMemory(headerBytes.Length), FrameTimeout, FrameTimeout);

                if (frame.Ping)
                {
                    LocalPartyTcpRelayPackets.WritePongType(bytes);
                    EnqueueFrame(peer, bytes, countAsForward: false);
                    continue;
                }

                if (_registrations.TryGetValue(frame.Destination, out var target)
                    && CanForwardCached(peer, target, now, authCache))
                {
                    Volatile.Write(ref peer.LastForwardedTicks, now);
                    EnqueueFrame(target, bytes, countAsForward: true);
                }
            }
        }
        catch (EndOfStreamException) { }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
        catch (Exception error) { _logger?.LogError(error, "Native party TCP relay session failed"); }
        finally
        {
            _registrations.TryRemove(new KeyValuePair<uint, Peer>(peer.Key, peer));
            peer.Outbound.Writer.TryComplete();
            peer.Client.Dispose();
            if (writerTask is not null)
            {
                try { await writerTask; }
                catch { }
            }
            _clients.TryRemove(peer, out _);
            peer.Finished.TrySetResult();
        }
    }

    private async Task WriteLoopAsync(Peer peer)
    {
        byte[] batch = new byte[WriteBatchBytes];
        var reader = peer.Outbound.Reader;
        long lastDelayLog = 0;
        try
        {
            while (await reader.WaitToReadAsync(_stop.Token))
            {
                int offset = 0;
                while (reader.TryPeek(out var next))
                {
                    if (offset > 0 && offset + next.Bytes.Length > batch.Length)
                        break;
                    if (!reader.TryRead(out var queued))
                        break;
                    var frame = queued.Bytes;
                    long now = Environment.TickCount64;
                    if (now - queued.EnqueuedAt >= 100 && (lastDelayLog == 0 || now - lastDelayLog >= 5000))
                    {
                        lastDelayLog = now;
                        _logger?.LogWarning("PartyTcpRelayDelay QueueMs={QueueMs} Pending={Pending}",
                            now - queued.EnqueuedAt, reader.CanCount ? reader.Count : -1);
                    }
                    if (offset == 0 && frame.Length > batch.Length)
                    {
                        await WriteChunkAsync(peer, frame);
                        continue;
                    }
                    frame.CopyTo(batch, offset);
                    offset += frame.Length;
                }
                if (offset > 0)
                    await WriteChunkAsync(peer, batch.AsMemory(0, offset));
            }
        }
        catch (OperationCanceledException) { }
        catch (IOException) { }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
        finally
        {
            peer.Client.Dispose();
        }
    }

    private async Task WriteChunkAsync(Peer peer, ReadOnlyMemory<byte> payload)
    {
        using var write = CancellationTokenSource.CreateLinkedTokenSource(_stop.Token);
        write.CancelAfter(WriteTimeout);
        await peer.Stream.WriteAsync(payload, write.Token);
    }

    private void EnqueueFrame(Peer recipient, byte[] bytes, bool countAsForward)
    {
        if (!IsBound(recipient)) return;
        if (recipient.Outbound.Writer.TryWrite(new(bytes, Environment.TickCount64)))
        {
            if (countAsForward) Interlocked.Increment(ref _forwarded);
        }
        else
        {
            Interlocked.Increment(ref _droppedWrites);
        }
    }

    private bool CanForwardCached(Peer source, Peer target, long now, Dictionary<uint, AuthCacheEntry>? cache)
    {
        if (!IsBound(source) || !IsBound(target)) return false;
        if (cache is null || _authorizationVersion is null)
            return _areCurrentPartyPeers(source.Key, source.Owner, target.Key, target.Owner);

        long version = _authorizationVersion();
        if (cache.TryGetValue(target.Key, out var entry)
            && entry.Version == version
            && entry.TargetOwner == target.Owner
            && now <= entry.ExpiresMs)
        {
            return entry.Allowed;
        }
        bool allowed = _areCurrentPartyPeers(source.Key, source.Owner, target.Key, target.Owner);
        if (cache.Count >= AuthorizationCacheLimit) cache.Clear();
        cache[target.Key] = new AuthCacheEntry(target.Owner, version, now + AuthorizationCacheTtlMs, allowed);
        return allowed;
    }

    private bool TryRegisterPeer(Peer peer)
    {
        if (_registrations.TryAdd(peer.Key, peer)) return true;
        if (!_registrations.TryGetValue(peer.Key, out var existing))
            return _registrations.TryAdd(peer.Key, peer);
        if (existing.Owner != peer.Owner) return false;

        // C4 hijack guard: a secondary STUN source must never evict an active primary TCP-IP registration.
        if (!peer.IsPrimarySource && existing.IsPrimarySource && !IsPeerDisconnected(existing))
            return false;

        long now = Environment.TickCount64;
        long idleMs = now - Volatile.Read(ref existing.LastActivityTicks);
        bool primarySupersedesSecondary = peer.IsPrimarySource && !existing.IsPrimarySource;
        if (!primarySupersedesSecondary && !IsPeerDisconnected(existing) && idleMs < (long)_reconnectTakeoverIdle.TotalMilliseconds)
            return false;

        if (!_registrations.TryUpdate(peer.Key, peer, existing)) return false;
        long sinceForwardMs = Volatile.Read(ref existing.LastForwardedTicks) is > 0 and var lastFwd ? now - lastFwd : -1;
        if (sinceForwardMs is >= 0 and < 3_000)
        {
            _logger?.LogWarning("PartyTcpRelayActiveTakeover Key={Key} Owner={Owner} OldAddr={OldAddr} NewAddr={NewAddr} SinceForwardMs={SinceForwardMs}",
                peer.Key, peer.Owner, existing.Address, peer.Address, sinceForwardMs);
        }
        else
        {
            _logger?.LogInformation("PartyTcpRelayTakeover Key={Key} Owner={Owner} IdleMs={IdleMs} OldAddr={OldAddr} NewAddr={NewAddr}",
                peer.Key, peer.Owner, idleMs, existing.Address, peer.Address);
        }
        existing.Outbound.Writer.TryComplete();
        existing.Client.Dispose();
        return true;
    }

    private static bool IsPeerDisconnected(Peer peer)
    {
        try { var s = peer.Client.Client; return s.Poll(0, SelectMode.SelectRead) && s.Available == 0; }
        catch { return true; }
    }

    private static void TryEnableQuickAck(Socket socket)
    {
        if (!OperatingSystem.IsLinux()) return;
        try { socket.SetSocketOption(SocketOptionLevel.Tcp, (SocketOptionName)LinuxTcpQuickAckOption, 1); }
        catch (SocketException) { }
        catch (ObjectDisposedException) { }
    }

    private static void ConfigureKeepAlive(Socket socket)
    {
        try
        {
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 15);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 5);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
        }
        catch (SocketException) { }
        catch (PlatformNotSupportedException) { }
    }

    private bool IsBound(Peer peer) => _registrations.TryGetValue(peer.Key, out var current) && ReferenceEquals(current, peer);

    public ValueTask DisposeAsync()
    {
        lock (_lifecycle) return new(_disposal ??= StopAsync());
    }

    private async Task StopAsync()
    {
        _stop.Cancel();
        _listener.Stop();
        try
        {
            if (_accept is not null) await _accept;
        }
        finally
        {
            var peers = _clients.Keys.ToArray();
            foreach (var peer in peers)
            {
                peer.Outbound.Writer.TryComplete();
                peer.Client.Dispose();
            }
            await Task.WhenAll(peers.Select(peer => peer.Finished.Task));
            _stop.Dispose();
        }
    }
}
