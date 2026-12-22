using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NetToolkits.Modules.NetMoniter.Data;
using NetToolkits.Modules.NetMoniter.Native;

namespace NetToolkits.Modules.NetMoniter.Services;

public enum CollectionMode
{
    /// <summary>No elevation: connection ownership + estimated bytes split from global counters.</summary>
    Standard,

    /// <summary>Administrator + Kernel-Network ETW: exact per-process byte counters.</summary>
    Enhanced,
}

public sealed class SampleSnapshot
{
    public required DateTime Time { get; init; }
    public required CollectionMode Mode { get; init; }
    public required IReadOnlyList<ProcessSampleView> Processes { get; init; }
    public required long TotalRx { get; init; }
    public required long TotalTx { get; init; }
    public required long SessionRx { get; init; }
    public required long SessionTx { get; init; }
    public string? Warning { get; init; }

    /// <summary>Bytes the estimator could not pin to any socket (only meaningful in standard mode).</summary>
    public long UnattributedRx { get; init; }
    public long UnattributedTx { get; init; }

    /// <summary>0..1 share of the system delta that was attributed to processes.</summary>
    public double Coverage { get; init; } = 1;

    public static SampleSnapshot Empty(CollectionMode mode) => new()
    {
        Time = DateTime.Now,
        Mode = mode,
        Processes = Array.Empty<ProcessSampleView>(),
        TotalRx = 0,
        TotalTx = 0,
        SessionRx = 0,
        SessionTx = 0,
    };
}

public sealed record ProcessSampleView(
    int Pid,
    string Name,
    string Path,
    DateTime StartTime,
    double RxRate,
    double TxRate,
    long SessionRx,
    long SessionTx,
    bool IsAlive);

/// <summary>Background polling service that produces one aggregated sample per second.</summary>
public sealed class TrafficService : IDisposable
{
    private readonly CancellationTokenSource _cts = new();
    private readonly ConcurrentDictionary<int, RunningTotals> _running = new();
    private readonly Dictionary<int, RateSample> _last = new();
    private readonly object _stateLock = new();
    private EtwNetworkCollector? _etw;
    private HeuristicCollector? _heuristic;
    private Thread? _worker;
    private long _tick;
    private volatile bool _paused;
    private TrafficStore? _store;
    private readonly ProcessCatalog _catalog = new();

    public CollectionMode Mode { get; private set; } = CollectionMode.Standard;
    public bool IsRunning { get; private set; }
    public string? LastError { get; private set; }
    public long SessionRx { get; private set; }
    public long SessionTx { get; private set; }
    public string EtwState { get; private set; } = "未启用";

    public event EventHandler<SampleSnapshot>? Sample;
    public event EventHandler<string>? StatusChanged;

    public void AttachStore(TrafficStore store) => _store = store;

    public bool StartEnhanced()
    {
        if (!Elevation.IsAdministrator())
        {
            LastError = "未以管理员身份运行，增强模式不可用";
            EtwState = "需要管理员权限";
            return false;
        }
        _etw ??= new EtwNetworkCollector();
        if (!_etw.Start())
        {
            LastError = _etw.LastError;
            EtwState = "启动失败：" + (_etw.LastError ?? "未知错误");
            App.Log("ETW start failed: " + LastError);
            StatusChanged?.Invoke(this, EtwState);
            return false;
        }
        Mode = CollectionMode.Enhanced;
        _heuristic = null;
        EtwState = "内核网络跟踪运行中";
        App.Log("ETW started: providers=" + _etw.ProviderCount + " logger=" + EtwNetworkCollector.LoggerId);
        _etwStartedAt = DateTime.Now;
        _etwSelfCheckLogged = false;
        LastError = null;
        StatusChanged?.Invoke(this, EtwState);
        return true;
    }

    public void StartStandard()
    {
        _etw?.Stop();
        _etw = null;
        _heuristic = new HeuristicCollector();
        Mode = CollectionMode.Standard;
        EtwState = "标准模式（估算）";
        StatusChanged?.Invoke(this, EtwState);
    }

    public void Restart(CollectionMode mode)
    {
        Stop();
        if (mode == CollectionMode.Enhanced && !StartEnhanced())
        {
            StartStandard();
        }
        else if (mode == CollectionMode.Standard)
        {
            StartStandard();
        }
        Start();
    }

    public void Pause() => _paused = true;
    public void Resume() => _paused = false;
    public bool IsPaused => _paused;

    /// <summary>Flips between paused and running and returns the new paused state.</summary>
    public bool TogglePause()
    {
        if (_paused)
        {
            _paused = false;
            StatusChanged?.Invoke(this, "已恢复采集");
        }
        else
        {
            _paused = true;
            StatusChanged?.Invoke(this, "已暂停采集");
        }
        return _paused;
    }

    public void Start()
    {
        if (IsRunning) return;
        if (Mode == CollectionMode.Enhanced && _etw == null) StartEnhanced();
        if (Mode == CollectionMode.Standard && _heuristic == null) StartStandard();
        IsRunning = true;
        _worker = new Thread(WorkerLoop) { IsBackground = true, Name = "NetToolkits-Sampler" };
        _worker.Start();
    }

    public void Stop()
    {
        if (!IsRunning) return;
        IsRunning = false;
        try { _cts.Cancel(); } catch { }
        try { _worker?.Join(3000); } catch { }
        _etw?.Stop();
        _etw = null;
    }

    private void WorkerLoop()
    {
        CancellationToken token = _cts.Token;
        var sw = new Stopwatch();
        while (!token.IsCancellationRequested)
        {
            sw.Restart();
            try
            {
                if (!_paused)
                {
                    Tick();
                }
                else
                {
                    // Keep priming baselines so the next estimate does not include the pause window.
                    _etw?.Take();
                    _heuristic?.Sample();
                }
            }
            catch (Exception ex)
            {
                LastError = ex.Message;
                StatusChanged?.Invoke(this, ex.Message);
            }
            int wait = (int)Math.Max(200, 1000 - sw.ElapsedMilliseconds);
            try { token.WaitHandle.WaitOne(wait); } catch { break; }
        }
    }

    private void Tick()
    {
        DateTime now = DateTime.Now;
        Interlocked.Increment(ref _tick);
        try
        {
            var snapshot = Mode == CollectionMode.Enhanced && _etw != null ? SampleEnhanced(now) : SampleStandard(now);
            Sample?.Invoke(this, snapshot);
        }
        catch (Exception ex)
        {
            LastError = "采样失败: " + ex.Message;
        }
    }

    private DateTime _etwStartedAt = DateTime.MinValue;
    private bool _etwSelfCheckLogged;

    private SampleSnapshot SampleEnhanced(DateTime now)
    {
        // Self-check: after a minute without a single kernel event the session is not delivering,
        // so report it in the status line instead of silently showing zeros.
        if (!_etwSelfCheckLogged && (now - _etwStartedAt).TotalSeconds > 60)
        {
            _etwSelfCheckLogged = true;
            App.Log("ETW self-check: events=" + _etw!.EventsSeen + " buffers=" + _etw.BuffersWithEvents + " providers=" + _etw.ProviderCount);
            if (_etw.EventsSeen == 0)
            {
                EtwState = "增强模式已连接，但内核未回传事件（已回退为估算值）";
                StatusChanged?.Invoke(this, EtwState);
            }
        }

        var (rx, tx, connRx, connTx) = _etw!.TakeDetailed();
        // ETW reports pids that may already have exited between the write and the read.
        if (!App.Instance.Settings.DebugMode) foreach (var stale in rx.Keys.Where(k => !ProcessExists(k)).ToList()) rx.Remove(stale);
        if (!App.Instance.Settings.DebugMode) foreach (var stale in tx.Keys.Where(k => !ProcessExists(k)).ToList()) tx.Remove(stale);
        tx = AttributeProxyTraffic(ref rx, tx, connRx, connTx);
        var pids = new HashSet<int>(rx.Keys);
        pids.UnionWith(tx.Keys);
        var views = new List<ProcessSampleView>(pids.Count);
        var persisted = new List<(int, string, string, DateTime, long, long)>();
        double totalRx = 0, totalTx = 0;

        foreach (int pid in pids)
        {
            long dRx = rx.GetValueOrDefault(pid);
            long dTx = tx.GetValueOrDefault(pid);
            var identity = _catalog.Resolve(pid);
            var totals = _running.GetOrAdd(identity.Pid, _ => new RunningTotals());
            if (totals.StartTime != identity.StartTime) totals.Reset(identity.StartTime);
            totals.Add(dRx, dTx);
            string name = AppIdentityResolver.Instance.Resolve(pid).DisplayName;
            views.Add(new ProcessSampleView(pid, name, identity.ExePath, identity.StartTime, dRx, dTx, totals.Rx, totals.Tx, identity.ExePath.Length > 0));
            totalRx += dRx;
            totalTx += dTx;
            persisted.Add((pid, name, identity.ExePath, identity.StartTime, dRx, dTx));
            _last[pid] = new RateSample(dRx, dTx, now);
        }

        // Pids that went quiet keep reporting their last known rate for one tick.
        foreach (var (pid, rate) in _last)
        {
            if (pids.Contains(pid)) continue;
            if ((now - rate.Time).TotalSeconds > 2.5) continue;
            if (!_running.TryGetValue(pid, out var totals)) continue;
            var identity = _catalog.Resolve(pid);
            views.Add(new ProcessSampleView(pid, AppIdentityResolver.Instance.Resolve(pid).DisplayName, identity.ExePath, identity.StartTime, rate.Rx, rate.Tx, totals.Rx, totals.Tx, identity.ExePath.Length > 0));
        }

        SessionRx += (long)totalRx;
        SessionTx += (long)totalTx;
        Persist(persisted, now);
        _catalog.Prune(pids);

        _sessionRates.Enqueue((now, (long)totalRx, (long)totalTx));
        TrimRates(now);

        return new SampleSnapshot
        {
            Time = now,
            Mode = CollectionMode.Enhanced,
            Processes = views.OrderByDescending(v => v.RxRate + v.TxRate).ToList(),
            TotalRx = (long)totalRx,
            TotalTx = (long)totalTx,
            SessionRx = SessionRx,
            SessionTx = SessionTx,
        };
    }

    /// <summary>
    /// Local proxy clients (system proxies, VPN helpers, browsers talking to a loopback proxy) own the
    /// TCP connection, while the proxy helper owns the remote socket. Traffic is moved back to the
    /// application that opened the local connection to the loopback proxy so the ranking stays useful.
    /// </summary>
    private Dictionary<int, long> AttributeProxyTraffic(
        ref Dictionary<int, long> rx,
        Dictionary<int, long> tx,
        Dictionary<(int pid, int port), long> connRx,
        Dictionary<(int pid, int port), long> connTx)
    {
        if (connRx.Count == 0 && connTx.Count == 0) return rx;

        var endpoints = IpHelper.GetTcpEndpoints();
        if (endpoints.Count == 0) return rx;

        // Connections created by a proxy helper: (helper pid, local port of that connection).
        var helperConnections = new HashSet<(int pid, int port)>();
        helperConnections.UnionWith(connRx.Keys);
        helperConnections.UnionWith(connTx.Keys);

        // Remote ports used by helper processes (their outgoing sockets).
        var remotePortsUsedByHelpers = new HashSet<int>();
        foreach (var ((pid, port), _) in connTx)
        {
            if (port > 0) remotePortsUsedByHelpers.Add(port);
        }

        // A port that the helper uses locally but is also the remote port of another socket is a
        // loopback proxy port; the process holding the corresponding local socket is the client.
        var clientsByPort = new Dictionary<int, List<int>>();
        var listenPids = new HashSet<int>(helperConnections.Select(k => k.pid));
        foreach (var (pid, port) in endpoints)
        {
            if (port <= 0) continue;
            if (helperConnections.Contains((pid, port))) continue;
            if (!remotePortsUsedByHelpers.Contains(port)) continue;
            if (!clientsByPort.TryGetValue(port, out var list)) clientsByPort[port] = list = new List<int>();
            if (!list.Contains(pid)) list.Add(pid);
        }
        if (clientsByPort.Count == 0) return rx;

        var parents = ProcessTree.ParentMap();

        // Total byte volume per loopback port, split evenly across the clients connected to it.
        var portTotals = new Dictionary<int, (long rx, long tx)>();
        foreach (var ((pid, port), bytes) in connRx)
        {
            if (!clientsByPort.ContainsKey(port)) continue;
            var current = portTotals.GetValueOrDefault(port);
            portTotals[port] = (current.rx + bytes, current.tx);
        }
        foreach (var ((pid, port), bytes) in connTx)
        {
            if (!clientsByPort.ContainsKey(port)) continue;
            var current = portTotals.GetValueOrDefault(port);
            portTotals[port] = (current.rx, current.tx + bytes);
        }

        var shareRx = new Dictionary<int, long>();
        var shareTx = new Dictionary<int, long>();
        foreach (var (port, (portRx, portTx)) in portTotals)
        {
            var clients = clientsByPort[port];
            if (clients.Count == 0) continue;
            foreach (int clientPid in clients)
            {
                // The direct client may itself be a helper (e.g. a browser proxy plug-in): walk up.
                int owner = ProcessTree.AttributeTo(clientPid, listenPids, parents);
                shareRx[owner] = shareRx.GetValueOrDefault(owner) + portRx / clients.Count;
                shareTx[owner] = shareTx.GetValueOrDefault(owner) + portTx / clients.Count;
            }
        }

        if (shareRx.Count == 0 && shareTx.Count == 0) return rx;

        // Move the proxy helpers' bytes to the direct clients.
        var result = new Dictionary<int, long>(rx);
        var resultTx = new Dictionary<int, long>(tx);
        foreach (int helperPid in listenPids)
        {
            result[helperPid] = 0;
            resultTx[helperPid] = 0;
        }
        foreach (var (pid, bytes) in shareRx)
        {
            result[pid] = result.GetValueOrDefault(pid) + bytes;
        }
        foreach (var (pid, bytes) in shareTx)
        {
            resultTx[pid] = resultTx.GetValueOrDefault(pid) + bytes;
            if (!result.ContainsKey(pid)) result[pid] = 0;
        }
        foreach (var (pid, bytes) in resultTx)
        {
            tx[pid] = bytes;
        }
        return result;
    }

    private SampleSnapshot SampleStandard(DateTime now)
    {
        WindowTitles.Refresh();
        var delta = _heuristic!.Sample();
        var views = new List<ProcessSampleView>();
        double totalRx = 0, totalTx = 0;
        var persisted = new List<(int, string, string, DateTime, long, long)>();

        foreach (var (pid, (rx, tx)) in delta)
        {
            // The heuristic spreads system counters over socket owners; entries for processes that
            // have already exited must be dropped (they show up as "PID xxxx" that task manager
            // cannot find, which looks like a bug) unless debug mode asks to keep them.
            if (!ProcessExists(pid) && !App.Instance.Settings.DebugMode) continue;
            var identity = _catalog.Resolve(pid);
            var totals = _running.GetOrAdd(pid, _ => new RunningTotals());
            if (totals.StartTime != identity.StartTime) totals.Reset(identity.StartTime);
            totals.Add(rx, tx);
            string name = AppIdentityResolver.Instance.Resolve(pid).DisplayName;
            views.Add(new ProcessSampleView(pid, name, identity.ExePath, identity.StartTime, rx, tx, totals.Rx, totals.Tx, identity.ExePath.Length > 0));
            totalRx += rx;
            totalTx += tx;
            persisted.Add((pid, name, identity.ExePath, identity.StartTime, rx, tx));
        }

        // Previously seen but currently silent processes keep their session totals with a 0 rate,
        // but only while the process still exists: exited processes used to linger as nameless
        // "PID xxxx" rows that the task manager cannot show.
        foreach (var (pid, totals) in _running)
        {
            if (delta.ContainsKey(pid)) continue;
            if (views.Count >= 300) break;
            if (!ProcessExists(pid) && !App.Instance.Settings.DebugMode) continue;
            var identity = _catalog.Resolve(pid);
            views.Add(new ProcessSampleView(pid, AppIdentityResolver.Instance.Resolve(pid).DisplayName, identity.ExePath, identity.StartTime, 0, 0, totals.Rx, totals.Tx, identity.ExePath.Length > 0));
        }

        // Forget totals for processes that no longer exist so they stop being reported.
        foreach (var pid in _running.Keys.ToList())
        {
            if (!ProcessExists(pid) && !App.Instance.Settings.DebugMode) _running.TryRemove(pid, out _);
        }

        SessionRx += (long)totalRx;
        SessionTx += (long)totalTx;
        Persist(persisted, now);
        _catalog.Prune(delta.Keys.ToHashSet());

        _sessionRates.Enqueue((now, (long)totalRx, (long)totalTx));
        TrimRates(now);

        return new SampleSnapshot
        {
            Time = now,
            Mode = CollectionMode.Standard,
            Processes = views.OrderByDescending(v => v.RxRate + v.TxRate).ToList(),
            TotalRx = (long)totalRx,
            TotalTx = (long)totalTx,
            SessionRx = SessionRx,
            SessionTx = SessionTx,
            Warning = Mode == CollectionMode.Standard
                ? $"标准模式：按连接活跃度估算（已归属 {_heuristic!.Coverage:P0}），未提权无法获取精确的按进程字节数"
                : null,
            UnattributedRx = _heuristic?.UnattributedRx ?? 0,
            UnattributedTx = _heuristic?.UnattributedTx ?? 0,
            Coverage = _heuristic?.Coverage ?? 1,
        };
    }

    private readonly Queue<(DateTime time, long rx, long tx)> _sessionRates = new();
    private void TrimRates(DateTime now)
    {
        while (_sessionRates.Count > 0 && (now - _sessionRates.Peek().time).TotalMinutes > 2)
        {
            _sessionRates.Dequeue();
        }
    }

    /// <summary>Cheap existence check used to hide exited processes from the live list.</summary>
    /// <summary>Debug mode keeps rows for exited processes so attribution problems are visible.</summary>
    public void ClearDebugRows()
    {
        if (App.Instance.Settings.DebugMode) return;
        _running.Clear();
    }

    private static bool ProcessExists(int pid)
    {
        if (pid <= 0) return false;
        try
        {
            using var process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch
        {
            return false;
        }
    }

    private void Persist(List<(int pid, string name, string path, DateTime start, long rx, long tx)> rows, DateTime now)
    {
        if (rows.Count == 0) return;
        if (_store == null)
        {
            if (_storeMissingLogged) return;
            _storeMissingLogged = true;
            LastError = "历史存储尚未就绪，数据暂不落盘";
            StatusChanged?.Invoke(this, LastError);
            return;
        }
        try
        {
            foreach (var r in rows) _store.Add(r.pid, r.name, r.path, r.start, r.rx, r.tx, now);
        }
        catch (Exception ex)
        {
            LastError = "写入历史失败: " + ex.Message;
        }
    }

    private bool _storeMissingLogged;



    public void ResetSession()
    {
        _running.Clear();
        _last.Clear();
        SessionRx = 0;
        SessionTx = 0;
    }

    public void Dispose()
    {
        try { Stop(); } catch { }
        try { _cts.Cancel(); } catch { }
        _etw?.Dispose();
    }

    private sealed record RateSample(double Rx, double Tx, DateTime Time);
}

public sealed class RunningTotals
{
    public DateTime StartTime { get; private set; }
    public long Rx { get; private set; }
    public long Tx { get; private set; }

    public void Reset(DateTime startTime)
    {
        StartTime = startTime;
        Rx = 0;
        Tx = 0;
    }

    public void Add(long rx, long tx)
    {
        Rx += rx;
        Tx += tx;
    }
}
