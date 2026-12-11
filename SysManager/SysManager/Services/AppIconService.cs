// SysManager · AppIconService — downloads and caches app icons from the internet
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Collections.Frozen;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows.Media.Imaging;
using Serilog;
using SysManager.Helpers;

namespace SysManager.Services;

/// <summary>
/// Downloads application icons (favicons) from the internet and caches them locally.
/// Uses the Google favicon service to retrieve PNGs for any domain.
/// Falls back gracefully when no icon is available or no internet connection exists.
///
/// <para>The HTTP transport is injectable (an <see cref="HttpMessageHandler"/>),
/// so the download path can be unit-tested with a stubbed handler instead of
/// hitting the live internet.</para>
/// </summary>
public sealed class AppIconService
{
    // Instance fields, resolved from an injectable directory — NOT static readonly.
    // Environment.GetFolderPath goes through the Win32 known-folder API and ignores the
    // LOCALAPPDATA environment variable, so a static path cannot be redirected by any test, not even
    // one in a child process. Held statically, these two made AppIconServiceTests write to the
    // user's REAL profile: five tests call SetNetworkFetchEnabled, which persists, so the suite
    // silently overwrote whatever icon-fetch preference the user had chosen and left it at whatever
    // the last-executing test set (xUnit does not guarantee order). Same defect as
    // SpeedTestHistoryService, whose tests deleted the user's speed-test history.
    private readonly string _cacheDir;
    private readonly string _settingsPath;

    private readonly HttpClient _http;

    /// <summary>
    /// Whether the service may fetch icons over the network (from the Google favicon
    /// service). Defaults to <c>false</c> to honour the app's local-first / no-cloud
    /// promise — the Bulk Installer renders without web icons unless the user opts in.
    /// Cached icons (already on disk) are always loaded regardless of this flag, since
    /// reading them touches no network. Persisted so the choice survives restarts.
    /// </summary>
    public bool NetworkFetchEnabled { get; private set; }

    /// <summary>The fetch-preference file name, also registered in <see cref="ProfileService"/>'s catalog.</summary>
    internal const string FileName = "icon-fetch.json";

    /// <summary>
    /// Creates the service. Pass a custom <paramref name="handler"/> (e.g. a stub)
    /// to redirect the download transport in tests; production uses the default
    /// handler with a 5-second timeout.
    /// </summary>
    /// <param name="handler">HTTP transport. Null uses the default handler.</param>
    /// <param name="configDir">
    /// Where the icon cache and the fetch preference live. Null uses
    /// <c>%LocalAppData%\SysManager</c>, which is correct in production; tests MUST pass a temp
    /// directory, or they operate on the user's real preference and icon cache.
    /// </param>
    public AppIconService(HttpMessageHandler? handler = null, string? configDir = null)
    {
        var root = configDir ?? AppDataFolders.Local;
        _cacheDir = Path.Combine(root, "IconCache");
        _settingsPath = Path.Combine(root, FileName);

        _http = handler is null ? new HttpClient() : new HttpClient(handler);
        _http.Timeout = TimeSpan.FromSeconds(5);
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("SysManager/1.0");
        NetworkFetchEnabled = LoadPreference();
    }

    /// <summary>
    /// Enables or disables network icon fetching and persists the choice. Returns false when the choice could not be
    /// saved, so it lasts only until SysManager closes. Disabling does not delete already-cached icons.
    /// </summary>
    /// <remarks>
    /// It returned the flag it had just set, whether or not the file was written, and the next start loaded the old
    /// choice and fetched icons for someone who had switched it off (#2833).
    /// </remarks>
    public bool SetNetworkFetchEnabled(bool enabled)
    {
        NetworkFetchEnabled = enabled;
        return SavePreference(enabled);
    }

    private bool LoadPreference()
    {
        try
        {
            if (!File.Exists(_settingsPath)) return false; // default: no network
            return TryParse(File.ReadAllText(_settingsPath)) ?? false;
        }
        catch (IOException ex) { Log.Debug(ex, "Icon-fetch preference read failed"); return false; }
        catch (UnauthorizedAccessException ex) { Log.Debug(ex, "Icon-fetch preference read denied"); return false; }
    }

    /// <summary>Whether <paramref name="json"/> lets the icons be fetched, or null when it is not the preference.</summary>
    internal static bool? TryParse(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<IconFetchPreference>(json)?.NetworkFetchEnabled;
        }
        catch (JsonException ex) { Log.Debug(ex, "Icon-fetch preference malformed"); return null; }
    }

    private bool SavePreference(bool enabled)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_settingsPath)!);
            AtomicFile.WriteAllText(_settingsPath, JsonSerializer.Serialize(new IconFetchPreference(enabled)));
            return true;
        }
        catch (IOException ex) { Log.Debug(ex, "Icon-fetch preference write failed"); }
        catch (UnauthorizedAccessException ex) { Log.Debug(ex, "Icon-fetch preference write denied"); }
        return false;
    }

    private sealed record IconFetchPreference(bool NetworkFetchEnabled);

    /// <summary>
    /// Gets the icon for an application by its winget ID.
    /// Returns a cached icon if available, otherwise downloads from the internet.
    /// Returns null if the icon cannot be obtained.
    /// </summary>
    public async Task<BitmapImage?> GetIconAsync(string appId, CancellationToken ct = default)
    {
        // The saved icon is named for the address it came from, and an app that is no longer mapped shows none: the
        // file was named for the app alone and returned before the mapping was looked at, so GitHub's logo stayed next
        // to PowerToys once its mapping was fixed (#3346).
        DeleteUnnamedCache(appId);
        if (!AppDomains.TryGetValue(appId, out var domain)) return null;
        var cachePath = Path.Combine(_cacheDir, $"{SanitizeFileName(appId)}@{SanitizeFileName(domain)}.png");

        // Return cached icon if it exists and is not empty. If the file is present
        // but fails to decode (truncated/corrupt download), delete it so we re-download
        // instead of being permanently poisoned by the bad cache entry.
        if (File.Exists(cachePath) && new FileInfo(cachePath).Length > 0)
        {
            var cachedIcon = LoadFromFile(cachePath);
            if (cachedIcon is not null) return cachedIcon;
            try { File.Delete(cachePath); }
            catch (IOException ex) { Log.Debug(ex, "Could not delete corrupt icon cache for {AppId}", appId); }
            catch (UnauthorizedAccessException ex) { Log.Debug(ex, "Could not delete corrupt icon cache for {AppId}", appId); }
        }

        // No cached copy. A network fetch only happens when the user has opted in —
        // otherwise we return null and the list renders without a web icon, keeping the
        // local-first / no-cloud promise intact.
        if (!NetworkFetchEnabled) return null;

        var url = FaviconUrl(domain);

        try
        {
            var bytes = await _http.GetByteArrayAsync(url, ct).ConfigureAwait(false);
            if (bytes.Length == 0) return null;

            Directory.CreateDirectory(_cacheDir);
            await AtomicFile.WriteAllBytesAsync(cachePath, bytes, ct).ConfigureAwait(false);
            return LoadFromFile(cachePath);
        }
        catch (HttpRequestException ex)
        {
            Log.Debug(ex, "Icon download failed for {AppId}", appId);
            return null;
        }
        catch (TaskCanceledException ex)
        {
            Log.Debug(ex, "Icon download timed out or was cancelled for {AppId}", appId);
            return null;
        }
        catch (IOException ex)
        {
            Log.Debug(ex, "Could not write icon cache for {AppId}", appId);
            return null;
        }
        catch (UnauthorizedAccessException ex)
        {
            Log.Debug(ex, "Could not write icon cache (access denied) for {AppId}", appId);
            return null;
        }
    }

    private static string FaviconUrl(string domain) => $"https://www.google.com/s2/favicons?domain={domain}&sz=32";

    /// <summary>Removes an icon saved by an earlier version, named for the app alone, which nothing reads now.</summary>
    private void DeleteUnnamedCache(string appId)
    {
        var old = Path.Combine(_cacheDir, $"{SanitizeFileName(appId)}.png");
        if (!File.Exists(old)) return;
        try { File.Delete(old); }
        catch (IOException ex) { Log.Debug(ex, "Could not delete an old icon cache for {AppId}", appId); }
        catch (UnauthorizedAccessException ex) { Log.Debug(ex, "Could not delete an old icon cache for {AppId}", appId); }
    }

    private static BitmapImage? LoadFromFile(string path)
    {
        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.UriSource = new Uri(path, UriKind.Absolute);
            bitmap.DecodePixelWidth = 32;
            bitmap.DecodePixelHeight = 32;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch (Exception ex) when (ex is NotSupportedException or IOException or UriFormatException
                                      or System.IO.FileFormatException
                                      or System.Runtime.InteropServices.ExternalException)
        {
            // Corrupt/unreadable cache file, unsupported image format, or WIC codec failure — skip gracefully.
            Log.Debug(ex, "Could not load cached icon from {Path}", path);
            return null;
        }
    }

    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return string.Concat(name.Select(c => Array.IndexOf(invalid, c) >= 0 ? '_' : c));
    }

    /// <summary>
    /// Maps winget package IDs to their associated website domain for favicon retrieval.
    /// </summary>
    /// <remarks>
    /// Bare hosts only, whose own favicon is the app's: the favicon service goes by the host, and PowerToys, mapped
    /// to a GitHub page, got GitHub's logo, and Chrome, mapped to a Google page, Google's (#3346). An app with no such
    /// host is left out and shows its category's symbol.
    /// </remarks>
    private static readonly FrozenDictionary<string, string> AppDomains = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        // Browsers
        ["Mozilla.Firefox"] = "mozilla.org",
        ["Brave.Brave"] = "brave.com",
        ["Vivaldi.Vivaldi"] = "vivaldi.com",

        // Communication
        ["Discord.Discord"] = "discord.com",
        ["SlackTechnologies.Slack"] = "slack.com",
        ["Zoom.Zoom"] = "zoom.us",
        ["Telegram.TelegramDesktop"] = "telegram.org",
        ["WhatsApp.WhatsApp"] = "whatsapp.com",
        ["Microsoft.Teams"] = "teams.microsoft.com",

        // Media
        ["VideoLAN.VLC"] = "videolan.org",
        ["Spotify.Spotify"] = "spotify.com",
        ["PeterPawlowski.foobar2000"] = "foobar2000.org",

        // Development
        ["Microsoft.VisualStudioCode"] = "code.visualstudio.com",
        ["Git.Git"] = "git-scm.com",
        ["OpenJS.NodeJS.LTS"] = "nodejs.org",
        ["Python.Python.3.12"] = "python.org",

        // Utilities
        ["7zip.7zip"] = "7-zip.org",
        ["Notepad++.Notepad++"] = "notepad-plus-plus.org",
        ["voidtools.Everything"] = "voidtools.com",
        ["RARLab.WinRAR"] = "win-rar.com",
        ["ShareX.ShareX"] = "getsharex.com",
        ["Greenshot.Greenshot"] = "getgreenshot.org",
        ["JAMSoftware.TreeSize.Free"] = "jam-software.com",

        // Gaming
        ["Valve.Steam"] = "store.steampowered.com",
        ["EpicGames.EpicGamesLauncher"] = "epicgames.com",
        ["GOG.Galaxy"] = "gog.com",

        // Security
        ["Bitwarden.Bitwarden"] = "bitwarden.com",
        ["Malwarebytes.Malwarebytes"] = "malwarebytes.com",

        // Office & Productivity
        ["TheDocumentFoundation.LibreOffice"] = "libreoffice.org",
        ["Obsidian.Obsidian"] = "obsidian.md",
        ["Notion.Notion"] = "notion.so",
        ["Adobe.Acrobat.Reader.64-bit"] = "adobe.com",

        // Creativity
        ["OBSProject.OBSStudio"] = "obsproject.com",
        ["GIMP.GIMP"] = "gimp.org",
        ["Audacity.Audacity"] = "audacityteam.org",
        ["BlenderFoundation.Blender"] = "blender.org",

        // Networking & VPN
        ["qBittorrent.qBittorrent"] = "qbittorrent.org",
        ["ProtonTechnologies.ProtonVPN"] = "protonvpn.com",
        ["WireGuard.WireGuard"] = "wireguard.com",
        ["SimonTatham.PuTTY"] = "putty.org",

        // Runtimes & Frameworks
        ["Microsoft.DotNet.DesktopRuntime.8"] = "dotnet.microsoft.com",
        ["Microsoft.VCRedist.2015+.x64"] = "microsoft.com",
        ["Oracle.JavaRuntimeEnvironment"] = "java.com",
        ["Microsoft.DirectX"] = "microsoft.com",
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);
}
