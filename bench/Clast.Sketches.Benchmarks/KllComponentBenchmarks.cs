// Copyright (c) clast-project. All rights reserved.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root for license information.

using System.Buffers.Binary;
using System.Runtime.InteropServices;
using BenchmarkDotNet.Attributes;

namespace Clast.Sketches.Benchmarks;

/// <summary>
/// The two loops that move retained items between the sketch and the wire.
/// </summary>
/// <remarks>
/// A sketch of a million values at the default k retains about 614 items, so
/// that is the length measured. Writing them one at a time is what the obvious
/// implementation does; on a little-endian host the array's memory layout
/// already is the wire layout, which makes the whole run a single copy.
/// </remarks>
[MemoryDiagnoser]
public class KllComponentBenchmarks
{
    private const int RetainedItems = 614;

    private double[] _retained = null!;
    private byte[] _bytes = null!;

    [GlobalSetup]
    public void Setup()
    {
        var random = new Random(42);
        _retained = new double[RetainedItems];
        for (int i = 0; i < RetainedItems; i++) { _retained[i] = random.NextDouble(); }
        _bytes = new byte[RetainedItems * sizeof(double)];
    }

    /// <summary>Writing retained items one at a time.</summary>
    [Benchmark(Baseline = true)]
    public byte[] WriteItemsPerItem()
    {
        Span<byte> destination = _bytes;
        int offset = 0;
        for (int i = 0; i < _retained.Length; i++)
        {
            BinaryPrimitives.WriteInt64LittleEndian(
                destination.Slice(offset), BitConverter.DoubleToInt64Bits(_retained[i]));
            offset += sizeof(double);
        }
        return _bytes;
    }

    /// <summary>Writing them as one block, which is what the sketch now does.</summary>
    [Benchmark]
    public byte[] WriteItemsBulk()
    {
        MemoryMarshal.AsBytes(_retained.AsSpan()).CopyTo(_bytes);
        return _bytes;
    }

    /// <summary>Reading them back one at a time.</summary>
    [Benchmark]
    public double[] ReadItemsPerItem()
    {
        ReadOnlySpan<byte> source = _bytes;
        double[] items = new double[RetainedItems];
        int offset = 0;
        for (int i = 0; i < items.Length; i++)
        {
            items[i] = BitConverter.Int64BitsToDouble(
                BinaryPrimitives.ReadInt64LittleEndian(source.Slice(offset)));
            offset += sizeof(double);
        }
        return items;
    }

    /// <summary>Reading them back as one block.</summary>
    [Benchmark]
    public double[] ReadItemsBulk()
    {
        double[] items = new double[RetainedItems];
        _bytes.AsSpan().CopyTo(MemoryMarshal.AsBytes(items.AsSpan()));
        return items;
    }
}
