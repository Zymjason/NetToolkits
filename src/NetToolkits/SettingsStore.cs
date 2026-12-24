using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace NetToolkits;

/// <summary>Tiny JSON-backed settings file under %LOCALAPPDATA%\NetToolkits.</summary>
public sealed class SettingsStore
{
    private sealed class Model
    {
        public bool StartElevated { get; set; }
        public bool StartMinimized { get; set; }
        public bool MinimizeToTray { get; set; } = true;
        public bool AutoStart { get; set; }
        public int RetentionDays { get; set; } = 30;
        public string Theme { get; set; } = "Dark";
    public bool EnableAnimations { get; set; } = true;
    /// <summary>Debug mode keeps rows for exited/unresolvable processes instead of hiding them.</summary>
    public bool DebugMode { get; set; }
        public bool AlwaysOnTop { get; set; }
        public bool FloatingWindow { get; set; }
        /// <summary>What the tray mini window shows (all optional so the user can keep it minimal).</summary>
        public bool FloatingShowDown { get; set; } = true;
        public bool FloatingShowUp { get; set; } = true;
        public bool FloatingShowToday { get; set; } = true;
        public bool FloatingShowAlerts { get; set; } = true;
        public bool FloatingShowTopProcess { get; set; }
        public bool FloatingTopmost { get; set; } = true;
        public double FloatingLeft { get; set; } = -1;
        public double FloatingTop { get; set; } = -1;
        public string EulaAcceptedVersion { get; set; } = "";
        public string EulaAcceptedAt { get; set; } = "";
        public bool SidebarCollapsed { get; set; }
        public bool AlertEnabled { get; set; } = true;
        public string AlertTarget { get; set; } = "*";
        public double AlertDownloadKbps { get; set; } = 10240;
        public double AlertUploadKbps { get; set; } = 5120;
        public int AlertWindowMinutes { get; set; } = 5;
        public int AlertSustainSeconds { get; set; } = 30;
        public int AlertCooldownMinutes { get; set; } = 10;
        public bool AlertNotify { get; set; } = true;
        public bool AlertSound { get; set; }
        public bool PcdnEnabled { get; set; } = true;
        public double PcdnUploadKbps { get; set; } = 2048;
        public int PcdnWindowMinutes { get; set; } = 10;
        public double PcdnRatio { get; set; } = 5.0;
        public bool PcdnNightRule { get; set; } = true;
        /// <summary>Ask to install the capture root the first time the local proxy starts.</summary>
        public bool CertPromptEnabled { get; set; } = true;
        /// <summary>Point the WinINET (browser) proxy at the local inspection proxy while it runs.</summary>
        public bool TakeSystemProxy { get; set; } = true;
        /// <summary>Preferred loopback port for the local inspection proxy.</summary>
        public int CaptureProxyPort { get; set; } = 8899;
        /// <summary>Append every decrypted exchange to a JSONL session file under the data directory.</summary>
        public bool CaptureAutoRecord { get; set; }
        /// <summary>Count only the default-route adapter so virtual switches do not double the rate.</summary>
        public bool TrafficOnlyDefaultAdapter { get; set; } = true;
        /// <summary>List every running process in live monitoring, even while it has no traffic.</summary>
        public bool ShowIdleProcesses { get; set; } = true;
        /// <summary>Bookkeeping so the previous proxy settings can be restored after a crash.</summary>
        public bool SystemProxyOwned { get; set; }
        public string SystemProxyEndpoint { get; set; } = "";
        public string SystemProxyBackup { get; set; } = "";
        public List<string> AlertIgnored { get; set; } = new();
    }

    private readonly string _path;
    private Model _model = new();

    public SettingsStore()
    {
        Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NetToolkits");
        MigrateLegacyFolder(Root);
        Directory.CreateDirectory(Root);
        _path = Path.Combine(Root, "settings.json");
        Load();
    }

    /// <summary>Copies data from the pre-rename NetPulse folder once, keeping the original as a backup.</summary>
    private static void MigrateLegacyFolder(string target)
    {
        try
        {
            string legacy = Path.Combine(Path.GetDirectoryName(target)!, "NetPulse");
            if (Directory.Exists(target) && File.Exists(Path.Combine(target, "netpulse.db"))) return;
            if (!Directory.Exists(legacy)) return;
            Directory.CreateDirectory(target);
            foreach (var name in new[] { "netpulse.db", "netpulse.db-wal", "netpulse.db-shm", "settings.json", "netpulse.log" })
            {
                string source = Path.Combine(legacy, name);
                if (!File.Exists(source)) continue;
                string dest = Path.Combine(target, name);
                if (File.Exists(dest)) continue;
                try { File.Copy(source, dest); } catch { }
            }
        }
        catch
        {
            // Migration is best effort; a fresh database is created when it fails.
        }
    }

    public string Root { get; }
    public string DatabasePath => Path.Combine(Root, "netpulse.db");

    public bool StartElevated
    {
        get => _model.StartElevated;
        set { _model.StartElevated = value; Save(); }
    }

    public bool StartMinimized
    {
        get => _model.StartMinimized;
        set { _model.StartMinimized = value; Save(); }
    }

    public bool MinimizeToTray
    {
        get => _model.MinimizeToTray;
        set { _model.MinimizeToTray = value; Save(); }
    }

    public bool AutoStart
    {
        get => _model.AutoStart;
        set { _model.AutoStart = value; ApplyAutoStart(value); Save(); }
    }

    public int RetentionDays
    {
        get => _model.RetentionDays;
        set { _model.RetentionDays = Math.Clamp(value, 1, 3650); Save(); }
    }

    public string Theme
    {
        get => _model.Theme;
        set { _model.Theme = value; Save(); }
    }

    public bool EnableAnimations
    {
        get => _model.EnableAnimations;
        set { _model.EnableAnimations = value; Save(); }
    }

    public bool DebugMode
    {
        get => _model.DebugMode;
        set { _model.DebugMode = value; Save(); }
    }

    public bool AlwaysOnTop
    {
        get => _model.AlwaysOnTop;
        set { _model.AlwaysOnTop = value; Save(); }
    }

    public bool FloatingWindow
    {
        get => _model.FloatingWindow;
        set { _model.FloatingWindow = value; Save(); }
    }

    public bool FloatingShowDown
    {
        get => _model.FloatingShowDown;
        set { _model.FloatingShowDown = value; Save(); }
    }

    public bool FloatingShowUp
    {
        get => _model.FloatingShowUp;
        set { _model.FloatingShowUp = value; Save(); }
    }

    public bool FloatingShowToday
    {
        get => _model.FloatingShowToday;
        set { _model.FloatingShowToday = value; Save(); }
    }

    public bool FloatingShowAlerts
    {
        get => _model.FloatingShowAlerts;
        set { _model.FloatingShowAlerts = value; Save(); }
    }

    public bool FloatingShowTopProcess
    {
        get => _model.FloatingShowTopProcess;
        set { _model.FloatingShowTopProcess = value; Save(); }
    }

    public bool FloatingTopmost
    {
        get => _model.FloatingTopmost;
        set { _model.FloatingTopmost = value; Save(); }
    }

    public double FloatingLeft
    {
        get => _model.FloatingLeft;
        set { _model.FloatingLeft = value; Save(); }
    }

    public double FloatingTop
    {
        get => _model.FloatingTop;
        set { _model.FloatingTop = value; Save(); }
    }

    public string EulaAcceptedVersion
    {
        get => _model.EulaAcceptedVersion;
        set { _model.EulaAcceptedVersion = value; Save(); }
    }

    public string EulaAcceptedAt
    {
        get => _model.EulaAcceptedAt;
        set { _model.EulaAcceptedAt = value; Save(); }
    }

    public bool SidebarCollapsed
    {
        get => _model.SidebarCollapsed;
        set { _model.SidebarCollapsed = value; Save(); }
    }

    public bool AlertEnabled { get => _model.AlertEnabled; set { _model.AlertEnabled = value; Save(); } }
    public string AlertTarget { get => _model.AlertTarget; set { _model.AlertTarget = value; Save(); } }
    public double AlertDownloadKbps { get => _model.AlertDownloadKbps; set { _model.AlertDownloadKbps = value; Save(); } }
    public double AlertUploadKbps { get => _model.AlertUploadKbps; set { _model.AlertUploadKbps = value; Save(); } }
    public int AlertWindowMinutes { get => _model.AlertWindowMinutes; set { _model.AlertWindowMinutes = Math.Clamp(value, 1, 120); Save(); } }
    public int AlertSustainSeconds { get => _model.AlertSustainSeconds; set { _model.AlertSustainSeconds = Math.Clamp(value, 1, 600); Save(); } }
    public int AlertCooldownMinutes { get => _model.AlertCooldownMinutes; set { _model.AlertCooldownMinutes = Math.Clamp(value, 1, 240); Save(); } }
    public bool AlertNotify { get => _model.AlertNotify; set { _model.AlertNotify = value; Save(); } }
    public bool AlertSound { get => _model.AlertSound; set { _model.AlertSound = value; Save(); } }
    public bool PcdnEnabled { get => _model.PcdnEnabled; set { _model.PcdnEnabled = value; Save(); } }
    public double PcdnUploadKbps { get => _model.PcdnUploadKbps; set { _model.PcdnUploadKbps = value; Save(); } }
    public int PcdnWindowMinutes { get => _model.PcdnWindowMinutes; set { _model.PcdnWindowMinutes = Math.Clamp(value, 1, 120); Save(); } }
    public double PcdnRatio { get => _model.PcdnRatio; set { _model.PcdnRatio = Math.Clamp(value, 1, 100); Save(); } }
    public bool PcdnNightRule { get => _model.PcdnNightRule; set { _model.PcdnNightRule = value; Save(); } }
    public bool CertPromptEnabled { get => _model.CertPromptEnabled; set { _model.CertPromptEnabled = value; Save(); } }
    public bool TakeSystemProxy { get => _model.TakeSystemProxy; set { _model.TakeSystemProxy = value; Save(); } }
    public int CaptureProxyPort { get => _model.CaptureProxyPort; set { _model.CaptureProxyPort = Math.Clamp(value, 1025, 65535); Save(); } }
    public bool CaptureAutoRecord { get => _model.CaptureAutoRecord; set { _model.CaptureAutoRecord = value; Save(); } }
    public bool TrafficOnlyDefaultAdapter { get => _model.TrafficOnlyDefaultAdapter; set { _model.TrafficOnlyDefaultAdapter = value; Save(); } }
    public bool ShowIdleProcesses { get => _model.ShowIdleProcesses; set { _model.ShowIdleProcesses = value; Save(); } }
    public bool SystemProxyOwned { get => _model.SystemProxyOwned; set { _model.SystemProxyOwned = value; Save(); } }
    public string SystemProxyEndpoint { get => _model.SystemProxyEndpoint; set { _model.SystemProxyEndpoint = value; Save(); } }
    public string SystemProxyBackup { get => _model.SystemProxyBackup; set { _model.SystemProxyBackup = value; Save(); } }
    public List<string> AlertIgnored { get => _model.AlertIgnored; set { _model.AlertIgnored = value; Save(); } }

    private void Load()
    {
        try
        {
            if (File.Exists(_path))
            {
                var model = JsonSerializer.Deserialize<Model>(File.ReadAllText(_path));
                if (model != null) _model = model;
            }
        }
        catch
        {
            _model = new Model();
        }
    }

    public void Save()
    {
        try
        {
            File.WriteAllText(_path, JsonSerializer.Serialize(_model, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }

    private static void ApplyAutoStart(bool enabled)
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Run", writable: true);
            if (key == null) return;
            string? exe = Environment.ProcessPath;
            if (enabled && !string.IsNullOrEmpty(exe))
            {
                key.SetValue("NetToolkits", "\"" + exe + "\" --elevated --minimized");
            }
            else
            {
                key.DeleteValue("NetToolkits", throwOnMissingValue: false);
            }
        }
        catch { }
    }
}
