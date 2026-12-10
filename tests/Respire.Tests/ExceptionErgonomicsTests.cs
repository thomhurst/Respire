using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using Respire.Internal;
using TUnit.Core;

namespace Respire.Tests;

public class ExceptionErgonomicsTests
{
    [Test]
    public async Task EveryPublicRespireException_DerivesFromRespireException()
    {
        var exceptionTypes = typeof(RespireException).Assembly.ExportedTypes
            .Where(static type => type != typeof(RespireException)
                && type.Name.StartsWith("Respire", StringComparison.Ordinal)
                && type.Name.EndsWith("Exception", StringComparison.Ordinal));

        foreach (var exceptionType in exceptionTypes)
        {
            await Assert.That(typeof(RespireException).IsAssignableFrom(exceptionType))
                .IsTrue();
        }
    }

    [Test]
    [Arguments(RespireErrorCodes.Loading)]
    [Arguments(RespireErrorCodes.Busy)]
    [Arguments(RespireErrorCodes.ClusterDown)]
    [Arguments(RespireErrorCodes.TryAgain)]
    [Arguments(RespireErrorCodes.MasterDown)]
    public async Task TransientServerErrors_AreClassified(string code)
    {
        var error = new RespireServerException($"{code} retry later");

        await Assert.That(error.Code).IsEqualTo(code);
        await Assert.That(error.IsTransient).IsTrue();
    }

    [Test]
    public async Task PermanentServerErrors_AreNotClassifiedAsTransient()
    {
        var error = new RespireServerException($"{RespireErrorCodes.WrongType} bad value");

        await Assert.That(error.IsTransient).IsFalse();
    }

    [Test]
    public async Task ServerException_PreservesCommandName()
    {
        var error = new RespireServerException("ERR failed", "GET");

        await Assert.That(error.CommandName).IsEqualTo("GET");
    }

    [Test]
    public async Task ProtocolException_PreservesInnerException()
    {
        var inner = new IOException("transport failed");
        var error = new RespireProtocolException("bad response", inner);

        await Assert.That(error.InnerException).IsSameReferenceAs(inner);
    }

    [Test]
    public async Task TimeoutException_PreservesInnerExceptionAndContext()
    {
        var inner = new OperationCanceledException("timer elapsed");
        var timeout = TimeSpan.FromSeconds(2);
        var error = new RespireTimeoutException("SET", timeout, inner);

        await Assert.That(error.InnerException).IsSameReferenceAs(inner);
        await Assert.That(error.CommandName).IsEqualTo("SET");
        await Assert.That(error.Timeout).IsEqualTo(timeout);
    }

    [Test]
    public async Task Create_WithSentinelOptions_ThrowsConfigurationException()
    {
        var options = new RespireOptions { SentinelPrimaryName = "primary" };

        await Assert.That(() => RespireClient.Create(options))
            .ThrowsExactly<RespireConfigurationException>();
    }

    [Test]
    public async Task Create_WithNegativeDatabase_ThrowsConfigurationException()
    {
        var options = new RespireOptions { UseCluster = true, Database = -1 };

        await Assert.That(() => RespireClient.Create(options))
            .ThrowsExactly<RespireConfigurationException>();
    }

    [Test]
    public async Task ClusterTopologyRefreshInterval_DefaultsToOneMinute()
    {
        await Assert.That(new RespireOptions().ClusterTopologyRefreshInterval)
            .IsEqualTo(TimeSpan.FromSeconds(60));
    }

    [Test]
    public async Task Create_WithNegativeClusterTopologyRefreshInterval_ThrowsConfigurationException()
    {
        var options = new RespireOptions
        {
            UseCluster = true,
            Endpoints = [new RespireEndpoint("localhost")],
            ClusterTopologyRefreshInterval = TimeSpan.FromMilliseconds(-2),
        };

        await Assert.That(() => RespireClient.Create(options))
            .ThrowsExactly<RespireConfigurationException>();
    }

    [Test]
    public async Task Create_WithInfiniteCommandTimeout_ThrowsConfigurationException()
    {
        // Topology refresh derives per-candidate deadlines from CommandTimeout ?? ConnectTimeout,
        // so both must stay positive and finite.
        var options = new RespireOptions
        {
            UseCluster = true,
            Endpoints = [new RespireEndpoint("localhost")],
            CommandTimeout = Timeout.InfiniteTimeSpan,
        };

        await Assert.That(() => RespireClient.Create(options))
            .ThrowsExactly<RespireConfigurationException>();
    }

    [Test]
    public async Task Create_WithInfiniteClusterTopologyRefreshInterval_DisablesPeriodicRefresh()
    {
        var options = new RespireOptions
        {
            UseCluster = true,
            Endpoints = [new RespireEndpoint("localhost")],
            ClusterTopologyRefreshInterval = Timeout.InfiniteTimeSpan,
        };

#pragma warning disable RESP010 // Each scenario owns and disposes its client to isolate configuration and connection state.
        await using var client = RespireClient.Create(options);
#pragma warning restore RESP010
        await Assert.That(client).IsNotNull();
    }

    [Test]
    [Arguments("ERR unknown command 'HSETEX', with args beginning with: 'key' ")]
    [Arguments("ERR unknown command `hsetex`, with args beginning with: `key`, ")]
    public async Task UnknownCommand_ToStringNamesIntroducingReleases(string reply)
    {
        var error = new RespireServerException(reply, "HSETEX");
        var text = error.ToString();

        await Assert.That(error.Message).IsEqualTo(reply);
        await Assert.That(text).Contains(reply + Environment.NewLine
            + "Server support: HSETEX was introduced in Redis 8.0.0 and Valkey 9.0.0. "
            + "The server may be older, or it may disable or rename the command.");
    }

    [Test]
    public async Task UnknownRedisOnlyCommand_ToStringSaysValkeyLacksIt()
    {
        var text = new RespireServerException("ERR unknown command 'ARCOUNT', with args beginning with: ").ToString();

        await Assert.That(text).Contains(
            "ARCOUNT was introduced in Redis 8.8.0; Valkey " + CommandIntroductions.ValkeyReference + " does not provide it.");
    }

    [Test]
    public async Task UnknownValkeyOnlyCommand_ToStringSaysRedisLacksIt()
    {
        var text = new RespireServerException("ERR unknown command 'PHSCAN', with args beginning with: ").ToString();

        await Assert.That(text).Contains(
            "PHSCAN was introduced in Valkey 9.2.0; Redis " + CommandIntroductions.RedisReference + " does not provide it.");
    }

    [Test]
    public async Task UnknownSubcommand_ToStringNamesContainerCommandRelease()
    {
        var text = new RespireServerException("ERR unknown subcommand 'no-touch'. Try CLIENT HELP.").ToString();

        await Assert.That(text).Contains("Server support: CLIENT NO-TOUCH was introduced in Redis 7.2.0 and Valkey 7.2.0.");
    }

    [Test]
    public async Task LegacyUnknownSubcommand_ToStringNamesContainerCommandRelease()
    {
        var text = new RespireServerException(
            "ERR Unknown subcommand or wrong number of arguments for 'SHARDS'. Try CLUSTER HELP.").ToString();

        await Assert.That(text).Contains("Server support: CLUSTER SHARDS was introduced in Redis 7.0.0");
    }

    [Test]
    [Arguments("ERR unknown command")]
    [Arguments("ERR unknown command 'NOTAREALCOMMAND', with args beginning with: ")]
    [Arguments("ERR unknown command 'JSON.GET', with args beginning with: ")]
    [Arguments("ERR unknown subcommand 'nope'. Try CLIENT HELP.")]
    [Arguments("ERR wrong number of arguments for 'get' command")]
    [Arguments("WRONGTYPE Operation against a key holding the wrong kind of value")]
    public async Task ServerError_WithoutKnownUnknownCommand_ToStringAddsNoSupportLine(string reply)
    {
        var text = new RespireServerException(reply).ToString();

        await Assert.That(text).DoesNotContain("Server support:");
    }

    [Test]
    [Arguments("ERR unknown command 'GETDEL', with args beginning with: ", "GETDEL")]
    [Arguments("ERR unknown command \"lmpop\", with args beginning with: ", "lmpop")]
    [Arguments("ERR unknown subcommand 'shards'. Try CLUSTER HELP.", "CLUSTER shards")]
    [Arguments("ERR Unknown subcommand or wrong number of arguments for 'SHARDS'. Try CLUSTER HELP.", "CLUSTER SHARDS")]
    [Arguments("ERR Unknown subcommand or wrong number of arguments for SHARDS. Try CLUSTER HELP.", null)]
    [Arguments("ERR unknown subcommand ''. Try CLIENT HELP.", null)]
    [Arguments("ERR unknown subcommand 'x'. Try HELP.", null)]
    [Arguments("ERR unknown command GETDEL", null)]
    public async Task RejectedCommand_IsReadFromReply(string reply, string? expected)
    {
        await Assert.That(CommandIntroductions.GetRejectedCommand(reply)).IsEqualTo(expected);
    }
}
