using Respire.Commands;
using Respire.Internal;
using Respire.Networking;
using Respire.Protocol;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Protocol;

public class ErasedCommandTests
{
    [Test]
    public async Task ForwardsEveryCommandMember()
    {
        // A member left to its interface default would silently drop the wrapped command's behavior.
        var defaults = typeof(ErasedCommand).GetInterfaceMap(typeof(IRespCommand)).TargetMethods
            .Where(method => method.DeclaringType != typeof(ErasedCommand))
            .Select(method => method.Name)
            .ToArray();

        await Assert.That(defaults).IsEmpty();
    }

    [Test]
    public async Task PreservesFrameRoutingAndAdmissionOfAnOrdinaryCommand()
    {
        var command = new Cmd2(Verbs.Set, "{slot}key", "value");
        var erased = ErasedCommand.From(in command);

        await Assert.That(Serialize(in erased)).IsEquivalentTo(Serialize(in command));
        await Assert.That(erased.GetWriteSizeHint()).IsEqualTo(((IRespCommand)command).GetWriteSizeHint());
        await Assert.That(erased.TryGetClusterSlot(out var slot)).IsTrue();
        await Assert.That(command.TryGetClusterSlot(out var expectedSlot)).IsTrue();
        await Assert.That(slot).IsEqualTo(expectedSlot);
        await Assert.That(erased.ReadKind).IsEqualTo(command.ReadKind);
        await Assert.That(erased.RetryCategory).IsEqualTo(((IRespCommand)command).RetryCategory);
        await Assert.That(erased.GetCacheMutation("SET")).IsEqualTo(((IRespCommand)command).GetCacheMutation("SET"));
        await Assert.That(CommandDispatchAdmission<ErasedCommand>.IsConnectionProtocol(in erased)).IsFalse();
        await Assert.That(CommandDispatchAdmission<ErasedCommand>.GetMutationFence(in erased).IsRequired).IsFalse();
    }

    [Test]
    public async Task PreservesConnectionProtocolMarker()
    {
        var erased = ErasedCommand.From(new ClientIdCommand());

        await Assert.That(CommandDispatchAdmission<ErasedCommand>.IsConnectionProtocol(in erased)).IsTrue();
    }

    [Test]
    public async Task ForwardsAdmissionCallbacksThroughRepeatedErasure()
    {
        var calls = new List<string>();
        using var response = new CancellationTokenSource();
        using var redirect = new CancellationTokenSource();
        var once = ErasedCommand.From(new CallbackCommand(calls, response.Token, redirect.Token));
        var twice = ErasedCommand.From(in once);

        CommandDispatchAdmission<ErasedCommand>.ValidateAdmission(in twice);
        CommandDispatchAdmission<ErasedCommand>.OnAccepted(in twice);

        await Assert.That(calls.SequenceEqual(["validate", "accepted"])).IsTrue();
        await Assert.That(CommandDispatchAdmission<ErasedCommand>.GetResponseCancellationToken(in twice, default))
            .IsEqualTo(response.Token);
        await Assert.That(CommandDispatchAdmission<ErasedCommand>.GetRedirectCancellationToken(in twice, default))
            .IsEqualTo(redirect.Token);
    }

    private static byte[] Serialize<TCommand>(in TCommand command) where TCommand : struct, IRespCommand
    {
        var buffer = new WriteBuffer(256);
        var writer = new RespWriter(buffer, command.GetWriteSizeHint());
        command.Write(ref writer);
        writer.Complete();
        var frame = buffer.WrittenMemory.ToArray();
        buffer.Release();
        return frame;
    }

    private readonly struct CallbackCommand(List<string> calls, CancellationToken response, CancellationToken redirect)
        : ICustomAdmissionCommand
    {
        public ReadCommandKind ReadKind => ReadCommandKind.None;

        public void Write(ref RespWriter writer) => writer.WriteRaw("*1\r\n$4\r\nPING\r\n"u8);

        public void ValidateAdmission() => calls.Add("validate");

        public void OnAccepted() => calls.Add("accepted");

        public CancellationToken GetResponseCancellationToken(CancellationToken admissionToken) => response;

        public CancellationToken GetRedirectCancellationToken(CancellationToken callerToken) => redirect;
    }
}
