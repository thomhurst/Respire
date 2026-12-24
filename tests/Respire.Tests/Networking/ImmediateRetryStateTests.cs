using System.Runtime.CompilerServices;
using Respire.Commands;
using Respire.Internal;
using Respire.Protocol;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

public class ImmediateRetryStateTests
{
    [Test]
    public async Task SnapshotOwnsBytesAndSlotUntilReturn()
    {
        var key = "{old}key"u8.ToArray();
        var command = new Cmd1(Verbs.StrLen, (RespireValue)key);
        command.TryGetClusterSlot(out var expectedSlot);
        var state = ImmediateRetryState.Rent(in command);

        try
        {
            var frame = state.Frame.ToArray();
            "{new}key"u8.CopyTo(key);
            await Assert.That(state.Frame.ToArray()).IsEquivalentTo(frame);
            await Assert.That(state.TryGetClusterSlot(out var slot)).IsTrue();
            await Assert.That(slot).IsEqualTo(expectedSlot);
            state.Accepted();
            await Assert.That(state.Retries).IsEqualTo(0);
            state.IsRetry = true;
            state.Accepted();
            await Assert.That(state.Retries).IsEqualTo(1);
        }
        finally { state.Return(); }
    }

    [Test]
    [NotInParallel] // Inspects a state after returning it to the process-wide pool that client retries also rent from.
    [Arguments(8)]
    [Arguments(100_000)]
    public async Task ReturnClearsPayloadAndState(int payloadSize)
    {
        var payload = new byte[payloadSize];
        Array.Fill(payload, (byte)'x');
        var command = new Cmd2(Verbs.Set, "key", (RespireValue)payload);
        var state = ImmediateRetryState.Rent(in command);
        var frame = state.Frame;
        state.IsRetry = true;
        state.Accepted();
        state.Return();
        await Assert.That(frame.Span.IndexOfAnyExcept((byte)0)).IsEqualTo(-1);
        await Assert.That(state.Frame.Length).IsEqualTo(0);
        await Assert.That(state.IsRetry).IsFalse();
        await Assert.That(state.AcceptedAttempt).IsFalse();
        await Assert.That(state.Retries).IsEqualTo(0);
        await Assert.That(state.TryGetClusterSlot(out _)).IsFalse();
    }

    [Test]
    [NotInParallel] // Inspects a state after returning it to the process-wide pool that client retries also rent from.
    public async Task RentalHoldsTheTypedCommandUntilReturn()
    {
        var command = new Cmd1(Verbs.StrLen, "key");
        var state = ImmediateRetryState.Rent(in command);
        await Assert.That(state.TryGetArgument(0, out var argument) && argument.ToString() == "key").IsTrue();
        await Assert.That(state.TryGetPrimaryKey(out var key) && key.ToString() == "key").IsTrue();
        await Assert.That(state.ReadKind).IsEqualTo(command.ReadKind);
        await Assert.That(state.RetryCategory).IsEqualTo(((IRespCommand)command).RetryCategory);
        await Assert.That(state.GetCacheMutation("STRLEN")).IsEqualTo(RespireCacheMutation.ReadOnly);
        state.Return();
    }

    [Test]
    [NotInParallel] // Inspects a state after returning it to its process-wide pool.
    public async Task ReturnReleasesTheTypedCommand()
    {
        var state = ImmediateRetryState.Rent(new ProbeCommand("key"));
        await Assert.That(state.TryGetPrimaryKey(out _)).IsTrue();
        state.Return();
        // The pool must not keep the caller's arguments alive.
        await Assert.That(state.TryGetPrimaryKey(out _)).IsFalse();
    }

    [Test]
    [NotInParallel] // Needs the same pooled state for all three rentals.
    public async Task SerializationFailureDoesNotPoisonTheNextRental()
    {
        // Each command type has its own pool, so every rental uses the same type. No await separates
        // the rentals: the pool can prefer the current thread's last returned state.
        var original = ImmediateRetryState.Rent(new ProbeCommand("first"));
        original.Return();
        InvalidOperationException? failure = null;

        try
        {
            ImmediateRetryState.Rent(new ProbeCommand("secret", fail: true));
        }
        catch (InvalidOperationException error)
        {
            failure = error;
        }

        var failedStateHoldsKey = original.TryGetPrimaryKey(out _);
        var state = ImmediateRetryState.Rent(new ProbeCommand("key"));

        try
        {
            await Assert.That(failure).IsNotNull();
            await Assert.That(failedStateHoldsKey).IsFalse();
            await Assert.That(ReferenceEquals(state, original)).IsTrue();
            await Assert.That(System.Text.Encoding.ASCII.GetString(state.Frame.Span)).IsEqualTo("key");
        }
        finally { state.Return(); }
    }

    [Test]
    public async Task ConcurrentRentalsHaveIndependentFramesAndCounters()
    {
        var first = ImmediateRetryState.Rent(new Cmd1(Verbs.StrLen, "first"));
        var second = ImmediateRetryState.Rent(new Cmd1(Verbs.StrLen, "second"));

        try
        {
            first.IsRetry = true;
            first.Accepted();
            await Assert.That(ReferenceEquals(first, second)).IsFalse();
            await Assert.That(second.Retries).IsEqualTo(0);
            await Assert.That(System.Text.Encoding.ASCII.GetString(first.Frame.Span)).Contains("first");
            await Assert.That(System.Text.Encoding.ASCII.GetString(second.Frame.Span)).Contains("second");
        }
        finally { first.Return(); second.Return(); }
    }

    [Test]
    [NotInParallel] // The no-GC measurement region is process-wide.
    public async Task WarmedSnapshotOwnershipAllocatesNothing()
    {
        var command = new Cmd1(Verbs.StrLen, "key");
        Measure(in command, false);
        Measure(in command, true);
        MeasurePreviousSnapshot(in command);
        var measured = AllocationMeasurement.WithoutConcurrentGc(() =>
            (Bytes: Measure(in command, false), Control: Measure(in command, true),
                Previous: MeasurePreviousSnapshot(in command)));
        Console.WriteLine($"Retry snapshot ownership: {measured}");
        await Assert.That(measured.Bytes).IsEqualTo(0L);
        await Assert.That(measured.Control).IsGreaterThanOrEqualTo(37_000L);
        await Assert.That(measured.Previous).IsGreaterThan(0L);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long Measure(in Cmd1 command, bool control)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();

        for (var i = 0; i < 1000; i++)
        {
            var state = ImmediateRetryState.Rent(in command);
            state.Return();

            if (control)
            {
                GC.KeepAlive(new byte[37]);
            }
        }

        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long MeasurePreviousSnapshot(in Cmd1 command)
    {
        var before = GC.GetAllocatedBytesForCurrentThread();

        for (var i = 0; i < 1000; i++)
        {
            var frame = SnapshotCommand.Create(in command, captureCacheMetadata: false);

            if (frame.GetWriteSizeHint() == 0)
            {
                throw new InvalidOperationException("Missing snapshot.");
            }
        }

        return GC.GetAllocatedBytesForCurrentThread() - before;
    }

    private readonly struct ProbeCommand(string? key, bool fail = false) : IRespCommand
    {
        public ReadCommandKind ReadKind => ReadCommandKind.None;

        public bool TryGetPrimaryKey(out RespireValue value)
        {
            value = key is null ? default : key;
            return key is not null;
        }

        public void Write(ref RespWriter writer)
        {
            writer.WriteRaw(System.Text.Encoding.ASCII.GetBytes(key!));

            if (fail)
            {
                throw new InvalidOperationException("Serialization failed.");
            }
        }
    }
}
