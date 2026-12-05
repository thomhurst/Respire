// Adapted from dotnet/aspnetcore v8.0.31 under the MIT license; see LICENSE-Microsoft.txt.
using System.Buffers;
using System.Diagnostics;
using MessagePack;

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
        using var writer = new MessagePackWriter();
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
        using var writer = new MessagePackWriter();
        writer.WriteArrayHeader(5);
        writer.WriteInt32(command.Id);
        writer.WriteString(command.ServerName);
        writer.WriteByte((byte)command.Action);
        writer.WriteString(command.GroupName);
        writer.WriteString(command.Target);
        return writer.ToArray();
    }

    internal static byte[] WriteAck(int id)
    {
        using var writer = new MessagePackWriter();
        writer.WriteArrayHeader(1);
        writer.WriteInt32(id);
        return writer.ToArray();
    }

    internal static byte[] WriteHeartbeat(string invocationId)
    {
        using var writer = new MessagePackWriter();
        writer.WriteArrayHeader(1);
        writer.WriteString(invocationId);
        return writer.ToArray();
    }

    internal static string ReadHeartbeat(ReadOnlyMemory<byte> data)
    {
        using var reader = new MessagePackReader(data);
        ReadEnvelope(reader.ReadArrayHeader(), reader.BytesRemaining, 1);
        return RequireString(reader.ReadString());
    }

    internal static byte[] WriteCompletionMessage(ReadOnlyMemory<byte> message, string protocol)
    {
        using var writer = new MessagePackWriter();
        writer.WriteArrayHeader(2);
        writer.WriteString(protocol);
        writer.WriteBinary(message.Span);
        return writer.ToArray();
    }

    internal static RedisInvocation ReadInvocation(ReadOnlyMemory<byte> data)
    {
        using var reader = new MessagePackReader(data);
        var count = ReadEnvelope(reader.ReadArrayHeader(), reader.BytesRemaining, 2);
        var idsCount = reader.ReadArrayHeader();

        if (idsCount > reader.BytesRemaining)
        {
            throw new InvalidDataException("Invalid excluded connection count.");
        }

        string[]? ids = idsCount == 0 ? null : new string[idsCount];

        for (var i = 0; i < idsCount; i++)
        {
            ids![i] = RequireString(reader.ReadString());
        }

        var protocolsCount = reader.ReadMapHeader();

        if (protocolsCount > reader.BytesRemaining / 2)
        {
            throw new InvalidDataException("Invalid hub protocol count.");
        }

        var messages = new SerializedMessage[protocolsCount];

        for (var i = 0; i < messages.Length; i++)
        {
            var protocol = RequireString(reader.ReadString());
            var bytes = reader.ReadBinary();
            messages[i] = new(protocol, bytes);
        }

        if (count > 3 && reader.NextMessagePackType == MessagePackType.Array)
        {
            var userIdsCount = reader.ReadArrayHeader();

            if (userIdsCount > reader.BytesRemaining)
            {
                throw new InvalidDataException("Invalid excluded user count.");
            }

            var userIds = new HashSet<string>(userIdsCount, StringComparer.Ordinal);

            for (var i = 0; i < userIdsCount; i++)
            {
                userIds.Add(RequireString(reader.ReadString()));
            }

            return new(new SerializedHubMessage(messages), ids, excludedUserIds: userIds);
        }

        var invocationId = count > 3 ? RequireString(reader.ReadString()) : null;
        var returnChannel = count > 3 ? RequireString(reader.ReadString()) : null;
        var requestHeartbeat = count > 4 && reader.ReadBoolean();
        return new(new SerializedHubMessage(messages), ids, invocationId, returnChannel, requestHeartbeat);
    }

    internal static RedisGroupCommand ReadGroupCommand(ReadOnlyMemory<byte> data)
    {
        using var reader = new MessagePackReader(data);
        ReadEnvelope(reader.ReadArrayHeader(), reader.BytesRemaining, 5);
        var id = reader.ReadInt32();
        var server = RequireString(reader.ReadString());
        var action = (GroupAction)reader.ReadByte();

        if (action is not (GroupAction.Add or GroupAction.Remove))
        {
            throw new InvalidDataException("Invalid group action.");
        }

        return new(id, server, action, RequireString(reader.ReadString()), RequireString(reader.ReadString()));
    }

    internal static int ReadAck(ReadOnlyMemory<byte> data)
    {
        using var reader = new MessagePackReader(data);
        ReadEnvelope(reader.ReadArrayHeader(), reader.BytesRemaining, 1);
        return reader.ReadInt32();
    }

    internal static RedisCompletion ReadCompletion(ReadOnlyMemory<byte> data)
    {
        using var reader = new MessagePackReader(data);
        ReadEnvelope(reader.ReadArrayHeader(), reader.BytesRemaining, 2);
        var protocol = RequireString(reader.ReadString());
        var length = reader.ReadBinHeader();

        if (length < 0 || length > reader.BytesRemaining)
        {
            throw new InvalidDataException("Invalid client result length.");
        }

        return new(protocol, new ReadOnlySequence<byte>(data.Slice((int)reader.BytesConsumed, length)));
    }

    private static int ReadEnvelope(int count, long remaining, int minimum)
    {
        if (count < minimum || count > remaining)
        {
            throw new InvalidDataException("Invalid backplane envelope.");
        }

        return count;
    }

    private static string RequireString(string? value)
        => value ?? throw new InvalidDataException("Missing backplane string.");
}
