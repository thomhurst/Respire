using System.Globalization;
using System.Net;

namespace Respire.Internal;

internal static class RedirectEndpoint
{
    // Both MOVED/ASK and standalone REDIRECT allow an unbracketed IPv6 address.
    internal static bool TryParse(ReadOnlySpan<char> address, string sourceHost, out RespireEndpoint endpoint)
    {
        endpoint = default;
        address = address.Trim();
        var colon = address.LastIndexOf(':');

        if (colon < 0 || address.Contains('\0') || !int.TryParse(address[(colon + 1)..], NumberStyles.None,
                CultureInfo.InvariantCulture, out var port) || port is < 1 or > 65535)
        {
            return false;
        }

        var host = address[..colon];

        if (host.Length >= 2 && host[0] == '[' && host[^1] == ']')
        {
            host = host[1..^1];
        }

        // An unspecified address (0.0.0.0 or ::) names no reachable node. On Linux, connecting to it
        // reaches localhost, which can be a different Redis, so the redirect is rejected.
        if (host.SequenceEqual("?") || host.ContainsAny(' ', '\r', '\n')
            || host.ContainsAny('[', ']') || host.Contains('\t') || IsUnspecifiedAddress(host))
        {
            return false;
        }

        endpoint = new(host.IsEmpty ? sourceHost : host.ToString(), port);
        return true;
    }

    /// <summary>Returns whether the host is the IPv4 or IPv6 unspecified address.</summary>
    internal static bool IsUnspecifiedAddress(ReadOnlySpan<char> host)
    {
        if (host.Length >= 2 && host[0] == '[' && host[^1] == ']')
        {
            host = host[1..^1];
        }

        // Every spelling of either address starts with '0' or ':'; skip parsing host names.
        // Shorthand IPv4 spellings count too: TryParse reads "0" as 0.0.0.0.
        if (host.IsEmpty || (host[0] != '0' && host[0] != ':'))
        {
            return false;
        }

        return IPAddress.TryParse(host, out var address)
            && (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any));
    }
}
