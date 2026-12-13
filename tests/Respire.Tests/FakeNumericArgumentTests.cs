using Respire.Testing;
using Respire.TestSupport;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests;

public class FakeNumericArgumentTests
{
    [Test]
    [Arguments("BLMOVEM", "ERR timeout is not a valid nonnegative number or is out of range")]
    [Arguments("BZMOVE", "ERR timeout is not a float or out of range")]
    public async Task BlockingMovesRejectNulBeforeWaitingOrMoving(string command, string error)
    {
        await using var server = new RespireFakeServer();
        await using var session = await TestRespSession.ConnectAsync(server.CreateOptions());

        string[] Move(string timeout) => command == "BLMOVEM"
            ? [command, "src", "dst", "LEFT", "RIGHT", timeout]
            : [command, "src", "dst", "MIN", timeout];

        using var expired = await session.CommandAsync(Move("0.02"));
        await Assert.That(expired.IsNull).IsTrue();

        using var empty = await session.CommandAsync(Move("0\0")).WaitAsync(TimeSpan.FromSeconds(2));
        await Assert.That(empty.GetErrorMessage()).IsEqualTo(error);

        using var added = command == "BLMOVEM"
            ? await session.CommandAsync("RPUSH", "src", "item")
            : await session.CommandAsync("ZADD", "src", "1", "item");
        using var populated = await session.CommandAsync(Move("1.5\0\0"));
        await Assert.That(populated.GetErrorMessage()).IsEqualTo(error);

        using var moved = await session.CommandAsync(Move("0.5"));
        await Assert.That(moved.IsNull).IsFalse();
        await Assert.That(moved.IsError).IsFalse();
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
