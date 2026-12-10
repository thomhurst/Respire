using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography.X509Certificates;

namespace Respire.Networking;

/// <summary>
/// Adds a configuration hint to connection failures that look like a TLS mismatch.
/// The hinted exception keeps the original exception type category and carries the
/// original failure as <see cref="Exception.InnerException"/>.
/// </summary>
internal static class TlsFailureHints
{
    internal const string ServerWithoutTlsHint =
        "The server may not have TLS enabled, or it may not support the TLS versions or cipher suites the client offered. If the server accepts plaintext connections, turn TLS off (UseTls = false, or ssl=false in a connection string). Otherwise check TlsOptions.EnabledSslProtocols and TlsOptions.CipherSuitesPolicy.";

    internal const string ServerRequiresTlsHint =
        "The server may require TLS. If it does, turn TLS on (UseTls = true, or ssl=true in a connection string).";

    // TLS record content types: alert (0x15) and handshake (0x16). A TLS server that receives
    // plaintext usually answers with an alert record or closes the connection.
    private const byte TlsAlertRecord = 0x15;
    private const byte TlsHandshakeRecord = 0x16;

    internal static string CreateNameMismatchHint(string? targetHost) =>
        $"The server certificate does not match the expected host name '{targetHost}'. If the certificate is issued for another name, set that name with sslHost in a connection string or TlsOptions.TargetHost.";

    internal static bool IsTlsRecordType(byte leadingByte) => leadingByte is TlsAlertRecord or TlsHandshakeRecord;

    /// <summary>
    /// Returns a hinted copy of a TLS handshake failure, or the original failure when it does
    /// not look like a TLS configuration problem.
    /// </summary>
    internal static Exception ForTlsHandshake(Exception error, TlsValidationObserver observer, string? targetHost)
    {
        if (observer.Errors is { } errors)
        {
            // The server presented a certificate, so it speaks TLS. Only a name mismatch has
            // a configuration hint; other chain failures keep the platform message.
            if (error is not AuthenticationException || errors == SslPolicyErrors.None)
            {
                return error;
            }

            var nameMismatch = (errors & SslPolicyErrors.RemoteCertificateNameMismatch) != 0;

            // The observer's callback makes SslStream report a rejection by a user callback.
            // Without a configured callback, restore the message SslStream reports for its
            // default validation.
            if (observer.DefaultValidationMessage is { } defaultMessage)
            {
                var message = nameMismatch ? defaultMessage + " " + CreateNameMismatchHint(targetHost) : defaultMessage;
                return new AuthenticationException(message, error);
            }

            return nameMismatch ? WithHint(error, CreateNameMismatchHint(targetHost)) : error;
        }

        // No certificate reached validation: the peer closed the connection, answered with
        // bytes that are not a TLS handshake (a plaintext server), or rejected the offered TLS
        // versions or cipher suites before sending a certificate. The hint names both causes.
        return error is AuthenticationException or IOException
            ? WithHint(error, ServerWithoutTlsHint)
            : error;
    }

    /// <summary>
    /// Returns a hinted copy of a plaintext handshake failure caused by the peer closing the
    /// connection or sending TLS records, or the original failure otherwise.
    /// </summary>
    internal static Exception ForPlaintextHandshake(Exception error, bool peerClosed, RespireEndpoint endpoint)
    {
        if (error is RespireProtocolException { IsTlsRecord: true })
        {
            return WithHint(error, ServerRequiresTlsHint, endpoint);
        }

        // A server error reply (for example -DENIED in protected mode, or maxclients) means the
        // server speaks RESP, even when it closes the connection right after replying.
        if (peerClosed
            && error.GetType() == typeof(RespireConnectionException)
            && error.InnerException is not RespireServerException)
        {
            return WithHint(error, ServerRequiresTlsHint, endpoint);
        }

        return error;
    }

    private static Exception WithHint(Exception error, string hint, RespireEndpoint? endpoint = null)
    {
        var message = error.Message + " " + hint;

        Exception hinted = error switch
        {
            AuthenticationException => new AuthenticationException(message, error),
            IOException => new IOException(message, error),
            RespireProtocolException protocol => new RespireProtocolException(message, error)
            {
                Endpoint = protocol.Endpoint ?? endpoint,
                IsTlsRecord = protocol.IsTlsRecord,
            },
            RespireConnectionException connection => new RespireConnectionException(message, error)
            {
                Endpoint = connection.Endpoint ?? endpoint,
            },
            _ => error,
        };

        if (hinted is RespireException respire && error is RespireException original)
        {
            respire.IsCommandNotSubmitted = original.IsCommandNotSubmitted;
        }

        return hinted;
    }
}

/// <summary>
/// Records the certificate errors that TLS validation saw, so a failed handshake can tell a
/// rejected certificate from a peer that never sent one.
/// </summary>
internal sealed class TlsValidationObserver
{
    private readonly RemoteCertificateValidationCallback? _configured;

    internal TlsValidationObserver(SslClientAuthenticationOptions configured)
    {
        _configured = configured.RemoteCertificateValidationCallback;
        // Copy so a shared options instance is never mutated or captured by this connection.
        Options = RespireConnection.CopyTlsOptions(configured, configured.TargetHost);
        Options.RemoteCertificateValidationCallback = Validate;
    }

    internal SslClientAuthenticationOptions Options
    {
        get;
    }

    internal SslPolicyErrors? Errors
    {
        get; private set;
    }

    /// <summary>
    /// The message SslStream reports when its default validation rejects the certificate, or
    /// <see langword="null"/> when a callback is configured or no rejected certificate arrived.
    /// </summary>
    internal string? DefaultValidationMessage
    {
        get; private set;
    }

    private bool Validate(object sender, X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        Errors = errors;

        if (_configured is null && errors != SslPolicyErrors.None)
        {
            DefaultValidationMessage = CreateDefaultValidationMessage(chain, errors);
        }

        // Without a callback, SslStream accepts only a certificate with no errors.
        return _configured is null ? errors == SslPolicyErrors.None : _configured(sender, certificate, chain, errors);
    }

    // Matches the wording SslStream uses for a certificate its default validation rejects.
    private static string CreateDefaultValidationMessage(X509Chain? chain, SslPolicyErrors errors)
    {
        var chainStatus = X509ChainStatusFlags.NoError;

        if (chain is not null)
        {
            foreach (var status in chain.ChainStatus)
            {
                chainStatus |= status.Status;
            }
        }

        return errors == SslPolicyErrors.RemoteCertificateChainErrors && chainStatus != X509ChainStatusFlags.NoError
            ? $"The remote certificate is invalid because of errors in the certificate chain: {chainStatus}"
            : $"The remote certificate is invalid according to the validation procedure: {errors}";
    }
}
