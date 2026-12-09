using System.Reflection;
using System.Runtime.Loader;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.StackExchangeRedis;
using Microsoft.Extensions.DependencyInjection;
using StackExchange.Redis;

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

    internal static void Add(ISignalRServerBuilder builder, string connectionString,
        Func<TextWriter, Task<IConnectionMultiplexer>>? connectionFactory = null)
    {
        var extensions = Assembly.GetType(typeof(StackExchangeRedisDependencyInjectionExtensions).FullName!, throwOnError: true)!;
        extensions.GetMethod("AddStackExchangeRedis", [typeof(ISignalRServerBuilder), typeof(string)])!.Invoke(null, [builder, connectionString]);

        if (connectionFactory is not null)
        {
            // The options type belongs to this load context, so it can only be named through reflection.
            var options = Assembly.GetType(typeof(RedisOptions).FullName!, throwOnError: true)!;
            typeof(MicrosoftBackplane).GetMethod(nameof(SetConnectionFactory), BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(options).Invoke(null, [builder.Services, connectionFactory]);
        }
    }

    private static void SetConnectionFactory<TOptions>(IServiceCollection services,
        Func<TextWriter, Task<IConnectionMultiplexer>> connectionFactory) where TOptions : class
        => services.Configure<TOptions>(options =>
            typeof(TOptions).GetProperty(nameof(RedisOptions.ConnectionFactory))!.SetValue(options, connectionFactory));
}
