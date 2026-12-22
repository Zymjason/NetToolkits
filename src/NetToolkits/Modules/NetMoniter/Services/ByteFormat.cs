using System;
using System.Collections.Generic;

namespace NetToolkits.Modules.NetMoniter.Services;

/// <summary>Byte formatting helpers shared by the UI and the report writers.</summary>
public static class ByteFormat
{
    private static readonly string[] Units = { "B", "KB", "MB", "GB", "TB", "PB" };

    public static string Speed(double bytesPerSecond) => Format(bytesPerSecond) + "/s";

    public static string Format(double bytes)
    {
        if (double.IsNaN(bytes) || bytes <= 0) return "0 B";
        int unit = 0;
        double value = bytes;
        while (value >= 1024 && unit < Units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return unit == 0 ? $"{value:0} {Units[unit]}" : $"{value:0.0} {Units[unit]}";
    }

    public static string Format(long bytes) => Format((double)bytes);

    /// <summary>Axis-friendly label: short and without trailing ".0".</summary>
    public static string Axis(double bytes)
    {
        if (bytes <= 0) return "0";
        double value = bytes;
        int unit = 0;
        while (value >= 1024 && unit < Units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return value >= 10 || unit == 0 ? $"{value:0}{Units[unit]}" : $"{value:0.#}{Units[unit]}";
    }
}

/// <summary>Ring buffer that keeps the recent throughput history for the live charts.</summary>
public sealed class RateHistory
{
    private readonly int _capacity;
    private readonly Queue<SamplePoint> _points = new();

    public RateHistory(int capacity = 300) => _capacity = capacity;

    public void Add(DateTime time, double rx, double tx)
    {
        _points.Enqueue(new SamplePoint(time, rx, tx));
        while (_points.Count > _capacity) _points.Dequeue();
    }

    public void Clear() => _points.Clear();

    public IReadOnlyList<SamplePoint> Points => _points.ToArray();

    public double Peak()
    {
        double peak = 1;
        foreach (var p in _points) peak = Math.Max(peak, Math.Max(p.Rx, p.Tx));
        return peak;
    }

    public double SumRx()
    {
        double sum = 0;
        foreach (var p in _points) sum += p.Rx;
        return sum;
    }

    public double SumTx()
    {
        double sum = 0;
        foreach (var p in _points) sum += p.Tx;
        return sum;
    }

    public sealed record SamplePoint(DateTime Time, double Rx, double Tx);
}
