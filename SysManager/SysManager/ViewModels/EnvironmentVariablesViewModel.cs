// SysManager · EnvironmentVariablesViewModel — view and edit Windows environment variables
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Collections.Specialized;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Serilog;
using SysManager.Helpers;
using SysManager.Models;
using SysManager.Services;

namespace SysManager.ViewModels;

/// <summary>
/// ViewModel for the Environment Variables tab. Lists User and Machine (System)
/// variables, edits values in place, adds and removes variables, and offers a
/// dedicated PATH editor (reorder, remove duplicates, flag missing folders).
/// Edits are local until the user presses Apply; Machine-scope writes need admin.
/// </summary>
public sealed partial class EnvironmentVariablesViewModel : ElevatedViewModelBase
{
    /// <inheritdoc/>
    protected internal override IRelayCommand? RefreshOnF5 => RefreshCommand;

    // What Apply and Restore backup both say of a copy that is there and could not be read just now (#1525).
    private const string BackupUnreadable =
        "The environment backup could not be read just now; no changes were made. Try again in a moment.";

    private readonly EnvironmentVariableService _service;
    private readonly IPutBackSignal? _putBack;

    // Baseline of the on-disk state, keyed "scope\0NAME" → value. Used to compute the
    // pending-change count (edits + additions + deletions) the same way PrivacyViewModel does.
    private readonly Dictionary<string, string> _baseline = new(StringComparer.Ordinal);

    // Original (scope, name) pairs captured at load — lets us delete a removed variable by
    // its real name/scope even after its working item is gone from the list.
    private readonly Dictionary<string, (EnvVarScope scope, string name)> _originals = new(StringComparer.Ordinal);

    // True while the PATH editor writes back SelectedVariable.Value, so the resulting
    // PropertyChanged does not rebuild (and discard) the entries currently being edited.
    private bool _committingPath;

    // True while the PATH editor's list is rebuilt from the value, so the rebuild is not taken for an edit of the list
    // and written back: trimmed and without empty entries, that rewrote a value being typed on every keystroke, and a
    // ; or a trailing space vanished as it was typed (#3304).
    private bool _rebuildingPath;

    // Whether each PATH folder exists: one check for each folder since the variable was selected, run off the UI
    // thread. Directory.Exists ran on every entry, on the UI thread, at each selection, keystroke and edit, and one
    // folder on a share that could not be reached held the window for the whole connection attempt (#2873).
    private readonly Func<string, bool> _folderExists;
    private readonly Action _broadcast;
    private readonly Func<string, bool> _fileExists;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, Task<bool>> _folderChecks =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The folder check started last. Internal so a test can await it.</summary>
    internal Task FolderCheck { get; private set; } = Task.CompletedTask;

    public BulkObservableCollection<EnvVariable> Variables { get; } = new();
    public BulkObservableCollection<EnvVariable> FilteredVariables { get; } = new();

    /// <summary>
    /// True when variables were read but the search and scope filters hid every one of them.
    /// </summary>
    /// <remarks>
    /// Both halves matter. Without "were read", a scope the machine has nothing in — or a read that came
    /// back empty — would be described to the user as a search that matched nothing, sending them to edit a
    /// search box that is not the problem. Same shape as <c>LogsViewModel.HasNoResults</c>, which keeps
    /// "the filters hid everything" apart from "the log could not be read".
    /// </remarks>
    [ObservableProperty] private bool _hasNoMatches;

    /// <summary>Directories of the selected PATH-like variable, with missing/duplicate flags.</summary>
    public BulkObservableCollection<PathEntry> PathEntries { get; } = new();

    public List<string> ScopeFilters { get; } = ["All", "User", "System"];

    /// <summary>
    /// The scopes a new variable can have. Not <see cref="ScopeFilters"/>: its "All" made one User variable, and the
    /// status line said "Added All variable" (#2798).
    /// </summary>
    public List<string> NewScopes { get; } = ["User", "System"];

    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private string _selectedScopeFilter = "All";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPendingChanges))]
    private int _pendingChangeCount;

    public bool HasPendingChanges => PendingChangeCount > 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsPathSelected))]
    private EnvVariable? _selectedVariable;

    public bool IsPathSelected => SelectedVariable?.IsPathLike == true;

    // Add-new row.
    [ObservableProperty] private string _newName = "";
    [ObservableProperty] private string _newValue = "";
    [ObservableProperty] private string _newScope = "User";

    // Add-directory row (PATH editor).
    [ObservableProperty] private string _newDirectory = "";

    public EnvironmentVariablesViewModel(EnvironmentVariableService service, IPutBackSignal? putBack = null)
        : this(service, putBack, Directory.Exists) { }

    /// <summary>Test seam: the same view-model with the folder check supplied.</summary>
    /// <param name="service">Reads and writes the variables.</param>
    /// <param name="putBack">Says when Undo Changes put the variables back, or null.</param>
    /// <param name="folderExists">
    /// Whether a PATH folder exists. Injected so a test decides how long a check takes and sees which folders are asked
    /// about, with no real folder involved.
    /// </param>
    /// <param name="fileExists">Whether a list entry names a file; <see cref="File.Exists(string)"/> unless given.</param>
    /// <param name="broadcast">
    /// Tells running programs the variables changed; <see cref="EnvironmentVariableService.BroadcastSettingChange"/>
    /// unless a test passes its own, to hold it.
    /// </param>
    internal EnvironmentVariablesViewModel(EnvironmentVariableService service, IPutBackSignal? putBack,
                                           Func<string, bool> folderExists, Func<string, bool>? fileExists = null,
                                           Action? broadcast = null)
    {
        _fileExists = fileExists ?? File.Exists;
        _broadcast = broadcast ?? EnvironmentVariableService.BroadcastSettingChange;
        // Apply, Discard, Refresh and Restore wait for a write and the read after it: Refresh in a Restore read a half
        // restored registry, and its edits were then dropped by the restore's own read (#3725).
        PropertyChanged += (_, e) =>
        {
            if (e.PropertyName != nameof(IsBusy)) return;
            ApplyChangesCommand.NotifyCanExecuteChanged();
            DiscardChangesCommand.NotifyCanExecuteChanged();
            RefreshCommand.NotifyCanExecuteChanged();
            RestoreBackupCommand.NotifyCanExecuteChanged();
        };
        _service = service;
        _putBack = putBack;
        _folderExists = folderExists ?? throw new ArgumentNullException(nameof(folderExists));
        if (_putBack is not null) _putBack.PutBack += OnPutBack;
        // Read both env hives off the UI thread so the eagerly-built VM doesn't block
        // startup; the UI update runs back on the UI thread (ConfigureAwait true).
        InitializeAsync(LoadAsync);
    }

    /// <summary>The list the tab re-read after Undo Changes restored the variables. Internal so a test can await it.</summary>
    internal Task PutBackReload { get; private set; } = Task.CompletedTask;

    // Undo Changes put the kept copy of the variables back, or tried to (#1525), so the values on screen may no longer
    // be the ones in the registry. An edit not applied yet was made against those old values, so it goes with them.
    private void OnPutBack(UndoChangeKind kind)
    {
        if (kind != UndoChangeKind.EnvironmentVariables) return;
        UiThread.Post(() =>
        {
            if (IsDisposed) return;
            PutBackReload = ReloadAfterPutBackAsync();
        });
    }

    private async Task ReloadAfterPutBackAsync()
    {
        await LoadAsync();
        StatusMessage = "Variables read again after Undo Changes.";
    }

    private static string Key(EnvVariable v) => Key(v.Scope, v.Name);
    private static string Key(EnvVarScope scope, string name) => $"{(int)scope}\0{name.ToUpperInvariant()}";

    private async Task LoadAsync()
    {
        var loaded = await Task.Run(_service.ReadAll).ConfigureAwait(true);
        Load(loaded);
    }

    private void Load(List<EnvVariable> loaded)
    {
        foreach (var v in Variables)
            v.PropertyChanged -= OnVariablePropertyChanged;

        Variables.ReplaceWith(loaded);

        _baseline.Clear();
        _originals.Clear();
        foreach (var v in Variables)
        {
            _baseline[Key(v)] = v.Value;
            _originals[Key(v)] = (v.Scope, v.Name);
            v.PropertyChanged += OnVariablePropertyChanged;
        }

        ApplyFilter();
        RecomputePending();
        UpdateStatus();
    }

    partial void OnSearchTextChanged(string value) => ApplyFilter();
    partial void OnSelectedScopeFilterChanged(string value) => ApplyFilter();

    partial void OnSelectedVariableChanged(EnvVariable? oldValue, EnvVariable? newValue)
    {
        if (oldValue is not null)
            PathEntries.CollectionChanged -= OnPathEntriesChanged;
        // A new look checks the folders again: one created or removed since the last look is found as it is now.
        _folderChecks.Clear();
        RebuildPathEntries();
        if (IsPathSelected)
            PathEntries.CollectionChanged += OnPathEntriesChanged;
    }

    private void ApplyFilter()
    {
        IEnumerable<EnvVariable> source = Variables;

        if (SelectedScopeFilter == "User")
            source = source.Where(v => v.Scope == EnvVarScope.User);
        else if (SelectedScopeFilter == "System")
            source = source.Where(v => v.Scope == EnvVarScope.Machine);

        if (!string.IsNullOrWhiteSpace(SearchText))
        {
            var term = SearchText.Trim();
            source = source.Where(v =>
                v.Name.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                v.Value.Contains(term, StringComparison.OrdinalIgnoreCase));
        }

        FilteredVariables.ReplaceWith(source);
        HasNoMatches = Variables.Count > 0 && FilteredVariables.Count == 0;
    }

    private void OnVariablePropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(EnvVariable.Value)) return;
        RecomputePending();
        UpdateStatus();
        // Rebuild the PATH editor only for an external edit (e.g. typing in the grid),
        // never for the editor's own write-back — that would discard the live entries.
        if (!_committingPath && ReferenceEquals(sender, SelectedVariable) && IsPathSelected)
            RebuildPathEntries();
    }

    private void RecomputePending()
    {
        var pending = 0;
        var live = new HashSet<string>(StringComparer.Ordinal);
        foreach (var v in Variables)
        {
            live.Add(Key(v));
            if (!_baseline.TryGetValue(Key(v), out var baseValue)) pending++;        // added
            else if (!string.Equals(baseValue, v.Value, StringComparison.Ordinal)) pending++; // edited
        }
        foreach (var key in _baseline.Keys)
            if (!live.Contains(key)) pending++;                                       // deleted

        PendingChangeCount = pending;
    }

    // ── PATH editor ────────────────────────────────────────────────────────────

    private void RebuildPathEntries()
    {
        if (!IsPathSelected || SelectedVariable is null)
        {
            PathEntries.Clear();
            return;
        }

        var dirs = EnvironmentVariableService.SplitPath(SelectedVariable.Value);
        _rebuildingPath = true;
        try { PathEntries.ReplaceWith(dirs.Select(d => new PathEntry(d))); }
        finally { _rebuildingPath = false; }
        AnnotatePathEntries();
    }

    private void AnnotatePathEntries()
    {
        // PATHEXT entries are file extensions (.COM;.EXE;…), not directories, so a
        // directory-existence check is meaningless and would flag every entry as
        // "missing". Only annotate IsMissing for genuine directory lists (PATH/*PATH).
        var checkMissing = SelectedVariable?.IsDirectoryList == true;
        // PATH holds folders; another list, CLASSPATH say, names files too, a .jar or a .zip, which read as missing
        // folders (#3311).
        var filesCount = SelectedVariable is { } list && !list.Name.Equals("Path", StringComparison.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        List<(PathEntry Entry, Task<bool> Check)> waiting = [];
        foreach (var entry in PathEntries)
        {
            var folder = FolderOf(entry.Directory);
            entry.IsDuplicate = !seen.Add(EnvironmentVariableService.DuplicateKey(folder));
            // Not a full path, "." in CLASSPATH say, is read from a folder that is not known here, and is not called missing.
            if (!checkMissing || string.IsNullOrWhiteSpace(folder) || IsUnexpanded(folder)
                || !Path.IsPathFullyQualified(folder) || IsOnTheNetwork(folder))
            {
                entry.IsMissing = false;
                continue;
            }

            var check = filesCount
                ? _folderChecks.GetOrAdd("file|" + folder, _ => Task.Run(() => _folderExists(folder) || _fileExists(folder)))
                : _folderChecks.GetOrAdd(folder, f => Task.Run(() => _folderExists(f)));
            if (check.IsCompletedSuccessfully) entry.IsMissing = !check.Result;
            else waiting.Add((entry, check));
        }

        if (waiting.Count > 0) FolderCheck = FlagWhenCheckedAsync(waiting);
    }

    /// <summary>
    /// The folder <paramref name="entry"/> names: its variables expanded and any quotes around it taken off, as Windows
    /// reads it when it looks a command up.
    /// </summary>
    /// <remarks>
    /// The entries are kept as Windows stores them, variables and all, and the check looked for a folder literally named
    /// <c>%SystemRoot%\system32</c>, so Windows' own entries were tagged missing, inviting their removal (#3262).
    /// </remarks>
    internal static string FolderOf(string entry) => Environment.ExpandEnvironmentVariables(entry.Trim().Trim('"'));

    /// <summary>
    /// Whether <paramref name="folder"/> still names a variable once expanded: one that is not set, so the folder it
    /// stands for cannot be known, and is not called missing.
    /// </summary>
    private static bool IsUnexpanded(string folder)
    {
        var start = folder.IndexOf('%', StringComparison.Ordinal);
        return start >= 0 && folder.IndexOf('%', start + 1) > start + 1;
    }

    /// <summary>Flags each entry as its folder's check answers.</summary>
    private static async Task FlagWhenCheckedAsync(List<(PathEntry Entry, Task<bool> Check)> waiting)
    {
        foreach (var (entry, check) in waiting)
            entry.IsMissing = !await check.ConfigureAwait(true);
    }

    /// <summary>
    /// A folder on a share: a <c>\\server\share</c> path, or a drive mapped to one. It is not checked, as Windows waits
    /// for the server to answer, tens of seconds when it cannot be reached, and a share that is down now may be up when
    /// the variable is used. It is not flagged missing either.
    /// </summary>
    internal static bool IsOnTheNetwork(string folder)
    {
        var path = folder.Trim().Trim('"');
        if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal)) return true;
        if (path.Length < 2 || path[1] != ':' || !char.IsAsciiLetter(path[0])) return false;
        try { return new DriveInfo(path[..1]).DriveType == DriveType.Network; }
        catch (ArgumentException) { return false; }
    }

    /// <summary>Writes an edit of the list back to the value; a rebuild of the list from the value is not one.</summary>
    private void OnPathEntriesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (!_rebuildingPath) CommitPathEntries();
    }

    /// <summary>Writes the current PATH-entry order back into the selected variable's value.</summary>
    private void CommitPathEntries()
    {
        if (!IsPathSelected || SelectedVariable is null) return;
        _committingPath = true;
        try { SelectedVariable.Value = EnvironmentVariableService.JoinPath(PathEntries.Select(p => p.Directory)); }
        finally { _committingPath = false; }
        AnnotatePathEntries();
    }

    [RelayCommand]
    private void AddDirectory()
    {
        var dir = NewDirectory.Trim();
        if (dir.Length == 0 || SelectedVariable is null) return;
        PathEntries.Add(new PathEntry(dir)); // triggers CommitPathEntries via CollectionChanged
        NewDirectory = "";
    }

    [RelayCommand]
    private void RemoveDirectory(PathEntry? entry)
    {
        if (entry is null) return;
        PathEntries.Remove(entry);
    }

    [RelayCommand]
    private void MoveDirectoryUp(PathEntry? entry)
    {
        if (entry is null) return;
        var i = PathEntries.IndexOf(entry);
        if (i > 0) PathEntries.Move(i, i - 1);
    }

    [RelayCommand]
    private void MoveDirectoryDown(PathEntry? entry)
    {
        if (entry is null) return;
        var i = PathEntries.IndexOf(entry);
        if (i >= 0 && i < PathEntries.Count - 1) PathEntries.Move(i, i + 1);
    }

    [RelayCommand]
    private void RemoveDuplicateDirectories()
    {
        if (!IsPathSelected || SelectedVariable is null) return;
        var deduped = EnvironmentVariableService.Deduplicate(PathEntries.Select(p => p.Directory), FolderOf);
        if (deduped.Count == PathEntries.Count)
        {
            StatusMessage = "No duplicate directories found.";
            return;
        }
        var removed = PathEntries.Count - deduped.Count;
        PathEntries.ReplaceWith(deduped.Select(d => new PathEntry(d)));
        CommitPathEntries();
        StatusMessage = $"Removed {removed} duplicate director{(removed == 1 ? "y" : "ies")} — press Apply to save.";
    }

    // ── Add / delete variables ───────────────────────────────────────────────────

    [RelayCommand]
    private void AddVariable()
    {
        string name;
        try { name = EnvironmentVariableService.ValidateName(NewName); }
        catch (ArgumentException ex) { StatusMessage = ex.Message; return; }

        var scope = NewScope == "System" ? EnvVarScope.Machine : EnvVarScope.User;
        if (Variables.Any(v => v.Scope == scope && v.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
        {
            StatusMessage = $"A {NewScope} variable named '{name}' already exists.";
            return;
        }

        var added = new EnvVariable { Name = name, Scope = scope, Value = NewValue };
        added.PropertyChanged += OnVariablePropertyChanged;
        Variables.Add(added);
        ApplyFilter();
        RecomputePending();
        NewName = "";
        NewValue = "";
        StatusMessage = $"Added {NewScope} variable '{name}' — press Apply to save.";
    }

    [RelayCommand]
    private void DeleteVariable(EnvVariable? variable)
    {
        if (variable is null) return;
        if (!DialogService.Instance.Confirm(
                $"Remove the {variable.ScopeLabel} variable '{variable.Name}'?\n\n" +
                "It is removed locally now and deleted for real when you press Apply.",
                "Remove Environment Variable"))
            return;

        variable.PropertyChanged -= OnVariablePropertyChanged;
        Variables.Remove(variable);
        if (ReferenceEquals(variable, SelectedVariable)) SelectedVariable = null;
        ApplyFilter();
        RecomputePending();
        StatusMessage = $"Removed '{variable.Name}' locally — press Apply to delete it.";
    }

    // ── Apply / discard / refresh / restore ──────────────────────────────────────

    private bool NotBusy => !IsBusy;

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private async Task ApplyChanges()
    {
        if (PendingChangeCount == 0)
        {
            StatusMessage = "No changes to apply.";
            return;
        }

        // Apply and Restore both rewrite the same HKCU/HKLM environment keys. Since 1.52.51 their
        // slow parts run off the UI thread, so without a shared gate a Restore in progress and an
        // Apply (or vice-versa) could write at once and leave a nondeterministic mix. Take the
        // app-wide system-modification lock, exactly like the SFC/DISM operations do.
        using var opLock = OperationLockService.Instance.TryAcquire(OperationCategory.SystemModification, "Apply environment changes");
        if (opLock is null)
        {
            StatusMessage = $"Cannot apply now — {OperationLockService.Instance.GetActiveOperationName(OperationCategory.SystemModification)} is already running.";
            return;
        }

        var changedVariables = ChangedVariables().ToList();
        var deletedEntries = DeletedEntries().ToList();
        var touchesUser = changedVariables.Any(v => v.Scope == EnvVarScope.User)
            || deletedEntries.Any(e => e.scope == EnvVarScope.User);
        var touchesMachine = changedVariables.Any(v => v.Scope == EnvVarScope.Machine)
            || deletedEntries.Any(e => e.scope == EnvVarScope.Machine);
        if (touchesMachine && !IsElevated)
        {
            StatusMessage = SystemNeedsElevation;
            return;
        }

        if (!DialogService.Instance.Confirm(
                $"Apply {PendingChangeCount} environment change{(PendingChangeCount == 1 ? "" : "s")}?\n\n" +
                "A scope-specific safety backup is saved first so you can restore the original environment.",
                "Confirm Environment Changes"))
        {
            StatusMessage = "Apply cancelled.";
            return;
        }

        // What the tab read can be old by now. An installer that adds itself to PATH writes it while the tab is open,
        // and writing the edited copy over it took that folder out of PATH (#2798). So every variable about to be
        // written or deleted is read again, after the confirmation, and one that changed stops the whole apply.
        var changedOutside = ChangedOutside(changedVariables, deletedEntries);
        if (changedOutside.Count > 0)
        {
            StatusMessage = DescribeChangedOutside(changedOutside);
            Log.Information("Environment: {Count} variables changed outside the tab; nothing applied",
                changedOutside.Count);
            return;
        }

        // Busy from the first write to the broadcast after the last, so nothing else reads or writes the variables
        // meanwhile (#3725).
        IsBusy = true;
        IsProgressIndeterminate = true;
        try
        {
            try { _service.EnsureBackup(touchesUser, touchesMachine); }
            catch (EnvironmentVariableService.BackupRefusedException ex)
            {
                // The variables as they are cannot be kept, which is not a damaged copy, and saying it was sent the user
                // looking for a copy that may not exist (#2775).
                StatusMessage = $"No changes were made: SysManager could not take its safety copy, because {ex.Message}.";
                Log.Warning(ex, "Environment: the safety backup could not be taken; aborting apply");
                return;
            }
            catch (InvalidDataException ex)
            {
                StatusMessage = "The existing safety backup is invalid - no changes were made.";
                Log.Warning(ex, "Environment: invalid safety backup; aborting apply");
                return;
            }
            catch (EnvironmentVariableService.BackupUnreadableException ex)
            {
                // Held open by another program, not damaged: the copy is fine, and trying again may work (#1525).
                StatusMessage = BackupUnreadable;
                Log.Warning(ex, "Environment: the safety backup could not be read just now; aborting apply");
                return;
            }
            catch (IOException ex)
            {
                StatusMessage = "Could not write the safety backup — no changes were made.";
                Log.Warning(ex, "Environment: backup write failed; aborting apply");
                return;
            }
            catch (UnauthorizedAccessException ex)
            {
                StatusMessage = "Could not write the safety backup — no changes were made.";
                Log.Warning(ex, "Environment: backup write denied; aborting apply");
                return;
            }
            catch (System.Security.SecurityException ex)
            {
                StatusMessage = "Could not write the safety backup - no changes were made.";
                Log.Warning(ex, "Environment: protected backup write denied; aborting apply");
                return;
            }
            OnPropertyChanged(nameof(HasBackup));

            var refused = 0;
            List<string> skipped = [];
            var applied = 0;

            // Deletions: original variables no longer present in the working set.
            foreach (var (scope, name) in deletedEntries)
            {
                if (!EnvironmentVariableService.TryValidateName(name, out _)) { skipped.Add(name); continue; }
                if (_service.DeleteVariable(name, scope))
                {
                    applied++;
                    _baseline.Remove(Key(scope, name));
                    _originals.Remove(Key(scope, name));
                }
                else refused++;
            }

            // Adds + edits.
            foreach (var v in changedVariables)
            {
                if (!EnvironmentVariableService.TryValidateName(v.Name, out _)) { skipped.Add(v.Name); continue; }
                if (_service.SetVariable(v.Name, v.Value, v.Scope))
                {
                    applied++;
                    _baseline[Key(v)] = v.Value;
                    // Keep _originals in lock-step with _baseline. _originals is the SOLE source
                    // for DeletedEntries()/registry deletion; if an applied ADD only updated
                    // _baseline, a later delete of that same variable (same session, before any
                    // Refresh) would be counted as pending by RecomputePending (reads _baseline)
                    // yet skipped by DeletedEntries (reads _originals) — leaving it orphaned in the
                    // registry with PendingChangeCount stuck at 1.
                    _originals[Key(v)] = (v.Scope, v.Name);
                }
                else refused++;
            }

            // The count and the line first: they are what the writes did, and the broadcast below takes up to 5 seconds,
            // in which Refresh asked about "unapplied changes" that were applied (#3725).
            RecomputePending();

            StatusMessage = AppliedStatus(applied, refused, skipped);

            // Broadcast once so running processes (Explorer, new shells) pick up the changes.
            // The broadcast waits up to 5 s for windows to respond, so run it OFF the UI thread —
            // the registry writes above are fast and stay on-thread (they own the change bookkeeping).
            if (applied > 0) await Task.Run(_broadcast);
            if (refused == 0 && skipped.Count == 0)
                Log.Information("Environment: applied {Count} changes", applied);
            else
                Log.Warning("Environment: {Applied} applied, {Refused} refused by Windows, {Skipped} names not written",
                    applied, refused, skipped.Count);
        }
        finally
        {
            IsBusy = false;
            IsProgressIndeterminate = false;
        }
    }

    /// <summary>What the status line says after Apply, from what it wrote, what Windows refused and what it left.</summary>
    /// <remarks>
    /// Apply stops before its question when a System change needs administrator rights it does not have, so no write
    /// after that point failed for want of them, and every failure was still said to need them: a name with a space,
    /// which Windows allows and SysManager does not write, was sent to Run as administrator, which changes nothing
    /// (#3311). Worded from the cause, as Restore's line is (#2775).
    /// </remarks>
    internal static string AppliedStatus(int applied, int refused, IReadOnlyList<string> skipped)
    {
        var plural = applied == 1 ? "" : "s";
        if (refused == 0 && skipped.Count == 0)
            return $"Applied {applied} change{plural}. Open a new terminal to see them.";

        var said = $"Applied {applied} change{plural}" + (refused > 0 ? $"; Windows refused {refused}." : ".");
        if (skipped.Count == 0) return said;
        var names = skipped.Count <= 3
            ? FormatHelper.JoinForSentence([.. skipped])
            : $"{string.Join(", ", skipped.Take(2))} and {skipped.Count - 2} more";
        var one = skipped.Count == 1;
        return $"{said} {names} {(one ? "was" : "were")} left as {(one ? "it is" : "they are")}: SysManager does not "
            + "write a name with a space or that kind of character in it.";
    }


    /// <summary>
    /// The variables about to be written or deleted whose value in the registry is no longer the one the tab read, or
    /// could not be read again; for a new one, a variable of that name that has appeared since.
    /// </summary>
    private List<string> ChangedOutside(
        List<EnvVariable> changed, List<(EnvVarScope scope, string name)> deleted)
    {
        List<string> names = [];
        foreach (var v in changed) Check(v.Scope, v.Name);
        foreach (var (scope, name) in deleted) Check(scope, name);
        return names;

        void Check(EnvVarScope scope, string name)
        {
            var loaded = _baseline.TryGetValue(Key(scope, name), out var value);
            if (!_service.TryReadValue(name, scope, out var now)
                || (loaded ? !string.Equals(value, now, StringComparison.Ordinal) : now is not null))
            {
                names.Add($"{name} ({EnvVariable.LabelOf(scope)})");
            }
        }
    }

    /// <summary>What Apply says when variables it was about to write changed outside the tab.</summary>
    internal static string DescribeChangedOutside(IReadOnlyList<string> names)
    {
        var which = names.Count switch
        {
            1 => names[0],
            2 => $"{names[0]} and {names[1]}",
            3 => $"{names[0]}, {names[1]} and {names[2]}",
            _ => $"{names[0]}, {names[1]} and {names.Count - 2} more",
        };
        var one = names.Count == 1;
        return $"{which} {(one ? "was" : "were")} changed outside SysManager after this tab read "
               + $"{(one ? "it" : "them")}, so nothing was applied. "
               + "Press Refresh to see the change, then make yours again.";
    }

    private IEnumerable<EnvVariable> ChangedVariables() => Variables.Where(v =>
        !_baseline.TryGetValue(Key(v), out var baseValue) ||
        !string.Equals(baseValue, v.Value, StringComparison.Ordinal));

    private IEnumerable<(EnvVarScope scope, string name)> DeletedEntries()
    {
        var live = Variables.Select(Key).ToHashSet(StringComparer.Ordinal);
        return _originals.Where(kv => !live.Contains(kv.Key)).Select(kv => kv.Value);
    }

    /// <summary>True once a pristine backup exists (after the first Apply) — enables Restore.</summary>
    public bool HasBackup => _service.HasBackup;

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private async Task RestoreBackup()
    {
        if (!_service.HasBackup)
        {
            StatusMessage = "There is no backup to restore yet — it is created the first time you apply changes.";
            return;
        }

        // Serialize against Apply (and other system-modification operations) so the two can't
        // rewrite the same environment keys concurrently — see ApplyChanges for the full note.
        using var opLock = OperationLockService.Instance.TryAcquire(OperationCategory.SystemModification, "Restore environment backup");
        if (opLock is null)
        {
            StatusMessage = $"Cannot restore now — {OperationLockService.Instance.GetActiveOperationName(OperationCategory.SystemModification)} is already running.";
            return;
        }

        // What restoring would change, read before asking, so the question names each variable, as Undo Changes asks
        // for the same restore. It said only that it "removes variables added since", though a copy kept since the
        // first Apply rewrites PATH without every folder installers added after it (#2775).
        EnvironmentVariableService.RestorePreview? preview;
        try
        {
            preview = await Task.Run(_service.PreviewRestore);
        }
        catch (EnvironmentVariableService.BackupUnreadableException)
        {
            StatusMessage = BackupUnreadable;
            return;
        }
        catch (InvalidDataException)
        {
            StatusMessage = "The available environment backup is invalid; no changes were made.";
            return;
        }
        if (preview is null)
        {
            StatusMessage = "There is no environment backup to restore.";
            return;
        }
        if (preview.Differences.Count == 0)
        {
            StatusMessage = "Your variables already match the backup, so there is nothing to restore.";
            return;
        }

        var lines = preview.Differences.Select(UndoChangesService.EnvironmentLine).ToList();
        var machineLeft = !IsElevated && preview.Differences.Any(d => d.Scope == EnvVarScope.Machine);
        if (!DialogService.Instance.Confirm(RestoreQuestion(lines, machineLeft), "Restore Environment"))
        {
            StatusMessage = "Restore cancelled.";
            return;
        }

        // Restore rewrites many variables and then broadcasts (up to 5 s) — both run off the
        // UI thread; the list is re-read off-thread too via LoadAsync so the window stays live.
        // Busy until that read is in, so Refresh cannot read a half-restored registry meanwhile (#3725).
        IsBusy = true;
        IsProgressIndeterminate = true;
        try
        {
            var r = await Task.Run(_service.RestoreFromBackup);
            if (r.InvalidBackup)
            {
                StatusMessage = r.UnreadableBackup
                    ? BackupUnreadable
                    : "The available environment backup is invalid; no changes were made.";
                return;
            }
            if (!r.HadBackup)
            {
                StatusMessage = "There is no environment backup to restore.";
                return;
            }

            if (r.Restored > 0 || r.Removed > 0) await Task.Run(_broadcast);
            await LoadAsync();

            StatusMessage = RestoredStatus(r, IsElevated);
        }
        finally
        {
            IsBusy = false;
            IsProgressIndeterminate = false;
        }
    }

    /// <summary>The question Restore asks: each variable it would change, as Undo Changes words them.</summary>
    internal static string RestoreQuestion(IReadOnlyList<string> lines, bool machineWideLeft) =>
        $"Restore your environment variables from the backup?\n\n{UndoChangesService.Bullets(lines)}\n\n"
        + "Every variable goes back to the backup, including changes other programs made since, and the ones added "
        + "since are removed."
        + (machineWideLeft
            ? " System variables can only be restored when running as administrator, so the machine-wide ones above "
              + "are left as they are."
            : "");

    /// <summary>What the status line says after a restore, from what it changed.</summary>
    /// <remarks>
    /// A refusal is said to need administrator only when it was a machine-wide variable and SysManager is not running
    /// as administrator, and a variable the restore cannot write is named apart. Every refusal, those included, was
    /// said to need administrator rights, elevated or not (#2775).
    /// </remarks>
    internal static string RestoredStatus(EnvironmentVariableService.RestoreResult r, bool isElevated)
    {
        var needAdmin = isElevated ? 0 : r.FailedMachine;
        var refused = r.Failed - needAdmin;
        var said = r.Failed == 0
            ? $"Restored {r.Restored} variable{(r.Restored == 1 ? "" : "s")}"
              + (r.Removed > 0 ? $" and removed {r.Removed} added since." : ".")
            : $"Restored {r.Restored}, removed {r.Removed}"
              + (needAdmin > 0 ? $"; {needAdmin} need{(needAdmin == 1 ? "s" : "")} administrator rights" : "")
              + (refused > 0 ? $"; Windows refused {refused}" : "")
              + ".";
        if (r.Skipped.Count == 0) return said;

        var names = r.Skipped.Count <= 3
            ? FormatHelper.JoinForSentence([.. r.Skipped])
            : $"{string.Join(", ", r.Skipped.Take(2))} and {r.Skipped.Count - 2} more";
        var one = r.Skipped.Count == 1;
        return $"{said} {names} {(one ? "was" : "were")} left as {(one ? "it is" : "they are")}: SysManager does not "
            + "write a name with a space or that kind of character in it.";
    }

    /// <inheritdoc/>
    protected override string? UnappliedChangesButton => PendingChangeCount > 0 ? "Apply" : null;

    /// <summary>
    /// What Apply says when a System change needs administrator rights it does not have. It sent the user to restart,
    /// which dropped every change not applied with no word that they had to be made again (#3311).
    /// </summary>
    internal const string SystemNeedsElevation =
        "Some changes affect System variables, which need administrator rights. Run as administrator, then make the "
        + "changes again: changes not applied are not kept across the restart.";

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private async Task DiscardChanges()
    {
        await LoadAsync();
        StatusMessage = "Pending changes discarded.";
    }

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private async Task Refresh()
    {
        // A read replaces the variables and their baseline, so an added variable, a deletion already confirmed or a
        // PATH reorder not applied yet went with no word, F5 included, even from the value box (#2734).
        if (PendingChangeCount > 0
            && !DialogService.Instance.Confirm(UnappliedChanges.Question("Apply"), UnappliedChanges.Title))
        {
            StatusMessage = UnappliedChanges.Kept("Apply");
            return;
        }

        await LoadAsync();
        StatusMessage = "Variables refreshed.";
        Log.Information("Environment: refreshed variable list");
    }

    private void UpdateStatus()
    {
        var userCount = Variables.Count(v => v.Scope == EnvVarScope.User);
        var sysCount = Variables.Count(v => v.Scope == EnvVarScope.Machine);
        var summary = $"{userCount} user · {sysCount} system variables.";
        if (PendingChangeCount > 0)
            summary += $" {PendingChangeCount} pending change{(PendingChangeCount == 1 ? "" : "s")} — press Apply.";
        StatusMessage = summary;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (_putBack is not null) _putBack.PutBack -= OnPutBack;
            if (IsPathSelected)
                PathEntries.CollectionChanged -= OnPathEntriesChanged;
            foreach (var v in Variables)
                v.PropertyChanged -= OnVariablePropertyChanged;
        }
        base.Dispose(disposing);
    }
}
