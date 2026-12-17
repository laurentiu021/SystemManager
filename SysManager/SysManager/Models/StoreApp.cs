// SysManager · StoreApp
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using CommunityToolkit.Mvvm.ComponentModel;

namespace SysManager.Models;

/// <summary>
/// A removable Windows Store (Appx/MSIX) app, as reported by <c>Get-AppxPackage</c>.
/// <see cref="IsSelected"/> drives bulk removal; <see cref="IsProtected"/> marks
/// system-critical packages the denylist refuses to remove (shown disabled in the UI).
/// </summary>
public sealed partial class StoreApp : ObservableObject, Helpers.ISelectableRow
{
    /// <summary>What a screen reader calls the grid row, rather than the class's type name (#2785).</summary>
    public override string ToString() => DisplayName;

    [ObservableProperty] private bool _isSelected;
    [ObservableProperty] private string _status = "";

    /// <summary>The PackageFullName — the exact identifier passed to Remove-AppxPackage.</summary>
    public required string PackageFullName { get; init; }

    /// <summary>The PackageFamilyName (stable across versions) — used for matching/denylist.</summary>
    public required string PackageFamilyName { get; init; }

    /// <summary>The bare package name (e.g. "Microsoft.WindowsCalculator").</summary>
    public required string Name { get; init; }

    /// <summary>A friendly display name when the curated catalog knows one, else <see cref="Name"/>.</summary>
    public required string DisplayName { get; init; }

    public required string Publisher { get; init; }
    public required string Version { get; init; }

    /// <summary>One-line description of what the app is and what removing it affects.</summary>
    public string Description { get; init; } = "";

    /// <summary>
    /// True for system-critical packages that must never be removed: denylisted by name, or marked NonRemovable by
    /// Windows (#3397).
    /// </summary>
    public bool IsProtected { get; init; }

    /// <summary>True for items in the curated "commonly removed bloat" preset.</summary>
    public bool IsCommonBloat { get; init; }

    /// <summary>
    /// True for an app Microsoft has retired. The Store no longer offers it, so removing it cannot be undone.
    /// </summary>
    public bool IsRetired { get; init; }

    /// <summary>
    /// True for a package signed by the Microsoft Store, which can be had back from there. A PC maker's package, one a
    /// company deployed or a developer's is not in the Store, so removing it is not promised back from there (#3735).
    /// </summary>
    public bool IsFromStore { get; init; }
}
