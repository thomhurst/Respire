using System.Runtime.CompilerServices;

namespace Respire.Tests;

// Fake-server Cluster fixtures answer every CLUSTER SLOTS query from the seed listener, while
// their discovered nodes answer only data commands. Production closes a seed that is not a
// published node, which would send those fixtures' refreshes to nodes that cannot answer them.
// Keep the seed transport for every client in this test assembly; tests of the production
// behaviour set RetainClusterSeedTransports = false on their own options.
internal static class ClusterSeedFixtureDefaults
{
    [ModuleInitializer]
    internal static void RetainClusterSeedTransports()
        => RespireOptions.RetainClusterSeedTransportsDefault = true;
}
