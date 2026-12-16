// SysManager · WindowsUpdatePolicyService
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Globalization;
using System.IO;
using Microsoft.Win32;
using Serilog;
using SysManager.Helpers;
using SysManager.Models;

namespace SysManager.Services;

/// <summary>
/// Reads and writes when Windows installs updates: the documented deferral policy for feature updates
/// (HKLM\SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate), and a bounded pause through the values the Settings
/// app's own Pause updates writes (HKLM\SOFTWARE\Microsoft\WindowsUpdate\UX\Settings). Every change is reversible:
/// the deferral is put back as it was before SysManager first set it, from a copy kept in
/// <see cref="PriorDeferralPath"/>, and the pause is cleared. There is intentionally NO "disable all updates" option:
/// the strongest action is a clearly-bounded pause, so a machine is never left permanently unpatched.
///
/// The registry root is injectable so the logic can be unit-tested against a redirected
/// HKCU subkey without administrator rights or touching real machine policy (mirrors
/// <see cref="AppBlockerService"/>).
/// </summary>
/// <remarks>
/// The pause used to be written into the policy key as start and end times for feature and quality updates. The
/// policy defines no end time: its two start values are a <c>yyyy-mm-dd</c> date, and "this pause will remain in
/// effect for 35 days from the specified start date or until the field is cleared". So the pause the tab showed, until
/// a date N days away, was not the one Windows applied (#2726). The Settings app's values carry the end the user chose,
/// Windows resumes updates at it on its own, and Settings shows the pause with its own Resume button.
/// </remarks>
public sealed class WindowsUpdatePolicyService
{
    // Relative path under the base key. Under HKLM this is the real Group Policy location
    // the Windows Update client honors.
    private const string PolicyPath = @"SOFTWARE\Policies\Microsoft\Windows\WindowsUpdate";

    /// <summary>Where the Settings app keeps its own pause, relative to the base key.</summary>
    internal const string SettingsPath = @"SOFTWARE\Microsoft\WindowsUpdate\UX\Settings";

    // Max bounded pause Windows itself honors (~35 days); we never exceed it.
    public const int MaxPauseDays = 35;

    /// <summary>How long a pause in the policy lasts from its start date, as the policy's own explanation says.</summary>
    internal const int PolicyPauseDays = 35;

    /// <summary>The form the Settings app writes its pause times in: UTC, to the second.</summary>
    internal const string SettingsTimeFormat = "yyyy-MM-ddTHH:mm:ssZ";

    /// <summary>The Settings app's pause starts, all set to the same time.</summary>
    internal static readonly string[] SettingsPauseStarts =
        ["PauseUpdatesStartTime", "PauseFeatureUpdatesStartTime", "PauseQualityUpdatesStartTime"];

    /// <summary>The Settings app's pause ends, all set to the same time.</summary>
    internal static readonly string[] SettingsPauseEnds =
        ["PauseUpdatesExpiryTime", "PauseFeatureUpdatesEndTime", "PauseQualityUpdatesEndTime"];

    /// <summary>
    /// The pause values earlier versions wrote into the policy key. Only the two start values are policy, a date the
    /// pause runs 35 days from; the two end values are no policy at all.
    /// </summary>
    internal static readonly string[] PolicyPauseValues =
    [
        "PauseFeatureUpdatesStartTime", "PauseFeatureUpdatesEndTime",
        "PauseQualityUpdatesStartTime", "PauseQualityUpdatesEndTime",
    ];

    /// <summary>The two policy values a deferral sets, which <see cref="RestoreDefault"/> puts back as they were.</summary>
    internal static readonly string[] DeferralValues = ["DeferFeatureUpdates", "DeferFeatureUpdatesPeriodInDays"];

    /// <summary>
    /// Where <see cref="DeferralValues"/> are kept as they were before SysManager first set a deferral, relative to the
    /// base key: under HKLM a key only administrators and Windows can change, as the other copies an elevated put-back
    /// reads are.
    /// </summary>
    internal const string PriorDeferralPath = @"SOFTWARE\SysManagerWindowsUpdateBackup";

    /// <summary>Set in <see cref="PriorDeferralPath"/> once the copy is complete; a value absent then was absent.</summary>
    internal const string PriorRecordedValue = "RecordedAtUtc";

    private const string PriorLabel = "Windows Update backup";

    private readonly RegistryKey _baseKey;
    private readonly bool _enforceProtection;

    /// <summary>
    /// Creates the service over a registry root. Defaults to
    /// <see cref="Registry.LocalMachine"/> (real machine policy, needs admin); tests pass a
    /// redirected root (an HKCU subkey) to avoid admin and machine writes.
    /// </summary>
    /// <param name="baseKey">The registry root: HKLM unless a test passes another.</param>
    /// <param name="enforceProtection">
    /// Whether the kept copy's key must be protected from standard-user writes; always over HKLM.
    /// </param>
    public WindowsUpdatePolicyService(RegistryKey? baseKey = null, bool enforceProtection = false)
    {
        _baseKey = baseKey ?? Registry.LocalMachine;
        _enforceProtection = ProtectedMachineKey.MustEnforce(_baseKey, enforceProtection);
    }

    /// <summary>
    /// Whether a copy of the deferral as it was before SysManager first set one is kept, so <see cref="RestoreDefault"/>
    /// puts that back rather than removing the deferral.
    /// </summary>
    public bool KeepsPriorDeferral => ReadPriorDeferral() is not null;

    /// <summary>
    /// Whether this edition of Windows applies a feature-update deferral. Windows Update for Business, which the
    /// deferral is part of, is for Pro, Enterprise and Education: Home ignores the setting and goes on installing feature
    /// updates (#3245). True when the edition could not be read, as nothing then says it does not apply.
    /// </summary>
    public bool DeferralApplies => !InstalledWindows.Read(_baseKey).IsHome;

    /// <summary>
    /// Reads the current deferral and pause, or null when Windows refused the read.
    /// </summary>
    /// <remarks>
    /// Null, not the defaults, for a refused read. The defaults are what a PC with no policy
    /// has, so a PC whose deferral or pause could not be read was shown "Default — Windows manages update
    /// timing.", and <b>Restore default</b> quoted that as the state it was about to clear (#2504). No policy key
    /// at all is still the defaults: that is a read that found nothing.
    /// <para>The pause is the later of the Settings app's end and a start date in the policy plus 35 days. A start
    /// date there is set by Group Policy, or left by an earlier version, whose start times are read by their date;
    /// either way 35 days from it is the longest Windows pauses for it.</para>
    /// </remarks>
    public WindowsUpdatePolicy? Read(DateTime now)
    {
        try
        {
            var defer = false;
            var days = 0;
            DateTime? policyPauseEnd = null;
            using (var key = _baseKey.OpenSubKey(PolicyPath))
            {
                if (key is not null)
                {
                    defer = key.GetValue("DeferFeatureUpdates") is int d && d == 1;
                    days = key.GetValue("DeferFeatureUpdatesPeriodInDays") is int n ? n : 0;
                    policyPauseEnd = Later(PolicyPauseStart(key, "PauseFeatureUpdatesStartTime"),
                                           PolicyPauseStart(key, "PauseQualityUpdatesStartTime"))?.AddDays(PolicyPauseDays);
                }
            }

            DateTime? settingsPauseEnd = null;
            using (var settings = _baseKey.OpenSubKey(SettingsPath))
            {
                if (settings is not null)
                    foreach (var name in SettingsPauseEnds)
                        settingsPauseEnd = Later(settingsPauseEnd, SettingsTime(settings, name));
            }

            var pauseUntil = Later(policyPauseEnd, settingsPauseEnd);
            var paused = pauseUntil is { } u && u > now;

            return new WindowsUpdatePolicy(defer, days, paused, paused ? pauseUntil : null);
        }
        catch (System.Security.SecurityException ex) { Log.Debug("WU policy read denied: {Error}", ex.Message); }
        catch (UnauthorizedAccessException ex) { Log.Debug("WU policy read denied: {Error}", ex.Message); }
        return null;
    }

    /// <summary>Clamps a requested defer-days value into the range Windows accepts (0–365).</summary>
    public static int ClampDeferDays(int days) => Math.Clamp(days, 0, 365);

    /// <summary>Clamps a requested pause window into 1–<see cref="MaxPauseDays"/> days.</summary>
    public static int ClampPauseDays(int days) => Math.Clamp(days, 1, MaxPauseDays);

    /// <summary>
    /// Defers feature updates by the given number of days (quality/security updates keep
    /// flowing). Returns false if the write was denied (no elevation).
    /// </summary>
    /// <remarks>
    /// The deferral values are kept first as they are, the first time only, and nothing is written when they cannot
    /// be. It used to write over a deferral the user, another program or a work policy had set, and Restore default
    /// then removed it, so a PC with its own 90-day deferral had none afterwards.
    /// </remarks>
    public bool DeferFeatureUpdates(int days)
    {
        var clamped = ClampDeferDays(days);
        if (!KeepPriorDeferral()) return false;
        return Write(PolicyPath, key =>
        {
            key.SetValue("DeferFeatureUpdates", 1, RegistryValueKind.DWord);
            key.SetValue("DeferFeatureUpdatesPeriodInDays", clamped, RegistryValueKind.DWord);
        }, $"defer feature updates {clamped}d");
    }

    /// <summary>
    /// Pauses updates for a bounded window (clamped to <see cref="MaxPauseDays"/>), the way the Settings app's own
    /// Pause updates does, after which Windows resumes them on its own. Returns false if the write was denied.
    /// </summary>
    /// <remarks>
    /// The pause values an earlier version left in the policy key are cleared first, since a start date there would
    /// keep updates paused for up to 35 days whatever was chosen here.
    /// </remarks>
    public bool PauseUpdates(int days, DateTime now)
    {
        var start = now.ToUniversalTime();
        var end = start.AddDays(ClampPauseDays(days));
        return ClearPolicyPause()
            && Write(SettingsPath, key =>
            {
                foreach (var name in SettingsPauseStarts) key.SetValue(name, Format(start), RegistryValueKind.String);
                foreach (var name in SettingsPauseEnds) key.SetValue(name, Format(end), RegistryValueKind.String);
            }, $"pause updates until {end.ToLocalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}");
    }

    /// <summary>
    /// Restores default behavior: puts the deferral back as it was before SysManager first set one, or removes it when
    /// no copy is kept, and clears the pause and the pause an earlier version wrote into the policy key. Returns false
    /// if the write was denied.
    /// </summary>
    public bool RestoreDefault()
    {
        var prior = ReadPriorDeferral();
        var policy = Write(PolicyPath, key =>
        {
            foreach (var name in DeferralValues)
            {
                if (prior is not null && prior.TryGetValue(name, out var was)) key.SetValue(name, was.Data, was.Kind);
                else key.DeleteValue(name, throwOnMissingValue: false);
            }
            foreach (var name in PolicyPauseValues)
            {
                try { key.DeleteValue(name, throwOnMissingValue: false); }
                catch (System.Security.SecurityException) { /* best-effort per-value */ }
            }
        }, prior is null ? "restore default update policy" : "put back the update policy it had before");
        if (policy && prior is not null) ForgetPriorDeferral();
        return ClearSettingsPause() && policy;
    }

    /// <summary>
    /// Keeps <see cref="DeferralValues"/> as they are in <see cref="PriorDeferralPath"/>, unless a copy is kept already:
    /// the first one is what was there before SysManager. True when the copy is kept.
    /// </summary>
    private bool KeepPriorDeferral()
    {
        try
        {
            using (var kept = _baseKey.OpenSubKey(PriorDeferralPath))
            {
                if (kept?.GetValue(PriorRecordedValue) is not null) return true;
            }

            using var policy = _baseKey.OpenSubKey(PolicyPath);
            using var prior = ProtectedMachineKey.OpenOrCreate(_baseKey, PriorDeferralPath, _enforceProtection, PriorLabel);
            foreach (var name in DeferralValues)
            {
                // A copy cut short before it was marked complete is written again from the start.
                prior.DeleteValue(name, throwOnMissingValue: false);
                if (policy?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is { } data)
                    prior.SetValue(name, data, policy.GetValueKind(name));
            }
            prior.SetValue(PriorRecordedValue,
                DateTimeOffset.UtcNow.ToString("o", CultureInfo.InvariantCulture), RegistryValueKind.String);
            Log.Information("WU policy: kept the deferral as it was before SysManager first set one");
            return true;
        }
        catch (System.Security.SecurityException ex) { Log.Warning("WU policy: the deferral could not be kept: {Error}", ex.Message); }
        catch (UnauthorizedAccessException ex) { Log.Warning("WU policy: the deferral could not be kept: {Error}", ex.Message); }
        catch (InvalidDataException ex) { Log.Warning("WU policy: the deferral could not be kept: {Error}", ex.Message); }
        catch (IOException ex) { Log.Warning("WU policy: the deferral could not be kept: {Error}", ex.Message); }
        return false;
    }

    /// <summary>
    /// The deferral values as they were before SysManager first set one, by name, with their kind; a name absent was
    /// absent. Null when no complete copy is kept, or when its key could be changed by a standard user, since Restore
    /// default would write what it holds as administrator.
    /// </summary>
    private Dictionary<string, (object Data, RegistryValueKind Kind)>? ReadPriorDeferral()
    {
        try
        {
            using var prior = _baseKey.OpenSubKey(PriorDeferralPath);
            if (prior?.GetValue(PriorRecordedValue) is null) return null;
            if (_enforceProtection && !ProtectedMachineKey.IsTrusted(_baseKey, prior))
            {
                Log.Warning("WU policy: the kept deferral is in a key a standard user can change, so it is not used");
                return null;
            }

            Dictionary<string, (object Data, RegistryValueKind Kind)> values = new(StringComparer.OrdinalIgnoreCase);
            foreach (var name in DeferralValues)
            {
                if (prior.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames) is { } data)
                    values[name] = (data, prior.GetValueKind(name));
            }
            return values;
        }
        catch (System.Security.SecurityException ex) { Log.Debug("WU policy: the kept deferral could not be read: {Error}", ex.Message); }
        catch (UnauthorizedAccessException ex) { Log.Debug("WU policy: the kept deferral could not be read: {Error}", ex.Message); }
        catch (IOException ex) { Log.Debug("WU policy: the kept deferral could not be read: {Error}", ex.Message); }
        return null;
    }

    /// <summary>Removes the kept copy once it is put back, so the next deferral keeps what is there then.</summary>
    private void ForgetPriorDeferral()
    {
        try { _baseKey.DeleteSubKeyTree(PriorDeferralPath, throwOnMissingSubKey: false); }
        catch (System.Security.SecurityException ex) { Log.Warning("WU policy: the kept deferral could not be removed: {Error}", ex.Message); }
        catch (UnauthorizedAccessException ex) { Log.Warning("WU policy: the kept deferral could not be removed: {Error}", ex.Message); }
        catch (IOException ex) { Log.Warning("WU policy: the kept deferral could not be removed: {Error}", ex.Message); }
    }

    private bool ClearPolicyPause() => ClearIfPresent(PolicyPath, PolicyPauseValues, "clear the pause in the update policy");

    private bool ClearSettingsPause() =>
        ClearIfPresent(SettingsPath, [.. SettingsPauseStarts, .. SettingsPauseEnds], "clear the paused updates");

    /// <summary>Deletes <paramref name="names"/> from the key at <paramref name="path"/>, creating nothing when it is absent.</summary>
    private bool ClearIfPresent(string path, string[] names, string what)
    {
        try
        {
            using var key = _baseKey.OpenSubKey(path, writable: true);
            if (key is null) return true;
            var present = names.Where(name => key.GetValue(name) is not null).ToList();
            foreach (var name in present) key.DeleteValue(name, throwOnMissingValue: false);
            if (present.Count > 0) Log.Information("WU policy: {What}", what);
            return true;
        }
        catch (System.Security.SecurityException ex) { Log.Warning("WU policy write denied ({What}): {Error}", what, ex.Message); return false; }
        catch (UnauthorizedAccessException ex) { Log.Warning("WU policy write denied ({What}): {Error}", what, ex.Message); return false; }
    }

    private bool Write(string path, Action<RegistryKey> mutate, string what)
    {
        try
        {
            using var key = _baseKey.CreateSubKey(path, writable: true);
            if (key is null) return false;
            mutate(key);
            Log.Information("WU policy: {What}", what);
            return true;
        }
        catch (System.Security.SecurityException ex) { Log.Warning("WU policy write denied ({What}): {Error}", what, ex.Message); return false; }
        catch (UnauthorizedAccessException ex) { Log.Warning("WU policy write denied ({What}): {Error}", what, ex.Message); return false; }
    }

    private static string Format(DateTime utc) => utc.ToString(SettingsTimeFormat, CultureInfo.InvariantCulture);

    /// <summary>A Settings app pause time, in local time, or null when it is absent or no time.</summary>
    /// <remarks>
    /// Read in any ISO form, not only the one written here, since another tool, or another Windows, may write the same
    /// value another way, and a pause in effect that the tab did not show is the defect this reads to avoid.
    /// </remarks>
    private static DateTime? SettingsTime(RegistryKey settings, string name) =>
        settings.GetValue(name) is string s
        && DateTime.TryParse(s, CultureInfo.InvariantCulture,
                             DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var utc)
            ? utc.ToLocalTime()
            : null;

    /// <summary>The date a pause in the policy starts on, read from the first ten characters, or null.</summary>
    private static DateTime? PolicyPauseStart(RegistryKey policy, string name) =>
        policy.GetValue(name) is string { Length: >= 10 } s
        && DateTime.TryParseExact(s[..10], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start)
            ? start
            : null;

    private static DateTime? Later(DateTime? a, DateTime? b) =>
        a is null ? b : b is null ? a : a > b ? a : b;
}
