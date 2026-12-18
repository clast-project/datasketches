using System.Buffers.Binary;
using System.Globalization;
using Clast.Sketches.Theta;

namespace Clast.Sketches.Tests;

/// <summary>
/// Theta sketches as Apache Iceberg writes them into Puffin
/// <c>apache-datasketches-theta-v1</c> blobs. The fixtures under
/// <c>data/iceberg</c> mirror the cases of Iceberg's proposed fixture generator
/// (apache/iceberg#19469) and are built by <c>tools/iceberg-theta-fixtures</c>,
/// which replays Iceberg's Spark <c>ThetaSketchAgg</c> on datasketches-java
/// 6.2.0 and writes through Iceberg's own <c>PuffinWriter</c>. Once Iceberg
/// publishes the official files, they replace these unchanged.
/// </summary>
/// <remarks>
/// Unlike the TCK, these use the Alpha family and Iceberg's value encoding, and
/// every result passes through a union, so reproducing them byte for byte
/// checks all three together.
/// </remarks>
public class IcebergThetaFixtureTests
{
    private const string ThetaBlobType = "apache-datasketches-theta-v1";

    public static IEnumerable<object[]> Cases() =>
        IcebergCase.All.Select(c => new object[] { c.FileName });

    [Theory]
    [MemberData(nameof(Cases))]
    public void FixtureHoldsOneThetaBlob(string fileName)
    {
        PuffinBlob blob = LoadBlob(fileName);

        Assert.Equal(ThetaBlobType, blob.Type);
        Assert.Equal([1], blob.Fields);
        Assert.Equal(1, blob.SnapshotId);
        Assert.Equal(1, blob.SequenceNumber);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void ReadsSketchWithExpectedShape(string fileName)
    {
        IcebergCase c = IcebergCase.ByName(fileName);
        var sketch = CompactThetaSketch.Deserialize(LoadBlob(fileName).Data);

        Assert.Equal(c.IsEmpty, sketch.IsEmpty);
        Assert.Equal(c.IsEstimationMode, sketch.IsEstimationMode);
        Assert.True(sketch.IsOrdered);
        if (c.IsEstimationMode)
        {
            // Same 3% band the TCK cross-language tests allow for k = 4096.
            Assert.InRange(sketch.Estimate, c.DistinctCount * 0.97, c.DistinctCount * 1.03);
        }
        else
        {
            Assert.Equal(c.DistinctCount, sketch.Estimate);
        }
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void NdvPropertyIsTheTruncatedEstimate(string fileName)
    {
        PuffinBlob blob = LoadBlob(fileName);
        var sketch = CompactThetaSketch.Deserialize(blob.Data);

        // Iceberg writes String.valueOf((long) sketch.getEstimate()).
        Assert.Equal(
            ((long)sketch.Estimate).ToString(CultureInfo.InvariantCulture),
            blob.Properties["ndv"]);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void ReproducesBlobByteForByte(string fileName)
    {
        IcebergCase c = IcebergCase.ByName(fileName);

        byte[] reproduced = IcebergThetaAggregate(c.PartitionRanges);

        Assert.Equal(WithCurrentPField(LoadBlob(fileName).Data), reproduced);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void ReserializesBlobByteForByte(string fileName)
    {
        byte[] blob = LoadBlob(fileName).Data;

        Assert.Equal(WithCurrentPField(blob), CompactThetaSketch.Deserialize(blob).ToByteArray());
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void DiffersFromCurrentJavaOnlyInThePField(string fileName)
    {
        // Pins the one known difference, so a fixture from a newer Iceberg that
        // drops it, or a change that adds another, shows up here first.
        byte[] blob = LoadBlob(fileName).Data;
        byte[] ours = CompactThetaSketch.Deserialize(blob).ToByteArray();

        Assert.Equal(blob.Length, ours.Length);
        var differing = Enumerable.Range(0, blob.Length).Where(i => blob[i] != ours[i]).ToArray();
        if (HasPField(blob))
        {
            Assert.NotEmpty(differing);
            Assert.All(differing, i => Assert.InRange(i, PFieldOffset, PFieldOffset + 3));
            // 1.0f, little-endian.
            Assert.Equal(new byte[] { 0x00, 0x00, 0x80, 0x3F }, blob.AsSpan(PFieldOffset, 4).ToArray());
        }
        else
        {
            Assert.Empty(differing);
        }
    }

    [Fact]
    public void LongUpdatesMatchIcebergLongEncoding()
    {
        // Update(long) hashes the value as 8 little-endian bytes, which is
        // exactly Iceberg's single-value encoding of a long. For long columns
        // either path builds sketches that merge with Iceberg's.
        var native = NewIcebergBuffer();
        var iceberg = NewIcebergBuffer();
        for (long value = -500; value < 500; value++)
        {
            native.Update(value);
            UpdateWithIcebergLong(iceberg, value);
        }

        Assert.Equal(iceberg.Compact().ToByteArray(), native.Compact().ToByteArray());
    }

    [Fact]
    public void IntUpdatesNeedIcebergIntEncoding()
    {
        // Iceberg encodes an int as 4 little-endian bytes. Widening to long and
        // calling Update(long) hashes 8 bytes instead, so the hashes differ and
        // the sketch would not merge meaningfully with Iceberg's.
        var widened = NewIcebergBuffer();
        widened.Update(42L);

        var iceberg = NewIcebergBuffer();
        Span<byte> bytes = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(bytes, 42);
        iceberg.Update(bytes);

        Assert.NotEqual(iceberg.Compact().ToByteArray(), widened.Compact().ToByteArray());
    }

    private const int PFieldOffset = 12;

    /// <summary>
    /// Compact sketches with more than one preamble long carry the unused
    /// sampling probability <c>p</c> in bytes 12-15. datasketches-java 6.x,
    /// which Iceberg builds against, writes 1.0f there; current Java (8.x) and
    /// C++ write 0.0, as do the TCK snapshots and this library. Readers ignore
    /// the field, so normalize it before comparing bytes.
    /// </summary>
    private static byte[] WithCurrentPField(byte[] compactImage)
    {
        byte[] normalized = (byte[])compactImage.Clone();
        if (HasPField(normalized))
        {
            normalized.AsSpan(PFieldOffset, 4).Clear();
        }
        return normalized;
    }

    private static bool HasPField(byte[] compactImage) => (compactImage[0] & 0x3F) > 1;

    /// <summary>
    /// Replays Iceberg Spark's <c>ThetaSketchAgg</c>: one Alpha update sketch
    /// per partition, serialized compact, then merged in order through a fresh
    /// default union seeded with an empty Alpha buffer.
    /// </summary>
    private static byte[] IcebergThetaAggregate(IEnumerable<(long Start, long End)> partitionRanges)
    {
        var partials = new List<byte[]>();
        foreach ((long start, long end) in partitionRanges)
        {
            var partition = NewIcebergBuffer();
            for (long value = start; value < end; value++)
            {
                UpdateWithIcebergLong(partition, value);
            }
            partials.Add(partition.Compact().ToByteArray());
        }

        ThetaSketch buffer = NewIcebergBuffer();
        foreach (byte[] partial in partials)
        {
            // Java's Union.union(a, b): reset, union both, ordered result.
            var union = new ThetaUnion();
            union.Union(buffer);
            union.Union(CompactThetaSketch.Deserialize(partial));
            buffer = union.GetResult();
        }
        return buffer.Compact().ToByteArray();
    }

    private static UpdateThetaSketch NewIcebergBuffer() =>
        UpdateThetaSketch.Builder().SetFamily(SketchFamily.Alpha).Build();

    /// <summary>Iceberg's single-value binary encoding of a long: 8 bytes, little-endian.</summary>
    private static void UpdateWithIcebergLong(UpdateThetaSketch sketch, long value)
    {
        Span<byte> bytes = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(bytes, value);
        sketch.Update(bytes);
    }

    private static PuffinBlob LoadBlob(string fileName)
    {
        string path = Path.Combine(AppContext.BaseDirectory, "data", "iceberg", fileName);
        PuffinFile file = PuffinFile.Read(File.ReadAllBytes(path));
        return Assert.Single(file.Blobs);
    }

    private sealed record IcebergCase(
        string FileName,
        bool IsEmpty,
        bool IsEstimationMode,
        (long Start, long End)[] PartitionRanges)
    {
        public static readonly IcebergCase[] All =
        [
            new("empty.puffin", true, false, [(0, 0)]),
            new("single-item.puffin", false, false, [(0, 1)]),
            new("exact-mode.puffin", false, false, [(0, 1_000)]),
            new("estimation-mode.puffin", false, true, [(0, 100_000)]),
            new("merged-estimation-mode.puffin", false, true,
                [(0, 40_000), (20_000, 60_000), (40_000, 80_000), (60_000, 100_000)]),
        ];

        public long DistinctCount =>
            PartitionRanges.Length == 0 ? 0 : PartitionRanges.Max(r => r.End) - PartitionRanges.Min(r => r.Start);

        public static IcebergCase ByName(string fileName) => All.Single(c => c.FileName == fileName);
    }
}
