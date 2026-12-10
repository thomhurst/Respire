using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Respire;

/// <summary>Supplies authentication credentials for new connections and proactive renewal.</summary>
/// <remarks>
/// Providers are caller-owned and may be called concurrently by different physical connections.
/// Implementations must honor cancellation and must not log passwords or access tokens.
/// Respire does not dispose the provider. Cache token acquisition inside the provider if needed.
/// Return the same ACL user for every connection throughout a client's lifetime. Renewal rejects
/// a user change; create a new client when changing identity.
/// </remarks>
public interface IRespireCredentialProvider
{
    /// <summary>Gets current credentials. An expiry enables proactive connection re-authentication.</summary>
    ValueTask<RespireCredentials> GetCredentialsAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets current credentials for the endpoint and role in <paramref name="context"/>.
    /// Override this to return different credentials per node, replica or Sentinel.
    /// The default implementation ignores the context and calls <see cref="GetCredentialsAsync(CancellationToken)"/>.
    /// </summary>
    /// <remarks>
    /// Respire calls this overload for every connection attempt and every renewal. Renewal on an
    /// existing connection must still return the same ACL user that authenticated it.
    /// </remarks>
    ValueTask<RespireCredentials> GetCredentialsAsync(RespireCredentialContext context, CancellationToken cancellationToken = default)
        => GetCredentialsAsync(cancellationToken);
}

/// <summary>The role of the server a connection authenticates to.</summary>
public enum RespireCredentialRole
{
    /// <summary>A primary data node, or a standalone server.</summary>
    Primary,

    /// <summary>A read replica: a configured or Sentinel-discovered standalone replica, or a Cluster replica.</summary>
    Replica,

    /// <summary>A Sentinel server.</summary>
    Sentinel,
}

/// <summary>Identifies the connection that needs credentials.</summary>
/// <param name="Endpoint">The configured or discovered endpoint, before any node address mapping.</param>
/// <param name="Role">The role of the server at <paramref name="Endpoint"/>.</param>
public readonly record struct RespireCredentialContext(RespireEndpoint Endpoint, RespireCredentialRole Role);

/// <summary>Immutable authentication credentials with an optional absolute UTC expiry.</summary>
public sealed class RespireCredentials
{
    /// <summary>Creates credentials. A null username selects Redis's default user.</summary>
    public RespireCredentials(string? username, string password, DateTimeOffset? expiresAt = null)
    {
        ArgumentNullException.ThrowIfNull(password);
        Username = username;
        Password = password;
        ExpiresAt = expiresAt;
    }

    /// <summary>ACL username, or null for the default user.</summary>
    public string? Username
    {
        get;
    }

    /// <summary>Password or access token. Treat this value as a secret.</summary>
    public string Password
    {
        get;
    }

    /// <summary>Expiry of these credentials, or null when no proactive renewal is needed.</summary>
    public DateTimeOffset? ExpiresAt
    {
        get;
    }

    internal bool IsSameAs(RespireCredentials other)
        => ExpiresAt == other.ExpiresAt && Username == other.Username
            && CryptographicOperations.FixedTimeEquals(
                MemoryMarshal.AsBytes(Password.AsSpan()), MemoryMarshal.AsBytes(other.Password.AsSpan()));

    /// <summary>Returns a diagnostic representation without credential material.</summary>
    public override string ToString() => "RespireCredentials { <redacted> }";
}
