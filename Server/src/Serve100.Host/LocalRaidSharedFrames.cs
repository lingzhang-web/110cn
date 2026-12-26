using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Protocol;

namespace Serve100.Host;

internal static class LocalRaidSharedFrames
{
    public static LocalRaidMetadataView Metadata(LocalSharedRaid raid,byte stage,byte state,
        OzmaSanitySnapshot? sanity=null,IEnumerable<LocalRaidSharedRun>? runs=null,bool client110=false)
    {
        if(raid.Phase is not (LocalRaidPhase.Preparing or LocalRaidPhase.Running))
            throw new ProtocolException("Shared runtime metadata requires its real active raid");
        var leader=raid.Members.Single(member=>member.Identity==raid.Leader);
        byte singleRaw=raid.Mode==LocalRaidMode.Guide?(byte)1:(byte)0;
        byte hardRaw=raid.Mode==LocalRaidMode.Hard?(byte)1:(byte)0;
        return new(LocalRaidSharedProjection.Id(raid,client110),raid.TitleBytes.ToArray(),raid.RaidType,state,stage,0,
            new(singleRaw,hardRaw,0,0,0,0,0,0,raid.RecruitRoles,0,0,0),LocalRaidSharedProjection.Member(raid,leader,sanity,runs,client110));
    }

    public static (byte State,sbyte Substate) RaidState(LocalRaidSharedRuntime runtime)
        =>RaidState(runtime.Stage,runtime.Mechanics.SharedSource);

    public static (byte State,sbyte Substate) RaidState(StageExecutionState stage,LocalRaidSharedSourceSnapshot? source)
    {
        if(stage.Cleared&&source?.NextPhaseAtTick is not null)return(3,0);
        if(stage.Scope.StageIndex==0&&source?.PreparationStarted!=true)return(1,0);
        return(2,checked((sbyte)stage.Scope.StageIndex));
    }

    public static bool HasFiniteDeadline(long dueTick)=>dueTick<long.MaxValue/2;

    public static (uint DeadlineUnixSeconds,uint RelativeSeconds) ComputeTimerValues(
        LocalRaidRuntimeOrigin origin,long nowTick,long dueTick)
    {
        long frequency=origin.TimestampFrequency;
        if(frequency<=0||!HasFiniteDeadline(dueTick))return(0,0);
        long effectiveNow=Math.Max(origin.StartedAtTick,nowTick);
        long originUnix=Math.Max(0L,origin.StartedAtUtc.ToUnixTimeSeconds());
        if(dueTick<=effectiveNow)
        {
            long nowOffset=(effectiveNow-origin.StartedAtTick)/frequency;
            uint expiredUnix=(uint)Math.Clamp(originUnix+nowOffset,0L,uint.MaxValue);
            return(expiredUnix,0);
        }
        long remainTicks=dueTick-effectiveNow;
        uint relSec=(uint)Math.Clamp((remainTicks+frequency-1)/frequency,0L,uint.MaxValue);
        long dueOffset=(Math.Max(0L,dueTick-origin.StartedAtTick)+frequency-1)/frequency;
        uint deadlineUnix=(uint)Math.Clamp(originUnix+dueOffset,0L,uint.MaxValue);
        return(deadlineUnix,relSec);
    }

    public static bool TryComputePhaseRemainingSeconds(LocalRaidRuntimeOrigin origin,
        LocalRaidSharedSourceSnapshot? source,long nowTick,out uint remainingSeconds)
    {
        remainingSeconds=0;
        if(source is null||origin.TimestampFrequency<=0)return false;
        long effectiveDeadline=source.TotalDeadlineTick is {} total
            ?Math.Min(source.PhaseDeadlineTick,total):source.PhaseDeadlineTick;
        if(!HasFiniteDeadline(effectiveDeadline))return false;
        (_,remainingSeconds)=ComputeTimerValues(origin,nowTick,effectiveDeadline);
        return true;
    }

    public static ImmutableArray<(ushort Opcode,byte[] Body)> CombatStarted(LocalRaidSharedRuntime runtime)
    {
        var rows=ImmutableArray.CreateBuilder<(ushort,byte[])>(4);
        rows.Add((LocalRaidPackets.StateOpcode,LocalRaidPackets.State(2,0)));
        if(runtime.Stage.Scope.RaidType==2)
            rows.Add((LocalRaidFiendwarPackets.StateOpcode,LocalRaidFiendwarPackets.State(2,0)));
        if(runtime.Stage.Scope.RaidType==6&&!HasActiveMappedTimer(runtime.Stage,7,99999))
            rows.Add((LocalRaidStagePackets.TimerOpcode,LocalRaidStagePackets.Timer(7,99999,0,0)));
        if(TryComputePhaseRemainingSeconds(runtime.Origin,runtime.Mechanics.SharedSource,runtime.Stage.ClockTick,out uint remain))
            rows.Add((LocalRaidStagePackets.RemainingOpcode,LocalRaidStagePackets.Remaining(0,remain)));
        return rows.ToImmutable();
    }

    public static byte[] SanityInfo(OzmaSanitySnapshot sanity,IEnumerable<LocalRaidSharedRun>? runs=null)
    {
        var order=sanity.Roster.IsDefaultOrEmpty?sanity.Members.Keys.Order().ToArray():sanity.Roster.ToArray();
        var rows=new List<LocalRaidSanityView>(order.Length);
        foreach(ushort uid in order)
        {
            if(!sanity.Members.TryGetValue(uid,out var gauge))continue;
            bool inChaos=gauge.Current<=0||runs?.Any(run=>run.Members.Any(row=>row.Identity.Uid==uid
                &&row.PersonalScene is {Active:true,Kind:LocalRaidSharedPersonalSceneKind.NormalEgo or LocalRaidSharedPersonalSceneKind.SpecialEgo}))==true;
            rows.Add(new(uid,(uint)Math.Max(0,gauge.Current),(uint)Math.Max(0,gauge.Max),inChaos?(byte)1:(byte)0));
        }
        return LocalRaidStagePackets.SanityInfo(rows);
    }

    public static ImmutableArray<(ushort Opcode,byte[] Body)> SettlementFrames(
        LocalRaidSharedRuntime runtime,LocalSharedRaid raid,byte stageIndex,LocalRaidRewardCompletion completion,bool client110=false)
    {
        long freq=runtime.Origin.TimestampFrequency;
        uint clearSeconds;
        if(freq>0&&runtime.CompletedPhases.TryGetValue(stageIndex,out var captured))
        {
            long startTick=runtime.Stage.Scope.StageIndex==stageIndex&&runtime.Mechanics.SharedSource is {} src
                &&captured.Stage.ClockTick>=src.PhaseStartedAtTick?src.PhaseStartedAtTick:runtime.Origin.StartedAtTick;
            clearSeconds=(uint)Math.Clamp(Math.Max(0L,captured.Stage.ClockTick-startTick)/freq,0L,uint.MaxValue);
        }
        else
        {
            long sec=Math.Max(0L,(long)(completion.CompletedAt-runtime.Origin.StartedAtUtc).TotalSeconds);
            clearSeconds=(uint)Math.Clamp(sec,0L,uint.MaxValue);
        }
        bool splitRewardChannels=raid is {RaidType:6,Mode:LocalRaidMode.Guide or LocalRaidMode.Normal or LocalRaidMode.Hard}
            ||raid is {RaidType:7,Mode:LocalRaidMode.Guide or LocalRaidMode.Normal};
        var players=new List<LocalRaidRewardPlayerView>(raid.Members.Length);
        var partyCards=new List<LocalRaidRewardPlayerView>();
        for(int i=0;i<raid.Members.Length;i++)
        {
            var member=raid.Members[i];
            var result=completion.Members.FirstOrDefault(m=>m.Member.Uid==member.Identity.Uid&&m.Member.Account==member.Identity.Account)
                ??completion.Members.FirstOrDefault(m=>m.Member.Uid==member.Identity.Uid);
            var cards=new List<LocalRaidRewardCardView>();
            var party=new List<LocalRaidRewardCardView>();
            if(result is {Eligible:true,DailyRewardAlreadyEarned:false})
            {
                var reward=result.Reward;
                for(int grantIndex=0;grantIndex<reward.Grants.Length;grantIndex++)
                {
                    var grant=reward.Grants[grantIndex];
                    var list=splitRewardChannels&&!reward.GrantChannels.IsDefault
                        &&grantIndex<reward.GrantChannels.Length&&reward.GrantChannels[grantIndex]=="party_card"?party:cards;
                    list.Add(new(0,grant.Template.TemplateId,(ushort)Math.Clamp(grant.Count,1u,ushort.MaxValue),IsGoldRewardCard(grant)));
                }
            }
            var player=new LocalRaidRewardPlayerView(member.Identity.Uid,(byte)i,LocalEntryPackets.EncodeCharacterName(member.Name),0,cards);
            if(party.Count>0)partyCards.Add(player with {Cards=party});
            if(!splitRewardChannels||cards.Count>0)players.Add(player);
        }
        var frames=ImmutableArray.CreateBuilder<(ushort,byte[])>();
        frames.Add((LocalRaidStagePackets.ResultOpcode,LocalRaidStagePackets.Result(LocalRaidStagePackets.ResultSuccess,stageIndex,clearSeconds)));
        if(partyCards.Count>0)
            frames.Add((LocalRaidStagePackets.RewardListOpcode,LocalRaidStagePackets.RewardList(LocalRaidStagePackets.PartyCardRewardKind,partyCards,client110)));
        if(!splitRewardChannels||players.Count>0)
            frames.Add((LocalRaidStagePackets.RewardListOpcode,LocalRaidStagePackets.RewardList(splitRewardChannels?LocalRaidStagePackets.IndividualRewardKind:stageIndex,players,client110)));
        return frames.ToImmutable();
    }

    public static (ushort Opcode,byte[] Body) FailureFrame(LocalRaidSharedRuntime runtime)
    {
        long freq=runtime.Origin.TimestampFrequency;
        long startTick=runtime.Mechanics.SharedSource?.PhaseStartedAtTick??runtime.Origin.StartedAtTick;
        uint elapsed=freq>0?(uint)Math.Clamp(Math.Max(0L,runtime.Stage.ClockTick-startTick)/freq,0L,uint.MaxValue):0u;
        return(LocalRaidStagePackets.ResultOpcode,LocalRaidStagePackets.Result(LocalRaidStagePackets.ResultFailure,runtime.Stage.Scope.StageIndex,elapsed));
    }

    private static byte IsGoldRewardCard(LocalAssetGrant grant)
        =>grant.Template.Kind!=LocalItemKind.Stackable
            ||grant.Template.TemplateId is 490021380 or 490022791 or 490023186 or 490021199 or 10316033
                or (>=490018410 and <=490018471)
            ||grant.Template.MonsterCard
            ||grant.Template.MythologyHash is not null
            ||grant.Attributes.EpicExchangeInstance
            ?(byte)1:(byte)0;

    public static byte WireDifficulty(LocalRaidDungeonDefinition prepared,IReadOnlyDictionary<int,int>? stageSymbols=null)
        =>prepared is {RaidType:7,Mode:LocalRaidMode.Normal}&&stageSymbols is not null
            ?(byte)Math.Clamp(stageSymbols.GetValueOrDefault(201),0,3)
            :prepared.Layout.Difficulty;

    public static IReadOnlyDictionary<int,int> EventStageSymbols(LocalRaidSharedRuntimeEvent occurrence,IReadOnlyDictionary<int,int> fallback)
    {
        StageExecutionState? latest=occurrence.Plans.IsDefaultOrEmpty?null:occurrence.Plans[^1].After;
        foreach(var step in occurrence.SourceEffects.OfType<LocalRaidSharedVmStepEffect>())
            if(latest is null||step.Plan.After.Version>=latest.Version)latest=step.Plan.After;
        return latest?.Symbols??fallback;
    }

    public static LocalDungeonWireRun WireRun(LocalRaidSharedRun run,LocalPlayerIdentity recipient,bool create,
        IReadOnlyDictionary<int,int>? stageSymbols=null)
    {
        if(!run.Members.Any(member=>member.Identity==recipient))throw new ProtocolException("Shared scene has no actual recipient");
        var layout=run.Prepared.Layout;var room=run.Room;
        // This is a recipient-bound wire mirror of the central run, never an
        // ordinary dungeon command or another run/actor allocation.
        var mirror=new LocalDungeonState(recipient.OwnerGuid,recipient.Epoch,recipient.Uid,LocalDungeonPhase.Loading,
            LocalRaidDungeonExecutor.Gate(run.Prepared.RaidType),[run.Prepared.Dungeon],layout,run.Seed)
            {RunId=run.RunId,Room=room,ActorFirst=run.ActorFirst};
        return new(layout.Id,layout.MazeIndex,layout.BossX,layout.BossY,room.X,room.Y,room.MapId,run.Seed,
            room.Monsters.Select(monster=>new LocalDungeonWireMonster(monster.Code,monster.Level,monster.Type)
                {AiScriptIndex=monster.AiScriptIndex,NativeSpawnIndex=monster.NativeSpawnIndex,HellPhase=monster.HellPhase}).ToArray(),
            LocalDungeonNavigation.ActorBase(mirror),create)
            {Difficulty=WireDifficulty(run.Prepared,stageSymbols),ChallengeStage=layout.ChallengeStage,
                Companions=room.Companions.Select(companion=>new LocalDungeonWireCompanion(companion.Code,companion.Level,companion.Type,companion.ScriptIndex)).ToArray()};
    }

    internal static IEnumerable<(ushort Opcode,byte[] Body)> PeerRooms110(LocalRaidSharedRun run,LocalPlayerIdentity recipient)
    {
        static bool Present(LocalRaidSharedRunMember m)=>m.Life is LocalRaidSharedMemberLife.Ready or LocalRaidSharedMemberLife.Dead
            &&m.PersonalScene is not ({Active:true} or {AwaitingParentLoad:true});
        if(run is not {Prepared:{RaidType:6,Mode:LocalRaidMode.Normal or LocalRaidMode.Hard},
                Members.Length:>1,Phase:LocalDungeonPhase.Ready}
            ||!run.Members.Any(m=>m.Identity==recipient&&Present(m)))yield break;
        var wire=WireRun(run,recipient,create:false);
        foreach(var peer in run.Members)
            if(peer.Identity!=recipient&&Present(peer))
                yield return (29,Client110DungeonPackets.RoomStateSharedN29(wire,peer.Slot));
    }

    private static byte? SceneRecipientSlot(LocalRaidSharedRun run,LocalPlayerIdentity recipient,bool individualMove)
    {
        // Shared runs retain the original physical slots even when another member has left.
        var member=run.Members.Single(row=>row.Identity==recipient);
        return individualMove||run.Members.Length>1?member.Slot:null;
    }

    public static ImmutableArray<(ushort Opcode,byte[] Body)> Scene(LocalRaidSharedRun run,LocalPlayerIdentity recipient,
        LocalAccountSnapshot account,RouteContext context,bool entry,bool prepareLoader,bool create,
        OzmaSanitySnapshot? sanity=null,IEnumerable<LocalRaidSharedRun>? runs=null,IReadOnlyDictionary<int,int>? stageSymbols=null,
        bool individualMove=false)
    {
        if(context.Client110Bridge)
            return Scene110(run,recipient,account,context,entry,prepareLoader,create,sanity,runs,stageSymbols,individualMove);
        var rows=ImmutableArray.CreateBuilder<(ushort,byte[])>();
        var actor=LocalEntryModule.View(account.Selected??throw new ProtocolException("Shared scene has no real account actor"));
        var recipientSlot=SceneRecipientSlot(run,recipient,individualMove);
        var wire=WireRun(run,recipient,create,stageSymbols);
        if(entry)
        {
            if(prepareLoader)rows.Add((27,LocalDungeonPackets.SelectorPreparation47()));
            rows.Add((5,LocalDungeonPackets.Permissions([run.Prepared.Dungeon])));
            rows.Add((2,LocalActorProjection.Mode0(context,actor)));
            rows.Add((2,LocalActorProjection.Mode1(context,actor)));
            rows.Add((28,LocalDungeonPackets.Info(wire)));
        }
        rows.Add((29,recipientSlot is {} slot?LocalDungeonPackets.StartShared(wire,slot):LocalDungeonPackets.Start(wire)));
        rows.Add((36,LocalEntryPackets.Fatigue(actor)));
        if(entry)
        {
            rows.Add((2,LocalActorProjection.Mode1(context,actor,full:true)));
            if(LocalBuffRegistrationModule.EntryEquipment(account,context.Session,client110:context.Client110Bridge) is {} equipment)rows.Add((1360,equipment));
            rows.AddRange(LocalSpecialAssetsModule.RuneRefresh(account.Selected!));
            rows.Add((120,LocalEntryPackets.TownScene()));
        }
        if(run.Source is {} source)
        {
            var sceneSymbols=source.NativeSymbols;
            if(!sceneSymbols.ContainsKey(302)
                &&source.Patterns.LastOrDefault(pattern=>pattern.CalculatedPatternHp is >=0) is {CalculatedPatternHp:{} patternHp})
                sceneSymbols=sceneSymbols.SetItem(302,patternHp);
            if(!sceneSymbols.IsEmpty)AppendSymbolSnapshot(rows,sceneSymbols);
        }
        if(entry&&run.Prepared.RaidType==2&&stageSymbols is not null)
            AppendFiendwarSymbolSnapshot(rows,stageSymbols);
        if(run.Prepared.RaidType==7&&sanity is not null)
            rows.Add((LocalRaidStagePackets.SanityInfoOpcode,SanityInfo(sanity,runs??[run])));
        return rows.ToImmutable();
    }

    public static ImmutableArray<(ushort Opcode,byte[] Body)> Scene110(LocalRaidSharedRun run,LocalPlayerIdentity recipient,
        LocalAccountSnapshot account,RouteContext context,bool entry,bool prepareLoader,bool create,
        OzmaSanitySnapshot? sanity=null,IEnumerable<LocalRaidSharedRun>? runs=null,IReadOnlyDictionary<int,int>? stageSymbols=null,
        bool individualMove=false)
    {
        var ctx110=context.Client110Bridge?context:context with {Client110Bridge=true};
        var rows=ImmutableArray.CreateBuilder<(ushort,byte[])>();
        var actor=LocalEntryModule.View(account.Selected??throw new ProtocolException("Shared 110CN scene has no real account actor"));
        var recipientSlot=SceneRecipientSlot(run,recipient,individualMove);
        var wire=WireRun(run,recipient,create,stageSymbols);
        if(entry)
        {
            if(prepareLoader)rows.Add((27,Client110DungeonPackets.EmptyN27()));
            rows.Add((5,LocalDungeonPackets.Permissions([run.Prepared.Dungeon])));
            rows.Add((2,LocalActorProjection.Mode0(ctx110,actor)));
            rows.Add((2,LocalActorProjection.Mode1(ctx110,actor)));
            // P0-1: Native 110CN N2 Mode1 clears worn slots when count==0 (0x3fca626..0x3fca67f);
            // immediately restore all committed worn equipment (incl. pet + N105 + 10B N103) before N28/N29.
            var wornAssets=ctx110.Session.Snapshot.Get<LocalAssetsSnapshot>();
            var validWornAssets=wornAssets is not null&&wornAssets.BelongsTo(account)?wornAssets:null;
            foreach(var (wornOpcode,wornBody) in Client110AssetsSkillsModule.BuildWornRestoreAfterMode1(
                account.Selected!,validWornAssets,petNames:ctx110.PetNames))
                rows.Add((wornOpcode,wornBody));
            if(LocalBuffRegistrationModule.EntryEquipment(account,ctx110.Session,validWornAssets,client110:true) is {} buffEquipment)
                rows.Add((1360,buffEquipment));
            rows.Add((28,Client110DungeonPackets.DungeonStateN28(wire)));
            rows.Add((Client110DungeonPackets.ConsumableUseLimitNoticeOpcode,Client110DungeonPackets.ConsumableUseLimitN1584()));
        }
        rows.Add((29,recipientSlot is {} slot?Client110DungeonPackets.RoomStateSharedN29(wire,slot):Client110DungeonPackets.RoomStateN29(wire)));
        rows.Add((36,Client110EntryPackets.Fatigue(actor)));
        if(entry)
            rows.Add((120,LocalEntryPackets.TownScene()));
        if(run.Source is {} source)
        {
            var sceneSymbols=source.NativeSymbols;
            if(!sceneSymbols.ContainsKey(302)
                &&source.Patterns.LastOrDefault(pattern=>pattern.CalculatedPatternHp is >=0) is {CalculatedPatternHp:{} patternHp})
                sceneSymbols=sceneSymbols.SetItem(302,patternHp);
            if(!sceneSymbols.IsEmpty)AppendSymbolSnapshot(rows,sceneSymbols);
        }
        if(entry&&run.Prepared.RaidType==2&&stageSymbols is not null)
            AppendFiendwarSymbolSnapshot(rows,stageSymbols);
        if(run.Prepared.RaidType==7&&sanity is not null)
            rows.Add((LocalRaidStagePackets.SanityInfoOpcode,SanityInfo(sanity,runs??[run])));
        return rows.ToImmutable();
    }

    public static ImmutableArray<(ushort Opcode,byte[] Body)> Plans(LocalRaidSharedRuntimeEvent occurrence,
        Guid? recipientRun,long recipientRoom,LocalRaidSharedRuntime? runtime=null)
    {
        var rows=ImmutableArray.CreateBuilder<(ushort,byte[])>();
        if(occurrence.Kind==LocalRaidSharedRuntimeEventKind.MemberDisconnected&&occurrence.Actor is {} offActor)
            rows.Add((LocalRaidStagePackets.MemberStateOpcode,LocalRaidStagePackets.MemberState(offActor.Uid,0)));
        else if(occurrence.Kind==LocalRaidSharedRuntimeEventKind.MemberRejoined&&occurrence.Actor is {} onActor)
            rows.Add((LocalRaidStagePackets.MemberStateOpcode,LocalRaidStagePackets.MemberState(onActor.Uid,1)));
        AppendParticipations(occurrence,runtime,rows);
        var symbols=new List<LocalRaidPairView>();var keys=new HashSet<int>();
        var fwSymbols=new List<LocalRaidPairView>();var fwKeys=new HashSet<int>();
        var emitted=new Dictionary<uint,uint>();
        void Flush()
        {
            if(symbols.Count>0){rows.Add((LocalRaidStagePackets.SymbolsOpcode,LocalRaidStagePackets.Symbols(symbols)));symbols.Clear();keys.Clear();}
            if(fwSymbols.Count>0)
            {
                foreach(var body in LocalRaidFiendwarPackets.Symbols(fwSymbols))rows.Add((LocalRaidFiendwarPackets.SymbolsOpcode,body));
                fwSymbols.Clear();fwKeys.Clear();
            }
        }
        void EmitSymbol(int key,int value)
        {
            uint wireKey=unchecked((uint)key),wireValue=unchecked((uint)value);
            rows.Add((LocalRaidStagePackets.SymbolsOpcode,LocalRaidStagePackets.Symbols([new(wireKey,wireValue)])));
            if(runtime?.Stage.Scope.RaidType==2&&key is >=81 and <=129)
                foreach(var body in LocalRaidFiendwarPackets.Symbols([new(wireKey,wireValue)]))
                    rows.Add((LocalRaidFiendwarPackets.SymbolsOpcode,body));
            emitted[wireKey]=wireValue;
        }
        void AppendPlan(StageExecutionPlan plan)
        {
            foreach(var request in plan.OrderedRequests)
            {
                if(request is StageSymbolChangedRequest symbol)
                {
                    if(plan.Scope.RaidType==1&&symbol.Symbol.Key==139&&symbol.After==2)continue;
                    if(!keys.Add(symbol.Symbol.Key)){Flush();keys.Add(symbol.Symbol.Key);}
                    uint wireKey=unchecked((uint)symbol.Symbol.Key),wireValue=unchecked((uint)symbol.After);
                    symbols.Add(new(wireKey,wireValue));emitted[wireKey]=wireValue;
                    if(plan.Scope.RaidType==2&&symbol.Symbol.Key is >=81 and <=129)
                    {
                        if(!fwKeys.Add(symbol.Symbol.Key)){Flush();fwKeys.Add(symbol.Symbol.Key);}
                        fwSymbols.Add(new(wireKey,wireValue));
                    }
                    if(symbols.Count==255||fwSymbols.Count==255)Flush();
                }
                else if(request is StageDungeonStateChangedRequest dungeon)
                {
                    Flush();rows.Add((LocalRaidStagePackets.DungeonStateOpcode,
                        LocalRaidStagePackets.DungeonState(checked((uint)dungeon.Dungeon.Value),0,(byte)dungeon.After)));
                }
                else if(request is StageTimerScheduledRequest scheduled)
                {
                    if(IsPreySpawnClock(plan.Scope.RaidType,scheduled.Timer.Key))continue;
                    if(runtime is not null)
                    {
                        if(!TryMapTimerKey(plan.Scope.RaidType,scheduled.Timer.Key,out sbyte sKind,out uint sIndex))continue;
                        Flush();
                        var (deadlineUnix,relSec)=ComputeTimerValues(runtime.Origin,plan.After.ClockTick,scheduled.Timer.DueTick);
                        rows.Add((LocalRaidStagePackets.TimerOpcode,LocalRaidStagePackets.Timer(sKind,sIndex,deadlineUnix,relSec)));
                    }
                    else if(plan.Scope.RaidType==3)
                    {
                        Flush();
                        rows.Add((LocalRaidStagePackets.TimerOpcode,LocalRaidStagePackets.Timer(
                            checked((sbyte)scheduled.Timer.Key.RawA),checked((uint)scheduled.Timer.Key.RawB),0,(uint)Math.Max(0,scheduled.Timer.RawDuration))));
                    }
                }
                else if(request is StageTimerResetRequest reset)
                {
                    if(IsPreySpawnClock(plan.Scope.RaidType,reset.Key))continue;
                    if(runtime is not null)
                    {
                        if(!TryMapTimerKey(plan.Scope.RaidType,reset.Key,out sbyte rKind,out uint rIndex))continue;
                        Flush();
                        rows.Add((LocalRaidStagePackets.TimerOpcode,LocalRaidStagePackets.Timer(rKind,rIndex,0,0)));
                    }
                    else if(plan.Scope.RaidType==3)
                    {
                        Flush();
                        rows.Add((LocalRaidStagePackets.TimerOpcode,LocalRaidStagePackets.Timer(
                            checked((sbyte)reset.Key.RawA),checked((uint)reset.Key.RawB),0,0)));
                    }
                }
            }
            Flush();
        }
        bool TargetsRecipient(ImmutableArray<LocalRaidSharedRunFence> targets)
            =>recipientRun is {} runId&&targets.Any(target=>target.RunId==runId&&target.RoomGeneration==recipientRoom);
        var phaseTransition=occurrence.SourceEffects.OfType<LocalRaidSharedPhaseEffect>()
            .LastOrDefault(phase=>phase.NextStage is not null&&occurrence.PhaseGeneration>phase.Scope.PhaseGeneration);
        var nextStageState=phaseTransition is {NextStage:{} nextIndex}
            ?occurrence.SourceEffects.OfType<LocalRaidSharedVmStepEffect>()
                .LastOrDefault(step=>step.Scope.PhaseGeneration==occurrence.PhaseGeneration&&step.Scope.StageIndex==nextIndex)?.Plan.After
            :null;
        bool hasTerminalEnd=occurrence.SourceEffects.OfType<LocalRaidSharedEndedEffect>().Any();
        foreach(var plan in occurrence.Plans)AppendPlan(plan);
        foreach(var effect in occurrence.SourceEffects)
        {
            if(effect is LocalRaidSharedVmStepEffect step)
            {
                if(nextStageState is not null&&step.Scope.PhaseGeneration==occurrence.PhaseGeneration)continue;
                AppendPlan(step.Plan);
            }
            else if(effect is LocalRaidSharedNativeSymbolEffect {Reassert:true} symbol
                &&(symbol.Targets.IsEmpty||TargetsRecipient(symbol.Targets)))
            {
                if(nextStageState is not null&&symbol.Scope.PhaseGeneration==occurrence.PhaseGeneration
                    &&emitted.TryGetValue(unchecked((uint)symbol.Symbol.Key),out uint asserted)&&asserted==unchecked((uint)symbol.After))continue;
                EmitSymbol(symbol.Symbol.Key,symbol.After);
            }
            else if(effect is LocalRaidSharedPreyDebuffEffect debuff&&TargetsRecipient(debuff.Targets))
            {
                uint triggerKey=unchecked((uint)debuff.Trigger.Key);
                if(!emitted.TryGetValue(triggerKey,out uint prior)||unchecked((int)prior)<=0)
                {
                    int triggerValue=occurrence.SourceEffects.OfType<LocalRaidSharedNativeSymbolEffect>()
                        .LastOrDefault(item=>item.EvidenceId==debuff.EvidenceId&&item.Symbol.Key==debuff.Trigger.Key&&item.After>0)?.After??1;
                    EmitSymbol(debuff.Trigger.Key,triggerValue);
                }
            }
            else if(effect is LocalRaidSharedPatternEffect patternEffect&&TargetsRecipient(patternEffect.Targets))
            {
                var pattern=patternEffect.Pattern;
                if(pattern.CalculatedPatternHp is >=0 and int hp
                    &&(!emitted.TryGetValue(302,out uint lastHp)||lastHp!=unchecked((uint)hp)))
                    EmitSymbol(302,hp);
                if(pattern.NativePatternKey is (246 or 247 or 248) and int patternKey
                    &&(!emitted.TryGetValue((uint)patternKey,out uint lastPattern)||unchecked((int)lastPattern)<=0))
                    EmitSymbol(patternKey,1);
                if(pattern.Kind==OzmaDomainKind.EmblemSelected
                    &&pattern.Targets is [{NativePartyIndex:>=1 and <=3 and byte group}]
                    &&(!emitted.TryGetValue(249,out uint lastEmblem)||lastEmblem!=group))
                    EmitSymbol(249,group);
                if(pattern.Kind==OzmaDomainKind.CounterStarted
                    &&(!emitted.TryGetValue(255,out uint lastCounter)||unchecked((int)lastCounter)<=0))
                    EmitSymbol(255,1);
            }
            else if(effect is LocalRaidSharedPhaseEffect {NextStage:{} next} phase&&occurrence.PhaseGeneration>phase.Scope.PhaseGeneration)
            {
                rows.Add((LocalRaidPackets.StateOpcode,LocalRaidPackets.State(2,checked((sbyte)next))));
                if(ReferenceEquals(phase,phaseTransition)&&nextStageState is not null)
                {
                    emitted.Clear();
                    AppendSymbolSnapshot(rows,nextStageState.Symbols,nextStageState.Scope.RaidType);
                    foreach(var pair in nextStageState.Symbols)emitted[unchecked((uint)pair.Key)]=unchecked((uint)pair.Value);
                    AppendDungeonSnapshot(rows,nextStageState.Dungeons);
                    if(runtime is not null)
                    {
                        AppendParticipationSnapshot(rows,runtime,nextStageState.Dungeons.Keys,[]);
                        if(nextStageState.Scope.RaidType==6)
                        {
                            if(!HasActiveMappedTimer(nextStageState,14,99999))
                                rows.Add((LocalRaidStagePackets.TimerOpcode,LocalRaidStagePackets.Timer(14,99999,0,0)));
                            if(!HasActiveMappedTimer(nextStageState,13,99999))
                                rows.Add((LocalRaidStagePackets.TimerOpcode,LocalRaidStagePackets.Timer(13,99999,0,0)));
                        }
                        AppendActiveTimers(rows,runtime.Origin,nextStageState);
                        if(TryComputePhaseRemainingSeconds(runtime.Origin,runtime.Mechanics.SharedSource,nextStageState.ClockTick,out uint phaseRemain))
                            rows.Add((LocalRaidStagePackets.RemainingOpcode,LocalRaidStagePackets.Remaining(0,phaseRemain)));
                    }
                }
            }
            else if(effect is LocalRaidSharedPhaseEffect breakPhase&&occurrence.PhaseGeneration<=breakPhase.Scope.PhaseGeneration&&!hasTerminalEnd)
            {
                rows.Add((LocalRaidPackets.StateOpcode,LocalRaidPackets.State(3,0)));
                if(runtime is not null)
                {
                    long nowTick=occurrence.Plans.LastOrDefault()?.After.ClockTick??runtime.Stage.ClockTick;
                    long breakDue=runtime.Mechanics.SharedSource?.NextPhaseAtTick??breakPhase.AtTick;
                    if(HasFiniteDeadline(breakDue))
                    {
                        var (breakDeadlineUnix,breakRemainSec)=ComputeTimerValues(runtime.Origin,nowTick,breakDue);
                        rows.Add((LocalRaidStagePackets.TimerOpcode,LocalRaidStagePackets.Timer(14,99999,breakDeadlineUnix,breakRemainSec)));
                        if(breakPhase.Scope.RaidType==6)
                            rows.Add((LocalRaidStagePackets.TimerOpcode,LocalRaidStagePackets.Timer(13,99999,breakDeadlineUnix,breakRemainSec)));
                        rows.Add((LocalRaidStagePackets.RemainingOpcode,LocalRaidStagePackets.Remaining(1,breakRemainSec)));
                    }
                }
            }
        }
        if(runtime is {Stage.Scope.RaidType:7,Mechanics.Sanity:{} sanity}&&HasSanityEvent(occurrence))
            rows.Add((LocalRaidStagePackets.SanityInfoOpcode,SanityInfo(sanity,occurrence.RunsAfter.IsEmpty?runtime.Runs.Values:occurrence.RunsAfter)));
        return rows.ToImmutable();
    }

    public static LocalDungeonWireRun PersonalWireRun(LocalRaidSharedRun parent,LocalRaidSharedPersonalScene scene,
        LocalPlayerIdentity recipient,IReadOnlyDictionary<int,int>? stageSymbols=null)
    {
        if(scene.Fence.Member!=LocalRaidSharedAdmissionRules.Identity(recipient)||scene.Fence.Parent.RunId!=parent.RunId)
            throw new ProtocolException("Personal scene has no exact real recipient or parent run");
        var layout=parent.Prepared.Layout;var room=scene.Room;
        return new(layout.Id,layout.MazeIndex,layout.BossX,layout.BossY,room.X,room.Y,room.MapId,parent.Seed,
            room.Monsters.Select(monster=>new LocalDungeonWireMonster(monster.Code,monster.Level,monster.Type)
                {AiScriptIndex=monster.AiScriptIndex,NativeSpawnIndex=monster.NativeSpawnIndex,HellPhase=monster.HellPhase}).ToArray(),scene.ActorFirst)
            {Difficulty=WireDifficulty(parent.Prepared,stageSymbols),ChallengeStage=layout.ChallengeStage,
                Companions=room.Companions.Select(companion=>new LocalDungeonWireCompanion(companion.Code,companion.Level,companion.Type,companion.ScriptIndex)).ToArray()};
    }

    public static byte[] PersonalRoom(LocalRaidSharedRun parent,LocalRaidSharedPersonalScene scene,LocalPlayerIdentity recipient,
        IReadOnlyDictionary<int,int>? stageSymbols=null,bool client110=false)
    {
        var wire=PersonalWireRun(parent,scene,recipient,stageSymbols);
        byte slot=parent.Members.Single(member=>member.Identity==recipient).Slot;
        return client110?Client110DungeonPackets.RoomStateSharedN29(wire,slot):LocalDungeonPackets.StartShared(wire,slot);
    }

    public static ImmutableArray<(ushort Opcode,byte[] Body)> Initial(LocalRaidSharedRuntime runtime,long? now=null)
    {
        var result=ImmutableArray.CreateBuilder<(ushort,byte[])>();
        var stage=runtime.Reservation.InitialStage;
        var mechanics=runtime.Reservation.InitialMechanics;
        var (state,substate)=RaidState(stage,mechanics.SharedSource);
        result.Add((LocalRaidPackets.StateOpcode,LocalRaidPackets.State(state,substate)));
        var image=runtime.Reservation.InitializationImage;
        long nowTick=now??image.ClockTick;
        var preparation=runtime.Mechanics.SharedSource;
        if(stage.Scope.StageIndex==0&&!stage.Cleared&&preparation is {PreparationStarted:false,StartAtTick:{} startTick}&&HasFiniteDeadline(startTick)&&startTick>nowTick)
        {
            result.Add((LocalRaidPackets.PrepareOpcode,LocalRaidPackets.Prepare()));
            var (deadlineUnix,prepRemainSec)=ComputeTimerValues(runtime.Origin,nowTick,startTick);
            result.Add((LocalRaidStagePackets.TimerOpcode,LocalRaidStagePackets.Timer(7,99999,deadlineUnix,prepRemainSec)));
            result.Add((LocalRaidStagePackets.RemainingOpcode,LocalRaidStagePackets.Remaining(1,prepRemainSec)));
        }
        else if(!stage.Cleared&&(stage.Scope.StageIndex>0||mechanics.SharedSource is {PreparationStarted:true})
            &&TryComputePhaseRemainingSeconds(runtime.Origin,mechanics.SharedSource,nowTick,out uint phaseRemain))
        {
            result.Add((LocalRaidStagePackets.RemainingOpcode,LocalRaidStagePackets.Remaining(0,phaseRemain)));
        }
        else if(mechanics.SharedSource is null)
        {
            AppendActiveTimers(result,runtime.Origin,stage,zeroDeadlineForPrey:true);
        }
        foreach(var chunk in image.Symbols.Chunk(255))result.Add((LocalRaidStagePackets.SymbolsOpcode,
            LocalRaidStagePackets.Symbols(chunk.Select(row=>new LocalRaidPairView(checked((uint)row.Symbol.Key),unchecked((uint)row.Value))).ToArray())));
        foreach(var chunk in image.Dungeons.Chunk(255))result.Add((LocalRaidStagePackets.DungeonStatesOpcode,
            LocalRaidStagePackets.DungeonStates(0,chunk.Select(row=>new LocalRaidDungeonStateView(checked((uint)row.Dungeon.Value),(byte)row.After)).ToArray(),0)));
        AppendParticipationSnapshot(result,runtime,image.Dungeons.Select(row=>row.Dungeon),[]);
        if(stage.Scope.RaidType==2)
        {
            result.Add((LocalRaidFiendwarPackets.StateOpcode,LocalRaidFiendwarPackets.State(state,unchecked((byte)substate))));
            AppendFiendwarSymbolSnapshot(result,stage.Symbols);
            result.AddRange(FiendwarBoardSnapshot(runtime,stage,mechanics.FiendwarDomain,clearBoard:true));
        }
        if(stage.Scope.RaidType==7&&mechanics.Sanity is {} initialSanity)
            result.Add((LocalRaidStagePackets.SanityInfoOpcode,SanityInfo(initialSanity)));
        return result.ToImmutable();
    }

    public static ImmutableArray<(ushort Opcode,byte[] Body)> Current(LocalRaidSharedRuntime runtime,long? now=null)
    {
        var result=ImmutableArray.CreateBuilder<(ushort,byte[])>();
        var (state,substate)=RaidState(runtime);
        result.Add((LocalRaidPackets.StateOpcode,LocalRaidPackets.State(state,substate)));
        AppendSymbolSnapshot(result,runtime.Stage.Symbols,runtime.Stage.Scope.RaidType);
        AppendDungeonSnapshot(result,runtime.Stage.Dungeons);
        AppendParticipationSnapshot(result,runtime,runtime.Stage.Dungeons.Keys,runtime.Runs.Values);
        foreach(ushort disconnectedUid in runtime.DisconnectedMembers.Values.Select(member=>member.Uid).Distinct().Order())
            result.Add((LocalRaidStagePackets.MemberStateOpcode,LocalRaidStagePackets.MemberState(disconnectedUid,0)));
        long nowTick=now??runtime.Stage.ClockTick;
        var source=runtime.Mechanics.SharedSource;
        if(runtime.Stage.Scope.StageIndex==0&&!runtime.Stage.Cleared&&source is {PreparationStarted:false,StartAtTick:{} startTick}&&HasFiniteDeadline(startTick)&&startTick>nowTick)
        {
            // Late recipients resume the remaining time without restarting the full animation.
            var (deadlineUnix,prepRemainSec)=ComputeTimerValues(runtime.Origin,nowTick,startTick);
            result.Add((LocalRaidStagePackets.TimerOpcode,LocalRaidStagePackets.Timer(7,99999,deadlineUnix,prepRemainSec)));
            result.Add((LocalRaidStagePackets.RemainingOpcode,LocalRaidStagePackets.Remaining(1,prepRemainSec)));
        }
        else if(runtime.Stage.Cleared&&source?.NextPhaseAtTick is {} breakDue&&HasFiniteDeadline(breakDue))
        {
            var (breakDeadlineUnix,breakRemainSec)=ComputeTimerValues(runtime.Origin,nowTick,breakDue);
            result.Add((LocalRaidStagePackets.TimerOpcode,LocalRaidStagePackets.Timer(14,99999,breakDeadlineUnix,breakRemainSec)));
            if(runtime.Stage.Scope.RaidType==6)
                result.Add((LocalRaidStagePackets.TimerOpcode,LocalRaidStagePackets.Timer(13,99999,breakDeadlineUnix,breakRemainSec)));
            result.Add((LocalRaidStagePackets.RemainingOpcode,LocalRaidStagePackets.Remaining(1,breakRemainSec)));
        }
        else if(!runtime.Stage.Cleared&&(runtime.Stage.Scope.StageIndex>0||source is {PreparationStarted:true})
            &&TryComputePhaseRemainingSeconds(runtime.Origin,source,nowTick,out uint phaseRemain))
        {
            result.Add((LocalRaidStagePackets.RemainingOpcode,LocalRaidStagePackets.Remaining(0,phaseRemain)));
        }
        AppendActiveTimers(result,runtime.Origin,runtime.Stage);
        foreach(var pair in runtime.PreyPartyTargets.OrderBy(p=>p.Key))
            result.Add((LocalRaidPackets.PreyNoticeOpcode,LocalRaidPackets.PreyTargetNotice(1,pair.Key,checked((uint)pair.Value))));
        if(runtime.Stage.Scope.RaidType==2)
        {
            result.Add((LocalRaidFiendwarPackets.StateOpcode,LocalRaidFiendwarPackets.State(state,unchecked((byte)substate))));
            AppendFiendwarSymbolSnapshot(result,runtime.Stage.Symbols);
            result.AddRange(FiendwarBoardSnapshot(runtime,runtime.Stage,runtime.Mechanics.FiendwarDomain,clearBoard:true));
        }
        if(runtime.Stage.Scope.RaidType==7&&runtime.Mechanics.Sanity is {} sanity)
            result.Add((LocalRaidStagePackets.SanityInfoOpcode,SanityInfo(sanity,runtime.Runs.Values)));
        return result.ToImmutable();
    }

    // These four source-declared ordinary timers drive server reserve/spawn
    // rules. Their position/deadline are projected by symbols 220..223.
    // N583's matched consumer sign-extends one byte; no native key for 500
    // has been recovered. Keep the VM timer, omit only this source clock.
    private static bool IsPreySpawnClock(byte raidType,StageTimerKey key)=>raidType==3
        &&key.Family==StageTimerFamily.Ordinary&&key.RawA==500&&key.RawB is 4993 or 4994 or 291100388 or 291100389;

    private static bool TryMapTimerKey(byte raidType,StageTimerKey key,out sbyte keyKind,out uint keyIndex)
    {
        if(raidType==2&&key.Family==StageTimerFamily.Named){keyKind=0;keyIndex=0;return false;}
        if(!IsPreySpawnClock(raidType,key)&&key.RawA is >=sbyte.MinValue and <=sbyte.MaxValue&&key.RawB>=0)
        {
            keyKind=(sbyte)key.RawA;
            keyIndex=(uint)key.RawB;
            return true;
        }
        keyKind=0;keyIndex=0;return false;
    }

    private static bool HasActiveMappedTimer(StageExecutionState stage,sbyte keyKind,uint keyIndex)
    {
        foreach(var timer in stage.Timers.Values)
        {
            if(timer.DueTick<=stage.ClockTick||!TryMapTimerKey(stage.Scope.RaidType,timer.Key,out sbyte mappedKind,out uint mappedIndex))continue;
            if(mappedKind==keyKind&&mappedIndex==keyIndex)return true;
        }
        return false;
    }

    private static void AppendActiveTimers(ImmutableArray<(ushort Opcode,byte[] Body)>.Builder rows,
        LocalRaidRuntimeOrigin origin,StageExecutionState stage,bool zeroDeadlineForPrey=false)
    {
        foreach(var timer in stage.Timers.Values.OrderBy(t=>t.Sequence))
        {
            if(timer.DueTick<=stage.ClockTick||!TryMapTimerKey(stage.Scope.RaidType,timer.Key,out sbyte keyKind,out uint keyIndex))continue;
            var (deadlineUnix,relSec)=ComputeTimerValues(origin,stage.ClockTick,timer.DueTick);
            if(zeroDeadlineForPrey&&stage.Scope.RaidType==3)deadlineUnix=0;
            rows.Add((LocalRaidStagePackets.TimerOpcode,LocalRaidStagePackets.Timer(keyKind,keyIndex,deadlineUnix,relSec)));
        }
    }

    private static ushort[] OccupyingUids(LocalRaidSharedRun run)
        =>run.Members.Where(member=>member.Life!=LocalRaidSharedMemberLife.Exited).Select(member=>member.Identity.Uid).ToArray();

    private static void AppendParticipationSnapshot(ImmutableArray<(ushort Opcode,byte[] Body)>.Builder rows,
        LocalRaidSharedRuntime runtime,IEnumerable<StageDungeonId> stageDungeons,IEnumerable<LocalRaidSharedRun> runs)
    {
        var active=runs.Where(run=>run.Occupies).OrderBy(run=>run.PartyIndex).ToArray();
        IEnumerable<uint> dungeons=active.Select(run=>run.Prepared.Dungeon);
        if(runtime.Reservation.Program is {RaidType:6,Mode:LocalRaidMode.Guide or LocalRaidMode.Normal or LocalRaidMode.Hard})
            dungeons=dungeons.Concat(stageDungeons.Select(id=>checked((uint)id.Value)));

        // N571 removes named UIDs (0) or appends a party (2). Remove first so replay is idempotent.
        var roster=runtime.Reservation.InitializationImage.Members;
        var removals=dungeons.Distinct().Order().Select(id=>new LocalRaidDungeonParticipationView(id,0,roster));
        var additions=active.Select(run=>new LocalRaidDungeonParticipationView(run.Prepared.Dungeon,2,OccupyingUids(run)));
        foreach(var chunk in removals.Concat(additions).Chunk(255))
            rows.Add((LocalRaidStagePackets.ParticipationOpcode,LocalRaidStagePackets.Participation(chunk)));
    }

    private static ushort[] ClearParticipantUids(LocalRaidSharedRun run,LocalRaidSharedRuntime? runtime)
    {
        var occupying=OccupyingUids(run);
        if(occupying.Length>0)return occupying;
        return run.Members.Where(member=>runtime?.RetiredBindings.Contains(member.Identity)!=true)
            .Select(member=>member.Identity.Uid).ToArray();
    }

    private static LocalRaidSharedRun? FindAfterRun(LocalRaidSharedRuntimeEvent occurrence,Guid runId)
        =>occurrence.RunsAfter.FirstOrDefault(run=>run.RunId==runId)
            ??(occurrence.RunAfter?.RunId==runId?occurrence.RunAfter:null);

    private static void AppendParticipations(LocalRaidSharedRuntimeEvent occurrence,LocalRaidSharedRuntime? runtime,
        ImmutableArray<(ushort Opcode,byte[] Body)>.Builder rows)
    {
        var participations=new List<LocalRaidDungeonParticipationView>();
        var handled=new HashSet<Guid>();
        if(occurrence.Kind==LocalRaidSharedRuntimeEventKind.Enter&&occurrence.RunAfter is {} entered)
        {
            handled.Add(entered.RunId);
            if(entered.Occupies)participations.Add(new(entered.Prepared.Dungeon,1,OccupyingUids(entered)));
        }
        else if(occurrence.Kind is LocalRaidSharedRuntimeEventKind.Clear or LocalRaidSharedRuntimeEventKind.SirocoTerminal
            &&occurrence.RunAfter is {Cleared:true} cleared)
        {
            handled.Add(cleared.RunId);
            participations.Add(new(cleared.Prepared.Dungeon,4,ClearParticipantUids(cleared,runtime)));
            RemoveExited(cleared,0);
        }
        foreach(var kick in occurrence.SourceEffects.OfType<LocalRaidSharedKickEffect>())
        {
            if(kick.Targets.IsEmpty)
                participations.Add(new(checked((uint)kick.Dungeon.Value),kick.Policy==StageKickPolicy.Clear?(byte)4:(byte)3,[]));
            foreach(var target in kick.Targets)
            {
                if(!handled.Add(target.RunId)||FindAfterRun(occurrence,target.RunId) is not {Entered:true} kicked)continue;
                if(kick.Policy==StageKickPolicy.Clear)
                    participations.Add(new(kicked.Prepared.Dungeon,4,ClearParticipantUids(kicked,runtime)));
                RemoveExited(kicked,kicked.Cleared||kick.Policy==StageKickPolicy.Clear?(byte)0:(byte)3);
            }
        }
        var returns=occurrence.SourceEffects.OfType<LocalRaidSharedReturnEffect>()
            .ToLookup(effect=>effect.Run.RunId,effect=>effect.Member.Uid);
        if(occurrence.Kind is LocalRaidSharedRuntimeEventKind.Return or LocalRaidSharedRuntimeEventKind.Retire
            &&occurrence.RunAfter is {Entered:true} returned&&handled.Add(returned.RunId))
        {
            byte kind=returned.Cleared||returned.AreaTransition?(byte)0:(byte)3;
            if(!returned.AreaTransition&&!(returned.Cleared&&!returned.Occupies)&&occurrence.Kind==LocalRaidSharedRuntimeEventKind.Return&&occurrence.Actor is {} actor)
                participations.Add(new(returned.Prepared.Dungeon,kind,returns[returned.RunId].Append(actor.Uid).Distinct().ToArray()));
            else RemoveExited(returned,kind);
        }
        foreach(var group in returns)
        {
            if(!handled.Add(group.Key)||FindAfterRun(occurrence,group.Key) is not {Entered:true} run)continue;
            participations.Add(new(run.Prepared.Dungeon,run.Cleared?(byte)0:(byte)3,group.Distinct().ToArray()));
        }

        void RemoveExited(LocalRaidSharedRun run,byte kind)
        {
            var exited=run.Members.Where(member=>member.Life==LocalRaidSharedMemberLife.Exited)
                .Select(member=>member.Identity.Uid).ToArray();
            if(exited.Length>0)participations.Add(new(run.Prepared.Dungeon,kind,exited));
        }
        foreach(var chunk in participations.Chunk(255))
            rows.Add((LocalRaidStagePackets.ParticipationOpcode,LocalRaidStagePackets.Participation(chunk)));
    }

    private static bool HasSanityEvent(LocalRaidSharedRuntimeEvent occurrence)
        =>occurrence.Plans.Any(plan=>plan.OrderedRequests.Any(req=>req is LocalRaidSanityEffect))
            ||occurrence.SourceEffects.Any(effect=>effect is LocalRaidSharedSanityCoinEffect
                or LocalRaidSharedPersonalSanityEffect
                or LocalRaidSharedPersonalSceneEnteredEffect
                or LocalRaidSharedPersonalSceneReturnedEffect
                or LocalRaidSharedPhaseEffect
                ||effect is LocalRaidSharedVmStepEffect step&&step.Plan.OrderedRequests.Any(req=>req is LocalRaidSanityEffect));

    private static void AppendSymbolSnapshot(ImmutableArray<(ushort Opcode,byte[] Body)>.Builder rows,
        IReadOnlyDictionary<int,int> symbols,byte raidType=255)
    {
        var filtered=raidType==1?symbols.Where(pair=>!(pair.Key==139&&pair.Value==2)):symbols;
        foreach(var chunk in filtered.OrderBy(pair=>pair.Key).Chunk(255))
            rows.Add((LocalRaidStagePackets.SymbolsOpcode,
                LocalRaidStagePackets.Symbols(chunk.Select(pair=>new LocalRaidPairView(unchecked((uint)pair.Key),unchecked((uint)pair.Value))).ToArray())));
    }

    private static void AppendDungeonSnapshot(ImmutableArray<(ushort Opcode,byte[] Body)>.Builder rows,
        IReadOnlyDictionary<StageDungeonId,StageDungeonState> dungeons)
    {
        foreach(var chunk in dungeons.OrderBy(pair=>pair.Key.Value).Chunk(255))
            rows.Add((LocalRaidStagePackets.DungeonStatesOpcode,
                LocalRaidStagePackets.DungeonStates(0,chunk.Select(pair=>new LocalRaidDungeonStateView(checked((uint)pair.Key.Value),(byte)pair.Value)).ToArray(),0)));
    }

    private sealed record FiendwarBoardView(
        ImmutableDictionary<ushort,(byte Area,uint Value)> Users,
        ImmutableDictionary<byte,(uint Id,sbyte Kind)> Monsters,
        ImmutableDictionary<byte,(uint Id,sbyte Kind,uint Difficulty)> Enemies,
        ImmutableDictionary<(byte Area,byte Type),(uint EndUnix,uint Duration)> Timers,
        ImmutableHashSet<byte> Warnings,
        byte MerchantArea);

    private static void AppendFiendwarSymbolSnapshot(ImmutableArray<(ushort Opcode,byte[] Body)>.Builder rows,IReadOnlyDictionary<int,int> symbols)
    {
        var pairs=symbols.Where(p=>p.Key is >=81 and <=129).OrderBy(p=>p.Key)
            .Select(p=>new LocalRaidPairView(unchecked((uint)p.Key),unchecked((uint)p.Value))).ToArray();
        if(pairs.Length==0)return;
        foreach(var body in LocalRaidFiendwarPackets.Symbols(pairs))
            rows.Add((LocalRaidFiendwarPackets.SymbolsOpcode,body));
    }

    private static bool TryMapFiendwarTimerType(StageTimerKey key,out byte area,out byte timerType)
    {
        area=0;timerType=0;
        if(key.Family!=StageTimerFamily.Named||key.RawA is <1 or >byte.MaxValue)return false;
        timerType=key.Name switch
        {
            "move_enemy"=>0,
            "create_monster"=>1,
            "activate_radar"=>2,
            "activate_battery"=>3,
            "top_create_enemy"=>4,
            "mid_create_enemy"=>5,
            "bot_create_enemy"=>6,
            "top_restore_center"=>7,
            "mid_restore_center"=>8,
            "bot_restore_center"=>9,
            "warning_enemy"=>10,
            "delete_monster"=>11,
            _=>byte.MaxValue
        };
        if(timerType==byte.MaxValue)return false;
        area=(byte)key.RawA;
        return true;
    }

    private static FiendwarBoardView BuildFiendwarBoardView(LocalRaidSharedRuntime runtime,StageExecutionState stage,FiendwarDomainSnapshot? fwDom)
    {
        if(fwDom is null)
            return new(ImmutableDictionary<ushort,(byte,uint)>.Empty,ImmutableDictionary<byte,(uint,sbyte)>.Empty,
                ImmutableDictionary<byte,(uint,sbyte,uint)>.Empty,ImmutableDictionary<(byte,byte),(uint,uint)>.Empty,
                ImmutableHashSet<byte>.Empty,0);
        var program=runtime.Reservation.Program;
        int baseArea=FiendwarDomainPlanner.BaseArea(program);
        bool revealed=stage.Symbols.GetValueOrDefault(81)!=0;
        var users=ImmutableDictionary.CreateBuilder<ushort,(byte Area,uint Value)>();
        foreach(var (uid,areaInt) in fwDom.MemberAreas)
        {
            byte area=(byte)Math.Clamp(areaInt,0,byte.MaxValue);
            uint jailVal=0;
            if(areaInt==baseArea&&fwDom.MemberJailedUntilTick.TryGetValue(uid,out long until)&&until>stage.ClockTick)
                jailVal=ComputeTimerValues(runtime.Origin,stage.ClockTick,until).DeadlineUnixSeconds;
            users[uid]=(area,jailVal);
        }
        var monsters=ImmutableDictionary.CreateBuilder<byte,(uint Id,sbyte Kind)>();
        foreach(var (areaInt,mon) in fwDom.Monsters)
        {
            if(areaInt is <1 or >byte.MaxValue)continue;
            monsters[(byte)areaInt]=(mon.Id,revealed?mon.Kind:(sbyte)0);
        }
        var enemies=ImmutableDictionary.CreateBuilder<byte,(uint Id,sbyte Kind,uint Difficulty)>();
        foreach(var (areaInt,enemy) in fwDom.Enemies)
        {
            if(areaInt is <1 or >byte.MaxValue)continue;
            enemies[(byte)areaInt]=(enemy.Id,revealed?enemy.Kind:(sbyte)0,enemy.Difficulty);
        }
        if(!program.Stages.IsDefaultOrEmpty)
        {
            foreach(var areaDef in program.Stages[0].Areas)
            {
                if(areaDef.Index is <1 or >byte.MaxValue)continue;
                byte bArea=(byte)areaDef.Index;
                if(enemies.ContainsKey(bArea))continue;
                if(FiendwarDomainPlanner.HasFacilityStanding(stage,fwDom,areaDef,out sbyte facKind))
                    enemies[bArea]=(0x10000u+(uint)areaDef.Index,facKind,FiendwarDomainPlanner.MinDifficulty);
            }
        }
        var timers=ImmutableDictionary.CreateBuilder<(byte Area,byte Type),(uint EndUnix,uint Duration)>();
        foreach(var t in stage.Timers.Values)
        {
            if(t.DueTick<=stage.ClockTick||!TryMapFiendwarTimerType(t.Key,out byte tArea,out byte tType))continue;
            var (endUnix,relSec)=ComputeTimerValues(runtime.Origin,stage.ClockTick,t.DueTick);
            timers[(tArea,tType)]=(endUnix,relSec);
        }
        foreach(var eng in fwDom.Engaged.Values)
        {
            if(eng.AreaIndex is <1 or >byte.MaxValue)continue;
            if(runtime.Runs.TryGetValue(eng.PartyId,out var engRun)&&engRun.RunId==eng.RunId&&engRun.Occupies&&!engRun.Cleared
                &&FiendwarDomainPlanner.FindArea(program,eng.AreaIndex) is {LimitTimeRaw:>0 and int limitSec})
            {
                long battleDue=checked(eng.EnteredAtTick+(long)limitSec*runtime.Origin.TimestampFrequency);
                if(battleDue>stage.ClockTick)
                {
                    var (endUnix,relSec)=ComputeTimerValues(runtime.Origin,stage.ClockTick,battleDue);
                    timers[((byte)eng.AreaIndex,12)]=(endUnix,relSec);
                }
            }
        }
        var warnings=fwDom.WarningAreas.Where(a=>a is >=1 and <=byte.MaxValue).Select(a=>(byte)a).ToImmutableHashSet();
        byte merchant=fwDom.MerchantArea is >=1 and <=byte.MaxValue?(byte)fwDom.MerchantArea:(byte)0;
        return new(users.ToImmutable(),monsters.ToImmutable(),enemies.ToImmutable(),timers.ToImmutable(),warnings,merchant);
    }

    public static ImmutableArray<(ushort Opcode,byte[] Body)> FiendwarBoardSnapshot(
        LocalRaidSharedRuntime runtime,StageExecutionState stage,FiendwarDomainSnapshot? fwDom,bool clearBoard=true)
    {
        var rows=ImmutableArray.CreateBuilder<(ushort,byte[])>();
        if(clearBoard)rows.Add((LocalRaidFiendwarPackets.ClearBoardOpcode,LocalRaidFiendwarPackets.ClearBoard()));
        if(fwDom is null)return rows.ToImmutable();
        var view=BuildFiendwarBoardView(runtime,stage,fwDom);
        if(!view.Monsters.IsEmpty)
        {
            var mRows=view.Monsters.OrderBy(p=>p.Key).Select(p=>new LocalRaidFiendwarMonsterRecord(p.Key,p.Value.Id,p.Value.Kind,LocalRaidFiendwarPackets.BoardAdd)).ToArray();
            foreach(var body in LocalRaidFiendwarPackets.Monsters(mRows))rows.Add((LocalRaidFiendwarPackets.BoardMonstersOpcode,body));
        }
        if(!view.Enemies.IsEmpty)
        {
            var eRows=view.Enemies.OrderBy(p=>p.Key).Select(p=>new LocalRaidFiendwarEnemyRecord(p.Key,p.Value.Id,p.Value.Kind,LocalRaidFiendwarPackets.BoardAdd,p.Value.Difficulty)).ToArray();
            foreach(var body in LocalRaidFiendwarPackets.Enemies(eRows))rows.Add((LocalRaidFiendwarPackets.BoardEnemiesOpcode,body));
        }
        if(!view.Users.IsEmpty)
        {
            var uRows=view.Users.OrderBy(p=>p.Key).Select(p=>new LocalRaidFiendwarUserRecord(LocalRaidFiendwarPackets.BoardAdd,p.Value.Area,p.Key,p.Value.Value)).ToArray();
            foreach(var body in LocalRaidFiendwarPackets.Users(uRows))rows.Add((LocalRaidFiendwarPackets.BoardUsersOpcode,body));
        }
        if(!view.Timers.IsEmpty)
        {
            var tRows=view.Timers.OrderBy(p=>p.Key.Area).ThenBy(p=>p.Key.Type).Select(p=>new LocalRaidFiendwarTimerRecord(p.Key.Area,p.Key.Type,p.Value.EndUnix,p.Value.Duration)).ToArray();
            foreach(var body in LocalRaidFiendwarPackets.Timers(tRows))rows.Add((LocalRaidFiendwarPackets.BoardTimersOpcode,body));
        }
        if(!view.Warnings.IsEmpty)
        {
            foreach(var body in LocalRaidFiendwarPackets.Warnings(view.Warnings.Order().ToArray()))
                rows.Add((LocalRaidFiendwarPackets.WarningOpcode,body));
        }
        if(view.MerchantArea>0)
            rows.Add((LocalRaidFiendwarPackets.MerchantOpcode,LocalRaidFiendwarPackets.Merchant(view.MerchantArea)));
        return rows.ToImmutable();
    }

    public static ImmutableArray<(ushort Opcode,byte[] Body)> FiendwarBoardDelta(
        LocalRaidSharedRuntime runtime,StageExecutionState beforeStage,FiendwarDomainSnapshot beforeDom,
        StageExecutionState afterStage,FiendwarDomainSnapshot afterDom,ushort recipientUid)
    {
        var rows=ImmutableArray.CreateBuilder<(ushort,byte[])>();
        var b=BuildFiendwarBoardView(runtime,beforeStage,beforeDom);
        var a=BuildFiendwarBoardView(runtime,afterStage,afterDom);

        var mRecords=new List<LocalRaidFiendwarMonsterRecord>();
        foreach(var kv in b.Monsters.OrderBy(p=>p.Key))
            if(!a.Monsters.TryGetValue(kv.Key,out var cur)||cur!=kv.Value)
                mRecords.Add(new(kv.Key,kv.Value.Id,kv.Value.Kind,LocalRaidFiendwarPackets.BoardRemove));
        foreach(var kv in a.Monsters.OrderBy(p=>p.Key))
            if(!b.Monsters.TryGetValue(kv.Key,out var prev)||prev!=kv.Value)
                mRecords.Add(new(kv.Key,kv.Value.Id,kv.Value.Kind,LocalRaidFiendwarPackets.BoardAdd));
        if(mRecords.Count>0)
            foreach(var body in LocalRaidFiendwarPackets.Monsters(mRecords))rows.Add((LocalRaidFiendwarPackets.BoardMonstersOpcode,body));

        var eRecords=new List<LocalRaidFiendwarEnemyRecord>();
        foreach(var kv in b.Enemies.OrderBy(p=>p.Key))
            if(!a.Enemies.TryGetValue(kv.Key,out var cur)||cur!=kv.Value)
                eRecords.Add(new(kv.Key,kv.Value.Id,kv.Value.Kind,LocalRaidFiendwarPackets.BoardRemove,kv.Value.Difficulty));
        foreach(var kv in a.Enemies.OrderBy(p=>p.Key))
            if(!b.Enemies.TryGetValue(kv.Key,out var prev)||prev!=kv.Value)
                eRecords.Add(new(kv.Key,kv.Value.Id,kv.Value.Kind,LocalRaidFiendwarPackets.BoardAdd,kv.Value.Difficulty));
        if(eRecords.Count>0)
            foreach(var body in LocalRaidFiendwarPackets.Enemies(eRecords))rows.Add((LocalRaidFiendwarPackets.BoardEnemiesOpcode,body));

        var uRecords=new List<LocalRaidFiendwarUserRecord>();
        foreach(var kv in b.Users.OrderBy(p=>p.Key))
            if(!a.Users.TryGetValue(kv.Key,out var cur)||cur!=kv.Value)
                uRecords.Add(new(LocalRaidFiendwarPackets.BoardRemove,kv.Value.Area,kv.Key,kv.Value.Value));
        foreach(var kv in a.Users.OrderBy(p=>p.Key))
            if(!b.Users.TryGetValue(kv.Key,out var prev)||prev!=kv.Value)
                uRecords.Add(new(LocalRaidFiendwarPackets.BoardAdd,kv.Value.Area,kv.Key,kv.Value.Value));
        if(uRecords.Count>0)
            foreach(var body in LocalRaidFiendwarPackets.Users(uRecords))rows.Add((LocalRaidFiendwarPackets.BoardUsersOpcode,body));

        var tRecords=new List<LocalRaidFiendwarTimerRecord>();
        foreach(var kv in b.Timers.OrderBy(p=>p.Key.Area).ThenBy(p=>p.Key.Type))
            if(!a.Timers.ContainsKey(kv.Key))
                tRecords.Add(new(kv.Key.Area,kv.Key.Type,0,0));
        foreach(var kv in a.Timers.OrderBy(p=>p.Key.Area).ThenBy(p=>p.Key.Type))
            if(!b.Timers.TryGetValue(kv.Key,out var prev)||prev!=kv.Value)
                tRecords.Add(new(kv.Key.Area,kv.Key.Type,kv.Value.EndUnix,kv.Value.Duration));
        if(tRecords.Count>0)
            foreach(var body in LocalRaidFiendwarPackets.Timers(tRecords))rows.Add((LocalRaidFiendwarPackets.BoardTimersOpcode,body));

        if(!b.Warnings.SetEquals(a.Warnings)&&!a.Warnings.IsEmpty)
            foreach(var body in LocalRaidFiendwarPackets.Warnings(a.Warnings.Order().ToArray()))
                rows.Add((LocalRaidFiendwarPackets.WarningOpcode,body));

        if(a.MerchantArea>0&&a.MerchantArea!=b.MerchantArea)
            rows.Add((LocalRaidFiendwarPackets.MerchantOpcode,LocalRaidFiendwarPackets.Merchant(a.MerchantArea)));

        long beforeJail=beforeDom.MemberJailedUntilTick.GetValueOrDefault(recipientUid);
        long afterJail=afterDom.MemberJailedUntilTick.GetValueOrDefault(recipientUid);
        if(afterJail>beforeJail&&afterJail>afterStage.ClockTick)
        {
            int baseArea=FiendwarDomainPlanner.BaseArea(runtime.Reservation.Program);
            uint rem=ComputeTimerValues(runtime.Origin,afterStage.ClockTick,afterJail).RelativeSeconds;
            if(rem>0)rows.Add((LocalRaidFiendwarPackets.ImprisonNoticeOpcode,LocalRaidFiendwarPackets.ImprisonNotice((byte)Math.Clamp(baseArea,0,byte.MaxValue),rem)));
        }
        return rows.ToImmutable();
    }
}
