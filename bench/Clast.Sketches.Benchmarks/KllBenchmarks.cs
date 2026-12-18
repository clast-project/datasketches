// Copyright (c) clast-project. All rights reserved.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root for license information.

using BenchmarkDotNet.Attributes;
using Clast.Sketches.Quantiles;

namespace Clast.Sketches.Benchmarks;

/// <summary>
/// The four things a KLL sketch spends time on: absorbing a stream, merging,
/// moving to and from bytes, and answering the first query.
/// </summary>
/// <remarks>
/// The update path is mostly a store into an array; the interesting cost is the
/// compaction that fires every k/2 values or so. Serialization and the sorted
/// view are where the per-retained-item work lives, so they are measured on a
/// large sketch where that work dominates.
/// </remarks>
[MemoryDiagnoser]
public class KllBenchmarks
{
    private const int Count = 1_000_000;

    private double[] _ascending = null!;
    private double[] _shuffled = null!;
    private byte[] _image = null!;
    private KllDoublesSketch _built = null!;
    private KllDoublesSketch[] _partials = null!;

    [GlobalSetup]
    public void Setup()
    {
        _ascending = new double[Count];
        for (int i = 0; i < Count; i++) { _ascending[i] = i + 1; }

        _shuffled = (double[])_ascending.Clone();
        var random = new Random(42);
        for (int i = Count - 1; i > 0; i--)
        {
            int j = random.Next(i + 1);
            (_shuffled[i], _shuffled[j]) = (_shuffled[j], _shuffled[i]);
        }

        _built = new KllDoublesSketch();
        foreach (double value in _shuffled) { _built.Update(value); }
        _image = _built.ToByteArray();

        // A hundred partitions of ten thousand, the shape a distributed
        // aggregation actually produces.
        _partials = new KllDoublesSketch[100];
        for (int p = 0; p < _partials.Length; p++)
        {
            var partial = new KllDoublesSketch();
            for (int i = 0; i < 10_000; i++) { partial.Update(_shuffled[(p * 10_000) + i]); }
            _partials[p] = partial;
        }
    }

    /// <summary>Absorbing a stream that arrives already sorted — the easy case for compaction.</summary>
    [Benchmark]
    public KllDoublesSketch UpdateAscending()
    {
        var sketch = new KllDoublesSketch();
        foreach (double value in _ascending) { sketch.Update(value); }
        return sketch;
    }

    /// <summary>
    /// The same stream shuffled. Level zero no longer arrives in order, so every
    /// compaction has to sort it first.
    /// </summary>
    [Benchmark(Baseline = true)]
    public KllDoublesSketch UpdateShuffled()
    {
        var sketch = new KllDoublesSketch();
        foreach (double value in _shuffled) { sketch.Update(value); }
        return sketch;
    }

    /// <summary>Half the item width; measures whether the update path is memory-bound.</summary>
    [Benchmark]
    public KllFloatsSketch UpdateFloats()
    {
        var sketch = new KllFloatsSketch();
        foreach (double value in _shuffled) { sketch.Update((float)value); }
        return sketch;
    }

    /// <summary>Writing a large sketch out.</summary>
    [Benchmark]
    public byte[] Serialize() => _built.ToByteArray();

    /// <summary>Reading one back.</summary>
    [Benchmark]
    public KllDoublesSketch Deserialize() => KllDoublesSketch.Deserialize(_image);

    /// <summary>
    /// Deserializing and then asking one question, which forces the sorted view
    /// to be built. Subtract <see cref="Deserialize"/> for the view alone.
    /// </summary>
    [Benchmark]
    public double DeserializeAndQuery()
    {
        var sketch = KllDoublesSketch.Deserialize(_image);
        return sketch.GetQuantile(0.5);
    }

    /// <summary>
    /// A hundred merges, the distributed-aggregation path. Each merge runs the
    /// general compression over both sketches' levels.
    /// </summary>
    [Benchmark]
    public KllDoublesSketch MergeHundredPartitions()
    {
        var merged = new KllDoublesSketch();
        foreach (KllDoublesSketch partial in _partials) { merged.Merge(partial); }
        return merged;
    }
}
