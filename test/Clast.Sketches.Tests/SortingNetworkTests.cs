using Clast.Sketches.Quantiles;

namespace Clast.Sketches.Tests;

/// <summary>
/// The sorting network replaces <see cref="Array.Sort(Array)"/> on the hottest
/// path in the KLL update, so it has to produce exactly what
/// <see cref="Array.Sort(Array)"/> would, for every length it claims to handle.
/// </summary>
/// <remarks>
/// A sorting network is a fixed sequence of compare-exchanges, so it is either
/// correct for all inputs of its width or wrong for some — there is no input
/// dependence to sample. That makes it provable rather than merely testable:
/// by the zero-one principle, a network that sorts every sequence of zeros and
/// ones sorts every sequence whatsoever. Both widths are small enough to
/// enumerate completely, so that is what these do.
/// </remarks>
public class SortingNetworkTests
{
    public static IEnumerable<object[]> Lengths()
    {
        for (int length = 0; length <= SortingNetwork.MaxLength; length++)
        {
            yield return [length];
        }
    }

    /// <summary>
    /// The zero-one principle applied to the 8-input network: all 256 possible
    /// zero-one inputs. Padding is exercised too, since a shorter run is padded
    /// up to the network width.
    /// </summary>
    [Fact]
    public void EightInputNetworkSortsEveryZeroOneInput()
    {
        for (int bits = 0; bits < 1 << 8; bits++)
        {
            double[] input = new double[8];
            for (int i = 0; i < 8; i++) { input[i] = (bits >> i) & 1; }
            double[] expected = (double[])input.Clone();
            Array.Sort(expected);

            SortingNetwork.Sort(input.AsSpan());

            Assert.Equal(expected, input);
        }
    }

    /// <summary>The same for the 16-input network: all 65,536 cases.</summary>
    [Fact]
    public void SixteenInputNetworkSortsEveryZeroOneInput()
    {
        for (int bits = 0; bits < 1 << 16; bits++)
        {
            double[] input = new double[16];
            for (int i = 0; i < 16; i++) { input[i] = (bits >> i) & 1; }
            double[] expected = (double[])input.Clone();
            Array.Sort(expected);

            SortingNetwork.Sort(input.AsSpan());

            Assert.Equal(expected, input);
        }
    }

    /// <summary>
    /// Agreement with the framework sort over random data at every length,
    /// which is what the sketch relies on.
    /// </summary>
    [Theory]
    [MemberData(nameof(Lengths))]
    public void MatchesArraySortOnRandomDoubles(int length)
    {
        var random = new Random(length + 1);
        for (int trial = 0; trial < 2_000; trial++)
        {
            double[] input = new double[length];
            for (int i = 0; i < length; i++) { input[i] = random.NextDouble(); }
            double[] expected = (double[])input.Clone();
            Array.Sort(expected);

            SortingNetwork.Sort(input.AsSpan());

            Assert.Equal(expected, input);
        }
    }

    [Theory]
    [MemberData(nameof(Lengths))]
    public void MatchesArraySortOnRandomFloats(int length)
    {
        var random = new Random(length + 100);
        for (int trial = 0; trial < 2_000; trial++)
        {
            float[] input = new float[length];
            for (int i = 0; i < length; i++) { input[i] = (float)random.NextDouble(); }
            float[] expected = (float[])input.Clone();
            Array.Sort(expected);

            SortingNetwork.Sort(input.AsSpan());

            Assert.Equal(expected, input);
        }
    }

    /// <summary>
    /// The shapes a random sample will not produce: already ordered, exactly
    /// reversed, all equal, heavy duplicates, and the infinities — which matter
    /// because positive infinity is also the value used to pad the network.
    /// </summary>
    [Theory]
    [MemberData(nameof(Lengths))]
    public void MatchesArraySortOnDegenerateInputs(int length)
    {
        var patterns = new List<double[]>();

        double[] ascending = new double[length];
        double[] descending = new double[length];
        double[] equal = new double[length];
        double[] twoValued = new double[length];
        for (int i = 0; i < length; i++)
        {
            ascending[i] = i;
            descending[i] = length - i;
            equal[i] = 7.0;
            twoValued[i] = i % 2;
        }
        patterns.Add(ascending);
        patterns.Add(descending);
        patterns.Add(equal);
        patterns.Add(twoValued);

        // Infinities, including padding-valued entries that must stay in place.
        double[] infinities = new double[length];
        for (int i = 0; i < length; i++)
        {
            infinities[i] = (i % 3) switch
            {
                0 => double.NegativeInfinity,
                1 => double.PositiveInfinity,
                _ => i,
            };
        }
        patterns.Add(infinities);

        foreach (double[] pattern in patterns)
        {
            double[] expected = (double[])pattern.Clone();
            Array.Sort(expected);

            SortingNetwork.Sort(pattern.AsSpan());

            Assert.Equal(expected, pattern);
        }
    }

    /// <summary>
    /// The network must not write outside the run it was given. Level zero sits
    /// in the middle of the items array, so an overrun would silently corrupt a
    /// neighbouring level rather than throw.
    /// </summary>
    [Theory]
    [MemberData(nameof(Lengths))]
    public void DoesNotWriteOutsideTheRun(int length)
    {
        const int Guard = 4;
        var random = new Random(length + 500);
        double[] buffer = new double[Guard + length + Guard];
        for (int i = 0; i < buffer.Length; i++) { buffer[i] = -1000.0 - i; }
        for (int i = 0; i < length; i++) { buffer[Guard + i] = random.NextDouble(); }
        double[] before = (double[])buffer.Clone();

        SortingNetwork.Sort(buffer.AsSpan(Guard, length));

        for (int i = 0; i < Guard; i++)
        {
            Assert.Equal(before[i], buffer[i]);
            Assert.Equal(before[buffer.Length - 1 - i], buffer[buffer.Length - 1 - i]);
        }
    }

    /// <summary>
    /// Sorting must permute values, never replace them. <c>+0</c> and <c>-0</c>
    /// compare equal, so a compare-exchange built from min and max can emit
    /// one of them twice and the other not at all, and value equality cannot
    /// see it. Every sign pattern of zeros at every length, compared by bit
    /// pattern. A leading 1 keeps the run out of order so the network runs.
    /// </summary>
    [Theory]
    [MemberData(nameof(Lengths))]
    public void PreservesSignedZerosInDoubles(int length)
    {
        if (length < 2) { return; }
        for (int signs = 0; signs < 1 << (length - 1); signs++)
        {
            double[] input = new double[length];
            input[0] = 1.0;
            for (int i = 1; i < length; i++) { input[i] = ((signs >> (i - 1)) & 1) == 0 ? 0.0 : -0.0; }
            long[] before = BitsOf(input);

            SortingNetwork.Sort(input.AsSpan());

            AssertSameMultiset(before, BitsOf(input));
            AssertAscending(input);
        }
    }

    /// <summary>The same for floats, which take their own instructions.</summary>
    [Theory]
    [MemberData(nameof(Lengths))]
    public void PreservesSignedZerosInFloats(int length)
    {
        if (length < 2) { return; }
        for (int signs = 0; signs < 1 << (length - 1); signs++)
        {
            float[] input = new float[length];
            input[0] = 1.0f;
            for (int i = 1; i < length; i++) { input[i] = ((signs >> (i - 1)) & 1) == 0 ? 0.0f : -0.0f; }
            long[] before = BitsOf(input);

            SortingNetwork.Sort(input.AsSpan());

            AssertSameMultiset(before, BitsOf(input));
            AssertAscending(input);
        }
    }

    /// <summary>Signed zeros mixed with other values, at random positions.</summary>
    [Theory]
    [MemberData(nameof(Lengths))]
    public void PreservesValuesBitForBitAmongMixedInputs(int length)
    {
        double[] pool = [-0.0, 0.0, -1.0, 1.0, 0.5, -0.5, double.Epsilon, -double.Epsilon];
        var random = new Random(length + 900);
        for (int trial = 0; trial < 2_000; trial++)
        {
            double[] doubles = new double[length];
            float[] floats = new float[length];
            for (int i = 0; i < length; i++)
            {
                doubles[i] = pool[random.Next(pool.Length)];
                floats[i] = (float)doubles[i];
            }
            long[] doublesBefore = BitsOf(doubles);
            long[] floatsBefore = BitsOf(floats);

            SortingNetwork.Sort(doubles.AsSpan());
            SortingNetwork.Sort(floats.AsSpan());

            AssertSameMultiset(doublesBefore, BitsOf(doubles));
            AssertAscending(doubles);
            AssertSameMultiset(floatsBefore, BitsOf(floats));
            AssertAscending(floats);
        }
    }

    private static long[] BitsOf(double[] values) =>
        values.Select(BitConverter.DoubleToInt64Bits).ToArray();

    private static long[] BitsOf(float[] values) =>
        values.Select(v => (long)BitConverter.ToInt32(BitConverter.GetBytes(v), 0)).ToArray();

    private static void AssertSameMultiset(long[] expected, long[] actual)
    {
        long[] e = (long[])expected.Clone();
        long[] a = (long[])actual.Clone();
        Array.Sort(e);
        Array.Sort(a);
        Assert.Equal(e, a);
    }

    private static void AssertAscending<T>(T[] values)
        where T : IComparable<T>
    {
        for (int i = 1; i < values.Length; i++)
        {
            Assert.True(values[i - 1].CompareTo(values[i]) <= 0, $"Out of order at {i}.");
        }
    }
}
