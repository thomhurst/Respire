using StackExchange.Redis;
using TUnit.Core;
using Assert = Xunit.Assert;

#pragma warning disable SER308 // These tests exercise the required synchronous interface.

namespace Respire.StackExchangeCompat.Tests;

public class TryWaitTests
{
    public enum Waiter
    {
        Database,
        Server,
        Subscriber,
    }

    [Test]
    [Arguments(Waiter.Database)]
    [Arguments(Waiter.Server)]
    [Arguments(Waiter.Subscriber)]
    public async Task ReturnsTrueWhenTaskCompletes(Waiter waiter)
    {
        await using var connection = Create(TimeSpan.FromSeconds(30));
        var target = Select(connection, waiter);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = Task.Run(() => target.TryWait(completion.Task));
        completion.SetResult();

        Assert.True(await waiting.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(target.TryWait(Task.CompletedTask));
    }

    [Test]
    [Arguments(Waiter.Database)]
    [Arguments(Waiter.Server)]
    [Arguments(Waiter.Subscriber)]
    public async Task ReturnsFalseWhenTaskIsStillRunningAfterCommandTimeout(Waiter waiter)
    {
        await using var connection = Create(TimeSpan.FromMilliseconds(50));
        var target = Select(connection, waiter);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        Assert.False(target.TryWait(completion.Task));
        Assert.False(completion.Task.IsCompleted);
    }

    [Test]
    [Arguments(Waiter.Database)]
    [Arguments(Waiter.Server)]
    [Arguments(Waiter.Subscriber)]
    public async Task ThrowsWhenTaskFailedWithTimeoutException(Waiter waiter)
    {
        await using var connection = Create(TimeSpan.FromSeconds(30));
        var target = Select(connection, waiter);
        var failure = new TimeoutException("The operation itself timed out.");

        var error = Assert.Throws<TimeoutException>(() => target.TryWait(Task.FromException(failure)));

        Assert.Same(failure, error);
    }

    // The adapter connects on the first command, and these tests send none.
    private static RespireConnectionMultiplexer Create(TimeSpan commandTimeout)
        => RespireConnectionMultiplexer.Create(RespireOptions.Parse("127.0.0.1:1") with { CommandTimeout = commandTimeout });

    private static IRedisAsync Select(RespireConnectionMultiplexer connection, Waiter waiter) => waiter switch
    {
        Waiter.Database => connection.GetDatabase(),
        Waiter.Server => connection.GetServer("127.0.0.1", 1),
        Waiter.Subscriber => connection.GetSubscriber(),
        _ => throw new ArgumentOutOfRangeException(nameof(waiter)),
    };
}
