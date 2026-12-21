using System.Reflection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests;

public class ProtectedCacheCapabilityTests
{
    private static readonly RespireCacheAsideOptions Options = new();
    private static readonly TimeSpan Ttl = TimeSpan.FromMinutes(1);

    [Test]
    public async Task ProtectedReadsAndWritesAreAnOptionalCapability()
    {
        // Implementations built against 2.1.2 do not define these members, so they cannot join IRespireClient.
        await Assert.That(typeof(IRespireClient).GetMethod(nameof(IRespireProtectedCacheClient.GetProtectedAsync))).IsNull();
        await Assert.That(typeof(IRespireClient).GetMethod(nameof(IRespireProtectedCacheClient.SetProtectedAsync))).IsNull();
        await Assert.That(typeof(IRespireProtectedCacheClient).IsAssignableFrom(typeof(RespireClient))).IsTrue();

        var client = DispatchProxy.Create<IRespireClient, UnsupportedClientProxy>();

        await Assert.That(async () => await client.GetProtectedAsync<string>("key")).ThrowsExactly<NotSupportedException>();
        await Assert.That(async () => await client.SetProtectedAsync("key", "value", Options, Ttl))
            .ThrowsExactly<NotSupportedException>();
    }

    [Test]
    public async Task NullClientsAreRejected()
    {
        IRespireClient client = null!;

        await Assert.That(async () => await client.GetProtectedAsync<string>("key")).ThrowsExactly<ArgumentNullException>();
        await Assert.That(async () => await client.SetProtectedAsync("key", "value", Options, Ttl))
            .ThrowsExactly<ArgumentNullException>();
    }

    public class UnsupportedClientProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => throw new InvalidOperationException($"Unexpected call to {targetMethod?.Name}.");
    }
}
