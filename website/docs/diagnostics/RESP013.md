---
title: RESP013 — Create scripts from constant source
description: Pass changing values through KEYS and ARGV instead of building Lua source at run time.
---

# RESP013: create scripts from constant source

The bundled analyzer warns when `RespireScript.Create` receives Lua source that
is built at run time. The server compiles and caches every distinct script body
it runs. A source that changes per call loads a new script each time, so every
call pays for `EVAL` and a compile instead of a cached `EVALSHA`. Before Redis
7.4, the server keeps every one of those scripts until `SCRIPT FLUSH` or a
restart, so memory grows without bound. Redis 7.4 and later evict the least
recently used scripts loaded through `EVAL` once there are more than 500, which
bounds the memory but also pushes out the scripts your application reuses.

The analyzer flags these source expressions when they are not compile-time
constants:

- interpolated strings, such as `$"return {limit}"`
- string concatenation, such as `"return '" + field + "'"`
- `string.Format`, `string.Concat`, `string.Join` and `string.Replace`

Static field and property initializers and static constructors are not flagged,
because they run once per type. A lambda or local function inside them is still
checked. Source read from a variable, parameter or other method call is not
analyzed, so a script loaded from a file or resource does not warn.

```csharp
// Create once, for example in a static readonly field, and reuse it.
var increment = RespireScript.Create("return redis.call('INCRBY', KEYS[1], ARGV[1])");

async Task IncrementAsync(IRespireClient client, string key, int amount)
{
    // RESP013: a new server-side script for every amount.
    var perCall = RespireScript.Create($"return redis.call('INCRBY', KEYS[1], {amount})");
    await client.Scripts.ExecuteIntegerAsync(perCall, key);

    // Pass the value as an argument instead.
    await client.Scripts.ExecuteIntegerAsync(increment, key, [amount]);
}
```

Pass key names in `KEYS` and other values in `ARGV`. Keys in `KEYS` also get the
client's key prefix and route the command in Cluster. No automatic code
fix is offered, because moving a value into `ARGV` changes the Lua source and
its argument handling.

When the source varies over a small, fixed set, such as a few feature switches,
create each variant once and reuse it. Suppress locally with
`#pragma warning disable RESP013` / `restore RESP013`, or configure the warning
in `.editorconfig`:

```ini
dotnet_diagnostic.RESP013.severity = suggestion
```
