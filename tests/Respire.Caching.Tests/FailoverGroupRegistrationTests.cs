using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Respire.DependencyInjection;
using Respire.Tests.Networking;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Caching.Tests;

public class FailoverGroupRegistrationTests
{
    [Test]
    public async Task Configuration_BindsGroupSettingsAndCandidates()
    {
        var (candidates, options) = RespireConfiguration.ApplyFailoverGroup(Section(new()
        {
            ["ProbeInterval"] = "00:00:02",
            ["ProbeTimeout"] = "00:00:03",
            ["FailureThreshold"] = "4",
            ["CircuitOpenDuration"] = "00:00:06",
            ["FailbackGracePeriod"] = "00:00:30",
            ["RetryPolicy:MaxAttempts"] = "3",
            ["Candidates:0:ConnectionString"] = "east.example:6380,password=secret",
            ["Candidates:1:Priority"] = "1",
            ["Candidates:1:Endpoints:0"] = "west.example:6379",
            ["Candidates:1:CommandTimeout"] = "00:00:05",
            ["Candidates:2:Priority"] = "2",
            ["Candidates:2:ConnectionString"] = "ignored.example:6379",
            ["Candidates:2:Endpoints:0"] = "override.example:6379",
        }));

        await Assert.That(options.ProbeInterval).IsEqualTo(TimeSpan.FromSeconds(2));
        await Assert.That(options.ProbeTimeout).IsEqualTo(TimeSpan.FromSeconds(3));
        await Assert.That(options.FailureThreshold).IsEqualTo(4);
        await Assert.That(options.CircuitOpenDuration).IsEqualTo(TimeSpan.FromSeconds(6));
        await Assert.That(options.FailbackGracePeriod).IsEqualTo(TimeSpan.FromSeconds(30));
        await Assert.That(options.RetryPolicy!.MaxAttempts).IsEqualTo(3);

        await Assert.That(candidates.Count).IsEqualTo(3);
        await Assert.That(candidates[0].Priority).IsEqualTo(0);
        await Assert.That(candidates[0].Options.Endpoints.Single()).IsEqualTo(new RespireEndpoint("east.example", 6380));
        await Assert.That(candidates[0].Options.Password).IsEqualTo("secret");
        await Assert.That(candidates[1].Priority).IsEqualTo(1);
        await Assert.That(candidates[1].Options.Endpoints.Single()).IsEqualTo(new RespireEndpoint("west.example", 6379));
        await Assert.That(candidates[1].Options.CommandTimeout).IsEqualTo(TimeSpan.FromSeconds(5));
        await Assert.That(candidates[2].Options.Endpoints.Single()).IsEqualTo(new RespireEndpoint("override.example", 6379));
    }

    [Test]
    public async Task Configuration_RejectsCandidatesThatAreNotAnArray()
    {
        var error = Assert.Throws<InvalidOperationException>(() => RespireConfiguration.ApplyFailoverGroup(
            Section(new() { ["Candidates"] = "east.example:6379" })));
        await Assert.That(error!.Message).Contains("Redis:Candidates");
    }

    [Test]
    public async Task Host_ExposesConfiguredGroupAsDefaultClient()
    {
        await using var primary = Server();
        await using var secondary = Server();
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance);
        builder.Services.AddRespireFailoverGroup(Section(new()
        {
            ["ProbeInterval"] = "00:00:00.020",
            ["Candidates:0:Priority"] = "1",
            ["Candidates:0:Endpoints:0"] = $"127.0.0.1:{secondary.Port}",
            ["Candidates:1:Priority"] = "0",
            ["Candidates:1:Endpoints:0"] = $"127.0.0.1:{primary.Port}",
        }),
            (_, options) => options with { Protocol = RespireProtocol.Resp2, Connections = 1 });
        using var host = builder.Build();

        await host.StartAsync();
        var group = host.Services.GetRequiredService<RespireFailoverGroup>();
        var client = host.Services.GetRequiredService<IRespireClient>();
        await Assert.That(client).IsSameReferenceAs(group.Client);

        // The startup connector creates the group, so probes run before the first command.
        await WaitUntilAsync(() => group.IsConnected);
        await client.Strings.SetAsync("key", "value");
        await Assert.That(primary.ReceivedCommands.Contains("SET key value")).IsTrue();
        await Assert.That(secondary.ReceivedCommands.Contains("SET key value")).IsFalse();
        await Assert.That(group.GetEndpointStatuses().Select(status => status.Priority)).IsEquivalentTo(new[] { 1, 0 });
        await host.StopAsync();
    }

    [Test]
    public async Task Host_ResolvesKeyedGroupFromCodeCandidates()
    {
        await using var server = Server();
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddKeyedRespireFailoverGroup("geo", _ =>
        [
            new RespireFailoverCandidate(new RespireOptions
            {
                Protocol = RespireProtocol.Resp2,
                Connections = 1,
                Endpoints = [new RespireEndpoint("127.0.0.1", server.Port)],
            }),
        ]);
        builder.Services.Configure<RespireStartupOptions>("geo", options => options.ConnectOnStart = false);
        using var host = builder.Build();

        await host.StartAsync();
        var client = host.Services.GetRequiredKeyedService<IRespireClient>("geo");
        await client.PingAsync();
        await Assert.That(client).IsSameReferenceAs(host.Services.GetRequiredKeyedService<RespireFailoverGroup>("geo").Client);
        await Assert.That(host.Services.GetService<IRespireClient>()).IsNull();
        await host.StopAsync();
    }

    [Test]
    [Arguments("Candidates:0:Endpoints:1", "127.0.0.1:2", "require UseCluster or SentinelPrimaryName")]
    [Arguments("Candidates:0:ReconnectPolicy:MaxAttempts", "3", "unlimited reconnect policy")]
    [Arguments("ProbeInterval", "00:00:00", "ProbeInterval")]
    [Arguments("Candidates:0:CommandTimeout", "invalid", "Redis:Candidates:0:CommandTimeout")]
    [Arguments("Candidates:0:ConnectionString", "east.example:notaport", "Redis")]
    public async Task Host_RejectsInvalidGroupConfigurationAtStartup(string key, string value, string message)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddKeyedRespireFailoverGroup("geo",
            Section(new() { ["Candidates:0:Endpoints:0"] = "127.0.0.1:1", [key] = value }));
        using var host = builder.Build();

        var error = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());
        await Assert.That(error!.OptionsName).IsEqualTo("geo");
        await Assert.That(error.Message).Contains(message);
        // Parse and rule errors both name the section, so a host with several groups can find the bad one.
        await Assert.That(error.Message).Contains("configuration in 'Redis'");
    }

    [Test]
    public async Task Host_RejectsGroupWithoutCandidatesAtStartup()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddRespireFailoverGroup(Section(new() { ["ProbeInterval"] = "00:00:01" }));
        using var host = builder.Build();

        var error = await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());
        await Assert.That(error!.Message).Contains("At least one failover candidate");
    }

    [Test]
    public async Task Registration_RejectsDuplicateClientForSameKey()
    {
        var section = Section(new() { ["Candidates:0:Endpoints:0"] = "127.0.0.1:1" });
        var services = new ServiceCollection().AddRespire("127.0.0.1:1");

        await Assert.That(() => services.AddRespireFailoverGroup(section)).ThrowsExactly<InvalidOperationException>();
        await Assert.That(() => new ServiceCollection().AddRespireFailoverGroup(section).AddRespire("127.0.0.1:1"))
            .ThrowsExactly<InvalidOperationException>();
        await Assert.That(() => new ServiceCollection().AddKeyedRespireFailoverGroup("geo", section)
                .AddKeyedRespireFailoverGroup("geo", section))
            .ThrowsExactly<InvalidOperationException>();
        new ServiceCollection().AddKeyedRespireFailoverGroup("geo", section).AddRespireFailoverGroup(section);
    }

    private static FakeRespServer Server()
        => new(FakeRespServer.PongReply)
        {
            ReplyOverride = (_, command) => command == "PING" ? FakeRespServer.PongReply : FakeRespServer.OkReply,
        };

    private static IConfigurationSection Section(Dictionary<string, string?> values) => new ConfigurationBuilder()
        .AddInMemoryCollection(values.ToDictionary(pair => "Redis:" + pair.Key, pair => pair.Value))
        .Build().GetSection("Redis");

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));

        while (!condition())
        {
            await Task.Delay(10, timeout.Token);
        }
    }
}
