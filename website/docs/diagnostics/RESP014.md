---
title: RESP014 — Use RespireLexBound members for Redis range syntax
description: A string such as "(a", "-" or "+" becomes an inclusive bound for that exact member, not Redis range syntax.
---

# RESP014: use RespireLexBound members for Redis range syntax

A string converts to an inclusive `RespireLexBound` for exactly that member.
Respire adds the `[` prefix itself and does not read Redis range syntax inside
the string. If you write the bound the way you would in `redis-cli`, the query
still runs, but over a different range:

| You write | Respire sends | What you meant | Use instead |
| --- | --- | --- | --- |
| `"(ccc"` | `[(ccc` | exclude `ccc` | `RespireLexBound.Exclusive("ccc")` |
| `"[ccc"` | `[[ccc` | include `ccc` | `RespireLexBound.Inclusive("ccc")` or `"ccc"` |
| `"-"` | `[-` | negative infinity | `RespireLexBound.Min` |
| `"+"` | `[+` | positive infinity | `RespireLexBound.Max` |

The bundled analyzer warns when a constant string that starts with `(` or `[`,
or equals `-` or `+`, converts to a `RespireLexBound`. This covers the implicit
conversion and the `RespireLexRange(string, string)` constructor.

```csharp
async Task ReadAsync(IRespireClient redis)
{
    // RESP014: sends ZRANGE names [- [(m BYLEX.
    var wrong = new RespireLexRange("-", "(m");

    // Sends ZRANGE names - (m BYLEX.
    var right = new RespireLexRange(RespireLexBound.Min, RespireLexBound.Exclusive("m"));
    string[] names = await redis.SortedSets.RangeByLexAsync("names", right);
}
```

The code fix replaces the string with the matching `RespireLexBound` member.
Strings built at run time are not analyzed. Explicit calls such as
`RespireLexBound.Inclusive("(a")` are not flagged, because they state that the
member itself starts with `(`. Use them when your members really start with
those characters.

Suppress locally with `#pragma warning disable RESP014` / `restore RESP014`, or
configure the warning in `.editorconfig`:

```ini
dotnet_diagnostic.RESP014.severity = suggestion
```
