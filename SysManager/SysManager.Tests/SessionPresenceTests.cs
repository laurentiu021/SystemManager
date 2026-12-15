// SysManager · SessionPresenceTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using SysManager.Helpers;

namespace SysManager.Tests;

/// <summary>Whether SysManager's session can be seen, from Windows' session notifications (#2853).</summary>
public class SessionPresenceTests
{
    [Fact]
    public void ANewSession_IsOnScreen()
        => Assert.False(new SessionPresence().IsAway);

    [Theory]
    [InlineData(SessionPresence.SessionLock, SessionPresence.SessionUnlock)]
    [InlineData(SessionPresence.ConsoleDisconnect, SessionPresence.ConsoleConnect)]
    [InlineData(SessionPresence.RemoteDisconnect, SessionPresence.RemoteConnect)]
    public void ALockOrADisconnect_IsAway_UntilItEnds(int leave, int back)
    {
        var session = new SessionPresence();

        Assert.True(session.Apply(leave));
        Assert.True(session.IsAway);

        Assert.True(session.Apply(back));
        Assert.False(session.IsAway);
    }

    /// <summary>
    /// A remote session locked before it disconnected reconnects to the lock screen, which nobody is past yet.
    /// </summary>
    [Fact]
    public void AReconnectToALockedSession_StaysAway_UntilItIsUnlocked()
    {
        var session = new SessionPresence();
        session.Apply(SessionPresence.SessionLock);
        session.Apply(SessionPresence.RemoteDisconnect);

        Assert.False(session.Apply(SessionPresence.RemoteConnect));
        Assert.True(session.IsAway);

        Assert.True(session.Apply(SessionPresence.SessionUnlock));
        Assert.False(session.IsAway);
    }

    /// <summary>A second lock, or a change that says nothing about being seen, changes nothing.</summary>
    [Theory]
    [InlineData(SessionPresence.SessionLock)]
    [InlineData(0x5)] // WTS_SESSION_LOGON
    [InlineData(0x6)] // WTS_SESSION_LOGOFF
    [InlineData(0x9)] // WTS_SESSION_REMOTE_CONTROL
    public void AChangeThatDoesNotMoveIt_ReportsNoChange(int change)
    {
        var session = new SessionPresence();
        session.Apply(SessionPresence.SessionLock);

        Assert.False(session.Apply(change));
        Assert.True(session.IsAway);
    }

    /// <summary>The codes are Windows' own, from WtsApi32.h; a wrong one would pause or resume on the wrong event.</summary>
    [Fact]
    public void TheCodes_AreWindowsOwn()
    {
        Assert.Equal(
            new[] { 1, 2, 3, 4, 7, 8 },
            new[]
            {
                SessionPresence.ConsoleConnect, SessionPresence.ConsoleDisconnect, SessionPresence.RemoteConnect,
                SessionPresence.RemoteDisconnect, SessionPresence.SessionLock, SessionPresence.SessionUnlock,
            });
    }
}
