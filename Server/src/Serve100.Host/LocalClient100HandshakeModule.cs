using Serve100.Game;
using Serve100.Protocol;

namespace Serve100.Host;

public static class LocalClient100HandshakeModule
{
    public static IEnumerable<KeyValuePair<RouteKey,IFrameHandler>> HandshakeRoutes()
    {
        foreach(ushort opcode in new ushort[]{1554,637})
            yield return new(new(TransportKind.Game,PacketDirection.ClientToServer,1,opcode),new Handler(opcode));
    }
#if !CLIENT110_ONLY
    public static IEnumerable<KeyValuePair<RouteKey,IFrameHandler>> Routes()
    {
        foreach(var route in HandshakeRoutes())
            yield return route;
        yield return new(new(TransportKind.Game,PacketDirection.ClientToServer,1,LocalAuraTeleportPackets.Opcode),new AuraTeleportHandler());
    }
#endif
    private sealed class Handler(ushort opcode):IFrameHandler
    {
        public async ValueTask<RouteResult> HandleAsync(WirePacket packet,RouteContext context,CancellationToken token)
        {
            byte[] body=opcode switch
            {
                1554=>[1],
                637=>[1,0],
                _=>[]
            };
            await context.SendAsync(PacketCodec.EncodeGame(PacketDirection.ServerToClient,1,opcode,packet.Sequence,body),token);
            await context.RecordResultAsync("LocalClient100Handshake",$"opcode={opcode}; body={Convert.ToHexString(body)}");
            return new("LocalClient100Handshake",$"opcode={opcode}");
        }
    }
#if !CLIENT110_ONLY
    private sealed class AuraTeleportHandler:IFrameHandler
    {
        public async ValueTask<RouteResult> HandleAsync(WirePacket packet,RouteContext context,CancellationToken token)
        {
            var request=LocalAuraTeleportPackets.Read(packet.Body);
            var effect=await context.Session.SubmitAsync(new LocalAuraTeleportCommand(packet.Sequence,request.Town,request.Area,request.X,request.Y),token);
            var outcome=effect.Outcome as LocalTeleportOutcome??throw new ProtocolException("Aura teleport owner omitted its result");
            if(outcome.Result==LocalTeleportStatus.LeaseLost)throw new ProtocolException("Aura teleport account lease lost");
            bool success=outcome.Result is LocalTeleportStatus.Used or LocalTeleportStatus.Replay;
            var packets=new List<(byte Class,ushort Opcode,byte[] Body)>
                {(1,LocalAuraTeleportPackets.Opcode,success?LocalAuraTeleportPackets.Accepted():LocalAuraTeleportPackets.Rejected())};
            if(success)
            {
                var actor=LocalEntryModule.View(outcome.Account.Selected!);
                packets.Add((0,23,LocalEntryPackets.Area(actor)));packets.Add((0,24,LocalEntryPackets.Town(actor)));
            }
            foreach(var p in packets)
                await context.SendAsync(PacketCodec.EncodeGame(PacketDirection.ServerToClient,p.Class,p.Opcode,packet.Sequence,p.Body),token);
            await context.RecordResultAsync("LocalAuraTeleport"+outcome.Result,System.Text.Json.JsonSerializer.Serialize(new
                {request.Town,request.Area,request.X,request.Y,outcome.Reason,Revision=outcome.Account.Selected?.Revision,ClientUI="NOT_OBSERVED"}));
            return new("LocalAuraTeleport"+outcome.Result,outcome.Reason);
        }
    }
#endif
}
