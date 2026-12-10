using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Respire.DependencyInjection;

/// <summary>Dependency-injection registrations for Respire failover groups.</summary>
public static class RespireFailoverGroupServiceCollectionExtensions
{
    /// <summary>
    /// Registers a singleton <see cref="RespireFailoverGroup"/> from configuration and exposes its
    /// <see cref="RespireFailoverGroup.Client"/> as the default <see cref="IRespireClient"/>.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">
    /// The group section: <c>ProbeInterval</c>, <c>ProbeTimeout</c>, <c>FailureThreshold</c>, <c>CircuitOpenDuration</c>,
    /// <c>FailbackGracePeriod</c> and <c>RetryPolicy</c>, plus a <c>Candidates</c> array. Each candidate takes a
    /// <c>Priority</c>, an optional <c>ConnectionString</c>, and any client option key, which overrides the connection string.
    /// </param>
    /// <param name="configureCandidate">
    /// Runs for each candidate after binding and can supply serializers, credentials, and logging.
    /// </param>
    /// <remarks>
    /// Settings are validated at host startup. The group is created with
    /// <see cref="RespireFailoverGroup.Create(IEnumerable{RespireFailoverCandidate}, RespireFailoverGroupOptions?)"/>,
    /// so resolving it never waits for Redis; when the host starts, it is resolved in the background so health
    /// probes begin before the first command. Set <see cref="RespireStartupOptions.ConnectOnStart"/> to
    /// <see langword="false"/> to create it on first use instead. Candidates without a logger factory use the container's.
    /// </remarks>
    public static IServiceCollection AddRespireFailoverGroup(this IServiceCollection services,
        IConfigurationSection configuration,
        Func<IServiceProvider, RespireOptions, RespireOptions>? configureCandidate = null)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        return AddConfiguredGroup(services, serviceKey: null, configuration, configureCandidate);
    }

    /// <summary>
    /// Registers a keyed singleton <see cref="RespireFailoverGroup"/> from configuration and exposes its
    /// <see cref="RespireFailoverGroup.Client"/> as a keyed <see cref="IRespireClient"/> with the same key.
    /// </summary>
    /// <remarks>
    /// The configuration shape and startup behavior match
    /// <see cref="AddRespireFailoverGroup(IServiceCollection, IConfigurationSection, Func{IServiceProvider, RespireOptions, RespireOptions}?)"/>.
    /// Configure the keyed group's <see cref="RespireStartupOptions"/> with the service key as the options name.
    /// </remarks>
    public static IServiceCollection AddKeyedRespireFailoverGroup(this IServiceCollection services, string serviceKey,
        IConfigurationSection configuration,
        Func<IServiceProvider, RespireOptions, RespireOptions>? configureCandidate = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceKey);
        ArgumentNullException.ThrowIfNull(configuration);
        return AddConfiguredGroup(services, serviceKey, configuration, configureCandidate);
    }

    /// <summary>
    /// Registers a singleton <see cref="RespireFailoverGroup"/> from candidates resolved through the service
    /// provider, and exposes its <see cref="RespireFailoverGroup.Client"/> as the default <see cref="IRespireClient"/>.
    /// </summary>
    /// <remarks>
    /// Startup validation and connection match
    /// <see cref="AddRespireFailoverGroup(IServiceCollection, IConfigurationSection, Func{IServiceProvider, RespireOptions, RespireOptions}?)"/>.
    /// </remarks>
    public static IServiceCollection AddRespireFailoverGroup(this IServiceCollection services,
        Func<IServiceProvider, IEnumerable<RespireFailoverCandidate>> candidates,
        RespireFailoverGroupOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        return AddGroup(services, serviceKey: null, provider => (candidates(provider), options));
    }

    /// <summary>
    /// Registers a keyed singleton <see cref="RespireFailoverGroup"/> from candidates resolved through the service
    /// provider, and exposes its <see cref="RespireFailoverGroup.Client"/> as a keyed <see cref="IRespireClient"/>.
    /// </summary>
    public static IServiceCollection AddKeyedRespireFailoverGroup(this IServiceCollection services, string serviceKey,
        Func<IServiceProvider, IEnumerable<RespireFailoverCandidate>> candidates,
        RespireFailoverGroupOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceKey);
        ArgumentNullException.ThrowIfNull(candidates);
        return AddGroup(services, serviceKey, provider => (candidates(provider), options));
    }

    private static IServiceCollection AddConfiguredGroup(IServiceCollection services, string? serviceKey,
        IConfigurationSection configuration, Func<IServiceProvider, RespireOptions, RespireOptions>? configureCandidate)
    {
        var name = serviceKey ?? Options.DefaultName;

        return AddGroup(services, serviceKey, provider =>
        {
            (List<RespireFailoverCandidate> Candidates, RespireFailoverGroupOptions Options) bound;

            try
            {
                bound = RespireConfiguration.ApplyFailoverGroup(configuration);
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or FormatException
                or OverflowException or RespireConfigurationException)
            {
                throw new OptionsValidationException(name, typeof(RespireFailoverGroupSettings),
                    [$"Invalid Respire failover group configuration in '{configuration.Path}': {exception.Message}"]);
            }

            if (configureCandidate is not null)
            {
                bound.Candidates = bound.Candidates
                    .Select(candidate => candidate with
                    {
                        Options = configureCandidate(provider, candidate.Options)
                            ?? throw new InvalidOperationException("The Respire candidate options callback returned null."),
                    })
                    .ToList();
            }

            return bound;
        }, configuration.Path);
    }

    private static IServiceCollection AddGroup(IServiceCollection services, string? serviceKey,
        Func<IServiceProvider, (IEnumerable<RespireFailoverCandidate> Candidates, RespireFailoverGroupOptions? Options)> resolve,
        string? configurationPath = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        RespireServiceCollectionExtensions.ThrowIfRegistered(services, serviceKey);
        var name = serviceKey ?? Options.DefaultName;

        services.AddOptions<RespireFailoverGroupSettings>(name)
            .Configure<IServiceProvider>((settings, provider) =>
            {
                var (candidates, options) = resolve(provider);
                ArgumentNullException.ThrowIfNull(candidates);
                settings.Candidates = candidates
                    .Select(candidate => candidate is null ? null! : candidate with
                    {
                        Options = RespireServiceCollectionExtensions.Resolve(provider, _ => candidate.Options),
                    })
                    .ToList();
                settings.Options = options;
                settings.ConfigurationPath = configurationPath;
            })
            .ValidateOnStart();
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IValidateOptions<RespireFailoverGroupSettings>, RespireFailoverGroupSettingsValidator>());

        if (serviceKey is null)
        {
            services.AddSingleton(provider => Create(provider, name));
            services.AddSingleton<IRespireClient>(provider => provider.GetRequiredService<RespireFailoverGroup>().Client);
        }
        else
        {
            services.AddKeyedSingleton(serviceKey, (provider, _) => Create(provider, name));
            services.AddKeyedSingleton<IRespireClient>(serviceKey,
                (provider, key) => provider.GetRequiredKeyedService<RespireFailoverGroup>(key).Client);
        }

        services.AddOptions();
        services.AddSingleton(new RespireClientRegistration(serviceKey, IsFailoverGroup: true));
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHostedService, RespireStartupConnector>());
        return services;
    }

    private static RespireFailoverGroup Create(IServiceProvider provider, string name)
    {
        var settings = provider.GetRequiredService<IOptionsMonitor<RespireFailoverGroupSettings>>().Get(name);
        return RespireFailoverGroup.Create(settings.Candidates, settings.Options);
    }
}

/// <summary>Bound candidates and group settings for one registered failover group.</summary>
internal sealed class RespireFailoverGroupSettings
{
    public IReadOnlyList<RespireFailoverCandidate> Candidates
    {
        get; set;
    } = [];

    public RespireFailoverGroupOptions? Options
    {
        get; set;
    }

    /// <summary>The bound configuration section, or null for groups registered from code.</summary>
    public string? ConfigurationPath
    {
        get; set;
    }
}

// Reuses the group's own construction rules so a bad configuration fails host startup, not the first command.
internal sealed class RespireFailoverGroupSettingsValidator : IValidateOptions<RespireFailoverGroupSettings>
{
    public ValidateOptionsResult Validate(string? name, RespireFailoverGroupSettings options)
    {
        try
        {
            RespireFailoverGroup.Validate(options.Candidates, options.Options);
            return ValidateOptionsResult.Success;
        }
        catch (Exception exception) when (exception is RespireConfigurationException or ArgumentException)
        {
            return ValidateOptionsResult.Fail(options.ConfigurationPath is null
                ? exception.Message
                : $"Invalid Respire failover group configuration in '{options.ConfigurationPath}': {exception.Message}");
        }
    }
}
