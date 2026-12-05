using System.Net;
using Microsoft.AspNetCore.Connections;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Configuration;

namespace Respire.Orleans.Acceptance.Tests;

internal sealed class SiloListeners(IConnectionListenerFactory transport) : IConnectionListenerFactory, IAsyncDisposable
{
    private readonly Dictionary<EndPoint, IConnectionListener> _reserved = [];
    private IPEndPoint? _silo;
    private IPEndPoint? _gateway;

    public static void Register(IServiceCollection services)
    {
        // Orleans registers the same TCP transport under private silo and gateway keys.
        var registrations = services.Where(service => service.IsKeyedService
            && service.ServiceType == typeof(IConnectionListenerFactory)).ToArray();
        var transport = registrations.First();
        services.AddSingleton(provider => new SiloListeners(
            (IConnectionListenerFactory)transport.KeyedImplementationFactory!(provider, transport.ServiceKey)));

        foreach (var registration in registrations)
        {
            services.AddKeyedSingleton<IConnectionListenerFactory>(registration.ServiceKey,
                (provider, _) => provider.GetRequiredService<SiloListeners>());
        }

        services.AddOptions<EndpointOptions>().Configure<SiloListeners>((options, listeners) => listeners.Configure(options));
    }

    private void Configure(EndpointOptions options)
    {
        lock (_reserved)
        {
            _silo ??= BindLoopback();
            _gateway ??= BindLoopback();
            options.AdvertisedIPAddress = IPAddress.Loopback;
            options.SiloPort = _silo.Port;
            options.GatewayPort = _gateway.Port;
        }
    }

    private IPEndPoint BindLoopback()
    {
        // Orleans' TCP factory binds synchronously. Keep the actual listener until Orleans claims it.
        var listener = transport.BindAsync(new IPEndPoint(IPAddress.Loopback, 0)).AsTask().GetAwaiter().GetResult();
        _reserved.Add(listener.EndPoint, listener);
        return (IPEndPoint)listener.EndPoint;
    }

    public ValueTask<IConnectionListener> BindAsync(EndPoint endpoint, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        lock (_reserved)
        {
            if (_reserved.Remove(endpoint, out var listener))
            {
                return ValueTask.FromResult(listener);
            }
        }

        throw new InvalidOperationException($"No reserved Orleans listener for {endpoint}.");
    }

    public async ValueTask DisposeAsync()
    {
        // After startup Orleans owns both listeners. Release any it did not claim if startup failed.
        IConnectionListener[] remaining;

        lock (_reserved)
        {
            remaining = [.. _reserved.Values];
            _reserved.Clear();
        }

        foreach (var listener in remaining)
        {
            await listener.DisposeAsync();
        }
    }
}
