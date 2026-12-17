// SysManager · AudioSessionRowViewModel
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Diagnostics;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Serilog;
using SysManager.Models;
using SysManager.Services;

namespace SysManager.ViewModels;

/// <summary>
/// One row in the per-app volume mixer: an application's icon, name, volume slider, mute
/// toggle, and live peak meter. <see cref="Volume"/> (0–1) and <see cref="IsMuted"/>
/// propagate to <see cref="IAudioMixerService"/> when the user changes them; when the
/// service reports an external change during a refresh, <see cref="ApplyUpdate"/> writes
/// the new values under a re-entrancy guard so they are NOT echoed back to the service.
/// </summary>
public sealed partial class AudioSessionRowViewModel : ObservableObject, IAdjustableVolume
{
    private readonly IAudioMixerService _service;

    /// <summary>
    /// Where a refused write is reported, so the user is told instead of watching a control move while
    /// nothing happens. Null only in tests that do not assert on the message.
    /// </summary>
    private readonly Action<string>? _reportFailure;

    // Set while applying values that came FROM the service, so the property-changed
    // callbacks don't turn an external/refresh update into a redundant write back.
    private bool _suppressPropagation;

    // The exe path the current Icon was extracted from — lets ApplyUpdate detect when a row's
    // resolved identity changed and re-extract the icon rather than showing a stale one.
    private string _iconSourcePath;

    /// <summary>
    /// Per-app group key (derived from the session-instance identifier, PID-reuse-proof) used to
    /// correlate this row across refreshes. See <see cref="AudioSessionInfo.SessionId"/>.
    /// </summary>
    public string SessionId { get; }

    public bool IsSystemSounds { get; }

    /// <summary>The owning app's executable path (as last resolved), used for preset keying by exe name.</summary>
    public string ExePath => _iconSourcePath;

    [ObservableProperty] private uint _processId;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MuteName))]
    private string _displayName;

    [ObservableProperty] private ImageSource? _icon;
    [ObservableProperty] private bool _isActive;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VolumeDisplay))]
    private float _volume;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MuteName))]
    private bool _isMuted;

    [ObservableProperty] private float _peakLevel;

    /// <summary>
    /// The output device this app is routed to. Bound to the per-row device picker when in-app
    /// routing is supported. Set from the service on refresh under the propagation guard; a
    /// user-initiated change writes through <see cref="OnSelectedOutputDeviceChanged(AudioDevice)"/>.
    /// </summary>
    [ObservableProperty] private AudioDevice? _selectedOutputDevice;

    /// <summary>
    /// True when SysManager could not read which device this app is currently routed to. Drives the picker's
    /// placeholder, so an unknown route reads as unknown instead of as the system default.
    /// </summary>
    /// <remarks>
    /// Not derived from <see cref="SelectedOutputDevice"/> being null, although today the two agree. A user
    /// who opens the picker and closes it without choosing leaves the selection null, and that is not the
    /// same claim: this flag says the SERVICE could not tell us, which is what the placeholder is about.
    /// <para>Two writers, and both are needed. <see cref="SetOutputDeviceFromService"/> sets it from what the
    /// read produced; <see cref="OnSelectedOutputDeviceChanged(AudioDevice)"/> clears it after a successful write.
    /// Without the second one an app the user routed by hand stayed flagged unreadable, which drew the placeholder over
    /// the chosen name and made the parent's refresh snapshot discard the choice ten seconds later.</para>
    /// </remarks>
    [ObservableProperty] private bool _outputRouteUnknown;

    /// <summary>
    /// True when true in-app routing is available for THIS row (the device picker is shown). False
    /// for the system-sounds pseudo-session (never routable) and when the OS lacks the routing
    /// interface. Set by the parent VM.
    /// </summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowGuidedRouting))]
    private bool _routingSupported;

    /// <summary>
    /// True when the guided "open Windows sound settings" button should show instead of the picker:
    /// a real (non-system) app on a build without in-app routing. System sounds show neither.
    /// </summary>
    public bool ShowGuidedRouting => !RoutingSupported && !IsSystemSounds;

    /// <summary>The output devices offered in the per-row picker (shared list from the parent VM).</summary>
    public IReadOnlyList<AudioDevice> OutputDevices { get; }

    /// <summary>
    /// True while the user is actively dragging the volume slider. A background refresh must NOT
    /// overwrite <see cref="Volume"/> during a drag, or a stale snapshot value would fight the
    /// thumb. Set by the view on Thumb.DragStarted/DragCompleted, through <see cref="IAdjustableVolume"/>.
    /// </summary>
    [ObservableProperty] private bool _isUserAdjusting;

    /// <summary>Volume as a friendly percentage, e.g. "65%".</summary>
    public string VolumeDisplay => $"{Volume * 100:F0}%";

    /// <summary>
    /// What the mute button does if pressed now, as a screen reader and its tooltip say it: "Mute Spotify", or
    /// "Unmute Spotify" while the app is muted. Only the glyph followed the state, so a muted app's button was still
    /// announced as "Mute" (#2785).
    /// </summary>
    public string MuteName => IsMuted ? $"Unmute {DisplayName}" : $"Mute {DisplayName}";

    /// <summary>
    /// Builds one row of the mixer from a session snapshot. Volume, mute, name and peak are seeded through
    /// their backing fields so the change handlers do not fire and write the value straight back to the
    /// service — the same echo suppression <see cref="ApplyUpdate"/> relies on for later refreshes.
    /// </summary>
    /// <param name="outputDevices">
    /// The parent's live device list, shared rather than copied: a device plugged in after this row was
    /// created must appear in its picker.
    /// </param>
    /// <param name="reportFailure">
    /// Called with a finished, user-facing sentence when a write to the audio service is refused. Passed in
    /// rather than raised as an event on purpose: a row is created and dropped on every reconcile pass, so
    /// an event would need unsubscribing and that is the lifecycle bug this codebase keeps paying for. A
    /// delegate held by a row the parent owns needs no teardown.
    /// </param>
    /// <param name="resolveIcon">Finds an app's icon; <see cref="IconExtractorService"/> unless a test passes its own.</param>
    /// <param name="openSettings">Opens a Windows Settings page; <see cref="Process.Start(ProcessStartInfo)"/> unless a test passes its own.</param>
    public AudioSessionRowViewModel(IAudioMixerService service, AudioSessionInfo info,
        IReadOnlyList<AudioDevice>? outputDevices = null, bool routingSupported = false,
        Action<string>? reportFailure = null, Func<AudioSessionInfo, ImageSource?>? resolveIcon = null,
        Func<ProcessStartInfo, Process?>? openSettings = null)
    {
        _resolveIcon = resolveIcon ?? ResolveIcon;
        _openSettings = openSettings ?? Process.Start;
        _service = service;
        _reportFailure = reportFailure;
        SessionId = info.SessionId;
        ProcessId = info.ProcessId;
        IsSystemSounds = info.IsSystemSounds;

        _displayName = info.DisplayName;
        _volume = info.Volume;
        _isMuted = info.IsMuted;
        _peakLevel = info.PeakLevel;
        IsActive = info.State == AudioSessionState.Active;
        _iconSourcePath = info.ExePath;
        LoadIcon(info);

        OutputDevices = outputDevices ?? [];
        // System-sounds can't be rerouted; only real apps get the picker.
        _routingSupported = routingSupported && !info.IsSystemSounds;
    }

    private readonly Func<AudioSessionInfo, ImageSource?> _resolveIcon;
    private readonly Func<ProcessStartInfo, Process?> _openSettings;

    /// <summary>The search for the row's icon last started. Internal so a test can await it.</summary>
    internal Task IconLoaded { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// Shows the generic app icon, and the app's own once it is found off the window's thread. System sounds' is
    /// Windows' and needs no search.
    /// </summary>
    /// <remarks>
    /// A row is made, and gets a new identity, on the window's thread, and finding an app's icon extracts it from the
    /// file, or searches PATH and every folder under Program Files for the app by name when its file cannot be read,
    /// as for a program running as administrator: the window paused whenever an app started playing sound (#3303).
    /// An icon is frozen, so it crosses threads. One found for an identity the row has since left is not shown.
    /// </remarks>
    private void LoadIcon(AudioSessionInfo info)
    {
        if (info.IsSystemSounds)
        {
            Icon = IconExtractorService.WindowsIcon;
            IconLoaded = Task.CompletedTask;
            return;
        }

        Icon = IconExtractorService.FallbackIcon;
        IconLoaded = AttachIconAsync(info);
    }

    private async Task AttachIconAsync(AudioSessionInfo info)
    {
        var icon = await Task.Run(() => _resolveIcon(info)).ConfigureAwait(true);
        if (info.ProcessId == ProcessId && string.Equals(info.ExePath, _iconSourcePath, StringComparison.OrdinalIgnoreCase))
            Icon = icon;
    }

    private static ImageSource? ResolveIcon(AudioSessionInfo info) =>
        info.IsSystemSounds
            ? IconExtractorService.WindowsIcon
            : IconExtractorService.GetProcessIcon(info.ExePath, info.DisplayName);

    /// <summary>
    /// Update this row in place from a fresh service snapshot (a refresh tick). Volume and
    /// mute are written under the re-entrancy guard so a change that originated in the
    /// system — not the user — is not written straight back to the service. Volume is left
    /// untouched while the user is dragging the slider (see <see cref="IsUserAdjusting"/>).
    /// The icon is re-extracted only when the resolved identity actually changed, so a row that
    /// somehow rebinds to a different process shows the correct icon rather than a stale one.
    /// </summary>
    public void ApplyUpdate(AudioSessionInfo info)
    {
        _suppressPropagation = true;
        try
        {
            DisplayName = info.DisplayName;
            if (!IsUserAdjusting) Volume = info.Volume;
            IsMuted = info.IsMuted;
            IsActive = info.State == AudioSessionState.Active;

            if (info.ProcessId != ProcessId ||
                !string.Equals(info.ExePath, _iconSourcePath, StringComparison.OrdinalIgnoreCase))
            {
                ProcessId = info.ProcessId;
                _iconSourcePath = info.ExePath;
                LoadIcon(info);
            }
        }
        finally
        {
            _suppressPropagation = false;
        }
    }

    /// <summary>
    /// The user moved the slider. Every one of these three writes returns whether it was applied, and all
    /// three used to discard it — so a refused write left the control sitting at the new value while the
    /// app kept playing at the old one, with nothing on screen to say so. That is reachable, not
    /// theoretical: a reconcile pass releases and re-enumerates the COM session cache, and a failure part
    /// way through leaves it empty, so every write for up to a second afterwards is refused.
    /// </summary>
    partial void OnVolumeChanged(float value)
    {
        if (_suppressPropagation) return;
        if (!_service.SetVolume(SessionId, value))
            _reportFailure?.Invoke($"Could not change the volume for {DisplayName} — it may have just stopped playing.");
    }

    partial void OnIsMutedChanged(bool value)
    {
        if (_suppressPropagation) return;
        if (!_service.SetMute(SessionId, value))
            _reportFailure?.Invoke(
                $"Could not {(value ? "mute" : "unmute")} {DisplayName} — it may have just stopped playing.");
    }

    /// <summary>Flip the mute state; the change propagates via <see cref="OnIsMutedChanged(bool)"/>.</summary>
    [RelayCommand]
    private void ToggleMute() => IsMuted = !IsMuted;

    /// <summary>
    /// Applies a saved preset's level and mute and reports whether Windows accepted both.
    /// </summary>
    /// <remarks>
    /// The preset used to set <see cref="Volume"/> and <see cref="IsMuted"/> and count the row, so a refused write
    /// was still counted as applied, and the change handler's failure sentence was overwritten a moment later by
    /// the preset's own summary (#2447). Here each write goes to the service directly and the result comes back to
    /// the caller. Only a value Windows accepted is shown on the row, so a refused one stays where the app still is.
    /// The level is always written — deciding it is "already there" would mean comparing floats for equality, and
    /// writing an unchanged level is harmless — while a mute that already matches is not written again.
    /// </remarks>
    public bool ApplyPreset(float volume, bool muted)
    {
        var volumeApplied = _service.SetVolume(SessionId, volume);
        var muteApplied = IsMuted == muted || _service.SetMute(SessionId, muted);

        _suppressPropagation = true;
        try
        {
            if (volumeApplied) Volume = volume;
            if (muteApplied) IsMuted = muted;
        }
        finally
        {
            _suppressPropagation = false;
        }
        return volumeApplied && muteApplied;
    }

    /// <summary>
    /// User picked an output device for this app → route it via the service. Skipped when the
    /// change came from a refresh (guard) or when in-app routing isn't supported. The picker keeps the
    /// choice on failure — reverting it would fight the user's own click — but the status now SAYS the
    /// routing did not take, which the old comment promised ("left to the parent VM's status") without
    /// anything ever reporting it.
    /// <para>A successful write also settles <see cref="OutputRouteUnknown"/>: the route is no longer
    /// unreadable once SysManager is the one that set it. Failure leaves the flag alone, because a refused
    /// write moved nothing — whatever the route was before, it still is.</para>
    /// </summary>
    partial void OnSelectedOutputDeviceChanged(AudioDevice? value)
    {
        if (_suppressPropagation || !RoutingSupported || value is null) return;
        if (_service.SetSessionOutputDevice(SessionId, value.IsDefault ? string.Empty : value.Id))
            OutputRouteUnknown = false;
        else
            _reportFailure?.Invoke(
                $"Could not move {DisplayName} to {value.FriendlyName} — Windows refused the change.");
    }

    /// <summary>
    /// Guided fallback (shown when in-app routing isn't supported): open Windows' per-app volume &amp;
    /// device settings so the user can route this app there. SysManager never reroutes in this mode.
    /// </summary>
    /// <remarks>
    /// Where Settings cannot be opened, the status line says so and where to go. It only wrote a log line, so the
    /// button did nothing anyone could see (#3789).
    /// </remarks>
    [RelayCommand]
    private void OpenSoundSettings()
    {
        try
        {
            _openSettings(new ProcessStartInfo("ms-settings:apps-volume") { UseShellExecute = true })?.Dispose();
            return;
        }
        catch (System.ComponentModel.Win32Exception ex) { Log.Warning("Open apps-volume settings failed: {Error}", ex.Message); }
        catch (InvalidOperationException ex) { Log.Warning("Open apps-volume settings failed: {Error}", ex.Message); }
        _reportFailure?.Invoke(
            $"Could not open Windows sound settings. Open Settings > System > Sound > Volume mixer to choose where {DisplayName} plays.");
    }

    /// <summary>
    /// Sets the current output-device selection from the service snapshot without writing back (used on
    /// refresh), and records whether the route is actually known.
    /// </summary>
    /// <param name="endpointId">
    /// <c>null</c> when SysManager could not read the route at all, <see cref="string.Empty"/> when it read
    /// successfully and there is no override, or the endpoint id the app is routed to.
    /// </param>
    /// <remarks>
    /// The three cases used to be two, and the missing one was a lie. Anything falsy selected the entry
    /// flagged <see cref="AudioDevice.IsDefault"/>, so a failed read and "this app follows the default" both
    /// rendered as the default device's NAME — and while the read was a stub that always returned null, every
    /// picker claimed the app was on the default device whatever Windows was really doing with it. The read
    /// is real since #2088 (<c>AudioPolicyConfigFactory.GetPersistedDefaultEndpoint</c>), and null is still what
    /// it answers when Windows cannot say.
    /// <para>An id that matches no device in the list is unknown too, not the default. If Windows persisted a
    /// route to an endpoint that is unplugged or gone, the app is routed somewhere this list cannot name;
    /// showing the default there is the same lie in a rarer case.</para>
    /// </remarks>
    public void SetOutputDeviceFromService(string? endpointId)
    {
        _suppressPropagation = true;
        try
        {
            var device = endpointId switch
            {
                null => null,
                "" => OutputDevices.FirstOrDefault(d => d.IsDefault),
                _ => OutputDevices.FirstOrDefault(
                    d => string.Equals(d.Id, endpointId, StringComparison.OrdinalIgnoreCase)),
            };

            SelectedOutputDevice = device;
            OutputRouteUnknown = device is null;
        }
        finally { _suppressPropagation = false; }
    }
}
