using System.Diagnostics;
using Respire.Networking;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

public class ReusableDelayTests
{
    [Test]
    public async Task EachWaitCompletesAfterItsDelay()
    {
        using var cancellation = new CancellationTokenSource();
        using var delay = new ReusableDelay(cancellation.Token);

        for (var i = 0; i < 3; i++)
        {
            var started = Stopwatch.GetTimestamp();
            await delay.WaitAsync(20).AsTask().WaitAsync(TimeSpan.FromSeconds(5));
            // Timer resolution can end a wait slightly early on some platforms.
            await Assert.That(Stopwatch.GetElapsedTime(started)).IsGreaterThanOrEqualTo(TimeSpan.FromMilliseconds(10));
        }
    }

    [Test]
    public async Task CancellationEndsAPendingWaitWithoutThrowing()
    {
        using var cancellation = new CancellationTokenSource();
        using var delay = new ReusableDelay(cancellation.Token);
        var wait = delay.WaitAsync(TimeSpan.FromHours(1).Ticks / TimeSpan.TicksPerMillisecond).AsTask();

        await Assert.That(wait.IsCompleted).IsFalse();
        cancellation.Cancel();

        await wait.WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(wait.IsCompletedSuccessfully).IsTrue();
    }

    [Test]
    public async Task WaitAfterCancellationCompletesImmediately()
    {
        using var cancellation = new CancellationTokenSource();
        using var delay = new ReusableDelay(cancellation.Token);
        cancellation.Cancel();

        var wait = delay.WaitAsync(TimeSpan.FromHours(1).Ticks / TimeSpan.TicksPerMillisecond);

        await Assert.That(wait.IsCompletedSuccessfully).IsTrue();
    }
}
