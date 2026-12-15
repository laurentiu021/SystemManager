// SysManager · SessionPresence
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

namespace SysManager.Helpers;

/// <summary>
/// Whether anyone can see SysManager's session: not while it is locked or disconnected.
/// </summary>
/// <remarks>
/// The window's poll gate went by <c>IsVisible</c> and the window state alone, and nothing listened for the session,
/// so after Win+L, a switch to another user or a disconnected remote session the open tab kept polling all night: the
/// Dashboard its vitals every 300 ms and its sensors every 2 s (#2853). The window registers for Windows' session
/// notifications and hands each <c>WM_WTSSESSION_CHANGE</c> code to <see cref="Apply"/>.
/// <para>Locked and disconnected are kept apart, because they end separately: a remote session that was locked
/// before it disconnected reconnects to the lock screen, and is on screen again only once it is unlocked. Any other
/// code (a logon, a logoff, a change of remote control) leaves the state as it was.</para>
/// </remarks>
internal sealed class SessionPresence
{
    internal const int ConsoleConnect = 0x1;
    internal const int ConsoleDisconnect = 0x2;
    internal const int RemoteConnect = 0x3;
    internal const int RemoteDisconnect = 0x4;
    internal const int SessionLock = 0x7;
    internal const int SessionUnlock = 0x8;

    private bool _locked;
    private bool _disconnected;

    /// <summary>True while the session is locked or disconnected, so nothing SysManager draws can be seen.</summary>
    public bool IsAway => _locked || _disconnected;

    /// <summary>
    /// Takes one session change, the <c>wParam</c> of <c>WM_WTSSESSION_CHANGE</c>, and says whether it changed
    /// <see cref="IsAway"/>.
    /// </summary>
    public bool Apply(int change)
    {
        var wasAway = IsAway;
        switch (change)
        {
            case SessionLock: _locked = true; break;
            case SessionUnlock: _locked = false; break;
            case ConsoleDisconnect or RemoteDisconnect: _disconnected = true; break;
            case ConsoleConnect or RemoteConnect: _disconnected = false; break;
        }

        return IsAway != wasAway;
    }
}
