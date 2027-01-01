using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Serve100.Game;
using Serve100.Protocol;

namespace Serve100.Host;

public sealed class TcpServer : IAsyncDisposable
{
    private static readonly System.Text.Json.JsonSerializerOptions JsonOptions=new(){MaxDepth=1024};
    private readonly ServerOptions _options;
    private readonly RouteRegistry _routes;
    private readonly IDiagnosticSink _diagnostics;
    private readonly ILogger _log;
    private readonly Func<GameSession> _sessionFactory;
    private readonly IConnectionLifecycle? _lifecycle;
    private readonly LocalAradConquestService? _aradConquest;
    private readonly CloudTunnelAdmission? _cloudAdmission;
#if !CLIENT110_ONLY
    private readonly CloudDirectAdmission? _cloudDirectAdmission;
#endif
    private LocalAdventureDirectory? AdventureDirectory {get;}
    private readonly Client110DirectAdmission? _client110DirectAdmission;
    private readonly bool _ownsPlayers;
    public LocalPlayerConnections Players {get;}
    private readonly LocalSocialPresenceModule? _socialPresence;
    private readonly LocalExpertJobShopProjection? _expertShops;
    private readonly LocalPartyModule? _parties;
    private readonly LocalPartyDungeonHost? _partyDungeons;
#if !CLIENT110_ONLY
    private readonly LocalEvildomWarHost? _evildomWar;
    private readonly LocalEvildomChallengeHost? _evildomChallenge;
#endif
    private readonly LocalPartyUdpIdentifyServer? _udpIdentify;
    private readonly LocalPartyRelaySourceDirectory _relaySources=new();
    private readonly LocalPartyUdpRelay? _udpRelay;
    private readonly LocalPartyPeerRoutes? _peerRoutes;
    private readonly LocalPartyTcpRelayServer? _tcpRelay;
    internal long PartyTcpDroppedWrites => _tcpRelay?.DroppedWrites ?? 0;
    internal long PartyUdpSendErrors => _udpRelay?.SendErrors ?? 0;
    private readonly LocalPartyWorld? _partyWorld;
    private readonly Client110BakalRaidModule.Client110BakalRaidCoordinator? _bakalRaid;
    private readonly TimeProvider _clock;
    private IPEndPoint? _advertisedRelay;
    private readonly string _runId;
    private readonly CancellationTokenSource _stop = new();
    private readonly ConcurrentDictionary<string,Connection> _connections = new();
    internal bool HasActiveDungeon()
    {
        // Enumerate without copying the connection list or constructing route contexts.
        foreach (var pair in _connections)
            if (pair.Value.ProtectsDungeon) return true;
        return false;
    }
    internal IReadOnlyList<RouteContext> OnlineGameContexts()=>_connections.Values
        .Where(connection=>connection.IsOnlineGame).Select(connection=>connection.Context()).ToArray();
    internal RouteContext? FindOnlineGameContext(Guid sessionId)
        =>_connections.TryGetValue(sessionId.ToString("N"),out var connection)&&connection.IsOnlineGame?connection.Context():null;
    private RouteContext? ResolveDanjin(string account,string binding)
    {
        var matches=_connections.Values.Where(c=>c.MatchesDanjin(account,binding)).Take(2).ToArray();
        return matches.Length==1 ? matches[0].Context() : null;
    }

    private LocalPartyTcpRelayRegistration? ResolveRelayMemberDetailed(uint key,IPAddress address)
    {
        if(key==0)return null;
        Connection? secondaryMatch=null;
        foreach(var connection in _connections.Values)
        {
            if(connection.RelayKey!=key)continue;
            if(address.Equals(connection.PeerAddress))
                return new LocalPartyTcpRelayRegistration(connection.Id,IsPrimarySource:true);
            if(secondaryMatch is null
                &&_relaySources.GetSecondaryAddress(connection.SessionId) is {} secondary
                &&address.Equals(secondary))
            {
                secondaryMatch=connection;
            }
        }
        return secondaryMatch is not null
            ?new LocalPartyTcpRelayRegistration(secondaryMatch.Id,IsPrimarySource:false)
            :null;
    }

    private string? ResolveRelayMember(uint key,IPAddress address)
        =>ResolveRelayMemberDetailed(key,address)?.Owner;

    private bool AreRelayPeers(uint firstKey,string firstId,uint secondKey,string secondId)
    {
        if(firstId==secondId||!_connections.TryGetValue(firstId,out var first)||!_connections.TryGetValue(secondId,out var second)
            ||first.RelayKey!=firstKey||second.RelayKey!=secondKey)return false;
        if(first.IsRaidPeer||second.IsRaidPeer)
            return first.IsRaidPeer&&second.IsRaidPeer&&LocalRaidP2pModule.ArePeers(first.RelayContext,second.RelayContext);
        if(_bakalRaid?.AreSamePartyPeers(first.RelayContext.Session.Id,second.RelayContext.Session.Id)==true)
            return true;
        var a=first.PartyIdentity();var b=second.PartyIdentity();
        return a is not null&&b is not null&&a.Channel==b.Channel&&_partyWorld?.For(a) is {} party
            &&party.Members.Any(m=>m.Identity==b);
    }
    private readonly List<Socket> _listeners = [];
    private readonly List<Task> _acceptors = [];
    private readonly SemaphoreSlim _slots;
    private int _waitingForSlot;
    private int _started;
    private readonly object _disposeGate=new();
    private Task? _disposeTask;
    private Exception? _diagnosticFailure;
    private long _closed;
    private long _peerKeySerial;
    // Permute the serial using a per-process AES key (Feistel on two 16-bit halves).
    // Relay registration has only a native key and source IP, so neighbouring sessions
    // must not receive guessable consecutive keys, including clients behind one NAT.
    private readonly byte[] _peerKeySalt=System.Security.Cryptography.RandomNumberGenerator.GetBytes(16);
    private uint AllocatePeerKey()
    {
        using var aes=System.Security.Cryptography.Aes.Create();
        aes.Key=_peerKeySalt;
        Span<byte> input=stackalloc byte[16];input.Clear();
        Span<byte> block=stackalloc byte[16];
        while(true)
        {
            long value=Interlocked.Increment(ref _peerKeySerial);
            if(value>uint.MaxValue)throw new InvalidOperationException("Native peer identity space exhausted");
            ushort left=(ushort)(value>>16),right=(ushort)value;
            for(byte round=0;round<6;round++)
            {
                input[0]=round;
                System.Buffers.Binary.BinaryPrimitives.WriteUInt16LittleEndian(input[1..],right);
                aes.EncryptEcb(input,block,System.Security.Cryptography.PaddingMode.None);
                (left,right)=(right,(ushort)(left^System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(block)));
            }
            uint key=((uint)left<<16)|right;
            if(key!=0)return key;
        }
    }
    public int ChannelPort { get; private set; }
    public int GamePort { get; private set; }
    private readonly ConcurrentDictionary<int,int> _gameChannelPorts=new();
    public int GameChannelPort(int channelId)=>_gameChannelPorts.TryGetValue(channelId,out int port)
        ?port:throw new InvalidOperationException("Game channel is not listening: "+channelId);
    public bool IsNativePartyTcpRegistered(uint key,Guid session)=>_tcpRelay?.IsRegistered(key,session.ToString("N"))==true;
    internal static int CoalesceTownMoveFramesForTest(List<byte[]> rawFrames)=>Connection.CoalesceTownMoveFramesForTest(rawFrames);
    public int ActiveConnections => _connections.Count;
    public int ClosingConnections => _connections.Values.Count(c=>c.IsClosing);
    public int WaitingForConnectionSlot => Volatile.Read(ref _waitingForSlot);
    public int AvailableConnectionSlots => _slots.CurrentCount;
    public long ClosedConnections => Interlocked.Read(ref _closed);
    public string RunId => _runId;
    public bool NativePartyNotices { get; }
    public bool NativeChannelInformation { get; }
    public bool NativeTownProfile140 {get;}
    private ILocalSkillCatalog? SkillCatalog {get;}
    public ILocalPetNameCatalog? PetNames { get; }
    private readonly ILocalUniqueAvatarActionCatalog? _client110AvatarActions;
    private readonly ILocalFateCatalog? _client110Fate;
    public TcpServer(ServerOptions options, RouteRegistry routes, IDiagnosticSink diagnostics, ILogger log,
        Func<GameSession>? sessionFactory = null, IConnectionLifecycle? lifecycle = null, string? runId = null,bool nativePartyNotices=false,bool nativeChannelInformation=false,
        ILocalPetNameCatalog? petNames=null,bool nativeTownProfile140=false,CloudTunnelAdmission? cloudAdmission=null,
        LocalPartyWorld? partyWorld=null,bool socialTownPresence=false,LocalPartyDungeonCoordinator? partyDungeons=null,
#if !CLIENT110_ONLY
        CloudDirectAdmission? cloudDirectAdmission=null,
#endif
        LocalPlayerConnections? playerConnections=null,
        LocalBlackExileModule? raids=null,LocalEvildomWarHost? evildomWar=null,LocalEvildomChallengeHost? evildomChallenge=null,ILocalSkillCatalog? skillCatalog=null,
        LocalExpertJobShopModule? expertShops=null,LocalAdventureDirectory? adventureDirectory=null,LocalAradConquestService? aradConquest=null,
        Client110DirectAdmission? client110DirectAdmission=null,
        Client110BakalRaidModule.Client110BakalRaidCoordinator? bakalRaid=null,
        TimeProvider? clock=null,ILocalUniqueAvatarActionCatalog? client110AvatarActions=null,ILocalFateCatalog? client110Fate=null)
    {
        options.Validate(); _options=options; _routes=routes;_diagnostics=diagnostics;_log=log;_clock=clock??TimeProvider.System;
        if(nativeChannelInformation && options.AdditionalGameChannels.Keys.Any(id=>!LocalChannelCatalog.IsTownChannel(id)
            &&id is not (LocalChannelCatalog.FreeDuelId or LocalChannelCatalog.RankedDuelId or LocalChannelCatalog.OculusId or LocalChannelCatalog.SirocoGuideId or LocalChannelCatalog.OzmaGuideId)
            &&Serve100.Game.LocalSpecialChannelRules.Find(id) is null))
            throw new InvalidOperationException("Native channel information requires the published byte-sized local identities");
        _sessionFactory=sessionFactory ?? (()=>new GameSession(options.SessionQueueCapacity,new FoundationExecutor()));
        _lifecycle=lifecycle;
        _aradConquest=aradConquest;
        _cloudAdmission=cloudAdmission;
#if CLIENT110_ONLY
        if(!options.Client110BridgeEnabled||options.CloudDirectEnabled!=(client110DirectAdmission is not null)
            ||(cloudAdmission is not null&&client110DirectAdmission is not null))
            throw new InvalidOperationException("110CN listeners require matching admission and explicit direct configuration");
#else
        bool hasDirectAdmission=cloudDirectAdmission is not null||client110DirectAdmission is not null;
        if(options.CloudDirectEnabled!=hasDirectAdmission
            ||(cloudAdmission is not null&&hasDirectAdmission)
            ||(cloudDirectAdmission is not null&&client110DirectAdmission is not null)
            ||(client110DirectAdmission is not null&&!options.Client110BridgeEnabled)
            ||(cloudDirectAdmission is not null&&options.Client110BridgeEnabled))
            throw new InvalidOperationException("Direct cloud listeners require exclusive matching admission and explicit direct configuration");
        _cloudDirectAdmission=cloudDirectAdmission;
        _evildomWar=evildomWar;
        _evildomChallenge=evildomChallenge;
#endif
        AdventureDirectory=adventureDirectory;
        _client110DirectAdmission=client110DirectAdmission;
        _ownsPlayers=playerConnections is null;Players=playerConnections??new(options.MaximumConnections);
        if(Players.MaximumConnections!=options.MaximumConnections)
            throw new InvalidOperationException("Player transport directory must use the existing TCP connection quota");
        // Party-enabled hosts own town actor visibility through the same party
        // projection; two writers must not remove each other's cached actors.
        _socialPresence=socialTownPresence?new LocalSocialPresenceModule(includeOrdinaryTown:partyWorld is null):null;
        _expertShops=expertShops is null?null:new LocalExpertJobShopProjection(expertShops);
        if(partyDungeons is not null&&partyWorld is null)throw new ArgumentException("Shared dungeons require their existing party owner");
        _partyDungeons=partyDungeons is null?null:new LocalPartyDungeonHost(partyWorld!,partyDungeons);
        bool nativePeers=options.NativeP2pEnabled&&nativePartyNotices&&nativeChannelInformation;
        _udpIdentify=partyDungeons is not null||nativePeers
#if !CLIENT110_ONLY
            ||evildomWar is not null||evildomChallenge is not null
#endif
            ?new LocalPartyUdpIdentifyServer(options):null;
        _partyWorld=partyWorld;
        _bakalRaid=bakalRaid;
        _client110AvatarActions=client110AvatarActions;
        _client110Fate=client110Fate;
        var relayAddress=IPAddress.Parse(options.NativeP2pAdvertisedAddress);
        if((partyWorld is not null||nativePeers)&&_udpIdentify is not null&&options.NativePartyRelayEnabled)
        {
            var bind=IPAddress.Parse(options.NativeP2pAddress);
            _udpRelay=new(bind,options.NativePartyUdpRelayFirstPort,options.NativePartyUdpRelayPortCount,_relaySources,log);
            int tcpRelayCap=Math.Max(options.MaximumConnections*2,64);
            _tcpRelay=new(bind,options.NativePartyTcpRelayPort,tcpRelayCap,ResolveRelayMember,AreRelayPeers,log,
                resolveRegistrationDetailed:ResolveRelayMemberDetailed);
        }
        Func<bool> tcpRelayReady=()=>_tcpRelay?.IsListening==true;
        _parties=partyWorld is null?null:new LocalPartyModule(partyWorld,_partyDungeons,raids,_udpRelay,relayAddress,
            options.NativePartyDirectEnabled,tcpRelayReady,options.NativePartyDirectPolicy,log,
            onPeerRegistered:bakalRaid is null?null:bakalRaid.OnPeerRegisteredAsync,
            bakalRaid:bakalRaid);
        _peerRoutes=_parties?.PeerRoutes??(_udpRelay==null?null:new(_udpRelay,relayAddress,options.NativePartyDirectEnabled,
            tcpRelayReady,options.NativePartyDirectPolicy,log));
        _runId=runId ?? RuntimeLogging.ProcessRunId;
        NativePartyNotices=nativePartyNotices;NativeChannelInformation=nativeChannelInformation;
        NativeTownProfile140=nativeTownProfile140;
        PetNames=petNames;SkillCatalog=skillCatalog;
        _slots=new(options.MaximumConnections,options.MaximumConnections);
    }
    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (Interlocked.Exchange(ref _started,1) != 0) throw new InvalidOperationException("Server already started");
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if(_options.Client110BridgeEnabled && _client110DirectAdmission is {} admission
                && DNF110.Danjin.DanjinMailbox.Root() is {} root)
                _acceptors.Add(admission.RunDanjinAsync(root,ResolveDanjin,_log,_stop.Token));
            _udpIdentify?.Start();
            if(_tcpRelay is not null)
            {
                _tcpRelay.Start();
                _advertisedRelay=new(IPAddress.Parse(_options.NativeP2pAdvertisedAddress),_tcpRelay.Port);
                _log.LogInformation("PartyRelayReady {Address} TCP {Port} UDP {FirstPort} count {PortCount}",
                    _advertisedRelay.Address,_advertisedRelay.Port,_options.NativePartyUdpRelayFirstPort,_options.NativePartyUdpRelayPortCount);
            }
            else if(_options.Client110BridgeEnabled&&!_options.NativePartyRelayEnabled&&(_partyWorld is not null||_options.NativeP2pEnabled))
            {
                _log.LogWarning("PartyRelayDisabled Client110Bridge=True NativePartyRelayEnabled=False; 110CN party P2P arbitration has no TCP/UDP relay fallback");
            }
            var endpoints=new[]{(TransportKind.Channel,_options.ChannelPort,0),(TransportKind.Game,_options.GamePort,19)}
                .Concat(_options.AdditionalGameChannels.Select(c=>(TransportKind.Game,c.Value,c.Key)));
            foreach (var (kind,port,channelId) in endpoints)
            {
                string bindAddress=kind==TransportKind.Game&&_options.Client110BridgeEnabled&&!_options.CloudDirectEnabled?_options.AdvertisedAddress:_options.Address;
                var listener=new Socket(IPAddress.Parse(bindAddress).AddressFamily,SocketType.Stream,ProtocolType.Tcp);
                _listeners.Add(listener); listener.Bind(new IPEndPoint(IPAddress.Parse(bindAddress),port)); listener.Listen(_options.MaximumConnections);
                int actual=((IPEndPoint)listener.LocalEndPoint!).Port;
                if(kind==TransportKind.Channel) ChannelPort=actual;
                else { if(!_gameChannelPorts.TryAdd(channelId,actual))throw new InvalidOperationException("Duplicate game channel listener");if(channelId==19)GamePort=actual; }
                _acceptors.Add(AcceptAsync(listener,kind,channelId));
                _log.LogInformation("ListenerReady {Transport} {Address} {Port}",kind,bindAddress,actual);
            }
        }
        catch(Exception startFailure)
        {
            try {await StopAsync();}
            catch(Exception stopFailure){throw new AggregateException("Server startup failed and owned cleanup also failed",startFailure,stopFailure);}
            throw;
        }
    }
    private async Task AcceptAsync(Socket listener,TransportKind kind,int channelId)
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                Socket? socket=null;GameSession? session=null;Connection? connection=null;
                bool ownsSlot=false,registered=false;
                try
                {
                    // Idle listeners own no quota. Each accept loop can hold at most one
                    // accepted socket while waiting, so overload does not spawn unbounded tasks.
                    socket=await listener.AcceptAsync(_stop.Token);socket.NoDelay=true;
                    Interlocked.Increment(ref _waitingForSlot);
                    try {await _slots.WaitAsync(_stop.Token);ownsSlot=true;}
                    finally {Interlocked.Decrement(ref _waitingForSlot);}
                    _stop.Token.ThrowIfCancellationRequested();
                    session=_sessionFactory() ?? throw new InvalidOperationException("Session factory returned null");
                    Players.Register(session);
                    _stop.Token.ThrowIfCancellationRequested();
                    connection=new Connection(this,socket,kind,session,channelId);
                    if(!_connections.TryAdd(connection.Id,connection))throw new InvalidOperationException("Connection identity collision");
                    registered=true;
                    var running=connection;
                    // Transfer socket, session and quota together BEFORE RunConnectionAsync:
                    // a synchronously completed/failing run can already release its quota.
                    socket=null;session=null;connection=null;ownsSlot=false;registered=false;
                    running.Task=RunConnectionAsync(running);
                }
                catch(Exception ex) when(_stop.IsCancellationRequested && ex is OperationCanceledException or SocketException or ObjectDisposedException) {break;}
                catch(SocketException ex) when(socket==null && connection==null && session==null && !ownsSlot && IsBenignAcceptReset(ex))
                {
                    // Windows surfaces a peer RST already in the accept queue as the next AcceptAsync
                    // error. The gateway readiness probe connects and closes immediately; that must not
                    // cancel every listener while the sockets remain bound.
                    _log.LogDebug(ex,"AcceptResetIgnored {Transport}",kind);
                }
                catch(Exception ex)
                {
                    if(socket==null && connection==null && session==null && !ownsSlot)throw; // Listener failure, not one rejected admission.
                    _log.LogWarning(ex,"ConnectionAdmissionFailed {Transport}",kind);
                    await _diagnostics.RecordAsync(new(DateTimeOffset.UtcNow,Guid.NewGuid().ToString("N"),kind.ToString(),"Internal",null,null,[],
                        "ConnectionAdmissionFailure",ex.ToString(),Context:RuntimeLogging.Context(_runId,session?.Id,
                            localEndpoint:socket?.LocalEndPoint?.ToString(),remoteEndpoint:socket?.RemoteEndPoint?.ToString(),snapshot:session?.Snapshot),
                        Exception:DiagnosticException.Capture(ex)),CancellationToken.None);
                }
                finally
                {
                    try
                    {
                        if(connection!=null)
                        {if(registered)_connections.TryRemove(connection.Id,out _);await connection.DisposeAsync();}
                        else if(session!=null){try{await session.DisposeAsync();}finally{await Players.RetireAsync(session);}}
                    }
                    finally {socket?.Dispose();if(ownsSlot)_slots.Release();}
                }
            }
        }
        catch(Exception ex) when (_stop.IsCancellationRequested && ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
        catch(Exception ex) { _stop.Cancel();_log.LogError(ex,"ListenerFailed {Transport}",kind);throw; }
    }
    private static bool IsBenignAcceptReset(SocketException error)
        =>error.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionAborted;
    private async Task RunConnectionAsync(Connection c)
    {
        Exception? failure=null;
        try { await c.RunAsync(); }
        catch(Exception ex)
        {
            failure=ex;
            try {_log.LogError(ex,"ConnectionFailed {Connection}",c.Id);}
            catch(Exception evidenceError)
            {
                RecordDiagnosticFailure(evidenceError);
                if(!ReferenceEquals(ex,evidenceError))await c.ReportCleanupFailureAsync(evidenceError,"ConnectionFailureLogger",ex);
            }
            try {await c.TraceFailureAsync(ex);}
            catch(Exception evidenceError)
            {if(!ReferenceEquals(ex,evidenceError))await c.ReportCleanupFailureAsync(evidenceError,"ConnectionFailureTrace",ex);}
        }
        finally
        {
            try { await c.DisposeAsync(); }
            catch(Exception cleanup)
            {
                if(failure!=null)await c.ReportCleanupFailureAsync(cleanup,"ConnectionDispose",failure);
                else
                {
                    try {await c.TraceFailureAsync(cleanup);}
                    catch(Exception evidenceError)
                    {if(!ReferenceEquals(cleanup,evidenceError))await c.ReportCleanupFailureAsync(evidenceError,"ConnectionDisposeTrace",cleanup);}
                }
            }
            finally { _connections.TryRemove(c.Id,out _); _slots.Release(); Interlocked.Increment(ref _closed); }
        }
    }
    private void RecordDiagnosticFailure(Exception error)=>Interlocked.CompareExchange(ref _diagnosticFailure,error,null);
    public async Task StopAsync()
    {
        _stop.Cancel(); foreach(var listener in _listeners) listener.Dispose();
        foreach(var connection in _connections.Values) connection.Cancel();
        Exception? failure=Volatile.Read(ref _diagnosticFailure);
        try {await Task.WhenAll(_acceptors);}catch(Exception ex){failure ??=ex;}
        // Accept loops have ended, so this snapshot cannot miss a newly accepted connection.
        // A failed acceptor/log writer must never bypass joining the owned connection tasks.
        try {await Task.WhenAll(_connections.Values.Select(c=>c.Task));}catch(Exception ex){failure ??=ex;}
        try {if(_partyDungeons is not null)await _partyDungeons.DisposeAsync();}catch(Exception ex){failure ??=ex;}
        try {if(_tcpRelay is not null)await _tcpRelay.DisposeAsync();}catch(Exception ex){failure ??=ex;}
        try {if(_udpRelay is not null)await _udpRelay.DisposeAsync();}catch(Exception ex){failure ??=ex;}
        try {if(_udpIdentify is not null)await _udpIdentify.DisposeAsync();}catch(Exception ex){failure ??=ex;}
        try {if(_ownsPlayers)await Players.StopAsync();}catch(Exception ex){failure ??=ex;}
        failure ??=Volatile.Read(ref _diagnosticFailure);
        try {_log.LogInformation("ServerStopped {RemainingConnections}",ActiveConnections);}catch(Exception ex){failure ??=ex;}
        if(failure!=null)System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
    }
    public ValueTask DisposeAsync()
    {
        TaskCompletionSource? completion=null;Task task;
        lock(_disposeGate)
        {
            if(_disposeTask==null){completion=new(TaskCreationOptions.RunContinuationsAsynchronously);_disposeTask=completion.Task;}
            task=_disposeTask;
        }
        if(completion!=null)_=CompleteDisposeAsync(completion);
        return new(task);
    }
    internal static async Task WaitForPeerEofAsync(Socket socket,CancellationToken token)
    {
        byte[] probe=new byte[1];
        using var timer=new PeriodicTimer(TimeSpan.FromMilliseconds(50));
        // A normal receive may drain readable data at any time. Only this nonempty
        // receive returning zero proves EOF; Peek leaves framing to the receive pump.
        while(await socket.ReceiveAsync(probe,SocketFlags.Peek,token)!=0)
            await timer.WaitForNextTickAsync(token);
    }
    private async Task CompleteDisposeAsync(TaskCompletionSource completion)
    {
        try
        {
            try {await StopAsync();}finally {_stop.Dispose();_slots.Dispose();}
            completion.TrySetResult();
        }
        catch(Exception ex){completion.TrySetException(ex);}
    }

    private sealed class Connection : IAsyncDisposable
    {
        private readonly TcpServer _server;
        private readonly Socket _socket;
#if !CLIENT110_ONLY
        private System.Net.Security.SslStream? _stream;
#endif
        private readonly TransportKind _kind;
        private readonly int _channelId;
        private readonly uint _nativePeerKey;
        private readonly GameSession _session;
        private volatile string? _jarBinding;
        public bool MatchesDanjin(string account,string binding)=>_jarBinding is {} current && current==binding
            && _authenticatedAccount==account && IsOnlineGame && _session.Snapshot.Get<LocalAccountSnapshot>()?.Selected is not null;
        private string _authenticatedAccount=LocalAccountSnapshot.LocalAccount;
        private LocalPlayerConnectionBinding? _playerBinding;
        private readonly CancellationTokenSource _closed;
        private sealed record Correlation(string TraceId,string? RequestTraceId,byte? RequestClass,ushort? RequestOpcode,ushort? RequestSequence,
            DiagnosticSessionState? BeforeState=null);
        private sealed record FrameEnvelope(byte[] Raw,Correlation Correlation,DiagnosticSessionState? State=null,Func<bool>? Guard=null,Action? OnSent=null,
            FrameEnvelope[]? Batch=null,TaskCompletionSource? Receipt=null,CancellationToken SendToken=default);
        private readonly Channel<FrameEnvelope> _received, _outbound;
        private readonly FrameAccumulator _frames;
        private readonly string? _localEndpoint,_remoteEndpoint;
        private int _canceled;
        private sealed record ConquestClose(DateTimeOffset Utc,long Stamp);
        private volatile ConquestClose? _conquestClose;
        private long? _nextConquestTick;
        private (string Account,long Epoch,ushort Character,long DayKey)? _observedDailyFatigue;
        private long? _nextDailyFatigueRetryStamp;
        private long _outboundPendingBytes;
        private readonly TaskCompletionSource _cancelCompleted=new(TaskCreationOptions.RunContinuationsAsynchronously);
        private Exception? _cancelSecondary;
        private byte[] _dispatchRaw=[];
        private ushort? _dispatchSequence;
        private readonly NativeRequestSequence _nativeRequestSequence=new();
        private readonly LocalTownAppearance _appearance=new(TimeProvider.System);
        private Client110PacketCrypto? _client110Crypto;
        private bool _n1PreSent;
        private const int RecentOutboundCapacity=16;
        private readonly object _recentOutboundGate=new();
        private readonly RecentOutboundFrameSummary[] _recentOutbound=new RecentOutboundFrameSummary[RecentOutboundCapacity];
        private int _recentOutboundNext;
        private int _recentOutboundCount;
        private bool IsClient110Game=>_server._options.Client110BridgeEnabled&&_kind==TransportKind.Game;
        private void RecordRecentOutbound(byte[] raw,byte[] wire)
        {
            if(raw.Length<16||wire.Length<16)return;
            var entry=new RecentOutboundFrameSummary(
                raw[0],
                System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(1,2)),
                raw.Length-16,
                wire.Length,
                wire[15]==1);
            lock(_recentOutboundGate)
            {
                _recentOutbound[_recentOutboundNext]=entry;
                _recentOutboundNext=(_recentOutboundNext+1)%RecentOutboundCapacity;
                if(_recentOutboundCount<RecentOutboundCapacity)_recentOutboundCount++;
            }
        }
        private IReadOnlyList<RecentOutboundFrameSummary> SnapshotRecentOutbound()
        {
            lock(_recentOutboundGate)
            {
                if(_recentOutboundCount==0)return [];
                var copy=new RecentOutboundFrameSummary[_recentOutboundCount];
                int start=_recentOutboundCount==RecentOutboundCapacity?_recentOutboundNext:0;
                for(int i=0;i<_recentOutboundCount;i++)
                    copy[i]=_recentOutbound[(start+i)%RecentOutboundCapacity];
                return copy;
            }
        }
        private FramePayload? _dispatchPayload;
        private Correlation? _dispatchCorrelation;
        // A lifecycle clock was started before dispatch and has its own execution context.
        // Only awaited work originating in this request may inherit its causal identity.
        private readonly AsyncLocal<Correlation?> _requestCorrelation=new();
        private readonly AsyncLocal<bool> _hasLogScope=new();
        private sealed class TrackedLogScope(AsyncLocal<bool> flag,bool previous,IDisposable? inner) : IDisposable
        {
            public void Dispose()
            {
                flag.Value=previous;
                inner?.Dispose();
            }
        }
        private IDisposable BeginTrackedLogScope(FrameDiagnosticContext context)
        {
            bool previous=_hasLogScope.Value;
            _hasLogScope.Value=true;
            return new TrackedLogScope(_hasLogScope,previous,_server._log.BeginScope(context));
        }
        private int _dispatchQueuedPackets;
        public bool IsClosing=>Volatile.Read(ref _canceled)!=0 || _closed.IsCancellationRequested;
        public bool IsOnlineGame=>_kind==TransportKind.Game&&!IsClosing&&_session.Snapshot.Active;
        public bool ProtectsDungeon => _kind == TransportKind.Game && !IsClosing
            && ReceiptMaintenanceWindow.Protects(_session.Snapshot);
        private sealed record AradPresence(string Account,long Epoch,ushort Character,LocalAradPresenceClock Clock,DateTimeOffset? Checkpoint);
        private volatile AradPresence? _aradPresence;
        private DateTimeOffset? AradOnlineSince=>AradOnlineFrom(DateTimeOffset.UtcNow,System.Diagnostics.Stopwatch.GetTimestamp());
        private DateTimeOffset? AradOnlineFrom(DateTimeOffset now,long stamp)
        {
            var presence=_aradPresence;
            var account=_session.Snapshot.Get<LocalAccountSnapshot>();
            return presence!=null&&account?.Account==presence.Account&&account.Epoch==presence.Epoch
                &&account.Selected?.Id==presence.Character?presence.Clock.From(now,stamp):null;
        }
        private void ObserveAradPresence()
        {
            var account=_session.Snapshot.Get<LocalAccountSnapshot>();
            if(_kind!=TransportKind.Game||account?.Selected is not {} character){_aradPresence=null;return;}
            var now=DateTimeOffset.UtcNow;long stamp=System.Diagnostics.Stopwatch.GetTimestamp();
            var through=account.Adventure.Arad.Conquest?.Runs.Values.Max(run=>(DateTimeOffset?)run.OnlineThrough);
            var presence=_aradPresence;
            if(presence==null||presence.Account!=account.Account||presence.Epoch!=account.Epoch||presence.Character!=character.Id)
                _aradPresence=new(account.Account,account.Epoch,character.Id,new(now,stamp),through);
            else if(through is {} checkpoint&&through!=presence.Checkpoint&&checkpoint>=presence.Clock.Since)
                _aradPresence=presence with {Clock=presence.Clock.Checkpoint(checkpoint,now,stamp),Checkpoint=through};
        }
        public RouteContext Context()=>new(_session,QueueSendAsync,(outcome,detail)=>Trace([],outcome,detail))
        {AradOnlineSince=AradOnlineSince,ChannelId=_channelId,AuthenticatedAccount=_authenticatedAccount,AdvertisedAddress=_server._options.AdvertisedAddress,NativePartyNotices=_server.NativePartyNotices,
            Players=_server.Players,SendCompletedAsync=QueueSendCompletedAsync,
            NativeChannelInformation=_server.NativeChannelInformation,Client110Bridge=_server._options.Client110BridgeEnabled,Client110AvatarActions=_server._client110AvatarActions,Client110Fate=_server._client110Fate,PetNames=_server.PetNames,SkillCatalog=_server.SkillCatalog,
            NativeTownProfile140=_server.NativeTownProfile140,NativePeerKey=_nativePeerKey,RelaySources=_server._relaySources,PeerRoutes=_server._peerRoutes,GamePeerAddress=PeerAddress,UdpIdentify=_server._udpIdentify,TcpRttMs=()=>TcpRttProbe.TryGetMinRttMs(_socket),NativeTcpRelayEndpoint=PeerAddress is null?null:_server._advertisedRelay,IsNativePartyTcpRegistered=()=>_server.IsNativePartyTcpRegistered(_nativePeerKey,_session.Id),NativePeerIdentify=_server._udpIdentify?.Endpoint,OnlinePeers=_server.OnlineGameContexts,FindOnlinePeer=_server.FindOnlineGameContext,TrySendBatch=TryQueueBatch,TrySendProjection=TryQueueProjection,RecentOutboundFrames=SnapshotRecentOutbound};
        public string Id {get;}
        public Guid SessionId=>_session.Id;
        public IPAddress? PeerAddress {get;private set;}
        public uint RelayKey=>IsOnlineGame&&_playerBinding is not null&&_server.Players.NativePeerKey(_session)==_nativePeerKey?_nativePeerKey:0;
        private RouteContext? _relayContext;
        public RouteContext RelayContext=>_relayContext??=Context();
        public bool IsRaidPeer=>_session.Snapshot.Get<LocalChannelState>() is {} scene&&LocalRaidLobbyRules.TryGetType(scene.Kind,out _);
        public LocalPartyIdentity? PartyIdentity()=>LocalPartyModule.CaptureScope(_session,_channelId,false);
        public Task Task { get; set; }=System.Threading.Tasks.Task.CompletedTask;
        public Connection(TcpServer server,Socket socket,TransportKind kind,GameSession session,int channelId)
        {
            _server=server;_socket=socket;_kind=kind;_session=session;_channelId=channelId;
            _nativePeerKey=kind==TransportKind.Game&&(server._parties is not null||server._udpIdentify is not null)?server.AllocatePeerKey():0;
            Id=session.Id.ToString("N");
            PeerAddress=((IPEndPoint)socket.RemoteEndPoint!).Address.MapToIPv4();
            _localEndpoint=socket.LocalEndPoint?.ToString();_remoteEndpoint=socket.RemoteEndPoint?.ToString();
            _closed=CancellationTokenSource.CreateLinkedTokenSource(server._stop.Token);
            _received=Queue(server._options.ReceiveQueueCapacity);_outbound=Queue(server._options.SendQueueCapacity);
            _frames=new(kind,PacketDirection.ClientToServer,server._options.MaximumFrameBytes,server._options.ReceiveChunkBytes);
        }
        private static Channel<FrameEnvelope> Queue(int n)=>Channel.CreateBounded<FrameEnvelope>(new BoundedChannelOptions(n)
        {SingleReader=true,SingleWriter=false,FullMode=BoundedChannelFullMode.Wait,AllowSynchronousContinuations=false});
        private async ValueTask Trace(byte[] raw,string outcome,string? detail=null,PacketDirection direction=PacketDirection.ClientToServer,
            FramePayload? payload=null,Correlation? correlation=null,Exception? exception=null,DiagnosticSessionState? state=null)
        {
            byte? cls=raw.Length>0?raw[0]:null;
            ushort? op=raw.Length>=(_kind==TransportKind.Channel?2:3)
                ? _kind==TransportKind.Channel?raw[1]:System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(1)):null;
            // The mandatory frame sink already owns complete evidence for these
            // successful transport stages. Repeating every one (and high-frequency
            // keepalive/movement/combat/telemetry frames) in the smaller events pool
            // displaces request outcomes and creates avoidable JSON serialization overhead.
            bool quietRoutineSuccess=exception is null && IsQuietRoutineSuccessEvent(op,outcome,detail);
            bool shouldLog=!quietRoutineSuccess && (outcome is not ("Received" or "DispatchStarted" or "SendEnqueued" or "Sending" or "Sent") || exception is not null);
            bool shouldRecord=_server._diagnostics.Accepts(outcome,exception)
                || payload is {DecodeStatus:"Invalid"}
                || !string.IsNullOrEmpty(payload?.ParseError);
            if(!shouldRecord && !shouldLog)return;
            correlation ??=_requestCorrelation.Value;
            var context=RuntimeLogging.Context(_server._runId,_session.Id,correlation?.TraceId,correlation?.RequestTraceId,
                _localEndpoint,_remoteEndpoint,correlation?.RequestClass,correlation?.RequestOpcode,correlation?.RequestSequence,_session.Snapshot);
            context=context with {PreviousSession=correlation?.BeforeState};
            if(state!=null)context=context with {Session=state,CurrentSession=context.Session};
            try
            {
                if(shouldRecord)
                {
                    await _server._diagnostics.RecordAsync(new(DateTimeOffset.UtcNow,Id,_kind.ToString(),direction.ToString(),cls,op,raw,outcome,detail,
                        payload ?? ProjectPayload(raw,direction),context,exception is null ? null : DiagnosticException.Capture(exception)),CancellationToken.None);
                }
                if(shouldLog)
                {
                    using var scope=(exception is null && _hasLogScope.Value) ? null : _server._log.BeginScope(context);
                    bool expectedClose=IsClosing && exception is OperationCanceledException or ChannelClosedException or ObjectDisposedException;
                    _server._log.Log(exception is null || expectedClose ? LogLevel.Information : LogLevel.Error,exception,
                        "FrameOutcome {Connection} {Transport} {Direction} {Class} {Opcode} {Outcome} {Detail} {FrameLength}",
                        Id,_kind,direction,cls,op,outcome,detail,raw.Length);
                }
            }
            catch(Exception evidenceError){_server.RecordDiagnosticFailure(evidenceError);throw;}
        }
        private ValueTask TraceSocketEnd(byte[] raw, SocketException error, PacketDirection direction)
        {
            if (error.SocketErrorCode == SocketError.ConnectionReset)
                return Trace(raw, "PeerDisconnected", nameof(SocketError.ConnectionReset), direction);

            return Trace(raw, "SocketError", error.SocketErrorCode.ToString(), direction, exception: error);
        }

        private static bool IsQuietRoutineSuccessEvent(ushort? op,string outcome,string? detail)
        {
            if(op is 1270 or 1715 or 2001)
            {
                return outcome is "LocalPing" or "LocalClientReportMetadata" or "LocalClientReportObserved"
                    or "Client110NoblesseHpMpSynced"
                    || (outcome=="DispatchCompleted" && IsCleanDispatchDetail(detail));
            }
            if(outcome is "LocalClientReportMetadata" or "LocalClientReportObserved" or "Client110AuxiliaryObserved"
                or "LocalEntryPositionSaved" or "LocalEntryMotionSaved"
                or "LocalEntrySpecialLobbyMovement" or "LocalEntryRaidMovementObserved"
                or "LocalEntryOculusMovementObserved" or "LocalEntryDuelMovementObserved"
                or "LocalEntryDungeonMotionObserved" or "LocalEntryTutorialPositionObserved"
                or "Client110DungeonC38Observed"
                or "LocalDungeonCombatAccepted" or "Client110DungeonCombatAccepted"
                or "LocalDungeonPickupAccepted" or "Client110DungeonPickupAccepted"
                or "LocalDungeonRoomStarted" or "Client110DungeonRoomStarted"
                or "LocalDungeonLoaded" or "Client110DungeonLoaded"
                or "LocalEquipmentDurabilityApplied"
                or "Client110DiscardSkillMaterialConsumed" or "Client110DiscardEquipmentMaterialConsumed"
                or "Client110DiscardSettlementIgnored" or "Client110DiscardReplayed"
                or "Client110ReturnChnMissionAcknowledged"
                or "LocalAncientHeroLuckyBoxOpened" or "LocalEntryOptionsSaved"
                or "Client110AssetsMoved" or "Client110DungeonSpecialRewardCount"
                or "LocalDungeonSelectorOpened" or "Client110DungeonSelectorOpened"
                or "LocalDungeonEntryStarted" or "Client110DungeonEntryStarted"
                or "LocalDungeonSettlementEntered" or "Client110DungeonSettlementEntered"
                or "LocalDungeonSettlementScroll" or "Client110DungeonSettlementScroll"
                or "LocalDungeonSettlementCompleted" or "Client110DungeonSettlementCompleted"
                or "LocalDungeonSettlementResultReplay" or "Client110DungeonSettlementResultReplay")
            {
                return true;
            }
            if(outcome=="DispatchCompleted"
                && op is 15 or 16 or 18 or 19 or 35 or 37 or 38 or 39 or 43 or 45 or 46 or 48 or 69 or 70 or 72 or 117 or 171 or 197 or 283 or 468 or 585 or 623 or 782 or 943 or 1122 or 1256 or 1314 or 1426 or 1561 or 1952 or 2039 or 2055 or 2059 or 2159 or 2161
                && IsCleanDispatchDetail(detail))
            {
                return true;
            }
            return false;
        }
        private static bool IsCleanDispatchDetail(string? detail)
            => detail is not null
               && !detail.Contains("Rejected",StringComparison.Ordinal)
               && !detail.Contains("Failed",StringComparison.Ordinal)
               && !detail.Contains("Error",StringComparison.Ordinal)
               && !detail.Contains("Invalid",StringComparison.Ordinal)
               && !detail.Contains("Unavailable",StringComparison.Ordinal)
               && !detail.Contains("Unsupported",StringComparison.Ordinal)
               && !detail.Contains("Canceled",StringComparison.Ordinal)
               && !detail.Contains("LeaseLost",StringComparison.Ordinal);
        public ValueTask TraceFailureAsync(Exception error)=>Trace(_dispatchRaw,"ConnectionFailure",error.ToString(),
            payload:_dispatchPayload,correlation:_dispatchCorrelation,exception:error);
        public async ValueTask ReportCleanupFailureAsync(Exception error,string phase,Exception primary)
        {
            string detail=System.Text.Json.JsonSerializer.Serialize(new {Phase=phase,PrimaryError=primary.ToString()});
            try {await Trace(_dispatchRaw,"ConnectionCleanupFailed",detail,payload:_dispatchPayload,correlation:_dispatchCorrelation,exception:error);}
            catch(Exception evidenceError)
            {
                // Try the other mandatory channel independently if frame capture itself failed.
                Exception? loggerError=null;
                var context=RuntimeLogging.Context(_server._runId,_session.Id,_dispatchCorrelation?.TraceId,_dispatchCorrelation?.RequestTraceId,
                    _localEndpoint,_remoteEndpoint,_dispatchCorrelation?.RequestClass,_dispatchCorrelation?.RequestOpcode,
                    _dispatchCorrelation?.RequestSequence,_session.Snapshot);
                try
                {
                    using var scope=_server._log.BeginScope(context);
                    _server._log.LogError(error,"ConnectionCleanupFailed {Phase} {Connection} {PrimaryError}",phase,Id,primary.ToString());
                }
                catch(Exception failedLog){loggerError=failedLog;_server.RecordDiagnosticFailure(failedLog);}
                try
                {
                    Console.Error.WriteLine(System.Text.Json.JsonSerializer.Serialize(new {Outcome="ConnectionCleanupEvidenceFallback",Phase=phase,
                        Context=context,PrimaryError=DiagnosticException.Capture(primary),
                        CleanupError=DiagnosticException.Capture(error),EvidenceError=DiagnosticException.Capture(evidenceError),
                        LoggerError=loggerError is null ? null : DiagnosticException.Capture(loggerError)},JsonOptions));
                }
                catch(Exception stderrError){_server.RecordDiagnosticFailure(stderrError);} // Retain the first mandatory evidence failure even if stderr is unavailable.
            }
        }
        private Correlation ReceivedCorrelation(byte[] raw)
        {
            string id=Guid.NewGuid().ToString("N");
            byte? cls=raw.Length>0 ? raw[0] : null;
            ushort? op=raw.Length>=(_kind==TransportKind.Channel?2:3)
                ? _kind==TransportKind.Channel ? raw[1] : System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(1)) : null;
            ushort? sequence=_kind==TransportKind.Game && raw.Length>=13
                ? System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(11)) : null;
            return new(id,id,cls,op,sequence);
        }
        private FramePayload ProjectPayload(byte[] raw,PacketDirection direction)
        {
            // Pre-dispatch/canceled frames have no decoded local. This diagnostic projection is
            // bounded by the existing codec and expansion limits; it never changes acceptance.
            if(raw.Length==0)return new("NotApplicable");
            try
            {
                if(IsClient110Game&&direction==PacketDirection.ClientToServer)
                {
                    var crypto=Volatile.Read(ref _client110Crypto);
                    if(crypto is null)return new("Unavailable",DecodeError:"110CN game crypto not yet initialized");
                    var decoded110=Client110PacketCodec.DecodeGameC2S(raw,crypto,_server._options.MaximumFrameBytes);
                    return new("Decoded",decoded110.Sequence,false,raw.AsSpan(Client110PacketCodec.C2SHeaderSize).ToArray(),decoded110.Body,"client110-ecb");
                }
                return ProjectPayload(PacketCodec.Decode(raw,_kind,direction,_server._options.MaximumFrameBytes));
            }
            catch(ProtocolException ex) {return new("Invalid",DecodeError:ex.Message);}
        }
        private FramePayload ProjectPayload(WirePacket packet)
        {
            byte[] plain=packet.Body;string encoding="wire";
            bool protectedChannel=packet.Transport==TransportKind.Channel && packet.Direction==PacketDirection.ServerToClient && packet.Opcode is 10 or 18;
            ushort? sequence=packet.Transport==TransportKind.Game ? packet.Sequence : null;
            bool compressed=packet.Compressed || protectedChannel;
            try
            {
                if(protectedChannel)
                {
                    encoding="channel-zlib-aes";
                    var state=_session.Snapshot.Get<ChannelHandshakeState>();
                    if(state==null || string.IsNullOrEmpty(state.Key))
                        return new("Unavailable",sequence,compressed,packet.Body,PlainBodyEncoding:encoding,
                            DecodeError:"Channel handshake state is unavailable");
                    plain=ChannelProtection.Unprotect(packet.Body,state.Key);
                }
                else if(packet.Transport==TransportKind.Channel && !(packet.Direction==PacketDirection.ClientToServer && packet.Opcode is 9 or 11 or 17
                    || packet.Direction==PacketDirection.ServerToClient && packet.Opcode==12))
                    return new("Unavailable",Body:packet.Body,DecodeError:"Channel payload encoding is not confirmed");
                else if(packet.Compressed){encoding="zlib";plain=Compression.Expand(packet.Body);}
                return new("Decoded",sequence,compressed,packet.Body,plain,encoding);
            }
            catch(ProtocolException ex)
            {return new("Invalid",sequence,compressed,packet.Body,PlainBodyEncoding:encoding,DecodeError:ex.Message);}
            catch(System.Security.Cryptography.CryptographicException)
            {return new("Invalid",sequence,compressed,packet.Body,PlainBodyEncoding:encoding,DecodeError:"Channel payload decryption failed");}
        }
        public void Cancel()
        {
            // Claim once, then enter the owner/cancellation callbacks without a connection lock.
            // COMMIT retirement can synchronously resume dispatch cancellation; holding a second
            // lock here would invert its order with the owner's publication gate.
            if(Interlocked.Exchange(ref _canceled,1)!=0)return;
            _conquestClose=new(DateTimeOffset.UtcNow,System.Diagnostics.Stopwatch.GetTimestamp());
            try
            {
                Exception? failure=null;
                try {_session.Cancel();}catch(Exception error){failure=error;}
                try {_closed.Cancel();}catch(Exception error){if(failure==null)failure=error;else _cancelSecondary=error;}
                if(failure!=null)System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
            }
            finally {_cancelCompleted.TrySetResult();}
        }
        private bool IsExpectedClose(Exception error)=>!ReferenceEquals(error,Volatile.Read(ref _server._diagnosticFailure))
            && IsClosing && error is OperationCanceledException or ChannelClosedException or ObjectDisposedException or SocketException;
        public async Task RunAsync()
        {
            Task receive=System.Threading.Tasks.Task.CompletedTask,send=receive,monitor=receive,dispatch=receive;
            Exception? failure=null;var secondary=new List<(string Phase,Exception Error)>();
            void Capture(Exception error,string phase)
            {
                if(failure==null)failure=error;
                else if(!ReferenceEquals(failure,error) && !secondary.Any(item=>ReferenceEquals(item.Error,error)))secondary.Add((phase,error));
            }
            async Task Cleanup(string phase,Func<Task> action,bool expectedCancellation=false)
            {
                try {await action();}
                catch(Exception error)
                {
                    if(expectedCancellation && IsExpectedClose(error))return;
                    Capture(error,phase);
                }
            }
            try
            {
                byte[][]? prefetchedFrames=null;
#if !CLIENT110_ONLY
                if(_server._cloudDirectAdmission is {} direct)
                    (_stream,_authenticatedAccount)=await direct.AuthenticateAsync(_socket,_closed.Token);
                else
#endif
                if(_server._client110DirectAdmission is {} direct110 && _kind==TransportKind.Game)
                {
                    var admitted=await direct110.AuthenticateAsync(_socket,_frames,_channelId,_server._udpIdentify?.Endpoint,_server._options.MaximumFrameBytes,_closed.Token);
                    _authenticatedAccount=admitted.Account;
                    _jarBinding=admitted.JarBinding;
                    _client110Crypto=admitted.Crypto;
                    _n1PreSent=true;
                    PeerAddress=admitted.PeerAddress;
                    prefetchedFrames=admitted.PrefetchedFrames;
                }
                else if(_server._cloudAdmission is {} admission)
                    (_authenticatedAccount,PeerAddress)=await admission.AuthenticatePeerAsync(_socket,_closed.Token);
                _playerBinding=_server.Players.BindAuthenticated(_session,_kind,_authenticatedAccount,_channelId,
                    QueueSendCompletedAsync,Cancel,_nativePeerKey==0?0xde509f65:_nativePeerKey);
                if(_server._udpRelay is not null&&_kind==TransportKind.Game&&PeerAddress is not null)
                    _server._relaySources.Add(_session.Id,PeerAddress);
                await Trace([],"Connected",_remoteEndpoint);
                receive=ReceiveAsync(prefetchedFrames);send=SendAsync();monitor=MonitorPeerAsync();dispatch=OpenAndDispatchAsync();
                Task completed=await System.Threading.Tasks.Task.WhenAny(receive,dispatch,send,monitor,_session.Completion);
                await completed;
            }
            catch(CloudDirectAdmissionRejectedException error)
            {
                await Trace([],"CloudAdmissionRejected",error.Message);
            }
            catch(Exception error)
            {
                if(!IsExpectedClose(error))Capture(error,"ConnectionRun");
            }
            finally
            {
                await Cleanup("Cancel",()=>{Cancel();return System.Threading.Tasks.Task.CompletedTask;});
                if(_nativePeerKey!=0)
                {
                    _server._relaySources.Remove(_session.Id);
                    _server._udpIdentify?.UnpinSession(_session.Id);
                    _server._tcpRelay?.Unregister(_nativePeerKey,Id);
                    _server._udpRelay?.RetireSession(_session.Id);
                }
                if(_cancelSecondary!=null)Capture(_cancelSecondary,"ConnectionTokenCancel");
                _received.Writer.TryComplete();_outbound.Writer.TryComplete();
                await Cleanup("SocketShutdown",()=>
                {
                    try {_socket.Shutdown(SocketShutdown.Both);}catch(SocketException){}catch(ObjectDisposedException){}
                    _socket.Dispose();return System.Threading.Tasks.Task.CompletedTask;
                });
                // No diagnostic call may bypass joining a socket task, the business owner, or its lifecycle release.
                await Cleanup("ReceiveJoin",()=>receive,true);await Cleanup("SendJoin",()=>send,true);
                // Complete queued peer receipts before joining a dispatch that may
                // be awaiting one. Required batch/pickup frames keep their pump.
                while(_outbound.Reader.TryRead(out var pendingSend))
                {
                    foreach(var pendingFrame in pendingSend.Batch??[pendingSend])pendingFrame.Receipt?.TrySetCanceled(_closed.Token);
                    await Cleanup("CanceledSendEvidence",()=>Trace(pendingSend.Raw,"CanceledBeforeSend",direction:PacketDirection.ServerToClient,
                        correlation:pendingSend.Correlation,state:pendingSend.State).AsTask());
                }
                await Cleanup("DispatchJoin",()=>dispatch,true);await Cleanup("PeerMonitorJoin",()=>monitor,true);
#if !CLIENT110_ONLY
                if(_stream is not null)await Cleanup("TlsDispose",()=>_stream.DisposeAsync().AsTask());
#endif
                await Cleanup("OwnerJoin",()=>_session.Completion);
                if(_server._aradConquest is {} conquest&&_session.UncertainCommit==null&&_conquestClose is {} end&&AradOnlineFrom(end.Utc,end.Stamp) is {} from
                    &&_session.Snapshot.Get<LocalAccountSnapshot>() is {} closing&&LocalAradConquestService.Active(closing))
                    await Cleanup("ConquestClosed",()=>conquest.CloseAsync(closing,from,end.Utc));
                if(_session.UncertainCommit is {} fault)
                {
                    await Cleanup("CommitUncertaintyEvidence",async()=>
                    {
                        string detail=System.Text.Json.JsonSerializer.Serialize(new
                        {
                            fault.Phase,CommitResult=fault.Result,fault.SessionId,fault.EffectName,
                            Sequence=_dispatchSequence,CommandType=fault.Command.GetType().FullName,
                            Command=SafeCommitCommand(fault.Command),
                            ExceptionType=fault.Cause.GetType().FullName,Exception=fault.Cause.ToString()
                        });
                        await Trace(_dispatchRaw,"CommitOutcomeUnknown",detail,payload:_dispatchPayload,correlation:_dispatchCorrelation,exception:fault.Cause);
                    });
                }
#if !CLIENT110_ONLY
                if(_server._evildomWar is {} war&&_kind==TransportKind.Game)
                    await Cleanup("EvildomWarClosed",()=>war.CloseAsync(Context(),CancellationToken.None));
                if(_server._evildomChallenge is {} challenge&&_kind==TransportKind.Game)
                    await Cleanup("EvildomChallengeClosed",()=>challenge.CloseAsync(Context(),CancellationToken.None));
#endif
                if(_server._parties is {} parties&&_kind==TransportKind.Game)
                    await Cleanup("PartyClosed",()=>parties.ClosedAsync(Context(),CancellationToken.None));
                if(_server._lifecycle!=null)await Cleanup("LifecycleClosed",()=>_server._lifecycle.ClosedAsync(_kind,_session).AsTask());
                await Cleanup("PlayerBindingRetire",()=>_server.Players.RetireAsync(_session).AsTask());
                await Cleanup("SocialPresence",()=>
                {
                    if(_kind==TransportKind.Game)_server._socialPresence?.Refresh(Context());
                    if(_kind==TransportKind.Game)_server._expertShops?.RefreshAll(_server.OnlineGameContexts);
                    return System.Threading.Tasks.Task.CompletedTask;
                });
                await Cleanup("ConnectionClosingEvidence",()=>Trace([],"ConnectionClosing","Owned socket tasks, owner and lifecycle joined").AsTask());
                while(_received.Reader.TryRead(out var frame))
                    await Cleanup("CanceledDispatchEvidence",()=>Trace(frame.Raw,"CanceledBeforeDispatch",correlation:frame.Correlation).AsTask());
                while(_outbound.Reader.TryRead(out var frame))
                    await Cleanup("CanceledSendEvidence",()=>Trace(frame.Raw,"CanceledBeforeSend",direction:PacketDirection.ServerToClient,
                        correlation:frame.Correlation,state:frame.State).AsTask());
                await Cleanup("DisconnectedEvidence",()=>Trace([],"Disconnected").AsTask());
            }
            foreach(var item in secondary)await ReportCleanupFailureAsync(item.Error,item.Phase,failure!);
            if(failure!=null)System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failure).Throw();
        }
        private static object SafeCommitCommand(SessionCommand command)=>command switch
        {
            // These test-only transaction commands contain no credential material and existing
            // commit recovery tools consume their request/revision fields. Other command types
            // are represented by type only; recursive serialization could expose handshake keys.
            CounterCommand counter=>counter,
            AdjustmentCommand adjustment=>adjustment,
            _=>new {Type=command.GetType().FullName}
        };
        private async Task OpenAndDispatchAsync()
        {
            if (_server._lifecycle != null)
            {
                await _server._lifecycle.OpenedAsync(_kind,new(_session,QueueSendAsync,
                    (outcome,detail)=>Trace([],outcome,detail)){AradOnlineSince=AradOnlineSince,ChannelId=_channelId,AuthenticatedAccount=_authenticatedAccount,AdvertisedAddress=_server._options.AdvertisedAddress,NativePartyNotices=_server.NativePartyNotices,NativeChannelInformation=_server.NativeChannelInformation,NativeChannelInformationPreSent=_n1PreSent,Client110Bridge=_server._options.Client110BridgeEnabled,Client110AvatarActions=_server._client110AvatarActions,Client110Fate=_server._client110Fate,PetNames=_server.PetNames,SkillCatalog=_server.SkillCatalog,NativeTownProfile140=_server.NativeTownProfile140,NativePeerKey=_nativePeerKey,RelaySources=_server._relaySources,PeerRoutes=_server._peerRoutes,GamePeerAddress=PeerAddress,UdpIdentify=_server._udpIdentify,TcpRttMs=()=>TcpRttProbe.TryGetMinRttMs(_socket),NativeTcpRelayEndpoint=PeerAddress is null?null:_server._advertisedRelay,IsNativePartyTcpRegistered=()=>_server.IsNativePartyTcpRegistered(_nativePeerKey,_session.Id),NativePeerIdentify=_server._udpIdentify?.Endpoint,OnlinePeers=_server.OnlineGameContexts,FindOnlinePeer=_server.FindOnlineGameContext,TrySendBatch=TryQueueBatch,TrySendProjection=TryQueueProjection,
                        Players=_server.Players,SendCompletedAsync=QueueSendCompletedAsync},_closed.Token);
                _closed.Token.ThrowIfCancellationRequested();
                if(!_server.Players.TryAdmitOpened(_playerBinding!))return;
            }
            if(_kind==TransportKind.Game)_server._socialPresence?.ConnectionOpened(_channelId);
            await DispatchAsync();
        }
        private async Task ReceiveAsync(byte[][]? prefetchedFrames)
        {
            byte[] buffer=new byte[_server._options.ReceiveChunkBytes];
            try
            {
                while(true)
                {
                    // Admission may read more complete frames than fit in the bounded queue.
                    // Let the receive pump wait for dispatch while preserving wire order.
                    IReadOnlyList<byte[]> frames;
                    if(prefetchedFrames is not null)
                    {
                        frames=prefetchedFrames;
                        prefetchedFrames=null;
                    }
                    else
                    {
                        int count=
#if !CLIENT110_ONLY
                            _stream is not null ? await _stream.ReadAsync(buffer,_closed.Token) :
#endif
                            await _socket.ReceiveAsync(buffer,SocketFlags.None,_closed.Token);
                        if(count==0) { _frames.Complete();return; }
                        frames=_frames.Push(buffer.AsSpan(0,count));
                    }
                    var batch=frames.Select(raw=>new FrameEnvelope(raw,ReceivedCorrelation(raw))).ToArray();
                    foreach(var frame in batch) await Trace(frame.Raw,"Received",correlation:frame.Correlation);
                    for(int i=0;i<batch.Length;i++)
                    {
                        try { await _received.Writer.WriteAsync(batch[i],_closed.Token); }
                        catch(OperationCanceledException)
                        { for(int j=i;j<batch.Length;j++)await Trace(batch[j].Raw,"CanceledBeforeEnqueue",correlation:batch[j].Correlation);throw; }
                        catch(ChannelClosedException)
                        { for(int j=i;j<batch.Length;j++)await Trace(batch[j].Raw,"CanceledBeforeEnqueue",correlation:batch[j].Correlation);throw; }
                    }
                }
            }
            catch(ProtocolException ex) { await Trace(_frames.PendingBytes,"RejectedFraming",ex.ToString(),exception:ex); }
            // Completing the queue can resume a pending writer inside a cancellation
            // callback, before linked-token notification finishes. It is still close.
            catch(ChannelClosedException) { }
            catch(Exception ex) when(IsClosing && ex is OperationCanceledException or SocketException or ObjectDisposedException or ChannelClosedException) { }
            catch(SocketException ex) { await TraceSocketEnd(_frames.PendingBytes,ex,PacketDirection.ClientToServer); }
            finally
            {
                Cancel();_received.Writer.TryComplete();
                if(_frames.BufferedBytes!=0) await Trace(_frames.PendingBytes,"IncompleteFrameOnClose","Partial TCP frame was not dispatched");
            }
        }
        private async Task DispatchAsync()
        {
            try
            {
                while(await WaitForRequestAsync())
                {
                    if(!_received.Reader.TryRead(out var frame))continue;
                    byte[] raw=frame.Raw;
                    FramePayload? payload=null;
                    bool pickupBatch=false;
                    var pickupFrames=new List<(FrameEnvelope Frame,WirePacket Packet,FramePayload? Payload,Correlation Correlation)>();
                    var pickupCompleted=new HashSet<int>();
                    try
                    {
                        _dispatchRaw=raw;
                        _dispatchCorrelation=frame.Correlation with {BeforeState=DiagnosticSessionState.Project(_session.Snapshot)};
                        _requestCorrelation.Value=_dispatchCorrelation;
                        _dispatchQueuedPackets=0;
                        _dispatchSequence=null;
                        _dispatchPayload=null;
                        var packet=IsClient110Game
                            ?Client110PacketCodec.DecodeGameC2S(raw,Volatile.Read(ref _client110Crypto),_server._options.MaximumFrameBytes)
                            :PacketCodec.Decode(raw,_kind,PacketDirection.ClientToServer,_server._options.MaximumFrameBytes);
                        long? requestPosition=_kind==TransportKind.Game?_nativeRequestSequence.Observe(packet.Sequence):null;
                        _dispatchSequence=packet.Sequence;
                        _dispatchPayload=payload=IsClient110Game
                            ?new FramePayload("Decoded",packet.Sequence,false,raw.AsSpan(Client110PacketCodec.C2SHeaderSize).ToArray(),packet.Body,"client110-ecb")
                            :ProjectPayload(packet);
                        await Trace(raw,"DispatchStarted",payload:payload);
                        bool partyCommand=_server._parties?.Handles(packet)==true;
#if CLIENT110_ONLY
                        const bool warCommand=false, challengeCommand=false;
#else
                        bool warCommand=_server._evildomWar?.Handles(packet,_channelId)==true;
                        bool challengeCommand=_server._evildomChallenge?.Handles(packet,_channelId)==true;
#endif
                        if(!_server._routes.TryGet(packet.Key,out var handler)&&!partyCommand&&!warCommand&&!challengeCommand)
                        {
                            await Trace(raw,"UnsupportedOpcode","PENDING; no reply sent",payload:payload);
                            await DispatchCompleted(raw,"UnsupportedOpcode","PENDING; no reply sent",payload);continue;
                        }
                        using var scope=BeginTrackedLogScope(RuntimeLogging.Context(_server._runId,_session.Id,frame.Correlation.TraceId,
                            frame.Correlation.RequestTraceId,_localEndpoint,_remoteEndpoint,packet.Class,packet.Opcode,
                            _kind==TransportKind.Game ? packet.Sequence : null,_session.Snapshot));
                        var context=new RouteContext(_session,QueueSendAsync,(outcome,detail)=>Trace(_dispatchRaw,outcome,detail,payload:_dispatchPayload))
                            {AradOnlineSince=AradOnlineSince,ChannelId=_channelId,AuthenticatedAccount=_authenticatedAccount,AdvertisedAddress=_server._options.AdvertisedAddress,NativePartyNotices=_server.NativePartyNotices,NativeRequestPosition=requestPosition,
                                NativeRequestIsNew=_kind==TransportKind.Game?_nativeRequestSequence.IsNew:null,
                                Players=_server.Players,SendCompletedAsync=QueueSendCompletedAsync,
                                NativeChannelInformation=_server.NativeChannelInformation,Client110Bridge=_server._options.Client110BridgeEnabled,Client110AvatarActions=_server._client110AvatarActions,Client110Fate=_server._client110Fate,PetNames=_server.PetNames,SkillCatalog=_server.SkillCatalog,NativeTownProfile140=_server.NativeTownProfile140,NativePeerKey=_nativePeerKey,RelaySources=_server._relaySources,PeerRoutes=_server._peerRoutes,GamePeerAddress=PeerAddress,UdpIdentify=_server._udpIdentify,TcpRttMs=()=>TcpRttProbe.TryGetMinRttMs(_socket),NativeTcpRelayEndpoint=PeerAddress is null?null:_server._advertisedRelay,IsNativePartyTcpRegistered=()=>_server.IsNativePartyTcpRegistered(_nativePeerKey,_session.Id),NativePeerIdentify=_server._udpIdentify?.Endpoint,
                                OnlinePeers=_server.OnlineGameContexts,FindOnlinePeer=_server.FindOnlineGameContext,TrySendBatch=TryQueueBatch,TrySendProjection=TryQueueProjection,
                                MoveAppearance=_appearance.ChangedAsync,RecentOutboundFrames=SnapshotRecentOutbound};
                        if(IsClient110Game&&packet is {Transport:TransportKind.Game,Class:1,Opcode:39}&&!partyCommand&&!warCommand&&!challengeCommand)
                            context=context with {DungeonDeaths=new(async()=>
                            {
                                if(pickupBatch)throw new InvalidOperationException("Death frames were already collected");
                                pickupBatch=true;
                                pickupFrames.Add((frame,packet,payload,_dispatchCorrelation!));
                                int available=Math.Min(_received.Reader.Count,LocalDungeonCombatExecutor.MaximumBatchItems-1);
                                for(int index=0;index<available&&_received.Reader.TryPeek(out var next);index++)
                                {
                                    WirePacket decoded;
                                    try
                                    {
                                        if(next.Raw.Length<Client110PacketCodec.C2SHeaderSize
                                            ||next.Raw[0]!=1
                                            ||System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(next.Raw.AsSpan(1,2))!=39)
                                            break;
                                        decoded=Client110PacketCodec.DecodeGameC2S(next.Raw,Volatile.Read(ref _client110Crypto),_server._options.MaximumFrameBytes);
                                        if(decoded is not {Transport:TransportKind.Game,Class:1,Opcode:39})break;
                                        _=Client110DungeonPackets.ReadMonsterDeath(decoded.Body);
                                    }
                                    catch(ProtocolException){break;}
                                    if(!_received.Reader.TryRead(out var taken)||!ReferenceEquals(taken,next))
                                        throw new InvalidOperationException("The single-reader death queue changed during collection");
                                    _nativeRequestSequence.Observe(decoded.Sequence);
                                    var nextPayload=new FramePayload("Decoded",decoded.Sequence,false,next.Raw.AsSpan(Client110PacketCodec.C2SHeaderSize).ToArray(),decoded.Body,"client110-ecb");
                                    pickupFrames.Add((next,decoded,nextPayload,next.Correlation with
                                        {BeforeState=DiagnosticSessionState.Project(_session.Snapshot)}));
                                }
                                foreach(var pending in pickupFrames.Skip(1))
                                    await Trace(pending.Frame.Raw,"DispatchStarted",payload:pending.Payload,correlation:pending.Correlation);
                                return pickupFrames.Select(item=>item.Packet).ToArray();
                            },async(index,action)=>
                            {
                                var current=pickupFrames[index];raw=_dispatchRaw=current.Frame.Raw;
                                payload=_dispatchPayload=current.Payload;_dispatchCorrelation=current.Correlation;
                                _dispatchSequence=current.Packet.Sequence;_requestCorrelation.Value=current.Correlation;
                                _dispatchQueuedPackets=0;
                                using var itemScope=_server._log.BeginScope(RuntimeLogging.Context(_server._runId,_session.Id,
                                    current.Correlation.TraceId,current.Correlation.RequestTraceId,_localEndpoint,_remoteEndpoint,
                                    current.Packet.Class,current.Packet.Opcode,current.Packet.Sequence,_session.Snapshot));
                                var projected=await action();
                                await Trace(raw,projected.Outcome,projected.Detail,payload:payload);
                                await DispatchCompleted(raw,projected.Outcome,projected.Detail,payload);
                                pickupCompleted.Add(index);return projected;
                            })};
                        if(packet is {Transport:TransportKind.Game,Class:1,Opcode:43})
                            context=context with {DungeonPickups=new(async()=>
                            {
                                if(pickupBatch)throw new InvalidOperationException("Pickup frames were already collected");
                                pickupBatch=true;
                                pickupFrames.Add((frame,packet,payload,_dispatchCorrelation!));
                                // Freeze the currently buffered count. There is no wait for
                                // more input, and a different opcode or malformed C43 is a barrier.
                                int available=Math.Min(_received.Reader.Count,LocalDungeonPickupExecutor.MaximumBatchItems-1);
                                for(int index=0;index<available&&_received.Reader.TryPeek(out var next);index++)
                                {
                                    WirePacket decoded;
                                    try
                                    {
                                        if(IsClient110Game)
                                        {
                                            if(next.Raw.Length<Client110PacketCodec.C2SHeaderSize
                                                ||next.Raw[0]!=1
                                                ||System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(next.Raw.AsSpan(1,2))!=43)
                                                break;
                                            decoded=Client110PacketCodec.DecodeGameC2S(next.Raw,Volatile.Read(ref _client110Crypto),_server._options.MaximumFrameBytes);
                                        }
                                        else
                                        {
                                            decoded=PacketCodec.Decode(next.Raw,_kind,PacketDirection.ClientToServer,_server._options.MaximumFrameBytes);
                                        }
                                        if(decoded is not {Transport:TransportKind.Game,Class:1,Opcode:43})break;
                                        _=LocalDungeonDropPackets.ReadPickup(decoded.Body);
                                    }
                                    catch(ProtocolException){break;}
                                    if(!_received.Reader.TryRead(out var taken)||!ReferenceEquals(taken,next))
                                        throw new InvalidOperationException("The single-reader pickup queue changed during collection");
                                    _nativeRequestSequence.Observe(decoded.Sequence);
                                    var nextPayload=IsClient110Game
                                        ?new FramePayload("Decoded",decoded.Sequence,false,next.Raw.AsSpan(Client110PacketCodec.C2SHeaderSize).ToArray(),decoded.Body,"client110-ecb")
                                        :ProjectPayload(decoded);
                                    pickupFrames.Add((next,decoded,nextPayload,next.Correlation with
                                        {BeforeState=DiagnosticSessionState.Project(_session.Snapshot)}));
                                }
                                foreach(var pending in pickupFrames.Skip(1))
                                    await Trace(pending.Frame.Raw,"DispatchStarted",payload:pending.Payload,correlation:pending.Correlation);
                                return pickupFrames.Select(item=>item.Packet).ToArray();
                            },async(index,action)=>
                            {
                                var current=pickupFrames[index];raw=_dispatchRaw=current.Frame.Raw;
                                payload=_dispatchPayload=current.Payload;_dispatchCorrelation=current.Correlation;
                                _dispatchSequence=current.Packet.Sequence;_requestCorrelation.Value=current.Correlation;
                                _dispatchQueuedPackets=0;
                                using var itemScope=_server._log.BeginScope(RuntimeLogging.Context(_server._runId,_session.Id,
                                    current.Correlation.TraceId,current.Correlation.RequestTraceId,_localEndpoint,_remoteEndpoint,
                                    current.Packet.Class,current.Packet.Opcode,current.Packet.Sequence,_session.Snapshot));
                                var projected=await action();
                                await Trace(raw,projected.Outcome,projected.Detail,payload:payload);
                                await DispatchCompleted(raw,projected.Outcome,projected.Detail,payload);
                                pickupCompleted.Add(index);return projected;
                            })};
                        var beforeDispatch=_session.Snapshot;
                        if(packet is {Transport:TransportKind.Game,Class:1,Opcode:3 or 4 or 7}&&_server._aradConquest is {} conquest
                            &&!await LocalAradConquestModule.CheckpointAsync(context,conquest.Catalog,DateTimeOffset.UtcNow,false,_closed.Token))
                            throw new InvalidDataException("Conquest checkpoint failed while leaving the character");
                        if(packet is {Transport:TransportKind.Game,Class:1,Opcode:19})_appearance.BeginMove();
                        RouteResult result;
                        try
                        {
#if !CLIENT110_ONLY
                            var warResult=_server._evildomWar is {} war?await war.HandleAsync(packet,context,_closed.Token):null;
                            var challengeResult=warResult is null&&_server._evildomChallenge is {} challenge?await challenge.HandleAsync(packet,context,_closed.Token):null;
                            result=warResult??challengeResult??
#else
                            result=
#endif
                                (_server._parties is {} parties&&packet.Transport==TransportKind.Game
                                ?await parties.HandleAsync(packet,handler,context,_closed.Token)
                                :await handler.HandleAsync(packet,context,_closed.Token));
                        }
                        catch(LocalSharedDungeonCommandRejectedException refusal) when(packet is {Transport:TransportKind.Game,Class:1}
                            &&_session.Snapshot.Active&&_session.UncertainCommit is null)
                        {
                            // Only an explicit, pre-execution refusal has this type. A module with
                            // a native failure reply should return its typed outcome in the guard.
                            await context.SendAsync(PacketCodec.EncodeGame(PacketDirection.ServerToClient,0,LocalServerNoticePackets.Opcode,
                                packet.Sequence,LocalServerNoticePackets.Announcement("当前组队副本中无法执行此操作。")),_closed.Token);
                            result=new("LocalPartyDungeonRejected",refusal.Message);
                        }
                        ObserveAradPresence();
#if !CLIENT110_ONLY
                        if(!_server._options.Client110BridgeEnabled&&_server._evildomWar is {} counters)await counters.SyncCountersAsync(packet,context,_closed.Token);
#endif
                        if(packet.Class==1&&packet.Opcode==19)_appearance.MoveCompleted();
                        if(_kind==TransportKind.Game&&beforeDispatch.Get<LocalAccountSnapshot>() is {} priorAdventure
                            &&_session.Snapshot.Get<LocalAccountSnapshot>() is {} afterAdventure&&priorAdventure.Epoch==afterAdventure.Epoch
                            &&priorAdventure.Selected?.Id==afterAdventure.Selected?.Id&&!ReferenceEquals(priorAdventure,afterAdventure))
                        {
                            if(packet.Opcode is not (1406 or 1491 or LocalAdventurePackets.AccountFlagUpgradeOpcode)
                                &&!ReferenceEquals(priorAdventure.Adventure,afterAdventure.Adventure))
                            {
                                if(_server._options.Client110BridgeEnabled)
                                {
                                    if(priorAdventure.Adventure.Points0!=afterAdventure.Adventure.Points0
                                        ||priorAdventure.Adventure.Level!=afterAdventure.Adventure.Level
                                        ||!priorAdventure.Adventure.SameAccountFlag(afterAdventure.Adventure))
                                        await context.SendAsync(PacketCodec.EncodeGame(PacketDirection.ServerToClient,0,LocalAdventurePackets.ProfileNotice,
                                            packet.Sequence,Client110AccountFlagModule.BuildProfile110(afterAdventure,ack:false,mode:1)),_closed.Token);
                                }
#if !CLIENT110_ONLY
                                else if(_server.AdventureDirectory is {} directory&&afterAdventure.Adventure.Name!=null
                                    &&priorAdventure.Adventure.Points0!=afterAdventure.Adventure.Points0)
                                    await context.SendAsync(PacketCodec.EncodeGame(PacketDirection.ServerToClient,0,LocalAdventurePackets.ProfileNotice,
                                        packet.Sequence,LocalAdventureModule.Profile(afterAdventure,directory,false)),_closed.Token);
#endif
                                if(priorAdventure.Adventure.Level!=afterAdventure.Adventure.Level
                                    ||priorAdventure.Adventure.LevelExperience!=afterAdventure.Adventure.LevelExperience
                                    ||priorAdventure.Adventure.CapsuleCharge!=afterAdventure.Adventure.CapsuleCharge)
                                    await LocalAdventureEconomyModule.SendProgressAsync(context,afterAdventure,packet.Sequence,_closed.Token);
                            }
                            if(_server.AdventureDirectory is {} challenges)
                                await LocalAdventureModule.SendChallengeLevelChangesAsync(context,priorAdventure,afterAdventure,challenges,packet.Sequence,_closed.Token);
                        }
                        _appearance.CheckScene(context);
                        if(!pickupBatch)await Trace(raw,result.Outcome,result.Detail,payload:payload);
                        if(_kind==TransportKind.Game&&(packet.Opcode is 3 or 4 or 5 or 7 or 15 or 16 or 35 or 37 or 42 or 44 or 120 or 237 or 507
                            or LocalEntryPackets.MotionOpcode or LocalEntryPackets.TownChangeOpcode or LocalEntryPackets.RoomReturnOpcode
                            ||LocalTownVisibility.IndexedRaidChannel(_channelId)&&(packet.Opcode==1715||beforeDispatch.Get<LocalChannelState>()!=_session.Snapshot.Get<LocalChannelState>()
                                ||beforeDispatch.Get<LocalRaidState>()?.RaidId!=_session.Snapshot.Get<LocalRaidState>()?.RaidId
                                ||beforeDispatch.Get<LocalDungeonState>()?.Phase!=_session.Snapshot.Get<LocalDungeonState>()?.Phase)))
                            _server._socialPresence?.Refresh(Context(),movement:packet.Opcode is 35 or LocalEntryPackets.MotionOpcode);
                        if(_kind==TransportKind.Game&&_server._expertShops is {} expertShops
                            &&(result.Outcome=="LocalExpertJobShopServed"||LocalExpertJobShopProjection.SceneOrStallChanged(context,beforeDispatch)))
                            expertShops.RefreshAll(_server.OnlineGameContexts);
                        if(!pickupBatch)await DispatchCompleted(raw,result.Outcome,result.Detail,payload);
                    }
                    catch(ProtocolException ex)
                    {
                        payload=payload is {} decoded ? decoded with {ParseError=ex.Message} : null;
                        // 110CN 防断线护栏：若底层帧头与 AES/CRC 解密已成功（payload 具备 client110-ecb 明文）且会话正常在线、
                        // 无悬挂提交、非租约退役错误，则仅记录结构化告警并跳过该条异常业务请求，不强制掐断玩家 TCP 连接。
                        if(IsClient110Game&&payload is {PlainBodyEncoding:"client110-ecb"}&&_session.Snapshot.Active&&_session.UncertainCommit is null
                            &&!ex.Message.Contains("retired",StringComparison.OrdinalIgnoreCase)
                            &&!ex.Message.Contains("LeaseLost",StringComparison.OrdinalIgnoreCase))
                        {
                            await Trace(raw,"RejectedProtocolGuarded",ex.Message,payload:payload,exception:ex);
                            await DispatchCompleted(raw,"RejectedProtocolGuarded",ex.Message,payload);
                            continue;
                        }
                        await Trace(raw,"RejectedProtocol",ex.Message,payload:payload,exception:ex);
                        await DispatchCompleted(raw,"RejectedProtocol",ex.Message,payload);Cancel();return;
                    }
                    catch(OperationCanceledException ex)
                    {await Trace(raw,"CanceledDuringDispatch",payload:payload,exception:ex);await DispatchCompleted(raw,"Canceled",ex.Message,payload);throw;}
                    catch(ChannelClosedException ex) when(IsClosing)
                    {await Trace(raw,"CanceledDuringDispatch",payload:payload,exception:ex);await DispatchCompleted(raw,"Canceled",ex.Message,payload);return;}
                    catch(Exception) when(_session.UncertainCommit!=null) {return;} // Recorded once after owner cleanup.
                    catch(Exception ex) {await Trace(raw,"DispatchFailed",ex.ToString(),payload:payload,exception:ex);throw;}
                    finally
                    {
                        _requestCorrelation.Value=null;
                        for(int index=0;index<pickupFrames.Count;index++)
                            if(!pickupCompleted.Contains(index)&&!ReferenceEquals(pickupFrames[index].Frame.Raw,raw))
                                await Trace(pickupFrames[index].Frame.Raw,"CanceledDuringPickupBatch",
                                    payload:pickupFrames[index].Payload,correlation:pickupFrames[index].Correlation);
                    }
                }
            }
            catch(OperationCanceledException) when(IsClosing) { }
            finally { Cancel(); }
        }
        private ValueTask DispatchCompleted(byte[] raw,string result,string? reason,FramePayload? payload)
        {
            if(!_server._diagnostics.Accepts("DispatchCompleted")
                && payload is not {DecodeStatus:"Invalid"} && string.IsNullOrEmpty(payload?.ParseError))
            {
                ushort? op=raw.Length>=(_kind==TransportKind.Channel?2:3)
                    ? _kind==TransportKind.Channel?raw[1]:System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(1)):null;
                if(IsQuietRoutineSuccessEvent(op,"DispatchCompleted",result)
                    && (reason is null || IsCleanDispatchDetail(reason)))
                {
                    return ValueTask.CompletedTask;
                }
            }
            return Trace(raw,"DispatchCompleted",
                System.Text.Json.JsonSerializer.Serialize(new {Result=result,Reason=reason,QueuedPackets=Volatile.Read(ref _dispatchQueuedPackets)}),payload:payload);
        }
        private async ValueTask<bool> WaitForRequestAsync()
        {
            while(true)
            {
                var now=_server._clock.GetUtcNow();
                long stamp=System.Diagnostics.Stopwatch.GetTimestamp();
                var account=_session.Snapshot.Get<LocalAccountSnapshot>();
                if(_server._aradConquest is {} conquest&&LocalAradConquestService.Active(account)&&Context().AradOnlineSince.HasValue)
                {
                    _nextConquestTick??=stamp+60*System.Diagnostics.Stopwatch.Frequency;
                    if(stamp>=_nextConquestTick)
                    {
                        bool saved=await LocalAradConquestModule.CheckpointAsync(Context(),conquest.Catalog,now,true,_closed.Token);
                        ObserveAradPresence();
                        _nextConquestTick=stamp+(saved?60:5)*System.Diagnostics.Stopwatch.Frequency;
                    }
                }
                else _nextConquestTick=null;
                TimeSpan? dailyResetDelay=null;
                if(_kind==TransportKind.Game&&account?.Selected is {Gameplay.Initialized:true} activeChar
                    &&LocalEntryRules.Owns(account,_session.Id))
                {
                    long today=LocalProgressionRules.DayKey(now);
                    bool fatigueLimitChanged=activeChar.Gameplay.Progression.FatigueLimit!=LocalPremiumRules.EffectiveFatigueLimit(account.Premium,now);
                    if(_observedDailyFatigue is not {} obs||obs.Account!=account.Account||obs.Epoch!=account.Epoch||obs.Character!=activeChar.Id)
                    {
                        _observedDailyFatigue=(account.Account,account.Epoch,activeChar.Id,today);
                        _nextDailyFatigueRetryStamp=null;
                    }
                    else if(today>obs.DayKey||fatigueLimitChanged)
                    {
                        if(_nextDailyFatigueRetryStamp is null||stamp>=_nextDailyFatigueRetryStamp.Value)
                        {
                            bool done=await LocalFatigueItemModule.TryAutoRefreshOnlineDailyFatigueAsync(Context(),now,_closed.Token,obs.DayKey);
                            if(done)
                            {
                                _observedDailyFatigue=obs with {DayKey=today};
                                _nextDailyFatigueRetryStamp=null;
                            }
                            else
                            {
                                _nextDailyFatigueRetryStamp=stamp+5*System.Diagnostics.Stopwatch.Frequency;
                            }
                        }
                    }
                    if(_nextDailyFatigueRetryStamp is {} retryStamp)
                    {
                        var retryDue=System.Diagnostics.Stopwatch.GetElapsedTime(stamp,retryStamp);
                        dailyResetDelay=retryDue>TimeSpan.Zero?retryDue:TimeSpan.FromMilliseconds(50);
                    }
                    else
                    {
                        var untilReset=LocalProgressionRules.TimeUntilNextDailyReset(now);
                        if(account.Premium.BlackDiamondExpiresAt>0)
                        {
                            var blackDiamondRemaining=DateTimeOffset.FromUnixTimeSeconds(account.Premium.BlackDiamondExpiresAt)-now;
                            if(blackDiamondRemaining>TimeSpan.Zero&&blackDiamondRemaining<untilReset)
                                untilReset=blackDiamondRemaining+TimeSpan.FromMilliseconds(50);
                        }
                        dailyResetDelay=untilReset>TimeSpan.FromHours(1)?TimeSpan.FromHours(1):untilReset;
                    }
                }
                else
                {
                    _observedDailyFatigue=null;
                    _nextDailyFatigueRetryStamp=null;
                }
                var delay=_appearance.Remaining;
                if(delay<=TimeSpan.Zero){_appearance.Flush(Context());continue;}
                if(_nextConquestTick is {} tick)
                {
                    var due=System.Diagnostics.Stopwatch.GetElapsedTime(stamp,tick);
                    if(delay==null||due<delay)delay=due;
                }
                if(dailyResetDelay is {} resetDue&&(delay==null||resetDue<delay))
                    delay=resetDue;
                if(delay==null)return await _received.Reader.WaitToReadAsync(_closed.Token);
                if(_received.Reader.TryPeek(out _))return true;
                using var quiet=CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
                quiet.CancelAfter(delay.Value);
                try{return await _received.Reader.WaitToReadAsync(quiet.Token);}
                catch(OperationCanceledException) when(!_closed.IsCancellationRequested){}
            }
        }
        private bool TryReserveOutboundBytes(long bytes,bool allowSingleOversized=false)
        {
            if(bytes<=0)return true;
            long limit=_server._options.MaxOutboundPendingBytes;
            while(true)
            {
                long current=Volatile.Read(ref _outboundPendingBytes);
                long next=current+bytes;
                if(next>limit&&!(allowSingleOversized&&current==0))
                    return false;
                if(Interlocked.CompareExchange(ref _outboundPendingBytes,next,current)==current)
                    return true;
            }
        }
        private void ReleaseOutboundBytes(long bytes)
        {
            if(bytes<=0)return;
            while(true)
            {
                long current=Volatile.Read(ref _outboundPendingBytes);
                long next=Math.Max(0,current-bytes);
                if(Interlocked.CompareExchange(ref _outboundPendingBytes,next,current)==current)
                    return;
            }
        }
        private bool TryQueueBatch(IReadOnlyList<byte[]> frames,Func<bool> guard)
            =>TryQueueBatchCore(frames,guard,0,null);
        private bool TryQueueProjection(IReadOnlyList<byte[]> frames,Func<bool> guard,Action sent)
            =>TryQueueBatchCore(frames,guard,1,sent);
        private bool TryQueueBatchCore(IReadOnlyList<byte[]> frames,Func<bool> guard,int minimumFrames,Action? sent)
        {
            if(IsClosing||!guard())return false;
            int count=frames.Count;
            if(count<minimumFrames||count>32)throw new ArgumentOutOfRangeException(nameof(frames));
            if(count==0)return true;
            long bytes=0;
            var batch=new FrameEnvelope[count];
            var state=DiagnosticSessionState.Project(_session.Snapshot);
            for(int index=0;index<count;index++)
            {
                var raw=frames[index];
                PacketCodec.Validate(raw,_kind,PacketDirection.ServerToClient,_server._options.MaximumFrameBytes);
                bytes+=raw.Length;
                if(bytes>_server._options.MaximumFrameBytes)throw new ProtocolException("Required projection exceeds its bounded batch byte capacity");
                var correlation=new Correlation(Guid.NewGuid().ToString("N"),null,null,null,null);
                // Required broadcasts share immutable bytes. A projection caller may reuse its
                // buffers as soon as enqueue returns, including frames before the final callback.
                var queued=sent is null?raw:(byte[])raw.Clone();
                batch[index]=new(queued,correlation,state,guard,index==count-1?sent:null);
            }
            if(!TryReserveOutboundBytes(bytes))
            {
                Cancel();return false;
            }
            // One queue entry owns the complete, byte-bounded native sequence.
            if(_outbound.Writer.TryWrite(new([],batch[0].Correlation,state,Batch:batch)))return true;
            ReleaseOutboundBytes(bytes);
            Cancel();return false;
        }
        private ValueTask QueueSendAsync(byte[] raw,CancellationToken token)=>QueueSendCoreAsync(raw,null,null,token);
        private async ValueTask QueueSendCompletedAsync(byte[] raw,Func<bool>? guard,CancellationToken token)
        {
            var receipt=new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try{await QueueSendCoreAsync(raw,guard,receipt,token);}
            catch{_=receipt.Task.Exception;throw;}
            await receipt.Task;
        }
        private async ValueTask QueueSendCoreAsync(byte[] raw,Func<bool>? guard,TaskCompletionSource? receipt,CancellationToken token)
        {
            var request=_requestCorrelation.Value;
            var correlation=new Correlation(Guid.NewGuid().ToString("N"),request?.TraceId,request?.RequestClass,request?.RequestOpcode,request?.RequestSequence,request?.BeforeState);
            var state=DiagnosticSessionState.Project(_session.Snapshot);
            bool reserved=false;
            try
            {
                PacketCodec.Validate(raw,_kind,PacketDirection.ServerToClient,_server._options.MaximumFrameBytes);
                if(!_session.Snapshot.Active) throw new OperationCanceledException("Session closed");
                if(!TryReserveOutboundBytes(raw.Length,allowSingleOversized:true))
                {
                    Cancel();
                    throw new IOException("Outbound byte budget exceeded");
                }
                reserved=true;
                using var linked=CancellationTokenSource.CreateLinkedTokenSource(token,_closed.Token);
                await _outbound.Writer.WriteAsync(new((byte[])raw.Clone(),correlation,state,Guard:guard,Receipt:receipt,
                    SendToken:receipt is null?default:token),linked.Token);
                reserved=false;
                if(request!=null)Interlocked.Increment(ref _dispatchQueuedPackets);
                await Trace(raw,"SendEnqueued",direction:PacketDirection.ServerToClient,correlation:correlation,state:state);
            }
            catch(Exception ex)
            {
                if(reserved)ReleaseOutboundBytes(raw.Length);
                receipt?.TrySetException(ex);await Trace(raw,"SendEnqueueFailed",ex.ToString(),PacketDirection.ServerToClient,correlation:correlation,exception:ex,state:state);throw;
            }
        }
        private async Task SendAsync()
        {
            const int CoalesceMaxBytes=65536;
            const int CoalesceMaxFrames=128;
            var pending=new List<FrameEnvelope>(16);
            try
            {
                while(await _outbound.Reader.WaitToReadAsync(_closed.Token))
                {
                    pending.Clear();
                    int queuedBytes=0;
                    while(pending.Count<CoalesceMaxFrames&&queuedBytes<CoalesceMaxBytes&&_outbound.Reader.TryRead(out var envelope))
                    {
                        if(envelope.Batch is {} batch)
                        {
                            long batchBytes=0;
                            for(int i=0;i<batch.Length;i++)
                            {
                                pending.Add(batch[i]);
                                batchBytes+=batch[i].Raw.Length;
                                queuedBytes+=batch[i].Raw.Length;
                            }
                            ReleaseOutboundBytes(batchBytes);
                        }
                        else
                        {
                            pending.Add(envelope);
                            queuedBytes+=envelope.Raw.Length;
                            ReleaseOutboundBytes(envelope.Raw.Length);
                        }
                    }
                    if(pending.Count==0)continue;
                    if(pending.Count>1&&_kind==TransportKind.Game)
                        CoalesceTownMoveFrames(pending);
                    if(pending.Count==1)
                    {
                        if(!await SendFrameAsync(pending[0]))return;
                    }
                    else if(!await SendCoalescedFramesAsync(pending,CoalesceMaxBytes))
                    {
                        return;
                    }
                }
            }
            catch(Exception ex) when(IsClosing && ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
            catch(SocketException ex) { await TraceSocketEnd([],ex,PacketDirection.ServerToClient); }
            finally
            {
                // Dispatch may be awaiting a later frame already removed from the
                // channel. Preserve any completed write or failure from this batch.
                foreach(var frame in pending)frame.Receipt?.TrySetCanceled();
                Interlocked.Exchange(ref _outboundPendingBytes,0);
                Cancel();
            }
        }
        internal static int CoalesceTownMoveFramesForTest(List<byte[]> rawFrames)
        {
            var list=new List<FrameEnvelope>(rawFrames.Count);
            foreach(var raw in rawFrames)
                list.Add(new(raw,new("t",null,null,null,null),null));
            int removed=CoalesceTownMoveFrames(list);
            rawFrames.Clear();
            for(int i=0;i<list.Count;i++)rawFrames.Add(list[i].Raw);
            return removed;
        }
        private static int CoalesceTownMoveFrames(List<FrameEnvelope> pending)
        {
            if(pending.Count<2)return 0;
            // Only a plain, intermediate step can be superseded. Never bridge a
            // receipt, a scene transition, or the actor's own removal.
            Dictionary<ushort,(int Index,ushort Opcode)>? steps=null;
            bool[]? dropped=null;
            int removed=0;
            for(int i=0;i<pending.Count;i++)
            {
                var frame=pending[i];
                if(frame.Receipt is not null||frame.OnSent is not null||frame.SendToken.CanBeCanceled
                    ||!LocalSocialPresencePackets.TryClassifyTownUpdate(frame.Raw,out var actor,out var opcode,out var replaceable))
                {
                    steps?.Clear();
                    continue;
                }
                if(steps is not null&&steps.Remove(actor,out var prior)&&prior.Opcode==opcode)
                {
                    dropped??=new bool[pending.Count];
                    dropped[prior.Index]=true;
                    removed++;
                }
                if(replaceable)
                {
                    steps??=new(4);
                    steps[actor]=(i,opcode);
                }
            }
            if(removed==0)return 0;
            int write=0;
            for(int i=0;i<pending.Count;i++)
                if(!dropped![i])pending[write++]=pending[i];
            pending.RemoveRange(write,pending.Count-write);
            return removed;
        }
        private async ValueTask<int> WriteSocketWithTimeoutAsync(ReadOnlyMemory<byte> slice)
        {
            int timeoutMs=_server._options.SendWriteTimeoutMilliseconds;
            if(timeoutMs<=0)
            {
#if !CLIENT110_ONLY
                if(_stream is not null)
                {
                    await _stream.WriteAsync(slice,_closed.Token);
                    return slice.Length;
                }
#endif
                return await _socket.SendAsync(slice,SocketFlags.None,_closed.Token);
            }
            using var writeTimeout=CancellationTokenSource.CreateLinkedTokenSource(_closed.Token);
            writeTimeout.CancelAfter(timeoutMs);
            try
            {
#if !CLIENT110_ONLY
                if(_stream is not null)
                {
                    await _stream.WriteAsync(slice,writeTimeout.Token);
                    return slice.Length;
                }
#endif
                return await _socket.SendAsync(slice,SocketFlags.None,writeTimeout.Token);
            }
            catch(OperationCanceledException) when(!_closed.IsCancellationRequested&&writeTimeout.IsCancellationRequested)
            {
                throw new TimeoutException($"Outbound socket write timed out after {timeoutMs}ms");
            }
        }
        private async Task<bool> SendCoalescedFramesAsync(List<FrameEnvelope> frames,int maxChunkBytes)
        {
            var chunk=new List<(FrameEnvelope Frame,byte[] Wire,FramePayload? Payload)>(frames.Count);
            int chunkBytes=0;
            for(int index=0;index<frames.Count;index++)
            {
                var frame=frames[index];
                // A preceding write or completion callback may invalidate this frame.
                // Flush ordinary traffic before checking eligibility at the actual write.
                if(frame.Guard is not null || frame.SendToken.CanBeCanceled)
                {
                    if(chunk.Count>0)
                    {
                        if(!await FlushCoalescedChunkAsync(chunk,chunkBytes))return false;
                        chunk.Clear();
                        chunkBytes=0;
                    }
                    if(!await SendFrameAsync(frame))return false;
                    continue;
                }
                byte[] raw=frame.Raw;
                FramePayload? payload=null;
                byte[] wire;
                try
                {
                    payload=_server._diagnostics.Accepts("Sending") ? ProjectPayload(raw,PacketDirection.ServerToClient) : null;
                    if(!_session.Snapshot.Active)
                    {
                        if(chunk.Count>0&&!await FlushCoalescedChunkAsync(chunk,chunkBytes))return false;
                        chunk.Clear();chunkBytes=0;
                        frame.Receipt?.TrySetCanceled();await Trace(raw,"CanceledBeforeSend",direction:PacketDirection.ServerToClient,payload:payload,correlation:frame.Correlation,state:frame.State);return false;
                    }
                    await Trace(raw,"Sending",direction:PacketDirection.ServerToClient,payload:payload,correlation:frame.Correlation,state:frame.State);
                    wire=EncodeOutboundWire(raw);
                }
                catch(Exception ex)
                {
                    if(chunk.Count>0)await FlushCoalescedChunkAsync(chunk,chunkBytes);
                    frame.Receipt?.TrySetException(ex);
                    await Trace(raw,"SendFailed",$"sent=0/{raw.Length}; {ex}",PacketDirection.ServerToClient,payload,frame.Correlation,ex,frame.State);
                    throw;
                }
                if(chunk.Count>0&&chunkBytes+wire.Length>maxChunkBytes)
                {
                    if(!await FlushCoalescedChunkAsync(chunk,chunkBytes))return false;
                    chunk.Clear();chunkBytes=0;
                }
                chunk.Add((frame,wire,payload));
                chunkBytes+=wire.Length;
            }
            if(chunk.Count>0&&!await FlushCoalescedChunkAsync(chunk,chunkBytes))return false;
            return true;
        }
        private async Task<bool> FlushCoalescedChunkAsync(List<(FrameEnvelope Frame,byte[] Wire,FramePayload? Payload)> chunk,int totalBytes)
        {
            byte[] combined;
            if(chunk.Count==1)
            {
                combined=chunk[0].Wire;
            }
            else
            {
                combined=new byte[totalBytes];
                int offset=0;
                for(int i=0;i<chunk.Count;i++)
                {
                    Buffer.BlockCopy(chunk[i].Wire,0,combined,offset,chunk[i].Wire.Length);
                    offset+=chunk[i].Wire.Length;
                }
            }
            int sent=0;
            try
            {
                while(sent<combined.Length)
                {
                    if(!_session.Snapshot.Active)
                    {
                        int cursor=0;
                        for(int i=0;i<chunk.Count;i++)
                        {
                            var item=chunk[i];
                            int end=cursor+item.Wire.Length;
                            if(sent>=end)
                            {
                                await Trace(item.Frame.Raw,"Sent",direction:PacketDirection.ServerToClient,payload:item.Payload,correlation:item.Frame.Correlation,state:item.Frame.State);
                                item.Frame.OnSent?.Invoke();item.Frame.Receipt?.TrySetResult();
                            }
                            else
                            {
                                int frameSent=Math.Max(0,sent-cursor);
                                item.Frame.Receipt?.TrySetCanceled();
                                await Trace(item.Frame.Raw,"SendFailed",$"retired owner after Sending; sent={frameSent}/{item.Wire.Length}",PacketDirection.ServerToClient,item.Payload,
                                    item.Frame.Correlation,state:item.Frame.State);
                            }
                            cursor=end;
                        }
                        return false;
                    }
                    int count=await WriteSocketWithTimeoutAsync(combined.AsMemory(sent));
                    if(count==0)throw new IOException("Socket stopped sending");
                    sent+=count;
                }
                for(int i=0;i<chunk.Count;i++)
                {
                    var item=chunk[i];
                    await Trace(item.Frame.Raw,"Sent",direction:PacketDirection.ServerToClient,payload:item.Payload,correlation:item.Frame.Correlation,state:item.Frame.State);
                    item.Frame.OnSent?.Invoke();item.Frame.Receipt?.TrySetResult();
                }
                return true;
            }
            catch(Exception ex)
            {
                int cursor=0;
                for(int i=0;i<chunk.Count;i++)
                {
                    var item=chunk[i];
                    int end=cursor+item.Wire.Length;
                    if(sent>=end)
                    {
                        await Trace(item.Frame.Raw,"Sent",direction:PacketDirection.ServerToClient,payload:item.Payload,correlation:item.Frame.Correlation,state:item.Frame.State);
                        item.Frame.OnSent?.Invoke();item.Frame.Receipt?.TrySetResult();
                    }
                    else
                    {
                        int frameSent=Math.Max(0,sent-cursor);
                        item.Frame.Receipt?.TrySetException(ex);
                        await Trace(item.Frame.Raw,"SendFailed",$"sent={frameSent}/{item.Frame.Raw.Length}; {ex}",PacketDirection.ServerToClient,item.Payload,
                            item.Frame.Correlation,ex,item.Frame.State);
                    }
                    cursor=end;
                }
                throw;
            }
        }
        private byte[] EncodeOutboundWire(byte[] raw)
        {
            if(!IsClient110Game)return raw;
            if(raw.Length>=16&&raw[0]==0&&System.Buffers.Binary.BinaryPrimitives.ReadUInt16LittleEndian(raw.AsSpan(1))==LocalChannelInformationPackets.Opcode)
            {
                var n1=PacketCodec.Decode(raw,TransportKind.Game,PacketDirection.ServerToClient,_server._options.MaximumFrameBytes);
                if(!Client110PacketCodec.TryExtractN1CodecMaterial(n1.Body,out byte[] material))
                    throw new ProtocolException("110CN N1 frame missing 334-byte codec material");
                var nextCrypto=new Client110PacketCrypto(material);
                var prevCrypto=Interlocked.Exchange(ref _client110Crypto,nextCrypto);
                prevCrypto?.Dispose();
            }
            var wire=Client110PacketCodec.TranscodeS2CFrom100(raw,Volatile.Read(ref _client110Crypto),_server._options.MaximumFrameBytes,_server._options.Client110CompressThresholdBytes);
            RecordRecentOutbound(raw,wire);
            return wire;
        }
        private async Task<bool> SendFrameAsync(FrameEnvelope frame)
        {
            byte[] raw=frame.Raw;
            FramePayload? payload=null;
            int sent=0;
            try
            {
                payload=_server._diagnostics.Accepts("Sending") ? ProjectPayload(raw,PacketDirection.ServerToClient) : null;
                if(frame.SendToken.IsCancellationRequested)
                {frame.Receipt?.TrySetCanceled(frame.SendToken);await Trace(raw,"CanceledBeforeSend",direction:PacketDirection.ServerToClient,payload:payload,correlation:frame.Correlation,state:frame.State);return true;}
                if(frame.Guard is {} guard&&!guard())
                {frame.Receipt?.TrySetException(new LocalPlayerProjectionStaleException());await Trace(raw,"PartyProjectionSuperseded",direction:PacketDirection.ServerToClient,payload:payload,correlation:frame.Correlation,state:frame.State);return true;}
                if(!_session.Snapshot.Active)
                {frame.Receipt?.TrySetCanceled();await Trace(raw,"CanceledBeforeSend",direction:PacketDirection.ServerToClient,payload:payload,correlation:frame.Correlation,state:frame.State);return false;}
                await Trace(raw,"Sending",direction:PacketDirection.ServerToClient,payload:payload,correlation:frame.Correlation,state:frame.State);
                // A diagnostic await may invalidate a projection. Once the
                // first byte starts, finish that frame without truncating it.
                if(frame.SendToken.IsCancellationRequested)
                {frame.Receipt?.TrySetCanceled(frame.SendToken);await Trace(raw,"CanceledBeforeSend",direction:PacketDirection.ServerToClient,payload:payload,correlation:frame.Correlation,state:frame.State);return true;}
                if(frame.Guard is {} prewrite&&!prewrite())
                {frame.Receipt?.TrySetException(new LocalPlayerProjectionStaleException());await Trace(raw,"PartyProjectionSuperseded",direction:PacketDirection.ServerToClient,payload:payload,correlation:frame.Correlation,state:frame.State);return true;}
                byte[] wire=EncodeOutboundWire(raw);
                while(sent<wire.Length)
                {
                    if(!_session.Snapshot.Active)
                    {
                        frame.Receipt?.TrySetCanceled();
                        await Trace(raw,"SendFailed",$"retired owner after Sending; sent={sent}/{wire.Length}",PacketDirection.ServerToClient,payload,
                            frame.Correlation,state:frame.State);
                        return false;
                    }
                    int count=await WriteSocketWithTimeoutAsync(wire.AsMemory(sent));
                    if(count==0)throw new IOException("Socket stopped sending");sent+=count;
                }
                await Trace(raw,"Sent",direction:PacketDirection.ServerToClient,payload:payload,correlation:frame.Correlation,state:frame.State);
                frame.OnSent?.Invoke();frame.Receipt?.TrySetResult();return true;
            }
            catch(Exception ex)
            {frame.Receipt?.TrySetException(ex);await Trace(raw,"SendFailed",$"sent={sent}/{raw.Length}; {ex}",PacketDirection.ServerToClient,payload,
                frame.Correlation,ex,frame.State);throw;}
        }
        private async Task MonitorPeerAsync()
        {
            // A blocked bounded queue must not prevent FIN from canceling in-flight commands.
            try
            {
                await WaitForPeerEofAsync(_socket,_closed.Token);
                Cancel();await Trace([],"PeerDisconnected");
            }
            catch(Exception ex) when(IsClosing && ex is OperationCanceledException or SocketException or ObjectDisposedException) { }
            finally { Cancel(); }
        }
        public async ValueTask DisposeAsync()
        {
            Cancel();
            // Owner cancellation can synchronously finish RunAsync and enter
            // this cleanup before the first Cancel reaches _closed.Cancel().
            // Pin the source until both cancellations return, without holding
            // a connection lock across owner callbacks.
            await _cancelCompleted.Task;
            Interlocked.Exchange(ref _client110Crypto,null)?.Dispose();
            _socket.Dispose();await _session.DisposeAsync();_closed.Dispose();
        }
    }
}
