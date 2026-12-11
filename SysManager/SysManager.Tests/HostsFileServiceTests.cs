// SysManager · HostsFileServiceTests
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.IO;
using System.Text;
using SysManager.Models;
using SysManager.Services;

namespace SysManager.Tests;

/// <summary>
/// Backup / restore tests for <see cref="HostsFileService"/>. Uses the path-injection
/// constructor so the real System32 hosts file is never touched and no admin is needed.
/// </summary>
public class HostsFileServiceTests
{
    private static (HostsFileService svc, string hosts, string dir) NewServiceWithTempHosts(string initialContent)
    {
        var dir = Path.Combine(Path.GetTempPath(), "smtest_hosts_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var hosts = Path.Combine(dir, "hosts");
        File.WriteAllText(hosts, initialContent);
        return (new HostsFileService(hosts), hosts, dir);
    }

    // ---- a refusal as administrator (#3315) ----
    // The save and restore run only as administrator, so a refusal then is the file itself, read-only or guarded,
    // and "run as administrator" sent the user round for the same refusal.

    [Fact]
    public void ARefusedChange_NamesReadOnly_WhenTheFileIsSet_AndSecuritySoftwareOtherwise()
    {
        var (svc, hosts, dir) = NewServiceWithTempHosts("127.0.0.1 localhost\n");
        try
        {
            Assert.Equal("Windows would not let SysManager change the hosts file, so nothing was changed. It may be "
                + "protected by security software.", svc.DescribeRefusedChange());

            File.SetAttributes(hosts, FileAttributes.ReadOnly);
            Assert.Equal("Windows would not let SysManager change the hosts file, so nothing was changed: it is set to "
                + $"read-only. Clear Read-only in the Properties of {hosts}, or in the program that set it, and try "
                + "again.", svc.DescribeRefusedChange());
        }
        finally
        {
            File.SetAttributes(hosts, FileAttributes.Normal);
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void ARefusedRead_AsksForAdministratorOnlyWhenNotRunningAsOne()
    {
        Assert.Equal("Windows would not let SysManager read the hosts file. Running SysManager as administrator may "
            + "let it.", HostsFileService.RefusedRead(elevated: false));
        Assert.Equal("Windows would not let SysManager read the hosts file. It may be protected by security software.",
            HostsFileService.RefusedRead(elevated: true));
    }

    [Fact]
    public void SaveHosts_PreservesPristineOriginal_AcrossMultipleSaves()
    {
        var (svc, hosts, dir) = NewServiceWithTempHosts("# ORIGINAL pristine hosts\n127.0.0.1 original\n");
        var backup = hosts + ".bak";
        try
        {
            // First save backs up the pristine original.
            svc.SaveHosts(new List<HostsEntry>
            {
                new() { IpAddress = "1.1.1.1", Hostname = "first", IsEnabled = true }
            });
            Assert.True(File.Exists(backup));
            var backupAfterFirst = File.ReadAllText(backup);
            Assert.Contains("ORIGINAL pristine hosts", backupAfterFirst);

            // Second save must NOT overwrite the backup with SysManager's own output.
            svc.SaveHosts(new List<HostsEntry>
            {
                new() { IpAddress = "2.2.2.2", Hostname = "second", IsEnabled = true }
            });
            var backupAfterSecond = File.ReadAllText(backup);
            Assert.Equal(backupAfterFirst, backupAfterSecond);
            Assert.Contains("ORIGINAL pristine hosts", backupAfterSecond);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SaveHosts_WhenTheHostsFileCannotBeRead_Throws_AndWritesNothing()
    {
        // The comments and unparsable lines are re-read from the file on every save. A read that failed used to
        // read as "nothing to keep", so a save while the file was locked dropped all of them (#2521).
        var (svc, hosts, dir) = NewServiceWithTempHosts("# my own note\n127.0.0.1 original\n");
        try
        {
            // The first save takes the backup, so the second reads the file only to keep what it holds.
            svc.SaveHosts([new HostsEntry { IpAddress = "1.1.1.1", Hostname = "first", IsEnabled = true }]);
            var before = File.ReadAllText(hosts);
            Assert.Contains("# my own note", before);

            // Held open with delete sharing only: the read fails, and the swap that ends a save would succeed.
            using (new FileStream(hosts, FileMode.Open, FileAccess.Read, FileShare.Delete))
            {
                Assert.Throws<IOException>(() => svc.SaveHosts(
                    [new HostsEntry { IpAddress = "2.2.2.2", Hostname = "second", IsEnabled = true }]));
            }

            Assert.Equal(before, File.ReadAllText(hosts));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); }
            catch (IOException) { /* a leftover temp dir must never fail a test run */ }
        }
    }

    [Fact]
    public void RestoreBackup_RestoresPristineOriginal()
    {
        const string original = "# ORIGINAL pristine hosts\n127.0.0.1 originalhost\n";
        var (svc, hosts, dir) = NewServiceWithTempHosts(original);
        try
        {
            svc.SaveHosts(new List<HostsEntry>
            {
                new() { IpAddress = "9.9.9.9", Hostname = "managed", IsEnabled = true }
            });
            // The original IP MAPPING is replaced by the managed one. (The standalone comment is
            // now legitimately preserved by F40, so we assert on the mapping, not the comment.)
            Assert.DoesNotContain("originalhost", File.ReadAllText(hosts));
            Assert.Contains("managed", File.ReadAllText(hosts));

            Assert.True(svc.HasBackup);
            Assert.True(svc.RestoreBackup());

            // After restore the file content matches the pristine original byte-for-byte.
            Assert.Equal(original, File.ReadAllText(hosts));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void RestoreBackup_NoBackup_ReturnsFalse()
    {
        var (svc, _, dir) = NewServiceWithTempHosts("127.0.0.1 localhost\n");
        try
        {
            Assert.False(svc.HasBackup);
            Assert.False(svc.RestoreBackup());
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ReadHostsAsync_MultipleHostnamesPerIp_AllPreserved()
    {
        // Regression (data loss): a line mapping one IP to several hostnames
        // ("127.0.0.1  a  b  c") previously kept only the first hostname, so the
        // others were dropped on a read→save round trip. Each must survive as its
        // own entry.
        var (svc, _, dir) = NewServiceWithTempHosts("127.0.0.1\talpha beta gamma\n");
        try
        {
            var entries = await svc.ReadHostsAsync();
            var hosts = entries.Where(e => e.IpAddress == "127.0.0.1").Select(e => e.Hostname).ToList();
            Assert.Contains("alpha", hosts);
            Assert.Contains("beta", hosts);
            Assert.Contains("gamma", hosts);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void SaveHosts_PreservesOriginalFileIdentity_NotJustContent()
    {
        // Regression (ACL/attribute loss): SaveHosts must REPLACE the existing hosts
        // file in place (File.Replace) rather than relink a brand-new inode over it
        // (File.Move overwrite). A brand-new file would inherit the directory's default
        // security descriptor instead of the security-hardened hosts file's own DACL.
        // We can't assert the System32 DACL without admin, but File.Replace preserves the
        // replaced file's creation time whereas File.Move resets it to "now" — so a
        // preserved (old) creation time proves the in-place replace path is taken.
        var (svc, hosts, dir) = NewServiceWithTempHosts("127.0.0.1 localhost\n");
        try
        {
            var original = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            File.SetCreationTimeUtc(hosts, original);

            svc.SaveHosts(new List<HostsEntry>
            {
                new() { IpAddress = "10.0.0.1", Hostname = "managed", IsEnabled = true }
            });

            // File.Replace keeps the original creation timestamp; File.Move(overwrite)
            // would have stamped it with the moment the temp file was written.
            Assert.Equal(original, File.GetCreationTimeUtc(hosts));
            Assert.Contains("managed", File.ReadAllText(hosts));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    [Fact]
    public void RestoreBackup_PreservesOriginalFileIdentity_NotJustContent()
    {
        // Regression (idx 158, ACL/attribute loss): RestoreBackup must replace the hosts
        // file in place (File.Replace) so the hardened DACL is preserved, not relink a new
        // inode (File.Copy overwrite). Same creation-time proxy as the SaveHosts test:
        // File.Replace keeps the original creation time; a fresh copy would reset it.
        const string original = "# ORIGINAL pristine hosts\n127.0.0.1 original\n";
        var (svc, hosts, dir) = NewServiceWithTempHosts(original);
        try
        {
            var stamp = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            File.SetCreationTimeUtc(hosts, stamp);

            svc.SaveHosts(new List<HostsEntry>
            {
                new() { IpAddress = "9.9.9.9", Hostname = "managed", IsEnabled = true }
            });
            Assert.True(svc.RestoreBackup());

            Assert.Equal(original, File.ReadAllText(hosts));
            Assert.Equal(stamp, File.GetCreationTimeUtc(hosts));
            // Any sibling, not one fixed name: the staging path is unique per call now, so naming it
            // here would make this assertion unfalsifiable (AtomicFile.UniqueTempPath explains why).
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    // ---------- AddEntry validation (idx 156 + the missing negative tests) ----------

    [Theory]
    [InlineData("999.999.999.999")]   // out-of-range octets
    [InlineData("256.1.1.1")]         // first octet out of range
    [InlineData("notanip")]
    [InlineData("")]
    // IPAddress.TryParse reads each of these as an address, and none is one as a hosts file writes it (#2758): a
    // number, a short form ("1.2.3" is 1.2.0.3 to it), a leading zero read as octal, hex, and brackets with a port.
    [InlineData("3")]
    [InlineData("2024")]
    [InlineData("1.2")]
    [InlineData("1.2.3")]
    [InlineData("4294967295")]
    [InlineData("010.0.0.1")]
    [InlineData("0x7f.0.0.1")]
    [InlineData("[::1]")]
    [InlineData("[::1]:80")]
    public void AddEntry_InvalidIp_Throws(string ip)
    {
        var (svc, _, dir) = NewServiceWithTempHosts("127.0.0.1 localhost\n");
        try
        {
            Assert.Throws<ArgumentException>(() => svc.AddEntry(ip, "example.com"));
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch { } }
    }

    [Theory]
    [InlineData("")]                  // empty
    [InlineData("   ")]               // whitespace
    [InlineData("bad host")]          // space
    [InlineData("a..b")]              // consecutive dots — accepted by the old loose regex
    [InlineData(".leadingdot")]       // leading dot
    [InlineData("trailingdot.")]      // trailing dot
    [InlineData("under_score")]       // underscore not allowed in DNS labels
    [InlineData("-leadinghyphen.com")]
    public void AddEntry_InvalidHostname_Throws(string hostname)
    {
        var (svc, _, dir) = NewServiceWithTempHosts("127.0.0.1 localhost\n");
        try
        {
            Assert.Throws<ArgumentException>(() => svc.AddEntry("1.1.1.1", hostname));
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch { } }
    }

    [Theory]
    [InlineData("0.0.0.0")]
    [InlineData("127.0.0.1")]
    [InlineData("255.255.255.255")]
    [InlineData("::1")]
    [InlineData("fe80::1")]
    [InlineData("FE80:0:0:0:0:0:0:1")]   // IPv6 in capitals and in full: an address, though not how .NET prints it
    [InlineData("::ffff:127.0.0.1")]
    public void AddEntry_AFullAddress_IsAccepted_AsWritten(string ip)
    {
        // The other half of AddEntry_InvalidIp_Throws: the check refuses short forms, not real addresses.
        var (svc, _, dir) = NewServiceWithTempHosts("127.0.0.1 localhost\n");
        try
        {
            Assert.Equal(ip, svc.AddEntry(ip, "example.com").IpAddress);
        }
        finally { Remove(dir); }
    }

    [Theory]
    [InlineData("example.com")]
    [InlineData("sub.domain.example.com")]
    [InlineData("localhost")]
    [InlineData("a-b.example")]
    public void AddEntry_ValidInput_Succeeds(string hostname)
    {
        var (svc, _, dir) = NewServiceWithTempHosts("127.0.0.1 localhost\n");
        try
        {
            var entry = svc.AddEntry("1.1.1.1", hostname);
            Assert.Equal(hostname, entry.Hostname);
            Assert.Equal("1.1.1.1", entry.IpAddress);
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch { } }
    }

    /// <summary>
    /// An address or name pasted with a space around it is taken without it. Both were checked as typed, so
    /// "10.0.0.5 " was refused with a message that showed nothing wrong, and the trim that built the entry never ran
    /// (#3352).
    /// </summary>
    [Fact]
    public void AddEntry_AnAddressAndNameWithSpacesAround_AreTakenWithout()
    {
        var (svc, _, dir) = NewServiceWithTempHosts("127.0.0.1 localhost\n");
        try
        {
            var entry = svc.AddEntry(" 10.0.0.5 ", "\tintranet.local ");
            Assert.Equal(("10.0.0.5", "intranet.local"), (entry.IpAddress, entry.Hostname));
        }
        finally { Remove(dir); }
    }

    /// <summary>
    /// A refusal is a sentence for the status line, which also reads it to a screen reader: .NET's
    /// " (Parameter 'ip')" was on the end of every one (#3352).
    /// </summary>
    [Theory]
    [InlineData("300.1.1.1", "example.com")]
    [InlineData("1.1.1.1", "")]
    [InlineData("1.1.1.1", "bad host")]
    public void AddEntry_ARefusal_IsAPlainSentence(string ip, string hostname)
    {
        var (svc, _, dir) = NewServiceWithTempHosts("127.0.0.1 localhost\n");
        try
        {
            var refused = Assert.Throws<ArgumentException>(() => svc.AddEntry(ip, hostname));
            Assert.DoesNotContain("(Parameter", refused.Message, StringComparison.Ordinal);
        }
        finally { Remove(dir); }
    }

    // ---------- F40: standalone comment / blank-line preservation ----------

    // ---- the stock Windows hosts file (#3286) ----
    // Its documentation example, under "# For example:", is an address and a host name behind a '#', and was read as
    // two entries the user had turned off; the first save then moved them out of the example.

    private const string StockWindowsHosts =
        "# Copyright (c) 1993-2009 Microsoft Corp.\r\n" +
        "#\r\n" +
        "# This is a sample HOSTS file used by Microsoft TCP/IP for Windows.\r\n" +
        "#\r\n" +
        "# This file contains the mappings of IP addresses to host names. Each\r\n" +
        "# entry should be kept on an individual line. The IP address should\r\n" +
        "# be placed in the first column followed by the corresponding host name.\r\n" +
        "# The IP address and the host name should be separated by at least one\r\n" +
        "# space.\r\n" +
        "#\r\n" +
        "# Additionally, comments (such as these) may be inserted on individual\r\n" +
        "# lines or following the machine name denoted by a '#' symbol.\r\n" +
        "#\r\n" +
        "# For example:\r\n" +
        "#\r\n" +
        "#      102.54.94.97     rhino.acme.com          # source server\r\n" +
        "#       38.25.63.10     x.acme.com              # x client host\r\n" +
        "\r\n" +
        "# localhost name resolution is handled within DNS itself.\r\n" +
        "#\t127.0.0.1       localhost\r\n" +
        "#\t::1             localhost\r\n";

    [Fact]
    public async Task TheStockHostsFile_ListsNoneOfWindowsExampleLines()
    {
        var (svc, _, dir) = NewServiceWithTempHosts(StockWindowsHosts);
        try
        {
            var entries = await svc.ReadHostsAsync();

            Assert.DoesNotContain(entries, e => e.Hostname.EndsWith("acme.com", StringComparison.Ordinal));
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch (IOException) { } }
    }

    [Fact]
    public async Task SavingTheStockHostsFile_LeavesWindowsExampleWhereItWas()
    {
        var (svc, hosts, dir) = NewServiceWithTempHosts(StockWindowsHosts);
        try
        {
            var entries = await svc.ReadHostsAsync();
            entries.Add(new HostsEntry { IpAddress = "0.0.0.0", Hostname = "ads.example.com", IsEnabled = true });
            svc.SaveHosts(entries);

            var saved = File.ReadAllText(hosts);
            var example = saved.IndexOf("# For example:", StringComparison.Ordinal);
            var rhino = saved.IndexOf("#      102.54.94.97     rhino.acme.com          # source server",
                StringComparison.Ordinal);
            var x = saved.IndexOf("#       38.25.63.10     x.acme.com              # x client host",
                StringComparison.Ordinal);
            var localhost = saved.IndexOf("# localhost name resolution", StringComparison.Ordinal);
            Assert.True(example >= 0 && example < rhino && rhino < x && x < localhost,
                "the example lines left the example:\n" + saved);
            Assert.Equal(1, saved.Split("rhino.acme.com").Length - 1);
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch (IOException) { } }
    }

    [Fact]
    public async Task SaveHosts_PreservesStandaloneComments_ThroughReadEditSaveRoundTrip()
    {
        // Regression (#1235): editing one entry through the UI rewrote the whole file from the
        // parsed entries only, silently deleting the user's hand-written comments. A read →
        // (edit) → save round trip must keep those comment lines.
        const string original =
            "# My custom block list\n" +
            "# Managed by hand — do not delete\n" +
            "0.0.0.0\tads.example.com\n";
        var (svc, hosts, dir) = NewServiceWithTempHosts(original);
        try
        {
            var entries = await svc.ReadHostsAsync();     // parses the one mapping
            svc.SaveHosts(entries);                       // save without changing anything

            var saved = File.ReadAllText(hosts);
            Assert.Contains("# My custom block list", saved);
            Assert.Contains("# Managed by hand — do not delete", saved);
            Assert.Contains("ads.example.com", saved);
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch { } }
    }

    [Fact]
    public async Task SaveHosts_IsFixedPoint_RepeatedSavesDoNotAccumulate()
    {
        // The service is a singleton doing a canonical whole-file rewrite: preserving comments
        // naively would re-capture SysManager's own header and blank lines every save, growing
        // the file without bound. Two consecutive save cycles must produce identical output.
        const string original =
            "# Section A\n" +
            "127.0.0.1\tlocalhost\n";
        var (svc, hosts, dir) = NewServiceWithTempHosts(original);
        try
        {
            var entries = await svc.ReadHostsAsync();
            svc.SaveHosts(entries);
            var afterFirst = File.ReadAllText(hosts);

            var entries2 = await svc.ReadHostsAsync();
            svc.SaveHosts(entries2);
            var afterSecond = File.ReadAllText(hosts);

            Assert.Equal(afterFirst, afterSecond);
            // And the managed header appears exactly once, not once per save.
            var headerCount = afterSecond.Split("# This file is managed by SysManager").Length - 1;
            Assert.Equal(1, headerCount);
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch { } }
    }

    [Fact]
    public void SaveHosts_NoComments_OutputUnchangedFromCanonicalForm()
    {
        // A file with no standalone comments must produce exactly the canonical header + entries
        // (byte-for-byte the previous behaviour) — the preservation logic adds nothing here.
        var (svc, hosts, dir) = NewServiceWithTempHosts("127.0.0.1\tlocalhost\n");
        try
        {
            svc.SaveHosts(new List<HostsEntry>
            {
                new() { IpAddress = "127.0.0.1", Hostname = "localhost", IsEnabled = true }
            });
            var expected =
                "# This file is managed by SysManager" + Environment.NewLine +
                "# Entries marked with # at the start are disabled" + Environment.NewLine +
                Environment.NewLine +
                "127.0.0.1\tlocalhost" + Environment.NewLine;
            Assert.Equal(expected, File.ReadAllText(hosts));
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch { } }
    }

    [Fact]
    public async Task SaveHosts_CommentedOutEntry_NotDuplicatedAsStandaloneComment()
    {
        // A disabled entry ("# 0.0.0.0 blocked") round-trips as a HostsEntry with IsEnabled=false,
        // so it must NOT also be re-emitted as a standalone comment line — that would duplicate it.
        const string original =
            "# a real note\n" +
            "# 0.0.0.0\tblocked.example.com\n";
        var (svc, hosts, dir) = NewServiceWithTempHosts(original);
        try
        {
            var entries = await svc.ReadHostsAsync();
            Assert.Contains(entries, e => e.Hostname == "blocked.example.com" && !e.IsEnabled);

            svc.SaveHosts(entries);
            var saved = File.ReadAllText(hosts);

            var blockedCount = saved.Split("blocked.example.com").Length - 1;
            Assert.Equal(1, blockedCount);                 // exactly one (the disabled entry)
            Assert.Contains("# a real note", saved);       // the genuine comment survives
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch { } }
    }

    [Fact]
    public void SaveHosts_LeavesNoTempFileBehind()
    {
        // Regression (atomic write): SaveHosts stages the new content in a temp file then moves it
        // into place. After a successful save no staging file must remain — asserted over any sibling
        // rather than one fixed name, because the staging path is unique per call now (a name-specific
        // assertion would be unfalsifiable; AtomicFile.UniqueTempPath explains the uniqueness).
        var (svc, hosts, dir) = NewServiceWithTempHosts("127.0.0.1 localhost\n");
        try
        {
            svc.SaveHosts(new List<HostsEntry>
            {
                new() { IpAddress = "127.0.0.1", Hostname = "localhost", IsEnabled = true }
            });
            Assert.Empty(Directory.GetFiles(dir, "*.tmp"));
            Assert.True(File.Exists(hosts));
            Assert.Contains("localhost", File.ReadAllText(hosts));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// Saving must not touch a staging file it did not create.
    /// <para>Both hosts writers used a fixed staging name and delete it in a <c>finally</c>, so two
    /// overlapping writes shared one file and could destroy each other: the second fails to open the
    /// staging file while the first holds it, the first closes but has not yet swapped, and the second's
    /// cleanup deletes the finished staging file out from under it. Both writes are then lost — for the
    /// hosts file that means the user's blocked sites silently do not take effect.</para>
    /// <para>Single-threaded on purpose: racing two writers would be probabilistic, and a flaky test is
    /// a broken test. The pre-existing file stands in for the other writer's staging file.</para>
    /// </summary>
    [Fact]
    public void SaveHosts_DoesNotTouchAStagingFileItDoesNotOwn()
    {
        var (svc, hosts, dir) = NewServiceWithTempHosts("127.0.0.1 localhost\n");
        var foreign = hosts + ".sysmanager.tmp";              // the name every save used to claim
        const string foreignContents = "another writer's staged hosts file, not yet swapped";
        try
        {
            File.WriteAllText(foreign, foreignContents);

            svc.SaveHosts(new List<HostsEntry>
            {
                new() { IpAddress = "9.9.9.9", Hostname = "blocked", IsEnabled = true }
            });

            Assert.Contains("blocked", File.ReadAllText(hosts));
            Assert.True(File.Exists(foreign),
                "the save claimed a staging file it did not create — a concurrent write is destroyed");
            Assert.Equal(foreignContents, File.ReadAllText(foreign));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    /// <summary>Restoring the backup owns its staging file too — same reasoning as the save above.</summary>
    [Fact]
    public void RestoreBackup_DoesNotTouchAStagingFileItDoesNotOwn()
    {
        var (svc, hosts, dir) = NewServiceWithTempHosts("# pristine\n127.0.0.1 localhost\n");
        var foreign = hosts + ".sysmanager.restore.tmp";      // the name every restore used to claim
        const string foreignContents = "another writer's staged restore, not yet swapped";
        try
        {
            // The first save is what creates the backup that RestoreBackup needs.
            svc.SaveHosts(new List<HostsEntry>
            {
                new() { IpAddress = "9.9.9.9", Hostname = "managed", IsEnabled = true }
            });
            File.WriteAllText(foreign, foreignContents);

            Assert.True(svc.RestoreBackup());

            Assert.Contains("pristine", File.ReadAllText(hosts));
            Assert.True(File.Exists(foreign),
                "the restore claimed a staging file it did not create — a concurrent write is destroyed");
            Assert.Equal(foreignContents, File.ReadAllText(foreign));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }

    // ---------- LooksLikeIpStart heuristic fix (IsDisabledEntryLine, #1392) ----------

    [Fact]
    public async Task ReadHostsAsync_DisabledIPv6HexStart_ParsedAsDisabledEntry()
    {
        // Regression (#1392): IPv6 addresses starting with a hex letter (a-f, e.g. "fe80::")
        // were invisible because the old LooksLikeIpStart only checked for a digit or ':'.
        // After the fix, "# fe80::1 myserver" must be parsed as a disabled HostsEntry.
        const string content = "# fe80::1 myserver\n127.0.0.1 localhost\n";
        var (svc, _, dir) = NewServiceWithTempHosts(content);
        try
        {
            var entries = await svc.ReadHostsAsync();
            var disabled = entries.FirstOrDefault(e => e.Hostname == "myserver");
            Assert.NotNull(disabled);
            Assert.Equal("fe80::1", disabled.IpAddress);
            Assert.False(disabled.IsEnabled);
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch { } }
    }

    [Fact]
    public async Task ReadHostsAsync_DisabledIPv6HexStart_RoundTrips()
    {
        // End-to-end: "# fe80::1 myserver" survives a read→save→re-read cycle as
        // a disabled entry, not silently dropped or corrupted.
        const string content = "# fe80::1 myserver\n127.0.0.1 localhost\n";
        var (svc, hosts, dir) = NewServiceWithTempHosts(content);
        try
        {
            var entries = await svc.ReadHostsAsync();
            svc.SaveHosts(entries);
            var reloaded = await svc.ReadHostsAsync();
            var disabled = reloaded.FirstOrDefault(e => e.Hostname == "myserver");
            Assert.NotNull(disabled);
            Assert.Equal("fe80::1", disabled.IpAddress);
            Assert.False(disabled.IsEnabled);
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch { } }
    }

    [Theory]
    [InlineData("# 5G adapter notes")]
    [InlineData("# 1. Block ads")]
    [InlineData("# :) just a smiley comment")]
    public async Task SaveHosts_DigitOrColonLeadingComments_PreservedNotDeleted(string commentLine)
    {
        // Regression (#1392): standalone comments starting with a digit or colon
        // (e.g. "# 5G adapter notes", "# 1. Block ads") passed the old LooksLikeIpStart
        // heuristic but failed IPAddress.TryParse — causing them to be skipped from both
        // the entry list AND the preserved comments, silently deleting them on save.
        var content = $"{commentLine}\n127.0.0.1 localhost\n";
        var (svc, hosts, dir) = NewServiceWithTempHosts(content);
        try
        {
            var entries = await svc.ReadHostsAsync();
            svc.SaveHosts(entries);
            var saved = File.ReadAllText(hosts);
            Assert.Contains(commentLine, saved);
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch { } }
    }

    [Theory]
    [InlineData("# 3 entries below block telemetry")]
    [InlineData("# 2024 blocklist")]
    [InlineData("# 1.2 is the router, in short")]
    [InlineData("# [::1]:80 dev server")]
    public async Task ACommentThatStartsWithANumber_IsNoEntry_AndIsKeptAsWritten(string commentLine)
    {
        // IPAddress.TryParse reads "3" as 0.0.0.3, so the first line was read as four disabled entries for IP 3, one per
        // word after it, and the next save wrote it back as "# 3<TAB>entries", "# 3<TAB>below" and so on (#2758).
        var content = $"{commentLine}\n127.0.0.1 localhost\n";
        var (svc, hosts, dir) = NewServiceWithTempHosts(content);
        try
        {
            var entries = await svc.ReadHostsAsync();
            var only = Assert.Single(entries);
            Assert.Equal("localhost", only.Hostname);

            svc.SaveHosts(entries);
            var saved = File.ReadAllText(hosts);
            Assert.Equal(1, saved.Split(commentLine).Length - 1);
            // A disabled entry is written "# <ip><TAB><host>", so no line of that shape means none was made up.
            Assert.DoesNotContain(saved.Split('\n'), line => line.StartsWith('#') && line.Contains('\t'));
        }
        finally { Remove(dir); }
    }

    [Theory]
    [InlineData("0.0.0.0 ads.example.com", "0.0.0.0", true)]
    [InlineData("# 0.0.0.0 ads.example.com", "0.0.0.0", false)]
    [InlineData("::1 ads.example.com", "::1", true)]
    [InlineData("FE80:0:0:0:0:0:0:1 ads.example.com", "FE80:0:0:0:0:0:0:1", true)]
    [InlineData("# ::ffff:127.0.0.1 ads.example.com", "::ffff:127.0.0.1", false)]
    public async Task ALineThatStartsWithAFullAddress_IsStillAnEntry(string line, string ip, bool enabled)
    {
        // The other half: an entry, on or off, IPv6 in any spelling, is read as before.
        var (svc, _, dir) = NewServiceWithTempHosts($"{line}\n127.0.0.1 localhost\n");
        try
        {
            var entries = await svc.ReadHostsAsync();
            var entry = Assert.Single(entries, e => e.Hostname == "ads.example.com");
            Assert.Equal(ip, entry.IpAddress);
            Assert.Equal(enabled, entry.IsEnabled);
        }
        finally { Remove(dir); }
    }

    [Fact]
    public async Task SaveHosts_DisabledIPv4StillWorks_AfterHeuristicFix()
    {
        // Sanity: the classic disabled IPv4 case ("# 0.0.0.0 blocked") must still
        // round-trip as a disabled entry — ensure the fix didn't break existing behavior.
        const string content = "# 0.0.0.0\tblocked.example.com\n127.0.0.1 localhost\n";
        var (svc, hosts, dir) = NewServiceWithTempHosts(content);
        try
        {
            var entries = await svc.ReadHostsAsync();
            var disabled = entries.FirstOrDefault(e => e.Hostname == "blocked.example.com");
            Assert.NotNull(disabled);
            Assert.False(disabled.IsEnabled);

            svc.SaveHosts(entries);
            var reloaded = await svc.ReadHostsAsync();
            var reloadedDisabled = reloaded.FirstOrDefault(e => e.Hostname == "blocked.example.com");
            Assert.NotNull(reloadedDisabled);
            Assert.False(reloadedDisabled.IsEnabled);
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch { } }
    }

    [Fact]
    public async Task SaveHosts_CommentWithOnlyIpNoHostname_PreservedAsComment()
    {
        // Edge case: "# 192.168.1.1" (one token only — an IP but no hostname) is NOT a
        // valid disabled entry (needs at least two tokens: IP + hostname). It must be
        // preserved as a standalone comment, not silently deleted.
        const string content = "# 192.168.1.1\n127.0.0.1 localhost\n";
        var (svc, hosts, dir) = NewServiceWithTempHosts(content);
        try
        {
            var entries = await svc.ReadHostsAsync();
            Assert.DoesNotContain(entries, e => e.IpAddress == "192.168.1.1");

            svc.SaveHosts(entries);
            var saved = File.ReadAllText(hosts);
            Assert.Contains("# 192.168.1.1", saved);
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch { } }
    }

    // ---------- unparseable non-comment lines ----------

    [Theory]
    [InlineData("127.0.0.1;localhost")]          // separator typo — one token, no whitespace
    [InlineData("10.0.0.1")]                     // an IP with no hostname
    [InlineData("192.168.1.300\tprinter.local")] // fourth octet out of range
    [InlineData("localhost")]                    // a bare word
    [InlineData("not-an-ip  some.host")]         // two tokens, first is not an IP
    public async Task SaveHosts_UnparseableNonCommentLine_PreservedNotDeleted(string badLine)
    {
        // The line has no '#', so the preserved-comment capture used to reject it on the assumption
        // that anything without a '#' is carried by `entries`. ReadHostsAsync never parsed it, so
        // nothing carried it, and SaveHosts rewrites the whole file — the line was deleted the first
        // time the user touched any unrelated entry in the UI.
        //
        // Each InlineData is a different reason to fail parsing (token count, IP validity, both), so a
        // fix that only handled one shape stays red on the others.
        var content = $"{badLine}\n127.0.0.1 localhost\n";
        var (svc, hosts, dir) = NewServiceWithTempHosts(content);
        try
        {
            var entries = await svc.ReadHostsAsync();
            svc.SaveHosts(entries);

            var saved = File.ReadAllText(hosts);
            Assert.Contains(badLine, saved);
            Assert.Contains("127.0.0.1\tlocalhost", saved);   // the good entry is untouched
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch { } }
    }

    [Fact]
    public async Task SaveHosts_ParseableLine_EmittedOnceNotAlsoPreserved()
    {
        // The negative half of the fix. Preserving "everything without a '#'" would re-emit a normal
        // entry as a raw line as well as an entry, duplicating every mapping in the file. The capture
        // and ReadHostsAsync therefore have to agree on what counts as an entry, which is why they
        // share one predicate rather than each having their own.
        const string content = "0.0.0.0\tads.example.com\n127.0.0.1 localhost\n";
        var (svc, hosts, dir) = NewServiceWithTempHosts(content);
        try
        {
            var entries = await svc.ReadHostsAsync();
            svc.SaveHosts(entries);

            var saved = File.ReadAllText(hosts);
            Assert.Equal(1, saved.Split("ads.example.com").Length - 1);
            Assert.Equal(1, saved.Split("localhost").Length - 1);
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch { } }
    }

    [Fact]
    public async Task SaveHosts_WithUnparseableLine_IsStillFixedPoint()
    {
        // A preserved line is re-read on the next save and must be preserved again in the identical
        // form, or the service — a singleton doing a whole-file rewrite — grows the file on every save.
        // Preserving a line is the easy part; preserving it idempotently is the part worth pinning.
        const string content =
            "# Section A\n" +
            "192.168.1.300\tprinter.local\n" +
            "127.0.0.1\tlocalhost\n";
        var (svc, hosts, dir) = NewServiceWithTempHosts(content);
        try
        {
            svc.SaveHosts(await svc.ReadHostsAsync());
            var afterFirst = File.ReadAllText(hosts);

            svc.SaveHosts(await svc.ReadHostsAsync());
            var afterSecond = File.ReadAllText(hosts);

            Assert.Equal(afterFirst, afterSecond);
            Assert.Equal(1, afterSecond.Split("192.168.1.300").Length - 1);
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch { } }
    }

    [Fact]
    public async Task ReadHostsAsync_UnparseableLine_StillNotAnEntry()
    {
        // Preserving the text must not become "accept it as an entry". An unparseable line has no
        // usable IP, so turning it into a HostsEntry would put a broken mapping in the UI and write it
        // back as if SysManager had authored it.
        const string content = "192.168.1.300\tprinter.local\n127.0.0.1\tlocalhost\n";
        var (svc, _, dir) = NewServiceWithTempHosts(content);
        try
        {
            var entries = await svc.ReadHostsAsync();
            Assert.DoesNotContain(entries, e => e.Hostname == "printer.local");
            Assert.Contains(entries, e => e.Hostname == "localhost" && e.IpAddress == "127.0.0.1");
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch { } }
    }

    // ---------- the read-then-write pair over one file ----------

    /// <summary>
    /// How many times the race below is run. Two saves only collide on the interleavings where both
    /// pass the "is there a backup yet" test before either has created one, so a single attempt could
    /// step straight over the bug. Once the pair is serialized EVERY attempt passes by construction,
    /// so the repetition cannot make this flaky.
    /// </summary>
    private const int RaceAttempts = 64;

    [Fact]
    public async Task TwoSavesAtOnce_NeitherFails_AndTheBackupIsStillThePristineOriginal()
    {
        // SaveHosts reads the hosts file (to recover the user's hand-written comments) and rewrites the
        // whole thing, and it decides on the way whether this is the first save and so owes a pristine
        // backup. AtomicFile makes each swap atomic, but not the read-then-write pair and not that
        // decision: unsynchronized, both callers see no backup and both run
        // File.Copy(overwrite: false), so the loser throws an IOException that nothing in SaveHosts
        // handles. Its whole save is abandoned — for the hosts file that means the blocked sites the
        // user just confirmed silently never take effect.
        //
        // Latent rather than reachable today, which is why this ships as a guard rather than a user-
        // facing fix: the tab's [RelayCommand] async command refuses to re-enter while it is running, so
        // two saves cannot overlap from the UI. Save-against-restore CAN overlap (two separate commands,
        // and the modal confirm only covers the prompt, not the Task.Run write), and restore requires an
        // existing backup, so that pairing misses this branch. The gate closes both.
        for (var attempt = 0; attempt < RaceAttempts; attempt++)
        {
            const string original = "# ORIGINAL pristine hosts\n127.0.0.1 originalhost\n";
            var (svc, hosts, dir) = NewServiceWithTempHosts(original);
            try
            {
                // One instance, as in the container: the lock is per-instance, so two services would be
                // a different race and would not prove this one.
                // THIS is the assertion that goes red without the gate: the race rethrows any writer
                // fault, so the losing File.Copy's IOException fails the test here instead of being
                // swallowed. The bound makes a hang a failure rather than a hung run.
                await StartLine.RaceAsync(
                    () => svc.SaveHosts([new HostsEntry { IpAddress = "1.1.1.1", Hostname = "first", IsEnabled = true }]),
                    () => svc.SaveHosts([new HostsEntry { IpAddress = "2.2.2.2", Hostname = "second", IsEnabled = true }]));

                // Green either way today, and kept deliberately: it pins the branch's PURPOSE against the
                // tempting wrong fix for the throw above, which is to flip the copy to overwrite: true.
                // That would make both saves succeed and leave the backup holding SysManager's own
                // output, so "Restore original" would restore the very thing it exists to undo.
                // Named attempt, no path in the message: a failure here is printed in public CI output
                // and the temp directories carry the account name.
                var backup = File.ReadAllText(hosts + ".bak");
                Assert.True(backup == original,
                    $"attempt {attempt}: the backup is no longer the pristine pre-SysManager file, so "
                        + "\"Restore original\" would restore SysManager's own output");
            }
            finally
            {
                try { Directory.Delete(dir, recursive: true); } catch { }
            }
        }
    }

    // ---------- Save writes only over the entries read, and keeps the file's encoding (#2797) ----------

    private static void Remove(string dir)
    {
        try { Directory.Delete(dir, recursive: true); }
        catch (IOException) { /* a scanner holding a file; the temp folder is cleared later */ }
        catch (UnauthorizedAccessException) { /* the same, for a file marked read-only by something else */ }
    }

    private static List<HostsEntry> Localhost() =>
        [new HostsEntry { IpAddress = "127.0.0.1", Hostname = "localhost", IsEnabled = true }];

    [Fact]
    public async Task SaveHosts_OverEntriesTheFileNoLongerHolds_WritesNothing()
    {
        var (svc, hosts, dir) = NewServiceWithTempHosts("127.0.0.1 localhost\n");
        try
        {
            var loaded = HostsFileService.Fingerprint(await svc.ReadHostsAsync());
            File.AppendAllText(hosts, "10.9.9.9 vpn.local\n");   // another program adds a mapping
            var before = File.ReadAllBytes(hosts);

            var outcome = svc.SaveHosts(Localhost(), loaded);

            Assert.Equal(HostsSaveOutcome.ChangedOutside, outcome);
            Assert.Equal(before, File.ReadAllBytes(hosts));
            Assert.False(File.Exists(hosts + ".bak"));
        }
        finally { Remove(dir); }
    }

    [Fact]
    public async Task SaveHosts_OverTheEntriesItRead_Writes_AndKeepsACopyOnlyTheFirstTime()
    {
        var (svc, hosts, dir) = NewServiceWithTempHosts("127.0.0.1 localhost\n");
        try
        {
            var loaded = HostsFileService.Fingerprint(await svc.ReadHostsAsync());

            Assert.Equal(HostsSaveOutcome.SavedAndKeptACopy, svc.SaveHosts(Localhost(), loaded));
            Assert.Equal(HostsSaveOutcome.Saved, svc.SaveHosts(Localhost(), HostsFileService.Fingerprint(Localhost())));
            Assert.Equal("127.0.0.1 localhost\n", File.ReadAllText(hosts + ".bak"));
        }
        finally { Remove(dir); }
    }

    [Fact]
    public async Task SaveHosts_KeepsAFileSavedInTheAnsiCodePage_InIt()
    {
        // Older Notepad and many localised tools save in the ANSI code page. Read as UTF-8, every letter outside ASCII
        // became U+FFFD, and the first save wrote that back, so the comment below lost its ü for good.
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var ansi = PowerShellRunner.AnsiEncoding;
        if (!ansi.IsSingleByte)
            Assert.Skip($"the ANSI code page here is {ansi.CodePage}, which is not one a byte is a letter in");
        const string comment = "# für Spiele blockiert";
        var bytes = ansi.GetBytes(comment + "\r\n127.0.0.1 localhost\r\n");
        Assert.Throws<DecoderFallbackException>(() => new UTF8Encoding(false, true).GetString(bytes));   // not UTF-8
        var (svc, hosts, dir) = NewServiceWithTempHosts("");
        File.WriteAllBytes(hosts, bytes);
        try
        {
            svc.SaveHosts(await svc.ReadHostsAsync());

            var written = ansi.GetString(File.ReadAllBytes(hosts));
            Assert.Contains(comment, written, StringComparison.Ordinal);
            Assert.Contains("localhost", written, StringComparison.Ordinal);
        }
        finally { Remove(dir); }
    }

    [Fact]
    public async Task SaveHosts_KeepsAByteOrderMark_AndWritesNoneWhereThereWasNone()
    {
        var (svc, hosts, dir) = NewServiceWithTempHosts("");
        File.WriteAllBytes(hosts,
            [.. Encoding.UTF8.Preamble, .. Encoding.UTF8.GetBytes("# Größe\n127.0.0.1 localhost\n")]);
        var (plain, plainHosts, plainDir) = NewServiceWithTempHosts("# Größe\n127.0.0.1 localhost\n");
        try
        {
            svc.SaveHosts(await svc.ReadHostsAsync());
            plain.SaveHosts(await plain.ReadHostsAsync());

            var withMark = File.ReadAllBytes(hosts);
            Assert.True(withMark.AsSpan().StartsWith(Encoding.UTF8.Preamble), "the byte order mark was dropped");
            Assert.Contains("# Größe", Encoding.UTF8.GetString(withMark), StringComparison.Ordinal);
            var without = File.ReadAllBytes(plainHosts);
            Assert.False(without.AsSpan().StartsWith(Encoding.UTF8.Preamble), "a byte order mark was added");
            Assert.Contains("# Größe", Encoding.UTF8.GetString(without), StringComparison.Ordinal);
        }
        finally
        {
            Remove(dir);
            Remove(plainDir);
        }
    }

    [Fact]
    public void Decode_ReadsUtf16ByItsMark_AndSplitsLinesAsReadAllLinesDoes()
    {
        var (lines, encoding) = HostsFileService.Decode(
            [.. Encoding.Unicode.Preamble, .. Encoding.Unicode.GetBytes("# a\r\n127.0.0.1 b\nlast\r\n")]);

        Assert.Equal(["# a", "127.0.0.1 b", "last"], lines);
        Assert.Equal(Encoding.Unicode.CodePage, encoding.CodePage);
    }
}
