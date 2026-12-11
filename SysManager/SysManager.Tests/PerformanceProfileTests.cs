// SysManager · PerformanceProfileTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using SysManager.Models;

namespace SysManager.Tests;

/// <summary>
/// Tests for <see cref="PerformanceProfile"/> model.
/// </summary>
public class PerformanceProfileTests
{
    [Fact]
    public void DefaultValues_AreCorrect()
    {
        var p = new PerformanceProfile();
        Assert.Equal("", p.ActivePlanName);
        Assert.Equal("", p.ActivePlanGuid);
        Assert.False(p.VisualEffectsReduced);
        Assert.False(p.GameModeEnabled);
        Assert.False(p.XboxGameBarDisabled);
        Assert.False(p.GpuMaxPerformance);
        Assert.False(p.HasNvidiaGpu);
        Assert.Equal("", p.NvidiaGpuName);
        Assert.False(p.ProcessorMaxState);
        Assert.Equal(0, p.ProcessorMinPercent);
    }

    [Fact]
    public void ProfileSummary_Balanced()
    {
        var p = new PerformanceProfile { ActivePlanGuid = "381b4222-f694-41f0-9685-ff5bb260df2e", ActivePlanName = "Balanced" };
        Assert.Equal("Balanced", p.ProfileSummary);
    }

    [Fact]
    public void ProfileSummary_HighPerformance()
    {
        var p = new PerformanceProfile { ActivePlanGuid = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c", ActivePlanName = "High performance" };
        Assert.Equal("High Performance", p.ProfileSummary);
    }

    [Fact]
    public void ProfileSummary_UltimatePerformance()
    {
        var p = new PerformanceProfile { ActivePlanGuid = "custom-guid", ActivePlanName = "Ultimate Performance" };
        Assert.Equal("Ultimate Performance", p.ProfileSummary);
    }

    [Fact]
    public void ProfileSummary_CustomPlan_ReturnsName()
    {
        var p = new PerformanceProfile { ActivePlanGuid = "custom-guid", ActivePlanName = "My Custom Plan" };
        Assert.Equal("My Custom Plan", p.ProfileSummary);
    }

    // ---------- the plan is identified by GUID, not by its editable name ----------
    // The name check used to run FIRST, so any plan whose name merely contained "ultimate" was
    // reported as Ultimate Performance no matter which scheme was actually active — and the stock
    // Ultimate GUID was never checked at all, so on non-English Windows the real Ultimate plan fell
    // through to its localized name. Both are wrong on the one line the tab uses to tell the user
    // which plan is on.

    /// <summary>
    /// A plan made in Control Panel or with <c>powercfg -duplicatescheme</c> always gets a GUID of its own, so a copy
    /// of Balanced named "Ultimate Battery Saver" reached the name check, which took any "Ultimate" for Ultimate
    /// Performance (#3263). This test used to give it Balanced's GUID, which Windows never does.
    /// </summary>
    [Theory]
    [InlineData("Ultimate Battery Saver")]
    [InlineData("Ultimate Power Plan")]
    public void ProfileSummary_APlanMerelyNamedUltimate_IsNotReportedAsUltimate(string name)
    {
        var p = new PerformanceProfile
        {
            ActivePlanGuid = "5d1c0a3e-6b7f-4c2d-9e8a-0f1b2c3d4e5f",
            ActivePlanName = name,
        };

        Assert.Equal(name, p.ProfileSummary);
    }

    [Fact]
    public void ProfileSummary_TheRealUltimatePlan_IsRecognisedByItsGuid()
    {
        var p = new PerformanceProfile
        {
            ActivePlanGuid = "e9a42b02-d5df-448d-aa00-03f14749eb61",
            ActivePlanName = "Ultimate Performance",
        };

        Assert.Equal("Ultimate Performance", p.ProfileSummary);
    }

    [Theory]
    [InlineData("Ultimative Leistung")]     // de-DE
    [InlineData("Rendimiento máximo")]      // es-ES
    [InlineData("Performances ultimes")]    // fr-FR
    public void ProfileSummary_TheRealUltimatePlan_IsRecognisedOnNonEnglishWindows(string localizedName)
    {
        var p = new PerformanceProfile
        {
            ActivePlanGuid = "e9a42b02-d5df-448d-aa00-03f14749eb61",
            ActivePlanName = localizedName,
        };

        Assert.Equal("Ultimate Performance", p.ProfileSummary);
    }

    [Fact]
    public void ProfileSummary_TheUltimateCopyItMade_IsUltimatePerformance_UnderATranslatedName()
    {
        // A copy carries the name in the display language, so the English name check never caught it (#2717).
        var p = new PerformanceProfile
        {
            ActivePlanGuid = "3ff9831b-6f80-4830-8178-736cd4229e7b",
            ActivePlanName = "Ultimative Leistung",
        };
        var changed = p.RecordPropertyChanges();

        p.IsUltimateCopy = true;

        Assert.Equal("Ultimate Performance", p.ProfileSummary);
        Assert.Contains(nameof(PerformanceProfile.ProfileSummary), changed);
    }

    [Fact]
    public void ProfileSummary_ADuplicatedUltimateScheme_IsStillRecognisedByName()
    {
        // A duplicated scheme gets a fresh random GUID but keeps its name, so the name check still
        // earns its place — as a LAST resort, once every stock GUID has been ruled out.
        var p = new PerformanceProfile
        {
            ActivePlanGuid = "7a91b6c4-1111-2222-3333-444455556666",
            ActivePlanName = "Ultimate Performance - Copy",
        };

        Assert.Equal("Ultimate Performance", p.ProfileSummary);
    }

    [Fact]
    public void PropertyChange_Notifies()
    {
        var p = new PerformanceProfile();
        var changed = p.RecordPropertyChanges();

        p.ActivePlanName = "Test";
        p.VisualEffectsReduced = true;
        p.GameModeEnabled = true;
        p.XboxGameBarOn = false;
        p.XboxGameDvrOn = false;
        p.GpuMaxPerformance = true;
        p.HasNvidiaGpu = true;
        p.ProcessorMaxState = true;
        p.ProcessorMinPercent = 100;

        Assert.Contains("ActivePlanName", changed);
        Assert.Contains("VisualEffectsReduced", changed);
        Assert.Contains("GameModeEnabled", changed);
        Assert.Contains("XboxGameBarOn", changed);
        Assert.Contains("XboxGameDvrOn", changed);
        Assert.Contains("XboxGameBarDisabled", changed);
        Assert.Contains("XboxGameBarPartlyOn", changed);
        Assert.Contains("GpuMaxPerformance", changed);
        Assert.Contains("HasNvidiaGpu", changed);
        Assert.Contains("ProcessorMaxState", changed);
        Assert.Contains("ProcessorMinPercent", changed);
    }

    // The overlay and per-game recording are two values. Read as one that was off when either was, a half-on Game Bar
    // read as disabled (#2836).
    [Theory]
    [InlineData(true, true, false, false)]
    [InlineData(false, false, true, false)]
    [InlineData(true, false, false, true)]
    [InlineData(false, true, false, true)]
    public void TheXboxGameBar_IsDisabledOnlyWhenBothValuesAreOff(bool bar, bool dvr, bool disabled, bool partlyOn)
    {
        var p = new PerformanceProfile { XboxGameBarOn = bar, XboxGameDvrOn = dvr };

        Assert.Equal((disabled, partlyOn), (p.XboxGameBarDisabled, p.XboxGameBarPartlyOn));
    }

    // ---------- Current State says each setting in words (#2786) ----------
    // The card bound the raw values into fixed prefixes: "Reduced: True", "Enabled: False", and for a Game Bar that is
    // on, "Disabled: False".

    [Theory]
    [InlineData(true, "Reduced")]
    [InlineData(false, "Normal")]
    public void VisualEffects_AreSaidAsReducedOrNormal(bool reduced, string said) =>
        Assert.Equal(said, new PerformanceProfile { VisualEffectsReduced = reduced }.VisualEffectsDisplay);

    [Theory]
    [InlineData(true, "On")]
    [InlineData(false, "Off")]
    public void GameMode_IsSaidAsOnOrOff(bool enabled, string said) =>
        Assert.Equal(said, new PerformanceProfile { GameModeEnabled = enabled }.GameModeDisplay);

    [Theory]
    [InlineData(true, true, "On", "On")]
    [InlineData(false, false, "Off", "Off")]
    [InlineData(true, false, "Partly on", "Partly on: the overlay is on, game recording is off")]
    [InlineData(false, true, "Partly on", "Partly on: game recording is on, the overlay is off")]
    public void TheXboxGameBar_SaysWhichPartIsOn(bool overlay, bool recording, string state, string said)
    {
        var p = new PerformanceProfile { XboxGameBarOn = overlay, XboxGameDvrOn = recording };

        Assert.Equal((state, said), (p.XboxGameBarState, p.XboxGameBarDisplay));
    }

    [Theory]
    [InlineData(true, true, "On")]
    [InlineData(true, false, "Off")]
    [InlineData(false, true, "No NVIDIA GPU detected")]
    [InlineData(false, false, "No NVIDIA GPU detected")]
    public void TheGpuSetting_IsOnOrOff_OnlyWithAnNvidiaCard(bool nvidia, bool maximum, string said) =>
        Assert.Equal(said,
            new PerformanceProfile { HasNvidiaGpu = nvidia, GpuMaxPerformance = maximum }.GpuMaxPerformanceDisplay);

    [Fact]
    public void EachSettingsWords_ChangeWithIt()
    {
        var p = new PerformanceProfile();
        var changed = p.RecordPropertyChanges();

        p.VisualEffectsReduced = true;
        p.GameModeEnabled = true;
        p.XboxGameBarOn = false;
        p.XboxGameDvrOn = false;
        p.HasNvidiaGpu = true;
        p.GpuMaxPerformance = true;

        Assert.Equal(1, changed.Count(n => n == nameof(PerformanceProfile.VisualEffectsDisplay)));
        Assert.Equal(1, changed.Count(n => n == nameof(PerformanceProfile.GameModeDisplay)));
        Assert.Equal(2, changed.Count(n => n == nameof(PerformanceProfile.XboxGameBarState)));
        Assert.Equal(2, changed.Count(n => n == nameof(PerformanceProfile.XboxGameBarDisplay)));
        Assert.Equal(2, changed.Count(n => n == nameof(PerformanceProfile.GpuMaxPerformanceDisplay)));
        Assert.Equal(("Reduced", "On", "Off", "On"),
            (p.VisualEffectsDisplay, p.GameModeDisplay, p.XboxGameBarDisplay, p.GpuMaxPerformanceDisplay));
    }
}
