// SysManager · FileLocker
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Globalization;

namespace SysManager.Models;

/// <summary>
/// A single process that the Windows Restart Manager reports as holding a lock on
/// (or otherwise using) a queried file or folder.
/// </summary>
public sealed record FileLocker(
    int ProcessId,
    string ProcessName,
    string AppType,
    DateTime? StartTime)
{
    /// <summary>
    /// The locker's process name without ".exe", as Windows lists it, or null when it could not be read. Restart Manager
    /// names a locker by its program's description, so <see cref="ProcessName"/> cannot be matched against Windows'
    /// process names (#3359).
    /// </summary>
    public string? ImageName { get; init; }

    /// <summary>The file the locker runs from, or null or "" when Windows will not say.</summary>
    public string? ImagePath { get; init; }

    /// <summary>The short name of the Windows service the locker is, as Restart Manager gives it, or null.</summary>
    public string? ServiceName { get; init; }

    /// <summary>What a screen reader calls the grid row, rather than the record's fields (#2785).</summary>
    public override string ToString() => $"{ProcessName} ({ProcessId})";

    /// <summary>Friendly label, e.g. "explorer.exe (12345)".</summary>
    public string Display => $"{ProcessName} ({ProcessId})";

    public string StartTimeDisplay => StartTime is { } t ? t.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : "—";

    /// <summary>
    /// True for processes the Restart Manager flags as critical/system — terminating
    /// these is dangerous and the UI should warn or block.
    /// </summary>
    public bool IsCritical => AppType.Equals("RmCritical", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// What kind of program this is, in plain words, for the Type column and the export. <see cref="AppType"/> keeps
    /// the Restart Manager's own name, which <see cref="IsCritical"/> compares, and the column showed it as it was:
    /// "RmExplorer", and "RmCritical" for the one process not to end (#2813).
    /// </summary>
    public string TypeDisplay => AppType.ToUpperInvariant() switch
    {
        "RMMAINWINDOW" => "App window",
        "RMOTHERWINDOW" => "Background window",
        "RMSERVICE" => "Windows service",
        "RMEXPLORER" => "File Explorer",
        "RMCONSOLE" => "Console app",
        "RMCRITICAL" => "Needed by Windows",
        _ => "Other",
    };
}
