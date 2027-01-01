using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Serve100.Host;
using DNF110.Danjin;

namespace HF100.CloudGateway;

internal static class CloudDirectGatewaySelfTest
{
    internal static async Task RunAsync()
    {
#if !CLIENT110_ONLY
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=127.0.0.1", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var generated = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        using var certificate = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.UserKeySet);
        string pin = certificate.GetCertHashString(HashAlgorithmName.SHA256);
        byte[] key = RandomNumberGenerator.GetBytes(32);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Task backend = ServeAsync(listener, certificate, key, deadline.Token);
        try
        {
            var gateway = new CloudDirectGateway(key, pin, "203.0.113.7", port);
            Require(await gateway.IsReadyAsync(deadline.Token), "Direct readiness must complete pinned TLS and signed channel admission.");
            await backend;
            using var sessions = new SessionStore();
            var login = sessions.Create("synthetic-direct-account", "123");
            Require(sessions.TryGet(login.Token, out var session), "Authenticated session available.");
            var legacy = gateway.Issue(session);
            var siroco = gateway.Issue(session, sirocoGuideChannel: true);
            var launch = gateway.Issue(session, sirocoGuideChannel: true, ozmaGuideChannel: true);
            Require(launch.Ports.Contains(10078) && !siroco.Ports.Contains(10078)
                && siroco.Ports.SequenceEqual(launch.Ports.Where(port => port != 10078))
                && siroco.Ports.Contains(10068) && !legacy.Ports.Contains(10068)
                && legacy.Ports.SequenceEqual(siroco.Ports.Where(port => port != 10068)),
                "Direct admission preserves each released launcher profile and grants the new Ozma channel.");
            Require(launch.Transport == "tls-direct-v1" && launch.GameAddress == "203.0.113.7" && launch.ChannelPort == 7001
                && launch.CertificateSha256 == pin && launch.NativeTownProfile140
                && launch.Ports.SequenceEqual(GameTunnel.Ports) && launch.ExpiresUtc <= session.ExpiresUtc,
                "Direct launch includes authenticated endpoint, certificate and channel profile.");
            VerifyTicket(Convert.FromBase64String(launch.DirectTicket), key, "cloud:123");
            sessions.Revoke(login.Token);
            bool revoked = false;
            try { _ = gateway.Issue(session); } catch (InvalidOperationException) { revoked = true; }
            Require(revoked, "Revoked control session cannot issue a new game grant.");
            // A handed-off grant is independent of the desktop's control session.
            VerifyTicket(Convert.FromBase64String(launch.DirectTicket), key, "cloud:123");

            backend = ServeAsync(listener, certificate, key, deadline.Token);
            var wrongPin = new CloudDirectGateway(key, new string('0', 64), "203.0.113.7", port);
            Require(!await wrongPin.IsReadyAsync(deadline.Token), "Wrong TLS certificate must fail closed.");
            try { await backend; } catch (AuthenticationException) { } catch (IOException) { }
            backend = ServeAsync(listener, certificate, key, deadline.Token, "S9A1-DIRECT-XX0\n");
            var wrongAck = new CloudDirectGateway(key, pin, "203.0.113.7", port);
            Require(!await wrongAck.IsReadyAsync(deadline.Token), "An unrelated TLS listener must not report game readiness.");
            await backend;
            listener.Stop();
            var stopped = new CloudDirectGateway(key, pin, "203.0.113.7", port);
            Require(!await stopped.IsReadyAsync(deadline.Token), "Refused backend must not report readiness.");
            Console.WriteLine("PASS direct gateway TLS/pin, independent grant HMAC, profile, control-session independence, invalid acknowledgement and refused backend.");
        }
        finally
        {
            await deadline.CancelAsync();
            listener.Stop();
            try { await backend; } catch (OperationCanceledException) { } catch (SocketException) { } catch (AuthenticationException) { } catch (IOException) { }
            CryptographicOperations.ZeroMemory(key);
        }
#endif
        await RunClient110Async();
    }

    private static async Task RunClient110Async()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        byte[] key = RandomNumberGenerator.GetBytes(32);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var feed = new TemporaryDamageDirectory();
        using var client110 = new Client110DirectGateway(key, "203.0.113.110", port, damageDirectory: feed.Root,jarDirectory:feed.Root);
        try
        {
            Require(await client110.IsReadyAsync(deadline.Token), "110CN direct gateway must report ready when channel port is listening.");
            await using var app = GatewayApplication.CreateSelfTestClient110(client110);
            await app.StartAsync(deadline.Token);
            try
            {
                string baseAddress = app.Services.GetRequiredService<IServer>()
                    .Features.Get<IServerAddressesFeature>()!.Addresses.Single();
                using var http = new HttpClient { BaseAddress = new Uri(baseAddress), Timeout = TimeSpan.FromSeconds(10) };

                using (var infoResp = await http.GetAsync("/api/v1/info", deadline.Token))
                {
                    Require(infoResp.StatusCode == HttpStatusCode.OK, "110CN /api/v1/info must return 200.");
                    using var doc = JsonDocument.Parse(await infoResp.Content.ReadAsByteArrayAsync(deadline.Token));
                    var root = doc.RootElement;
                    Require(root.GetProperty("profile").GetString() == Client110DirectGateway.Profile, "110CN info profile mismatch.");
                    Require(root.GetProperty("adapterReady").GetBoolean(), "110CN info adapterReady must be true.");
                    Require(root.GetProperty("transport").GetString() == Client110DirectGateway.TransportName, "110CN info transport mismatch.");
                    Require(root.GetProperty("channelHost").GetString() == "203.0.113.110", "110CN info channelHost mismatch.");
                    Require(root.GetProperty("channelPort").GetInt32() == port, "110CN info channelPort mismatch.");
                    Require(root.GetProperty("nativePartyNotices").GetBoolean(), "110CN info nativePartyNotices must be true.");
                    Require(!root.GetProperty("nativeTownProfile140").GetBoolean(), "110CN info nativeTownProfile140 must be false.");
                }

                var sessions = app.Services.GetRequiredService<SessionStore>();
                var login = sessions.Create("synthetic-110cn-account", "100042");
                using (var launchResp = await http.PostAsJsonAsync("/api/v1/launch", new LaunchRequest(login.Token), deadline.Token))
                {
                    Require(launchResp.StatusCode == HttpStatusCode.OK, "110CN /api/v1/launch must return 200.");
                    using var doc = JsonDocument.Parse(await launchResp.Content.ReadAsByteArrayAsync(deadline.Token));
                    var root = doc.RootElement;
                    Require(root.GetProperty("profile").GetString() == Client110DirectGateway.Profile, "110CN launch profile mismatch.");
                    using var denied = await http.PostAsync("/api/v1/dps", null, deadline.Token);
                    Require(denied.StatusCode == HttpStatusCode.Unauthorized, "Damage view requires a separate grant");
                    using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/dps");
                    request.Headers.Authorization = new("Bearer", root.GetProperty("dpsTicket").GetString());
                    var file = Path.Combine(feed.Root, Serve100.Host.DamageFeed.Id("cloud:100042") + ".json");
                    File.WriteAllText(file, """{"Rows":[]}""");
                    using var result = await http.SendAsync(request, deadline.Token);
                    Require(result.StatusCode == HttpStatusCode.OK && await result.Content.ReadAsStringAsync(deadline.Token) == File.ReadAllText(file),
                        "Damage view must use the authenticated native MID");
                    File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(-1));
                    using var stale = new HttpRequestMessage(HttpMethod.Post, "/api/v1/dps");
                    stale.Headers.Authorization = request.Headers.Authorization;
                    using var expired = await http.SendAsync(stale, deadline.Token);
                    Require(expired.StatusCode == HttpStatusCode.NoContent, "Stale damage view must expire");
                    Require(root.GetProperty("accountMid").GetString() == "100042", "110CN launch accountMid mismatch.");
                    Require(root.GetProperty("uin").GetUInt32() == 100042u, "110CN launch uin mismatch.");
                    Require(root.GetProperty("transport").GetString() == Client110DirectGateway.TransportName, "110CN launch transport mismatch.");
                    Require(root.GetProperty("channelHost").GetString() == "203.0.113.110", "110CN launch channelHost mismatch.");
                    Require(root.GetProperty("channelPort").GetInt32() == port, "110CN launch channelPort mismatch.");
                    string tokenHex = root.GetProperty("nativeTokenHex").GetString() ?? "";
                    Require(tokenHex.Length == Client110NativeTicket.TokenLength * 2, "110CN native token must be 32 hex chars.");
                    string verified = Client110NativeTicket.Verify(key, 100042u, Convert.FromHexString(tokenHex), DateTimeOffset.UtcNow);
                    await CheckDanjinAsync(http,root,feed.Root,key,tokenHex,deadline.Token);
                    Require(verified == "cloud:100042", "110CN native ticket must verify to cloud:<uin>.");
                }

                using (var tunnelResp = await http.GetAsync("/api/v1/tunnel/7001", deadline.Token))
                {
                    Require(tunnelResp.StatusCode == HttpStatusCode.UpgradeRequired, "110CN direct mode must reject relay tunnel with 426.");
                }

                Require(sessions.TryGet(login.Token, out var session), "110CN session should exist before revoke.");
                sessions.Revoke(login.Token);
                bool revoked = false;
                try { _ = client110.Issue(session); } catch (InvalidOperationException) { revoked = true; }
                Require(revoked, "Revoked session must not issue 110CN launch admission.");
            }
            finally
            {
                await app.StopAsync(deadline.Token);
            }

            listener.Stop();
            using var stopped = new Client110DirectGateway(key, "203.0.113.110", port);
            Require(!await stopped.IsReadyAsync(deadline.Token), "Stopped 110CN channel listener must report not ready.");
            Console.WriteLine("PASS 110CN direct gateway /api/v1/info, /api/v1/launch native ticket HMAC, /api/v1/tunnel 426 and stopped backend.");
        }
        finally
        {
            listener.Stop();
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private static async Task CheckDanjinAsync(HttpClient http,JsonElement launch,string root,byte[] key,string tokenHex,CancellationToken ct)
    {
        string ticket=launch.GetProperty("jarTicket").GetString()!;
        async Task<HttpResponseMessage> Post(string auth,JarAction action)
        {
            using var req=new HttpRequestMessage(HttpMethod.Post,"/api/v1/danjin"){Content=JsonContent.Create(action)};
            req.Headers.Authorization=new("Bearer",auth);
            return await http.SendAsync(req,ct);
        }
        using var denied=await Post(launch.GetProperty("dpsTicket").GetString()!,new("list"));
        Require(denied.StatusCode==HttpStatusCode.Unauthorized,"Read-only DPS token cannot access jars");
        using var invalid=await Post(ticket,new("open",Guid.NewGuid(),new string('0',64),1001));
        Require(invalid.StatusCode==HttpStatusCode.BadRequest,"Over-limit operation accepted");
        var op=new JarAction("open",Guid.NewGuid(),new string('A',64),25);
        var pending=Post(ticket,op);
        string? file;
        while((file=Directory.EnumerateFiles(root,"*.jar").SingleOrDefault()) is null)await Task.Delay(15,ct);
        var request=DanjinMailbox.Read<JarRequest>(file,key);
        Require(request.Account=="cloud:100042" && request.Binding==DanjinMailbox.Binding(Convert.FromHexString(tokenHex))
            && request.Command==op,"Danjin must match the issued login and count");
        using var busy=await Post(ticket,op);
        Require((int)busy.StatusCode==429,"Concurrent opens were not refused");
        bool rejected=false;
        try { DanjinMailbox.Read<JarRequest>(file,RandomNumberGenerator.GetBytes(32)); }
        catch(InvalidDataException) { rejected=true; }
        Require(rejected,"Unsigned mailbox file accepted");
        DanjinMailbox.Write(file+".reply",new JarResponse(request.Id,new JarReply("Opened","ok","Example",
            Operation:op.Operation,Debited:25,Rewards:[new(7,"Example",42,false)])),key);
        using var response=await pending;
        var result=await response.Content.ReadFromJsonAsync<JarReply>(ct);
        Require(response.IsSuccessStatusCode && result?.Operation==op.Operation && result.Debited==25
            && result.Rewards!.Single().Count==42 && !File.Exists(file),"Jar response or cleanup failure");
        Console.WriteLine("PASS 110CN Danjin HTTPS handler grant isolation, binding, quota, mailbox, receipt.");
    }

#if !CLIENT110_ONLY
    private static async Task ServeAsync(TcpListener listener, X509Certificate2 certificate, byte[] key, CancellationToken token,
        string acknowledgement = "S9A1-DIRECT-OK1\n")
    {
        using TcpClient client = await listener.AcceptTcpClientAsync(token);
        using var tls = new SslStream(client.GetStream());
        await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
        {
            ServerCertificate = certificate, EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
            ClientCertificateRequired = false
        }, token);
        var bytes = new List<byte>();
        byte[] one = new byte[1];
        while (bytes.Count < 256)
        {
            await tls.ReadExactlyAsync(one, token);
            bytes.Add(one[0]);
            if (one[0] == 10) break;
        }
        VerifyTicket(bytes.ToArray(), key, "cloud:4294967295");
        await tls.WriteAsync(Encoding.ASCII.GetBytes(acknowledgement), token);
    }

    private static void VerifyTicket(byte[] bytes, byte[] key, string account)
    {
        string text = Encoding.ASCII.GetString(bytes);
        const string prefix = "S9A1-DIRECT/1 ";
        Require(text.StartsWith(prefix, StringComparison.Ordinal) && text.EndsWith('\n'), "Direct admission framing.");
        string[] fields = text[prefix.Length..^1].Split('|');
        Require(fields.Length == 4 && fields[0] == account, "Grant belongs to the authenticated account.");
        Require(long.TryParse(fields[1], out long expiry) && expiry > DateTimeOffset.UtcNow.ToUnixTimeSeconds(), "Unexpired probe.");
        byte[] expected = HMACSHA256.HashData(key, Encoding.ASCII.GetBytes(string.Join('|', fields[..3])));
        Require(CryptographicOperations.FixedTimeEquals(expected, Convert.FromHexString(fields[3])), "Independent HMAC verification.");
    }

#endif
    private static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }
}

file sealed class TemporaryDamageDirectory : IDisposable
{
    public string Root { get; } = Directory.CreateTempSubdirectory().FullName;
    public void Dispose() => Directory.Delete(Root, true);
}
