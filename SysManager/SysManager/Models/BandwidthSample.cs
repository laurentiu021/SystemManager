// SysManager · BandwidthSample
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

namespace SysManager.Models;

/// <summary>
/// One point in the total-throughput history graph: the machine-wide download and upload
/// rates (bytes per second) at <see cref="Timestamp"/>. Persisted one-per-line as NDJSON by
/// <c>BandwidthHistoryService</c> (mirroring <c>ResourceHistoryService</c>) so the user can
/// scroll back through the last hour/day/week. Strictly local — nothing leaves the machine.
/// </summary>
/// <remarks>
/// The time is an instant with its offset, not a local clock time. Compared as local times, two samples an hour apart
/// across the autumn clock change read back as the same time: "Last hour" during the repeated hour took in the first
/// pass too (#3265), as Resource History's did before #3162. A line written as a local time with its offset, as every
/// line was, reads back as the instant it was.
/// </remarks>
public sealed record BandwidthSample(
    DateTimeOffset Timestamp,
    double DownBytesPerSec,
    double UpBytesPerSec);
