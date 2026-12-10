---
title: Bitmaps and bit fields
description: Read and combine bitmap values and store packed integer fields.
---

# Bitmaps and bit fields

`redis.Bitmaps` is part of the core `Respire` package. Redis stores bitmaps in string values,
or in native bitmaps on Redis 8.12 servers configured for them;
bit offsets start at zero. Large offsets can grow the stored string substantially.

```csharp
await using var redis = await RespireClient.ConnectAsync("redis://localhost:6379");
bool previous = await redis.Bitmaps.SetAsync("{activity}:today", 42, true);
bool active = await redis.Bitmaps.GetAsync("{activity}:today", 42);
long count = await redis.Bitmaps.SetBitCountAsync("{activity}:today");
long? firstActive = await redis.Bitmaps.PositionAsync("{activity}:today", true);
```

`SetAsync` returns the previous bit. Range overloads of `SetBitCountAsync` and
`PositionAsync` use inclusive byte offsets by default, including on Redis 6.2.
Choose `RespireBitIndexUnit.Bit` for bit offsets (Redis 7+). `PositionAsync` always
returns a zero-based bit offset, or `null` when Redis finds no match.

When searching for a clear bit on an existing bitmap without an end bound, Redis can
return the first bit past the stored data. For example, an unbounded search on a
single `0xff` byte returns `8`, while a search bounded to byte 0 returns `null`.
On a missing key, a clear-bit search returns `0` even if the start is greater than
zero. A set-bit search on a missing key returns `null`.

## List every matching offset

`PositionsAsync` returns the offsets of all set bits, or all clear bits, in an inclusive
range. It sends `BITRANGEINTARRAY` and needs Redis 8.12 or later. It reads values stored
as strings and native bitmaps.

This read is an optional capability. The built-in `Bitmaps` facet implements
`IRespireBitmapPositionsCommands`; check for it, because a custom decorator of
`IRespireBitmapCommands` might not:

```csharp
await using var redis = await RespireClient.ConnectAsync("redis://localhost:6379");

if (redis.Bitmaps is not IRespireBitmapPositionsCommands bitmaps)
{
    throw new NotSupportedException("This Bitmaps facet cannot list bit offsets.");
}

long[] active = await bitmaps.PositionsAsync("{activity}:today", true, 0, -1);
long[] firstIdle = await bitmaps.PositionsAsync(
    "{activity}:today", false, 0, 1023, RespireBitIndexUnit.Bit, limit: 10);
```

- `value` selects set bits (`true`) or clear bits (`false`, the `ZEROS` option).
- `start` and `end` are byte indexes by default. Pass `RespireBitIndexUnit.Bit` for bit
  indexes. Negative indexes count from the end of the value.
- The result holds zero-based bit offsets in ascending order. A missing key returns an empty
  array.
- `limit` caps how many offsets Redis finds. With byte indexes, Redis finishes the byte that
  holds the last match, so the result can hold more offsets than `limit`. Use bit indexes for
  an exact cap. A limit of `0` returns an empty array.
- Batch and transaction `Bitmaps` facets implement `IRespireBatchBitmapPositionsCommands`,
  which queues `Positions`.

## Combine bitmaps

```csharp
await using var redis = await RespireClient.ConnectAsync("redis://localhost:6379");
long bytes = await redis.Bitmaps.OperateAsync(
    RespireBitOperation.Or, "{activity}:week", "{activity}:today", "{activity}:yesterday");
```

`OperateAsync` returns the destination's byte length, not its set-bit count. `And`, `Or`,
`Xor`, and `Not` map to `BITOP`; `Not` takes exactly one source. Redis 8.2+ also supports
`Diff`, `Diff1`, `AndOr`, and `One`. All source and destination keys must share a Cluster
slot after prefixing. Member bit offsets are unaffected by key prefixes.

## Packed integer fields

`FieldAsync` sends `BITFIELD` (Redis 3.2+). `FieldReadOnlyAsync` sends `BITFIELD_RO`
(Redis 6+) and accepts only `Get` operations.

```csharp
await using var redis = await RespireClient.ConnectAsync("redis://localhost:6379");
var encoding = RespireBitFieldEncoding.Unsigned(8);
var offset = RespireBitFieldOffset.Fields(0);
long?[] results = await redis.Bitmaps.FieldAsync("counters",
    RespireBitFieldOperation.SetOverflow(RespireBitFieldOverflow.Fail),
    RespireBitFieldOperation.Increment(encoding, offset, 1),
    RespireBitFieldOperation.Get(encoding, offset));
```

Use `Signed(1..64)` or `Unsigned(1..63)` for the encoding. `Bits(n)` is an absolute bit
offset; `Fields(n)` multiplies the index by the encoding width. `Set` returns the old
value, `Increment` the new value, and `Get` the current value. `SetOverflow` changes
subsequent writes and has no result element. `Fail` returns `null` on overflow and leaves
that field unchanged. Redis can still create or extend the backing string with zero-filled
bytes to make room for the field. `Wrap` and `Saturate` select the other overflow behaviors.

The `batch.Bitmaps` and `transaction.Bitmaps` facets queue these operations without the
`Async` suffix. See [batches and transactions](../guides/batches-and-transactions.md).
