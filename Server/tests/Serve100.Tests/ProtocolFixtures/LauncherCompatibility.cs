namespace Serve100.Protocol;

/// <summary>Client dispatch view only. Raw wire evidence is never rewritten/re-CRC'd.</summary>
public sealed record ClientDispatchView(ushort NativeOpcode, byte[] Body, IReadOnlyList<string> Adaptations);
public static class LauncherCompatibility
{
    public static ClientDispatchView ReceiveView(WirePacket packet)
    {
        if(packet.Transport!=TransportKind.Game || packet.Direction!=PacketDirection.ServerToClient)
            throw new ProtocolException("Launcher receive adaptation requires S2C game frame");
        byte[] body=(byte[])packet.Body.Clone();var changes=new List<string>();ushort opcode=packet.Opcode;
        ushort mapped=packet.Class switch
        {
            1 when opcode==692=>684,
            0=>opcode switch {356=>342,359=>345,376 when packet.Raw.Length==19 && body.Length==3=>362,1378=>1370,_=>opcode},
            _=>opcode
        };
        if(mapped!=opcode)changes.Add($"Opcode:{opcode}->{mapped}");
        if(packet.Class==1 && opcode==120 && packet.Raw.Length==18 && body.AsSpan().SequenceEqual(new byte[2]))
        {body[0]=1;changes.Add("Op120LegacyZeroResult");}
        if(packet.Class==0 && opcode==27 && packet.Raw.Length==53 && body.Length==37 && !body.AsSpan().ContainsAnyExcept((byte)0))
        {body=new byte[47];changes.Add("ZeroSelector37To47");}
        if(packet.Class==1 && packet.Raw.Length==18 && body.Length==2 && body[0]==0)
        {body=[0,body[1],0];changes.Add("LegacyFailureErrorU8ToU16");}
        return new(mapped,body,changes);
    }
    public static ResultReply WireResult(WirePacket packet)
    {
        if(packet.Class!=1)throw new ProtocolException("Result envelope requires class1");
        return RequestParser.NativeResult(ReceiveView(packet).Body);
    }
}
