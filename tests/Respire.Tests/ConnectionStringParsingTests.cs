using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests;

public class ConnectionStringParsingTests
{
    [Test]
    public async Task UriRejectsExtraQueryDelimiterAsync()
    {
        var error = await Assert.That(() => RespireOptions.Parse("redis://localhost/2??db=7"))
            .ThrowsExactly<RespireConfigurationException>();

        await Assert.That(error!.Message).Contains("'?db'");
    }

    [Test]
    [Arguments("redis://localhost/2", 2)]
    [Arguments("redis://localhost/2?db=7", 7)]
    public async Task UriUsesPathDatabaseUnlessQueryOverridesItAsync(string uri, int expectedDatabase)
    {
        await Assert.That(RespireOptions.Parse(uri).Database).IsEqualTo(expectedDatabase);
    }

    [Test]
    public async Task UriPreservesQuestionMarkInClientNameAsync()
    {
        var options = RespireOptions.Parse("redis://localhost/2?clientName=api?worker");

        await Assert.That(options.ClientName).IsEqualTo("api?worker");
    }

    [Test]
    [Arguments("localhost:6379\0")]
    [Arguments("[::1]:6379\0")]
    public async Task EndpointRejectsTrailingNullInPortAsync(string endpoint)
    {
        await Assert.That(() => RespireEndpoint.Parse(endpoint)).ThrowsExactly<ArgumentException>();
    }

    [Test]
    [Arguments("localhost:6379\0")]
    [Arguments("[::1]:6379\0")]
    [Arguments("redis://localhost/?allowAdmin=true%00")]
    [Arguments("localhost,ssl=true\0")]
    public async Task OptionsRejectTrailingNullInPortOrBooleanAsync(string connectionString)
    {
        await Assert.That(() => RespireOptions.Parse(connectionString)).ThrowsExactly<RespireConfigurationException>();
    }

    [Test]
    public async Task PortsAndBooleansAllowWhitespaceAndPreserveBinaryPrefixesAsync()
    {
        RespireOptions options = RespireOptions.Parse("localhost: 6382 , ssl= TrUe ");
        await Assert.That(options.Endpoints[0].Port).IsEqualTo(6382);
        await Assert.That(RespireEndpoint.Parse("[::1]: 6381 ").Port).IsEqualTo(6381);
        await Assert.That(options.UseTls).IsTrue();

        RespireOptions uri = RespireOptions.Parse("redis://localhost/?allowAdmin=%20TrUe%20&keyPrefix=a%00b");
        await Assert.That(uri.AllowAdmin).IsTrue();
        await Assert.That(uri.KeyPrefix.ToBytes().SequenceEqual("a\0b"u8)).IsTrue();
    }

    [Test]
    [Arguments(-1)]
    [Arguments(1)]
    [Arguments(2000)]
    public async Task GatheredWriteTimeoutUriOverridesReceiveBudget(int milliseconds)
    {
        var options = RespireOptions.Parse($"redis://localhost?connectionIdleReadTimeoutMs=1000&gatheredWriteStallTimeoutMs={milliseconds}");
        await Assert.That(options.ConnectionIdleReadTimeout).IsEqualTo(TimeSpan.FromSeconds(1));
        await Assert.That(options.GatheredWriteStallTimeout).IsEqualTo(TimeSpan.FromMilliseconds(milliseconds));
    }

    [Test]
    [Arguments("redis://localhost?commandTimeoutMs=20000", 60_000)]
    [Arguments("redis://localhost?connectionIdleReadTimeoutMs=-1", null)]
    [Arguments("redis://localhost?responseTimeoutMs=%20-1%20&commandTimeoutMs=20000", null)]
    [Arguments("localhost,asyncTimeout=20000", 60_000)]
    [Arguments("localhost,responseTimeout=-1,asyncTimeout=20000", null)]
    [Arguments("localhost", 30_000)]
    public async Task IdleReadWatchdogDefaultsFromCommandTimeoutUnlessConfigured(string connectionString, int? expected)
    {
        var options = RespireOptions.Parse(connectionString);
        await Assert.That(options.ConnectionIdleReadTimeout)
            .IsEqualTo(expected is { } milliseconds ? TimeSpan.FromMilliseconds(milliseconds) : null);
    }

    [Test]
    [Arguments("redis://localhost?connectionIdleReadTimeoutMs=0")]
    [Arguments("redis://localhost?connectionIdleReadTimeoutMs=-2")]
    [Arguments("localhost,responseTimeout=0")]
    [Arguments("localhost,responseTimeout=-2")]
    public async Task IdleReadWatchdogRejectsInvalidConnectionStringValues(string connectionString)
        => await Assert.That(() => RespireOptions.Parse(connectionString)).Throws<RespireConfigurationException>();

    [Test]
    [Arguments(-2)]
    [Arguments(int.MinValue)]
    [Arguments(0)]
    public async Task GatheredWriteTimeoutUriRejectsInvalidBounds(int milliseconds)
    {
        var error = await Assert.That(() => RespireOptions.Parse($"redis://localhost?gatheredWriteStallTimeoutMs={milliseconds}"))
            .ThrowsExactly<RespireConfigurationException>();
        await Assert.That(error!.Message).Contains(nameof(RespireOptions.GatheredWriteStallTimeout));
    }

    [Test]
    [Arguments("")]
    [Arguments("4")]
    [Arguments("resp4")]
    [Arguments("oops")]
    [Arguments("2147483648")]
    public async Task UnsupportedProtocolNamesOptionAndPublicParameter(string value)
    {
        foreach (var prefix in new[] { "redis://localhost?", "localhost," })
        {
            var error = Assert.Throws<RespireConfigurationException>(() => RespireOptions.Parse($"{prefix}protocol={value}"));
            await Assert.That(((ArgumentException)error.InnerException!).ParamName).IsEqualTo("connectionString");
            await Assert.That(error.Message).Contains("protocol");
        }
    }

    [Test]
    [Arguments("2", RespireProtocol.Resp2)]
    [Arguments("resp2", RespireProtocol.Resp2)]
    [Arguments("RESP2", RespireProtocol.Resp2)]
    [Arguments("3", RespireProtocol.Resp3)]
    [Arguments("resp3", RespireProtocol.Resp3)]
    [Arguments("ReSp3", RespireProtocol.Resp3)]
    public async Task ProtocolAliasesHaveTheSameMeaningInBothSyntaxes(string value, RespireProtocol expected)
    {
        foreach (var prefix in new[] { "redis://localhost?", "localhost," })
        {
            await Assert.That(RespireOptions.Parse($"{prefix}protocol={value}").Protocol).IsEqualTo(expected);
        }
    }

    [Test]
    [Arguments("redis://localhost?", "connections")]
    [Arguments("redis://localhost?", "connectTimeoutMs")]
    [Arguments("redis://localhost?", "commandTimeoutMs")]
    [Arguments("redis://localhost?", "connectionIdleReadTimeoutMs")]
    [Arguments("redis://localhost?", "responseTimeoutMs")]
    [Arguments("redis://localhost?", "db")]
    [Arguments("localhost,", "defaultDatabase")]
    [Arguments("localhost,", "db")]
    [Arguments("localhost,", "connectTimeout")]
    [Arguments("localhost,", "asyncTimeout")]
    [Arguments("localhost,", "syncTimeout")]
    public async Task MalformedAndOverflowingNumbersNameOptionAndPublicParameter(string prefix, string option)
    {
        foreach (var value in new[] { "", "oops", "1.5", "2147483648", "-2147483649" })
        {
            var error = Assert.Throws<RespireConfigurationException>(() => RespireOptions.Parse($"{prefix}{option}={value}"));
            await Assert.That(((ArgumentException)error.InnerException!).ParamName).IsEqualTo("connectionString");
            await Assert.That(error.Message).Contains(option);
        }
    }

    [Test]
    [Arguments("redis://localhost/oops")]
    [Arguments("redis://localhost/2147483648")]
    [Arguments("redis://localhost/3/..")]
    [Arguments("rediss://localhost/invalid/../4")]
    [Arguments("redis://localhost/3/%2e%2E?db=5")]
    [Arguments("rediss://localhost/%2E/4")]
    public async Task InvalidDatabasePathNamesDatabaseAndPublicParameter(string connectionString)
    {
        var error = Assert.Throws<RespireConfigurationException>(() => RespireOptions.Parse(connectionString));
        await Assert.That(((ArgumentException)error.InnerException!).ParamName).IsEqualTo("connectionString");
        await Assert.That(error.Message).Contains("database");
    }

    [Test]
    [Arguments("redis://localhost", 0)]
    [Arguments("redis://localhost/", 0)]
    [Arguments("rediss://localhost/3", 3)]
    [Arguments("redis://127.0.0.1/3#ignored/../4", 3)]
    [Arguments("redis://localhost/3?db=4", 4)]
    [Arguments("redis://localhost?clientName=a/../b", 0)]
    [Arguments("unix:///tmp/../tmp/redis.sock?db=2", 2)]
    public async Task ValidUriSelectsExpectedDatabase(string connectionString, int expected)
    {
        await Assert.That(RespireOptions.Parse(connectionString).Database).IsEqualTo(expected);
    }

    [Test]
    public async Task NumericParsingPreservesBoundariesWhitespaceAndTimeoutPrecedence()
    {
        var uri = RespireOptions.Parse("redis://localhost/0?connections=%20%2B1%20&db=2147483647" +
            "&connectTimeoutMs=2147483647&commandTimeoutMs=1&responseTimeoutMs=1");
        var comma = RespireOptions.Parse("localhost,defaultDatabase=2147483647,connectTimeout=2147483647," +
            "syncTimeout=2147483647,asyncTimeout= +1 ");
        await Assert.That(uri.Connections).IsEqualTo(1);
        await Assert.That(uri.Database).IsEqualTo(int.MaxValue);
        await Assert.That(comma.Database).IsEqualTo(int.MaxValue);
        await Assert.That(uri.ConnectTimeout).IsEqualTo(TimeSpan.FromMilliseconds(int.MaxValue));
        await Assert.That(comma.ConnectTimeout).IsEqualTo(uri.ConnectTimeout);
        await Assert.That(uri.CommandTimeout).IsEqualTo(TimeSpan.FromMilliseconds(1));
        await Assert.That(comma.CommandTimeout).IsEqualTo(uri.CommandTimeout);
        await Assert.That(uri.ConnectionIdleReadTimeout).IsEqualTo(TimeSpan.FromMilliseconds(1));
    }

    [Test]
    [Arguments("redis://localhost/?db=4%00", "db")]
    [Arguments("localhost,defaultDatabase=4\0", "defaultDatabase")]
    [Arguments("redis://localhost/?connectTimeoutMs=4%00%00", "connectTimeoutMs")]
    public async Task IntegerOptionsRejectTrailingNulls(string connectionString, string option)
    {
        var error = Assert.Throws<RespireConfigurationException>(() => RespireOptions.Parse(connectionString));
        await Assert.That(error.Message).Contains(option);
    }

    [Test]
    public async Task BinaryKeyPrefixPreservesEmbeddedNull()
    {
        var options = RespireOptions.Parse("redis://localhost/?db=4&keyPrefix=a%00b");
        await Assert.That(options.Database).IsEqualTo(4);
        await Assert.That(options.KeyPrefix.ToBytes().SequenceEqual("a\0b"u8)).IsTrue();
    }

    [Test]
    [Arguments("redis://localhost?connectTimeout=1")]
    public async Task SyntaxSpecificOptionsRemainUnsupported(string connectionString)
    {
        await Assert.That(() => RespireOptions.Parse(connectionString)).Throws<RespireConfigurationException>();
    }
}
