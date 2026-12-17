// SysManager · SystemReportViewModel — generate and export a full system report
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Serilog;
using SysManager.Models;
using SysManager.Services;

namespace SysManager.ViewModels;

/// <summary>
/// System Report tab — gathers a full hardware/OS/network snapshot, opening with a health
/// verdict and recent problems, and exports it as plain text, HTML, or JSON. Read-only: it
/// never modifies the system, and the report is written only to a file the user picks.
/// Nothing leaves the machine.
/// </summary>
public sealed partial class SystemReportViewModel : ViewModelBase
{
    /// <inheritdoc/>
    protected internal override IRelayCommand? EscapeCancel =>
        IsBusy ? CancelCommand : null;

    private readonly IDialogService _dialog;
    private readonly Func<CancellationToken, Task<SystemReportData>> _gather;
    private CancellationTokenSource? _cts;

    /// <summary>The report on screen: the one Copy copies and every export writes.</summary>
    /// <remarks>
    /// Each export gathered the report again, so the file could differ from the report the user read and copied, in
    /// uptime, free space, memory or the health score, and every export took as long as Generate (#3619).
    /// </remarks>
    private SystemReportData? _shown;

    [ObservableProperty] private string _reportText = "";
    [ObservableProperty] private bool _hasReport;

    /// <summary>Builds the System Report tab, with nothing generated yet.</summary>
    /// <param name="dialog">Defaults to <see cref="DialogService.Instance"/> (#2860).</param>
    public SystemReportViewModel(SystemReportService service, IDialogService? dialog = null)
        : this(service, dialog, gather: null) { }

    /// <summary>The tab, with how the report is gathered given by a test.</summary>
    /// <param name="gather">Gathers the report; <see cref="SystemReportService.GenerateDataAsync"/> when null.</param>
    internal SystemReportViewModel(SystemReportService service, IDialogService? dialog,
        Func<CancellationToken, Task<SystemReportData>>? gather)
    {
        _dialog = dialog ?? DialogService.Instance;
        _gather = gather ?? service.GenerateDataAsync;
        StatusMessage = "Click Generate to build a full system report.";
        // Generate and the three exports share one cancellation source; disable them while one runs so a second click
        // can't dispose the source the first is awaiting.
        PropertyChanged += OnVmPropertyChanged;
    }

    private bool NotBusy => !IsBusy;
    private bool CanExport => !IsBusy && HasReport;

    private void OnVmPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(IsBusy) or nameof(HasReport))
        {
            GenerateCommand.NotifyCanExecuteChanged();
            ExportTextCommand.NotifyCanExecuteChanged();
            ExportHtmlCommand.NotifyCanExecuteChanged();
            ExportJsonCommand.NotifyCanExecuteChanged();
            CopyCommand.NotifyCanExecuteChanged();
        }
    }

    [RelayCommand(CanExecute = nameof(NotBusy))]
    private async Task GenerateAsync()
    {
        IsBusy = true;
        IsProgressIndeterminate = true;
        StatusMessage = "Gathering system information…";
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        try
        {
            var report = await _gather(_cts.Token);
            _shown = report;
            ReportText = SystemReportService.BuildText(report);
            HasReport = true;
            StatusMessage = "Report ready. Export it as text, HTML, or JSON.";
            ToastService.Instance.Show("System report ready", "Export it as text, HTML, or JSON.");
        }
        catch (OperationCanceledException) { StatusMessage = "Cancelled."; }
        catch (InvalidOperationException ex) { StatusMessage = $"Error: {ex.Message}"; }
        finally
        {
            IsBusy = false;
            IsProgressIndeterminate = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanExport))]
    private Task ExportTextAsync() => ExportAsync("txt", "Text file (*.txt)|*.txt", SystemReportService.BuildText);

    [RelayCommand(CanExecute = nameof(CanExport))]
    private Task ExportHtmlAsync() => ExportAsync("html", "HTML file (*.html)|*.html", SystemReportService.BuildHtml);

    [RelayCommand(CanExecute = nameof(CanExport))]
    private Task ExportJsonAsync() => ExportAsync("json", "JSON file (*.json)|*.json", SystemReportService.BuildJson);

    /// <summary>Writes the report on screen to a file the user picks, in the format <paramref name="render"/> gives.</summary>
    private async Task ExportAsync(string extension, string filter, Func<SystemReportData, string> render)
    {
        if (_shown is not { } shown)
        {
            StatusMessage = "Generate a report first, then export it.";
            return;
        }

        var fileName = $"SysManager-Report-{DateTime.Now.ToString("yyyy-MM-dd-HHmmss", CultureInfo.InvariantCulture)}.{extension}";
        var path = _dialog.PickSaveFile(fileName, filter + "|All files (*.*)|*.*");
        if (path is null) return;

        IsBusy = true;
        // Busy alone left the footer's bar empty and still while the file was written (#2812). Generate sets both.
        IsProgressIndeterminate = true;
        StatusMessage = "Exporting…";
        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        try
        {
            var content = render(shown);
            await File.WriteAllTextAsync(path, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), _cts.Token);
            StatusMessage = $"Saved {Path.GetFileName(path)}.";
            ToastService.Instance.Show("Report exported", Path.GetFileName(path));
        }
        catch (OperationCanceledException) { StatusMessage = "Export cancelled."; }
        catch (IOException ex) { StatusMessage = $"Export failed: {ex.Message}"; }
        catch (UnauthorizedAccessException ex) { StatusMessage = $"Export failed (access denied): {ex.Message}"; }
        finally { IsBusy = false; IsProgressIndeterminate = false; }
    }

    [RelayCommand(CanExecute = nameof(CanExport))]
    private void Copy()
    {
        StatusMessage = Helpers.ClipboardFeedback.TrySetText(ReportText)
            ? "Report copied to clipboard."
            : Helpers.ClipboardFeedback.Busy;
    }

    [RelayCommand]
    private void Cancel() => _cts?.Cancel();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            PropertyChanged -= OnVmPropertyChanged;
            _cts?.Cancel();
            _cts?.Dispose();
        }
        base.Dispose(disposing);
    }
}
