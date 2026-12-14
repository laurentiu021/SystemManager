// SysManager · WmiReliabilityHistoryTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Management;
using SysManager.Services;

namespace SysManager.Tests;

/// <summary>
/// How one <c>Win32_ReliabilityRecords</c> object becomes a record, handed the values WMI returns for it (#3270).
/// </summary>
/// <remarks>
/// The read itself needs WMI and is the integration suite's; this is the conversion, which had never run under test.
/// </remarks>
public class WmiReliabilityHistoryTests
{
    private static readonly DateTime Recorded = new(2026, 12, 1, 10, 30, 0, DateTimeKind.Local);

    private static Func<string, object?> Fields(params (string Name, object? Value)[] overrides)
    {
        var fields = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["TimeGenerated"] = ManagementDateTimeConverter.ToDmtfDateTime(Recorded),
            ["SourceName"] = "Application Error",
            ["EventIdentifier"] = 1000u,
            ["ProductName"] = "  Contoso Viewer  ",
            ["Message"] = "Faulting application name: viewer.exe",
            ["InsertionStrings"] = new[] { "viewer.exe", "1.0.0.0" },
        };
        foreach (var (name, value) in overrides) fields[name] = value;
        return name => fields.GetValueOrDefault(name);
    }

    [Fact]
    public void ARecord_IsReadWithItsTimeSourceIdProductMessageAndStrings()
    {
        var record = WmiReliabilityHistory.ToRecord(Fields());

        Assert.NotNull(record);
        Assert.Equal(Recorded, record.When);
        Assert.Equal(("Application Error", 1000L, "Contoso Viewer", "Faulting application name: viewer.exe"),
            (record.Source, record.EventId, record.Product, record.Message));
        Assert.Equal(["viewer.exe", "1.0.0.0"], record.InsertionStrings!);
    }

    /// <summary>
    /// <c>EventIdentifier</c> is a uint32 in WMI, and an event ID that carries its qualifier bits is above
    /// <see cref="int.MaxValue"/>. Converted to an int it threw an <see cref="OverflowException"/> that neither the read
    /// nor Recent Changes caught, so one such record ended the read of every other.
    /// </summary>
    [Fact]
    public void AnEventIdAboveIntMaxValue_IsReadAsItIs()
    {
        foreach (var id in new uint[] { 2_147_483_648, 3_221_225_477, uint.MaxValue })
        {
            var record = WmiReliabilityHistory.ToRecord(Fields(("EventIdentifier", id)));

            Assert.Equal((long)id, record!.EventId);
        }
    }

    [Fact]
    public void ARecordWithNoTime_IsLeftOut()
        => Assert.Null(WmiReliabilityHistory.ToRecord(Fields(("TimeGenerated", null))));

    [Fact]
    public void MissingTextFields_AreEmpty_AndAMissingIdIsZero()
    {
        var record = WmiReliabilityHistory.ToRecord(Fields(
            ("SourceName", null), ("EventIdentifier", null), ("ProductName", null), ("Message", null),
            ("InsertionStrings", null)));

        Assert.Equal(("", 0L, "", ""), (record!.Source, record.EventId, record.Product, record.Message));
        Assert.Null(record.InsertionStrings);
    }
}
