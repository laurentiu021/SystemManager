// SysManager · ProfileViewModel — export/import a portable SysManager profile
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Serilog;
using SysManager.Helpers;
using SysManager.Models;
using SysManager.Services;

namespace SysManager.ViewModels;

/// <summary>
/// ViewModel for the Profile Export/Import tab. Exports the ticked sections of SysManager's
/// configuration (theme, speed-test history, …, and the Privacy &amp; Telemetry choices) to a
/// portable JSON file, and imports such a file on another PC after one confirmation. An import
/// writes only SysManager's own config files: the privacy choices go to the Privacy &amp; Telemetry
/// tab as pending changes, so Windows changes only when the user presses Apply there (#1530).
/// </summary>
public sealed partial class ProfileViewModel : ViewModelBase
{
    /// <inheritdoc/>
    protected internal override IRelayCommand? RefreshOnF5 => RefreshCommand;

    /// <summary>The Privacy &amp; Telemetry tab, where an import's privacy choices wait to be reviewed.</summary>
    private const string PrivacyTabId = "nav-privacy-settings";

    private readonly ProfileService _service;
    private readonly IPrivacyChoicesHandoff _privacyChoices;
    private readonly INavigationService _navigation;
    private readonly IDialogService _dialog;

    /// <summary>Sections discovered for export: see <see cref="ProfileService.AvailableSections"/>.</summary>
    public BulkObservableCollection<SelectableSection> Sections { get; } = new();

    [ObservableProperty] private bool _hasSections;

    /// <summary>
    /// True while the tab is on screen. Set by <see cref="MainWindowViewModel.SetActive"/>.
    /// </summary>
    /// <remarks>
    /// Becoming visible re-reads the list. The tab is built once and kept for the whole session, which in tray
    /// mode can be days, so a setting saved on another tab since it opened was otherwise not offered for export
    /// until the user thought to press Refresh (#2477).
    /// </remarks>
    [ObservableProperty] private bool _isActive;

    /// <summary>The list refresh the tab started when it was last shown. Internal so a test can await it.</summary>
    internal Task ShownRefresh { get; private set; } = Task.CompletedTask;

    /// <summary>Builds the Profile Export/Import tab.</summary>
    /// <param name="dialog">Defaults to <see cref="DialogService.Instance"/> (#2860).</param>
    public ProfileViewModel(ProfileService service, IPrivacyChoicesHandoff privacyChoices, INavigationService navigation,
        IDialogService? dialog = null)
    {
        _service = service;
        _privacyChoices = privacyChoices;
        _navigation = navigation;
        _dialog = dialog ?? DialogService.Instance;
        StatusMessage = "Export your SysManager settings to a file, or import a profile from another PC.";
        // Refresh waits for a read or an import: F5 held down queued one full read after another (#3689).
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(IsBusy)) RefreshCommand.NotifyCanExecuteChanged();
        };
        // Read the config files off the UI thread so the eagerly-built VM doesn't block
        // startup; the collection update runs back on the UI thread.
        InitializeAsync(RefreshSectionsAsync);
    }

    partial void OnIsActiveChanged(bool value)
    {
        // Not while the first read is still running: the tab is shown the moment it is built, and that read is
        // already the fresh one.
        if (value && InitializationComplete.IsCompleted)
            ShownRefresh = RefreshSectionsAsync();
    }

    // Counts the reads of the section list, so only the newest one is shown.
    private int _sectionsRead;

    /// <summary>Reads the section list off the window's thread: every settings file, and the privacy switches.</summary>
    /// <remarks>
    /// The one read the tab makes. Refresh, F5 and the end of an import used to read it on the window's thread, which
    /// froze the window for a full pass over the files and the registry each time (#3689).
    /// </remarks>
    private async Task RefreshSectionsAsync()
    {
        var read = ++_sectionsRead;
        var available = await Task.Run(_service.AvailableSections).ConfigureAwait(true);
        if (read != _sectionsRead || IsDisposed) return;
        ApplySections(available);
    }

    private void ApplySections(IReadOnlyList<ConfigSection> available)
    {
        var fresh = available.Select(s => new SelectableSection(s)).ToList();
        CarryForwardSelection(Sections, fresh);
        Sections.ReplaceWith(fresh);
        HasSections = Sections.Count > 0;
    }

    /// <summary>
    /// Copies the user's ticks from the previous section list onto a freshly built one, matched by the
    /// section's key.
    /// </summary>
    /// <remarks>
    /// This method used to rebuild every row with <c>IsSelected = true</c> hard-coded, so a refresh did not
    /// merely forget which sections the user had chosen — it re-ticked all of them. The ticks decide what
    /// gets written into an export, so an untick that came back meant carrying over settings the user had
    /// deliberately left behind. <c>RefreshOnF5</c> is <c>RefreshCommand</c>, which calls straight through
    /// to here, so pressing F5 was enough (#2304).
    /// <para>An empty <paramref name="previous"/> is the first population, the only time every section
    /// being ticked is the answer. A list that is present with nothing selected is a DECISION and is
    /// honoured, which is why this tests the collection being empty rather than whether anything is
    /// selected.</para>
    /// <para>Keyed on <c>Section.Key</c> rather than the display name: the key is the stable identifier the
    /// service builds the section from, and a display name is presentation text that can be reworded.</para>
    /// </remarks>
    internal static void CarryForwardSelection(
        IReadOnlyCollection<SelectableSection> previous, IReadOnlyCollection<SelectableSection> fresh)
    {
        Helpers.SelectionCarry.Apply(previous, fresh, s => s.Section.Key, StringComparer.Ordinal);
    }

    /// <summary>The keys of the sections the user has ticked.</summary>
    internal IReadOnlyList<string> SelectedKeys() => [.. Sections.Where(s => s.IsSelected).Select(s => s.Section.Key)];

    /// <summary>
    /// The profile an export writes: the ticked sections, read from disk now rather than when the list was built.
    /// </summary>
    /// <remarks>
    /// The list keeps each file's contents from when it was read, and export used to write those. A theme,
    /// preset or speed test changed since the tab opened was then missing from the exported file, and importing
    /// it elsewhere restored the old values (#2477). Off the UI thread, as the list's own read is.
    /// </remarks>
    internal Task<ConfigProfile> BuildExportAsync(IReadOnlyCollection<string> keys)
        => Task.Run(() => _service.BuildProfile(DateTime.Now, keys));

    [RelayCommand]
    private async Task ExportAsync()
    {
        var keys = SelectedKeys();
        if (keys.Count == 0)
        {
            StatusMessage = "Select at least one section to export.";
            return;
        }

        var fileName = $"SysManager-Profile-{DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}.json";
        var path = _dialog.PickSaveFile(fileName, "SysManager profile (*.json)|*.json|All files (*.*)|*.*");
        if (path is null) return;

        IsBusy = true;
        IsProgressIndeterminate = true;
        try
        {
            var profile = await BuildExportAsync(keys).ConfigureAwait(true);
            if (profile.Sections.Count < keys.Count)
                await RefreshSectionsAsync().ConfigureAwait(true);   // a ticked file is gone; so is its row
            if (profile.Sections.Count == 0)
            {
                StatusMessage = "Nothing was exported: none of the selected settings are saved on this PC any more.";
                return;
            }

            await _service.ExportToFileAsync(path, profile).ConfigureAwait(true);
            StatusMessage = DescribeExport(profile.Sections.Count, keys.Count, Path.GetFileName(path));
            ToastService.Instance.Show("Profile exported", Path.GetFileName(path));
            Log.Information("Profile: exported {Count} of {Selected} sections", profile.Sections.Count, keys.Count);
        }
        catch (IOException ex) { StatusMessage = $"Export failed: {ex.Message}"; }
        catch (UnauthorizedAccessException ex) { StatusMessage = $"Export failed (access denied): {ex.Message}"; }
        finally { IsBusy = false; IsProgressIndeterminate = false; }
    }

    /// <summary>
    /// The status after an export. The sections are read when the export runs, so one the user ticked can have
    /// been deleted since the list was built; the status then says how many were left out instead of implying
    /// every ticked one was written.
    /// </summary>
    internal static string DescribeExport(int exported, int selected, string fileName)
    {
        static string Sections(int n) => $"{n} section{(n == 1 ? "" : "s")}";
        var missing = selected - exported;
        return missing > 0
            ? $"Exported {exported} of {Sections(selected)} to {fileName}. "
              + (missing == 1
                  ? "1 is no longer saved on this PC, so it was left out."
                  : $"{missing} are no longer saved on this PC, so they were left out.")
            : $"Exported {Sections(exported)} to {fileName}.";
    }

    [RelayCommand]
    private async Task ImportAsync()
    {
        var files = _dialog.PickOpenFiles("", "SysManager profile (*.json)|*.json|All files (*.*)|*.*");
        if (files.Count == 0) return;

        IsBusy = true;
        IsProgressIndeterminate = true;
        try
        {
            ConfigProfile? profile;
            try { profile = await _service.ImportFromFileAsync(files[0]).ConfigureAwait(true); }
            catch (NotSupportedException ex) { StatusMessage = ex.Message; return; }

            await ApplyImportAsync(profile);
        }
        catch (IOException ex) { StatusMessage = $"Import failed: {ex.Message}"; }
        catch (UnauthorizedAccessException ex) { StatusMessage = $"Import failed (access denied): {ex.Message}"; }
        finally { IsBusy = false; IsProgressIndeterminate = false; }
    }

    /// <summary>
    /// What an import does once the file is read: confirm, write the config sections, and hand the privacy
    /// choices to the Privacy &amp; Telemetry tab. Internal so a test can drive it without the file dialog.
    /// </summary>
    /// <remarks>
    /// The privacy choices are never applied here, and that is the whole design (#1530). This tab only writes
    /// SysManager's own files; the choices go to the tab that already shows privacy changes before making them,
    /// which then lists every switch the profile would move. The user is taken there once the import is done.
    /// <para>Two privacy sections in one file is a hand-edited profile. The last one is used, as the last of two
    /// copies of a file section is the one <see cref="ProfileService.ApplySections"/> leaves on disk.</para>
    /// </remarks>
    internal async Task ApplyImportAsync(ConfigProfile? profile)
    {
        if (profile is null)
        {
            StatusMessage = "That file isn't a valid SysManager profile.";
            return;
        }
        if (profile.Sections.Count == 0)
        {
            StatusMessage = "The profile contains no config sections.";
            return;
        }

        // The confirmation lists only the sections this build knows, and the status counts only those. With none,
        // the import would write nothing, so there is nothing to ask (#2784).
        var known = profile.Sections.Count(s => ProfileService.DisplayNameOf(s.Key) is not null);
        if (known == 0)
        {
            StatusMessage = "Nothing to import: this version of SysManager knows none of the profile's sections.";
            return;
        }

        if (!DialogService.Instance.Confirm(DescribeImportConfirmation(profile), "Import profile"))
        {
            StatusMessage = "Import cancelled.";
            return;
        }

        // The files written and the privacy choices read off the window's thread, as the list read after them (#3689).
        var (applied, privacy) = await Task.Run(() =>
        {
            var written = _service.ApplySections(profile.Sections.Where(s => !ProfileService.IsPrivacySection(s)));
            var privacySection = profile.Sections.LastOrDefault(ProfileService.IsPrivacySection);
            return (written, privacySection is null ? null : _service.ReadPrivacyChoices(privacySection));
        }).ConfigureAwait(true);
        if (privacy is not null)
            _privacyChoices.Offer(privacy);

        await RefreshSectionsAsync();
        StatusMessage = DescribeImport(applied + (privacy is null ? 0 : 1), known,
            privacyHandedOver: privacy is not null);
        // Only an import that changed something is announced (#2454), and privacy choices change nothing yet.
        if (applied > 0)
            ToastService.Instance.Show("Profile imported", "Restart SysManager to apply all changes.");
        if (privacy is not null)
            _navigation.GoTo(PrivacyTabId);
    }

    /// <summary>
    /// The confirmation an import asks before it changes anything: what the profile holds, where it came from,
    /// and what happens to each kind of section.
    /// </summary>
    /// <remarks>
    /// None of the file's own text reaches it. Each section is named as this build names its key, because the
    /// import writes by key and the name in the file is anyone's to edit. A section this build does not know is
    /// counted, not named, since its key is the file's text too, and the import skips it (#2784).
    /// </remarks>
    internal static string DescribeImportConfirmation(ConfigProfile profile)
    {
        List<string> names = [.. profile.Sections.Select(s => ProfileService.DisplayNameOf(s.Key)).OfType<string>()];
        var unknown = profile.Sections.Count - names.Count;
        var preview = string.Join("\n", names.Select(name => $"  • {name}"));
        var text = $"Import {names.Count} section{(names.Count == 1 ? "" : "s")} from this profile?\n\n{preview}";
        if (unknown > 0)
            text += $"\n\nThe profile has {unknown} more section{(unknown == 1 ? "" : "s")} that this version of "
                + $"SysManager does not know. {(unknown == 1 ? "It is" : "They are")} skipped.";
        if (DescribeOrigin(profile) is { Length: > 0 } origin)
            text += $"\n\n{origin}";

        var overwrites = profile.Sections.Any(s =>
            !ProfileService.IsPrivacySection(s) && ProfileService.DisplayNameOf(s.Key) is not null);
        if (overwrites)
            text += "\n\nThis overwrites the matching SysManager settings on this PC. Restart SysManager afterwards for "
                + "all changes to take effect.";
        if (profile.Sections.Any(ProfileService.IsPrivacySection))
            text += "\n\nThe privacy choices in this profile are not applied here. They open on the Privacy & Telemetry "
                + "tab for you to check, and nothing changes in Windows until you press Apply there.";
        return text;
    }

    /// <summary>
    /// When the profile was exported, and by which version, as far as the file says: a date or version it does not
    /// carry is left out rather than shown as "0001-01-01" or a "v" with nothing after it, and with neither there is
    /// no line.
    /// </summary>
    /// <remarks>
    /// The version is shown only as the version number read from the file's text. Shown as written, it could carry
    /// sentences of its own into the confirmation (#2784).
    /// </remarks>
    private static string DescribeOrigin(ConfigProfile profile)
    {
        var on = profile.ExportedAt == default
            ? ""
            : " " + profile.ExportedAt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var by = Version.TryParse(profile.AppVersion, out var version) ? $" by SysManager v{version}" : "";
        return on.Length + by.Length == 0 ? "" : $"Exported{on}{by}.";
    }

    /// <summary>
    /// The status after an import. <see cref="ProfileService.ApplySections"/> skips a section whose content
    /// fails the import check, and one it cannot write, and only logs each skip. The confirm dialog listed
    /// them, so the status says how many did not land (#2454). A section this build does not know is not
    /// counted: the confirmation did not list it, and said it is skipped (#2784).
    /// </summary>
    /// <param name="applied">The sections that landed, counting privacy choices that were handed over.</param>
    /// <param name="total">The sections the confirmation listed: those of the profile this build knows.</param>
    /// <param name="privacyHandedOver">Whether privacy choices went to the Privacy &amp; Telemetry tab.</param>
    /// <remarks>
    /// Privacy choices are counted with the sections because the confirmation listed them with the rest, but
    /// they need no restart: they are waiting for Apply on their own tab, and the status says so instead.
    /// </remarks>
    internal static string DescribeImport(int applied, int total, bool privacyHandedOver = false)
    {
        static string Sections(int n) => $"{n} section{(n == 1 ? "" : "s")}";
        var filesApplied = applied - (privacyHandedOver ? 1 : 0);
        var privacy = privacyHandedOver
            ? " The profile's privacy choices are waiting on the Privacy & Telemetry tab, and nothing changes in "
              + "Windows until you press Apply there."
            : "";
        if (applied == 0)
            return $"Nothing was imported: none of the profile's {Sections(total)} could be applied. The log has the reason.";
        if (applied < total)
            return $"Imported {applied} of {Sections(total)} — {total - applied} could not be applied, and the log has "
                + "the reason."
                + (filesApplied > 0 ? " Restart SysManager to apply the imported settings." : "")
                + privacy;
        return $"Imported {Sections(applied)}."
            + (filesApplied > 0 ? " Restart SysManager to apply everything." : "")
            + privacy;
    }

    private bool NotBusy => !IsBusy;

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private async Task RefreshAsync()
    {
        IsBusy = true;
        IsProgressIndeterminate = true;
        try
        {
            await RefreshSectionsAsync();
            StatusMessage = "Section list refreshed.";
        }
        finally
        {
            IsBusy = false;
            IsProgressIndeterminate = false;
        }
    }
}

/// <summary>A config section paired with a checkbox state for selective export.</summary>
public sealed partial class SelectableSection : ObservableObject, Helpers.ISelectableRow
{
    [ObservableProperty] private bool _isSelected = true;

    public ConfigSection Section { get; }
    public string DisplayName => Section.DisplayName;

    public SelectableSection(ConfigSection section) => Section = section;
}
