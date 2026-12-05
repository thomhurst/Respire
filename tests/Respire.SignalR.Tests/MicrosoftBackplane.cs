using System.Reflection;
using System.Runtime.Loader;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.StackExchangeRedis;
using Microsoft.Extensions.DependencyInjection;

namespace Respire.SignalR.Tests;

// The two servers share SignalR contracts, but Microsoft's Redis codec needs its own MessagePack assembly.
internal sealed class MicrosoftBackplane : AssemblyLoadContext
{
    internal static Assembly Assembly
    {
        get;
    } = new MicrosoftBackplane().LoadFromAssemblyPath(typeof(RedisHubLifetimeManager<>).Assembly.Location);

    protected override Assembly? Load(AssemblyName assemblyName)
        => assemblyName.Name == "MessagePack"
            ? LoadFromAssemblyPath(Path.Combine(AppContext.BaseDirectory, "MicrosoftBackplane", "MessagePack.dll"))
            : null;

    internal static void Add(ISignalRServerBuilder builder, string connectionString)
    {
        var extensions = Assembly.GetType(typeof(StackExchangeRedisDependencyInjectionExtensions).FullName!, throwOnError: true)!;
        extensions.GetMethod("AddStackExchangeRedis", [typeof(ISignalRServerBuilder), typeof(string)])!.Invoke(null, [builder, connectionString]);
    }
}
