using System.Collections.Immutable;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Serve100.Game;
using Serve100.Infrastructure.Storage;

namespace Serve100.Tests;

internal static partial class MySqlReceiptJsonTests
{
    // Historical base interpretation remains compatible. Only append batches
    // use the strict production parser; this case does not use a database.
    private static Task DuplicateAppendKeys()
    {
        var method=typeof(MySqlStateStore).GetMethod("ReadReceiptValues",BindingFlags.Static|BindingFlags.NonPublic)!;
        ImmutableDictionary<string,LocalRewardReceipt> Legacy(byte[] bytes)
            =>(ImmutableDictionary<string,LocalRewardReceipt>)method.Invoke(null,[new ReadOnlyMemory<byte>(bytes),CancellationToken.None])!;
        string value=JsonSerializer.Serialize(new LocalRewardReceipt("duplicate","input","first",1));
        string second=JsonSerializer.Serialize(new LocalRewardReceipt("duplicate","input","second",2));
        byte[] bytes=Encoding.UTF8.GetBytes("{\"duplicate\":"+value+",\"duplicate\":"+second+"}");
        Check.Equal("second",Legacy(bytes)["duplicate"].Result);
        Check.Throws<InvalidDataException>(()=>MySqlStateStore.ReadAppendReceiptValues(bytes,CancellationToken.None));
        byte[] duplicateField=Encoding.UTF8.GetBytes("{\"duplicate\":"+value.Replace("\"Result\":\"first\"","\"Result\":\"first\",\"Result\":\"second\"")+"}");
        Check.Equal("second",Legacy(duplicateField)["duplicate"].Result);
        Check.Throws<InvalidDataException>(()=>MySqlStateStore.ReadAppendReceiptValues(duplicateField,CancellationToken.None));
        byte[] escapedKey=Encoding.UTF8.GetBytes("{\"duplicate\":"+value+",\"dupli\\u0063ate\":"+second+"}");
        Check.Throws<InvalidDataException>(()=>MySqlStateStore.ReadAppendReceiptValues(escapedKey,CancellationToken.None));
        byte[] escapedField=Encoding.UTF8.GetBytes("{\"duplicate\":"+value.Replace("\"Result\":\"first\"","\"Result\":\"first\",\"Res\\u0075lt\":\"second\"")+"}");
        Check.Throws<InvalidDataException>(()=>MySqlStateStore.ReadAppendReceiptValues(escapedField,CancellationToken.None));
        byte[] valid=Encoding.UTF8.GetBytes("{\"duplicate\":"+value[..^1]+",\"Future\":{\"Title\":\"雪\"}}}");
        Check.Equal("first",MySqlStateStore.ReadAppendReceiptValues(valid,CancellationToken.None)["duplicate"].Result);
        byte[] equivalent=Encoding.UTF8.GetBytes("{\"dupli\\u0063ate\":"+value+"}");
        var pair=MySqlStateStore.ReadAppendReceiptValues(equivalent,CancellationToken.None).Single();
        Check.True(ReferenceEquals(pair.Key,pair.Value.Key));
        byte[] mismatch=Encoding.UTF8.GetBytes("{\"other\":"+value+"}");
        Check.Throws<InvalidDataException>(()=>MySqlStateStore.ReadAppendReceiptValues(mismatch,CancellationToken.None));
        foreach(string invalid in new[]{"{}","[]","null","{\"duplicate\":null}","{"})
            Check.Throws<InvalidDataException>(()=>MySqlStateStore.ReadAppendReceiptValues(Encoding.UTF8.GetBytes(invalid),CancellationToken.None));
        Check.Throws<InvalidDataException>(()=>MySqlStateStore.ReadAppendReceiptValues([0xff],CancellationToken.None));
        using var stopped=new CancellationTokenSource();stopped.Cancel();
        Check.Throws<OperationCanceledException>(()=>MySqlStateStore.ReadAppendReceiptValues(valid,stopped.Token));
        return Task.CompletedTask;
    }
}
