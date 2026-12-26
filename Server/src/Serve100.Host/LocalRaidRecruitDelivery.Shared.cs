using System.Collections.Immutable;
using Serve100.Game;
using Serve100.Protocol;

namespace Serve100.Host;

public sealed partial class LocalRaidRecruitDelivery
{
    internal static TimeSpan GuideTownPostReadyDelay=TimeSpan.FromMilliseconds(300);
    internal static TimeSpan GuideTownSceneFallbackDelay=TimeSpan.FromMilliseconds(600);
    internal static TimeSpan GuideTerminalRemoveDelay=TimeSpan.FromMilliseconds(2000);

    private static bool DeliversSettlementInTown(LocalSharedRaid raid)
        =>raid is {RaidType:6,Mode:LocalRaidMode.Guide}
            ||raid is {RaidType:7,Mode:LocalRaidMode.Guide or LocalRaidMode.Normal};

    private sealed class SharedReceipt(Guid raid,long generation)
    {
        public readonly Guid Raid=raid;
        public readonly long Generation=generation;
        public long Cursor,RoomGeneration,RaidVersion;
        public Guid? Run;
        public Guid? ReadyRun;
        public (Guid Run,uint DeathCycle)? LastDeathNotice;
        public long ReadyRoom;
        public bool Initial,Boarded,PreparationStarted,Ended,DeliveredFailureResult,RememberedGuideResult,TimeoutReturnSent;
        public byte[]? PartyBody,LastSanityBody;
        public byte StageIndex,MetadataState;
        public ushort LeaderUid;
        public LocalRaidSharedPersonalScene? Personal;
        public Guid? PersonalReady;
        public LocalRaidSharedRun? LastRun;
        public StageExecutionState? LastFiendwarStage;
        public FiendwarDomainSnapshot? LastFiendwarDomain;
        public ImmutableDictionary<byte,int> PreyTargets=ImmutableDictionary<byte,int>.Empty;
        public readonly HashSet<(byte X,byte Y)> Initialized=[];
        public readonly HashSet<byte> DeliveredSettledPhases=[];
        public byte? PendingSettlementPhase;
        public int SentSettlementFrames;
        public long PendingSettlementStartedAtMs;
        public long? PreparedPhaseTransitionCursor;
        public Guid? TownRestoredRun;
        public long TownRestoredAtMs;
        public long TownSceneReadyAtMs;
        public long FinalSettlementDeliveredAtMs;
    }
    private async ValueTask SendInitialAsync(Recipient recipient,LocalPlayerIdentity identity,SharedReceipt receipt,
        LocalRaidSharedRuntime runtime,LocalSharedRaid raid,Func<bool> guard,CancellationToken token)
    {
        byte initialState=LocalRaidSharedFrames.RaidState(runtime.Reservation.InitialStage,runtime.Reservation.InitialMechanics.SharedSource).State;
        var initialSanity=runtime.Reservation.InitialMechanics.Sanity;
        bool client110=recipient.Context.Client110Bridge;
        await SendAsync(identity,LocalRaidPackets.ModifyOpcode,LocalRaidPackets.Created(
            LocalRaidSharedFrames.Metadata(raid,0,initialState,initialSanity,client110:client110),
            LocalRaidSharedProjection.Members(raid,initialSanity,client110:client110),client110),0,guard,token);
        recipient.OwnRaid=raid;
        await SharedBodiesAsync(identity,LocalRaidSharedFrames.Initial(runtime,_recruiting.CurrentTimestamp),guard,token,receipt);
        receipt.LastFiendwarStage=runtime.Reservation.InitialStage;receipt.LastFiendwarDomain=runtime.Reservation.InitialMechanics.FiendwarDomain;
        receipt.Initial=true;receipt.StageIndex=0;receipt.MetadataState=initialState;
        receipt.LeaderUid=raid.Leader.Uid;
        receipt.RaidVersion=raid.Version;
        receipt.PreparationStarted=runtime.Reservation.InitialMechanics.SharedSource?.PreparationStarted==true;
    }

    private async ValueTask<bool> RefreshSharedAsync(Recipient recipient,LocalPlayerConnectionView receiver,CancellationToken token)
    {
        if(_recruiting.Snapshot.Runtimes.IsEmpty&&receiver.Snapshot.Get<LocalRaidSharedPlayerProjection>() is null&&recipient.Shared is null)return false;
        if(LocalRaidSharedSettlementGate.ForIdentity(_recruiting.Snapshot,receiver.Identity) is not null)return true;
        // Admission committed the roster and opening state. Send the native countdown
        // before reloading this player's assets or waiting for a shared clock tick.
        var published=_recruiting.Snapshot;
        var recipientId=receiver.Identity;
        if(published.Memberships.TryGetValue(recipientId.Account,out var openingMember)&&openingMember.Identity==recipientId
            &&published.Runtimes.TryGetValue(openingMember.RaidId,out var opening)
            &&opening is {Admission:not null,Phase:LocalRaidSharedRuntimePhase.Running,Stage.Scope.StageIndex:0,
                Mechanics.SharedSource:{PreparationStarted:false,StartAtTick:{} deadline}}
            &&_recruiting.CurrentTimestamp<deadline&&opening.History[0].Cursor==1
            &&!opening.History.Any(row=>row.Kind==LocalRaidSharedRuntimeEventKind.MemberRejoined&&row.Actor==recipientId)
            &&published.Raids.TryGetValue(opening.RaidId,out var openingRaid)
            &&(recipient.Shared is not {Initial:true} sent||sent.Raid!=opening.RaidId||sent.Generation!=opening.Generation))
        {
            var openingReceipt=new SharedReceipt(opening.RaidId,opening.Generation);
            bool Current()=>_players.IsCurrent(recipientId)
                &&_recruiting.Snapshot.Runtimes.GetValueOrDefault(opening.RaidId) is {Phase:LocalRaidSharedRuntimePhase.Running} current
                &&current.Generation==opening.Generation&&!current.RetiredBindings.Contains(recipientId);
            await SendInitialAsync(recipient,recipientId,openingReceipt,opening,openingRaid,Current,token);
            recipient.Shared=openingReceipt;
        }
        var sync=await LocalRaidSharedModule.SynchronizeAsync(receiver.Identity.Session,token);
        if(sync.Result==LocalRaidSharedSyncStatus.Stale)throw new LocalPlayerProjectionStaleException();
        if(LocalRaidSharedSettlementGate.ForIdentity(_recruiting.Snapshot,receiver.Identity) is not null)return true;
        if(!_players.TryGet(receiver.Identity.Session,out receiver)||!Ready(receiver))throw new LocalPlayerProjectionStaleException();
        var projection=receiver.Snapshot.Get<LocalRaidSharedPlayerProjection>();
        if(projection is null)return false;
        var identity=receiver.Identity;var account=receiver.Account;var runtime=projection.Runtime;
        bool client110=recipient.Context.Client110Bridge;
        bool Guard()=>_players.TryGet(identity.Session,out var actual)&&actual.Identity==identity&&Ready(actual)
            &&ReferenceEquals(actual.Snapshot.Get<LocalRaidSharedPlayerProjection>(),projection)
            &&actual.Account.Selected?.Revision==account.Selected?.Revision
            // A later central publication cannot cancel half of an already
            // accepted native prefix. This immutable publication is delivered
            // completely, then the coalesced refresh drains its successors.
            &&(runtime is null||_recruiting.Snapshot.Runtimes.TryGetValue(runtime.RaidId,out var latest)
                &&latest.Generation==runtime.Generation);
        if(runtime is null||runtime.Phase==LocalRaidSharedRuntimePhase.Ended)
        {
            var terminal=recipient.Shared;
            if(terminal is null&&runtime is {Phase:LocalRaidSharedRuntimePhase.Ended})
            {
                terminal=new(runtime.RaidId,runtime.Generation);
                if(receiver.Snapshot.Get<LocalRaidSharedTownRecovery>() is {} recovery&&recovery.Current(identity.OwnerGuid,receiver.Snapshot)
                    &&(!recovery.Restored||!DeliversSettlementInTown(runtime.Reservation.Raid)))
                    terminal.Run=recovery.RunId;
                recipient.Shared=terminal;
            }
            if(terminal is null)return false;
            if(!terminal.Ended)
            {
                if(runtime is {Phase:LocalRaidSharedRuntimePhase.Ended})
                {
                    var settledRaid=projection.Raid??recipient.OwnRaid??runtime.Reservation.Raid;
                    byte finalStageIndex=runtime.Reservation.Program.Stages.Max(stage=>stage.WireIndex);
                    if(runtime.TimedOut)
                    {
                        if(runtime.AttemptCloseManifest is null)return true;
                        if(receiver.Snapshot.Get<LocalRaidSharedTownRecovery>() is {Restored:false} pending
                            &&pending.RaidId==runtime.RaidId&&pending.Current(identity.OwnerGuid,receiver.Snapshot))
                        {
                            if(!terminal.TimeoutReturnSent)
                            {
                                await SharedReturnAsync(recipient,receiver,Guard,token);
                                terminal.TimeoutReturnSent=true;terminal.Run=null;terminal.Boarded=false;
                            }
                            return true;
                        }
                    }
                    if(DeliversSettlementInTown(settledRaid)&&!terminal.RememberedGuideResult
                        &&runtime.SettledCompletions.TryGetValue(finalStageIndex,out var committed))
                    {
                        RememberGuideResult(identity,runtime,settledRaid,finalStageIndex,committed,client110);
                        terminal.RememberedGuideResult=true;
                    }
                    if((runtime.Stage.Scope.RaidType is 3 or 6||DeliversSettlementInTown(settledRaid))
                        &&runtime.SettledCompletions.ContainsKey(finalStageIndex)
                        &&(terminal.Run is not null||terminal.Boarded))
                    {
                        if(DeliversSettlementInTown(settledRaid)&&terminal.Initial
                            &&!runtime.History.IsDefaultOrEmpty&&runtime.History[0].Cursor<=terminal.Cursor+1)
                        {
                            foreach(var occurrence in runtime.History.Where(item=>item.Cursor>terminal.Cursor))
                            {
                                if(occurrence.Kind==LocalRaidSharedRuntimeEventKind.MonsterDeath&&occurrence.Monster is {} dead
                                    &&terminal.Personal is null&&occurrence.RunId==terminal.Run&&occurrence.RoomGeneration==terminal.RoomGeneration)
                                    await SendAsync(identity,38,client110?Client110DungeonPackets.DropsN38(dead):LocalDungeonDropPackets.DeathNotice(dead,[],occurrence.Actor?.Uid??identity.Uid),0,Guard,token);
                                await SharedBodiesAsync(identity,LocalRaidSharedFrames.Plans(occurrence,terminal.Run,terminal.RoomGeneration,runtime),Guard,token,terminal);
                                terminal.Cursor=occurrence.Cursor;
                            }
                        }
                        await SharedReturnAsync(recipient,receiver,Guard,token);
                        terminal.Run=null;terminal.Boarded=false;
                    }
                    if(DeliversSettlementInTown(settledRaid)&&runtime.SettledCompletions.ContainsKey(finalStageIndex)
                        &&AwaitingTownRestoration(settledRaid,terminal))return true;
                    foreach(var (stageIndex,completion) in runtime.SettledCompletions.OrderBy(pair=>pair.Key))
                    {
                        if(!terminal.Initial&&stageIndex<runtime.Stage.Scope.StageIndex)
                        {
                            terminal.DeliveredSettledPhases.Add(stageIndex);
                            continue;
                        }
                        await DeliverSettlementAsync(terminal,settledRaid,stageIndex,completion);
                        if(!terminal.DeliveredSettledPhases.Contains(stageIndex))return true;
                        if(stageIndex==finalStageIndex&&DeliversSettlementInTown(settledRaid))
                            ForgetGuideResult(identity,runtime.RaidId);
                    }
                    if(DeliversSettlementInTown(settledRaid)&&runtime.SettledCompletions.ContainsKey(finalStageIndex)
                        &&terminal.DeliveredSettledPhases.Contains(finalStageIndex)
                        &&recipient.OwnRaid is {} pendingRemove&&pendingRemove.RaidId==terminal.Raid)
                    {
                        long nowMs=Environment.TickCount64;
                        if(terminal.FinalSettlementDeliveredAtMs==0)terminal.FinalSettlementDeliveredAtMs=nowMs;
                        long remainMs=(long)GuideTerminalRemoveDelay.TotalMilliseconds-(nowMs-terminal.FinalSettlementDeliveredAtMs);
                        if(remainMs>0)
                        {
                            ScheduleWake(recipient,TimeSpan.FromMilliseconds(remainMs));
                            return true;
                        }
                    }
                    bool failed=!runtime.CompletedPhases.ContainsKey(finalStageIndex)
                        &&runtime.History.Any(occurrence=>occurrence.SourceEffects.OfType<LocalRaidSharedEndedEffect>()
                            .Any(ended=>ended.Reason!=LocalRaidSharedEndReason.Completed));
                    if(failed&&!terminal.DeliveredFailureResult)
                    {
                        var failFrame=LocalRaidSharedFrames.FailureFrame(runtime);
                        await SendAsync(identity,failFrame.Opcode,failFrame.Body,0,Guard,token);
                        terminal.DeliveredFailureResult=true;
                        try {await recipient.Context.RecordResultAsync("SharedRaidFailureResultSent",
                            $"Raid={runtime.RaidId}; Stage={runtime.Stage.Scope.StageIndex}; Character={identity.Uid}");}
                        catch { /* A diagnostic sink cannot undo a delivered result or close the connection. */ }
                    }
                }
                if(recipient.OwnParty is {} oldParty&&oldParty.RaidId==terminal.Raid)
                {
                    await SendAsync(identity,9,RemovePartyBody(oldParty.Index,recipient.Context),0,Guard,token);
                    recipient.OwnParty=null;RetirePeerTransport(recipient);
                }
                if(recipient.OwnRaid is {} oldRaid&&oldRaid.RaidId==terminal.Raid)
                {
                    await SendAsync(identity,LocalRaidPackets.ModifyOpcode,LocalRaidPackets.Removed(LocalRaidSharedProjection.Id(oldRaid,client110)),0,Guard,token);
                    recipient.OwnRaid=null;
                }
                if(terminal.Run is not null||terminal.Boarded)await SharedReturnAsync(recipient,receiver,Guard,token);
                terminal.Ended=true;recipient.List=null;
            }
            if(runtime is null){recipient.Shared=null;return false;}
            return true;
        }
        if(runtime.Phase==LocalRaidSharedRuntimePhase.DebitPending)return true;
        var receipt=recipient.Shared;
        if(receipt is null||receipt.Raid!=runtime.RaidId||receipt.Generation!=runtime.Generation)
        {receipt=new(runtime.RaidId,runtime.Generation);recipient.Shared=receipt;}
        if(runtime.History.IsDefaultOrEmpty)
            throw new ProtocolException("The recipient exceeded the bounded shared runtime history");
        if(projection.Raid is not {} raid)throw new LocalPlayerProjectionStaleException();
        // Only actual current subjects can produce new actor information. A
        // retired or disconnected-slot participant is never looked up as stale.
        foreach(var member in raid.Members)
        {
            if(member.Identity==identity||runtime.RetiredBindings.Contains(member.Identity)
                ||runtime.DisconnectedMembers.ContainsKey(member.Identity.Account)&&!_players.IsCurrent(member.Identity))continue;
            if(!_players.TryGet(member.Identity.Session,out var subject)||subject.Identity!=member.Identity)
                throw new LocalPlayerProjectionStaleException();
            await InfoAsync(recipient,identity,subject,Guard,0,token,includeDetails:true);
        }
        byte metadataState=LocalRaidSharedFrames.RaidState(runtime).State;
        bool settleInTown=DeliversSettlementInTown(raid);
        (long Cursor,byte Stage,LocalRaidRewardCompletion Completion)? phaseNotice=null;
        if(receipt.Initial
            &&receipt.StageIndex<runtime.Stage.Scope.StageIndex
            &&runtime.SettledCompletions.TryGetValue(receipt.StageIndex,out var priorSettlement))
        {
            var transition=settleInTown&&runtime.History[0].Cursor<=receipt.Cursor+1
                ?runtime.History.FirstOrDefault(item=>item.Cursor>receipt.Cursor&&item.SourceEffects.OfType<LocalRaidSharedPhaseEffect>()
                    .Any(phase=>phase.NextStage==runtime.Stage.Scope.StageIndex&&item.PhaseGeneration>phase.Scope.PhaseGeneration)):null;
            if(transition is not null)
                phaseNotice=(transition.Cursor,receipt.StageIndex,priorSettlement);
            else
            {
                if(settleInTown&&!await GuideTownReadyAsync())return true;
                if(raid is {RaidType:6,Mode:LocalRaidMode.Normal or LocalRaidMode.Hard})
                    await EnsureExitedRunReturnedAsync();
                await DeliverSettlementAsync(receipt,raid,receipt.StageIndex,priorSettlement);
            }
        }
        if(!receipt.Initial)
        {
            bool rejoinedNow=runtime.History.Any(item=>item.Kind==LocalRaidSharedRuntimeEventKind.MemberRejoined&&item.Actor==identity);
            bool useCurrentSnapshot=runtime.History[0].Cursor>1||rejoinedNow||runtime.Stage.Scope.StageIndex>0
                ||runtime.Reservation.InitialMechanics.SharedSource?.StartAtTick is not null;
            if(useCurrentSnapshot)
            {
                await SendAsync(identity,LocalRaidPackets.ModifyOpcode,LocalRaidPackets.Created(
                    LocalRaidSharedFrames.Metadata(raid,runtime.Stage.Scope.StageIndex,metadataState,runtime.Mechanics.Sanity,runtime.Runs.Values,client110),
                    LocalRaidSharedProjection.Members(raid,runtime.Mechanics.Sanity,runtime.Runs.Values,client110),client110),0,Guard,token);
                recipient.OwnRaid=raid;
                await SharedBodiesAsync(identity,LocalRaidSharedFrames.Current(runtime,_recruiting.CurrentTimestamp),Guard,token,receipt);
                receipt.LastFiendwarStage=runtime.Stage;receipt.LastFiendwarDomain=runtime.Mechanics.FiendwarDomain;
                receipt.Initial=true;receipt.StageIndex=runtime.Stage.Scope.StageIndex;receipt.MetadataState=metadataState;
                receipt.LeaderUid=raid.Leader.Uid;
                receipt.RaidVersion=raid.Version;
                receipt.PreyTargets=runtime.PreyPartyTargets;
                receipt.PreparationStarted=runtime.Stage.Scope.StageIndex>0||runtime.Mechanics.SharedSource?.PreparationStarted==true;
                receipt.Cursor=runtime.History[^1].Cursor;
                foreach(byte oldPhase in runtime.SettledCompletions.Keys)
                    if(oldPhase<runtime.Stage.Scope.StageIndex||rejoinedNow)
                        receipt.DeliveredSettledPhases.Add(oldPhase);
            }
            else
            {
                await SendInitialAsync(recipient,identity,receipt,runtime,raid,Guard,token);
            }
        }
        else if(runtime.History[0].Cursor>receipt.Cursor+1)
        {
            await SharedBodiesAsync(identity,LocalRaidSharedFrames.Current(runtime,_recruiting.CurrentTimestamp),Guard,token,receipt);
            receipt.LastFiendwarStage=runtime.Stage;receipt.LastFiendwarDomain=runtime.Mechanics.FiendwarDomain;
            receipt.PreyTargets=runtime.PreyPartyTargets;
            if(receipt.Run is {} priorRun&&(projection.Run?.RunId!=priorRun
                ||projection.Run.Members.Single(member=>member.Identity==identity).Life==LocalRaidSharedMemberLife.Exited))
            {
                if(projection.Run is not {AreaTransition:true} exitedTransition||exitedTransition.RunId!=priorRun)
                    await SharedReturnAsync(recipient,receiver,Guard,token);
                receipt.Run=null;receipt.LastRun=null;receipt.Personal=null;receipt.PersonalReady=null;receipt.Initialized.Clear();
            }
            receipt.PreparationStarted=runtime.Stage.Scope.StageIndex>0||runtime.Mechanics.SharedSource?.PreparationStarted==true;
            receipt.Cursor=runtime.History[^1].Cursor;
            foreach(byte oldPhase in runtime.SettledCompletions.Keys.Where(stage=>stage<runtime.Stage.Scope.StageIndex))
                receipt.DeliveredSettledPhases.Add(oldPhase);
        }
        if(receipt.RaidVersion!=raid.Version)
        {
            if(raid.RaidType!=3||recipient.OwnRaid is not {} previous||previous.RaidId!=raid.RaidId
                ||!previous.Members.AsSpan().SequenceEqual(raid.Members.AsSpan()))
                await SendAsync(identity,LocalRaidPackets.ModifyOpcode,LocalRaidPackets.MembersChanged(
                    LocalRaidSharedProjection.Id(raid,client110),
                    LocalRaidSharedProjection.Members(raid,runtime.Mechanics.Sanity,runtime.Runs.Values,client110),client110),0,Guard,token);
            recipient.OwnRaid=raid;receipt.RaidVersion=raid.Version;
        }
        bool stageChanged=receipt.StageIndex!=runtime.Stage.Scope.StageIndex;
        bool leaderChanged=receipt.LeaderUid!=raid.Leader.Uid;
        if(phaseNotice is null&&(stageChanged||receipt.MetadataState!=metadataState||leaderChanged))await SendMetadataAsync();
        async ValueTask SendMetadataAsync()
        {
            await SendAsync(identity,LocalRaidPackets.ModifyOpcode,LocalRaidPackets.MetadataChanged(
                LocalRaidSharedFrames.Metadata(raid,runtime.Stage.Scope.StageIndex,metadataState,runtime.Mechanics.Sanity,runtime.Runs.Values,client110),client110),0,Guard,token);
            receipt.StageIndex=runtime.Stage.Scope.StageIndex;receipt.MetadataState=metadataState;
            receipt.LeaderUid=raid.Leader.Uid;
            if(stageChanged)receipt.PreyTargets=ImmutableDictionary<byte,int>.Empty;
        }
        var wireParty=ActualParty(_recruiting,identity);
        var displayed=recipient.OwnParty??recipient.PreviousParty;
        if(displayed is not null&&displayed.PartyId!=wireParty?.PartyId)
        {
            await SendAsync(identity,9,RemovePartyBody(displayed.Index,recipient.Context),0,Guard,token);
            recipient.OwnParty=null;RetirePeerTransport(recipient);receipt.PartyBody=null;
        }
        recipient.PreviousParty=null;
        if(wireParty is not null)
        {
            var body=LocalRaidSharedProjection.Party(wireParty,recipient.Context);
            bool rosterRequired=recipient.OwnParty?.PartyId!=wireParty.PartyId||receipt.PartyBody is null||!receipt.PartyBody.AsSpan().SequenceEqual(body);
            bool PartyCurrent()=>Guard()&&ActualParty(_recruiting,identity) is {} current
                &&current.PartyId==wireParty.PartyId&&current.Leader==wireParty.Leader
                &&current.Members.AsSpan().SequenceEqual(wireParty.Members.AsSpan());
            await PartyWithNativePeersAsync(recipient,identity,wireParty,body,rosterRequired,PartyCurrent,token);
            recipient.OwnParty=wireParty;receipt.PartyBody=body;
        }
        if(!receipt.PreparationStarted&&runtime.Stage.Scope.StageIndex==0&&!runtime.Stage.Cleared
            &&runtime.Mechanics.SharedSource is {PreparationStarted:true})
        {
            await SharedBodiesAsync(identity,LocalRaidSharedFrames.CombatStarted(runtime),Guard,token,receipt);
            receipt.PreparationStarted=true;
        }
        bool onPreyDeck=runtime.Stage.Scope.RaidType==3&&runtime.Reservation.Lobby.PreyDeck is {} deck
            &&LocalRaidLobbyRules.SameArea(receiver.Channel.Position,deck)
            &&receiver.Snapshot.Get<LocalDungeonState>() is null or {Phase:LocalDungeonPhase.Idle};
        bool boardedDuringPreparation=onPreyDeck&&runtime.Phase==LocalRaidSharedRuntimePhase.Running
            &&runtime.Stage.Scope.StageIndex==0&&!runtime.Stage.Cleared;
        if(!receipt.Boarded&&(runtime.OpenPreyDeck is not null||boardedDuringPreparation))
        {
            if(runtime.OpenPreyDeck is not null&&!receipt.PreparationStarted)
            {
                await SendAsync(identity,LocalRaidPackets.StateOpcode,LocalRaidPackets.State(2,checked((sbyte)runtime.Stage.Scope.StageIndex)),0,Guard,token);
                receipt.PreparationStarted=true;
            }
            if(onPreyDeck)
                await SharedReturnAsync(recipient,receiver,Guard,token);
            receipt.Boarded=true;
        }
        foreach(var occurrence in runtime.History.Where(item=>item.Cursor>receipt.Cursor))
        {
            var affected=occurrence.RunsAfter.FirstOrDefault(run=>run.Members.Any(member=>member.Identity==identity))
                ??(occurrence.RunAfter?.Members.Any(member=>member.Identity==identity)==true?occurrence.RunAfter:null);
            if(phaseNotice is {} notice&&occurrence.Cursor==notice.Cursor)
            {
                if(!await GuideTownReadyAsync())return true;
                if(receipt.PreparedPhaseTransitionCursor!=occurrence.Cursor)
                {
                    await SendMetadataAsync();
                    await SharedBodiesAsync(identity,LocalRaidSharedFrames.Plans(occurrence,receipt.Run,receipt.RoomGeneration,runtime),Guard,token,receipt);
                    receipt.PreparedPhaseTransitionCursor=occurrence.Cursor;
                }
                await DeliverSettlementAsync(receipt,raid,notice.Stage,notice.Completion);
            }
            else
            {
                await SharedBodiesAsync(identity,LocalRaidSharedFrames.Plans(occurrence,receipt.Run,receipt.RoomGeneration,runtime),Guard,token,receipt);
            }
            if(affected is {} run)
            {
                var own=run.Members.Single(member=>member.Identity==identity);
                bool exited=own.Life==LocalRaidSharedMemberLife.Exited;
                if(run.Entered&&!exited&&(receipt.Run!=run.RunId||receipt.RoomGeneration!=run.RoomGeneration))
                {
                    bool entry=receipt.Run!=run.RunId;
                    if(entry)receipt.Initialized.Clear();
                    bool prepareLoader=entry&&projection.LoaderPreparedRunId!=run.RunId;
                    await DeliverSceneAsync(run,entry,prepareLoader,!receipt.Initialized.Contains((run.Room.X,run.Room.Y)),
                        LocalRaidSharedFrames.EventStageSymbols(occurrence,runtime.Stage.Symbols));
                    receipt.Run=run.RunId;receipt.RoomGeneration=run.RoomGeneration;receipt.LastRun=run;
                }
                if(own.Life is LocalRaidSharedMemberLife.Ready or LocalRaidSharedMemberLife.Dead)
                    receipt.Initialized.Add((run.Room.X,run.Room.Y));
                if(receipt.Personal is null&&occurrence.Kind==LocalRaidSharedRuntimeEventKind.MonsterDeath&&occurrence.Monster is {} dead
                    &&occurrence.RunId==run.RunId&&occurrence.RoomGeneration==run.RoomGeneration
                    &&receipt.Run==run.RunId&&receipt.RoomGeneration==run.RoomGeneration)
                    await SendAsync(identity,38,client110?Client110DungeonPackets.DropsN38(dead):LocalDungeonDropPackets.DeathNotice(dead,[],occurrence.Actor?.Uid??identity.Uid),0,Guard,token);
                if(receipt.Personal is null&&occurrence.Kind==LocalRaidSharedRuntimeEventKind.PlayerDeath&&occurrence.Actor is {} died
                    &&occurrence.RunId==run.RunId&&occurrence.RoomGeneration==run.RoomGeneration
                    &&receipt.Run==run.RunId&&receipt.RoomGeneration==run.RoomGeneration)
                    await SendAsync(identity,32,LocalRevivalPackets.State(died.Uid,false),0,Guard,token);
                foreach(var death in occurrence.SourceEffects.OfType<LocalRaidSharedPlayerDeathEffect>())
                    if(receipt.Personal is null&&death.Run.RunId==receipt.Run&&death.Run.RoomGeneration==receipt.RoomGeneration)
                        await SendAsync(identity,32,LocalRevivalPackets.State(death.Member.Uid,false),0,Guard,token);
                if(occurrence.Kind==LocalRaidSharedRuntimeEventKind.Revival&&occurrence.Actor is {} revived
                    &&occurrence.RunId==run.RunId&&occurrence.RoomGeneration==run.RoomGeneration
                    &&receipt.Run==run.RunId&&receipt.RoomGeneration==run.RoomGeneration)
                {
                    await SendAsync(identity,32,LocalRevivalPackets.State(revived.Uid,true),0,Guard,token);
                    if(revived==identity)await SendAsync(identity,14,client110
                        ?Client110DungeonPackets.ReviveCoinUpdate(checked((uint)receiver.Snapshot.Get<LocalAssetsSnapshot>()!.Coin))
                        :LocalRevivalPackets.Coin(checked((uint)receiver.Snapshot.Get<LocalAssetsSnapshot>()!.Coin)),0,Guard,token);
                }
                if(exited&&receipt.Run==run.RunId)
                {
                    if(!run.AreaTransition)await SharedReturnAsync(recipient,receiver,Guard,token);
                    receipt.Run=null;receipt.LastRun=null;receipt.Personal=null;receipt.PersonalReady=null;receipt.Initialized.Clear();
                }
            }
            else if(receipt.Run is not null&&occurrence.RunsAfter.IsEmpty&&occurrence.RunAfter is null
                &&occurrence.SourceEffects.Any(effect=>effect is LocalRaidSharedPhaseEffect {NextStage:not null} phase&&occurrence.PhaseGeneration>phase.Scope.PhaseGeneration))
            {
                await SharedReturnAsync(recipient,receiver,Guard,token);receipt.Run=null;receipt.LastRun=null;receipt.Personal=null;receipt.PersonalReady=null;receipt.Initialized.Clear();
            }
            await PersonalOccurrenceAsync(recipient,receiver,receipt,runtime,occurrence,affected,Guard,token);
            if(affected is {Entered:true,Phase:LocalDungeonPhase.Ready} loaded&&receipt.Personal is null
                &&receipt.Run==loaded.RunId&&receipt.RoomGeneration==loaded.RoomGeneration
                &&loaded.Members.Single(member=>member.Identity==identity) is {Life:LocalRaidSharedMemberLife.Ready or LocalRaidSharedMemberLife.Dead} loadedMember
                &&loadedMember.PersonalScene is not {Active:true} and not {AwaitingParentLoad:true}
                &&(receipt.ReadyRun!=loaded.RunId||receipt.ReadyRoom!=loaded.RoomGeneration))
            {
                await SharedRoomReadyAsync(receiver,receipt,runtime,Guard,token,loadedMember.Life==LocalRaidSharedMemberLife.Dead,client110,loaded);receipt.ReadyRun=loaded.RunId;receipt.ReadyRoom=loaded.RoomGeneration;
                receipt.Initialized.Add((loaded.Room.X,loaded.Room.Y));
            }
            // Never skip a required scene/death prefix after a partial send.
            receipt.Cursor=occurrence.Cursor;
        }
        if(runtime.Stage.Scope.RaidType is 3 or 6 or 7&&!ReferenceEquals(receipt.PreyTargets,runtime.PreyPartyTargets))
        {
            foreach(var removed in receipt.PreyTargets.OrderBy(p=>p.Key))
                if(!runtime.PreyPartyTargets.ContainsKey(removed.Key))
                    await SendAsync(identity,LocalRaidPackets.PreyNoticeOpcode,LocalRaidPackets.PreyTargetNotice(2,removed.Key,0),0,Guard,token);
            foreach(var current in runtime.PreyPartyTargets.OrderBy(p=>p.Key))
                if(!receipt.PreyTargets.TryGetValue(current.Key,out int priorArea)||priorArea!=current.Value)
                    await SendAsync(identity,LocalRaidPackets.PreyNoticeOpcode,LocalRaidPackets.PreyTargetNotice(1,current.Key,checked((uint)current.Value)),0,Guard,token);
            receipt.PreyTargets=runtime.PreyPartyTargets;
        }
        if(runtime.Stage.Scope.RaidType==2&&runtime.Mechanics.FiendwarDomain is {} fwDom
            &&(receipt.LastFiendwarStage is not {} prevFwStage||receipt.LastFiendwarDomain is not {} prevFwDom
                ||!ReferenceEquals(prevFwStage,runtime.Stage)||!ReferenceEquals(prevFwDom,fwDom)))
        {
            var fwFrames=receipt.LastFiendwarStage is not null&&receipt.LastFiendwarDomain is not null
                ?LocalRaidSharedFrames.FiendwarBoardDelta(runtime,receipt.LastFiendwarStage,receipt.LastFiendwarDomain,
                    runtime.Stage,fwDom,identity.Uid)
                :LocalRaidSharedFrames.FiendwarBoardSnapshot(runtime,runtime.Stage,fwDom,clearBoard:true);
            await SharedBodiesAsync(identity,fwFrames,Guard,token,receipt);
            receipt.LastFiendwarStage=runtime.Stage;
            receipt.LastFiendwarDomain=fwDom;
        }
        if(projection.Run is {Entered:true} currentEntered
            &&currentEntered.Members.Single(member=>member.Identity==identity) is {Life:not LocalRaidSharedMemberLife.Exited} currentMember
            &&(receipt.Run!=currentEntered.RunId||receipt.RoomGeneration!=currentEntered.RoomGeneration))
        {
            bool entry=receipt.Run!=currentEntered.RunId;
            if(entry)receipt.Initialized.Clear();
            bool prepareLoader=entry&&projection.LoaderPreparedRunId!=currentEntered.RunId;
            await DeliverSceneAsync(currentEntered,entry,prepareLoader,!receipt.Initialized.Contains((currentEntered.Room.X,currentEntered.Room.Y)),
                runtime.Stage.Symbols);
            receipt.Run=currentEntered.RunId;receipt.RoomGeneration=currentEntered.RoomGeneration;receipt.LastRun=currentEntered;
            if(currentMember.Life is LocalRaidSharedMemberLife.Ready or LocalRaidSharedMemberLife.Dead)
                receipt.Initialized.Add((currentEntered.Room.X,currentEntered.Room.Y));
        }
        if(projection.Run is {Entered:true,Phase:LocalDungeonPhase.Ready} ready
            &&ready.Members.Single(member=>member.Identity==identity).Life is LocalRaidSharedMemberLife.Ready or LocalRaidSharedMemberLife.Dead
            &&projection.PersonalScene is not {Active:true} and not {AwaitingParentLoad:true}
            &&receipt.Run==ready.RunId&&receipt.RoomGeneration==ready.RoomGeneration
            &&(receipt.ReadyRun!=ready.RunId||receipt.ReadyRoom!=ready.RoomGeneration))
        {
            // ACK37 belongs only to its real caller. Native scene activation
            // waits for every surviving real member to finish this same room.
            await SharedRoomReadyAsync(receiver,receipt,runtime,Guard,token,ready.Members.Single(member=>member.Identity==identity).Life==LocalRaidSharedMemberLife.Dead,client110,ready);
            receipt.ReadyRun=ready.RunId;receipt.ReadyRoom=ready.RoomGeneration;
            receipt.Initialized.Add((ready.Room.X,ready.Room.Y));
        }
        if(projection.PersonalScene is {Active:true,Phase:LocalRaidSharedPersonalScenePhase.Ready} personal
            &&receipt.Personal?.Fence==personal.Fence&&receipt.PersonalReady!=personal.Fence.SceneId)
        {await SharedRoomReadyAsync(receiver,receipt,runtime,Guard,token,client110:client110);receipt.PersonalReady=personal.Fence.SceneId;}
        if(projection.Run is {Entered:true,Phase:LocalDungeonPhase.Ready,Cleared:false} coinRun
            &&receipt.Personal is null&&receipt.Run==coinRun.RunId&&receipt.ReadyRun==coinRun.RunId&&receipt.ReadyRoom==coinRun.RoomGeneration
            &&coinRun.Members.Single(member=>member.Identity==identity) is {Life:LocalRaidSharedMemberLife.Dead} downed
            &&downed.PersonalScene is not {Active:true} and not {AwaitingParentLoad:true}
            &&receipt.LastDeathNotice!=(coinRun.RunId,downed.DeathCycle)
            &&LocalRaidRecruiting.AvailableRevivalCoins(runtime,coinRun) is {} coins)
        {
            string scope=coins.PhaseShared?"本阶段全团":"当前地下城全队";
            var notice=LocalChatPackets.Private(1,0,"[系统 攻坚战]",$"{scope}复活币剩余 {coins.Remaining}/{coins.Maximum} 次。");
            await SendAsync(identity,LocalChatPackets.PrivateOpcode,notice,0,Guard,token);
            receipt.LastDeathNotice=(coinRun.RunId,downed.DeathCycle);
        }
        if(runtime.Stage.Scope.RaidType==7&&runtime.Mechanics.Sanity is {} latestSanity)
        {
            byte[] sanityBody=LocalRaidSharedFrames.SanityInfo(latestSanity,runtime.Runs.Values);
            if(receipt.LastSanityBody is null||!receipt.LastSanityBody.AsSpan().SequenceEqual(sanityBody))
            {
                await SendAsync(identity,LocalRaidStagePackets.SanityInfoOpcode,sanityBody,0,Guard,token);
                receipt.LastSanityBody=sanityBody;
            }
        }
        foreach(var (stageIndex,completion) in runtime.SettledCompletions.OrderBy(pair=>pair.Key))
            if(!settleInTown||receipt.PendingSettlementPhase==stageIndex||receipt.Run is null&&!AwaitingTownRestoration(raid,receipt))
            {
                if(raid is {RaidType:6,Mode:LocalRaidMode.Normal or LocalRaidMode.Hard})
                    await EnsureExitedRunReturnedAsync();
                await DeliverSettlementAsync(receipt,raid,stageIndex,completion);
            }
        return true;

        async ValueTask DeliverSceneAsync(LocalRaidSharedRun sceneRun,bool entry,bool prepareLoader,bool create,IReadOnlyDictionary<int,int> symbols)
        {
            if(entry&&prepareLoader&&sceneRun.Members.Length>=2)
            {
                var preLoader=new List<(ushort Opcode,byte[] Body)>();
                foreach(var row in sceneRun.Members)
                {
                    if(row.Life==LocalRaidSharedMemberLife.Exited||!_players.TryGet(row.Identity.Session,out var peerView)
                        ||peerView.Identity!=row.Identity||peerView.Account.Selected is not {} peerChar)continue;
                    var peerActor=LocalEntryModule.View(peerChar);
                    preLoader.Add((2,LocalActorProjection.Mode0(recipient.Context,peerView.Snapshot,peerActor)));
                    preLoader.Add((2,LocalActorProjection.TownMode1(recipient.Context,peerView.Snapshot,row.Identity.OwnerGuid,peerActor)));
                    if(client110&&row.Identity==identity
                        &&peerView.Snapshot.Get<LocalAssetsSnapshot>() is {} ownAssets&&ownAssets.BelongsTo(peerView.Account))
                    {
                        foreach(var (wornOpcode,wornBody) in Client110AssetsSkillsModule.BuildWornRestoreAfterMode1(
                            peerChar,ownAssets,petNames:recipient.Context.PetNames))
                            preLoader.Add((wornOpcode,wornBody));
                    }
                }
                foreach(var row in sceneRun.Members)
                    if(row.Life!=LocalRaidSharedMemberLife.Exited)
                        preLoader.Add((3,LocalDungeonPackets.State(row.Identity.Uid)));
                byte hostSlot=sceneRun.Members.SingleOrDefault(row=>row.Identity==sceneRun.Leader)?.Slot??0;
                preLoader.Add((26,LocalPartyP2pPackets.Host(hostSlot)));
                await SharedBodiesAsync(identity,preLoader,Guard,token);
            }
            var frames=LocalRaidSharedFrames.Scene(sceneRun,identity,account,recipient.Context,entry,
                prepareLoader:prepareLoader,create:create,runtime.Mechanics.Sanity,runtime.Runs.Values,symbols);
            await SharedBodiesAsync(identity,frames,Guard,token,receipt);
            if(entry&&client110)
            {
                var stageDef=runtime.Reservation.Program.Stages.FirstOrDefault(s=>s.WireIndex==runtime.Stage.Scope.StageIndex);
                if(stageDef?.Areas.FirstOrDefault(a=>a.DungeonId==sceneRun.Prepared.Dungeon&&a.LimitTimeRaw is >0)?.LimitTimeRaw is >0 and int battleLimitSec)
                {
                    long nowUnix=DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                    long freq=runtime.Origin.TimestampFrequency>0?runtime.Origin.TimestampFrequency:System.Diagnostics.Stopwatch.Frequency;
                    long elapsed=sceneRun.StartedAtTick>0
                        ?Math.Max(0L,(long)((_recruiting.CurrentTimestamp-sceneRun.StartedAtTick)/(double)freq))
                        :0L;
                    uint startUnix=checked((uint)Math.Max(0L,nowUnix-elapsed));
                    await SendAsync(identity,Client110LegionPreBakalPackets.LegionTimerNoticeOpcode,
                        Client110LegionPreBakalPackets.Notice1474(checked((uint)battleLimitSec),startUnix),0,Guard,token);
                }
            }
            try
            {
                await recipient.Context.RecordResultAsync("SharedRaidSceneDelivered",
                    $"Raid={runtime.RaidId}; Run={sceneRun.RunId}; Dungeon={sceneRun.Prepared.Dungeon}; Room={sceneRun.Room.MapId}({sceneRun.Room.X},{sceneRun.Room.Y}); Gen={sceneRun.RoomGeneration}; Entry={entry}; PrepareLoader={prepareLoader}; Create={create}; Members={sceneRun.Members.Length}; Character={identity.Uid}");
            }
            catch { /* A diagnostic sink cannot undo a delivered scene or close the connection. */ }
        }

        async ValueTask EnsureExitedRunReturnedAsync()
        {
            if(receipt.Run is not {} activeRun)return;
            bool stillInRun=projection.Run is {Entered:true} currentRun
                &&currentRun.RunId==activeRun
                &&currentRun.Members.Any(member=>member.Identity==identity&&member.Life!=LocalRaidSharedMemberLife.Exited);
            if(stillInRun)return;
            await SharedReturnAsync(recipient,receiver,Guard,token);
            receipt.Run=null;receipt.LastRun=null;receipt.Personal=null;receipt.PersonalReady=null;receipt.Initialized.Clear();
        }

        bool AwaitingTownRestoration(LocalSharedRaid settledRaid,SharedReceipt target)
        {
            if(receiver.Snapshot.Get<LocalRaidSharedTownRecovery>() is not {} recovery
                ||recovery.RaidId!=settledRaid.RaidId||!recovery.Current(identity.OwnerGuid,receiver.Snapshot))
                return false;
            if(!recovery.Restored)return true;
            long nowMs=Environment.TickCount64;
            if(target.TownRestoredRun!=recovery.RunId)
            {
                target.TownRestoredRun=recovery.RunId;
                target.TownRestoredAtMs=nowMs;
                target.TownSceneReadyAtMs=0;
            }
            Guid? readyRun;
            lock(recipient.Gate)readyRun=recipient.TownSceneReadyRun;
            if(readyRun==recovery.RunId)
            {
                if(target.TownSceneReadyAtMs==0)target.TownSceneReadyAtMs=nowMs;
                long postWaitMs=(long)GuideTownPostReadyDelay.TotalMilliseconds-(nowMs-target.TownSceneReadyAtMs);
                if(postWaitMs<=0)return false;
                ScheduleWake(recipient,TimeSpan.FromMilliseconds(postWaitMs));
                return true;
            }
            long waitMs=(long)GuideTownSceneFallbackDelay.TotalMilliseconds-(nowMs-target.TownRestoredAtMs);
            if(waitMs<=0)return false;
            ScheduleWake(recipient,TimeSpan.FromMilliseconds(waitMs));
            return true;
        }

        async ValueTask<bool> GuideTownReadyAsync()
        {
            if(receipt.Run is not null)
            {
                await SharedReturnAsync(recipient,receiver,Guard,token);
                receipt.Run=null;receipt.LastRun=null;receipt.Personal=null;receipt.PersonalReady=null;receipt.Initialized.Clear();
            }
            return !AwaitingTownRestoration(raid,receipt);
        }

        async ValueTask DeliverSettlementAsync(SharedReceipt target,LocalSharedRaid settledRaid,byte stage,LocalRaidRewardCompletion completion)
        {
            if(target.DeliveredSettledPhases.Contains(stage))return;
            bool guideInTown=DeliversSettlementInTown(settledRaid);
            var frames=LocalRaidSharedFrames.SettlementFrames(runtime!,settledRaid,stage,completion,client110);
            if(!guideInTown)
            {
                if(target.PendingSettlementPhase!=stage)
                {
                    target.PendingSettlementPhase=stage;
                    target.SentSettlementFrames=0;
                }
                while(target.SentSettlementFrames<frames.Length)
                {
                    var (opcode,body)=frames[target.SentSettlementFrames];
                    await SendAsync(identity,opcode,body,0,Guard,token);
                    target.SentSettlementFrames++;
                }
                if(client110 && _weeklyMissions is not null && completion is { RaidType: 6, Mode: LocalRaidMode.Hard }
                    && stage == runtime!.Reservation.Program.Stages.Max(row => row.WireIndex)
                    && account.Selected is { } selected && completion.Members.Any(m => m.Member.Uid == selected.Id && m.Eligible)
                    && await _weeklyMissions.ReadClient110ChnWeeklyMissionAsync(account,token) is { } weekly
                    && weekly.WeeklyCycleId == Client110ChnWeeklyMissionRules.ComputeWeeklyCycleId(completion.CompletedAt)
                    && weekly.FindCharacter(selected.Id) is not null)
                    await SendAsync(identity,Client110ChnWeeklyMissionPackets.NoticeOpcode,
                        Client110ChnWeeklyMissionModule.BuildNotice1956(weekly,selected.Id),0,Guard,token);
                target.DeliveredSettledPhases.Add(stage);
                target.PendingSettlementPhase=null;
            }
            else
            {
                long nowMs=Environment.TickCount64;
                if(target.PendingSettlementPhase!=stage)
                {
                    target.PendingSettlementPhase=stage;
                    target.SentSettlementFrames=0;
                    target.PendingSettlementStartedAtMs=nowMs;
                }
                bool fast=target.TownSceneReadyAtMs==0;
                long step1Ms=fast?60:1200;
                long step2Ms=fast?120:2900;
                long step3Ms=fast?180:4100;
                var steps=new List<(long DueMs,(ushort Opcode,byte[] Body)[] Frames)>
                {
                    (0,[frames[0],(LocalRaidPackets.StateOpcode,LocalRaidPackets.State(3,0))])
                };
                if(frames.Length>1)
                {
                    steps.Add((step1Ms,[(LocalRaidPackets.StateOpcode,LocalRaidPackets.State(4,0))]));
                    steps.Add((step2Ms,[frames[1]]));
                    if(frames.Length>2)
                        steps.Add((step3Ms,[..frames[2..]]));
                }
                long elapsedMs=nowMs-target.PendingSettlementStartedAtMs;
                while(target.SentSettlementFrames<steps.Count)
                {
                    var (dueMs,stepFrames)=steps[target.SentSettlementFrames];
                    long remainMs=dueMs-elapsedMs;
                    if(remainMs>0)
                    {
                        ScheduleWake(recipient,TimeSpan.FromMilliseconds(remainMs));
                        return;
                    }
                    foreach(var (opcode,body) in stepFrames)
                        await SendAsync(identity,opcode,body,0,Guard,token);
                    target.SentSettlementFrames++;
                }
                target.DeliveredSettledPhases.Add(stage);
                target.PendingSettlementPhase=null;
            }
            try
            {
                string summary=string.Join(",",frames.Select(f=>f.Opcode==LocalRaidStagePackets.RewardListOpcode&&f.Body.Length>0
                    ?$"587({f.Body[0]})":f.Opcode.ToString()));
                await recipient.Context.RecordResultAsync("SharedRaidSettlementSent",
                    $"Raid={runtime!.RaidId}; Stage={stage}; Character={identity.Uid}; Frames={summary}");
            }
            catch { /* A diagnostic sink cannot undo a delivered settlement or close the connection. */ }
        }
    }
    private async ValueTask SharedBodiesAsync(LocalPlayerIdentity identity,IEnumerable<(ushort Opcode,byte[] Body)> bodies,
        Func<bool> guard,CancellationToken token,SharedReceipt? receipt=null)
    {
        var materialized=bodies.ToArray();
        if(materialized.Length>32768||materialized.Sum(body=>(long)body.Body.Length)>4*1024*1024)
            throw new ProtocolException("Shared native projection exceeds its finite byte budget");
        foreach(var body in materialized)
        {
            await SendAsync(identity,body.Opcode,body.Body,0,guard,token);
            if(receipt is not null&&body.Opcode==LocalRaidStagePackets.SanityInfoOpcode)
                receipt.LastSanityBody=body.Body;
        }
    }
    private async ValueTask SharedReturnAsync(Recipient recipient,LocalPlayerConnectionView receiver,Func<bool> guard,CancellationToken token)
    {
        var actor=LocalRaidSharedProjection.Actor(receiver);
        if(recipient.Context.Client110Bridge)
        {
            await SendAsync(receiver.Identity,23,Client110EntryPackets.Area(actor),0,guard,token);
            await SendAsync(receiver.Identity,24,Client110EntryPackets.Town(actor),0,guard,token);
            return;
        }
        await SendAsync(receiver.Identity,23,LocalEntryPackets.Area(actor),0,guard,token);
        await SendAsync(receiver.Identity,24,LocalEntryPackets.Town(actor),0,guard,token);
    }
}
