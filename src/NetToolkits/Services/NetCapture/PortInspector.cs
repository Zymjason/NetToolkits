using System;
using System.Diagnostics;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace NetToolkits.Services.NetCapture;

/// <summary>Helps explain port conflicts so "proxy started but shows nothing" can be diagnosed.</summary>
public static class PortInspector
{
    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool order, int af, int tableClass, uint reserved);

    /// <summary>Human readable owner of a listening port, or null when the port is free.</summary>
    public static string? DescribeOwner(int port)
    {
        var owners = ListeningPids(port);
        if (owners.Count == 0)
        {
            // Fall back to a bind probe: some endpoints are reserved without appearing in the table.
            try
            {
                var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, port);
                probe.Start();
                probe.Stop();
                return null;
            }
            catch (Exception ex)
            {
                return "无法绑定：" + ex.Message;
            }
        }

        return string.Join(" / ", owners.Select(pid =>
        {
            try
            {
                using var process = Process.GetProcessById(pid);
                return $"{process.ProcessName} (PID {pid})";
            }
            catch
            {
                return "PID " + pid;
            }
        }));
    }

    private static System.Collections.Generic.List<int> ListeningPids(int port)
    {
        var result = new System.Collections.Generic.List<int>();
        foreach (int family in new[] { 2 /*AF_INET*/, 23 /*AF_INET6*/ })
        {
            int rowSize = family == 2 ? 24 : 60;
            int portOffset = family == 2 ? 8 : 20;
            int pidOffset = family == 2 ? 20 : 56;
            int size = 16384;
            for (int attempt = 0; attempt < 4; attempt++)
            {
                IntPtr buffer = Marshal.AllocHGlobal(size);
                try
                {
                    int declared = size;
                    uint rc = family == 2
                        ? GetExtendedTcpTable(buffer, ref declared, false, family, 3 /*OWNER_PID_LISTENER*/, 0)
                        : GetExtendedTcpTable(buffer, ref declared, false, family, 3, 0);
                    if (rc != 0)
                    {
                        size = Math.Max(declared + 8192, size * 2);
                        continue;
                    }
                    int count = Marshal.ReadInt32(buffer);
                    for (int i = 0; i < count; i++)
                    {
                        IntPtr row = IntPtr.Add(buffer, 4 + i * rowSize);
                        int localPort = ReadPort(Marshal.ReadInt32(row, portOffset));
                        if (localPort != port) continue;
                        int pid = Marshal.ReadInt32(row, pidOffset);
                        if (pid > 0 && !result.Contains(pid)) result.Add(pid);
                    }
                    break;
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
        }
        return result;
    }

    private static int ReadPort(int raw)
    {
        int v = raw & 0xFFFF;
        return ((v & 0xFF) << 8) | ((v >> 8) & 0xFF);
    }

    /// <summary>True when the port can be bound on loopback right now.</summary>
    public static bool IsFree(int port) => DescribeOwner(port) == null;

    /// <summary>Finds the first free port at or after <paramref name="preferred"/>.</summary>
    public static int SuggestFree(int preferred, int attempts = 20)
    {
        for (int i = 0; i < attempts; i++)
        {
            int candidate = preferred + i;
            if (candidate > 65535) break;
            if (IsFree(candidate)) return candidate;
        }
        return preferred;
    }
}
