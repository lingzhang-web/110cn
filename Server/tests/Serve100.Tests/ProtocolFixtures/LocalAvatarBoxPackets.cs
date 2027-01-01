namespace Serve100.Protocol;

public sealed record LocalAvatarBoxSelection(uint TemplateId,byte Ability);
public sealed record LocalAvatarBoxRequest(ushort Slot,byte Category,byte Color,LocalAvatarBoxSelection[] Choices);

/// <summary>Frozen nine-piece sender038B912A shape; general gift use is decoded by LocalCommercePackets.</summary>
public static class LocalAvatarBoxPackets
{
    public static LocalAvatarBoxRequest Read(ReadOnlySpan<byte> body)
    {
        if(body.Length!=91)throw new ProtocolException("Avatar box requires its complete nine-piece request");
        var r=new PacketReader(body);ushort slot=r.U16();uint quantity=r.U32();byte category=r.U8(),color=r.U8();
        if(slot is not (>=3 and <=8 or >=65 and <=344) || quantity!=1 || category>=16 || color>1)
            throw new ProtocolException("Avatar box slot, quantity or category is invalid");
        var ids=new uint[9];for(int i=0;i<ids.Length;i++)ids[i]=r.U32();
        if(ids.Any(id=>id is 0 or uint.MaxValue) || ids.Distinct().Count()!=9 || r.U8()!=9)
            throw new ProtocolException("Avatar box identities or option count is invalid");
        var choices=new LocalAvatarBoxSelection[9];
        for(int i=0;i<choices.Length;i++)
        {
            uint id=r.U32();byte ability=r.U8();
            if(id!=ids[i] || ability==255)throw new ProtocolException("Avatar box option identity differs from selection");
            choices[i]=new(id,ability);
        }
        if(r.U8()!=0)throw new ProtocolException("Avatar box extra selection suffix is unsupported");
        r.End();return new(slot,category,color,choices);
    }
}
