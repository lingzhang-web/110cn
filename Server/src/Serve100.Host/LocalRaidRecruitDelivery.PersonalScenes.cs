using System.Buffers.Binary;
using Serve100.Game;
using Serve100.Protocol;

namespace Serve100.Host;

public sealed partial class LocalRaidRecruitDelivery
{
    private async ValueTask SharedRoomReadyAsync(LocalPlayerConnectionView receiver,SharedReceipt receipt,
        LocalRaidSharedRuntime runtime,Func<bool> guard,CancellationToken token,bool dead=false,bool client110=false,LocalRaidSharedRun? room=null)
    {
        var character=receiver.Account.Selected!;var identity=receiver.Identity;
        var view=LocalEntryModule.View(character);
        bool shared=client110&&room is {Prepared.RaidType:6,Members.Length:>1}
            &&room.RunId==receipt.Run&&room.RoomGeneration==receipt.RoomGeneration;
        if(shared)
            await SharedBodiesAsync(identity,LocalRaidSharedFrames.PeerRooms110(room!,identity),guard,token);
        await SharedBodiesAsync(identity,new (ushort,byte[])[]
        {
            (37,LocalEntryModule.CharacterState(character)),
            (30,new byte[5]),(120,LocalEntryPackets.TownScene()),
            (36,client110?Client110EntryPackets.Fatigue(view):LocalEntryPackets.Fatigue(view)),(3,LocalDungeonPackets.State(identity.Uid))
        },guard,token);
        if(shared&&room!.Prepared.Mode is LocalRaidMode.Normal or LocalRaidMode.Hard)
            foreach(var peer in room.Members)
            {
                if(peer.Identity==identity||peer.Life is not (LocalRaidSharedMemberLife.Ready or LocalRaidSharedMemberLife.Dead)
                    ||peer.PersonalScene is {Active:true} or {AwaitingParentLoad:true})continue;
                await SendAsync(identity,3,LocalDungeonPackets.State(peer.Identity.Uid),0,guard,token);
                if(peer.Life==LocalRaidSharedMemberLife.Dead)
                    await SendAsync(identity,32,LocalRevivalPackets.State(peer.Identity.Uid,false),0,guard,token);
            }
        if(dead)
            await SendAsync(identity,32,LocalRevivalPackets.State(identity.Uid,false),0,guard,token);
        if(runtime.Stage.Scope.RaidType==7&&runtime.Mechanics.Sanity is {} sanity)
        {
            byte[] sanityBody=LocalRaidSharedFrames.SanityInfo(sanity,runtime.Runs.Values);
            await SendAsync(identity,LocalRaidStagePackets.SanityInfoOpcode,sanityBody,0,guard,token);
            receipt.LastSanityBody=sanityBody;
        }
    }
    private async ValueTask PersonalOccurrenceAsync(Recipient recipient,LocalPlayerConnectionView receiver,SharedReceipt receipt,
        LocalRaidSharedRuntime runtime,LocalRaidSharedRuntimeEvent occurrence,LocalRaidSharedRun? run,Func<bool> guard,CancellationToken token)
    {
        var identity=receiver.Identity;var primitive=LocalRaidSharedAdmissionRules.Identity(identity);
        bool client110=recipient.Context.Client110Bridge;
        if(occurrence.PersonalScene is {} changed&&changed.Fence.Member==primitive&&receipt.Personal?.Fence==changed.Fence)
        {
            if(occurrence.NativeDeathReport is {} report)
            {
                uint actor=BinaryPrimitives.ReadUInt32LittleEndian(report.CompleteBody.AsSpan());
                if(actor>=ushort.MaxValue||!changed.DeadActors.Contains((ushort)actor))throw new ProtocolException("Personal death projection lacks its accepted actual actor");
                await SendAsync(identity,38,client110?Client110DungeonPackets.DropsN38((ushort)actor):LocalDungeonPackets.DeathNotice((ushort)actor),0,guard,token);
            }
            receipt.Personal=changed;
            if(changed.Phase==LocalRaidSharedPersonalScenePhase.Ready&&receipt.PersonalReady!=changed.Fence.SceneId)
            {await SharedRoomReadyAsync(receiver,receipt,runtime,guard,token,client110:client110);receipt.PersonalReady=changed.Fence.SceneId;}
        }
        foreach(var effect in occurrence.SourceEffects)
        {
            if(effect is LocalRaidSharedPersonalSceneEnteredEffect entered&&entered.Scene.Fence.Member==primitive)
            {
                var scene=entered.Scene;
                if(run is null||receipt.Run!=run.RunId||scene.Fence.Parent.RunId!=run.RunId
                    ||receipt.RoomGeneration!=scene.Fence.Parent.RoomGeneration)throw new ProtocolException("Personal entry preceded its real parent scene");
                if(receipt.Personal?.Fence==scene.Fence)continue;
                // A final parent C37 can immediately activate a source pattern.
                // Finish that real parent load prefix before its individual move.
                if(run.Phase==LocalDungeonPhase.Ready&&(receipt.ReadyRun!=run.RunId||receipt.ReadyRoom!=run.RoomGeneration))
                {
                    await SharedRoomReadyAsync(receiver,receipt,runtime,guard,token,client110:client110);receipt.ReadyRun=run.RunId;receipt.ReadyRoom=run.RoomGeneration;
                    receipt.Initialized.Add((run.Room.X,run.Room.Y));
                }
                await SendAsync(identity,29,LocalRaidSharedFrames.PersonalRoom(run,scene,identity,
                    LocalRaidSharedFrames.EventStageSymbols(occurrence,runtime.Stage.Symbols),client110),0,guard,token);
                receipt.Personal=scene;receipt.PersonalReady=null;
            }
            else if(effect is LocalRaidSharedPersonalSceneReturnedEffect returned&&returned.Scene.Fence.Member==primitive)
            {
                var scene=returned.Scene;
                if(receipt.Personal?.Fence!=scene.Fence)continue;
                receipt.Personal=null;receipt.PersonalReady=null;receipt.ReadyRun=null;
                if(run is null||receipt.Run!=run.RunId||scene.Fence.Parent.RunId!=run.RunId
                    ||run.Members.Single(member=>member.Identity==identity).Life==LocalRaidSharedMemberLife.Exited)continue;
                bool create=!receipt.Initialized.Contains((run.Room.X,run.Room.Y));
                var sceneFrames=LocalRaidSharedFrames.Scene(run,identity,receiver.Account,recipient.Context,
                    entry:false,prepareLoader:false,create:create,runtime.Mechanics.Sanity,runtime.Runs.Values,runtime.Stage.Symbols,
                    individualMove:true);
                await SharedBodiesAsync(identity,sceneFrames,guard,token,receipt);
                receipt.RoomGeneration=run.RoomGeneration;
                ushort first=LocalRaidSharedFrames.WireRun(run,identity,false).ActorBase;
                foreach(ushort dead in run.DeadActors.Where(actor=>actor>=first&&actor<(int)first+run.Room.Monsters.Length).Order())
                    await SendAsync(identity,38,client110?Client110DungeonPackets.DropsN38(dead):LocalDungeonPackets.DeathNotice(dead),0,guard,token);
                foreach(var member in run.Members.Where(member=>member.Life==LocalRaidSharedMemberLife.Dead))
                    await SendAsync(identity,32,LocalRevivalPackets.State(member.Identity.Uid,false),0,guard,token);
            }
        }
    }
}
