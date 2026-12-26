using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using Serve100.Game;
using Serve100.Infrastructure.Resources;
using Serve100.Protocol;

namespace Serve100.Host;

public static partial class Client110BakalRaidModule
{
    public sealed partial class Client110BakalRaidCoordinator
    {
        private void EnsureRaidOptionsAppliedLocked(BakalRaidInstance raid)
        {
            if (raid.InitialOptionsApplied)
                return;
            raid.InitialOptionsApplied = true;

            if (_options.UseAuthenticInitialConsumables)
            {
                raid.ConsumableStocks[0] = 0;
                raid.ConsumableStocks[1] = 0;
                raid.ConsumableStocks[2] = 0;
                raid.ConsumableStocks[3] = 0;
                raid.ConsumableStocks[4] = raid.IsHard ? (byte)2 : (byte)1;
            }
            else
            {
                raid.ConsumableStocks[0] = 3;
                raid.ConsumableStocks[1] = 3;
                raid.ConsumableStocks[2] = 2;
                raid.ConsumableStocks[3] = 2;
                raid.ConsumableStocks[4] = 1;
            }

            if ((_options.EnableLastBlowTransition || _options.EndRaidOnPalaceClear)
                && !raid.LastBlowPending
                && !raid.ClearedDungeons.Contains(BakalFinalStrikeDungeonId))
            {
                raid.DungeonStates[BakalFinalStrikeDungeonId] = DungeonStateLocked;
            }
        }

        private byte[] BuildDungeonStatesN572(BakalRaidInstance raid)
        {
            EnsureRaidOptionsAppliedLocked(raid);
            var rows = _dungeons
                .Select(d => new LocalRaidDungeonStateView(
                    d.DungeonId,
                    raid.DungeonStates.TryGetValue(d.DungeonId, out byte st) ? st : DungeonStateOpen))
                .ToArray();
            return Client110BakalRaidPackets.DungeonStates(prefixRaw: 0, rows, tailRaw250: 0);
        }

        private static byte[] BuildSymbolsN570(BakalRaidInstance raid)
            => Client110BakalRaidPackets.Symbols(OrderSymbolsForFullSnapshot(raid.Symbols));

        // DNF.exe 0x1439ac7c5 -> 0x1411fb2b0 -> 0x1411f5ac0 实证：
        // N570 解包循环对包内每条 (key, val) 均无条件调用 OnSymbolChanged，且 msgType=5 NPC 对话提醒不校验 oldVal != newVal、无去重。
        // 因此：1) 全量开团快照对齐 bakal.etc 将 SymbolPhase1Init(107) 置于末尾，避免初始符号被误判触发；
        //       2) 战斗运行中的所有全团广播仅发送相对 LastPublishedSymbols 发生值变更的增量键值，杜绝每秒复读 NPC 提醒。
        private static LocalRaidPairView[] OrderSymbolsForFullSnapshot(Dictionary<uint, uint> symbols)
            => symbols
                .OrderBy(kv => kv.Key == SymbolPhase1Init ? 1 : 0)
                .ThenBy(kv => kv.Key)
                .Select(kv => new LocalRaidPairView(kv.Key, kv.Value))
                .ToArray();

        private static byte[] BuildFullSymbolsN570Locked(BakalRaidInstance raid)
        {
            raid.LastPublishedSymbols.Clear();
            foreach (var kv in raid.Symbols)
                raid.LastPublishedSymbols[kv.Key] = kv.Value;
            return Client110BakalRaidPackets.Symbols(OrderSymbolsForFullSnapshot(raid.Symbols));
        }

        private static byte[]? BuildChangedSymbolsN570Locked(BakalRaidInstance raid, ReadOnlySpan<uint> forceKeys = default)
        {
            var changes = new List<LocalRaidPairView>();
            foreach (var kv in raid.Symbols.OrderBy(kv => kv.Key == SymbolPhase1Init ? 1 : 0).ThenBy(kv => kv.Key))
            {
                bool changed = !raid.LastPublishedSymbols.TryGetValue(kv.Key, out uint prev) || prev != kv.Value;
                bool forced = !changed && forceKeys.IndexOf(kv.Key) >= 0;
                if (changed || forced)
                {
                    changes.Add(new LocalRaidPairView(kv.Key, kv.Value));
                    raid.LastPublishedSymbols[kv.Key] = kv.Value;
                }
            }
            return changes.Count > 0 ? Client110BakalRaidPackets.Symbols(changes) : null;
        }

        private byte[] BuildParticipationN571(BakalRaidInstance raid)
        {
            var rows = new List<LocalRaidDungeonParticipationView>();
            foreach (var party in raid.Parties)
            {
                if (party.ActiveDungeonId == 0)
                    continue;
                ushort[] uids = raid.Members.Where(m => m.PartyIndex == party.PartyIndex).Select(m => m.CharacterId).ToArray();
                if (uids.Length > 0)
                    rows.Add(new LocalRaidDungeonParticipationView(party.ActiveDungeonId, party.PartyIndex, uids));
            }
            return Client110BakalRaidPackets.Participation(rows);
        }

        private byte[] BuildPartyInfoN2293(BakalRaidInstance raid)
        {
            var views = new Client110BakalPartyInfoView[raid.Parties.Length];
            for (int i = 0; i < raid.Parties.Length; i++)
            {
                var p = raid.Parties[i];
                // DNF.exe 0x11f4c7f..0x11f4e0c & bakal.etc [PARTY COIN LIMIT] 实证：
                // N2293 每队记录 +0x08 为该小队独立的剩余复活币次数（普通 8 / 困难 4，客户端写入 g_RaidMgr+0x2c8 = limit - value）
                p.PartyStateOrCooldown = p.RemainingReviveCoins(raid.IsHard);
                views[i] = p.ToView();
            }
            return Client110BakalRaidPackets.BakalPartyInfoN2293(views);
        }

        private static byte[] BuildCombatReportN2308(BakalRaidInstance raid)
        {
            var entries = new Client110BakalCombatReportEntryView[Math.Min(raid.Members.Count, Client110BakalRaidPackets.CombatReportSlotCount)];
            for (int i = 0; i < entries.Length; i++)
            {
                var m = raid.Members[i];
                entries[i] = new Client110BakalCombatReportEntryView(m.CharacterId, m.CombatStats);
            }
            return Client110BakalRaidPackets.CombatReportResultN2308(entries);
        }

        private static bool TryGetDragonAwakenTimerKey(uint dungeonId, out sbyte keyKind, out uint locationSlot)
        {
            (keyKind, locationSlot) = dungeonId switch
            {
                100003151u => (TimerKeySparazziAwaken, 12u),
                100003150u => (TimerKeySkasaAwaken, 26u),
                100003152u => (TimerKeyHismaAwaken, 40u),
                _ => ((sbyte)0, 0u)
            };
            return keyKind != 0;
        }

        private static bool TryGetMiniBossRespawnTimerKey(uint dungeonId, out sbyte keyKind, out uint locationSlot)
        {
            (keyKind, locationSlot) = dungeonId switch
            {
                100003157u => (TimerKeyBasiliskRespawn, 23u),
                100003154u => (TimerKeyBlonaRespawn, 7u),
                100003156u => (TimerKeyGerdaRespawn, 25u),
                100003158u => (TimerKeyNymphaRespawn, 47u),
                100003153u => (TimerKeySwanRespawn, 2u),
                100003155u => (TimerKeySteichRespawn, 28u),
                100003159u => (TimerKeyEclairRespawn, 35u),
                _ => ((sbyte)0, 0u)
            };
            return keyKind != 0;
        }

        private static bool TryGetCounterWeaponSymbolByDungeon(uint dungeonId, out uint symbolKey)
        {
            symbolKey = dungeonId switch
            {
                100003151u => SymbolSparazziCounterWeapon,
                100003150u => SymbolSkasaCounterWeapon,
                100003152u => SymbolHismaCounterWeapon,
                _ => 0u
            };
            return symbolKey != 0u;
        }

        private byte[]? BuildPalaceCombatTimerN583Locked(BakalRaidInstance raid, long nowSec)
        {
            if (_options.PalaceCombatTimeLimitSeconds == 0u || raid.LastBlowPending)
                return null;
            for (int i = 0; i < raid.Parties.Length; i++)
            {
                var p = raid.Parties[i];
                if (p.ActiveDungeonId == BakalPalaceDungeonId && p.PalaceEnteredUnixSec > 0)
                {
                    long expireSec = p.PalaceEnteredUnixSec + _options.PalaceCombatTimeLimitSeconds;
                    if (expireSec > nowSec)
                    {
                        return Client110BakalRaidPackets.Timer(
                            TimerKeyPalaceCombatLimit,
                            TimerSlotPalaceCombatLimit,
                            (uint)Math.Clamp(expireSec, 0, uint.MaxValue),
                            (uint)Math.Clamp(expireSec - nowSec, 0, uint.MaxValue));
                    }
                }
            }
            return null;
        }

        private static byte[] BuildClearPalaceCombatTimerN583()
            => Client110BakalRaidPackets.Timer(TimerKeyPalaceCombatLimit, TimerSlotPalaceCombatLimit, 0u, 0u);

        private void AppendInitialTimersN583Locked(BakalRaidInstance raid, List<(ushort Opcode, byte[] Body)> outbound)
        {
            EnsureRaidOptionsAppliedLocked(raid);
            long nowSec = _clock.GetUtcNow().ToUnixTimeSeconds();
            foreach (var kv in raid.DragonAwakeScheduledUnixSec)
            {
                if (kv.Value > nowSec && TryGetDragonAwakenTimerKey(kv.Key, out sbyte keyKind, out uint slot))
                {
                    uint expireSec = (uint)Math.Clamp(kv.Value, 0, uint.MaxValue);
                    uint remainSec = (uint)Math.Clamp(kv.Value - nowSec, 0, uint.MaxValue);
                    outbound.Add((Client110BakalRaidPackets.TimerNoticeOpcode,
                        Client110BakalRaidPackets.Timer(keyKind, slot, expireSec, remainSec)));
                }
            }
            foreach (var kv in raid.PendingMiniBossRespawns)
            {
                if (kv.Value > nowSec && TryGetMiniBossRespawnTimerKey(kv.Key, out sbyte keyKind, out uint slot))
                {
                    uint expireSec = (uint)Math.Clamp(kv.Value, 0, uint.MaxValue);
                    uint remainSec = (uint)Math.Clamp(kv.Value - nowSec, 0, uint.MaxValue);
                    outbound.Add((Client110BakalRaidPackets.TimerNoticeOpcode,
                        Client110BakalRaidPackets.Timer(keyKind, slot, expireSec, remainSec)));
                }
            }
            if (_options.EnableEmptyPalaceAnger && !raid.PalaceEnteredOnce && !raid.LastBlowPending)
            {
                uint grace = raid.IsHard ? _options.HardEmptyPalaceAngerGraceSeconds : _options.NormalEmptyPalaceAngerGraceSeconds;
                long graceEnd = raid.StartedAtUnixSec + grace;
                if (graceEnd > nowSec)
                {
                    outbound.Add((Client110BakalRaidPackets.TimerNoticeOpcode,
                        Client110BakalRaidPackets.Timer(
                            TimerKeyEmptyPalaceAnger,
                            24u,
                            (uint)Math.Clamp(graceEnd, 0, uint.MaxValue),
                            (uint)Math.Clamp(graceEnd - nowSec, 0, uint.MaxValue))));
                }
            }
            if (BuildPalaceCombatTimerN583Locked(raid, nowSec) is { } palaceCombatTimer)
                outbound.Add((Client110BakalRaidPackets.TimerNoticeOpcode, palaceCombatTimer));
            if (raid.LastBlowPending)
            {
                long endSec = raid.LastBlowUnlockedUnixSec + LastBlowTimeoutSeconds;
                if (endSec > nowSec)
                {
                    outbound.Add((Client110BakalRaidPackets.TimerNoticeOpcode,
                        Client110BakalRaidPackets.Timer(
                            TimerKeyLastBlow,
                            TimerSlotLastBlow,
                            (uint)Math.Clamp(endSec, 0, uint.MaxValue),
                            (uint)Math.Clamp(endSec - nowSec, 0, uint.MaxValue))));
                }
            }
        }

        private static byte[] BuildAllMonstersN2294(BakalRaidInstance raid)
            => Client110BakalRaidPackets.BakalMonsterInfoN2294(
                raid.MonstersByLocation.Values.OrderBy(m => m.Location).Select(m => m.ToView()).ToArray());

        private byte[] BuildConsumableSyncN2296(BakalRaidInstance raid, uint activeBuffId, uint targetPartyIndex)
        {
            EnsureRaidOptionsAppliedLocked(raid);
            return Client110BakalRaidPackets.BakalConsumableSyncN2296(new Client110BakalConsumableSyncView(
                raid.ConsumableStocks[0],
                raid.ConsumableStocks[1],
                raid.ConsumableStocks[2],
                raid.ConsumableStocks[3],
                raid.ConsumableStocks[4],
                activeBuffId,
                targetPartyIndex));
        }

        /// <summary>
        /// 四龙与巴卡尔跨队血量同步聚合核心（供 C654 符号更新直接调用）：
        /// 217..219 -> 巴卡尔(loc 24 / sym 201)；220..222 -> 邪龙(loc 12 / sym 202)；
        /// 223..225 -> 冰龙(loc 26 / sym 203)；226..228 -> 狂龙(loc 40 / sym 204)。
        /// 汇总 3 队伤害并写入残血万分比、应用三龙锁血下限、同步更新怪物缓存（ObjectState=0）并产出 N570/N2294。
        /// </summary>
        internal bool ApplyPartyDamageSymbolLocked(
            BakalRaidInstance raid,
            RouteContext context,
            uint symbolKey,
            uint value,
            out byte[]? n570,
            out byte[]? n2294)
        {
            (uint baseKey, uint locationId, uint hpSym) = symbolKey switch
            {
                >= 217u and <= 219u => (217u, 24u, SymbolBakalHp),
                >= 220u and <= 222u => (220u, 12u, SymbolSparazziHp),
                >= 223u and <= 225u => (223u, 26u, SymbolSkasaHp),
                >= 226u and <= 228u => (226u, 40u, SymbolHismaHp),
                _ => (0u, 0u, 0u)
            };

            if (baseKey == 0u)
            {
                n570 = null;
                n2294 = null;
                return false;
            }

            if (raid.StateRaw != RaidStateRunning
                || !CanUpdateDragonHpLocked(raid, context, locationId, symbolKey - baseKey + 1u))
            {
                n570 = null;
                n2294 = null;
                return true;
            }

            raid.Symbols[symbolKey] = value;

            ulong totalDmg = (raid.Symbols.TryGetValue(baseKey, out uint d0) ? d0 : 0u)
                + (ulong)(raid.Symbols.TryGetValue(baseKey + 1u, out uint d1) ? d1 : 0u)
                + (ulong)(raid.Symbols.TryGetValue(baseKey + 2u, out uint d2) ? d2 : 0u);

            uint remainHp = totalDmg >= Client110BakalRaidPackets.MaxHpPer10000
                ? 0u
                : (uint)(Client110BakalRaidPackets.MaxHpPer10000 - totalDmg);

            if (locationId == 24u && _options.EnforceDragonHpLock && raid.BakalHpUnlockGrade > 0)
            {
                uint floorHp = raid.BakalHpUnlockGrade switch
                {
                    >= 3 => 5500u,
                    2 => 3000u,
                    1 => 1000u,
                    _ => 0u
                };
                if (remainHp < floorHp)
                    remainHp = floorHp;
            }

            raid.Symbols[hpSym] = remainHp;

            if (raid.MonstersByLocation.TryGetValue(locationId, out var mon))
            {
                mon.HpPer10000 = remainHp == 0u ? 0u : Math.Max(remainHp, 1u);
                mon.ObjectState = MonsterStateActive;
                n2294 = Client110BakalRaidPackets.BakalMonsterInfoN2294([mon.ToView()]);
            }
            else
            {
                n2294 = null;
            }

            n570 = BuildChangedSymbolsN570Locked(raid, [symbolKey, hpSym]);
            return true;
        }

        private uint ComputeRemainingSeconds(BakalRaidInstance raid)
        {
            long now = _clock.GetUtcNow().ToUnixTimeSeconds();
            long elapsed = Math.Max(0, now - raid.StartedAtUnixSec);
            return elapsed >= raid.DurationSeconds ? 0u : checked((uint)(raid.DurationSeconds - elapsed));
        }

        private uint ResolveLocationFromSyncParam(uint param0)
        {
            if (param0 is >= Client110BakalRaidPackets.MapLocationMin and <= Client110BakalRaidPackets.MapLocationMax)
                return param0;
            if (param0 == Client110BakalRaidPackets.MapLocationNormalizeSource)
                return Client110BakalRaidPackets.MainBaseLocationId;
            if (_dungeonsById.TryGetValue(param0, out var spec))
                return spec.MapLocationId;
            return 0;
        }

        private void CleanupExpiredEmptyRaidsLocked(long nowUnixSec)
        {
            List<uint>? expired = null;
            foreach (var raid in _raidsByWireId.Values)
            {
                if (raid.Members.Count > 0)
                    continue;
                raid.CleanupExpiredDisconnectedSlots(nowUnixSec);
                if (raid.DisconnectedSlots.Count == 0
                    || (raid.EmptySinceUnixSec > 0 && nowUnixSec >= raid.EmptySinceUnixSec + _options.ReconnectHoldSeconds))
                {
                    (expired ??= []).Add(raid.WireRaidId);
                }
            }
            if (expired is not null)
            {
                for (int i = 0; i < expired.Count; i++)
                {
                    if (_raidsByWireId.Remove(expired[i], out var removed))
                    {
                        removed.StopEmptyHoldTimer();
                        removed.StopWaveLoop();
                    }
                }
            }
        }

        private Client110RaidListRow[] BuildAllListRowsLocked()
        {
            CleanupExpiredEmptyRaidsLocked(_clock.GetUtcNow().ToUnixTimeSeconds());
            return _raidsByWireId.Values
                .Where(r => r.Members.Count > 0)
                .OrderBy(r => r.WireRaidId)
                .Select(r => new Client110RaidListRow(BuildMetadata110(r), checked((byte)r.Members.Count)))
                .ToArray();
        }

        private Client110RaidMetadataView BuildMetadata110(BakalRaidInstance raid)
        {
            long nowUnixSec = _clock.GetUtcNow().ToUnixTimeSeconds();
            var leader = raid.Members.FirstOrDefault(m => m.SessionId == raid.LeaderSessionId) ?? raid.Members[0];
            // 110CN 建房时用 +0x146 选择攻坚难度平衡表，+0x13A 单独控制困难标记。
            byte raidDifficulty = raid.IsHard ? (byte)1 : (byte)0;
            var flags = new LocalRaidMetadataFlagsView(
                SingleRaw: raid.SingleRaw,
                HardRaw: raidDifficulty,
                Raw13B: 0,
                Raw13C: 0,
                Raw13D: 0,
                Raw13E: 0,
                Raw13F: 0,
                Raw141: 0,
                RecruitRolesRaw: raid.RecruitRolesRaw,
                Raw145: 0,
                Raw142: 0,
                Raw146: raidDifficulty);

            return new Client110RaidMetadataView(
                Id: raid.WireRaidId,
                TitleBytes: raid.TitleBytes,
                RaidType: Client110BakalRaidPackets.RaidType,
                StateRaw: raid.StateRaw,
                SubstateRaw: raid.StateRaw == RaidStateRecruiting ? (byte)0xFF : (byte)0,
                Raw40: 0,
                Flags: flags,
                Leader: BuildMember110(leader, nowUnixSec));
        }

        private Client110RaidMemberView[] BuildMembers110(BakalRaidInstance raid)
        {
            long nowUnixSec = _clock.GetUtcNow().ToUnixTimeSeconds();
            return raid.Members.Select(m => BuildMember110(m, nowUnixSec)).ToArray();
        }

        private static Client110RaidMemberView BuildMember110(BakalMemberRecord m, long nowUnixSec)
        {
            // DNF.exe 0x39a3c9d..0x39a3d28 + 0x11f8eb8..0x11f8fc1 实证：
            // N578 成员 Pairs(group=1, expireUnixSec) 写入 RaidMember+0x80/+0x88，驱动客户端正殿蚕食/侵蚀倒计时与拦截提醒。
            LocalRaidPairView[] retryPairs = m.PalaceRetryAvailableUnixSec > nowUnixSec
                && m.PalaceRetryAvailableUnixSec <= uint.MaxValue
                ? [new LocalRaidPairView(PalaceRetryTimeGroup, (uint)m.PalaceRetryAvailableUnixSec)]
                : [];

            // DNF.exe 0x39a3c94 / 0x11fefb0..0x11ff0c1 / 0x120a5b2 实证：
            // Status.Raw7C (U32 -> RaidMember+0x7c) 为成员撤退/死亡回城复活等待冷却截止 Unix 秒时间戳，
            // 客户端在营地自动拉起原生冷却锁并在大地图成员行渲染剩余秒数。
            uint revivalPenaltyRaw7C = m.RevivalPenaltyAvailableUnixSec > nowUnixSec
                && m.RevivalPenaltyAvailableUnixSec <= uint.MaxValue
                ? (uint)m.RevivalPenaltyAvailableUnixSec
                : 0u;

            // DNF.exe 0x39a3aef/0x3dab127 与 0x39a3c8b/0x120a996/0x11f9050 实证：
            // Prefix.Raw40 (1B U8 -> RaidMember+0x40) 驱动攻坚队信息窗“消灭领主 X/2”；
            // Status.Raw7A (2B U16 -> RaidMember+0x7a) 驱动巴卡尔大地图成员列表最小通关数达标着色。
            byte clearedCount8 = (byte)Math.Min(m.ClearedDungeonCount, byte.MaxValue);
            ushort clearedCount16 = (ushort)Math.Min(m.ClearedDungeonCount, ushort.MaxValue);

            var legacy = new LocalRaidMemberView(
                Id: m.CharacterId,
                MatchRaw04: m.ServerGroup,
                NameBytes: m.NameBytes,
                Prefix: new LocalRaidMemberPrefixView(
                    Raw30: m.Job,
                    Raw34: m.GrowType,
                    Raw35: m.PartyIndex, // [member+0x35] 与 N2296 targetPartyIndex (1=红/2=黄/3=绿) 比对
                    Raw36: m.PartySlot,
                    Raw38: 0,
                    Raw3C: 0xFF,
                    Raw3D: m.Level,
                    Raw40: clearedCount8,
                    Raw44: 0,
                    Raw48: 0,
                    Raw4A: 0,
                    DiscardedRaw: 0),
                SecondaryNameBytes: [],
                Status: new LocalRaidMemberStatusView(0, clearedCount16, revivalPenaltyRaw7C),
                Pairs: retryPairs,
                Tail: new LocalRaidMemberTailView(0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0));

            return new Client110RaidMemberView(legacy, RawC4: 0);
        }

        private LocalRaidCostRow[] BuildCostRows(
            BakalRaidInstance raid,
            RouteContext? reference = null,
            IReadOnlyList<RouteContext>? onlinePeers = null)
        {
            var now = _clock.GetUtcNow();
            bool recruiting = raid.StateRaw == RaidStateRecruiting;
            var rows = new LocalRaidCostRow[raid.Members.Count];
            for (int i = 0; i < raid.Members.Count; i++)
            {
                var m = raid.Members[i];
                ulong? owned = null;
                if (_options.EntryTicketItemId != 0)
                {
                    var peer = ResolveOnlinePeer(reference, onlinePeers, m.SessionId);
                    if (peer is not null)
                        owned = Client110EndgameEntryCostHelper.CountTicketInSnapshot(peer, _options.EntryTicketItemId, now);
                }

                if (!recruiting)
                {
                    // 已开团成员已完成入场门票扣减，面板显示就绪态（对齐 86 版 raid.State != 0 || num >= 1）
                    ushort display = owned is ulong afterStart
                        ? (ushort)Math.Max(1ul, Math.Min((ulong)short.MaxValue, afterStart))
                        : (ushort)1;
                    rows[i] = new LocalRaidCostRow(m.CharacterId, ValueRawA: 1, ValueRawB: display);
                }
                else if (owned is ulong count)
                {
                    ushort display = (ushort)Math.Min((ulong)short.MaxValue, count);
                    byte ready = !_options.EnforceEntryTicket || count >= 1 ? (byte)1 : (byte)0;
                    rows[i] = new LocalRaidCostRow(m.CharacterId, ValueRawA: ready, ValueRawB: display);
                }
                else
                {
                    // 未配置门票 ID 或纯协议单测桩（无 LocalAssetsSnapshot）降级为就绪 1
                    rows[i] = new LocalRaidCostRow(m.CharacterId, ValueRawA: 1, ValueRawB: 1);
                }
            }
            return rows;
        }

        private byte[] BuildCostNoticeBodyLocked(
            BakalRaidInstance raid,
            RouteContext? reference = null,
            IReadOnlyList<RouteContext>? onlinePeers = null)
        {
            byte[] body = Client110BakalRaidPackets.Costs(BuildCostRows(raid, reference, onlinePeers));
            raid.LastBroadcastCostBody = body;
            return body;
        }

        /// <summary>
        /// 招募期成员完成商店购买、开礼盒、领邮件、仓库存取等背包操作后，检查全团门票状态是否变化；
        /// 若有变动则即时向全团广播最新 N585（对齐 86 版 BUY_ITEM 后自动 RefreshEntryCostsAsync）。
        /// </summary>
        private async ValueTask RefreshEntryCostsIfChangedAsync(RouteContext context, ushort sequence, CancellationToken token)
        {
            byte[]? updatedN585 = null;
            List<Guid> memberSessions = [];

            lock (_gate)
            {
                if (!TryFindSessionRaidLocked(context.Session.Id, out var raid)
                    || raid.StateRaw != RaidStateRecruiting)
                {
                    return;
                }

                byte[] candidate = Client110BakalRaidPackets.Costs(BuildCostRows(raid, context));
                if (raid.LastBroadcastCostBody is { } previous && previous.AsSpan().SequenceEqual(candidate))
                    return;

                raid.LastBroadcastCostBody = candidate;
                updatedN585 = candidate;
                memberSessions = raid.Members.Select(m => m.SessionId).ToList();
            }

            if (updatedN585 is null)
                return;

            await SendNoticeAsync(context, Client110BakalRaidPackets.CostInfoNoticeOpcode, sequence, updatedN585, token);
            BroadcastNoticeToMembers(context, memberSessions, Client110BakalRaidPackets.CostInfoNoticeOpcode, updatedN585);
        }

        /// <summary>
        /// 为攻坚队成员补发全团在线队友的 N2 Mode0 基础角色投影（不限是否在副本或同一营地 Area），
        /// 必须在 N578 之前下发，确保 110CN 攻坚面板与成员名片渲染完整且严禁在城镇/营地附发 PeerMode1。
        /// </summary>
        private async ValueTask SyncRaidMembersMode0Async(
            RouteContext? anchor,
            IReadOnlyList<RouteContext>? onlinePeers,
            IReadOnlyList<Guid> allMemberSessionIds,
            IReadOnlyList<Guid> recipientSessionIds,
            ushort anchorSequence,
            CancellationToken token)
        {
            if (allMemberSessionIds.Count < 2 || recipientSessionIds.Count == 0)
                return;

            var resolved = new List<(Guid SessionId, RouteContext Context, LocalCharacter Character)>(allMemberSessionIds.Count);
            var seen = new HashSet<Guid>();
            for (int i = 0; i < allMemberSessionIds.Count; i++)
            {
                Guid sid = allMemberSessionIds[i];
                if (!seen.Add(sid))
                    continue;
                var peer = ResolveOnlinePeer(anchor, onlinePeers, sid);
                if (peer is null || !peer.Session.Snapshot.Active || TryGetSelectedCharacter(peer) is not { } ch)
                    continue;
                resolved.Add((sid, peer, ch));
            }
            if (resolved.Count < 2)
                return;

            var recipientSet = new HashSet<Guid>(recipientSessionIds);
            for (int i = 0; i < resolved.Count; i++)
            {
                var (recipientSid, recipientCtx, _) = resolved[i];
                if (!recipientSet.Contains(recipientSid))
                    continue;

                byte channelByte = SafeChannelByte(recipientCtx.ChannelId);
                var frames = new List<byte[]>(resolved.Count - 1);
                for (int j = 0; j < resolved.Count; j++)
                {
                    if (i == j)
                        continue;
                    frames.AddRange(BuildRecruitActorFrames(
                        recipientCtx,
                        resolved[j].Context,
                        resolved[j].Character,
                        channelByte,
                        includePeerMode1: false));
                }
                if (frames.Count == 0)
                    continue;

                if (anchor is not null && recipientCtx.Session == anchor.Session)
                {
                    for (int k = 0; k < frames.Count; k++)
                        await recipientCtx.SendAsync(frames[k], token);
                }
                else if (recipientCtx.TrySendBatch is not null)
                {
                    var target = recipientCtx;
                    target.TrySendBatchChunked(frames, () => target.Session.Snapshot.Active);
                }
            }
        }

        /// <summary>
        /// 将单个目标成员（如刚断线重连归队的成员）的 N2 Mode0 投影推送给团内所有其他在线队友（含副本战斗中队友）。
        /// </summary>
        private static void BroadcastSingleMemberMode0ToPeers(
            RouteContext subject,
            LocalCharacter subjectCharacter,
            IReadOnlyList<Guid> recipientSessionIds)
        {
            if (recipientSessionIds.Count == 0)
                return;

            for (int i = 0; i < recipientSessionIds.Count; i++)
            {
                Guid sid = recipientSessionIds[i];
                if (sid == subject.Session.Id)
                    continue;
                var peer = subject.OnlinePeer(sid);
                if (peer?.TrySendBatch is null || !peer.Session.Snapshot.Active)
                    continue;
                var frames = BuildRecruitActorFrames(
                    peer,
                    subject,
                    subjectCharacter,
                    SafeChannelByte(peer.ChannelId),
                    includePeerMode1: false);
                if (frames.Count > 0)
                    peer.TrySendBatchChunked(frames, () => peer.Session.Snapshot.Active);
            }
        }

        private bool TryFindSessionRaidLocked(Guid sessionId, out BakalRaidInstance raid)
        {
            if (_sessionToRaidId.TryGetValue(sessionId, out uint wireId)
                && _raidsByWireId.TryGetValue(wireId, out raid!))
            {
                return true;
            }
            raid = null!;
            return false;
        }

        /// <summary>供同屏可见性隔离查询会话当前所属的巴卡尔攻坚队 WireRaidId（未入团返回 null）。</summary>
        public uint? TryGetRaidId(Guid sessionId)
        {
            lock (_gate)
            {
                return _sessionToRaidId.TryGetValue(sessionId, out uint wireId) && _raidsByWireId.ContainsKey(wireId)
                    ? wireId
                    : null;
            }
        }

        /// <summary>查询会话当前是否处于已开团巴卡尔小队中，返回其小队 WirePartyId（招募期或未分队返回 null）。</summary>
        public ushort? TryGetActivePartyWireId(Guid sessionId)
        {
            lock (_gate)
            {
                if (!TryFindSessionRaidLocked(sessionId, out var raid)
                    || raid.StateRaw is not (RaidStatePreparing or RaidStateRunning or RaidStateStandbyVote))
                    return null;
                var member = raid.FindMember(sessionId);
                if (member is null || member.PartyIndex is < 1 or > 3)
                    return null;
                return raid.Parties[member.PartyIndex - 1].WirePartyId;
            }
        }

        /// <summary>查询两个会话当前是否处于同一支巴卡尔攻坚小队（红/黄/绿）。</summary>
        public bool AreSamePartyPeers(Guid firstSessionId, Guid secondSessionId)
        {
            if (firstSessionId == secondSessionId)
                return false;
            lock (_gate)
            {
                if (!TryFindSessionRaidLocked(firstSessionId, out var raid))
                    return false;
                var first = raid.FindMember(firstSessionId);
                var second = raid.FindMember(secondSessionId);
                return first is not null && second is not null
                    && first.PartyIndex is >= 1 and <= 3
                    && first.PartyIndex == second.PartyIndex;
            }
        }

        /// <summary>返回与指定会话同处一支已开团巴卡尔小队（红/黄/绿）的其他成员会话 ID 列表。</summary>
        public IReadOnlyList<Guid> GetActivePartyPeerSessionIds(Guid sessionId)
        {
            lock (_gate)
            {
                if (!TryFindSessionRaidLocked(sessionId, out var raid)
                    || raid.StateRaw is not (RaidStatePreparing or RaidStateRunning or RaidStateStandbyVote))
                    return [];
                var self = raid.FindMember(sessionId);
                if (self is null || self.PartyIndex is < 1 or > 3)
                    return [];
                return raid.Members
                    .Where(m => m.PartyIndex == self.PartyIndex && m.SessionId != sessionId)
                    .Select(m => m.SessionId)
                    .ToArray();
            }
        }

        /// <summary>
        /// 判定会话在巴卡尔攻坚战中是否被禁止单人 C42 撤退（属于多人小队且非当前小队长）。
        /// </summary>
        public bool IsNonLeaderDungeonRetreatBlocked(Guid sessionId)
        {
            lock (_gate)
            {
                if (!TryFindSessionRaidLocked(sessionId, out var raid)
                    || raid.StateRaw is not (RaidStateRunning or RaidStateStandbyVote))
                    return false;
                var self = raid.FindMember(sessionId);
                if (self is null || self.PartyIndex is < 1 or > 3 || raid.IsPartyLeader(self))
                    return false;
                return raid.CountMembersInParty(self.PartyIndex) >= 2;
            }
        }

        /// <summary>
        /// 基于会话与在线队友快照精准判定巴卡尔活跃副本内非队长队员的 C42 单人撤退拦截（同队在线人数 >= 2 且非当前小队长）。
        /// </summary>
        public bool IsNonLeaderDungeonRetreatBlocked(RouteContext context)
        {
            var run = context.Session.Snapshot.Get<LocalDungeonState>();
            if (run is not { Phase: LocalDungeonPhase.Loading or LocalDungeonPhase.Ready, Definition.Id: var dungeonId }
                || !_dungeonsById.ContainsKey(dungeonId))
            {
                return false;
            }

            List<Guid>? peerSessionIds = null;
            lock (_gate)
            {
                if (!TryFindSessionRaidLocked(context.Session.Id, out var raid)
                    || raid.StateRaw is not (RaidStateRunning or RaidStateStandbyVote))
                    return false;
                var self = raid.FindMember(context.Session.Id);
                if (self is null || self.PartyIndex is < 1 or > 3 || raid.IsPartyLeader(self))
                    return false;
                var members = raid.GetPartyMembers(self.PartyIndex);
                if (members.Count < 2)
                    return false;
                peerSessionIds = members
                    .Where(m => m.SessionId != context.Session.Id)
                    .Select(m => m.SessionId)
                    .ToList();
            }

            if (peerSessionIds is null || peerSessionIds.Count == 0)
                return false;

            // 确认同队至少还有 1 名其他在线队友（加上自身共 >= 2 名在线）
            int onlineOthers = 0;
            for (int i = 0; i < peerSessionIds.Count; i++)
            {
                var peer = context.OnlinePeer(peerSessionIds[i]);
                if (peer is not null && peer.Session.Snapshot.Active)
                    onlineOthers++;
            }
            return onlineOthers >= 1;
        }

        /// <summary>供 110CN C2115/N2380/N2381 组队建连仲裁查询当前已开团巴卡尔小队的稳定键与成员槽位。</summary>
        public bool TryGetActivePartyConnectGroup(
            Guid sessionId,
            out string groupKey,
            out IReadOnlyList<(Guid SessionId, byte Slot)> members)
        {
            lock (_gate)
            {
                if (!TryFindSessionRaidLocked(sessionId, out var raid)
                    || raid.StateRaw is not (RaidStatePreparing or RaidStateRunning or RaidStateStandbyVote))
                {
                    groupKey = string.Empty;
                    members = [];
                    return false;
                }
                var self = raid.FindMember(sessionId);
                if (self is null || self.PartyIndex is < 1 or > 3)
                {
                    groupKey = string.Empty;
                    members = [];
                    return false;
                }
                var partyMembers = raid.GetPartyMembers(self.PartyIndex)
                    .Where(m => m.PartySlot < Client110PartyPackets.ConnectSlotCapacity)
                    .OrderBy(m => m.PartySlot)
                    .Select(m => (m.SessionId, m.PartySlot))
                    .ToArray();
                if (partyMembers.Length < 2)
                {
                    groupKey = string.Empty;
                    members = [];
                    return false;
                }
                string memberSig = string.Join(',', partyMembers.Select(m => $"{m.PartySlot}:{m.SessionId:N}"));
                groupKey = $"bakal:{raid.WireRaidId}:{self.PartyIndex}:{memberSig}";
                members = partyMembers;
                return true;
            }
        }

        private bool PassesStrictEntryGate(LocalCharacter character, RouteContext context)
        {
            if (character.Level < 110)
                return false;
            if (context.ChannelId != _options.ChannelId)
                return false;
            return character.Town == _options.TownId
                || context.Session.Snapshot.Get<LocalChannelState>()?.Position?.Town == _options.TownId;
        }

        // ---------------------------------------------------------------------
        // 封包发送与同团广播工具（锁外执行）
        // ---------------------------------------------------------------------

        private static LocalCharacter? TryGetSelectedCharacter(RouteContext context)
        {
            var account = context.Session.Snapshot.Get<LocalAccountSnapshot>();
            return account?.Selected;
        }

        private static byte SafeChannelByte(int channelId)
            => channelId is >= 0 and <= byte.MaxValue ? (byte)channelId : (byte)Client110BakalRaidPackets.ChannelId;

        private static byte[] TruncateBiddingName(byte[] encodedName)
            => encodedName.Length <= 31 ? encodedName : encodedName[..31];

        private static byte[] EncodeAck(ushort opcode, ushort sequence, ReadOnlySpan<byte> body)
            => PacketCodec.EncodeGame(PacketDirection.ServerToClient, LocalEntryPackets.RequestClass, opcode, sequence, body);

        private static byte[] EncodeNotice(ushort opcode, ushort sequence, ReadOnlySpan<byte> body)
            => PacketCodec.EncodeGame(PacketDirection.ServerToClient, LocalEntryPackets.NotificationClass, opcode, sequence, body);

        private static ValueTask SendAckAsync(RouteContext context, WirePacket request, ReadOnlySpan<byte> body, CancellationToken token)
            => context.SendAsync(EncodeAck(request.Opcode, request.Sequence, body), token);

        private static ValueTask SendNoticeAsync(RouteContext context, ushort opcode, ushort sequence, ReadOnlySpan<byte> body, CancellationToken token)
            => context.SendAsync(EncodeNotice(opcode, sequence, body), token);

        private List<RouteContext> CollectOtherBakalChannelPeers(RouteContext sender)
        {
            var result = new List<RouteContext>();
            if (sender.OnlinePeers is not { } peers)
                return result;

            var seen = new HashSet<GameSession>();
            foreach (var peer in peers())
            {
                if (peer.Session == sender.Session
                    || peer.ChannelId != _options.ChannelId
                    || !peer.Session.Snapshot.Active
                    || !seen.Add(peer.Session))
                {
                    continue;
                }
                result.Add(peer);
            }
            return result;
        }

        private static void BroadcastNoticeToPeers(IReadOnlyList<RouteContext> peers, ushort opcode, byte[] body)
        {
            if (peers.Count == 0)
                return;
            byte[] frame = EncodeNotice(opcode, 0, body);
            for (int i = 0; i < peers.Count; i++)
            {
                var peer = peers[i];
                if (peer.TrySendBatch is { } enqueue)
                    enqueue([frame], () => peer.Session.Snapshot.Active);
            }
        }

        private static void BroadcastNoticeToMembers(RouteContext sender, IReadOnlyList<Guid> memberSessions, ushort opcode, byte[] body)
            => BroadcastBatchToMembers(sender, memberSessions, [(opcode, body)]);

        private static void BroadcastBatchToMembers(
            RouteContext sender,
            IReadOnlyList<Guid> memberSessions,
            IReadOnlyList<(ushort Opcode, byte[] Body)> notices)
        {
            if (memberSessions.Count <= 1 || notices.Count == 0)
                return;

            var frames = new byte[notices.Count][];
            for (int i = 0; i < notices.Count; i++)
                frames[i] = EncodeNotice(notices[i].Opcode, 0, notices[i].Body);

            for (int i = 0; i < memberSessions.Count; i++)
            {
                Guid sid = memberSessions[i];
                if (sid == sender.Session.Id)
                    continue;
                var peer = sender.OnlinePeer(sid);
                if (peer?.TrySendBatch is not null)
                    peer.TrySendBatchChunked(frames, () => peer.Session.Snapshot.Active);
            }
        }

        private static void BroadcastAckToMembers(RouteContext sender, IReadOnlyList<Guid> memberSessions, ushort opcode, byte[] body)
        {
            if (memberSessions.Count <= 1)
                return;

            byte[] frame = EncodeAck(opcode, 0, body);
            for (int i = 0; i < memberSessions.Count; i++)
            {
                Guid sid = memberSessions[i];
                if (sid == sender.Session.Id)
                    continue;
                var peer = sender.OnlinePeer(sid);
                if (peer?.TrySendBatch is { } enqueue)
                    enqueue([frame], () => peer.Session.Snapshot.Active);
            }
        }


        private const int MaxRaidMembers = 12;
        private const int MaxPartyMembers = 4;

        internal sealed record BakalPendingApplicant(
            Guid SessionId,
            string Account,
            ushort CharacterId,
            string Name,
            byte[] NameBytes,
            sbyte Job,
            byte GrowType,
            byte Level,
            byte ServerGroup,
            bool IsInvite = false)
        {
            public LocalPartyIdentity? RecruitmentIdentity { get; init; }
        }

        private sealed record BakalPartyMemberSnapshot(
            Guid SessionId,
            ushort CharacterId,
            byte PartySlot,
            byte ServerGroup);

        private sealed record BakalPartyProjectionSnapshot(
            uint WireRaidId,
            ushort WirePartyId,
            Guid PartyUid,
            byte PartyIndex,
            byte LeaderSlot,
            long RosterVersion,
            byte[] RaidTitleBytes,
            uint ActiveDungeonId,
            ImmutableArray<BakalPartyMemberSnapshot> Members);

        private static BakalPartyProjectionSnapshot? CapturePartyProjectionLocked(BakalRaidInstance raid, byte partyIndex)
        {
            if (partyIndex is < 1 or > 3)
                return null;
            var party = raid.Parties[partyIndex - 1];
            var members = raid.Members
                .Where(m => m.PartyIndex == partyIndex)
                .OrderBy(m => m.PartySlot)
                .Select(m => new BakalPartyMemberSnapshot(m.SessionId, m.CharacterId, m.PartySlot, m.ServerGroup))
                .ToImmutableArray();
            if (members.IsEmpty)
                return null;
            byte leaderSlot = raid.EnsureValidPartyLeaderSlot(partyIndex);
            return new BakalPartyProjectionSnapshot(
                raid.WireRaidId,
                party.WirePartyId,
                party.PartyUid,
                partyIndex,
                leaderSlot,
                party.RosterVersion,
                raid.TitleBytes.Length <= 63 ? raid.TitleBytes : raid.TitleBytes[..63],
                party.ActiveDungeonId,
                members);
        }

        private static RouteContext? ResolveOnlinePeer(RouteContext? reference, IReadOnlyList<RouteContext>? onlinePeers, Guid sessionId)
        {
            if (reference is not null)
            {
                if (reference.Session.Id == sessionId)
                    return reference;
                if (reference.OnlinePeer(sessionId) is { } direct)
                    return direct;
            }
            if (onlinePeers is not null)
            {
                for (int i = 0; i < onlinePeers.Count; i++)
                {
                    if (onlinePeers[i].Session.Id == sessionId)
                        return onlinePeers[i];
                }
            }
            return null;
        }

        private static byte[] BuildPartyRemoveFrame(ushort wirePartyId, byte channelByte, bool client110)
        {
            byte group = client110 ? (byte)Client110ChannelDirectoryPackets.DefaultServerGroup : (byte)0;
            byte[] body = client110
                ? Client110PartyPackets.Remove110(wirePartyId, group, channelByte)
                : LocalPartyPackets.Remove(wirePartyId, group, channelByte);
            return EncodeNotice(9, 0, body);
        }

        private static byte[] BuildPartyRosterBody(BakalPartyProjectionSnapshot snap, byte channelByte, bool client110,
            IReadOnlyList<Client110PartyFatigueRow>? fatigues = null)
        {
            var leader = snap.Members.FirstOrDefault(m => m.PartySlot == snap.LeaderSlot) ?? snap.Members[0];
            byte group = client110 ? (byte)Client110ChannelDirectoryPackets.DefaultServerGroup : (byte)0;
            var detail = new LocalOculusPartySelfView(
                9999,
                snap.WirePartyId,
                group,
                channelByte,
                0,
                leader.CharacterId,
                snap.ActiveDungeonId,
                0,
                0,
                0,
                0,
                new(0, 0, 0),
                new(0, 0, MaxPartyMembers, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0),
                new(0, 0, 0, 0, 0, 0, 0),
                new(0, leader.PartySlot, 0, 0, 0, 0, 0, 0, 0))
            {
                TitleBytes = snap.RaidTitleBytes
            };
            var memberViews = snap.Members
                .Select(m => new LocalPartyMemberView(m.PartySlot, m.CharacterId, new(0, 0, 0, 0, 0, 0, 0)))
                .ToArray();
            if (!client110)
                return LocalPartyPackets.Members(detail, memberViews, leader.PartySlot);
            return memberViews.Length == 1 && memberViews[0].Slot == 0 && leader.PartySlot == 0
                ? Client110PartyPackets.Self110(detail, fatigues)
                : Client110PartyPackets.Members110(detail, memberViews, leader.PartySlot, fatigues: fatigues);
        }

        private static bool TryResolveMemberEndpoint(
            RouteContext ctx,
            out LocalPartyPeerState? peerState,
            out LocalPartyPeerEndpoint endpoint)
        {
            peerState = null;
            endpoint = default!;
            var account = ctx.Session.Snapshot.Get<LocalAccountSnapshot>();
            if (account is null || ctx.NativePeerKey == 0)
                return false;

            var registered = ctx.Session.Snapshot.Get<LocalPartyPeerState>();
            if (registered is not null
                && registered.Owner == account.OwnerGuid
                && registered.Epoch == account.Epoch
                && registered.Endpoint.Valid)
            {
                peerState = registered;
                endpoint = registered.Endpoint;
                return true;
            }

            if (LocalPartyModule.TryBuildTcpFallbackEndpoint(ctx, 0u, 1400u, out var fallback))
            {
                endpoint = fallback;
                return true;
            }

            return false;
        }

        private bool TryBuildPartyP2pFrames(
            BakalPartyProjectionSnapshot snap,
            IReadOnlyList<(BakalPartyMemberSnapshot Member, RouteContext Context, LocalCharacter Character)> resolved,
            out Dictionary<Guid, byte[]>? endpointFrames,
            out bool waitingForEndpoints)
        {
            endpointFrames = null;
            waitingForEndpoints = false;
            if (resolved.Count < 2)
                return true;

            bool anyNativeIdentify = false;
            var peerEntries = new List<(BakalPartyMemberSnapshot Member, RouteContext Context, LocalPartyPeerState? State, LocalPartyPeerEndpoint Endpoint, LocalPartyP2pPeerView Row)>(resolved.Count);
            for (int i = 0; i < resolved.Count; i++)
            {
                var (member, ctx, character) = resolved[i];
                if (ctx.NativePeerIdentify is not null)
                    anyNativeIdentify = true;

                if (!TryResolveMemberEndpoint(ctx, out var peerState, out var endpoint))
                {
                    waitingForEndpoints = anyNativeIdentify;
                    return !anyNativeIdentify;
                }

                byte condition = LocalEntryModule.View(character).Stats[84];
                var row = new LocalPartyP2pPeerView(
                    member.CharacterId,
                    endpoint.InnerAddress,
                    endpoint.OuterAddress,
                    endpoint.Port,
                    ctx.NativePeerKey,
                    endpoint.NatType,
                    endpoint.Mtu,
                    condition);
                peerEntries.Add((member, ctx, peerState, endpoint, row));
            }

            var actual = peerEntries.Select(e => e.Row).ToArray();
            var perRecipient = peerEntries.Select(_ => actual.ToArray()).ToArray();
            var routes = peerEntries.Select(e => e.Context.PeerRoutes).FirstOrDefault(r => r is not null);
            bool recipientSpecific = false;
            if (routes is not null)
            {
                routes.RetireStale();
                for (int i = 0; i < peerEntries.Count; i++)
                {
                    for (int j = i + 1; j < peerEntries.Count; j++)
                    {
                        var a = peerEntries[i];
                        var b = peerEntries[j];
                        bool PairCurrent() => AreSamePartyPeers(a.Member.SessionId, b.Member.SessionId)
                            && ReferenceEquals(a.Context.Session.Snapshot.Get<LocalPartyPeerState>(), a.State)
                            && ReferenceEquals(b.Context.Session.Snapshot.Get<LocalPartyPeerState>(), b.State);
                        (perRecipient[i][j], perRecipient[j][i]) = routes.Pair(
                            snap.PartyUid,
                            new(a.Context, a.Endpoint, actual[i]),
                            new(b.Context, b.Endpoint, actual[j]),
                            PairCurrent);
                        recipientSpecific |= perRecipient[i][j] != actual[j] || perRecipient[j][i] != actual[i];
                    }
                }
            }

            endpointFrames = new Dictionary<Guid, byte[]>(peerEntries.Count);
            byte[]? sharedFrame = null;
            for (int i = 0; i < peerEntries.Count; i++)
            {
                var frame = recipientSpecific
                    ? EncodeNotice(11, 0, LocalPartyP2pPackets.Peers(perRecipient[i]))
                    : sharedFrame ??= EncodeNotice(11, 0, LocalPartyP2pPackets.Peers(actual));
                endpointFrames[peerEntries[i].Member.SessionId] = frame;
            }
            return true;
        }

        private async ValueTask<bool> PublishPartyRosterAsync(
            BakalPartyProjectionSnapshot? snap,
            RouteContext? sender,
            IReadOnlyList<RouteContext>? onlinePeers,
            ushort sequence,
            CancellationToken token,
            bool requireP2pReadyForMulti = false,
            bool skipIfSignatureUnchanged = false)
        {
            if (snap is null || snap.Members.IsEmpty)
                return true;

            var resolved = new List<(BakalPartyMemberSnapshot Member, RouteContext Context, LocalCharacter Character)>(snap.Members.Length);
            for (int i = 0; i < snap.Members.Length; i++)
            {
                var member = snap.Members[i];
                var peer = ResolveOnlinePeer(sender, onlinePeers, member.SessionId);
                if (peer is null || !peer.Session.Snapshot.Active)
                    continue;
                if (peer.Session.Snapshot.Get<LocalAccountSnapshot>()?.Selected is not { } character)
                    continue;
                resolved.Add((member, peer, character));
            }

            if (resolved.Count == 0)
                return true;

            bool ready = TryBuildPartyP2pFrames(snap, resolved, out var endpointFrames, out bool waitingForEndpoints);
            if (!ready || (requireP2pReadyForMulti && waitingForEndpoints))
                return false;

            string rosterSignature = BuildPartyRosterSignature(snap, resolved);
            if (skipIfSignatureUnchanged)
            {
                lock (_gate)
                {
                    if (_raidsByWireId.TryGetValue(snap.WireRaidId, out var raid)
                        && snap.PartyIndex is >= 1 and <= 3
                        && string.Equals(raid.Parties[snap.PartyIndex - 1].PublishedRosterSignature, rosterSignature, StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
            }

            byte channelByte = SafeChannelByte(_options.ChannelId);
            byte hostSlot = snap.Members.Any(m => m.PartySlot == snap.LeaderSlot)
                ? snap.LeaderSlot
                : snap.Members[0].PartySlot;
            var realtime = new LocalPartyRealtimeView[resolved.Count];
            for (int i = 0; i < resolved.Count; i++)
            {
                byte hp = LocalEntryModule.View(resolved[i].Character).Stats[84];
                realtime[i] = new LocalPartyRealtimeView(resolved[i].Member.CharacterId, hp, 0, 0, 0);
            }
            byte[] realtimeFrame = EncodeNotice(153, 0, LocalPartyPeerPackets.Realtime(realtime));
            byte[] hostFrame = EncodeNotice(26, 0, LocalPartyP2pPackets.Host(hostSlot));

            Client110PartyFatigueRow[]? fatigues = null;
            if (resolved.Count == snap.Members.Length)
            {
                var now = DateTimeOffset.UtcNow;
                fatigues = resolved
                    .OrderBy(r => r.Member.PartySlot)
                    .Select(r =>
                    {
                        var refreshed = LocalProgressionRules.RefreshFatigue(r.Character.Gameplay.Progression, now);
                        ushort limit = refreshed.FatigueLimit;
                        ushort remaining = Math.Min(refreshed.Fatigue, limit);
                        return new Client110PartyFatigueRow(r.Member.PartySlot, (ushort)(limit - remaining), limit);
                    })
                    .ToArray();
            }

            for (int i = 0; i < resolved.Count; i++)
            {
                var (member, recipient, _) = resolved[i];
                var frames = new List<byte[]>(resolved.Count + 5);

                // 严格对齐 110CN 协议铁律（party_roster_p2p_publish_and_battle_n9_prohibition）：
                // 城镇/营地发布 N11/N9 前仅补齐其他队员的 N2 Mode0（城镇严禁附发 PeerMode1，PeerMode1 严格收敛到 C2061 进图 N27 之前）。
                for (int j = 0; j < resolved.Count; j++)
                {
                    if (i == j)
                        continue;
                    frames.AddRange(BuildRecruitActorFrames(recipient, resolved[j].Context, resolved[j].Character, channelByte, includePeerMode1: false));
                }

                byte[]? p2pFrame = endpointFrames is not null && endpointFrames.TryGetValue(member.SessionId, out var pf) ? pf : null;
                byte[] n9Frame = EncodeNotice(9, 0, BuildPartyRosterBody(snap, channelByte, recipient.Client110Bridge,
                    recipient.Client110Bridge ? fatigues : null));

                // 严格对齐 100 级 NativePeer 顺序：N11(端点) -> N9(队伍成员) -> N11(刷新 PeerTransport) -> N26(Host 选举) -> N153(血条)
                if (p2pFrame is not null)
                    frames.Add(p2pFrame);
                frames.Add(n9Frame);
                if (p2pFrame is not null)
                {
                    frames.Add(p2pFrame);
                    frames.Add(hostFrame);
                }
                if (recipient.Client110Bridge)
                    frames.Add(realtimeFrame);

                if (sender is not null && recipient.Session == sender.Session)
                {
                    for (int k = 0; k < frames.Count; k++)
                        await recipient.SendAsync(frames[k], token);
                }
                else if (recipient.TrySendBatch is not null)
                {
                    var target = recipient;
                    uint wireRaidId = snap.WireRaidId;
                    byte partyIdx = snap.PartyIndex;
                    long expectedVer = snap.RosterVersion;
                    target.TrySendBatchChunked(frames, () => target.Session.Snapshot.Active
                        && IsPartySnapshotCurrent(target.Session.Id, wireRaidId, partyIdx, expectedVer));
                }
            }

            lock (_gate)
            {
                if (_raidsByWireId.TryGetValue(snap.WireRaidId, out var raid)
                    && snap.PartyIndex is >= 1 and <= 3)
                {
                    var party = raid.Parties[snap.PartyIndex - 1];
                    if (party.RosterVersion == snap.RosterVersion)
                    {
                        party.PublishedRosterSignature = rosterSignature;
                        party.PendingRosterRefresh = false;
                    }
                }
            }

            return true;
        }

        private bool IsPartySnapshotCurrent(Guid sessionId, uint wireRaidId, byte partyIndex, long expectedRosterVersion)
        {
            lock (_gate)
            {
                if (!_raidsByWireId.TryGetValue(wireRaidId, out var raid)
                    || partyIndex is < 1 or > 3)
                    return false;
                var party = raid.Parties[partyIndex - 1];
                if (party.RosterVersion != expectedRosterVersion)
                    return false;
                var member = raid.FindMember(sessionId);
                return member is not null && member.PartyIndex == partyIndex;
            }
        }

        private async ValueTask SendPartyHostTransferAsync(
            BakalPartyProjectionSnapshot snap,
            RouteContext? sender,
            IReadOnlyList<RouteContext>? onlinePeers,
            ushort sequence,
            CancellationToken token)
        {
            byte hostSlot = snap.Members.Any(m => m.PartySlot == snap.LeaderSlot)
                ? snap.LeaderSlot
                : snap.Members[0].PartySlot;
            byte[] hostFrame = EncodeNotice(26, 0, LocalPartyP2pPackets.Host(hostSlot));
            for (int i = 0; i < snap.Members.Length; i++)
            {
                var peer = ResolveOnlinePeer(sender, onlinePeers, snap.Members[i].SessionId);
                if (peer is null || !peer.Session.Snapshot.Active)
                    continue;
                if (sender is not null && peer.Session == sender.Session)
                    await peer.SendAsync(hostFrame, token);
                else if (peer.TrySendBatch is not null)
                {
                    var target = peer;
                    target.TrySendBatchChunked([hostFrame], () => target.Session.Snapshot.Active);
                }
            }
        }

        private static string BuildPartyRosterSignature(
            BakalPartyProjectionSnapshot snap,
            IReadOnlyList<(BakalPartyMemberSnapshot Member, RouteContext Context, LocalCharacter Character)> resolved)
        {
            var sb = new StringBuilder(128);
            sb.Append(snap.PartyUid.ToString("N")).Append('|').Append(snap.WirePartyId).Append('|').Append(snap.LeaderSlot);
            for (int i = 0; i < resolved.Count; i++)
            {
                var (member, ctx, _) = resolved[i];
                LocalPartyPeerEndpoint? ep = TryResolveMemberEndpoint(ctx, out _, out var resolvedEp) ? resolvedEp : null;
                sb.Append(';')
                  .Append(member.SessionId.ToString("N")).Append(':')
                  .Append(member.CharacterId).Append(':')
                  .Append(member.PartySlot).Append(':')
                  .Append(ctx.NativePeerKey).Append(':')
                  .Append(ep?.InnerAddress ?? 0u).Append(':')
                  .Append(ep?.OuterAddress ?? 0u).Append(':')
                  .Append(ep?.Port ?? (ushort)0).Append(':')
                  .Append(ep?.NatType ?? (byte)0).Append(':')
                  .Append(ep?.Mtu ?? (ushort)0);
            }
            return sb.ToString();
        }

        private static async ValueTask SendPartyRemoveToMemberAsync(
            RouteContext? sender,
            IReadOnlyList<RouteContext>? onlinePeers,
            Guid targetSessionId,
            ushort wirePartyId,
            byte channelByte,
            CancellationToken token)
        {
            var peer = ResolveOnlinePeer(sender, onlinePeers, targetSessionId);
            if (peer is null || !peer.Session.Snapshot.Active)
                return;
            byte[] frame = BuildPartyRemoveFrame(wirePartyId, channelByte, peer.Client110Bridge);
            if (sender is not null && peer.Session == sender.Session)
                await peer.SendAsync(frame, token);
            else if (peer.TrySendBatch is not null)
                peer.TrySendBatchChunked([frame], () => peer.Session.Snapshot.Active);
        }

        internal sealed record BakalMemberRecord(
            Guid sessionId,
            string account,
            ushort characterId,
            string name,
            byte[] nameBytes,
            sbyte job,
            byte growType,
            byte level,
            byte partyIndex,
            byte partySlot,
            byte serverGroup = 0)
        {
            public Guid SessionId { get; init; } = sessionId;
            public string Account { get; } = account;
            public ushort CharacterId { get; } = characterId;
            public string Name { get; init; } = name;
            public byte[] NameBytes { get; init; } = nameBytes;
            public sbyte Job { get; init; } = job;
            public byte GrowType { get; init; } = growType;
            public byte Level { get; init; } = level;
            public byte PartyIndex { get; set; } = partyIndex;
            public byte PartySlot { get; set; } = partySlot;
            public byte ServerGroup { get; init; } = serverGroup;
            public uint ClearedDungeonCount { get; set; }
            public long PalaceRetryAvailableUnixSec { get; set; }
            public uint RetreatOrDeathPenaltyCount { get; set; }
            public long RevivalPenaltyAvailableUnixSec { get; set; }
            public uint ReviveCount { get; set; }
            public long LastDeathUnixSec { get; set; }
            public long NextReviveAllowedUnixSec { get; set; }
            public uint RemainingPotionCount { get; set; } = 10u;
            public ulong[] CombatStats { get; init; } = new ulong[Client110BakalRaidPackets.CombatReportStatCount];
        }

        internal sealed record PendingPeerRoomMove(
            Guid RunId,
            byte TargetX,
            byte TargetY,
            byte[][] Frames);

        internal sealed class BakalPartyState(byte partyIndex, ushort wirePartyId, uint initialLocation)
        {
            public byte PartyIndex { get; } = partyIndex;
            public ushort WirePartyId { get; } = wirePartyId;
            public Guid PartyUid { get; } = Guid.NewGuid();
            public uint CurrentLocation { get; set; } = initialLocation;
            public uint ActiveDungeonId { get; set; }
            public uint PartyStateOrCooldown { get; set; }
            public byte LeaderSlot { get; set; }
            public long RosterVersion { get; set; }
            public bool PendingRosterRefresh { get; set; }
            public Guid ActiveRunId { get; set; }
            public int RoomGeneration { get; set; }
            public (byte X, byte Y, long StartedAt)? SharedMove { get; set; }
            public Dictionary<Guid, long> RoomIssuedAt { get; } = [];
            public string? PublishedRosterSignature { get; set; }
            public long LastCampTeleportUtcMs { get; set; }
            public Guid CampRetreatAttempt { get; set; }
            public bool CampRetreatInProgress => CampRetreatAttempt != Guid.Empty;
            public long PalaceEnteredUnixSec { get; set; }
            public uint UsedReviveCoins { get; set; }
            public uint BonusReviveCoins { get; set; }
            public Dictionary<Guid, HashSet<(byte X, byte Y)>> CreatedRoomsBySession { get; } = [];
            public Dictionary<Guid, PendingPeerRoomMove> PendingPeerMovesBySession { get; } = [];
            public Guid PendingPhase2PublishRunId { get; set; }
            public HashSet<Guid> PendingPhase2ExpectedSessions { get; } = [];
            public CancellationTokenSource? PendingPhase2TimeoutCts { get; set; }
            public Client110BakalBuffSlot[] BuffSlots { get; } = CreateEmptyBuffSlots();

            public void ClearPendingPhase2Publish()
            {
                PendingPhase2PublishRunId = Guid.Empty;
                PendingPhase2ExpectedSessions.Clear();
                if (PendingPhase2TimeoutCts is { } oldCts)
                {
                    PendingPhase2TimeoutCts = null;
                    try { oldCts.Cancel(); } catch { }
                    try { oldCts.Dispose(); } catch { }
                }
            }

            public void ResetCreatedRoomsForRun(Guid runId, (byte X, byte Y)? initialRoom, IEnumerable<Guid> memberSessionIds)
            {
                ActiveRunId = runId;
                RoomGeneration = 0;
                SharedMove = null;
                RoomIssuedAt.Clear();
                CreatedRoomsBySession.Clear();
                PendingPeerMovesBySession.Clear();
                ClearPendingPhase2Publish();
                if (initialRoom is { } room)
                {
                    foreach (Guid sid in memberSessionIds)
                        CreatedRoomsBySession[sid] = [room];
                }
            }

            public bool MarkRoomCreatedForSession(Guid sessionId, byte x, byte y)
            {
                if (!CreatedRoomsBySession.TryGetValue(sessionId, out var set))
                {
                    set = [];
                    CreatedRoomsBySession[sessionId] = set;
                }
                return set.Add((x, y));
            }

            public uint MaxReviveCoins(bool isHard) => (isHard ? 4u : 8u) + BonusReviveCoins;

            public uint RemainingReviveCoins(bool isHard)
            {
                uint max = MaxReviveCoins(isHard);
                return UsedReviveCoins >= max ? 0u : max - UsedReviveCoins;
            }

            /// <summary>对齐 bakal.etc [GUARANTEE PARTY COIN] = 2：回营地/进入安全补给房时若本队剩余复活币不足保底值则补齐。</summary>
            public bool TryEnsureGuaranteeReviveCoins(bool isHard, uint guaranteeCount)
            {
                if (guaranteeCount == 0u)
                    return false;
                uint max = MaxReviveCoins(isHard);
                uint target = Math.Min(guaranteeCount, max);
                if (RemainingReviveCoins(isHard) >= target)
                    return false;
                UsedReviveCoins = max - target;
                return true;
            }

            public void BumpRosterVersion()
            {
                RosterVersion++;
                PublishedRosterSignature = null;
            }

            public void AddOrRefreshBuff(uint buffId, uint expireUnixSec)
            {
                for (int i = 0; i < BuffSlots.Length; i++)
                {
                    if (BuffSlots[i].BuffId == buffId || BuffSlots[i].BuffId == Client110BakalRaidPackets.BuffIdNone)
                    {
                        BuffSlots[i] = new Client110BakalBuffSlot(buffId, expireUnixSec);
                        return;
                    }
                }
                BuffSlots[0] = new Client110BakalBuffSlot(buffId, expireUnixSec);
            }

            public bool PurgeExpiredBuffs(uint nowUnixSec)
            {
                bool changed = false;
                for (int i = 0; i < BuffSlots.Length; i++)
                {
                    var slot = BuffSlots[i];
                    if (slot.BuffId != Client110BakalRaidPackets.BuffIdNone
                        && slot.ExpireUnixSec > 0u
                        && slot.ExpireUnixSec <= nowUnixSec)
                    {
                        BuffSlots[i] = Client110BakalBuffSlot.Empty;
                        changed = true;
                    }
                }
                return changed;
            }

            public Client110BakalPartyInfoView ToView()
                => new(PartyIndex, CurrentLocation, PartyStateOrCooldown, BuffSlots);

            private static Client110BakalBuffSlot[] CreateEmptyBuffSlots()
            {
                var slots = new Client110BakalBuffSlot[Client110BakalRaidPackets.PartyBuffSlotCount];
                for (int i = 0; i < slots.Length; i++)
                    slots[i] = Client110BakalBuffSlot.Empty;
                return slots;
            }
        }

        internal sealed class BakalMonsterState(
            uint monsterType,
            uint location,
            uint objectState,
            uint hpPer10000,
            sbyte auxSigned0 = (sbyte)Client110BakalRaidPackets.BuffIdNone,
            sbyte auxSigned1 = (sbyte)Client110BakalRaidPackets.BuffIdNone,
            sbyte auxSigned2 = (sbyte)Client110BakalRaidPackets.BuffIdNone)
        {
            public uint MonsterType { get; set; } = monsterType;
            public uint Location { get; } = location;
            public uint ObjectState { get; set; } = objectState;
            public uint HpPer10000 { get; set; } = hpPer10000;
            // 原生 0x1412191eb：AuxSigned0..2 为击杀该怪后提供的 bakalbuff.cos ID（0..24），无 Buff 槽位填 0x19 (25 = BuffIdNone)
            public sbyte AuxSigned0 { get; set; } = auxSigned0;
            public sbyte AuxSigned1 { get; set; } = auxSigned1;
            public sbyte AuxSigned2 { get; set; } = auxSigned2;

            public void ClearBuffSlots()
            {
                const sbyte None = (sbyte)Client110BakalRaidPackets.BuffIdNone;
                AuxSigned0 = None;
                AuxSigned1 = None;
                AuxSigned2 = None;
            }

            public Client110BakalMonsterInfoView ToView()
                => new(MonsterType, Location, ObjectState, HpPer10000, AuxSigned0, AuxSigned1, AuxSigned2);
        }

        // Resource-free fixtures retain a predictable monster list.
        private static (sbyte Buff0, sbyte Buff1, sbyte Buff2) ResolveMonsterBuffSlots(uint monsterType, bool hard)
        {
            const sbyte None = (sbyte)Client110BakalRaidPackets.BuffIdNone;
            return monsterType switch
            {
                // 1: 爆龙王巴卡尔 (无击杀 Buff)
                1u => (None, None, None),
                // 2/3/4: 邪龙/冰龙/狂龙 -> 普通提供 2 个指挥官支援技能图标(2/0)；困难 HARD BUFF COUNT = 0
                2u or 3u or 4u => hard
                    ? (None, None, None)
                    : ((sbyte)Client110BakalRaidPackets.RaidBuffAddDamage, (sbyte)Client110BakalRaidPackets.RaidBuffAllImmune, None),
                // 5: 巴斯利斯克 -> 普通随机指挥官支援(15)；困难防御提升(12)
                5u => (hard ? (sbyte)Client110BakalRaidPackets.BuffAddDefense : (sbyte)Client110BakalRaidPackets.BuffAddRandomRaidBuff, None, None),
                // 6: 布洛娜 -> 冰龙免疫 (普通 6 / 困难 6m 17)
                6u => (hard ? (sbyte)Client110BakalRaidPackets.BuffHard6MSkasaImmune : (sbyte)Client110BakalRaidPackets.BuffSkasaDragonImmune, None, None),
                // 7: 格尔达 -> 邪龙免疫 + 防御提升 (普通 5+12 / 困难 16+12)
                7u => (hard ? (sbyte)Client110BakalRaidPackets.BuffHard6MSparazziImmune : (sbyte)Client110BakalRaidPackets.BuffSparazziDragonImmune,
                       (sbyte)Client110BakalRaidPackets.BuffAddDefense, None),
                // 8: 宁帕 -> 邪龙免疫 (普通 5 / 困难 6m 16)
                8u => (hard ? (sbyte)Client110BakalRaidPackets.BuffHard6MSparazziImmune : (sbyte)Client110BakalRaidPackets.BuffSparazziDragonImmune, None, None),
                // 9: 斯万 -> 狂龙免疫 + 邪龙增伤 (普通 7+8 / 困难 18+22)
                9u => (hard ? (sbyte)Client110BakalRaidPackets.BuffHard6MHismaImmune : (sbyte)Client110BakalRaidPackets.BuffHismaDragonImmune,
                       hard ? (sbyte)Client110BakalRaidPackets.BuffHardStrongSparazziDamage : (sbyte)Client110BakalRaidPackets.BuffSparazziDragonDamage, None),
                // 10: 斯特伊奇 -> 狂龙免疫 + 冰龙增伤 (普通 7+9 / 困难 18+23)
                10u => (hard ? (sbyte)Client110BakalRaidPackets.BuffHard6MHismaImmune : (sbyte)Client110BakalRaidPackets.BuffHismaDragonImmune,
                        hard ? (sbyte)Client110BakalRaidPackets.BuffHardStrongSkasaDamage : (sbyte)Client110BakalRaidPackets.BuffSkasaDragonDamage, None),
                // 11: 埃克莱尔 -> 冰龙免疫 + 狂龙增伤 (普通 6+10 / 困难 17+24)
                11u => (hard ? (sbyte)Client110BakalRaidPackets.BuffHard6MSkasaImmune : (sbyte)Client110BakalRaidPackets.BuffSkasaDragonImmune,
                        hard ? (sbyte)Client110BakalRaidPackets.BuffHardStrongHismaDamage : (sbyte)Client110BakalRaidPackets.BuffHismaDragonDamage, None),
                // 12: 蛮力龙布鲁特 -> 普通冷却缩减(13)；困难 4m 狂龙免疫(21)
                12u => (hard ? (sbyte)Client110BakalRaidPackets.BuffHard4MHismaImmune : (sbyte)Client110BakalRaidPackets.BuffCooltimeReduce, None, None),
                // 13: 钢铁巨龙 -> 普通防御提升(12)；困难 4m 冰龙免疫(20)
                13u => (hard ? (sbyte)Client110BakalRaidPackets.BuffHard4MSkasaImmune : (sbyte)Client110BakalRaidPackets.BuffAddDefense, None, None),
                // 14: 贤龙萨米尔 -> 全龙免疫(11)
                14u => ((sbyte)Client110BakalRaidPackets.BuffAllDragonImmune, None, None),
                // 15/16: 罗特伦/龙人 -> 药水补给(14)
                15u or 16u => ((sbyte)Client110BakalRaidPackets.BuffStackablePotion, None, None),
                _ => (None, None, None)
            };
        }

        internal sealed record BakalInvaderLaneSpec(
            string LaneName,
            uint GatekeeperDungeonId,
            uint[] PathSlots,
            uint CampLocationId,
            int FirstSpawnDelaySeconds,
            int RespawnIntervalSeconds,
            int StepIntervalSeconds);

        internal sealed class BakalInvaderLaneState(BakalInvaderLaneSpec spec, long initialNextEventUnixSec)
        {
            public BakalInvaderLaneSpec Spec { get; } = spec;
            public int ActiveStepIndex { get; set; } = -1;
            public uint ActiveMonsterType { get; set; }
            public BakalMonsterState? PendingBreakthrough { get; set; }
            public long NextEventUnixSec { get; set; } = initialNextEventUnixSec;
            public uint WaveCount { get; set; }
            public uint ActiveLocation => ActiveStepIndex >= 0 && ActiveStepIndex < Spec.PathSlots.Length
                ? Spec.PathSlots[ActiveStepIndex]
                : 0u;
        }

        // 严格对齐原生 PVF bakal.etc 三守门将出兵脚本（Timer 3/7、2/23、4/47 -> 5s 首次出兵、每 60s 推进一格、390s 循环、撞营地 +2000 狂暴值）
        private static readonly BakalInvaderLaneSpec[] InvaderLaneSpecs =
        [
            new("黄路-布洛娜",   100003154u, [8u, 9u, 10u, 11u],   Client110BakalRaidPackets.NorthBaseLocationId, 5, 390, 60),
            new("红路-巴斯利斯克", 100003157u, [19u, 20u, 21u, 22u], Client110BakalRaidPackets.MainBaseLocationId,  5, 390, 60),
            new("绿路-宁帕",     100003158u, [48u, 49u, 50u, 51u], Client110BakalRaidPackets.SouthBaseLocationId, 5, 390, 60)
        ];

        internal sealed class BakalVoteSession(uint voteId)
        {
            public uint VoteId { get; } = voteId;
            public Dictionary<ushort, uint> MemberStates { get; } = [];

            public bool IsResolved(out bool passed)
            {
                int totalMembers = MemberStates.Count;
                int yes = 0;
                int no = 0;
                foreach (uint state in MemberStates.Values)
                {
                    if (state == 1) yes++;
                    else if (state == 2) no++;
                }

                if (yes * 2 > totalMembers)
                {
                    passed = true;
                    return true;
                }
                if (no * 2 >= totalMembers || yes + no >= totalMembers)
                {
                    passed = yes > no;
                    return true;
                }
                passed = false;
                return false;
            }

            public Client110BakalVoteView ToView(uint voteStatus)
                => new(
                    VoteId,
                    voteStatus,
                    MemberStates.OrderBy(kv => kv.Key)
                        .Select(kv => new Client110BakalVoteSlot(kv.Key, kv.Value))
                        .ToArray());
        }

        internal sealed class BakalAuctionLot(
            uint templateId,
            uint count,
            uint startPrice,
            bool hasItemCore188,
            byte specialTier)
        {
            public uint TemplateId { get; } = templateId;
            public uint Count { get; } = count;
            public uint StartPrice { get; } = startPrice;
            public bool HasItemCore188 { get; } = hasItemCore188;
            public byte SpecialTier { get; } = specialTier;
            public ushort HighestBidderUid { get; set; }
            public Guid HighestBidderSessionId { get; set; }
            public string HighestBidderAccount { get; set; } = string.Empty;
            public byte[] HighestBidderNameBytes { get; set; } = [];
            public uint HighestPrice { get; set; }
            // Once frozen, a retry works on the same price, bidder and dividend recipients.
            public (string Account, ushort CharacterId)[]? DividendRecipients { get; set; }
            public bool AdvanceImmediately { get; set; }
            public bool Settling { get; set; }
            public BakalPendingAuctionDebit? PendingDebit { get; set; }
            public bool Settled { get; set; }
        }

        internal sealed record BakalAuctionPayout(
            uint WireRaidId, long RaidStartedAt, int LotIndex, uint TemplateId, uint Count, uint Price,
            ushort WinnerUid, Guid WinnerSessionId, string WinnerAccount, byte[] WinnerNameBytes,
            (string Account, ushort CharacterId)[] DividendRecipients)
        {
            public string DeliveryKey => $"bakal-raid:{WireRaidId}:{RaidStartedAt}:auction:{LotIndex}:{WinnerUid}";
            public (string Account, ushort CharacterId) Buyer => (WinnerAccount, WinnerUid);
        }

        internal sealed record BakalPendingAuctionDebit(BakalAuctionState Auction, BakalAuctionLot Lot, BakalAuctionPayout Payout)
        {
            public bool AwaitingReceipt { get; set; }
        }

        internal sealed class BakalAuctionState(
            List<BakalAuctionLot> lots,
            Client110BiddingItemView[] wireItems,
            long initialLotDueUnixSec = 0)
        {
            public List<BakalAuctionLot> Lots { get; } = lots;
            public Client110BiddingItemView[] WireItems { get; } = wireItems;
            private static long ToUtcMs(long unixSec)
                => unixSec >= long.MaxValue / 1000L ? long.MaxValue
                : unixSec <= long.MinValue / 1000L ? long.MinValue
                : unixSec * 1000L;

            private long _lotDueUtcMs = ToUtcMs(initialLotDueUnixSec);
            public int CurrentLotIndex { get; set; }
            public long LotDueUnixSec
            {
                get => _lotDueUtcMs / 1000L;
                set => _lotDueUtcMs = ToUtcMs(value);
            }
            public long LotDueUtcMs
            {
                get => _lotDueUtcMs;
                set => _lotDueUtcMs = value;
            }
            public bool InBreak { get; set; }
            public bool Closed { get; set; }
            public bool UsesEndingPresentation { get; set; }
            public CancellationTokenSource? TimerCts { get; set; }
            public BakalAuctionLot? CurrentLot => CurrentLotIndex >= 0 && CurrentLotIndex < Lots.Count ? Lots[CurrentLotIndex] : null;

            public void SetDueAfterSeconds(long nowUtcMs, uint seconds)
                => _lotDueUtcMs = checked(nowUtcMs + seconds * 1000L);

            public void StopTimer()
            {
                if (TimerCts is { } cts)
                {
                    TimerCts = null;
                    try { cts.Cancel(); } catch { }
                    try { cts.Dispose(); } catch { }
                }
            }
        }

        internal sealed class BakalCardCompletion
        {
            public uint ClearSeconds { get; init; }
            public HashSet<Guid> ResultRecipients { get; } = [];
            public SemaphoreSlim AdvanceGate { get; } = new(1, 1);
            public CancellationTokenSource? TimerCts { get; set; }
            public DateTimeOffset? CampReadyDeadline { get; set; }
            public long? MovieDueUnixSec { get; set; }
            public long CardsDueUnixSec { get; set; }
            public bool MovieFinishRequested { get; set; }
            public bool MovieEnded { get; set; }
            public HashSet<Guid> MovieCloseRecipients { get; } = [];
            public HashSet<Guid> PendingSessions { get; } = [];
            public HashSet<Guid> MovieRecipients { get; } = [];
            public HashSet<Guid> InRoomEndingRecipients { get; } = [];
            public HashSet<Guid> MovieCampInFlight { get; } = [];
            public HashSet<Guid> CampReturnAttempted { get; } = [];
            public HashSet<Guid> CampReturnStarted { get; } = [];
            public HashSet<Guid> CampReturned { get; } = [];
            public HashSet<Guid> CampReady { get; } = [];
            public HashSet<Guid> CardsSending { get; } = [];
            public HashSet<Guid> CardRecipients { get; } = [];
            public HashSet<Guid> AuctionPreviewRecipients { get; } = [];
            public HashSet<Guid> CardsDone { get; } = [];
            public List<(ushort Opcode, byte[] Body)> MovieNotices { get; set; } = [];
            public byte[][] CardNotices { get; set; } = [];
            public BakalAuctionState? PreparedAuction { get; set; }
            public bool CardsStarted { get; set; }
            public bool PresentationSent { get; set; }

            public void StopTimer()
            {
                if (TimerCts is not { } timer) return;
                TimerCts = null;
                timer.Cancel();
                timer.Dispose();
            }

            public void RestoreSession(Guid previous, Guid current)
            {
                bool waitingForCards = PendingSessions.Remove(previous);
                if (waitingForCards)
                    PendingSessions.Add(current);
                MovieRecipients.Remove(previous);
                ResultRecipients.Remove(previous);
                InRoomEndingRecipients.Remove(previous);
                MovieCampInFlight.Remove(previous);
                MovieCloseRecipients.Remove(previous);
                CampReturnAttempted.Remove(previous);
                CampReturnStarted.Remove(previous);
                CampReturned.Remove(previous);
                CampReady.Remove(previous);
                CardsSending.Remove(previous);
                CardRecipients.Remove(previous);
                AuctionPreviewRecipients.Remove(previous);
                if (CardsDone.Remove(previous))
                {
                    CardsDone.Add(current);
                    CardRecipients.Add(current);
                }
                PresentationSent = false;
            }
        }

        internal sealed record BakalDisconnectedSlot(BakalMemberRecord Member, long ExpiresAtUnixSec, bool DisconnectedBeforeClear = false)
        {
            public byte PartyIndex => Member.PartyIndex;
            public byte PartySlot => Member.PartySlot;
        }

        internal sealed class BakalRaidInstance
        {
            private readonly Client110BakalMonsterBuffCatalog? _monsterBuffs;
            public uint WireRaidId { get; }
            public byte[] TitleBytes { get; set; }
            public bool IsHard { get; set; }
            public byte SingleRaw { get; }
            public byte RecruitRolesRaw { get; set; }
            public Guid LeaderSessionId { get; set; }
            public byte StateRaw { get; set; } = RaidStateRecruiting;
            public long CreatedAtUnixSec { get; }
            public long StartedAtUnixSec { get; private set; }
            public uint DurationSeconds { get; private set; } = 3600;
            public byte BakalHpUnlockGrade { get; set; } = 3;
            public byte BakalPhase { get; set; }
            public bool GrowthSupportClearNotified { get; set; }
            public uint LastActiveBuffId { get; set; } = Client110BakalRaidPackets.BuffIdNone;
            public uint LastActiveBuffPartyIndex { get; set; } = 1;
            public uint NextVoteId { get; set; }
            public BakalVoteSession? ActiveVote { get; set; }
            public BakalAuctionState? Auction { get; set; }

            public List<BakalMemberRecord> Members { get; } = [];
            public Dictionary<ushort, BakalPendingApplicant> PendingApplicants { get; } = [];
            public BakalPartyState[] Parties { get; }
            public Dictionary<uint, byte> DungeonStates { get; } = [];
            public Dictionary<uint, BakalMonsterState> MonstersByLocation { get; } = [];
            public HashSet<uint> ClearedDungeons { get; } = [];
            public Dictionary<uint, long> PendingMiniBossRespawns { get; } = [];
            public Dictionary<(string Account, ushort CharacterId), BakalDisconnectedSlot> DisconnectedSlots { get; } = [];
            public long EmptySinceUnixSec { get; set; }
            public CancellationTokenSource? EmptyHoldCts { get; set; }

            public bool CanRestoreDisconnectedMember => StateRaw is RaidStateRunning or RaidStateStandbyVote
                || (StateRaw == RaidStateCleared
                    && (Auction is { Closed: false } || (Auction is null && CardCompletion is not null)));

            public void StopEmptyHoldTimer()
            {
                if (EmptyHoldCts is not { } cts)
                    return;
                EmptyHoldCts = null;
                cts.Cancel();
                cts.Dispose();
            }
            public bool PalaceEnteredOnce { get; set; }
            public long LastEmptyPalaceAngerCheckUnixSec { get; set; }
            public bool InitialOptionsApplied { get; set; }
            public bool HatcheryFirstEntered { get; set; }
            public Dictionary<uint, long> DragonAwakeScheduledUnixSec { get; } = [];
            public byte[]? LastBroadcastCostBody { get; set; }
            public Dictionary<uint, long> DragonLastAngerTickUnixSec { get; } = [];
            public long LastBlowUnlockedUnixSec { get; set; }
            public bool LastBlowPending => LastBlowUnlockedUnixSec > 0;
            public bool LastBlowAutoEnterTriggered { get; set; }
            public LastStrikePresentation? LastStrikePresentation { get; set; }
            public HashSet<Guid> PalaceClearSettledSessions { get; } = [];
            public HashSet<Guid> SelectedRewardCardSessions { get; } = [];
            public BakalCardCompletion? CardCompletion { get; set; }
            public HashSet<Guid> PendingClearResultReplaySessions { get; } = [];
            public HashSet<Guid> PendingEndingAuctionSessions { get; } = [];
            public List<(ushort Opcode, byte[] Body)>? CachedClearResultReplayNotices { get; set; }
            public uint RunEpoch { get; set; }
            public Guid PendingAdmissionId { get; set; }
            public Guid AdmissionId { get; set; }
            public List<(string Account, ushort CharacterId, uint TicketItemId)> ChargedTicketMembers { get; } = [];
            public Dictionary<uint, uint> Symbols { get; } = [];
            public Dictionary<uint, uint> LastPublishedSymbols { get; } = [];
            public uint[] PartyTargetLocations { get; } = new uint[3];
            public byte[] ConsumableStocks { get; } = [0, 0, 0, 0, 1];
            public List<BakalInvaderLaneState> InvaderLanes { get; } = [];
            public CancellationTokenSource? WaveLoopCts { get; set; }
            public CancellationTokenSource? StartCountdownCts { get; set; }
            public CancellationTokenSource? LastBlowTransitionCts { get; set; }

            private readonly ImmutableArray<Client110BakalDungeonSpec> _dungeons;

            public void StopLastStrikePresentation()
            {
                if (LastStrikePresentation is not { } presentation)
                    return;
                LastStrikePresentation = null;
                presentation.Cancellation.Cancel();
                presentation.Cancellation.Dispose();
            }

            public void StopWaveLoop()
            {
                StopLastStrikePresentation();
                if (StartCountdownCts is { } countdownCts)
                {
                    StartCountdownCts = null;
                    try { countdownCts.Cancel(); } catch { }
                    try { countdownCts.Dispose(); } catch { }
                }
                if (LastBlowTransitionCts is { } lastBlowCts)
                {
                    LastBlowTransitionCts = null;
                    try { lastBlowCts.Cancel(); } catch { }
                    try { lastBlowCts.Dispose(); } catch { }
                }
                if (WaveLoopCts is { } cts)
                {
                    WaveLoopCts = null;
                    try { cts.Cancel(); } catch { }
                    try { cts.Dispose(); } catch { }
                }
                Auction?.StopTimer();
                CardCompletion?.StopTimer();
            }

            public BakalRaidInstance(
                uint wireRaidId,
                byte[] titleBytes,
                bool isHard,
                byte singleRaw,
                byte recruitRolesRaw,
                BakalMemberRecord leader,
                ImmutableArray<Client110BakalDungeonSpec> dungeons,
                long nowUnixSec,
                Client110BakalMonsterBuffCatalog? monsterBuffs = null)
            {
                WireRaidId = wireRaidId;
                TitleBytes = titleBytes;
                IsHard = isHard;
                SingleRaw = singleRaw;
                RecruitRolesRaw = recruitRolesRaw;
                LeaderSessionId = leader.SessionId;
                CreatedAtUnixSec = nowUnixSec;
                _dungeons = dungeons;
                _monsterBuffs = monsterBuffs;

                Members.Add(leader);
                ushort basePartyId = checked((ushort)(((wireRaidId & 0x3FFFu) * 4u) & 0xFFFCu));
                if (basePartyId == 0) basePartyId = 4;
                Parties =
                [
                    new(1, checked((ushort)(basePartyId + 1)), Client110BakalRaidPackets.MainBaseLocationId),
                    new(2, checked((ushort)(basePartyId + 2)), Client110BakalRaidPackets.MainBaseLocationId),
                    new(3, checked((ushort)(basePartyId + 3)), Client110BakalRaidPackets.MainBaseLocationId)
                ];

                InitializeMapState();
            }

            public void StartRaid(long nowUnixSec, uint durationSeconds, bool startInPreparingState = false, uint maxPotionCount = 10u)
            {
                StopWaveLoop();
                StateRaw = startInPreparingState ? RaidStatePreparing : RaidStateRunning;
                StartedAtUnixSec = nowUnixSec;
                DurationSeconds = durationSeconds;
                BakalHpUnlockGrade = 3;
                BakalPhase = 0;
                LastActiveBuffId = Client110BakalRaidPackets.BuffIdNone;
                LastActiveBuffPartyIndex = 1;
                ActiveVote = null;
                Auction = null;
                PendingApplicants.Clear();
                ClearedDungeons.Clear();
                PendingMiniBossRespawns.Clear();
                DisconnectedSlots.Clear();
                PalaceEnteredOnce = false;
                LastEmptyPalaceAngerCheckUnixSec = nowUnixSec;
                InitialOptionsApplied = false;
                HatcheryFirstEntered = false;
                DragonAwakeScheduledUnixSec.Clear();
                DragonLastAngerTickUnixSec.Clear();
                LastBlowUnlockedUnixSec = 0;
                LastBlowAutoEnterTriggered = false;
                PalaceClearSettledSessions.Clear();
                SelectedRewardCardSessions.Clear();
                CardCompletion = null;
                PendingClearResultReplaySessions.Clear();
                PendingEndingAuctionSessions.Clear();
                CachedClearResultReplayNotices = null;
                foreach (var m in Members)
                {
                    m.ClearedDungeonCount = 0;
                    m.PalaceRetryAvailableUnixSec = 0;
                    m.RetreatOrDeathPenaltyCount = 0;
                    m.RevivalPenaltyAvailableUnixSec = 0;
                    m.ReviveCount = 0;
                    m.LastDeathUnixSec = 0;
                    m.NextReviveAllowedUnixSec = 0;
                    m.RemainingPotionCount = maxPotionCount;
                    Array.Clear(m.CombatStats, 0, m.CombatStats.Length);
                }
                for (int i = 0; i < Parties.Length; i++)
                {
                    Parties[i].PublishedRosterSignature = null;
                    Parties[i].PendingRosterRefresh = false;
                    Parties[i].ActiveRunId = Guid.Empty;
                    Parties[i].RoomGeneration = 0;
                    Parties[i].CreatedRoomsBySession.Clear();
                    Parties[i].PendingPeerMovesBySession.Clear();
                    Parties[i].ClearPendingPhase2Publish();
                    Parties[i].LastCampTeleportUtcMs = 0;
                    Parties[i].CampRetreatAttempt = Guid.Empty;
                    Parties[i].PalaceEnteredUnixSec = 0;
                    Parties[i].UsedReviveCoins = 0;
                    Parties[i].BonusReviveCoins = 0;
                    EnsureValidPartyLeaderSlot((byte)(i + 1));
                }
                EmptySinceUnixSec = 0;
                InitializeMapState();
                InitializePhase1SymbolsAndLanes(nowUnixSec);
            }

            public void PromotePreparingToRunning(long nowUnixSec)
            {
                StateRaw = RaidStateRunning;
                StartedAtUnixSec = nowUnixSec;
                LastEmptyPalaceAngerCheckUnixSec = nowUnixSec;
                InitialOptionsApplied = false;
                HatcheryFirstEntered = false;
                DragonAwakeScheduledUnixSec.Clear();
                DragonLastAngerTickUnixSec.Clear();
                LastBlowUnlockedUnixSec = 0;
                LastBlowAutoEnterTriggered = false;
                PalaceClearSettledSessions.Clear();
                PendingClearResultReplaySessions.Clear();
                PendingEndingAuctionSessions.Clear();
                CachedClearResultReplayNotices = null;
                InitializePhase1SymbolsAndLanes(nowUnixSec);
            }

            // Snapshot held and online identities under the coordinator lock before creating rewards.
            public BakalMemberRecord[] GetRewardParticipants(long nowUnixSec)
                => Members.Concat(DisconnectedSlots.Values
                        .Where(slot => slot.ExpiresAtUnixSec > nowUnixSec)
                        .Select(slot => slot.Member))
                    .DistinctBy(member => (member.Account, member.CharacterId))
                    .ToArray();

            public void CleanupExpiredDisconnectedSlots(long nowUnixSec)
            {
                if (DisconnectedSlots.Count == 0)
                    return;
                List<(string, ushort)>? expired = null;
                foreach (var kv in DisconnectedSlots)
                {
                    if (nowUnixSec >= kv.Value.ExpiresAtUnixSec)
                        (expired ??= []).Add(kv.Key);
                }
                if (expired is not null)
                {
                    for (int i = 0; i < expired.Count; i++)
                        DisconnectedSlots.Remove(expired[i]);
                }
            }

            public BakalMemberRecord? FindMember(Guid sessionId)
                => Members.FirstOrDefault(m => m.SessionId == sessionId);

            public BakalMemberRecord? FindMemberByUid(ushort characterId)
                => Members.FirstOrDefault(m => m.CharacterId == characterId);

            public int CountMembersInParty(byte partyIndex)
                => Members.Count(m => m.PartyIndex == partyIndex);

            public List<BakalMemberRecord> GetPartyMembers(byte partyIndex)
                => Members.Where(m => m.PartyIndex == partyIndex).OrderBy(m => m.PartySlot).ToList();

            /// <summary>按红(1)->黄(2)->绿(3) 优先分配到当前人数最少且未满 4 人的小队。</summary>
            public bool TryAllocateAutoParty(out byte partyIndex)
            {
                partyIndex = 0;
                if (Members.Count >= MaxRaidMembers)
                    return false;
                int bestCount = MaxPartyMembers;
                for (byte p = 1; p <= 3; p++)
                {
                    int c = CountMembersInParty(p);
                    if (c < bestCount)
                    {
                        bestCount = c;
                        partyIndex = p;
                    }
                }
                return partyIndex is >= 1 and <= 3;
            }

            public bool IsPartyLeader(BakalMemberRecord member)
            {
                if (member.PartyIndex is < 1 or > 3)
                    return false;
                var members = GetPartyMembers(member.PartyIndex);
                if (members.Count == 0)
                    return false;
                if (members.Count == 1)
                    return members[0].SessionId == member.SessionId;
                byte leaderSlot = EnsureValidPartyLeaderSlot(member.PartyIndex);
                return member.PartySlot == leaderSlot;
            }

            public byte EnsureValidPartyLeaderSlot(byte partyIndex)
            {
                if (partyIndex is < 1 or > 3)
                    return 0;
                var party = Parties[partyIndex - 1];
                var members = GetPartyMembers(partyIndex);
                if (members.Count == 0)
                {
                    party.LeaderSlot = 0;
                    return 0;
                }
                for (int i = 0; i < members.Count; i++)
                {
                    if (members[i].PartySlot == party.LeaderSlot)
                        return party.LeaderSlot;
                }
                party.LeaderSlot = members[0].PartySlot;
                party.BumpRosterVersion();
                return party.LeaderSlot;
            }

            /// <summary>
            /// 为进入指定小队的成员分配物理槽位 0..3：
            /// 优先恢复 preferredSlot（用于断线原槽重连）；其次分配未被现存成员及未过期断线保坑占用的最小槽位。
            /// </summary>
            public byte AllocatePartySlot(byte partyIndex, byte? preferredSlot = null, long? nowUnixSec = null)
            {
                if (partyIndex is < 1 or > 3)
                    return 0;
                if (nowUnixSec is long now)
                    CleanupExpiredDisconnectedSlots(now);

                bool[] occupied = new bool[MaxPartyMembers];
                for (int i = 0; i < Members.Count; i++)
                {
                    var m = Members[i];
                    if (m.PartyIndex == partyIndex && m.PartySlot < MaxPartyMembers)
                        occupied[m.PartySlot] = true;
                }
                if (preferredSlot is byte pref && pref < MaxPartyMembers && !occupied[pref])
                    return pref;

                bool[] reserved = new bool[MaxPartyMembers];
                foreach (var held in DisconnectedSlots.Values)
                {
                    if (held.PartyIndex == partyIndex && held.PartySlot < MaxPartyMembers)
                        reserved[held.PartySlot] = true;
                }
                for (byte s = 0; s < MaxPartyMembers; s++)
                {
                    if (!occupied[s] && !reserved[s])
                        return s;
                }
                for (byte s = 0; s < MaxPartyMembers; s++)
                {
                    if (!occupied[s])
                        return s;
                }
                return 0;
            }

            /// <summary>
            /// 重排或校验小队物理槽位：
            /// - 招募期（Recruiting）：按入队顺序紧凑排列为 0..n-1 并维护 LeaderSlot；
            /// - 攻坚开始后（Preparing/Running/StandbyVote/Cleared）：严格冻结所有现存成员的物理槽位 0..3 不平移，
            ///   仅顺延失效的 LeaderSlot 并递增 RosterVersion，彻底杜绝战斗中双端槽位与 P2P Host 分裂。
            /// </summary>
            public void ReindexPartySlots(byte partyIndex)
            {
                if (partyIndex is < 1 or > 3)
                    return;
                var party = Parties[partyIndex - 1];
                if (StateRaw != RaidStateRecruiting)
                {
                    EnsureValidPartyLeaderSlot(partyIndex);
                    party.BumpRosterVersion();
                    return;
                }
                var ordered = Members.Where(m => m.PartyIndex == partyIndex).OrderBy(m => m.PartySlot).ToList();
                Guid? prevLeaderSid = ordered.FirstOrDefault(m => m.PartySlot == party.LeaderSlot)?.SessionId;
                byte slot = 0;
                for (int i = 0; i < ordered.Count; i++)
                    ordered[i].PartySlot = slot++;
                if (ordered.Count == 0)
                {
                    party.LeaderSlot = 0;
                }
                else
                {
                    var stillLeader = prevLeaderSid is Guid sid ? ordered.FirstOrDefault(m => m.SessionId == sid) : null;
                    party.LeaderSlot = stillLeader?.PartySlot ?? ordered[0].PartySlot;
                }
                party.BumpRosterVersion();
            }

            public void ReindexAllPartySlots()
            {
                ReindexPartySlots(1);
                ReindexPartySlots(2);
                ReindexPartySlots(3);
            }

            private void InitializePhase1SymbolsAndLanes(long nowUnixSec)
            {
                Symbols.Clear();
                LastPublishedSymbols.Clear();
                Symbols[SymbolBakalAnger] = 0u;
                Symbols[SymbolBakalHp] = Client110BakalRaidPackets.MaxHpPer10000;
                Symbols[SymbolSparazziHp] = Client110BakalRaidPackets.MaxHpPer10000;
                Symbols[SymbolSkasaHp] = Client110BakalRaidPackets.MaxHpPer10000;
                Symbols[SymbolHismaHp] = Client110BakalRaidPackets.MaxHpPer10000;
                Symbols[SymbolSparazziAwaken] = 0u;
                Symbols[SymbolSkasaAwaken] = 0u;
                Symbols[SymbolHismaAwaken] = 0u;
                Symbols[SymbolIsExistSwan] = 1u;
                Symbols[SymbolIsExistSteich] = 1u;
                Symbols[SymbolIsExistEclair] = 1u;
                Symbols[SymbolIsExistBasilisk] = 1u;
                Symbols[SymbolIsExistBlona] = 1u;
                Symbols[SymbolIsExistGerda] = 1u;
                Symbols[SymbolIsExistNympha] = 1u;
                // DNF.exe 0x11fea70 / 0x11f6a80 实证：0x6b (107) [1PHASE INIT] = 1 解锁全部 8 处巴卡尔原版 NPC 弹窗提醒
                Symbols[SymbolPhase1Init] = 1u;
                // DNF.exe 0x11eae9a..0x11eaef0 实证：0xe6 = 0 绑定 1 阶段 109014482（+50%锁血），转 2 阶段后置 1 绑定 109014483
                Symbols[SymbolBakalPhase] = 0u;
                Symbols[SymbolBakalHpUnlockGrade] = 3u;

                InvaderLanes.Clear();
                foreach (var spec in InvaderLaneSpecs)
                    InvaderLanes.Add(new BakalInvaderLaneState(spec, nowUnixSec + spec.FirstSpawnDelaySeconds));
            }

            public (sbyte Buff0, sbyte Buff1, sbyte Buff2) RollMonsterBuffs(uint monsterType)
            {
                if (_monsterBuffs is null) return ResolveMonsterBuffSlots(monsterType, IsHard);
                uint partner = _monsterBuffs.PartnerOf(monsterType);
                sbyte excluded = partner == 0 ? Client110BakalMonsterBuffCatalog.NoBuff :
                    MonstersByLocation.Values.FirstOrDefault(monster => monster.MonsterType == partner)?.AuxSigned0
                    ?? Client110BakalMonsterBuffCatalog.NoBuff;
                return _monsterBuffs.Draw(monsterType, IsHard, excluded);
            }

            public uint MonsterBuffDuration(uint buff) => _monsterBuffs?.Duration(buff)
                ?? Client110BakalRaidPackets.BuffDurationSeconds(buff);

            private void InitializeMapState()
            {
                DungeonStates.Clear();
                MonstersByLocation.Clear();
                Array.Clear(PartyTargetLocations);

                foreach (var spec in _dungeons)
                {
                    DungeonStates[spec.DungeonId] = DungeonStateOpen;
                    if (spec.SpawnOnRaidStart
                        && spec.MapLocationId is >= Client110BakalRaidPackets.MapLocationMin and <= 51u
                        && spec.MonsterType is >= 1u and <= 16u)
                    {
                        var (b0, b1, b2) = RollMonsterBuffs(spec.MonsterType);
                        MonstersByLocation[spec.MapLocationId] = new BakalMonsterState(
                            spec.MonsterType,
                            spec.MapLocationId,
                            MonsterStateActive,
                            hpPer10000: 10000,
                            auxSigned0: b0,
                            auxSigned1: b1,
                            auxSigned2: b2);
                    }
                }

                Parties[0].CurrentLocation = Client110BakalRaidPackets.MainBaseLocationId;
                Parties[1].CurrentLocation = Client110BakalRaidPackets.MainBaseLocationId;
                Parties[2].CurrentLocation = Client110BakalRaidPackets.MainBaseLocationId;
                foreach (var p in Parties)
                {
                    p.ActiveDungeonId = 0;
                    p.PalaceEnteredUnixSec = 0;
                }

                ConsumableStocks[0] = 0;
                ConsumableStocks[1] = 0;
                ConsumableStocks[2] = 0;
                ConsumableStocks[3] = 0;
                ConsumableStocks[4] = IsHard ? (byte)2 : (byte)1;
            }
        }
    }
}
