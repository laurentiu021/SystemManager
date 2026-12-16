// SysManager · LeftoverService — finds and removes what an uninstall left behind
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;
using Serilog;
using SysManager.Helpers;
using SysManager.Models;

namespace SysManager.Services;

/// <summary>What removing the ticked leftovers did.</summary>
/// <param name="Removed">The items that are gone: sent to the Recycle Bin, deleted after a backup, or already gone.</param>
/// <param name="BytesFreed">
/// The size of the folders SysManager sent to the Recycle Bin, as measured when they were found, with a folder inside
/// another counted once.
/// </param>
/// <param name="Errors">One sentence per item that was not removed, naming it and why.</param>
/// <param name="Stopped">
/// The removal was cancelled before every item was tried. The items it did not try are in neither list.
/// </param>
public sealed record LeftoverRemoval(IReadOnlyList<LeftoverItem> Removed, long BytesFreed, IReadOnlyList<string> Errors,
                                     bool Stopped = false);

/// <summary>Finds what an uninstall left behind, and removes the items the user ticks (#1527).</summary>
public interface ILeftoverService
{
    /// <summary>What <paramref name="probe"/>'s app left behind, with each folder's size. Runs off the UI thread.</summary>
    Task<LeftoverGroup> FindAsync(UninstallProbe probe, IReadOnlyCollection<UninstallProbe> stillInstalled,
                                  CancellationToken ct = default);

    /// <summary>
    /// Sends the folders to the Recycle Bin and deletes the keys after exporting each to a <c>.reg</c> file. Every
    /// item is checked again first, against the search's rules and what Windows lists as installed now: a folder that
    /// turned into a link, gained one, or could not be looked through whole since it was found is refused, and so is
    /// anything an app installed since lives in or answers to. Cancelled, it stops before the next item and returns
    /// what it removed, marked <c>Stopped</c>.
    /// </summary>
    Task<LeftoverRemoval> RemoveAsync(IReadOnlyList<LeftoverItem> items, CancellationToken ct = default);

    /// <summary>
    /// The items an earlier session could not remove for want of administrator rights, checked against the PC again:
    /// what is gone, now refused, now used by an installed app, or left by an app installed again since is dropped,
    /// from the list and from the record. None arrives ticked. Empty when there are none or the record cannot be read.
    /// </summary>
    IReadOnlyList<LeftoverGroup> LoadPending();

    /// <summary>Adds the items in <paramref name="groups"/> that need administrator rights to the record.</summary>
    void RememberPending(IReadOnlyList<LeftoverGroup> groups);

    /// <summary>Drops <paramref name="folders"/> from the record, and the record itself once it is empty.</summary>
    void ForgetPending(IReadOnlyCollection<string> folders);
}

/// <summary>The leftover search and removal behind the Uninstaller's "Left behind" card.</summary>
/// <remarks>
/// <para><b>Folders go to the Recycle Bin</b> through <see cref="RecycleBinHelper.SendToRecycleBin"/>, so a wrong
/// guess can be put back. A folder that holds a link anywhere inside is never offered: what the Recycle Bin does with
/// a link it is handed is the shell's business, and a leftover is not worth finding out. <b>Keys are exported
/// first</b>, with <c>reg.exe export</c> into <c>%LocalAppData%\SysManager\Backups\Uninstaller</c>, and deleted only
/// once the export exists; only keys under <c>HKEY_CURRENT_USER\Software</c> are ever offered.</para>
/// <para><b>What needs administrator rights is remembered.</b> Uninstalling runs without them, so a leftover under
/// Program Files or ProgramData usually cannot be removed in the same session. Those items are kept in
/// <c>%LocalAppData%\SysManager\uninstaller-leftovers.json</c> and offered again when the Uninstaller is opened in a
/// session that runs as administrator. The <c>%LocalAppData%</c> is the signed-in account's: on a standard account,
/// that session runs as whoever's password was typed, and it read that administrator's record instead (#3335).</para>
/// </remarks>
public sealed class LeftoverService : ILeftoverService
{
    /// <summary>How many exports are kept for one key, as Right-Click Menu keeps.</summary>
    private const int BackupsKeptPerKey = ContextMenuService.BackupsKeptPerKey;

    /// <summary>Why a folder whose walk met a link is refused, as the end of a sentence.</summary>
    private const string HoldsALink = "holds a link to another folder";

    /// <summary>Why a folder the walk could not list all of is refused, as the end of a sentence.</summary>
    private const string NotLookedThroughWhole =
        "has a folder inside that SysManager could not open, so it could not be checked for links";

    /// <summary>
    /// Confidence is written by name, so the record still reads correctly if the enum is ever reordered.
    /// </summary>
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter<LeftoverConfidence>() },
    };

    private readonly IPowerShellRunner _ps;
    private readonly ILeftoverEnvironment _env;
    private readonly string _pendingPath;
    private readonly string _backupDir;
    private readonly Func<string, bool> _recycle;
    private readonly Func<string, bool> _deleteKey;

    /// <summary>
    /// Whether the record is in another account's profile than the one SysManager runs as: the signed-in person's,
    /// while SysManager runs elevated as an administrator.
    /// </summary>
    private readonly bool _recordIsAnotherAccounts;

    /// <summary>
    /// Held across each read and write of the record: an uninstall run remembering items while the card forgets the
    /// ones just removed would otherwise each write back a copy taken before the other landed.
    /// </summary>
    private readonly Lock _pendingLock = new();

    /// <summary>The service production uses: the real folders and registry.</summary>
    public LeftoverService(IPowerShellRunner ps)
        : this(ps, new SystemLeftoverEnvironment(), RecycleBinHelper.SendToRecycleBin, DeleteCurrentUserKey)
    {
    }

    /// <summary>A service over <paramref name="env"/>, so a test supplies the folders, the registry and both removals.</summary>
    /// <param name="ps">Runs <c>reg.exe export</c>.</param>
    /// <param name="env">Where to look and what is never offered; its <c>LocalAppData</c> also holds the record and backups.</param>
    /// <param name="recycle">
    /// Sends a folder to the Recycle Bin. Defaults to refusing, so a test that leaves it out cannot send anything of
    /// the PC running it to the bin.
    /// </param>
    /// <param name="deleteKey">Deletes a key under <c>HKEY_CURRENT_USER</c>. Defaults to refusing, for the same reason.</param>
    internal LeftoverService(IPowerShellRunner ps, ILeftoverEnvironment env,
                             Func<string, bool>? recycle = null, Func<string, bool>? deleteKey = null)
    {
        _ps = ps ?? throw new ArgumentNullException(nameof(ps));
        _env = env ?? throw new ArgumentNullException(nameof(env));
        var home = Path.Combine(env.LocalAppData, "SysManager");
        // The backups are of this session's own keys, so they stay in its own profile; the record is the signed-in
        // person's, whose uninstall wrote it.
        var recordHome = env.SignedInLocalAppData ?? env.LocalAppData;
        _pendingPath = Path.Combine(recordHome, "SysManager", "uninstaller-leftovers.json");
        _recordIsAnotherAccounts = !SameFolder(recordHome, env.LocalAppData);
        _backupDir = Path.Combine(home, "Backups", "Uninstaller");
        _recycle = recycle ?? (_ => false);
        _deleteKey = deleteKey ?? (_ => false);
    }

    /// <summary>The folder the <c>.reg</c> backups are written to.</summary>
    internal string BackupDirectory => _backupDir;

    /// <summary>The record of what is waiting for administrator rights.</summary>
    internal string PendingPath => _pendingPath;

    public Task<LeftoverGroup> FindAsync(UninstallProbe probe, IReadOnlyCollection<UninstallProbe> stillInstalled,
                                         CancellationToken ct = default)
        => Task.Run(() =>
        {
            var findings = LeftoverFinder.Find(probe, _env, stillInstalled);
            var items = new List<LeftoverItem>();
            var notOffered = new List<string>(findings.NotOffered);
            foreach (var item in findings.Items)
            {
                ct.ThrowIfCancellationRequested();
                if (item.Kind == LeftoverKind.Folder)
                {
                    var (bytes, holdsLink, whole) = MeasureFolder(item.Location, ct);
                    if (WalkRefusal(holdsLink, whole) is { } refused)
                    {
                        notOffered.Add($"Not offered: {item.Location} {refused}.");
                        continue;
                    }
                    item.SizeBytes = bytes;
                }
                items.Add(item);
            }

            return new LeftoverGroup
            {
                AppName = probe.Name,
                Publisher = probe.Publisher,
                Items = new ObservableCollection<LeftoverItem>(items),
                NotOffered = notOffered,
            };
        }, ct);

    /// <inheritdoc/>
    /// <remarks>
    /// A cancelled removal returns what it did rather than throwing: what it had sent to the Recycle Bin was gone
    /// all the same, and the card would have kept it ticked (#2783). Cancelling is noticed between items, and while
    /// a folder is measured again or a key exported, both before anything of that item is removed. The token is
    /// not given to <c>Task.Run</c> for the same reason: a removal cancelled before it starts still says so.
    /// </remarks>
    public Task<LeftoverRemoval> RemoveAsync(IReadOnlyList<LeftoverItem> items, CancellationToken ct = default)
        => Task.Run(async () =>
        {
            var removed = new List<LeftoverItem>();
            var recycled = new List<LeftoverItem>();
            var errors = new List<string>();
            var stopped = false;
            // What Windows lists as installed now, read once for the whole removal. The card stays until it is
            // dismissed, so the app can have been installed again, or another app into the same folder, since.
            var installed = LeftoverFinder.OthersStillInstalled([], _env);

            foreach (var item in items)
            {
                if (ct.IsCancellationRequested)
                {
                    stopped = true;
                    break;
                }

                try
                {
                    if (item.Kind == LeftoverKind.Folder)
                    {
                        switch (RemoveFolder(item, installed, errors, ct))
                        {
                            case FolderOutcome.Recycled: removed.Add(item); recycled.Add(item); break;
                            case FolderOutcome.AlreadyGone: removed.Add(item); break;
                        }
                    }
                    else if (await RemoveKeyAsync(item, installed, errors, ct).ConfigureAwait(false))
                    {
                        removed.Add(item);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    stopped = true;
                    break;
                }
            }

            return new LeftoverRemoval(removed, LeftoverFinder.DistinctBytes(recycled), errors, stopped);
        });

    private enum FolderOutcome { Recycled, AlreadyGone, Kept }

    private FolderOutcome RemoveFolder(LeftoverItem item, (IReadOnlyList<UninstallProbe> Apps, bool Complete) installed,
                                       List<string> errors, CancellationToken ct)
    {
        // Gone already, most often because a folder that held it went first: nothing is left to remove.
        if (!Directory.Exists(item.Location)) return FolderOutcome.AlreadyGone;

        // Checked again now rather than trusted from the search: a folder can be swapped for a link in between,
        // or have one put inside it, or an app can be installed into it. The shell takes a path, so the moment between
        // this check and its move is not closed; it is the same window File Shredder documents, kept as small as
        // doing the walk last makes it.
        var why = LeftoverFinder.Refusal(item.Location, _env) ?? InstalledSince(item, installed);
        if (why is null)
        {
            var (_, holdsLink, whole) = MeasureFolder(item.Location, ct);
            why = WalkRefusal(holdsLink, whole);
        }
        if (why is not null)
        {
            errors.Add($"{item.Location}: not removed, because it {why}.");
            return FolderOutcome.Kept;
        }

        if (_recycle(item.Location)) return FolderOutcome.Recycled;
        errors.Add($"{item.Location}: Windows did not send it to the Recycle Bin.");
        return FolderOutcome.Kept;
    }

    private async Task<bool> RemoveKeyAsync(
        LeftoverItem item, (IReadOnlyList<UninstallProbe> Apps, bool Complete) installed, List<string> errors,
        CancellationToken ct)
    {
        var shown = item.DisplayLocation;
        if (!LeftoverFinder.IsSafeKeyPath(item.Location))
        {
            errors.Add($"{shown}: not removed, because its name cannot be passed safely to reg.exe.");
            return false;
        }
        if (!_env.RegistryKeyExists(item.Location)) return true;
        if (InstalledSince(item, installed) is { } why)
        {
            errors.Add($"{shown}: not removed, because it {why}.");
            return false;
        }

        var backup = await ExportKeyAsync(item.Location, ct).ConfigureAwait(false);
        if (backup is null)
        {
            errors.Add($"{shown}: not removed, because its backup copy could not be saved.");
            return false;
        }

        if (_deleteKey(item.Location))
        {
            Log.Information("Uninstaller leftovers: deleted {Key}, backup {Backup}", shown, backup);
            return true;
        }
        errors.Add($"{shown}: Windows did not let SysManager delete it. Its backup is in {backup}.");
        return false;
    }

    /// <summary>
    /// Why an app installed since the search now owns <paramref name="item"/>, as the end of a sentence, or null.
    /// </summary>
    /// <remarks>
    /// The rules the search applied, and <see cref="LoadPending"/> applies, run again against the uninstall entries
    /// Windows holds now: the app's own name registered again; another app living in the folder, inside it or around
    /// it; and, for what was found by a name, an installed app answering to that name. As in the search, nothing found
    /// by a name is removed while that list cannot be read whole; the install folder came from the app's own entry,
    /// so it is held to the first two rules only.
    /// </remarks>
    private string? InstalledSince(LeftoverItem item, (IReadOnlyList<UninstallProbe> Apps, bool Complete) installed)
    {
        var (apps, complete) = installed;
        if (item.AppName.Length > 0
            && apps.Any(a => string.Equals(a.Name, item.AppName, StringComparison.OrdinalIgnoreCase)))
            return "was left by an app that is installed again";
        if (item.Kind == LeftoverKind.Folder && LeftoverFinder.SharedWith(item.Location, apps, _env) is { } shared)
            return shared;
        if (item.Confidence == LeftoverConfidence.Certain) return null;
        if (!complete) return "could not be checked against every installed program";

        if (item.Confidence == LeftoverConfidence.Guess && item.Publisher.Length > 0)
        {
            return LeftoverFinder.IsShared(item.Publisher, apps)
                ? $"is shared with another installed {item.Publisher} app"
                : null;
        }
        var name = item.Kind == LeftoverKind.RegistryKey
            ? item.Location.Split('\\')[^1]
            : Path.GetFileName(item.Location);
        return LeftoverFinder.IsShared(name, apps) ? "may belong to another installed app" : null;
    }

    /// <summary>Exports a key to a new <c>.reg</c> file and returns its path, or null when no export was written.</summary>
    private async Task<string?> ExportKeyAsync(string subKey, CancellationToken ct)
    {
        try
        {
            var safeName = string.Join("_", subKey.Split(Path.GetInvalidFileNameChars()));
            var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
            // A new file, never one through a link, and never overwritten (ContextMenuService.NewBackupFile).
            if (ContextMenuService.NewBackupFile(_backupDir, safeName, stamp) is not { } file) return null;
            var exit = await _ps.RunProcessAsync(
                    "reg.exe", $"export \"HKCU\\{subKey}\" \"{file}\"", ct, PowerShellRunner.OemEncoding)
                .ConfigureAwait(false);
            if (exit != 0 || !File.Exists(file) || new FileInfo(file).Length == 0) return null;

            ContextMenuService.PruneBackups(_backupDir, safeName, BackupsKeptPerKey);
            return file;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException
                                      or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            Log.Warning("Uninstaller leftovers: exporting {Key} failed: {Error}", subKey, ex.Message);
            return null;
        }
    }

    public IReadOnlyList<LeftoverGroup> LoadPending()
    {
        lock (_pendingLock)
        {
            var (stored, _) = ReadStored();
            if (stored is null || stored.Count == 0) return [];

            // The record is only ever read in a session that runs as administrator, which has never seen the
            // Uninstaller's list; the uninstall entries Windows holds are what decides whether a folder is in use now.
            var (others, complete) = LeftoverFinder.OthersStillInstalled([], _env);
            if (!complete)
            {
                // This IS the only list on this path (there is no Uninstaller list behind it here), so an
                // incomplete read must refuse to re-offer anything this time rather than risk re-offering a
                // folder another installed app still owns, or a group whose app was reinstalled (#2825). The
                // stored record is left untouched — WriteStored below is never reached — so this is retried
                // whole the next time the list can be read.
                Log.Warning("Uninstaller leftovers: could not read the installed-programs list completely; deferring pending leftovers");
                return [];
            }
            var groups = new List<LeftoverGroup>();
            var kept = new List<StoredGroup>();
            foreach (var group in stored)
            {
                // An app installed again since is not gone any more, so nothing it left is a leftover now either.
                if (others.Any(o => string.Equals(o.Name, group.AppName, StringComparison.OrdinalIgnoreCase))) continue;

                var items = new ObservableCollection<LeftoverItem>();
                var keptFolders = new List<StoredFolder>();
                foreach (var folder in group.Folders)
                {
                    // Only a folder the record was allowed to hold: RememberPending keeps only folders that need
                    // administrator rights, and the record sits in the user's own profile, where anything running as
                    // the user can add to it. Without this, another account's profile or C:\Users\Public written into
                    // it was offered for removal in the administrator session (#2747).
                    if (!LeftoverFinder.IsInAdministratorFolder(folder.Path, _env)) continue;
                    // Only what is still there and still allowed is offered again; the size is measured now.
                    if (!Directory.Exists(folder.Path)) continue;
                    if (LeftoverFinder.Refusal(folder.Path, _env) is not null) continue;
                    if (LeftoverFinder.SharedWith(folder.Path, others, _env) is not null) continue;
                    // Found by its name, so refused again by its name, exactly as the search refused it, when an app
                    // answering to that name has been installed since.
                    if (folder.Confidence == LeftoverConfidence.Probably
                        && LeftoverFinder.IsShared(Path.GetFileName(folder.Path), others)) continue;
                    var (bytes, holdsLink, whole) = MeasureFolder(folder.Path, CancellationToken.None);
                    if (WalkRefusal(holdsLink, whole) is not null) continue;

                    // Nothing arrives ticked, Certain included. The record sits in the user's own profile, where
                    // anything running as the user could have rewritten it since; a session with administrator
                    // rights removes only what the user ticks in it.
                    keptFolders.Add(folder);
                    items.Add(new LeftoverItem
                    {
                        Location = folder.Path,
                        Kind = LeftoverKind.Folder,
                        Confidence = folder.Confidence,
                        Publisher = folder.Publisher,
                        NeedsAdministrator = LeftoverFinder.NeedsAdministrator(folder.Path, _env),
                        SizeBytes = bytes,
                        AppName = group.AppName,
                    });
                }

                if (keptFolders.Count == 0) continue;
                kept.Add(group with { Folders = keptFolders });
                groups.Add(new LeftoverGroup { AppName = group.AppName, Publisher = group.Publisher, Items = items });
            }

            if (kept.Count != stored.Count || kept.Sum(g => g.Folders.Count) != stored.Sum(g => g.Folders.Count))
                WriteStored(kept);
            return groups;
        }
    }

    public void RememberPending(IReadOnlyList<LeftoverGroup> groups)
    {
        lock (_pendingLock)
        {
            // A record that could not be read is not "none": writing the new groups over it lost every leftover an
            // earlier session had queued (#2747), the case StoreFile exists for (#2521).
            var (read, unparsable) = ReadStored();
            if (read is null)
            {
                Log.Warning("Uninstaller leftovers: pending record unreadable; these leftovers were not queued");
                return;
            }
            var stored = read.ToList();
            var added = false;
            foreach (var group in groups)
            {
                var folders = group.Items
                    .Where(i => i.NeedsAdministrator && i.Kind == LeftoverKind.Folder)
                    .Where(i => !stored.Any(s => s.Folders.Any(f => string.Equals(f.Path, i.Location, StringComparison.OrdinalIgnoreCase))))
                    .Select(i => new StoredFolder(i.Location, i.Confidence, i.Publisher))
                    .ToList();
                if (folders.Count == 0) continue;

                stored.Add(new StoredGroup(group.AppName, group.Publisher, folders));
                added = true;
            }
            if (!added) return;
            // One that does not parse is kept beside the new record, never written over.
            if (unparsable && !StoreFile.SetAside(_pendingPath)) return;
            WriteStored(stored);
        }
    }

    public void ForgetPending(IReadOnlyCollection<string> folders)
    {
        lock (_pendingLock)
        {
            var (stored, _) = ReadStored();
            if (stored is null || stored.Count == 0 || folders.Count == 0) return;
            var kept = stored
                .Select(s => s with
                {
                    Folders = [.. s.Folders.Where(f => !folders.Contains(f.Path, StringComparer.OrdinalIgnoreCase))],
                })
                .Where(s => s.Folders.Count > 0)
                .ToList();
            WriteStored(kept);
        }
    }

    /// <summary>
    /// The stored groups: empty when there is no record yet, null when the record is there and could not be read.
    /// Unparsable is true when it was read and is not a record, and then the groups are empty.
    /// </summary>
    private (IReadOnlyList<StoredGroup>? Groups, bool Unparsable) ReadStored()
    {
        if (!RecordFolderIsSafe()) return (null, false);
        var json = StoreFile.ReadText(_pendingPath);
        if (json is null) return (null, false);
        return ParseOrNull(json) is { } groups ? (groups, false) : ([], true);
    }

    private void WriteStored(IReadOnlyList<StoredGroup> stored)
    {
        if (!RecordFolderIsSafe()) return;
        try
        {
            if (stored.Count == 0)
            {
                if (File.Exists(_pendingPath)) File.Delete(_pendingPath);
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(_pendingPath)!);
            AtomicFile.WriteAllText(_pendingPath, Serialize(stored));
        }
        catch (IOException ex) { Log.Warning("Uninstaller leftovers: pending record not saved: {Error}", ex.Message); }
        catch (UnauthorizedAccessException ex) { Log.Warning("Uninstaller leftovers: pending record denied: {Error}", ex.Message); }
    }

    /// <summary>One remembered folder, with how sure the search was and, for a guess, the publisher it was named after.</summary>
    internal sealed record StoredFolder(string Path, LeftoverConfidence Confidence, string Publisher);

    /// <summary>One app's remembered items. Folders only: no key is ever under HKLM, so none needs administrator.</summary>
    internal sealed record StoredGroup(string AppName, string Publisher, List<StoredFolder> Folders);

    /// <summary>The stored groups, or none for a record that is empty, malformed or from a future shape.</summary>
    internal static IReadOnlyList<StoredGroup> Parse(string? json) => ParseOrNull(json) ?? [];

    /// <summary>
    /// Whether the record may be read and written where it is: always in SysManager's own profile, and in another
    /// account's only when no link stands on the way to its folder.
    /// </summary>
    /// <remarks>
    /// The signed-in person's profile is theirs to change, and this session runs as administrator. A junction where the
    /// record's folder should be would have that session write the record, and delete it, wherever the junction led.
    /// </remarks>
    private bool RecordFolderIsSafe()
    {
        if (!_recordIsAnotherAccounts) return true;
        var folder = Path.GetDirectoryName(_pendingPath)!;
        if (!SafeFileWalk.IsReachedThroughLink(Path.GetDirectoryName(folder)!)
            && (!Directory.Exists(folder) || !SafeFileWalk.IsReachedThroughLink(folder)))
            return true;

        Log.Warning("Uninstaller leftovers: the signed-in account's record is reached through a link; left alone");
        return false;
    }

    /// <summary>Whether <paramref name="a"/> and <paramref name="b"/> name the same folder.</summary>
    private static bool SameFolder(string a, string b) =>
        string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)),
                      Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)), StringComparison.OrdinalIgnoreCase);

    /// <summary>The record's text for <paramref name="stored"/>, as it is written.</summary>
    internal static string Serialize(IReadOnlyList<StoredGroup> stored) => JsonSerializer.Serialize(stored, JsonOptions);

    /// <summary>The stored groups, none for an empty record, or null for one that is not a record at all.</summary>
    private static IReadOnlyList<StoredGroup>? ParseOrNull(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            var groups = JsonSerializer.Deserialize<List<StoredGroup>>(json, JsonOptions);
            return groups?
                .Where(g => g is { AppName.Length: > 0, Folders: not null })
                .Select(g => g with
                {
                    Publisher = g.Publisher ?? "",
                    Folders = [.. g.Folders.Where(f => f is { Path.Length: > 0 }).Select(f => f with { Publisher = f.Publisher ?? "" })],
                })
                .Where(g => g.Folders.Count > 0)
                .ToList() ?? [];
        }
        catch (JsonException ex)
        {
            Log.Debug("Uninstaller leftovers: pending record malformed: {Error}", ex.Message);
            return null;
        }
    }

    /// <summary>
    /// The bytes in a folder, walked without following links as Deep Cleanup walks; whether a link was met on the way,
    /// since a folder holding one is never offered; and whether the walk listed every folder inside.
    /// </summary>
    /// <remarks>
    /// "No link inside" is known only for what the walk listed. A folder inside that cannot be opened is skipped, and a
    /// walk the token stops ends without a word; both read as "no link" with part of the folder never looked at, and
    /// that was the last check before the Recycle Bin. So the folders it could not list are reported, and a cancelled
    /// walk throws rather than return a verdict it never reached.
    /// </remarks>
    private static (long Bytes, bool HoldsLink, bool Whole) MeasureFolder(string path, CancellationToken ct)
    {
        var links = new List<string>();
        var unreadable = new List<string>();
        long bytes = 0;
        var options = new SafeWalkOptions { SkippedLinks = links, Unreadable = unreadable };
        foreach (var file in SafeFileWalk.Files(path, ct, options))
        {
            try { bytes += new FileInfo(file).Length; }
            catch (IOException) { /* gone or locked mid-walk: counts as nothing */ }
            catch (UnauthorizedAccessException) { /* unreadable: counts as nothing */ }
        }
        ct.ThrowIfCancellationRequested();
        return (bytes, links.Count > 0, unreadable.Count == 0);
    }

    /// <summary>Why a folder is refused for what its walk found, as the end of a sentence, or null.</summary>
    private static string? WalkRefusal(bool holdsLink, bool whole) =>
        holdsLink ? HoldsALink : whole ? null : NotLookedThroughWhole;

    private static bool DeleteCurrentUserKey(string subKey)
    {
        try
        {
            Registry.CurrentUser.DeleteSubKeyTree(subKey, throwOnMissingSubKey: false);
            return true;
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException
                                      or IOException or ArgumentException)
        {
            Log.Warning("Uninstaller leftovers: deleting HKCU\\{Key} failed: {Error}", subKey, ex.Message);
            return false;
        }
    }
}
