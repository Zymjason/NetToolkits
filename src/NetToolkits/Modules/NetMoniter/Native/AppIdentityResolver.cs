using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace NetToolkits.Modules.NetMoniter.Native;

/// <summary>Where a display name came from, shown in the process list tooltip.</summary>
public enum NameSource
{
    Kernel = 0,
    ImagePath = 1,
    FileVersion = 2,
    WindowTitle = 3,
    Service = 4,
    Package = 5,
    ProcessName = 6,
    Fallback = 7,
}

public sealed record CalibratedIdentity(
    int Pid,
    string DisplayName,
    string FileName,
    string ExePath,
    DateTime StartTime,
    NameSource Source,
    string Publisher,
    string Detail)
{
    public static CalibratedIdentity Unknown(int pid) =>
        new(pid, "PID " + pid, string.Empty, string.Empty, DateTime.MinValue, NameSource.Fallback, string.Empty, "无法读取进程信息");

    public string SourceText => Source switch
    {
        NameSource.Kernel => "系统内核",
        NameSource.ImagePath => "可执行文件",
        NameSource.FileVersion => "文件版本信息",
        NameSource.WindowTitle => "窗口标题",
        NameSource.Service => "系统服务名",
        NameSource.Package => "应用包",
        NameSource.ProcessName => "进程名",
        _ => "未知",
    };
}

/// <summary>
/// Resolves a process to a friendly application name using several independent sources, in order of
/// reliability: image path → file version metadata → service / package identity → main window title.
/// Results are cached per pid + start time so the 1 Hz sampler does not hammer the system.
/// </summary>
public sealed class AppIdentityResolver
{
    private static readonly Lazy<AppIdentityResolver> LazyInstance = new(() => new AppIdentityResolver());
    public static AppIdentityResolver Instance => LazyInstance.Value;

    private sealed record CacheEntry(DateTime StartTime, CalibratedIdentity Identity, DateTime ResolvedAt);

    private readonly ConcurrentDictionary<int, CacheEntry> _cache = new();
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromSeconds(60);

    private readonly ConcurrentDictionary<int, string> _serviceNames = new();
    private DateTime _serviceRefresh = DateTime.MinValue;

    public CalibratedIdentity Resolve(int pid)
    {
        if (pid <= 0) return CalibratedIdentity.Unknown(pid);
        if (pid == 4)
        {
            return new CalibratedIdentity(4, "System", "ntoskrnl.exe", @"C:\Windows\System32\ntoskrnl.exe",
                DateTime.MinValue, NameSource.Kernel, "Microsoft Windows", "Windows 内核");
        }
        if (pid == 0)
        {
            return new CalibratedIdentity(0, "System Idle", string.Empty, string.Empty, DateTime.MinValue,
                NameSource.Kernel, string.Empty, "系统空闲进程");
        }

        DateTime start = ProcInfo.GetStartTime(pid);
        if (_cache.TryGetValue(pid, out var cached)
            && cached.StartTime == start
            && (DateTime.UtcNow - cached.ResolvedAt) < CacheLifetime)
        {
            return cached.Identity;
        }

        var identity = ResolveCore(pid, start);
        _cache[pid] = new CacheEntry(start, identity, DateTime.UtcNow);
        return identity;
    }

    private CalibratedIdentity ResolveCore(int pid, DateTime start)
    {
        // 1. image path (QueryFullProcessImageNameW), with the psapi fallback and WOW64 retry
        string path = ProcInfo.GetImagePath(pid);
        if (string.IsNullOrEmpty(path))
        {
            path = ImagePathFallback.GetModuleFileName(pid);
        }

        string fileName = string.IsNullOrEmpty(path) ? string.Empty : Path.GetFileName(path);

        // 2. file version information: FileDescription is the human name ("Microsoft Edge")
        string description = string.Empty;
        string product = string.Empty;
        string publisher = string.Empty;
        if (!string.IsNullOrEmpty(path) && File.Exists(path))
        {
            try
            {
                var info = FileVersionInfo.GetVersionInfo(path);
                description = info.FileDescription?.Trim() ?? string.Empty;
                product = info.ProductName?.Trim() ?? string.Empty;
                publisher = info.CompanyName?.Trim() ?? string.Empty;
            }
            catch
            {
                // Some protected binaries refuse metadata access.
            }
        }

        // 3. service / package identity for host processes
        string serviceName = string.Empty;
        if (fileName.Equals("svchost.exe", StringComparison.OrdinalIgnoreCase))
        {
            serviceName = LookupServiceName(pid);
        }

        string packageName = string.Empty;
        if (string.IsNullOrEmpty(description))
        {
            packageName = PackageIdentity.GetDisplayName(pid);
        }

        // 4. main window title
        string windowTitle = WindowTitles.GetMainTitle(pid);

        string display;
        NameSource source;
        string detail;

        if (!string.IsNullOrEmpty(description) && IsUseful(description, fileName))
        {
            display = description;
            source = NameSource.FileVersion;
            detail = fileName;
        }
        else if (!string.IsNullOrEmpty(product) && IsUseful(product, fileName))
        {
            display = product;
            source = NameSource.FileVersion;
            detail = fileName;
        }
        else if (!string.IsNullOrEmpty(serviceName))
        {
            display = serviceName;
            source = NameSource.Service;
            detail = "svchost.exe" + (string.IsNullOrEmpty(path) ? string.Empty : " · " + path);
        }
        else if (!string.IsNullOrEmpty(packageName))
        {
            display = packageName;
            source = NameSource.Package;
            detail = fileName;
        }
        else if (!string.IsNullOrEmpty(windowTitle))
        {
            display = windowTitle;
            source = NameSource.WindowTitle;
            detail = string.IsNullOrEmpty(fileName) ? "(无路径)" : fileName;
        }
        else if (!string.IsNullOrEmpty(fileName))
        {
            display = StripExe(fileName);
            source = NameSource.ImagePath;
            detail = path;
        }
        else
        {
            // No accessible image path at all: fall back to the process table name.
            string processName = ProcessNameFallback.Get(pid);
            display = string.IsNullOrEmpty(processName) ? "PID " + pid : StripExe(processName);
            source = string.IsNullOrEmpty(processName) ? NameSource.Fallback : NameSource.ProcessName;
            detail = string.IsNullOrEmpty(path) ? "受保护或不存在的进程，仅能读取 pid" : path;
        }

        if (!string.IsNullOrEmpty(serviceName) && source == NameSource.Service)
        {
            display = serviceName + " (svchost)";
        }

        return new CalibratedIdentity(pid, display, fileName, path, start, source, publisher, detail);
    }

    /// <summary>Rejects metadata that is just the file name or a generic shim description.</summary>
    private static bool IsUseful(string candidate, string fileName)
    {
        if (string.IsNullOrWhiteSpace(candidate)) return false;
        string bare = StripExe(fileName);
        if (candidate.Equals(bare, StringComparison.OrdinalIgnoreCase)) return false;
        if (candidate.Equals(fileName, StringComparison.OrdinalIgnoreCase)) return false;
        foreach (var junk in new[] { "Application", "Setup Launcher", "Installer", "Updater" })
        {
            if (candidate.Equals(junk, StringComparison.OrdinalIgnoreCase)) return false;
        }
        return candidate.Length <= 60;
    }

    private static string StripExe(string fileName) =>
        fileName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? fileName[..^4] : fileName;

    /// <summary>Drops cache entries for processes that exited (called once per sample).</summary>
    public void Prune(IReadOnlyCollection<int> alive)
    {
        foreach (var pid in _cache.Keys)
        {
            if (!alive.Contains(pid)) _cache.TryRemove(pid, out _);
        }
    }

    // ---------- svchost service names ----------

    private const uint SC_MANAGER_ENUMERATE_SERVICE = 0x0004;
    private const int SERVICE_WIN32 = 0x00000030;
    private const int SC_ENUM_PROCESS_INFO = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS_PROCESS
    {
        public int dwServiceType;
        public int dwCurrentState;
        public int dwControlsAccepted;
        public int dwWin32ExitCode;
        public int dwServiceSpecificExitCode;
        public int dwCheckPoint;
        public int dwWaitHint;
        public int dwProcessId;
        public int dwServiceFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ENUM_SERVICE_STATUS_PROCESS
    {
        public IntPtr lpServiceName;
        public IntPtr lpDisplayName;
        public SERVICE_STATUS_PROCESS ServiceStatusProcess;
    }

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr OpenSCManagerW(string? machine, string? database, uint access);

    [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool EnumServicesStatusExW(IntPtr handle, int level, int type, int state,
        IntPtr buffer, int bufferSize, out int bytesNeeded, out int servicesReturned, IntPtr resume, string? groupName);

    [DllImport("advapi32.dll")]
    private static extern bool CloseServiceHandle(IntPtr handle);

    private string LookupServiceName(int pid)
    {
        if ((DateTime.UtcNow - _serviceRefresh).TotalSeconds > 120) RefreshServices();
        return _serviceNames.TryGetValue(pid, out var name) ? name : string.Empty;
    }

    private void RefreshServices()
    {
        _serviceRefresh = DateTime.UtcNow;
        IntPtr scm = IntPtr.Zero;
        IntPtr buffer = IntPtr.Zero;
        try
        {
            scm = OpenSCManagerW(null, null, SC_MANAGER_ENUMERATE_SERVICE);
            if (scm == IntPtr.Zero) return;

            int size = 256 * 1024;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                buffer = Marshal.AllocHGlobal(size);
                if (EnumServicesStatusExW(scm, SC_ENUM_PROCESS_INFO, SERVICE_WIN32, 3 /* SERVICE_ACTIVE */,
                        buffer, size, out int needed, out int returned, IntPtr.Zero, null))
                {
                    _serviceNames.Clear();
                    int entrySize = Marshal.SizeOf<ENUM_SERVICE_STATUS_PROCESS>();
                    for (int i = 0; i < returned; i++)
                    {
                        IntPtr entry = IntPtr.Add(buffer, i * entrySize);
                        var item = Marshal.PtrToStructure<ENUM_SERVICE_STATUS_PROCESS>(entry);
                        string? display = Marshal.PtrToStringUni(item.lpDisplayName);
                        int servicePid = item.ServiceStatusProcess.dwProcessId;
                        if (servicePid > 0 && !string.IsNullOrEmpty(display))
                        {
                            _serviceNames.TryAdd(servicePid, display);
                        }
                    }
                    return;
                }
                Marshal.FreeHGlobal(buffer);
                buffer = IntPtr.Zero;
                if (needed <= size) return;
                size = needed + 64 * 1024;
            }
        }
        catch
        {
            // Service enumeration is best effort.
        }
        finally
        {
            if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
            if (scm != IntPtr.Zero) CloseServiceHandle(scm);
        }
    }
}

/// <summary>Fallback image-path lookup through psapi, used when the kernel query is refused.</summary>
internal static class ImagePathFallback
{
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool Wow64DisableWow64FsRedirection(ref IntPtr oldValue);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool Wow64RevertWow64FsRedirection(IntPtr oldValue);

    [DllImport("psapi.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int GetModuleFileNameExW(IntPtr process, IntPtr module, StringBuilder buffer, int size);

    public static string GetModuleFileName(int pid)
    {
        IntPtr old = IntPtr.Zero;
        bool redirected = false;
        try
        {
            redirected = Wow64DisableWow64FsRedirection(ref old);
        }
        catch
        {
            redirected = false;
        }

        try
        {
            IntPtr handle = OpenProcess(0x0410 /* QUERY_INFORMATION | VM_READ */, false, pid);
            if (handle == IntPtr.Zero) handle = OpenProcess(0x1000 /* QUERY_LIMITED_INFORMATION */, false, pid);
            if (handle == IntPtr.Zero) return string.Empty;
            try
            {
                var sb = new StringBuilder(1024);
                int length = GetModuleFileNameExW(handle, IntPtr.Zero, sb, sb.Capacity);
                return length > 0 ? sb.ToString(0, length) : string.Empty;
            }
            finally
            {
                CloseHandle(handle);
            }
        }
        catch
        {
            return string.Empty;
        }
        finally
        {
            if (redirected) Wow64RevertWow64FsRedirection(old);
        }
    }
}

/// <summary>Main-window titles per process (used when a process has no usable version metadata).</summary>
internal static class WindowTitles
{
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out int processId);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr hWnd, StringBuilder text, int maxCount);

    [DllImport("user32.dll")]
    private static extern IntPtr GetWindow(IntPtr hWnd, uint command);

    private static readonly ConcurrentDictionary<int, string> Titles = new();
    private static DateTime _refreshed = DateTime.MinValue;

    /// <summary>Rebuilds the pid → title map at most once per second.</summary>
    public static void Refresh()
    {
        if ((DateTime.UtcNow - _refreshed).TotalMilliseconds < 1000) return;
        _refreshed = DateTime.UtcNow;
        var snapshot = new Dictionary<int, string>();
        try
        {
            EnumWindows((hWnd, _) =>
            {
                if (!IsWindowVisible(hWnd)) return true;
                // Only top-level windows owned by the process itself (no owned popups).
                if (GetWindow(hWnd, 4 /* GW_OWNER */) != IntPtr.Zero) return true;
                GetWindowThreadProcessId(hWnd, out int pid);
                if (pid <= 0) return true;
                var sb = new StringBuilder(512);
                int length = GetWindowTextW(hWnd, sb, sb.Capacity);
                if (length <= 0) return true;
                string title = sb.ToString(0, length).Trim();
                if (title.Length == 0) return true;
                if (!snapshot.TryGetValue(pid, out var existing) || title.Length < existing.Length)
                {
                    snapshot[pid] = title;
                }
                return true;
            }, IntPtr.Zero);
        }
        catch
        {
            return;
        }

        Titles.Clear();
        foreach (var (pid, title) in snapshot) Titles[pid] = title;
    }

    public static string GetMainTitle(int pid) => Titles.TryGetValue(pid, out var title) ? title : string.Empty;
}

/// <summary>AppX / MSIX package display name for store applications.</summary>
internal static class PackageIdentity
{
    private const int ErrorInsufficientBuffer = 122;
    private const int AppModelErrorNoPackage = 15700;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern int GetPackageFullName(IntPtr process, ref int length, StringBuilder? name);

    public static string GetDisplayName(int pid)
    {
        IntPtr handle = OpenProcess(0x1000 /* QUERY_LIMITED_INFORMATION */, false, pid);
        if (handle == IntPtr.Zero) return string.Empty;
        try
        {
            int length = 0;
            int result = GetPackageFullName(handle, ref length, null);
            if (result != ErrorInsufficientBuffer || length <= 1) return string.Empty;
            var sb = new StringBuilder(length);
            result = GetPackageFullName(handle, ref length, sb);
            if (result != 0) return string.Empty;
            string full = sb.ToString();
            // PackageFullName is "Name_Version_Arch_ResourceId_PublisherId"; return the readable name.
            int underscore = full.IndexOf('_');
            return underscore > 0 ? full[..underscore] : full;
        }
        catch
        {
            return string.Empty;
        }
        finally
        {
            CloseHandle(handle);
        }
    }
}

/// <summary>Last-resort lookup through Process.ProcessName (works for many protected processes).</summary>
internal static class ProcessNameFallback
{
    public static string Get(int pid)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            return process.ProcessName;
        }
        catch
        {
            return string.Empty;
        }
    }
}
