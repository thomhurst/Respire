using System.Reflection;
using System.Text;
using Respire.Commands;
using Respire.Networking;
using Respire.Protocol;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Protocol;

public class VerbHeaderTests
{
    [Test]
    public async Task EveryVerbWritesTheArrayHeaderAndVerbForEveryArgumentCount()
    {
        var verbs = typeof(Verbs).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(static field => field.FieldType == typeof(Verb))
            .Select(static field => (Verb)field.GetValue(null)!)
            .Concat(RespireCommands.All.ToArray().Select(static command => command.Verb))
            .Append(new Verb(-1, "ONE", "TWO", "THREE", "FOUR"))
            .Append(new Verb(-1, "ONE", "TWO", "THREE", "FOUR", "FIVE", "SIX", "SEVEN", "EIGHT", "NINE"))
            .ToArray();

        foreach (var verb in verbs)
        {
            // Three passes: the first writes without frames, the second builds them and the third reuses them.
            for (var pass = 0; pass < 3; pass++)
            {
                for (var argumentCount = 0; argumentCount <= 12; argumentCount++)
                {
                    var expected = Encoding.ASCII.GetBytes($"*{verb.Tokens + argumentCount}\r\n")
                        .Concat(verb.Bulk).ToArray();

                    await Assert.That(Write(verb, argumentCount).SequenceEqual(expected)).IsTrue()
                        .Because($"{Encoding.ASCII.GetString(verb.Bulk)} with {argumentCount} arguments");
                }
            }
        }
    }

    [Test]
    public async Task FixedArityCommandsKeepTheirWireForm()
    {
        await AssertFrame(new Cmd(Verbs.RandomKey), "*1\r\n$9\r\nRANDOMKEY\r\n");
        await AssertFrame(new Cmd1(Verbs.Get, "k"), "*2\r\n$3\r\nGET\r\n$1\r\nk\r\n");
        await AssertFrame(new Cmd2(Verbs.HGet, "k", "f"), "*3\r\n$4\r\nHGET\r\n$1\r\nk\r\n$1\r\nf\r\n");
        await AssertFrame(new Cmd1(Verbs.ScriptLoad, "s"), "*3\r\n$6\r\nSCRIPT\r\n$4\r\nLOAD\r\n$1\r\ns\r\n");
        await AssertFrame(new Cmd5(Verbs.Get, "1", "2", "3", "4", "5"),
            "*6\r\n$3\r\nGET\r\n$1\r\n1\r\n$1\r\n2\r\n$1\r\n3\r\n$1\r\n4\r\n$1\r\n5\r\n");
        await AssertFrame(new CmdN(Verbs.Del, ["a", "b", "c", "d", "e", "f", "g", "h", "i", "j"]),
            "*11\r\n$3\r\nDEL\r\n" + string.Concat("abcdefghij".Select(static key => $"$1\r\n{key}\r\n")));
        await AssertFrame(new Cmd1(new Verb(-1, "ONE", "TWO", "THREE", "FOUR"), "x"),
            "*5\r\n$3\r\nONE\r\n$3\r\nTWO\r\n$5\r\nTHREE\r\n$4\r\nFOUR\r\n$1\r\nx\r\n");
    }

    [Test]
    public async Task IncrementCommandsChooseTheirVerbFromTheDelta()
    {
        var one = new IncrementCommand(Verbs.Incr, Verbs.IncrBy, "k", 1);
        var by = new IncrementCommand(Verbs.Decr, Verbs.DecrBy, "k", 42);

        await AssertFrame(one, "*2\r\n$4\r\nINCR\r\n$1\r\nk\r\n");
        await AssertFrame(by, "*3\r\n$6\r\nDECRBY\r\n$1\r\nk\r\n$2\r\n42\r\n");
        await Assert.That(one.RetryCategory).IsEqualTo(Verbs.Incr.RetryCategory);
        await Assert.That(by.RetryCategory).IsEqualTo(Verbs.DecrBy.RetryCategory);
        await Assert.That(one.GetWriteSizeHint()).IsEqualTo(CommandWriteSizeHint.For(Verbs.Incr, ((RespireValue)"k").GetWriteSizeHint()));
    }

    [Test]
    public async Task SetCommandsKeepTheirWireForm()
    {
        await AssertFrame(new SetCommand("k", "v", RespireExpiry.None, RespireSetWhen.Always, returnOld: false),
            "*3\r\n$3\r\nSET\r\n$1\r\nk\r\n$1\r\nv\r\n");
        await AssertFrame(new SetCommand("k", "v", RespireExpiry.In(TimeSpan.FromMilliseconds(1500)), RespireSetWhen.NotExists, returnOld: true),
            "*7\r\n$3\r\nSET\r\n$1\r\nk\r\n$1\r\nv\r\n$2\r\nPX\r\n$4\r\n1500\r\n$2\r\nNX\r\n$3\r\nGET\r\n");
        await AssertFrame(new SetCommand("k", "v", RespireExpiry.Keep, RespireSetWhen.Exists, returnOld: false),
            "*5\r\n$3\r\nSET\r\n$1\r\nk\r\n$1\r\nv\r\n$2\r\nXX\r\n$7\r\nKEEPTTL\r\n");
        await AssertFrame(new GetExCommand("k", RespireExpiry.Persist), "*3\r\n$5\r\nGETEX\r\n$1\r\nk\r\n$7\r\nPERSIST\r\n");
        await AssertFrame(new GetExCommand("k", RespireExpiry.In(TimeSpan.FromMilliseconds(7))),
            "*4\r\n$5\r\nGETEX\r\n$1\r\nk\r\n$2\r\nPX\r\n$1\r\n7\r\n");
    }

    [Test]
    public async Task CallerSuppliedDescriptorsHaveNoVerb()
    {
        RespireCommand command = "NOT.A.REAL.COMMAND";

        await Assert.That(command.IsCallerSupplied).IsTrue();
        await Assert.That(command.CursorArgumentIndex).IsEqualTo(-1);
        await Assert.That(command.ReadKind).IsEqualTo(ReadCommandKind.None);
        await Assert.That(command.RetryCategory).IsEqualTo(RespireCommandRetryCategory.Never);
        await Assert.That(command.CacheMetadata.IsInitialized).IsFalse();
        await Assert.That(() => command.Verb).Throws<InvalidOperationException>();
    }

    private static async Task AssertFrame<TCommand>(TCommand command, string expected)
        where TCommand : struct, IRespCommand
        => await Assert.That(Encoding.ASCII.GetString(Serialize(command))).IsEqualTo(expected);

    private static byte[] Write(Verb verb, int argumentCount)
    {
        var buffer = new WriteBuffer(64);

        try
        {
            var writer = new RespWriter(buffer);
            verb.WriteHeader(ref writer, argumentCount);
            writer.Complete();
            return buffer.WrittenMemory.ToArray();
        }
        finally
        {
            buffer.Release();
        }
    }

    private static byte[] Serialize<TCommand>(TCommand command)
        where TCommand : struct, IRespCommand
    {
        var buffer = new WriteBuffer(64);

        try
        {
            var writer = new RespWriter(buffer);
            command.Write(ref writer);
            writer.Complete();
            return buffer.WrittenMemory.ToArray();
        }
        finally
        {
            buffer.Release();
        }
    }
}
