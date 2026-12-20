using Respire.Internal;
using Respire.Protocol;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Respire.Tests;

public class ArrayResponseReaderTests
{
    [Test]
    public async Task Info_MapsEveryArinfoField()
    {
        var reply = RespValue.Array(
            RespValue.BulkString("count"), RespValue.Integer(1),
            RespValue.SimpleString("len"), RespValue.Integer(2),
            RespValue.BulkString("next-insert-index"), RespValue.Integer(3),
            RespValue.BulkString("slices"), RespValue.Integer(4),
            RespValue.BulkString("directory-size"), RespValue.Integer(5),
            RespValue.BulkString("super-dir-entries"), RespValue.Integer(6),
            RespValue.BulkString("slice-size"), RespValue.Integer(7),
            RespValue.BulkString("dense-slices"), RespValue.Integer(8),
            RespValue.BulkString("sparse-slices"), RespValue.BulkString("9"),
            RespValue.BulkString("avg-dense-size"), RespValue.BulkString("10.5"),
            RespValue.BulkString("avg-dense-fill"), RespValue.Double(0.25),
            RespValue.BulkString("avg-sparse-size"), RespValue.BulkString("inf"));

        var info = ArrayResponseReader.Info(in reply);

        await Assert.That(info.Count).IsEqualTo(1UL);
        await Assert.That(info.Length).IsEqualTo(2UL);
        await Assert.That(info.NextInsertIndex).IsEqualTo(3UL);
        await Assert.That(info.Slices).IsEqualTo(4UL);
        await Assert.That(info.DirectorySize).IsEqualTo(5UL);
        await Assert.That(info.SuperDirectoryEntries).IsEqualTo(6UL);
        await Assert.That(info.SliceSize).IsEqualTo(7UL);
        await Assert.That(info.DenseSlices).IsEqualTo(8UL);
        await Assert.That(info.SparseSlices).IsEqualTo(9UL);
        await Assert.That(info.AverageDenseSize).IsEqualTo(10.5);
        await Assert.That(info.AverageDenseFill).IsEqualTo(0.25);
        await Assert.That(info.AverageSparseSize).IsEqualTo(double.PositiveInfinity);
    }

    [Test]
    public async Task Info_IgnoresUnknownAndDifferentlyCasedFields()
    {
        var reply = RespValue.Array(
            RespValue.BulkString("COUNT"), RespValue.Integer(1),
            RespValue.BulkString("future-field"), RespValue.BulkString("not-a-number"),
            RespValue.BulkString("len"), RespValue.Integer(2));

        var info = ArrayResponseReader.Info(in reply);

        await Assert.That(info.Count).IsEqualTo(0UL);
        await Assert.That(info.Length).IsEqualTo(2UL);
        await Assert.That(info.DenseSlices).IsNull();
        await Assert.That(info.AverageDenseSize).IsNull();
    }

    [Test]
    public async Task Info_RejectsAnOddNumberOfElements()
    {
        var reply = RespValue.Array(RespValue.BulkString("count"));

        await Assert.That(() => ArrayResponseReader.Info(in reply)).ThrowsExactly<RespireProtocolException>();
    }
}
