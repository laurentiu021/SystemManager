// SysManager · WindowsFeature — model for Windows optional features
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using CommunityToolkit.Mvvm.ComponentModel;

namespace SysManager.Models;

/// <summary>
/// Represents a Windows optional feature with its current state.
/// </summary>
public sealed partial class WindowsFeature : ObservableObject
{
    /// <summary>What a screen reader calls the grid row, rather than the class's type name (#2785).</summary>
    public override string ToString() => DisplayName;

    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _displayName = "";
    [ObservableProperty] private bool _isEnabled;
    [ObservableProperty] private bool _requiresReboot;
    [ObservableProperty] private string _category = "Other";
    [ObservableProperty] private string _status = "";

    public SafetyLevel SafetyLevel { get; init; } = SafetyLevel.NotRated;
    public string SafetyDescription { get; init; } = "";

    /// <summary>Tells the row's switch to read <see cref="IsEnabled"/> again.</summary>
    /// <remarks>
    /// A switch turns itself over when clicked, before its command runs, and its binding is one-way, so only a change
    /// of <see cref="IsEnabled"/> turns it back. A change that was declined, refused or failed left the switch showing
    /// the opposite of the State column, and the next click asked about the wrong change (#2739).
    /// </remarks>
    public void ResetSwitch() => OnPropertyChanged(nameof(IsEnabled));

    /// <summary>
    /// Feature families whose names hold a word one of the rules below takes for another group, matched first by how the
    /// name starts (#3775).
    /// </summary>
    /// <remarks>
    /// <c>MSMQ-Container</c> holds CONTAINER and went to Virtualization, <c>Internet-Explorer-Optional-amd64</c> and
    /// <c>Printing-Foundation-InternetPrinting-Client</c> hold INTERNET and went to Networking.
    /// </remarks>
    private static readonly (string Prefix, string Category)[] KnownFamilies =
    [
        ("MSMQ-", "Networking"),
        ("Internet-Explorer-Optional-", "Legacy"),
        ("Printing-", "Media & Print"),
    ];

    /// <summary>
    /// The group a feature is listed under: by the family its name starts with when it is one of
    /// <see cref="KnownFamilies"/>, otherwise by the first group whose words the name contains.
    /// </summary>
    public static string CategorizeFeature(string featureName)
    {
        if (string.IsNullOrWhiteSpace(featureName)) return "Other";

        foreach (var (prefix, category) in KnownFamilies)
            if (featureName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return category;

        var name = featureName.ToUpperInvariant();

        if (name.Contains("HYPER") || name.Contains("VIRTUAL") ||
            name.Contains("CONTAINER") || name.Contains("SANDBOX") ||
            name.Contains("WSL") || name.Contains("LINUX"))
            return "Virtualization";

        if (name.Contains("IIS") || name.Contains("INTERNET") ||
            name.Contains("TFTP") || name.Contains("TELNET") ||
            name.Contains("SMB") || name.Contains("NFS") ||
            name.Contains("SNMP") || name.Contains("RIP"))
            return "Networking";

        if (name.Contains("NETFX") || name.Contains(".NET") ||
            name.Contains("DEVELOPER") || name.Contains("POWERSHELL") ||
            name.Contains("OPENSSH") || name.Contains("BASH"))
            return "Development";

        if (name.Contains("MEDIA") || name.Contains("PRINT") ||
            name.Contains("XPS") || name.Contains("PDF") ||
            name.Contains("SCAN") || name.Contains("FAX"))
            return "Media & Print";

        // "WORKFOLDERS" specifically — NOT a bare "WORK" substring, which also matches
        // "netWORK" and "frameWORK" and would mis-bucket unrelated features into Legacy.
        if (name.Contains("LEGACY") || name.Contains("DIRECTPLAY") ||
            name.Contains("INDEXING") || name.Contains("WORKFOLDERS"))
            return "Legacy";

        return "Other";
    }
}
