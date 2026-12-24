using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Threading;
using NetToolkits.Controls;
using NetToolkits.Modules.NetMoniter.Data;
using NetToolkits.Modules.NetMoniter.Services;
using NetToolkits.Modules.NetMoniter.Views;
using NetToolkits.Services;
using NetToolkits.Views;
using Application = System.Windows.Application;
using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using StartupEventArgs = System.Windows.StartupEventArgs;
using ExitEventArgs = System.Windows.ExitEventArgs;
using DispatcherUnhandledExceptionEventArgs = System.Windows.Threading.DispatcherUnhandledExceptionEventArgs;

namespace NetToolkits;

/// <summary>Application entry point: licence gate, storage, sampling, tray, floating window and shell.</summary>
public partial class App : Application
{
    /// <summary>Alert engine configuration shared with the alerts page.</summary>
    public AlertEngine.Options AlertOptions { get; } = new();

    public static App Instance => (App)Current;

    /// <summary>Version shown in the UI, e.g. <c>0.1.0-beta</c>.</summary>
    public static string Version { get; } = ReadVersion();

    public static bool IsBeta => Version.Contains("-beta", StringComparison.OrdinalIgnoreCase);

    public SettingsStore Settings { get; private set; } = null!;
    public Database Db { get; private set; } = null!;
    public TrafficStore Store { get; private set; } = null!;
    public TrafficService Traffic { get; private set; } = null!;
    public ViewBridge Bridge { get; private set; } = new();

    /// <summary>Risk library backing PCDN alerts and the risk page.</summary>
    public RiskLibrary RiskLibrary { get; private set; } = null!;

    /// <summary>Threshold and PCDN alerting, evaluated on every sample.</summary>
    public AlertEngine Alerts { get; private set; } = null!;

    /// <summary>NetCapture session metadata collector (no payloads).</summary>
    public Services.NetCapture.CaptureEngine Capture { get; private set; } = null!;

    /// <summary>NetCapture HTTPS inspection proxy, only created when the user enables it.</summary>
    public Services.NetCapture.InspectionProxy? Proxy { get; private set; }

    public Services.NetCapture.CertificateAuthority CertificateAuthority { get; private set; } = null!;

    /// <summary>Outcome of the last system proxy takeover / restore, surfaced on the capture page.</summary>
    public string? SystemProxyMessage { get; private set; }

    // ---- button press motion (styles in App.xaml route their press events here) ----

    private void OnButtonPressDown(object sender, System.Windows.Input.MouseButtonEventArgs e) =>
        AnimateButtonScale(sender, 0.955, 70);

    private void OnButtonRelease(object sender, System.Windows.Input.MouseEventArgs e) =>
        AnimateButtonScale(sender, 1.0, 170);

    /// <summary>
    /// Quick "press in / spring back" scale on the button's template border. Purely visual: it never
    /// touches layout, and it honours the "过渡动画" setting.
    /// </summary>
    private static void AnimateButtonScale(object sender, double scale, int milliseconds)
    {
        if (!Controls.Anim.Enabled) return;
        if (sender is not System.Windows.Controls.Control control) return;
        try
        {
            var border = control.Template?.FindName("Bd", control) as System.Windows.FrameworkElement;
            if (border == null) return;
            if (border.RenderTransform is not System.Windows.Media.ScaleTransform transform)
            {
                transform = new System.Windows.Media.ScaleTransform(1, 1);
                border.RenderTransformOrigin = new System.Windows.Point(0.5, 0.5);
                border.RenderTransform = transform;
            }
            var duration = new System.Windows.Duration(TimeSpan.FromMilliseconds(milliseconds));
            var ease = new System.Windows.Media.Animation.CubicEase
            {
                EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut,
            };
            var animation = new System.Windows.Media.Animation.DoubleAnimation(scale, duration)
            {
                EasingFunction = ease,
                FillBehavior = System.Windows.Media.Animation.FillBehavior.HoldEnd,
            };
            transform.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleXProperty, animation);
            transform.BeginAnimation(System.Windows.Media.ScaleTransform.ScaleYProperty, animation);
        }
        catch
        {
            // A failed flourish must never break the click itself.
        }
    }


    /// <summary>True when no writable database could be opened; history lives in memory only.</summary>
    public bool StorageUnavailable { get; private set; }

    /// <summary>On-disk NetNoder history powering the 观测记录 page.</summary>
    public Services.NodeHistoryStore? NodeHistory { get; private set; }

    /// <summary>Raised after each probe result so open pages can refresh.</summary>
    public event Action<IReadOnlyList<Services.NetNoder.NodeResult>>? NodeRunFinished;

    /// <summary>Notifies listeners that another probe result landed.</summary>
    public void NotifyNodeRun(IReadOnlyList<Services.NetNoder.NodeResult> results) => NodeRunFinished?.Invoke(results);

    private readonly List<Services.NetNoder.NodeResult> _nodeResults = new();

    /// <summary>Module currently displayed by the shell (moniter / noder / capture).</summary>
    public string CurrentModule { get; private set; } = "moniter";

    public bool IsShuttingDown { get; private set; }

    /// <summary>Unread alert counter shown on the floating window badge.</summary>
    public int UnreadAlerts { get; private set; }

    /// <summary>Number of alerts currently flagged as high risk (PCDN / suspicious upload).</summary>
    public int RiskyAlerts { get; private set; }

    public void UpdateAlertCounters(int unread, int risky)
    {
        UnreadAlerts = unread;
        RiskyAlerts = risky;
        _floating?.UpdateAlerts(unread, risky);
    }

    /// <summary>Builds the alert configuration from persisted settings.</summary>
    private void LoadAlertOptions()
    {
        AlertOptions.Enabled = Settings.AlertEnabled;
        AlertOptions.Target = Settings.AlertTarget;
        AlertOptions.DownloadLimitKbps = Settings.AlertDownloadKbps;
        AlertOptions.UploadLimitKbps = Settings.AlertUploadKbps;
        AlertOptions.WindowMinutes = Settings.AlertWindowMinutes;
        AlertOptions.SustainSeconds = Settings.AlertSustainSeconds;
        AlertOptions.CooldownMinutes = Settings.AlertCooldownMinutes;
        AlertOptions.Notify = Settings.AlertNotify;
        AlertOptions.SoundEnabled = Settings.AlertSound;
        AlertOptions.PcdnEnabled = Settings.PcdnEnabled;
        AlertOptions.PcdnUploadKbps = Settings.PcdnUploadKbps;
        AlertOptions.PcdnWindowMinutes = Settings.PcdnWindowMinutes;
        AlertOptions.PcdnRatio = Settings.PcdnRatio;
        AlertOptions.NightRuleEnabled = Settings.PcdnNightRule;
        AlertOptions.Ignored = new HashSet<string>(Settings.AlertIgnored, StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>Tray balloon + unread badge when an alert fires.</summary>
    private void OnAlertRaised(object? sender, AlertRecord record)
    {
        Dispatcher.BeginInvoke(() =>
        {
            UpdateAlertCounters(Alerts.UnreadCount, Alerts.RiskCount);
            if (AlertOptions.Notify && record.Severity != AlertSeverity.Info && _tray != null)
            {
                try
                {
                    _tray.BalloonTipTitle = record.Title;
                    _tray.BalloonTipText = record.Detail;
                    _tray.BalloonTipIcon = System.Windows.Forms.ToolTipIcon.Warning;
                    _tray.ShowBalloonTip(5000);
                }
                catch { }
            }
            if (AlertOptions.SoundEnabled && record.Severity != AlertSeverity.Info)
            {
                try { System.Media.SystemSounds.Exclamation.Play(); } catch { }
            }
        });
    }

    /// <summary>Enables or disables the local HTTPS inspection proxy.</summary>
    public bool ToggleProxy(bool enable, int port, out string message)
    {
        message = string.Empty;
        if (enable)
        {
            // A busy port is the most common reason the proxy "starts" but records nothing, so check
            // it up front and name the owning process instead of failing silently.
            string? owner = Services.NetCapture.PortInspector.DescribeOwner(port);
            if (owner != null)
            {
                message = $"端口 {port} 已被占用（{owner}）。换一个端口，或关闭占用该端口的程序后再试。";
                Proxy?.Dispose();
                Proxy = null;
                return false;
            }
            Proxy ??= new Services.NetCapture.InspectionProxy(CertificateAuthority);
            if (Proxy.Running) { message = "代理已在运行：" + Proxy.Port; return true; }
            if (!Proxy.Start(port, out string error))
            {
                message = $"启动本地代理失败（端口 {port}）：{error}";
                Proxy = null;
                return false;
            }
            message = $"本地代理已启动：127.0.0.1:{Proxy.Port}";
            ApplySystemProxyRouting(Proxy.Port);
            if (!string.IsNullOrEmpty(SystemProxyMessage)) message += " · " + SystemProxyMessage;
            return true;
        }

        Proxy?.Dispose();
        Proxy = null;
        RestoreSystemProxy();
        message = "本地代理已停止" + (string.IsNullOrEmpty(SystemProxyMessage) ? "" : " · " + SystemProxyMessage);
        return true;
    }

    /// <summary>
    /// Makes the local proxy the machine's HTTP proxy, the same one-click flow ProxyPin offers, so the
    /// user does not have to configure every browser by hand. An already enabled system proxy (a local
    /// accelerator, for example) is kept as the upstream hop instead of being cut off.
    /// </summary>
    private void ApplySystemProxyRouting(int port)
    {
        SystemProxyMessage = null;
        if (Proxy == null) return;
        string self = "127.0.0.1:" + port;

        var snapshot = Services.NetCapture.SystemProxyManager.Capture();
        string? existing = snapshot.WasEnabled ? snapshot.EffectiveServer : null;
        if (!string.IsNullOrWhiteSpace(existing) && !Services.NetCapture.SystemProxyManager.IsSameEndpoint(existing, self))
        {
            Proxy.Upstream = existing;
        }

        if (!Settings.TakeSystemProxy)
        {
            SystemProxyMessage = string.IsNullOrWhiteSpace(Proxy.Upstream)
                ? "未接管系统代理，请把要分析的应用代理指向 " + self
                : "未接管系统代理，上游链式 " + Proxy.Upstream;
            return;
        }

        if (!Services.NetCapture.SystemProxyManager.Apply(self, snapshot.ProxyOverride, out string error))
        {
            SystemProxyMessage = "接管系统代理失败：" + error;
            return;
        }

        Settings.SystemProxyOwned = true;
        Settings.SystemProxyEndpoint = self;
        Settings.SystemProxyBackup = System.Text.Json.JsonSerializer.Serialize(snapshot);
        SystemProxyMessage = string.IsNullOrWhiteSpace(Proxy.Upstream)
            ? "系统代理已指向 " + self
            : $"系统代理已指向 {self}，上游 {Proxy.Upstream}";
    }

    /// <summary>Puts the user's own proxy settings back (normal stop, app exit, or crash recovery).</summary>
    private void RestoreSystemProxy()
    {
        if (!Settings.SystemProxyOwned) return;
        try
        {
            var snapshot = string.IsNullOrWhiteSpace(Settings.SystemProxyBackup)
                ? null
                : System.Text.Json.JsonSerializer.Deserialize<Services.NetCapture.SystemProxySnapshot>(Settings.SystemProxyBackup);
            if (snapshot == null)
            {
                SystemProxyMessage = "系统代理备份缺失，未做恢复";
            }
            else if (Services.NetCapture.SystemProxyManager.Restore(snapshot, out string error))
            {
                SystemProxyMessage = "已恢复原有系统代理设置";
            }
            else
            {
                SystemProxyMessage = "恢复系统代理失败：" + error;
            }
        }
        catch (Exception ex)
        {
            SystemProxyMessage = "恢复系统代理出错：" + ex.Message;
        }
        finally
        {
            Settings.SystemProxyOwned = false;
            Settings.SystemProxyEndpoint = "";
            Settings.SystemProxyBackup = "";
        }
    }

    /// <summary>
    /// Applies (or reverts) the system proxy takeover for an already running proxy, so toggling the
    /// checkbox on the capture page takes effect without restarting the proxy.
    /// </summary>
    public string? SyncSystemProxyRouting()
    {
        if (Proxy == null)
        {
            RestoreSystemProxy();
            return SystemProxyMessage;
        }
        if (Settings.TakeSystemProxy)
        {
            ApplySystemProxyRouting(Proxy.Port);
        }
        else
        {
            RestoreSystemProxy();
            SystemProxyMessage = "已停止接管系统代理（如需分析，请把应用代理指向 127.0.0.1:" + Proxy.Port + "）";
        }
        return SystemProxyMessage;
    }

    public IReadOnlyList<Services.NetNoder.NodeResult> NodeResults => _nodeResults;

    public void RecordNodeResults(IReadOnlyList<Services.NetNoder.NodeResult> results)
    {
        _nodeResults.InsertRange(0, results);
        if (_nodeResults.Count > 300) _nodeResults.RemoveRange(300, _nodeResults.Count - 300);
    }

    public void ContributeNodeResults(IReadOnlyList<Services.NetNoder.NodeResult> results)
    {
        var dialog = new Views.AnonReportDialog(Services.PayloadKind.NodeObservation, results);
        dialog.Owner = MainWindow;
        dialog.ShowDialog();
    }

    private System.Windows.Forms.NotifyIcon? _tray;
    private FloatingWindow? _floating;
    /// <summary>In-shell About page, created on first use and then kept alive.</summary>
    public AboutWindow? AboutPage { get; private set; }

    /// <summary>Creates the About page once (it reads dependency versions on construction).</summary>
    public AboutWindow CreateAboutPage()
    {
        AboutPage ??= new AboutWindow();
        return AboutPage;
    }

    public event EventHandler<string>? ModuleChanged;

    private const string InstanceMutexName = @"Local\NetToolkits.Instance.7D1F0A2C";
    private const string ActivateEventName = @"Local\NetToolkits.Activate.7D1F0A2C";
    private Mutex? _instanceMutex;
    private EventWaitHandle? _activateEvent;
    private RegisteredWaitHandle? _activateWait;

    /// <summary>True when this process owns the application mutex.</summary>
    private bool TryBecomePrimaryInstance()
    {
        // Test/screenshot harnesses run next to a live instance; they opt out of the single-instance
        // gate instead of stealing focus from the user's running copy.
        if (Environment.GetEnvironmentVariable("NETTOOLKITS_NO_SINGLE_INSTANCE") == "1") return true;

        _instanceMutex = new Mutex(initiallyOwned: true, InstanceMutexName, out bool created);
        if (!created)
        {
            _instanceMutex.Dispose();
            _instanceMutex = null;
            return false;
        }

        // A second instance signals this event; we bring the main window forward instead of starting up.
        _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
        _activateWait = ThreadPool.RegisterWaitForSingleObject(_activateEvent, (_, _) =>
        {
            Dispatcher.BeginInvoke(() =>
            {
                if (MainWindow is not Window window) return;
                if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
                window.Show();
                window.Activate();
                window.Topmost = true;
                window.Topmost = false;
            });
        }, null, Timeout.Infinite, executeOnlyOnce: false);
        return true;
    }

    /// <summary>Asks the already running instance to show itself.</summary>
    private static void ActivateExistingInstance()
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting(ActivateEventName, out var handle))
            {
                using (handle) handle.Set();
            }
        }
        catch
        {
            // If the primary is still starting up, doing nothing is acceptable.
        }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        Log($"===== session start pid={Environment.ProcessId} args=[{string.Join(" ", e.Args)}] admin={Modules.NetMoniter.Native.Elevation.IsAdministrator()} ----");

        // Single instance: elevate/restart and double-clicking a shortcut must not leave two
        // copies (two tray icons, two probes, doubled traffic estimates) running side by side.
        if (!TryBecomePrimaryInstance())
        {
            Log("another instance is running; activating it and exiting");
            ActivateExistingInstance();
            Shutdown(0);
            return;
        }

        DispatcherUnhandledException += OnUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += (_, args) => Log("fatal: " + (args.ExceptionObject as Exception));

        Settings = new SettingsStore();
        Log("settings loaded: " + Settings.Root);

        // A previous run may have exited while it was the system proxy; put the user's proxy back
        // before anything else happens, otherwise they are left with a dead 127.0.0.1 proxy.
        try
        {
            if (Settings.SystemProxyOwned &&
                Services.NetCapture.SystemProxyManager.IsSameEndpoint(
                    Services.NetCapture.SystemProxyManager.CurrentEndpoint(), Settings.SystemProxyEndpoint))
            {
                RestoreSystemProxy();
                Log("system proxy restored after unclean shutdown: " + (SystemProxyMessage ?? "ok"));
            }
        }
        catch (Exception ex)
        {
            Log("system proxy recovery failed: " + ex.Message);
        }

        ThemeManager.Apply(ParseTheme(Settings.Theme));
        Anim.Enabled = Settings.EnableAnimations;

        // ---- licence gate: the rest of the app must not start before the user accepts ----
        if (Settings.EulaAcceptedVersion != Eula.Version)
        {
            if (!ShowLicenceGate())
            {
                Shutdown(0);
                return;
            }
            Settings.EulaAcceptedVersion = Eula.Version;
            Settings.EulaAcceptedAt = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            Log("eula accepted v" + Eula.Version);
        }

        // A locked or half-written database must never stop the app: fall back to a fresh file.
        Database? db = TryOpenDatabase(Settings.DatabasePath);
        if (db == null)
        {
            db = TryOpenDatabase(Path.Combine(Settings.Root, "netpulse-" + DateTime.Now.ToString("yyyyMMddHHmmss") + ".db"));
        }
        if (db == null)
        {
            db = TryOpenDatabase(Path.Combine(Path.GetTempPath(), "netpulse.db"));
        }
        if (db == null)
        {
            // Storage is unavailable (permissions, full disk, managed device). Monitoring can still
            // keep running, so warn and continue instead of refusing to start. The temp profile is
            // tried first, then a session-only file next to the data directory.
            string fallback = Path.Combine(Path.GetTempPath(), "NetToolkits", "netpulse.db");
            db = TryOpenDatabase(fallback);
            if (db == null)
            {
                Log("no writable database; history will not be persisted");
                StorageUnavailable = true;
                db = TryOpenDatabase(Path.Combine(Settings.Root, "netpulse-session-" + Environment.ProcessId + ".db"));
                if (db == null)
                {
                    // Nothing is writable: open an in-process SQLite database so the UI still runs.
                    db = new Database("file::memory:?cache=shared", skipProbe: true);
                    Log("storage fully unavailable; running entirely in memory");
                }
            }
            else
            {
                Log("using fallback database: " + fallback);
            }
        }
        Db = db;
        Store = new TrafficStore(Db);
        Log("database ready: " + Settings.DatabasePath);

        Traffic = new TrafficService();
        Traffic.AttachStore(Store);

        RiskLibrary = new RiskLibrary(Settings.Root);
        Alerts = new AlertEngine(RiskLibrary);
        Alerts.AlertRaised += OnAlertRaised;
        Traffic.Sample += (_, snapshot) => Alerts.Update(snapshot, AlertOptions);
        LoadAlertOptions();

        Capture = new Services.NetCapture.CaptureEngine();
        CertificateAuthority = new Services.NetCapture.CertificateAuthority(Settings.Root);
        NodeHistory = new Services.NodeHistoryStore(Settings.Root);

        try
        {
            Store.PurgeOlderThan(DateTime.Now.AddDays(-Settings.RetentionDays));
        }
        catch (Exception ex)
        {
            Log("purge failed: " + ex.Message);
        }

        bool forceElevated = e.Args.Any(a => a.Equals("--elevated", StringComparison.OrdinalIgnoreCase));
        bool wantEnhanced = forceElevated || Settings.StartElevated;
        // Never block startup on the ETW handshake: the UI opens in the fast standard mode and the
        // kernel session is attached afterwards.
        Traffic.StartStandard();
        Traffic.Start();

        var window = new MainWindow();
        MainWindow = window;
        Bridge.MainWindow = window;
        window.Show();
        InitTray();
        Log("window shown; traffic mode=" + Traffic.Mode + " state=" + Traffic.EtwState);

        if (wantEnhanced && Modules.NetMoniter.Native.Elevation.IsAdministrator())
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                Log("attaching ETW after startup");
                Traffic.Restart(CollectionMode.Enhanced);
                Log("ETW attach result: mode=" + Traffic.Mode + " state=" + Traffic.EtwState + " error=" + (Traffic.LastError ?? "-"));

            }), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        }

        if (Settings.FloatingWindow)
        {
            ToggleFloatingWindow(forceShow: true);
        }

        if (Settings.StartMinimized && e.Args.Any(a => a == "--minimized"))
        {
            window.WindowState = WindowState.Minimized;
            window.Hide();
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        IsShuttingDown = true;
        _tray?.Dispose();
        _tray = null;
        // Never leave the machine pointed at a proxy that is about to disappear.
        try
        {
            if (Proxy?.Running == true) ToggleProxy(false, 0, out _);
            else RestoreSystemProxy();
        }
        catch (Exception ex)
        {
            Log("system proxy could not be restored on exit: " + ex.Message);
        }
        try { Traffic?.Dispose(); } catch { }
        try { Db?.Dispose(); } catch { }
        base.OnExit(e);
    }

    private static Services.ThemeMode ParseTheme(string value) => value switch
    {
        "Light" => Services.ThemeMode.Light,
        "System" => Services.ThemeMode.System,
        _ => Services.ThemeMode.Dark,
    };

    private static string ReadVersion()
    {
        var assembly = typeof(App).Assembly;
        var info = assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
            .OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
            .FirstOrDefault()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            // Strip the source-revision suffix ("+abcdef") if present.
            int plus = info.IndexOf('+');
            return plus > 0 ? info[..plus] : info;
        }
        return (assembly.GetName().Version?.ToString(3) ?? "0.1.0") + "-beta";
    }

    private bool ShowLicenceGate()
    {
        var gate = new Views.EulaWindow { Owner = null };
        var result = gate.ShowDialog();
        return result == true && gate.Accepted;
    }

    /// <summary>Reopens the licence text from the settings page.</summary>
    public void ShowLicence()
    {
        var gate = new Views.EulaWindow { Owner = MainWindow };
        gate.ShowDialog();
    }

    /// <summary>Routes the shell to the About page.</summary>
    public void ShowAbout()
    {
        (MainWindow as MainWindow)?.EnsureAboutPage();
        (MainWindow as MainWindow)?.ShowAboutPage();
    }

    public void ShowModule(string module)
    {
        CurrentModule = module;
        ModuleChanged?.Invoke(this, module);
    }

    /// <summary>Toggles the always-on-top mini readout.</summary>
    public void ToggleFloatingWindow(bool forceShow = false)
    {
        if (_floating == null)
        {
            _floating = new FloatingWindow();
            _floating.Closed += (_, _) => _floating = null;
        }

        bool show = forceShow || !_floating.IsVisible;
        if (show)
        {
            _floating.ApplySettings();
            _floating.Show();
            _floating.Activate();
            Settings.FloatingWindow = true;
        }
        else
        {
            _floating.Hide();
            Settings.FloatingWindow = false;
        }
    }

    public FloatingWindow? Floating => _floating;

    /// <summary>Today's aggregate from the store (sum of every process row).</summary>
    public long TodayTotal()
    {
        try
        {
            var summary = Store.QuerySummary(DateTime.Today, DateTime.Now);
            return summary.Total;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>Tray icon keeps the app alive while the window is hidden.</summary>
    private void InitTray()
    {
        try
        {
            _tray = new System.Windows.Forms.NotifyIcon
            {
                Text = "NetToolkits",
                Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? System.Drawing.SystemIcons.Application,
                Visible = true,
            };
            // One click on the tray icon opens the mini window; a double click opens the main window.
            // The single click waits out the double-click interval so the pair does not flicker.
            _tray.MouseClick += OnTrayMouseClick;
            _tray.MouseUp += OnTrayMouseUp;
            _tray.DoubleClick += (_, _) =>
            {
                _trayClickTimer?.Stop();
                Bridge.ShowMainWindow();
            };
        }
        catch (Exception ex)
        {
            Log("tray init failed: " + ex.Message);
            _tray = null;
        }
    }

    private System.Windows.Controls.ContextMenu? _trayMenu;

    /// <summary>Right click opens the themed menu, rebuilt each time so its labels match the state.</summary>
    private void OnTrayMouseUp(object? sender, System.Windows.Forms.MouseEventArgs e)
    {
        if (e.Button != System.Windows.Forms.MouseButtons.Right) return;
        try
        {
            _trayMenu = BuildTrayMenu();
            _trayMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
            _trayMenu.IsOpen = true;
        }
        catch (Exception ex)
        {
            Log("tray menu failed: " + ex.Message);
        }
    }

    /// <summary>
    /// Builds the tray menu with the app's own popup styling. The menu is a WPF ContextMenu (not a
    /// WinForms ContextMenuStrip) so it follows the dark/light theme, corner radius and hover colours.
    /// </summary>
    private System.Windows.Controls.ContextMenu BuildTrayMenu()
    {
        var menu = new System.Windows.Controls.ContextMenu
        {
            Style = (Style)Resources["AppContextMenu"],
            StaysOpen = false,
        };

        menu.Items.Add(TrayMenuItem("⤢", "显示主窗口", () => Bridge.ShowMainWindow()));
        menu.Items.Add(TrayMenuItem("▭", _floating?.IsVisible == true ? "隐藏悬浮窗" : "显示悬浮窗", () => ToggleFloatingWindow()));
        menu.Items.Add(TrayMenuItem(Traffic.IsPaused ? "▶" : "⏸", Traffic.IsPaused ? "继续采集" : "暂停采集", () => Traffic.TogglePause()));
        menu.Items.Add(new System.Windows.Controls.Separator { Style = (Style)Resources["AppMenuSeparator"] });
        menu.Items.Add(TrayMenuItem("ⓘ", "关于 NetToolkits", () => ShowAbout()));
        menu.Items.Add(new System.Windows.Controls.Separator { Style = (Style)Resources["AppMenuSeparator"] });
        menu.Items.Add(TrayMenuItem("✕", "退出 NetToolkits", () => Bridge.CloseForReal()));
        return menu;
    }

    private System.Windows.Controls.MenuItem TrayMenuItem(string icon, string text, Action action)
    {
        var label = new System.Windows.Controls.TextBlock
        {
            Text = text,
            FontFamily = new System.Windows.Media.FontFamily("Microsoft YaHei UI"),
            FontSize = 12.5,
            Foreground = (System.Windows.Media.Brush)Resources["TextBrush"],
        };
        var glyph = new System.Windows.Controls.TextBlock
        {
            Text = icon,
            Width = 20,
            FontSize = 12,
            Margin = new System.Windows.Thickness(0, 0, 8, 0),
            Foreground = (System.Windows.Media.Brush)Resources["MutedBrush"],
        };
        var header = new System.Windows.Controls.StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
        header.Children.Add(glyph);
        header.Children.Add(label);

        var item = new System.Windows.Controls.MenuItem
        {
            Header = header,
            Style = (Style)Resources["AppMenuItem"],
        };
        item.Click += (_, _) => action();
        return item;
    }

    private System.Windows.Threading.DispatcherTimer? _trayClickTimer;

    private void OnTrayMouseClick(object? sender, System.Windows.Forms.MouseEventArgs e)
    {
        if (e.Button != System.Windows.Forms.MouseButtons.Left) return;
        if (_trayClickTimer == null)
        {
            _trayClickTimer = new System.Windows.Threading.DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(System.Windows.Forms.SystemInformation.DoubleClickTime),
            };
            _trayClickTimer.Tick += (_, _) =>
            {
                _trayClickTimer!.Stop();
                ToggleFloatingWindow();
            };
        }
        _trayClickTimer.Stop();
        _trayClickTimer.Start();
    }

    /// <summary>Updates the tray tooltip with the current throughput.</summary>
    public void UpdateTrayText(string text)
    {
        if (_tray == null) return;
        try
        {
            _tray.Text = text.Length > 63 ? text[..63] : text;
        }
        catch { }
    }

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        Log("unhandled: " + e.Exception);
        MessageBox.Show("发生未处理的错误：\n" + e.Exception.Message, "NetToolkits", MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }

    private static Database? TryOpenDatabase(string path)
    {
        try
        {
            var db = new Database(path);
            Log("opened database " + path);
            return db;
        }
        catch (Exception ex)
        {
            Log("open failed for " + path + ": " + ex.Message);
            return null;
        }
    }

    internal static void Log(string message)
    {
        Console.Error.WriteLine("[NetToolkits] " + message);
        try
        {
            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NetToolkits");
            Directory.CreateDirectory(dir);
            File.AppendAllText(Path.Combine(dir, "netpulse.log"), $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}");
        }
        catch { }
    }
}
