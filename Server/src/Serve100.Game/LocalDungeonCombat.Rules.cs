using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Serve100.Game;

public static partial class LocalDungeonCombatRules
{
    public static void RequireActorRewardShape(LocalDungeonDeathReceiptInput input,LocalDungeonDeathReceiptResult result,LocalDungeonRoom? room=null,int index=0,LocalDungeonDefinition? definition=null)
    {
        LocalDungeonLuckRules.ValidateProof(result.Luck);
        LocalDungeonFirstHuntRules.ValidateShape(input,result);
        LocalDungeonApcDropRules.ValidateShape(input,result);
        if(result.Luck is not null&&(result.DropRuleHash.Length!=64||input.ScriptTerminal is not null
            ||input.CleanupBossActor!=0||input.Version==UnattributedVersion||input.AiScriptIndex is not null||input.Dummy))
            throw new InvalidDataException("Luck requires a credited monster drop source");
        if(result.Luck is {} luck)
            foreach(var items in luck.Debits.GroupBy(row=>row.Item))
                if(result.Drops.Count(row=>row.Reward.Template is {Kind:LocalItemKind.Weapon or LocalItemKind.Equipment} item
                    &&item.TemplateId==items.Key)<items.Count())throw new InvalidDataException("Luck debit lacks its generated equipment");
        if(input.Version==UnattributedVersion)
        {
            var body=Convert.FromBase64String(input.Body).ToImmutableArray();
            ushort reportedOwner=body.Length>=6?BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan()[4..]):ushort.MaxValue;
            var report=new LocalDungeonDeathCommand(input.Actor,reportedOwner,body);
            var monster=new LocalDungeonMonster(input.Code,input.Level,input.Type,input.BlocksRoom){Dummy=input.Dummy,AiScriptIndex=input.AiScriptIndex};
            bool storyBoss=definition is not null&&room is not null
                ?IsScriptedStoryBossDeath(report,room,index,definition)
                :definition is not null
                    ?IsScriptedStoryBossDeath(report,monster,definition)
                    :(input.Dungeon is 100000006 or >=100000326 or >=291100420 and <=291100460
                        ||input.Dungeon==1000&&input.MapId==76196&&input.Code==109015885)
                        &&monster is {Type:3,Dummy:false}&&BodyMatches(report)&&report.ReportedOwnerKey==ushort.MaxValue
                        &&report.CompleteBody.Length==74&&report.CompleteBody[30]==0
                        &&(report.CompleteBody[68]==0||(input.Dungeon>=100000326||input.Dungeon==1000)&&report.CompleteBody[68]==7);
            if(!IsUnattributedDeath(report,monster)
                &&!IsNonBlockingCinematicRemoval(report,monster,definition,room??new(input.RoomX,input.RoomY,input.MapId,[monster]))
                &&!LocalOperationHopeMarker.ExitReport(input.Dungeon,input.Code,report)
                &&!IsScriptedBossDeath(report,input.Type,input.Dungeon)
                &&!IsChaosThroneBossDeath(report,new(input.RoomX,input.RoomY,input.MapId,[monster]),0,input.Dungeon)
                &&!IsGaeBolgPhase4ScriptedKill(report,monster,input.Dungeon,input.MapId)
                &&!IsNoblesseScriptedKill(report,monster,input.Dungeon,input.MapId)
                &&!LocalSuddenDungeonMissionRules.IsClearDummyReport(input.Dungeon,input.MapId,input.Code,report)
                &&!storyBoss
                &&!IsTransformedBossRemoval(report,input.Code,input.Dungeon)
                ||input.ExperienceAward!=0||result.ExperienceAward!=0||result.Drops.IsDefault||!result.Drops.IsEmpty
                ||result.DropRuleHash.Length!=0||result.QuestDrop is not null||result.MaterialPolicy is not null)
                throw new InvalidDataException("Unattributed death cannot generate combat rewards");
        }
        if(result.MaterialPolicy is not null&&(input.Source!=Source||input.Version!=Version||input.Class!=1||input.Opcode!=39
            ||input.ScriptTerminal is not null||input.CleanupBossActor!=0||input.CompanionActor!=0||input.AiScriptIndex is not null||input.Dummy))
            throw new InvalidDataException("A21 material policy requires an ordinary player-attributed monster death");
        if((input.ScriptTerminal is not null||input.StormCleanup is not null)&&(input.ExperienceAward!=0||result.ExperienceAward!=0
            ||result.Drops.IsDefault||!result.Drops.IsEmpty||result.DropRuleHash.Length!=0||result.QuestDrop is not null))
            throw new InvalidDataException("Script terminal cannot generate combat rewards");
        if(input.AiScriptIndex is {} script&&(script>=64||input.Dummy||input.ExperienceAward!=0||result.ExperienceAward!=0
            ||result.Drops.IsDefault||result.ApcIndependentPolicy is null&&(!result.Drops.IsEmpty||result.DropRuleHash.Length!=0)))
            throw new InvalidDataException("Hostile APC death has invalid identity or forbidden monster rewards");
    }
    public const string Source="ClientDelegated",Version="TrustedLocalClientCombat/v1";
    public const string GmSource="GameMaster",GmVersion="AuthorizedLocalGmKill/v1";
    public const string BossCleanupVersion="TrustedLocalClientBossCleanup/v1";
    public const string CompanionVersion="TrustedLocalClientCompanionCombat/v1";
    public const string UnattributedVersion="TrustedLocalClientUnattributedDeath/v1";
    public const byte GrowthContractBonusPercent=20;
    public static bool HasGrowthContractBonus(LocalAccountSnapshot account,LocalChannelState? channel,DateTimeOffset now)
        =>!LocalSkillBuilds.IsDuel(channel)&&LocalPremiumRules.Remaining(account.Premium,LocalPremiumRules.Growth,now)>0;
    public static bool HasBlackDiamondBonus(LocalAccountSnapshot account,LocalChannelState? channel,DateTimeOffset now)
        =>!LocalSkillBuilds.IsDuel(channel)&&LocalPremiumRules.IsBlackDiamondActive(account.Premium,now);
    public static uint ApplyGrowthContractBonus(uint baseExperience)
        =>baseExperience==0?0:(uint)Math.Min((ulong)uint.MaxValue,(ulong)baseExperience*(100UL+GrowthContractBonusPercent)/100UL);
    public static bool SupportedDeathSource(LocalDungeonDeathReceiptInput input)=>input.EvildomParty is not null
        ?LocalEvildomWarCombatWitness.Shape(input)
        :input.StormCleanup is not null
        ?input.Source==Source&&input.Version==LocalStormLaneRules.SourceVersion(input.StormCleanup)&&input.Class==1&&input.Opcode==39
            &&input.ScriptTerminal is null&&input.SummonedActor is null&&input.CleanupBossActor==0&&input.CompanionActor==0
        :input.SummonedActor is {} summoned
        ?input.Source==Source&&input.Version==LocalDungeonSummonRules.Version&&input.Class==1&&input.Opcode==39
            &&input.ScriptTerminal is null&&input.CleanupBossActor==0&&input.CompanionActor==0&&summoned.Actor is >0 and <402
        :input.Source==GmSource
        ?input.ScriptTerminal is null&&input.Version==GmVersion&&input.CleanupBossActor==0&&input.CompanionActor==0&&input.Class==0&&input.Opcode==0
        :input.Source==Source&&input.Class==1&&input.Opcode==39
            &&(input.ScriptTerminal is not null?input.Version==LocalDungeonScriptTerminal.SourceVersion(input.ScriptTerminal)&&input.CleanupBossActor==0&&input.CompanionActor==0
                :input.CompanionActor==0?input.Version==(input.CleanupBossActor==0?Version:BossCleanupVersion)
                    ||input.CleanupBossActor==0&&input.Version==UnattributedVersion
                :input.CompanionActor is >=402 and <ushort.MaxValue&&input.CleanupBossActor==0&&input.Version==CompanionVersion);
    public static bool RoomCleared(LocalDungeonState run,LocalDungeonRoom room)
    {
        ushort first=LocalDungeonNavigation.ActorBase(run with {Room=room});
        return room.Monsters.Select((m,i)=>(m,i)).All(row=>!row.m.BlocksRoom||run.DeadActors.Contains(checked((ushort)(first+row.i))));
    }
    public static bool ClearsRoomAfterDeath(LocalCharacter character,ILocalQuestCatalog quests,
        LocalDungeonState before,LocalDungeonState next,LocalDungeonRoom room,LocalDungeonMonster monster,bool removal)
    {
        // Quest totals may span several runs (Ghent12181 requires five bosses).
        // Only a still-living target in this room may hold its clear, including
        // nonblocking story actors; a remaining quest count is not a live actor.
        bool pendingKill=LocalQuestsRules.HasPendingMonsterKillInRoom(character,quests,next,room);
        return (before.Definition?.Id!=LocalAventusStory.Dungeon||(before.Room??room).MapId!=100003323||LocalAventusStory.Returned(before))
            &&(RoomCleared(next,room)||CityLordBossesDefeated(next,room)||Client110CoreBossCleared(next,room))
            &&(LocalWisdomStory.Loaded(before)||LocalWeiyangStory.Loaded(before)?!before.DungeonCleared:!before.ClearedRooms.Contains((room.X,room.Y)))
            &&!pendingKill;
    }

    /// <summary>
    /// 110CN 实证多部件/屏幕外备用分身/隐藏占位怪房间核心清房判定：
    /// 1) 博尔特MX-3（原版贵族机要 400001974 map400005315 / 暮色 100003315 map100008790）：
    ///    地图外挂了 10 只 x=-1797..-4337 的备用 VoltMX3，核心 RealBoss (407003975 / 109015863) 死亡即清房；
    /// 2) 破坏之王后（原版贵族机要 400001978 map400005386 / 暮色 100003315 map100008800）：
    ///    地图外挂了 3 只 y=-294..-300 的部件 (Wing/Cannon/Armor)，主体 QueenDestroyer (407003785 / 109015855) 死亡即清房通关；
    /// 3) 原版贵族机要 6 个任务格（400002003/2004/2008/2012/2013/2014）：
    ///    Boss 房藏有负坐标 DummyBoss (407003980) / Sniper (407004030)，DummyBoss 死亡或全部可见阻塞怪清空即清房通关；
    /// 4) 代号：盖波加 F4 4 阶段（100003325 Maze 1 map100008824）：
    ///    核心 109015730 或 109015736 (Final_ClearDummy) 死亡即清房通关。
    /// </summary>
    public static bool Client110CoreBossCleared(LocalDungeonState run,LocalDungeonRoom room)
    {
        if(run.Definition is not {} def||room.Monsters.Length==0)return false;
        ushort first=LocalDungeonNavigation.ActorBase(run with {Room=room});
        bool AnyDeadCode(uint code)
        {
            for(int i=0;i<room.Monsters.Length;i++)
                if(room.Monsters[i].Code==code&&run.DeadActors.Contains(checked((ushort)(first+i))))
                    return true;
            return false;
        }
        return def.Id switch
        {
            400001974u when room.MapId==400005315u => AnyDeadCode(407003975u),
            100003315u when room.MapId==100008790u => AnyDeadCode(109015863u),
            400001978u when room.MapId==400005386u => AnyDeadCode(407003785u),
            100003315u when room.MapId==100008800u => AnyDeadCode(109015855u),
            400001985u when room.MapId==400005460u => AnyDeadCode(407003590u),
            400001986u when room.MapId==400005462u => AnyDeadCode(407003592u),
            400002005u when room.MapId==100006199u => AnyDeadCode(407004029u),
            400002065u when room.MapId is 400005486u or 400005490u or 400005494u =>
                AnyDeadCode(407004185u)||AnyDeadCode(407004184u)||AnyDeadCode(407004183u),
            400002011u when room.MapId==400005499u => AnyDeadCode(407003984u),
            400002011u when room.MapId==400005500u => AnyDeadCode(407003980u),
            400002003u or 400002004u or 400002006u or 400002008u or 400002009u or 400002012u or 400002013u or 400002014u
                when room.Monsters.Any(m=>m.Code==407003980u) =>
                AnyDeadCode(407003980u)
                || (room.Monsters.Any(m=>m.BlocksRoom&&m.Code is not (407003980u or 407004030u))
                    && room.Monsters.Select((m,i)=>(m,i))
                        .All(row=>!row.m.BlocksRoom||row.m.Code is 407003980u or 407004030u||run.DeadActors.Contains(checked((ushort)(first+row.i))))),
            100003325u when room.X==def.BossX&&room.Y==def.BossY&&def.MazeIndex==0 =>
                AnyDeadCode(GaeBolgHerzMonsterCode),
            100003325u when room.X==def.BossX&&room.Y==def.BossY&&def.MazeIndex==1 =>
                AnyDeadCode(109015730u)||AnyDeadCode(109015736u),
            // 110CN 主线「黑暗中残留的不安」(Quest 3244, 暗精灵墓地 35, map 91436)：
            // Action/91436.act 在 Boss 65613 死亡时立刻触发过场 14621 切入 91437，
            // 未清完的 109015879 小怪无法再击杀，核心 Boss 65613 死亡即判定清房通关。
            35u when room.MapId==91436u => AnyDeadCode(65613u),
            _ => false
        };
    }

    // The base boss room of a 110CN story can contain blocking combat mobs and
    // one non-blocking scripted boss. The visual room clear and the terminal
    // boss death are independent facts; never treat an ordinary mob or NPC as
    // the terminal. Other boss layouts and independent movie layers are unchanged.
    public static ushort? MixedStoryTerminalActor(LocalDungeonState run,LocalDungeonRoom room)
    {
        if(run is not {Phase:LocalDungeonPhase.Ready,InCinematicLayer:false,InCinematicInterlude:false}
            ||run.Room!=room||run.Definition is not {Client110RelaxedStory:true} def
            ||room.X!=def.BossX||room.Y!=def.BossY
            ||room.Monsters.IsDefaultOrEmpty||!room.Monsters.Any(m=>m.BlocksRoom))return null;
        int index=-1;
        for(int i=0;i<room.Monsters.Length;i++)
        {
            if(room.Monsters[i].Type!=3)continue;
            if(index>=0||room.Monsters[i] is not {Dummy:true,BlocksRoom:false})return null;
            index=i;
        }
        return index<0?null:checked((ushort)(LocalDungeonNavigation.ActorBase(run with {Room=room})+index));
    }

    /// <summary>
    /// 战斗提交与战令防伪校验共用的副本通关判定，确保两侧绝不因规则漂移触发断线异常。
    /// </summary>
    public static bool IsDungeonClearedAfterRoomClear(
        LocalDungeonState before,
        LocalDungeonState next,
        LocalDungeonRoom room,
        bool roomCleared,
        bool cinematic,
        LocalCharacter? character=null,
        ILocalQuestCatalog? quests=null)
    {
        if(before.DungeonCleared||before.Definition is not {} definition)
            return false;
        if(!roomCleared)
        {
            return !cinematic&&before.ClearedRooms.Contains((room.X,room.Y))
                &&MixedStoryTerminalActor(before,room) is ushort terminal
                &&!before.DeadActors.Contains(terminal)&&next.DeadActors.Contains(terminal)
                &&RoomCleared(next,room)&&DungeonClearEvidence(next,room,cinematic:false)
                &&(character is null||quests is null||!LocalQuestsRules.HasPendingMonsterKillInRoom(character,quests,next,room));
        }
        bool preBakalAllDragonsCleared=definition.Id==100003219u
            &&next.ClearedRooms.Contains((2,1))
            &&next.ClearedRooms.Contains((5,3))
            &&next.ClearedRooms.Contains((2,5));
        return preBakalAllDragonsCleared
            ||(room.X==definition.BossX&&room.Y==definition.BossY
                &&(definition.Tournament is not null?LocalTournamentRules.Completed(next)
                    :DungeonClearEvidence(next,room,cinematic)));
    }
    // 通关用假 Boss：客户端不把它当 Boss、也不发 C117，其普通击杀收据就是通关事实
    // （如任务3352 疑惑之村53/maze2 map76387 的 75100）。
    public const uint DungeonClearFakeBossCode=75100;
    // 新副本的主线迷宫 Boss 房用“通关占位怪”收尾：Boss 房里带 [dummy][boss] 占位生成物，
    // 模板 Type 可能被标成 0 或 3（倒悬的瞭望台 190 map70355 的 75100 Type0、
    // 钢铁之臂 192 map70425 的 75100 Type3、能源熔炉 193 map70458 的 70218 Type3、
    // 光之舞会 194 map70528 的 70205 Type3 + 普通小怪）。客户端不把它们当 Boss、
    // 击杀后不发 C117；房间阻塞生成物全部死亡即副本通关，Host 用其中一条普通击杀
    // 收据合成 39 字节确认进结算。有真正 Type3 Boss 的房间（含真 Boss+dummy 混合房）
    // 不在此列，仍由客户端 C117 负责。
    public static bool DungeonClearPlaceholderRoom(LocalDungeonDefinition? definition,LocalDungeonRoom? room)
        =>definition is not null&&room is not null
            &&room.X==definition.BossX&&room.Y==definition.BossY
            &&room.Monsters.Length>0&&room.Monsters.Any(m=>m.BlocksRoom&&m.Dummy)
            &&room.Monsters.All(m=>!m.BlocksRoom||m.Type!=3||m.Dummy);
    // 110CN 实证无 Type3 Boss 的全清场通关房白名单：
    // - 贵族机要全部 12 张普通战斗格 (400001991..400002002，Boss 房 18~31 只 Type0 阻塞小怪)
    // - 代号：盖波加 F4 (100003325，Boss 房 1 只 Type0 阻塞怪)
    // 注：
    // - 均衡仲裁者 (100003305) 为原生 [hellparty] 天平深渊柱机制（Phase1 领主 + Phase2 109016039 掉落假人 Type3），
    //   不在此列，避免打完 20 只前置小怪就提前结算、导致三图天平柱空无一物。
    // - 巴卡尔攻坚战 5 张通路走廊图 (100003160..100003164) 在 PVF 均声明 [ignore default dungeon clear]，
    //   清完任意房间（含标记为 [boss map] 的 (1,0)/(0,1) 房）仅开门继续推进至跨格门，绝不置 DungeonCleared=true；
    //   100003165（最后一击）无 [ignore default dungeon clear]，Boss 房含原生 [boss] 109015394 (Type3)，走真 Boss 通关。
    public const uint ArbitratorDungeonId=100003305u;
    public const uint ArbitratorDropDummyCode=109016039u;
    public const uint GaeBolgF4DungeonId=100003325u;
    public const uint GaeBolgPhase1To2BossMapId=100008839u;
    public const uint GaeBolgPhase4BossMapId=100008824u;
    public const uint GaeBolgHerzMonsterCode=109015883u;
    public static bool IsGaeBolgPhase4Dungeon(LocalDungeonDefinition? definition)
        =>definition is {Id:GaeBolgF4DungeonId,MazeIndex:1};
    /// <summary>
    /// 代号：盖波加 F4 (100003325) 脚本自毁与战车载具击杀上报放行：
    /// 1) 1/2 阶段（Maze 0 map100008839）：赫兹 (109015883) 开局受 [HP LIMIT ON] 1 保护，击杀时由 e13_die_phase_01 / e14_die_phase_02
    ///    执行 [HP LIMIT OFF] + [DESTROY] 上报 owner=FFFF；
    /// 2) 3/4 阶段（Maze 1 map100008824）：赫兹 (109015883) 在 2Phase 末尾由 e15_die_phase_03 [DESTROY] 自毁上报 owner=FFFF；
    ///    Final_ClearDummy (109015736) 在检测到 109015730==0 后 100ms 通过 ACT [DESTROY] 自毁上报 owner=FFFF；
    ///    盖波加本体 (109015730) 在玩家驾驶战车击杀时会上报载具 ActorKey（非玩家 ID 也非 FFFF），或在四面脚本终结/同步清场时以 owner=FFFF 上报。
    /// 精确绑定副本/地图/模板码，按零奖励无归属移除放行并保持提交与回放校验完全一致。
    /// </summary>
    public static bool IsGaeBolgPhase4ScriptedKill(LocalDungeonDeathCommand report,LocalDungeonMonster monster,uint dungeonId,uint mapId)
        =>dungeonId==GaeBolgF4DungeonId
            &&(mapId==GaeBolgPhase4BossMapId&&monster.Code is 109015730u or 109015736u or GaeBolgHerzMonsterCode
                ||mapId==GaeBolgPhase1To2BossMapId&&monster.Code==GaeBolgHerzMonsterCode)
            &&!report.GmAuthorized&&BodyMatches(report);

    /// <summary>
    /// 贵族机要（原版 400001974..400002065）与贵族机要：暮色（100003315）脚本自毁上报放行：
    /// 1) 博尔特MX-3 隐藏主体 RealBoss（原版 400001974 map400005315 code 407003975 / 暮色 100003315 map100008790 code 109015863）
    ///    在分身承伤转伤后由脚本 [DESTROY] 自毁上报 owner=FFFF；
    /// 2) 任务格 DummyBoss / 列车机关 / 毒气灯（407003980/407004029/407004030/407003984/407004183..4185）
    ///    在完成机关或清完可见怪后由脚本自毁上报 owner=FFFF。
    /// 精确绑定副本/地图/模板码，保持提交与回放校验完全一致。
    /// </summary>
    public static bool IsNoblesseScriptedKill(LocalDungeonDeathCommand report,LocalDungeonMonster monster,uint dungeonId,uint mapId)
        =>!report.GmAuthorized&&BodyMatches(report)&&report.ReportedOwnerKey==ushort.MaxValue
            &&((dungeonId==400001974u&&mapId==400005315u&&monster.Code==407003975u)
                ||(dungeonId==100003315u&&mapId==100008790u&&monster.Code==109015863u)
                ||(dungeonId==400002005u&&mapId==100006199u&&monster.Code==407004029u)
                ||(dungeonId==400002011u&&(mapId==400005499u&&monster.Code==407003984u||mapId==400005500u&&monster.Code==407003980u))
                ||(dungeonId==400002065u&&mapId is 400005486u or 400005490u or 400005494u&&monster.Code is 407004183u or 407004184u or 407004185u)
                ||(dungeonId is 400002003u or 400002004u or 400002006u or 400002008u or 400002009u or 400002012u or 400002013u or 400002014u
                    &&monster.Code is 407003980u or 407004030u));
    public static bool IsBakalCorridorDungeon(LocalDungeonDefinition? definition)
        =>definition is {Id:>=100003160u and <=100003164u};
    public static bool IsArbitratorDropDummy(LocalDungeonDefinition? definition,LocalDungeonMonster monster)
        =>definition is {Id:ArbitratorDungeonId}&&monster is {Code:ArbitratorDropDummyCode,HellPhase:2,Type:3,Dummy:false,AiScriptIndex:null};
    public static bool IsArbitratorPillarCleanup(LocalDungeonState run,LocalDungeonRoom room,LocalDungeonMonster monster,LocalDungeonDeathCommand report)
        =>IsArbitratorDropDummy(run.Definition,monster)&&room.X==run.Definition!.BossX&&room.Y==run.Definition.BossY
            &&BodyMatches(report)&&report.ReportedOwnerKey==ushort.MaxValue&&report.CompleteBody[30]==0;
    public static bool AllClearNonBossRoom(LocalDungeonDefinition? definition,LocalDungeonRoom? room)
        =>definition is not null&&room is not null
            &&!IsBakalCorridorDungeon(definition)
            &&room.X==definition.BossX&&room.Y==definition.BossY
            &&(definition.Client110RelaxedStory
                ||definition.Id is (>=400001991u and <=400002002u) or 100003325u)
            &&(room.CinematicLayer is null||room.CinematicLayer.Monsters.All(m=>!m.BlocksRoom))
            &&!LocalWeiyangStory.Layer(definition,room)
            &&room.Monsters.Length>0
            &&room.Monsters.Any(m=>m.BlocksRoom)
            &&room.Monsters.All(m=>!m.BlocksRoom||m.Type!=3);
    // 单只 Type0 脚本标记 Boss 房白名单：只有核对过的副本/地图与模板码才按"阻塞全灭即通关"
    // 处理。新增副本必须在这里显式登记，避免把普通 Type0 房判成通关。
    public static bool MarkerRoomClear(LocalDungeonDefinition definition,LocalDungeonRoom room,Func<int,bool> dead)
    {
        bool known=(definition.Id,room.MapId) switch
        {
            (5109,312116)=>room.Monsters.Any(m=>m.Code==74669),
            _=>false
        };
        return known&&room.Monsters.Length>0&&room.Monsters.All(m=>m.Type!=3)
            &&room.Monsters.Select((m,i)=>(m,i)).All(row=>!row.m.BlocksRoom||dead(row.i));
    }
    // 通往结算的通关依据。除真实 Type3 Boss 死亡外还有两种剧本形状：
    // 1) 剧情清图 Boss 房没有任何 Type3 生成物（如任务3343 map76317 只有 Type0
    //    脚本对象），结束电影销毁后客户端完成 [clear map] —— 电影销毁本身已由
    //    冻结规则证明任务与收据，允许它作为副本清空依据；
    // 2) 通关用假 Boss 75100 独自占据 Boss 房，全部生成行都有普通击杀收据。
    // 遗忘之森(7157) 的 Boss 房是一整间脚本场：基座 70192 有 4 只 Type0 脚本怪，剧情层
    // 70350 只有一个清场条件被动对象 69292。四只全死且其中一只带 DungeonCleared 收据
    // 才算通关；客户端不会为这间房发普通 Boss 的 C117。
    public static bool ForgottenForestRoom(LocalDungeonDefinition? definition,LocalDungeonRoom room)
        =>definition is {Id:7157,MazeIndex:0,BossX:6,BossY:0}&&definition.QuestConnections.SetEquals([3449])
            &&room is {X:6,Y:0,MapId:70192,MapAliases:var aliases}&&aliases.IsEmpty
            &&room.Monsters.Select(m=>m.Code).SequenceEqual(new uint[]{61251,61254,61253,61252})
            &&room.Monsters.All(m=>m is {Type:0,Dummy:false,BlocksRoom:true,AiScriptIndex:null})
            &&room.CinematicLayer is {X:6,Y:0,MapId:70350} layer&&layer.Monsters.IsEmpty&&layer.Companions.IsEmpty
            &&layer.PassiveObjectCodes.Count(code=>code==69292)==1;
    public static ushort? ForgottenForestClearVictim(LocalAccountSnapshot account,LocalAssetsSnapshot assets,LocalDungeonState run)
    {
        if(run is not {InCinematicLayer:true,DungeonCleared:true,Room:{} room,Definition:{} definition}
            ||!ForgottenForestRoom(definition,room)||!run.InitializedLayers.Contains((6,0)))return null;
        ushort first=LocalDungeonNavigation.ActorBase(run with {Room=room});ushort? victim=null;
        for(int i=0;i<room.Monsters.Length;i++)
        {
            ushort actor=checked((ushort)(first+i));
            if(!run.DeadActors.Contains(actor))return null;
            if(!LocalDungeonCombatRules.ReadCommittedDeath(account,assets,run,room,actor).DungeonCleared)continue;
            if(victim is not null)return null;
            victim=actor;
        }
        return victim;
    }
    // Some movie layers load a Type0 copy of the base terminal (e.g. Scream
    // Cavern). Only a completed return to this room and the committed base
    // terminal death qualify; an independent battle layer with a Type3 never does.
    private static bool ReturnedFromMixedStoryMovie(LocalDungeonState run,LocalDungeonRoom room,LocalDungeonRoom layer)
    {
        if(run.TransitionMode!=2||!run.InitializedLayers.Contains((room.X,room.Y))
            ||!room.ExtraCinematicLayers.IsDefaultOrEmpty||room.CinematicInterlude is not null
            ||layer.Monsters.Any(m=>m.Type==3)
            ||MixedStoryTerminalActor(run,room) is not ushort terminal
            ||!run.DeadActors.Contains(terminal))return false;
        int index=terminal-LocalDungeonNavigation.ActorBase(run with {Room=room});
        uint code=room.Monsters[index].Code;
        return layer.Monsters.Any(m=>m.Code==code&&m.Type==0);
    }
    public static bool DungeonClearEvidence(LocalDungeonState next,LocalDungeonRoom room,bool cinematic)
    {
        if(next.Definition?.EvildomClearCondition is {} objective)return objective.Satisfied(next);
        if(LocalWisdomStory.OculusSequence(next.Definition,room)||LocalWisdomStory.OculusFinale(next.Definition,room))return false;
        if(LocalWisdomStory.LotusMirrorSequence(next.Definition,room))
        {
            ushort lotusFirst=LocalDungeonNavigation.ActorBase(next with {Room=room});
            return !next.InCinematicLayer&&room.Monsters.Select((m,i)=>(m,i))
                .Any(row=>row.m.Type==3&&row.m.BlocksRoom&&next.DeadActors.Contains(checked((ushort)(lotusFirst+row.i))));
        }
        if(LocalSkyTowerFinaleStory.Layer(next.Definition,room))return false;
        if(next.InCinematicInterlude&&next.Room is {} birdieBase&&LocalWisdomStory.SolidarisBirdieSequence(next.Definition,birdieBase))return false;
        // 110CN 剧情本（如白云灯塔 100003344、白云溪谷 100003347、索利达里斯 100003384 等）：
        // 底座 Boss 房含过场 [cinematic][dummy][boss]（如 75099/109015750），而真正战斗怪/Boss
        // 位于同坐标 layered 层（layer.Monsters.Any(m => m.BlocksRoom)）。在未切入 layered 层前
        // (!next.InCinematicLayer)，底座清怪或过场 dummy 销毁绝不能提前判定通关进结算。
        if(!next.InCinematicLayer&&next.Definition is {Client110RelaxedStory:true}
            &&LocalWisdomStory.Layer(next.Definition,room)
            &&room.CinematicLayer is {} combatLayer&&combatLayer.Monsters.Any(m=>m.BlocksRoom)
            &&!ReturnedFromMixedStoryMovie(next,room,combatLayer))
            return false;
        // 智慧剧情(12176, dungeon 100000197) 的基础房清空不算通关：只有剧情层里
        // Type3 终端(107002770)被击杀才写入 DungeonCleared（上游 PR#166 语义）。
        if(next.Definition is {Id:100000197})
        {
            ushort storyFirst=LocalDungeonNavigation.SceneActorBase(next);
            return room.Monsters.Select((m,i)=>(m,i)).Any(row=>row.m.Type==3
                &&next.DeadActors.Contains(checked((ushort)(storyFirst+row.i))));
        }
        ushort first=LocalDungeonNavigation.ActorBase(next with {Room=room});
        bool dead(int index)=>next.DeadActors.Contains(checked((ushort)(first+index)));
        // Some proven ending rooms (7996) contain ordinary hostile actors but
        // no native Type3 boss. Their complete base clear owns the ending;
        // movie scenery must not become a second unfinishable boss fight.
        if(LocalDungeonCinematicClear.Mapped(room)&&RoomCleared(next,room))return true;
        if(room.Monsters.Select((m,i)=>(m,i)).Any(row=>row.m.Type==3&&dead(row.i)))return true;
        if(ForgottenForestRoom(next.Definition,room))return room.Monsters.Select((m,i)=>(m,i)).All(row=>dead(row.i));
        if(cinematic&&room.Monsters.All(m=>m.Type!=3))return true;
        // 单只 Type0 脚本标记 Boss 房（诞生之圣所 5109 map312116 的 74669）作为通关触发：
        // 只放行明确核对过的副本/地图，普通 Type0 房不能靠"阻塞生成物全灭"蒙混通关
        // （评审意见；负例见 DungeonClearEvidenceRules）。
        if(next.Definition is {} markerDefinition&&room.X==markerDefinition.BossX&&room.Y==markerDefinition.BossY
            &&MarkerRoomClear(markerDefinition,room,dead))return true;
        // 110CN 多部件/屏幕外分身核心 Boss 击杀通关（贵族机要博尔特MX-3/破坏之王后/任务格 & 盖波加 F4 4阶段）。
        if(Client110CoreBossCleared(next,room))
            return true;
        // 110CN 实证全阻塞普通怪清场 Boss 房（贵族机要 12 张普通格 / 均衡仲裁者 / 盖波加 F4）。
        if(AllClearNonBossRoom(next.Definition,room))
            return room.Monsters.Select((m,i)=>(m,i)).All(row=>!row.m.BlocksRoom||dead(row.i));
        // 通关占位怪 Boss 房：阻塞生成物全是 dummy 占位怪（Type0 或 Type3）。
        if(DungeonClearPlaceholderRoom(next.Definition,room))
            return room.Monsters.Select((m,i)=>(m,i)).All(row=>!row.m.BlocksRoom||dead(row.i));
        return room.Monsters.Length>0&&room.Monsters.All(m=>m.Type!=3)
            &&room.Monsters.Any(m=>m.Code==DungeonClearFakeBossCode)
            &&room.Monsters.Select((m,i)=>(m,i)).All(row=>dead(row.i));
    }
    public static ImmutableArray<uint> RoomMaps(LocalDungeonRoom room)
        =>(LocalDungeonCinematicClear.Mapped(room)?room.MapAliases.Append(room.CinematicClear!.MapId):room.MapAliases)
            .Prepend(room.MapId).Distinct().Order().ToImmutableArray();
    public static string DeathKey(LocalDungeonState run,LocalDungeonRoom room,ushort actor)=>$"dungeon-death:{run.RunId:N}:{run.Definition!.MazeIndex}:{room.X}:{room.Y}:{actor}";
    public static string RoomKey(LocalDungeonState run,LocalDungeonRoom room)=>$"dungeon-room-clear:{run.RunId:N}:{run.Definition!.MazeIndex}:{room.X}:{room.Y}";
    public static LocalCharacter AdvanceRoom(LocalCharacter character,LocalAssetsSnapshot assets,LocalDungeonState run,
        LocalDungeonRoom room,ILocalQuestCatalog quests)
    {
        foreach(uint map in RoomMaps(room))character=LocalQuestsRules.AdvanceDungeon(character,assets,
            new(RoomKey(run,room)+":"+map,checked((int)run.Definition!.Id),LocalQuestDungeonEventKind.RoomCleared,MapId:map,Difficulty:run.Definition.Difficulty),quests);
        // 结尾电影舞台层地图也算清图事实：中央竞技场 quest6305 的 [clear map] 目标就是
        // 电影层 655508（客户端在结算后不会真正进入层，但原生清图目标按层地图记）。
        // 智慧剧情(12176)及含真实阻塞怪的战斗层例外；110CN 剧情本（如次元回廊 100003271 失落的天空 21057）
        // 的层地图 100008502 仅含非阻塞过场演员，基座清场即触发 AllClearNonBossRoom 结算，须在此推进层地图清图。
        if(room.CinematicLayer is {} layer&&!LocalAventusStory.Layer(run.Definition,room)
            &&(!LocalWisdomStory.Layer(run.Definition,room)||layer.Monsters.All(m=>!m.BlocksRoom))
            &&!LocalWeiyangStory.Layer(run.Definition,room)
            &&!LocalStormLaneStory.Layer(run.Definition,room)&&!LocalSkyTowerOpeningStory.Layer(run.Definition,room)&&!LocalSkyTowerFinaleStory.Layer(run.Definition,room)
            &&!(run.Definition is {Client110RelaxedStory:true} story&&LocalDungeonNavigation.SkyTowerCombatLayer(story,room) is not null))
            character=LocalQuestsRules.AdvanceDungeon(character,assets,
                new(RoomKey(run,room)+":"+layer.MapId,checked((int)run.Definition!.Id),LocalQuestDungeonEventKind.RoomCleared,MapId:layer.MapId,Difficulty:run.Definition.Difficulty),quests);
        if(!room.ExtraCinematicLayers.IsDefaultOrEmpty)
            foreach(var extraLayer in room.ExtraCinematicLayers.Where(extra=>
                !LocalDungeonCinematicClear.EndingOwnedByBattleLayer(run.Definition!,room,extra.MapId)))
                character=LocalQuestsRules.AdvanceDungeon(character,assets,
                    new(RoomKey(run,room)+":"+extraLayer.MapId,checked((int)run.Definition!.Id),LocalQuestDungeonEventKind.RoomCleared,MapId:extraLayer.MapId,Difficulty:run.Definition.Difficulty),quests);
        return character;
    }
    public static bool BodyMatches(LocalDungeonDeathCommand command)
    {
        var body=command.CompleteBody;
        return !body.IsDefault&&body.Length>=74&&body.Length==74+14*body[30]
            &&BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan())==command.ActorKey
            &&BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan()[4..])==command.ReportedOwnerKey;
    }
    public static string Input(LocalAccountSnapshot account,LocalDungeonState run,LocalDungeonRoom room,
        ushort actor,LocalDungeonMonster monster,LocalDungeonDeathCommand report,string experienceHash,uint award,
        ushort cleanupBossActor=0,LocalScriptTerminalProof? scriptTerminal=null,bool unattributedDeath=false,LocalDungeonSummonKill? summoned=null,
        LocalStormLaneCleanupProof? stormCleanup=null)=>JsonSerializer.Serialize(
            new LocalDungeonDeathReceiptInput(report.GmAuthorized?GmSource:Source,report.EvildomParty is not null?LocalEvildomWarCombatWitness.Version:stormCleanup is not null?LocalStormLaneRules.SourceVersion(stormCleanup):summoned is not null?LocalDungeonSummonRules.Version:scriptTerminal is not null?LocalDungeonScriptTerminal.SourceVersion(scriptTerminal):unattributedDeath?UnattributedVersion:ReportVersion(run,report,cleanupBossActor),account.Account,run.FactOwner,run.FactEpoch,account.Selected!.Id,
                run.RunId,run.Definition!.Id,run.Definition.MazeIndex,room.X,room.Y,room.MapId,RoomMaps(room),actor,
                monster.Code,monster.Level,monster.Type,monster.BlocksRoom,run.Definition.ResourceHash,
                run.Definition.ExperienceMultiplier,run.RewardLevel,experienceHash,award,report.GmAuthorized?(byte)0:(byte)1,report.GmAuthorized?(ushort)0:(ushort)39,
                Convert.ToBase64String(report.CompleteBody.AsSpan())){EvildomParty=report.EvildomParty,CleanupBossActor=cleanupBossActor,
                    CompanionActor=report.GmAuthorized||unattributedDeath||cleanupBossActor!=0||scriptTerminal is not null||summoned is not null||stormCleanup is not null?(ushort)0:ReportedCompanion(run,report),AiScriptIndex=monster.AiScriptIndex,Dummy=monster.Dummy,ScriptTerminal=scriptTerminal,SummonedActor=summoned,StormCleanup=stormCleanup,
                    WeiyangAltar=run.WeiyangEntry is null?null:run.WeiyangAltarObservations.GetValueOrDefault(actor)});
    private static string ReportVersion(LocalDungeonState run,LocalDungeonDeathCommand report,ushort cleanupBossActor)=>
        report.GmAuthorized?GmVersion:cleanupBossActor!=0?BossCleanupVersion:ReportedCompanion(run,report)!=0?CompanionVersion:Version;
    // The native statistics identify a participant, not necessarily the final killer.
    // This explicit local policy credits an otherwise unowned death only when the
    // report names an explicitly supported actor generated in this run's loaded rooms.
    public static bool HasCompanionParticipation(LocalDungeonDeathCommand report,ushort actor)=>
        HasCompanionParticipation(report,actor,0xF111)||HasCompanionParticipation(report,actor,0x0211);
    private static bool HasCompanionParticipation(LocalDungeonDeathCommand report,ushort actor,ushort nativeType)
    {
        if(report.GmAuthorized||actor is <402 or ushort.MaxValue||report.ReportedOwnerKey!=ushort.MaxValue||!BodyMatches(report))return false;
        var body=report.CompleteBody.AsSpan();
        for(int i=0;i<body[30];i++)
        {
            var row=body.Slice(31+14*i,14);
            if(BinaryPrimitives.ReadUInt16LittleEndian(row)==nativeType&&BinaryPrimitives.ReadUInt16LittleEndian(row[2..])==actor
                &&BinaryPrimitives.ReadUInt64LittleEndian(row[4..])>0&&BinaryPrimitives.ReadUInt16LittleEndian(row[12..])>0)return true;
        }
        return false;
    }
    public static ushort ReportedCompanion(LocalDungeonState run,LocalDungeonDeathCommand report)
    {
        if(run.RunId==Guid.Empty||run.Definition is not {} definition||report.ReportedOwnerKey!=ushort.MaxValue||!BodyMatches(report))return 0;
        foreach(var apc in run.GmApcs)
            if(apc.Faction==LocalGmApcFaction.Friendly&&LocalGmApcRules.InRoom(apc,run)
                &&HasCompanionParticipation(report,apc.Actor,0xF111))return apc.Actor;
        foreach(var origin in LocalDungeonNavigation.OrderedRooms(definition))
        {
            if(!run.InitializedRooms.Contains((origin.X,origin.Y)))continue;
            ushort first=LocalDungeonNavigation.ActorBase(run with {Room=origin});
            for(int i=0;i<origin.Companions.Length;i++)
            {
                if(origin.Companions[i] is not {Type:5,Level:>0} companion
                    ||!companion.CreditsPlayerKills&&(companion.Code,companion.ScriptIndex) is not ((65006,0) or (2012,0 or 1) or (6114,0) or (1521,0)))continue;
                if(companion.Code==1521&&(definition.Id!=7123||origin.MapId!=53546))continue;
                ushort actor=checked((ushort)(first+origin.Monsters.Length+i));
                // I-0078 dungeon81 Ghent east gate: a native [character] companion that credits
                // player kills reports its participation with class 0x0111 instead of 0xF111.
                // Only companions already declared CreditsPlayerKills accept that class, so
                // summoned APCs and ordinary rows keep the 0xF111 requirement.
                if(HasCompanionParticipation(report,actor,0xF111)
                    ||companion.CreditsPlayerKills&&HasCompanionParticipation(report,actor,0x0111))return actor;
            }
        }
        // Preserve the existing APC selection order for permanent mixed reports.
        // Map [monster team]=0 freezes BlocksRoom=false. These friendly monster
        // actors can follow across rooms and report native 0211.
        foreach(var origin in LocalDungeonNavigation.OrderedRooms(definition))
        {
            if(!run.InitializedRooms.Contains((origin.X,origin.Y)))continue;
            ushort first=LocalDungeonNavigation.ActorBase(run with {Room=origin});
            for(int i=0;i<origin.Monsters.Length;i++)
            {
                if(origin.Monsters[i] is not {BlocksRoom:false,Type:<3,Dummy:false,AiScriptIndex:null})continue;
                ushort actor=checked((ushort)(first+i));
                if(actor!=report.ActorKey&&HasCompanionParticipation(report,actor,0x0211))return actor;
            }
        }
        return 0;
    }
    public static bool IsBossCleanupReport(LocalDungeonDeathCommand report,LocalDungeonMonster monster)=>
        BodyMatches(report)&&report.ReportedOwnerKey==ushort.MaxValue&&report.CompleteBody[30]==0&&(monster.Type<3||monster.Dummy);
    // dungeon164 树精繁殖地 boss room map91638: the Flare-worm adds 61601/61603 are
    // removed by the native boss script with a zero-row reason7 report (owner=FFFF)
    // while the Type3 木本植物 boss dies normally. Without binding these cleanup
    // rows the blocking room never clears and settlement stays pending.
    public static bool TreantBreedingRoom(LocalDungeonRoom room)=>room is {MapId:91638,Monsters.Length:8}
        &&room.Monsters.Select(m=>m.Code).SequenceEqual(new uint[]{107000183,61601,61601,61601,61601,61604,63395,61603})
        &&room.Monsters[0] is {Type:3,Dummy:false};
    public static bool IsTreantBreedingCleanup(LocalDungeonRoom room,int index,uint dungeonId)
        =>dungeonId==164&&TreantBreedingRoom(room)&&index is >0 and <8
            &&room.Monsters[index] is {Type:0,Dummy:false,AiScriptIndex:null};
    public static bool IsTreantBreedingRemoval(LocalDungeonDeathCommand report)
        =>BodyMatches(report)&&report.ReportedOwnerKey==ushort.MaxValue&&report.CompleteBody.Length==74
            &&report.CompleteBody[30]==0&&report.CompleteBody[68]==7;
    // 追击歼灭战(85) map92426 房间(0,1) 的 4 个「逃跑的士兵」(65682)：开战后由 AI 脚本
    // 逃出场，客户端以零行 owner=FFFF reason6（撤离，不是电影销毁 reason7）上报脚本移除。
    // 它们不是可击杀单位，只把对应生成行记为移除，房间才能清理开门。
    public static bool IsCounterAttackFleeCleanup(LocalDungeonRoom room,int index,uint dungeonId)
        =>dungeonId==85&&room is {X:0,Y:1,MapId:92426}
            &&index>=0&&index<room.Monsters.Length
            &&room.Monsters[index] is {Code:65682,Type:0,Dummy:false,AiScriptIndex:null};
    // 雾都赫伊斯(92)的Boss房会在结尾电影里销毁Type3的登场Boss(范·弗拉丁107000145/
    // 暴走族107000147)：客户端报零行 owner=FFFF reason7。房间内真正的战斗Boss
    // (派普·乔56033等)必须先有正常死亡收据，CommittedCleanupBoss 会校验这一点；
    // 这里只放行这两张已冻结Boss地图里的电影销毁行，其它Type3仍要求正常死亡。
    public static bool IsHazeCityEndingMovieBoss(LocalDungeonRoom room,int index,uint dungeonId)
        =>dungeonId==92&&room.MapId is 91247 or 91277&&index>=0&&index<room.Monsters.Length
            &&room.Monsters[index] is {Type:3,Dummy:false,AiScriptIndex:null,Code:107000145 or 107000147}
            &&room.Monsters.Any(value=>value.Type>=3&&!value.Dummy&&value.Code is not (107000145 or 107000147));
    // 城主宫殿(3190) map57979 有三个同代码 63525 的 Boss，ACT 用计数触发器在结尾
    // 电影里逐个销毁；实测第三个只报零行 owner=FFFF reason7，而它的两个同代码
    // 兄弟已正常死亡。这里只放行这张地图上的 63525，且房内必须确有多只非 dummy
    // Type3 —— CommittedCleanupBoss 仍会强制其余 Boss 持有更早的死亡收据。
    public static bool IsPalaceOfLoadEndingBoss(LocalDungeonRoom room,int index,uint dungeonId)
        =>dungeonId==3190&&room.MapId==57979&&index>=0&&index<room.Monsters.Length
            &&room.Monsters[index] is {Code:63525,Type:3,Dummy:false}
            &&room.Monsters.Count(m=>m.Type==3&&!m.Dummy)>1;
    // 城主宫殿主线分支「光之城主」：副本15 迷宫5、任务3190、Boss 房 map57979。
    // PVF 冻结 15 只生成行，idx4/idx9/idx11 是三只同代码 63525 的真实 Type3 Boss，
    // idx10 是 dummy 63821。前两只由玩家正常击杀并留下更早的死亡收据，结尾电影用
    // 计数触发器销毁第三只，客户端只报零行 owner=FFFF reason7 的完整 C39。
    // 既有 IsPalaceOfLoadEndingBoss 绑定 dungeonId==3190（那是任务号，不是副本号），
    // 而主线分支 definition.Id==15，规则从不命中：第三只 Boss 落在归属校验被拒，
    // 其余 dummy/普通怪的 cleanup 永远等「已提交 Boss」，C117 结算停在 pending。
    // 这里按副本/迷宫/任务/Boss房坐标/整房生成序列逐项精确绑定；CommittedCleanupBoss
    // 仍强制另外两只 63525 持有更早的正式死亡收据，伪造报文无法绕过 Boss 清理保护。
    // 57979 没有 CinematicDestroys（不像 57926 可复用 Rule(room,index) 的剧情终端冻结
    // 绑定），因此以 PVF 冻结的 15 行生成序列作为等价的冻结依据：任何一行被替换、
    // 增删、改动 type/dummy 或挂上 AIC，都不再认作这间 Boss 房。
    private static readonly (uint Code,byte Type,bool Dummy)[] CityLordBossRoomSpawns=
    [
        (700,0,false),(700,0,false),(700,0,false),(701,0,false),(63525,3,false),
        (701,0,false),(700,0,false),(700,0,false),(700,0,false),(63525,3,false),
        (63821,3,true),(63525,3,false),(65485,0,false),(65488,0,false),(65512,0,false)
    ];
    public static bool IsCityLordFrozenBossRoom(LocalDungeonRoom room)
    {
        if(room is not {X:1,Y:0,MapId:57979}||room.Monsters.Length!=CityLordBossRoomSpawns.Length
            ||!room.CinematicDestroys.IsEmpty)return false;
        for(int i=0;i<CityLordBossRoomSpawns.Length;i++)
        {
            var monster=room.Monsters[i];var spawn=CityLordBossRoomSpawns[i];
            if(monster.Code!=spawn.Code||monster.Type!=spawn.Type||monster.Dummy!=spawn.Dummy
                ||monster.AiScriptIndex is not null)return false;
        }
        return true;
    }
    private static readonly int[] CityLordBossIndices=[4,9,11];
    // 光之城主(副本15 迷宫5 任务3190) Boss 房 map57979：ACT 结尾电影只 DESTROY
    // idx4/9/10/11/12，其余 8 只普通小怪客户端不会上报死亡。原生 ClearMap 流程在
    // 三只 63525 Boss 全部倒下时即确认通关，剩余小怪随通关动画由客户端自行移除；
    // 旧规则要求 13 只阻塞怪全部持有死亡收据，导致玩家必须把小怪逐只打完，通关/
    // 剧情动画被压到最后一只小怪死后才播（实测 run 7be44c99 / b2e575bb）。
    // 这里只认 #174 冻结的整房生成序列与副本定义，且三只 Boss 必须都已提交死亡；
    // 别的副本、房间、资源漂移或只死一两只 Boss，仍按原「阻塞怪全灭」判定。
    public static bool CityLordBossesDefeated(LocalDungeonState run,LocalDungeonRoom room)
    {
        if(run.Definition is not {Id:15,MazeIndex:5,BossX:1,BossY:0} definition
            ||!definition.QuestConnections.Contains((ushort)3190)
            ||room.X!=definition.BossX||room.Y!=definition.BossY||!IsCityLordFrozenBossRoom(room))return false;
        ushort first=LocalDungeonNavigation.ActorBase(run with {Room=room});
        foreach(int index in CityLordBossIndices)
            if(room.Monsters[index] is not {Code:63525,Type:3,Dummy:false,AiScriptIndex:null}
                ||!run.DeadActors.Contains(checked((ushort)(first+index))))return false;
        return true;
    }
    // 通关 COMMIT 同批以空掉落 N38 同步清除的普通小怪没有独立死亡收据，任务 3190
    // 的完成对话/领奖若仍按通用规则逐只 ReadCommittedDeath，会抛
    // "A committed spawn death receipt is missing"（错误7），客户端显示领取失败。
    // 这里不伪造任何收据：只在 CityLordBossesDefeated 精确绑定成立时，改用三只
    // 63525 的真实永久收据，并要求其中一份已提交 RoomCleared 清房事实。别的副本、
    // 房间、资源漂移或缺失任一 Boss 收据，都回落到原来的逐只通用校验。
    public static bool CityLordCommittedBossRoomClear(LocalAccountSnapshot account,LocalAssetsSnapshot assets,
        LocalDungeonState run,LocalDungeonRoom room)
    {
        if(!CityLordBossesDefeated(run,room))return false;
        ushort first=LocalDungeonNavigation.ActorBase(run with {Room=room});
        bool cleared=false;
        foreach(int index in CityLordBossIndices)
            cleared|=ReadCommittedDeath(account,assets,run,room,checked((ushort)(first+index))).RoomCleared;
        return cleared;
    }
    // 剧本/常规 Boss 房在 Boss 提交 RoomCleared + DungeonCleared 永久死亡收据后，
    // 同房剩余小怪随通关清场不再产生独立死亡收据（如黑暗都市 291100308 maze6 任务 5967）。
    // 这里要求当前为已通关副本的 Boss 房、存在非 Dummy Type>=3 Boss 且所有此类 Boss 均持有
    // 经 ReadCommittedDeath 校验的永久死亡收据，其中至少一份提交了 RoomCleared && DungeonCleared。
    public static bool CommittedBossClearRoom(LocalAccountSnapshot account,LocalAssetsSnapshot assets,
        LocalDungeonState run,LocalDungeonRoom room)
    {
        if(!run.DungeonCleared||run.Definition is not {} definition||room.X!=definition.BossX||room.Y!=definition.BossY)return false;
        ushort first=LocalDungeonNavigation.ActorBase(run with {Room=room});
        bool hasBoss=false,cleared=false;
        for(int i=0;i<room.Monsters.Length;i++)
        {
            if(room.Monsters[i] is not {Type:>=3,Dummy:false})continue;
            hasBoss=true;
            ushort actor=checked((ushort)(first+i));
            if(!run.DeadActors.Contains(actor))return false;
            var committed=ReadCommittedDeath(account,assets,run,room,actor);
            if(committed.RoomCleared&&committed.DungeonCleared)cleared=true;
        }
        return hasBoss&&cleared;
    }
    public static bool IsCityLordEndingBoss(LocalDungeonDeathCommand report,LocalDungeonRoom room,int index,LocalDungeonDefinition definition)
        =>definition.Id==15&&definition.MazeIndex==5&&definition.BossX==1&&definition.BossY==0
            &&definition.QuestConnections.Contains((ushort)3190)
            &&IsCityLordFrozenBossRoom(room)&&index==11
            &&room.Monsters[index] is {Code:63525,Type:3,Dummy:false,AiScriptIndex:null}
            &&room.Monsters.Count(m=>m is {Code:63525,Type:3,Dummy:false})==3
            &&room.Monsters[10] is {Code:63821,Type:3,Dummy:true}
            &&BodyMatches(report)&&report.ReportedOwnerKey==ushort.MaxValue&&report.CompleteBody.Length==74
            &&report.CompleteBody[30]==0&&report.CompleteBody[68]==7;
    // 机械王座(5114) 4862/map312205：一阶段卢克 74637(Type3 fixed boss) 在转阶段时由
    // ACT 直接消失，客户端报零行 owner=FFFF reason5；必须记为已移除，否则后续 dummy
    // 70216 的电影销毁依赖「每个 Boss 都有更早死亡」永远不成立，房间清不掉（I-0129）。
    public static bool IsTransformedBossRemoval(LocalDungeonDeathCommand report,uint monsterCode,uint dungeonId)
        =>dungeonId==5114&&monsterCode==74637
            &&BodyMatches(report)&&report.ReportedOwnerKey==ushort.MaxValue&&report.CompleteBody.Length==74
            &&report.CompleteBody[30]==0&&report.CompleteBody[68]==5;
    // 恐怖的栖息地(312) 的 Type3 Boss 由 ACT 剧情直接 SET HP 0 击杀（不是电影销毁，
    // 房内也没有第二个真实战斗 Boss 可作依赖）：客户端只报零行 owner=FFFF reason7，
    // 且会每 5 秒重试。这里只放行副本 312 的 Type3 生成行（实测 maze2 map76928 的
    // 74653），作为零奖励/零经验的 unattributed 死亡收据，让房间通关并进入 C117 结算。
    // I-0135：皇家娱乐(291100317) maze6 Boss 房 map59860 的 70216(Type3) 同样报零行 owner=FFFF reason7，同规则放行。
    // I-0133：黑暗都市(291100308) maze3 的 Boss 房 map59593 同样只报零行 owner=FFFF
    // reason7（107002763，房内唯一 Type3），任务5962 是 ClearMap 59593，按同规则放行。
    public static bool IsScriptedBossDeath(LocalDungeonDeathCommand report,byte monsterType,uint dungeonId)
        =>dungeonId is 312 or 291100308 or 291100317&&monsterType>=3
            &&BodyMatches(report)&&report.ReportedOwnerKey==ushort.MaxValue&&report.CompleteBody.Length==74
            &&report.CompleteBody[30]==0&&report.CompleteBody[68]==7;
    // 混沌王座(100002481)最终Boss 109013171在剧情终结时只报零行owner=FFFF reason7。
    // 同房还有另一只真实战斗Boss，因此仅绑定其地图和生成代码，不放宽其它Boss。
    public static bool IsChaosThroneBossDeath(LocalDungeonDeathCommand report,LocalDungeonRoom room,int index,uint dungeonId)
        =>dungeonId==100002481&&room.MapId==100003308&&index>=0&&index<room.Monsters.Length
            &&room.Monsters[index] is {Code:109013171,Type:3,Dummy:false,AiScriptIndex:null}
            &&BodyMatches(report)&&report.ReportedOwnerKey==ushort.MaxValue&&report.CompleteBody.Length==74
            &&report.CompleteBody[30]==0&&report.CompleteBody[68]==7;
    // 结尾电影销毁的 Type3 Boss 只认零行 owner=FFFF reason7 这一种原生形状，
    // 普通击杀（有统计行或玩家归属）不得借用这条清理路径。
    // definition 只用于需要「副本/迷宫/任务/整房生成序列」级精度的绑定（城主宫殿主线分支）；
    // 传 null 时保持原有按 dungeonId 判定的行为，既有 92/3190 合成用例不受影响。
    // 副本15 的生产路径（definition.Id==15）禁止回落到 IsPalaceOfLoadEndingBoss —— 那条
    // 旧规则只认 dungeonId==3190 且只数「房内非 dummy Type3 多于一只」，正是把任务号
    // 误当副本号的粗放绑定；不封住它，用 3190 调用时同一间 57979 仍会被整房放行。
    public static bool IsCinematicBossCleanup(LocalDungeonDeathCommand report,LocalDungeonRoom room,int index,uint dungeonId,LocalDungeonDefinition? definition=null)
        =>BodyMatches(report)&&report.ReportedOwnerKey==ushort.MaxValue&&report.CompleteBody.Length==74
            &&report.CompleteBody[30]==0&&report.CompleteBody[68]==7
            &&(IsHazeCityEndingMovieBoss(room,index,dungeonId)
                ||(definition is null||definition.Id!=15)&&IsPalaceOfLoadEndingBoss(room,index,dungeonId)
                ||definition is not null&&IsCityLordEndingBoss(report,room,index,definition));
    // 本地兼容策略：这些怪物模板会投掷会自伤的手雷/爆炸物
    // （1082 = Statue，投掷 PassiveObject Grenade），以及 110 级高编号副本/主线副本中
    // 被自身爆炸/场景机关波及无玩家归属的非领主普通小怪（Type<3, !Dummy）。
    public static bool AllowsSelfInflictedDeath(LocalDungeonMonster monster,LocalDungeonDefinition? definition=null)
        =>monster.Code==1082
            ||(definition is {Id:>=100_000_000} or {Client110RelaxedStory:true})&&monster is {Type:<3,Dummy:false};
    public static bool SameDeferredReportShape(ReadOnlySpan<byte> frozen,ReadOnlySpan<byte> candidate)
    {
        if(frozen.SequenceEqual(candidate))return true;
        if(frozen.Length<74||frozen.Length!=candidate.Length)return false;
        int rows=frozen[30];
        if(candidate[30]!=rows||74+14*rows!=frozen.Length)return false;
        if(!frozen[..6].SequenceEqual(candidate[..6])||frozen[68+14*rows]!=candidate[68+14*rows])return false;
        for(int i=0;i<rows;i++)
        {
            int offset=31+14*i;
            if(!frozen.Slice(offset,4).SequenceEqual(candidate.Slice(offset,4)))return false;
        }
        return true;
    }
    public static bool SelfParticipantDeath(LocalDungeonDeathCommand report)
    {
        if(!BodyMatches(report)||report.ReportedOwnerKey!=ushort.MaxValue)return false;
        var body=report.CompleteBody.AsSpan();int rows=body[30];
        if(rows<1)return false;
        for(int i=0;i<rows;i++)
            if(BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(33+14*i,2))!=report.ActorKey)return false;
        return true;
    }
    // Native 03CE2ACE keeps FFFF when no associated attacker exists; it is
    // independent of the reason byte written at 03CE33F9. Observed ordinary
    // room reports have reason0, not cinematic DESTROY reason7. Accept the
    // death only under the existing local delegation policy; no kill credit.
    // 新根特剧情副本里跟随玩家的剧情同伴/演员由 ACT 在过场中销毁时，客户端也会报
    // 零行 owner=FFFF reason7，但 actor 落在 companions 段而不是 monster 段；它们
    // 不阻塞房间也不参与掉落，直接接受为空操作（不发 N38）。
    public static bool IsStoryCompanionRemoval(LocalDungeonState run,LocalDungeonRoom room,LocalDungeonDeathCommand report)
    {
        if(run.Definition is not {} definition||(!definition.Client110RelaxedStory&&definition.Id is not (>=291100420 and <=291100424)))return false;
        if(!BodyMatches(report)||report.ReportedOwnerKey!=ushort.MaxValue)return false;
        var body=report.CompleteBody;
        if(body.Length!=74||body[30]!=0||(definition.Client110RelaxedStory?body[68] is not (0 or 5 or 6 or 7):body[68]!=7))return false;
        int first=LocalDungeonNavigation.ActorBase(run with {Room=room});
        long index=report.ActorKey-(long)first;
        return index>=room.Monsters.Length&&index<room.Monsters.Length+room.Companions.Length;
    }
    // 新根特剧情副本（根特内部291100420 / 被占领的皇宫291100421）的 Boss 由剧情
    // ACT 直接销毁（SET HP 0 或 [ai character] 脚本），客户端只报零行 owner=FFFF、
    // tail=0（不是普通玩家击杀）。按零奖励、零经验脚本移除放行；真实战斗击杀仍是
    // 玩家归属，不受影响。
    // 新剧情副本（根特/皇宫/根特收复战/痛苦地下室/暗黑神殿/悲鸣洞穴/复活圣殿…）的
    // 剧情 Boss 由客户端 ACT 脚本终结：零参与者、owner=FFFF、完整 C39、尾部 reason0，
    // 没有可归属的玩家击杀行。只在 291100420..291100460 这批剧情副本里按脚本死亡接受。
    // 石巨人塔(13) 任务3171「寻找帝国公主」Boss 房 57926 的真实 Type3 Boss（50094）由剧情
    // 过场销毁，客户端同样报零参与者、owner=FFFF、尾部 reason0 的完整 C39。但 dungeonId==13
    // 不足以精确绑定：同一房里还有 59521 这个真实战斗 Boss，若按整副本白名单放行，伪造报文
    // 会绕过普通击杀归属与 Boss 清理保护。因此石巨人塔改走精确绑定——仅当该 actor 在 room 内
    // 被冻结为剧情 DESTROY 终端（复用 LocalDungeonCinematicDestroy.Rule 的现有终端绑定）、且
    // dungeon=13/迷宫=3/map=57926/任务=3171 一致、actor 为 Type3 非 dummy 时才接受；未绑定
    // 的 59521 必须走正式归属或清理路径。既有剧情副本（根特/皇宫/…）仍按整副本白名单。
    public static bool IsMistAnomalyPillarCleanup(LocalDungeonState run,LocalDungeonRoom room,LocalDungeonMonster monster,LocalDungeonDeathCommand report)
        =>LocalMistHellpartyRules.IsMistAnomalyDropDummy(run.Definition,monster)
            &&BodyMatches(report)&&report.ReportedOwnerKey==ushort.MaxValue;
    public static bool IsScriptedStoryBossDeath(LocalDungeonDeathCommand report,LocalDungeonRoom room,int index,LocalDungeonDefinition definition)
    {
        if(IsArbitratorDropDummy(definition,room.Monsters[index])
            ||LocalMistHellpartyRules.IsMistAnomalyDropDummy(definition,room.Monsters[index])
            ||IsBakalPalaceTransitionRemoval(report,room.Monsters[index],definition))return false;
        // 既有剧情副本（根特/皇宫/…）没有 per-actor 终端绑定，仍按整副本白名单处理。
        // 110 级主线剧情副本（>=100000326 且绑定 QuestConnections，如机械七战神 100003141 剧情层
        // 100007173 隐藏 Boss 109014766）由 ACT DESTROY 处决时会报零行 owner=FFFF tail=7，一并放行；
        // 非剧情白图/高级本/军团/巴卡尔（QuestConnections 为空）仍维持仅 tail=0 边界。
        bool broadTail=report.CompleteBody.Length==74&&report.CompleteBody[30]==0
            &&(report.CompleteBody[68]==0
                ||definition.Id>=100000326&&!definition.QuestConnections.IsEmpty&&report.CompleteBody[68]==7);
        bool broad=(definition.Id is 100000006 or >=100000326 or >=291100420 and <=291100460)
            &&room.Monsters[index] is {Type:3,Dummy:false}
            &&BodyMatches(report)&&report.ReportedOwnerKey==ushort.MaxValue&&broadTail;
        // 石巨人塔(13) 精确绑定：必须命中 room 内冻结的剧情 DESTROY 终端，且 dungeon/迷宫/
        // map/任务与 3171 一致；actor 必须是 Type3 非 dummy 的真实 Boss（dummy 63821 由自身
        // 的剧情销毁路径处理，不走这里）。reuse LocalDungeonCinematicDestroy.Rule 即复用现有
        // 剧情终端绑定：它把 dungeon/迷宫/map/actor/index 全部冻结在 room 资源里。
        bool precise=definition.Id==13&&definition.MazeIndex==3&&room.MapId==57926
            &&definition.QuestConnections.Contains((ushort)3171)
            &&room.Monsters[index] is {Type:3,Dummy:false}
            &&LocalDungeonCinematicDestroy.Rule(room,index) is not null
            &&BodyMatches(report)&&report.ReportedOwnerKey==ushort.MaxValue&&report.CompleteBody.Length==74
            &&report.CompleteBody[30]==0&&report.CompleteBody[68]==0;
        // 110CN 新版重制暗黑雷鸣废墟(1000) Boss 房 76196 隐藏 Boss 109015885 由 Map_76196.act
        // 处决，报零行 owner=FFFF tail=0/7，精确绑定 dungeon/map/code 与主线任务连接。
        bool renewalSunderLand=definition.Id==1000&&!definition.QuestConnections.IsEmpty
            &&room.MapId==76196&&room.Monsters[index] is {Code:109015885,Type:3,Dummy:false}
            &&BodyMatches(report)&&report.ReportedOwnerKey==ushort.MaxValue
            &&report.CompleteBody.Length==74&&report.CompleteBody[30]==0&&report.CompleteBody[68] is 0 or 7;
        bool relaxed110=definition.Client110RelaxedStory&&definition.Id!=13
            &&!(definition.Id==1000&&room.MapId==76196&&room.Monsters[index].Code!=109015885)
            &&room.Monsters[index] is {Type:3,Dummy:false}
            &&BodyMatches(report)&&report.ReportedOwnerKey==ushort.MaxValue
            &&report.CompleteBody.Length==74&&report.CompleteBody[30]==0&&report.CompleteBody[68] is 0 or 5 or 6 or 7;
        return broad||precise||renewalSunderLand||relaxed110;
    }
    // 回放/迁移路径的降级精确绑定：只拿得到 definition（dungeon/迷宫/任务），拿不到 room 的逐
    // actor 冻结终端。commit 路径已用 Rule(room,index) 强制过完整精度；这里只需把 dungeon 13
    // 零奖励剧情死亡从 Unattributed 奖励护栏里豁免，避免 3171 永久收据在城镇复核时被拒。
    public static bool IsScriptedStoryBossDeath(LocalDungeonDeathCommand report,LocalDungeonMonster monster,LocalDungeonDefinition definition)
    {
        if(IsArbitratorDropDummy(definition,monster)||LocalMistHellpartyRules.IsMistAnomalyDropDummy(definition,monster)||IsBakalPalaceTransitionRemoval(report,monster,definition))return false;
        bool broadTail=report.CompleteBody.Length==74&&report.CompleteBody[30]==0
            &&(report.CompleteBody[68]==0
                ||definition.Id>=100000326&&!definition.QuestConnections.IsEmpty&&report.CompleteBody[68]==7);
        bool broad=(definition.Id is 100000006 or >=100000326 or >=291100420 and <=291100460)
            &&monster is {Type:3,Dummy:false}
            &&BodyMatches(report)&&report.ReportedOwnerKey==ushort.MaxValue&&broadTail;
        bool precise=definition.Id==13&&definition.MazeIndex==3
            &&definition.QuestConnections.Contains((ushort)3171)
            &&monster is {Type:3,Dummy:false}
            &&BodyMatches(report)&&report.ReportedOwnerKey==ushort.MaxValue&&report.CompleteBody.Length==74
            &&report.CompleteBody[30]==0&&report.CompleteBody[68]==0;
        bool renewalSunderLand=definition.Id==1000&&!definition.QuestConnections.IsEmpty
            &&monster is {Code:109015885,Type:3,Dummy:false}
            &&BodyMatches(report)&&report.ReportedOwnerKey==ushort.MaxValue
            &&report.CompleteBody.Length==74&&report.CompleteBody[30]==0&&report.CompleteBody[68] is 0 or 7;
        bool relaxed110=definition.Client110RelaxedStory&&definition.Id!=13
            &&!(definition.Id==1000&&monster.Code!=109015885)
            &&monster is {Type:3,Dummy:false}
            &&BodyMatches(report)&&report.ReportedOwnerKey==ushort.MaxValue
            &&report.CompleteBody.Length==74&&report.CompleteBody[30]==0&&report.CompleteBody[68] is 0 or 5 or 6 or 7;
        return broad||precise||renewalSunderLand||relaxed110;
    }
    // 正殿转阶段会销毁并重建巴卡尔，原生 C39 为 owner=FFFF、零参与者、reason=0。
    // 它甚至可以复用当前二阶段 actor，不能按高编号剧情副本的 DESTROY 规则认定击杀。
    public static bool IsBakalPalaceTransitionRemoval(LocalDungeonDeathCommand report,LocalDungeonMonster monster,
        LocalDungeonDefinition definition)
        =>definition.Id==100003149&&monster is {Code:109014482 or 109014483,Type:3,Dummy:false}
            &&!report.GmAuthorized&&BodyMatches(report)&&report.ReportedOwnerKey==ushort.MaxValue
            &&report.CompleteBody.Length==74&&report.CompleteBody[30]==0&&report.CompleteBody[68]==0;

    public static bool IsUnattributedDeath(LocalDungeonDeathCommand report,LocalDungeonMonster monster)
    {
        if(report.GmAuthorized||!BodyMatches(report)||report.ReportedOwnerKey!=ushort.MaxValue
            ||monster.Type>=3||monster.Dummy||monster.AiScriptIndex is not null)return false;
        var body=report.CompleteBody.AsSpan();int rows=body[30];
        if(body[68+14*rows]!=0)return false;
        for(int i=0;i<rows;i++)
        {
            var row=body.Slice(31+14*i,14);
            if(BinaryPrimitives.ReadUInt16LittleEndian(row)!=0x0211
                ||BinaryPrimitives.ReadUInt64LittleEndian(row[4..])==0||BinaryPrimitives.ReadUInt16LittleEndian(row[12..])==0)return false;
        }
        return true;
    }
    // 非阻塞剧情演员（如 [monster team] 0 的 BlocksRoom=false Type3 生成物，见痛苦地下室 100000622
    // map100002310 idx0）在过场中由 ACT 销毁时，客户端报零行 owner=FFFF reason7。
    // 保留既有 Type<3/Dummy 的 Boss 房及剧情副本清理归属，其余非阻塞过场销毁按零奖励无归属移除接受。
    public static bool IsNonBlockingCinematicRemoval(LocalDungeonDeathCommand report,LocalDungeonMonster monster,
        LocalDungeonDefinition? definition=null,LocalDungeonRoom? room=null)
        =>!report.GmAuthorized&&!monster.BlocksRoom
            &&(monster is {Type:>=3,Dummy:false}
                ||definition is {Client110RelaxedStory:true}
                ||definition is not null&&room is not null&&(room.X!=definition.BossX||room.Y!=definition.BossY)
                    &&definition.Id is not (7123 or 85 or 291100373 or 100000006 or >=291100420 and <=291100460 or >=100000326))
            &&BodyMatches(report)&&report.ReportedOwnerKey==ushort.MaxValue
            &&report.CompleteBody.Length==74&&report.CompleteBody[30]==0
            &&(definition is {Client110RelaxedStory:true}?report.CompleteBody[68] is 0 or 5 or 6 or 7:report.CompleteBody[68]==7);
    public static bool IsLateSettlementSpawnCleanup(LocalDungeonState run,LocalDungeonRoom room,LocalDungeonDeathCommand report)
    {
        if(!run.DungeonCleared||report.GmAuthorized||!BodyMatches(report)||report.ReportedOwnerKey!=ushort.MaxValue
            ||report.ActorKey is 0 or >=ushort.MaxValue||IsSettlementPassive(run,room,report.ActorKey))return false;
        // 盖波加 F4 3/4 阶段通关后 Final_ClearDummy(109015736)/吉赛尔(109015883) 会在 100ms 后跨面自毁上报，静默忽略不打断胜利演出。
        if(IsGaeBolgPhase4Dungeon(run.Definition)
            &&run.Definition!.Rooms.FirstOrDefault(r=>r.X==run.Definition.BossX&&r.Y==run.Definition.BossY) is {} gbBossRoom)
        {
            int gbFirst=LocalDungeonNavigation.ActorBase(run with {Room=gbBossRoom});
            long gbIdx=report.ActorKey-(long)gbFirst;
            if(gbIdx>=0&&gbIdx<gbBossRoom.Monsters.Length)return true;
        }
        if(report.CompleteBody.Length!=74||report.CompleteBody[30]!=0||report.CompleteBody[68] is not (6 or 7))return false;
        int first=LocalDungeonNavigation.ActorBase(run with {Room=room});
        long index=report.ActorKey-(long)first;
        return index>=0&&index<room.Monsters.Length+room.Companions.Length
            &&(index>=room.Monsters.Length||!room.Monsters[(int)index].BlocksRoom||RoomCleared(run,room)||CityLordBossesDefeated(run,room));
    }
    public static bool IsNativeStatisticsReplay(LocalDungeonState run,LocalDungeonMonster monster,LocalDungeonDeathCommand report,ReadOnlySpan<byte> originalBody)
    {
        if(report.GmAuthorized||!BodyMatches(report)||report.ReportedOwnerKey is 0 or ushort.MaxValue)return false;
        if(run.Definition?.Id==LocalWisdomRules.Dungeon
            &&(monster.HellPhase!=0||monster is not {Type:0,Dummy:false,BlocksRoom:true,AiScriptIndex:null,NativeSpawnIndex:null}))
            return false;
        var current=report.CompleteBody.AsSpan();
        if(originalBody.Length!=current.Length||originalBody.Length<74)return false;
        if(BinaryPrimitives.ReadUInt32LittleEndian(originalBody)!=report.ActorKey
            ||BinaryPrimitives.ReadUInt16LittleEndian(originalBody[4..])!=report.ReportedOwnerKey
            ||originalBody[30]!=current[30]||originalBody[^6]!=current[^6])return false;
        for(int i=0;i<current[30];i++)
            if(!originalBody.Slice(31+14*i,4).SequenceEqual(current.Slice(31+14*i,4)))return false;
        return !originalBody[6..^4].SequenceEqual(current[6..^4]);
    }
    // 玩家参与伤害、最终一击来自客户端本地助手（宠物/召唤/APC等无服务端actor）
    // 时，原生上报 owner=FFFF，但统计行仍以 0x0111 玩家行为首行（后续可能附带
    // APC/敌方行）。只对普通形状接受这条无归属死亡，避免房间卡在最后一只。
    public static bool PlayerAssistedKill(LocalDungeonDeathCommand report,LocalDungeonMonster monster,ushort player)
        =>PlayerAssistedKill(report,monster.Type,monster.Dummy,player);
    internal static bool PlayerAssistedKill(LocalDungeonDeathCommand report,byte monsterType,bool dummy,ushort player)
    {
        if(report.GmAuthorized||!BodyMatches(report)||report.ReportedOwnerKey!=ushort.MaxValue)return false;
        if(dummy)return false;
        // Type3 的 Boss/AIC 击杀必须走正式归属或剧情终点绑定：剧情节点的 SET HP 0
        // 也会报 owner=FFFF + 玩家 0111 统计行，把它当成"助手补尾刀"会绕过终点合同。
        if(monsterType>=3)return false;
        var body=report.CompleteBody.AsSpan();int rows=body[30];
        if(rows is <1 or >8||body[68+14*rows]!=0)return false;
        for(int i=0;i<rows;i++)
        {
            var row=body.Slice(31+14*i,14);
            ushort kind=BinaryPrimitives.ReadUInt16LittleEndian(row);
            ushort actor=BinaryPrimitives.ReadUInt16LittleEndian(row[2..]);
            ulong damage=BinaryPrimitives.ReadUInt64LittleEndian(row[4..]);
            ushort hits=BinaryPrimitives.ReadUInt16LittleEndian(row[12..]);
            if(i==0)
            {
                // 首行必须是当前玩家的 0x0111 伤害统计，证明玩家真实参与了这次击杀。
                if(kind!=0x0111||actor!=player||damage==0||hits==0)return false;
                continue;
            }
            // 附带行允许 APC(0xF111)/敌我互伤(0x0211)/玩家(0x0111)，其余形状拒绝。
            if(kind is not (0x0111 or 0xF111 or 0x0211)||actor==0||damage==0)return false;
        }
        return true;
    }
    // 参与者actor是否是同一副本内其它房间真实生成的普通怪（Boss/环境火从别的
    // 房间造成死亡时原生会这样记录）。只用于无归属死亡的房间清理证明。
    public static bool GeneratedOrdinaryActor(LocalDungeonState run,LocalDungeonRoom current,ushort actor)
    {
        try
        {
            foreach(var room in LocalDungeonNavigation.OrderedRooms(run.Definition!))
            {
                if(room.X==current.X&&room.Y==current.Y)continue;
                int index=actor-LocalDungeonNavigation.ActorBase(run with {Room=room});
                if(index>=0&&index<room.Monsters.Length&&room.Monsters[index] is {Type:<3,Dummy:false,AiScriptIndex:null})return true;
            }
        }
        catch(InvalidDataException){return false;}
        return false;
    }
    // Enemy-only damage statistics are not player kill credit. Every participant
    // must be another ordinary monster from this exact generated room.
    public static bool UnattributedParticipantsInRoom(LocalDungeonState run,LocalDungeonRoom room,LocalDungeonDeathCommand report)
    {
        if(!BodyMatches(report))return false;
        var body=report.CompleteBody.AsSpan();ushort first=LocalDungeonNavigation.ActorBase(run with {Room=room});
        for(int i=0;i<body[30];i++)
        {
            ushort actor=BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(33+14*i,2));int index=actor-first;
            // 自爆/自伤死亡时唯一参与者就是死者自身；其余参与者仍必须是本房间真实
            // 生成的普通怪，或者（跨房间击杀，如克雷发电站101 被前一房间普通怪的
            // Boss 业火烧死）本副本其它房间真实生成的普通怪 + 0x0211 敌方统计行。
            if(actor==report.ActorKey)continue;
            if(index>=0&&index<room.Monsters.Length)
            {
                if(room.Monsters[index] is not {Type:<3,Dummy:false,AiScriptIndex:null})return false;
                continue;
            }
            if(BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(31+14*i,2))!=0x0211
                ||!GeneratedOrdinaryActor(run,room,actor))return false;
        }
        return true;
    }
    // I-0106 dungeon101 Krei power station: a boss-room fire can kill the last monster of an
    // earlier room. The native report then names an attacker generated in a different room, so
    // the same-room rule above rejects it and the room never clears. Accept it only as an
    // unattributed cleanup: every participant must still be a real ordinary spawn of this run
    // and the death keeps zero experience, zero drops and zero quest progress. Fabricated
    // actors stay rejected because they never resolve to a generated spawn.
    // I-0110 dungeon104 Grandy power station: a client scene NPC / environment object (actor
    // outside every generated spawn range, observed 1338) can also land the last hit. Those
    // high actor keys are admitted as well; a fabricated low key (999) still fails.
    public static bool UnattributedParticipantsInOtherRooms(LocalDungeonState run,LocalDungeonRoom room,LocalDungeonDeathCommand report)
    {
        if(!BodyMatches(report)||run.Definition is not {} definition)return false;
        var body=report.CompleteBody.AsSpan();
        if(body[30]==0)return false;
        for(int i=0;i<body[30];i++)
        {
            ushort actor=BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(33+14*i,2));
            if(actor==report.ActorKey)return false;
            if(GeneratedOrdinaryActor(run,definition,actor)||actor>=1024)continue;
            return false;
        }
        return true;
    }
    private static bool GeneratedOrdinaryActor(LocalDungeonState run,LocalDungeonDefinition definition,ushort actor)
    {
        foreach(var origin in LocalDungeonNavigation.OrderedRooms(definition))
        {
            if(!run.InitializedRooms.Contains((origin.X,origin.Y)))continue;
            ushort first=LocalDungeonNavigation.ActorBase(run with {Room=origin});int index=actor-first;
            if(index<0||index>=origin.Monsters.Length)continue;
            if(origin.Monsters[index] is {Type:<3,Dummy:false,AiScriptIndex:null})return true;
        }
        return false;
    }
    // 探索丛林 53371.act 以战斗领主 61103 退场触发电影 14745。
    // 末尾的剧情版伊莎杜拉只参与演出，清理四个求知者时无需等待其死亡。
    internal static bool RequiresCleanupBoss(LocalDungeonDefinition definition,LocalDungeonRoom room,int index,int cleanupIndex)
    {
        if(room.Monsters[index] is not {Type:3,Dummy:false})return false;
        bool jungleActor=index==8&&cleanupIndex is >=0 and <4
            &&definition is {Id:22,MazeIndex:1,BossX:0,BossY:0,Client110RelaxedStory:true}
            &&definition.QuestConnections.SetEquals([3199])
            &&room is {MapId:53371,X:0,Y:0,Monsters.Length:9}
            &&room.Monsters[cleanupIndex] is {Code:109014990,Type:0,BlocksRoom:true,Dummy:false,AiScriptIndex:null}
            &&room.Monsters[4] is {Code:61103,Type:3,BlocksRoom:true,Dummy:false,AiScriptIndex:null}
            &&room.Monsters[index] is {Code:109015630,BlocksRoom:false,AiScriptIndex:null};
        return !jungleActor;
    }

    // 清场依赖本局已提交的战斗领主死亡收据，提交和回读共用同一判定。
    public static ushort CommittedCleanupBoss(LocalAccountSnapshot account,LocalAssetsSnapshot assets,
        LocalDungeonState run,LocalDungeonRoom room,long beforeRevision=long.MaxValue,ushort cleanupActor=0,
        LocalDungeonDeathCommand? endingReport=null)
    {
        if(run.Definition is not {} definition)throw new InvalidDataException("Uncredited cleanup is outside the boss room");
        if(room.X!=definition.BossX||room.Y!=definition.BossY)
        {
            // 第一次觉醒剧情副本(7123)：客户端切到剧情/过场层时，会用零行 owner=FFFF
            // reason7 移除房间里的剧情演员（实测痛苦之村列瑟芬房间(3,0) map70183 的
            // 70155）。该 spawn 阻塞房间，不接受脚本移除则过场结束的 MOVE MAP 会因
            // "uncommitted blocking spawns" 被拒而卡死。无 Boss 依赖、无经验/掉落。
            if(definition.Id==7123&&room.CinematicLayer is not null&&cleanupActor!=0
                &&room.Monsters.All(m=>m.Type!=3)
                &&endingReport is {CompleteBody.Length:74} story
                &&story.CompleteBody[30]==0&&story.CompleteBody[68]==7)return cleanupActor;
            // 追击歼灭战(85)：4 个「逃跑的士兵」是脚本撤离对象而非Boss房清理，
            // 客户端实测上报 owner=FFFF、零参与者、reason6（逃跑撤离）的完整 C39。
            // 允许同样的未归属清理把对应生成行记为移除，房间才能清理开门。
            if(cleanupActor!=0&&endingReport is {CompleteBody.Length:74} flee
                &&flee.CompleteBody[30]==0&&flee.CompleteBody[68] is 6 or 7
                &&definition.Id==85
                &&IsCounterAttackFleeCleanup(room,cleanupActor-LocalDungeonNavigation.ActorBase(run with {Room=room}),definition.Id))
                return cleanupActor;
            // 剧情副本（新根特 291100420-291100424、痛苦地下室/暗黑神殿/悲鸣洞穴等
            // 291100428-291100460、巡视者的安息处 100000006、天空之城下层 100000326）：
            // 房间过关后剧情 ACT 一次性销毁组内演员，客户端对每只报零行 owner=FFFF
            // reason6/7；非 Boss 房、无 Boss 依赖、零奖励，接受为移除，否则房间不清、
            // 门不开（实测 291100423 map292106599 剩余占位怪、100000326 maze4
            // map100001160 的移动剧情 Boss 109011603）。
            if((definition.Client110RelaxedStory||definition.Id is (>=291100420 and <=291100460) or 100000006 or >=100000326)&&cleanupActor!=0
                &&endingReport is {CompleteBody.Length:74} storyArc
                &&storyArc.CompleteBody[30]==0
                &&(definition.Client110RelaxedStory?storyArc.CompleteBody[68] is 0 or 5 or 6 or 7:storyArc.CompleteBody[68] is 6 or 7))return cleanupActor;
            // 夜之魔天楼(291100373) 是一条剧情走廊：各房间里的剧情 NPC（嗅猎者凯
            // 107013245/107013246、向导 62961 等）在小怪清完后由 ACT 脚本移除，客户端
            // 报零行 owner=FFFF reason7。非 Boss 房、无 Boss 依赖、零奖励，必须记为
            // 已移除，否则房间永远清不掉、门不开（实测 map651004 与 map651006）。
            if(definition.Id==291100373&&cleanupActor!=0
                &&endingReport is {CompleteBody.Length:74} tower
                &&tower.CompleteBody[30]==0&&tower.CompleteBody[68]==7)return cleanupActor;
            // 巴卡尔攻坚战（100003149~100003165）：小怪清完后客户端脚本以零行 owner=FFFF
            // (reason 0/6/7) 移除房间内的 team=0 场景占位/剧情对象（实测 100003160 map100007498
            // 的 0x01AA/0x01AB）。非静态 Boss 房允许记为移除，避免 C45 切图卡死。
            if(definition.Id is >=100003149u and <=100003165u&&cleanupActor!=0
                &&room.Monsters.All(m=>m.Type!=3||m.Dummy)
                &&endingReport is {CompleteBody.Length:74} bakalCleanup
                &&bakalCleanup.CompleteBody[30]==0&&bakalCleanup.CompleteBody[68] is 0 or 6 or 7)return cleanupActor;
            if(cleanupActor!=0&&LocalMistHellpartyRules.IsMistDungeon(definition.Id))
            {
                ushort mistFirst=LocalDungeonNavigation.ActorBase(run with {Room=room}),mistDep=0;
                int mistIndex=cleanupActor-mistFirst;
                if(mistIndex>=0&&mistIndex<room.Monsters.Length
                    &&LocalMistHellpartyRules.IsMistAnomalyDropDummy(definition,room.Monsters[mistIndex]))
                {
                    for(int i=0;i<room.Monsters.Length;i++)
                    {
                        if(room.Monsters[i].HellPhase!=1)continue;
                        ushort phase1Boss=checked((ushort)(mistFirst+i));
                        if(!run.DeadActors.Contains(phase1Boss)||!assets.Receipts.TryGetValue(DeathKey(run,room,phase1Boss),out var phase1Receipt)
                            ||phase1Receipt.Revision>=beforeRevision)
                            throw new InvalidDataException("Mist anomaly pillar drop requires an earlier committed phase-1 boss death");
                        ReadCommittedDeath(account,assets,run,room,phase1Boss);
                        if(mistDep==0)mistDep=phase1Boss;
                    }
                    if(mistDep==0)throw new InvalidDataException("Mist anomaly pillar drop has no phase-1 boss dependency");
                    return mistDep;
                }
            }
            throw new InvalidDataException("Uncredited cleanup is outside the boss room");
        }
        ushort first=LocalDungeonNavigation.ActorBase(run with {Room=room}),dependency=0;
        int cleanupIndex=cleanupActor-first;
        if(definition.Id==ArbitratorDungeonId&&cleanupIndex>=0&&cleanupIndex<room.Monsters.Length
            &&IsArbitratorDropDummy(definition,room.Monsters[cleanupIndex]))
        {
            for(int i=0;i<room.Monsters.Length;i++)
            {
                if(room.Monsters[i].HellPhase!=1)continue;
                ushort phase1Boss=checked((ushort)(first+i));
                if(!run.DeadActors.Contains(phase1Boss)||!assets.Receipts.TryGetValue(DeathKey(run,room,phase1Boss),out var phase1Receipt)
                    ||phase1Receipt.Revision>=beforeRevision)
                    throw new InvalidDataException("Arbitrator pillar drop requires an earlier committed phase-1 boss death");
                ReadCommittedDeath(account,assets,run,room,phase1Boss);
                if(dependency==0)dependency=phase1Boss;
            }
            if(dependency==0)throw new InvalidDataException("Arbitrator pillar drop has no phase-1 boss dependency");
            return dependency;
        }
        for(int i=0;i<room.Monsters.Length;i++)
        {
            if(!RequiresCleanupBoss(definition,room,i,cleanupIndex))continue;
            ushort boss=checked((ushort)(first+i));
            // The uncredited object itself may be a boss removed by the ending
            // movie. Every required boss must have an earlier receipt.
            if(boss==cleanupActor)continue;
            if(!run.DeadActors.Contains(boss)||!assets.Receipts.TryGetValue(DeathKey(run,room,boss),out var receipt)
                ||receipt.Revision>=beforeRevision)
                throw new InvalidDataException("Uncredited cleanup requires an earlier committed death for every boss");
            ReadCommittedDeath(account,assets,run,room,boss);
            if(dependency==0)dependency=boss;
        }
        if(dependency==0)
        {
            // 剧情/场景Boss房（如布万加修炼场 141 maze3 map92139）：房间里唯一Type3
            // 是dummy Boss，客户端在演出结束时以 owner=FFFF、零行 reason7 上报场景
            // 对象移除，没有可依赖的真实Boss击杀。仅对这种"结束电影零行reason7"
            // 放行自依赖的脚本移除（不发经验/掉落），其余无Boss依赖的清理仍拒绝。
            if(cleanupActor!=0&&room.Monsters.All(m=>m.Type!=3||m.Dummy)
                &&endingReport is {CompleteBody.Length:74} ending
                &&ending.CompleteBody[30]==0
                &&(ending.CompleteBody[68]==7
                    ||definition.Client110RelaxedStory&&ending.CompleteBody[68] is 0 or 5 or 6
                    ||(definition.Id is >=100003149u and <=100003165u&&ending.CompleteBody[68] is 0 or 6)))return cleanupActor;
            throw new InvalidDataException("Uncredited cleanup has no generated boss dependency");
        }
        return dependency;
    }
    public static LocalDungeonDeathReceiptResult ReadCommittedDeath(LocalAccountSnapshot account,LocalAssetsSnapshot assets,
        LocalDungeonState run,LocalDungeonRoom room,ushort actor,bool allowScriptTerminal=true)
    {
        ushort first=LocalDungeonNavigation.ActorBase(run with {Room=room});int index=actor-first;
        string key=DeathKey(run,room,actor);
        if(index<0||index>=room.Monsters.Length||!run.DeadActors.Contains(actor)||!assets.Receipts.TryGetValue(key,out var receipt)
            ||receipt.Key!=key||receipt.Revision<=0||receipt.Revision>assets.Revision)
            throw new InvalidDataException("A committed spawn death receipt is missing");
        try
        {
            if(run.Definition?.Id==LocalWisdomRules.Dungeon)LocalWisdomRules.RequireEntry(assets,run);
            if(LocalWatcherRules.Supported(run.Definition?.Id??0))LocalWatcherRules.RequireEntry(assets,run);
            if(LocalStormLaneRules.Supported(run.Definition!.Id))LocalStormLaneRules.RequireEntry(assets,run);
            if(LocalRubyCurse.Supported(run.Definition!.Id))LocalRubyCurse.RequireEntry(assets,run);
            if(run.Definition.Abaddon)LocalAbaddonRules.RequireEntry(assets,run);
            var input=JsonSerializer.Deserialize<LocalDungeonDeathReceiptInput>(receipt.Input)??throw new InvalidDataException("Death input is absent");
            if(!SupportedDeathSource(input))throw new InvalidDataException("Committed death source is invalid");
            var result=JsonSerializer.Deserialize<LocalDungeonDeathReceiptResult>(receipt.Result)??throw new InvalidDataException("Death result is absent");
            if(run.Definition.Watcher is {} watcher)
                LocalWatcherGaugeRules.ValidateDeath(watcher,room.Monsters[index],result.WatcherGauge,
                    input.ScriptTerminal is not null||input.CleanupBossActor!=0||input.Version==UnattributedVersion||input.StormCleanup is not null);
            else if(result.WatcherGauge is not null)throw new InvalidDataException("Unrelated death carries a Watcher gauge proof");
            var body=Convert.FromBase64String(input.Body).ToImmutableArray();
            if(body.Length<74)throw new InvalidDataException("Committed death report is incomplete");
            bool gm=input.Source==GmSource&&input.Version==GmVersion;
            var report=new LocalDungeonDeathCommand(actor,BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan()[4..]),body){GmAuthorized=gm,EvildomParty=input.EvildomParty};
            bool evildomCohort=false;
            if(input.EvildomParty is {} cohort)
            {
                cohort.Validate(account,assets,run,report);
                evildomCohort=true;
            }
            if(input.WeiyangAltar is {} observation)
            {
                LocalWeiyangAltarRules.ValidateCommitted(run,room,actor,room.Monsters[index],input,observation);
                run=run with {WeiyangAltarObservations=run.WeiyangAltarObservations.SetItem(actor,observation)};
            }
            if(gm&&(input.CleanupBossActor!=0||body.Length!=74||body[30]!=0))throw new InvalidDataException("Committed GM death source is invalid");
            if(input.StormCleanup is not null)
            {
                if(!allowScriptTerminal)throw new InvalidDataException("Storm Lane cleanup cannot satisfy another script dependency");
                LocalStormLaneRules.ValidateCommitted(account,assets,run,room,input,result,receipt);
            }
            else if(input.ScriptTerminal is not null)
            {
                bool cinematic=input.ScriptTerminal.Cinematic is {} binding&&binding==LocalDungeonCinematicDestroy.Rule(room,index);
                if(!allowScriptTerminal||!cinematic&&(input.ScriptTerminal.Cinematic is not null||index!=0&&!input.ScriptTerminal.Watcher||!LocalDungeonScriptTerminal.IsTarget(run,room,room.Monsters[index])))
                    throw new InvalidDataException("Script terminal is not a valid dependency or room target");
                if(input.ScriptTerminal.Watcher&&!input.ScriptTerminal.PrerequisiteActors.SequenceEqual(LocalWatcherTerminalRules.Dependencies(run,room)))
                    throw new InvalidDataException("Watcher terminal differs from its frozen runtime dependencies");
                LocalDungeonScriptTerminal.ValidateCommitted(input,result,receipt,dependency=>
                {
                    var dependencyRoom=input.ScriptTerminal.QuestId==12176?run.Definition.Rooms.Single(r=>r.MapId==100000485):room;
                    var dependencyResult=ReadCommittedDeath(account,assets,run,dependencyRoom,dependency,false);
                    var dependencyReceipt=assets.Receipts[DeathKey(run,dependencyRoom,dependency)];
                    var dependencyInput=JsonSerializer.Deserialize<LocalDungeonDeathReceiptInput>(dependencyReceipt.Input)
                        ??throw new InvalidDataException("Script terminal dependency input is absent");
                    return(dependencyInput,dependencyResult,dependencyReceipt);
                });
            }
            else if(input.SummonedActor is not null)
                LocalDungeonSummonRules.ValidateCommitted(input,assets,receipt.Revision);
            else if(input.CompanionActor!=0)
            {
                if(ReportedCompanion(run with {Room=room,InCinematicLayer=false},report)!=input.CompanionActor)
                    throw new InvalidDataException("Committed companion attribution is invalid");
            }
            else if(input.Version==UnattributedVersion)
            {
                // 回放必须和提交时用同一套放行条件：自爆/自伤在 Boss 房也被接受，
                // 跨房间击杀（克雷 101）与场景 NPC/环境道具走 InOtherRooms。否则会出现
                // "第一次提交成功、读回收据时却拒"的拆台行为。
                bool selfInflicted=SelfParticipantDeath(report)&&AllowsSelfInflictedDeath(room.Monsters[index],run.Definition);
                bool scriptedBoss=IsScriptedBossDeath(report,room.Monsters[index].Type,input.Dungeon)||IsChaosThroneBossDeath(report,room,index,input.Dungeon);
                bool transformedBoss=IsTransformedBossRemoval(report,room.Monsters[index].Code,input.Dungeon);
                bool aicBoss=IsScriptedStoryBossDeath(report,room,index,run.Definition!);
                bool gaeBolgPhase4Scripted=IsGaeBolgPhase4ScriptedKill(report,room.Monsters[index],input.Dungeon,room.MapId);
                bool noblesseScripted=IsNoblesseScriptedKill(report,room.Monsters[index],input.Dungeon,room.MapId);
                bool hopeMarker=LocalOperationHopeMarker.Known(run,room.Monsters[index].Code);
                bool nonBlockingRemoval=IsNonBlockingCinematicRemoval(report,room.Monsters[index],run.Definition,room);
                if(hopeMarker&&!LocalOperationHopeMarker.Released(run,room,room.Monsters[index].Code,report))
                    throw new InvalidDataException("Operation Hope marker did not meet its room ACT dependencies");
                if(hopeMarker&&room.Monsters[index].Code==LocalOperationHopeMarker.HiddenBossTracker)
                    LocalOperationHopeMarker.RequireHiddenBossDeath(account,assets,run,room,receipt.Revision);
                if(!hopeMarker&&!scriptedBoss&&!transformedBoss&&!aicBoss&&!gaeBolgPhase4Scripted&&!noblesseScripted
                    &&(!nonBlockingRemoval&&(room.X==run.Definition!.BossX&&room.Y==run.Definition.BossY&&!selfInflicted
                        ||!(UnattributedParticipantsInRoom(run,room,report)
                            ||UnattributedParticipantsInOtherRooms(run,room,report)))
                    ||LocalDungeonCinematicDestroy.Rule(room,index) is not null||LocalDungeonScriptTerminal.IsTarget(run,room,room.Monsters[index])))
                    throw new InvalidDataException("Unattributed death cannot bypass boss or script qualification");
            }
            else if(input.CleanupBossActor==0)
            {
                if((report.ReportedOwnerKey!=account.Selected!.Id||report.ReportedOwnerKey is 0 or ushort.MaxValue)
                    &&!PlayerAssistedKill(report,room.Monsters[index],account.Selected!.Id)
                    &&!evildomCohort&&!LocalExileCombatRules.SharedOwner(run,report)&&!LocalBlackPurgatoryCombatRules.SharedOwner(run,report)
                    &&!LocalGuildPartyDungeonCombatRules.SharedOwner(run,report))
                    throw new InvalidDataException($"Committed player death attribution is invalid [actor={actor},version={input.Version},owner={report.ReportedOwnerKey},character={account.Selected?.Id},companion={input.CompanionActor},cleanup={input.CleanupBossActor},script={input.ScriptTerminal is not null},room={room.X},{room.Y},map={room.MapId}]");
            }
            else
            {
                bool treant=input.Dungeon==164&&IsTreantBreedingCleanup(room,index,input.Dungeon)&&IsTreantBreedingRemoval(report);
                bool arbitratorPillar=IsArbitratorPillarCleanup(run,room,room.Monsters[index],report)
                    ||IsMistAnomalyPillarCleanup(run,room,room.Monsters[index],report);
                if(!(IsBossCleanupReport(report,room.Monsters[index])||treant||arbitratorPillar
                        ||IsCinematicBossCleanup(report,room,index,input.Dungeon,run.Definition))||input.ExperienceAward!=0||result.ExperienceAward!=0
                    ||result.Drops.IsDefault||!(LocalWisdomRules.IsPillarRewardActor(run,room.Monsters[index])||IsArbitratorDropDummy(run.Definition,room.Monsters[index])||LocalMistHellpartyRules.IsMistAnomalyDropDummy(run.Definition,room.Monsters[index]))
                        &&(!result.Drops.IsEmpty||result.DropRuleHash.Length!=0))
                    throw new InvalidDataException("Uncredited cleanup cannot grant experience or drops");
                if(CommittedCleanupBoss(account,assets,run,room,receipt.Revision,input.Actor,report)!=input.CleanupBossActor)
                    throw new InvalidDataException("Cleanup differs from its committed boss dependency");
            }
            if(!BodyMatches(report)||Input(account,run with {Room=room,InCinematicLayer=false},room,actor,room.Monsters[index],report,input.ExperienceHash,input.ExperienceAward,input.CleanupBossActor,input.ScriptTerminal,input.Version==UnattributedVersion,input.SummonedActor,input.StormCleanup)!=receipt.Input
                ||result.Actor!=actor||result.ExperienceAward>input.ExperienceAward||result.Totals.IsDefault||result.Totals.Length!=4
                ||result.Maps.IsDefault||!result.Maps.SequenceEqual(RoomMaps(room))||result.DungeonCleared&&!result.RoomCleared)
                throw new InvalidDataException("Committed death input/result differs from the frozen spawn qualification");
            // Older no-drop receipts remain valid. A drop-bearing receipt must
            // prove all generated identities and preserve its original rule hash.
            if(result.Drops.IsDefault || result.DropRuleHash.Length!=0 &&
                (result.DropRuleHash.Length!=64 || !result.DropRuleHash.All(Uri.IsHexDigit))
                || !result.Drops.IsEmpty && result.DropRuleHash.Length!=64)
                throw new InvalidDataException("Committed ground rewards lack complete rule provenance");
            // Native PVF rewards are qualified by the frozen death receipt and
            // the generic ground-row checks below.  Historical receipts that
            // explicitly carry the retired Oculus marker still need their
            // legacy projection stripped before the generic dungeon restriction
            // check; a native receipt never enters that custom validator.
            var ordinary=result.OculusBossPolicy is null?result:
                LocalOculusBossDropRules.ValidateCommitted(assets,run,room,input,result,receipt);
            LocalDungeonApcDropRules.ValidateCommitted(run,room.Monsters[index],input,ordinary);
            if((run.Definition!.DisableExperience||room.Monsters[index].AiScriptIndex is not null)&&(input.ExperienceAward!=0||result.ExperienceAward!=0)
                ||(run.Definition.DisableDrops||room.Monsters[index].AiScriptIndex is not null&&ordinary.ApcIndependentPolicy is null)&&(!ordinary.Drops.IsEmpty||ordinary.DropRuleHash.Length!=0))
                throw new InvalidDataException("Committed death violates the dungeon reward restrictions");
            LocalDungeonDropRules.ValidateDrops(run,room,actor,account.Selected!.Id,result.Drops);
            LocalWeiyangGroundRewards.RequireDeathRewards(account,assets,run,room,actor,result.Drops,result.WeiyangStaticChest);
            LocalWisdomRules.RequirePillarDeathRewards(account,assets,run,room,input,result,receipt.Revision);
            RequireActorRewardShape(input,result,room,index,run.Definition);
            LocalDungeonFirstHuntRules.ValidateCommitted(assets,input,result,receipt);
            var materialView=ordinary;
            if(run.Definition.OperationHope is not null&&(ordinary.DropRuleHash.Length!=0||!ordinary.Drops.IsEmpty))
            {
                LocalOperationHopeMission.ValidateGround(run with {Room=room},room.Monsters[index],input,ordinary);
                materialView=ordinary with {Drops=[],DropRuleHash=""};
            }
            if(run.WeiyangEntry is not null&&(result.WeiyangStaticChest is not null||LocalWeiyangGroundRewards.GetDomain(run,room,actor,room.Monsters[index]).Role!="static"))
            {
                // The dedicated complete recipes above own this entire ground
                // result. They cannot inherit historical seal/luck channels.
                if(result.MaterialPolicy is not null||result.Luck is not null||result.FirstHunt is not null
                    ||result.OculusBossPolicy is not null||result.ApcIndependentPolicy is not null)
                    throw new InvalidDataException("Weiyang death mixes an ordinary reward channel");
                materialView=ordinary with {Drops=[],DropRuleHash=""};
            }
            LocalAwakeningMaterialDropRules.ValidateCommitted(run,room.Monsters[index],input,materialView);
            if(input.CleanupBossActor!=0&&result.QuestDrop is not null)throw new InvalidDataException("Boss cleanup cannot generate quest items");
            LocalQuestDrops.ValidateReceipt(result.QuestDrop,receipt,run,key,room.Monsters[index].Code,room.Monsters[index].AiScriptIndex is null?(byte)1:(byte)2);
            return result with {CleanupBossActor=input.CleanupBossActor,ScriptedRemoval=input.ScriptTerminal is not null||input.StormCleanup is not null,UnattributedDeath=input.Version==UnattributedVersion};
        }
        catch(Exception error) when(error is JsonException or FormatException or ArgumentException)
        {throw new InvalidDataException("Committed death receipt is malformed",error);}
    }
}
