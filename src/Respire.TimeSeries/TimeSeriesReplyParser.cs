using Respire.Internal;
using Respire.Protocol;

namespace Respire.TimeSeries;

/// <summary>Parses RedisTimeSeries replies, in both RESP2 and RESP3 shapes, into the public model types.</summary>
internal static class TimeSeriesReplyParser
{
    internal static IReadOnlyList<RespireTimeSeriesRow> ParseRows(RespireResult result, int width)
    {
        if (result.Type != RespireDataType.Array)
        {
            throw UnexpectedReply();
        }

        var rows = new RespireTimeSeriesRow[result.Count];

        for (var index = 0; index < rows.Length; index++)
        {
            var row = result[index];

            if (row.Count != 2 || row[1].Type != RespireDataType.Array || row[1].Count != width)
            {
                throw UnexpectedReply();
            }

            var values = new double[width];

            for (var value = 0; value < width; value++)
            {
                values[value] = row[1][value].AsDouble();
            }

            rows[index] = new(row[0].AsInteger(), values);
        }

        return rows;
    }

    internal static string[] ParseLabelTokens(RespireResult result)
    {
        if (result.Type is not (RespireDataType.Array or RespireDataType.Set))
        {
            throw UnexpectedReply();
        }

        var values = new string[result.Count];

        for (var index = 0; index < values.Length; index++)
        {
            var token = result[index];

            if (token.Type is not (RespireDataType.BulkString or RespireDataType.SimpleString or RespireDataType.VerbatimString))
            {
                throw UnexpectedReply();
            }

            values[index] = token.AsString();
        }

        return values;
    }

    /// <summary>Parses a TS.RANGE or TS.REVRANGE reply.</summary>
    internal static RespireTimeSeriesRangeResult ParseRange(RespireResult result) => new(ParseSampleList(result));

    /// <summary>Parses a TS.GET reply, which is <c>[timestamp, value]</c> or an empty array (or null) for a series without samples.</summary>
    internal static RespireTimeSeriesSample? ParseLatest(RespireResult result)
    {
        return result.IsNull || IsEmptyArray(result) ? null : ParseSample(result);
    }

    /// <param name="result">The TS.MGET, TS.MRANGE, or TS.MREVRANGE reply.</param>
    /// <param name="latestSample">True for TS.MGET, whose series hold one optional sample instead of a list.</param>
    internal static IReadOnlyList<RespireTimeSeriesSeries> ParseSeries(RespireResult result, bool latestSample)
    {
        if (result.Type == RespireDataType.Map)
        {
            // RESP3: key => [labels, ...metadata maps..., samples]. MGET has no metadata and one sample.
            var mapped = new List<RespireTimeSeriesSeries>(result.Count / 2);

            for (var index = 0; index + 1 < result.Count; index += 2)
            {
                var data = result[index + 1];

                if (data.Type != RespireDataType.Array || data.Count < 2)
                {
                    throw UnexpectedReply();
                }

                mapped.Add(new(
                    new RespireKey(result[index].AsBytes()),
                    ParseLabels(data[0]),
                    ParseSeriesSamples(data[data.Count - 1], latestSample)));
            }

            return mapped;
        }

        // RESP2: [key, labels, samples] per series.
        if (result.Type != RespireDataType.Array)
        {
            throw UnexpectedReply();
        }

        var series = new List<RespireTimeSeriesSeries>(result.Count);

        foreach (var item in result)
        {
            if (item.Type != RespireDataType.Array || item.Count != 3)
            {
                throw UnexpectedReply();
            }

            series.Add(new(new RespireKey(item[0].AsBytes()), ParseLabels(item[1]), ParseSeriesSamples(item[2], latestSample)));
        }

        return series;
    }

    /// <summary>Parses a TS.INFO reply. RESP2 replies are flat name/value arrays and RESP3 replies are maps.</summary>
    internal static RespireTimeSeriesInfo ParseInfo(RespireResult result, KeyPrefix? prefix)
    {
        // Both shapes index as name/value pairs.
        if (result.Type is not (RespireDataType.Map or RespireDataType.Array) || result.Count % 2 != 0)
        {
            throw UnexpectedReply();
        }

        long totalSamples = 0;
        long memoryUsageBytes = 0;
        long firstTimestamp = 0;
        long lastTimestamp = 0;
        long retentionMilliseconds = 0;
        long chunkCount = 0;
        long chunkSizeBytes = 0;
        string? chunkType = null;
        RespireTimeSeriesDuplicatePolicy? duplicatePolicy = null;
        long ignoreMaxTimeDifference = 0;
        double ignoreMaxValueDifference = 0;
        IReadOnlyDictionary<string, string?> labels = RespireTimeSeriesInfo.EmptyLabels;
        RespireKey? sourceKey = null;
        IReadOnlyList<RespireTimeSeriesRule> rules = [];

        for (var index = 0; index + 1 < result.Count; index += 2)
        {
            var value = result[index + 1];

            switch (result[index].AsString())
            {
                case "totalSamples":
                    totalSamples = value.AsInteger();
                    break;
                case "memoryUsage":
                    memoryUsageBytes = value.AsInteger();
                    break;
                case "firstTimestamp":
                    firstTimestamp = value.AsInteger();
                    break;
                case "lastTimestamp":
                    lastTimestamp = value.AsInteger();
                    break;
                case "retentionTime":
                    retentionMilliseconds = value.AsInteger();
                    break;
                case "chunkCount":
                    chunkCount = value.AsInteger();
                    break;
                case "chunkSize":
                    chunkSizeBytes = value.AsInteger();
                    break;
                case "chunkType":
                    chunkType = value.IsNull ? null : value.AsString();
                    break;
                case "duplicatePolicy":
                    duplicatePolicy = RespireTimeSeriesOptions.FromPolicy(value.IsNull ? null : value.AsString());
                    break;
                case "ignoreMaxTimeDiff":
                    ignoreMaxTimeDifference = value.AsInteger();
                    break;
                case "ignoreMaxValDiff":
                    ignoreMaxValueDifference = value.AsDouble();
                    break;
                case "labels":
                    labels = ParseLabels(value);
                    break;
                case "sourceKey":
                    sourceKey = value.IsNull ? (RespireKey?)null : ParseInfoKey(value, prefix);
                    break;
                case "rules":
                    rules = ParseRules(value, prefix);
                    break;
            }
        }

        return new RespireTimeSeriesInfo
        {
            TotalSamples = totalSamples,
            MemoryUsageBytes = memoryUsageBytes,
            FirstTimestamp = firstTimestamp,
            LastTimestamp = lastTimestamp,
            RetentionMilliseconds = retentionMilliseconds,
            ChunkCount = chunkCount,
            ChunkSizeBytes = chunkSizeBytes,
            ChunkType = chunkType,
            DuplicatePolicy = duplicatePolicy,
            IgnoreMaxTimeDifference = ignoreMaxTimeDifference,
            IgnoreMaxValueDifference = ignoreMaxValueDifference,
            Labels = labels,
            SourceKey = sourceKey,
            Rules = rules,
        };
    }

    internal static InvalidOperationException UnexpectedReply()
        => new("Unexpected RedisTimeSeries reply shape.");

    private static Dictionary<string, string?> ParseLabels(RespireResult labels)
    {
        if (labels.Type is not (RespireDataType.Array or RespireDataType.Map))
        {
            throw UnexpectedReply();
        }

        var result = new Dictionary<string, string?>(StringComparer.Ordinal);

        if (labels.Type == RespireDataType.Map)
        {
            for (var index = 0; index + 1 < labels.Count; index += 2)
            {
                AddLabel(labels[index], labels[index + 1]);
            }

            return result;
        }

        foreach (var pair in labels)
        {
            if (pair.Type != RespireDataType.Array || pair.Count != 2)
            {
                throw UnexpectedReply();
            }

            AddLabel(pair[0], pair[1]);
        }

        return result;

        void AddLabel(RespireResult name, RespireResult value)
        {
            result[ReadLabelString(name)] = value.IsNull ? null : ReadLabelString(value);
        }
    }

    private static string ReadLabelString(RespireResult value)
    {
        if (value.Type is not (RespireDataType.BulkString or RespireDataType.SimpleString or RespireDataType.VerbatimString))
        {
            throw UnexpectedReply();
        }

        return value.AsString();
    }

    private static IReadOnlyList<RespireTimeSeriesSample> ParseSeriesSamples(RespireResult samples, bool latestSample)
        => latestSample ? ParseLatestSample(samples) : ParseSampleList(samples);

    // TS.MGET returns [timestamp, value], or an empty array for a series without samples.
    private static IReadOnlyList<RespireTimeSeriesSample> ParseLatestSample(RespireResult sample)
    {
        return IsEmptyArray(sample) ? [] : [ParseSample(sample)];
    }

    private static bool IsEmptyArray(RespireResult result)
    {
        return result.Type == RespireDataType.Array && result.Count == 0;
    }

    // Ranges return [[timestamp, value], ...].
    private static List<RespireTimeSeriesSample> ParseSampleList(RespireResult samples)
    {
        if (samples.Type != RespireDataType.Array)
        {
            throw UnexpectedReply();
        }

        var result = new List<RespireTimeSeriesSample>(samples.Count);

        foreach (var sample in samples)
        {
            result.Add(ParseSample(sample));
        }

        return result;
    }

    private static RespireTimeSeriesSample ParseSample(RespireResult sample)
    {
        if (sample.Type != RespireDataType.Array || sample.Count != 2)
        {
            throw UnexpectedReply();
        }

        return new(sample[0].AsInteger(), sample[1].AsDouble());
    }

    private static RespireTimeSeriesRule[] ParseRules(RespireResult rules, KeyPrefix? prefix)
    {
        if (rules.Type == RespireDataType.Map)
        {
            // RESP3: destination => [bucketDuration, aggregator, alignment].
            var mapped = new RespireTimeSeriesRule[rules.Count / 2];

            for (var index = 0; index + 1 < rules.Count; index += 2)
            {
                mapped[index / 2] = ParseRule(rules[index], rules[index + 1], prefix, offset: 0);
            }

            return mapped;
        }

        // RESP2: [destination, bucketDuration, aggregator, alignment] per rule.
        if (rules.Type != RespireDataType.Array)
        {
            throw UnexpectedReply();
        }

        var parsed = new RespireTimeSeriesRule[rules.Count];

        for (var index = 0; index < parsed.Length; index++)
        {
            var rule = rules[index];

            if (rule.Count < 3)
            {
                throw UnexpectedReply();
            }

            parsed[index] = ParseRule(rule[0], rule, prefix, offset: 1);
        }

        return parsed;
    }

    private static RespireTimeSeriesRule ParseRule(RespireResult destination, RespireResult fields, KeyPrefix? prefix, int offset)
    {
        if (fields.Type != RespireDataType.Array || fields.Count < offset + 2)
        {
            throw UnexpectedReply();
        }

        var align = fields.Count > offset + 2 ? fields[offset + 2].AsInteger() : 0;
        return new(ParseInfoKey(destination, prefix), fields[offset].AsInteger(), fields[offset + 1].AsString(), align);
    }

    private static RespireKey ParseInfoKey(RespireResult value, KeyPrefix? prefix)
    {
        var physical = value.AsSpan();
        return prefix is not null && prefix.TryStripFromKey(physical, out var key)
            ? key
            : new RespireKey(physical.ToArray());
    }
}
