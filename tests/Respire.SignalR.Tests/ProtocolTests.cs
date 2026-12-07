using System.Buffers;
using System.Reflection;
using MessagePack;
using MessagePack.SignalR;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Internal;
using Microsoft.AspNetCore.SignalR.Protocol;
using Microsoft.Extensions.DependencyInjection;
using Respire.SignalR.Internal;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.SignalR.Tests;

public class ProtocolTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task InvocationEnvelopeMatchesMicrosoftBytes(bool result)
    {
        await using var services = new ServiceCollection().AddLogging().AddSignalR().AddMessagePackProtocol()
            .Services.BuildServiceProvider();
        var resolver = services.GetRequiredService<IHubProtocolResolver>();
        var serializer = new DefaultHubMessageSerializer(resolver, null, null);
        var ours = new RedisProtocol(serializer);
        // Test-only reflection checks the published Microsoft implementation, not a second local codec.
        var assembly = MicrosoftBackplane.Assembly;
        var serializerType = assembly.GetType("Microsoft.AspNetCore.SignalR.Internal.DefaultHubMessageSerializer", true)!;
        var microsoftSerializer = Activator.CreateInstance(serializerType, resolver,
            resolver.AllProtocols.Select(protocol => protocol.Name).ToList(), null)!;
        var protocolType = assembly.GetType("Microsoft.AspNetCore.SignalR.StackExchangeRedis.Internal.RedisProtocol", true)!;
        var microsoft = Activator.CreateInstance(protocolType, microsoftSerializer)!;
        var args = new object?[] { "event", new object?[] { "é", 42 }, result ? "invocation" : null,
            new[] { "excluded" }, result ? "return" : null };
        var expected = (byte[])protocolType.GetMethod("WriteInvocation")!.Invoke(microsoft, args)!;
        var actual = ours.WriteInvocation("event", ["é", 42], result ? "invocation" : null,
            ["excluded"], result ? "return" : null);
        await Assert.That(actual.SequenceEqual(expected)).IsTrue();
        var decoded = RedisProtocol.ReadInvocation(expected);
        await Assert.That(decoded.InvocationId).IsEqualTo(result ? "invocation" : null);
        await Assert.That(decoded.ExcludedConnectionIds!.Single()).IsEqualTo("excluded");
    }

    [Test]
    public async Task HeartbeatExtensionIsIgnoredByMicrosoftReader()
    {
        await using var services = new ServiceCollection().AddLogging().AddSignalR().AddMessagePackProtocol()
            .Services.BuildServiceProvider();
        var serializer = new DefaultHubMessageSerializer(services.GetRequiredService<IHubProtocolResolver>(), null, null);
        var bytes = new RedisProtocol(serializer).WriteInvocation("answer", [], "id", returnChannel: "return", requestHeartbeat: true);
        var decoded = RedisProtocol.ReadInvocation(bytes);
        await Assert.That(decoded.RequestHeartbeat).IsTrue();
        await Assert.That(decoded.InvocationId).IsEqualTo("id");
        var protocolType = MicrosoftBackplane.Assembly
            .GetType("Microsoft.AspNetCore.SignalR.StackExchangeRedis.Internal.RedisProtocol", true)!;
        var microsoft = protocolType.GetMethod("ReadInvocation")!.Invoke(null, [new ReadOnlyMemory<byte>(bytes)])!;
        await Assert.That(microsoft.GetType().GetProperty("InvocationId")!.GetValue(microsoft)).IsEqualTo("id");
        await Assert.That(microsoft.GetType().GetProperty("ReturnChannel")!.GetValue(microsoft)).IsEqualTo("return");
        await Assert.That(RedisProtocol.ReadHeartbeat(RedisProtocol.WriteHeartbeat("id"))).IsEqualTo("id");
    }

    [Test]
    public async Task UserExclusionIsRejectedByMicrosoftReader()
    {
        await using var services = new ServiceCollection().AddLogging().AddSignalR().AddMessagePackProtocol()
            .Services.BuildServiceProvider();
        var serializer = new DefaultHubMessageSerializer(services.GetRequiredService<IHubProtocolResolver>(), null, null);
        var bytes = new RedisProtocol(serializer).WriteInvocation("event", [], excludedConnectionIds: ["connection"],
            excludedUserIds: ["alice", "bob", "alice"]);
        var decoded = RedisProtocol.ReadInvocation(bytes);
        await Assert.That(decoded.ExcludedConnectionIds!.Single()).IsEqualTo("connection");
        await Assert.That(decoded.ExcludedUserIds!.Order().SequenceEqual(["alice", "bob"])).IsTrue();
        await Assert.That(decoded.InvocationId).IsNull();
        await Assert.That(RedisProtocol.ReadInvocation(new RedisProtocol(serializer).WriteInvocation("event", [],
            excludedUserIds: [])).ExcludedUserIds).IsNull();
        var protocolType = MicrosoftBackplane.Assembly
            .GetType("Microsoft.AspNetCore.SignalR.StackExchangeRedis.Internal.RedisProtocol", true)!;
        // A reader that cannot apply the exclusion must drop the message rather than deliver it.
        var rejection = await Assert.That(() => protocolType.GetMethod("ReadInvocation")!.Invoke(null, [new ReadOnlyMemory<byte>(bytes)]))
            .Throws<TargetInvocationException>();
        // The exception type comes from the isolated MessagePack 3 assembly. A missing v3 member would be a load failure instead.
        await Assert.That(rejection!.InnerException!.GetType().FullName).IsEqualTo(typeof(MessagePackSerializationException).FullName);
    }

    [Test]
    public async Task ClientResultBindersRejectInvocationsAndStreamsExplicitly()
    {
        var fallback = typeof(RespireHubLifetimeManager<BackplaneTestHub>)
            .GetNestedType("FakeInvocationBinder", BindingFlags.NonPublic)!;

        if (fallback.ContainsGenericParameters)
        {
            fallback = fallback.MakeGenericType(typeof(BackplaneTestHub));
        }

        var binders = new IInvocationBinder[]
        {
            new ClientResultsManager(),
            (IInvocationBinder)fallback.GetField("Instance")!.GetValue(null)!,
        };

        foreach (var binder in binders)
        {
            var invocation = await Assert.That(() => binder.GetParameterTypes("method")).ThrowsExactly<NotSupportedException>();
            await Assert.That(invocation!.Message).Contains("hub method invocations");
            var stream = await Assert.That(() => binder.GetStreamItemType("stream")).ThrowsExactly<NotSupportedException>();
            await Assert.That(stream!.Message).Contains("streaming results");
        }
    }

    [Test]
    public async Task ChannelNamesAndControlEnvelopesMatchMicrosoft()
    {
        var channels = new RedisChannels("Hub", "server");
        await Assert.That(channels.All).IsEqualTo("Hub:all");
        await Assert.That(channels.Connection("id")).IsEqualTo("Hub:connection:id");
        await Assert.That(channels.Group("group")).IsEqualTo("Hub:group:group");
        await Assert.That(channels.User("user")).IsEqualTo("Hub:user:user");
        await Assert.That(channels.GroupManagement).IsEqualTo("Hub:internal:groups");
        await Assert.That(channels.UserGroupManagement).IsEqualTo("Hub:internal:user-groups");
        await Assert.That(channels.Ack("server")).IsEqualTo("Hub:internal:ack:server");
        await Assert.That(channels.ReturnResults).IsEqualTo("Hub:internal:return:server");
        await Assert.That(RedisProtocol.WriteAck(42).SequenceEqual(new byte[] { 0x91, 0x2a })).IsTrue();
        var group = RedisProtocol.ReadGroupCommand(RedisProtocol.WriteGroupCommand(new(42, "server", GroupAction.Add, "group", "connection")));
        await Assert.That(group.Id).IsEqualTo(42);
        await Assert.That(group.Action).IsEqualTo(GroupAction.Add);
        await Assert.That(group.Target).IsEqualTo("connection");
        var completion = RedisProtocol.ReadCompletion(RedisProtocol.WriteCompletionMessage(new byte[] { 1, 2, 3 }, "json"));
        await Assert.That(completion.CompletionMessage.ToArray().SequenceEqual(new byte[] { 1, 2, 3 })).IsTrue();
    }

    [Test]
    [Arguments(0)]
    [Arguments(1)]
    [Arguments(2)]
    [Arguments(3)]
    public async Task MalformedEnvelopeCannotAllocateFromUntrustedCounts(int shape)
    {
        var bytes = shape switch
        {
            0 => new byte[] { 0x92, 0xdd, 0x7f, 0xff, 0xff, 0xff, 0x80 },
            1 => new byte[] { 0x92, 0x90, 0xdf, 0x7f, 0xff, 0xff, 0xff },
            2 => new byte[] { 0x94, 0x90, 0x80, 0xdd, 0x7f, 0xff, 0xff, 0xff, 0xc0 },
            _ => new byte[] { 0x91, 0x00 },
        };

        if (shape < 3)
        {
            await Assert.That(() => RedisProtocol.ReadInvocation(bytes)).ThrowsExactly<MessagePackSerializationException>();
        }
        else
        {
            await Assert.That(() => RedisProtocol.ReadInvocation(bytes)).ThrowsExactly<InvalidDataException>();
        }
    }

    [Test]
    public async Task CompletionWithMissingPayloadIsRejected()
    {
        // ["json", nil]
        var bytes = new byte[] { 0x92, 0xa4, 0x6a, 0x73, 0x6f, 0x6e, 0xc0 };
        await Assert.That(() => RedisProtocol.ReadCompletion(bytes)).ThrowsExactly<MessagePackSerializationException>();
    }

    [Test]
    public async Task CompletionWithTruncatedPayloadIsRejected()
    {
        // ["json", bin8 declaring three bytes but carrying two]
        var bytes = new byte[] { 0x92, 0xa4, 0x6a, 0x73, 0x6f, 0x6e, 0xc4, 0x03, 0x01, 0x02 };
        await Assert.That(() => RedisProtocol.ReadCompletion(bytes)).ThrowsExactly<MessagePackSerializationException>();
    }
}
