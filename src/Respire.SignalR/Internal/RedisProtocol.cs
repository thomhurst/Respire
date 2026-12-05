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
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new MessagePackWriter(buffer);
        writer.WriteArrayHeader(excludesUsers ? 4 : returnChannel is null ? 2 : requestHeartbeat ? 5 : 4);
        writer.WriteArrayHeader(excludedConnectionIds?.Count ?? 0);

        if (excludedConnectionIds is not null)
        {
            foreach (var id in excludedConnectionIds)
            {
                writer.Write(id);
            }
        }

        var messages = serializer.SerializeMessage(new InvocationMessage(invocationId, methodName, args));
        writer.WriteMapHeader(messages.Count);

        foreach (var message in messages)
        {
            writer.Write(message.ProtocolName);
            writer.Write(message.Serialized.Span);
        }

        if (excludesUsers)
        {
            // Respire extension in the invocation ID position. Microsoft's reader and older Respire readers
            // expect a string there and reject the array, so they drop the message rather than deliver it
            // to excluded users.
            writer.WriteArrayHeader(excludedUserIds!.Count);

            foreach (var id in excludedUserIds)
            {
                writer.Write(id);
            }

            writer.WriteNil();
        }

        if (returnChannel is not null)
        {
            writer.Write(invocationId);
            writer.Write(returnChannel);
        }

        if (returnChannel is not null && requestHeartbeat)
        {
            writer.Write(true);
        }

        writer.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    internal static byte[] WriteGroupCommand(RedisGroupCommand command)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new MessagePackWriter(buffer);
        writer.WriteArrayHeader(5);
        writer.Write(command.Id);
        writer.Write(command.ServerName);
        writer.Write((byte)command.Action);
        writer.Write(command.GroupName);
        writer.Write(command.Target);
        writer.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    /// <summary>Writes an acknowledgement. <paramref name="sharers"/> is the number of managers that share the
    /// acknowledging server's Redis subscription; Microsoft's format omits it, meaning one.</summary>
    internal static byte[] WriteAck(int id, int sharers = 1)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new MessagePackWriter(buffer);
        writer.WriteArrayHeader(sharers == 1 ? 1 : 2);
        writer.Write(id);

        if (sharers != 1)
        {
            writer.Write(sharers);
        }

        writer.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    internal static byte[] WriteHeartbeat(string invocationId)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new MessagePackWriter(buffer);
        writer.WriteArrayHeader(1);
        writer.Write(invocationId);
        writer.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    internal static string ReadHeartbeat(ReadOnlyMemory<byte> data)
    {
        var reader = new MessagePackReader(data);
        ReadEnvelope(ref reader, 1);
        return ReadString(ref reader);
    }

    internal static byte[] WriteCompletionMessage(ReadOnlyMemory<byte> message, string protocol)
    {
        var buffer = new ArrayBufferWriter<byte>();
        var writer = new MessagePackWriter(buffer);
        writer.WriteArrayHeader(2);
        writer.Write(protocol);
        writer.Write(message.Span);
        writer.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    internal static RedisInvocation ReadInvocation(ReadOnlyMemory<byte> data)
    {
        var reader = new MessagePackReader(data);
        var count = ReadEnvelope(ref reader, 2);
        var idsCount = reader.ReadArrayHeader();

        if (idsCount > reader.Sequence.Length - reader.Consumed)
        {
            throw new InvalidDataException("Invalid excluded connection count.");
        }

        string[]? ids = idsCount == 0 ? null : new string[idsCount];

        for (var i = 0; i < idsCount; i++)
        {
            ids![i] = ReadString(ref reader);
        }

        var protocolsCount = reader.ReadMapHeader();

        if (protocolsCount > (reader.Sequence.Length - reader.Consumed) / 2)
        {
            throw new InvalidDataException("Invalid hub protocol count.");
        }

        var messages = new SerializedMessage[protocolsCount];

        for (var i = 0; i < messages.Length; i++)
        {
            var protocol = ReadString(ref reader);
            var bytes = reader.ReadBytes() ?? throw new InvalidDataException("Missing hub message.");
            messages[i] = new(protocol, bytes.ToArray());
        }

        if (count > 3 && reader.NextMessagePackType == MessagePackType.Array)
        {
            return new(new SerializedHubMessage(messages), ids, excludedUserIds: ReadUserIds(ref reader));
        }

        var invocationId = count > 3 ? ReadString(ref reader) : null;
        var returnChannel = count > 3 ? ReadString(ref reader) : null;
        var requestHeartbeat = count > 4 && reader.ReadBoolean();
        return new(new SerializedHubMessage(messages), ids, invocationId, returnChannel, requestHeartbeat);
    }

    private static HashSet<string> ReadUserIds(ref MessagePackReader reader)
    {
        var count = reader.ReadArrayHeader();

        if (count > reader.Sequence.Length - reader.Consumed)
        {
            throw new InvalidDataException("Invalid excluded user count.");
        }

        var ids = new HashSet<string>(count, StringComparer.Ordinal);

        for (var i = 0; i < count; i++)
        {
            ids.Add(ReadString(ref reader));
        }

        return ids;
    }

    internal static RedisGroupCommand ReadGroupCommand(ReadOnlyMemory<byte> data)
    {
        var reader = new MessagePackReader(data);
        ReadEnvelope(ref reader, 5);
        var id = reader.ReadInt32();
        var server = ReadString(ref reader);
        var action = (GroupAction)reader.ReadByte();

        if (action is not (GroupAction.Add or GroupAction.Remove))
        {
            throw new InvalidDataException("Invalid group action.");
        }

        return new(id, server, action, ReadString(ref reader), ReadString(ref reader));
    }

    internal static (int Id, int Sharers) ReadAck(ReadOnlyMemory<byte> data)
    {
        var reader = new MessagePackReader(data);
        var count = ReadEnvelope(ref reader, 1);
        var id = reader.ReadInt32();
        var sharers = count > 1 ? reader.ReadInt32() : 1;

        if (sharers < 1)
        {
            throw new InvalidDataException("Invalid acknowledgement sharer count.");
        }

        return (id, sharers);
    }

    internal static RedisCompletion ReadCompletion(ReadOnlyMemory<byte> data)
    {
        var reader = new MessagePackReader(data);
        ReadEnvelope(ref reader, 2);
        var protocol = ReadString(ref reader);
        return new(protocol, reader.ReadBytes() ?? throw new InvalidDataException("Missing client result."));
    }

    private static int ReadEnvelope(ref MessagePackReader reader, int minimum)
    {
        var count = reader.ReadArrayHeader();

        if (count < minimum || count > reader.Sequence.Length - reader.Consumed)
        {
            throw new InvalidDataException("Invalid backplane envelope.");
        }

        return count;
    }

    private static string ReadString(ref MessagePackReader reader)
        => reader.ReadString() ?? throw new InvalidDataException("Missing backplane string.");
}
