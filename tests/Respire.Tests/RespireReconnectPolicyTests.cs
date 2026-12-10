using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests;

public class RespireReconnectPolicyTests
{
    [Test]
    public async Task DelayGrowsExponentiallyUpToTheMaximum()
    {
        var policy = new RespireReconnectPolicy
        {
            InitialDelay = TimeSpan.FromMilliseconds(100),
            BackoffMultiplier = 3,
            MaxDelay = TimeSpan.FromSeconds(1),
            JitterRatio = 0,
        };

        await Assert.That(policy.GetDelay(1, 0.5)).IsEqualTo(TimeSpan.FromMilliseconds(100));
        await Assert.That(policy.GetDelay(2, 0.5)).IsEqualTo(TimeSpan.FromMilliseconds(300));
        await Assert.That(policy.GetDelay(3, 0.5)).IsEqualTo(TimeSpan.FromMilliseconds(900));
        await Assert.That(policy.GetDelay(4, 0.5)).IsEqualTo(TimeSpan.FromSeconds(1));
        await Assert.That(policy.GetDelay(int.MaxValue, 0.5)).IsEqualTo(TimeSpan.FromSeconds(1));
        await Assert.That(() => policy.GetDelay(0, 0.5)).ThrowsExactly<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task JitterIsSymmetricAroundTheExponentialDelayAndStaysWithinTheMaximum()
    {
        var policy = new RespireReconnectPolicy
        {
            InitialDelay = TimeSpan.FromSeconds(1),
            MaxDelay = TimeSpan.FromSeconds(10),
            JitterRatio = 0.2,
        };

        await Assert.That(policy.GetDelay(1, 0)).IsEqualTo(TimeSpan.FromMilliseconds(800));
        await Assert.That(policy.GetDelay(1, 0.25)).IsEqualTo(TimeSpan.FromMilliseconds(900));
        await Assert.That(policy.GetDelay(1, 0.5)).IsEqualTo(TimeSpan.FromSeconds(1));
        await Assert.That(policy.GetDelay(1, 1)).IsEqualTo(TimeSpan.FromMilliseconds(1200));

        var capped = policy with { InitialDelay = TimeSpan.FromSeconds(10) };
        await Assert.That(capped.GetDelay(1, 1)).IsEqualTo(TimeSpan.FromSeconds(10));
        await Assert.That(capped.GetDelay(1, 0)).IsEqualTo(TimeSpan.FromSeconds(8));

        var immediate = policy with { InitialDelay = TimeSpan.Zero };
        await Assert.That(immediate.GetDelay(5, 1)).IsEqualTo(TimeSpan.Zero);
    }

    [Test]
    public async Task ValidationAcceptsTheBoundaries()
    {
        RespireReconnectPolicy[] valid =
        [
            new(),
            new() { InitialDelay = TimeSpan.Zero, MaxDelay = TimeSpan.Zero },
            new() { InitialDelay = TimeSpan.FromDays(1), MaxDelay = TimeSpan.FromDays(1) },
            new() { BackoffMultiplier = 1 },
            new() { JitterRatio = 0 },
            new() { JitterRatio = 1 },
            new() { MaxAttempts = 1 },
        ];

        foreach (var policy in valid)
        {
            policy.Validate();
        }

        await Assert.That(valid).IsNotEmpty();
    }

    [Test]
    public async Task ValidationRejectsEachInvalidSetting()
    {
        RespireReconnectPolicy[] invalid =
        [
            new() { InitialDelay = TimeSpan.FromTicks(-1) },
            new() { InitialDelay = TimeSpan.FromSeconds(2), MaxDelay = TimeSpan.FromSeconds(1) },
            new() { MaxDelay = TimeSpan.FromDays(1) + TimeSpan.FromTicks(1) },
            new() { BackoffMultiplier = 0.999 },
            new() { BackoffMultiplier = double.NaN },
            new() { BackoffMultiplier = double.PositiveInfinity },
            new() { JitterRatio = -0.01 },
            new() { JitterRatio = 1.01 },
            new() { JitterRatio = double.NaN },
            new() { MaxAttempts = 0 },
        ];

        foreach (var policy in invalid)
        {
            await Assert.That(policy.Validate).ThrowsExactly<RespireConfigurationException>();
        }
    }

    [Test]
    public async Task ExhaustionCountsAgainstTheAttemptLimit()
    {
        var limited = new RespireReconnectPolicy { MaxAttempts = 3 };

        await Assert.That(limited.IsExhausted(2)).IsFalse();
        await Assert.That(limited.IsExhausted(3)).IsTrue();
        await Assert.That(new RespireReconnectPolicy().IsExhausted(int.MaxValue)).IsFalse();
    }
}
