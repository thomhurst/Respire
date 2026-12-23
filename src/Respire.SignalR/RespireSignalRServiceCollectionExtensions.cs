using Microsoft.Extensions.DependencyInjection;

namespace Respire.SignalR;

/// <summary>Registers SignalR scale-out using a Respire client registered in the service collection.</summary>
public static class RespireSignalRServiceCollectionExtensions
{
    /// <summary>Uses the DI-owned <see cref="RespireClient"/> for pub/sub. Register that client before resolving the lifetime manager.</summary>
    public static ISignalRServerBuilder AddRespire(this ISignalRServerBuilder builder,
        Action<RespireSignalROptions>? configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var options = builder.Services.AddOptions<RespireSignalROptions>();

        if (configure is not null)
        {
            options.Configure(configure);
        }

        options.Validate(static value => value.ChannelPrefix is not null
            && value.SubscriptionBufferSize > 0
            && RespireSignalROptions.IsValidGroupAckTimeout(value.GroupAckTimeout), "Invalid Respire SignalR options.");
        builder.Services.AddSingleton(typeof(HubLifetimeManager<>), typeof(RespireHubLifetimeManager<>));
        builder.Services.AddSingleton(typeof(IRespireHubSubscribers<>), typeof(RespireHubSubscribers<>));
        builder.Services.AddSingleton(typeof(IRespireHubPresence<>), typeof(RespireHubPresence<>));
        builder.Services.AddSingleton(typeof(IRespireHubUserGroups<>), typeof(RespireHubUserGroups<>));
        builder.Services.AddSingleton(typeof(IRespireHubUserGroupMoves<>), typeof(RespireHubUserGroups<>));
        builder.Services.AddSingleton(typeof(IRespireHubConnectionGroups<>), typeof(RespireHubConnectionGroups<>));
        builder.Services.AddSingleton(typeof(IRespireHubGroupMembers<>), typeof(RespireHubGroupMembers<>));
        return builder;
    }
}
