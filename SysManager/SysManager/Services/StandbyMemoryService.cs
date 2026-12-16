// SysManager · StandbyMemoryService
// Author: laurentiu021 · https://github.com/laurentiu021/SystemManager
// License: MIT

using System.ComponentModel;
using System.Runtime.InteropServices;
using Serilog;
using SysManager.Models;

namespace SysManager.Services;

/// <summary>
/// Reads physical-memory stats (no admin) and purges the Windows standby memory list
/// (the same thing ISLC / RAMMap do). Purging is non-destructive: the standby list holds
/// clean, disk-backed file cache, so clearing it loses no data — Windows simply re-reads
/// from disk on next access. The purge requires an elevated token with
/// <c>SeProfileSingleProcessPrivilege</c> enabled; without it, it cleanly reports "needs
/// administrator" rather than silently failing.
/// </summary>
public sealed partial class StandbyMemoryService
{
    /// <summary>Read total / available / load%. Works without elevation.</summary>
    public MemoryStatus GetMemoryStatus()
    {
        var statex = new NativeMethods.MEMORYSTATUSEX
        {
            dwLength = (uint)Marshal.SizeOf<NativeMethods.MEMORYSTATUSEX>(),
        };
        try
        {
            if (!NativeMethods.GlobalMemoryStatusEx(ref statex))
            {
                Log.Debug("GlobalMemoryStatusEx failed: {Code}", Marshal.GetLastPInvokeError());
                return MemoryStatus.Empty;
            }
            var (free, standby) = ReadMemoryLists();
            return new MemoryStatus(statex.ullTotalPhys, statex.ullAvailPhys, statex.dwMemoryLoad, free, standby);
        }
        catch (DllNotFoundException ex) { Log.Warning("Memory status unavailable: {Error}", ex.Message); return MemoryStatus.Empty; }
    }

    /// <summary>
    /// The free and zero lists together, and the standby list at every priority, in bytes, or nulls when Windows will not
    /// say. Read by any user, elevated or not.
    /// </summary>
    /// <remarks>
    /// The same lists RAMMap shows: <c>NtQuerySystemInformation</c> with <c>SystemMemoryListInformation</c>, the class the
    /// purge itself is set through. Their sum is what <c>GlobalMemoryStatusEx</c> calls available (#2768).
    /// </remarks>
    private static (ulong? Free, ulong? Standby) ReadMemoryLists()
    {
        try
        {
            var status = NativeMethods.NtQuerySystemInformation(NativeMethods.SystemMemoryListInformation,
                out var lists, Marshal.SizeOf<NativeMethods.SYSTEM_MEMORY_LIST_INFORMATION>(), out _);
            if (status != NativeMethods.StatusSuccess)
            {
                Log.Debug("The memory lists could not be read (NTSTATUS 0x{Status:X8})", status);
                return (null, null);
            }

            var page = (ulong)Environment.SystemPageSize;
            ulong standby = 0;
            foreach (var pages in lists.StandbyPagesByPriority) standby += (ulong)pages;
            return (((ulong)lists.ZeroPageCount + (ulong)lists.FreePageCount) * page, standby * page);
        }
        catch (DllNotFoundException ex)
        {
            Log.Debug("The memory lists could not be read: {Error}", ex.Message);
            return (null, null);
        }
    }

    /// <summary>
    /// Enable the required privilege and purge the standby list. Returns true on success;
    /// otherwise sets <paramref name="error"/> (typically "needs administrator").
    /// </summary>
    public bool TryPurgeStandbyList(out string error) => TryPurgeStandbyList(PurgeStandbyList, out error);

    /// <summary>
    /// <see cref="TryPurgeStandbyList(out string)"/> with the purge itself given by <paramref name="purge"/>, which
    /// returns an NTSTATUS, so a test can see the privilege's state around it without emptying the real list.
    /// </summary>
    /// <remarks>
    /// The privilege is enabled for the purge and put back as it was right after. It used to stay enabled for the rest
    /// of the elevated process's life, and every program SysManager started after a purge (PowerShell, winget, DISM,
    /// SFC, Explorer) got a copy of the token with it on.
    /// </remarks>
    internal static bool TryPurgeStandbyList(Func<int> purge, out string error)
    {
        error = "";
        ProfilePrivilege privilege;
        try
        {
            privilege = ProfilePrivilege.Enable();
        }
        catch (UnauthorizedAccessException ex) { error = ex.Message; return false; }
        catch (Win32Exception ex) { error = $"Could not enable the required privilege ({ex.Message})."; return false; }
        catch (DllNotFoundException ex) { error = $"Memory API unavailable: {ex.Message}"; return false; }

        using (privilege)
        {
            try
            {
                int status = purge();
                if (status != NativeMethods.StatusSuccess)
                {
                    error = status == NativeMethods.StatusPrivilegeNotHeld
                        ? "Purging the standby list requires administrator rights."
                        : $"The system rejected the purge (NTSTATUS 0x{status:X8}).";
                    return false;
                }
                return true;
            }
            catch (DllNotFoundException ex) { error = $"Memory API unavailable: {ex.Message}"; return false; }
        }
    }

    private static int PurgeStandbyList()
    {
        IntPtr buffer = Marshal.AllocHGlobal(sizeof(int));
        try
        {
            Marshal.WriteInt32(buffer, NativeMethods.MemoryPurgeStandbyList);
            return NativeMethods.NtSetSystemInformation(NativeMethods.SystemMemoryListInformation, buffer, sizeof(int));
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    /// <summary>
    /// Whether SeProfileSingleProcessPrivilege is enabled on SysManager's own token now; null when the token cannot be
    /// asked.
    /// </summary>
    internal static bool? IsProfilePrivilegeEnabled()
    {
        if (!NativeMethods.OpenProcessToken(NativeMethods.GetCurrentProcess(), NativeMethods.TOKEN_QUERY, out var raw))
            return null;
        using var token = new Microsoft.Win32.SafeHandles.SafeAccessTokenHandle(raw);
        if (!NativeMethods.LookupPrivilegeValue(null, ProfilePrivilege.Name, out var luid)) return null;
        var set = new NativeMethods.PRIVILEGE_SET { PrivilegeCount = 1, Control = 0, Luid = luid };
        return NativeMethods.PrivilegeCheck(token, ref set, out var enabled) ? enabled : null;
    }

    /// <summary>
    /// SeProfileSingleProcessPrivilege enabled on SysManager's own token for as long as this is held; disposing it puts
    /// the privilege back as it was.
    /// </summary>
    private sealed class ProfilePrivilege : IDisposable
    {
        internal const string Name = "SeProfileSingleProcessPrivilege";

        private readonly Microsoft.Win32.SafeHandles.SafeAccessTokenHandle _token;
        private NativeMethods.TOKEN_PRIVILEGES _previous;

        private ProfilePrivilege(Microsoft.Win32.SafeHandles.SafeAccessTokenHandle token,
            NativeMethods.TOKEN_PRIVILEGES previous)
        {
            _token = token;
            _previous = previous;
        }

        internal static ProfilePrivilege Enable()
        {
            if (!NativeMethods.OpenProcessToken(NativeMethods.GetCurrentProcess(),
                    NativeMethods.TOKEN_QUERY | NativeMethods.TOKEN_ADJUST_PRIVILEGES, out IntPtr raw))
                throw new Win32Exception(Marshal.GetLastPInvokeError(), "OpenProcessToken failed.");
            var token = new Microsoft.Win32.SafeHandles.SafeAccessTokenHandle(raw);
            var handedOver = false;

            try
            {
                if (!NativeMethods.LookupPrivilegeValue(null, Name, out NativeMethods.LUID luid))
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), "LookupPrivilegeValue failed.");

                var privileges = new NativeMethods.TOKEN_PRIVILEGES
                {
                    PrivilegeCount = 1,
                    Luid = luid,
                    Attributes = NativeMethods.SE_PRIVILEGE_ENABLED,
                };

                // AdjustTokenPrivileges returns true even when the privilege isn't held —
                // the real signal is GetLastError == ERROR_NOT_ALL_ASSIGNED. The state before is kept, so that it is
                // the state put back: a privilege that was already on stays on.
                if (!NativeMethods.AdjustTokenPrivileges(token, false, ref privileges,
                        (uint)Marshal.SizeOf<NativeMethods.TOKEN_PRIVILEGES>(), out var previous, out _))
                    throw new Win32Exception(Marshal.GetLastPInvokeError(), "AdjustTokenPrivileges failed.");

                int lastError = Marshal.GetLastPInvokeError();
                if (lastError == NativeMethods.ERROR_NOT_ALL_ASSIGNED)
                    throw new UnauthorizedAccessException("Purging the standby list requires administrator rights.");
                if (lastError != NativeMethods.ERROR_SUCCESS)
                    throw new Win32Exception(lastError, "AdjustTokenPrivileges reported an error.");

                handedOver = true;
                return new ProfilePrivilege(token, previous);
            }
            finally
            {
                if (!handedOver) token.Dispose();
            }
        }

        public void Dispose()
        {
            // A previous state with no entry means nothing changed (the privilege was on already).
            if (_previous.PrivilegeCount > 0
                && !NativeMethods.AdjustTokenPrivileges(_token, false, ref _previous, 0, IntPtr.Zero, IntPtr.Zero))
            {
                Log.Warning("The standby purge's privilege could not be put back. (Win32 {Error})",
                    Marshal.GetLastPInvokeError());
            }
            _token.Dispose();
        }
    }

    private static partial class NativeMethods
    {
        internal const int StatusSuccess = 0;
        internal const int StatusPrivilegeNotHeld = unchecked((int)0xC0000061);
        internal const int SystemMemoryListInformation = 80;
        internal const int MemoryPurgeStandbyList = 4;
        internal const uint TOKEN_QUERY = 0x0008;
        internal const uint TOKEN_ADJUST_PRIVILEGES = 0x0020;
        internal const uint SE_PRIVILEGE_ENABLED = 0x00000002;
        internal const int ERROR_SUCCESS = 0;
        internal const int ERROR_NOT_ALL_ASSIGNED = 1300;

        [StructLayout(LayoutKind.Sequential)]
        internal struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        /// <summary>The page counts of each memory list, as <c>SystemMemoryListInformation</c> returns them.</summary>
        [StructLayout(LayoutKind.Sequential)]
        internal struct SYSTEM_MEMORY_LIST_INFORMATION
        {
            public nuint ZeroPageCount;
            public nuint FreePageCount;
            public nuint ModifiedPageCount;
            public nuint ModifiedNoWritePageCount;
            public nuint BadPageCount;
            public StandbyByPriority StandbyPagesByPriority;
            public StandbyByPriority RepurposedPagesByPriority;
            public nuint ModifiedPageCountPageFile;
        }

        /// <summary>One page count for each of the eight standby priorities.</summary>
        [System.Runtime.CompilerServices.InlineArray(8)]
        internal struct StandbyByPriority
        {
            private nuint _first;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct LUID
        {
            public uint LowPart;
            public int HighPart;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct TOKEN_PRIVILEGES
        {
            public uint PrivilegeCount;
            public LUID Luid;
            public uint Attributes;
        }

        [LibraryImport("ntdll.dll")]
        internal static partial int NtSetSystemInformation(int systemInformationClass, IntPtr systemInformation, int systemInformationLength);

        [LibraryImport("ntdll.dll")]
        internal static partial int NtQuerySystemInformation(int systemInformationClass,
            out SYSTEM_MEMORY_LIST_INFORMATION systemInformation, int systemInformationLength, out int returnLength);

        [LibraryImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

        [LibraryImport("kernel32.dll")]
        internal static partial IntPtr GetCurrentProcess();

        [LibraryImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

        // LookupPrivilegeValue has A/W variants → pin the W entry point explicitly.
        [LibraryImport("advapi32.dll", EntryPoint = "LookupPrivilegeValueW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool LookupPrivilegeValue(string? lpSystemName, string lpName, out LUID lpLuid);

        [LibraryImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool AdjustTokenPrivileges(
            Microsoft.Win32.SafeHandles.SafeAccessTokenHandle tokenHandle,
            [MarshalAs(UnmanagedType.Bool)] bool disableAllPrivileges,
            ref TOKEN_PRIVILEGES newState,
            uint bufferLength,
            IntPtr previousState,
            IntPtr returnLength);

        [LibraryImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool AdjustTokenPrivileges(
            Microsoft.Win32.SafeHandles.SafeAccessTokenHandle tokenHandle,
            [MarshalAs(UnmanagedType.Bool)] bool disableAllPrivileges,
            ref TOKEN_PRIVILEGES newState,
            uint bufferLength,
            out TOKEN_PRIVILEGES previousState,
            out uint returnLength);

        [StructLayout(LayoutKind.Sequential)]
        internal struct PRIVILEGE_SET
        {
            public uint PrivilegeCount;
            public uint Control;
            public LUID Luid;
            public uint Attributes;
        }

        [LibraryImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static partial bool PrivilegeCheck(
            Microsoft.Win32.SafeHandles.SafeAccessTokenHandle clientToken,
            ref PRIVILEGE_SET requiredPrivileges,
            [MarshalAs(UnmanagedType.Bool)] out bool pfResult);
    }
}
