using System.Reflection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests;

/// <summary>
/// Every <c>params ReadOnlySpan&lt;T&gt;</c> command has a sibling overload that takes the same
/// items non-params plus a required <see cref="CancellationToken"/>, because a params parameter
/// must come last and so cannot be followed by a token. These tests pin both halves: that the
/// sibling exists across the whole public surface, and that the resolution matrix binds the way
/// callers expect on every target framework.
/// </summary>
public class MultiItemCancellationOverloadTests
{
    [Test]
    public async Task EveryParamsFacetCommand_HasASingleItemCancellationOverload()
    {
        var missing = new List<string>();

        foreach (var type in typeof(RespireClient).Assembly.GetExportedTypes()
                     .Where(type => type.IsInterface && type.Name.EndsWith("Commands", StringComparison.Ordinal)
                         && !type.Name.StartsWith("IRespireBatch", StringComparison.Ordinal)))
        {
            var methods = type.GetMethods();

            foreach (var method in methods)
            {
                var parameters = method.GetParameters();

                if (parameters.Length == 0 || !IsParamsSpan(parameters[^1]))
                {
                    continue;
                }

                var expected = parameters.Select(parameter => parameter.ParameterType).ToArray();
                expected[^1] = expected[^1].GetGenericArguments()[0];
                expected = [.. expected, typeof(CancellationToken)];

                if (!methods.Any(candidate => candidate.Name == method.Name
                    && candidate.GetGenericArguments().Length == method.GetGenericArguments().Length
                    && candidate.GetParameters().Length == expected.Length
                    && candidate.GetParameters().Select(parameter => parameter.ParameterType)
                        .Zip(expected).All(pair => TypesEquivalent(pair.First, pair.Second))))
                {
                    missing.Add($"{type.Name}.{method.Name}");
                }
            }
        }

        await Assert.That(missing).IsEmpty();
    }

    [Test]
    public async Task EveryMultiKeyFacetCommand_HasASingleKeyOverload()
    {
        var missing = new List<string>();

        foreach (var type in typeof(RespireClient).Assembly.GetExportedTypes()
                     .Concat([typeof(Json.RespireJsonClient), typeof(TimeSeries.RespireTimeSeriesClient),
                         typeof(Probabilistic.RespireProbabilisticClient)])
                     .Where(type => (type.IsInterface && type.Name.EndsWith("Commands", StringComparison.Ordinal)
                         && !type.Name.StartsWith("IRespireBatch", StringComparison.Ordinal))
                         || type == typeof(IRespireClient) || type == typeof(RespireClient)
                         || type == typeof(RespireServerNode) || type == typeof(Json.RespireJsonClient)
                         || type == typeof(TimeSeries.RespireTimeSeriesClient)
                         || type == typeof(Probabilistic.RespireProbabilisticClient)))
        {
            var methods = type.GetMethods();

            foreach (var method in methods)
            {
                var parameters = method.GetParameters();

                if (!parameters.Any(parameter => parameter.ParameterType == typeof(CancellationToken)))
                {
                    continue;
                }

                var expected = parameters.Select(parameter => parameter.ParameterType).ToArray();
                var index = Array.FindIndex(expected, type => type == typeof(ReadOnlySpan<RespireKey>)
                    || type == typeof(RespireKey[]) || type == typeof(IReadOnlyList<RespireKey>));

                if (index < 0)
                {
                    continue;
                }

                expected[index] = typeof(RespireKey);
                // The single-key sorted-set overload already required every option and retains
                // its positional contract. The multi-key overload moved the now-required wait
                // ahead of optional count/descending. Still require the complete single-key shape.
                if (type == typeof(IRespireSortedSetCommands) && method.Name == nameof(IRespireSortedSetCommands.PopManyAsync)
                    && expected.SequenceEqual([typeof(RespireKey), typeof(TimeSpan?), typeof(long),
                        typeof(bool), typeof(CancellationToken)]))
                {
                    expected = [typeof(RespireKey), typeof(long), typeof(bool), typeof(TimeSpan?), typeof(CancellationToken)];
                }

                if (!methods.Any(candidate => candidate.Name == method.Name
                    && candidate.GetGenericArguments().Length == method.GetGenericArguments().Length
                    && candidate.GetParameters().Length == expected.Length
                    && candidate.GetParameters().Select(parameter => parameter.ParameterType)
                        .Zip(expected).All(pair => TypesEquivalent(pair.First, pair.Second))))
                {
                    missing.Add($"{type.Name}.{method.Name}");
                }
            }
        }

        await Assert.That(missing).IsEmpty();
    }

    [Test]
    public async Task EveryParamsSpanCommand_HasACancellationTokenSibling()
    {
        var missing = new List<string>();
        var covered = 0;

        foreach (var type in typeof(RespireClient).Assembly.GetExportedTypes())
        {
            // Deferred commands intentionally omit per-command cancellation because ExecuteAsync
            // or CommitAsync owns cancellation for the whole queued operation set.
            if (type == typeof(RespireBatch)
                || type == typeof(RespireTransaction)
                || type == typeof(RespireWatchedTransaction)
                || type == typeof(RespireTransactionBase)
                || type == typeof(IRespireCommandQueue)
                || type.Name.StartsWith("IRespireBatch", StringComparison.Ordinal))
            {
                continue;
            }

            var methods = type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);

            foreach (var method in methods)
            {
                var parameters = method.GetParameters();

                if (parameters.Length == 0 || !IsParamsSpan(parameters[^1]))
                {
                    continue;
                }

                covered++;
                var expected = parameters.Select(static parameter => parameter.ParameterType)
                    .Append(typeof(CancellationToken))
                    .ToArray();

                if (!methods.Any(candidate => Matches(candidate, method, expected)))
                {
                    missing.Add($"{type.Name}.{method.Name}({string.Join(", ", expected.Select(Describe))})");
                }
            }
        }

        await Assert.That(missing).IsEmpty();

        // Guards the guard: RespireExpiry intentionally collapses the relative, absolute, persist,
        // and keep permutations, leaving 42 params-span commands in the combined surface.
        await Assert.That(covered).IsGreaterThanOrEqualTo(42);
    }

    [Test]
    public async Task ParamsForm_BindsToTheParamsOverload_AndPassesNoToken()
    {
        var keys = new RecordingKeyCommands();
        RespireKey[] array = ["a", "b"];

        // Array argument, no token: the params overload in its normal (non-expanded) form.
        await keys.DeleteAsync(array);
        await Assert.That(keys.LastOverload).IsEqualTo(Overload.Params);
        await Assert.That(keys.LastKeyCount).IsEqualTo(2);
        await Assert.That(keys.LastToken.CanBeCanceled).IsFalse();

        // Expanded params form.
        await keys.DeleteAsync("a", "b", "c");
        await Assert.That(keys.LastOverload).IsEqualTo(Overload.Params);
        await Assert.That(keys.LastKeyCount).IsEqualTo(3);
        await Assert.That(keys.LastToken.CanBeCanceled).IsFalse();
    }

    [Test]
    public async Task TokenForm_BindsToTheCancellationOverload_ForArraysAndSpans()
    {
        var keys = new RecordingKeyCommands();
        using var cts = new CancellationTokenSource();
        RespireKey[] array = ["a", "b"];

        await keys.DeleteAsync(array, cts.Token);
        await Assert.That(keys.LastOverload).IsEqualTo(Overload.WithToken);
        await Assert.That(keys.LastKeyCount).IsEqualTo(2);
        await Assert.That(keys.LastToken).IsEqualTo(cts.Token);

        ReadOnlySpan<RespireKey> span = array.AsSpan(0, 1);
        await keys.DeleteAsync(span, cts.Token);
        await Assert.That(keys.LastOverload).IsEqualTo(Overload.WithToken);
        await Assert.That(keys.LastKeyCount).IsEqualTo(1);
        await Assert.That(keys.LastToken).IsEqualTo(cts.Token);
    }

    [Test]
    public async Task ResolutionMatrix_CompilesAcrossEveryFacet()
    {
        // The assertion is the compile itself: <see cref="CompileCoverage"/> exercises the
        // (items, token) form of every multi-item command on both target frameworks.
        var coverage = CompileCoverage;
        await Assert.That(coverage).IsNotNull();
    }

    [Test]
    public async Task SingleKeyDefaultCancellation_CompilesAcrossEveryKeyParamsOverload()
    {
        var coverage = CompileSingleKeyDefaultCancellation;
        await Assert.That(coverage).IsNotNull();
    }

    // Never executed: compiling this method on both frameworks is the regression check.
    // Keep default untyped so it could also be an expanded params key.
    private static void CompileSingleKeyDefaultCancellation(IRespireClient client, RespireClient concrete)
    {
        _ = client.DeleteAsync("a", default);
        _ = concrete.DeleteAsync("a", default);
        _ = client.CreateTransactionAsync("a", default);
        _ = concrete.CreateTransactionAsync("a", default);
        _ = client.Keys.DeleteAsync("a", default);
        _ = client.Keys.UnlinkAsync("a", default);
        _ = client.Keys.TouchAsync("a", default);
        _ = client.Strings.GetManyAsync("a", default);
        _ = client.Strings.GetManyAsync<int>("a", default);
        _ = client.Sets.IntersectAsync("a", default);
        _ = client.Sets.UnionAsync("a", default);
        _ = client.Sets.DifferenceAsync("a", default);
        _ = client.Sets.IntersectStoreAsync("dest", "a", default);
        _ = client.Sets.UnionStoreAsync("dest", "a", default);
        _ = client.Sets.DifferenceStoreAsync("dest", "a", default);
        _ = client.Sets.IntersectCountAsync("a", default);
        _ = client.Sets.IntersectCountAsync(1, "a", default);
        _ = client.Sets.DifferenceCountAsync("a", default);
        _ = client.Sets.DifferenceCountAsync(1, "a", default);
        _ = client.Sets.UnionCountAsync("a", default);
        _ = client.Sets.UnionCountAsync(new RespireSetUnionCountOptions(1), "a", default);
        _ = client.SortedSets.IntersectAsync("a", default);
        _ = client.SortedSets.UnionAsync("a", default);
        _ = client.SortedSets.DifferenceAsync("a", default);
        _ = client.SortedSets.IntersectStoreAsync("dest", "a", default);
        _ = client.SortedSets.UnionStoreAsync("dest", "a", default);
        _ = client.SortedSets.DifferenceStoreAsync("dest", "a", default);
        _ = client.SortedSets.IntersectCountAsync("a", default);
        _ = client.SortedSets.IntersectCountAsync(1, "a", default);
        _ = client.HyperLogLog.CountAsync("a", default);
        _ = client.HyperLogLog.MergeAsync("dest", "a", default);
        _ = client.Bitmaps.OperateAsync(RespireBitOperation.Or, "dest", "a", default);
    }

    /// <summary>
    /// Never executed. Each call must bind to the cancellation overload rather than fold the
    /// token into the params collection, on both net10.0 and net11.0.
    /// </summary>
    private static void CompileCoverage(IRespireClient client, CancellationToken token)
    {
        RespireKey[] keys = ["a", "b"];
        RespireValue[] values = ["x", "y"];
        string[] fields = ["f1", "f2"];
        (RespireKey Key, RespireValue Value)[] pairs = [("a", "x")];
        (string Field, RespireValue Value)[] fieldValues = [("f1", "x")];
        (RespireValue Member, double Score)[] entries = [("m", 1)];
        RespireGeoEntry[] geoEntries = [new RespireGeoEntry(0, 0, "m")];
        RespireBitFieldOperation[] operations = [RespireBitFieldOperation.Get(RespireBitFieldEncoding.Unsigned(8), RespireBitFieldOffset.Bits(0))];
        RespireStreamId[] ids = [new RespireStreamId("1-1")];
        var expiry = TimeSpan.FromMinutes(1);
        var expireAt = DateTimeOffset.UtcNow;

        _ = client.DeleteAsync(keys, token);

        _ = client.Keys.DeleteAsync(keys, token);
        _ = client.Keys.UnlinkAsync(keys, token);
        _ = client.Keys.TouchAsync(keys, token);

        _ = client.Strings.GetManyAsync(keys, token);
        _ = client.Strings.GetManyAsync<int>(keys, token);
        _ = client.Strings.SetManyAsync(pairs, token);
        _ = client.Strings.SetManyExpireAsync(expiry, pairs, token);
        _ = client.Strings.SetManyExpireAsync(expiry, RespireSetWhen.NotExists, pairs, token);
        _ = client.Strings.SetManyExpireAsync(expireAt, RespireSetWhen.Exists, pairs, token);
        _ = client.Strings.SetManyExpireAsync(RespireExpiry.Keep, RespireSetWhen.Exists, pairs, token);

        _ = client.Hashes.SetAsync("h", fieldValues, token);
        _ = client.Hashes.GetManyAsync("h", fields, token);
        _ = client.Hashes.RemoveAsync("h", fields, token);
        _ = client.Hashes.ExpiryAsync("h", fields, token);
        _ = client.Hashes.ExpireAsync("h", expiry, fields, token);
        _ = client.Hashes.ExpireAsync("h", expiry, RespireExpireWhen.Exists, fields, token);
        _ = client.Hashes.ExpireAsync("h", RespireExpiry.At(expireAt), fields, token);
        _ = client.Hashes.ExpireAsync("h", RespireExpiry.At(expireAt), RespireExpireWhen.Exists, fields, token);
        _ = client.Hashes.ExpireAsync("h", RespireExpiry.Persist, fields, token);
        _ = client.Hashes.GetAndRemoveAsync("h", fields, token);
        _ = client.Hashes.GetAndExpireAsync("h", expiry, fields, token);
        _ = client.Hashes.GetAndExpireAsync("h", RespireExpiry.At(expireAt), fields, token);
        _ = client.Hashes.GetAndExpireAsync("h", RespireExpiry.Persist, fields, token);
        _ = client.Hashes.SetExpireAsync("h", expiry, fieldValues, token);
        _ = client.Hashes.SetExpireAsync("h", expiry, RespireSetWhen.Exists, fieldValues, token);
        _ = client.Hashes.SetExpireAsync("h", RespireExpiry.At(expireAt), fieldValues, token);
        _ = client.Hashes.SetExpireAsync("h", RespireExpiry.At(expireAt), RespireSetWhen.Exists, fieldValues, token);

        _ = client.Lists.LeftPushAsync("l", values, token);
        _ = client.Lists.RightPushAsync("l", values, token);

        _ = client.Sets.AddAsync("s", values, token);
        _ = client.Sets.RemoveAsync("s", values, token);
        _ = client.Sets.IntersectAsync(keys, token);
        _ = client.Sets.UnionAsync(keys, token);
        _ = client.Sets.DifferenceAsync(keys, token);
        _ = client.Sets.IntersectStoreAsync("d", keys, token);
        _ = client.Sets.UnionStoreAsync("d", keys, token);
        _ = client.Sets.DifferenceStoreAsync("d", keys, token);

        _ = client.SortedSets.AddAsync("z", entries, token);
        _ = client.SortedSets.RemoveAsync("z", values, token);
        _ = client.SortedSets.ScoresManyAsync("z", values, token);
        _ = client.SortedSets.IntersectAsync(keys, token);
        _ = client.SortedSets.UnionAsync(keys, token);
        _ = client.SortedSets.DifferenceAsync(keys, token);
        _ = client.SortedSets.IntersectStoreAsync("d", keys, token);
        _ = client.SortedSets.UnionStoreAsync("d", keys, token);
        _ = client.SortedSets.DifferenceStoreAsync("d", keys, token);

        _ = client.HyperLogLog.AddAsync("hll", values, token);
        _ = client.HyperLogLog.CountAsync(keys, token);
        _ = client.HyperLogLog.MergeAsync("hll", keys, token);

        _ = client.Bitmaps.OperateAsync(RespireBitOperation.Or, "d", keys, token);
        _ = client.Bitmaps.FieldAsync("b", operations, token);
        _ = client.Bitmaps.FieldReadOnlyAsync("b", operations, token);

        _ = client.Geo.AddAsync("g", geoEntries, token);
        _ = client.Geo.AddAsync(
            "g", new RespireGeoAddOptions { When = RespireSetWhen.NotExists, Changed = true }, geoEntries, token);

        _ = client.Strings.SetManyExpireAsync(expiry, ("a", "x"), ("b", "y"));
        _ = client.Geo.AddAsync("g", new RespireGeoEntry(0, 0, "a"), new RespireGeoEntry(1, 1, "b"));
        _ = client.Geo.AddAsync(
            "g", new RespireGeoAddOptions { When = RespireSetWhen.NotExists },
            new RespireGeoEntry(0, 0, "a"), new RespireGeoEntry(1, 1, "b"));

        RespireChannel[] channels = ["a", "b"];
        _ = client.SubscribeAsync(["a", "b"]);
        _ = client.SubscribePatternAsync(["a:*", "b:*"]);
        _ = client.SubscribeShardedAsync(["a", "b"]);
        _ = client.CreateTransactionAsync("a", "b");
        _ = client.SubscribeAsync(channels, cancellationToken: token);
        _ = client.SubscribePatternAsync(channels, cancellationToken: token);
        _ = client.SubscribeShardedAsync(channels, cancellationToken: token);
        var subscriptionOptions = new RespireSubscriptionOptions(BufferSize: 32);
        _ = client.SubscribeAsync("a", subscriptionOptions, cancellationToken: token);
        _ = client.SubscribeAsync(channels, subscriptionOptions, cancellationToken: token);
        _ = client.SubscribePatternAsync("a:*", subscriptionOptions, cancellationToken: token);
        _ = client.SubscribePatternAsync(channels, subscriptionOptions, cancellationToken: token);
        _ = client.SubscribeShardedAsync("a", subscriptionOptions, cancellationToken: token);
        _ = client.SubscribeShardedAsync(channels, subscriptionOptions, cancellationToken: token);
        _ = client.CreateTransactionAsync(keys, token);
        _ = client.CreateTransactionAsync(keys.AsSpan(), token);
        _ = client.Geo.HashAsync("g", values, token);
        _ = client.Geo.PositionAsync("g", values, token);

        _ = client.Streams.AddAsync("st", fieldValues, token);
        _ = client.Streams.RemoveAsync("st", ids, token);
        _ = client.Streams.AcknowledgeAsync("st", "group", ids, token);
    }

    private static bool Matches(MethodInfo candidate, MethodInfo original, Type[] expected)
    {
        if (candidate.Name != original.Name
            || candidate.GetGenericArguments().Length != original.GetGenericArguments().Length
            || !TypesEquivalent(candidate.ReturnType, original.ReturnType))
        {
            return false;
        }

        var parameters = candidate.GetParameters();

        if (parameters.Length != expected.Length
            || parameters[^1].ParameterType != typeof(CancellationToken)
            || parameters[^1].IsOptional
            || parameters.Any(IsParamsSpan))
        {
            return false;
        }

        return !parameters.Where((parameter, index) => !TypesEquivalent(parameter.ParameterType, expected[index])).Any();
    }

    /// <summary>
    /// A <c>params ReadOnlySpan&lt;T&gt;</c> parameter — the only shape that cannot be followed by
    /// a token. <c>params T[]</c> methods are out of scope: callers can already pass an array.
    /// </summary>
    private static bool IsParamsSpan(ParameterInfo parameter)
        => parameter.ParameterType.IsGenericType
            && parameter.ParameterType.GetGenericTypeDefinition() == typeof(ReadOnlySpan<>)
            && parameter.GetCustomAttributes(inherit: false)
                .Any(static attribute => attribute.GetType().Name
                    is "ParamArrayAttribute" or "ParamCollectionAttribute");

    private static bool TypesEquivalent(Type left, Type right)
    {
        if (left == right)
        {
            return true;
        }
        // Method parameters are scoped to their overload, so match them by position.
        // Declaring-type parameters retain exact identity (handled above).
        if (left.IsGenericMethodParameter && right.IsGenericMethodParameter)
        {
            return left.GenericParameterPosition == right.GenericParameterPosition;
        }

        if (left.IsArray && right.IsArray)
        {
            return left.GetArrayRank() == right.GetArrayRank()
                && left.IsSZArray == right.IsSZArray
                && TypesEquivalent(left.GetElementType()!, right.GetElementType()!);
        }

        if ((left.IsByRef && right.IsByRef) || (left.IsPointer && right.IsPointer))
        {
            return TypesEquivalent(left.GetElementType()!, right.GetElementType()!);
        }

        return left.IsGenericType && right.IsGenericType
            && left.GetGenericTypeDefinition() == right.GetGenericTypeDefinition()
            && left.GetGenericArguments().Zip(right.GetGenericArguments())
                .All(pair => TypesEquivalent(pair.First, pair.Second));
    }

    [Test]
    public async Task TypeMatchingRejectsNameAndArrayShapeCollisions()
    {
        await Assert.That(TypesEquivalent(typeof(Task<int>), typeof(OtherNamespace.Task<int>))).IsFalse();
        await Assert.That(TypesEquivalent(typeof(int[]), typeof(int[,]))).IsFalse();
        await Assert.That(TypesEquivalent(typeof(int[]), typeof(int).MakeArrayType(1))).IsFalse();
        await Assert.That(TypesEquivalent(typeof(List<int>), typeof(List<string>))).IsFalse();
    }

    private static class OtherNamespace
    {
        public sealed class Task<T>
        {
        }
    }

    private static string Describe(Type type)
    {
        if (type.IsGenericParameter)
        {
            return $"T{type.GenericParameterPosition}";
        }

        if (type.IsArray)
        {
            return $"{Describe(type.GetElementType()!)}[]";
        }

        return type.IsGenericType
            ? $"{type.Name[..type.Name.IndexOf('`')]}<{string.Join(", ", type.GetGenericArguments().Select(Describe))}>"
            : type.FullName ?? type.Name;
    }

    private enum Overload
    {
        None,
        Params,
        WithToken,
    }

    /// <summary>Records which <c>DeleteAsync</c> overload the compiler picked.</summary>
    private sealed class RecordingKeyCommands : IRespireKeyCommands
    {
        public ValueTask<long> DeleteAsync(RespireKey key, CancellationToken cancellationToken)
            => DeleteAsync([key], cancellationToken);

        public ValueTask<long> UnlinkAsync(RespireKey key, CancellationToken cancellationToken)
            => UnlinkAsync([key], cancellationToken);

        public ValueTask<long> TouchAsync(RespireKey key, CancellationToken cancellationToken)
            => TouchAsync([key], cancellationToken);

        public ValueTask<string?[]> SortAsync(RespireKey key, RespireSortOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ValueTask<T?[]> SortAsync<T>(RespireKey key, RespireSortOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ValueTask<long> SortStoreAsync(RespireKey key, RespireKey destination, RespireSortOptions? options = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ValueTask<RespireKey?> RandomAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ValueTask<bool> MoveAsync(RespireKey key, int database, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public ValueTask<bool> MoveAsync(RespireKey key, int database, bool replace, CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Overload LastOverload
        {
            get; private set;
        }

        public int LastKeyCount
        {
            get; private set;
        }

        public CancellationToken LastToken
        {
            get; private set;
        }

        public ValueTask<long> DeleteAsync(params ReadOnlySpan<RespireKey> keys)
            => Record(Overload.Params, keys.Length, CancellationToken.None);

        public ValueTask<long> DeleteAsync(ReadOnlySpan<RespireKey> keys, CancellationToken cancellationToken)
            => Record(Overload.WithToken, keys.Length, cancellationToken);

        private ValueTask<long> Record(Overload overload, int keyCount, CancellationToken token)
        {
            LastOverload = overload;
            LastKeyCount = keyCount;
            LastToken = token;
            return new ValueTask<long>(keyCount);
        }

        public ValueTask<long> UnlinkAsync(params ReadOnlySpan<RespireKey> keys) => throw new NotSupportedException();

        public ValueTask<long> UnlinkAsync(ReadOnlySpan<RespireKey> keys, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public ValueTask<long> TouchAsync(params ReadOnlySpan<RespireKey> keys) => throw new NotSupportedException();

        public ValueTask<long> TouchAsync(ReadOnlySpan<RespireKey> keys, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public ValueTask<byte[]?> DumpAsync(RespireKey key, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<bool> RestoreAsync(RespireKey key, ReadOnlyMemory<byte> payload,
            RespireExpiry expiry = default, RespireRestoreOptions options = default, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<bool> ExistsAsync(RespireKey key, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<bool> ExpireAsync(
            RespireKey key,
            RespireExpiry expiry,
            RespireExpireWhen when = RespireExpireWhen.Always,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<RespireTtlResult> ExpiryAsync(RespireKey key, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<RespireExpiryTimeResult> ExpiryTimeAsync(RespireKey key, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<string?> EncodingAsync(RespireKey key, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<TimeSpan?> IdleTimeAsync(RespireKey key, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<long?> FrequencyAsync(RespireKey key, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<long?> ReferenceCountAsync(RespireKey key, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<RespireExpiryTimeResult> ExpiryTimeAsync(RespireKey key, RespireExpiryTimePrecision precision, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<RespireKeyType> TypeAsync(RespireKey key, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<bool> RenameAsync(
            RespireKey key, RespireKey newKey, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<bool> TryRenameAsync(
            RespireKey key, RespireKey newKey, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<bool> CopyAsync(
            RespireKey source,
            RespireKey destination,
            bool replace = false,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<RespireClusterScanPage> ScanClusterPageAsync(
            RespireClusterScanCursor cursor, string? match = null, RespireKeyType? type = null,
            int countHint = 250, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<RespireValkeyClusterScanPage> ScanValkeyClusterPageAsync(
            string cursor = "0", string? match = null, RespireKeyType? type = null,
            int countHint = 250, int? slot = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<RespireKeyScanPage> ScanPageAsync(
            string cursor = "0", string? match = null, RespireKeyType? type = null,
            int? countHint = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public ValueTask<bool> CopyAsync(
            RespireKey source, RespireKey destination, int destinationDatabase, bool replace = false,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public IAsyncEnumerable<string> ScanAsync(
            string? match = null,
            RespireKeyType? type = null,
            int countHint = 250,
            CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
