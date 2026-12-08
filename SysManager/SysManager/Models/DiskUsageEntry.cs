// SysManager · DiskUsageEntry — model for disk space analysis
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using SysManager.Helpers;

namespace SysManager.Models;

/// <summary>
/// A folder or drive with its total size and percentage of parent.
/// Used by the Disk Analyzer tab to show space breakdown.
/// </summary>
public sealed partial class DiskUsageEntry : ObservableObject
{
    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _fullPath = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SizeDisplay))]
    private long _sizeBytes;
    [ObservableProperty] private double _percentage;
    [ObservableProperty] private int _fileCount;
    [ObservableProperty] private int _folderCount;
    [ObservableProperty] private bool _isAccessDenied;

    /// <summary>
    /// Whether this row holds the files lying directly in the analysed folder rather than a subfolder. Set where the
    /// service makes that row: the row was told apart by its name, which a real folder can carry too (#3330).
    /// </summary>
    public bool IsLooseFiles { get; init; }

    /// <summary>Formatted size for display.</summary>
    public string SizeDisplay => FormatHelper.FormatSize(SizeBytes);

    /// <summary>
    /// What the folder list's row shows, as a screen reader says it: "AppData, 38.0 GB, 1,204 files, 61 folders". The
    /// class's own was its type name (#2785). Invariant, as the row's own figures are.
    /// </summary>
    public override string ToString() =>
        $"{Name}, {SizeDisplay}, {FormatHelper.Counted(FileCount, "file", "files")}, "
        + FormatHelper.Counted(FolderCount, "folder", "folders")
        + (IsAccessDenied ? ", partly unreadable" : "");
}
