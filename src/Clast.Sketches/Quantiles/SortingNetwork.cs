// Copyright (c) clast-project. All rights reserved.
// Licensed under the Apache License, Version 2.0. See LICENSE in the project root for license information.

using System.Runtime.CompilerServices;
#if NET8_0_OR_GREATER
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.Arm;
using System.Runtime.Intrinsics.X86;
#endif

namespace Clast.Sketches.Quantiles;

/// <summary>
/// Branchless sorting networks for the very short runs a KLL compaction sorts.
/// </summary>
/// <remarks>
/// <para>
/// A KLL sketch sorts level zero on every compaction, and level zero is small:
/// its capacity is <c>k * (2/3)^depth</c> floored at <c>m</c>, so once a sketch
/// has accumulated levels it holds single digits. Absorbing a million values at
/// the default <c>k</c> performs about seventy thousand of these sorts with a
/// modal length of twelve, which makes them the largest single cost in the
/// update path — around two thirds of it.
/// </para>
/// <para>
/// At that length the comparison count is not what matters. An insertion sort
/// over a dozen random values mispredicts a branch on most iterations and beats
/// <see cref="Array.Sort(Array)"/> by only a tenth. A sorting network performs a
/// fixed sequence of compare-exchanges with no data-dependent branches at all,
/// so it does more comparisons and takes far less time — measured 2.6x faster
/// than <see cref="Array.Sort(Array)"/> at length twelve.
/// </para>
/// <para>
/// Two things about that are easy to get wrong, and both were measured rather
/// than assumed. The compare-exchange must use the raw hardware minimum, not
/// the cross-platform <c>Vector128.Min</c>: the latter is specified to match
/// <see cref="Math.Min(double, double)"/>, whose NaN and negative-zero handling
/// costs several extra instructions per operation and made the whole network
/// 1.7x <em>slower</em> than <see cref="Array.Sort(Array)"/>. Raw minimum
/// needs one precaution, described on <c>CE</c>: the maximum takes its
/// operands reversed, or a <c>+0</c> and a <c>-0</c> would come out as two
/// copies of one of them. And the network's inputs
/// are padded in a stack buffer rather than loaded conditionally, so that
/// neither loading nor storing reintroduces the branches the network exists to
/// avoid.
/// </para>
/// <para>
/// Runs already in order — common in time-series data, where values arrive
/// roughly ascending — are detected by a scan and left alone, which costs a
/// predictable comparison per item and skips the network entirely.
/// </para>
/// <para>
/// Two networks are used, both Batcher odd-even mergesorts: 19 comparators for
/// up to 8 items and 63 for up to 16. Both are verified exhaustively against
/// every zero-one input, 256 and 65,536 cases, which by the zero-one principle
/// proves they sort every input. Longer runs fall back to
/// <see cref="Array.Sort(Array)"/>, the better algorithm once a run is long
/// enough to amortize its setup.
/// </para>
/// </remarks>
internal static class SortingNetwork
{
    /// <summary>The longest run these networks handle.</summary>
    public const int MaxLength = 16;

    /// <summary>True if this hardware has a raw minimum for <see cref="double"/>.</summary>
    public static bool IsAcceleratedForDouble =>
#if NET8_0_OR_GREATER
        Sse2.IsSupported || AdvSimd.Arm64.IsSupported;
#else
        false;
#endif

    /// <summary>True if this hardware has a raw minimum for <see cref="float"/>.</summary>
    public static bool IsAcceleratedForSingle =>
#if NET8_0_OR_GREATER
        Sse.IsSupported || AdvSimd.IsSupported;
#else
        false;
#endif

    /// <summary>Sorts a run of at most <see cref="MaxLength"/> doubles ascending.</summary>
    /// <remarks>
    /// Correct on every target. Where the hardware has no raw minimum this
    /// falls back to an insertion sort, so callers may use it unconditionally;
    /// <see cref="IsAcceleratedForDouble"/> only says whether doing so is
    /// faster than <see cref="Array.Sort(Array)"/>.
    /// </remarks>
    public static void Sort(Span<double> span)
    {
        if (IsSorted(span)) { return; }

#if NET8_0_OR_GREATER
        if (IsAcceleratedForDouble)
        {
            Span<double> buffer = stackalloc double[MaxLength];
            buffer.Fill(double.PositiveInfinity);
            span.CopyTo(buffer);
            if (span.Length <= 8) { Network8(buffer); } else { Network16(buffer); }
            buffer.Slice(0, span.Length).CopyTo(span);
            return;
        }
#endif
        InsertionSort(span);
    }

    /// <summary>Sorts a run of at most <see cref="MaxLength"/> floats ascending.</summary>
    public static void Sort(Span<float> span)
    {
        if (IsSorted(span)) { return; }

#if NET8_0_OR_GREATER
        if (IsAcceleratedForSingle)
        {
            Span<float> buffer = stackalloc float[MaxLength];
            buffer.Fill(float.PositiveInfinity);
            span.CopyTo(buffer);
            if (span.Length <= 8) { Network8(buffer); } else { Network16(buffer); }
            buffer.Slice(0, span.Length).CopyTo(span);
            return;
        }
#endif
        InsertionSort(span);
    }

    /// <summary>
    /// The portable sort, used where there is no hardware minimum. Also what
    /// the parity tests compare the network against on those targets.
    /// </summary>
    private static void InsertionSort<T>(Span<T> span)
        where T : unmanaged, IComparable<T>
    {
        for (int i = 1; i < span.Length; i++)
        {
            T item = span[i];
            int j = i - 1;
            while (j >= 0 && item.CompareTo(span[j]) < 0)
            {
                span[j + 1] = span[j];
                j--;
            }
            span[j + 1] = item;
        }
    }

    /// <summary>
    /// Whether a run is already ascending. The branch is taken every iteration
    /// for ordered input and falls out almost immediately for disordered input,
    /// so it predicts well either way.
    /// </summary>
    private static bool IsSorted<T>(ReadOnlySpan<T> span)
        where T : unmanaged, IComparable<T>
    {
        for (int i = 1; i < span.Length; i++)
        {
            if (span[i].CompareTo(span[i - 1]) < 0) { return false; }
        }
        return true;
    }

#if NET8_0_OR_GREATER

    /// <summary>
    /// One compare-exchange, two instructions and no branch.
    /// </summary>
    /// <remarks>
    /// <para>
    /// A compare-exchange must permute its operands, never duplicate one, or
    /// sorting would change the values a sketch holds. On x86,
    /// <c>min(a, b)</c> is <c>a &lt; b ? a : b</c> and <c>max(a, b)</c> is
    /// <c>a &gt; b ? a : b</c>: both return the second operand when the two
    /// compare equal or unordered, so <c>min(a, b)</c> with <c>max(a, b)</c>
    /// would turn a <c>+0</c> and a <c>-0</c> into two copies of one. Taking
    /// the maximum as <c>max(b, a)</c> makes the pair an exact conditional
    /// swap — equal and unordered operands come out as <c>(b, a)</c> — at no
    /// extra cost, and it keeps both zeros. ARM's <c>fmin</c> and <c>fmax</c>
    /// already order <c>-0</c> below <c>+0</c>, so they need no such care.
    /// </para>
    /// <para>
    /// NaN is outside the domain: the sketch rejects it on update, so only a
    /// hostile image can carry one. A NaN compares unordered with the
    /// <c>+∞</c> padding of a short run and can trade places with it, leaving
    /// <c>+∞</c> in the run. That changes the hostile sketch's contents but
    /// cannot touch memory outside the run; checking for NaN would cost a scan
    /// on every sort of input the sketch never accepts.
    /// </para>
    /// <para>
    /// The <c>typeof</c> tests are constants once the JIT specializes this for a
    /// value type, so exactly one pair of instructions survives. Only lane zero
    /// is ever read; the upper lanes hold whatever
    /// <c>CreateScalarUnsafe</c> left there, which min and max propagate
    /// harmlessly.
    /// </para>
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CE<T>(ref Vector128<T> a, ref Vector128<T> b)
        where T : unmanaged
    {
        Vector128<T> lo, hi;
        if (typeof(T) == typeof(double))
        {
            Vector128<double> da = a.AsDouble();
            Vector128<double> db = b.AsDouble();
            if (Sse2.IsSupported)
            {
                lo = Sse2.Min(da, db).As<double, T>();
                hi = Sse2.Max(db, da).As<double, T>();
            }
            else
            {
                lo = AdvSimd.Arm64.Min(da, db).As<double, T>();
                hi = AdvSimd.Arm64.Max(da, db).As<double, T>();
            }
        }
        else
        {
            Vector128<float> fa = a.AsSingle();
            Vector128<float> fb = b.AsSingle();
            if (Sse.IsSupported)
            {
                lo = Sse.Min(fa, fb).As<float, T>();
                hi = Sse.Max(fb, fa).As<float, T>();
            }
            else
            {
                lo = AdvSimd.Min(fa, fb).As<float, T>();
                hi = AdvSimd.Max(fa, fb).As<float, T>();
            }
        }
        a = lo;
        b = hi;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static Vector128<T> Load<T>(ref T origin, int index)
        where T : unmanaged =>
        Vector128.CreateScalarUnsafe(Unsafe.Add(ref origin, index));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void Store<T>(ref T origin, int index, Vector128<T> value)
        where T : unmanaged =>
        Unsafe.Add(ref origin, index) = value.ToScalar();

    /// <summary>The 19-comparator Batcher network for 8 inputs.</summary>
    private static void Network8<T>(Span<T> buffer)
        where T : unmanaged
    {
        ref T p = ref MemoryMarshal.GetReference(buffer);
        Vector128<T> x0 = Load(ref p, 0), x1 = Load(ref p, 1), x2 = Load(ref p, 2), x3 = Load(ref p, 3);
        Vector128<T> x4 = Load(ref p, 4), x5 = Load(ref p, 5), x6 = Load(ref p, 6), x7 = Load(ref p, 7);

        CE(ref x0, ref x1); CE(ref x2, ref x3); CE(ref x4, ref x5); CE(ref x6, ref x7);
        CE(ref x0, ref x2); CE(ref x1, ref x3); CE(ref x4, ref x6); CE(ref x5, ref x7);
        CE(ref x1, ref x2); CE(ref x5, ref x6); CE(ref x0, ref x4); CE(ref x3, ref x7);
        CE(ref x1, ref x5); CE(ref x2, ref x6);
        CE(ref x1, ref x4); CE(ref x3, ref x6);
        CE(ref x2, ref x4); CE(ref x3, ref x5);
        CE(ref x3, ref x4);

        Store(ref p, 0, x0); Store(ref p, 1, x1); Store(ref p, 2, x2); Store(ref p, 3, x3);
        Store(ref p, 4, x4); Store(ref p, 5, x5); Store(ref p, 6, x6); Store(ref p, 7, x7);
    }

    /// <summary>The 63-comparator Batcher network for 16 inputs.</summary>
    private static void Network16<T>(Span<T> buffer)
        where T : unmanaged
    {
        ref T p = ref MemoryMarshal.GetReference(buffer);
        Vector128<T> x0 = Load(ref p, 0), x1 = Load(ref p, 1), x2 = Load(ref p, 2), x3 = Load(ref p, 3);
        Vector128<T> x4 = Load(ref p, 4), x5 = Load(ref p, 5), x6 = Load(ref p, 6), x7 = Load(ref p, 7);
        Vector128<T> x8 = Load(ref p, 8), x9 = Load(ref p, 9), x10 = Load(ref p, 10), x11 = Load(ref p, 11);
        Vector128<T> x12 = Load(ref p, 12), x13 = Load(ref p, 13), x14 = Load(ref p, 14), x15 = Load(ref p, 15);

        CE(ref x0, ref x1); CE(ref x2, ref x3); CE(ref x4, ref x5); CE(ref x6, ref x7);
        CE(ref x8, ref x9); CE(ref x10, ref x11); CE(ref x12, ref x13); CE(ref x14, ref x15);
        CE(ref x0, ref x2); CE(ref x1, ref x3); CE(ref x4, ref x6); CE(ref x5, ref x7);
        CE(ref x8, ref x10); CE(ref x9, ref x11); CE(ref x12, ref x14); CE(ref x13, ref x15);
        CE(ref x1, ref x2); CE(ref x5, ref x6); CE(ref x9, ref x10); CE(ref x13, ref x14);
        CE(ref x0, ref x4); CE(ref x1, ref x5); CE(ref x2, ref x6); CE(ref x3, ref x7);
        CE(ref x8, ref x12); CE(ref x9, ref x13); CE(ref x10, ref x14); CE(ref x11, ref x15);
        CE(ref x2, ref x4); CE(ref x3, ref x5); CE(ref x10, ref x12); CE(ref x11, ref x13);
        CE(ref x1, ref x2); CE(ref x3, ref x4); CE(ref x5, ref x6); CE(ref x9, ref x10);
        CE(ref x11, ref x12); CE(ref x13, ref x14); CE(ref x0, ref x8); CE(ref x1, ref x9);
        CE(ref x2, ref x10); CE(ref x3, ref x11); CE(ref x4, ref x12); CE(ref x5, ref x13);
        CE(ref x6, ref x14); CE(ref x7, ref x15); CE(ref x4, ref x8); CE(ref x5, ref x9);
        CE(ref x6, ref x10); CE(ref x7, ref x11); CE(ref x2, ref x4); CE(ref x3, ref x5);
        CE(ref x6, ref x8); CE(ref x7, ref x9); CE(ref x10, ref x12); CE(ref x11, ref x13);
        CE(ref x1, ref x2); CE(ref x3, ref x4); CE(ref x5, ref x6); CE(ref x7, ref x8);
        CE(ref x9, ref x10); CE(ref x11, ref x12); CE(ref x13, ref x14);

        Store(ref p, 0, x0); Store(ref p, 1, x1); Store(ref p, 2, x2); Store(ref p, 3, x3);
        Store(ref p, 4, x4); Store(ref p, 5, x5); Store(ref p, 6, x6); Store(ref p, 7, x7);
        Store(ref p, 8, x8); Store(ref p, 9, x9); Store(ref p, 10, x10); Store(ref p, 11, x11);
        Store(ref p, 12, x12); Store(ref p, 13, x13); Store(ref p, 14, x14); Store(ref p, 15, x15);
    }

#endif
}
