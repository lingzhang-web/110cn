using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;
using Serve100.Host;
using Serve100.Infrastructure.Resources;
using Serve100.Infrastructure.Storage;
using Serve100.Protocol;
using Serve100.Game;

namespace Serve100.Tests;

public static class Client110MainMissionTests
{
    public static IEnumerable<(string, Func<Task>)> Cases(bool mySql)
    {
        yield return ("110CN Main Mission daily and weekly proof, claim and period rules", ProgressAndClaims);
        yield return ("110CN Main Mission native C1981, N2172, N2173 codec", Wire);
        yield return ("110CN Main Mission counts advanced clears separately from special dungeon clears", AdvancedClearClassification);
        yield return ("110CN Main Mission qualifies rare kills from native monster metadata", RareMonsterClassification);
        yield return ("110CN Main Mission republishes stored progress on claim rejection", ClaimRejectionRefresh);
        yield return ("110CN Main Mission chat, common inventory, special lobby, fame upgrade and hash migration", Client110Repairs);
        if (mySql) yield return ("MySQL C1981 disassembly, claim, rollback, character switch and return 219/220", NativeClaims);
        if (mySql) yield return ("MySQL Main Mission fame skips receipt history, tracks worn jades and fences stale sessions", MissionFame);
    }

    private static Task RareMonsterClassification()
    {
        using var pvf = OpenMissionPvf();
        const uint rareCode = 109015750;
        string script = "[is named monster]\n1\n";
        if (pvf is not null)
        {
            var index = pvf.ReadIndex("monster", pvf.BudgetPolicy.MaxListBytes);
            script = pvf.ReadText(index.Entries[rareCode], pvf.BudgetPolicy.MaxScriptBytes);
        }
        var metadata = LocalMonsterTemplateDropCatalog.Parse([(rareCode, script)], []);
        var special = new LocalDungeonMonster(rareCode, 110, 0, BlocksRoom: true);
        var regular = special with { Code = 999 };
        var room = new LocalDungeonRoom(0, 0, 1, [special, regular]);
        var definition = new LocalDungeonDefinition(100003306, 110, 0, 0, 0, room);

        Check.True(metadata.IsNamed(rareCode));
        Check.True(!LocalDungeonNamedExperienceRules.IsNamed(definition, special));
        Check.Equal(1, LocalBattlePassCombatProof.MainMissionMonsterType(definition, special, metadata.IsNamed));
        Check.Equal(0, LocalBattlePassCombatProof.MainMissionMonsterType(definition, regular, metadata.IsNamed));
        Check.Equal(2, LocalBattlePassCombatProof.MainMissionMonsterType(definition, special with { Type = 3 }, metadata.IsNamed));
        return Task.CompletedTask;
    }

    private static async Task ClaimRejectionRefresh()
    {
        var mission = new Client110MainMissionDefinition(0, 0, 100, 0, Client110MainMissionGoal.LimitedClaim, 1, [], 50, []);
        var catalog = new Client110MainMissionCatalog([], [mission], [], [], 1, [], "fixture");
        var state = new Client110MainMissionState(1, 1, catalog.ResourceHash, [], [new(0, 0, 1, Claimed: true)])
        {
            WeeklyPoints = 50
        };

        await using var session = new GameSession(16, new SeedExecutor((request, account) =>
            request.Operation == Client110MainMissionOperation.Project
                ? new(true, state, account)
                : new(false, state, account, Reason: "Main mission is incomplete or already claimed")));
        var selected = new LocalCharacter(1, 0, "Mission", 0, 110, 1, 1,
            new(ImmutableDictionary<string, long>.Empty), 38, 1, 500, 200, 0, 0, new string('A', 64));
        var account = new LocalAccountSnapshot("local", session.Id, 1, LocalEntryPhase.TownReady, [selected], selected);
        await session.SubmitAsync(new Seed(account, new LocalAssetsSnapshot(session.Id, 1, selected.Id, selected.Revision, [])));
        var handler = Client110MainMissionModule.Handler(catalog, null);
        var frames = new List<WirePacket>();
        var context = new RouteContext(session, (frame, _) =>
        {
            frames.Add(PacketCodec.Decode(frame, TransportKind.Game, PacketDirection.ServerToClient));
            return ValueTask.CompletedTask;
        }, (_, _) => ValueTask.CompletedTask) { Client110Bridge = true };
        for (ushort sequence = 1; sequence <= 2; sequence++)
        {
            frames.Clear();
            var result = await handler.HandleAsync(new(TransportKind.Game, PacketDirection.ClientToServer, 1, 1981,
                sequence, false, Request(2, 0), []), context, default);
            Check.Equal("Client110MainMissionRejected", result.Outcome);
            Check.Bytes(Client110MainMissionPackets.Ack(2, 4), frames.Single(frame => frame.Opcode == 1981).Body);
            var weekly = frames.Single(frame => frame.Opcode == Client110MainMissionPackets.WeeklyNotice).Body;
            Check.Equal(50, BinaryPrimitives.ReadInt32LittleEndian(weekly));
            Check.Equal(1, BinaryPrimitives.ReadInt32LittleEndian(weekly.AsSpan(45)));
        }
    }

    private static Task AdvancedClearClassification()
    {
        using var pvf = OpenMissionPvf();
        var catalog = pvf is not null
            ? Client110MainMissionResources.Load(pvf, new LocalPvfItemTemplates(pvf))
            : new Client110MainMissionCatalog([], [
                new(1, 0, 100, 0, Client110MainMissionGoal.HigherClear, 2, [], 50, []),
                new(2, 1, 100, 0, Client110MainMissionGoal.DungeonClear, 1, [100003305], 50, [])
            ], [], [..LocalDungeonCatalog.Client110MainMissionAdvancedCompletions], 1, [], "fixture");
        var higher = catalog.Weekly.First(row => row.Goal == Client110MainMissionGoal.HigherClear);
        var arbitrator = catalog.Weekly.Single(row => row.Goal == Client110MainMissionGoal.DungeonClear && row.Conditions.Contains(100003305));
        var state = new Client110MainMissionState(1, 1, catalog.ResourceHash, [],
            [new(higher.Slot, higher.Id), new(arbitrator.Slot, arbitrator.Id)]);

        var specialClear = Client110MainMissionRules.Observe(state, catalog, Client110MainMissionGoal.DungeonClear, 100003305);
        Check.Equal(1, specialClear.Weekly.Single(row => row.Id == arbitrator.Id).Progress);
        Check.Equal(0, specialClear.Weekly.Single(row => row.Id == higher.Id).Progress);
        Check.Equal(specialClear, Client110MainMissionRules.Observe(specialClear, catalog, Client110MainMissionGoal.DungeonClear, 100003221));
        Check.Equal(specialClear, Client110MainMissionRules.Observe(specialClear, catalog, Client110MainMissionGoal.DungeonClear, 400001561));

        var advancedClear = Client110MainMissionRules.Observe(specialClear, catalog, Client110MainMissionGoal.DungeonClear, 400001392);
        Check.Equal(1, advancedClear.Weekly.Single(row => row.Id == higher.Id).Progress);
        Check.Equal(1, advancedClear.Weekly.Single(row => row.Id == arbitrator.Id).Progress);
        return Task.CompletedTask;
    }

    private static PvfResourceProvider? OpenMissionPvf()
    {
        string? path = Environment.GetEnvironmentVariable("S9A1_CLIENT110_MAIN_MISSION_PVF");
        return path is null ? null : new PvfResourceProvider(path,
            Environment.GetEnvironmentVariable("S9A1_CLIENT110_MAIN_MISSION_PROFILE"), budgetPolicy: ResourceBudgetPolicy.Client110);
    }

    private static Task ProgressAndClaims()
    {
        var daily = new Client110MainMissionDefinition(168, 0, 100, 0, Client110MainMissionGoal.ProperClear, 2, [], 50, []);
        var weekly = new Client110MainMissionDefinition(40, 0, 100, 0, Client110MainMissionGoal.ProperClear, 1, [], 50, []);
        var catalog = new Client110MainMissionCatalog([daily], [weekly], [100002676], [], 1, [], "fixture");
        long now = new DateTimeOffset(2026, 11, 30, 0, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        var state = Client110MainMissionRules.Refresh(null, catalog, 100, 0, now, 12);
        Check.Equal(168, state.Daily.Single().Id);
        Check.Equal(40, state.Weekly.Single().Id);
        Check.Throws<InvalidDataException>(() => Client110MainMissionRules.Claim(state, catalog, false, 0));
        Check.Equal(state, Client110MainMissionRules.Observe(state, catalog, Client110MainMissionGoal.DungeonClear, 100000001));
        state = Client110MainMissionRules.Observe(state, catalog, Client110MainMissionGoal.DungeonClear, 100002676);
        Check.Equal(1, state.Daily.Single().Progress);
        state = Client110MainMissionRules.Claim(state, catalog, true, 0);
        Check.True(state.Weekly.Single().Claimed);
        state = Client110MainMissionRules.Observe(state, catalog, Client110MainMissionGoal.DungeonClear, 100002676);
        state = Client110MainMissionRules.Claim(state, catalog, false, 0);
        Check.True(state.Daily.Single().Claimed);
        Check.Throws<InvalidDataException>(() => Client110MainMissionRules.Claim(state, catalog, false, 0));
        var nextDay = Client110MainMissionRules.Refresh(state, catalog, 100, 0, now + 86400, 13);
        Check.True(!nextDay.Daily.Single().Claimed);
        Check.True(nextDay.Weekly.Single().Claimed);
        Check.Equal(2, nextDay.Rest);
        var limited = daily with { Id = 5008, Slot = 3, Variant = 5000, Count = 1 };
        var alternate = limited with { Id = 5028, Variant = 5020 };
        var dailyCatalog = catalog with { Daily = [daily, limited, alternate] };
        var luckA = Client110MainMissionRules.Refresh(null, dailyCatalog, 100, 0, now, 12);
        var luckB = Client110MainMissionRules.Refresh(null, dailyCatalog, 100, 0, now, 15);
        Check.Equal(luckA.Daily.Single(row => row.Slot == 3).Id, luckB.Daily.Single(row => row.Slot == 3).Id);
        Check.Throws<InvalidDataException>(() => Client110MainMissionRules.Reroll(luckA, dailyCatalog, 3, 100, 0, 8));
        luckA = Client110MainMissionRules.Observe(luckA with { Rest = 12 }, dailyCatalog, Client110MainMissionGoal.DungeonClear, 100002676, 2);
        var limitedClaim = Client110MainMissionRules.Claim(luckA, dailyCatalog, false, 3);
        Check.Equal(12, limitedClaim.Rest);
        var regularClaim = Client110MainMissionRules.Claim(limitedClaim, dailyCatalog, false, 0);
        Check.Equal(9, regularClaim.Rest);
        Check.Equal(100, regularClaim.DailyPoints);
        return Task.CompletedTask;
    }

    private static byte[] Request(int op, int target) => new PacketWriter(24).Raw(new byte[13]).I32(op).I32(target).Raw(new byte[3]).Bytes();

    private static Task Wire()
    {
        Check.Equal(new Client110MainMissionRequest(4, -1), Client110MainMissionPackets.Read(Request(4, -1)));
        var bad = Request(1, 2);
        bad[23] = 1;
        Check.Throws<ProtocolException>(() => Client110MainMissionPackets.Read(bad));
        Check.Bytes(Convert.FromHexString("01010000000000000000000000"), Client110MainMissionPackets.Ack(1, 0));
        var daily = Client110MainMissionPackets.Daily(12, 1, 50, 4, 1, 0, 2, [new(2, 2148, 3, true, RestBonus: true), new(1, 832, 2, true, RestBonus: false)]);
        Check.Equal(182, daily.Length);
        Check.Equal(2148, BinaryPrimitives.ReadInt32LittleEndian(daily.AsSpan(102)));
        Check.Equal(3, BinaryPrimitives.ReadInt32LittleEndian(daily.AsSpan(106)));
        Check.Equal(2, BinaryPrimitives.ReadInt32LittleEndian(daily.AsSpan(138)));
        Check.Equal(1, BinaryPrimitives.ReadInt32LittleEndian(daily.AsSpan(98)));
        Check.Equal(-1, BinaryPrimitives.ReadInt32LittleEndian(daily.AsSpan(22)));
        using var crypto = new Client110PacketCrypto(Enumerable.Range(0, LocalChannelInformationPackets.CodecMaterialLength).Select(i => (byte)((i * 7 + 3) & 0xFF)).ToArray());
        var encoded1981 = Client110PacketCodec.EncodeGameC2S(1, 1981, 9, Request(3, 1)[..21], crypto);
        var decoded1981 = Client110PacketCodec.DecodeGameC2S(encoded1981, crypto);
        Check.Equal(21, decoded1981.Body.Length);
        Check.Equal(new Client110MainMissionRequest(3, 1), Client110MainMissionPackets.Read(decoded1981.Body));
        var weekly = Client110MainMissionPackets.Weekly(200, 1, true, [new(0, 0, 1, false)]);
        Check.Equal(169, weekly.Length);
        Check.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(weekly.AsSpan(9)));
        Check.Equal(1, BinaryPrimitives.ReadInt32LittleEndian(weekly.AsSpan(13)));
        return Task.CompletedTask;
    }

    private static async Task Client110Repairs()
    {
        string hash = new('A', 64);
        var commonTemplate = new LocalItemTemplate(10345205, LocalItemKind.Stackable, 121, 176, ushort.MaxValue, 99999, 0, 1,
            ushort.MaxValue, hash) { AccountCommonInventory = true };
        var bagTemplate = new LocalItemTemplate(10350495, LocalItemKind.Stackable, 65, 120, ushort.MaxValue, 99999, 0, 1,
            ushort.MaxValue, hash);

        // 1. Noblesse Code final boss (400001978 / 100003315) satisfies 100003294 mission, and GaeBolg 100003325 satisfies HigherClear.
        var noblesseMission = new Client110MainMissionDefinition(44, 2, 110, 0, Client110MainMissionGoal.DungeonClear, 1, [100003220, 100003221, 100003294], 50, []);
        var higherMission = new Client110MainMissionDefinition(66, 3, 110, 0, Client110MainMissionGoal.HigherClear, 2, [], 50, []);
        var properLow = new Client110MainMissionDefinition(168, 0, 100, 0, Client110MainMissionGoal.ProperClear, 4, [], 50, []) { Variant = 160 };
        var properHigh = new Client110MainMissionDefinition(172, 0, 110, 45142, Client110MainMissionGoal.ProperClear, 2, [], 50, [new(commonTemplate, 5, new(1, 0))]) { Variant = 160 };
        var chatNormal = new Client110MainMissionDefinition(2092, 2, 100, 0, Client110MainMissionGoal.NormalChat, 1, [], 50, [new(commonTemplate, 2, new(1, 0)), new(bagTemplate, 1, new(1, 0))]) { Variant = 2080 };
        var chatGuild = new Client110MainMissionDefinition(2052, 2, 100, 0, Client110MainMissionGoal.GuildChat, 1, [], 50, []) { Variant = 2040 };
        var weeklyLow = new Client110MainMissionDefinition(40, 2, 100, 0, Client110MainMissionGoal.ProperClear, 8, [], 50, []) { Variant = 40, AccountFame = true };
        var weeklyHigh = new Client110MainMissionDefinition(45, 2, 110, 36132, Client110MainMissionGoal.DungeonClear, 1, [100003305], 50, []) { Variant = 40, AccountFame = true };
        var catalog = new Client110MainMissionCatalog(
            [properLow, properHigh, chatNormal, chatGuild],
            [noblesseMission, higherMission, weeklyLow, weeklyHigh],
            [100003305, 100003306, 400001978, 100003325],
            [..LocalDungeonCatalog.Client110MainMissionAdvancedCompletions],
            1, [], "hash-v1")
        {
            DailyTiers =
            [
                new(0, 110, 45142, ImmutableSortedDictionary<int, ImmutableArray<LocalAssetGrant>>.Empty.Add(0, [new(commonTemplate, 1, new(1, 0))])),
                new(10, 100, 0, ImmutableSortedDictionary<int, ImmutableArray<LocalAssetGrant>>.Empty.Add(0, [new(commonTemplate, 2, new(1, 0))]))
            ],
            WeeklyTiers =
            [
                new(0, 100, 36132, ImmutableSortedDictionary<int, ImmutableArray<LocalAssetGrant>>.Empty.Add(200, [new(commonTemplate, 1, new(1, 0))])),
                new(1, 100, 0, ImmutableSortedDictionary<int, ImmutableArray<LocalAssetGrant>>.Empty.Add(200, [new(bagTemplate, 1, new(1, 0))]))
            ]
        };

        var dungeonState = new Client110MainMissionState(1, 1, catalog.ResourceHash, [new(0, 172)], [new(2, 44), new(3, 66)]);
        var afterNoblesse = Client110MainMissionRules.Observe(dungeonState, catalog, Client110MainMissionGoal.DungeonClear, 400001978);
        Check.Equal(1, afterNoblesse.Weekly.Single(r => r.Id == 44).Progress);
        Check.Equal(1, afterNoblesse.Weekly.Single(r => r.Id == 66).Progress);
        Check.Equal(1, afterNoblesse.Daily.Single(r => r.Id == 172).Progress);
        var afterGaeBolg = Client110MainMissionRules.Observe(afterNoblesse, catalog, Client110MainMissionGoal.DungeonClear, 100003325);
        Check.Equal(2, afterGaeBolg.Weekly.Single(r => r.Id == 66).Progress);
        Check.Equal(2, afterGaeBolg.Daily.Single(r => r.Id == 172).Progress);

        // 2. Fame upgrade from 0 -> 50000 when untouched, freeze once progressed, and smooth ResourceHash migration.
        long now = new DateTimeOffset(2026, 12, 7, 12, 0, 0, TimeSpan.Zero).ToUnixTimeSeconds();
        var freshZero = Client110MainMissionRules.Refresh(null, catalog, 110, 0, now, 77, accountFame: 0);
        Check.Equal(10, freshZero.DailyTier);
        Check.Equal(1, freshZero.WeeklyTier);
        Check.Equal(0u, freshZero.AccountFame);
        Check.Equal(168, freshZero.Daily.Single(r => r.Slot == 0).Id);
        var upgraded = Client110MainMissionRules.Refresh(freshZero, catalog, 110, 50000, now, 77, accountFame: 50000, allowFameUpgrade: true);
        Check.Equal(0, upgraded.DailyTier);
        Check.Equal(0, upgraded.WeeklyTier);
        Check.Equal(50000u, upgraded.AccountFame);
        Check.Equal(172, upgraded.Daily.Single(r => r.Slot == 0).Id);
        var progressedLow = Client110MainMissionRules.Observe(freshZero, catalog, Client110MainMissionGoal.DungeonClear, 100003305);
        var keptAfterProgress = Client110MainMissionRules.Refresh(progressedLow, catalog, 110, 50000, now, 77, accountFame: 50000, allowFameUpgrade: true);
        Check.Equal(10, keptAfterProgress.DailyTier);
        Check.Equal(1, keptAfterProgress.Daily.Single(r => r.Slot == 0).Progress);
        var migratedCatalog = catalog with { ResourceHash = "hash-v2" };
        var migrated = Client110MainMissionRules.Refresh(progressedLow, migratedCatalog, 110, 0, now, 77, accountFame: 0);
        Check.Equal("hash-v2", migrated.ResourceHash);
        Check.Equal(1, migrated.Daily.Single(r => r.Slot == 0).Progress);

        // 3. 110CN chat outcomes (C17 kind=3, C17 guild, C416 kind=3/6) + ignore party chat kind=2.
        var chatOps = new List<Client110MainMissionOperation>();
        var selected = new LocalCharacter(1, 0, "ChatHero", 0, 110, 1, 1,
            new(ImmutableDictionary<string, long>.Empty), 38, 1, 500, 200, 0, 0, hash);
        selected = selected with { Gameplay = selected.Gameplay with { Initialized = true } };
        await using var chatSession = new GameSession(16, new SeedExecutor((request, acc) =>
        {
            chatOps.Add(request.Operation);
            return new(true, freshZero, acc);
        }));
        var townAccount = new LocalAccountSnapshot("local", chatSession.Id, 1, LocalEntryPhase.TownReady, [selected], selected);
        await chatSession.SubmitAsync(new Seed(townAccount, new LocalAssetsSnapshot(chatSession.Id, 1, selected.Id, selected.Revision, [])));
        var chatFrames = new List<WirePacket>();
        var chatCtx = new RouteContext(chatSession, (frame, _) =>
        {
            chatFrames.Add(PacketCodec.Decode(frame, TransportKind.Game, PacketDirection.ServerToClient));
            return ValueTask.CompletedTask;
        }, (_, _) => ValueTask.CompletedTask) { Client110Bridge = true };

        async Task RunChat(ushort opcode, byte kind, string outcome)
        {
            var wrapped = Client110MainMissionModule.AfterAction(new StaticHandler(new(outcome)), catalog);
            await wrapped.HandleAsync(new(TransportKind.Game, PacketDirection.ClientToServer, 1, opcode, 1, false, [kind], []), chatCtx, default);
        }
        await RunChat(LocalChatPackets.Opcode, 2, "Client110ChatDelivered");
        await RunChat(LocalChatPackets.Opcode, 3, "Client110ChatDelivered");
        await RunChat(LocalChatPackets.Opcode, 6, "Client110GuildChatDelivered");
        await RunChat(LocalChatPackets.LinkedOpcode, 3, "Client110LinkedChatDelivered");
        await RunChat(LocalChatPackets.LinkedOpcode, 6, "Client110LinkedChatDelivered");
        Check.True(chatOps.SequenceEqual([
            Client110MainMissionOperation.AcceptedNormalChat,
            Client110MainMissionOperation.AcceptedGuildChat,
            Client110MainMissionOperation.AcceptedNormalChat,
            Client110MainMissionOperation.AcceptedGuildChat
        ]), $"Unexpected chat ops: {string.Join(',', chatOps)}");

        // 4. Special lobby (ch88 GaeBolg, Phase == Selected) allows CanOperate + C1981 claim emits N14(0) + N14(45) without full N13(0).
        var specialChannel = new LocalChannelState(LocalChannelKind.SpecialLobby, Ready: true, Position: new(170, 0, 500, 200, 0))
        {
            SpecialChannelId = 88,
            SelectionGeneration = 1,
            RelaxedClient110Admission = true
        };
        var specialAccount = townAccount with { Phase = LocalEntryPhase.Selected };
        Check.True(Client110MainMissionRules.CanOperate(specialAccount, specialChannel));
        var beforeAssets = new LocalAssetsSnapshot(chatSession.Id, 1, selected.Id, selected.Revision, []);
        var claimedPlan = Client110MainMissionPlans.Create(specialAccount, beforeAssets,
            new(Client110MainMissionRules.DayAt(now), Client110MainMissionRules.WeekAt(now), catalog.ResourceHash, [new(2, 2092, 1)], []),
            new(5, Client110MainMissionOperation.DailyClaim, 2), catalog, now, 99, 0, specialChannel);
        Check.True(claimedPlan.Next.Daily.Single().Claimed);
        Check.True(!claimedPlan.Next.Daily.Single().RestBonus);
        Check.True(LocalItemRules.All(claimedPlan.Assets).Any(r => r.Location == LocalItemRules.CommonInventoryLocation && r.Template.TemplateId == 10345205));
        Check.True(LocalItemRules.All(claimedPlan.Assets).Any(r => r.Location == 0 && r.Template.TemplateId == 10350495));

        await using var claimSession = new GameSession(16, new SeedExecutor((request, acc) =>
            request.Operation == Client110MainMissionOperation.DailyClaim
                ? new(true, claimedPlan.Next, acc, beforeAssets, claimedPlan.Assets)
                : new(true, claimedPlan.Next, acc)));
        await claimSession.SubmitAsync(new Seed(specialAccount, beforeAssets));
        var claimFrames = new List<WirePacket>();
        var claimCtx = new RouteContext(claimSession, (frame, _) =>
        {
            claimFrames.Add(PacketCodec.Decode(frame, TransportKind.Game, PacketDirection.ServerToClient));
            return ValueTask.CompletedTask;
        }, (_, _) => ValueTask.CompletedTask) { Client110Bridge = true };
        var claimHandler = Client110MainMissionModule.Handler(catalog, null);
        var claimResult = await claimHandler.HandleAsync(
            new(TransportKind.Game, PacketDirection.ClientToServer, 1, 1981, 5, false, Request(1, 2)[..21], []), claimCtx, default);
        Check.Equal("Client110MainMissionApplied", claimResult.Outcome);
        Check.True(!claimFrames.Any(f => f.Opcode == 13 && f.Body.Length > 0 && f.Body[0] == 0), "MainMission claim must not emit full N13 ordinary bag");
        Check.True(claimFrames.Any(f => f.Opcode == 14), "Expected N14 ordinary bag delta");
        Check.True(claimFrames.Any(f => f.Opcode == 13 && f.Body.Length > 0 && f.Body[0] == LocalItemRules.CommonInventoryLocation), "Expected N13 common inventory (list=45) sync");
    }

    private sealed class StaticHandler(RouteResult result) : IFrameHandler
    {
        public ValueTask<RouteResult> HandleAsync(WirePacket packet, RouteContext context, CancellationToken token)
            => ValueTask.FromResult(result);
    }

    private static async Task MissionFame()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = deadline.Token;
        await using var fixture = await MySqlTestDatabase.CreateAsync(token);
        await using var lease = await MySqlLocalEntryTests.Activate(fixture);
        var store = new MySqlStateStore(lease);
        var account = MySqlLocalEntryTests.Commit(await store.PrepareLoginAsync(Guid.NewGuid(), token));
        account = MySqlLocalEntryTests.Commit(await store.PrepareSaveAsync(account,
            account with { Phase = LocalEntryPhase.CharacterList }, false, token));
        var template = new CommerceIntegrationTests.Characters().Get(0)!;
        foreach (string name in new[] { "测试名望甲", "测试名望乙" })
            account = MySqlLocalEntryTests.Commit(await store.PrepareCreateAsync(account, name, template, 100, token));
        account = MySqlLocalEntryTests.Commit(await store.PrepareSaveAsync(account,
            account with { Phase = LocalEntryPhase.TownReady, Selected = account.Characters[0] }, false, token));
        var other = account.Characters[1].Id;
        var jade = new LocalItemTemplate(400410174, LocalItemKind.WeiyangOdd, 0, 99, ushort.MaxValue, 1, 0, 1,
            ushort.MaxValue, new string('A', 64)) { Weiyang = new LocalWeiyangItemMetadata(0, 2, "[sealing]") };
        var body = new string('R', 65500);
        var history = JsonSerializer.SerializeToUtf8Bytes(Enumerable.Range(0, 128).ToDictionary(
            i => $"history:{i}", i => new LocalRewardReceipt($"history:{i}", body, "ok", 1)));
        await using (var db = await fixture.Factory.OpenAsync(token))
        {
            using var sql = db.CreateCommand();
            sql.CommandText = """
                UPDATE local_character_receipts SET receipts_json=@history WHERE character_id=@id;
                INSERT INTO local_item_assets(account,character_id,instance_id,template_json,count,location,slot,attributes_json,raw119,detail)
                SELECT account,id,@uid,@template,1,47,200,@attributes,@raw,X'' FROM local_entry_characters WHERE id=@id;
                """;
            sql.Parameters.AddWithValue("@id", other);
            sql.Parameters.AddWithValue("@history", history);
            sql.Parameters.AddWithValue("@uid", Guid.NewGuid().ToString("N"));
            sql.Parameters.AddWithValue("@template", JsonSerializer.SerializeToUtf8Bytes(jade));
            sql.Parameters.AddWithValue("@attributes", JsonSerializer.SerializeToUtf8Bytes(new LocalItemAttributes(1, 0)
                { WeiyangOdd = new LocalWeiyangOddState(new LocalWeiyangOddOption(6, -30, 0), null, null, null) }));
            sql.Parameters.AddWithValue("@raw", new byte[119]);
            Check.Equal(2, await sql.ExecuteNonQueryAsync(token));
        }
        int calls = 0, seenReceipts = 0;
        store.InitializeClient110MainMission(new Client110MainMissionCatalog([], [], [], [], 1, [], "test")
        {
            FameResolver = (profile, assets) =>
            {
                ++calls;
                seenReceipts += assets.Receipts.Count;
                Check.True(assets.Current(profile));
                Check.True(assets.Worn.Select(i => i.InstanceId).SequenceEqual(profile.Selected!.Worn.Select(i => i.InstanceId)));
                return assets.Items.Any(i => i.Location == 47 && i.Slot == 200) ? 777u : 100u;
            }
        });
        long allocated = GC.GetTotalAllocatedBytes(true);
        var watch = Stopwatch.StartNew();
        Check.Equal(777u, await store.ReadClient110MainMissionFameAsync(account, token));
        double first = watch.Elapsed.TotalMilliseconds;
        long bytes = GC.GetTotalAllocatedBytes(true) - allocated;
        watch.Restart();
        Check.Equal(777u, await store.ReadClient110MainMissionFameAsync(account, token));
        Console.WriteLine($"MISSION_FAME historyBytes={history.Length} firstMs={first:F2} firstAllocated={bytes} repeatMs={watch.Elapsed.TotalMilliseconds:F2} receipts={seenReceipts}");
        Check.Equal(0, seenReceipts);
        Check.Equal(2, calls);
        await Check.ThrowsAsync<LocalEntryLeaseException>(() => store.ReadClient110MainMissionFameAsync(
            account with { Epoch = account.Epoch + 1 }, token));
        await MySqlCounterTests.ExecuteAsync(fixture.Factory, $"""
            UPDATE local_item_assets SET slot=2 WHERE character_id={other} AND location=47 AND slot=200;
            UPDATE local_entry_characters SET revision=revision+1 WHERE id={other};
            """, token);
        Check.Equal(100u, await store.ReadClient110MainMissionFameAsync(account, token));
        Check.Equal(4, calls);
    }

    private static async Task NativeClaims()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(75));
        var token = deadline.Token;
        await using var fixture = await MySqlTestDatabase.CreateAsync(token);
        await using var lease = await MySqlLocalEntryTests.Activate(fixture);
        var clock = new MainMissionTestClock(new DateTimeOffset(2026, 11, 30, 0, 0, 0, TimeSpan.Zero));
        var store = new MySqlStateStore(lease, clock);
        string hash = new('A', 64);
        LocalAssetGrant Reward(uint id) => new(new(id, LocalItemKind.Stackable, 65, 120, ushort.MaxValue, 999, 0, 1,
            ushort.MaxValue, hash), 1, new(1, 0));
        var daily = new Client110MainMissionDefinition(2148, 2, 100, 0, Client110MainMissionGoal.Disassemble, 1, [], 50, [Reward(10345070)]);
        var weekly = new Client110MainMissionDefinition(20, 1, 100, 500, Client110MainMissionGoal.DailyClaim, 1, [], 200, [Reward(10345069)]) { AccountFame = true };
        var catalog = new Client110MainMissionCatalog([daily, daily with { Id = 2147 }], [weekly], [], [], 1, [1, 1000], "fixture")
        {
            FameResolver = (account, _) => checked((uint)account.Selected!.Stats.Values.GetValueOrDefault("fame")),
            DailyTiers = [new(0, 100, 0, ImmutableSortedDictionary<int, ImmutableArray<LocalAssetGrant>>.Empty.Add(0, [Reward(10345205)]).Add(50, [Reward(10350495)]))],
            WeeklyTiers = [new(0, 100, 0, ImmutableSortedDictionary<int, ImmutableArray<LocalAssetGrant>>.Empty.Add(200, [Reward(10344969)]))]
        };
        var returnCatalog = new Client110ReturnCatalog(2419200,
            new[] { new Client110ReturnMission(219, "daily mission", 100, 1, [], [Reward(490017645)], false),
                new Client110ReturnMission(220, "weekly mission", 100, 1, [], [Reward(490017646)], false),
                new Client110ReturnMission(1, "proper dungeon clear - daily", 110, 3, [], [Reward(490017647)], true) }
                .ToImmutableDictionary(row => row.Id), [], ImmutableDictionary<int, ImmutableArray<LocalAssetGrant>>.Empty);
        store.InitializeClient110MainMission(catalog);

        var itemTemplates = new CommerceIntegrationTests.Items();
        var merchant = CommerceTests.FixtureCatalog(equipment: true, change: (texts, _) =>
            texts["town/local.twn"] = texts["town/local.twn"].Replace("[area]\n0 ", "[area]\n1 ", StringComparison.Ordinal));
        var dispatcher = new Client110MainMissionExecutor(store, store, catalog,
            new Client110ReturnExecutor(store, store, returnCatalog,
                new LocalCommerceExecutor(store, merchant, itemTemplates, new SeedExecutor()), clock),
            () => clock.GetUtcNow().ToUnixTimeSeconds());
        await using var session = new GameSession(64, dispatcher);
        var account = MySqlLocalEntryTests.Commit(await store.PrepareLoginAsync(session.Id, token));
        await store.InitializeClient110ReturnAsync(returnCatalog, cloudEnabled: false, token);
        account = MySqlLocalEntryTests.Commit(await store.PrepareSaveAsync(account, account with { Phase = LocalEntryPhase.CharacterList }, false, token));
        var template = new CommerceIntegrationTests.Characters().Get(0)!;
        account = MySqlLocalEntryTests.Commit(await store.PrepareCreateAsync(account, "测试日任务", template, 100, token));
        account = MySqlLocalEntryTests.Commit(await store.PrepareCreateAsync(account, "测试周任务", template, 100, token));
        ushort secondId = account.Characters[1].Id;
        ushort firstId = account.Characters[0].Id;
        account = MySqlLocalEntryTests.Commit(await store.PrepareSaveAsync(account,
            account with { Phase = LocalEntryPhase.TownReady, Selected = account.Characters[1] }, false, token));
        var secondCharacter = account.Selected!;
        var famed = secondCharacter with { Level = 100, Stats = new(secondCharacter.Stats.Values.SetItem("fame", 777)) };
        var secondAssets = await store.ReadAssetsAsync(account, token);
        using (var fameUpdate = await store.PrepareGameplayChangeAsync(account, secondAssets, famed, secondAssets, token))
        {
            fameUpdate.Commit();
            account = fameUpdate.ProposedAccount;
        }
        account = MySqlLocalEntryTests.Commit(await store.PrepareSaveAsync(account,
            account with { Phase = LocalEntryPhase.CharacterList, Selected = null }, false, token));
        account = MySqlLocalEntryTests.Commit(await store.PrepareSaveAsync(account,
            account with { Phase = LocalEntryPhase.TownReady, Selected = account.Characters.Single(row => row.Id == firstId) }, false, token));
        var character = account.Selected! with { Level = 100, Gameplay = account.Selected!.Gameplay with { Initialized = true, Progression = account.Selected.Gameplay.Progression with { Hp = 100 } } };
        var assets = await store.ReadAssetsAsync(account, token);
        var equipment = new LocalAssetGrant(itemTemplates.Get(20)!, 1, new(77, 45));
        var equipped = LocalAssetMutations.PlanChange(account, assets, [], [equipment, equipment, equipment], new(), nextCharacter: character);
        using (var initial = await store.PrepareGameplayChangeAsync(account, assets, character, equipped, token))
        {
            initial.Commit();
            account = initial.ProposedAccount;
            assets = initial.ProposedAssets;
        }
        var endSequence = new Client110MainMissionCommand(ushort.MaxValue, Client110MainMissionOperation.Reroll, 2);
        long now = clock.GetUtcNow().ToUnixTimeSeconds();
        var recent = Client110MainMissionReplay.For(account, null, now).Remember(endSequence, now);
        Check.True(recent.Contains(endSequence));
        Check.True(!recent.Contains(endSequence with { Sequence = 0 }));
        Check.True(!Client110MainMissionReplay.For(account, recent, now + 3).Contains(endSequence));
        await session.SubmitAsync(new Seed(account, assets), token);
        var returnProjected = (Client110ReturnOutcome)(await session.SubmitAsync(new Client110ReturnCommand(1, Client110ReturnOperation.Project, 0), token)).Outcome!;
        Check.True(returnProjected.Accepted, returnProjected.Reason ?? "return projection failed");
        var projected = (Client110MainMissionOutcome)(await session.SubmitAsync(new Client110MainMissionCommand(2, Client110MainMissionOperation.Project, 0), token)).Outcome!;
        Check.True(projected.Accepted, projected.Reason ?? "Main Mission projection failed");
        Check.Equal(777u, projected.State!.AccountFame);

        var captured = new List<WirePacket>();
        var context = new RouteContext(session, (bytes, _) =>
        {
            captured.Add(PacketCodec.Decode(bytes, TransportKind.Game, PacketDirection.ServerToClient));
            return ValueTask.CompletedTask;
        }, (_, _) => ValueTask.CompletedTask) { Client110Bridge = true };
        var handler = Client110MainMissionModule.Handler(catalog, returnCatalog);
        using var crypto = new Client110PacketCrypto(Enumerable.Range(0, LocalChannelInformationPackets.CodecMaterialLength).Select(i => (byte)((i * 13 + 7) & 0xFF)).ToArray());
        Check.Equal("Client110MainMissionRejected", await Send(1, 2, 3));
        Check.Equal("Client110MainMissionRejected", await Send(4, -1, 3));
        var originalTask = (await store.ReadClient110MainMissionAsync(Current(), token))!.Daily.Single().Id;
        Check.Equal("Client110MainMissionApplied", await Send(5, 2, 30));
        Check.Equal("Client110MainMissionRejected", await Send(5, 2, 30));
        Check.True((await store.ReadClient110MainMissionAsync(Current(), token))!.Daily.Single().Id != originalTask);
        Check.Equal(0, (await ReturnProgress()).GetValueOrDefault(219));

        ushort slot = assets.Weapons.Min(row => row.Slot);
        var disjoint = (LocalCommerceOutcome)(await session.SubmitAsync(new LocalDisassembleCommand(4, 0, ushort.MaxValue, 1, [slot]), token)).Outcome!;
        Check.True(disjoint.Result == LocalCommerceStatus.Disassembled, $"{disjoint.Result}: {disjoint.Reason} (slot={slot})");
        Check.Equal(1, (await store.ReadClient110MainMissionAsync(Current(), token))!.Daily.Single().Progress);
        Check.Equal(0, (await ReturnProgress()).GetValueOrDefault(219));
        await MySqlCounterTests.ExecuteAsync(fixture.Factory,
            "CREATE TRIGGER test_main_claim_rollback BEFORE INSERT ON local_item_assets FOR EACH ROW SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT='C1981 reward rollback'", token);
        Check.Equal("Client110MainMissionRejected", await Send(1, 2, 5));
        Check.True(!(await store.ReadClient110MainMissionAsync(Current(), token))!.Daily.Single().Claimed);
        Check.Equal(0, (await ReturnProgress()).GetValueOrDefault(219));
        await MySqlCounterTests.ExecuteAsync(fixture.Factory, "DROP TRIGGER test_main_claim_rollback", token);

        Check.Equal("Client110MainMissionApplied", await Send(1, 2, 6));
        Check.Equal(1, (await ReturnProgress()).GetValueOrDefault(219));
        Check.Equal(0, (await ReturnProgress()).GetValueOrDefault(220));
        Check.Equal("Client110MainMissionRejected", await Send(1, 2, 7));
        Check.Equal("Client110MainMissionApplied", await Send(2, 1, 8));
        Check.Equal(1, (await ReturnProgress()).GetValueOrDefault(220));
        Check.Equal("Client110MainMissionRejected", await Send(2, 1, 9));
        Check.Equal("Client110MainMissionApplied", await Send(3, 1, 10));
        Check.Equal("Client110MainMissionRejected", await Send(3, 1, 11));
        Check.Equal("Client110MainMissionApplied", await Send(4, -1, 12));
        Check.Equal("Client110MainMissionRejected", await Send(4, 1, 13));
        Check.Equal(1u, (await store.ReadAssetsAsync(Current(), token)).Items.Single(row => row.Template.TemplateId == 10345070).Count);
        Check.Equal(1u, (await store.ReadAssetsAsync(Current(), token)).Items.Single(row => row.Template.TemplateId == 10345069).Count);
        Check.True(captured.Any(packet => packet.Opcode == 2173 && packet.Body.Length == 182));
        Check.True(captured.Any(packet => packet.Opcode == 2172 && packet.Body.Length == 169));
        Check.True(captured.Any(packet => packet.Opcode == 1808));

        int oldDay = (await store.ReadClient110MainMissionAsync(Current(), token))!.Day;
        clock.Now = clock.Now.AddDays(1);
        ushort nextDaySlot = (await store.ReadAssetsAsync(Current(), token)).Weapons.Min(row => row.Slot);
        var newDay = (LocalCommerceOutcome)(await session.SubmitAsync(
            new LocalDisassembleCommand(14, 0, ushort.MaxValue, 1, [nextDaySlot]), token)).Outcome!;
        Check.True(newDay.Result == LocalCommerceStatus.Disassembled, newDay.Reason ?? "new-day disassembly failed");
        var progressed = (await store.ReadClient110MainMissionAsync(Current(), token))!;
        Check.Equal(oldDay + 1, progressed.Day);
        Check.Equal(1, progressed.Daily.Single().Progress);
        Check.True(!progressed.Daily.Single().Claimed && progressed.Weekly.Single().Claimed);
        var old = Current();
        var second = old.Characters.Single(row => row.Id == secondId);
        var roster = MySqlLocalEntryTests.Commit(await store.PrepareSaveAsync(old,
            old with { Phase = LocalEntryPhase.CharacterList, Selected = null }, false, token));
        account = MySqlLocalEntryTests.Commit(await store.PrepareSaveAsync(roster,
            roster with { Phase = LocalEntryPhase.TownReady, Selected = roster.Characters.Single(row => row.Id == second.Id) }, false, token));
        var oldActor = new Client110MainMissionActor(old.OwnerGuid, old.Epoch, old.Selected!.Id, 0);
        await session.SubmitAsync(new Seed(account, await store.ReadAssetsAsync(account, token)), token);
        var staleChat = (Client110MainMissionOutcome)(await session.SubmitAsync(
            new Client110MainMissionCommand(15, Client110MainMissionOperation.AcceptedNormalChat, 0) { ChatActor = oldActor }, token)).Outcome!;
        Check.True(!staleChat.Accepted);
        Check.Equal("Main Mission chat sender selection changed", staleChat.Reason);
        var split = await store.ReadClient110MainMissionAsync(account, token);
        Check.True(split is not null && split.Daily.IsEmpty && split.Weekly.Single().Claimed);
        Check.Equal(1, (await store.ReadClient110ReturnAsync(account, token)).State!.Progress.GetValueOrDefault(220));
        var cold = new MySqlStateStore(lease, clock);
        Check.True((await cold.ReadClient110MainMissionAsync(account, token))!.Weekly.Single().Claimed);
        roster = MySqlLocalEntryTests.Commit(await store.PrepareSaveAsync(account,
            account with { Phase = LocalEntryPhase.CharacterList, Selected = null }, false, token));
        account = MySqlLocalEntryTests.Commit(await store.PrepareSaveAsync(roster,
            roster with { Phase = LocalEntryPhase.TownReady, Selected = roster.Characters.Single(row => row.Id == firstId) }, false, token));
        assets = await store.ReadAssetsAsync(account, token);
        ushort newWeekSlot = assets.Weapons.Single().Slot;
        await session.SubmitAsync(new Seed(account, assets), token);
        clock.Now = clock.Now.AddDays(2);
        var newWeek = (LocalCommerceOutcome)(await session.SubmitAsync(
            new LocalDisassembleCommand(16, 0, ushort.MaxValue, 1, [newWeekSlot]), token)).Outcome!;
        Check.True(newWeek.Result == LocalCommerceStatus.Disassembled, newWeek.Reason ?? "new-week disassembly failed");
        var freshWeek = (await store.ReadClient110MainMissionAsync(Current(), token))!;
        Check.Equal(progressed.Week + 7, freshWeek.Week);
        Check.Equal(777u, freshWeek.AccountFame);
        Check.True(!freshWeek.Weekly.Single().Claimed && freshWeek.Daily.Single().Progress == 1);
        return;

        LocalAccountSnapshot Current() => session.Snapshot.Get<LocalAccountSnapshot>()!;
        async Task<ImmutableDictionary<int, int>> ReturnProgress()
            => (await store.ReadClient110ReturnAsync(Current(), token)).State!.Progress;
        async Task<string> Send(int op, int target, ushort seq)
        {
            byte[] encrypted = Client110PacketCodec.EncodeGameC2S(1, 1981, seq, Request(op, target)[..21], crypto);
            var packet = Client110PacketCodec.DecodeGameC2S(encrypted, crypto);
            return (await handler.HandleAsync(packet, context, token)).Outcome;
        }
    }

    private sealed class MainMissionTestClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed record Seed(LocalAccountSnapshot Account, LocalAssetsSnapshot Assets) : SessionCommand, IModuleOutcome
    {
        public string Status => "Seed";
        public ImmutableArray<IModuleState> StateChanges => [Account, Assets];
    }

    private sealed class SeedExecutor(Func<Client110MainMissionCommand, LocalAccountSnapshot, Client110MainMissionOutcome>? mission = null) : ICommandExecutor
    {
        public ValueTask<CommandEffect> ExecuteAsync(SessionCommand command, CommandContext context, CancellationToken token)
            => ValueTask.FromResult(command switch
            {
                Seed seed => new CommandEffect("Seed", seed),
                Client110MainMissionCommand request when mission is not null =>
                    new CommandEffect("Client110MainMission", mission(request, context.Snapshot.Get<LocalAccountSnapshot>()!)),
                _ => throw new InvalidOperationException("Unexpected Main Mission fixture command")
            });
    }
}
