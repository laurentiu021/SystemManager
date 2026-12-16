// SysManager · AppPackage
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using CommunityToolkit.Mvvm.ComponentModel;

namespace SysManager.Models;

public sealed partial class AppPackage : ObservableObject, Helpers.ISelectableRow
{
    /// <summary>What a screen reader calls the grid row, rather than the class's type name (#2785).</summary>
    public override string ToString() => Name;

    [ObservableProperty] private bool _isSelected = true;
    [ObservableProperty] private string _name = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasShortenedId))]
    private string _id = string.Empty;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasUnknownVersion))]
    private string _currentVersion = string.Empty;
    [ObservableProperty] private string _availableVersion = string.Empty;
    [ObservableProperty] private string _source = "winget";
    [ObservableProperty] private string _status = PendingStatus;

    /// <summary>What an app the scan listed says until an update of it is attempted.</summary>
    public const string PendingStatus = "Pending";

    /// <summary>
    /// What winget prints in the Version column when it cannot read the installed version. It lists such an app only
    /// with <c>--include-unknown</c>, and reinstalling it does not tell winget the version either, so the app comes
    /// back on every scan.
    /// </summary>
    public const string UnknownVersion = "Unknown";

    /// <summary>
    /// True when winget cannot read the installed version, so it cannot tell whether the "update" is newer. Such a row
    /// arrives unticked and is left out of the Dashboard's count.
    /// </summary>
    public bool HasUnknownVersion => string.Equals(CurrentVersion, UnknownVersion, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// True when winget's table cut the ID short with "…", which is no ID winget can be given back. Such a row arrives
    /// unticked with <see cref="ShortenedIdStatus"/>, and Update All and the Dashboard's count leave it out: it was
    /// upgraded as "Invalid package ID." and counted as a failure on every run (#3640).
    /// </summary>
    public bool HasShortenedId => Id.EndsWith('\u2026');

    /// <summary>What a row with a shortened ID says, in place of <see cref="PendingStatus"/>.</summary>
    public const string ShortenedIdStatus =
        "winget shortened this app's ID, so SysManager cannot update it. Update it from the app itself, or with winget.";
}
