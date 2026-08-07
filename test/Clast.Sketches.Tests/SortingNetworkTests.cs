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
}
