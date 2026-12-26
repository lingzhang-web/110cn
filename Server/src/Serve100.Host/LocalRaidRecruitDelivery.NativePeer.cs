using Serve100.Game;
using Serve100.Protocol;

namespace Serve100.Host;

public sealed partial class LocalRaidRecruitDelivery
{
    private sealed record NativePeerReceipt(Guid PartyId,byte[] Body,byte HostSlot)
    {
        internal long LastRefresh {get;set;}
    }

    private static bool DelaysCombatParty(LocalSharedRaid? raid) =>
        raid is {Mode:LocalRaidMode.Normal,RaidType:3 or 6 or 7}
            or {Mode:LocalRaidMode.Hard,RaidType:6};

    private static LocalSharedRaidParty? ActualParty(LocalRaidRecruiting recruiting,LocalPlayerIdentity player)
    {
        var state=recruiting.Snapshot;
        if(!state.Memberships.TryGetValue(player.Account,out var binding)||binding.Identity!=player
            ||!state.Raids.TryGetValue(binding.RaidId,out var raid))return null;
        if(!state.Runtimes.TryGetValue(raid.RaidId,out var runtime))
            return DelaysCombatParty(raid)?null:recruiting.FindParty(player);
        if(runtime.Phase!=LocalRaidSharedRuntimePhase.Running||runtime.RetiredBindings.Contains(player)
            ||runtime.DisconnectedMembers.ContainsKey(player.Account))return null;
        var party=(raid.Mode,raid.RaidType) switch
        {
            (LocalRaidMode.Normal,3)=>recruiting.PreyCombatParty(player),
            (LocalRaidMode.Normal,6 or 7) or (LocalRaidMode.Hard,6)=>recruiting.ConfirmedCombatParty(player),
            _=>state.Parties.Values.FirstOrDefault(p=>p.RaidId==raid.RaidId&&p.Members.Any(m=>m.Identity==player))
        };
        if(party is null||!runtime.Runs.TryGetValue(party.PartyId,out var run))return party;
        if(run.AreaTransition||run.Phase==LocalDungeonPhase.Idle||run.Members.All(member=>member.Life==LocalRaidSharedMemberLife.Exited))
        {
            var active=party.Members.RemoveAll(row=>runtime.RetiredBindings.Contains(row.Identity)
                ||runtime.DisconnectedMembers.ContainsKey(row.Identity.Account));
            if(!active.Any(row=>row.Identity==player))return null;
            return active.Length==party.Members.Length?party:party with {Members=active,
                Leader=active.Any(row=>row.Identity==party.Leader)?party.Leader:active[0].Identity};
        }
        var rows=party.Members.RemoveAll(row=>!run.Members.Any(member=>member.Identity==row.Identity
            &&member.Life!=LocalRaidSharedMemberLife.Exited));
        if(!rows.Any(row=>row.Identity==player))return null;
        return rows.Length==party.Members.Length?party:party with {Members=rows,
            Leader=rows.Any(row=>row.Identity==run.Leader)?run.Leader:rows[0].Identity};
    }

    internal static LocalSharedRaidParty? ActualParty(RouteContext context)
    {
        if(context.Players is not {} players||!players.TryGetIdentity(context.Session,out var identity)
            ||identity.ChannelId!=context.ChannelId||ResolveRecruiting(context) is not {} recruiting)return null;
        return ActualParty(recruiting,identity);
    }

    private static void RetirePeerTransport(Recipient recipient)
    {
        if(recipient.PeerTransport is null)return;
        recipient.PeerTransport=null;
        recipient.Context.PeerRoutes?.RetireStale();
    }

    // Runs inside the existing bounded recipient worker and projection gate.
    // Endpoints precede N9 binding, then refresh the final member objects. The
    // native host selector follows N9 and precedes dungeon loader notices.
    private async ValueTask PartyWithNativePeersAsync(Recipient recipient,LocalPlayerIdentity identity,LocalSharedRaidParty party,
        byte[] roster,bool rosterRequired,Func<bool> guard,CancellationToken token)
    {
        bool needsNativePeers=party.Members.Length>=2&&recipient.Context.NativePeerIdentify is not null;
        var peers=!needsNativePeers?null:LocalRaidP2pModule.Capture(party,_players,recipient.Context);
        if(peers is null)
        {
            RetirePeerTransport(recipient);
            // Multi-member native P2P parties require N11 endpoints before N9 binding;
            // never emit a bare N9 with zeroed peer endpoints/keys.
            if(needsNativePeers)throw new LocalPlayerProjectionStaleException();
            if(rosterRequired)await SendAsync(identity,9,roster,0,guard,token);
            return;
        }
        var previous=recipient.PeerTransport;
        bool changed=previous is null||previous.PartyId!=party.PartyId||previous.HostSlot!=peers.HostSlot
            ||!previous.Body.AsSpan().SequenceEqual(peers.Body);
        if(!changed&&!rosterRequired)
        {
            // Never recreate a roster or a dungeon to repair one silent transport.
            // Both clients retain their original slot, peer key and learned ports.
            long now=Environment.TickCount64;
            if(!recipient.Context.Client110Bridge || recipient.Context.PeerRoutes is not {} routes
                || previous!.LastRefresh!=0 && now-previous.LastRefresh<30000
                || !_recruiting.Snapshot.Runtimes.TryGetValue(party.RaidId,out var runtime)
                || !runtime.Runs.TryGetValue(party.PartyId,out var room)
                || room.Prepared is not {RaidType:6, Mode:LocalRaidMode.Normal or LocalRaidMode.Hard}
                || room.Phase!=LocalDungeonPhase.Ready || room.AreaTransition
                || !room.Members.Any(m=>m.Identity==identity&&InRoom(m))
                || !room.Members.Any(m=>m.Identity!=identity&&InRoom(m)
                    &&routes.NeedsRaidRefresh(party.PartyId,identity.Session.Id,m.Identity.Session.Id)))return;
            bool StillHere()=>Current()&&_recruiting.Snapshot.Runtimes.TryGetValue(party.RaidId,out var active)
                &&active.Runs.TryGetValue(party.PartyId,out var live)&&ReferenceEquals(live,room);
            await SendAsync(identity,11,peers.Body,0,StillHere,token);
            await SendAsync(identity,26,LocalPartyP2pPackets.Host(peers.HostSlot),0,StillHere,token);
            previous.LastRefresh=now;
            return;
            static bool InRoom(LocalRaidSharedRunMember m)=>m.Life==LocalRaidSharedMemberLife.Ready
                &&m.PersonalScene is not ({Active:true} or {AwaitingParentLoad:true});
        }
        if(changed&&previous is not null)recipient.Context.PeerRoutes?.RetireStale();
        bool Current()=>guard()&&peers.Current();
        await SendAsync(identity,11,peers.Body,0,Current,token);
        await SendAsync(identity,9,roster,0,Current,token);
        await SendAsync(identity,11,peers.Body,0,Current,token);
        await SendAsync(identity,26,LocalPartyP2pPackets.Host(peers.HostSlot),0,Current,token);
        recipient.PeerTransport=new(party.PartyId,peers.Body,peers.HostSlot);
    }
}
