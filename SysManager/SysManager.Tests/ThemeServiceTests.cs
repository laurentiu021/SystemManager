// SysManager · ThemeServiceTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.IO;
using System.Text.Json;
using System.Windows.Media;
using SysManager.Services;

namespace SysManager.Tests;

/// <summary>
/// Tests for <see cref="ThemeService"/> persistence, made possible by the <c>configDir</c> seam added
/// for #1741. Before it, <c>SettingsPath</c> was a <c>static readonly</c> built from
/// <see cref="Environment.SpecialFolder.ApplicationData"/> — impossible to redirect, because that API
/// ignores the <c>APPDATA</c> environment variable — so any test that constructed the service and saved
/// would overwrite the developer's real <c>theme.json</c>. That is the exact data loss that hit
/// <c>SpeedTestHistoryService</c> (#1734).
/// <para>These run headless: <see cref="ThemeService.Apply"/> no-ops without an
/// <c>Application.Current</c>, so <c>Load</c>/<c>SetPreset</c> can run in the test host. They assert the
/// seam genuinely redirects the file AND that the real profile path is never touched.</para>
/// </summary>
public class ThemeServiceTests : IDisposable
{
    private readonly string _dir = Path.Combine(
        Path.GetTempPath(), "smtest_theme_" + Guid.NewGuid().ToString("N"));

    public ThemeServiceTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true); }
        catch (IOException) { /* a leftover temp dir must never fail a run */ }
        GC.SuppressFinalize(this);
    }

    private string ThemeFile => Path.Combine(_dir, "theme.json");

    [Fact]
    public void SetPreset_WritesToTheConfiguredDirectory_NotTheRealProfile()
    {
        var realPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "SysManager", "theme.json");
        var existedBefore = File.Exists(realPath);
        var contentBefore = existedBefore ? File.ReadAllText(realPath) : null;

        var svc = new ThemeService(_dir);
        svc.SetPreset("deep-ocean");

        // The choice landed in the temp file…
        Assert.True(File.Exists(ThemeFile), "the theme was not written to the configured directory");
        Assert.Contains("deep-ocean", File.ReadAllText(ThemeFile));

        // …and the developer's real theme.json is byte-for-byte what it was (untouched, not created).
        Assert.Equal(existedBefore, File.Exists(realPath));
        if (existedBefore) Assert.Equal(contentBefore, File.ReadAllText(realPath));
    }

    [Fact]
    public void Initialize_ReadsBackWhatWasSaved()
    {
        // A first instance persists a choice…
        new ThemeService(_dir).SetPreset("dark-forest");

        // …and a second, pointed at the same directory, loads it on Initialize.
        var reloaded = new ThemeService(_dir);
        reloaded.Initialize();

        Assert.Equal("dark-forest", reloaded.CurrentPresetId);
    }

    [Fact]
    public void Initialize_WithNoFile_KeepsTheDefaultPreset()
    {
        var svc = new ThemeService(_dir);   // empty temp dir, no theme.json
        svc.Initialize();

        Assert.Equal("midnight-indigo", svc.CurrentPresetId);
        Assert.False(File.Exists(ThemeFile), "Initialize must not create a file when none exists");
    }

    [Fact]
    public void SetShade_PersistedValue_SurvivesAReload()
    {
        var svc = new ThemeService(_dir);
        svc.SetPreset("deep-ocean");
        // SetShade debounces its save behind a DispatcherTimer, which never ticks headless; SetPreset
        // saves immediately, so persist the shade by re-selecting the preset after moving it.
        svc.SetShade(0.8);
        svc.SetPreset("deep-ocean");

        var reloaded = new ThemeService(_dir);
        reloaded.Initialize();

        Assert.Equal(0.8, reloaded.ShadePosition, precision: 3);
    }

    /// <summary>
    /// Saving a custom theme and loading it back must be a fixed point: the file that comes out of a reload
    /// has to be byte-identical to the one that went in.
    /// </summary>
    /// <remarks>
    /// <c>CurrentTheme</c> is a pure function of <c>(_baseTheme, ShadePosition)</c>. <c>Save</c> persisted
    /// <c>CurrentTheme</c> — the derived value — and <c>Load</c>'s custom branch hands those four colours back
    /// to <c>SetCustom</c> as the new BASE. So every launch derived from an already-derived theme and a custom
    /// theme degraded a little each time, silently, with the user never touching anything.
    /// <para>Two independent drift channels, one per row here. At a non-default slider position the shade
    /// offset re-applies to already-shifted surfaces. At the DEFAULT position the offset is zero, but
    /// <c>Legible</c> still walks <c>TextPrimary</c> in 2% steps whenever it misses 7:1 against the
    /// background — and the walked value was what got saved, so the text marched on every restart with the
    /// slider untouched. A test at only one position would miss whichever channel it did not sit on.</para>
    /// <para>Asserting the FILE rather than a property is deliberate: the file is what survives a restart, and
    /// comparing generation 2 with generation 3 alone would pass even if generation 1 to 2 had already
    /// shifted — a drift that stops after one step is still a drift.</para>
    /// </remarks>
    [Theory]
    [InlineData(0.8, "#FF101418", "#FFF1F3F7", "off-centre slider: the shade offset re-shifts the surfaces")]
    [InlineData(0.5, "#FF202020", "#FF606060", "default slider: Legible still walks a text colour under 7:1")]
    public void ACustomTheme_SurvivesAReloadUnchanged(
        double shade, string background, string text, string channel)
    {
        var first = new ThemeService(_dir);
        first.SetShade(shade);
        // SetCustom saves immediately, which also persists the shade SetShade only debounced.
        first.SetCustom(
            (Color)ColorConverter.ConvertFromString("#FF6366F1")!,
            (Color)ColorConverter.ConvertFromString(background)!,
            (Color)ColorConverter.ConvertFromString("#FF181C22")!,
            (Color)ColorConverter.ConvertFromString(text)!);

        var generation1 = File.ReadAllText(ThemeFile);

        var second = new ThemeService(_dir);
        second.Initialize();
        var generation2 = File.ReadAllText(ThemeFile);

        var third = new ThemeService(_dir);
        third.Initialize();
        var generation3 = File.ReadAllText(ThemeFile);

        Assert.Equal(generation1, generation2);
        Assert.Equal(generation2, generation3);
        Assert.Equal("custom", third.CurrentPresetId);
        Assert.True(generation1.Contains(text, StringComparison.OrdinalIgnoreCase),
            $"{channel}: the saved file should hold the colour the user typed ({text}), not a value derived "
            + $"from it. It holds:\n{generation1}");
    }
    // ---------- a preset no preset has, and a custom theme written back at each start (#3683) ----------

    [Fact]
    public void AFileNamingAPresetThatDoesNotExist_IsNotTaken()
    {
        const string unknown = """{"PresetId":"ocean-dusk","Mode":"light","ShadePosition":0.5}""";
        File.WriteAllText(ThemeFile, unknown);

        var svc = new ThemeService(_dir);
        svc.Initialize();

        Assert.Equal("midnight-indigo", svc.CurrentPresetId);
        Assert.False(ThemeService.Reads(unknown), "a profile import would take a theme the service cannot use");
        Assert.True(ThemeService.Reads("""{"PresetId":"dark-forest","Mode":"dark","ShadePosition":0.5}"""));
    }

    [Fact]
    public void ACustomTheme_IsNotWrittenBack_WhenItIsLoaded()
    {
        new ThemeService(_dir).SetCustom(
            (Color)ColorConverter.ConvertFromString("#FF6366F1")!, (Color)ColorConverter.ConvertFromString("#FF101418")!,
            (Color)ColorConverter.ConvertFromString("#FF181C22")!, (Color)ColorConverter.ConvertFromString("#FFF1F3F7")!);
        var written = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(ThemeFile, written);

        var svc = new ThemeService(_dir);
        svc.Initialize();

        Assert.Equal("custom", svc.CurrentPresetId);
        Assert.Equal("custom", svc.CurrentMode);
        Assert.Equal(written, File.GetLastWriteTimeUtc(ThemeFile));
    }

    // ---------- a shade moved just before closing (#3682) ----------

    [Fact]
    public void AShadeStillWaitingToBeSaved_IsSavedAtShutdown()
    {
        var svc = new ThemeService(_dir);
        svc.SetPreset("dark-forest");
        svc.SetShade(0.8);

        svc.Shutdown();

        var reloaded = new ThemeService(_dir);
        reloaded.Initialize();
        Assert.Equal(0.8, reloaded.ShadePosition, precision: 6);
    }

    // ---------- the way back from an unreadable theme (#1561) ----------

    [Fact]
    public void ResetToDefault_PutsBackTheShippedPresetTheModeAndTheShade()
    {
        var svc = new ThemeService(_dir);
        svc.SetPreset("warm-sand");     // a LIGHT preset, so the mode has to move too
        svc.SetShade(0.9);

        svc.ResetToDefault();

        Assert.Equal(ThemeService.DefaultPresetId, svc.CurrentPresetId);
        Assert.Equal(ThemeService.DefaultShade, svc.ShadePosition, precision: 3);
        Assert.Equal("dark", svc.CurrentMode);
    }

    [Fact]
    public void ResetToDefault_SurvivesARestart()
    {
        // The point of the button. A custom theme is persisted and Load restores it faithfully on every
        // launch, so a reset that only changed the live theme would be undone by the next start-up — which is
        // the state the user is trying to escape.
        var svc = new ThemeService(_dir);
        svc.SetCustom(Hex("#6366F1"), Hex("#070A0F"), Hex("#FFFFFF"), Hex("#F1F3F7"));
        Assert.Equal("custom", svc.CurrentMode);

        svc.ResetToDefault();

        var reloaded = new ThemeService(_dir);
        reloaded.Initialize();
        Assert.Equal(ThemeService.DefaultPresetId, reloaded.CurrentPresetId);
        Assert.Equal("dark", reloaded.CurrentMode);
        Assert.Equal(ThemeService.DefaultShade, reloaded.ShadePosition, precision: 3);
    }

    // ---------- a file that could not be read or used (#2521) ----------
    // Every choice saves the whole theme, so the first one after a load that failed wrote the shipped theme over
    // the user's own, custom colours included.

    [Fact]
    public void AChoice_AfterALoadThatCouldNotReadTheFile_DoesNotReplaceIt()
    {
        new ThemeService(_dir).SetPreset("dark-forest");
        var before = File.ReadAllBytes(ThemeFile);
        var svc = new ThemeService(_dir);

        // Held with delete sharing only while it loads: the read fails.
        using (new FileStream(ThemeFile, FileMode.Open, FileAccess.Read, FileShare.Delete))
            svc.Initialize();

        svc.SetPreset("deep-ocean");

        Assert.Equal(before, File.ReadAllBytes(ThemeFile));
        var reloaded = new ThemeService(_dir);
        reloaded.Initialize();
        Assert.Equal("dark-forest", reloaded.CurrentPresetId);
    }

    [Theory]
    [InlineData("{ not a theme")]
    // Parses, but the accent is not a colour, so the custom theme cannot be built from it.
    [InlineData("""{"PresetId":"custom","Mode":"custom","ShadePosition":0.5,"Accent":"not-a-colour","Background":"#070A0F","Surface":"#0E1218","Text":"#F1F3F7"}""")]
    public void AChoice_OverAFileThatIsNotATheme_KeepsItAside_ThenSaves(string content)
    {
        File.WriteAllText(ThemeFile, content);
        var svc = new ThemeService(_dir);
        svc.Initialize();

        svc.SetPreset("deep-ocean");
        svc.SetPreset("warm-ember");

        Assert.Equal(content, File.ReadAllText(ThemeFile + ".unreadable"));
        Assert.False(File.Exists(ThemeFile + ".unreadable-2"), "the file the first choice wrote was set aside too");
        var reloaded = new ThemeService(_dir);
        reloaded.Initialize();
        Assert.Equal("warm-ember", reloaded.CurrentPresetId);
    }

    [Fact]
    public void AnAutoFileWithNoPreset_StartsOnTheShippedTheme_AndIsSetAsideAtTheNextChoice()
    {
        // The mode used to be taken before the preset was checked, so the preset stayed null and the Auto lookup
        // threw inside Initialize: at start-up that is before the main window exists.
        const string content = """{"Mode":"auto","ShadePosition":0.5}""";
        File.WriteAllText(ThemeFile, content);
        var svc = new ThemeService(_dir, windowsPrefersDark: () => true);

        svc.Initialize();

        Assert.False(string.IsNullOrEmpty(svc.CurrentPresetId));
        Assert.Equal("dark", svc.CurrentMode);
        svc.SetPreset("deep-ocean");
        Assert.Equal(content, File.ReadAllText(ThemeFile + ".unreadable"));
    }

    [Fact]
    public void AFileWithNoPreset_LeavesTheModeButtonsWorking()
    {
        // In dark or light mode the start survived, but the Follow Windows button then threw on the null preset.
        File.WriteAllText(ThemeFile, """{"Mode":"dark","ShadePosition":0.5}""");
        var svc = new ThemeService(_dir, windowsPrefersDark: () => false);
        svc.Initialize();

        svc.FollowWindows();

        Assert.Equal(ThemeService.AutoMode, svc.CurrentMode);
        Assert.False(string.IsNullOrEmpty(svc.CurrentPresetId));
    }

    [Fact]
    public void AFileWithAModeTheAppNeverWrites_IsNotATheme()
    {
        const string content = """{"PresetId":"deep-ocean","Mode":"sideways","ShadePosition":0.5}""";
        File.WriteAllText(ThemeFile, content);
        var svc = new ThemeService(_dir, windowsPrefersDark: () => true);

        svc.Initialize();

        Assert.Equal("dark", svc.CurrentMode);
        svc.SetPreset("warm-ember");
        Assert.Equal(content, File.ReadAllText(ThemeFile + ".unreadable"));
    }

    [Fact]
    public void AChoice_WhenAFileThatIsNotAThemeCannotBeSetAside_WritesNothing()
    {
        File.WriteAllText(ThemeFile, "{ not a theme");
        // A folder where the set-aside copy would go: the move fails, and a write to the file itself would not.
        Directory.CreateDirectory(ThemeFile + ".unreadable");
        var svc = new ThemeService(_dir);
        svc.Initialize();

        svc.SetPreset("deep-ocean");

        Assert.Equal("{ not a theme", File.ReadAllText(ThemeFile));
    }

    // ---------- the panel correction that makes readable text possible at all ----------

    [Theory]
    [MemberData(nameof(AllPresetIds))]
    public void PanelCorrection_LeavesEveryShippedSurfaceExactlyAsDesigned(string presetId)
    {
        // The correction must be invisible to the twelve designed themes. If it moves one of their surfaces,
        // it is not correcting a pathological pair — it is redesigning a preset.
        var p = ThemePreset.Defaults[presetId];

        Assert.Equal(p.Surface, ThemeService.PanelThatAdmitsReadableText(p.Surface, p.Background));
        Assert.Equal(p.Surface2, ThemeService.PanelThatAdmitsReadableText(p.Surface2, p.Background));
    }

    [Theory]
    // A near-white panel under a near-black background, and the reverse. Both are typeable in Custom mode and
    // neither admits any readable primary text before correction.
    [InlineData("#070A0F", "#FFFFFF")]
    [InlineData("#FFFFFF", "#070A0F")]
    [InlineData("#00FF00", "#0A0A0A")]
    public void PanelCorrection_PullsAnInvertedPanelUntilTheModesTextFitsOnIt(string background, string surface)
    {
        var bg = Hex(background);
        var corrected = ThemeService.PanelThatAdmitsReadableText(Hex(surface), bg);

        Assert.NotEqual(Hex(surface), corrected);

        // The condition it exists to guarantee: this mode's most extreme text clears AA on the panel, so
        // Legible has a solution to walk to rather than a floor it cannot reach.
        var extreme = ThemeService.IsDarkBackground(bg) ? Colors.White : Colors.Black;
        var ratio = ContrastRatio(extreme, corrected);
        Assert.True(ratio >= 4.5,
            $"a corrected panel must admit this mode's extreme text; {extreme} on {corrected} = {ratio:F2}:1");
    }

    [Fact]
    public void PanelCorrection_KeepsAsMuchOfThePanelAsItCan()
    {
        // Pulled only as far as it takes, not snapped to the background: a user who asked for a lighter panel
        // keeps the lightest panel that can carry text. If this ever equals the background, the loop is
        // overshooting and the custom surface has stopped meaning anything.
        var bg = Hex("#070A0F");
        var corrected = ThemeService.PanelThatAdmitsReadableText(Hex("#FFFFFF"), bg);

        Assert.NotEqual(bg, corrected);
        Assert.True(RelativeLuminance(corrected) > RelativeLuminance(bg),
            "the corrected panel must still be lighter than the background it sits on");
    }

    // ---------- following the Windows light/dark setting (#1631) ----------

    [Theory]
    [InlineData(true, "midnight-indigo")]
    [InlineData(false, "clean-indigo")]
    public void FollowWindows_ResolvesTheArmWindowsIsOn(bool windowsIsDark, string expected)
    {
        var svc = new ThemeService(_dir, () => windowsIsDark);
        svc.FollowWindows();

        Assert.Equal(expected, svc.CurrentPresetId);
    }

    [Fact]
    public void FollowWindows_StaysOnAutoRatherThanPinningTheArmItResolved()
    {
        // The whole point of the mode. Resolving through SetPreset would set CurrentMode from the preset's own
        // IsDark, so "auto" would become "dark" the instant it was chosen and the next OS change would be
        // ignored — with the mode pill jumping on its own to show it.
        var svc = new ThemeService(_dir, () => true);
        svc.FollowWindows();

        Assert.Equal(ThemeService.AutoMode, svc.CurrentMode);
    }

    [Fact]
    public void FollowWindows_KeepsTheChosenPresetFamilyAcrossTheSwitch()
    {
        // Warm Ember becomes Warm Sand, not the default. The pairing table already existed for the Dark/Light
        // pills; auto resolves through the same one.
        var svc = new ThemeService(_dir, () => false);
        svc.SetPreset("warm-ember");
        svc.FollowWindows();

        Assert.Equal("warm-sand", svc.CurrentPresetId);
    }

    // ---------- the family kept on the side it is already on (#2723) ----------
    //
    // Only the cross-side lookups existed, so a preset already on the side asked for fell through to the default.

    [Fact]
    public void GetCompanionPreset_ForTheSideAShippedPresetIsAlreadyOn_IsThatPreset()
    {
        var svc = new ThemeService(_dir, () => true, paintsTheApp: false);
        Assert.True(ThemePreset.Defaults.Count >= 12, "the shipped presets were not read, so nothing below is checked");

        foreach (var (id, preset) in ThemePreset.Defaults)
        {
            svc.SetPreset(id);
            Assert.Equal(id, svc.GetCompanionPreset(preset.IsDark ? "dark" : "light"));
        }
    }

    [Fact]
    public void FollowWindows_OnTheSideThePresetIsAlreadyOn_KeepsThePreset()
    {
        // Warm Ember with Windows on dark became Midnight Indigo the moment Auto was turned on.
        var svc = new ThemeService(_dir, () => true);
        svc.SetPreset("warm-ember");

        svc.FollowWindows();

        Assert.Equal("warm-ember", svc.CurrentPresetId);
        Assert.Equal(ThemeService.AutoMode, svc.CurrentMode);
    }

    [Fact]
    public void AutoMode_StartingOnTheSideTheSavedPresetIsOn_KeepsIt()
    {
        // A saved Warm Sand with Windows on light became Clean Indigo at every start.
        var saved = new ThemeService(_dir, () => false);
        saved.SetPreset("warm-sand");
        saved.FollowWindows();

        var reloaded = new ThemeService(_dir, () => false);
        reloaded.Initialize();

        Assert.Equal("warm-sand", reloaded.CurrentPresetId);
        Assert.Equal(ThemeService.AutoMode, reloaded.CurrentMode);
    }

    [Fact]
    public void AWindowsPreferenceChange_OnTheSideThePresetIsOn_ChangesNothing_AndSavesNothing()
    {
        // Windows raises General for a great deal that is not the app theme, and each one reset the family to the
        // default and saved it. Raised through the handler the app subscribes, the way Windows reaches it.
        var windowsIsDark = true;
        var svc = new ThemeService(_dir, () => windowsIsDark, paintsTheApp: false);
        svc.SetPreset("warm-ember");
        svc.FollowWindows();
        var before = File.ReadAllBytes(ThemeFile);

        RaiseAGeneralPreferenceChange(svc);

        Assert.Equal("warm-ember", svc.CurrentPresetId);
        Assert.Equal(before, File.ReadAllBytes(ThemeFile));

        // The same event once Windows is on light does move the family, so the handler ran and the two checks
        // above checked something.
        windowsIsDark = false;
        RaiseAGeneralPreferenceChange(svc);
        Assert.Equal("warm-sand", svc.CurrentPresetId);
    }

    private static void RaiseAGeneralPreferenceChange(ThemeService svc) =>
        typeof(ThemeService)
            .GetMethod("OnUserPreferenceChanged", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .Invoke(svc, [null, new Microsoft.Win32.UserPreferenceChangedEventArgs(Microsoft.Win32.UserPreferenceCategory.General)]);

    [Fact]
    public void PickingAPresetLeavesAutoMode()
    {
        // The issue's own risk note: auto must not silently overwrite a deliberate preset choice. SetPreset
        // already takes the mode from the preset it is handed, so choosing one is how you leave.
        var svc = new ThemeService(_dir, () => true);
        svc.FollowWindows();
        Assert.Equal(ThemeService.AutoMode, svc.CurrentMode);

        svc.SetPreset("clean-indigo");

        Assert.Equal("light", svc.CurrentMode);
        Assert.Equal("clean-indigo", svc.CurrentPresetId);
    }

    [Fact]
    public void AutoMode_ReResolvesOnStartupRatherThanRestoringTheSavedArm()
    {
        // A persisted auto theme has to answer to what Windows is on NOW. Saved while Windows was dark, loaded
        // on a machine that is light: without the re-resolve, Initialize would restore the dark preset and the
        // app would open out of step with the desktop until something else changed.
        new ThemeService(_dir, () => true).FollowWindows();

        var reloaded = new ThemeService(_dir, () => false);
        reloaded.Initialize();

        Assert.Equal(ThemeService.AutoMode, reloaded.CurrentMode);
        Assert.Equal("clean-indigo", reloaded.CurrentPresetId);
        Assert.False(reloaded.CurrentTheme.IsDark);
    }

    [Fact]
    public void AutoMode_SurvivesARestartAsAMode()
    {
        // Distinct from the test above: that one proves the ARM is re-resolved, this one proves the MODE itself
        // persists. If "auto" were saved as the arm it resolved to, the mode would silently degrade to a pinned
        // preset on the first restart and never follow Windows again.
        new ThemeService(_dir, () => true).FollowWindows();

        var reloaded = new ThemeService(_dir, () => true);
        reloaded.Initialize();

        Assert.Equal(ThemeService.AutoMode, reloaded.CurrentMode);
    }

    [Fact]
    public void ResetToDefault_AlsoLeavesAutoMode()
    {
        // Reset means the shipped theme, which is a pinned dark preset. Leaving the mode on auto would make the
        // reset conditional on what Windows happens to be doing.
        var svc = new ThemeService(_dir, () => false);
        svc.FollowWindows();

        svc.ResetToDefault();

        Assert.Equal("dark", svc.CurrentMode);
        Assert.Equal(ThemeService.DefaultPresetId, svc.CurrentPresetId);
    }

    public static TheoryData<string> AllPresetIds()
    {
        var data = new TheoryData<string>();
        foreach (var id in ThemePreset.Defaults.Keys) data.Add(id);
        return data;
    }

    // ---------- a custom theme's colours, and the shade, as the file has them ----------
    // WPF's colour converter reads far more than hex: names, #RGB, scRGB ("sc#…"), and a ContextColor form whose
    // colour-profile address it opens. theme.json is a file a profile import writes as the profile has it, so a custom
    // theme's colours are read as #RRGGBB or #AARRGGBB only, and the shade is held to the slider's ends.

    /// <summary>A custom theme file with the given accent and shade, in the service's own shape.</summary>
    private string CustomFile(string accent, double shade)
    {
        var content = JsonSerializer.Serialize(new
        {
            PresetId = "custom",
            Mode = "custom",
            ShadePosition = shade,
            Accent = accent,
            Background = "#FF070A0F",
            Surface = "#FF0E1218",
            Text = "#FFF1F3F7",
        });
        File.WriteAllText(ThemeFile, content);
        return content;
    }

    /// <summary>WPF reads these and a hex reader does not, so the file is no custom theme SysManager can use.</summary>
    [Theory]
    [InlineData("Red")]
    [InlineData("#F00")]
    [InlineData("sc#1 0 0")]
    public void ACustomThemeFile_WithAColourWrittenAnyOtherWay_OpensOnTheShippedTheme_AndIsSetAside(string accent)
    {
        var content = CustomFile(accent, 0.5);
        var svc = new ThemeService(_dir, windowsPrefersDark: () => true, paintsTheApp: false);

        svc.Initialize();

        Assert.Equal("dark", svc.CurrentMode);
        Assert.Equal(ThemeService.DefaultPresetId, svc.CurrentPresetId);
        svc.SetPreset("deep-ocean");
        Assert.Equal(content, File.ReadAllText(ThemeFile + ".unreadable"));
    }

    /// <summary>
    /// A file refused for its colours leaves nothing of itself behind: the mode, the preset and the shade were taken
    /// from it before the colours were read, so the panel opened on Custom over the shipped colours.
    /// </summary>
    [Theory]
    [InlineData("sc#1")]
    [InlineData("ContextColor x 1")]
    public void ACustomThemeFileThatCannotBeUsed_GivesTheThemeNoModePresetOrShade(string accent)
    {
        CustomFile(accent, 0.9);
        var svc = new ThemeService(_dir, windowsPrefersDark: () => true, paintsTheApp: false);

        svc.Initialize();

        Assert.Equal("dark", svc.CurrentMode);
        Assert.Equal(ThemeService.DefaultPresetId, svc.CurrentPresetId);
        Assert.Equal(ThemeService.DefaultShade, svc.ShadePosition);
    }

    /// <summary>
    /// The slider stops at its ends, and a file did not: a shade past them darkened or lightened every colour to one
    /// end, text included, so the app opened unreadable. Held to the end, the theme stays a theme and is kept.
    /// </summary>
    [Theory]
    [InlineData("deep-ocean", 9.0, 1.0)]
    [InlineData("clean-indigo", -9.0, 0.0)]
    public void AShadePastTheSlider_IsHeldToItsEnd_AndTheTextStaysReadable(string presetId, double stored, double end)
    {
        File.WriteAllText(ThemeFile, JsonSerializer.Serialize(new
        {
            PresetId = presetId,
            Mode = ThemePreset.Defaults[presetId].IsDark ? "dark" : "light",
            ShadePosition = stored,
            Accent = "",
            Background = "",
            Surface = "",
            Text = "",
        }));
        var svc = new ThemeService(_dir, windowsPrefersDark: () => true, paintsTheApp: false);

        svc.Initialize();

        Assert.Equal(end, svc.ShadePosition);
        Assert.True(ContrastRatio(svc.CurrentTheme.TextPrimary, svc.CurrentTheme.Surface) >= 4.5,
            "the text does not read on the surfaces it sits on.");
        svc.SetPreset(presetId);
        Assert.False(File.Exists(ThemeFile + ".unreadable"), "a theme with a shade held to its end was set aside.");
        using var saved = JsonDocument.Parse(File.ReadAllText(ThemeFile));
        Assert.Equal(end, saved.RootElement.GetProperty("ShadePosition").GetDouble());
    }

    /// <summary>
    /// A shade that is not a number is the default one, not a value the next save cannot write: JSON has no NaN, so
    /// every later save threw.
    /// </summary>
    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    public void SetShade_WithAValueThatIsNotANumber_PutsTheDefaultShade_AndTheThemeStillSaves(double position)
    {
        var svc = new ThemeService(_dir, windowsPrefersDark: () => true, paintsTheApp: false);
        svc.SetPreset("deep-ocean");
        svc.SetShade(0.8);

        svc.SetShade(position);
        svc.SetPreset("deep-ocean");

        Assert.Equal(ThemeService.DefaultShade, svc.ShadePosition);
        var reloaded = new ThemeService(_dir, windowsPrefersDark: () => true, paintsTheApp: false);
        reloaded.Initialize();
        Assert.Equal(ThemeService.DefaultShade, reloaded.ShadePosition);
    }

    private static Color Hex(string value) => (Color)ColorConverter.ConvertFromString(value);

    /// <summary>
    /// Mirrors the WCAG formula rather than calling the service's copy, for the reason
    /// <c>ThemeService.OnColor</c> documents: a mistake in that formula has to show up as a failing assertion
    /// instead of being cancelled out by sharing the same bug.
    /// </summary>
    private static double ContrastRatio(Color a, Color b)
    {
        var (la, lb) = (RelativeLuminance(a), RelativeLuminance(b));
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    private static double RelativeLuminance(Color c)
    {
        static double Channel(byte v)
        {
            var s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }

        return (0.2126 * Channel(c.R)) + (0.7152 * Channel(c.G)) + (0.0722 * Channel(c.B));
    }

}
