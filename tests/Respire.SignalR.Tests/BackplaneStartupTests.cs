using System.Reflection;
using System.Text.RegularExpressions;
using StackExchange.Redis;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.SignalR.Tests;

[ClassDataSource<RedisTestContainer>(Shared = SharedType.PerTestSession)]
public partial class BackplaneStartupTests(RedisTestContainer fixture)
{
    [Test]
    public async Task MicrosoftHostStartsOnlyAfterItsManagerHasASubscriber()
    {
        using var gate = new SubscriberGate();
        var starting = BackplaneHost.StartAsync(fixture.ConnectionString, Guid.NewGuid().ToString("N") + ":", true, false,
            connectMicrosoft: gate.ConnectAsync);

        // The manager has stored its connection but not its subscriber: a client arriving now would fail.
        // Nothing here throws before the gate opens, so the host is always awaited and disposed below.
        var entered = await Task.WhenAny(gate.Entered, Task.Delay(TimeSpan.FromSeconds(30))) == gate.Entered;
        await Task.WhenAny(starting, Task.Delay(TimeSpan.FromMilliseconds(500)));
        var completedBeforeSubscriber = starting.IsCompleted;
        gate.Open();

        await using var host = await starting;
        await Assert.That(entered).IsTrue();
        await Assert.That(completedBeforeSubscriber).IsFalse();

        await using var peer = await host.ConnectAsync("user", false);
        await host.Manager.SendAllAsync("message", ["started"]);
        await peer.ExpectAsync("started");
    }

    [Test]
    public async Task FailedConnectionShowsWhichStepWasSlow()
    {
        var delay = TimeSpan.FromSeconds(1);
        var rejection = new IOException("Reject the subscription after a delay.");
        var observed = new TaskCompletionSource<IOException>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var host = await BackplaneHost.StartAsync(fixture.ConnectionString, Guid.NewGuid().ToString("N"), false, false,
            commandHook: new SlowFailingSubscribe(delay, rejection), wrapHub: next => async connection =>
            {
                // Observe the rejection before it faults the long-polling server's application task.
                try
                {
                    await next(connection);
                }
                catch (IOException error) when (ReferenceEquals(error, rejection))
                {
                    observed.TrySetResult(error);
                }
            });

        var error = await Assert.That(async () => await host.ConnectAsync("user", false)).ThrowsExactly<InvalidOperationException>();

        var message = error!.Message;
        var server = ServerStep().Match(message);
        await Assert.That(server.Success).IsTrue().Because(message);
        await Assert.That(int.Parse(server.Groups[1].Value)).IsGreaterThanOrEqualTo((int)delay.TotalMilliseconds - 50);
        await Assert.That(message).Contains("client handshake: took ");
        await Assert.That(message).Contains("first hub call: failed after ");
        await Assert.That(message).Contains(" pending work items");
        await Assert.That(message).Contains("PING took ");
        await Assert.That(await observed.Task.WaitAsync(TimeSpan.FromSeconds(5))).IsSameReferenceAs(rejection);
    }

    [Test]
    public async Task TimingsShowTheDelayedStep()
    {
        var timings = new StepTimings();
        await timings.RunAsync("fast", () => Task.CompletedTask);
        await timings.RunAsync("slow", () => Task.Delay(TimeSpan.FromMilliseconds(500)));
        timings.Begin("pending");

        var description = await timings.DescribeAsync(fixture.ConnectionString);

        var slow = SlowStep().Match(description);
        await Assert.That(slow.Success).IsTrue().Because(description);
        await Assert.That(int.Parse(slow.Groups[1].Value)).IsGreaterThanOrEqualTo(450);
        await Assert.That(description).Contains("fast: took ");
        await Assert.That(description).Contains("pending: unfinished after ");
    }

    [GeneratedRegex(@"server OnConnectedAsync: unfinished after (\d+) ms")]
    private static partial Regex ServerStep();

    [GeneratedRegex(@"slow: took (\d+) ms")]
    private static partial Regex SlowStep();

    private sealed class SlowFailingSubscribe(TimeSpan delay, IOException rejection) : RespireCommandHook
    {
        public override object? OnExecuting(RespireCommandContext context)
        {
            if (context.Command == "SUBSCRIBE")
            {
                Thread.Sleep(delay);
                throw rejection;
            }

            return null;
        }

        public override void OnCompleted(RespireCommandContext context, object? state, RespireCommandOutcome outcome,
            Exception? error)
        {
        }
    }

    /// <summary>Connects a multiplexer that holds its first <c>GetSubscriber</c> call until the gate opens.</summary>
    private sealed class SubscriberGate : IDisposable
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim _opened = new();

        internal Task Entered => _entered.Task;

        internal void Open() => _opened.Set();

        internal async Task<IConnectionMultiplexer> ConnectAsync(ConfigurationOptions options)
        {
            // Leave the manager's constructor, so that the gate blocks a pool thread and not host startup.
            await Task.Yield();
            var multiplexer = DispatchProxy.Create<IConnectionMultiplexer, GatedMultiplexer>();
            var gated = (GatedMultiplexer)(object)multiplexer;
            gated.Inner = await ConnectionMultiplexer.ConnectAsync(options);
            gated.BeforeGetSubscriber = Pass;
            return multiplexer;
        }

        private void Pass()
        {
            _entered.TrySetResult();

            if (!_opened.Wait(TimeSpan.FromSeconds(30)))
            {
                throw new TimeoutException("The test did not open the subscriber gate.");
            }
        }

        public void Dispose() => _opened.Dispose();
    }

    // DispatchProxy derives from this type, so it cannot be sealed or private.
    internal class GatedMultiplexer : DispatchProxy
    {
        internal IConnectionMultiplexer Inner
        {
            get; set;
        } = null!;

        internal Action BeforeGetSubscriber
        {
            get; set;
        } = null!;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod!.Name == nameof(IConnectionMultiplexer.GetSubscriber))
            {
                BeforeGetSubscriber();
            }

            return targetMethod.Invoke(Inner, BindingFlags.DoNotWrapExceptions, null, args, null);
        }
    }
}
