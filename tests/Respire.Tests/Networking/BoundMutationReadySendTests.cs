using Respire.Commands;
using Respire.Protocol;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

public class BoundMutationReadySendTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ACommandThatAlreadyCarriesAFenceIsSentOnce(bool circuitEnabled)
    {
        await using var server = new FakeRespServer(4, FakeRespServer.OkReply)
        {
            ReplyOverride = (_, command) => command == "HELLO 3" ? "%1\r\n+proto\r\n:3\r\n"u8.ToArray() : null,
        };
#pragma warning disable RESP010 // Each scenario owns its client because the options differ.
        await using var client = await RespireClient.ConnectAsync(new RespireOptions
        {
            Protocol = RespireProtocol.Resp3,
            Connections = 1,
            ClientSideCache = new(),
            CircuitBreaker = circuitEnabled ? new() : null,
            Endpoints = [new("127.0.0.1", server.Port)],
        });
#pragma warning restore RESP010
        // The client adds its own fence to a cached mutation, so this command is bound twice.
        var bound = new MutationCommand<Cmd2>(new Cmd2(Verbs.Set, "key", "value"), default);

        var reply = await client.StringAsync("SET", in bound, CancellationToken.None);

        await Assert.That(reply).IsEqualTo("OK");
        await Assert.That(server.ReceivedCommands.Count(command => command == "SET key value")).IsEqualTo(1);
    }
}
