using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;

namespace NetToolkits.Modules.NetMoniter.Native;

/// <summary>
/// Estimates per-process bytes for the standard (non-elevated) mode.
/// There is no public per-socket byte counter without elevation, so we sample the global
/// interface counters every second and attribute the delta to the processes that own sockets,
/// weighted by (1 + log10(1 + socket count)). The result is an approximation and is labelled as
/// such in the UI.
/// </summary>
internal sealed class HeuristicCollector
{
    private ulong _lastIn;
    private ulong _lastOut;
    private bool _primed;
    private readonly Dictionary<(int pid, string key), double> _rxCarry = new();
    private readonly Dictionary<(int pid, string key), double> _txCarry = new();

    public string Mode => "估算";

    /// <summary>Produces a 1 second sample: pid -> (rx, tx).</summary>
    public Dictionary<int, (long rx, long tx)> Sample()
    {
        var result = new Dictionary<int, (long rx, long tx)>();
        var (inNow, outNow) = IpHelper.GetSystemCounters();
        long dIn = 0, dOut = 0;
        if (_primed)
        {
            dIn = inNow >= _lastIn ? (long)(inNow - _lastIn) : 0;
            dOut = outNow >= _lastOut ? (long)(outNow - _lastOut) : 0;
        }
        _lastIn = inNow;
        _lastOut = outNow;
        _primed = true;
        if (dIn <= 0 && dOut <= 0) return result;

        var counts = new Dictionary<int, int>();
        try
        {
            foreach (int pid in IpHelper.GetTcpOwners()) counts[pid] = counts.GetValueOrDefault(pid) + 1;
            foreach (int pid in IpHelper.GetUdpOwners()) counts[pid] = counts.GetValueOrDefault(pid) + 1;
        }
        catch
        {
            return result;
        }
        counts.Remove(0);
        counts.Remove(4);
        counts.Remove(Environment.ProcessId);

        // Socket owning pids are usually helper/service processes; the workload we want to show is
        // the application. Walk up to the first pid that has no socket parent within a few hops.
        var weights = counts.ToDictionary(kv => kv.Key, kv => 1.0 + Math.Log10(1 + kv.Value));
        double total = weights.Values.Sum();
        if (total <= 0) return result;

        var parents = ProcessTree.ParentMap();
        var shares = new Dictionary<int, double>();
        foreach (var (pid, weight) in weights)
        {
            int owner = ProcessTree.AttributeTo(pid, counts.Keys, parents);
            shares[owner] = shares.GetValueOrDefault(owner) + weight / total;
        }

        // Use a running remainder so slow, steady traffic still lands in whole bytes every second.
        foreach (var (pid, share) in shares)
        {
            var key = (pid, ProcessTree.StartKey(pid));
            double rxExact = dIn * share + _rxCarry.GetValueOrDefault(key);
            double txExact = dOut * share + _txCarry.GetValueOrDefault(key);
            long rx = (long)rxExact;
            long tx = (long)txExact;
            _rxCarry[key] = rxExact - rx;
            _txCarry[key] = txExact - tx;
            if (rx + tx > 0) result[pid] = (rx, tx);
        }

        if (_rxCarry.Count > 512) _rxCarry.Clear();
        if (_txCarry.Count > 512) _txCarry.Clear();
        return result;
    }
}

internal sealed class ProcessCatalog
{
    private readonly ConcurrentDictionary<int, ProcessIdentity> _cache = new();

    public ProcessIdentity Resolve(int pid)
    {
        if (_cache.TryGetValue(pid, out var cached) && IsAlive(cached)) return cached;
        var identity = ProcInfo.GetIdentity(pid);
        _cache[pid] = identity;
        return identity;
    }

    public void Prune(ISet<int> activePids)
    {
        foreach (int pid in _cache.Keys)
        {
            if (!activePids.Contains(pid)) _cache.TryRemove(pid, out _);
        }
    }

    private static bool IsAlive(ProcessIdentity identity)
    {
        try
        {
            using var p = Process.GetProcessById(identity.Pid);
            return !p.HasExited;
        }
        catch
        {
            return false;
        }
    }
}
