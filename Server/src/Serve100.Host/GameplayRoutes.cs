using Serve100.Protocol;

namespace Serve100.Host;

// Select one complete catalog at startup. Never fall through to another version
// when a route is absent or a packet is rejected.
public static class GameplayRoutes
{
    public static IEnumerable<KeyValuePair<RouteKey, IFrameHandler>> Create(
        IServiceProvider services, bool delegatedCombat, bool raidLobbies = false, bool client110Bridge = false)
    {
        if (client110Bridge)
            return Client110GameplayRoutes.Create(services, raidLobbies);
#if CLIENT110_ONLY
        throw new InvalidOperationException("This build requires Client110BridgeEnabled.");
#else
        return Client100GameplayRoutes.Create(services, delegatedCombat, raidLobbies);
#endif
    }
}
