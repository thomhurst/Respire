using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using OpenTelemetry.Trace;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Aspire;

public class FailoverGroupRegistrationTests
{
    [Test]
    public async Task DefaultGroupOrdersCandidatesByConnectionNameAndAppliesOptionsSections()
    {
        var builder = Builder(new()
        {
            ["ConnectionStrings:primary"] = "127.0.0.1:1",
            ["ConnectionStrings:secondary"] = "127.0.0.1:2",
            ["Aspire:Respire:Options:ClientName"] = "global",
            ["Aspire:Respire:Options:CommandTimeout"] = "00:00:07",
            ["Aspire:Respire:secondary:Options:ClientName"] = "secondary",
        });
        var seen = new List<(string Name, RespireOptions Options)>();

        builder.AddRespireFailoverGroup(["primary", "secondary"], configureCandidate: (_, name, options) =>
        {
            seen.Add((name, options));
            return options;
        });
        using var host = builder.Build();
        var group = host.Services.GetRequiredService<RespireFailoverGroup>();
        var statuses = group.GetEndpointStatuses();

        await Assert.That(host.Services.GetRequiredService<IRespireClient>()).IsSameReferenceAs(group.Client);
        await Assert.That(statuses.Select(static status => status.Priority)).IsEquivalentTo([0, 1]);
        await Assert.That(statuses[0].Endpoint!.Value.Port).IsEqualTo(1);
        await Assert.That(statuses[1].Endpoint!.Value.Port).IsEqualTo(2);
        await Assert.That(seen.Select(static candidate => candidate.Name)).IsEquivalentTo(["primary", "secondary"]);
        await Assert.That(seen[0].Options.ClientName).IsEqualTo("global");
        await Assert.That(seen[1].Options.ClientName).IsEqualTo("secondary");
        await Assert.That(seen[1].Options.CommandTimeout).IsEqualTo(TimeSpan.FromSeconds(7));
    }

    [Test]
    public async Task CandidateDisableLoggingUsesNullLoggerFactory()
    {
        var builder = Builder(new()
        {
            ["ConnectionStrings:primary"] = "127.0.0.1:1",
            ["ConnectionStrings:secondary"] = "127.0.0.1:2",
            ["Aspire:Respire:secondary:DisableLogging"] = "true",
        });

        builder.AddRespireFailoverGroup("primary", "secondary");
        using var host = builder.Build();
        var members = host.Services.GetRequiredService<RespireFailoverGroup>().Members.ToArray();

        await Assert.That(members[1].Core.Options.LoggerFactory).IsSameReferenceAs(NullLoggerFactory.Instance);
        await Assert.That(members[0].Core.Options.LoggerFactory).IsNotSameReferenceAs(NullLoggerFactory.Instance);
    }

    [Test]
    public async Task KeyedGroupRegistersKeyedClientAndHealthCheck()
    {
        var builder = Builder(new()
        {
            ["ConnectionStrings:east"] = "127.0.0.1:1",
            ["ConnectionStrings:west"] = "127.0.0.1:2",
        });

        builder.AddKeyedRespireFailoverGroup("regions", "east", "west");
        await Assert.That(() => builder.AddKeyedRespireFailoverGroup("regions", "east")).Throws<InvalidOperationException>();
        using var host = builder.Build();
        var group = host.Services.GetRequiredKeyedService<RespireFailoverGroup>("regions");
        var report = await host.Services.GetRequiredService<HealthCheckService>().CheckHealthAsync();

        await Assert.That(host.Services.GetRequiredKeyedService<IRespireClient>("regions")).IsSameReferenceAs(group.Client);
        await Assert.That(host.Services.GetService<IRespireClient>()).IsNull();
        await Assert.That(report.Entries.Keys.Single()).IsEqualTo("respire_failover_keyed_regions");
        await Assert.That(host.Services.GetService<TracerProvider>()).IsNotNull();
    }

    [Test]
    public async Task DefaultGroupRegistersHealthCheckUnlessGloballyDisabled()
    {
        var enabled = Builder(new() { ["ConnectionStrings:primary"] = "127.0.0.1:1" });
        enabled.AddRespireFailoverGroup("primary");
        using var enabledHost = enabled.Build();
        var report = await enabledHost.Services.GetRequiredService<HealthCheckService>().CheckHealthAsync();

        await Assert.That(report.Entries.Keys.Single()).IsEqualTo("respire_failover_default");

        var disabled = Builder(new()
        {
            ["ConnectionStrings:primary"] = "127.0.0.1:1",
            ["Aspire:Respire:DisableHealthChecks"] = "true",
            ["Aspire:Respire:DisableTracing"] = "true",
            ["Aspire:Respire:DisableMetrics"] = "true",
        });
        disabled.AddRespireFailoverGroup("primary");
        using var disabledHost = disabled.Build();

        await Assert.That(disabledHost.Services.GetService<HealthCheckService>()).IsNull();
        await Assert.That(disabledHost.Services.GetService<TracerProvider>()).IsNull();
    }

    [Test]
    public async Task InvalidConnectionNamesAndMissingEndpointsFailAtRegistration()
    {
        var builder = Builder(new() { ["ConnectionStrings:primary"] = "127.0.0.1:1" });

        await Assert.That(() => builder.AddRespireFailoverGroup()).Throws<ArgumentException>();
        await Assert.That(() => builder.AddRespireFailoverGroup("primary", " ")).Throws<ArgumentException>();
        await Assert.That(() => builder.AddRespireFailoverGroup("primary", "PRIMARY")).Throws<ArgumentException>();
        await Assert.That(() => builder.AddKeyedRespireFailoverGroup(" ", "primary")).Throws<ArgumentException>();

        var exception = await Assert.That(() => builder.AddRespireFailoverGroup("primary", "missing"))
            .Throws<InvalidOperationException>();

        await Assert.That(exception!.Message).Contains("'missing'");
    }

    [Test]
    public async Task CandidateCallbackCanSupplyEndpoints()
    {
        var builder = Builder(new() { ["ConnectionStrings:primary"] = "127.0.0.1:1" });

        builder.AddRespireFailoverGroup(["primary", "fallback"], configureCandidate: (_, name, options) => name == "fallback"
            ? options with { Endpoints = [new("127.0.0.1", 3)] }
            : options);
        using var host = builder.Build();
        var statuses = host.Services.GetRequiredService<RespireFailoverGroup>().GetEndpointStatuses();

        await Assert.That(statuses[1].Endpoint!.Value.Port).IsEqualTo(3);
    }

    [Test]
    public async Task MissingEndpointsFailAtResolutionWhenCallbackSupplied()
    {
        var builder = Builder(new() { ["ConnectionStrings:primary"] = "127.0.0.1:1" });

        builder.AddRespireFailoverGroup(["primary", "missing"], configureCandidate: (_, _, options) => options);
        using var host = builder.Build();

        var exception = await Assert.That(() => host.Services.GetRequiredService<RespireFailoverGroup>())
            .Throws<InvalidOperationException>();

        await Assert.That(exception!.Message).Contains("'missing'");
    }

    [Test]
    public async Task MissingEndpointsFailAtResolutionWhenConfigurationDeferred()
    {
        var builder = Builder(new()
        {
            ["ConnectionStrings:primary"] = "127.0.0.1:1",
            ["Aspire:Respire:missing:DeferConfiguration"] = "true",
        });

        builder.AddRespireFailoverGroup("primary", "missing");
        using var host = builder.Build();

        var exception = await Assert.That(() => host.Services.GetRequiredService<RespireFailoverGroup>())
            .Throws<InvalidOperationException>();

        await Assert.That(exception!.Message).Contains("'missing'");
    }

    private static HostApplicationBuilder Builder(Dictionary<string, string?> values)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration.AddInMemoryCollection(values);
        return builder;
    }
}
