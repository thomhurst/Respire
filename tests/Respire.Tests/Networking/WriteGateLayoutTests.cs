using System.Reflection;
using System.Runtime.InteropServices;
using Respire.Networking;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests.Networking;

public class WriteGateLayoutTests
{
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    private const int CacheLine = 64;

    private static readonly Type StateType = typeof(RespireConnection).GetNestedType("WriteGateState", BindingFlags.NonPublic)!;

    [Test]
    public async Task TheWriteGateStateLoadsWithNoDeferredReceiveWaiting()
    {
        var state = Activator.CreateInstance(StateType, nonPublic: true)!;

        // 1 means no deferred receive is waiting to start, so nobody may claim one.
        await Assert.That((int)StateType.GetField("DeferredReceiveClaim", Members)!.GetValue(state)!).IsEqualTo(1);
    }

    [Test]
    public async Task GatedFieldsArePaddedFromNeighbouringObjects()
    {
        var fields = StateType.GetFields(Members);
        var size = StateType.StructLayoutAttribute!.Size;
        var start = fields.Min(field => field.GetCustomAttribute<FieldOffsetAttribute>()!.Value);
        var end = fields.Max(field => field.GetCustomAttribute<FieldOffsetAttribute>()!.Value + SizeOf(field.FieldType));

        // 64 bytes before the first field and after the last keep every gated write off the cache lines
        // of whatever the GC places next to the holder, including the connection and _admissionState.
        await Assert.That(fields.Length).IsGreaterThan(0);
        await Assert.That(start).IsGreaterThanOrEqualTo(CacheLine);
        await Assert.That(size - end).IsGreaterThanOrEqualTo(CacheLine);
    }

    [Test]
    public async Task TheConnectionKeepsNoGatedFieldNextToItsAdmissionState()
    {
        var gated = StateType.GetFields(Members).Select(field => field.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var connectionFields = typeof(RespireConnection).GetFields(Members)
            .Select(field => field.Name.TrimStart('_'))
            .Where(gated.Contains)
            .ToArray();

        await Assert.That(typeof(RespireConnection).GetField("_admissionState", Members)).IsNotNull();
        await Assert.That(connectionFields).IsEmpty();
    }

    private static int SizeOf(Type type)
    {
        if (!type.IsValueType)
        {
            return IntPtr.Size;
        }

        // Unsafe.SizeOf through reflection, since Marshal.SizeOf rejects managed structs such as Memory<byte>.
        return (int)typeof(System.Runtime.CompilerServices.Unsafe).GetMethod(nameof(System.Runtime.CompilerServices.Unsafe.SizeOf))!
            .MakeGenericMethod(type)
            .Invoke(null, null)!;
    }
}
