// SysManager · DuplicateFileViewModelTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.IO;
using NSubstitute;
using SysManager.Models;
using SysManager.Services;
using SysManager.ViewModels;

namespace SysManager.Tests;

/// <summary>
/// Tests for <see cref="DuplicateFileViewModel"/>. Verifies initial state,
/// preset folders, and FormatSize logic.
/// </summary>
// Serialized: the view model's scan takes the process-wide Disk lock, and these tests run its commands. See
// ArchitectureTests.ProcessWideStaticUsers_AreInTheSerializedCollection for why any command counts.
[Collection("ProcessWideStatics")]
public class DuplicateFileViewModelTests
{
    // The VM resolves its preset folders asynchronously off the UI thread (known-folder +
    // DriveInfo probing can stall, so it's moved off startup); wait for that init so the
    // preset assertions observe the populated collection instead of racing the load.
    private static DuplicateFileViewModel NewVm(IDialogService? dialog = null, bool elevated = false)
    {
        var vm = new DuplicateFileViewModel(new Services.DuplicateFileService(), dialog, isElevated: () => elevated);
        vm.InitializationComplete.GetAwaiter().GetResult();
        return vm;
    }

    /// <summary>
    /// A folder typed before the folder list arrives stays in the box, and an empty box gets the first one (#3688).
    /// </summary>
    [Fact]
    public async Task AFolderTypedBeforeTheFoldersAreListed_StaysInTheBox()
    {
        using var release = new ManualResetEventSlim();
        var vm = new DuplicateFileViewModel(new Services.DuplicateFileService(), Substitute.For<IDialogService>(),
            presetFolders: () =>
            {
                Assert.True(release.Wait(TimeSpan.FromSeconds(10)), "the test never released the folder list");
                return [@"C:\Users\Example\Pictures", @"D:\"];
            });
        vm.SelectedFolder = @"E:\Photos";

        release.Set();
        await vm.InitializationComplete.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(@"E:\Photos", vm.SelectedFolder);

        var empty = new DuplicateFileViewModel(new Services.DuplicateFileService(), Substitute.For<IDialogService>(),
            presetFolders: () => [@"C:\Users\Example\Pictures", @"D:\"]);
        await empty.InitializationComplete.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(@"C:\Users\Example\Pictures", empty.SelectedFolder);
    }

    [Fact]
    public void Constructor_InitialState_IsCorrect()
    {
        var vm = NewVm();
        Assert.False(vm.IsBusy);
        Assert.Equal(0, vm.GroupCount);
        Assert.Equal(0, vm.DuplicateFileCount);
        Assert.Equal(0, vm.TotalWasted);
        Assert.Equal(1, vm.MinSizeKb);
        Assert.Empty(vm.Groups);
        Assert.Contains("Select a folder", vm.ScanSummary);
    }

    [Fact]
    public void Constructor_PresetFolders_NotEmpty()
    {
        var vm = NewVm();
        Assert.NotEmpty(vm.PresetFolders);
    }

    [Fact]
    public void Constructor_SelectedFolder_IsSet()
    {
        var vm = NewVm();
        Assert.False(string.IsNullOrWhiteSpace(vm.SelectedFolder));
    }

    [Fact]
    public void Constructor_PresetFolders_ContainUserProfile()
    {
        var vm = NewVm();
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.Contains(vm.PresetFolders, f => f == userProfile);
    }

    [Fact]
    public void Constructor_PresetFolders_ContainFixedDrives()
    {
        var vm = NewVm();
        var drives = DriveInfo.GetDrives()
            .Where(d => d.DriveType == DriveType.Fixed && d.IsReady)
            .Select(d => d.RootDirectory.FullName);

        foreach (var drive in drives)
            Assert.Contains(vm.PresetFolders, f => f == drive);
    }

    [Fact]
    public void ScanCommand_Exists()
    {
        var vm = NewVm();
        Assert.NotNull(vm.ScanCommand);
    }

    [Fact]
    public void CancelScanCommand_Exists()
    {
        var vm = NewVm();
        Assert.NotNull(vm.CancelScanCommand);
    }

    [Fact]
    public void ShowInExplorerCommand_Exists()
    {
        var vm = NewVm();
        Assert.NotNull(vm.ShowInExplorerCommand);
    }

    [Fact]
    public void CopyPathCommand_Exists()
    {
        var vm = NewVm();
        Assert.NotNull(vm.CopyPathCommand);
    }

    [Fact]
    public void ShowInExplorer_NonExistentPath_SaysFileNotFound()
    {
        // ShowInExplorer was static and only logged the refusal at Debug, where no user ever reads it —
        // the tab read as if nothing had been asked of it (#2859). The scan is a point in time, so the
        // file can be gone by the time the user acts on the row.
        var vm = NewVm();
        var entry = new DuplicateFileEntry { Path = @"C:\no_such_" + Guid.NewGuid().ToString("N") };

        vm.ShowInExplorerCommand.Execute(entry);

        Assert.Contains("not found", vm.StatusMessage, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CopyPath_RealPath_SetsAStatusMessage()
    {
        // Same defect as Large Files' Copy path: a busy clipboard was swallowed with no message. Whether
        // the sandbox's clipboard is actually available is not under this test's control, so it asserts
        // only that SOME outcome was reported.
        var vm = NewVm();
        var entry = new DuplicateFileEntry { Path = @"C:\Windows\System32\notepad.exe" };

        vm.CopyPathCommand.Execute(entry);

        Assert.False(string.IsNullOrWhiteSpace(vm.StatusMessage));
    }

    [Fact]
    public void BrowseFolderCommand_Exists()
    {
        var vm = NewVm();
        Assert.NotNull(vm.BrowseFolderCommand);
    }

    // ---------- the minimum-size threshold the user types ----------

    /// <summary>An ordinary value scales to bytes untouched — the bound must not disturb normal use.</summary>
    [Theory]
    [InlineData(1L, 1024L)]
    [InlineData(500L, 512_000L)]
    [InlineData(1024L, 1_048_576L)]
    public void MinBytesFor_ScalesAnOrdinaryValue(long kb, long expectedBytes)
        => Assert.Equal(expectedBytes, DuplicateFileViewModel.MinBytesFor(kb));

    /// <summary>
    /// A negative figure must not invert the filter. The scan skips a file with
    /// <c>fi.Length &lt; minSizeBytes</c>, so a negative threshold skips nothing: "only files above X"
    /// silently becomes "scan and hash EVERY file in the folder". One stray leading minus in an unbounded
    /// TextBox is all it takes — exactly the input that has to be bounded at the boundary rather than
    /// trusted.
    /// </summary>
    [Theory]
    [InlineData(-1L)]
    [InlineData(-5_000L)]
    [InlineData(long.MinValue)]
    public void MinBytesFor_NeverReturnsANegativeThreshold(long kb)
        => Assert.Equal(0L, DuplicateFileViewModel.MinBytesFor(kb));

    /// <summary>
    /// A very large figure must not overflow into a negative threshold — the same inversion by a
    /// different route, since anything above <c>long.MaxValue / 1024</c> wraps when scaled. Pinned at the
    /// exact boundary and one past it, because an off-by-one in the bound is precisely what would let the
    /// wrap back in.
    /// </summary>
    [Fact]
    public void MinBytesFor_ClampsInsteadOfOverflowing()
    {
        // The boundary itself still scales exactly, with no wrap.
        Assert.Equal(DuplicateFileViewModel.MaxMinSizeKb * 1024,
                     DuplicateFileViewModel.MinBytesFor(DuplicateFileViewModel.MaxMinSizeKb));

        // One past it, and the most extreme value the TextBox can produce, both land on the boundary…
        Assert.Equal(DuplicateFileViewModel.MaxMinSizeKb * 1024,
                     DuplicateFileViewModel.MinBytesFor(DuplicateFileViewModel.MaxMinSizeKb + 1));
        Assert.Equal(DuplicateFileViewModel.MaxMinSizeKb * 1024,
                     DuplicateFileViewModel.MinBytesFor(long.MaxValue));

        // …and every result stays positive, which is the property that actually protects the scan.
        Assert.True(DuplicateFileViewModel.MinBytesFor(long.MaxValue) > 0);
    }

    [Fact]
    public void SelectedFolder_CanBeChanged()
    {
        var vm = NewVm();
        vm.SelectedFolder = @"C:\Test";
        Assert.Equal(@"C:\Test", vm.SelectedFolder);
    }

    // ── DuplicateFileEntry model ──

    [Fact]
    public void DuplicateFileEntry_DefaultValues()
    {
        var entry = new DuplicateFileEntry();
        Assert.Equal("", entry.Path);
        Assert.Equal("", entry.Name);
        Assert.Equal(0, entry.SizeBytes);
        Assert.False(entry.IsSelected);
    }

    [Fact]
    public void DuplicateFileEntry_PropertyChange_Notifies()
    {
        var entry = new DuplicateFileEntry();
        var changed = entry.RecordPropertyChanges();

        entry.Name = "test.bin";
        entry.Path = @"C:\test.bin";
        entry.SizeBytes = 1024;
        entry.IsSelected = true;

        Assert.Contains("Name", changed);
        Assert.Contains("Path", changed);
        Assert.Contains("SizeBytes", changed);
        Assert.Contains("IsSelected", changed);
    }

    // ── DuplicateFileGroup model ──

    [Fact]
    public void DuplicateFileGroup_PropertyChange_Notifies()
    {
        var group = new DuplicateFileGroup();
        var changed = group.RecordPropertyChanges();

        group.Hash = "ABC123";
        group.FileSize = 2048;
        group.Count = 3;

        Assert.Contains("Hash", changed);
        Assert.Contains("FileSize", changed);
        Assert.Contains("Count", changed);
    }

    [Fact]
    public void DuplicateFileGroup_Files_IsObservable()
    {
        var group = new DuplicateFileGroup();
        Assert.NotNull(group.Files);
        Assert.Empty(group.Files);

        group.Files.Add(new DuplicateFileEntry { Name = "test.bin" });
        Assert.Single(group.Files);
    }

    // ── Keep-this override (regression: IsSelected was declared and read by nothing) ──

    private static DuplicateFileGroup SeededGroup(DuplicateFileViewModel vm)
    {
        var group = new DuplicateFileGroup { FileSize = 1024 };
        group.Files.Add(new DuplicateFileEntry
        {
            Path = @"C:\a\photo.jpg",
            Name = "photo.jpg",
            LastModified = new DateTime(2019, 1, 1)
        });
        group.Files.Add(new DuplicateFileEntry
        {
            Path = @"C:\b\photo.jpg",
            Name = "photo.jpg",
            LastModified = new DateTime(2026, 1, 1)
        });
        group.Count = group.Files.Count;
        group.ApplySuggestedKeeper();
        vm.Groups.Add(group);
        return group;
    }

    [Fact]
    public void KeepThisCommand_Exists()
    {
        var vm = NewVm();
        Assert.NotNull(vm.KeepThisCommand);
    }

    [Fact]
    public void KeepThis_MovesTheKeeperWithinTheOwningGroup()
    {
        // The per-file DataTemplate binds the ENTRY, so the VM has to find the group itself. If that
        // lookup failed the button would appear to do nothing.
        var vm = NewVm();
        var group = SeededGroup(vm);
        var newer = group.Files.Single(f => f.Path == @"C:\b\photo.jpg");

        vm.KeepThisCommand.Execute(newer);

        Assert.True(newer.IsSelected);
        Assert.Single(group.Files, f => f.IsSelected);
    }

    [Fact]
    public void KeepThis_WithNull_IsIgnored()
    {
        var vm = NewVm();
        var group = SeededGroup(vm);

        var ex = Record.Exception(() => vm.KeepThisCommand.Execute(null));

        Assert.Null(ex);
        Assert.Single(group.Files, f => f.IsSelected);   // the existing suggestion survives
    }

    [Fact]
    public void KeepThis_EntryFromNoLoadedGroup_IsIgnored()
    {
        var vm = NewVm();
        var group = SeededGroup(vm);
        var stale = new DuplicateFileEntry { Path = @"C:\gone\photo.jpg", Name = "photo.jpg" };

        var ex = Record.Exception(() => vm.KeepThisCommand.Execute(stale));

        Assert.Null(ex);
        Assert.False(stale.IsSelected);
        Assert.Single(group.Files, f => f.IsSelected);
    }

    [Fact]
    public void DuplicateFileView_ShowsTheKeeperAndTheRule()
    {
        // The defect was a property nothing read. Asserting the model alone would pass on the unfixed
        // code, so this checks the shipped markup renders the badge, offers the override, and states
        // the rule — plus that it still promises nothing is deleted.
        var xaml = File.ReadAllText(TestPaths.AppFile("Views", "DuplicateFileView.xaml"));

        Assert.Contains("KeepLabel", xaml);                  // the badge
        Assert.Contains("KeepThisCommand", xaml);            // the override
        Assert.Contains("oldest", xaml);                     // the rule, stated
        Assert.Contains("Nothing is deleted", xaml);         // still non-destructive
        Assert.Contains("LastModified", xaml);               // so "oldest" is checkable by eye
    }

    // ── Scan progress ──
    // The service reported the file it was reading on every tick and the view model stored it, but no XAML
    // bound it: a scan of a large folder showed rising counts with no sign of which file it was on, or
    // whether it had stalled on one.

    [Fact]
    public void ScanReadout_NamesTheFileBeingRead()
    {
        var readout = DuplicateFileViewModel.BuildScanReadout(new Services.DuplicateFileService.ScanProgress(
            FilesDiscovered: 1_234, FilesHashed: 567, BytesProcessed: 0,
            CurrentFile: @"C:\Users\someone\Pictures\holiday-2019\DSC_0042.jpg",
            Phase: "Hashing files…"));

        Assert.Contains("1,234 found", readout);
        Assert.Contains("567 hashed", readout);
        Assert.Contains("DSC_0042.jpg", readout);

        // Only the name: a deep path would dominate a single-line status row. The full path is the tooltip.
        Assert.DoesNotContain("Pictures", readout);

        // The phase belongs to the announced line beside this one, so repeating it here would print the
        // same word on the row twice (#2143).
        Assert.DoesNotContain("Hashing", readout);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void ScanReadout_OmitsTheFileWhenThereIsNone(string current)
    {
        // The discovery phase reports ticks before it has a file in hand; the line must not end in a
        // dangling separator.
        var readout = DuplicateFileViewModel.BuildScanReadout(new Services.DuplicateFileService.ScanProgress(
            FilesDiscovered: 10, FilesHashed: 0, BytesProcessed: 0, CurrentFile: current, Phase: "Scanning"));

        Assert.Equal("10 found, 0 hashed", readout);
    }

    [Fact]
    public void ScanReadout_HandlesAFolderPathWithATrailingSeparator()
    {
        // Path.GetFileName returns "" for a path ending in a separator, which would have shown nothing at
        // all after the separator. Discovery reports folders too.
        var readout = DuplicateFileViewModel.BuildScanReadout(new Services.DuplicateFileService.ScanProgress(
            FilesDiscovered: 5, FilesHashed: 0, BytesProcessed: 0,
            CurrentFile: @"C:\Users\someone\Downloads\", Phase: "Scanning"));

        Assert.Contains("Downloads", readout);
        Assert.DoesNotContain("· ·", readout);
    }

    // ── The announced half vs the shown half (#2143) ──
    // The status line is a live region and it used to carry the counts and the file name, so it changed
    // about five times a second for the whole scan: a screen reader began a new sentence before finishing
    // the last. The phase now goes to the announced line and the fast half to a silent one beside it.

    // ---------- a scan that does not finish leaves the one before it (#2729) ----------
    //
    // The groups were cleared before the scan, so a cancelled one left an empty list under "No duplicates found".

    /// <summary>A folder with two copies of one file, and a service that ends its next scan early once told to.</summary>
    private sealed class TwoCopies : IDisposable
    {
        public string Folder { get; } = Path.Combine(Path.GetTempPath(), "SysManagerTests", Guid.NewGuid().ToString("N"));
        public bool EndEarly { get; set; }
        public Services.DuplicateFileService Service { get; }

        public TwoCopies()
        {
            Directory.CreateDirectory(Folder);
            var content = new byte[4096];
            content[0] = 7;
            File.WriteAllBytes(Path.Combine(Folder, "a.bin"), content);
            File.WriteAllBytes(Path.Combine(Folder, "b.bin"), content);
            Service = new Services.DuplicateFileService(
                folder => EndEarly
                    ? throw new OperationCanceledException()
                    : new DirectoryInfo(folder).GetFileSystemInfos());
        }

        public void Dispose() => Directory.Delete(Folder, recursive: true);
    }

    [Fact]
    public async Task AScanThatIsCancelled_LeavesTheGroupsAndTheirCountsAsTheyWere()
    {
        using var copies = new TwoCopies();
        var vm = new DuplicateFileViewModel(copies.Service, Substitute.For<IDialogService>());
        await vm.InitializationComplete;
        vm.SelectedFolder = copies.Folder;
        await vm.ScanCommand.ExecuteAsync(null);
        var groups = vm.Groups.ToList();
        Assert.Single(groups);   // the premise: a result to keep
        var counts = (vm.GroupCount, vm.DuplicateFileCount, vm.TotalWasted, vm.ScanSummary);

        copies.EndEarly = true;
        await vm.ScanCommand.ExecuteAsync(null);

        Assert.Equal("Scan cancelled.", vm.StatusMessage);
        Assert.Equal(groups, vm.Groups);
        Assert.Equal(counts, (vm.GroupCount, vm.DuplicateFileCount, vm.TotalWasted, vm.ScanSummary));
    }

    [Fact]
    public async Task AFolderThatCannotBeScanned_AfterAScan_SaysWhy_InPlaceOfTheGroupsBefore()
    {
        // Not a scan that ended early: an answer about the folder asked for, which the earlier groups are not.
        using var copies = new TwoCopies();
        var vm = new DuplicateFileViewModel(copies.Service, Substitute.For<IDialogService>());
        await vm.InitializationComplete;
        vm.SelectedFolder = copies.Folder;
        await vm.ScanCommand.ExecuteAsync(null);
        Assert.Single(vm.Groups);

        vm.SelectedFolder = Path.Combine(copies.Folder, "no such folder");
        await vm.ScanCommand.ExecuteAsync(null);

        Assert.Empty(vm.Groups);
        Assert.Equal((0, 0, 0L), (vm.GroupCount, vm.DuplicateFileCount, vm.TotalWasted));
        Assert.Equal(DuplicateFileViewModel.CouldNotScanTitle, vm.EmptyTitle);
    }

    // ---------- the folder it is given (#2731) ----------

    [Fact]
    public async Task ScanWithNoFolder_SaysSo_RatherThanDoingNothing()
    {
        var vm = NewVm();
        vm.SelectedFolder = "";

        await vm.ScanCommand.ExecuteAsync(null);

        Assert.Equal(DuplicateFileViewModel.NoFolderStatus, vm.StatusMessage);
        Assert.False(vm.HasScanned);
    }

    /// <summary>
    /// A relative path is not scanned, and the tab says what to type, rather than walking the folder SysManager runs
    /// in under the name typed (#3398).
    /// </summary>
    [Fact]
    public async Task ARelativePath_SaysToTypeAFullOne_AndScansNothing()
    {
        var vm = NewVm();
        vm.SelectedFolder = ".";

        await vm.ScanCommand.ExecuteAsync(null);

        Assert.Equal(ViewModelBase.NotAFullPathStatus, vm.StatusMessage);
        Assert.False(vm.HasScanned);
    }

    [Fact]
    public async Task AFolderPastedWithQuotes_IsScanned()
    {
        // Explorer's Copy as path puts quotes around it.
        using var copies = new TwoCopies();
        var vm = new DuplicateFileViewModel(copies.Service, Substitute.For<IDialogService>());
        await vm.InitializationComplete;
        vm.SelectedFolder = "\"" + copies.Folder + "\"";

        await vm.ScanCommand.ExecuteAsync(null);

        Assert.Single(vm.Groups);
    }

    [Fact]
    public void Browse_WaitsForTheScanRunning()
    {
        var vm = NewVm();

        vm.IsBusy = true;
        Assert.False(vm.BrowseFolderCommand.CanExecute(null));

        vm.IsBusy = false;
        Assert.True(vm.BrowseFolderCommand.CanExecute(null));
    }

    [Fact]
    public void WhileAScanRuns_TheEmptyStateSaysSo_RatherThanAVerdict()
    {
        var vm = NewVm();
        var raised = vm.RecordPropertyChanges();

        vm.IsBusy = true;

        Assert.Equal("Scanning…", vm.EmptyTitle);
        Assert.DoesNotContain("Pick a folder", vm.EmptyMessage, StringComparison.Ordinal);
        Assert.Contains(nameof(vm.EmptyTitle), raised);
        Assert.Contains(nameof(vm.EmptyMessage), raised);

        vm.IsBusy = false;

        Assert.Equal("No scan yet", vm.EmptyTitle);
    }

    private static Services.DuplicateFileService.ScanProgress Tick(
        long discovered, long hashed, string file, string phase) =>
        new(discovered, hashed, BytesProcessed: hashed * 1024, CurrentFile: file, Phase: phase);

    [Fact]
    public void TheAnnouncedLine_ChangesOncePerPhase_WhileTheReadoutChangesEveryTick()
    {
        var vm = NewVm();
        var announced = vm.RecordChangesOf(nameof(vm.StatusMessage), () => vm.StatusMessage);
        var raised = vm.RecordPropertyChanges();

        // The shape the service produces: it throttles reports to one every 200 ms, so 40 of them is eight
        // seconds of scanning — a different file and higher counts on each.
        for (var i = 1; i <= 20; i++)
            vm.ApplyScanProgress(Tick(i, 0, $"file{i}.jpg", "Discovering files…"));
        for (var i = 1; i <= 20; i++)
            vm.ApplyScanProgress(Tick(20, i, $"file{i}.jpg", "Hashing files…"));

        // Two announcements for forty reports. The assertion is on the SEQUENCE, not a count: a count would
        // also pass if the line said the wrong two things.
        Assert.Equal(["Discovering files…", "Hashing files…"], announced);

        // …while the eye still gets every tick. Without this half the test would pass on a status line that
        // simply stopped reporting.
        Assert.Equal(40, raised.Count(n => n == nameof(vm.ScanReadout)));
    }

    [Fact]
    public void TheFinalReport_IsNotRendered_BecauseItsFileNameIsAPlaceholder()
    {
        // The service sends one last report with settled counts and "Done" where a file path goes. The lines
        // after the await say the same thing in a full sentence, so rendering it would show a file that does
        // not exist and announce completion twice.
        var vm = NewVm();
        vm.ApplyScanProgress(Tick(900, 900, "photo.jpg", "Hashing files…"));
        var status = vm.StatusMessage;
        var readout = vm.ScanReadout;

        vm.ApplyScanProgress(Tick(900, 900, "Done", "Complete"));

        Assert.Equal(status, vm.StatusMessage);
        Assert.Equal(readout, vm.ScanReadout);
        Assert.Equal("photo.jpg", vm.CurrentFile);
        Assert.DoesNotContain("Done", vm.ScanReadout);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void AReportWithNoPhase_LeavesTheAnnouncedLineSayingSomething(string phase)
    {
        // A live region set to an empty string announces nothing, so the tab would go silent mid-scan.
        var vm = NewVm();
        vm.ApplyScanProgress(Tick(5, 0, "file.jpg", phase));

        Assert.Equal("Scanning…", vm.StatusMessage);
    }

    [Fact]
    public void DuplicateFileView_AnnouncesThePhase_AndShowsTheReadoutSilently()
    {
        // The view model assertions above would pass on markup that still bound the old single line, and the
        // live-region rule itself is enforced in ArchitectureTests. What only the shipped markup can show is
        // which line each half landed on: the tooltip and the trimming belong to the readout now, because the
        // readout is what carries a file name.
        var root = System.Xml.Linq.XDocument.Load(TestPaths.AppFile("Views", "DuplicateFileView.xaml")).Root;
        Assert.NotNull(root);

        System.Xml.Linq.XElement BoundTo(string property) =>
            Assert.Single(root!.Descendants(),
                e => e.Name.LocalName == "TextBlock"
                     && e.Attribute("Text")?.Value == $"{{Binding {property}}}");

        var coarse = BoundTo("StatusMessage");
        Assert.Equal("{StaticResource StatusLine}", coarse.Attribute("Style")?.Value);
        Assert.Null(coarse.Attribute("ToolTip"));

        var readout = BoundTo("ScanReadout");
        Assert.Equal("{Binding CurrentFile}", readout.Attribute("ToolTip")?.Value);
        Assert.Equal("CharacterEllipsis", readout.Attribute("TextTrimming")?.Value);

        // Caption, not StatusLine: StatusLine IS Caption plus AutomationProperties.LiveSetting, so basing the
        // readout on it would look identical and quietly put the fast half back into the announcements.
        var inline = Assert.Single(readout.Elements()
            .Where(e => e.Name.LocalName == "TextBlock.Style")
            .SelectMany(e => e.Elements().Where(s => s.Name.LocalName == "Style")));
        Assert.Equal("{StaticResource Caption}", inline.Attribute("BasedOn")?.Value);
    }

    // ── The summary says when files stored online only were not checked ──────

    [Fact]
    public void TheSummary_SaysHowManyFilesStoredOnlineOnlyWereNotChecked()
    {
        // Without it, "No duplicates found." covered files the scan never opened.
        Assert.Equal("No duplicates found. 3 files stored online only were not checked, so nothing was downloaded.",
            DuplicateFileViewModel.Summarize(0, 0, 0, onlineOnlySkipped: 3));
        Assert.Equal("2 groups · 5 files · 3.0 KB wasted · 1 file stored online only was not checked, so nothing was downloaded",
            DuplicateFileViewModel.Summarize(2, 5, 3072, onlineOnlySkipped: 1));
    }

    /// <summary>The summary says how many files could not be read, so none is taken for a file with no copy (#3748).</summary>
    [Fact]
    public void TheSummary_SaysHowManyFilesCouldNotBeRead()
    {
        Assert.Equal("No duplicates found. 2 files could not be read, so they were not compared.",
            DuplicateFileViewModel.Summarize(0, 0, 0, onlineOnlySkipped: 0, unreadable: 2));
        Assert.Equal("2 groups · 5 files · 3.0 KB wasted · 1 file could not be read, so it was not compared",
            DuplicateFileViewModel.Summarize(2, 5, 3072, onlineOnlySkipped: 0, unreadable: 1));
        Assert.Equal("No duplicates found. 3 files stored online only were not checked, so nothing was downloaded. "
            + "1 file could not be read, so it was not compared.",
            DuplicateFileViewModel.Summarize(0, 0, 0, onlineOnlySkipped: 3, unreadable: 1));
    }

    [Fact]
    public void TheSummary_IsUnchanged_WhenEveryFileWasChecked()
    {
        Assert.Equal("No duplicates found.", DuplicateFileViewModel.Summarize(0, 0, 0, onlineOnlySkipped: 0));
        Assert.Equal("2 groups · 5 files · 3.0 KB wasted", DuplicateFileViewModel.Summarize(2, 5, 3072, onlineOnlySkipped: 0));
    }

    // ── A folder that could not be scanned says why (#2823) ──────────────────

    [Fact]
    public async Task AScanOfAFolderThatIsGone_SaysItCouldNotBeScanned_NotThatNoDuplicatesWereFound()
    {
        var vm = NewVm();
        vm.SelectedFolder = Path.Combine(Path.GetTempPath(), "SysManagerNoSuchFolder_" + Guid.NewGuid().ToString("N"));

        await vm.ScanCommand.ExecuteAsync(null);

        Assert.Equal(DuplicateFileViewModel.CouldNotScanTitle, vm.EmptyTitle);
        Assert.Equal(ViewModelBase.FolderNotFoundReason, vm.EmptyMessage);
        Assert.Equal($"{DuplicateFileViewModel.CouldNotScanTitle}. {ViewModelBase.FolderNotFoundReason}",
            vm.StatusMessage);
        Assert.Equal(DuplicateFileViewModel.CouldNotScanTitle + ".", vm.ScanSummary);
        Assert.False(vm.HasScanned);
    }

    [Fact]
    public async Task AScanThatWorks_AfterOneThatCouldNot_SaysWhatItFound()
    {
        var vm = NewVm();
        vm.SelectedFolder = Path.Combine(Path.GetTempPath(), "SysManagerNoSuchFolder_" + Guid.NewGuid().ToString("N"));
        await vm.ScanCommand.ExecuteAsync(null);
        var empty = Directory.CreateTempSubdirectory("SysManagerDupVm_").FullName;
        try
        {
            vm.SelectedFolder = empty;

            await vm.ScanCommand.ExecuteAsync(null);

            Assert.Equal("No duplicates found", vm.EmptyTitle);
            Assert.Equal("Scan complete.", vm.StatusMessage);
        }
        finally { Directory.Delete(empty, recursive: true); }
    }

    [Fact]
    public void EveryReasonAFolderCouldNotBeScanned_HasItsOwnExplanation()
    {
        var failures = Enum.GetValues<Services.DuplicateFileService.ScanFailure>()
            .Where(f => f != Services.DuplicateFileService.ScanFailure.None)
            .ToList();
        Assert.Equal(4, failures.Count);   // the floor: a reason added later is checked here too

        var explanations = failures.Select(DuplicateFileViewModel.DescribeFailure).ToList();

        Assert.All(explanations, e => Assert.False(string.IsNullOrWhiteSpace(e)));
        Assert.Equal(failures.Count, explanations.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal("", DuplicateFileViewModel.DescribeFailure(Services.DuplicateFileService.ScanFailure.None));
    }

    // ── BrowseFolder: the picker, not just the business logic behind it (#2860) ──

    [Fact]
    public void BrowseFolder_WhenCancelled_LeavesSelectedFolderUnchanged()
    {
        var dialog = Substitute.For<IDialogService>();
        dialog.PickFolder(Arg.Any<string>()).Returns((string?)null);
        var vm = NewVm(dialog);
        var before = vm.SelectedFolder;

        vm.BrowseFolderCommand.Execute(null);

        Assert.Equal(before, vm.SelectedFolder);
    }

    [Fact]
    public void BrowseFolder_WhenAFolderIsPicked_SetsSelectedFolder_AndAddsItToPresets()
    {
        var dialog = Substitute.For<IDialogService>();
        dialog.PickFolder(Arg.Any<string>()).Returns(@"D:\Picked\Folder");
        var vm = NewVm(dialog);

        vm.BrowseFolderCommand.Execute(null);

        Assert.Equal(@"D:\Picked\Folder", vm.SelectedFolder);
        Assert.Contains(@"D:\Picked\Folder", vm.PresetFolders);
    }

    // ---------- a folder Windows would not list, as an administrator is told (#3423) ----------

    [Fact]
    public void AnUnreadableFolder_AsAdministrator_IsNotToldToRunAsAdministrator()
    {
        var vm = NewVm(elevated: true);

        vm.LastFailure = Services.DuplicateFileService.ScanFailure.Unreadable;

        Assert.Equal(ViewModelBase.FolderUnreadableElevatedReason, vm.EmptyMessage);
        Assert.Equal(ViewModelBase.FolderUnreadableElevatedReason,
            DuplicateFileViewModel.DescribeFailure(
                Services.DuplicateFileService.ScanFailure.Unreadable, elevated: true));
    }

    [Fact]
    public void AnUnreadableFolder_WithoutAdministratorRights_IsStillToldToTryIt()
    {
        var vm = NewVm(elevated: false);

        vm.LastFailure = Services.DuplicateFileService.ScanFailure.Unreadable;

        Assert.Equal(ViewModelBase.FolderUnreadableReason, vm.EmptyMessage);
    }
}
