// SysManager · EnvironmentVariableServiceTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Win32;
using SysManager.Models;
using SysManager.Services;

namespace SysManager.Tests;

/// <summary>
/// Tests for <see cref="EnvironmentVariableService"/>. The pure helpers (name validation,
/// PATH split/join/dedup), bounded file parsing, and redirected-registry backup/restore
/// behavior are exercised deterministically. Tests that need real environment integration
/// use unique HKCU values and never touch the production Machine hive.
/// </summary>
public class EnvironmentVariableServiceTests
{
    // ---------- ValidateName ----------

    [Theory]
    [InlineData("PATH")]
    [InlineData("JAVA_HOME")]
    [InlineData("_underscore")]
    [InlineData("My.Var")]
    [InlineData("Var-1")]
    public void ValidateName_AcceptsValidNames(string name)
        => Assert.Equal(name, EnvironmentVariableService.ValidateName(name));

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("has space")]
    [InlineData("has=equals")]
    [InlineData("1startsWithDigit")]
    [InlineData("=hiddenDriveVar")]
    [InlineData("semi;colon")]
    [InlineData("per%cent")]
    public void ValidateName_RejectsInvalidNames(string name)
        => Assert.Throws<ArgumentException>(() => EnvironmentVariableService.ValidateName(name));

    /// <summary>A name typed with a space around it is taken without it, as the hosts entries are (#3352).</summary>
    [Fact]
    public void ValidateName_TakesANameWithoutTheSpacesAroundIt()
        => Assert.Equal("JAVA_HOME", EnvironmentVariableService.ValidateName("  JAVA_HOME "));

    /// <summary>A refusal reaches the status line as a sentence, without .NET's " (Parameter 'name')" (#3352).</summary>
    [Theory]
    [InlineData("")]
    [InlineData("has space")]
    public void ValidateName_ARefusal_IsAPlainSentence(string name)
    {
        var refused = Assert.Throws<ArgumentException>(() => EnvironmentVariableService.ValidateName(name));
        Assert.DoesNotContain("(Parameter", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateName_RejectsOverlongName()
        => Assert.Throws<ArgumentException>(() => EnvironmentVariableService.ValidateName(new string('A', 256)));

    // ---------- ChooseKind (REG_EXPAND_SZ preservation) ----------

    [Fact]
    public void ChooseKind_PreservesExistingExpandString()
    {
        // The core regression: an existing PATH stored as REG_EXPAND_SZ must STAY expandable
        // even when its new value no longer literally contains a '%' at edit time, so its
        // %VAR% tokens keep expanding system-wide.
        Assert.Equal(RegistryValueKind.ExpandString,
            EnvironmentVariableService.ChooseKind(RegistryValueKind.ExpandString, @"C:\Tools;C:\Bin"));
    }

    [Fact]
    public void ChooseKind_PromotesAnExistingStringThatNowHoldsAToken()
    {
        // Windows expands %SystemRoot% only in REG_EXPAND_SZ. Kept as REG_SZ, the edit was saved as literal text, so
        // a PATH entry such as %SystemRoot%\x pointed at a folder that does not exist.
        Assert.Equal(RegistryValueKind.ExpandString,
            EnvironmentVariableService.ChooseKind(RegistryValueKind.String, @"%SystemRoot%\x"));
    }

    [Theory]
    [InlineData("50%")]
    [InlineData("a%20b")]
    [InlineData("100% sure")]
    [InlineData("plain")]
    public void ChooseKind_KeepsAnExistingStringWithNoToken(string value)
        => Assert.Equal(RegistryValueKind.String, EnvironmentVariableService.ChooseKind(RegistryValueKind.String, value));

    [Fact]
    public void ChooseKind_UnsupportedExistingKindFallsBackToStringKind()
    {
        Assert.Equal(
            RegistryValueKind.String,
            EnvironmentVariableService.ChooseKind(RegistryValueKind.DWord, "plain"));
        Assert.Equal(
            RegistryValueKind.ExpandString,
            EnvironmentVariableService.ChooseKind(RegistryValueKind.MultiString, "%SystemRoot%"));
    }

    [Theory]
    [InlineData(@"%SystemRoot%\System32", true)]   // new value with a token → expandable
    [InlineData(@"C:\Plain\Path", false)]          // new value without a token → plain
    public void ChooseKind_NewVariable_UsesExpandStringWhenTokenPresent(string value, bool expectExpand)
    {
        var expected = expectExpand ? RegistryValueKind.ExpandString : RegistryValueKind.String;
        Assert.Equal(expected, EnvironmentVariableService.ChooseKind(null, value));
    }

    // ---------- SplitPath / JoinPath ----------

    [Fact]
    public void SplitPath_TrimsAndDropsEmptySegments()
    {
        var result = EnvironmentVariableService.SplitPath(@"C:\a ; ;C:\b;");
        Assert.Equal([@"C:\a", @"C:\b"], result);
    }

    [Fact]
    public void SplitPath_NullOrEmpty_ReturnsEmpty()
    {
        Assert.Empty(EnvironmentVariableService.SplitPath(null));
        Assert.Empty(EnvironmentVariableService.SplitPath(""));
    }

    [Fact]
    public void JoinPath_JoinsWithSemicolons_AndDropsBlanks()
    {
        var result = EnvironmentVariableService.JoinPath([@"C:\a", "  ", @"C:\b"]);
        Assert.Equal(@"C:\a;C:\b", result);
    }

    [Fact]
    public void SplitThenJoin_RoundTrips()
    {
        const string path = @"C:\Windows;C:\Windows\System32;C:\Tools";
        Assert.Equal(path, EnvironmentVariableService.JoinPath(EnvironmentVariableService.SplitPath(path)));
    }

    // ---------- Deduplicate ----------

    [Fact]
    public void Deduplicate_RemovesCaseInsensitiveDuplicates_KeepsFirst()
    {
        var result = EnvironmentVariableService.Deduplicate([@"C:\A", @"c:\a", @"C:\B"]);
        Assert.Equal([@"C:\A", @"C:\B"], result);
    }

    [Fact]
    public void Deduplicate_IgnoresTrailingSlashDifference()
    {
        var result = EnvironmentVariableService.Deduplicate([@"C:\A\", @"C:\A", @"C:\A\\"]);
        Assert.Single(result);
        Assert.Equal(@"C:\A\", result[0]);
    }

    /// <summary>
    /// The root of a drive and the bare drive are two entries: <c>C:\</c> is the root, and <c>C:</c> the current folder on
    /// drive C. Both were keyed <c>C:</c>, so Remove duplicates took one out of PATH (#3674).
    /// </summary>
    [Fact]
    public void Deduplicate_KeepsADrivesRoot_AndTheBareDrive()
    {
        Assert.Equal([@"C:\", "C:", @"d:\"], EnvironmentVariableService.Deduplicate([@"C:\", "C:", @"d:\", @"D:\\", "c:"]));
    }

    [Fact]
    public void Deduplicate_MergesAFolder_WithItselfAndATrailingSeparator()
    {
        Assert.Equal([@"C:\Tools"], EnvironmentVariableService.Deduplicate([@"C:\Tools", @"C:\Tools\", @"c:\tools\\"]));
    }

    [Fact]
    public void Deduplicate_ComparesTheFolderItIsToldEachEntryNames()
    {
        var result = EnvironmentVariableService.Deduplicate(["\"C:\\Tools\"", @"C:\Tools"], entry => entry.Trim('"'));

        Assert.Equal(["\"C:\\Tools\""], result);
    }

    [Fact]
    public void Deduplicate_NoDuplicates_PreservesAll()
    {
        var input = new[] { @"C:\A", @"C:\B", @"C:\C" };
        Assert.Equal(input, EnvironmentVariableService.Deduplicate(input));
    }

    // ---------- Backup / restore ----------

    [Fact]
    public void HasBackup_FalseBeforeEnsure_TrueAfter()
    {
        using var env = new RedirectedEnvironment();

        Assert.False(env.Service.HasBackup);
        env.Service.EnsureBackup(includeUser: true, includeMachine: false);

        Assert.True(env.Service.HasBackup);
        Assert.True(env.HasUserRegistryBackup());
        Assert.False(File.Exists(env.Service.BackupPath));
    }

    [Fact]
    public void EnsureBackup_DoesNotOverwriteExistingBackup()
    {
        using var env = new RedirectedEnvironment();
        env.SetUser("SAFE_USER", "original");
        env.Service.EnsureBackup(includeUser: true, includeMachine: false);
        var originalSnapshot = env.GetUserBackupRaw();

        env.SetUser("SAFE_USER", "changed");
        env.Service.EnsureBackup(includeUser: true, includeMachine: false);

        Assert.Equal(originalSnapshot, env.GetUserBackupRaw());
        Assert.Equal("original", env.Service.ReadBackup()!.User["SAFE_USER"]);
    }

    [Fact]
    public void EnsureBackup_ParameterlessPreservesBothScopeContract()
    {
        using var env = new RedirectedEnvironment();
        env.SetUser("SAFE_USER", "user");
        env.SetMachine("SAFE_MACHINE", "machine");

        env.Service.EnsureBackup();

        Assert.True(env.Service.HasUserBackup);
        Assert.True(env.Service.HasMachineBackup);
    }

    [Fact]
    public void ReadBackup_NoBackup_ReturnsNull()
    {
        using var env = new RedirectedEnvironment();

        Assert.Null(env.Service.ReadBackup());
    }

    [Fact]
    public void ReadBackup_CorruptFile_ReturnsNull()
    {
        using var env = new RedirectedEnvironment();
        env.WriteLegacyUserBackup("{ this is not valid json ");

        Assert.Null(env.Service.ReadBackup());
    }

    [Fact]
    public void ACopyThatCannotBeReadJustNow_IsRefused_ButNotCalledDamaged()
    {
        // Held open by another program it is fine: every restore still refuses it, and says why apart from damage.
        using var env = new RedirectedEnvironment();
        env.SetUser("SAFE_USER", "changed");
        env.WriteLegacyUserBackup("""{"User":{"SAFE_USER":"original"}}""");

        using (File.Open(env.Service.BackupPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Throws<EnvironmentVariableService.BackupUnreadableException>(() => env.Service.PreviewRestore());
            var result = env.Service.RestoreFromBackup();
            Assert.True(result.InvalidBackup);
            Assert.True(result.UnreadableBackup);
        }

        Assert.Equal("changed", env.GetUser("SAFE_USER"));
        env.WriteLegacyUserBackup("{ this is not valid json ");
        Assert.Throws<InvalidDataException>(() => env.Service.PreviewRestore());
        Assert.False(env.Service.RestoreFromBackup().UnreadableBackup);
    }

    [Fact]
    public void TheSafetyCopyBeforeAChange_OverOneThatCannotBeReadJustNow_IsRefused_ButNotCalledDamaged()
    {
        // Apply takes its safety copy here first. One that is held open is not damaged, and the refusal says which.
        using var env = new RedirectedEnvironment();
        env.WriteLegacyUserBackup("""{"User":{"SAFE_USER":"original"}}""");
        var before = File.ReadAllBytes(env.Service.BackupPath);

        using (File.Open(env.Service.BackupPath, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            Assert.Throws<EnvironmentVariableService.BackupUnreadableException>(
                () => env.Service.EnsureBackup(includeUser: true, includeMachine: false));
        }

        Assert.Equal(before, File.ReadAllBytes(env.Service.BackupPath));
        Assert.Null(env.GetUserBackupRaw());
    }

    [Theory]
    [InlineData("User registry", "IO")]
    [InlineData("User registry", "security")]
    [InlineData("User registry", "access")]
    [InlineData("legacy file", "IO")]
    [InlineData("legacy file", "security")]
    [InlineData("legacy file", "access")]
    [InlineData("Machine registry", "IO")]
    [InlineData("Machine registry", "security")]
    [InlineData("Machine registry", "access")]
    public void ASafetyCopyWhoseReadFails_IsRefusedAsUnreadable_ButNotCalledDamaged(string copy, string failure)
    {
        // Each of the three safety copies is read inside the same three catches, an IO, a security and an access
        // failure, and each makes the copy one that could not be read just now rather than a damaged one. Holding the
        // legacy file open is the only one of those nine a test can cause for real, so here the read itself fails,
        // through the service's seam (#2618), and every restore and every safety copy before a change refuses.
        using var env = new RedirectedEnvironment();
        env.SetUser("SAFE_USER", "changed");
        Exception refusal = failure switch
        {
            "IO" => new IOException("The device is not ready."),
            "security" => new System.Security.SecurityException("Requested registry access is not allowed."),
            _ => new UnauthorizedAccessException("Access to the path is denied."),
        };
        switch (copy)
        {
            case "User registry":
                env.WriteUserRegistryBackup("""{"User":{"SAFE_USER":"original"}}""");
                break;
            case "legacy file":
                env.WriteLegacyUserBackup("""{"User":{"SAFE_USER":"original"}}""");
                break;
            default:
                env.WriteMachineBackup("""{"Machine":{"SAFE_MACHINE":"original"}}""", RegistryValueKind.String);
                break;
        }

        var service = new EnvironmentVariableService(
            env.BackupDirectory,
            env.UserRoot,
            env.MachineRoot,
            openBackupKey: (root, path) =>
                (copy == "User registry" && root == env.UserRoot)
                || (copy == "Machine registry" && root == env.MachineRoot)
                    ? throw refusal
                    : root.OpenSubKey(path),
            openBackupFile: path => copy == "legacy file" ? throw refusal : File.OpenRead(path));

        Assert.Throws<EnvironmentVariableService.BackupUnreadableException>(() => service.PreviewRestore());
        Assert.Throws<EnvironmentVariableService.BackupUnreadableException>(
            () => service.EnsureBackup(includeUser: true, includeMachine: true));
        var result = service.RestoreFromBackup();
        Assert.True(result.InvalidBackup);
        Assert.True(result.UnreadableBackup);
        Assert.Equal("changed", env.GetUser("SAFE_USER"));
    }

    [Fact]
    public void SetVariable_PreservesExpandSz_AndReadsRawTokens_EndToEnd()
    {
        // End-to-end regression for the REG_EXPAND_SZ flattening bug: write an expandable
        // value to a User variable, then confirm via the service that the value
        // KIND stayed REG_EXPAND_SZ and the RAW %VAR% token round-tripped (not expanded).
        // Over a redirected root: it used to write the real HKCU\Environment and count on a finally (#2740).
        using var env = new RedirectedEnvironment();
        const string name = "SM_TEST_EXPAND";
        const string rawValue = @"%SystemRoot%\System32;C:\SmTest";

        Assert.True(env.Service.SetVariable(name, rawValue, EnvVarScope.User));

        using (var key = env.UserRoot.OpenSubKey(EnvironmentVariableService.UserEnvPath))
        {
            Assert.NotNull(key);
            Assert.Equal(RegistryValueKind.ExpandString, key!.GetValueKind(name));
        }

        var roundTripped = env.Service.Read(EnvVarScope.User).Single(v => v.Name == name);
        Assert.Equal(rawValue, roundTripped.Value);   // %SystemRoot% preserved, not expanded
        Assert.True(roundTripped.IsExpandable);
    }

    [Fact]
    public void Read_UserScope_ReturnsSortedNonEmpty()
    {
        // The User environment always contains at least TEMP/Path on a real Windows box,
        // but we only assert structural invariants so the test is robust on CI runners.
        var svc = new EnvironmentVariableService();
        var vars = svc.Read(EnvVarScope.User);
        Assert.All(vars, v => Assert.Equal(EnvVarScope.User, v.Scope));
        Assert.All(vars, v => Assert.False(string.IsNullOrEmpty(v.Name)));
        // sorted, case-insensitive
        var names = vars.Select(v => v.Name).ToList();
        Assert.Equal(names.OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList(), names);
    }

    // ── TryValidateName, non-throwing restore, kind fidelity (#1397) ──

    [Theory]
    [InlineData("PATH", true)]
    [InlineData("JAVA_HOME", true)]
    [InlineData("_underscore", true)]
    [InlineData("My.Var", true)]
    [InlineData("Var-1", true)]
    [InlineData("foo(1)", true)]
    public void TryValidateName_AcceptsConformingNames(string name, bool expected)
    {
        var result = EnvironmentVariableService.TryValidateName(name, out var validated);
        Assert.Equal(expected, result);
        if (expected) Assert.Equal(name.Trim(), validated);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("=C:")]
    [InlineData("1startsWithDigit")]
    [InlineData("has space")]
    [InlineData("special#char")]
    [InlineData("has@at")]
    [InlineData("plus+sign")]
    [InlineData("with!bang")]
    public void TryValidateName_RejectsNonConforming_ReturnsFalse(string name)
    {
        var result = EnvironmentVariableService.TryValidateName(name, out var validated);
        Assert.False(result);
        Assert.Equal("", validated);
    }

    [Fact]
    public void TryValidateName_RejectsOverlongName()
    {
        var longName = new string('A', 256);
        Assert.False(EnvironmentVariableService.TryValidateName(longName, out _));
    }

    [Fact]
    public void SetVariable_ReturnsFalse_ForInvalidName_DoesNotThrow()
    {
        // Over a redirected root: on the real HKCU\Environment, a regression in TryValidateName would have left
        // these three names there for good (#2740).
        using var env = new RedirectedEnvironment();

        Assert.False(env.Service.SetVariable("HAS SPACE", "somevalue", EnvVarScope.User));
        Assert.False(env.Service.SetVariable("=C:", "somepath", EnvVarScope.User));
        Assert.False(env.Service.SetVariable("1DIGIT_START", "x", EnvVarScope.User));

        using var key = env.UserRoot.OpenSubKey(EnvironmentVariableService.UserEnvPath);
        Assert.Empty(key!.GetValueNames());
    }

    [Fact]
    public void EnvBackup_WithKinds_RoundTrips()
    {
        var backup = new EnvironmentVariableService.EnvBackup(
            User: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["PATH"] = "%SystemRoot%\\system32",
                ["TEMP"] = "C:\\Temp"
            },
            Machine: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["ComSpec"] = "cmd.exe"
            },
            UserKinds: new Dictionary<string, RegistryValueKind>(StringComparer.OrdinalIgnoreCase)
            {
                ["PATH"] = RegistryValueKind.ExpandString,
                ["TEMP"] = RegistryValueKind.String
            },
            MachineKinds: new Dictionary<string, RegistryValueKind>(StringComparer.OrdinalIgnoreCase)
            {
                ["ComSpec"] = RegistryValueKind.String
            });

        var json = JsonSerializer.Serialize(backup);
        var restored = JsonSerializer.Deserialize<EnvironmentVariableService.EnvBackup>(json);

        Assert.NotNull(restored);
        Assert.Equal(2, restored!.User.Count);
        Assert.Equal("%SystemRoot%\\system32", restored.User["PATH"]);
        Assert.NotNull(restored.UserKinds);
        Assert.Equal(RegistryValueKind.ExpandString, restored.UserKinds!["PATH"]);
        Assert.Equal(RegistryValueKind.String, restored.UserKinds["TEMP"]);
        Assert.NotNull(restored.MachineKinds);
        Assert.Equal(RegistryValueKind.String, restored.MachineKinds!["ComSpec"]);
    }

    [Fact]
    public void EnvBackup_OldFormat_DeserializesWithNullKinds()
    {
        var oldJson = """
        {
            "User": { "PATH": "C:\\Windows" },
            "Machine": { "TEMP": "C:\\Temp" }
        }
        """;

        var restored = JsonSerializer.Deserialize<EnvironmentVariableService.EnvBackup>(oldJson);

        Assert.NotNull(restored);
        Assert.Single(restored!.User);
        Assert.Equal("C:\\Windows", restored.User["PATH"]);
        Assert.Single(restored.Machine);
        Assert.Null(restored.UserKinds);
        Assert.Null(restored.MachineKinds);
    }

    [Fact]
    public void SetVariable_WithExplicitKind_WritesCorrectKind()
    {
        using var env = new RedirectedEnvironment();
        const string name = "SM_TEST_KIND";

        Assert.True(env.Service.SetVariable(name, "plain_no_percent", EnvVarScope.User, RegistryValueKind.ExpandString));

        using var key = env.UserRoot.OpenSubKey(EnvironmentVariableService.UserEnvPath);
        Assert.NotNull(key);
        Assert.Equal(RegistryValueKind.ExpandString, key!.GetValueKind(name));
    }

    // ---------- Backup trust boundary ----------

    [Fact]
    public void ReadBackup_NullUserSection_ReturnsNull()
    {
        using var env = new RedirectedEnvironment();
        env.WriteUserBackup("""{"User":null}""");

        Assert.Null(env.Service.ReadBackup());
    }

    [Fact]
    public void ReadBackup_MissingUserSection_ReturnsNull()
    {
        using var env = new RedirectedEnvironment();
        env.WriteUserBackup("""{"Machine":{}}""");

        Assert.Null(env.Service.ReadBackup());
    }

    [Fact]
    public void ReadBackup_WrongUserType_ReturnsNull()
    {
        using var env = new RedirectedEnvironment();
        env.WriteUserBackup("""{"User":[]}""");

        Assert.Null(env.Service.ReadBackup());
    }

    [Fact]
    public void ReadBackup_WindowsPermittedNonUiName_IsAccepted()
    {
        using var env = new RedirectedEnvironment();
        env.WriteUserBackup("""{"User":{"BAD NAME":"value"}}""");

        var backup = env.Service.ReadBackup();

        Assert.NotNull(backup);
        Assert.Equal("value", backup!.User["BAD NAME"]);
    }

    [Fact]
    public void ReadBackup_EmbeddedNullName_ReturnsNull()
    {
        using var env = new RedirectedEnvironment();
        env.WriteUserBackup("""{"User":{"BAD\u0000NAME":"value"}}""");

        Assert.Null(env.Service.ReadBackup());
    }

    [Fact]
    public void ReadBackup_NullValue_ReturnsNull()
    {
        using var env = new RedirectedEnvironment();
        env.WriteUserBackup("""{"User":{"SAFE":null}}""");

        Assert.Null(env.Service.ReadBackup());
    }

    [Fact]
    public void ReadBackup_OversizedValue_ReturnsNull()
    {
        using var env = new RedirectedEnvironment();
        var json = JsonSerializer.Serialize(new
        {
            User = new Dictionary<string, string>
            {
                ["SAFE"] = new string('x', EnvironmentVariableService.MaxVariableValueLength + 1)
            }
        });
        env.WriteUserBackup(json);

        Assert.Null(env.Service.ReadBackup());
    }

    [Fact]
    public void ReadBackup_OversizedFile_ReturnsNull()
    {
        using var env = new RedirectedEnvironment();
        env.WriteUserBackup(new string('x', EnvironmentVariableService.MaxBackupFileBytes + 1));

        Assert.Null(env.Service.ReadBackup());
    }

    [Fact]
    public void ReadBackup_TooManyVariables_ReturnsNull()
    {
        using var env = new RedirectedEnvironment();
        var values = Enumerable.Range(0, EnvironmentVariableService.MaxVariableCount + 1)
            .ToDictionary(i => $"VAR_{i}", _ => "value");
        env.WriteUserBackup(JsonSerializer.Serialize(new { User = values }));

        Assert.Null(env.Service.ReadBackup());
    }

    [Fact]
    public void ReadBackup_UnsupportedRegistryKind_ReturnsNull()
    {
        using var env = new RedirectedEnvironment();
        env.WriteUserBackup(
            """
            {
              "User": { "SAFE": "value" },
              "UserKinds": { "SAFE": 4 }
            }
            """);

        Assert.Null(env.Service.ReadBackup());
    }

    [Fact]
    public void ReadBackup_LegacyNullMachineSection_IsIgnored()
    {
        using var env = new RedirectedEnvironment();
        env.WriteUserBackup(
            """
            {
              "User": { "SAFE": "value" },
              "Machine": null
            }
            """);

        var backup = env.Service.ReadBackup();

        Assert.NotNull(backup);
        Assert.Equal("value", backup!.User["SAFE"]);
    }

    [Fact]
    public void HasMachineBackup_EmptySection_ReturnsFalse()
    {
        using var env = new RedirectedEnvironment();
        env.WriteMachineBackup("""{"Machine":{}}""", RegistryValueKind.String);

        Assert.False(env.Service.HasMachineBackup);
    }

    [Fact]
    public void HasMachineBackup_NullSection_ReturnsFalse()
    {
        using var env = new RedirectedEnvironment();
        env.WriteMachineBackup("""{"Machine":null}""", RegistryValueKind.String);

        Assert.False(env.Service.HasMachineBackup);
    }

    [Fact]
    public void HasMachineBackup_WrongSectionType_ReturnsFalse()
    {
        using var env = new RedirectedEnvironment();
        env.WriteMachineBackup("""{"Machine":[]}""", RegistryValueKind.String);

        Assert.False(env.Service.HasMachineBackup);
    }

    [Fact]
    public void HasMachineBackup_WrongRegistryType_ReturnsFalse()
    {
        using var env = new RedirectedEnvironment();
        env.WriteMachineBackup(1, RegistryValueKind.DWord);

        Assert.False(env.Service.HasMachineBackup);
    }

    [Fact]
    public void HasMachineBackup_OversizedValue_ReturnsFalse()
    {
        using var env = new RedirectedEnvironment();
        var json = JsonSerializer.Serialize(new
        {
            Machine = new Dictionary<string, string>
            {
                ["SAFE"] = new string('x', EnvironmentVariableService.MaxVariableValueLength + 1)
            }
        });
        env.WriteMachineBackup(json, RegistryValueKind.String);

        Assert.False(env.Service.HasMachineBackup);
    }

    [Fact]
    public void HasMachineBackup_UnsupportedRegistryKind_ReturnsFalse()
    {
        using var env = new RedirectedEnvironment();
        env.WriteMachineBackup(
            """
            {
              "Machine": { "SAFE": "value" },
              "MachineKinds": { "SAFE": 4 }
            }
            """,
            RegistryValueKind.String);

        Assert.False(env.Service.HasMachineBackup);
    }

    [Fact]
    public void RestoreFromBackup_LegacyMachineSectionCannotChangeMachineScope()
    {
        using var env = new RedirectedEnvironment();
        env.SetUser("SAFE_USER", "current");
        env.SetMachine("SAFE_MACHINE", "current");
        env.WriteUserBackup(
            """
            {
              "User": { "SAFE_USER": "user-backup" },
              "Machine": {
                "SAFE_MACHINE": "attacker-value",
                "ATTACKER_MACHINE": "owned"
              }
            }
            """);

        var result = env.Service.RestoreFromBackup();

        Assert.True(result.HadBackup);
        Assert.Equal("user-backup", env.GetUser("SAFE_USER"));
        Assert.Equal("current", env.GetMachine("SAFE_MACHINE"));
        Assert.Null(env.GetMachine("ATTACKER_MACHINE"));
    }

    [Fact]
    public void EnsureBackup_UserSnapshotDoesNotPreventLaterMachineSnapshot()
    {
        using var env = new RedirectedEnvironment();
        env.SetMachine("SAFE_MACHINE", "original");

        env.Service.EnsureBackup(includeUser: true, includeMachine: false);
        Assert.False(env.Service.HasMachineBackup);

        env.Service.EnsureBackup(includeUser: true, includeMachine: true);
        Assert.True(env.Service.HasMachineBackup);
    }

    /// <summary>
    /// Windows writes the processor values from the hardware at every start, so a copy that held them offered to put
    /// back old ones after a processor or virtual machine change, and the restore wrote them (#3314).
    /// </summary>
    [Fact]
    public void TheProcessorValuesWindowsWrites_AreLeftOutOfANewCopy_AndNeverPutBack()
    {
        using var env = new RedirectedEnvironment();
        env.SetMachine("SAFE_MACHINE", "original");
        env.SetMachine("NUMBER_OF_PROCESSORS", "8");
        env.Service.EnsureBackup(includeUser: false, includeMachine: true);
        env.SetMachine("NUMBER_OF_PROCESSORS", "16");

        Assert.DoesNotContain("NUMBER_OF_PROCESSORS", Assert.IsType<string>(env.GetMachineBackupRaw()),
            StringComparison.OrdinalIgnoreCase);
        Assert.Empty(env.Service.PreviewRestore()!.Differences);
        var result = env.Service.RestoreFromBackup();

        Assert.Equal((0, 0, 0), (result.Restored, result.Removed, result.Failed));
        Assert.Equal("16", env.GetMachine("NUMBER_OF_PROCESSORS"));
    }

    /// <summary>
    /// A copy made before holds the processor values: they are left out on both sides, so the copy's old ones are not
    /// put back and a value Windows added since is not removed (#3314).
    /// </summary>
    [Fact]
    public void ACopyThatHoldsTheProcessorValues_IsComparedWithoutThem()
    {
        using var env = new RedirectedEnvironment();
        env.WriteMachineBackup("""{"Machine":{"SAFE_MACHINE":"original","NUMBER_OF_PROCESSORS":"8"}}""",
            RegistryValueKind.String);
        env.SetMachine("SAFE_MACHINE", "original");
        env.SetMachine("NUMBER_OF_PROCESSORS", "16");
        env.SetMachine("PROCESSOR_LEVEL", "6");

        Assert.Empty(env.Service.PreviewRestore()!.Differences);
        var result = env.Service.RestoreFromBackup();

        Assert.Equal((0, 0, 0), (result.Restored, result.Removed, result.Failed));
        Assert.Equal("16", env.GetMachine("NUMBER_OF_PROCESSORS"));
        Assert.Equal("6", env.GetMachine("PROCESSOR_LEVEL"));
    }

    [Fact]
    public void RestoreFromBackup_UsesProtectedMachineSnapshotAndDoesNotOverwriteIt()
    {
        using var env = new RedirectedEnvironment();
        env.SetMachine("SAFE_MACHINE", "original");
        env.Service.EnsureBackup(includeUser: true, includeMachine: true);
        Assert.True(env.Service.HasMachineBackup);
        Assert.DoesNotContain("\"Machine\"", Assert.IsType<string>(env.GetUserBackupRaw()));
        Assert.False(File.Exists(env.Service.BackupPath));

        env.SetMachine("SAFE_MACHINE", "changed");
        env.Service.EnsureBackup(includeUser: true, includeMachine: true);
        env.WriteUserBackup(
            """
            {
              "User": {},
              "Machine": { "SAFE_MACHINE": "attacker-value" }
            }
            """);

        var result = env.Service.RestoreFromBackup();

        Assert.True(result.HadBackup);
        Assert.Equal("original", env.GetMachine("SAFE_MACHINE"));
    }

    [Fact]
    public void RestoreFromBackup_AggregatesCountsAcrossUserAndMachineScopes()
    {
        using var env = new RedirectedEnvironment();
        env.SetUser("SAFE_USER", "original-user");
        env.SetMachine("SAFE_MACHINE", "original-machine");
        env.Service.EnsureBackup(includeUser: true, includeMachine: true);

        env.SetUser("SAFE_USER", "changed-user");
        env.SetUser("ADDED_USER", "added-user");
        env.SetMachine("SAFE_MACHINE", "changed-machine");
        env.SetMachine("ADDED_MACHINE", "added-machine");

        var result = env.Service.RestoreFromBackup();

        Assert.True(result.HadBackup);
        Assert.False(result.InvalidBackup);
        Assert.Equal(2, result.Restored);
        Assert.Equal(2, result.Removed);
        Assert.Equal(0, result.Failed);
        Assert.Equal("original-user", env.GetUser("SAFE_USER"));
        Assert.Null(env.GetUser("ADDED_USER"));
        Assert.Equal("original-machine", env.GetMachine("SAFE_MACHINE"));
        Assert.Null(env.GetMachine("ADDED_MACHINE"));
    }

    /// <summary>
    /// A name the restore cannot write, such as one with a space, is left as it is and named, not counted as a failure
    /// (#2775). The preview leaves such names out; the restore wrote and deleted them anyway and counted each refusal
    /// as one that "needs administrator rights", elevated or not.
    /// </summary>
    [Fact]
    public void RestoreFromBackup_LeavesANameItCannotWriteAlone_AndCountsNoFailure()
    {
        using var env = new RedirectedEnvironment();
        env.SetUser("MY VAR", "changed");
        env.SetUser("ADDED VAR", "added since");
        env.SetUser("SAFE_USER", "changed");
        env.WriteUserBackup("""{"User":{"MY VAR":"original","SAFE_USER":"original"}}""");

        var result = env.Service.RestoreFromBackup();

        Assert.Equal((1, 0, 0), (result.Restored, result.Removed, result.Failed));
        Assert.Equal(["ADDED VAR", "MY VAR"], result.Skipped);
        Assert.Equal("changed", env.GetUser("MY VAR"));
        Assert.Equal("added since", env.GetUser("ADDED VAR"));
        Assert.Equal("original", env.GetUser("SAFE_USER"));
    }

    /// <summary>
    /// A restore writes what differs from the copy, and counts that (#2775). It wrote every variable the copy held, so
    /// a restore that changed one said "Restored 58 variables".
    /// </summary>
    [Fact]
    public void RestoreFromBackup_WritesOnlyWhatDiffers_AndCountsThat()
    {
        using var env = new RedirectedEnvironment();
        env.SetUser("SAME_ONE", "kept");
        env.SetUser("SAME_TWO", "kept");
        env.SetUser("CHANGED_ONE", "original");
        env.Service.EnsureBackup(includeUser: true, includeMachine: false);
        env.SetUser("CHANGED_ONE", "changed");

        var result = env.Service.RestoreFromBackup();

        Assert.Equal((1, 0, 0), (result.Restored, result.Removed, result.Failed));
        Assert.Equal("original", env.GetUser("CHANGED_ONE"));
        Assert.Empty(env.Service.PreviewRestore()!.Differences);
    }

    /// <summary>A value that is not text blocks the copy by name, in the user's words (#2775).</summary>
    [Fact]
    public void EnsureBackup_ANumberAmongYourVariables_IsRefusedByName_NotAsADamagedCopy()
    {
        using var env = new RedirectedEnvironment();
        env.SetUser("SAFE_USER", "text");
        env.SetUser("COUNTER", 7, RegistryValueKind.DWord);

        var refused = Assert.Throws<EnvironmentVariableService.BackupRefusedException>(() =>
            env.Service.EnsureBackup(includeUser: true, includeMachine: false));

        Assert.Equal("COUNTER, one of your variables, holds a number rather than text, and the copy keeps text only",
            refused.Message);
    }

    [Theory]
    [InlineData(RegistryValueKind.DWord, "a number")]
    [InlineData(RegistryValueKind.QWord, "a number")]
    [InlineData(RegistryValueKind.MultiString, "a list of text values")]
    [InlineData(RegistryValueKind.Binary, "binary data")]
    [InlineData(RegistryValueKind.None, "a value of another kind")]
    public void DescribeKind_SaysWhatTheValueHolds(RegistryValueKind kind, string said)
        => Assert.Equal(said, EnvironmentVariableService.DescribeKind(kind));

    [Fact]
    public void ReadBackup_ExactDuplicateNames_ReturnsNull()
    {
        using var env = new RedirectedEnvironment();
        env.WriteUserBackup("""{"User":{"PATH":"first","PATH":"second"}}""");

        Assert.Null(env.Service.ReadBackup());
    }

    [Fact]
    public void ReadBackup_CaseVariantDuplicateNames_ReturnsNull()
    {
        using var env = new RedirectedEnvironment();
        env.WriteUserBackup("""{"User":{"PATH":"first","Path":"second"}}""");

        Assert.Null(env.Service.ReadBackup());
    }

    [Fact]
    public void RestoreFromBackup_LegacyNullMachineSection_DoesNotTouchMachineScope()
    {
        using var env = new RedirectedEnvironment();
        env.SetUser("SAFE_USER", "current");
        env.SetMachine("SAFE_MACHINE", "current");
        env.WriteUserBackup(
            """
            {
              "User": { "SAFE_USER": "backup" },
              "Machine": null
            }
            """);

        var result = env.Service.RestoreFromBackup();

        Assert.True(result.HadBackup);
        Assert.Equal("backup", env.GetUser("SAFE_USER"));
        Assert.Equal("current", env.GetMachine("SAFE_MACHINE"));
    }

    [Fact]
    public void RestoreFromBackup_LegacyMissingKindsCountsUnsupportedLiveKindWithoutThrowing()
    {
        using var env = new RedirectedEnvironment();
        env.SetUser("UNSUPPORTED", 1, RegistryValueKind.DWord);
        env.SetUser("SAFE_USER", "current");
        env.WriteLegacyUserBackup("""
            {
              "User": {
                "UNSUPPORTED": "backup-text",
                "SAFE_USER": "backup-safe"
              }
            }
            """);

        var result = env.Service.RestoreFromBackup();

        Assert.False(result.InvalidBackup);
        Assert.Equal(1, result.Restored);
        Assert.Equal(1, result.Failed);
        Assert.Equal(1, env.GetUser("UNSUPPORTED"));
        Assert.Equal("backup-safe", env.GetUser("SAFE_USER"));
    }

    [Fact]
    public void EnsureBackup_InvalidUserSnapshotIsNotReplaced()
    {
        using var env = new RedirectedEnvironment();
        env.SetUser("SAFE_USER", "current");
        env.WriteUserRegistryBackup("{ invalid json");
        var original = env.GetUserBackupRaw();

        Assert.Throws<InvalidDataException>(() =>
            env.Service.EnsureBackup(includeUser: true, includeMachine: false));

        Assert.Equal(original, env.GetUserBackupRaw());
        Assert.Equal("current", env.GetUser("SAFE_USER"));
    }

    [Fact]
    public void EnsureBackup_InvalidMachineSnapshotIsNotReplaced()
    {
        using var env = new RedirectedEnvironment();
        env.SetMachine("SAFE_MACHINE", "current");
        env.WriteMachineBackup("{ invalid json", RegistryValueKind.String);
        var original = env.GetMachineBackupRaw();

        Assert.Throws<InvalidDataException>(() =>
            env.Service.EnsureBackup(includeUser: false, includeMachine: true));

        Assert.Equal(original, env.GetMachineBackupRaw());
        Assert.Equal("current", env.GetMachine("SAFE_MACHINE"));
    }

    [Fact]
    public void RestoreFromBackup_InvalidMachineSnapshotPreventsUserMutation()
    {
        using var env = new RedirectedEnvironment();
        env.SetUser("SAFE_USER", "current-user");
        env.SetMachine("SAFE_MACHINE", "current-machine");
        env.WriteUserRegistryBackup("""
            { "User": { "SAFE_USER": "backup-user" } }
            """);
        env.WriteMachineBackup("{ invalid json", RegistryValueKind.String);

        var result = env.Service.RestoreFromBackup();

        Assert.True(result.InvalidBackup);
        Assert.Equal(0, result.Restored);
        Assert.Equal(0, result.Removed);
        Assert.Equal("current-user", env.GetUser("SAFE_USER"));
        Assert.Equal("current-machine", env.GetMachine("SAFE_MACHINE"));
    }

    [Fact]
    public void RestoreFromBackup_EmptyMachineSnapshotPreventsUserMutation()
    {
        using var env = new RedirectedEnvironment();
        env.SetUser("SAFE_USER", "current-user");
        env.SetMachine("SAFE_MACHINE", "current-machine");
        env.WriteUserRegistryBackup("""
            { "User": { "SAFE_USER": "backup-user" } }
            """);
        env.WriteMachineBackup("""{ "Machine": {} }""", RegistryValueKind.String);

        var result = env.Service.RestoreFromBackup();

        Assert.True(result.InvalidBackup);
        Assert.Equal(0, result.Restored);
        Assert.Equal(0, result.Removed);
        Assert.Equal("current-user", env.GetUser("SAFE_USER"));
        Assert.Equal("current-machine", env.GetMachine("SAFE_MACHINE"));
    }

    [Fact]
    public void RestoreFromBackup_InvalidUserSnapshotPreventsMachineMutation()
    {
        using var env = new RedirectedEnvironment();
        env.SetUser("SAFE_USER", "current-user");
        env.SetMachine("SAFE_MACHINE", "current-machine");
        env.WriteUserRegistryBackup("{ invalid json");
        env.WriteMachineBackup("""
            { "Machine": { "SAFE_MACHINE": "backup-machine" } }
            """, RegistryValueKind.String);

        var result = env.Service.RestoreFromBackup();

        Assert.True(result.InvalidBackup);
        Assert.Equal(0, result.Restored);
        Assert.Equal(0, result.Removed);
        Assert.Equal("current-user", env.GetUser("SAFE_USER"));
        Assert.Equal("current-machine", env.GetMachine("SAFE_MACHINE"));
    }

    [Fact]
    public void EnsureBackup_MachineOnlyChangeDoesNotCreateUserSnapshot()
    {
        using var env = new RedirectedEnvironment();
        env.SetMachine("SAFE_MACHINE", "original");

        env.Service.EnsureBackup(includeUser: false, includeMachine: true);

        Assert.True(env.Service.HasMachineBackup);
        Assert.False(env.Service.HasUserBackup);
        Assert.False(env.HasUserRegistryBackup());
        Assert.False(File.Exists(env.Service.BackupPath));
    }

    [Fact]
    public void EnsureBackup_InvalidUnrequestedUserSnapshotBlocksMachineSnapshot()
    {
        using var env = new RedirectedEnvironment();
        env.SetMachine("SAFE_MACHINE", "original");
        env.WriteUserRegistryBackup("{ invalid json");

        Assert.Throws<InvalidDataException>(() =>
            env.Service.EnsureBackup(includeUser: false, includeMachine: true));

        Assert.Null(env.GetMachineBackupRaw());
    }

    [Fact]
    public void EnsureBackup_LiveWindowsPermittedNonUiName_IsCaptured()
    {
        using var env = new RedirectedEnvironment();
        env.SetUser("BAD NAME", "value");

        env.Service.EnsureBackup(includeUser: true, includeMachine: false);

        Assert.Equal("value", env.Service.ReadBackup()!.User["BAD NAME"]);
    }

    [Fact]
    public void EnsureBackup_UnsupportedLiveRegistryKindPublishesNoSnapshot()
    {
        using var env = new RedirectedEnvironment();
        env.SetMachine("UNSUPPORTED", 1, RegistryValueKind.DWord);

        // Refused as the variables are, naming the one that blocks it, not as a damaged copy (#2775).
        var refused = Assert.Throws<EnvironmentVariableService.BackupRefusedException>(() =>
            env.Service.EnsureBackup(includeUser: false, includeMachine: true));

        Assert.Equal("UNSUPPORTED, one of the machine-wide variables, holds a number rather than text, and the copy "
                     + "keeps text only", refused.Message);
        Assert.Null(env.GetMachineBackupRaw());
    }

    [Fact]
    public void ProtectedMachineBackupAcl_AcceptsOnlyTrustedWriters()
    {
        var security = ProtectedMachineKey.CreateSecurity();

        Assert.True(ProtectedMachineKey.IsProtected(security));

        var users = new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, domainSid: null);
        security.AddAccessRule(new RegistryAccessRule(
            users,
            RegistryRights.SetValue,
            InheritanceFlags.None,
            PropagationFlags.None,
            AccessControlType.Allow));
        Assert.False(ProtectedMachineKey.IsProtected(security));
    }

    [Fact]
    public void ProtectedMachineBackupAcl_RejectsUntrustedOwner()
    {
        var security = ProtectedMachineKey.CreateSecurity();
        security.SetOwner(new SecurityIdentifier(
            WellKnownSidType.BuiltinUsersSid,
            domainSid: null));

        Assert.False(ProtectedMachineKey.IsProtected(security));
    }

    [Fact]
    public void MachineBackup_UserWritableRegistryPathIsRejected()
    {
        using var env = new RedirectedEnvironment(enforceMachineBackupProtection: true);
        env.SetMachine("SAFE_MACHINE", "current");
        env.WriteMachineBackup("""
            { "Machine": { "SAFE_MACHINE": "attacker-value" } }
            """, RegistryValueKind.String);

        var result = env.Service.RestoreFromBackup();

        Assert.False(env.Service.HasMachineBackup);
        Assert.True(result.InvalidBackup);
        Assert.Equal("current", env.GetMachine("SAFE_MACHINE"));
    }

    [Fact]
    public void MissingMachineBackup_DoesNotBlockUserOnlySnapshotOnUntrustedParent()
    {
        using var env = new RedirectedEnvironment(enforceMachineBackupProtection: true);
        env.SetUser("SAFE_USER", "original");

        Assert.False(env.Service.HasBackup);

        env.Service.EnsureBackup(includeUser: true, includeMachine: false);

        Assert.True(env.Service.HasUserBackup);
        Assert.False(env.Service.HasMachineBackup);
        Assert.Equal("original", env.Service.ReadBackup()!.User["SAFE_USER"]);
    }

    [Fact]
    public void RestoreFromBackup_DeniedMachineWritesLeaveValuesUnchangedAndCountFailures()
    {
        using var env = new RedirectedEnvironment();
        env.SetMachine("SAFE_MACHINE", "original");
        env.Service.EnsureBackup(includeUser: false, includeMachine: true);
        env.SetMachine("SAFE_MACHINE", "changed");
        env.SetMachine("ADDED_MACHINE", "added");

        using var key = env.MachineRoot.OpenSubKey(
            EnvironmentVariableService.MachineEnvPath,
            writable: true);
        Assert.NotNull(key);
        var deniedSecurity = key!.GetAccessControl(
            AccessControlSections.Owner | AccessControlSections.Access);
        using var identity = WindowsIdentity.GetCurrent();
        Assert.NotNull(identity.User);
        var deny = new RegistryAccessRule(
            identity.User!,
            RegistryRights.SetValue,
            InheritanceFlags.None,
            PropagationFlags.None,
            AccessControlType.Deny);
        deniedSecurity.AddAccessRule(deny);
        key.SetAccessControl(deniedSecurity);

        try
        {
            var result = env.Service.RestoreFromBackup();

            Assert.False(result.InvalidBackup);
            Assert.Equal(0, result.Restored);
            Assert.Equal(0, result.Removed);
            Assert.Equal(2, result.Failed);
            Assert.Equal("changed", env.GetMachine("SAFE_MACHINE"));
            Assert.Equal("added", env.GetMachine("ADDED_MACHINE"));
        }
        finally
        {
            // The rule is taken out, not the list read before it was written back: a list read and left unchanged
            // marks nothing as changed, so writing it back wrote nothing and the rule stayed.
            var security = key.GetAccessControl(AccessControlSections.Access);
            security.RemoveAccessRuleSpecific(deny);
            key.SetAccessControl(security);
        }
    }

    [Fact]
    public void ReadBackup_UserRegistryWrongTypeReturnsNullAndIsNotReplaced()
    {
        using var env = new RedirectedEnvironment();
        env.WriteUserRegistryBackup(1, RegistryValueKind.DWord);

        Assert.Null(env.Service.ReadBackup());
        Assert.Throws<InvalidDataException>(() =>
            env.Service.EnsureBackup(includeUser: true, includeMachine: false));
        Assert.Equal(1, env.GetUserBackupRaw());
    }

    // ---------- one variable read again, as Apply does before writing (#2798) ----------

    [Fact]
    public void TryReadValue_ReadsTheRawValueNow_AndNullForNone()
    {
        using var env = new RedirectedEnvironment();
        env.SetUser("TOOL_HOME", @"%ProgramFiles%\Tool", RegistryValueKind.ExpandString);

        Assert.True(env.Service.TryReadValue("TOOL_HOME", EnvVarScope.User, out var raw));
        Assert.Equal(@"%ProgramFiles%\Tool", raw);   // unexpanded, as the tab read it
        Assert.True(env.Service.TryReadValue("NO_SUCH_VARIABLE", EnvVarScope.User, out var none));
        Assert.Null(none);
    }
}
