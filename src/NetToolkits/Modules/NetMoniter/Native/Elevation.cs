using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace NetToolkits.Modules.NetMoniter.Native;

/// <summary>Token / elevation helpers.</summary>
internal static class Elevation
{
    [DllImport("shell32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr ShellExecuteW(IntPtr hwnd, string verb, string file, string? parameters, string? directory, int showCmd);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr token, int infoClass, out int value, int length, out int returnLength);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    public static bool IsAdministrator()
    {
        if (!OpenProcessToken(GetCurrentProcess(), 0x0008 /*TOKEN_QUERY*/, out IntPtr token)) return false;
        try
        {
            // TokenElevation = 20, returns a TOKEN_ELEVATION { DWORD TokenIsElevated }
            if (!GetTokenInformation(token, 20, out int elevated, sizeof(int), out _)) return false;
            return elevated != 0;
        }
        finally
        {
            CloseHandle(token);
        }
    }

    /// <summary>Relaunches the current executable with the "runas" verb (UAC prompt).</summary>
    public static bool RelaunchElevated(string arguments = "")
    {
        string exe = Environment.ProcessPath ?? throw new InvalidOperationException("无法确定当前程序路径");
        IntPtr rc = ShellExecuteW(IntPtr.Zero, "runas", exe, arguments, System.IO.Path.GetDirectoryName(exe), 1);
        if (rc.ToInt64() <= 32)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "请求管理员权限失败");
        }
        return true;
    }
}
