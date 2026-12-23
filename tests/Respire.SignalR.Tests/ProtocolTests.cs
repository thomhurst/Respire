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
    public async Task PackageDoesNotReferenceMessagePack()
    {
        var references = typeof(RedisProtocol).Assembly.GetReferencedAssemblies().Select(name => name.Name);
        await Assert.That(references.Any(name => name!.StartsWith("MessagePack", StringComparison.Ordinal))).IsFalse();
    }

    // The sizes sit on each side of the points where MessagePack changes its string, binary and array headers.
    [Test]
    [Arguments(0, 0)]
    [Arguments(1, 15)]
    [Arguments(31, 16)]
    [Arguments(32, 1)]
    [Arguments(255, 1)]
    [Arguments(256, 1)]
    [Arguments(65_535, 1)]
    [Arguments(65_536, 1)]
    [Arguments(1, 65_535)]
    [Arguments(1, 65_536)]
    public async Task InvocationHeadersMatchMicrosoftAtEverySize(int length, int excludedCount)
    {
        await using var services = new ServiceCollection().AddLogging().AddSignalR().AddMessagePackProtocol()
            .Services.BuildServiceProvider();
        var resolver = services.GetRequiredService<IHubProtocolResolver>();
        var assembly = MicrosoftBackplane.Assembly;
        var serializerType = assembly.GetType("Microsoft.AspNetCore.SignalR.Internal.DefaultHubMessageSerializer", true)!;
        var microsoftSerializer = Activator.CreateInstance(serializerType, resolver,
            resolver.AllProtocols.Select(protocol => protocol.Name).ToList(), null)!;
        var microsoft = Activator.CreateInstance(MicrosoftProtocol, microsoftSerializer)!;
        var text = new string('x', length);
        var excluded = Enumerable.Repeat(text, excludedCount).ToArray();
        var expected = (byte[])MicrosoftProtocol.GetMethod("WriteInvocation")!
            .Invoke(microsoft, ["event", new object?[] { text }, text, excluded, "return"])!;
        var actual = new RedisProtocol(new DefaultHubMessageSerializer(resolver, null, null))
            .WriteInvocation("event", [text], text, excluded, "return");
        await Assert.That(actual.SequenceEqual(expected)).IsTrue();
        var decoded = RedisProtocol.ReadInvocation(expected);
        await Assert.That(decoded.InvocationId).IsEqualTo(text);
        await Assert.That(decoded.ReturnChannel).IsEqualTo("return");
        await Assert.That((decoded.ExcludedConnectionIds ?? []).SequenceEqual(excluded)).IsTrue();
    }

    [Test]
    [Arguments(0)]
    [Arguments(127)]
    [Arguments(128)]
    [Arguments(255)]
    [Arguments(256)]
    [Arguments(65_535)]
    [Arguments(65_536)]
    [Arguments(int.MaxValue)]
    [Arguments(-1)]
    [Arguments(-32)]
    [Arguments(-33)]
    [Arguments(-128)]
    [Arguments(-129)]
    [Arguments(-32_768)]
    [Arguments(-32_769)]
    [Arguments(int.MinValue)]
    public async Task AcknowledgementIdsMatchMicrosoftAtEverySize(int id)
    {
        var expected = (byte[])MicrosoftProtocol.GetMethod("WriteAck")!.Invoke(null, [id])!;
        await Assert.That(RedisProtocol.WriteAck(id).SequenceEqual(expected)).IsTrue();
        await Assert.That(RedisProtocol.ReadAck(expected)).IsEqualTo(id);
    }

    [Test]
    [Arguments("group")]
    [Arguments("é漢😀")]
    [Arguments("\ud800")]
    public async Task GroupCommandMatchesMicrosoftBytes(string group)
    {
        var assembly = MicrosoftProtocol.Assembly;
        var actionType = assembly.GetType("Microsoft.AspNetCore.SignalR.StackExchangeRedis.Internal.GroupAction", true)!;
        var commandType = assembly.GetType("Microsoft.AspNetCore.SignalR.StackExchangeRedis.Internal.RedisGroupCommand", true)!;
        var command = Activator.CreateInstance(commandType, 300, "server", Enum.ToObject(actionType, 2), group, "connection")!;
        var expected = (byte[])MicrosoftProtocol.GetMethod("WriteGroupCommand")!.Invoke(null, [command])!;
        var actual = RedisProtocol.WriteGroupCommand(new(300, "server", GroupAction.Remove, group, "connection"));
        await Assert.That(actual.SequenceEqual(expected)).IsTrue();
        var decoded = RedisProtocol.ReadGroupCommand(expected);
        await Assert.That(decoded.Action).IsEqualTo(GroupAction.Remove);
        await Assert.That(decoded.GroupName).IsEqualTo(group == "\ud800" ? "\ufffd" : group);
    }

    [Test]
    public async Task GroupMoveCarriesItsDestination()
    {
        var data = RedisProtocol.WriteGroupCommand(new(1, "s", GroupAction.Move, "g", "c", "d"));
        await Assert.That(Convert.ToHexString(data)).IsEqualTo("9601A17303A167A163A164");

        var decoded = RedisProtocol.ReadGroupCommand(data);
        await Assert.That(decoded.Action).IsEqualTo(GroupAction.Move);
        await Assert.That(decoded.GroupName).IsEqualTo("g");
        await Assert.That(decoded.Target).IsEqualTo("c");
        await Assert.That(decoded.DestinationGroupName).IsEqualTo("d");
    }

    [Test]
    public async Task GroupLeaveCarriesEveryGroupInOneCommand()
    {
        var data = RedisProtocol.WriteGroupCommand(new(1, "s", ["g", "h"], "c"));
        await Assert.That(Convert.ToHexString(data)).IsEqualTo("9501A1730492A167A168A163");

        var decoded = RedisProtocol.ReadGroupCommand(data);
        await Assert.That(decoded.Action).IsEqualTo(GroupAction.RemoveMany);
        await Assert.That(decoded.GroupNames!.SequenceEqual(["g", "h"])).IsTrue();
        await Assert.That(decoded.Target).IsEqualTo("c");
    }

    [Test]
    public async Task MemberQueriesCarryTheirNames()
    {
        var users = RedisProtocol.WriteGroupCommand(RedisGroupCommand.ListUsers(1, "s", ["g", "h"]));
        await Assert.That(Convert.ToHexString(users)).IsEqualTo("9501A1730592A167A168A0");
        var decodedUsers = RedisProtocol.ReadGroupCommand(users);
        await Assert.That(decodedUsers.Action).IsEqualTo(GroupAction.ListUsers);
        await Assert.That(decodedUsers.GroupNames!.SequenceEqual(["g", "h"])).IsTrue();

        var groups = RedisProtocol.WriteGroupCommand(RedisGroupCommand.ListGroups(1, "s", "u"));
        await Assert.That(Convert.ToHexString(groups)).IsEqualTo("9501A17306A0A175");
        var decodedGroups = RedisProtocol.ReadGroupCommand(groups);
        await Assert.That(decodedGroups.Action).IsEqualTo(GroupAction.ListGroups);
        await Assert.That(decodedGroups.Target).IsEqualTo("u");

        var answer = RedisProtocol.WriteAck(1, ["u"]);
        await Assert.That(Convert.ToHexString(answer)).IsEqualTo("920191A175");
        await Assert.That(RedisProtocol.ReadAck(answer, out var names)).IsEqualTo(1);
        await Assert.That(names!.Single()).IsEqualTo("u");
        RedisProtocol.ReadAck(RedisProtocol.WriteAck(1), out var none);
        await Assert.That(none).IsNull();
    }

    // Microsoft's backplane acknowledges any group command it can read, even one it does not apply.
    [Test]
    public async Task MicrosoftReaderRejectsGroupLeaveInsteadOfAcknowledgingIt()
    {
        var read = MicrosoftProtocol.GetMethod("ReadGroupCommand")!;
        ReadOnlyMemory<byte> known = RedisProtocol.WriteGroupCommand(new(1, "s", GroupAction.Remove, "g", "c"));
        ReadOnlyMemory<byte> leave = RedisProtocol.WriteGroupCommand(new(1, "s", ["g", "h"], "c"));

        await Assert.That(read.Invoke(null, [known])).IsNotNull();
        await Assert.That(() => read.Invoke(null, [leave])).ThrowsExactly<System.Reflection.TargetInvocationException>();
    }

    [Test]
    [Arguments("91cc05", 5)]
    [Arguments("91cd0005", 5)]
    [Arguments("91ce00000005", 5)]
    [Arguments("91cf0000000000000005", 5)]
    [Arguments("91d0fb", -5)]
    [Arguments("91d1fffb", -5)]
    [Arguments("91d2fffffffb", -5)]
    [Arguments("91d3fffffffffffffffb", -5)]
    [Arguments("dc000105", 5)]
    [Arguments("dd0000000105", 5)]
    public async Task ReaderAcceptsLongerEncodings(string hex, int expected)
        => await Assert.That(RedisProtocol.ReadAck(Convert.FromHexString(hex))).IsEqualTo(expected);

    [Test]
    [Arguments("92dd7fffffff80")] // Excluded connection count
    [Arguments("92ddffffffff80")]
    [Arguments("9290df7fffffff")] // Hub protocol count
    [Arguments("9290dfffffffff")]
    [Arguments("929081a16ac67fffffff")] // Hub message length
    [Arguments("929081a16ac6ffffffff")]
    [Arguments("929081a16ac0")] // Nil hub message
    [Arguments("9291dbffffffff80")] // Excluded connection ID length
    [Arguments("9291c080")] // Nil excluded connection ID
    [Arguments("949080dd7fffffffc0")] // Excluded user count
    [Arguments("95908080a161a162")] // Map instead of an invocation ID
    [Arguments("959080a161a16201")] // Integer instead of a boolean
    [Arguments("9100")]
    [Arguments("80")]
    [Arguments("ddffffffff")]
    [Arguments("")]
    public async Task MalformedInvocationIsRejected(string hex)
        => await Assert.That(() => RedisProtocol.ReadInvocation(Convert.FromHexString(hex))).ThrowsExactly<InvalidDataException>();

    [Test]
    [Arguments("91ce80000000")]
    [Arguments("91cfffffffffffffffff")]
    [Arguments("91d3ffffffff7fffffff")]
    [Arguments("91a131")]
    public async Task AcknowledgementIdOutsideInt32IsRejected(string hex)
        => await Assert.That(() => RedisProtocol.ReadAck(Convert.FromHexString(hex))).ThrowsExactly<InvalidDataException>();

    [Test]
    [Arguments("9501a17300a167a163")]
    [Arguments("9501a173cd0101a167a163")] // 257 must not wrap to Add
    [Arguments("9601a17307a167a163a164")]
    [Arguments("9501a17305a167a0")] // Listing users without an array of names
    [Arguments("9501a17304a167a163")] // Leaving several groups without an array of names
    [Arguments("9501a17303a167a163")] // Move without a destination group
    public async Task UnknownGroupActionIsRejected(string hex)
        => await Assert.That(() => RedisProtocol.ReadGroupCommand(Convert.FromHexString(hex))).ThrowsExactly<InvalidDataException>();

    [Test]
    public async Task EveryTruncatedEnvelopeIsRejected()
    {
        await using var services = new ServiceCollection().AddLogging().AddSignalR().AddMessagePackProtocol()
            .Services.BuildServiceProvider();
        var protocol = new RedisProtocol(new DefaultHubMessageSerializer(services.GetRequiredService<IHubProtocolResolver>(), null, null));
        await AssertTruncationsRejected(protocol.WriteInvocation("event", [new string('x', 300)], "id", ["excluded"], "return", true),
            data => RedisProtocol.ReadInvocation(data));
        await AssertTruncationsRejected(RedisProtocol.WriteGroupCommand(new(70_000, "server", GroupAction.Add, "group", "connection")),
            data => RedisProtocol.ReadGroupCommand(data));
        await AssertTruncationsRejected(RedisProtocol.WriteGroupCommand(new(70_000, "server", GroupAction.Move, "group", "user", "other")),
            data => RedisProtocol.ReadGroupCommand(data));
        await AssertTruncationsRejected(RedisProtocol.WriteGroupCommand(new(70_000, "server", ["group", "other"], "connection")),
            data => RedisProtocol.ReadGroupCommand(data));
        await AssertTruncationsRejected(RedisProtocol.WriteGroupCommand(RedisGroupCommand.ListUsers(70_000, "server", ["group"])),
            data => RedisProtocol.ReadGroupCommand(data));
        await AssertTruncationsRejected(RedisProtocol.WriteGroupCommand(RedisGroupCommand.ListGroups(70_000, "server", "user")),
            data => RedisProtocol.ReadGroupCommand(data));
        await AssertTruncationsRejected(RedisProtocol.WriteAck(70_000, ["user", "other"]), data => RedisProtocol.ReadAck(data));
        await AssertTruncationsRejected(RedisProtocol.WriteCompletionMessage(new byte[300], "json"),
            data => RedisProtocol.ReadCompletion(data));
        await AssertTruncationsRejected(RedisProtocol.WriteHeartbeat("invocation"), data => RedisProtocol.ReadHeartbeat(data));
        await AssertTruncationsRejected(RedisProtocol.WriteAck(int.MinValue), data => RedisProtocol.ReadAck(data));
    }

    private static Type MicrosoftProtocol
        => MicrosoftBackplane.Assembly
            .GetType("Microsoft.AspNetCore.SignalR.StackExchangeRedis.Internal.RedisProtocol", true)!;

    private static async Task AssertTruncationsRejected(byte[] envelope, Action<ReadOnlyMemory<byte>> read)
    {
        read(envelope);

        for (var length = 0; length < envelope.Length; length++)
        {
            await Assert.That(() => read(envelope.AsMemory(0, length))).ThrowsExactly<InvalidDataException>();
        }
    }

    [Test]
    public async Task CompletionWithMissingPayloadIsRejected()
    {
        // ["json", nil]
        var bytes = new byte[] { 0x92, 0xa4, 0x6a, 0x73, 0x6f, 0x6e, 0xc0 };
        await Assert.That(() => RedisProtocol.ReadCompletion(bytes)).ThrowsExactly<InvalidDataException>();
    }

    [Test]
    public async Task CompletionWithTruncatedPayloadIsRejected()
    {
        // ["json", bin8 declaring three bytes but carrying two]
        var bytes = new byte[] { 0x92, 0xa4, 0x6a, 0x73, 0x6f, 0x6e, 0xc4, 0x03, 0x01, 0x02 };
        await Assert.That(() => RedisProtocol.ReadCompletion(bytes)).ThrowsExactly<InvalidDataException>();
    }
}
