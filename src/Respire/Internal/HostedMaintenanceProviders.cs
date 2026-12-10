namespace Respire.Internal;

// Hosted services known to send RESP3 maintenance notifications. Matches the suffixes that
// StackExchange.Redis uses for Azure Managed Redis and Redis Cloud.
internal static class HostedMaintenanceProviders
{
    private static readonly string[] HostSuffixes =
    [
        // Azure Managed Redis, including sovereign clouds.
        ".redis.azure.net",
        ".redis.chinacloudapi.cn",
        ".redis.usgovcloudapi.net",
        ".redis.sovcloud-api.de",
        ".redis.sovcloud-api.fr",
        ".redisenterprise.cache.azure.net",

        // Redis Cloud. ".redislabs.com" also covers ".cloud.redislabs.com".
        ".redislabs.com",
        ".cloud.redis.io",
    ];

    // Auto only when every endpoint is a known hosted TCP host, so a mixed or local deployment keeps Disabled.
    internal static RespireMaintenanceNotificationMode GetDefaultMode(IList<RespireEndpoint>? endpoints)
    {
        if (endpoints is null || endpoints.Count == 0)
        {
            return RespireMaintenanceNotificationMode.Disabled;
        }

        foreach (var endpoint in endpoints)
        {
            if (!IsKnownHost(endpoint))
            {
                return RespireMaintenanceNotificationMode.Disabled;
            }
        }

        return RespireMaintenanceNotificationMode.Auto;
    }

    internal static bool IsKnownHost(RespireEndpoint endpoint)
    {
        if (endpoint.IsUnixSocket || string.IsNullOrEmpty(endpoint.Host))
        {
            return false;
        }

        var host = endpoint.Host.TrimEnd('.');

        foreach (var suffix in HostSuffixes)
        {
            if (host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }
}
