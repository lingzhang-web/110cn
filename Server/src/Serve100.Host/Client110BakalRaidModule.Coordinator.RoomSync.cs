using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using Serve100.Game;
using Serve100.Protocol;

namespace Serve100.Host;

public static partial class Client110BakalRaidModule
{
    public sealed partial class Client110BakalRaidCoordinator
    {
        /// <summary>
        /// 巴卡尔多人副本加载就绪双向 N3 State 同步：
        /// 无论成员通过 C2072 还是 C37 完成房间加载，均向自己补发同队在图队友 N3，
        /// 并向所有在线在图队友广播自身 N3，确保双端门检测不再因对方“未就绪”锁死过图。
        /// </summary>
        private async ValueTask SyncPartyMemberLoadedN3Async(RouteContext context, ushort sequence, CancellationToken token)
        {
            var selfChar = TryGetSelectedCharacter(context);
            if (selfChar is null)
                return;

            var peerIds = GetActivePartyPeerSessionIds(context.Session.Id);
            if (peerIds.Count > 0)
            {
                byte[] selfStateBody = LocalDungeonPackets.State(selfChar.Id);
                byte[] selfStateFrame = EncodeNotice(3, 0, selfStateBody);
                int syncedPeers = 0;

                for (int i = 0; i < peerIds.Count; i++)
                {
                    var peer = context.OnlinePeer(peerIds[i]);
                    if (peer is null || !peer.Session.Snapshot.Active)
                        continue;
                    var peerRun = peer.Session.Snapshot.Get<LocalDungeonState>();
                    if (peerRun is { Phase: LocalDungeonPhase.Loading or LocalDungeonPhase.Ready }
                        && TryGetSelectedCharacter(peer) is { } peerChar)
                    {
                        await SendNoticeAsync(context, 3, sequence, LocalDungeonPackets.State(peerChar.Id), token);
                        if (peer.TrySendBatch is not null)
                            peer.TrySendBatchChunked([selfStateFrame], () => peer.Session.Snapshot.Active);
                        syncedPeers++;
                    }
                }

                if (syncedPeers > 0)
                {
                    var cur = context.Session.Snapshot.Get<LocalDungeonState>();
                    long readyAt = Environment.TickCount64;
                    string timing = "";
                    lock (_gate)
                    {
                        if (cur?.Room is { } room && TryFindSessionRaidLocked(context.Session.Id, out var raid)
                            && raid.FindMember(context.Session.Id) is { } self && TryGetMemberParty(raid, self, out var party)
                            && party.ActiveRunId == cur.RunId && party.SharedMove is { } move
                            && move.X == room.X && move.Y == room.Y
                            && party.RoomIssuedAt.Remove(context.Session.Id, out long issuedAt))
                            timing = $"; generation={party.RoomGeneration}; issueMs={issuedAt - move.StartedAt}; readyMs={readyAt - issuedAt}";
                    }
                    await context.RecordResultAsync("Client110BakalLoadedN3Synced",
                        $"ch={selfChar.Id}; dgn={cur?.Definition?.Id ?? 0}; room=({cur?.Room?.X ?? 0},{cur?.Room?.Y ?? 0}); peers={syncedPeers}{timing}");
                }
            }

            await FlushPendingIndividualPeerMovesAsync(context, token);
            await PublishPendingPhase2TransitionIfReadyAsync(context, sequence, token);
        }

        private const int ClientActorControlHostModulus = 8;

        internal static int ResolveClientControlHostSlot(int actorId, IReadOnlyList<byte>? activePartySlots)
        {
            int mod8 = Math.Abs(actorId) % ClientActorControlHostModulus;
            if (activePartySlots is not { Count: > 0 })
                return mod8;

            Span<byte> sorted = stackalloc byte[Math.Min(activePartySlots.Count, ClientActorControlHostModulus)];
            int uniqueCount = 0;
            for (int s = 0; s < ClientActorControlHostModulus; s++)
            {
                for (int i = 0; i < activePartySlots.Count; i++)
                {
                    if (activePartySlots[i] == s)
                    {
                        sorted[uniqueCount++] = (byte)s;
                        break;
                    }
                }
            }
            if (uniqueCount == 0)
                return mod8;

            for (int i = 0; i < uniqueCount; i++)
            {
                if (sorted[i] == mod8)
                    return mod8;
            }

            int emptyOrdinal = 0;
            for (int s = 0; s < mod8; s++)
            {
                bool occupied = false;
                for (int i = 0; i < uniqueCount; i++)
                {
                    if (sorted[i] == s)
                    {
                        occupied = true;
                        break;
                    }
                }
                if (!occupied)
                    emptyOrdinal++;
            }
            return sorted[emptyOrdinal % uniqueCount];
        }

        private static string FormatWireFramesDiag(IReadOnlyList<byte[]> frames)
        {
            if (frames.Count == 0)
                return "none";
            var parts = new string[frames.Count];
            for (int i = 0; i < frames.Count; i++)
            {
                try
                {
                    var pkt = PacketCodec.Decode(frames[i], TransportKind.Game, PacketDirection.ServerToClient);
                    parts[i] = $"{(pkt.Class == 1 ? "ACK" : "N")}{pkt.Opcode}(len={pkt.Body.Length},hex={Convert.ToHexString(pkt.Body)})";
                }
                catch
                {
                    parts[i] = $"RAW(len={frames[i].Length},hex={Convert.ToHexString(frames[i])})";
                }
            }
            return string.Join("|", parts);
        }

        private static string FormatRunActorDiag(
            LocalDungeonState? run,
            int partySize,
            byte? n29Tail = null,
            IReadOnlyList<byte>? activePartySlots = null)
        {
            if (run?.Definition is not { } def || run.Room is not { } room)
                return string.Empty;
            int effectiveParty = Math.Max(1, partySize);
            ushort actorBase = LocalDungeonNavigation.SceneActorBase(run);
            int bossIdx = -1;
            for (int i = 0; i < room.Monsters.Length; i++)
            {
                var m = room.Monsters[i];
                if (m.Type == 3 && m.BlocksRoom && !m.Dummy)
                {
                    bossIdx = i;
                    break;
                }
            }
            string slotsPart = activePartySlots is { Count: > 0 }
                ? $"; slots=[{string.Join(',', activePartySlots.OrderBy(s => s))}]"
                : string.Empty;
            string bossPart = string.Empty;
            if (bossIdx >= 0)
            {
                ushort bossActor = checked((ushort)(actorBase + bossIdx));
                int hostSlot = ResolveClientControlHostSlot(bossActor, activePartySlots);
                bossPart = $"; bossActor={bossActor}; mod8={bossActor % ClientActorControlHostModulus}; hostSlot={hostSlot}";
            }
            string tailPart = n29Tail is { } tail ? $"; n29Tail={tail}" : string.Empty;
            return $"; map={room.MapId}; actorFirst={run.ActorFirst}; partySize={effectiveParty}{slotsPart}{bossPart}{tailPart}";
        }

        /// <summary>
        /// 独立切房副本（如巴卡尔正殿转二阶段 C2069）两阶段时序第二阶段：
        /// 本机完成 FadeOut + CreateRoom(isSelf=1) + ChangeMap 并上报 C37/C2072 后，
        /// 再补发同批队友 N29(peerSlot, CreateRoom=0, ext=18B) + N30，避免异人 N29 抢先建房或覆写 RoomInfo+0x48=0 导致黑屏死锁。
        /// </summary>
        private async ValueTask FlushPendingIndividualPeerMovesAsync(RouteContext context, CancellationToken token)
        {
            var cur = context.Session.Snapshot.Get<LocalDungeonState>();
            if (cur is not { Phase: LocalDungeonPhase.Ready, Room: { } room })
                return;

            byte[][]? pendingFrames = null;
            byte? selfSlotDiag = null;
            lock (_gate)
            {
                if (TryFindSessionRaidLocked(context.Session.Id, out var raid)
                    && raid.FindMember(context.Session.Id) is { } member
                    && TryGetMemberParty(raid, member, out var party)
                    && party.PendingPeerMovesBySession.TryGetValue(context.Session.Id, out var pending))
                {
                    selfSlotDiag = member.PartySlot;
                    if (pending.RunId == cur.RunId && pending.TargetX == room.X && pending.TargetY == room.Y)
                    {
                        party.PendingPeerMovesBySession.Remove(context.Session.Id);
                        pendingFrames = pending.Frames;
                    }
                    else if (pending.RunId != cur.RunId)
                    {
                        party.PendingPeerMovesBySession.Remove(context.Session.Id);
                    }
                }
            }

            if (pendingFrames is { Length: > 0 })
            {
                for (int i = 0; i < pendingFrames.Length; i++)
                    await context.SendAsync(pendingFrames[i], token);
                if (cur.Definition?.Id == BakalPalaceDungeonId)
                {
                    await context.RecordResultAsync("Client110BakalPalaceDiag",
                        $"stage=FlushDeferredPeerMoves; run={cur.RunId:N}; room=({room.X},{room.Y}); slot={selfSlotDiag}; frames={FormatWireFramesDiag(pendingFrames)}");
                }
            }
        }

        public async ValueTask<RouteResult> HandleFinishLoadingAsync(WirePacket packet, RouteContext context, CancellationToken token)
        {
            Client110BakalRaidPackets.ReadBakalFinishLoading(packet.Body);

            // 若客户端在某分支仅发 C2072 而未发 C37（Phase 仍处于 Loading），幂等推进副本至 Ready 并补发就绪通知
            var currentRun = context.Session.Snapshot.Get<LocalDungeonState>();
            if (currentRun is { Phase: LocalDungeonPhase.Loading })
            {
                try
                {
                    var loadedEffect = await context.Session.SubmitAsync(new LocalDungeonLoadedCommand(), token);
                    if (loadedEffect.Outcome is LocalDungeonOutcome
                        {
                            Result: LocalDungeonStatus.Loaded,
                            Account.Selected: { } selected
                        })
                    {
                        var actor = LocalEntryModule.View(selected);
                        await SendNoticeAsync(context, 37, packet.Sequence, LocalEntryModule.CharacterState(selected), token);
                        await SendNoticeAsync(context, 30, packet.Sequence, new byte[5], token);
                        await SendNoticeAsync(context, 120, packet.Sequence, LocalEntryPackets.TownScene(), token);
                        await SendNoticeAsync(context, 36, packet.Sequence, Client110EntryPackets.Fatigue(actor), token);
                        await SendNoticeAsync(context, 3, packet.Sequence, LocalDungeonPackets.State(actor.Id), token);
                    }
                }
                catch (NotSupportedException)
                {
                    // 协议单测桩安全跳过
                }
            }

            // 无论通过 C2072 还是此前 C37 进入 Ready，均向双方互发全队 N3 State，防止多人加载屏障互等卡死过门
            if (context.Session.Snapshot.Get<LocalDungeonState>() is { Phase: LocalDungeonPhase.Loading or LocalDungeonPhase.Ready })
                await SyncPartyMemberLoadedN3Async(context, packet.Sequence, token);

            await SendAckAsync(context, packet, Client110BakalRaidPackets.Ack2072FinishLoadingAccepted(), token);
            ObserveLastStrikeLoaded(context);

            byte[]? n2293 = null;
            byte[]? n2294 = null;
            lock (_gate)
            {
                if (TryFindSessionRaidLocked(context.Session.Id, out var raid)
                    && raid.StateRaw is RaidStateRunning or RaidStateStandbyVote)
                {
                    n2293 = BuildPartyInfoN2293(raid);
                    if (TryGetMemberParty(raid, raid.FindMember(context.Session.Id), out var party))
                    {
                        uint loc = party.CurrentLocation;
                        if (raid.MonstersByLocation.TryGetValue(loc, out var mon))
                            n2294 = Client110BakalRaidPackets.BakalMonsterInfoN2294([mon.ToView()]);
                    }
                }
            }

            if (n2293 is not null)
                await SendNoticeAsync(context, Client110BakalRaidPackets.PartyInfoNoticeOpcode, packet.Sequence, n2293, token);
            if (n2294 is not null)
                await SendNoticeAsync(context, Client110BakalRaidPackets.MonsterInfoNoticeOpcode, packet.Sequence, n2294, token);

            // 非 Host 队友在 DNF.exe 0x1458e9770 分支不发送 C2072，队长加载完成时同步将 N2293/N2294 广播给同队在图队友
            if (n2293 is not null || n2294 is not null)
            {
                var samePartyPeers = GetActivePartyPeerSessionIds(context.Session.Id);
                for (int i = 0; i < samePartyPeers.Count; i++)
                {
                    var peer = context.OnlinePeer(samePartyPeers[i]);
                    if (peer is null || !peer.Session.Snapshot.Active || peer.TrySendBatch is null)
                        continue;
                    var peerRun = peer.Session.Snapshot.Get<LocalDungeonState>();
                    if (peerRun is not { Phase: LocalDungeonPhase.Loading or LocalDungeonPhase.Ready })
                        continue;
                    var peerFrames = new List<byte[]>(2);
                    if (n2293 is not null)
                        peerFrames.Add(EncodeNotice(Client110BakalRaidPackets.PartyInfoNoticeOpcode, 0, n2293));
                    if (n2294 is not null)
                        peerFrames.Add(EncodeNotice(Client110BakalRaidPackets.MonsterInfoNoticeOpcode, 0, n2294));
                    if (peerFrames.Count > 0)
                        peer.TrySendBatchChunked(peerFrames, () => peer.Session.Snapshot.Active);
                }
            }

            return new("Client110BakalFinishLoadingAccepted");
        }

        private static bool IsSameRoomNonLayerMoveReplay(WirePacket packet, LocalDungeonState run)
        {
            if (packet.Opcode != 45 || run.Room is not { } room)
                return false;
            try
            {
                var move = Client110DungeonPackets.ReadMoveRoom(packet.Body);
                return !move.Layer && move.X == room.X && move.Y == room.Y;
            }
            catch (ProtocolException)
            {
                return false;
            }
        }

        /// <summary>
        /// 巴卡尔多人副本前置护航（对齐军团/开战已验证机制）：
        /// 1) Loading 态收到 C39/C117 或跨坐标/切层 C45 自动推进 LocalDungeonLoadedCommand（同坐标非切层 C45 重放保持 Loading 走 RoomReplay）；
        /// 2) 双端重复上报 C39（或已镜像进 DeadActors）直接幂等回空 N38，防止 ACK39 拒绝导致锁门或复活怪；
        /// 3) 同巴卡尔小队队友合击/击杀的 C39/C117 将 ReportedOwnerKey 归一化为当前提交者 ID，通过单人归属校验；
        /// 4) 多人同副本尚有存活或未超时队友时，超时 C41 拒绝并不触发单人踢出副本。
        /// </summary>
        public async ValueTask<(WirePacket Packet, RouteResult? ShortCircuit)> PrepareBakalCombatPacketAsync(
            WirePacket packet,
            RouteContext context,
            CancellationToken token)
        {
            var currentRun = context.Session.Snapshot.Get<LocalDungeonState>();
            if (currentRun is not { Phase: LocalDungeonPhase.Loading or LocalDungeonPhase.Ready, Definition.Id: var dungeonId }
                || !_dungeonsById.ContainsKey(dungeonId))
            {
                return (packet, null);
            }

            if (packet.Opcode == 46 && dungeonId == BakalPalaceDungeonId && !HasDefeatedBakalPhaseTwo(currentRun))
                return (packet, new RouteResult("Client110BakalPalaceResultIgnored", "Phase-two boss death has not been committed"));

            // 必须在 Loading 自动完成和队伍 owner 归一化之前识别转场销毁。
            // 不发 N38：相同 actor 已被新阶段复用，移除通知会误删真正的二阶段 Boss。
            if (packet.Opcode == 39 && dungeonId == BakalPalaceDungeonId && currentRun.Room is { } palaceRoom)
            {
                LocalDungeonDeathReport? removal = null;
                try { removal = Client110DungeonPackets.ReadMonsterDeath(packet.Body); }
                catch (ProtocolException) { }
                if (removal is { ActorKey: > 0 and <= ushort.MaxValue } parsedRemoval)
                {
                    long index = (long)parsedRemoval.ActorKey - LocalDungeonNavigation.SceneActorBase(currentRun);
                    if (index >= 0 && index < palaceRoom.Monsters.Length
                        && LocalDungeonCombatRules.IsBakalPalaceTransitionRemoval(
                            new LocalDungeonDeathCommand(parsedRemoval.ActorKey, parsedRemoval.ReportedOwnerKey, packet.Body.ToImmutableArray()),
                            palaceRoom.Monsters[(int)index], currentRun.Definition!))
                    {
                        const string outcome = "Client110BakalPhaseTransitionRemovalIgnored";
                        await context.RecordResultAsync(outcome, $"actor={parsedRemoval.ActorKey}; room=({palaceRoom.X},{palaceRoom.Y}); phase={currentRun.Phase}; run={currentRun.RunId}");
                        return (packet, new RouteResult(outcome, "Bakal transition removal is not a combat kill"));
                    }
                }
            }

            var selfChar = TryGetSelectedCharacter(context);
            if (selfChar is null)
                return (packet, null);

            if (packet.Opcode is 39 or 45 or 117
                && currentRun.Phase == LocalDungeonPhase.Loading
                && !IsSameRoomNonLayerMoveReplay(packet, currentRun))
            {
                bool staleOldRoomDeathReport = false;
                if (packet.Opcode == 39 && currentRun.Room is { } loadingRoom)
                {
                    LocalDungeonDeathReport? loadingReport = null;
                    try { loadingReport = Client110DungeonPackets.ReadMonsterDeath(packet.Body); }
                    catch (ProtocolException) { }
                    if (loadingReport is { ActorKey: > 0 and <= ushort.MaxValue } parsedLoading)
                    {
                        ushort loadingFirst = LocalDungeonNavigation.ActorBase(currentRun);
                        int loadingIndex = (int)parsedLoading.ActorKey - loadingFirst;
                        if (loadingIndex < 0 || loadingIndex >= loadingRoom.Monsters.Length)
                        {
                            // 典型场景：正殿 1->2 阶段 C2069(1,5) 刚把队员切入 (1,5) Loading，
                            // 队员客户端在发 (1,5) C37 前 6ms 先送达旧房 (1,1) 的迟到 C39 Actor=511。
                            // 绝不可替旧房 C39 静默提交 LocalDungeonLoadedCommand()（否则 6ms 后真正的 C37
                            // 会落入 LoadReplay 漏发 N30，导致客户端黑屏锁 0x14b4d0ec1 永不解除、Boss 永久无敌）。
                            staleOldRoomDeathReport = true;
                            if (dungeonId == BakalPalaceDungeonId && loadingRoom is { X: 1, Y: 5 })
                            {
                                await SendNoticeAsync(
                                    Client110DungeonModule.WithBridgeFlag(context),
                                    38,
                                    packet.Sequence,
                                    Client110DungeonPackets.DropsN38((ushort)parsedLoading.ActorKey, [], selfChar.Id),
                                    token);
                                await context.RecordResultAsync(
                                    "Client110BakalStalePhase1DeathIgnoredDuringPhase2Load",
                                    $"actor={parsedLoading.ActorKey}; room=(1,5); run={currentRun.RunId}");
                                return (packet, new RouteResult("LocalDungeonCombatReplay", "BakalStalePhase1DeathIgnoredDuringPhase2Load"));
                            }
                        }
                    }
                }

                if (!staleOldRoomDeathReport)
                {
                    try
                    {
                        await context.Session.SubmitAsync(new LocalDungeonLoadedCommand(), token);
                        currentRun = context.Session.Snapshot.Get<LocalDungeonState>() ?? currentRun;
                    }
                    catch (NotSupportedException) { }
                }
            }

            HashSet<ushort>? partyMemberUids = null;
            List<Guid>? partyPeerSessions = null;
            lock (_gate)
            {
                if (TryFindSessionRaidLocked(context.Session.Id, out var raid)
                    && raid.StateRaw is RaidStateRunning or RaidStateStandbyVote
                    && raid.FindMember(context.Session.Id) is { PartyIndex: >= 1 and <= 3 } selfMember)
                {
                    var members = raid.GetPartyMembers(selfMember.PartyIndex);
                    if (members.Count >= 2)
                    {
                        partyMemberUids = new HashSet<ushort>(members.Count);
                        partyPeerSessions = new List<Guid>(members.Count - 1);
                        for (int i = 0; i < members.Count; i++)
                        {
                            partyMemberUids.Add(members[i].CharacterId);
                            if (members[i].SessionId != context.Session.Id)
                                partyPeerSessions.Add(members[i].SessionId);
                        }
                    }
                }
            }

            if (packet.Opcode == 39)
            {
                LocalDungeonDeathReport? parsed = null;
                try
                {
                    parsed = Client110DungeonPackets.ReadMonsterDeath(packet.Body);
                }
                catch (ProtocolException) { }

                if (parsed is { ActorKey: > 0 and <= ushort.MaxValue } report)
                {
                    if (currentRun.DeadActors.Contains((ushort)report.ActorKey))
                    {
                        await SendNoticeAsync(
                            Client110DungeonModule.WithBridgeFlag(context),
                            38,
                            packet.Sequence,
                            Client110DungeonPackets.DropsN38((ushort)report.ActorKey, [], selfChar.Id),
                            token);
                        await context.RecordResultAsync(
                            "Client110BakalCombatPartyMirroredReplay",
                            $"actor={report.ActorKey}; run={currentRun.RunId}");
                        return (packet, new RouteResult("LocalDungeonCombatReplay", "BakalPartyMirroredMonsterAlreadyDead"));
                    }

                    if (partyMemberUids is not null
                        && report.ReportedOwnerKey != selfChar.Id
                        && (report.ReportedOwnerKey is 0 or ushort.MaxValue || partyMemberUids.Contains(report.ReportedOwnerKey))
                        && packet.Body.Length >= 6)
                    {
                        byte[] patched = packet.Body.ToArray();
                        BinaryPrimitives.WriteUInt16LittleEndian(patched.AsSpan(4, 2), selfChar.Id);
                        return (packet with { Body = patched, Raw = patched }, null);
                    }
                }
            }
            else if (packet.Opcode == 117 && partyMemberUids is not null && packet.Body.Length == 39)
            {
                ushort ownerKey = BinaryPrimitives.ReadUInt16LittleEndian(packet.Body.AsSpan(0, 2));
                if (ownerKey != selfChar.Id
                    && (ownerKey is 0 or ushort.MaxValue || partyMemberUids.Contains(ownerKey)))
                {
                    byte[] patched = packet.Body.ToArray();
                    BinaryPrimitives.WriteUInt16LittleEndian(patched.AsSpan(0, 2), selfChar.Id);
                    return (packet with { Body = patched, Raw = patched }, null);
                }
            }

            return (packet, null);
        }

        // ---------------------------------------------------------------------
        // 4. 副本战斗联动 -> 通关 -> N588(10B) + N587(37B) + C652 选牌 + 110CN 竞拍闭环
        // ---------------------------------------------------------------------

        /// <summary>
        /// 巴卡尔活跃副本 C45 专用处理：
        /// 1) 多人小队切房时向自身 N29 传入实际物理槽位 recipientSlot (0..3)，对齐 LocalPartyDungeonHost；
        /// 2) 切入走廊目标格存在活跃攻城怪（109014471/109014479）时动态注入房间怪物列表，保证大地图红叉交战与图内实体一致。
        /// </summary>
        public async ValueTask<(RouteResult? Result, bool? PartyLocationChanged)> TryHandleBakalMoveRoomAsync(
            WirePacket packet,
            RouteContext context,
            CancellationToken token)
        {
            long moveStarted = Environment.TickCount64;
            var run = context.Session.Snapshot.Get<LocalDungeonState>();
            if (run is not { Phase: LocalDungeonPhase.Loading or LocalDungeonPhase.Ready, Definition: { Id: var dungeonId } definition }
                || !_dungeonsById.ContainsKey(dungeonId))
            {
                return default;
            }

            Client110MoveRoomRequest move;
            try
            {
                move = Client110DungeonPackets.ReadMoveRoom(packet.Body);
            }
            catch (ProtocolException)
            {
                return default;
            }

            byte? selfRecipientSlot = null;
            (BakalRaidInstance Raid, uint RunEpoch, uint Slot)? roomReservation = null;
            ImmutableArray<LocalDungeonMonster> extraMonsters = [];
            var targetRoom = !move.Layer
                ? definition.Rooms.FirstOrDefault(r => r.X == move.X && r.Y == move.Y)
                : null;

            lock (_gate)
            {
                if (TryFindSessionRaidLocked(context.Session.Id, out var raid)
                    && raid.StateRaw is RaidStateRunning or RaidStateStandbyVote
                    && raid.FindMember(context.Session.Id) is { } selfMember)
                {
                    selfRecipientSlot = ResolvePartyRecipientSlotLocked(raid, selfMember);
                    if (targetRoom is not null)
                    {
                        extraMonsters = GetActiveInvaderMonstersForMapIdLocked(raid, targetRoom.MapId);
                        if ((selfRecipientSlot is not null || !extraMonsters.IsEmpty)
                            && MapIdToLocationSlot.TryGetValue(targetRoom.MapId, out uint slot)
                            && InvaderSlotToMapId.ContainsKey(slot))
                        {
                            var key = (raid, raid.RunEpoch, slot);
                            _pendingRoomMoves[key] = _pendingRoomMoves.GetValueOrDefault(key) + 1;
                            roomReservation = key;
                        }
                    }
                }
            }

            if (selfRecipientSlot is null && extraMonsters.IsEmpty)
                return default;

            var ctx110 = Client110DungeonModule.WithBridgeFlag(context);
            try
            {
                token.ThrowIfCancellationRequested();
                await Client110AvatarAutoPickup.SweepBeforeRoomMoveLockedAsync(ctx110, token);
                var effect = await context.Session.SubmitAsync(
                    new LocalDungeonMoveCommand(move.X, move.Y)
                    {
                        Layer = move.Layer,
                        Sequence = packet.Sequence,
                        ExtraRoomMonsters = extraMonsters
                    },
                    roomReservation is null ? token : CancellationToken.None);
                if (effect.Outcome is not LocalDungeonOutcome outcome)
                    return default;

                switch (outcome.Result)
                {
                    case LocalDungeonStatus.RoomStarted:
                        BakalPartyState? individualRoomParty = null;
                        bool? partyLocationChanged = null;
                        List<Guid> individualSyncPeers = [];
                        lock (_gate)
                        {
                            if (TryFindSessionRaidLocked(context.Session.Id, out var movedRaid)
                                && movedRaid.FindMember(context.Session.Id) is { } movedMember
                                && TryGetMemberParty(movedRaid, movedMember, out var movedParty)
                                && !movedParty.CampRetreatInProgress
                                && context.Session.Snapshot.Get<LocalDungeonState>()?.RunId == outcome.Run.RunId)
                            {
                                if (movedParty.ActiveRunId == Guid.Empty || movedParty.ActiveRunId == outcome.Run.RunId)
                                {
                                    movedParty.ActiveDungeonId = definition.Id;
                                    if (movedParty.ActiveRunId != outcome.Run.RunId)
                                    {
                                        var initRoom = run.Room is { } prevRoom ? ((byte X, byte Y)?)(prevRoom.X, prevRoom.Y) : null;
                                        movedParty.ResetCreatedRoomsForRun(
                                            outcome.Run.RunId,
                                            initRoom,
                                            movedRaid.GetPartyMembers(movedMember.PartyIndex).Select(m => m.SessionId));
                                    }
                                    movedParty.RoomGeneration++;
                                    movedParty.RoomIssuedAt.Clear();
                                    movedParty.SharedMove = null;
                                    // 独立切房的接收端建房事实随完整 N29 批次入队提交。
                                    if (definition.IndividualMapMovement)
                                        individualRoomParty = movedParty;
                                    else
                                    {
                                        movedParty.SharedMove = (move.X, move.Y, moveStarted);
                                        movedParty.RoomIssuedAt[context.Session.Id] = Environment.TickCount64;
                                        movedParty.MarkRoomCreatedForSession(context.Session.Id, move.X, move.Y);
                                    }
                                    if (outcome.Run.Room is { MapId: var movedMapId }
                                        && MapIdToLocationSlot.TryGetValue(movedMapId, out uint movedSlot))
                                    {
                                        // Update occupancy now and carry the change through room packet delivery.
                                        partyLocationChanged = movedParty.CurrentLocation != movedSlot;
                                        movedParty.CurrentLocation = movedSlot;
                                    }
                                    if (definition.IndividualMapMovement && selfRecipientSlot is <= 3)
                                    {
                                        foreach (var pm in movedRaid.Members)
                                        {
                                            if (pm.PartyIndex == movedMember.PartyIndex && pm.SessionId != context.Session.Id)
                                                individualSyncPeers.Add(pm.SessionId);
                                        }
                                    }
                                }
                            }
                        }
                        ReadOnlyMemory<byte> moveRoomExtension = move.RoomExtension.Length == Client110DungeonPackets.RoomExtensionBytes
                            ? move.RoomExtension.AsMemory()
                            : default;
                        if (individualRoomParty is null || selfRecipientSlot is not ({ } ownSlot and <= 3))
                        {
                            await Client110DungeonModule.SendRoomAsync(outcome, ctx110, packet.Sequence, token,
                                recipientSlot: selfRecipientSlot, roomExtension: moveRoomExtension);
                        }
                        else
                        {
                            bool published = await PublishBakalIndividualSelfRoomAsync(
                                ctx110, individualRoomParty, outcome, ownSlot, packet.Sequence, token, moveRoomExtension);
                            if (!published)
                                return (new RouteResult("Client110BakalMoveRoomSuperseded"), partyLocationChanged);
                        }

                        // DNF.exe 0x143fbf77f / 0x143fc071e..0x143fc0917 / 0x144a01740 / 0x143fb84d0 及 PVF SummonMeteoTarget 实证：
                        // 1) 在 [individual map movement] 副本（正殿 100003149 / 三龙 / 布洛娜）中，Host 必须收到队友切房 N29(recipientSlot=moverSlot)
                        //    才会调用 0x144a01740 将切房者与其跟随对象（放火陨石 109105641、打图标角色位置）迁出 Boss 房；
                        // 2) 严禁对接收者已建过或正站着的房间发 CreateRoom=1（会触发 0x1446be050 覆盖崩溃）：必须按接收者自己的已建房集合决定 CreateRoom=1/0；
                        // 3) N29 入口 0x143fbf77f 无条件置位全局切房锁 byte[0x14b4d0ec1]=1，必须紧跟 1 帧 5B N30（0x143fb8502）立即清零解锁，
                        //    副本态 (Stage==2) 下 N30 跳过物体遍历、零副作用彻底杜绝黑屏/卡死。
                        int syncedIndividualPeers = 0;
                        if (definition.IndividualMapMovement && selfRecipientSlot is { } moverSlot and <= 3 && individualSyncPeers.Count > 0)
                        {
                            byte[] createN29 = EncodeNotice(29, 0,
                                Client110DungeonPackets.RoomStateSharedN29(
                                    Client110DungeonModule.BuildRoomWireRun(outcome.Run, createRoomOverride: true), moverSlot, moveRoomExtension.Span));
                            byte[] cachedN29 = EncodeNotice(29, 0,
                                Client110DungeonPackets.RoomStateSharedN29(
                                    Client110DungeonModule.BuildRoomWireRun(outcome.Run, createRoomOverride: false), moverSlot, moveRoomExtension.Span));
                            byte[] unlockN30 = EncodeNotice(30, 0, new byte[5]);
                            byte[][] createBatch = [createN29, unlockN30];
                            byte[][] cachedBatch = [cachedN29, unlockN30];

                            foreach (Guid peerSid in individualSyncPeers)
                            {
                                var peer = context.OnlinePeer(peerSid);
                                if (peer is null || !peer.Session.Snapshot.Active || peer.TrySendBatch is null)
                                    continue;

                                lock (_gate)
                                {
                                    if (individualRoomParty is null
                                        || !OwnsBakalIndividualRoomMoveLocked(context, individualRoomParty, outcome.Run)
                                        || !TryFindSessionRaidLocked(peerSid, out var peerRaid)
                                        || peerRaid.FindMember(peerSid) is not { } peerMember
                                        || !TryGetMemberParty(peerRaid, peerMember, out var peerParty)
                                        || !ReferenceEquals(peerParty, individualRoomParty)
                                        || peer.Session.Snapshot.Get<LocalDungeonState>() is not
                                            { Phase: LocalDungeonPhase.Loading or LocalDungeonPhase.Ready, RunId: var peerRunId }
                                        || peerRunId != outcome.Run.RunId)
                                        continue;

                                    if (TryQueueBakalIndividualRoomLocked(peer, individualRoomParty, outcome.Run.RunId,
                                        move.X, move.Y, createBatch, cachedBatch))
                                        syncedIndividualPeers++;
                                }
                            }
                        }

                        await context.RecordResultAsync("Client110BakalMoveRoomSync",
                            $"dgn={dungeonId}; room=({move.X},{move.Y}); slot={selfRecipientSlot}; indiv={definition.IndividualMapMovement}; syncedPeers={syncedIndividualPeers}; invaders={extraMonsters.Length}");
                        if (dungeonId == BakalPalaceDungeonId)
                        {
                            await context.RecordResultAsync("Client110BakalPalaceDiag",
                                $"stage=C45Accepted; run={outcome.Run.RunId:N}; from=({run.Room?.X ?? 255},{run.Room?.Y ?? 255}); to=({move.X},{move.Y}); slot={selfRecipientSlot}; ack45Hex=01; ext18={Convert.ToHexString(moveRoomExtension.Span)}");
                        }
                        return (new RouteResult("LocalDungeonRoomStarted", $"dungeon={dungeonId}; room=({move.X},{move.Y}); slot={selfRecipientSlot}"),
                            partyLocationChanged);
                    case LocalDungeonStatus.RoomReplay:
                        await SendAckAsync(ctx110, packet, [1], token);
                        if (dungeonId == BakalPalaceDungeonId)
                        {
                            await context.RecordResultAsync("Client110BakalPalaceDiag",
                                $"stage=C45Replay; run={run.RunId:N}; from=({run.Room?.X ?? 255},{run.Room?.Y ?? 255}); to=({move.X},{move.Y}); slot={selfRecipientSlot}; ack45Hex=01");
                        }
                        return (new RouteResult("LocalDungeonRoomReplay", $"dungeon={dungeonId}; room=({move.X},{move.Y})"), null);
                    case LocalDungeonStatus.Rejected:
                        await SendAckAsync(ctx110, packet, [0, 4, 0], token);
                        if (dungeonId == BakalPalaceDungeonId)
                        {
                            await context.RecordResultAsync("Client110BakalPalaceDiag",
                                $"stage=C45Rejected; run={run.RunId:N}; from=({run.Room?.X ?? 255},{run.Room?.Y ?? 255}); to=({move.X},{move.Y}); slot={selfRecipientSlot}; ack45Hex=000400; reason={outcome.Reason}");
                        }
                        return (new RouteResult("LocalDungeonRejected", outcome.Reason ?? "Bakal room move rejected"), null);
                    default:
                        return default;
                }
            }
            catch (NotSupportedException)
            {
                return default;
            }
            finally
            {
                if (roomReservation is { } key)
                {
                    lock (_gate)
                    {
                        int remaining = _pendingRoomMoves[key] - 1;
                        if (remaining == 0)
                            _pendingRoomMoves.Remove(key);
                        else
                            _pendingRoomMoves[key] = remaining;
                    }
                }
            }
        }

        private ValueTask HandleDungeonEnterObservedAsync(ushort sequence, RouteContext context, CancellationToken token)
        {
            var run = context.Session.Snapshot.Get<LocalDungeonState>();
            uint dungeonId = run?.Definition?.Id ?? run?.RequestedDungeon ?? 0;
            return PublishBakalDungeonEnteredAsync(dungeonId, sequence, context, token);
        }

        private async ValueTask PublishBakalDungeonEnteredAsync(
            uint dungeonId,
            ushort sequence,
            RouteContext context,
            CancellationToken token,
            BakalDirectMoveReservation? reservation = null)
        {
            if (!_dungeonsById.TryGetValue(dungeonId, out var spec))
                return;

            var currentRun = context.Session.Snapshot.Get<LocalDungeonState>();
            uint resolvedLocation = ResolveBakalDungeonLocation(currentRun, spec.MapLocationId);
            var outbound = new List<(ushort Opcode, byte[] Body)>();
            List<Guid> memberSessions = [];
            List<(Guid SessionId, uint RemainingPotionCount)> partyPotionSync = [];
            bool enteredSafeSupplyRoom = HasSafeHubRoomAtOrigin(dungeonId)
                && currentRun?.Room is { X: 0, Y: 0 };

            lock (_gate)
            {
                if (!TryFindSessionRaidLocked(context.Session.Id, out var raid) || raid.StateRaw != RaidStateRunning)
                    return;
                if (reservation is not null && !reservation.IsCommittedPartyCurrentLocked())
                    return;
                var member = raid.FindMember(context.Session.Id);
                if (!TryGetMemberParty(raid, member, out var party))
                    return;

                if (enteredSafeSupplyRoom)
                    party.TryEnsureGuaranteeReviveCoins(raid.IsHard, _options.GuaranteePartyCoinCount);
                foreach (var pm in raid.Members)
                {
                    if (pm.PartyIndex == member!.PartyIndex)
                    {
                        if (enteredSafeSupplyRoom && pm.RemainingPotionCount < _options.GuaranteePartyPotionCount)
                            pm.RemainingPotionCount = _options.GuaranteePartyPotionCount;
                        partyPotionSync.Add((pm.SessionId, pm.RemainingPotionCount));
                    }
                }

                long nowSec = _clock.GetUtcNow().ToUnixTimeSeconds();
                bool wasInPalace = reservation is not null
                    ? reservation.LeftPalace
                    : party.ActiveDungeonId == BakalPalaceDungeonId;
                bool palaceRetryRecorded = reservation is not null
                    ? reservation.PalaceRetryRecorded
                    : SetBakalPartyDungeonLocked(raid, party, dungeonId, resolvedLocation, nowSec);

                outbound.Add((Client110BakalRaidPackets.PartyInfoNoticeOpcode, BuildPartyInfoN2293(raid)));
                outbound.Add((Client110BakalRaidPackets.ParticipationNoticeOpcode, BuildParticipationN571(raid)));
                outbound.Add((Client110BakalRaidPackets.DungeonStateNoticeOpcode,
                    Client110BakalRaidPackets.DungeonState(dungeonId, DungeonStateOpen)));
                if (dungeonId == BakalPalaceDungeonId
                    && BuildPalaceCombatTimerN583Locked(raid, nowSec) is { } palaceTimerN583)
                {
                    outbound.Add((Client110BakalRaidPackets.TimerNoticeOpcode, palaceTimerN583));
                }
                else if (wasInPalace && dungeonId != BakalPalaceDungeonId)
                {
                    outbound.Add((Client110BakalRaidPackets.TimerNoticeOpcode, BuildClearPalaceCombatTimerN583()));
                }
                if (palaceRetryRecorded)
                {
                    outbound.Add((Client110BakalRaidPackets.RaidChangedNoticeOpcode,
                        Client110BakalRaidPackets.RaidChanged110Members(raid.WireRaidId, BuildMembers110(raid))));
                }

                bool symbolsChanged = false;
                var extraMonsterUpdates = new List<Client110BakalMonsterInfoView>();

                // 对齐 bakal.etc：首次进入 4 门将图之一触发三龙苏醒机制（困难全唤醒；普通 0s / +900s / +1800s 依次唤醒）
                if (IsGatekeeperDungeon(dungeonId) && !raid.HatcheryFirstEntered)
                {
                    raid.HatcheryFirstEntered = true;
                    var order = ResolveDragonAwakeOrder(raid);
                    int delayStep = 0;
                    for (int i = 0; i < order.Length; i++)
                    {
                        var (dId, dLoc, dSym) = order[i];
                        if (raid.ClearedDungeons.Contains(dId))
                            continue;
                        if (raid.Symbols.TryGetValue(dSym, out uint already) && already != 0u)
                            continue;

                        if (raid.IsHard || delayStep == 0)
                        {
                            raid.Symbols[dSym] = 1u;
                            raid.DragonAwakeScheduledUnixSec.Remove(dId);
                            raid.DragonLastAngerTickUnixSec[dId] = nowSec;
                            symbolsChanged = true;
                            if (raid.MonstersByLocation.TryGetValue(dLoc, out var dMon))
                            {
                                dMon.ObjectState = MonsterStateActive;
                                extraMonsterUpdates.Add(dMon.ToView());
                            }
                            outbound.Add((Client110BakalRaidPackets.BattleLogNoticeOpcode,
                                Client110BakalRaidPackets.BakalBattleLogN2297(
                                    new Client110BakalBattleLogView(MsgType: 3, PartyIconIndex: 4, Param0: dLoc))));
                        }
                        else
                        {
                            raid.DragonAwakeScheduledUnixSec[dId] = nowSec + delayStep * 900L;
                        }
                        delayStep++;
                    }
                }

                // 提前进入未苏醒的龙房（100003150/3151/3152）立即唤醒该龙；已击杀空房禁止再次置位污染符号
                if (!raid.ClearedDungeons.Contains(dungeonId)
                    && TryGetDragonAwakenSymbolByDungeon(dungeonId, out uint awakenSym)
                    && (!raid.Symbols.TryGetValue(awakenSym, out uint prevAwaken) || prevAwaken == 0u))
                {
                    raid.Symbols[awakenSym] = 1u;
                    raid.DragonAwakeScheduledUnixSec.Remove(dungeonId);
                    raid.DragonLastAngerTickUnixSec[dungeonId] = nowSec;
                    symbolsChanged = true;
                }

                if (symbolsChanged && BuildChangedSymbolsN570Locked(raid) is { } enterChangedSymbolsN570)
                    outbound.Add((Client110BakalRaidPackets.SymbolsNoticeOpcode, enterChangedSymbolsN570));

                // 进图只写 ObjectState=0，绝不重置已存在的残血 HpPer10000（跨队接力完整继承剩余血量）
                if (raid.MonstersByLocation.TryGetValue(resolvedLocation, out var mon))
                {
                    mon.ObjectState = MonsterStateActive;
                    if (!extraMonsterUpdates.Any(v => v.Location == resolvedLocation))
                        extraMonsterUpdates.Insert(0, mon.ToView());
                }
                if (extraMonsterUpdates.Count > 0)
                {
                    outbound.Add((Client110BakalRaidPackets.MonsterInfoNoticeOpcode,
                        Client110BakalRaidPackets.BakalMonsterInfoN2294(extraMonsterUpdates)));
                }
                memberSessions = raid.Members.Select(m => m.SessionId).ToList();
            }

            foreach (var (opcode, body) in outbound)
                await SendNoticeAsync(context, opcode, sequence, body, token);
            BroadcastBatchToMembers(context, memberSessions, outbound);
            if (partyPotionSync.Count > 0)
                await SyncPartyPotionCountsAsync(context, sequence, partyPotionSync, token);
        }

        private static bool IsBakalRoomPublishedLocked(BakalPartyState party, Guid sessionId, byte x, byte y)
            => party.CreatedRoomsBySession.TryGetValue(sessionId, out var rooms) && rooms.Contains((x, y));

        private bool TryQueueBakalIndividualRoomLocked(
            RouteContext receiver, BakalPartyState party, Guid runId, byte x, byte y,
            IReadOnlyList<byte[]> createFrames, IReadOnlyList<byte[]> cachedFrames)
        {
            Guid sessionId = receiver.Session.Id;
            bool published = IsBakalRoomPublishedLocked(party, sessionId, x, y);
            if (receiver.TrySendBatch is not { } enqueue
                || !enqueue(published ? cachedFrames : createFrames, IsCurrentRecipient))
                return false;
            // The first complete create batch and all following cached projections enter one FIFO.
            party.MarkRoomCreatedForSession(sessionId, x, y);
            return true;

            bool IsCurrentRecipient()
            {
                lock (_gate)
                {
                    return receiver.Session.Snapshot.Active
                        && receiver.Session.Snapshot.Get<LocalDungeonState>()?.RunId == runId
                        && party.ActiveRunId == runId
                        && TryFindSessionRaidLocked(sessionId, out var raid)
                        && raid.FindMember(sessionId) is { } member
                        && TryGetMemberParty(raid, member, out var currentParty)
                        && ReferenceEquals(currentParty, party);
                }
            }
        }

        private bool OwnsBakalIndividualRoomMoveLocked(
            RouteContext context, BakalPartyState expectedParty, LocalDungeonState movedRun)
        {
            Guid sessionId = context.Session.Id;
            return TryFindSessionRaidLocked(sessionId, out var raid)
                && raid.FindMember(sessionId) is { } member
                && TryGetMemberParty(raid, member, out var party)
                && ReferenceEquals(party, expectedParty) && party.ActiveRunId == movedRun.RunId
                && !party.CampRetreatInProgress
                && context.Session.Snapshot.Get<LocalDungeonState>() is { Room: { } room } current
                && current.RunId == movedRun.RunId && room.X == movedRun.Room?.X && room.Y == movedRun.Room?.Y;
        }

        private async ValueTask<bool> PublishBakalIndividualSelfRoomAsync(
            RouteContext context, BakalPartyState party, LocalDungeonOutcome outcome, byte ownSlot, ushort sequence,
            CancellationToken token, ReadOnlyMemory<byte> roomExtension = default)
        {
            LocalDungeonState run = outcome.Run;
            var room = run.Room ?? throw new InvalidOperationException("Bakal room projection has no committed target.");
            Guid sessionId = context.Session.Id;
            if (context.TrySendBatch is null)
            {
                bool published;
                lock (_gate)
                {
                    if (!OwnsBakalIndividualRoomMoveLocked(context, party, run))
                        return false;
                    published = IsBakalRoomPublishedLocked(party, sessionId, room.X, room.Y);
                }
                await Client110DungeonModule.SendRoomAsync(outcome, context, sequence, token,
                    recipientSlot: ownSlot, roomExtension: roomExtension, createRoomOverride: !published);
                lock (_gate)
                {
                    if (OwnsBakalIndividualRoomMoveLocked(context, party, run))
                        party.MarkRoomCreatedForSession(sessionId, room.X, room.Y);
                }
                return true;
            }

            var createBatch = await CaptureMoveFramesAsync(create: true);
            var cachedBatch = await CaptureMoveFramesAsync(create: false);
            lock (_gate)
            {
                if (!OwnsBakalIndividualRoomMoveLocked(context, party, run))
                    return false;
                if (!TryQueueBakalIndividualRoomLocked(context, party, run.RunId, room.X, room.Y, createBatch, cachedBatch))
                    throw new IOException("Bakal self room projection could not be queued.");
                return true;
            }

            async ValueTask<byte[][]> CaptureMoveFramesAsync(bool create)
            {
                var frames = new List<byte[]>(3);
                var capture = context with
                {
                    SendAsync = (frame, _) =>
                    {
                        frames.Add(frame);
                        return ValueTask.CompletedTask;
                    }
                };
                await Client110DungeonModule.SendRoomAsync(outcome, capture, sequence, token,
                    recipientSlot: ownSlot, roomExtension: roomExtension, createRoomOverride: create);
                return frames.ToArray();
            }
        }

        private async ValueTask HandleDungeonRoomMovedObservedAsync(
            ushort sequence,
            RouteContext context,
            CancellationToken token,
            bool? partyLocationChanged,
            ReadOnlyMemory<byte> roomExtension = default)
        {
            var run = context.Session.Snapshot.Get<LocalDungeonState>();
            if (run is not { Definition.Id: var dungeonId, Room: { MapId: var mapId, X: var roomX, Y: var roomY } }
                || !_dungeonsById.ContainsKey(dungeonId))
            {
                return;
            }
            bool hasLocationSlot = MapIdToLocationSlot.TryGetValue(mapId, out uint nextSlot);

            BakalPartyState? changedParty = null;
            BakalPartyState? sharedParty = null;
            int generation = 0;
            List<(Guid SessionId, byte? RecipientSlot)> samePartyPeers = [];
            ImmutableArray<LocalDungeonMonster> roomInvaderMonsters = [];

            lock (_gate)
            {
                if (TryFindSessionRaidLocked(context.Session.Id, out var raid)
                    && raid.StateRaw == RaidStateRunning
                    && raid.FindMember(context.Session.Id) is { } member
                    && TryGetMemberParty(raid, member, out var party)
                    && !party.CampRetreatInProgress
                    && context.Session.Snapshot.Get<LocalDungeonState>()?.RunId == run.RunId)
                {
                    if (hasLocationSlot)
                    {
                        if (partyLocationChanged is null && party.CurrentLocation != nextSlot)
                        {
                            party.CurrentLocation = nextSlot;
                            party.ActiveDungeonId = dungeonId;
                            partyLocationChanged = true;
                        }
                        if (partyLocationChanged == true && party.CurrentLocation == nextSlot)
                            changedParty = party;
                    }
                    roomInvaderMonsters = GetActiveInvaderMonstersForMapIdLocked(raid, mapId);
                    // [individual map movement] 副本（正殿/三龙/布洛娜）允许单人独立进出机制房（搬陨石/九宫格试炼等），
                    // 严禁在此把其余在线队友强拉切房（已在 TryHandleBakalMoveRoomAsync 广播 moverSlot N29 同步角色迁移）；
                    // 仅对非独立切房副本（走廊/门将等）保持全队同步推进滞后队友。
                    if (run.Definition?.IndividualMapMovement != true)
                    {
                        sharedParty = party;
                        generation = party.RoomGeneration;
                        samePartyPeers = raid.Members
                            .Where(m => m.PartyIndex == member.PartyIndex && m.SessionId != context.Session.Id)
                            .Select(m => (m.SessionId, ResolvePartyRecipientSlotLocked(raid, m)))
                            .ToList();
                    }
                }
            }

            // Each session still serializes its own commands. A slow follower must not
            // delay publication to the others. Join before publishing the location.
            if (samePartyPeers.Count == 1)
                await MovePeerAsync(samePartyPeers[0]);
            else if (samePartyPeers.Count > 1)
                await Task.WhenAll(samePartyPeers.Select(MovePeerAsync));

            async Task MovePeerAsync((Guid SessionId, byte? RecipientSlot) target)
            {
                var (peerSessionId, peerRecipientSlot) = target;
                var peer = context.OnlinePeer(peerSessionId);
                if (peer is null || !peer.Session.Snapshot.Active)
                    return;
                var peerRun = peer.Session.Snapshot.Get<LocalDungeonState>();
                if (peerRun is { Phase: LocalDungeonPhase.Loading or LocalDungeonPhase.Ready, Definition.Id: var peerDungeonId, Room: { X: var px, Y: var py } }
                    && peerDungeonId == dungeonId && peerRun.RunId == run.RunId
                    && (px != roomX || py != roomY))
                {
                    bool IsCurrentLocked() => sharedParty is not null && !sharedParty.CampRetreatInProgress
                        && sharedParty.RoomGeneration == generation && sharedParty.ActiveRunId == run.RunId
                        && TryFindSessionRaidLocked(peerSessionId, out var live) && live.StateRaw == RaidStateRunning
                        && live.FindMember(peerSessionId) is { } other && TryGetMemberParty(live, other, out var otherParty)
                        && ReferenceEquals(otherParty, sharedParty);
                    try
                    {
                        lock (_gate) if (!IsCurrentLocked()) return;
                        var sourceRoom = (run.RunId, px, py);
                        if (peerRun.Phase == LocalDungeonPhase.Loading)
                            await peer.Session.SubmitAsync(new LocalDungeonLoadedCommand { ExpectedRoom = sourceRoom }, token);
                        var moveEffect = await peer.Session.SubmitAsync(
                            new LocalDungeonMoveCommand(roomX, roomY)
                            {
                                ExpectedRoom = sourceRoom,
                                PartyFollower = peerRun.Death is not null,
                                ExtraRoomMonsters = roomInvaderMonsters
                            },
                            token);
                        if (moveEffect.Outcome is LocalDungeonOutcome { Result: LocalDungeonStatus.RoomStarted } peerMoved
                            && peer.TrySendBatch is not null)
                        {
                            var roomFrames = new List<byte[]>(2);
                            var captureCtx = Client110DungeonModule.WithBridgeFlag(peer) with
                            {
                                SendAsync = (frame, _) =>
                                {
                                    roomFrames.Add(frame);
                                    return ValueTask.CompletedTask;
                                }
                            };
                            await Client110DungeonModule.SendRoomAsync(
                                peerMoved,
                                captureCtx,
                                sequence: 0,
                                token,
                                recipientSlot: peerRecipientSlot,
                                roomExtension: roomExtension,
                                acknowledgeMove: false);
                            lock (_gate)
                            {
                                if (!IsCurrentLocked()) return;
                                sharedParty!.RoomIssuedAt[peerSessionId] = Environment.TickCount64;
                            }
                            if (roomFrames.Count > 0)
                                peer.TrySendBatchChunked(roomFrames, () =>
                                    peer.Session.Snapshot.Active && peer.Session.Snapshot.Get<LocalDungeonState>() is
                                        { RunId: var liveId, Room: { X: var x, Y: var y } }
                                        && liveId == run.RunId && x == roomX && y == roomY);
                        }
                    }
                    catch (NotSupportedException) { }
                    catch (InvalidDataException) { }
                }
            }

            if (changedParty is null)
                return;

            byte[] n2293;
            List<Guid> memberSessions;
            lock (_gate)
            {
                if (!TryFindSessionRaidLocked(context.Session.Id, out var raid)
                    || raid.StateRaw != RaidStateRunning
                    || raid.FindMember(context.Session.Id) is not { } member
                    || !TryGetMemberParty(raid, member, out var party)
                    || party != changedParty || party.CampRetreatInProgress || party.CurrentLocation != nextSlot
                    || context.Session.Snapshot.Get<LocalDungeonState>()?.RunId != run.RunId)
                    return;
                n2293 = BuildPartyInfoN2293(raid);
                memberSessions = raid.Members.Select(m => m.SessionId).ToList();
            }
            BroadcastNoticeToMembers(context, memberSessions, Client110BakalRaidPackets.PartyInfoNoticeOpcode, n2293);
            await SendNoticeAsync(context, Client110BakalRaidPackets.PartyInfoNoticeOpcode, sequence, n2293, token);
        }
    }
}
