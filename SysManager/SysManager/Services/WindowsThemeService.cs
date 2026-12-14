// SysManager · WindowsThemeService
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.IO;
using System.Runtime.InteropServices;
using System.Security;
using System.Text.Json;
using Microsoft.Win32;
using Serilog;
using SysManager.Helpers;
using SysManager.Models;

namespace SysManager.Services;

public enum WindowsTheme { Light, Dark }

/// <summary>
/// Switches the per-user Windows light/dark theme (HKCU, no admin) and notifies the
/// shell via a WM_SETTINGCHANGE("ImmersiveColorSet") broadcast so it applies immediately
/// without signing out. Distinct from <see cref="ThemeService"/>, which themes
/// SysManager's OWN WPF UI — this touches the Windows OS theme.
///
/// Also loads/saves the fixed-time dark-mode schedule and exposes the pure
/// <see cref="ShouldBeDark"/> evaluation (handles the overnight wrap). The schedule is
/// driven by a timer in the ViewModel and only runs while the app is alive.
///
/// Fully reversible: writing the opposite DWORD restores the previous theme.
/// </summary>
public sealed partial class WindowsThemeService : IWindowsThemeService
{
    private const string PersonalizeKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    private const string AppsValue = "AppsUseLightTheme";
    private const string SystemValue = "SystemUsesLightTheme";

    // Instance, not static readonly: Environment.GetFolderPath goes through the Win32 known-folder
    // API and ignores the APPDATA environment variable, so a static path is unredirectable by any
    // test. See ArchitectureTests.Services_DoNotHoldUserDataPathsInStaticFields — the realised
    // consequences were SpeedTestHistoryService's tests deleting the user's history and
    // AppIconService's overwriting a real setting every run (#1758).
    private readonly string _schedulePath;

    // What LoadSchedule found, for SaveSchedule. After a load that could not read the file, the schedule on
    // screen is the default and the file still holds the user's own, so SaveSchedule does not write over it. A
    // file that does not parse is set aside before the first write (#2521).
    private bool _unreadAtLoad;
    private bool _unparsableAtLoad;

    /// <summary>The file name, also registered in <see cref="ProfileService"/>'s catalog.</summary>
    internal const string FileName = "darkmode-schedule.json";

    /// <summary>
    /// Creates the service.
    /// </summary>
    /// <param name="configDir">
    /// Where the dark-mode schedule lives. Null uses <c>%AppData%\SysManager</c> — note ROAMING, not
    /// Local, which is where this file has always lived; changing that would strand an existing
    /// user's schedule. Tests MUST pass a temp directory.
    /// </param>
    public WindowsThemeService(string? configDir = null) : this(configDir, userRoot: null) { }

    /// <summary>The service over the user hive <paramref name="userRoot"/> opens, so a test can read its own key.</summary>
    internal WindowsThemeService(string? configDir, Func<RegistryKey>? userRoot)
    {
        _schedulePath = Path.Combine(configDir ?? AppDataFolders.Roaming, FileName);
        // The signed-in account's own hive: elevated with another administrator's password, HKEY_CURRENT_USER is the
        // administrator's, and the switch changed their theme while the person signed in saw none (#3248). Opened for
        // each use, as PerUserRegistryRoot hands out a handle of its own there.
        _userRoot = userRoot ?? AdminHelper.PerUserRegistryRoot;
    }

    /// <summary>Opens the hive the theme is read from and written to, a new handle for each use.</summary>
    private readonly Func<RegistryKey> _userRoot;

    /// <summary>Read the current Windows app theme (absent value = Light, the OS default).</summary>
    public WindowsTheme GetCurrentTheme()
    {
        try
        {
            using var root = _userRoot();
            using var key = root.OpenSubKey(PersonalizeKey, writable: false);
            int apps = key?.GetValue(AppsValue) as int? ?? 1;
            return apps == 0 ? WindowsTheme.Dark : WindowsTheme.Light;
        }
        catch (SecurityException ex) { Log.Debug("Windows theme read denied: {Error}", ex.Message); return WindowsTheme.Light; }
        catch (IOException ex) { Log.Debug("Windows theme read I/O error: {Error}", ex.Message); return WindowsTheme.Light; }
    }

    /// <summary>
    /// Set the Windows theme. When <paramref name="includeSystem"/>, also flips the
    /// taskbar/Start. Returns false if the registry write was denied.
    /// </summary>
    public bool SetTheme(bool dark, bool includeSystem)
    {
        int value = dark ? 0 : 1;
        try
        {
            using var root = _userRoot();
            using var key = root.OpenSubKey(PersonalizeKey, writable: true)
                            ?? root.CreateSubKey(PersonalizeKey);
            if (key is null) { Log.Warning("Windows theme: Personalize key unavailable"); return false; }

            key.SetValue(AppsValue, value, RegistryValueKind.DWord);
            if (includeSystem) key.SetValue(SystemValue, value, RegistryValueKind.DWord);

            BroadcastImmersiveColorSet();
            Log.Information("Windows theme set to {Mode} (system={System})", dark ? "Dark" : "Light", includeSystem);
            return true;
        }
        catch (UnauthorizedAccessException ex) { Log.Warning(ex, "Windows theme write denied"); return false; }
        catch (SecurityException ex) { Log.Warning(ex, "Windows theme write security error"); return false; }
        catch (IOException ex) { Log.Warning(ex, "Windows theme write I/O error"); return false; }
        catch (ArgumentException ex) { Log.Warning(ex, "Windows theme write invalid value"); return false; }
    }

    /// <summary>Load the saved schedule, or defaults if none exists / it's unreadable.</summary>
    /// <remarks>What it found decides what <see cref="SaveSchedule"/> may do with the file.</remarks>
    public DarkModeSchedule LoadSchedule()
    {
        var json = StoreFile.ReadText(_schedulePath);
        _unreadAtLoad = json is null;
        _unparsableAtLoad = false;
        if (string.IsNullOrWhiteSpace(json)) return new DarkModeSchedule();

        if (TryParseSchedule(json) is { } schedule) return schedule;
        _unparsableAtLoad = true;
        return new DarkModeSchedule();
    }

    /// <summary>The schedule <paramref name="json"/> holds, or null when it is not a schedule.</summary>
    internal static DarkModeSchedule? TryParseSchedule(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<DarkModeSchedule>(json) ?? new DarkModeSchedule();
        }
        catch (JsonException ex)
        {
            Log.Debug("Dark-mode schedule parse failed: {Error}", ex.Message);
            return null;
        }
    }

    /// <summary>
    /// Persist the schedule as indented JSON in the app's roaming AppData folder. Returns false when nothing was
    /// written: the file could not be read when it was loaded, a file that did not parse could not be set aside,
    /// or the write failed.
    /// </summary>
    public bool SaveSchedule(DarkModeSchedule schedule)
    {
        if (_unreadAtLoad)
        {
            Log.Debug("Dark-mode schedule not saved: the file could not be read when it was loaded");
            return false;
        }
        if (_unparsableAtLoad && !StoreFile.SetAside(_schedulePath)) return false;
        _unparsableAtLoad = false;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_schedulePath)!);
            string json = JsonSerializer.Serialize(schedule, JsonDefaults.Indented);
            AtomicFile.WriteAllText(_schedulePath, json);
            return true;
        }
        catch (IOException ex) { Log.Warning("Dark-mode schedule save failed: {Error}", ex.Message); }
        catch (UnauthorizedAccessException ex) { Log.Warning("Dark-mode schedule save denied: {Error}", ex.Message); }
        return false;
    }

    /// <summary>
    /// Pure: should the theme be DARK now? Dark window = half-open [darkStart, lightStart),
    /// handling the overnight wrap (darkStart &gt; lightStart). Equal times = always light
    /// (empty window → schedule is a no-op rather than flipping every tick).
    /// At exactly darkStart → dark; at exactly lightStart → light.
    /// </summary>
    public static bool ShouldBeDark(TimeOnly now, TimeOnly darkStart, TimeOnly lightStart)
    {
        if (darkStart == lightStart) return false;
        return darkStart < lightStart
            ? now >= darkStart && now < lightStart        // same-day window
            : now >= darkStart || now < lightStart;       // overnight wrap
    }

    private static void BroadcastImmersiveColorSet()
    {
        try
        {
            _ = NativeMethods.SendMessageTimeout(
                NativeMethods.HWND_BROADCAST, NativeMethods.WM_SETTINGCHANGE,
                IntPtr.Zero, "ImmersiveColorSet", NativeMethods.SMTO_ABORTIFHUNG, 5000, out _);
        }
        catch (EntryPointNotFoundException ex)
        {
            Log.Debug("Windows theme: ImmersiveColorSet broadcast unavailable: {Error}", ex.Message);
        }
    }

    private static partial class NativeMethods
    {
        internal static readonly IntPtr HWND_BROADCAST = new(0xFFFF);
        internal const uint WM_SETTINGCHANGE = 0x001A;
        internal const uint SMTO_ABORTIFHUNG = 0x0002;

        [LibraryImport("user32.dll", StringMarshalling = StringMarshalling.Utf16, EntryPoint = "SendMessageTimeoutW")]
        internal static partial IntPtr SendMessageTimeout(
            IntPtr hWnd, uint msg, IntPtr wParam, string lParam, uint flags, uint timeout, out IntPtr result);
    }
}
