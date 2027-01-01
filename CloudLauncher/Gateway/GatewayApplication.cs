extern alias gmhost;
using GmBridge = gmhost::Serve100.Host.GmGatewayBridge;
using System.Globalization;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using MySqlConnector;

namespace HF100.CloudGateway;

internal static class GatewayApplication
{
    internal const string Service = "s9a1-cloud-v1";
    internal const string Version = "0.2.0";
    internal const string Notice = "游戏服务端尚未就绪，请检查游戏服务及入场密钥配置。";
    private const long MaximumBodyBytes = 16 * 1024;

    internal static WebApplication Create(string[] args)
    {
        string certificatePath = Environment.GetEnvironmentVariable("HF100_GATEWAY_CERTIFICATE") ?? "";
        if (string.IsNullOrWhiteSpace(certificatePath))
            throw new InvalidOperationException("Set HF100_GATEWAY_CERTIFICATE to a valid HTTPS PFX certificate file.");
        string[] addresses = (Environment.GetEnvironmentVariable("HF100_GATEWAY_URLS") ?? "https://0.0.0.0:7443")
            .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (addresses.Length == 0 || addresses.Any(address => !Uri.TryCreate(address, UriKind.Absolute, out Uri? uri)
            || uri.Scheme != Uri.UriSchemeHttps || uri.UserInfo.Length != 0 || uri.AbsolutePath != "/" || uri.Query.Length != 0 || uri.Fragment.Length != 0
            || (uri.Host != "localhost" && !IPAddress.TryParse(uri.DnsSafeHost, out _))))
            throw new InvalidOperationException("HF100_GATEWAY_URLS must contain HTTPS addresses bound to an IP or localhost.");
        string database = ReadMySqlConnection();
        X509Certificate2 certificate = X509CertificateLoader.LoadPkcs12FromFile(certificatePath,
            Environment.GetEnvironmentVariable("HF100_GATEWAY_CERTIFICATE_PASSWORD"));
        if (!certificate.HasPrivateKey || certificate.NotAfter.ToUniversalTime() <= DateTime.UtcNow || certificate.NotBefore.ToUniversalTime() > DateTime.UtcNow)
        {
            certificate.Dispose();
            throw new InvalidOperationException("The HTTPS certificate must be valid and include its private key.");
        }
        try
        {
            var identity=ReadGameDatabaseIdentity(database);
            WebApplication app = Build(args, database, addresses, certificate, selfTest: false,
                expectedServerUuid:identity.ServerUuid,expectedDatabaseId:identity.DatabaseId);
            app.Lifetime.ApplicationStopped.Register(certificate.Dispose);
            return app;
        }
        catch
        {
            certificate.Dispose();
            throw;
        }
    }

    internal static string ReadMySqlConnection(bool maintenance=false)
    {
        string? connection=maintenance
            ?Environment.GetEnvironmentVariable("HF100_GATEWAY_MYSQL_MAINTENANCE_CONNECTION"):null;
        if(maintenance && string.IsNullOrWhiteSpace(connection))
            connection=Environment.GetEnvironmentVariable("S9A1_MYSQL_MAINTENANCE_CONNECTION");
        if(string.IsNullOrWhiteSpace(connection))
            connection=Environment.GetEnvironmentVariable("HF100_GATEWAY_MYSQL_CONNECTION");
        if(string.IsNullOrWhiteSpace(connection))
            connection=Environment.GetEnvironmentVariable("S9A1_MYSQL_RUNTIME_CONNECTION");
        if(string.IsNullOrWhiteSpace(connection))
            throw new InvalidOperationException("Set the S9A1 MySQL runtime or maintenance connection for the shared cloud database.");
        return connection;
    }

    private static (string? ServerUuid,Guid? DatabaseId) ReadGameDatabaseIdentity(string connection)
    {
        string? root=Environment.GetEnvironmentVariable("HF100_GATEWAY_GAME_ROOT");
        if(string.IsNullOrWhiteSpace(root))
            return (Environment.GetEnvironmentVariable("HF100_GATEWAY_MYSQL_SERVER_UUID"),null);
        using var settings=new ConfigurationManager();
        settings.SetBasePath(Path.GetFullPath(root)).AddJsonFile("config/server.json",optional:false)
            .AddJsonFile("config/local.json",optional:false).AddEnvironmentVariables("SERVE100_NEXT_");
        var storage=settings.GetSection("Storage:MySql");
        var supplied=new MySqlConnectionStringBuilder(connection);
        if(!string.Equals(settings["Storage:Provider"],"MySql",StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(supplied.Database,storage["Database"],StringComparison.Ordinal) ||
            !Guid.TryParseExact(storage["ServerUuid"],"D",out Guid uuid) || uuid==Guid.Empty ||
            !Guid.TryParseExact(storage["DatabaseId"],"D",out Guid id) || id==Guid.Empty)
            throw new InvalidOperationException("Gateway and game must select the same initialized MySQL database.");
        return (uuid.ToString("D"),id);
    }

    internal static WebApplication CreateGmSelfTest(GmBridge bridge) =>
        Build([], "", ["http://127.0.0.1:0"], null, selfTest: true, testBridge: bridge);

    internal static WebApplication CreateSelfTest(string database) =>
        Build([], database, ["http://127.0.0.1:0"], null, selfTest: true);

    internal static WebApplication CreateSelfTest(string database,string tunnelKey,
        IReadOnlyDictionary<int,int> backendPorts,X509Certificate2 certificate) =>
        Build([],database,["https://127.0.0.1:0"],certificate,selfTest:true,tunnelKey,backendPorts);

    internal static WebApplication CreateSelfTestClient110(Client110DirectGateway client110) =>
        Build([], "", ["http://127.0.0.1:0"], null, selfTest: true, testClient110: client110);

    private static WebApplication Build(string[] args, string database, string[] addresses, X509Certificate2? certificate, bool selfTest,
        string? testTunnelKey=null,IReadOnlyDictionary<int,int>? testBackendPorts=null,string? expectedServerUuid=null,Guid? expectedDatabaseId=null,
        Client110DirectGateway? testClient110=null, GmBridge? testBridge=null)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args });
        var gm = selfTest ? testBridge : GmBridge.FromEnvironment();
        int updateHttpPort = selfTest ? 0 : ClientUpdateEndpoints.ReadHttpPort();
        builder.WebHost.ConfigureKestrel(options =>
        {
            // Explicit listeners keep environment/appsettings Kestrel endpoints from adding an HTTP listener.
            options.Configure(new ConfigurationBuilder().Build(), reloadOnChange: false);
            if (gm is not null)
            {
                if (addresses.Any(a => new Uri(a).Port == GmBridge.Port) || updateHttpPort == GmBridge.Port)
                    throw new InvalidOperationException("GM port conflicts with a player listener.");
                options.Listen(IPAddress.Loopback, GmBridge.Port);
            }
            options.Limits.MaxRequestBodySize = MaximumBodyBytes;
            options.Limits.MaxRequestHeadersTotalSize = 16 * 1024;
            options.Limits.MaxConcurrentConnections = 512;
            options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(10);
            if (!selfTest)
            {
                if (addresses.Any(address => new Uri(address).Port == updateHttpPort))
                    throw new InvalidOperationException("Client update HTTP and account HTTPS ports must differ.");
                options.ListenAnyIP(updateHttpPort);
            }
            foreach (string address in addresses)
            {
                Uri uri = new(address);
                void ConfigureListener(Microsoft.AspNetCore.Server.Kestrel.Core.ListenOptions listener)
                {
                    if (certificate is not null)
                        listener.UseHttps(certificate);
                }
                if (uri.Host == "localhost")
                    options.ListenLocalhost(uri.Port, ConfigureListener);
                else
                    options.Listen(IPAddress.Parse(uri.DnsSafeHost), uri.Port, ConfigureListener);
            }
        });
        builder.Logging.ClearProviders();
        builder.Logging.AddSimpleConsole();
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.Logging.AddFilter(typeof(GameTunnel).FullName,LogLevel.Information);
        if (!selfTest || !string.IsNullOrEmpty(database))
            builder.Services.AddSingleton(new AccountStore(database,expectedServerUuid,expectedDatabaseId));
        builder.Services.AddSingleton<SessionStore>();
        builder.Services.AddSingleton(services=>new GameTunnel(selfTest?testTunnelKey:Environment.GetEnvironmentVariable("S9A1_CLOUD_TUNNEL_KEY"),
            selfTest?testBackendPorts:null,services.GetRequiredService<ILogger<GameTunnel>>()));
        Client110DirectGateway? client110 = testClient110;
#if !CLIENT110_ONLY
        CloudDirectGateway? direct = null;
#endif
        if (!selfTest && string.Equals(Environment.GetEnvironmentVariable("HF100_GATEWAY_CLIENT110"), "true", StringComparison.OrdinalIgnoreCase))
        {
            string rawPort = Environment.GetEnvironmentVariable("HF100_GATEWAY_CHANNEL_PORT") ?? "28001";
            if (!int.TryParse(rawPort, NumberStyles.None, CultureInfo.InvariantCulture, out int channelPort) || channelPort is < 1 or > 65535)
                throw new InvalidOperationException("HF100_GATEWAY_CHANNEL_PORT must be a port from 1 to 65535.");
            client110 = new Client110DirectGateway(
                Serve100.Host.CloudTunnelTicket.ReadKey(Environment.GetEnvironmentVariable("S9A1_CLOUD_TUNNEL_KEY")),
                Environment.GetEnvironmentVariable("S9A1_CLOUD_DIRECT_ADDRESS") ?? "",
                channelPort);
        }
#if CLIENT110_ONLY
        else if (!selfTest)
            throw new InvalidOperationException("This build requires HF100_GATEWAY_CLIENT110=true.");
#else
        else if (!selfTest && string.Equals(Environment.GetEnvironmentVariable("S9A1_CLOUD_DIRECT_ENABLED"), "true", StringComparison.OrdinalIgnoreCase))
        {
            if (certificate is null) throw new InvalidOperationException("Direct game TLS requires the account gateway certificate.");
            direct = new CloudDirectGateway(Serve100.Host.CloudTunnelTicket.ReadKey(Environment.GetEnvironmentVariable("S9A1_CLOUD_TUNNEL_KEY")),
                certificate.GetCertHashString(System.Security.Cryptography.HashAlgorithmName.SHA256),
                Environment.GetEnvironmentVariable("S9A1_CLOUD_DIRECT_ADDRESS") ?? "");
        }
#endif
        builder.Services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.OnRejected = async (context, cancellation) =>
            {
                context.HttpContext.Response.Headers.RetryAfter = "60";
                await context.HttpContext.Response.WriteAsJsonAsync(new ApiError("RateLimited", "请求过于频繁，请稍后重试。"), cancellation);
            };
            options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
                context.Request.Path == "/api/v1/login" || context.Request.Path == "/api/v1/register"
                ? RateLimitPartition.GetConcurrencyLimiter("password-work", _ => new ConcurrencyLimiterOptions
                {
                    PermitLimit = Math.Clamp(Environment.ProcessorCount, 2, 4),
                    QueueLimit = 0,
                    QueueProcessingOrder = QueueProcessingOrder.OldestFirst
                }) : RateLimitPartition.GetNoLimiter("other-requests"));
            options.AddPolicy("register", context => Window(context, 5));
            options.AddPolicy("login", context => Window(context, 20));
            options.AddPolicy("danjin", context => Window(context, 90));
            options.AddPolicy("info", context => Window(context, 120));
        });
        WebApplication app = builder.Build();
        if (gm is not null)
            app.MapWhen(ctx => ctx.Connection.LocalPort == GmBridge.Port, branch => branch.Run(gm.HandleAsync));
        app.Use(async (context, next) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            if (!selfTest && !context.Request.IsHttps && !ClientUpdateEndpoints.IsHttpBlobRequest(context, updateHttpPort))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsJsonAsync(new ApiError("HttpsRequired", "请通过 HTTPS 连接。"));
                return;
            }
            if (context.Request.ContentLength > MaximumBodyBytes)
            {
                context.Response.StatusCode = StatusCodes.Status413PayloadTooLarge;
                await context.Response.WriteAsJsonAsync(new ApiError("RequestTooLarge", "请求内容过大。"));
                return;
            }
            try
            {
                await next(context);
            }
            catch (BadHttpRequestException exception) when (!context.Response.HasStarted)
            {
                context.Response.StatusCode = exception.StatusCode;
                await context.Response.WriteAsJsonAsync(new ApiError("InvalidRequest", "请求格式或大小无效。"));
            }
            catch (JsonException) when (!context.Response.HasStarted)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsJsonAsync(new ApiError("InvalidRequest", "请求 JSON 格式无效。"));
            }
            catch (Exception exception) when (!context.Response.HasStarted &&
                exception is MySqlException or AccountStoreUnavailableException)
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                await context.Response.WriteAsJsonAsync(new ApiError("AccountStoreUnavailable", "账号服务暂时不可用。"));
            }
            catch (Exception exception) when (!context.Response.HasStarted && exception is not OperationCanceledException)
            {
                app.Logger.LogError("Gateway request failed with {ErrorType}.", exception.GetType().Name);
                context.Response.StatusCode = StatusCodes.Status500InternalServerError;
                await context.Response.WriteAsJsonAsync(new ApiError("InternalError", "请求处理失败。"));
            }
        });
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });
        app.UseRateLimiter();
        app.MapGet("/health", () => Results.Ok(new { service = Service, status = "ok" }));
        ClientUpdateEndpoints.Map(app);
        if (client110 is not null)
        {
            app.MapPost("/api/v1/dps", (Func<HttpContext, Task<IResult>>)client110.Damage.ReadAsync);
            app.MapPost("/api/v1/danjin", (Func<HttpContext, Task<IResult>>)client110.Jars.HandleAsync)
                .RequireRateLimiting("danjin");
        }
        app.MapGet("/api/v1/info", async (GameTunnel tunnel, HttpContext context) =>
        {
            if (client110 is not null)
            {
                return Results.Ok(new
                {
                    service = Service,
                    version = Version,
                    profile = Client110DirectGateway.Profile,
                    adapterReady = await client110.IsReadyAsync(context.RequestAborted),
                    notice = Notice,
                    nativePartyNotices = true,
                    nativeTownProfile140 = false,
                    transport = Client110DirectGateway.TransportName,
                    channelHost = client110.GameAddress,
                    channelPort = client110.ChannelPort
                });
            }
            return Results.Ok(new
            {
                service = Service, version = Version, profile = GameTunnel.Profile,
#if CLIENT110_ONLY
                adapterReady = await tunnel.IsReadyAsync(context.RequestAborted), notice = Notice,
                nativePartyNotices = true, nativeTownProfile140 = tunnel.NativeTownProfile140,
                transport = "wss-relay-v1"
#else
                adapterReady = direct is null ? await tunnel.IsReadyAsync(context.RequestAborted) : await direct.IsReadyAsync(context.RequestAborted), notice = Notice,
                nativePartyNotices = true, nativeTownProfile140 = direct?.NativeTownProfile140 ?? tunnel.NativeTownProfile140,
                transport = direct is null ? "wss-relay-v1" : "tls-direct-v1"
#endif
            });
        }).RequireRateLimiting("info");
        app.MapPost("/api/v1/register", RegisterAsync).RequireRateLimiting("register");
        app.MapPost("/api/v1/login", LoginAsync).RequireRateLimiting("login");
        app.MapPost("/api/v1/launch", (HttpContext context, SessionStore sessions, GameTunnel tunnel) =>
            LaunchAsync(context, sessions, tunnel,
#if !CLIENT110_ONLY
                direct,
#endif
                client110));
        app.MapDelete("/api/v1/session", (HttpContext context, SessionStore sessions) =>
        {
            string? header = context.Request.Headers.Authorization.FirstOrDefault();
            string? token = header?.StartsWith("Bearer ", StringComparison.Ordinal) == true ? header[7..] : null;
            sessions.Revoke(token);
            return Results.NoContent();
        });
        app.Map("/api/v1/tunnel/{port:int}", async (HttpContext context, GameTunnel tunnel, SessionStore sessions, int port) =>
        {
            if (client110 is null
#if !CLIENT110_ONLY
                && direct is null
#endif
                ) await tunnel.HandleAsync(context, port, sessions);
            else
            {
                context.Response.StatusCode = StatusCodes.Status426UpgradeRequired;
                await context.Response.WriteAsJsonAsync(new ApiError("DirectClientRequired", "请更新登录器及配套组件后使用云服直连。"));
            }
        });
        app.Lifetime.ApplicationStopping.Register(app.Services.GetRequiredService<SessionStore>().Dispose);
#if !CLIENT110_ONLY
        if (direct is not null) app.Lifetime.ApplicationStopped.Register(direct.Dispose);
#endif
        if (client110 is not null && testClient110 is null) app.Lifetime.ApplicationStopped.Register(client110.Dispose);
        return app;
    }

    private static RateLimitPartition<string> Window(HttpContext context, int permits)
    {
        // RemoteIpAddress is the socket peer. Forwarded headers are deliberately not enabled.
        string peer = context.Connection.RemoteIpAddress?.MapToIPv6().ToString() ?? "unknown";
        return RateLimitPartition.GetFixedWindowLimiter(peer, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = permits,
            Window = TimeSpan.FromMinutes(1),
            QueueLimit = 0,
            AutoReplenishment = true
        });
    }

    private static async Task<IResult> RegisterAsync(HttpContext context, AccountStore accounts)
    {
        Credentials? request = await ReadAsync<Credentials>(context);
        if (!AccountStore.TryNormalize(request?.Account, out string account) || !AccountStore.ValidPassword(request?.Password))
            return Results.BadRequest(new ApiError("InvalidCredentialsFormat", "账号需为3至32位字母、数字或下划线，密码需为8至128个字符。"));
        string? mid = await accounts.RegisterAsync(account, request!.Password!,context.RequestAborted);
        return mid == null
            ? Results.Conflict(new ApiError("AccountAlreadyExists", "账号已存在。"))
            : Results.Ok(new RegisteredAccount(account, mid));
    }

    private static async Task<IResult> LoginAsync(HttpContext context, AccountStore accounts, SessionStore sessions)
    {
        Credentials? request = await ReadAsync<Credentials>(context);
        if (!AccountStore.TryNormalize(request?.Account, out string account) || !AccountStore.ValidPassword(request?.Password))
            return Results.BadRequest(new ApiError("InvalidCredentialsFormat", "账号或密码格式无效。"));
        string? mid = await accounts.AuthenticateAsync(account, request!.Password!,context.RequestAborted);
        return mid == null
            ? Results.Json(new ApiError("InvalidCredentials", "账号或密码错误。"), statusCode: StatusCodes.Status401Unauthorized)
            : Results.Ok(sessions.Create(account, mid));
    }

    private static async Task<IResult> LaunchAsync(HttpContext context, SessionStore sessions, GameTunnel tunnel,
#if !CLIENT110_ONLY
        CloudDirectGateway? direct,
#endif
        Client110DirectGateway? client110)
    {
        LaunchRequest? request = await ReadAsync<LaunchRequest>(context);
        if (!sessions.TryGet(request?.Token, out SessionStore.Session session))
            return Results.Json(new ApiError("InvalidSession", "登录已失效，请重新登录。"), statusCode: StatusCodes.Status401Unauthorized);
        bool ready = client110 is not null
            ? await client110.IsReadyAsync(context.RequestAborted)
#if !CLIENT110_ONLY
            : direct is not null
                ? await direct.IsReadyAsync(context.RequestAborted)
#endif
                : await tunnel.IsReadyAsync(context.RequestAborted);
        if (!ready)
            return Results.Json(new ApiError("GameAdapterUnavailable", Notice), statusCode: StatusCodes.Status503ServiceUnavailable);
        if (client110 is not null) return Results.Ok(client110.Issue(session));
#if !CLIENT110_ONLY
        if (direct is not null) return Results.Ok(direct.Issue(session, request!.SirocoGuideChannel, request.OzmaGuideChannel));
#endif
        return Results.Ok(new
        {
            profile=GameTunnel.Profile,accountMid=session.Mid,ports=GameTunnel.AdmissionPorts(request!.SirocoGuideChannel),
            expiresUtc=session.ExpiresUtc,nativePartyNotices=true,nativeTownProfile140=tunnel.NativeTownProfile140
        });
    }

    private static async Task<T?> ReadAsync<T>(HttpContext context)
    {
        if (!context.Request.HasJsonContentType())
            throw new BadHttpRequestException("JSON body required.", StatusCodes.Status415UnsupportedMediaType);
        return await context.Request.ReadFromJsonAsync<T>(context.RequestAborted);
    }
}

internal sealed record Credentials(string? Account, string? Password);
internal sealed record RegisteredAccount(string Account, string AccountMid);
internal sealed record LoginSession(string Token, DateTimeOffset ExpiresUtc, string AccountMid);
internal sealed record LaunchRequest(string? Token, bool SirocoGuideChannel = false, bool OzmaGuideChannel = false);
internal sealed record ApiError(string Code, string Message);
