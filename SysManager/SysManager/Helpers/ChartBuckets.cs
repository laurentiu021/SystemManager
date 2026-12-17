// SysManager · ChartBuckets
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

namespace SysManager.Helpers;

/// <summary>
/// Splits a series of samples into evenly sized buckets by position, for a chart that draws one point per bucket.
/// </summary>
/// <remarks>
/// The bounds were worked out in floating point, <c>(int)((b + 1) * (count / (double)buckets))</c>, and for the last
/// bucket that can come out one short of <c>count</c>, so the newest reading was left off the chart: 402 samples in 400
/// points dropped the last one (#3741). Worked out in integers, every sample is in exactly one bucket.
/// </remarks>
internal static class ChartBuckets
{
    /// <summary>The samples bucket <paramref name="bucket"/> of <paramref name="buckets"/> takes from <paramref name="count"/>.</summary>
    /// <param name="bucket">The bucket, from 0.</param>
    /// <param name="count">How many samples there are, more than <paramref name="buckets"/>.</param>
    /// <param name="buckets">How many buckets the samples are split into.</param>
    /// <returns>The first sample's position and the position after the last, so <c>End - Start</c> are in it.</returns>
    internal static (int Start, int End) Bounds(int bucket, int count, int buckets) =>
        ((int)((long)bucket * count / buckets), (int)((long)(bucket + 1) * count / buckets));
}
