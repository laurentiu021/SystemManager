// SysManager · IContextMenuService
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using SysManager.Models;

namespace SysManager.Services;

/// <summary>
/// Reads and toggles Windows Explorer shell-extension entries. Extracted as an interface so the view
/// model's toggle path can be driven at all: without it a test could neither make a toggle FAIL on
/// purpose nor let it succeed, because a real toggle writes shell keys on the machine running the suite
/// — and on an elevated CI runner that write goes through (#2180).
/// </summary>
/// <remarks>
/// What that blocked was not merely coverage. When a toggle fails, the view model explains it two
/// different ways depending on elevation, and the elevated one is the valuable half: it says the entry is
/// owned by TrustedInstaller and no amount of elevating will help, which is what stops a user relaunching
/// as administrator for nothing. Swapped, every user would take the useless path and nothing would fail.
/// <para>The menu style is here too. It was static and read the real HKEY_CURRENT_USER, so a preset whose
/// style write failed could not be tested, and the tab restarted Explorer and said the preset was applied
/// with the style unchanged (#2804). Restarting Explorer stays on <c>ExplorerShell</c>.</para>
/// </remarks>
public interface IContextMenuService
{
    /// <summary>Scans the known registry shell locations for context-menu entries.</summary>
    List<ContextMenuEntry> ScanEntries();

    /// <summary>
    /// Shows or hides an entry, and leaves the entry itself alone. True when Windows accepted the change.
    /// </summary>
    /// <remarks>
    /// A menu entry is hidden by writing <c>LegacyDisable</c> on its key, without deleting any registration, and shown
    /// again by removing it; an add-on is blocked or allowed by its CLSID on Windows' blocked-extensions list. False when
    /// the key is missing or not writable — a TrustedInstaller-owned entry fails here even when elevated.
    /// <para>The entry is a row the window shows, so its state is set back on the window's thread once the write has
    /// been made, rather than by the write (#2765). This is the one way to change an entry: the two methods that also
    /// set the row did it on whatever thread the write finished on, and nothing called them any more (#3249).
    /// Asynchronous because the key is exported through the runner first (#2766).</para>
    /// </remarks>
    Task<bool> WriteStateAsync(ContextMenuEntry entry, bool enabled);

    /// <summary>Whether the classic, Windows 10 style, full menu is forced; false when it cannot be read.</summary>
    bool IsClassicMenuEnabled();

    /// <summary>Forces the classic full context menu. False when Windows would not accept the change.</summary>
    bool EnableClassicMenu();

    /// <summary>Puts back Windows 11's compact context menu. False when Windows would not accept the change.</summary>
    bool DisableClassicMenu();
}
