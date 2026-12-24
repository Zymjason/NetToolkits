using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;

namespace NetToolkits.Modules.NetMoniter.Native;

/// <summary>
/// Network interface counters. Uses the .NET IP global statistics (IPv4 + IPv6, one set per interface)
/// and falls back to the raw iphlpapi table when the managed API is unavailable.
/// </summary>
internal static class IpHelper
{
    /// <summary>
    /// True when every physical adapter is counted. Default (false) counts only the adapter that
    /// actually carries Internet traffic, because virtual switches (Hyper-V/WSL/Docker/VMware/VPN
    /// TUN) see the same bytes as the physical NIC and used to double or triple the reported rate.
    /// </summary>
    public static bool IncludeAllAdapters { get; set; }

    /// <summary>One interface as it contributes (or does not contribute) to the system counters.</summary>
    public sealed record AdapterCounter(string Name, string Kind, ulong InBytes, ulong OutBytes, bool Counted, string Reason);

    /// <summary>
    /// System-wide byte counters that exclude loopback, tunnel and virtual interfaces, plus duplicate
    /// adapters that share a physical address. Counters are cumulative since boot.
    /// </summary>
    public static (ulong inBytes, ulong outBytes) GetSystemCounters()
    {
        var adapters = GetAdapters();
        var counted = adapters.Where(a => a.Counted).ToList();
        if (counted.Count > 0)
        {
            return (counted.Aggregate(0UL, (sum, a) => sum + a.InBytes),
                    counted.Aggregate(0UL, (sum, a) => sum + a.OutBytes));
        }
        // No readable adapter: report nothing rather than falling back to a raw iphlpapi table whose
        // row layout is version-dependent (a mis-declared struct used to yield absurd byte counts).
        App.Log("netmon: no countable network adapter found");
        return (0, 0);
    }

    /// <summary>
    /// Classifies every interface: physical adapters that carry the default route are counted, virtual
    /// switches / VPN TUNs / duplicates are not. The reasons are shown in the settings page so an
    /// inflated number can be traced to a specific adapter instead of being blamed on the app.
    /// </summary>
    public static List<AdapterCounter> GetAdapters()
    {
        var rows = new List<AdapterCounter>();
        List<NetworkInterface> nics;
        try
        {
            nics = NetworkInterface.GetAllNetworkInterfaces().ToList();
        }
        catch
        {
            return rows;
        }

        var candidates = new List<(NetworkInterface nic, ulong inBytes, ulong outBytes, bool hasGateway)>();
        foreach (var nic in nics)
        {
            string kind = nic.NetworkInterfaceType.ToString();
            ulong inBytes = 0, outBytes = 0;
            try
            {
                var stats = nic.GetIPStatistics();
                inBytes = (ulong)Math.Max(0, stats.BytesReceived);
                outBytes = (ulong)Math.Max(0, stats.BytesSent);
            }
            catch (NetworkInformationException)
            {
                rows.Add(new AdapterCounter(nic.Name, kind, 0, 0, false, "读取计数失败"));
                continue;
            }

            if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
            {
                rows.Add(new AdapterCounter(nic.Name, kind, inBytes, outBytes, false, "回环/隧道"));
                continue;
            }
            if (nic.OperationalStatus != OperationalStatus.Up)
            {
                rows.Add(new AdapterCounter(nic.Name, kind, inBytes, outBytes, false, "未连接"));
                continue;
            }
            if (IsVirtual(nic.Name + " " + nic.Description))
            {
                rows.Add(new AdapterCounter(nic.Name, kind, inBytes, outBytes, false, "虚拟网卡（与物理网卡重复计数）"));
                continue;
            }

            bool gateway = false;
            try
            {
                gateway = nic.GetIPProperties().GatewayAddresses.Count > 0;
            }
            catch
            {
                // Some virtual adapters throw when querying properties.
            }
            candidates.Add((nic, inBytes, outBytes, gateway));
        }

        // Prefer the adapter(s) that own the default route: a secondary physical NIC (Ethernet and
        // Wi-Fi both plugged in) does not carry Internet traffic and would otherwise be added on top.
        bool anyGateway = candidates.Any(c => c.hasGateway);
        var seenMac = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in candidates)
        {
            string kind = candidate.nic.NetworkInterfaceType.ToString();
            string reason = string.Empty;
            bool counted = true;

            if (anyGateway && !IncludeAllAdapters && !candidate.hasGateway)
            {
                counted = false;
                reason = "不是默认出口";
            }

            string mac = candidate.nic.GetPhysicalAddress()?.ToString() ?? string.Empty;
            if (counted && mac.Length > 0 && !seenMac.Add(mac))
            {
                counted = false;
                reason = "与已统计网卡同 MAC（重复）";
            }

            rows.Add(new AdapterCounter(candidate.nic.Name, kind, candidate.inBytes, candidate.outBytes, counted,
                counted ? "已计入" : reason));
        }

        // Counted adapters first, then the ones with the largest counters.
        rows.Sort((a, b) =>
        {
            int byCounted = b.Counted.CompareTo(a.Counted);
            return byCounted != 0 ? byCounted : (b.InBytes + b.OutBytes).CompareTo(a.InBytes + a.OutBytes);
        });
        return rows;
    }

    private static readonly string[] VirtualAdapterMarkers =
    {
        "virtual", "hyper-v", "vethernet", "vmware", "virtualbox", "vbox", "docker", "wsl",
        "tap-", "tap windows", "wireguard", "tailscale", "zerotier", "openvpn", "npcap",
        "bluetooth", "miniport", "teredo", "isatap", "6to4", "loopback", "vpn", "ras async",
        "sangfor", "easyconnect", "fortinet", "sophos", "clash", "tun", "ppp", "wireless wan",
    };

    private static bool IsVirtual(string text)
    {
        string lower = text.ToLowerInvariant();
        foreach (string marker in VirtualAdapterMarkers)
        {
            if (lower.Contains(marker, StringComparison.Ordinal)) return true;
        }
        return false;
    }

    /// <summary>Human readable diagnostics: which adapters are counted and which are not.</summary>
    public static string DescribeAdapters()
    {
        var adapters = GetAdapters();
        if (adapters.Count == 0) return "没有读取到任何网卡信息";
        var lines = new List<string>();
        foreach (var adapter in adapters.Take(12))
        {
            string mark = adapter.Counted ? "✓" : "✗";
            lines.Add($"{mark} {adapter.Name}｜{adapter.Kind}｜↓{NetToolkits.Modules.NetMoniter.Services.ByteFormat.Format((long)adapter.InBytes)} " +
                      $"↑{NetToolkits.Modules.NetMoniter.Services.ByteFormat.Format((long)adapter.OutBytes)}｜{adapter.Reason}");
        }
        return string.Join(Environment.NewLine, lines);
    }

    // ---------------------------------------------------------------------
    // TCP / UDP endpoint owners (standard mode process attribution)
    // ---------------------------------------------------------------------

    private const int AF_INET = 2;
    private const int AF_INET6 = 23;
    private const int TCP_TABLE_OWNER_PID_ALL = 5;
    private const int UDP_TABLE_OWNER_PID = 1;
    private const uint ERROR_INSUFFICIENT_BUFFER = 122;

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedTcpTable(IntPtr pTcpTable, ref int pdwSize, bool bOrder, int ulAf, int tableClass, uint reserved);

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetExtendedUdpTable(IntPtr pUdpTable, ref int pdwSize, bool bOrder, int ulAf, int tableClass, uint reserved);

    private static byte[]? ReadTable(Func<IntPtr, int, uint> fetch, int rowSize)
    {
        int size = 16384;
        for (int attempt = 0; attempt < 6; attempt++)
        {
            IntPtr buffer = Marshal.AllocHGlobal(size);
            try
            {
                int declared = size;
                uint rc = fetch(buffer, declared);
                if (rc == 0)
                {
                    int count = Marshal.ReadInt32(buffer);
                    int total = Math.Min(4 + count * rowSize, size);
                    var result = new byte[total];
                    Marshal.Copy(buffer, result, 0, total);
                    return result;
                }
                if (rc != ERROR_INSUFFICIENT_BUFFER) return null;
                int needed = Marshal.ReadInt32(buffer);
                size = Math.Max(needed + 8192, size * 2);
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        return null;
    }

    /// <summary>Owning pid of every TCP endpoint (IPv4 + IPv6), de-duplicated.</summary>
    public static HashSet<int> GetTcpOwners()
    {
        var pids = new HashSet<int>();
        var v4 = ReadTable((IntPtr buf, int declared) =>
        {
            int d = declared;
            return GetExtendedTcpTable(buf, ref d, false, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0);
        }, 24);
        if (v4 != null)
        {
            int count = BitConverter.ToInt32(v4, 0);
            for (int i = 0; i < count; i++)
            {
                int off = 4 + i * 24;
                if (off + 24 > v4.Length) break;
                int pid = BitConverter.ToInt32(v4, off + 20);
                if (pid > 0) pids.Add(pid);
            }
        }

        var v6 = ReadTable((IntPtr buf, int declared) =>
        {
            int d = declared;
            return GetExtendedTcpTable(buf, ref d, false, AF_INET6, TCP_TABLE_OWNER_PID_ALL, 0);
        }, 60);
        if (v6 != null)
        {
            int count = BitConverter.ToInt32(v6, 0);
            for (int i = 0; i < count; i++)
            {
                int off = 4 + i * 60;
                if (off + 60 > v6.Length) break;
                int pid = BitConverter.ToInt32(v6, off + 56);
                if (pid > 0) pids.Add(pid);
            }
        }
        return pids;
    }

    /// <summary>Owning pid of every UDP endpoint (IPv4 + IPv6).</summary>
    public static HashSet<int> GetUdpOwners()
    {
        var pids = new HashSet<int>();
        var v4 = ReadTable((IntPtr buf, int declared) =>
        {
            int d = declared;
            return GetExtendedUdpTable(buf, ref d, false, AF_INET, UDP_TABLE_OWNER_PID, 0);
        }, 12);
        if (v4 != null)
        {
            int count = BitConverter.ToInt32(v4, 0);
            for (int i = 0; i < count; i++)
            {
                int off = 4 + i * 12;
                if (off + 12 > v4.Length) break;
                int pid = BitConverter.ToInt32(v4, off + 8);
                if (pid > 0) pids.Add(pid);
            }
        }

        var v6 = ReadTable((IntPtr buf, int declared) =>
        {
            int d = declared;
            return GetExtendedUdpTable(buf, ref d, false, AF_INET6, UDP_TABLE_OWNER_PID, 0);
        }, 28);
        if (v6 != null)
        {
            int count = BitConverter.ToInt32(v6, 0);
            for (int i = 0; i < count; i++)
            {
                int off = 4 + i * 28;
                if (off + 28 > v6.Length) break;
                int pid = BitConverter.ToInt32(v6, off + 24);
                if (pid > 0) pids.Add(pid);
            }
        }
        return pids;
    }

    /// <summary>TCP endpoints with their owning pid and local port (IPv4 + IPv6).</summary>
    /// <summary>UDP socket count per pid (IPv4 + IPv6), used to weigh UDP-only applications.</summary>
    public static Dictionary<int, int> GetUdpOwnerCounts()
    {
        var counts = new Dictionary<int, int>();
        var v4 = ReadTable((IntPtr buf, int declared) =>
        {
            int d = declared;
            return GetExtendedUdpTable(buf, ref d, false, AF_INET, UDP_TABLE_OWNER_PID, 0);
        }, 12);
        if (v4 != null)
        {
            int count = BitConverter.ToInt32(v4, 0);
            for (int i = 0; i < count; i++)
            {
                int off = 4 + i * 12;
                if (off + 12 > v4.Length) break;
                int pid = BitConverter.ToInt32(v4, off + 8);
                if (pid > 0) counts[pid] = counts.GetValueOrDefault(pid) + 1;
            }
        }

        var v6 = ReadTable((IntPtr buf, int declared) =>
        {
            int d = declared;
            return GetExtendedUdpTable(buf, ref d, false, AF_INET6, UDP_TABLE_OWNER_PID, 0);
        }, 28);
        if (v6 != null)
        {
            int count = BitConverter.ToInt32(v6, 0);
            for (int i = 0; i < count; i++)
            {
                int off = 4 + i * 28;
                if (off + 28 > v6.Length) break;
                int pid = BitConverter.ToInt32(v6, off + 24);
                if (pid > 0) counts[pid] = counts.GetValueOrDefault(pid) + 1;
            }
        }
        return counts;
    }

    public static List<(int pid, int port)> GetTcpEndpoints()
    {
        var list = new List<(int, int)>();
        var v4 = ReadTable((IntPtr buf, int declared) =>
        {
            int d = declared;
            return GetExtendedTcpTable(buf, ref d, false, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0);
        }, 24);
        if (v4 != null)
        {
            int count = BitConverter.ToInt32(v4, 0);
            for (int i = 0; i < count; i++)
            {
                int off = 4 + i * 24;
                if (off + 24 > v4.Length) break;
                int pid = BitConverter.ToInt32(v4, off + 20);
                if (pid > 0) list.Add((pid, NetworkPort(v4, off + 8)));
            }
        }

        var v6 = ReadTable((IntPtr buf, int declared) =>
        {
            int d = declared;
            return GetExtendedTcpTable(buf, ref d, false, AF_INET6, TCP_TABLE_OWNER_PID_ALL, 0);
        }, 60);
        if (v6 != null)
        {
            int count = BitConverter.ToInt32(v6, 0);
            for (int i = 0; i < count; i++)
            {
                int off = 4 + i * 60;
                if (off + 60 > v6.Length) break;
                int pid = BitConverter.ToInt32(v6, off + 56);
                if (pid > 0) list.Add((pid, NetworkPort(v6, off + 20)));
            }
        }
        return list;
    }

    /// <summary>
    /// Detailed TCP rows used by the standard-mode estimator: (pid, state, localPort, remotePort).
    /// The remote port is the only per-connection signal available without elevation, so it is
    /// what lets us tell which sockets are actually talking to the internet.
    /// </summary>
    public static List<(int pid, int state, int localPort, int remotePort)> GetTcpOwnerRows()
    {
        var list = new List<(int, int, int, int)>();
        var v4 = ReadTable((IntPtr buf, int declared) =>
        {
            int d = declared;
            return GetExtendedTcpTable(buf, ref d, false, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0);
        }, 24);
        if (v4 != null)
        {
            int count = BitConverter.ToInt32(v4, 0);
            for (int i = 0; i < count; i++)
            {
                int off = 4 + i * 24;
                if (off + 24 > v4.Length) break;
                int pid = BitConverter.ToInt32(v4, off + 20);
                if (pid <= 0) continue;
                list.Add((pid, BitConverter.ToInt32(v4, off), NetworkPort(v4, off + 8), NetworkPort(v4, off + 16)));
            }
        }

        var v6 = ReadTable((IntPtr buf, int declared) =>
        {
            int d = declared;
            return GetExtendedTcpTable(buf, ref d, false, AF_INET6, TCP_TABLE_OWNER_PID_ALL, 0);
        }, 60);
        if (v6 != null)
        {
            int count = BitConverter.ToInt32(v6, 0);
            for (int i = 0; i < count; i++)
            {
                int off = 4 + i * 60;
                if (off + 60 > v6.Length) break;
                int pid = BitConverter.ToInt32(v6, off + 56);
                if (pid <= 0) continue;
                list.Add((pid, BitConverter.ToInt32(v6, off), NetworkPort(v6, off + 20), NetworkPort(v6, off + 44)));
            }
        }
        return list;
    }
    // MIB table ports are stored in network byte order.
    private static int NetworkPort(byte[] buffer, int offset) =>
        PortFromNetwork(BitConverter.ToInt32(buffer, offset));

    /// <summary>Full TCP connections with remote endpoint information (used by NetCapture).</summary>
    public static List<(int pid, string state, int localPort, int remotePort, string remoteAddress)> GetTcpConnections()
    {
        var list = new List<(int, string, int, int, string)>();
        var v4 = ReadTable((IntPtr buf, int declared) =>
        {
            int d = declared;
            return GetExtendedTcpTable(buf, ref d, false, AF_INET, TCP_TABLE_OWNER_PID_ALL, 0);
        }, 24);
        if (v4 != null)
        {
            int count = BitConverter.ToInt32(v4, 0);
            for (int i = 0; i < count; i++)
            {
                int off = 4 + i * 24;
                if (off + 24 > v4.Length) break;
                int state = BitConverter.ToInt32(v4, off);
                int localPort = NetworkPort(v4, off + 8);
                string remoteText = FormatV4(BitConverter.ToInt32(v4, off + 12));
                int remotePort = NetworkPort(v4, off + 16);
                int pid = BitConverter.ToInt32(v4, off + 20);
                if (pid > 0) list.Add((pid, StateName(state), localPort, remotePort, remoteText));
            }
        }

        var v6 = ReadTable((IntPtr buf, int declared) =>
        {
            int d = declared;
            return GetExtendedTcpTable(buf, ref d, false, AF_INET6, TCP_TABLE_OWNER_PID_ALL, 0);
        }, 60);
        if (v6 != null)
        {
            int count = BitConverter.ToInt32(v6, 0);
            for (int i = 0; i < count; i++)
            {
                int off = 4 + i * 60;
                if (off + 60 > v6.Length) break;
                int state = BitConverter.ToInt32(v6, off);
                int localPort = NetworkPort(v6, off + 20);
                var remoteBytes = new byte[16];
                Array.Copy(v6, off + 24, remoteBytes, 0, 16);
                string remoteText;
                try { remoteText = new System.Net.IPAddress(remoteBytes).ToString(); }
                catch { remoteText = "::"; }
                int remotePort = NetworkPort(v6, off + 44);
                int pid = BitConverter.ToInt32(v6, off + 56);
                if (pid > 0) list.Add((pid, StateName(state), localPort, remotePort, remoteText));
            }
        }
        return list;
    }

    private static string FormatV4(int raw)
    {
        var bytes = BitConverter.GetBytes(raw);
        return bytes[0] + "." + bytes[1] + "." + bytes[2] + "." + bytes[3];
    }

    private static string StateName(int state) => state switch
    {
        1 => "ESTABLISHED",
        2 => "SYN_SENT",
        3 => "SYN_RECEIVED",
        4 => "FIN_WAIT_1",
        5 => "FIN_WAIT_2",
        6 => "TIME_WAIT",
        7 => "CLOSED",
        8 => "CLOSE_WAIT",
        9 => "LAST_ACK",
        10 => "LISTEN",
        11 => "CLOSING",
        12 => "DELETE_TCB",
        _ => "UNKNOWN",
    };

    internal static int PortFromNetwork(int raw)
    {
        int v = raw & 0xFFFF;
        return ((v & 0xFF) << 8) | ((v >> 8) & 0xFF);
    }
}
