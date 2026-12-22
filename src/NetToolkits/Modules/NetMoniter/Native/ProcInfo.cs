using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace NetToolkits.Modules.NetMoniter.Native;

/// <summary>
/// Thin wrappers around the Win32 process / privilege APIs used by NetToolkits.
/// </summary>
internal static class ProcInfo
{
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const int PROCESS_QUERY_INFORMATION = 0x0400;

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public uint Low;
        public uint High;
        public ulong ToUInt64() => ((ulong)High << 32) | Low;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool QueryFullProcessImageNameW(IntPtr handle, uint flags, StringBuilder buffer, ref int size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(IntPtr handle, out FILETIME creation, out FILETIME exit, out FILETIME kernel, out FILETIME user);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool LookupPrivilegeValueW(string? host, string name, out long luid);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TOKEN_PRIVILEGES state, int length, IntPtr previous, IntPtr returnLength);

    [StructLayout(LayoutKind.Sequential)]
    private struct TOKEN_PRIVILEGES
    {
        public int PrivilegeCount;
        public long Luid;
        public int Attributes;
    }

    /// <summary>Enables SeDebugPrivilege so protected processes can be inspected (administrators only).</summary>
    public static bool EnableDebugPrivilege()
    {
        IntPtr token;
        if (!(OpenProcessToken(GetCurrentProcess(), 0x28 /*ADJUST_PRIVILEGES|QUERY*/, out token) != IntPtr.Zero)) return false;
        try
        {
            long luid;
            if (LookupPrivilegeValueW(null, "SeDebugPrivilege", out luid) != true) return false;
            var tp = new TOKEN_PRIVILEGES { PrivilegeCount = 1, Luid = luid, Attributes = 0x2 };
            AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
            return true;
        }
        finally
        {
            CloseHandle(token);
        }
    }

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    public static string GetImagePath(int pid)
    {
        if (pid <= 0) return string.Empty;
        if (pid == 4) return @"C:\Windows\System32\ntoskrnl.exe";
        IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return string.Empty;
        try
        {
            var sb = new StringBuilder(1024);
            int size = sb.Capacity;
            return QueryFullProcessImageNameW(h, 0, sb, ref size) ? sb.ToString(0, size) : string.Empty;
        }
        finally
        {
            CloseHandle(h);
        }
    }

    public static DateTime GetStartTime(int pid)
    {
        IntPtr h = OpenProcess(PROCESS_QUERY_INFORMATION, false, pid);
        if (h == IntPtr.Zero) h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h == IntPtr.Zero) return DateTime.MinValue;
        try
        {
            if (!GetProcessTimes(h, out FILETIME creation, out _, out _, out _)) return DateTime.MinValue;
            long ft = (long)creation.ToUInt64();
            if (ft <= 0) return DateTime.MinValue;
            try { return DateTime.FromFileTimeUtc(ft).ToLocalTime(); }
            catch { return DateTime.MinValue; }
        }
        finally
        {
            CloseHandle(h);
        }
    }

    /// <summary>Builds a stable identity for a running process (guards against pid reuse).</summary>
    public static ProcessIdentity GetIdentity(int pid)
    {
        string path = GetImagePath(pid);
        DateTime start = path.Length > 0 ? GetStartTime(pid) : DateTime.MinValue;
        string name = path.Length > 0 ? System.IO.Path.GetFileName(path) : $"PID {pid}";
        return new ProcessIdentity(pid, name, path, start);
    }

    /// <summary>Display name without ".exe" suffix, or a fallback for kernel/system pids.</summary>
    public static string PrettyName(string fileName, int pid)
    {
        if (pid == 0) return "System Idle";
        if (pid == 4) return "System";
        if (string.IsNullOrEmpty(fileName)) return pid > 0 ? $"PID {pid}" : "Unknown";
        return fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? fileName[..^4] : fileName;
    }
}

internal sealed record ProcessIdentity(int Pid, string FileName, string ExePath, DateTime StartTime);
