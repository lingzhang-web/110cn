using System.Buffers.Binary;
using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Host;
using Serve100.Protocol;

namespace Serve100.Tests;

internal static class RaidSharedHostProjectionTests
{
    public static IEnumerable<(string,Func<Task>)> Cases()
    {
        yield return("Shared Prey Siroco and Ozma entry restores the recipient's buff equipment after the final actor rebuild",SceneRestoresBuffEquipment);
        yield return("Shared Scene appends sorted 255-chunked NativeSymbols and Ozma CalculatedPatternHp after room setup",SceneAppendsSortedChunkedNativeSymbols);
        yield return("Shared Scene projects Ozma Normal hardmode count 201 to N28 difficulty 0..3 without affecting Guide or other raids",OzmaNormalSceneProjectsHardmodeCountToWireDifficulty);
        yield return("Shared Plans targets Prey boss room debuff symbols without duplicating same-occurrence positive writes",PreyDebuffTargetAndIdempotence);
        yield return("Shared Plans projects verified Ozma pattern symbols to targeted throne rooms without redundant writes",OzmaPatternTargetAndIdempotence);
        yield return("Shared Plans emits phase State notice before complete next-phase Symbols and DungeonStates snapshots",PhaseTransitionOrderingAndCompleteness);
        yield return("Shared Plans never fabricates unclosed N571 N576 N582 N583 N584 notices for timers or sanity gauges",NoSpeculativeUnclosedNotices);
        foreach(var item in RaidPhase2HostProjectionTests.Cases())yield return item;
    }

    private sealed class IdleExecutor:ICommandExecutor
    {
        public ValueTask<CommandEffect> ExecuteAsync(SessionCommand command,CommandContext context,CancellationToken token)
            =>ValueTask.FromResult(new CommandEffect("Idle"));
    }

    private static LocalCharacterStats Stats()
    {
        string[] keys=["hp_max","mp_max","strength","vitality","intelligence","spirit","fire_resistance","water_resistance","dark_resistance","light_resistance","inventory_limit","hp_regen_speed","mp_regen_speed","move_speed","attack_speed","cast_speed","hit_recovery","jump_power","weight"];
        return new(keys.ToImmutableDictionary(key=>key,key=>key is "hp_max" or "mp_max"?100L:0L));
    }

    private static (uint Key,uint Value)[] ReadSymbolPairs(byte[] body)
    {
        int count=body[0];
        Check.Equal(1+count*8,body.Length);
        var pairs=new (uint Key,uint Value)[count];
        for(int i=0;i<count;i++)
            pairs[i]=(BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(1+i*8)),BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(5+i*8)));
        return pairs;
    }

    private static StageExecutionScope Scope(byte raidType,byte stageIndex=1,long phaseGeneration=2)
        =>new(Guid.NewGuid(),1,Guid.NewGuid(),raidType,stageIndex,phaseGeneration,new('A',64));

    private static async Task SceneRestoresBuffEquipment()
    {
        foreach(var (raidType,channel) in new (byte,byte)[]{(3,50),(6,67),(7,76)})
        {
            await using var session=new GameSession(8,new LocalPartyDungeonCoordinatorTests.Publisher());
            var player=new LocalPartyDungeonCoordinatorTests.Player(session,channel);
            var identity=new LocalPlayerIdentity(session,"cloud:1",session.Id,1,101,1,channel,channel,1);
            var character=new LocalCharacter(101,0,"HERO",0,100,0,1,Stats(),59,3,820,200,5,0,new('A',64))
                {Gameplay=new([new(12,1,0)],new(0,0,0,1,156,156,0,100,100),LocalQuestState.Empty,true)};
            var account=new LocalAccountSnapshot(identity.Account,session.Id,1,LocalEntryPhase.TownReady,[character],character);
            var weapon=new LocalItemTemplate(120,LocalItemKind.Weapon,9,64,12,1,45,1,1,new('A',64));
            var grant=LocalAssetsRules.PlanGrant(account,new(session.Id,1,101,1,[]),new LocalAssetGrant(weapon,1,new(77,45)));
            var item=LocalItemRules.All(grant).Single() with {InstanceId=Guid.NewGuid()};
            var assets=LocalItemRules.WithItems(grant,[item]);
            character=character with {Gameplay=character.Gameplay with {BuffRegistration=new(12,ImmutableDictionary<byte,Guid>.Empty.Add(12,item.InstanceId))}};
            account=account with {Characters=[character],Selected=character};
            await player.Publish(account,assets);
            var context=new RouteContext(session,(_,_)=>ValueTask.CompletedTask,(_,_)=>ValueTask.CompletedTask)
                {ChannelId=channel,NativeChannelInformation=true,NativePartyNotices=true};
            var room=new LocalDungeonRoom(0,0,306001665,[new(2001,100,0)]);
            var layout=new LocalDungeonDefinition(5003,95,0,0,0,room){Rooms=[room],ResourceHash=new('1',64)};
            var run=new LocalRaidSharedRun(Guid.NewGuid(),1,1,identity,Guid.NewGuid(),new(raidType,1,5003,new('2',64),layout,null),
                123,402,403,LocalDungeonPhase.Loading,room,1,true,false,[new(identity,0,LocalRaidSharedMemberLife.Loading)],[],[]);
            var native=new BuffRegistrationTests.NativeView();
            foreach(var row in LocalRaidSharedFrames.Scene(run,identity,account,context,true,true,true))
            {
                if(row.Opcode==2&&row.Body[0]==1)
                {native.Items.Clear();native.Skill=LocalEntryTests.WalkActor(row.Body,1,channel:channel).BuffSkill;}
                if(row.Opcode is 1360 or 1361)native.Apply(row.Opcode,row.Body);
            }
            Check.Equal((ushort)12,native.Skill);
            Check.True(native.Items.TryGetValue(12,out var slot)&&slot==(item.Location,item.Slot),"Raid entry lost its registered weapon");
            Check.True(LocalRaidSharedFrames.Scene(run,identity,account,context,false,false,false).All(row=>row.Opcode!=1360));
            await player.Publish(assets with {Epoch=2});
            Check.True(LocalRaidSharedFrames.Scene(run,identity,account,context,true,true,true).All(row=>row.Opcode!=1360));
        }
    }

    private static StageExecutionState State(StageExecutionScope scope,long version,
        ImmutableDictionary<int,int>? symbols=null,ImmutableDictionary<StageDungeonId,StageDungeonState>? dungeons=null)
        =>new(scope,version,100,false,symbols??ImmutableDictionary<int,int>.Empty,
            dungeons??ImmutableDictionary<StageDungeonId,StageDungeonState>.Empty,
            ImmutableDictionary<StageTimerKey,StagePendingTimer>.Empty,[],0);

    private static StageExecutionPlan Plan(StageExecutionState after,params StageRuntimeRequest[] requests)
        =>new(after.Scope,Math.Max(0,after.Version-1),Guid.NewGuid(),new('B',64),after,requests.ToImmutableArray(),[],1,false);

    private static LocalRaidSharedRunFence Fence(StageExecutionScope scope,Guid partyId,Guid runId,long roomGeneration)
        =>new(scope.RaidId,1,scope.PhaseGeneration,partyId,runId,roomGeneration,scope.SourceIdentity,new('1',64));

    private static async Task SceneAppendsSortedChunkedNativeSymbols()
    {
        await using var session=new GameSession(8,new IdleExecutor());
        var identity=new LocalPlayerIdentity(session,"cloud:1",session.Id,1,101,1,50,50,1);
        var character=new LocalCharacter(101,0,"HERO",2,100,0,0,Stats(),59,3,820,200,5,0,new('A',64))
            {Gameplay=new([],new(0,0,0,1,156,156,0,100,100),LocalQuestState.Empty,true)};
        var account=new LocalAccountSnapshot("cloud:1",session.Id,1,LocalEntryPhase.TownReady,[character],character);
        var context=new RouteContext(session,(_,_)=>ValueTask.CompletedTask,(_,_)=>ValueTask.CompletedTask)
            {ChannelId=50,NativeChannelInformation=true,NativePartyNotices=true,NativeTownProfile140=true};
        var start=new LocalDungeonRoom(0,0,306001665,[new(2001,100,0)]);
        var boss=new LocalDungeonRoom(1,0,306001666,[new(109009001,100,3)]);
        var layout=new LocalDungeonDefinition(5003,95,0,1,0,start)
            {Rooms=[start,boss],ResourceHash=new('1',64),UsesOrdinaryRewards=false,UsesOrdinaryMonsterDrops=false};
        var prepared=new LocalRaidDungeonDefinition(3,1,5003,new('2',64),layout,null);
        var baseRun=new LocalRaidSharedRun(Guid.NewGuid(),1,1,identity,Guid.NewGuid(),prepared,0x12345678,402,404,
            LocalDungeonPhase.Loading,start,1,true,false,[new(identity,2,LocalRaidSharedMemberLife.Loading)],
            ImmutableHashSet<ushort>.Empty,ImmutableHashSet.Create(((byte)0,(byte)0)));

        // Empty or null Source never appends a meaningless empty N570 frame.
        var emptyEntry=LocalRaidSharedFrames.Scene(baseRun,identity,account,context,entry:true,prepareLoader:true,create:true);
        Check.True(emptyEntry.All(row=>row.Opcode!=LocalRaidStagePackets.SymbolsOpcode));
        Check.Equal((ushort)120,emptyEntry[^1].Opcode);
        Check.Equal((byte)0xFF,emptyEntry.Single(row=>row.Opcode==29).Body[^1]);
        var emptyMove=LocalRaidSharedFrames.Scene(baseRun with {Room=boss,RoomGeneration=2,Source=new(1,ImmutableDictionary<int,int>.Empty,[])},
            identity,account,context,entry:false,prepareLoader:false,create:true);
        Check.Equal(2,emptyMove.Length);
        Check.Equal((ushort)29,emptyMove[0].Opcode);
        Check.Equal((byte)0xFF,emptyMove[0].Body[^1]);
        Check.Equal((ushort)36,emptyMove[1].Opcode);
        var personalReturnMove=LocalRaidSharedFrames.Scene(baseRun with {Room=boss,RoomGeneration=2,Source=new(1,ImmutableDictionary<int,int>.Empty,[])},
            identity,account,context,entry:false,prepareLoader:false,create:false,individualMove:true);
        Check.Equal((byte)2,personalReturnMove[0].Body[^1]);

        // The recipient has physical slot 2, independent of roster order, current leader or peer exit.
        await using var peerSession=new GameSession(8,new IdleExecutor());
        var peer=new LocalPlayerIdentity(peerSession,"cloud:2",peerSession.Id,1,102,1,50,50,1);
        var party=baseRun with {Leader=peer,Members=[new(peer,0,LocalRaidSharedMemberLife.Loading),baseRun.Members.Single()]};
        var survivor=party with {Leader=identity,Members=party.Members.SetItem(0,party.Members[0] with {Life=LocalRaidSharedMemberLife.Exited})};
        foreach(var mode in new[]{LocalRaidMode.Normal,LocalRaidMode.Hard})
        {
            var group=party with {Prepared=prepared with {RaidType=6,Mode=mode},Phase=LocalDungeonPhase.Ready,
                Members=party.Members.Select(m=>m with {Life=LocalRaidSharedMemberLife.Ready}).ToImmutableArray()};
            var other=LocalRaidSharedFrames.PeerRooms110(group,identity).Single();
            Check.Equal((ushort)29,other.Opcode);
            Check.Equal((byte)0,other.Body[^1]);
            Check.Equal((byte)0,other.Body[31]);
            Check.Equal((byte)2,LocalRaidSharedFrames.PeerRooms110(group,peer).Single().Body[^1]);
            Check.True(!LocalRaidSharedFrames.PeerRooms110(group with {Phase=LocalDungeonPhase.Loading},identity).Any());
            var left=group with {Members=group.Members.SetItem(0,group.Members[0] with {Life=LocalRaidSharedMemberLife.Exited})};
            Check.True(!LocalRaidSharedFrames.PeerRooms110(left,identity).Any());
            Check.True(!LocalRaidSharedFrames.PeerRooms110(left,peer).Any());
        }
        foreach(bool client110 in new[]{false,true})
        {
            var recipientContext=context with {Client110Bridge=client110};
            byte SceneTail(LocalRaidSharedRun scene,bool entry,bool create,bool individual=false)
                =>LocalRaidSharedFrames.Scene(scene,identity,account,recipientContext,entry,prepareLoader:false,create:create,individualMove:individual)
                    .Single(row=>row.Opcode==29).Body[^1];
            Check.Equal((byte)0xFF,SceneTail(baseRun,true,true));
            Check.Equal((byte)2,SceneTail(baseRun,false,false,individual:true));
            Check.Equal((byte)2,SceneTail(party,true,true));
            Check.Equal((byte)2,SceneTail(party,false,false));
            Check.Equal((byte)2,SceneTail(survivor,false,true));
        }

        // 260 unsorted symbols split into 255 + 5 in ascending key order after N120 (entry) and after N36 (room transition).
        var map=ImmutableDictionary.CreateBuilder<int,int>();
        foreach(int index in Enumerable.Range(0,260).Reverse())
            map.Add(500+index*2,index==3?-7:index*10);
        var populated=baseRun with {Room=boss,RoomGeneration=2,Source=new(5,map.ToImmutable(),[])};

        var entryFrames=LocalRaidSharedFrames.Scene(populated,identity,account,context,entry:true,prepareLoader:true,create:true);
        int townIndex=entryFrames.Select((row,idx)=>(row.Opcode,idx)).Last(x=>x.Opcode==120).idx;
        Check.Equal(townIndex+3,entryFrames.Length);
        Check.Equal(LocalRaidStagePackets.SymbolsOpcode,entryFrames[townIndex+1].Opcode);
        Check.Equal(LocalRaidStagePackets.SymbolsOpcode,entryFrames[townIndex+2].Opcode);
        var firstBatch=ReadSymbolPairs(entryFrames[townIndex+1].Body);
        var secondBatch=ReadSymbolPairs(entryFrames[townIndex+2].Body);
        Check.Equal(255,firstBatch.Length);
        Check.Equal(5,secondBatch.Length);
        var combined=firstBatch.Concat(secondBatch).ToArray();
        Check.True(combined.Select(p=>p.Key).SequenceEqual(combined.Select(p=>p.Key).Order()));
        Check.Equal((506U,unchecked((uint)-7)),combined[3]);

        var moveFrames=LocalRaidSharedFrames.Scene(populated,identity,account,context,entry:false,prepareLoader:false,create:true);
        Check.Equal(4,moveFrames.Length);
        Check.Equal((ushort)29,moveFrames[0].Opcode);
        Check.Equal((ushort)36,moveFrames[1].Opcode);
        Check.Bytes(entryFrames[townIndex+1].Body,moveFrames[2].Body);
        Check.Bytes(entryFrames[townIndex+2].Body,moveFrames[3].Body);

        // Ozma CalculatedPatternHp (symbol 302) merges into scene symbols when 302 was unchanged in NativeSymbols.
        var ozmaScope=Scope(7);
        var span=new StageSourceSpan("ozma.etc",1,10,new('C',64));
        var ozmaPattern=new OzmaDomainEffect(ozmaScope,new('D',64),"policy",1,1,Guid.NewGuid(),Guid.NewGuid(),span,new('E',64),
            OzmaDomainKind.PatternHpRecomputed,[],new(10,1000),7450);
        var ozmaRun=baseRun with {Source=new(2,ImmutableDictionary<int,int>.Empty.Add(240,1).Add(303,10000),[ozmaPattern])};
        var ozmaMove=LocalRaidSharedFrames.Scene(ozmaRun,identity,account,context,entry:false,prepareLoader:false,create:true);
        Check.Equal(3,ozmaMove.Length);
        Check.True(ReadSymbolPairs(ozmaMove[2].Body).SequenceEqual([(240U,1U),(302U,7450U),(303U,10000U)]));

        // Explicit NativeSymbols[302] takes precedence over older pattern history.
        var ozmaOverridden=ozmaRun with {Source=ozmaRun.Source! with {NativeSymbols=ozmaRun.Source.NativeSymbols.Add(302,6100)}};
        var ozmaOverriddenMove=LocalRaidSharedFrames.Scene(ozmaOverridden,identity,account,context,entry:false,prepareLoader:false,create:true);
        Check.True(ReadSymbolPairs(ozmaOverriddenMove[2].Body).SequenceEqual([(240U,1U),(302U,6100U),(303U,10000U)]));
    }

    private static Task PreyDebuffTargetAndIdempotence()
    {
        var scope=Scope(3);
        Guid partyA=Guid.NewGuid(),runA=Guid.NewGuid(),partyB=Guid.NewGuid(),runB=Guid.NewGuid();
        var bossFence=Fence(scope,partyA,runA,3);
        var otherFence=Fence(scope,partyB,runB,1);

        foreach(var (key,name) in new[]{(213,"ISYS GROGGY"),(215,"ISYS PATTERN"),(225,"DEBUF DUNGEON")})
        {
            var trigger=new StageSymbol(key,name);
            var evidence=Guid.NewGuid();
            var debuff=new LocalRaidSharedPreyDebuffEffect(scope,evidence,trigger,30,180,30000,[bossFence]);

            // 1. Standalone debuff effect emits positive N570 to matching boss room only.
            var standalone=new LocalRaidSharedRuntimeEvent(10,LocalRaidSharedRuntimeEventKind.SourceSymbol,runA,null,null,[])
                {SourceEffects=[debuff],PhaseGeneration=scope.PhaseGeneration,RoomGeneration=3};
            var hit=LocalRaidSharedFrames.Plans(standalone,runA,3);
            Check.Equal(1,hit.Length);
            Check.Equal(LocalRaidStagePackets.SymbolsOpcode,hit[0].Opcode);
            Check.True(ReadSymbolPairs(hit[0].Body).SequenceEqual([(unchecked((uint)key),1U)]));

            // Wrong room generation, other party run, or town recipient receives nothing.
            Check.True(LocalRaidSharedFrames.Plans(standalone,runA,2).IsEmpty);
            Check.True(LocalRaidSharedFrames.Plans(standalone,runB,1).IsEmpty);
            Check.True(LocalRaidSharedFrames.Plans(standalone,null,0).IsEmpty);

            // 2. Normal 0->1 VM write already emitted positive N570; PreyDebuffEffect does not double-send.
            var afterState=State(scope,2,ImmutableDictionary<int,int>.Empty.Add(key,1));
            var withPlan=new LocalRaidSharedRuntimeEvent(11,LocalRaidSharedRuntimeEventKind.Clear,runB,null,null,
                [Plan(afterState,new StageSymbolChangedRequest(trigger,0,1))])
                {SourceEffects=[new LocalRaidSharedNativeSymbolEffect(scope,evidence,trigger,0,1,[bossFence,otherFence],false),debuff],
                    PhaseGeneration=scope.PhaseGeneration};
            var planFrames=LocalRaidSharedFrames.Plans(withPlan,runA,3);
            Check.Equal(1,planFrames.Length);
            Check.True(ReadSymbolPairs(planFrames[0].Body).SequenceEqual([(unchecked((uint)key),1U)]));

            // 3. Equal 1->1 reassert already emitted positive N570; PreyDebuffEffect does not double-send.
            var withReassert=new LocalRaidSharedRuntimeEvent(12,LocalRaidSharedRuntimeEventKind.SourceSymbol,runA,null,null,[])
                {SourceEffects=[new LocalRaidSharedNativeSymbolEffect(scope,evidence,trigger,1,1,[bossFence],true),debuff],
                    PhaseGeneration=scope.PhaseGeneration};
            var reassertFrames=LocalRaidSharedFrames.Plans(withReassert,runA,3);
            Check.Equal(1,reassertFrames.Length);
            Check.True(ReadSymbolPairs(reassertFrames[0].Body).SequenceEqual([(unchecked((uint)key),1U)]));

            // 4. If an earlier step in the same occurrence wrote 0, PreyDebuffEffect reasserts the positive value for the boss room.
            var zeroedFirst=new LocalRaidSharedRuntimeEvent(13,LocalRaidSharedRuntimeEventKind.Clock,null,null,null,
                [Plan(State(scope,3,ImmutableDictionary<int,int>.Empty.Add(key,0)),new StageSymbolChangedRequest(trigger,1,0))])
                {SourceEffects=[new LocalRaidSharedNativeSymbolEffect(scope,evidence,trigger,0,2,[bossFence],false),debuff],
                    PhaseGeneration=scope.PhaseGeneration};
            var reassertedAfterZero=LocalRaidSharedFrames.Plans(zeroedFirst,runA,3);
            Check.Equal(2,reassertedAfterZero.Length);
            Check.True(ReadSymbolPairs(reassertedAfterZero[0].Body).SequenceEqual([(unchecked((uint)key),0U)]));
            Check.True(ReadSymbolPairs(reassertedAfterZero[1].Body).SequenceEqual([(unchecked((uint)key),2U)]));
        }
        return Task.CompletedTask;
    }

    private static Task OzmaPatternTargetAndIdempotence()
    {
        var scope=Scope(7);
        var span=new StageSourceSpan("ozma.etc",1,20,new('C',64));
        Guid party1=Guid.NewGuid(),run1=Guid.NewGuid(),party2=Guid.NewGuid(),run2=Guid.NewGuid();
        var fence1=Fence(scope,party1,run1,2);
        var fence2=Fence(scope,party2,run2,4);
        var reg1=new OzmaRegisteredRun(party1,run1,2,new(100000610),[101],true){NativePartyIndex=2};

        OzmaDomainEffect Domain(OzmaDomainKind kind,int? hp=null,int? nativeKey=null)=>
            new(scope,new('D',64),"policy",1,1,Guid.NewGuid(),Guid.NewGuid(),span,new('E',64),kind,[reg1],new(50,1000),hp)
                {NativePatternKey=nativeKey};

        // 1. Unchanged CalculatedPatternHp (no StageSymbolChangedRequest) still projects 302 to targeted throne room.
        var hpEffect=new LocalRaidSharedPatternEffect(scope,Guid.NewGuid(),Domain(OzmaDomainKind.PatternHpRecomputed,hp:6800),[fence1]);
        var hpOccurrence=new LocalRaidSharedRuntimeEvent(20,LocalRaidSharedRuntimeEventKind.SourceSymbol,run1,null,null,[])
            {SourceEffects=[hpEffect],PhaseGeneration=scope.PhaseGeneration};
        var hpFrames=LocalRaidSharedFrames.Plans(hpOccurrence,run1,2);
        Check.Equal(1,hpFrames.Length);
        Check.True(ReadSymbolPairs(hpFrames[0].Body).SequenceEqual([(302U,6800U)]));
        Check.True(LocalRaidSharedFrames.Plans(hpOccurrence,run2,4).IsEmpty);
        Check.True(LocalRaidSharedFrames.Plans(hpOccurrence,run1,1).IsEmpty);

        // When VM already emitted 302=6800, PatternEffect does not emit a duplicate N570.
        var hpChangedPlan=Plan(State(scope,2,ImmutableDictionary<int,int>.Empty.Add(302,6800)),
            new StageSymbolChangedRequest(new(302,"OZMA PATTERN HP"),7000,6800));
        var hpWithVm=hpOccurrence with {Plans=[hpChangedPlan]};
        var hpDeduped=LocalRaidSharedFrames.Plans(hpWithVm,run1,2);
        Check.Equal(1,hpDeduped.Length);
        Check.True(ReadSymbolPairs(hpDeduped[0].Body).SequenceEqual([(302U,6800U)]));

        // 2. LastPatternStarted projects NativePatternKey (246/247/248) when not yet emitted, and dedupes when emitted.
        foreach(int patternKey in new[]{246,247,248})
        {
            var lastEffect=new LocalRaidSharedPatternEffect(scope,Guid.NewGuid(),
                Domain(OzmaDomainKind.LastPatternStarted,nativeKey:patternKey),[fence1,fence2]);
            var lastEvent=new LocalRaidSharedRuntimeEvent(21,LocalRaidSharedRuntimeEventKind.Clock,null,null,null,[])
                {SourceEffects=[lastEffect],PhaseGeneration=scope.PhaseGeneration};
            Check.True(ReadSymbolPairs(LocalRaidSharedFrames.Plans(lastEvent,run1,2).Single().Body).SequenceEqual([((uint)patternKey,1U)]));
            Check.True(ReadSymbolPairs(LocalRaidSharedFrames.Plans(lastEvent,run2,4).Single().Body).SequenceEqual([((uint)patternKey,1U)]));

            var lastWithPlan=lastEvent with {Plans=[Plan(State(scope,3),new StageSymbolChangedRequest(new(patternKey,"LAST"),0,1))]};
            Check.Equal(1,LocalRaidSharedFrames.Plans(lastWithPlan,run1,2).Length);
        }

        // 3. EmblemSelected projects NativePartyIndex (249 -> group 2) and CounterStarted projects 255 -> 1.
        var emblemEffect=new LocalRaidSharedPatternEffect(scope,Guid.NewGuid(),Domain(OzmaDomainKind.EmblemSelected),[fence1]);
        var counterEffect=new LocalRaidSharedPatternEffect(scope,Guid.NewGuid(),Domain(OzmaDomainKind.CounterStarted),[fence1]);
        var combinedEvent=new LocalRaidSharedRuntimeEvent(22,LocalRaidSharedRuntimeEventKind.Clock,null,null,null,[])
            {SourceEffects=[emblemEffect,counterEffect],PhaseGeneration=scope.PhaseGeneration};
        var combinedFrames=LocalRaidSharedFrames.Plans(combinedEvent,run1,2);
        Check.Equal(2,combinedFrames.Length);
        Check.True(ReadSymbolPairs(combinedFrames[0].Body).SequenceEqual([(249U,2U)]));
        Check.True(ReadSymbolPairs(combinedFrames[1].Body).SequenceEqual([(255U,1U)]));
        return Task.CompletedTask;
    }

    private static Task PhaseTransitionOrderingAndCompleteness()
    {
        foreach(var (raidType,expectedStateByte) in new (byte,byte)[]{(3,2),(6,2),(7,2)})
        {
            var phase0Scope=Scope(raidType,stageIndex:0,phaseGeneration:1);
            var phase1Scope=phase0Scope with {StageIndex=1,PhaseGeneration=2};
            // NextPhase pre-seeds phase1 DGN HP symbols (e.g. 64->9999) and fresh dungeon states (5002 Open, 4999 Closed)
            // before running the activation plan (e.g. 106 2PHASE INIT -> 1).
            var phase1Symbols=ImmutableDictionary<int,int>.Empty.Add(201,8500).Add(64,9999).Add(106,1);
            var phase1Dungeons=ImmutableDictionary<StageDungeonId,StageDungeonState>.Empty
                .Add(new(5003),StageDungeonState.Open)
                .Add(new(4999),StageDungeonState.Closed);
            var phase1After=State(phase1Scope,1,phase1Symbols,phase1Dungeons);
            var phase1Plan=Plan(phase1After,new StageSymbolChangedRequest(new(106,"2PHASE INIT"),0,1));

            var occurrence=new LocalRaidSharedRuntimeEvent(30,LocalRaidSharedRuntimeEventKind.Clock,null,null,null,
                [Plan(State(phase0Scope,5) with {Cleared=true})])
            {
                SourceEffects=
                [
                    new LocalRaidSharedVmStepEffect(phase1Scope,Guid.NewGuid(),phase1Plan),
                    new LocalRaidSharedPhaseEffect(phase0Scope,Guid.NewGuid(),1,100),
                    new LocalRaidSharedNativeSymbolEffect(phase1Scope,Guid.NewGuid(),new(106,"2PHASE INIT"),0,1,[],true)
                ],
                PhaseGeneration=2
            };

            var frames=LocalRaidSharedFrames.Plans(occurrence,null,0);
            Check.Equal(3,frames.Length);
            Check.Equal(LocalRaidPackets.StateOpcode,frames[0].Opcode);
            Check.Bytes([expectedStateByte,1],frames[0].Body);
            Check.Equal(LocalRaidStagePackets.SymbolsOpcode,frames[1].Opcode);
            Check.True(ReadSymbolPairs(frames[1].Body).SequenceEqual([(64U,9999U),(106U,1U),(201U,8500U)]));
            Check.Equal(LocalRaidStagePackets.DungeonStatesOpcode,frames[2].Opcode);
            Check.Bytes(LocalRaidStagePackets.DungeonStates(0,[new(4999,1),new(5003,0)],0),frames[2].Body);
        }
        return Task.CompletedTask;
    }

    private static Task NoSpeculativeUnclosedNotices()
    {
        var scope=Scope(7);
        Guid party=Guid.NewGuid(),run=Guid.NewGuid();
        var parentFence=Fence(scope,party,run,1);
        var personalFence=new LocalRaidSharedPersonalSceneFence(parentFence,Guid.NewGuid(),1,new("cloud:1",Guid.NewGuid(),1,101,1,1,76,76));
        var timerKey=new StageTimerKey(StageTimerFamily.Ordinary,500,4993);
        var plan=Plan(State(scope,2),
            new StageTimerScheduledRequest(new(timerKey,180,280,1)),
            new StageTimerResetRequest(timerKey),
            new StageDungeonStateReservedRequest(new(new(100000607),StageDungeonState.Open,300,400,2)));
        var occurrence=new LocalRaidSharedRuntimeEvent(40,LocalRaidSharedRuntimeEventKind.Revival,run,null,null,[plan])
        {
            SourceEffects=
            [
                new LocalRaidSharedSanityCoinEffect(scope,Guid.NewGuid(),Guid.NewGuid(),101,50,new(100,20),new(100,70)),
                new LocalRaidSharedPersonalSanityEffect(scope,Guid.NewGuid(),personalFence,new(100,0),new(100,50))
            ],
            PhaseGeneration=scope.PhaseGeneration
        };

        var frames=LocalRaidSharedFrames.Plans(occurrence,run,1);
        Check.True(frames.IsEmpty);
        ushort[] unclosed=[LocalRaidStagePackets.ParticipationOpcode,LocalRaidStagePackets.MemberStateOpcode,582,
            LocalRaidStagePackets.TimerOpcode,LocalRaidStagePackets.RemainingOpcode];
        Check.True(frames.All(frame=>!unclosed.Contains(frame.Opcode)));
        return Task.CompletedTask;
    }

    private static async Task OzmaNormalSceneProjectsHardmodeCountToWireDifficulty()
    {
        await using var session=new GameSession(8,new IdleExecutor());
        var identity=new LocalPlayerIdentity(session,"cloud:1",session.Id,1,101,1,76,76,1);
        var character=new LocalCharacter(101,0,"HERO",2,100,0,0,Stats(),59,3,820,200,5,0,new('A',64))
            {Gameplay=new([],new(0,0,0,1,156,156,0,100,100),LocalQuestState.Empty,true)};
        var account=new LocalAccountSnapshot("cloud:1",session.Id,1,LocalEntryPhase.TownReady,[character],character);
        var context=new RouteContext(session,(_,_)=>ValueTask.CompletedTask,(_,_)=>ValueTask.CompletedTask)
            {ChannelId=76,NativeChannelInformation=true,NativePartyNotices=true,NativeTownProfile140=true};
        var room=new LocalDungeonRoom(0,0,100002801,[new(109010898,135,3)]);
        var ozmaNormalLayout=new LocalDungeonDefinition(100000592,100,0,0,0,room)
            {Difficulty=4,Rooms=[room],ResourceHash=new('1',64),UsesOrdinaryRewards=false,UsesOrdinaryMonsterDrops=false};
        var ozmaNormalRun=new LocalRaidSharedRun(Guid.NewGuid(),1,1,identity,Guid.NewGuid(),
            new(7,0,100000592,new('2',64),ozmaNormalLayout,null){Mode=LocalRaidMode.Normal},
            123,402,403,LocalDungeonPhase.Loading,room,1,true,false,[new(identity,0,LocalRaidSharedMemberLife.Loading)],
            ImmutableHashSet<ushort>.Empty,ImmutableHashSet.Create(((byte)0,(byte)0)));

        byte SceneDifficulty(LocalRaidSharedRun run,IReadOnlyDictionary<int,int>? stageSymbols)
        {
            var info=LocalRaidSharedFrames.Scene(run,identity,account,context,entry:true,prepareLoader:true,create:true,stageSymbols:stageSymbols)
                .Single(row=>row.Opcode==28).Body;
            Check.Equal(36,info.Length);
            Check.Equal(run.Prepared.Dungeon,BinaryPrimitives.ReadUInt32LittleEndian(info));
            return info[4];
        }

        // Ozma Normal: symbol 201 [HARDMODE CLEAR COUNT] maps 0..3 with clamping; null preserves layout fallback.
        Check.Equal((byte)0,SceneDifficulty(ozmaNormalRun,ImmutableDictionary<int,int>.Empty));
        foreach(var (hardmode,expected) in new (int,byte)[]{(-2,0),(0,0),(1,1),(2,2),(3,3),(5,3)})
        {
            var symbols=ImmutableDictionary<int,int>.Empty.Add(201,hardmode);
            Check.Equal(expected,LocalRaidSharedFrames.WireDifficulty(ozmaNormalRun.Prepared,symbols));
            Check.Equal(expected,SceneDifficulty(ozmaNormalRun,symbols));
        }
        Check.Equal((byte)4,SceneDifficulty(ozmaNormalRun,null));

        // Ozma Guide: Mode=Guide keeps its layout difficulty (0) even if symbol 201 is nonzero.
        var ozmaGuideLayout=ozmaNormalLayout with {Id=400001551,Difficulty=0};
        var ozmaGuideRun=ozmaNormalRun with {Prepared=new(7,0,400001551,new('2',64),ozmaGuideLayout,null){Mode=LocalRaidMode.Guide}};
        Check.Equal((byte)0,SceneDifficulty(ozmaGuideRun,ImmutableDictionary<int,int>.Empty.Add(201,3)));

        // Other raids use symbol 201 for unrelated semantics (e.g. Siroco FLOOR, Prey SLENIKON HP) and must stay unchanged.
        var sirocoLayout=ozmaNormalLayout with {Id=100000231,Difficulty=2};
        var sirocoRun=ozmaNormalRun with {Prepared=new(6,0,100000231,new('2',64),sirocoLayout,null){Mode=LocalRaidMode.Normal}};
        Check.Equal((byte)2,SceneDifficulty(sirocoRun,ImmutableDictionary<int,int>.Empty.Add(201,1)));

        var preyLayout=ozmaNormalLayout with {Id=5003,Difficulty=0};
        var preyRun=ozmaNormalRun with {Prepared=new(3,0,5003,new('2',64),preyLayout,null){Mode=LocalRaidMode.Normal}};
        Check.Equal((byte)0,SceneDifficulty(preyRun,ImmutableDictionary<int,int>.Empty.Add(201,6000)));

        // EventStageSymbols captures the occurrence's post-transition snapshot rather than a later runtime mutation.
        var scope=Scope(7,stageIndex:0,phaseGeneration:1);
        var enterPlan=Plan(State(scope,3,ImmutableDictionary<int,int>.Empty.Add(201,1)));
        var enterEvent=new LocalRaidSharedRuntimeEvent(10,LocalRaidSharedRuntimeEventKind.Enter,ozmaNormalRun.RunId,identity,null,[enterPlan]){PhaseGeneration=1};
        var laterRuntimeSymbols=ImmutableDictionary<int,int>.Empty.Add(201,3);
        Check.Equal((byte)1,SceneDifficulty(ozmaNormalRun,LocalRaidSharedFrames.EventStageSymbols(enterEvent,laterRuntimeSymbols)));

        // Newer VmStepEffect version supersedes an earlier plan; planless events fall back to runtime symbols.
        var followStep=new LocalRaidSharedVmStepEffect(scope,Guid.NewGuid(),Plan(State(scope,4,ImmutableDictionary<int,int>.Empty.Add(201,2))));
        Check.Equal((byte)2,SceneDifficulty(ozmaNormalRun,LocalRaidSharedFrames.EventStageSymbols(enterEvent with {SourceEffects=[followStep]},laterRuntimeSymbols)));
        var planlessEvent=new LocalRaidSharedRuntimeEvent(11,LocalRaidSharedRuntimeEventKind.MapEntered,ozmaNormalRun.RunId,identity,null,[]){PhaseGeneration=1};
        Check.Equal((byte)3,SceneDifficulty(ozmaNormalRun,LocalRaidSharedFrames.EventStageSymbols(planlessEvent,laterRuntimeSymbols)));
    }
}
