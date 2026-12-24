using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace NetToolkits.Modules.NetMoniter.Native;

/// <summary>Process parent lookups through the Win32 toolhelp snapshot.</summary>
internal static class ProcessTree
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public IntPtr th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    private const uint TH32CS_SNAPPROCESS = 0x00000002;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Process32FirstW(IntPtr snapshot, ref PROCESSENTRY32W entry);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool Process32NextW(IntPtr snapshot, ref PROCESSENTRY32W entry);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    private static DateTime _cacheTime = DateTime.MinValue;
    private static Dictionary<int, int> _cache = new();

    /// <summary>pid -> parent pid for every running process (cached for under a second).</summary>
    public static Dictionary<int, int> ParentMap()
    {
        if ((DateTime.Now - _cacheTime).TotalMilliseconds < 900) return _cache;
        var map = new Dictionary<int, int>();
        IntPtr snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snapshot == IntPtr.Zero || snapshot.ToInt64() == -1) return _cache;
        try
        {
            var entry = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            if (Process32FirstW(snapshot, ref entry))
            {
                do
                {
                    map[(int)entry.th32ProcessID] = (int)entry.th32ParentProcessID;
                }
                while (Process32NextW(snapshot, ref entry));
            }
        }
        finally
        {
            CloseHandle(snapshot);
        }
        _cache = map;
        _cacheTime = DateTime.Now;
        return map;
    }

    /// <summary>
    /// Every running process (pid + exe name) from one toolhelp snapshot. Cheap enough to poll every
    /// few seconds and no process handles are opened, so protected processes are listed as well.
    /// </summary>
    public static List<(int Pid, string Name)> EnumerateProcesses()
    {
        var list = new List<(int Pid, string Name)>(512);
        IntPtr snapshot = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        if (snapshot == IntPtr.Zero || snapshot.ToInt64() == -1) return list;
        try
        {
            var entry = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
            if (Process32FirstW(snapshot, ref entry))
            {
                do
                {
                    string name = entry.szExeFile ?? string.Empty;
                    int dot = name.LastIndexOf('.');
                    if (dot > 0) name = name[..dot];
                    list.Add(((int)entry.th32ProcessID, name));
                }
                while (Process32NextW(snapshot, ref entry));
            }
        }
        finally
        {
            CloseHandle(snapshot);
        }
        return list;
    }

    /// <summary>Returns the ancestor that should own the traffic of a socket-owning pid.</summary>
    public static int AttributeTo(int pid, ICollection<int> socketOwners, Dictionary<int, int> parents)
    {
        // Only broker-style helpers are rolled up to their client. A normal application owns its own
        // sockets, and climbing to its parent used to hand a player's whole stream to explorer.exe
        // (QQMusic is launched by the shell), which made the app itself look completely idle.
        if (!IsBrokerHelper(pid)) return pid;

        int current = pid;
        for (int hop = 0; hop < 6; hop++)
        {
            if (current <= 4) return pid;
            if (!parents.TryGetValue(current, out int parent) || parent <= 0) return current;
            if (parent == 4 || parent == 0) return current;
            if (!IsBrokerHelper(parent)) return parent;
            current = parent;
        }
        return current;
    }

    private static readonly HashSet<string> BrokerHelpers = new(StringComparer.OrdinalIgnoreCase)
    {
        "svchost", "dllhost", "rundll32", "runtimebroker", "searchprotocolhost", "searchfilterhost",
        "backgroundtaskhost", "wmiprvse", "taskhostw", "sppsvc", "spoolsv", "audiodg", "conhost",
        "searchindexer", "smartscreen", "securityhealthservice", "sihost", "ctfmon", "dwm",
    };

    private static readonly Dictionary<int, bool> _helperCache = new();

    /// <summary>True for Windows broker/service processes whose sockets belong to their client app.</summary>
    public static bool IsBrokerHelper(int pid)
    {
        lock (_helperCache)
        {
            if (_helperCache.TryGetValue(pid, out bool cached)) return cached;
        }
        bool helper = false;
        try
        {
            using var process = Process.GetProcessById(pid);
            helper = BrokerHelpers.Contains(process.ProcessName);
        }
        catch
        {
            // Exited process: keep the pid itself as the owner.
        }
        lock (_helperCache)
        {
            if (_helperCache.Count > 2048) _helperCache.Clear();
            _helperCache[pid] = helper;
        }
        return helper;
    }

    /// <summary>Process start time (local) read straight from the process handle.</summary>
    public static DateTime StartTime(int pid)
    {
        if (_startTimes.TryGetValue(pid, out DateTime cached)) return cached;
        DateTime start = ProcInfo.GetStartTime(pid);
        if (_startTimes.Count > 4096) _startTimes.Clear();
        _startTimes[pid] = start;
        return start;
    }

    private static readonly Dictionary<int, DateTime> _startTimes = new();

    public static string StartKey(int pid)
    {
        DateTime start = StartTime(pid);
        return start == DateTime.MinValue ? "-" : start.Ticks.ToString();
    }
}
