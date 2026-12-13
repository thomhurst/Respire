using FluentAssertions;
using TUnit.Core;

namespace Respire.IntegrationTests;

[Category(TestCategories.ProtocolIndependent)]
[ClassDataSource<Redis812Container>(Shared = SharedType.PerTestSession)]
public class SetMemberExpiryIntegrationTests(Redis812Container fixture)
{
    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task ImmediateCommandsSetReadAndRemoveMemberExpiry(int protocol)
    {
        await using var root = await RespireClient.ConnectAsync(fixture.Options(protocol));
        var client = root.WithKeyPrefix($"set-member-expiry:{Guid.NewGuid():N}:");
        var sets = (IRespireSetMemberExpiryCommands)client.Sets;

        (await sets.AddWithExpiryAsync("set", TimeSpan.FromMinutes(5), "a", "b")).Should().BeTrue();
        // MNX applies only when none of the members exist, and MXX only when all of them exist.
        (await sets.AddWithExpiryAsync("set", TimeSpan.FromMinutes(1), RespireSetWhen.NotExists, "a", "c")).Should().BeFalse();
        (await sets.AddWithExpiryAsync("set", TimeSpan.FromMinutes(1), RespireSetWhen.Exists, "a", "c")).Should().BeFalse();
        (await client.Sets.ContainsAsync("set", "c")).Should().BeFalse();
        (await sets.AddWithExpiryAsync("set", RespireExpiry.None, "c")).Should().BeTrue();

        var ttls = await sets.ExpiryAsync("set", "a", "c", "missing");
        ttls[0].TimeToLive.Should().BeGreaterThan(TimeSpan.FromMinutes(4)).And.BeLessThanOrEqualTo(TimeSpan.FromMinutes(5));
        ttls[1].Exists.Should().BeTrue();
        ttls[1].HasExpiry.Should().BeFalse();
        ttls[2].Exists.Should().BeFalse();

        (await sets.ExpireAsync("set", TimeSpan.FromMinutes(1), RespireExpireWhen.GreaterThan, "a", "c", "missing"))
            .Should().Equal(RespireSetMemberExpiryResult.ConditionNotMet, RespireSetMemberExpiryResult.ConditionNotMet,
                RespireSetMemberExpiryResult.NoSuchMember);
        (await sets.ExpireAsync("set", TimeSpan.FromMinutes(10), RespireExpireWhen.GreaterThan, "a"))
            .Should().Equal(RespireSetMemberExpiryResult.Applied);

        var at = DateTimeOffset.UtcNow.AddHours(1);
        var atSeconds = DateTimeOffset.FromUnixTimeSeconds(at.ToUnixTimeSeconds());
        (await sets.ExpireAsync("set", atSeconds, "b")).Should().Equal(RespireSetMemberExpiryResult.Applied);
        (await sets.ExpiryTimeAsync("set", "b")).Single().GetExpiresAt().Should().Be(atSeconds);
        (await sets.ExpiryTimeAsync("set", RespireExpiryTimePrecision.Seconds, "b", "c")).Select(r => r.UnixTimeSeconds)
            .Should().Equal(atSeconds.ToUnixTimeSeconds(), null);

        (await sets.AddWithExpiryAsync("set", RespireExpiry.Keep, RespireSetWhen.Exists, "a", "b")).Should().BeFalse();
        (await sets.ExpiryTimeAsync("set", "b")).Single().GetExpiresAt().Should().Be(atSeconds);

        (await sets.ExpireAsync("set", RespireExpiry.Persist, "a", "c", "missing"))
            .Should().Equal(RespireSetMemberExpiryResult.Applied, RespireSetMemberExpiryResult.NoExpiry,
                RespireSetMemberExpiryResult.NoSuchMember);
        (await sets.ExpireAsync("set", DateTimeOffset.UnixEpoch.AddSeconds(1), "b"))
            .Should().Equal(RespireSetMemberExpiryResult.Deleted);
#pragma warning disable RESP011 // Verify that only a and c remain after b expires in the three-member set.
        (await client.Sets.MembersAsync("set")).Should().BeEquivalentTo("a", "c");
#pragma warning restore RESP011

        // Redis removes a member once its own expiry passes, without touching the rest of the set.
        (await sets.AddWithExpiryAsync("set", TimeSpan.FromMilliseconds(50), "short")).Should().BeTrue();
        await WaitUntilAsync(async () => !await client.Sets.ContainsAsync("set", "short"));
    }

    [Test]
    [Arguments("batch")]
    [Arguments("transaction")]
    public async Task DeferredCommandsMatchImmediateResults(string mode)
    {
        await using var root = await RespireClient.ConnectAsync(fixture.Options(3));
        var client = root.WithKeyPrefix($"set-member-expiry:{Guid.NewGuid():N}:");
        using var batch = mode == "batch" ? client.CreateBatch() : null;
        await using var transaction = mode == "transaction" ? client.CreateTransaction() : null;
        IRespireCommandQueue queue = transaction ?? (IRespireCommandQueue)batch!;
        var added = ((IRespireBatchSetMemberExpiryCommands)queue.Sets).AddWithExpiry("set", TimeSpan.FromMinutes(5), "a", "b");
        var conditional = ((IRespireBatchSetMemberExpiryCommands)queue.Sets).AddWithExpiry("set", RespireExpiry.Keep, RespireSetWhen.NotExists, "a");
        var expired = ((IRespireBatchSetMemberExpiryCommands)queue.Sets).Expire("set", TimeSpan.FromMinutes(1), RespireExpireWhen.LessThan, "a", "missing");
        var ttl = ((IRespireBatchSetMemberExpiryCommands)queue.Sets).Expiry("set", "a", "b");
        var persisted = ((IRespireBatchSetMemberExpiryCommands)queue.Sets).Expire("set", RespireExpiry.Persist, "b");
        var time = ((IRespireBatchSetMemberExpiryCommands)queue.Sets).ExpiryTime("set", RespireExpiryTimePrecision.Seconds, "a", "b");

        if (transaction is not null)
        {
            await transaction.CommitAsync();
        }
        else
        {
            await batch!.ExecuteAsync();
        }

        added.Result.Should().BeTrue();
        conditional.Result.Should().BeFalse();
        expired.Result.Should().Equal(RespireSetMemberExpiryResult.Applied, RespireSetMemberExpiryResult.NoSuchMember);
        ttl.Result[0].TimeToLive.Should().BeLessThanOrEqualTo(TimeSpan.FromMinutes(1));
        ttl.Result[1].TimeToLive.Should().BeGreaterThan(TimeSpan.FromMinutes(1));
        persisted.Result.Should().Equal(RespireSetMemberExpiryResult.Applied);
        time.Result[0].HasExpiry.Should().BeTrue();
        time.Result[1].HasExpiry.Should().BeFalse();
    }

    [Test]
    public async Task WrongTypeKeysFail()
    {
        await using var root = await RespireClient.ConnectAsync(fixture.Options(3));
        var client = root.WithKeyPrefix($"set-member-expiry:{Guid.NewGuid():N}:");
        await client.SetAsync("text", "value");
        Func<Task> add = async () => await ((IRespireSetMemberExpiryCommands)client.Sets).AddWithExpiryAsync("text", TimeSpan.FromMinutes(1), "a");
        Func<Task> read = async () => await ((IRespireSetMemberExpiryCommands)client.Sets).ExpiryAsync("text", "a");
        await add.Should().ThrowAsync<RespireServerException>();
        await read.Should().ThrowAsync<RespireServerException>();
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);

        while (!await condition())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException("The set member did not expire.");
            }

            await Task.Delay(20);
        }
    }
}
