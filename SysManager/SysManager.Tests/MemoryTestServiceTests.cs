// SysManager · MemoryTestServiceTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.IO;
using SysManager.Services;

namespace SysManager.Tests;

/// <summary>
/// The memory-error scan's failure path: a log that cannot be read is an error, not a clean 30 days.
/// </summary>
/// <remarks>
/// The scan that succeeds is covered in the integration project, against the real System log. This half needs no
/// such log, because it names one that does not exist.
/// </remarks>
public class MemoryTestServiceTests
{
    /// <summary>
    /// A log name no machine has, which is the one way to make the real reader fail on demand. The Dashboard and
    /// System Health tests use it too, to reach the same failure through each of them.
    /// </summary>
    internal const string NoSuchLog = "SysManagerTestsNoSuchLog";

    [Fact]
    public async Task CheckErrorLogs_WhenTheLogCannotBeRead_ThrowsInsteadOfReportingNoErrors()
    {
        // #2479. The scan caught this itself and returned zero errors, so the Dashboard and System Health both said
        // "No memory errors" in green, and the could-not-check branch each of them has could never run.
        var svc = new MemoryTestService(NoSuchLog);

        await Assert.ThrowsAnyAsync<EventLogException>(() => svc.CheckErrorLogsAsync());
    }

    // ---------- what is counted (#2715) ----------
    // WHEA 17 to 20 were counted as memory errors, which are PCI Express and processor errors, and of Windows Memory
    // Diagnostic's results only 1201, a test that found no errors. The records are given newest first, as the log
    // reader reads them.

    private const string Whea = "Microsoft-Windows-WHEA-Logger";
    private const string Diagnostic = "Microsoft-Windows-MemoryDiagnostics-Results";
    private static readonly DateTime Now = new(2026, 10, 31, 12, 0, 0);
    private static readonly DateTime Since = Now.AddDays(-30);

    [Fact]
    public void Summarize_CountsMemoryErrors_NotPciExpressOrProcessorOnes()
    {
        var summary = MemoryTestService.Summarize(
        [
            (Whea, 17, Now),
            (Whea, 18, Now),
            (Whea, 19, Now),
            (Whea, 20, Now),
            (Whea, 47, Now.AddHours(-1)),
        ], Since);

        Assert.Equal(1, summary.WheaMemoryErrors);
        Assert.Equal(Now.AddHours(-1), summary.LastError);
    }

    [Fact]
    public void Summarize_ATestThatFoundNoErrors_IsNoError()
    {
        var summary = MemoryTestService.Summarize([(Diagnostic, 1201, Now), (Diagnostic, 1101, Now)], Since);

        Assert.Equal(new MemoryTestService.MemoryErrorSummary(0, 0, null), summary);
    }

    [Fact]
    public void Summarize_ATestThatFoundErrors_IsCounted()
    {
        var summary = MemoryTestService.Summarize([(Diagnostic, 1202, Now)], Since);

        Assert.Equal(1, summary.MemoryDiagnosticErrors);
        Assert.Equal(Now, summary.LastError);
    }

    [Fact]
    public void Summarize_StopsAtTheFirstRecordOlderThanThirtyDays()
    {
        var summary = MemoryTestService.Summarize(
        [
            (Whea, 47, Now),
            (Whea, 47, Now.AddDays(-31)),
            // Never reached: the reader stops at the first record older than the 30 days.
            (Whea, 47, Now.AddDays(-1)),
        ], Since);

        Assert.Equal(1, summary.WheaMemoryErrors);
    }

    /// <summary>A check the token ends part-way throws, rather than returning the counts read so far (#3783).</summary>
    /// <remarks>
    /// The read stops quietly on a cancel, so a check cancelled before its first record was a green "No memory
    /// errors". The records here stop the way the log's read does once the token is cancelled.
    /// </remarks>
    [Fact]
    public void ACheckCancelledPartWay_Throws_InsteadOfReportingNoErrors()
    {
        using var cts = new CancellationTokenSource();
        IEnumerable<(string? Provider, int Id, DateTime? Created)> Records()
        {
            yield return ("Microsoft-Windows-Kernel-General", 1, DateTime.Now);
            cts.Cancel();
            while (!cts.IsCancellationRequested) yield return ("Microsoft-Windows-WHEA-Logger", 19, DateTime.Now);
        }

        Assert.Throws<OperationCanceledException>(
            () => MemoryTestService.Check(Records(), DateTime.Now.AddDays(-30), cts.Token));
    }

    [Fact]
    public void ACheckReadToTheEnd_ReturnsItsCounts()
    {
        (string?, int, DateTime?)[] records = [("Microsoft-Windows-Kernel-General", 1, DateTime.Now)];

        var summary = MemoryTestService.Check(records, DateTime.Now.AddDays(-30), CancellationToken.None);

        Assert.Equal(0, summary.WheaMemoryErrors);
    }

    // ---------- opening Windows Memory Diagnostic (#3784) ----------

    /// <summary>
    /// The memory test opens Windows' own mdsched.exe from System32 through the shell, which asks for administrator
    /// rights itself.
    /// </summary>
    [Fact]
    public void OpeningTheMemoryTest_StartsWindowsOwnMdsched_ThroughTheShell()
    {
        ProcessStartInfo? asked = null;
        var service = new MemoryTestService("System", info => { asked = info; return null; });

        Assert.Equal(MemoryTestService.DiagnosticLaunch.Opened, service.ScheduleAtNextBoot());

        Assert.NotNull(asked);
        Assert.Equal(Path.Combine(Environment.SystemDirectory, "mdsched.exe"), asked!.FileName, ignoreCase: true);
        Assert.True(asked.UseShellExecute);
    }

    /// <summary>
    /// A declined administrator prompt is told from a failure, which both read "Failed to launch mdsched.exe." (#3784).
    /// </summary>
    [Theory]
    [InlineData(1223, "Declined")]
    [InlineData(2, "Failed")]
    public void ADeclinedPrompt_IsToldFromAFailure(int error, string expected)
    {
        var service = new MemoryTestService("System", _ => throw new System.ComponentModel.Win32Exception(error));

        Assert.Equal(Enum.Parse<MemoryTestService.DiagnosticLaunch>(expected), service.ScheduleAtNextBoot());
    }

    [Fact]
    public void EachLaunch_SaysWhatHappened_InPlainWords()
    {
        Assert.Contains("administrator prompt was declined",
            SysManager.ViewModels.SystemHealthViewModel.DescribeLaunch(MemoryTestService.DiagnosticLaunch.Declined));
        var failed = SysManager.ViewModels.SystemHealthViewModel.DescribeLaunch(MemoryTestService.DiagnosticLaunch.Failed);
        Assert.Contains("Windows Memory Diagnostic could not be opened", failed);
        Assert.DoesNotContain("mdsched", failed);
    }
}
