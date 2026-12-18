// Copyright (c) clast-project. All rights reserved.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root for license information.

using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using BenchmarkDotNet.Attributes;
using Clast.Sketches.Quantiles;

namespace Clast.Sketches.Benchmarks;

/// <summary>
/// Candidate sorts for the short runs a KLL compaction produces, at the length
/// the sketch actually hits most often.
/// </summary>
/// <remarks>
/// Simulating a million-value stream at the default k gives about 71,000
/// level-zero sorts with a modal length of 12, so that is the shape measured.
/// The variants differ in two ways that turned out to matter more than the
/// comparison count: whether the min/max carries IEEE NaN fixup, and whether
/// loading and storing the network's inputs branches.
/// <para>
/// Raw min(a, b) with max(a, b) turns a +0 and a -0 into two copies of one
/// zero. The swap variants measure the ways to keep both: a compare and select
/// costs about twice the raw pair, while reversing the max's operands is free
/// and is what the library uses. The variants share one body that checks the
/// mode at run time, so compare them with each other and the library's own
/// network with the baseline.
/// </para>
/// </remarks>
[MemoryDiagnoser]
public class SortStrategyBenchmarks
{
    private const int Sorts = 71_106;
    private const int Length = 12;

    private double[] _pool = null!;
    private double[] _scratch = null!;
    private double[] _sortedPool = null!;

    [GlobalSetup]
    public void Setup()
    {
        var random = new Random(42);
        _pool = new double[Sorts * Length];
        for (int i = 0; i < _pool.Length; i++) { _pool[i] = random.NextDouble(); }
        _scratch = new double[16];

        // Already-ascending runs, the case a nearly-sorted stream produces.
        _sortedPool = new double[Sorts * Length];
        for (int c = 0; c < Sorts; c++)
        {
            for (int i = 0; i < Length; i++) { _sortedPool[(c * Length) + i] = i; }
        }
    }

    [Benchmark(Baseline = true)]
    public double ArraySortDirect()
    {
        double sink = 0;
        for (int c = 0; c < Sorts; c++)
        {
            Array.Copy(_pool, c * Length, _scratch, 0, Length);
            Array.Sort(_scratch, 0, Length);
            sink += _scratch[0];
        }
        return sink;
    }

    /// <summary>The network as first written: cross-platform min/max, branching load and store.</summary>
    [Benchmark]
    public double NetworkPortableMinMax()
    {
        double sink = 0;
        for (int c = 0; c < Sorts; c++)
        {
            Array.Copy(_pool, c * Length, _scratch, 0, Length);
            Net16Portable(_scratch.AsSpan(0, Length));
            sink += _scratch[0];
        }
        return sink;
    }

    /// <summary>Raw minsd/maxsd, and a padded stack buffer so nothing branches.</summary>
    [Benchmark]
    public double NetworkSse2()
    {
        double sink = 0;
        for (int c = 0; c < Sorts; c++)
        {
            Array.Copy(_pool, c * Length, _scratch, 0, Length);
            Net16Sse2(_scratch.AsSpan(0, Length));
            sink += _scratch[0];
        }
        return sink;
    }

    /// <summary>The same on runs that are already ascending.</summary>
    [Benchmark]
    public double NetworkSse2Sorted()
    {
        double sink = 0;
        for (int c = 0; c < Sorts; c++)
        {
            Array.Copy(_sortedPool, c * Length, _scratch, 0, Length);
            Net16Sse2(_scratch.AsSpan(0, Length));
            sink += _scratch[0];
        }
        return sink;
    }

    /// <summary>Array.Sort on already-ascending runs, which it detects and nearly skips.</summary>
    [Benchmark]
    public double ArraySortSorted()
    {
        double sink = 0;
        for (int c = 0; c < Sorts; c++)
        {
            Array.Copy(_sortedPool, c * Length, _scratch, 0, Length);
            Array.Sort(_scratch, 0, Length);
            sink += _scratch[0];
        }
        return sink;
    }

    /// <summary>A scan for sortedness ahead of the network; ascending runs then cost only the scan.</summary>
    [Benchmark]
    public double NetworkSse2WithSortedCheckOnSorted()
    {
        double sink = 0;
        for (int c = 0; c < Sorts; c++)
        {
            Array.Copy(_sortedPool, c * Length, _scratch, 0, Length);
            Span<double> span = _scratch.AsSpan(0, Length);
            if (!IsSorted(span)) { Net16Sse2(span); }
            sink += _scratch[0];
        }
        return sink;
    }

    /// <summary>What that check costs when it fails, which is the common case.</summary>
    [Benchmark]
    public double NetworkSse2WithSortedCheckOnRandom()
    {
        double sink = 0;
        for (int c = 0; c < Sorts; c++)
        {
            Array.Copy(_pool, c * Length, _scratch, 0, Length);
            Span<double> span = _scratch.AsSpan(0, Length);
            if (!IsSorted(span)) { Net16Sse2(span); }
            sink += _scratch[0];
        }
        return sink;
    }

    /// <summary>
    /// The library's own network, as KLL calls it. The variants here share one
    /// non-inlined body with the mode as a runtime argument, so they pay for
    /// mode checks the library's specialized code does not; compare them with
    /// each other, and this with <see cref="ArraySortDirect"/>.
    /// </summary>
    [Benchmark]
    public double LibrarySortingNetwork()
    {
        double sink = 0;
        for (int c = 0; c < Sorts; c++)
        {
            Array.Copy(_pool, c * Length, _scratch, 0, Length);
            SortingNetwork.Sort(_scratch.AsSpan(0, Length));
            sink += _scratch[0];
        }
        return sink;
    }

    /// <summary>
    /// A conditional swap instead of min/max: compare once, select both outputs
    /// from the mask. Equal operands (+0 and -0) and NaNs are never swapped, so
    /// both inputs survive bit for bit; min/max would duplicate one zero.
    /// </summary>
    [Benchmark]
    public double NetworkSwapConditionalSelect()
    {
        double sink = 0;
        for (int c = 0; c < Sorts; c++)
        {
            Array.Copy(_pool, c * Length, _scratch, 0, Length);
            Net16Padded(_scratch.AsSpan(0, Length), Mode.SwapConditionalSelect);
            sink += _scratch[0];
        }
        return sink;
    }

    /// <summary>
    /// Raw min/max with the max's operands reversed. minsd(a, b) is
    /// a &lt; b ? a : b and maxsd(b, a) is b &gt; a ? b : a, so together they
    /// are an exact conditional swap: equal or unordered operands come out as
    /// (b, a) rather than one of them twice. Same two instructions as RawMinMax.
    /// </summary>
    [Benchmark]
    public double NetworkSse2Reversed()
    {
        double sink = 0;
        for (int c = 0; c < Sorts; c++)
        {
            Array.Copy(_pool, c * Length, _scratch, 0, Length);
            Net16Padded(_scratch.AsSpan(0, Length), Mode.RawMinMaxReversed);
            sink += _scratch[0];
        }
        return sink;
    }

    /// <summary>The same swap through SSE4.1 blendvpd explicitly.</summary>
    [Benchmark]
    public double NetworkSwapBlend()
    {
        double sink = 0;
        for (int c = 0; c < Sorts; c++)
        {
            Array.Copy(_pool, c * Length, _scratch, 0, Length);
            Net16Padded(_scratch.AsSpan(0, Length), Mode.SwapBlend);
            sink += _scratch[0];
        }
        return sink;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsSorted(ReadOnlySpan<double> span)
    {
        for (int i = 1; i < span.Length; i++)
        {
            if (span[i] < span[i - 1]) { return false; }
        }
        return true;
    }

    private enum Mode { PortableMinMax, RawMinMax, RawMinMaxReversed, SwapConditionalSelect, SwapBlend }

    // ---- Variant A: cross-platform Vector128.Min/Max, branching load and store ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CeP(ref Vector128<double> a, ref Vector128<double> b)
    {
        Vector128<double> lo = Vector128.Min(a, b);
        Vector128<double> hi = Vector128.Max(a, b);
        a = lo; b = hi;
    }

    private static void Net16Portable(Span<double> s)
    {
        Vector128<double> x0 = Ld(s, 0), x1 = Ld(s, 1), x2 = Ld(s, 2), x3 = Ld(s, 3);
        Vector128<double> x4 = Ld(s, 4), x5 = Ld(s, 5), x6 = Ld(s, 6), x7 = Ld(s, 7);
        Vector128<double> x8 = Ld(s, 8), x9 = Ld(s, 9), x10 = Ld(s, 10), x11 = Ld(s, 11);
        Vector128<double> x12 = Ld(s, 12), x13 = Ld(s, 13), x14 = Ld(s, 14), x15 = Ld(s, 15);
        Network(ref x0, ref x1, ref x2, ref x3, ref x4, ref x5, ref x6, ref x7,
                ref x8, ref x9, ref x10, ref x11, ref x12, ref x13, ref x14, ref x15, mode: Mode.PortableMinMax);
        St(s, 0, x0); St(s, 1, x1); St(s, 2, x2); St(s, 3, x3);
        St(s, 4, x4); St(s, 5, x5); St(s, 6, x6); St(s, 7, x7);
        St(s, 8, x8); St(s, 9, x9); St(s, 10, x10); St(s, 11, x11);
        St(s, 12, x12); St(s, 13, x13); St(s, 14, x14); St(s, 15, x15);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<double> Ld(Span<double> s, int i) =>
        Vector128.CreateScalarUnsafe(i < s.Length ? s[i] : double.PositiveInfinity);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void St(Span<double> s, int i, Vector128<double> v)
    {
        if (i < s.Length) { s[i] = v.ToScalar(); }
    }

    // ---- Variant B: raw minsd/maxsd, padded stack buffer, no branches ----

    private static unsafe void Net16Sse2(Span<double> s) => Net16Padded(s, Mode.RawMinMax);

    private static unsafe void Net16Padded(Span<double> s, Mode mode)
    {
        double* b = stackalloc double[16];
        for (int i = 0; i < 16; i++) { b[i] = double.PositiveInfinity; }
        for (int i = 0; i < s.Length; i++) { b[i] = s[i]; }

        Vector128<double> x0 = Vector128.CreateScalarUnsafe(b[0]), x1 = Vector128.CreateScalarUnsafe(b[1]);
        Vector128<double> x2 = Vector128.CreateScalarUnsafe(b[2]), x3 = Vector128.CreateScalarUnsafe(b[3]);
        Vector128<double> x4 = Vector128.CreateScalarUnsafe(b[4]), x5 = Vector128.CreateScalarUnsafe(b[5]);
        Vector128<double> x6 = Vector128.CreateScalarUnsafe(b[6]), x7 = Vector128.CreateScalarUnsafe(b[7]);
        Vector128<double> x8 = Vector128.CreateScalarUnsafe(b[8]), x9 = Vector128.CreateScalarUnsafe(b[9]);
        Vector128<double> x10 = Vector128.CreateScalarUnsafe(b[10]), x11 = Vector128.CreateScalarUnsafe(b[11]);
        Vector128<double> x12 = Vector128.CreateScalarUnsafe(b[12]), x13 = Vector128.CreateScalarUnsafe(b[13]);
        Vector128<double> x14 = Vector128.CreateScalarUnsafe(b[14]), x15 = Vector128.CreateScalarUnsafe(b[15]);

        Network(ref x0, ref x1, ref x2, ref x3, ref x4, ref x5, ref x6, ref x7,
                ref x8, ref x9, ref x10, ref x11, ref x12, ref x13, ref x14, ref x15, mode);

        b[0] = x0.ToScalar(); b[1] = x1.ToScalar(); b[2] = x2.ToScalar(); b[3] = x3.ToScalar();
        b[4] = x4.ToScalar(); b[5] = x5.ToScalar(); b[6] = x6.ToScalar(); b[7] = x7.ToScalar();
        b[8] = x8.ToScalar(); b[9] = x9.ToScalar(); b[10] = x10.ToScalar(); b[11] = x11.ToScalar();
        b[12] = x12.ToScalar(); b[13] = x13.ToScalar(); b[14] = x14.ToScalar(); b[15] = x15.ToScalar();

        for (int i = 0; i < s.Length; i++) { s[i] = b[i]; }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Ce(ref Vector128<double> a, ref Vector128<double> b, Mode mode)
    {
        Vector128<double> lo, hi;
        if (mode == Mode.RawMinMax && Sse2.IsSupported) { lo = Sse2.Min(a, b); hi = Sse2.Max(a, b); }
        else if (mode == Mode.RawMinMaxReversed && Sse2.IsSupported) { lo = Sse2.Min(a, b); hi = Sse2.Max(b, a); }
        else if (mode == Mode.SwapConditionalSelect)
        {
            Vector128<double> swap = Vector128.LessThan(b, a);
            lo = Vector128.ConditionalSelect(swap, b, a);
            hi = Vector128.ConditionalSelect(swap, a, b);
        }
        else if (mode == Mode.SwapBlend && Sse41.IsSupported)
        {
            Vector128<double> swap = Sse2.CompareLessThan(b, a);
            lo = Sse41.BlendVariable(a, b, swap);
            hi = Sse41.BlendVariable(b, a, swap);
        }
        else { lo = Vector128.Min(a, b); hi = Vector128.Max(a, b); }
        a = lo; b = hi;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Network(
        ref Vector128<double> x0, ref Vector128<double> x1, ref Vector128<double> x2, ref Vector128<double> x3,
        ref Vector128<double> x4, ref Vector128<double> x5, ref Vector128<double> x6, ref Vector128<double> x7,
        ref Vector128<double> x8, ref Vector128<double> x9, ref Vector128<double> x10, ref Vector128<double> x11,
        ref Vector128<double> x12, ref Vector128<double> x13, ref Vector128<double> x14, ref Vector128<double> x15,
        Mode mode)
    {
        Ce(ref x0, ref x1, mode); Ce(ref x2, ref x3, mode); Ce(ref x4, ref x5, mode); Ce(ref x6, ref x7, mode);
        Ce(ref x8, ref x9, mode); Ce(ref x10, ref x11, mode); Ce(ref x12, ref x13, mode); Ce(ref x14, ref x15, mode);
        Ce(ref x0, ref x2, mode); Ce(ref x1, ref x3, mode); Ce(ref x4, ref x6, mode); Ce(ref x5, ref x7, mode);
        Ce(ref x8, ref x10, mode); Ce(ref x9, ref x11, mode); Ce(ref x12, ref x14, mode); Ce(ref x13, ref x15, mode);
        Ce(ref x1, ref x2, mode); Ce(ref x5, ref x6, mode); Ce(ref x9, ref x10, mode); Ce(ref x13, ref x14, mode);
        Ce(ref x0, ref x4, mode); Ce(ref x1, ref x5, mode); Ce(ref x2, ref x6, mode); Ce(ref x3, ref x7, mode);
        Ce(ref x8, ref x12, mode); Ce(ref x9, ref x13, mode); Ce(ref x10, ref x14, mode); Ce(ref x11, ref x15, mode);
        Ce(ref x2, ref x4, mode); Ce(ref x3, ref x5, mode); Ce(ref x10, ref x12, mode); Ce(ref x11, ref x13, mode);
        Ce(ref x1, ref x2, mode); Ce(ref x3, ref x4, mode); Ce(ref x5, ref x6, mode); Ce(ref x9, ref x10, mode);
        Ce(ref x11, ref x12, mode); Ce(ref x13, ref x14, mode); Ce(ref x0, ref x8, mode); Ce(ref x1, ref x9, mode);
        Ce(ref x2, ref x10, mode); Ce(ref x3, ref x11, mode); Ce(ref x4, ref x12, mode); Ce(ref x5, ref x13, mode);
        Ce(ref x6, ref x14, mode); Ce(ref x7, ref x15, mode); Ce(ref x4, ref x8, mode); Ce(ref x5, ref x9, mode);
        Ce(ref x6, ref x10, mode); Ce(ref x7, ref x11, mode); Ce(ref x2, ref x4, mode); Ce(ref x3, ref x5, mode);
        Ce(ref x6, ref x8, mode); Ce(ref x7, ref x9, mode); Ce(ref x10, ref x12, mode); Ce(ref x11, ref x13, mode);
        Ce(ref x1, ref x2, mode); Ce(ref x3, ref x4, mode); Ce(ref x5, ref x6, mode); Ce(ref x7, ref x8, mode);
        Ce(ref x9, ref x10, mode); Ce(ref x11, ref x12, mode); Ce(ref x13, ref x14, mode);
    }
}
