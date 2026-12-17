// SysManager · SafetyDatabase — curated safety ratings for services and features
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.Collections.Frozen;
using SysManager.Models;

namespace SysManager.Services;

public static class SafetyDatabase
{
    public static (SafetyLevel Level, string Description) GetServiceSafety(string serviceName)
    {
        if (SafeServices.TryGetValue(serviceName, out var safe))
            return (SafetyLevel.Safe, safe);
        if (CautionServices.TryGetValue(serviceName, out var caution))
            return (SafetyLevel.Caution, caution);
        if (CriticalServices.TryGetValue(serviceName, out var critical))
            return (SafetyLevel.Critical, critical);
        return (SafetyLevel.NotRated, NotRatedService);
    }

    public static (SafetyLevel Level, string Description) GetFeatureSafety(string featureName)
    {
        if (SafeFeatures.TryGetValue(featureName, out var safe))
            return (SafetyLevel.Safe, safe);
        if (CautionFeatures.TryGetValue(featureName, out var caution))
            return (SafetyLevel.Caution, caution);
        if (CriticalFeatures.TryGetValue(featureName, out var critical))
            return (SafetyLevel.Critical, critical);
        return (SafetyLevel.NotRated, NotRatedFeature);
    }

    /// <summary>How many services SysManager has rated, of every level.</summary>
    internal static int RatedServiceCount => SafeServices.Count + CautionServices.Count + CriticalServices.Count;

    /// <summary>How many Windows features SysManager has rated, of every level.</summary>
    internal static int RatedFeatureCount => SafeFeatures.Count + CautionFeatures.Count + CriticalFeatures.Count;

    private static readonly FrozenDictionary<string, string> SafeServices = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["DiagTrack"] = "Connected User Experiences and Telemetry — sends diagnostic data to Microsoft. Disabling stops all telemetry.",
        ["dmwappushservice"] = "WAP Push Message Routing — used for telemetry delivery. Safe to disable.",
        ["SysMain"] = "Superfetch — prefetches apps into memory. Unnecessary on SSD, wastes write cycles.",
        ["WSearch"] = "Windows Search Indexer — indexes files for fast search. Disable if you use Everything or don't search in Explorer.",
        ["MapsBroker"] = "Downloaded Maps Manager — background map updates. Safe unless you use Windows Maps.",
        ["lfsvc"] = "Geolocation Service — tracks device location. Disable for privacy unless apps need it.",
        ["RetailDemo"] = "Retail Demo Service — only for store display PCs. Always safe to disable.",
        ["wisvc"] = "Windows Insider Service — only needed if in Insider Program.",
        ["Fax"] = "Windows Fax — only needed if you send faxes through a modem.",
        ["XblAuthManager"] = "Xbox Live Auth Manager — only needed for Xbox/Game Pass features.",
        ["XblGameSave"] = "Xbox Live Game Save — only needed for Xbox cloud saves.",
        ["XboxGipSvc"] = "Xbox Accessory Management — only needed for Xbox controllers via Xbox app.",
        ["XboxNetApiSvc"] = "Xbox Live Networking — only needed for Xbox multiplayer.",
        ["WMPNetworkSvc"] = "Windows Media Player Network Sharing — legacy media sharing. Rarely needed.",
        ["AxInstSV"] = "ActiveX Installer — legacy IE component. Not needed on modern browsers.",
        ["RemoteRegistry"] = "Remote Registry — allows remote registry editing. Security risk if enabled.",
        ["TrkWks"] = "Distributed Link Tracking Client — tracks NTFS links across network. Rarely needed.",
        ["WerSvc"] = "Windows Error Reporting — sends crash reports to Microsoft.",
        ["PhoneSvc"] = "Phone Service — manages telephony state. Not needed on desktops.",
        // The gaming advice calls this one, and WbioSrvc under Caution, safe to disable; with no rating here, Disable
        // refused both (#2611).
        ["lmhosts"] = "TCP/IP NetBIOS Helper — finds older PCs and printers by name on a local network. Not needed on most home networks.",
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<string, string> CautionServices = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["wuauserv"] = "Windows Update — handles updates. Disabling prevents security patches. Only disable temporarily.",
        ["Spooler"] = "Print Spooler — required for printing. Disable only if you never print.",
        ["BITS"] = "Background Intelligent Transfer — used by Windows Update and Store. Disabling may break updates.",
        ["Themes"] = "Themes — provides visual themes. Disabling gives classic look but saves minimal resources.",
        ["AudioSrv"] = "Windows Audio — disabling removes all sound. Only disable on headless servers.",
        ["Dhcp"] = "DHCP Client — auto-assigns IP. Disable only with static IP configured.",
        ["Dnscache"] = "DNS Client — caches DNS lookups. Disabling slows browsing.",
        ["EventLog"] = "Windows Event Log — disabling prevents all logging. Bad for troubleshooting.",
        ["LanmanServer"] = "Server — SMB file sharing. Disable if you don't share files on network.",
        ["LanmanWorkstation"] = "Workstation — SMB client. Disable if you don't access network shares.",
        ["Schedule"] = "Task Scheduler — many system tasks depend on this. Disabling can break maintenance.",
        ["WbioSrvc"] = "Windows Biometric Service — fingerprint and face sign-in (Windows Hello). Disable only if you sign in without them.",
        // Rated safe as touchscreen-only, but on a desktop turning it off took typing in Start's search box, the emoji
        // panel and clipboard history with it (#3676).
        ["TabletInputService"] = "Touch Keyboard and Handwriting — on Windows 10 and some Windows 11 builds it also runs the emoji panel (Win+.), clipboard history (Win+V), the candidate window for Chinese, Japanese and Korean input, and typing in Start's search box. Disable only if you use none of them.",
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<string, string> CriticalServices = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["RpcSs"] = "Remote Procedure Call — core Windows IPC. System will not function without it.",
        ["RpcEptMapper"] = "RPC Endpoint Mapper — required by RPC. Do not disable.",
        ["DcomLaunch"] = "DCOM Server Process Launcher — core component. Breaking this crashes Windows.",
        ["LSM"] = "Local Session Manager — manages user sessions. Disabling prevents login.",
        ["SamSs"] = "Security Accounts Manager — stores security credentials. Critical for authentication.",
        ["WinDefend"] = "Windows Defender Antivirus — primary security layer. Do not disable without replacement.",
        ["mpssvc"] = "Windows Defender Firewall — network protection. Disabling exposes all ports.",
        ["BFE"] = "Base Filtering Engine — core firewall engine. Required by Windows Firewall.",
        ["CryptSvc"] = "Cryptographic Services — handles certificates, Windows Update signatures. Breaking halts updates.",
        ["lsass"] = "Local Security Authority — authentication core. Cannot be disabled.",
        ["Winmgmt"] = "Windows Management Instrumentation — WMI is used by most management tools.",
        ["PlugPlay"] = "Plug and Play — device detection. Disabling breaks hardware recognition.",
        ["Power"] = "Power — manages power policy. Disabling causes unpredictable behavior.",
        ["ProfSvc"] = "User Profile Service — loads user profiles. Disabling prevents login.",
        ["nsi"] = "Network Store Interface — network connectivity core.",
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<string, string> SafeFeatures = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["Internet-Explorer-Optional-amd64"] = "Legacy IE compatibility in Edge. Not needed unless you use old enterprise sites.",
        ["MediaPlayback"] = "Media Features — holds Windows Media Player Legacy, so turning it off turns that player off too.",
        ["WindowsMediaPlayer"] = "Windows Media Player Legacy — the older player. The newer Media Player app does not need it.",
        ["Printing-XPSServices-Features"] = "XPS Document Writer — rarely used virtual printer.",
        ["Printing-PrintToPDFServices-Features"] = "Microsoft Print to PDF — useful but can reinstall if needed.",
        ["WorkFolders-Client"] = "Work Folders — enterprise file sync. Not needed for personal use.",
        ["MicrosoftWindowsPowerShellV2Root"] = "PowerShell 2.0 — legacy version, security risk. Use PowerShell 7+.",
        ["MicrosoftWindowsPowerShellV2"] = "PowerShell 2.0 Engine — legacy, unnecessary with modern PS.",
        ["MSRDC-Infrastructure"] = "Remote Differential Compression API Support — lets other programs sync files by sending only what changed.",
        ["TelnetClient"] = "Telnet Client — insecure protocol. Use SSH instead.",
        ["TFTP"] = "TFTP Client — trivial file transfer. Rarely needed.",
        ["DirectPlay"] = "DirectPlay — legacy gaming API. Only needed for very old games.",
        ["SimpleTCP"] = "Simple TCP/IP Services — echo, daytime servers. Never needed on workstations.",
        ["SMB1Protocol"] = "SMB 1.0 — insecure file sharing protocol. Disable unless connecting to ancient NAS.",
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<string, string> CautionFeatures = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["NetFx4-AdvSrvs"] = ".NET Framework 4.x Advanced Services — some apps depend on this.",
        ["NetFx3"] = ".NET Framework 3.5 — needed by some older applications.",
        ["SearchEngine-Client-Package"] = "Windows Search — disabling removes Start menu and Explorer search.",
        ["Printing-Foundation-Features"] = "Print and Document Services — needed for any printing.",
        ["SmbDirect"] = "SMB Direct (RDMA) — high-speed file transfer. Only needed with RDMA NICs.",
        ["WCF-Services45"] = "WCF Services — .NET communication framework. Some enterprise apps need it.",
        ["Microsoft-Windows-Subsystem-Linux"] = "WSL — Windows Subsystem for Linux. Needed by developers using Linux tools.",
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenDictionary<string, string> CriticalFeatures = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["Microsoft-Hyper-V-All"] = "Hyper-V — virtualization platform. Required by Docker, WSL2, Android Emulator.",
        ["Microsoft-Hyper-V"] = "Hyper-V core. Disabling breaks all VM-based tools.",
        ["VirtualMachinePlatform"] = "Virtual Machine Platform — required by WSL2 and Hyper-V.",
        ["HypervisorPlatform"] = "Windows Hypervisor Platform — needed by third-party VMs (VirtualBox, etc).",
        ["Containers"] = "Windows Containers — used by Docker. Disabling breaks container workloads.",
        ["Containers-DisposableClientVM"] = "Windows Sandbox — isolated test environment. Useful for security.",
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    // Below the lists they count, because static fields are set in the order they are written: above them, the counts
    // would read lists that do not exist yet.

    /// <summary>What a service SysManager has not rated says on hover: who does not know, and what follows from it.</summary>
    private static readonly string NotRatedService =
        $"SysManager has not rated this service. It is not one of the {RatedServiceCount} services SysManager has checked, "
        + "so it does not know whether turning it off is safe, and it will not turn it off for you. Most services like this "
        + "are part of Windows or came with a program you use.";

    /// <summary>What a Windows feature SysManager has not rated says on hover. Turning one on or off is still offered.</summary>
    private static readonly string NotRatedFeature =
        $"SysManager has not rated this feature. It is not one of the {RatedFeatureCount} features SysManager has checked, "
        + "so look up what it does before you turn it on or off.";
}
