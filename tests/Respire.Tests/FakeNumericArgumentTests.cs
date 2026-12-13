using Respire.Testing;
using Respire.TestSupport;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests;

public class FakeNumericArgumentTests
{
    [Test]
    [Arguments("BLMOVEM", "0.02", "0.5")]
    [Arguments("BZMOVE", "0.02", "0.5")]
    [Arguments("BLMOVEM", "0x1p-6", "0x1p0")]
    [Arguments("BZMOVE", "0x1p-6", "0x1p0")]
    public async Task BlockingMovesValidateTimeoutsBeforeWaitingOrMoving(string command, string wait, string move)
    {
        const string Error = "ERR timeout is not a float or out of range";
        await using var server = new RespireFakeServer();
        await using var session = await TestRespSession.ConnectAsync(server.CreateOptions());

        string[] Move(string timeout) => command == "BLMOVEM"
            ? [command, "src", "dst", "LEFT", "RIGHT", timeout]
            : [command, "src", "dst", "MIN", timeout];

        using var expired = await session.CommandAsync(Move(wait)).WaitAsync(TimeSpan.FromSeconds(2));
        await Assert.That(expired.IsNull).IsTrue();

        foreach (string timeout in new[] { "0\0", " 0", "0 ", "0x1p", "0x1p0\0", " 0x1p0", "0x1p0 ", "0x1p-2000" })
        {
            using var empty = await session.CommandAsync(Move(timeout)).WaitAsync(TimeSpan.FromSeconds(2));
            await Assert.That(empty.GetErrorMessage()).IsEqualTo(Error);
        }

        using var added = command == "BLMOVEM"
            ? await session.CommandAsync("RPUSH", "src", "item")
            : await session.CommandAsync("ZADD", "src", "2", "item");

        foreach (string timeout in new[] { "1.5\0\0", " 1", "1 ", "\t1", "1\r", "\n1", "1\v", "\f1" })
        {
            using var populated = await session.CommandAsync(Move(timeout));
            await Assert.That(populated.GetErrorMessage()).IsEqualTo(Error);
        }

        foreach (string timeout in new[] { "-1", "-0x1p0" })
        {
            using var negative = await session.CommandAsync(Move(timeout));
            await Assert.That(negative.GetErrorMessage()).IsEqualTo("ERR timeout is negative");
        }

        using var source = command == "BLMOVEM"
            ? await session.CommandAsync("LINDEX", "src", "0")
            : await session.CommandAsync("ZSCORE", "src", "item");
        await Assert.That(source.AsString()).IsEqualTo(command == "BLMOVEM" ? "item" : "2");
        using var absent = await session.CommandAsync("EXISTS", "dst");
        await Assert.That(absent.AsInteger()).IsEqualTo(0);

        using var moved = await session.CommandAsync(Move(move));
        await Assert.That(moved.IsNull).IsFalse();
        await Assert.That(moved.IsError).IsFalse();

        using var destination = command == "BLMOVEM"
            ? await session.CommandAsync("LINDEX", "dst", "0")
            : await session.CommandAsync("ZSCORE", "dst", "item");
        await Assert.That(destination.AsString()).IsEqualTo(command == "BLMOVEM" ? "item" : "2");
    }

    [Test]
    public async Task ArrayIndexesRejectTrailingNulsWithoutOverwritingValues()
    {
        await using var server = new RespireFakeServer();
        await using var session = await TestRespSession.ConnectAsync(server.CreateOptions());
        using var added = await session.CommandAsync("ARSET", "a", "1", "original");

        foreach (string index in new[] { "1\0", "1\0\0" })
        {
            using var write = await session.CommandAsync("ARSET", "a", index, "replacement");
            using var read = await session.CommandAsync("ARGET", "a", index);
            using var original = await session.CommandAsync("ARGET", "a", "1");
            await Assert.That(write.GetErrorMessage()).IsEqualTo("ERR value is not an integer or out of range");
            await Assert.That(read.GetErrorMessage()).IsEqualTo("ERR value is not an integer or out of range");
            await Assert.That(original.AsString()).IsEqualTo("original");
        }
    }
}
