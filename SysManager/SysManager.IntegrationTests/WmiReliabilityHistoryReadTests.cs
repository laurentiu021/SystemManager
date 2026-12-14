// SysManager · WmiReliabilityHistoryReadTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using SysManager.Services;

namespace SysManager.IntegrationTests;

/// <summary>
/// The real read of Windows' Reliability history, the only source Recent Changes has for what happened while
/// SysManager was closed (#3270).
/// </summary>
/// <remarks>
/// Its query, the date filter and the conversions had never run under test. A misspelt property is caught as a
/// <c>ManagementException</c> and shown as "Windows' history cannot be read", so nothing failed: here an unreadable
/// history fails, and so does a record outside the period asked for.
/// </remarks>
public class WmiReliabilityHistoryReadTests
{
    [Fact]
    public async Task TheLast30Days_AreReadable_AndEveryRecordIsInThem()
    {
        var since = DateTime.Now.AddDays(-30);

        var read = await new WmiReliabilityHistory().ReadAsync(since);

        Assert.True(read.Readable, "Windows' Reliability history could not be read, so Recent Changes would say so");
        if (read.Records.Count == 0)
            Assert.Skip("This PC's Reliability history holds no record from the last 30 days, so no record was checked.");

        var latest = DateTime.Now.AddMinutes(5);
        Assert.All(read.Records, record =>
        {
            Assert.InRange(record.When, since.AddSeconds(-1), latest);
            Assert.False(string.IsNullOrWhiteSpace(record.Source), $"a record of {record.When:u} has no source");
        });
    }
}
