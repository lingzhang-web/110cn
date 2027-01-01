using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Serve100.Game;
using Serve100.Infrastructure.Storage;
using Serve100.Protocol;

namespace Serve100.Host;

public static partial class Program
{
    private static async Task<int> ExportClient110RoutesAsync(string[] args)
    {
        if (args.Length != 2)
            throw new ArgumentException("Usage: --export-client110-routes <isolated configuration root>");

        using var config = EffectiveConfiguration.Load(args[1]);
        var options = config.Settings.GetSection("Server").Get<ServerOptions>() ?? new();
        var gameplay = config.Settings.GetSection("Gameplay").Get<LocalEntryOptions>() ?? new();
        if (!options.Client110BridgeEnabled || !gameplay.LocalAccountEnabled || !config.ResourceBudget.IsClient110)
            throw new InvalidOperationException("Route audit requires 110CN gameplay and 110CN resources.");

        options.ConfigureLocalGameChannels(includeSpecialLobbies: true, includeRaids: gameplay.RaidLobbiesEnabled);
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder(
            new HostApplicationBuilderSettings { ContentRootPath = config.Root, Args = [] });
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddConfiguration(config.Settings);
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(gameplay);

        // Construct the same registrations as startup. The closed dummy lease owns no database,
        // and only the route registry is resolved. Hosted services and listeners are never started.
        var factory = new MySqlConnectionFactory(
            "Server=127.0.0.1;Port=1;Database=route_audit;User ID=route_audit;SslMode=Required",
            "route_audit", Guid.NewGuid());
        var lease = MySqlWriteLease.CreateForUnitTest(factory);
        await lease.DisposeAsync();
        await using var pvfStream = File.OpenRead(config.PvfPath);
        string pvfSha256 = Convert.ToHexString(await SHA256.HashDataAsync(pvfStream));
        RegisterServices(builder, options, gameplay, new(), config, config.Root,
            config.PvfPath, config.PvfProbe, pvfSha256, config.OwnedRuntimePath("Diagnostics:Frames"),
            config.OwnedRuntimePath("Lifecycle:StopFile"), new(factory, Guid.NewGuid()), lease,
            testDatabaseLease: null,
#if !CLIENT110_ONLY
            cloudDirectAdmission: null,
#endif
            cloudAdmission: null, runtimeLog: null!);
        // Guild extension initialization normally reads or imports storage. Its route shape only
        // requires the store instance, so use the existing in-memory store for this offline command.
        builder.Services.Replace(ServiceDescriptor.Singleton(new Client110GuildStateStore()));
        // BuildServiceProvider allows async disposal of route dependencies without starting the host.
        await using var services = builder.Services.BuildServiceProvider();
        var registry = services.GetRequiredService<RouteRegistry>();
        var party = new LocalPartyModule(services.GetRequiredService<LocalPartyWorld>(),
            raids: services.GetService<LocalBlackExileModule>());

        var keys = registry.Keys.Concat(LocalPartyModule.AuditRequestOpcodes.Select(RouteTableBuilder.GameKey))
            .Distinct().OrderBy(key => key.Transport).ThenBy(key => key.Class).ThenBy(key => key.Opcode);
        var rows = keys.Select(key =>
        {
            bool registered = registry.TryGet(key, out var handler);
            string[] partyModes = PartyModes(party, key);
            string[] handlerChain = HandlerChain(handler).ToArray();
            string? status = RouteStatus(key, handlerChain);
            return new
            {
                Transport = key.Transport.ToString().ToLowerInvariant(),
                PacketClass = key.Class,
                key.Opcode,
                Registered = registered,
                Handler = handlerChain.LastOrDefault(),
                HandlerChain = handlerChain,
                PartyModes = partyModes,
                Status = status
            };
        }).ToArray();
        Console.WriteLine(JsonSerializer.Serialize(new { gameplay.RaidLobbiesEnabled, PvfSha256 = pvfSha256, Routes = rows },
            new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
        return 0;
    }

    private static IEnumerable<string> HandlerChain(IFrameHandler? root)
    {
        // Existing decorator handlers capture their inner handler in instance fields.
        // Reflect only handler-valued fields of these trusted router objects, and never invoke them.
        var queue = new Queue<IFrameHandler>();
        var seen = new HashSet<IFrameHandler>(ReferenceEqualityComparer.Instance);
        if (root is not null)
            queue.Enqueue(root);
        while (queue.TryDequeue(out var handler))
        {
            if (!seen.Add(handler))
                continue;
            Type type = handler.GetType();
            yield return type.FullName ?? type.Name;
            foreach (var field in type.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                         .OrderBy(field => field.Name, StringComparer.Ordinal))
                if (typeof(IFrameHandler).IsAssignableFrom(field.FieldType) && field.GetValue(handler) is IFrameHandler inner)
                    queue.Enqueue(inner);
        }
    }

    private static string? RouteStatus(RouteKey key, string[] chain)
    {
        if (chain.Any(name => name is "Serve100.Host.Client110BridgeModule+SilentObserveHandler"
                or "Serve100.Host.Client110DungeonModule+SilentCombatActionHandler"
                or "Serve100.Host.EvidenceOnlyHandler"))
            return "observation_only";
        if (chain.Contains("Serve100.Host.Client110BridgeModule+StaticAckHandler"))
            return key.Opcode == 2 ? "static_transport_ack" : "static_reply";
        if (chain.Contains("Serve100.Host.Client110PacketStatisticsModule+StatisticsHandler")
            || chain.Contains("Serve100.Host.Client110ConsumablesModule+StatDistributionTelemetryHandler")
            || chain.Contains("Serve100.Host.LocalClientReportModule+Handler") && key.Opcode is not (433 or 862 or 943))
            return "telemetry";
        if (chain.Contains("Serve100.Host.Client110BridgeModule+ReturnSystemChnMissionHandler")
            || chain.Contains("Serve100.Host.LocalClientReportModule+Handler") && key.Opcode is 433 or 862 or 943)
            return "compatibility_reply";
        return null;
    }

    private static string[] PartyModes(LocalPartyModule party, RouteKey key)
    {
        if (key.Transport != TransportKind.Game || key.Class != LocalEntryPackets.RequestClass)
            return [];

        var matches = new List<string>();
        if (party.Handles(new(key.Transport, key.Direction, key.Class, key.Opcode, 0, false, [], [])))
            matches.Add("short");
        var body = new byte[3];
        for (int value = 0; value <= byte.MaxValue; value++)
        {
            body[2] = (byte)value;
            if (party.Handles(new(key.Transport, key.Direction, key.Class, key.Opcode, 0, false, body, [])))
                matches.Add(value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        return matches.Count == 257 ? ["all"] : [.. matches];
    }
}
