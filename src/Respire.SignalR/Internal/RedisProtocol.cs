// Adapted from dotnet/aspnetcore v8.0.31 under the MIT license; see LICENSE-Microsoft.txt.
using System.Buffers;
using System.Diagnostics;

namespace Respire.SignalR.Internal;

// Microsoft's channel-specific backplane envelopes; hub payloads retain their own protocols.
internal sealed class RedisProtocol(DefaultHubMessageSerializer serializer)
{
    internal byte[] WriteInvocation(string methodName, object?[] args, string? invocationId = null,
        IReadOnlyList<string>? excludedConnectionIds = null, string? returnChannel = null, bool requestHeartbeat = false,
        IReadOnlyList<string>? excludedUserIds = null)
    {
        bool excludesUsers = excludedUserIds is { Count: > 0 };
        Debug.Assert(!excludesUsers || returnChannel is null, "Client results cannot exclude users.");
        using var writer = new EnvelopeWriter();
        writer.WriteArrayHeader(excludesUsers ? 4 : returnChannel is null ? 2 : requestHeartbeat ? 5 : 4);
        writer.WriteArrayHeader(excludedConnectionIds?.Count ?? 0);

        if (excludedConnectionIds is not null)
        {
            foreach (var id in excludedConnectionIds)
            {
                writer.WriteString(id);
            }
        }

        var messages = serializer.SerializeMessage(new InvocationMessage(invocationId, methodName, args));
        writer.WriteMapHeader(messages.Count);

        foreach (var message in messages)
        {
            writer.WriteString(message.ProtocolName);
            writer.WriteBinary(message.Serialized.Span);
        }

        if (excludesUsers)
        {
            // Respire extension in the invocation ID position. Microsoft's reader and older Respire readers
            // expect a string there and reject the array, so they drop the message rather than deliver it
            // to excluded users.
            writer.WriteArrayHeader(excludedUserIds!.Count);

            foreach (var id in excludedUserIds)
            {
                writer.WriteString(id);
            }

            writer.WriteNil();
        }

        if (returnChannel is not null)
        {
            writer.WriteString(invocationId);
            writer.WriteString(returnChannel);
        }

        if (returnChannel is not null && requestHeartbeat)
        {
            writer.WriteBoolean(true);
        }

        return writer.ToArray();
    }

    internal static byte[] WriteGroupCommand(RedisGroupCommand command)
    {
        bool moves = command.Action == GroupAction.Move;
        Debug.Assert(moves == command.DestinationGroupName is not null, "Only a move has a destination group.");
        using var writer = new EnvelopeWriter();
        writer.WriteArrayHeader(moves ? 6 : 5);
        writer.WriteInt32(command.Id);
        writer.WriteString(command.ServerName);
        writer.WriteInt32((byte)command.Action);

        if (command.GroupNames is { } groupNames)
        {
            WriteNames(writer, groupNames);
        }
        else
        {
            writer.WriteString(command.GroupName);
        }

        writer.WriteString(command.Target);

        if (moves)
        {
            writer.WriteString(command.DestinationGroupName!);
        }

        return writer.ToArray();
    }

    // Only answers to a query carry names, so every other acknowledgement keeps Microsoft's bytes.
    internal static byte[] WriteAck(int id, IReadOnlyCollection<string>? names = null)
    {
        using var writer = new EnvelopeWriter();
        writer.WriteArrayHeader(names is null ? 1 : 2);
        writer.WriteInt32(id);

        if (names is not null)
        {
            WriteNames(writer, names);
        }

        return writer.ToArray();
    }

    private static void WriteNames(EnvelopeWriter writer, IReadOnlyCollection<string> names)
    {
        writer.WriteArrayHeader(names.Count);

        foreach (var name in names)
        {
            writer.WriteString(name);
        }
    }

    private static string[] ReadNames(ref EnvelopeReader reader)
    {
        var names = new string[reader.ReadArrayHeader()];

        for (var i = 0; i < names.Length; i++)
        {
            names[i] = reader.ReadString();
        }

        return names;
    }

    internal static byte[] WriteHeartbeat(string invocationId)
    {
        using var writer = new EnvelopeWriter();
        writer.WriteArrayHeader(1);
        writer.WriteString(invocationId);
        return writer.ToArray();
    }

    internal static string ReadHeartbeat(ReadOnlyMemory<byte> data)
    {
        var reader = new EnvelopeReader(data);
        ReadEnvelope(ref reader, 1);
        return reader.ReadString();
    }

    internal static byte[] WriteCompletionMessage(ReadOnlyMemory<byte> message, string protocol)
    {
        using var writer = new EnvelopeWriter();
        writer.WriteArrayHeader(2);
        writer.WriteString(protocol);
        writer.WriteBinary(message.Span);
        return writer.ToArray();
    }

    internal static RedisInvocation ReadInvocation(ReadOnlyMemory<byte> data)
    {
        var reader = new EnvelopeReader(data);
        var count = ReadEnvelope(ref reader, 2);
        var idsCount = reader.ReadArrayHeader();
        string[]? ids = idsCount == 0 ? null : new string[idsCount];

        for (var i = 0; i < idsCount; i++)
        {
            ids![i] = reader.ReadString();
        }

        var messages = new SerializedMessage[reader.ReadMapHeader()];

        for (var i = 0; i < messages.Length; i++)
        {
            var protocol = reader.ReadString();
            messages[i] = new(protocol, reader.ReadBinary().ToArray());
        }

        if (count > 3 && reader.NextIsArray)
        {
            return new(new SerializedHubMessage(messages), ids, excludedUserIds: ReadUserIds(ref reader));
        }

        var invocationId = count > 3 ? reader.ReadString() : null;
        var returnChannel = count > 3 ? reader.ReadString() : null;
        var requestHeartbeat = count > 4 && reader.ReadBoolean();
        return new(new SerializedHubMessage(messages), ids, invocationId, returnChannel, requestHeartbeat);
    }

    private static HashSet<string> ReadUserIds(ref EnvelopeReader reader)
    {
        var count = reader.ReadArrayHeader();
        var ids = new HashSet<string>(count, StringComparer.Ordinal);

        for (var i = 0; i < count; i++)
        {
            ids.Add(reader.ReadString());
        }

        return ids;
    }

    internal static RedisGroupCommand ReadGroupCommand(ReadOnlyMemory<byte> data)
    {
        var reader = new EnvelopeReader(data);
        var count = ReadEnvelope(ref reader, 5);
        var id = reader.ReadInt32();
        var server = reader.ReadString();
        var action = reader.ReadInt32();

        if (action is (int)GroupAction.RemoveMany or (int)GroupAction.ListUsers)
        {
            var groups = ReadNames(ref reader);
            var connectionId = reader.ReadString();
            return action == (int)GroupAction.ListUsers
                ? RedisGroupCommand.ListUsers(id, server, groups)
                : new(id, server, groups, connectionId);
        }

        if (action is not ((int)GroupAction.Add or (int)GroupAction.Remove or (int)GroupAction.Move
            or (int)GroupAction.ListGroups))
        {
            throw new InvalidDataException("Invalid group action.");
        }

        var group = reader.ReadString();
        var target = reader.ReadString();

        if (action != (int)GroupAction.Move)
        {
            return new(id, server, (GroupAction)action, group, target);
        }

        if (count < 6)
        {
            throw new InvalidDataException("A group move needs a destination group.");
        }

        return new(id, server, GroupAction.Move, group, target, reader.ReadString());
    }

    internal static int ReadAck(ReadOnlyMemory<byte> data) => ReadAck(data, out _);

    /// <summary>Reads an acknowledgement and the names it carries, or null when it does not answer a query.</summary>
    internal static int ReadAck(ReadOnlyMemory<byte> data, out string[]? names)
    {
        var reader = new EnvelopeReader(data);
        var count = ReadEnvelope(ref reader, 1);
        var id = reader.ReadInt32();
        names = count > 1 ? ReadNames(ref reader) : null;
        return id;
    }

    internal static RedisCompletion ReadCompletion(ReadOnlyMemory<byte> data)
    {
        var reader = new EnvelopeReader(data);
        ReadEnvelope(ref reader, 2);
        var protocol = reader.ReadString();
        return new(protocol, new ReadOnlySequence<byte>(reader.ReadBinary()));
    }

    private static int ReadEnvelope(ref EnvelopeReader reader, int minimum)
    {
        var count = reader.ReadArrayHeader();

        if (count < minimum)
        {
            throw new InvalidDataException("Invalid backplane envelope.");
        }

        return count;
    }
}
