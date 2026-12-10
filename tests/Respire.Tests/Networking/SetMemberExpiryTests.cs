using System.Text;
using TUnit.Core;

namespace Respire.Tests.Networking;

public class SetMemberExpiryTests
{
    private static readonly DateTimeOffset Instant = DateTimeOffset.FromUnixTimeMilliseconds(1_700_000_000_000);

    [Test]
    [Arguments("immediate")]
    [Arguments("batch")]
    [Arguments("transaction")]
    public async Task CommandsWriteRedisArgumentsAndParseTypedResults(string mode)
    {
        (string Reply, Func<IRespireSetMemberExpiryCommands, ValueTask<string>> Immediate, Func<IRespireBatchSetMemberExpiryCommands, Func<string>> Deferred, string Command, string Expected)[] cases =
        [
            (":1\r\n",
                async s => (await s.AddWithExpiryAsync("set", TimeSpan.FromSeconds(5), "a", "b")).ToString(),
                q => Result(q.AddWithExpiry("set", TimeSpan.FromSeconds(5), "a", "b")),
                "SADDEX tenant:set PX 5000 MEMBERS 2 a b", "True"),
            (":0\r\n",
                async s => (await s.AddWithExpiryAsync("set", Instant, RespireSetWhen.NotExists, "a")).ToString(),
                q => Result(q.AddWithExpiry("set", Instant, RespireSetWhen.NotExists, "a")),
                "SADDEX tenant:set MNX PXAT 1700000000000 MEMBERS 1 a", "False"),
            (":1\r\n",
                async s => (await s.AddWithExpiryAsync("set", RespireExpiry.Keep, RespireSetWhen.Exists, "a")).ToString(),
                q => Result(q.AddWithExpiry("set", RespireExpiry.Keep, RespireSetWhen.Exists, "a")),
                "SADDEX tenant:set MXX KEEPTTL MEMBERS 1 a", "True"),
            (":1\r\n",
                async s => (await s.AddWithExpiryAsync("set", RespireExpiry.None, "a")).ToString(),
                q => Result(q.AddWithExpiry("set", RespireExpiry.None, "a")),
                "SADDEX tenant:set MEMBERS 1 a", "True"),
            ("*3\r\n:1\r\n:0\r\n:-2\r\n",
                async s => Join(await s.ExpireAsync("set", TimeSpan.FromMilliseconds(1500), RespireExpireWhen.GreaterThan, "a", "b", "c")),
                q => Result(q.Expire("set", TimeSpan.FromMilliseconds(1500), RespireExpireWhen.GreaterThan, "a", "b", "c")),
                "SPEXPIRE tenant:set 1500 GT MEMBERS 3 a b c", "Applied,ConditionNotMet,NoSuchMember"),
            ("*1\r\n:2\r\n",
                async s => Join(await s.ExpireAsync("set", Instant, "a")),
                q => Result(q.Expire("set", Instant, "a")),
                "SPEXPIREAT tenant:set 1700000000000 MEMBERS 1 a", "Deleted"),
            ("*2\r\n:1\r\n:-1\r\n",
                async s => Join(await s.ExpireAsync("set", RespireExpiry.Persist, "a", "b")),
                q => Result(q.Expire("set", RespireExpiry.Persist, "a", "b")),
                "SPERSIST tenant:set MEMBERS 2 a b", "Applied,NoExpiry"),
            ("*3\r\n:1500\r\n:-1\r\n:-2\r\n",
                async s => Join(await s.ExpiryAsync("set", "a", "b", "c")),
                q => Result(q.Expiry("set", "a", "b", "c")),
                "SPTTL tenant:set MEMBERS 3 a b c", "1500,True,False"),
            ("*2\r\n:1700000000000\r\n:-1\r\n",
                async s => Join(await s.ExpiryTimeAsync("set", "a", "b")),
                q => Result(q.ExpiryTime("set", "a", "b")),
                "SPEXPIRETIME tenant:set MEMBERS 2 a b", "1700000000000,True"),
            ("*1\r\n:1700000000\r\n",
                async s => Join(await s.ExpiryTimeAsync("set", RespireExpiryTimePrecision.Seconds, "a")),
                q => Result(q.ExpiryTime("set", RespireExpiryTimePrecision.Seconds, "a")),
                "SEXPIRETIME tenant:set MEMBERS 1 a", "1700000000000"),
        ];
        await using var server = new FakeRespServer(cases.SelectMany(c => mode == "transaction"
            ? new[] { FakeRespServer.OkReply, "+QUEUED\r\n"u8.ToArray(), Encoding.ASCII.GetBytes("*1\r\n" + c.Reply) }
            : [Encoding.ASCII.GetBytes(c.Reply)]).ToArray());
        await using var root = await FakeRespServer.ConnectClientAsync(server.Port);
        var client = root.WithKeyPrefix("tenant:");

        foreach (var c in cases)
        {
            var actual = await Run(client, mode, c.Immediate, c.Deferred);
            await Assert.That(actual).IsEqualTo(c.Expected);
        }

        var received = server.ReceivedCommands.Where(c => c is not "MULTI" and not "EXEC").ToArray();
        await Assert.That(string.Join(Environment.NewLine, received))
            .IsEqualTo(string.Join(Environment.NewLine, cases.Select(c => c.Command)));
    }

    [Test]
    public async Task InvalidArgumentsNeverSendOrEnqueue()
    {
        await using var server = new FakeRespServer();
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);
        using var batch = client.CreateBatch();
        await using var transaction = client.CreateTransaction();
        var sets = (IRespireSetMemberExpiryCommands)client.Sets;
        await Assert.That(async () => await sets.AddWithExpiryAsync("set", TimeSpan.FromSeconds(1), [])).Throws<ArgumentException>();
        await Assert.That(async () => await sets.AddWithExpiryAsync("set", RespireExpiry.Persist, "a")).Throws<ArgumentException>();
        await Assert.That(async () => await sets.AddWithExpiryAsync("set", TimeSpan.FromSeconds(1), (RespireSetWhen)99, "a"))
            .Throws<ArgumentOutOfRangeException>();
        await Assert.That(async () => await sets.ExpireAsync("set", TimeSpan.FromSeconds(1), [])).Throws<ArgumentException>();
        await Assert.That(async () => await sets.ExpireAsync("set", RespireExpiry.Keep, "a")).Throws<ArgumentException>();
        await Assert.That(async () => await sets.ExpireAsync("set", RespireExpiry.Persist, RespireExpireWhen.NotExists, "a"))
            .Throws<ArgumentException>();
        await Assert.That(async () => await sets.ExpiryAsync("set", [])).Throws<ArgumentException>();
        await Assert.That(async () => await sets.ExpiryTimeAsync("set", (RespireExpiryTimePrecision)99, "a"))
            .Throws<ArgumentOutOfRangeException>();

        foreach (var queue in new IRespireCommandQueue[] { batch, transaction })
        {
            var queued = (IRespireBatchSetMemberExpiryCommands)queue.Sets;
            await Assert.That(() => queued.AddWithExpiry("set", TimeSpan.FromSeconds(1), [])).Throws<ArgumentException>();
            await Assert.That(() => queued.AddWithExpiry("set", RespireExpiry.Persist, "a")).Throws<ArgumentException>();
            await Assert.That(() => queued.Expire("set", RespireExpiry.Keep, "a")).Throws<ArgumentException>();
            await Assert.That(() => queued.Expire("set", RespireExpiry.Persist, RespireExpireWhen.LessThan, "a"))
                .Throws<ArgumentException>();
            await Assert.That(() => queued.Expiry("set", [])).Throws<ArgumentException>();
            await Assert.That(() => queued.ExpiryTime("set", [])).Throws<ArgumentException>();
        }

        await Assert.That(batch.Count).IsEqualTo(0);
        await Assert.That(transaction.Count).IsEqualTo(0);
        await Assert.That(server.CommandsSeen).IsEqualTo(0);
    }

    [Test]
    public async Task BuiltInFacetsExposeTheMemberExpiryCapabilities()
    {
        await using var server = new FakeRespServer();
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);
        var view = client.WithKeyPrefix("tenant:");
        using var batch = client.CreateBatch();
        await using var transaction = client.CreateTransaction();

        await Assert.That(client.Sets is IRespireSetMemberExpiryCommands).IsTrue();
        await Assert.That(view.Sets is IRespireSetMemberExpiryCommands).IsTrue();
        await Assert.That(batch.Sets is IRespireBatchSetMemberExpiryCommands).IsTrue();
        await Assert.That(transaction.Sets is IRespireBatchSetMemberExpiryCommands).IsTrue();
    }

    [Test]
    public async Task DeferredMembersAreCopiedWhenQueued()
    {
        await using var server = new FakeRespServer("*1\r\n:1\r\n"u8.ToArray());
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);
        RespireValue[] members = ["first"];
        using var batch = client.CreateBatch();
        var pending = ((IRespireBatchSetMemberExpiryCommands)batch.Sets).Expire("set", TimeSpan.FromSeconds(1), members);
        members[0] = "changed";
        await batch.ExecuteAsync();
        await Assert.That(pending.Result.Single()).IsEqualTo(RespireSetMemberExpiryResult.Applied);
        await Assert.That(server.ReceivedCommands.Single()).IsEqualTo("SPEXPIRE set 1000 MEMBERS 1 first");
    }

    private static Func<string> Result<T>(RespirePending<T> pending) => () => pending.Result switch
    {
        RespireSetMemberExpiryResult[] results => Join(results),
        RespireTtlResult[] results => Join(results),
        RespireExpiryTimeResult[] results => Join(results),
        var value => value!.ToString()!,
    };

    private static string Join(RespireSetMemberExpiryResult[] results) => string.Join(",", results);

    private static string Join(RespireTtlResult[] results)
        => string.Join(",", results.Select(r => r.TimeToLiveMilliseconds?.ToString() ?? r.Exists.ToString()));

    private static string Join(RespireExpiryTimeResult[] results)
        => string.Join(",", results.Select(r => (r.UnixTimeMilliseconds ?? r.UnixTimeSeconds)?.ToString() ?? r.Exists.ToString()));

    private static async Task<string> Run(
        IRespireClient client, string mode,
        Func<IRespireSetMemberExpiryCommands, ValueTask<string>> immediate,
        Func<IRespireBatchSetMemberExpiryCommands, Func<string>> deferred)
    {
        if (mode == "immediate")
        {
            return await immediate((IRespireSetMemberExpiryCommands)client.Sets);
        }

        using var batch = mode == "batch" ? client.CreateBatch() : null;
        await using var transaction = mode == "transaction" ? client.CreateTransaction() : null;
        IRespireCommandQueue queue = transaction ?? (IRespireCommandQueue)batch!;
        var result = deferred((IRespireBatchSetMemberExpiryCommands)queue.Sets);

        if (transaction is not null)
        {
            await transaction.CommitAsync();
        }
        else
        {
            await batch!.ExecuteAsync();
        }

        return result();
    }
}
