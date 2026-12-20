using System.Reflection;
using System.Runtime.CompilerServices;
using Respire.Commands;
using Respire.Networking;
using Respire.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

public class TransactionCommitShapeTests
{
    private static readonly byte[] Queued = "+QUEUED\r\n"u8.ToArray();
    private static readonly byte[] Committed = "*1\r\n+OK\r\n"u8.ToArray();

    [Test]
    public async Task TransactionBlockIsCopiedOnceIntoTheWriteBuffer()
    {
        await using var server = new FakeRespServer
        {
            ReplyOverride = (_, command) => command switch
            {
                "SET k v" => Queued,
                "EXEC" => Committed,
                _ => FakeRespServer.OkReply,
            },
        };
        await using var connection = await RespireConnection.ConnectAsync("127.0.0.1", server.Port,
            new RespireConnectionOptions { Protocol = RespireProtocol.Resp2 });
        var body = "*3\r\n$3\r\nSET\r\n$1\r\nk\r\n$1\r\nv\r\n"u8.ToArray();
        var scratch = typeof(RespireConnection).GetField("_serializeScratch", BindingFlags.NonPublic | BindingFlags.Static)!;
        object? afterTransaction = null;
        object? afterCommand = null;
        string? committed = null;
        Exception? failure = null;

        // The serialization scratch is per thread, so a fresh thread starts without one.
        var worker = new Thread(() =>
        {
            try
            {
#pragma warning disable RESP009 // The scratch buffer is thread-static, so each probe must finish on this dedicated thread.
                using (var reply = connection.SendTransactionAsync(body, commandCount: 1).AsTask().GetAwaiter().GetResult())
                {
                    committed = reply.AsArray()[0].AsString();
                }

                afterTransaction = scratch.GetValue(null);
                // Control: an ordinary small command still serializes through the scratch.
                connection.SendAsync(new Cmd1(Verbs.Get, "k")).AsTask().GetAwaiter().GetResult().Dispose();
                afterCommand = scratch.GetValue(null);
#pragma warning restore RESP009
            }
            catch (Exception error)
            {
                failure = error;
            }
        });
        worker.Start();

        await Assert.That(worker.Join(TimeSpan.FromSeconds(10))).IsTrue();
        await Assert.That(failure).IsNull();
        await Assert.That(committed).IsEqualTo("OK");
        await Assert.That(afterTransaction).IsNull();
        await Assert.That(afterCommand).IsNotNull();
        await Assert.That(server.ReceivedCommands).Contains("MULTI");
        await Assert.That(server.ReceivedCommands).Contains("SET k v");
    }

    [Test]
    public async Task CommitStateMachinesCaptureNoClosure()
    {
        // A closure captured by the commit or its send loop is allocated on every commit,
        // even though the pooled builders reuse the state machines themselves.
        var closures = typeof(RespireTransactionBase)
            .GetNestedTypes(BindingFlags.NonPublic)
            .Where(type => type.Name.StartsWith("<CommitWithoutHookAsync>", StringComparison.Ordinal)
                || type.Name.StartsWith("<SendCommitAsync>", StringComparison.Ordinal))
            .Where(type => type.IsDefined(typeof(CompilerGeneratedAttribute)))
            .SelectMany(type => type.GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)
                .Where(field => !field.FieldType.IsValueType
                    && field.FieldType.IsDefined(typeof(CompilerGeneratedAttribute))
                    && field.FieldType.Name.Contains("DisplayClass", StringComparison.Ordinal))
                .Select(field => $"{type.Name}.{field.Name}: {field.FieldType.Name}"))
            .ToArray();
        var stateMachines = typeof(RespireTransactionBase)
            .GetNestedTypes(BindingFlags.NonPublic)
            .Count(type => type.Name.StartsWith("<CommitWithoutHookAsync>", StringComparison.Ordinal)
                || type.Name.StartsWith("<SendCommitAsync>", StringComparison.Ordinal));

        await Assert.That(stateMachines).IsEqualTo(2);
        await Assert.That(closures).IsEmpty();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CompletedCommitReleasesItsSharedState(bool fail)
    {
        await using var server = new RespireFakeServer();
#pragma warning disable RESP010 // This client belongs to the scenario's isolated fake server and is disposed with the test.
        await using var client = await RespireClient.ConnectAsync(server.CreateOptions());
#pragma warning restore RESP010
        using var fault = fail ? server.InjectFault("EXEC", RespireFakeFault.Disconnect(afterExecution: false)) : null;
        await using var transaction = client.CreateTransaction();
        transaction.Increment("counter");

        // A kept transaction must not keep the connection, activity or error of its finished commit.
        if (fail)
        {
            await Assert.That(async () => await transaction.CommitAsync()).Throws<RespireConnectionException>();
        }
        else
        {
            await transaction.CommitAsync();
        }

        await Assert.That(transaction.InspectForTests().CommitStateCleared).IsTrue();
    }
}
