using System;
using System.Collections.Generic;
using System.Linq;
using NetToolkits.Modules.NetMoniter.Native;
using NetToolkits.Modules.NetMoniter.Services;

namespace NetToolkits.Services;

public enum AlertKind
{
    /// <summary>User-configured download / upload threshold.</summary>
    Threshold,

    /// <summary>PCDN / abnormal upload behaviour (upload-dominant, night activity ...).</summary>
    PcdnBehaviour,

    /// <summary>Name matched a risk-library rule.</summary>
    RiskMatch,
}

public enum AlertSeverity
{
    Info,
    Warning,
    High,
}

public sealed record AlertRecord(
    DateTime Time,
    AlertKind Kind,
    AlertSeverity Severity,
    int Pid,
    string ProcessName,
    string ExePath,
    string Title,
    string Detail,
    IReadOnlyList<string> Evidence,
    string Fingerprint)
{
    public string KindText => Kind switch
    {
        AlertKind.Threshold => "阈值",
        AlertKind.PcdnBehaviour => "PCDN 行为",
        _ => "风险库",
    };

    public string SeverityText => Severity switch
    {
        AlertSeverity.High => "高危",
        AlertSeverity.Warning => "警告",
        _ => "提示",
    };
}

/// <summary>Per-process rolling window used by the behaviour rules.</summary>
public sealed class ProcessWindow
{
    public int Pid { get; init; }
    public string Name { get; set; } = "";
    public string Path { get; set; } = "";
    public string FileName { get; set; } = "";
    public string Publisher { get; set; } = "";
    public DateTime Start { get; set; }
    public DateTime FirstSeen { get; set; }
    public DateTime LastSeen { get; set; }

    public double DownloadRateSum { get; private set; }
    public double UploadRateSum { get; private set; }
    public int Samples { get; private set; }

    /// <summary>Average download / upload over the window (bytes per second).</summary>
    public double AverageDownload => Samples == 0 ? 0 : DownloadRateSum / Samples;
    public double AverageUpload => Samples == 0 ? 0 : UploadRateSum / Samples;

    public void Add(double rx, double tx)
    {
        DownloadRateSum += rx;
        UploadRateSum += tx;
        Samples++;
    }

    public void Reset(DateTime now)
    {
        DownloadRateSum = 0;
        UploadRateSum = 0;
        Samples = 0;
        FirstSeen = now;
    }
}

/// <summary>
/// Watches every sample and raises alerts for user thresholds and PCDN-style upload behaviour.
/// Deliberately conservative: rule findings from the library alone are only "suspected", and the
/// behaviour rules need several minutes of consistent evidence before they fire.
/// </summary>
public sealed class AlertEngine
{
    private readonly RiskLibrary _library;
    private readonly Dictionary<int, ProcessWindow> _windows = new();
    private readonly Dictionary<string, DateTime> _cooldowns = new();
    private readonly List<AlertRecord> _alerts = new();

    private DateTime _windowStart = DateTime.Now;

    public List<AlertRecord> Alerts => _alerts;
    public int UnreadCount { get; private set; }
    public int RiskCount => _alerts.Count(a => a.Severity == AlertSeverity.High);

    public event EventHandler<AlertRecord>? AlertRaised;
    public event EventHandler? Changed;

    public AlertEngine(RiskLibrary library) => _library = library;

    /// <summary>Configuration read from settings on every sample (cheap, avoids stale values).</summary>
    public sealed class Options
    {
        public bool Enabled { get; set; } = true;
        public string Target { get; set; } = "*";
        public double DownloadLimitKbps { get; set; } = 10240;
        public double UploadLimitKbps { get; set; } = 5120;
        public int WindowMinutes { get; set; } = 5;
        public int SustainSeconds { get; set; } = 30;
        public int CooldownMinutes { get; set; } = 10;
        public bool Notify { get; set; } = true;
        public bool SoundEnabled { get; set; }
        public bool PcdnEnabled { get; set; } = true;
        public double PcdnUploadKbps { get; set; } = 2048;
        public int PcdnWindowMinutes { get; set; } = 10;
        public double PcdnRatio { get; set; } = 5.0;
        public bool NightRuleEnabled { get; set; } = true;
        public HashSet<string> Ignored { get; set; } = new(StringComparer.OrdinalIgnoreCase);

        public static Options Default => new();
    }

    public void Update(SampleSnapshot snapshot, Options options)
    {
        if (!options.Enabled) return;
        var now = snapshot.Time;

        // Rotate the rolling window so averages always describe the configured period.
        if ((now - _windowStart).TotalMinutes >= Math.Max(1, options.WindowMinutes))
        {
            foreach (var window in _windows.Values) window.Reset(now);
            _windowStart = now;
        }

        var alive = new HashSet<int>();
        foreach (var process in snapshot.Processes)
        {
            alive.Add(process.Pid);
            if (!_windows.TryGetValue(process.Pid, out var window))
            {
                window = new ProcessWindow { Pid = process.Pid, FirstSeen = now, Start = process.StartTime };
                _windows[process.Pid] = window;
            }
            if (window.Start != process.StartTime)
            {
                window.Start = process.StartTime;
                window.Reset(now);
            }
            window.Name = process.Name;
            window.Path = process.Path;
            window.FileName = System.IO.Path.GetFileName(process.Path);
            window.LastSeen = now;
            window.Add(process.RxRate, process.TxRate);
        }

        // Drop windows for processes that are gone.
        foreach (var pid in _windows.Keys.Where(p => !alive.Contains(p)).ToList())
        {
            _windows.Remove(pid);
        }

        if (options.Ignored.Count > 0)
        {
            foreach (var window in _windows.Values)
            {
                if (options.Ignored.Contains(window.Name) || options.Ignored.Contains(window.FileName)) continue;
                Evaluate(window, options, now);
            }
        }
        else
        {
            foreach (var window in _windows.Values) Evaluate(window, options, now);
        }

        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void Evaluate(ProcessWindow window, Options options, DateTime now)
    {
        if (IsIgnored(window, options)) return;
        if (now - window.FirstSeen < TimeSpan.FromSeconds(Math.Max(1, options.SustainSeconds))) return;

        bool targeted = options.Target == "*"
                        || string.Equals(options.Target, window.Name, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(options.Target, window.FileName, StringComparison.OrdinalIgnoreCase);

        // ---- user thresholds (average over the configured window) ----
        if (targeted)
        {
            double rxLimit = options.DownloadLimitKbps * 1024;
            double txLimit = options.UploadLimitKbps * 1024;
            bool rxHit = rxLimit > 0 && window.AverageDownload > rxLimit;
            bool txHit = txLimit > 0 && window.AverageUpload > txLimit;
            if (rxHit || txHit)
            {
                var parts = new List<string>();
                if (rxHit) parts.Add($"下载 {ByteFormat.Speed((long)window.AverageDownload)} 超过 {(int)options.DownloadLimitKbps} KB/s");
                if (txHit) parts.Add($"上传 {ByteFormat.Speed((long)window.AverageUpload)} 超过 {(int)options.UploadLimitKbps} KB/s");
                Raise("threshold:" + window.Name, AlertKind.Threshold, AlertSeverity.Warning, window,
                    "流量超过阈值", string.Join("，", parts) + $"（{options.WindowMinutes} 分钟平均）", parts, options, now);
            }
        }

        if (!options.PcdnEnabled) return;

        // ---- risk library match (name / publisher / keyword) ----
        var searchText = string.Join(" ", new[] { window.Name, window.FileName, window.Path });
        var match = _library.Match(new RiskLibrary.CalibratedProcess(window.FileName, window.Name, window.Publisher, searchText));
        if (match.Level != ProcessRiskLevel.None)
        {
            var severity = match.Level == ProcessRiskLevel.High ? AlertSeverity.High : AlertSeverity.Info;
            Raise("risk:" + window.Name + ":" + match.Score, AlertKind.RiskMatch, severity, window,
                "命中风险库：" + window.Name, $"风险分 {match.Score} · 类别 {match.Category}",
                match.Evidence, options, now);
        }

        // ---- behaviour: sustained upload-dominant traffic ----
        double uploadLimit = options.PcdnUploadKbps * 1024;
        if (window.AverageUpload >= uploadLimit && window.Samples >= Math.Max(5, options.SustainSeconds))
        {
            double ratio = window.AverageDownload <= 1 ? double.PositiveInfinity : window.AverageUpload / window.AverageDownload;
            var evidence = new List<string>
            {
                $"平均上传 {ByteFormat.Speed((long)window.AverageUpload)}",
                $"平均下载 {ByteFormat.Speed((long)window.AverageDownload)}",
                $"上下行比 {(double.IsInfinity(ratio) ? "∞" : ratio.ToString("0.0"))}",
            };

            if (ratio >= options.PcdnRatio)
            {
                Raise("pcdn-ratio:" + window.Name, AlertKind.PcdnBehaviour, AlertSeverity.High, window,
                    "上传远大于下载：" + window.Name,
                    $"持续 {options.WindowMinutes} 分钟上传占比异常，疑似 PCDN / 带宽共享", evidence, options, now);
            }

            if (options.NightRuleEnabled && now.Hour >= 0 && now.Hour < 6)
            {
                Raise("pcdn-night:" + window.Name, AlertKind.PcdnBehaviour, AlertSeverity.Warning, window,
                    "夜间持续上行：" + window.Name,
                    "凌晨时段长时间保持较高上传，建议确认是否为带宽共享客户端", evidence, options, now);
            }
        }
    }

    private bool IsIgnored(ProcessWindow window, Options options) =>
        options.Ignored.Contains(window.Name) || options.Ignored.Contains(window.FileName);

    private void Raise(string fingerprint, AlertKind kind, AlertSeverity severity, ProcessWindow window,
        string title, string detail, IReadOnlyList<string> evidence, Options options, DateTime now)
    {
        string key = fingerprint + "|" + window.Pid;
        if (_cooldowns.TryGetValue(key, out var last) &&
            (now - last).TotalMinutes < Math.Max(1, options.CooldownMinutes))
        {
            return;
        }
        _cooldowns[key] = now;

        var record = new AlertRecord(now, kind, severity, window.Pid, window.Name, window.Path,
            title, detail, evidence, fingerprint);
        _alerts.Insert(0, record);
        if (_alerts.Count > 500) _alerts.RemoveRange(500, _alerts.Count - 500);
        if (severity != AlertSeverity.Info) UnreadCount++;
        AlertRaised?.Invoke(this, record);
    }

    public void MarkAllRead()
    {
        UnreadCount = 0;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public void Clear()
    {
        _alerts.Clear();
        _cooldowns.Clear();
        UnreadCount = 0;
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
