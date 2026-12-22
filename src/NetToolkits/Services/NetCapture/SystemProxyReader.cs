using System;
using Microsoft.Win32;

namespace NetToolkits.Services.NetCapture;

/// <summary>Reads the per-user WinINET proxy configuration.</summary>
public static class SystemProxyReader
{
    private const string KeyPath = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";

    /// <summary>Returns "host:port" when a proxy is enabled, otherwise null.</summary>
    public static string? Current()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(KeyPath);
            if (key == null) return null;
            if (!int.TryParse(key.GetValue("ProxyEnable")?.ToString(), out int enabled) || enabled == 0) return null;
            string? server = key.GetValue("ProxyServer")?.ToString();
            if (string.IsNullOrWhiteSpace(server)) return null;

            // "http=1.2.3.4:8080;https=..." is also legal; take the http entry.
            foreach (string part in server.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                string candidate = part;
                int eq = candidate.IndexOf('=');
                if (eq >= 0)
                {
                    if (!candidate.StartsWith("http=", StringComparison.OrdinalIgnoreCase)) continue;
                    candidate = candidate[(eq + 1)..];
                }
                if (!candidate.Contains(':')) candidate += ":8080";
                return candidate.Trim();
            }
        }
        catch
        {
            // Registry access can be denied in hardened environments.
        }
        return null;
    }

    /// <summary>True when the current WinINET proxy points at our own listener.</summary>
    public static bool PointsAt(int port)
    {
        string? current = Current();
        return current != null && current.EndsWith(":" + port, StringComparison.Ordinal);
    }
}
