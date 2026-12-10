using FluentAssertions;
using TUnit.Core;

namespace Respire.IntegrationTests;

[ClassDataSource<RedisTestContainer>(Shared = SharedType.PerTestSession)]
public class GetWithTimeToLiveIntegrationTests(RedisTestContainer fixture)
{
    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task GetWithTimeToLive_ReportsMissingPersistentAndExpiringKeys(int protocol)
    {
        await using var root = await ConnectAsync(protocol);
        // The prefix proves the script receives the mapped key.
        var client = root.WithKeyPrefix($"{Guid.NewGuid():N}:");
        await client.SetAsync("persistent", "stored");
        await client.SetAsync("expiring", "leased", RespireExpiry.In(TimeSpan.FromSeconds(30)));

        var missing = await client.Strings.GetWithTimeToLiveAsync("missing");
        var persistent = await client.Strings.GetWithTimeToLiveAsync("persistent");
        var expiring = await client.Strings.GetWithTimeToLiveAsync("expiring");

        missing.Found.Should().BeFalse();
        missing.Value.Should().BeNull();
        missing.Ttl.Exists.Should().BeFalse();
        persistent.Should().Be(new RespireValueWithTtl<string>("stored", persistent.Ttl));
        persistent.Ttl.Exists.Should().BeTrue();
        persistent.Ttl.HasExpiry.Should().BeFalse();
        expiring.Value.Should().Be("leased");
        expiring.Ttl.TimeToLive.Should().BeGreaterThan(TimeSpan.Zero).And.BeLessThanOrEqualTo(TimeSpan.FromSeconds(30));
    }

    [Test]
    public async Task GetWithTimeToLive_DeserializesTypedValues()
    {
        await using var root = await ConnectAsync(protocol: 3);
        var client = root.WithKeyPrefix($"{Guid.NewGuid():N}:");
        await client.SetAsync("counter", 42, RespireExpiry.In(TimeSpan.FromMinutes(1)));

        var (value, ttl) = await client.Strings.GetWithTimeToLiveAsync<int>("counter");
        var missing = await client.Strings.GetWithTimeToLiveAsync<int>("missing");

        value.Should().Be(42);
        ttl.HasExpiry.Should().BeTrue();
        missing.Found.Should().BeFalse();
        missing.Value.Should().Be(0);
    }

    [Test]
    public async Task GetWithTimeToLive_PropagatesWrongTypeErrors()
    {
        await using var root = await ConnectAsync(protocol: 3);
        var client = root.WithKeyPrefix($"{Guid.NewGuid():N}:");
        await client.Hashes.SetAsync("hash", "field", "value");

        var read = async () => await client.Strings.GetWithTimeToLiveAsync("hash");

        (await read.Should().ThrowAsync<RespireServerException>()).Which.Message.Should().Contain("WRONGTYPE");
    }

    [Test]
    [Arguments(2)]
    [Arguments(3)]
    public async Task GetWithTimeToLive_QueuesInBatchesAndTransactions(int protocol)
    {
        await using var root = await ConnectAsync(protocol);
        var client = root.WithKeyPrefix($"{Guid.NewGuid():N}:");
        await client.SetAsync("string", "value", RespireExpiry.In(TimeSpan.FromMinutes(1)));
        await client.SetAsync("number", 7);

        using var batch = client.CreateBatch();
        var batchString = batch.Strings.GetWithTimeToLive("string");
        var batchNumber = batch.Strings.GetWithTimeToLive<int>("number");
        var batchMissing = batch.Strings.GetWithTimeToLive("missing");
        await batch.ExecuteAsync();

        var transaction = client.CreateTransaction();
        var transactionString = transaction.Strings.GetWithTimeToLive("string");
        var transactionMissing = transaction.Strings.GetWithTimeToLive<int>("missing");
        await transaction.CommitAsync();

        batchString.Result.Value.Should().Be("value");
        batchString.Result.Ttl.HasExpiry.Should().BeTrue();
        batchNumber.Result.Value.Should().Be(7);
        batchNumber.Result.Ttl.Exists.Should().BeTrue();
        batchNumber.Result.Ttl.HasExpiry.Should().BeFalse();
        batchMissing.Result.Found.Should().BeFalse();
        transactionString.Result.Value.Should().Be("value");
        transactionString.Result.Ttl.HasExpiry.Should().BeTrue();
        transactionMissing.Result.Found.Should().BeFalse();
    }

    private Task<RespireClient> ConnectAsync(int protocol)
        => RespireClient.ConnectAsync(
            RespireOptions.Parse(fixture.ConnectionString) with { Protocol = (RespireProtocol)protocol }).AsTask();
}
