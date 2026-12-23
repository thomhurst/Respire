using System.Globalization;
using System.Text;
using Respire.Json;
using TUnit.Assertions;
using TUnit.Assertions.Enums;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

/// <summary>Checks the exact arguments each low-level JSON command method sends through a key-prefixed client.</summary>
public class RespireJsonCommandWireTests
{
    [Test]
    public async Task WriteCommandsSendExactArguments()
    {
        await AssertSentAsync(json => json.ClearAsync("doc", "$.a"),
            "JSON.CLEAR", "tenant:doc", "$.a");
        await AssertSentAsync(json => json.ArrayAppendAsync("doc", "$.a", ["\"one value\""]),
            "JSON.ARRAPPEND", "tenant:doc", "$.a", "\"one value\"");
        await AssertSentAsync(json => json.ArrayAppendAsync("doc", "$.a", ["1", "\"two\"", "{\"b\":3}"]),
            "JSON.ARRAPPEND", "tenant:doc", "$.a", "1", "\"two\"", "{\"b\":3}");
        await AssertSentAsync(json => json.ArrayInsertAsync("doc", "$.a", -2, ["\"one value\""]),
            "JSON.ARRINSERT", "tenant:doc", "$.a", "-2", "\"one value\"");
        await AssertSentAsync(json => json.ArrayInsertAsync("doc", "$.a", 4, ["1", "\"two\"", "{\"b\":3}"]),
            "JSON.ARRINSERT", "tenant:doc", "$.a", "4", "1", "\"two\"", "{\"b\":3}");
        await AssertSentAsync(json => json.ArrayPopAsync("doc", "$.a", -1),
            "JSON.ARRPOP", "tenant:doc", "$.a", "-1");
        await AssertSentAsync(json => json.ArrayTrimAsync("doc", "$.a", 1, -2),
            "JSON.ARRTRIM", "tenant:doc", "$.a", "1", "-2");
        await AssertSentAsync(json => json.NumberMultiplyByAsync("doc", "$.a", 3),
            "JSON.NUMMULTBY", "tenant:doc", "$.a", "3");
        await AssertSentAsync(json => json.StringAppendAsync("doc", "$.a", "\" more text\""),
            "JSON.STRAPPEND", "tenant:doc", "$.a", "\" more text\"");
        await AssertSentAsync(json => json.ToggleAsync("doc", "$.a"),
            "JSON.TOGGLE", "tenant:doc", "$.a");
    }

    [Test]
    public async Task ReadCommandsSendExactArguments()
    {
        await AssertSentAsync(json => json.ArrayIndexAsync("doc", "$.a", "\"a value\"", 1, -2),
            "JSON.ARRINDEX", "tenant:doc", "$.a", "\"a value\"", "1", "-2");
        await AssertSentAsync(json => json.ObjectKeysAsync("doc", "$.a"),
            "JSON.OBJKEYS", "tenant:doc", "$.a");
        await AssertSentAsync(json => json.ObjectLengthAsync("doc", "$.a"),
            "JSON.OBJLEN", "tenant:doc", "$.a");
        await AssertSentAsync(json => json.StringLengthAsync("doc", "$.a"),
            "JSON.STRLEN", "tenant:doc", "$.a");
        await AssertSentAsync(json => json.TypeAsync("doc", "$.a"),
            "JSON.TYPE", "tenant:doc", "$.a");
        await AssertSentAsync(json => json.ResponseAsync("doc", "$.a"),
            "JSON.RESP", "tenant:doc", "$.a");
    }

    [Test]
    public async Task NumberMultiplyBySendsADecimalPointUnderADecimalCommaCulture()
    {
        var previous = CultureInfo.CurrentCulture;

        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
            await Assert.That(1.5.ToString()).IsEqualTo("1,5");

            await AssertSentAsync(json => json.NumberMultiplyByAsync("doc", "$.a", 1.5),
                "JSON.NUMMULTBY", "tenant:doc", "$.a", "1.5");
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    private static async Task AssertSentAsync(
        Func<IRespireJsonCommands, ValueTask<RespireResult>> execute, params string[] expected)
    {
        await using var server = new FakeRespServer(FakeRespServer.OkReply);
        await using var client = await FakeRespServer.ConnectClientAsync(server.Port);

        using (await execute(client.WithKeyPrefix("tenant:").Json.Commands))
        {
        }

        var sent = server.ReceivedArguments
            .Select(arguments => arguments.Select(Encoding.UTF8.GetString).ToArray())
            .Single(arguments => arguments[0].StartsWith("JSON.", StringComparison.Ordinal));
        await Assert.That(sent).IsEquivalentTo(expected, CollectionOrdering.Matching);
    }
}
