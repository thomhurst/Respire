using global::Respire;
using global::Respire.DependencyInjection;
using global::Respire.HealthChecks;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Respire.Aspire;

namespace Microsoft.Extensions.Hosting;

/// <summary>Registers Respire clients and failover groups from Aspire connection strings with health checks, telemetry, and host logging.</summary>
public static class AspireRespireExtensions
{
    /// <summary>Registers the default singleton client. Connections remain lazy until its first command.</summary>
    public static void AddRespireClient(this IHostApplicationBuilder builder, string connectionName,
        Action<RespireClientSettings>? configureSettings = null,
        Func<IServiceProvider, RespireOptions, RespireOptions>? configureOptions = null)
        => builder.AddRespireClientBuilder(connectionName, configureSettings, configureOptions);

    /// <summary>Registers the default client and returns its context for companion cache integrations.</summary>
    public static AspireRespireClientBuilder AddRespireClientBuilder(this IHostApplicationBuilder builder, string connectionName,
        Action<RespireClientSettings>? configureSettings = null,
        Func<IServiceProvider, RespireOptions, RespireOptions>? configureOptions = null)
        => Add(builder, connectionName, null, configureSettings, configureOptions);

    /// <summary>Registers a keyed singleton client whose service key is its connection name.</summary>
    public static void AddKeyedRespireClient(this IHostApplicationBuilder builder, string connectionName,
        Action<RespireClientSettings>? configureSettings = null,
        Func<IServiceProvider, RespireOptions, RespireOptions>? configureOptions = null)
        => builder.AddKeyedRespireClientBuilder(connectionName, configureSettings, configureOptions);

    /// <summary>Registers a keyed client and returns its context for companion cache integrations.</summary>
    public static AspireRespireClientBuilder AddKeyedRespireClientBuilder(this IHostApplicationBuilder builder, string connectionName,
        Action<RespireClientSettings>? configureSettings = null,
        Func<IServiceProvider, RespireOptions, RespireOptions>? configureOptions = null)
        => Add(builder, connectionName, connectionName, configureSettings, configureOptions);

    /// <summary>
    /// Registers the default singleton <see cref="RespireFailoverGroup"/> with one candidate per connection name,
    /// and exposes its <see cref="RespireFailoverGroup.Client"/> as the default <see cref="IRespireClient"/>.
    /// </summary>
    /// <remarks>The first connection name has the highest priority.</remarks>
    public static void AddRespireFailoverGroup(this IHostApplicationBuilder builder, params string[] connectionNames)
        => builder.AddRespireFailoverGroup((IEnumerable<string>)connectionNames);

    /// <summary>
    /// Registers the default singleton <see cref="RespireFailoverGroup"/> with one candidate per connection name,
    /// and exposes its <see cref="RespireFailoverGroup.Client"/> as the default <see cref="IRespireClient"/>.
    /// </summary>
    /// <param name="builder">The host builder.</param>
    /// <param name="connectionNames">Aspire connection names in priority order. The first has the highest priority.</param>
    /// <param name="groupOptions">Health probe and failback settings, or null for the defaults.</param>
    /// <param name="configureCandidate">
    /// Runs for each candidate with its connection name after configuration is applied, and can supply
    /// serializers, credentials, and endpoints.
    /// </param>
    public static void AddRespireFailoverGroup(this IHostApplicationBuilder builder, IEnumerable<string> connectionNames,
        RespireFailoverGroupOptions? groupOptions = null,
        Func<IServiceProvider, string, RespireOptions, RespireOptions>? configureCandidate = null)
        => AddFailoverGroup(builder, serviceKey: null, connectionNames, groupOptions, configureCandidate);

    /// <summary>
    /// Registers a keyed singleton <see cref="RespireFailoverGroup"/> with one candidate per connection name,
    /// and exposes its <see cref="RespireFailoverGroup.Client"/> as a keyed <see cref="IRespireClient"/> with the same key.
    /// </summary>
    /// <remarks>The first connection name has the highest priority.</remarks>
    public static void AddKeyedRespireFailoverGroup(this IHostApplicationBuilder builder, string serviceKey,
        params string[] connectionNames)
        => builder.AddKeyedRespireFailoverGroup(serviceKey, (IEnumerable<string>)connectionNames);

    /// <summary>
    /// Registers a keyed singleton <see cref="RespireFailoverGroup"/> with one candidate per connection name,
    /// and exposes its <see cref="RespireFailoverGroup.Client"/> as a keyed <see cref="IRespireClient"/> with the same key.
    /// </summary>
    /// <param name="builder">The host builder.</param>
    /// <param name="serviceKey">The service key of the group and its client.</param>
    /// <param name="connectionNames">Aspire connection names in priority order. The first has the highest priority.</param>
    /// <param name="groupOptions">Health probe and failback settings, or null for the defaults.</param>
    /// <param name="configureCandidate">
    /// Runs for each candidate with its connection name after configuration is applied, and can supply
    /// serializers, credentials, and endpoints.
    /// </param>
    public static void AddKeyedRespireFailoverGroup(this IHostApplicationBuilder builder, string serviceKey,
        IEnumerable<string> connectionNames,
        RespireFailoverGroupOptions? groupOptions = null,
        Func<IServiceProvider, string, RespireOptions, RespireOptions>? configureCandidate = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceKey);
        AddFailoverGroup(builder, serviceKey, connectionNames, groupOptions, configureCandidate);
    }

    /// <summary>
    /// Applies each connection's configuration as <see cref="Add"/> does, then registers the group, its health
    /// check, and telemetry. Group-level flags come from the global <c>Aspire:Respire</c> section.
    /// </summary>
    private static void AddFailoverGroup(IHostApplicationBuilder builder, string? serviceKey, IEnumerable<string> connectionNames,
        RespireFailoverGroupOptions? groupOptions,
        Func<IServiceProvider, string, RespireOptions, RespireOptions>? configureCandidate)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(connectionNames);
        var names = connectionNames.ToArray();

        if (names.Length == 0)
        {
            throw new ArgumentException("A failover group needs at least one connection name.", nameof(connectionNames));
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var name in names)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(name, nameof(connectionNames));

            if (!seen.Add(name))
            {
                throw new ArgumentException($"The connection name '{name}' appears more than once in the failover group.",
                    nameof(connectionNames));
            }
        }

        var resolvers = new Func<IServiceProvider, RespireOptions>[names.Length];

        for (var index = 0; index < names.Length; index++)
        {
            var name = names[index];
            var settings = ReadSettings(builder.Configuration, name);
            settings.ConnectionStringAssigned = false;
            resolvers[index] = CreateOptionsResolver(builder, name, settings,
                configureCandidate is null ? null : (provider, options) => configureCandidate(provider, name, options));
        }

        IEnumerable<RespireFailoverCandidate> ResolveCandidates(IServiceProvider provider)
            => resolvers.Select((resolve, priority) => new RespireFailoverCandidate(resolve(provider), priority)).ToArray();

        if (serviceKey is null)
        {
            builder.Services.AddRespireFailoverGroup(ResolveCandidates, groupOptions);
        }
        else
        {
            builder.Services.AddKeyedRespireFailoverGroup(serviceKey, ResolveCandidates, groupOptions);
        }

        var groupSettings = new RespireClientSettings();
        builder.Configuration.GetSection("Aspire:Respire").Bind(groupSettings);

        if (!groupSettings.DisableHealthChecks)
        {
            builder.Services.AddHealthChecks().AddRespireFailoverGroup(
                name: serviceKey is null ? "respire_failover_default" : $"respire_failover_keyed_{serviceKey}", tags: ["ready"],
                groupFactory: serviceKey is null
                    ? static provider => provider.GetRequiredService<RespireFailoverGroup>()
                    : provider => provider.GetRequiredKeyedService<RespireFailoverGroup>(serviceKey));
        }

        if (!groupSettings.DisableTracing || !groupSettings.DisableMetrics)
        {
            AddTelemetry(builder.Services, groupSettings);
        }
    }

    /// <summary>Applies configuration before registering a lazy, host-owned client and its optional integrations.</summary>
    private static AspireRespireClientBuilder Add(IHostApplicationBuilder builder, string connectionName, string? serviceKey,
        Action<RespireClientSettings>? configureSettings,
        Func<IServiceProvider, RespireOptions, RespireOptions>? configureOptions)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionName);
        var settings = ReadSettings(builder.Configuration, connectionName);
        settings.ConnectionStringAssigned = false;
        configureSettings?.Invoke(settings);
        var resolveOptions = CreateOptionsResolver(builder, connectionName, settings, configureOptions);

        if (serviceKey is null)
        {
            builder.Services.AddRespire(resolveOptions);
        }
        else
        {
            builder.Services.AddKeyedRespire(serviceKey, resolveOptions);
        }

        var clientBuilder = new AspireRespireClientBuilder(builder, settings, serviceKey);

        if (!settings.DisableHealthChecks)
        {
            builder.Services.AddHealthChecks().AddRespire(name: $"respire_{(serviceKey is null ? "default" : "keyed")}_{connectionName}", tags: ["ready"],
                clientFactory: clientBuilder.GetClient);
        }

        if (!settings.DisableTracing || !settings.DisableMetrics)
        {
            AddTelemetry(builder.Services, settings);
        }

        return clientBuilder;
    }

    /// <summary>
    /// Reads one connection's options now, or at first resolution when configuration is deferred, and returns the
    /// factory the client registration calls. A connection string counts as assigned by a callback only when
    /// <see cref="RespireClientSettings.ConnectionStringAssigned"/> is set.
    /// </summary>
    private static Func<IServiceProvider, RespireOptions> CreateOptionsResolver(IHostApplicationBuilder builder, string connectionName,
        RespireClientSettings settings, Func<IServiceProvider, RespireOptions, RespireOptions>? configureOptions)
    {
        var callbackAssignedConnectionString = settings.ConnectionStringAssigned;
        var callbackConnectionString = settings.ConnectionString;
        var disableLogging = settings.DisableLogging;
        RespireOptions? options = null;

        if (!settings.DeferConfiguration)
        {
            options = BuildOptions(builder.Configuration, connectionName, settings.ConnectionString);

            if (configureOptions is null)
            {
                ValidateEndpoints(options, connectionName);
                options = options.ValidateAndSnapshot();
            }
        }

        return provider =>
        {
            var configured = options;

            if (configured is null)
            {
                var configuration = provider.GetService<IConfiguration>() ?? builder.Configuration;
                configured = BuildOptions(configuration, connectionName,
                    callbackAssignedConnectionString ? callbackConnectionString : ReadSettings(configuration, connectionName).ConnectionString);
            }
            else if (configureOptions is not null)
            {
                configured = configured.CopyForConfigurationCallback();
            }

            var resolved = configureOptions is null ? configured : configureOptions(provider, configured)
                ?? throw new InvalidOperationException("The Respire options callback returned null.");
            ValidateEndpoints(resolved, connectionName);
            return disableLogging ? resolved with { LoggerFactory = NullLoggerFactory.Instance } : resolved;
        };
    }

    /// <summary>Binds global then named integration settings, then applies the named connection string.</summary>
    private static RespireClientSettings ReadSettings(IConfiguration configuration, string connectionName)
    {
        var settings = new RespireClientSettings();
        var root = configuration.GetSection("Aspire:Respire");
        root.Bind(settings);
        root.GetSection(connectionName).Bind(settings);

        if (configuration.GetConnectionString(connectionName) is { } connectionString)
        {
            settings.ConnectionString = connectionString;
        }

        return settings;
    }

    /// <summary>Parses the connection string, then applies global and named option sections.</summary>
    private static RespireOptions BuildOptions(IConfiguration configuration, string connectionName, string? connectionString)
    {
        IConfigurationSection root = configuration.GetSection("Aspire:Respire");
        RespireOptions options = string.IsNullOrWhiteSpace(connectionString)
            ? new RespireOptions()
            : RespireOptions.ParseUnvalidated(connectionString);
        options = RespireConfiguration.Apply(root.GetSection("Options"), options);
        return RespireConfiguration.Apply(root.GetSection(connectionName).GetSection("Options"), options);
    }

    /// <summary>Registers one builder per host and adds each signal when first enabled by a client.</summary>
    private static void AddTelemetry(IServiceCollection services, RespireClientSettings settings)
    {
        var registration = services.FirstOrDefault(static descriptor => descriptor.ServiceType == typeof(TelemetryRegistration))
            ?.ImplementationInstance as TelemetryRegistration;

        if (registration is null)
        {
            registration = new TelemetryRegistration(services.AddOpenTelemetry());
            services.AddSingleton(registration);
        }

        if (!settings.DisableTracing && !registration.Tracing)
        {
            registration.Builder.WithTracing(tracing => tracing.AddSource("Respire"));
            registration.Tracing = true;
        }

        if (!settings.DisableMetrics && !registration.Metrics)
        {
            registration.Builder.WithMetrics(metrics => metrics.AddMeter("Respire"));
            registration.Metrics = true;
        }
    }

    /// <summary>Retains registration-time telemetry state in the host's own service collection.</summary>
    private sealed class TelemetryRegistration(OpenTelemetryBuilder builder)
    {
        internal OpenTelemetryBuilder Builder
        {
            get;
        } = builder;

        internal bool Tracing
        {
            get; set;
        }

        internal bool Metrics
        {
            get; set;
        }
    }

    /// <summary>Reports missing endpoints without opening a connection or invoking a deferred callback.</summary>
    private static void ValidateEndpoints(RespireOptions options, string connectionName)
    {
        if (options.Endpoints.Count == 0)
        {
            throw new InvalidOperationException($"No endpoints are configured for Respire connection '{connectionName}'. " +
                $"Set ConnectionStrings:{connectionName}, Aspire:Respire:Options:Endpoints, or configureOptions.");
        }
    }
}
