using System.Buffers.Binary;
using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Host;
using Serve100.Protocol;

namespace Serve100.Tests;

internal static class Client110BakalRound2BattleTests
{
    public static IEnumerable<(string, Func<Task>)> Cases() => Client110BakalRaidTests.Round2BattleCases();
}

public static partial class Client110BakalRaidTests
{
    private enum Round2BattleScenario { RetreatAckFailure, ConcurrentRetreat, RetreatEpoch, NativeEntryRetreat, NativeReplacementRetreat, OccupiedDestination, PendingDirectEntry, PendingRoomMove, LateHp, LateDamage, LastStrikeReadiness, ParallelRoomMove }

    internal static IEnumerable<(string, Func<Task>)> Round2BattleCases()
    {
        yield return ("110CN Bakal shared room publishes to the fast follower while another is blocked", () => RunRound2BattleCaseAsync(Round2BattleScenario.ParallelRoomMove));
        yield return ("110CN Bakal last-strike holds for all online runs and uses the latest first load", LastStrikeReadyBarrierAsync);
        yield return ("110CN Bakal C37 and C2072 arm last-strike once for current loaded rooms", () => RunRound2BattleCaseAsync(Round2BattleScenario.LastStrikeReadiness));
        yield return ("110CN Bakal round two retreat completes for survivors when leader ACK fails", () => RunRound2BattleCaseAsync(Round2BattleScenario.RetreatAckFailure));
        yield return ("110CN Bakal round two same party cannot enter a new run during retreat", () => RunRound2BattleCaseAsync(Round2BattleScenario.ConcurrentRetreat));
        yield return ("110CN Bakal old retreat cannot block the next attack run", () => RunRound2BattleCaseAsync(Round2BattleScenario.RetreatEpoch));
        yield return ("110CN Bakal round two native C16 dragon encounter still reports HP and retreats", () => RunRound2BattleCaseAsync(Round2BattleScenario.NativeEntryRetreat));
        yield return ("110CN Bakal round two failed intercept waits outside an occupied destination", () => RunRound2BattleCaseAsync(Round2BattleScenario.OccupiedDestination));
        yield return ("110CN Bakal timeout return permits native C16 dragon HP and retreat", () => RunRound2BattleCaseAsync(Round2BattleScenario.NativeReplacementRetreat));
        yield return ("110CN Bakal breakthrough waits for a pending C2061 room", () => RunRound2BattleCaseAsync(Round2BattleScenario.PendingDirectEntry));
        yield return ("110CN Bakal breakthrough waits for a pending C45 room", () => RunRound2BattleCaseAsync(Round2BattleScenario.PendingRoomMove));
        yield return ("110CN Bakal round two late C2070 cannot change defeated dragon HP", () => RunRound2BattleCaseAsync(Round2BattleScenario.LateHp));
        yield return ("110CN Bakal round two late C654 cannot change defeated dragon HP", () => RunRound2BattleCaseAsync(Round2BattleScenario.LateDamage));
    }

    private static Task LastStrikeReadyBarrierAsync()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UnixEpoch);
        var barrier = new Client110BakalRaidModule.Client110BakalRaidCoordinator.LastStrikePresentation();
        Guid red = Guid.NewGuid(), yellow = Guid.NewGuid();
        Guid firstRun = Guid.NewGuid(), secondRun = Guid.NewGuid();
        barrier.Observe(red, firstRun, clock.GetUtcNow());
        clock.AdvanceSeconds(4);
        barrier.Observe(red, firstRun, clock.GetUtcNow());
        Check.Equal(TimeSpan.FromSeconds(17.26), barrier.RemainingDelay(clock, [(red, firstRun)]));
        Check.True(barrier.RemainingDelay(clock, [(red, firstRun), (yellow, secondRun)]) is null);
        barrier.Observe(yellow, secondRun, clock.GetUtcNow());
        Check.Equal(TimeSpan.FromSeconds(21.26), barrier.RemainingDelay(clock, [(red, firstRun), (yellow, secondRun)]));
        clock.AdvanceSeconds(21);
        Check.Equal(TimeSpan.FromMilliseconds(260), barrier.RemainingDelay(clock, [(red, firstRun), (yellow, secondRun)]));
        Check.True(barrier.RemainingDelay(clock, [(red, firstRun), (yellow, Guid.NewGuid())]) is null);
        clock.AdvanceSeconds(1);
        Check.Equal(TimeSpan.Zero, barrier.RemainingDelay(clock, [(red, firstRun), (yellow, secondRun)]));
        Check.True(barrier.RemainingDelay(clock, []) is null);
        return Task.CompletedTask;
    }

    private static uint? LastSymbol(IEnumerable<WirePacket> frames, uint key)
    {
        var frame = frames.LastOrDefault(f => f is { Class: 0, Opcode: 570 });
        if (frame is null)
            return null;
        for (int i = 0; i < frame.Body[0]; i++)
        {
            int offset = 1 + 8 * i;
            if (BinaryPrimitives.ReadUInt32LittleEndian(frame.Body.AsSpan(offset, 4)) == key)
                return BinaryPrimitives.ReadUInt32LittleEndian(frame.Body.AsSpan(offset + 4, 4));
        }
        return null;
    }

    private static bool ContainsMapMonster(IEnumerable<WirePacket> frames, uint location, uint monsterType, uint hp)
    {
        foreach (var frame in frames.Where(f => f is { Class: 0, Opcode: 2294 }).Reverse())
        {
            for (int i = 0; i < frame.Body[0]; i++)
            {
                int offset = 1 + 19 * i;
                if (BinaryPrimitives.ReadUInt32LittleEndian(frame.Body.AsSpan(offset, 4)) == monsterType
                    && BinaryPrimitives.ReadUInt32LittleEndian(frame.Body.AsSpan(offset + 4, 4)) == location
                    && BinaryPrimitives.ReadUInt32LittleEndian(frame.Body.AsSpan(offset + 12, 4)) == hp)
                    return true;
            }
        }
        return false;
    }

    private static async Task RunRound2BattleCaseAsync(Round2BattleScenario scenario)
    {
        var clock = new ManualTimeProvider(new DateTimeOffset(2026, 11, 30, 0, 0, 0, TimeSpan.Zero));
        var templates = new BakalRewardTemplates();
        foreach (uint id in Client110BakalRaidModule.DefaultRewardPool)
            templates.Add(new LocalItemTemplate(id, LocalItemKind.Stackable, 121, 176, ushort.MaxValue, 1000, 0, 1, 0xFFFF, SampleHash));
        var options = new Client110BakalRaidOptions(
            StrictGates: false,
            Clock: clock,
            ItemTemplates: templates,
            EnableInvaderWaveTimer: false,
            EnableAuctionTimer: false,
            AuctionBidSeconds: 10,
            AuctionBreakSeconds: 5,
            MiniBossRespawnSeconds: 300,
            GatekeeperRespawnSeconds: 870,
            EnableAngerAndTimeoutFailure: true,
            MinimalDungeonClearCount: 0,
            EnableLastBlowTransition: scenario == Round2BattleScenario.LastStrikeReadiness,
            EventDrivenEndingEnabled: scenario == Round2BattleScenario.LastStrikeReadiness,
            PalaceCombatTimeLimitSeconds: 6);
        var coordinator = new Client110BakalRaidModule.Client110BakalRaidCoordinator(options);

        var towns = new BakalCampTownRoutes();
        var quests = new EmptyQuestCatalog();

        // 多房间副本 100003153 (斯万)：(0,0) 有阻塞小怪 -> 东门通向 (1,0) Boss 房
        var swanMob = new LocalDungeonMonster(109015360u, 140, Type: 0, BlocksRoom: true);
        var swanBoss = new LocalDungeonMonster(109014474u, 140, Type: 3, BlocksRoom: true);
        var swanRoom0 = new LocalDungeonRoom(0, 0, 100007460u, [swanMob], Gates: 1);
        var swanRoom1 = new LocalDungeonRoom(1, 0, 100007461u, [swanBoss], Gates: 4);
        var swanDef = new LocalDungeonDefinition(100003153u, 1, 0, 1, 0, swanRoom0)
        {
            Rooms = [swanRoom0, swanRoom1], BasisLevel = 140, ResourceHash = SampleHash, SelectableDifficulties = [0, 1, 2, 3, 4],
            EntryFatigueCost = 0, RoomFatigueCost = 0, DisableDrops = true, DisableClearReward = true,
            DisableExperience = true, UsesOrdinaryRewards = false, UsesOrdinaryMonsterDrops = false, ExperienceMultiplier = 0
        };
        var red19 = new LocalDungeonRoom(3, 0, 100007500u, [], Gates: 4);
        var red20 = new LocalDungeonRoom(2, 0, 100007499u, [], Gates: 1);
        var corridor = new LocalDungeonDefinition(100003160u, 3, 0, 3, 0, red19)
        {
            Rooms = [red19, red20], BasisLevel = 140, ResourceHash = SampleHash,
            SelectableDifficulties = [0, 1, 2, 3, 4],
            DisableDrops = true, DisableClearReward = true, DisableExperience = true
        };
        var dragonRoom = new LocalDungeonRoom(1, 0, 100007440u,
            [new LocalDungeonMonster(109014484u, 140, Type: 3, BlocksRoom: true)], Gates: 0);
        var dragon = new LocalDungeonDefinition(100003150u, 1, 0, 1, 0, dragonRoom)
        {
            Rooms = [dragonRoom], BasisLevel = 140, ResourceHash = SampleHash,
            SelectableDifficulties = [0, 1, 2, 3, 4],
            DisableDrops = true, DisableClearReward = true, DisableExperience = true
        };
        var palaceRoom = new LocalDungeonRoom(1, 1, 100007434u,
            [new LocalDungeonMonster(109014482u, 140, Type: 3, BlocksRoom: true)], Gates: 0);
        var palace = dragon with { Id = 100003149u, BossY = 1, Start = palaceRoom, Rooms = [palaceRoom] };
        var dungeons = new MultiBakalDungeonCatalog([swanDef, corridor, dragon, palace]);
        const string sampleChannelScript =
            "[server]\n0\n"
            + "19 `普通频道` 22 `[elven_guard]` 0 0 0 0 0 1 100 0 0 0 0 ``\n"
            + "501 `自由决斗场` 13 `[pvp]` 0 0 0 0 0 1 100 0 0 0 0 ``\n"
            + "252 `排位决斗场` 8 `[pvp]` 0 0 0 0 0 50 90 0 0 0 0 ``\n"
            + "[/server]\n";
        var catalog = LocalChannelCatalog.Parse(sampleChannelScript, includeSpecialLobbies: true, includeRaids: true, includeClient110: true);
        using var entryModule = new LocalEntryModule(new InMemoryBakalMailStore(), catalog.ChannelScriptFor(true), () => 28019, catalog);
        var baseRoutes = Client110DungeonModule.Routes(entryModule.Routes(), quests);
        baseRoutes = Client110BakalRaidModule.Routes(baseRoutes, options, coordinator);
        var routeMap = baseRoutes
            .Where(kv => kv.Key is { Transport: TransportKind.Game, Direction: PacketDirection.ClientToServer, Class: 1 })
            .ToDictionary(kv => kv.Key.Opcode, kv => kv.Value);

        var stats = new LocalCharacterStats(new Dictionary<string, long>
        {
            ["hp_max"] = 10000, ["mp_max"] = 8000, ["strength"] = 500, ["vitality"] = 500,
            ["intelligence"] = 500, ["spirit"] = 500, ["fire_resistance"] = 10, ["water_resistance"] = 10,
            ["dark_resistance"] = 10, ["light_resistance"] = 10, ["inventory_limit"] = 50000,
            ["hp_regen_speed"] = 10, ["mp_regen_speed"] = 10, ["move_speed"] = 1000,
            ["attack_speed"] = 1000, ["cast_speed"] = 1000, ["hit_recovery"] = 500,
            ["jump_power"] = 100, ["weight"] = 1000
        }.ToImmutableDictionary());
        var progression = new LocalProgressionState(0, 50, 0, 1, 156, 156, 20261127, 10000, 8000);
        var profile = new LocalGameplayProfile([new LocalLearnedSkill(1, 1, 0)], progression, LocalQuestState.Empty, Initialized: true);

        var ackEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeAck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var newAckEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var newResumeAck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var roomCommandEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumeRoomCommand = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fastRoom = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var allContexts = new List<RouteContext>();
        var sessions = new List<GameSession>();
        var framesBySession = new Dictionary<Guid, List<WirePacket>>();

        async Task<RouteContext> SpawnAsync(ushort uid, string name, uint peerKey, ushort port, long gold = 500_000)
        {
            var store = new InMemoryBakalMailStore();
            ICommandExecutor chain = new LocalEntryExecutor(store, new LocalEntryTests.SyntheticTemplates(), towns, quests);
            chain = new LocalAssetsExecutor(store, chain, templates);
            chain = new LocalCommerceExecutor(store, new DummyCommerceCatalog(), templates, chain);
            chain = new LocalMailboxPresentationExecutor(chain);
            chain = new LocalDungeonExecutor(store, towns, dungeons, chain, store, quests, clientDelegatedCombat: true);
            chain = new LocalDungeonCombatExecutor(store, quests, new SyntheticProgressionCatalog(), new FixedExpCatalog(), chain, enabled: true);
            chain = new LocalRevivalExecutor(store, chain);
            chain = new LocalDungeonSettlementExecutor(store, store, chain);
            chain = new SeedChainExecutor(chain);

            if (uid == 3101 && scenario is Round2BattleScenario.PendingDirectEntry or Round2BattleScenario.PendingRoomMove)
            {
                chain = new Round2RoomBarrier(chain, command => command switch
                {
                    LocalDungeonEnterCommand { Dungeon: 100003160u, StartRoomOverride: (2, 0) }
                        => scenario == Round2BattleScenario.PendingDirectEntry,
                    LocalDungeonMoveCommand { X: 2, Y: 0 } => scenario == Round2BattleScenario.PendingRoomMove,
                    _ => false
                }, roomCommandEntered, resumeRoomCommand);
            }
            if (uid == 3102 && scenario == Round2BattleScenario.ParallelRoomMove)
                chain = new Round2RoomBarrier(chain, command => command is LocalDungeonMoveCommand { X: 2, Y: 0 },
                    roomCommandEntered, resumeRoomCommand);
            var session = new GameSession(65, chain);
            sessions.Add(session);
            var list = new List<WirePacket>();
            framesBySession[session.Id] = list;

            var ch = new LocalCharacter(uid, 0, name, 0, 110, 1700000000, 1, stats, 152, 1, 500, 220, 0, 0, SampleHash) { Gameplay = profile };
            var assets = new LocalAssetsSnapshot(session.Id, 1, ch.Id, ch.Revision, []) { Gold = gold, Coin = 10 };
            var account = new LocalAccountSnapshot($"cloud:{uid}", session.Id, 1, LocalEntryPhase.Selected, [ch], ch);
            var chan = new LocalChannelState(LocalChannelKind.SpecialLobby, Ready: true, Position: new LocalTownPoint(152, 1, 500, 220, 0))
            {
                SpecialChannelId = Client110BakalRaidPackets.ChannelId,
                PendingPlacement = false
            };
            var peerState = new LocalPartyPeerState(account.OwnerGuid, account.Epoch,
                new LocalPartyPeerEndpoint(0x0100007Fu, 0x0100007Fu, port, 1, 1400), 1);
            store.Seed(account, assets);
            await session.SubmitAsync(new SeedStateCommand(account, assets, chan, peerState));

            var ctx = new RouteContext(
                session,
                (raw, _) =>
                {
                    var frame = PacketCodec.Decode(raw, TransportKind.Game, PacketDirection.ServerToClient);
                    if (uid == 3101 && frame is { Class: 1, Opcode: 2073, Sequence: 13 })
                    {
                        if (scenario == Round2BattleScenario.RetreatAckFailure)
                            throw new IOException("Injected retreat leader connection failure");
                        if (scenario is Round2BattleScenario.ConcurrentRetreat or Round2BattleScenario.RetreatEpoch)
                        {
                            ackEntered.TrySetResult();
                            return new ValueTask(resumeAck.Task);
                        }
                    }
                    if (uid == 3102 && scenario == Round2BattleScenario.RetreatEpoch
                        && frame is { Class: 1, Opcode: 2073, Sequence: 40 })
                    {
                        newAckEntered.TrySetResult();
                        return new ValueTask(newResumeAck.Task);
                    }
                    list.Add(frame);
                    return ValueTask.CompletedTask;
                },
                (_, _) => ValueTask.CompletedTask)
            {
                AuthenticatedAccount = account.Account,
                ChannelId = Client110BakalRaidPackets.ChannelId,
                Client110Bridge = true,
                NativePeerKey = peerKey,
                OnlinePeers = () => allContexts,
                FindOnlinePeer = id => allContexts.FirstOrDefault(c => c.Session.Id == id),
                TrySendBatch = (batch, guard) =>
                {
                    if (!guard()) return false;
                    foreach (var raw in batch)
                        list.Add(PacketCodec.Decode(raw, TransportKind.Game, PacketDirection.ServerToClient));
                    if (uid == 3103 && scenario == Round2BattleScenario.ParallelRoomMove &&
                        session.Snapshot.Get<LocalDungeonState>()?.Room?.X == 2 &&
                        list.Any(f => f is { Class: 0, Opcode: 29 }))
                        fastRoom.TrySetResult();
                    return true;
                }
            };
            allContexts.Add(ctx);
            return ctx;
        }

        async Task<RouteResult> DispatchAsync(RouteContext ctx, ushort opcode, byte[] body, ushort seq)
            => await routeMap[opcode].HandleAsync(
                new WirePacket(TransportKind.Game, PacketDirection.ClientToServer, 1, opcode, seq, false, body, []),
                ctx, CancellationToken.None);

        void ClearAll() { foreach (var l in framesBySession.Values) l.Clear(); }
        static byte[] BuildC661(uint action, uint uid, uint val) => new PacketWriter(12).U32(action).U32(uid).U32(val).Bytes();

        try
        {
            var p1 = await SpawnAsync(3101, "RedLead", 2001u, 16001, gold: 500_000);
            var p2 = await SpawnAsync(3102, "RedMate", 2002u, 16002, gold: 500_000);
            var p3 = await SpawnAsync(3103, "YelLead", 2003u, 16003, gold: 500_000);

            // 建团 -> p2/p3 入团 -> 红队(p1,p2) 黄队(p3) -> 开团
            await DispatchAsync(p1, 656, BuildC656(8, "PlanBRaid", hard: 0, modeRadio: 0), 1);
            await DispatchAsync(p2, 10, new PacketWriter(15).U16(3101).U8(10).U32(55000).U32(1).U32(0).Bytes(), 2);
            await DispatchAsync(p1, 11, new PacketWriter(7).U16(3102).U8(10).U32(0).Bytes(), 3);
            await DispatchAsync(p3, 10, new PacketWriter(15).U16(3101).U8(10).U32(55000).U32(1).U32(0).Bytes(), 4);
            await DispatchAsync(p1, 11, new PacketWriter(7).U16(3103).U8(10).U32(0).Bytes(), 5);
            await DispatchAsync(p1, 661, BuildC661(0, 3101, 1), 6);
            await DispatchAsync(p1, 661, BuildC661(0, 3102, 1), 7);
            await DispatchAsync(p1, 661, BuildC661(0, 3103, scenario == Round2BattleScenario.ParallelRoomMove ? 1u : 2u), 8);

            ClearAll();
            await DispatchAsync(p1, 658, [], 9);
            if (scenario == Round2BattleScenario.LastStrikeReadiness)
            {
                const uint finalStrike = 100003165;
                const uint palaceId = 100003149;
                var raid = ((Dictionary<uint, Client110BakalRaidModule.Client110BakalRaidCoordinator.BakalRaidInstance>)
                    typeof(Client110BakalRaidModule.Client110BakalRaidCoordinator)
                        .GetField("_raidsByWireId", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                        .GetValue(coordinator)!).Values.Single();
                raid.StateRaw = Client110BakalRaidModule.RaidStateRunning;
                raid.ClearedDungeons.Add(palaceId);
                raid.LastBlowUnlockedUnixSec = clock.GetUtcNow().ToUnixTimeSeconds();

                Guid redRun = Guid.NewGuid(), yellowRun = Guid.NewGuid();
                var correctRoom = new LocalDungeonRoom(1, 0, 100007772, [], Gates: 0);
                var wrongRoom = correctRoom with { MapId = 100007771 };
                var definition = new LocalDungeonDefinition(finalStrike, 1, 0, 1, 0, correctRoom) { Rooms = [correctRoom] };
                async Task SeedRun(RouteContext peer, Guid runId, LocalDungeonRoom room)
                {
                    var account = peer.Session.Snapshot.Get<LocalAccountSnapshot>()!;
                    await peer.Session.SubmitAsync(new SeedStateCommand(
                        new LocalDungeonState(account.OwnerGuid, account.Epoch, account.Selected!.Id,
                            LocalDungeonPhase.Ready, 0, [], definition) { RunId = runId, Room = room, Client110SpecialLobbyEntry = true }));
                }

                raid.Parties[1].ActiveDungeonId = finalStrike;
                raid.Parties[1].ActiveRunId = yellowRun;
                await SeedRun(p1, redRun, wrongRoom);
                await DispatchAsync(p1, 2072, [], 60);
                Check.True(raid.LastStrikePresentation is null, "The manual last-strike room does not arm the automatic presentation");

                await SeedRun(p1, redRun, correctRoom);
                await SeedRun(p2, redRun, correctRoom);
                await SeedRun(p3, yellowRun, correctRoom);
                var c37 = await DispatchAsync(p1, 37, new byte[8], 61);
                Check.Equal("LocalDungeonLoadReplay", c37.Outcome);
                var presentation = raid.LastStrikePresentation;
                Check.True(presentation is not null, "Accepted C37 must arm presentation even before the direct-move owner binds the run");
                Check.True(Client110BakalRaidModule.Client110BakalRaidCoordinator.GetCurrentLastStrikeRunId(raid, p1) is null,
                    "Observed load cannot satisfy the group barrier before party ownership is bound");
                raid.Parties[0].ActiveDungeonId = finalStrike;
                raid.Parties[0].ActiveRunId = Guid.NewGuid();
                Check.True(Client110BakalRaidModule.Client110BakalRaidCoordinator.GetCurrentLastStrikeRunId(raid, p1) is null,
                    "A stale run cannot satisfy the group barrier");
                raid.Parties[0].ActiveRunId = redRun;
                Check.Equal<Guid?>(redRun, Client110BakalRaidModule.Client110BakalRaidCoordinator.GetCurrentLastStrikeRunId(raid, p1));
                clock.AdvanceSeconds(4);
                await DispatchAsync(p1, 2072, [], 62);
                await DispatchAsync(p2, 2072, [], 63);
                Check.Equal<TimeSpan?>(TimeSpan.FromMilliseconds(17260), presentation!.RemainingDelay(clock, [(p1.Session.Id, redRun)]));
                Check.True(presentation.RemainingDelay(clock, [(p3.Session.Id, yellowRun)]) is null,
                    "Synthetic Ready without a real C37 or C2072 does not satisfy the load barrier");
                await DispatchAsync(p3, 2072, [], 64);
                Check.Equal<TimeSpan?>(TimeSpan.FromMilliseconds(21260),
                    presentation.RemainingDelay(clock, [(p1.Session.Id, redRun), (p2.Session.Id, redRun), (p3.Session.Id, yellowRun)]));

                var presentationToken = presentation.Cancellation.Token;
                raid.StopWaveLoop();
                Check.True(raid.LastStrikePresentation is null && presentationToken.IsCancellationRequested);

                // Re-arm from the real routes and commit the end exactly once for the participating players.
                foreach (var member in raid.Members)
                    member.ClearedDungeonCount = 1;
                await DispatchAsync(p1, 37, new byte[8], 65);
                await DispatchAsync(p2, 2072, [], 66);
                await DispatchAsync(p3, 2072, [], 67);
                var currentToken = raid.LastStrikePresentation!.Cancellation.Token;
                clock.AdvanceMilliseconds(21260);
                await coordinator.StartLastStrikeEndingAsync(p1, raid.WireRaidId, currentToken);
                Check.Equal(Client110BakalRaidModule.RaidStateCleared, raid.StateRaw);
                Check.True(raid.CardCompletion is not null && raid.LastStrikePresentation is null);
                Check.True(raid.Members.All(member => member.ClearedDungeonCount == 2));
                await coordinator.StartLastStrikeEndingAsync(p1, raid.WireRaidId, currentToken);
                Check.True(raid.Members.All(member => member.ClearedDungeonCount == 2));
                return;
            }

            static byte[] Enter(int id, int x)
                => new PacketWriter(45).Raw(Make13ByteGarbage(7)).I32(id).U32(0)
                    .I32(x).I32(0).I32(0).I32(0).I32(0).I32(0).Bytes();
            static byte[] Hp(byte flag, uint loc, uint hp)
                => new PacketWriter(23).Raw(Make13ByteGarbage(7)).U8(flag).U32(loc).U32(hp).U8(4).Bytes();

            if (scenario == Round2BattleScenario.ParallelRoomMove)
            {
                Check.Equal("Client110BakalDirectMoveAccepted", (await DispatchAsync(p1, 2061, Enter(100003160, 3), 10)).Outcome);
                foreach (var member in new[] { p1, p2, p3 })
                    await DispatchAsync(member, 37, new byte[8], 11);
                ClearAll();
                byte[] move = new byte[Client110DungeonPackets.MoveRoomRequestBytes];
                move[0] = 2;
                var pending = DispatchAsync(p1, 45, move, 12);
                try
                {
                    await Task.WhenAll(roomCommandEntered.Task, fastRoom.Task).WaitAsync(TimeSpan.FromSeconds(5));
                    Check.True(!pending.IsCompleted);
                    Check.Equal((byte)3, p2.Session.Snapshot.Get<LocalDungeonState>()!.Room!.X);
                }
                finally { resumeRoomCommand.TrySetResult(); }
                Check.Equal("LocalDungeonRoomStarted", (await pending).Outcome);
                foreach (var peer in new[] { p2, p3 })
                {
                    var frames = framesBySession[peer.Session.Id];
                    Check.Equal(1, frames.Count(f => f is { Class: 0, Opcode: 29 }));
                    Check.True(!frames.Any(f => f is { Class: 1, Opcode: 45 }));
                    var run = peer.Session.Snapshot.Get<LocalDungeonState>()!;
                    Check.Equal((byte)2, run.Room!.X);
                    var staleLoad = await peer.Session.SubmitAsync(new LocalDungeonLoadedCommand { ExpectedRoom = (run.RunId, 3, 0) }, CancellationToken.None);
                    Check.True(staleLoad.Outcome is LocalDungeonOutcome { Result: LocalDungeonStatus.Rejected });
                    Check.Equal("LocalDungeonLoaded", (await DispatchAsync(peer, 37, new byte[8], 13)).Outcome);
                    var staleMove = await peer.Session.SubmitAsync(new LocalDungeonMoveCommand(3, 0) { ExpectedRoom = (Guid.NewGuid(), 2, 0) }, CancellationToken.None);
                    Check.True(staleMove.Outcome is LocalDungeonOutcome { Result: LocalDungeonStatus.Rejected });
                    Check.Equal((byte)2, peer.Session.Snapshot.Get<LocalDungeonState>()!.Room!.X);
                }
                return;
            }

            if (scenario is Round2BattleScenario.RetreatAckFailure or Round2BattleScenario.ConcurrentRetreat or Round2BattleScenario.RetreatEpoch)
            {
                await DispatchAsync(p1, 2061, Enter(100003153, 0), 10);
                await DispatchAsync(p1, 37, new byte[8], 11);
                await DispatchAsync(p2, 37, new byte[8], 12);
                Check.True(p2.Session.Snapshot.Get<LocalDungeonState>() is { Phase: LocalDungeonPhase.Ready, Definition.Id: 100003153u });

                byte[] retreat = new PacketWriter(17).Raw(new byte[13]).U32(2).Bytes();
                if (scenario == Round2BattleScenario.RetreatEpoch)
                {
                    var retreatTask = DispatchAsync(p1, 2073, retreat, 13);
                    try
                    {
                        await ackEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                        await p1.Session.DisposeAsync();
                        sessions.Remove(p1.Session);
                        allContexts.Remove(p1);
                        await coordinator.ClosedAsync(p1.Session, [p2, p3], CancellationToken.None);
                        uint raidId = coordinator.TryGetRaidId(p2.Session.Id)!.Value;
                        var raid = LifecycleField<Dictionary<uint, Client110BakalRaidModule.Client110BakalRaidCoordinator.BakalRaidInstance>>(
                            coordinator, "_raidsByWireId")[raidId];
                        await DispatchAsync(p2, 2088, new PacketWriter(18).Raw(new byte[13]).U8(1).U32(0).Bytes(), 36);
                        uint voteId = raid.ActiveVote!.VoteId;
                        await DispatchAsync(p3, 2088, new PacketWriter(18).Raw(new byte[13]).U8(1).U32(voteId).Bytes(), 37);
                        Check.Equal(Client110BakalRaidModule.RaidStateRecruiting, raid.StateRaw);
                        await DispatchAsync(p2, 658, [], 38);
                        Check.Equal(Client110BakalRaidModule.RaidStateRunning, raid.StateRaw);
                        var newEntry = await DispatchAsync(p2, 2061, Enter(100003153, 0), 39);
                        Check.True(newEntry.Outcome == "Client110BakalDirectMoveAccepted", $"{newEntry.Outcome} {newEntry.Detail}");
                        await DispatchAsync(p2, 37, new byte[8], 41);
                        var newRetreat = DispatchAsync(p2, 2073, retreat, 40);
                        try
                        {
                            await newAckEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                            int peerPartyNotices = framesBySession[p3.Session.Id].Count(frame => frame is { Class: 0, Opcode: 2293 });
                            resumeAck.TrySetResult();
                            await retreatTask;
                            Check.Equal(peerPartyNotices, framesBySession[p3.Session.Id].Count(frame => frame is { Class: 0, Opcode: 2293 }));
                            Check.True(raid.Parties[0].CampRetreatInProgress,
                                "Old retreat completion must not clear the new run's retreat marker.");
                        }
                        finally
                        {
                            newResumeAck.TrySetResult();
                            await newRetreat;
                        }
                        Check.True(!raid.Parties[0].CampRetreatInProgress);
                    }
                    finally
                    {
                        resumeAck.TrySetResult();
                        await retreatTask;
                    }
                    return;
                }
                if (scenario == Round2BattleScenario.ConcurrentRetreat)
                {
                    var retreatTask = DispatchAsync(p1, 2073, retreat, 13);
                    try
                    {
                        await ackEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                        var concurrentEntry = await DispatchAsync(p1, 2061, Enter(100003160, 3), 14);
                        Check.Equal("Client110BakalDirectMoveRejected", concurrentEntry.Outcome);
                        Check.True(p2.Session.Snapshot.Get<LocalDungeonState>() is { Phase: LocalDungeonPhase.Idle });
                    }
                    finally
                    {
                        resumeAck.TrySetResult();
                        await retreatTask;
                    }

                    clock.AdvanceMilliseconds(10_000);
                    var duringCooldown = await DispatchAsync(p1, 2061, Enter(100003160, 3), 15);
                    Check.Equal("Retreat penalty cooldown remaining=5s", duringCooldown.Detail);
                    clock.AdvanceSeconds(5);
                    var newEntry = await DispatchAsync(p1, 2061, Enter(100003160, 3), 16);
                    Check.True(newEntry.Outcome == "Client110BakalDirectMoveAccepted", newEntry.ToString());
                    Check.True(p2.Session.Snapshot.Get<LocalDungeonState>() is { Phase: LocalDungeonPhase.Loading, Definition.Id: 100003160u });
                    return;
                }

                bool ackFailed = false;
                try
                {
                    await DispatchAsync(p1, 2073, retreat, 13);
                }
                catch (IOException ex) when (ex.Message == "Injected retreat leader connection failure")
                {
                    ackFailed = true;
                }
                Check.True(ackFailed, "The injected leader ACK failure must be reached.");

                await p1.Session.DisposeAsync();
                sessions.Remove(p1.Session);
                allContexts.Remove(p1);
                await coordinator.ClosedAsync(p1.Session, [p2, p3], CancellationToken.None);

                Check.True(p2.Session.Snapshot.Get<LocalDungeonState>() is { Phase: LocalDungeonPhase.Idle },
                    "The surviving member must leave the original run even when the leader's retreat ACK fails.");
                Check.True(framesBySession[p2.Session.Id].Any(f => f is { Class: 0, Opcode: 23 }));
                await DispatchAsync(p3, 2061, Enter(100003153, 0), 14);
                Check.Equal((byte)1, framesBySession[p3.Session.Id].Last(f => f is { Class: 1, Opcode: 2061 }).Body[0]);
                return;
            }

            if (scenario is Round2BattleScenario.OccupiedDestination or Round2BattleScenario.PendingDirectEntry or Round2BattleScenario.PendingRoomMove)
            {
                clock.AdvanceSeconds(5);
                await coordinator.AdvanceInvaderWavesAsync(p1, 10, CancellationToken.None);
                await DispatchAsync(p1, 2061, Enter(100003160, 3), 11);
                await DispatchAsync(p3, 2061, Enter(100003160, 2), 12);
                await DispatchAsync(p1, 37, new byte[8], 31);
                await DispatchAsync(p2, 37, new byte[8], 32);
                await DispatchAsync(p3, 37, new byte[8], 33);
                Check.True(p1.Session.Snapshot.Get<LocalDungeonState>()?.Room is { MapId: 100007500u, Monsters.Length: 1 });
                Check.True(p3.Session.Snapshot.Get<LocalDungeonState>()?.Room is { MapId: 100007499u, Monsters.Length: 0 });

                ClearAll();
                var result = await DispatchAsync(p1, 2070, Hp(0, 19, 10), 13);
                Check.Equal("Client110BakalInvaderRetreated", result.Outcome);
                Check.True(!ContainsMapMonster(framesBySession[p3.Session.Id], 20, 13, 10),
                    "A breakthrough must not advertise an invader in an occupied room with no entity.");
                Check.True(p1.Session.Snapshot.Get<LocalDungeonState>()!.ClearedRooms.Contains((3, 0)));

                ClearAll();
                clock.AdvanceSeconds(5);
                await coordinator.AdvanceInvaderWavesAsync(p1, 14, CancellationToken.None);
                Check.True(!ContainsMapMonster(framesBySession[p3.Session.Id], 20, 13, 10));

                await DispatchAsync(p3, 2073, new PacketWriter(17).Raw(new byte[13]).U32(2).Bytes(), 15);
                ClearAll();
                clock.AdvanceSeconds(5);
                if (scenario is Round2BattleScenario.PendingDirectEntry or Round2BattleScenario.PendingRoomMove)
                {
                    byte[] moveRoom = new byte[118];
                    moveRoom[0] = 2;
                    var movement = scenario == Round2BattleScenario.PendingDirectEntry
                        ? DispatchAsync(p1, 2061, Enter(100003160, 2), 20)
                        : DispatchAsync(p1, 45, moveRoom, 20);
                    try
                    {
                        await roomCommandEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
                        await coordinator.AdvanceInvaderWavesAsync(p3, 21, CancellationToken.None);
                        Check.True(!ContainsMapMonster(framesBySession[p3.Session.Id], 20, 13, 10),
                            "A target with a pending room snapshot must delay the breakthrough.");
                    }
                    finally
                    {
                        resumeRoomCommand.TrySetResult();
                        await movement;
                    }
                    Check.True(p1.Session.Snapshot.Get<LocalDungeonState>()?.Room is { MapId: 100007499u, Monsters.Length: 0 });
                    await DispatchAsync(p1, 2073, new PacketWriter(17).Raw(new byte[13]).U32(2).Bytes(), 22);
                    clock.AdvanceSeconds(5);
                    await coordinator.AdvanceInvaderWavesAsync(p3, 23, CancellationToken.None);
                    Check.True(ContainsMapMonster(framesBySession[p3.Session.Id], 20, 13, 10));
                    return;
                }
                await coordinator.AdvanceInvaderWavesAsync(p1, 16, CancellationToken.None);
                Check.True(ContainsMapMonster(framesBySession[p3.Session.Id], 20, 13, 10),
                    "The invader carries its remaining HP into the room once it becomes available.");
                var waitingEntry = await DispatchAsync(p3, 2061, Enter(100003160, 2), 17);
                Check.Equal("Retreat penalty cooldown remaining=10s", waitingEntry.Detail);
                clock.AdvanceSeconds(10);
                var breakthroughEntry = await DispatchAsync(p3, 2061, Enter(100003160, 2), 18);
                Check.True(breakthroughEntry.Outcome == "Client110BakalDirectMoveAccepted", breakthroughEntry.ToString());
                Check.True(p3.Session.Snapshot.Get<LocalDungeonState>()?.Room is { MapId: 100007499u, Monsters.Length: 1 },
                    "Entry after the breakthrough must instantiate the invader that N2294 advertises.");
                return;
            }

            if (scenario is Round2BattleScenario.NativeEntryRetreat or Round2BattleScenario.NativeReplacementRetreat)
            {
                Guid oldRun = Guid.Empty;
                if (scenario == Round2BattleScenario.NativeReplacementRetreat)
                {
                    byte[] enterPalace = new PacketWriter(45).Raw(Make13ByteGarbage(7)).I32(100003149)
                        .U32(0).I32(1).I32(1).I32(0).I32(0).I32(0).I32(0).Bytes();
                    ClearAll();
                    var first = await DispatchAsync(p1, 2061, enterPalace, 30);
                    Check.Equal("Client110BakalDirectMoveAccepted", first.Outcome);
                    Check.True(framesBySession[p1.Session.Id].Any(f => f.Class == 0 && f.Opcode == 583 && f.Body.Length == 13
                        && (sbyte)f.Body[0] == Client110BakalRaidModule.TimerKeyPalaceCombatLimit
                        && BinaryPrimitives.ReadUInt32LittleEndian(f.Body.AsSpan(1, 4)) == Client110BakalRaidModule.TimerSlotPalaceCombatLimit
                        && BinaryPrimitives.ReadUInt32LittleEndian(f.Body.AsSpan(9, 4)) == options.PalaceCombatTimeLimitSeconds),
                        "Entering Bakal palace must emit N583(28, 24) combat limit timer");
                    await DispatchAsync(p1, 37, new byte[8], 31);
                    await DispatchAsync(p2, 37, new byte[8], 32);
                    oldRun = p1.Session.Snapshot.Get<LocalDungeonState>()!.RunId;
                    Check.Equal(oldRun, p2.Session.Snapshot.Get<LocalDungeonState>()!.RunId);
                    ClearAll();
                    clock.AdvanceSeconds(options.PalaceCombatTimeLimitSeconds);
                    await coordinator.AdvanceInvaderWavesAsync(p3, 34, CancellationToken.None);
                    Check.True(framesBySession[p3.Session.Id].Any(f => f.Class == 0 && f.Opcode == 583 && f.Body.Length == 13
                        && (sbyte)f.Body[0] == Client110BakalRaidModule.TimerKeyPalaceCombatLimit
                        && BinaryPrimitives.ReadUInt32LittleEndian(f.Body.AsSpan(1, 4)) == Client110BakalRaidModule.TimerSlotPalaceCombatLimit
                        && BinaryPrimitives.ReadUInt32LittleEndian(f.Body.AsSpan(5, 4)) == 0u
                        && BinaryPrimitives.ReadUInt32LittleEndian(f.Body.AsSpan(9, 4)) == 0u),
                        "Palace combat time limit timeout must broadcast N583(28, 24, 0, 0) clear timer");
                    Check.True(p1.Session.Snapshot.Get<LocalDungeonState>() is { Phase: LocalDungeonPhase.Idle });
                    Check.True(p2.Session.Snapshot.Get<LocalDungeonState>() is { Phase: LocalDungeonPhase.Idle });
                    byte[] recovery = new PacketWriter(7).U16(500).U16(220).U8(5).U16(100).Bytes();
                    await DispatchAsync(p1, 35, recovery, 35);
                    await DispatchAsync(p2, 35, recovery, 36);
                }
                var selection = await DispatchAsync(p1, 15, new PacketWriter(4).U32(0).Bytes(), 10);
                Check.True(selection.Outcome == "LocalDungeonSelectorOpened", $"Native selector failed: {selection.Outcome} {selection.Detail}");
                byte[] nativeEntry = new PacketWriter(25).U32(100003150u).U8(0)
                    .U16(0).U8(0).U8(0).U16(0).U32(0).U8(0).U32(0).U8(0).U32(0).Bytes();
                var nativeResult = await DispatchAsync(p1, 16, nativeEntry, 11);
                Check.True(framesBySession[p1.Session.Id].Last(f => f is { Class: 1, Opcode: 16 }).Body[0] == 1,
                    $"Native C16 must enter the room: {nativeResult.Outcome} {nativeResult.Detail}");
                Check.True(p1.Session.Snapshot.Get<LocalDungeonState>()!.RunId != oldRun);
                await DispatchAsync(p1, 37, new byte[8], 12);
                ClearAll();
                await DispatchAsync(p1, 2070, Hp(1, 26, 9200), 13);
                Check.Equal(9200u, LastSymbol(framesBySession[p3.Session.Id], 203) ?? 0);
                byte[] damage = new PacketWriter(9).U32(223).U32(900).U8(0).Bytes();
                await DispatchAsync(p1, 654, damage, 33);
                Check.Equal(9100u, LastSymbol(framesBySession[p3.Session.Id], 203) ?? 0);
                var retreated = await DispatchAsync(p1, 2073, new PacketWriter(17).Raw(new byte[13]).U32(2).Bytes(), 14);
                Check.Equal("Client110BakalRetreatAccepted", retreated.Outcome);
                Check.True(p1.Session.Snapshot.Get<LocalDungeonState>() is { Phase: LocalDungeonPhase.Idle });
                if (oldRun != Guid.Empty)
                    Check.True(p2.Session.Snapshot.Get<LocalDungeonState>() is { Phase: LocalDungeonPhase.Idle });
                return;
            }

            await DispatchAsync(p1, 2061, Enter(100003150, 1), 15);
            await DispatchAsync(p1, 37, new byte[8], 16);
            await DispatchAsync(p2, 37, new byte[8], 17);
            var dragonRun = p1.Session.Snapshot.Get<LocalDungeonState>()!;
            Check.Equal(100003150u, dragonRun.Definition!.Id);
            byte[] Damage(uint key, uint value) => new PacketWriter(9).U32(key).U32(value).U8(0).Bytes();

            ClearAll();
            await DispatchAsync(p2, 2070, Hp(1, 26, 9200), 40);
            Check.Equal(9200u, LastSymbol(framesBySession[p3.Session.Id], 203) ?? 0);
            ClearAll();
            await DispatchAsync(p1, 654, Damage(223, 1000), 41);
            Check.Equal(9000u, LastSymbol(framesBySession[p3.Session.Id], 203) ?? 0);

            ClearAll();
            await DispatchAsync(p3, 2070, Hp(1, 26, 8100), 42);
            await DispatchAsync(p3, 654, Damage(224, 2000), 43);
            Check.True(LastSymbol(framesBySession[p1.Session.Id], 203) is null,
                "A party outside the dragon encounter cannot publish that dragon's HP.");

            var kill = new byte[74];
            BinaryPrimitives.WriteUInt16LittleEndian(kill.AsSpan(0, 2), LocalDungeonNavigation.SceneActorBase(dragonRun));
            BinaryPrimitives.WriteUInt16LittleEndian(kill.AsSpan(4, 2), 3101);
            ClearAll();
            await DispatchAsync(p1, 39, kill, 18);
            Check.True(ContainsMapMonster(framesBySession[p3.Session.Id], 26, 0, 0));
            Check.Equal(0u, LastSymbol(framesBySession[p3.Session.Id], 203) ?? uint.MaxValue);

            ClearAll();
            if (scenario == Round2BattleScenario.LateHp)
            {
                await DispatchAsync(p2, 2070, Hp(1, 26, 1200), 19);
                Check.True(!ContainsMapMonster(framesBySession[p3.Session.Id], 26, 0, 1200));
            }
            else
            {
                await DispatchAsync(p1, 654, Damage(223, 8500), 20);
                Check.True(!ContainsMapMonster(framesBySession[p3.Session.Id], 26, 0, 1500));
            }
            Check.Equal(0u, LastSymbol(framesBySession[p3.Session.Id], 203) ?? 0);
        }
        finally
        {
            foreach (var session in sessions)
                await session.DisposeAsync();
        }
    }

    private sealed class Round2RoomBarrier(ICommandExecutor inner, Func<SessionCommand, bool> holds,
        TaskCompletionSource entered, TaskCompletionSource release) : ICommandExecutor
    {
        public async ValueTask<CommandEffect> ExecuteAsync(SessionCommand command, CommandContext context, CancellationToken token)
        {
            if (holds(command))
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
            }
            return await inner.ExecuteAsync(command, context, token);
        }
    }
}
