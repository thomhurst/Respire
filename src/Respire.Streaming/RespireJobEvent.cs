using System.Globalization;
using Respire.Internal;

namespace Respire.Streaming;

/// <summary>A retained job or queue-control event. EntryId identifies an enqueue; Id is the observer cursor.</summary>
public sealed class RespireJobEvent
{
    internal RespireJobEvent(RespireStreamEntry entry)
    {
        Id = entry.Id;
        JobId = entry.GetString("job_id") ?? throw new FormatException("The job event is missing job_id.");
        EntryId = ParseEntryId(entry.GetString("entry_id"));
        Attempt = ParseAttempt(entry.GetString("attempt"));
        Kind = entry.GetString("kind") ?? throw new FormatException("The job event is missing kind.");

        string? percent = Kind == "progress" ? entry.GetString("percent") : null;
        Percent = percent is not null && !percent.EndsWith('\0')
            && int.TryParse(percent, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            && value <= 100
            ? value : null;

        Reason = entry.GetString("reason");
        FlowKey = entry.GetString("flow_key");
        BatchKey = entry.GetString("batch_key");
    }

    private static RespireStreamId ParseEntryId(string? text)
    {
        int separator = text.AsSpan().IndexOf('-');

        if (text is null || separator < 1
            || !RedisNumber.TryParseUInt64(text.AsSpan(0, separator), out _)
            || !RedisNumber.TryParseUInt64(text.AsSpan(separator + 1), out _))
        {
            throw new FormatException("The job event requires a numeric entry_id in milliseconds-sequence form.");
        }

        return new RespireStreamId(text);
    }

    private static long ParseAttempt(string? text)
    {
        if (!RedisNumber.TryParseUInt64(text, out ulong attempt) || attempt > long.MaxValue)
        {
            throw new FormatException("The job event requires a nonnegative Int64 attempt.");
        }

        return (long)attempt;
    }

    /// <summary>The event stream ID to persist after processing this event.</summary>
    public RespireStreamId Id
    {
        get;
    }

    /// <summary>The application job ID, or empty for queue-control events; use EntryId to distinguish reuse.</summary>
    public string JobId
    {
        get;
    }

    /// <summary>The ready-stream entry ID, or 0-0 for queue controls or a flow parent failed without execution.</summary>
    public RespireStreamId EntryId
    {
        get;
    }

    /// <summary>The fenced delivery count, or zero for queue controls or a flow parent failed without execution.</summary>
    public long Attempt
    {
        get;
    }

    /// <summary>One of progress, completed, dead-letter, cancelled, paused, or resumed.</summary>
    public string Kind
    {
        get;
    }

    /// <summary>Progress from 0 through 100, or null for missing or invalid progress and all other event kinds.</summary>
    public int? Percent
    {
        get;
    }

    /// <summary>Dead-letter reason, or null for progress and successful completion.</summary>
    public string? Reason
    {
        get;
    }

    /// <summary>The logical retained flow-state key, or null for an ordinary job or progress event.</summary>
    public string? FlowKey
    {
        get;
    }

    /// <summary>The logical retained batch-state key for a member's terminal event, or null otherwise.</summary>
    public string? BatchKey
    {
        get;
    }
}
