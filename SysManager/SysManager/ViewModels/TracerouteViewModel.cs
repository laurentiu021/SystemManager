// SysManager · TracerouteViewModel
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Serilog;
using SysManager.Models;
using SysManager.Services;

namespace SysManager.ViewModels;

/// <summary>
/// Auto-traceroute + manual trace. Has its own Start/Stop for the auto-trace monitor, but that
/// monitor is <em>shared</em> with the Ping tab: <see cref="NetworkSharedState.StartMonitoring"/>
/// and <see cref="NetworkSharedState.StopMonitoring"/> start and stop the very same
/// <c>TraceMonitor</c>. Running state therefore lives on <see cref="NetworkSharedState"/>, not here.
/// </summary>
public sealed partial class TracerouteViewModel : ViewModelBase
{
    /// <inheritdoc/>
    protected internal override IRelayCommand? EscapeCancel =>
        IsTracing ? CancelTraceCommand : null;

    public NetworkSharedState Shared { get; }
    private CancellationTokenSource? _traceCts;

    [ObservableProperty] private string _traceHost = "8.8.8.8";
    [ObservableProperty] private bool _isTracing;
    [ObservableProperty] private string _traceStatus = "";

    /// <summary>
    /// Whether the shared auto-trace monitor is running — a read-through to
    /// <see cref="NetworkSharedState.IsAutoTraceRunning"/>, which is the single owner of that state.
    /// This used to be a local <c>[ObservableProperty]</c>, which went stale the moment the Ping tab
    /// touched the monitor: Ping's Stop killed a live auto-trace while this tab still showed
    /// "Stop auto-trace" and claimed it was running.
    /// </summary>
    public bool IsAutoTraceRunning => Shared.IsAutoTraceRunning;

    public TracerouteViewModel(NetworkSharedState shared)
    {
        Shared = shared;
        // Re-raise so bindings on THIS VM's property update when the other tab flips the shared flag.
        Shared.PropertyChanged += OnSharedPropertyChanged;
    }

    private void OnSharedPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(NetworkSharedState.IsAutoTraceRunning))
            OnPropertyChanged(nameof(IsAutoTraceRunning));
    }

    [RelayCommand]
    private async Task StartAutoTraceAsync()
    {
        if (string.IsNullOrWhiteSpace(TraceHost)) return;

        // The monitor traces this host from now on, in place of a host an earlier auto-trace gave it.
        Shared.TrackAutoTraceHost(TraceHost);
        Shared.TraceMonitor.Interval = TimeSpan.FromSeconds(
            Math.Max(10, Shared.TraceIntervalSeconds));
        Shared.TraceMonitor.Start();
        Shared.IsAutoTraceRunning = true;
        StatusMessage = $"Auto-trace running ({TraceHost})";
        Log.Information("Auto-traceroute started for {Host}", TraceHost);

        // Run an initial trace immediately so the user sees results right away
        await TraceAsync();
    }

    [RelayCommand]
    private void StopAutoTrace()
    {
        Shared.TraceMonitor.Stop();
        Shared.ForgetAutoTraceHost();
        Shared.IsAutoTraceRunning = false;
        StatusMessage = "Auto-trace stopped";
        Log.Information("Auto-traceroute stopped");
    }

    [RelayCommand]
    private async Task TraceAsync()
    {
        // Read once: the route belongs to the host that was traced, whatever the box says when the trace ends (#2751).
        var host = TraceHost;
        if (string.IsNullOrWhiteSpace(host)) return;
        using var opLock = OperationLockService.Instance.TryAcquire(OperationCategory.Network, "Traceroute");
        if (opLock is null)
        {
            TraceStatus = $"Cannot start — {OperationLockService.Instance.GetActiveOperationName(OperationCategory.Network)} is already running.";
            StatusMessage = TraceStatus;
            return;
        }
        IsTracing = true;
        TraceStatus = $"Tracing {host}…";

        _traceCts?.Dispose();
        _traceCts = new CancellationTokenSource();
        List<TracerouteHop> collected = [];
        // Set on the UI thread when the trace has ended, before its last line is written. A hop's update waits at
        // background priority behind the UI's own work, so the last one could run after "Done" and put "hop N" back.
        var ended = false;
        void OnHop(TracerouteHop hop)
        {
            collected.Add(hop);
            Shared.InvokeOnUi(() =>
            {
                if (!ended) TraceStatus = $"Tracing {host}… hop {hop.HopNumber}";
            });
        }

        Shared.Tracer.HopCompleted += OnHop;
        try
        {
            await Shared.Tracer.RunAsync(host, _traceCts.Token);
            ended = true;
            Shared.InvokeOnUi(() =>
            {
                Shared.ApplyRoute(host, collected);
                TraceStatus = Finished(collected);
                StatusMessage = TraceStatus;
            });
        }
        catch (OperationCanceledException) { ended = true; TraceStatus = "Cancelled"; }
        catch (System.ComponentModel.Win32Exception ex)
        { ended = true; TraceStatus = "Error: " + ex.Message; }
        catch (InvalidOperationException ex)
        { ended = true; TraceStatus = "Error: " + ex.Message; }
        finally
        {
            Shared.Tracer.HopCompleted -= OnHop;
            IsTracing = false;
        }
        // How the trace ended, on the tab's announced status line: the line in the Hops card changes at every hop,
        // which would be speech rather than news, so it stays silent and a screen reader heard nothing (#3697).
        if (TraceStatus is "Cancelled" || TraceStatus.StartsWith("Error: ", StringComparison.Ordinal))
            StatusMessage = TraceStatus;
    }

    /// <summary>The line a finished trace leaves, with what the router that ended it answered, when one did.</summary>
    internal static string Finished(IReadOnlyList<TracerouteHop> hops)
    {
        var done = $"Done — {hops.Count} hops";
        if (hops.Count == 0 || TracerouteService.DescribeRefusal(hops[^1]) is not { } answer) return done;

        var router = hops[^1].Address == "*" ? "A router" : hops[^1].Address;
        return $"{done}. {router} answered that {answer}.";
    }

    [RelayCommand]
    private void CancelTrace() => _traceCts?.Cancel();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            // NetworkSharedState is a DI singleton that outlives this VM, so a live handler here
            // would keep the VM alive for the rest of the session.
            Shared.PropertyChanged -= OnSharedPropertyChanged;
            _traceCts?.Cancel();
            _traceCts?.Dispose();
        }
        base.Dispose(disposing);
    }

    // Forward any running state to IsBusy so the sidebar progress indicator works
    partial void OnIsTracingChanged(bool value) => IsBusy = value;
}
