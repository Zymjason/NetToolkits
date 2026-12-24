using System;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace NetToolkits.Services.NetCapture;

/// <summary>WinINET (browser / system) proxy configuration as it was before we touched it.</summary>
public sealed class SystemProxySnapshot
{
    public int ProxyEnable { get; init; }
    public string? ProxyServer { get; init; }
    public string? ProxyOverride { get; init; }
    public string? AutoConfigUrl { get; init; }

    public bool WasEnabled => ProxyEnable != 0;
    public string? EffectiveServer => string.IsNullOrWhiteSpace(ProxyServer) ? null : ProxyServer;
}

/// <summary>
/// Turns this process into the machine's HTTP proxy, the way ProxyPin does: write the WinINET
/// per-user proxy (no administrator needed), tell the running apps to pick it up, and restore the
/// previous values afterwards so the user's own proxy setup survives.
/// </summary>
public static class SystemProxyManager
{
    private const string InternetSettingsKey = @"Software\Microsoft\Windows\CurrentVersion\Internet Settings";
    private const int InternetOptionRefresh = 37;
    private const int InternetOptionSettingsChanged = 39;
    private const string DefaultBypass = "localhost;127.*;10.*;172.16.*;172.17.*;172.18.*;172.19.*;172.2*;172.30.*;172.31.*;192.168.*;<local>";

    [DllImport("wininet.dll", SetLastError = true)]
    private static extern bool InternetSetOption(IntPtr hInternet, int option, IntPtr buffer, int bufferLength);

    public static SystemProxySnapshot Capture()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(InternetSettingsKey, false);
            if (key == null) return new SystemProxySnapshot { ProxyEnable = 0 };
            return new SystemProxySnapshot
            {
                ProxyEnable = key.GetValue("ProxyEnable") is int enable ? enable : 0,
                ProxyServer = key.GetValue("ProxyServer") as string,
                ProxyOverride = key.GetValue("ProxyOverride") as string,
                AutoConfigUrl = key.GetValue("AutoConfigURL") as string,
            };
        }
        catch
        {
            return new SystemProxySnapshot { ProxyEnable = 0 };
        }
    }

    /// <summary>True when the machine currently routes through some enabled proxy.</summary>
    public static bool IsProxyEnabled()
    {
        var snapshot = Capture();
        return snapshot.WasEnabled && !string.IsNullOrWhiteSpace(snapshot.ProxyServer);
    }

    /// <summary>Points the system proxy at <paramref name="endpoint"/> ("127.0.0.1:8899").</summary>
    public static bool Apply(string endpoint, string? existingBypass, out string error)
    {
        error = string.Empty;
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(InternetSettingsKey, true);
            if (key == null)
            {
                error = "无法打开 Internet 设置注册表项";
                return false;
            }
            string bypass = string.IsNullOrWhiteSpace(existingBypass) ? DefaultBypass : MergeBypass(existingBypass);
            key.SetValue("ProxyServer", endpoint, RegistryValueKind.String);
            key.SetValue("ProxyEnable", 1, RegistryValueKind.DWord);
            key.SetValue("ProxyOverride", bypass, RegistryValueKind.String);
            // A PAC file would win over the manual proxy, so switch it off while we are in front.
            key.DeleteValue("AutoConfigURL", false);
            Notify();
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static bool Restore(SystemProxySnapshot snapshot, out string error)
    {
        error = string.Empty;
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(InternetSettingsKey, true);
            if (key == null)
            {
                error = "无法打开 Internet 设置注册表项";
                return false;
            }
            key.SetValue("ProxyEnable", snapshot.ProxyEnable, RegistryValueKind.DWord);
            if (snapshot.ProxyServer != null) key.SetValue("ProxyServer", snapshot.ProxyServer, RegistryValueKind.String);
            else key.DeleteValue("ProxyServer", false);
            if (snapshot.ProxyOverride != null) key.SetValue("ProxyOverride", snapshot.ProxyOverride, RegistryValueKind.String);
            else key.DeleteValue("ProxyOverride", false);
            if (!string.IsNullOrWhiteSpace(snapshot.AutoConfigUrl))
                key.SetValue("AutoConfigURL", snapshot.AutoConfigUrl, RegistryValueKind.String);
            else key.DeleteValue("AutoConfigURL", false);
            Notify();
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>Current endpoint the system proxy points at, or null when it is off.</summary>
    public static string? CurrentEndpoint()
    {
        var snapshot = Capture();
        return snapshot.WasEnabled ? snapshot.EffectiveServer : null;
    }

    /// <summary>Splits "host:port" (or just "host") into its parts.</summary>
    public static (string host, int port) SplitEndpoint(string endpoint, int defaultPort)
    {
        string text = endpoint.Trim();
        int colon = text.LastIndexOf(':');
        if (colon > 0 && int.TryParse(text[(colon + 1)..], out int port)) return (text[..colon], port);
        return (text, defaultPort);
    }

    public static bool IsSameEndpoint(string? endpoint, string hostPort)
    {
        if (string.IsNullOrWhiteSpace(endpoint)) return false;
        var (host, port) = SplitEndpoint(endpoint, 80);
        var (otherHost, otherPort) = SplitEndpoint(hostPort, 80);
        return port == otherPort && string.Equals(host, otherHost, StringComparison.OrdinalIgnoreCase);
    }

    private static string MergeBypass(string existing)
    {
        string merged = existing;
        foreach (string entry in DefaultBypass.Split(';'))
        {
            if (entry.Length > 0 && !merged.Contains(entry, StringComparison.OrdinalIgnoreCase))
                merged += ";" + entry;
        }
        return merged;
    }

    /// <summary>Without this, already-running browsers keep using the old proxy.</summary>
    private static void Notify()
    {
        try
        {
            InternetSetOption(IntPtr.Zero, InternetOptionSettingsChanged, IntPtr.Zero, 0);
            InternetSetOption(IntPtr.Zero, InternetOptionRefresh, IntPtr.Zero, 0);
        }
        catch
        {
            // Not fatal: new processes still read the registry.
        }
    }
}
