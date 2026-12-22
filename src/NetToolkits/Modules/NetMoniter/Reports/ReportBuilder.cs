using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Text;
using NetToolkits.Modules.NetMoniter.Data;
using NetToolkits.Modules.NetMoniter.Services;

namespace NetToolkits.Modules.NetMoniter.Reports;

public sealed record ReportRange(DateTime From, DateTime To, string Title)
{
    public TimeSpan Duration => To - From;
    public string Display => $"{From:yyyy-MM-dd HH:mm} ~ {To:yyyy-MM-dd HH:mm}";
}

public sealed record ReportProcess(string Name, string Path, long Rx, long Tx, int Processes)
{
    public long Total => Rx + Tx;
}

public sealed record ReportBucket(string Label, long Rx, long Tx);

public sealed class ReportData
{
    public required ReportRange Range { get; init; }
    public required IReadOnlyList<ReportProcess> Processes { get; init; }
    public required IReadOnlyList<ReportBucket> Buckets { get; init; }
    public long TotalRx => Processes.Sum(p => p.Rx);
    public long TotalTx => Processes.Sum(p => p.Tx);
    public long Total => TotalRx + TotalTx;
    public int ProcessCount => Processes.Count;
    public string TopProcess => Processes.Count > 0 ? Processes[0].Name : "—";
    public double AverageRate => Range.Duration.TotalSeconds > 1 ? Total / Range.Duration.TotalSeconds : 0;
}

/// <summary>Builds and exports statistics reports.</summary>
public static class ReportBuilder
{
    public static ReportData Build(TrafficStore store, ReportRange range)
    {
        var aggregate = store.AggregateProcesses(range.From, range.To);
        var processes = aggregate
            .Select(p => new ReportProcess(p.ExeName, p.ExePath, p.Rx, p.Tx, 1))
            .OrderByDescending(p => p.Total)
            .ToList();

        List<ReportBucket> buckets;
        bool daily = range.Duration.TotalDays > 2;
        if (daily)
        {
            var from = range.From.Date;
            var to = range.To.Date.AddDays(1);
            buckets = store.GetDaily(from, to)
                .Select(d => new ReportBucket(d.Day.ToString("MM-dd"), d.Rx, d.Tx))
                .ToList();
        }
        else
        {
            var hourly = store.GetHourly(range.From, range.To);
            buckets = hourly.Select(h => new ReportBucket(h.hour.ToString("HH:00"), h.rx, h.tx)).ToList();
            if (buckets.Count == 0)
            {
                buckets = new List<ReportBucket> { new(range.From.ToString("HH:mm"), 0, 0) };
            }
        }

        return new ReportData { Range = range, Processes = processes, Buckets = buckets };
    }

    public static ReportRange ForPreset(string preset, DateTime now)
    {
        return preset switch
        {
            "today" => new ReportRange(now.Date, now, "今日流量报告"),
            "yesterday" => new ReportRange(now.Date.AddDays(-1), now.Date, "昨日流量报告"),
            "week" => new ReportRange(now.Date.AddDays(-6), now.AddSeconds(1), "近 7 天流量报告"),
            "month" => new ReportRange(now.Date.AddDays(-29), now.AddSeconds(1), "近 30 天流量报告"),
            "all" => new ReportRange(new DateTime(2000, 1, 1), now.AddSeconds(1), "全部流量报告"),
            _ => new ReportRange(now.Date, now.AddSeconds(1), "今日流量报告"),
        };
    }

    public static string ExportCsv(ReportData data, string path)
    {
        var sb = new StringBuilder();
        sb.AppendLine("NetToolkits 流量报告");
        sb.AppendLine($"统计范围,{Csv(data.Range.Display)}");
        sb.AppendLine($"生成时间,{Csv(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"))}");
        sb.AppendLine();
        sb.AppendLine("排名,进程,程序路径,下载字节,上传字节,合计字节,下载,上传,合计");
        int rank = 1;
        foreach (var p in data.Processes)
        {
            sb.AppendLine(string.Join(",",
                rank++,
                Csv(p.Name),
                Csv(p.Path),
                p.Rx,
                p.Tx,
                p.Total,
                Csv(ByteFormat.Format(p.Rx)),
                Csv(ByteFormat.Format(p.Tx)),
                Csv(ByteFormat.Format(p.Total))));
        }
        sb.AppendLine();
        sb.AppendLine("汇总,下载字节,上传字节,合计字节");
        sb.AppendLine($"合计,{data.TotalRx},{data.TotalTx},{data.Total}");
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
        return path;
    }

    public static string ExportJson(ReportData data, string path)
    {
        static string Esc(string s) => s.Replace("\\", "\\\\").Replace("\"", "\\\"");
        var sb = new StringBuilder();
        sb.AppendLine("{");
        sb.AppendLine($"  \"range\": \"{Esc(data.Range.Display)}\",");
        sb.AppendLine($"  \"from\": \"{data.Range.From:o}\",");
        sb.AppendLine($"  \"to\": \"{data.Range.To:o}\",");
        sb.AppendLine($"  \"generatedAt\": \"{DateTime.Now:o}\",");
        sb.AppendLine($"  \"total\": {{ \"rx\": {data.TotalRx}, \"tx\": {data.TotalTx} }},");
        sb.AppendLine("  \"processes\": [");
        for (int i = 0; i < data.Processes.Count; i++)
        {
            var p = data.Processes[i];
            sb.Append($"    {{ \"name\": \"{Esc(p.Name)}\", \"path\": \"{Esc(p.Path)}\", \"rx\": {p.Rx}, \"tx\": {p.Tx} }}");
            sb.AppendLine(i == data.Processes.Count - 1 ? string.Empty : ",");
        }
        sb.AppendLine("  ],");
        sb.AppendLine("  \"buckets\": [");
        for (int i = 0; i < data.Buckets.Count; i++)
        {
            var b = data.Buckets[i];
            sb.Append($"    {{ \"label\": \"{Esc(b.Label)}\", \"rx\": {b.Rx}, \"tx\": {b.Tx} }}");
            sb.AppendLine(i == data.Buckets.Count - 1 ? string.Empty : ",");
        }
        sb.AppendLine("  ]");
        sb.AppendLine("}");
        File.WriteAllText(path, sb.ToString(), new UTF8Encoding(true));
        return path;
    }

    private static string Csv(string value)
    {
        if (value.Contains(',') || value.Contains('"') || value.Contains('\n'))
        {
            return "\"" + value.Replace("\"", "\"\"") + "\"";
        }
        return value;
    }

    /// <summary>Self-contained HTML report with inline SVG charts (no external assets).</summary>
    public static string ExportHtml(ReportData data, string path, bool isEstimate = false)
    {
        string html = BuildHtml(data, isEstimate);
        File.WriteAllText(path, html, new UTF8Encoding(true));
        return path;
    }

    public static string BuildHtml(ReportData data, bool isEstimate)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<!DOCTYPE html>");
        sb.AppendLine("<html lang=\"zh-CN\"><head><meta charset=\"utf-8\">");
        sb.AppendLine($"<title>{WebUtility.HtmlEncode(data.Range.Title)} - NetToolkits</title>");
        sb.AppendLine("<style>");
        sb.AppendLine(@":root{--bg:#0b1120;--panel:#111a2e;--line:#1f2c49;--text:#e6edf7;--muted:#8494ad;--rx:#22d3ee;--tx:#3ddc97;--accent:#ffb02e}
*{box-sizing:border-box}body{margin:0;background:var(--bg);color:var(--text);font-family:'Microsoft YaHei UI','Segoe UI',system-ui,sans-serif;padding:28px}
h1{font-size:22px;margin:0 0 4px}h2{font-size:15px;color:#b9c7dc;margin:28px 0 10px;font-weight:600}
.sub{color:var(--muted);font-size:12.5px}
.cards{display:grid;grid-template-columns:repeat(auto-fit,minmax(180px,1fr));gap:12px;margin-top:18px}
.card{background:var(--panel);border:1px solid var(--line);border-radius:12px;padding:14px 16px}
.card .k{color:var(--muted);font-size:12px}.card .v{font-size:22px;font-weight:700;margin-top:6px}
.card .v.rx{color:var(--rx)}.card .v.tx{color:var(--tx)}.card .v.tot{color:var(--accent)}
.panel{background:var(--panel);border:1px solid var(--line);border-radius:12px;padding:16px;overflow:auto}
table{border-collapse:collapse;width:100%%;font-size:13px}
th,td{padding:8px 10px;border-bottom:1px solid var(--line);text-align:left;white-space:nowrap}
th{color:var(--muted);font-weight:500;font-size:12px;position:sticky;top:0;background:var(--panel)}
td.num{text-align:right;font-variant-numeric:tabular-nums}
tr:hover td{background:#16223b}
.rank{color:var(--muted);width:40px}
.bar{display:inline-block;height:8px;border-radius:4px;margin-right:6px;vertical-align:middle}
.bar.rx{background:var(--rx)}.bar.tx{background:var(--tx)}
.path{color:var(--muted);font-size:11.5px;max-width:420px;overflow:hidden;text-overflow:ellipsis}
.note{margin-top:22px;color:var(--muted);font-size:11.5px;line-height:1.7}
.legend{font-size:11.5px;color:var(--muted);margin-top:6px}
footer{margin-top:26px;color:#5b6a83;font-size:11px}
");
        sb.AppendLine("</style></head><body>");
        sb.AppendLine($"<h1>{WebUtility.HtmlEncode(data.Range.Title)}</h1>");
        sb.AppendLine($"<div class=\"sub\">统计范围：{WebUtility.HtmlEncode(data.Range.Display)}　·　生成时间：{DateTime.Now:yyyy-MM-dd HH:mm:ss}　·　进程数：{data.ProcessCount}</div>");
        if (isEstimate)
        {
            sb.AppendLine("<div class=\"sub\" style=\"color:#ffb02e;margin-top:8px\">注意：标准模式下的字节数为估算值（未提权无法获取精确的按进程字节计数）。</div>");
        }

        sb.AppendLine("<div class=\"cards\">");
        sb.AppendLine($"<div class=\"card\"><div class=\"k\">总流量</div><div class=\"v tot\">{ByteFormat.Format(data.Total)}</div></div>");
        sb.AppendLine($"<div class=\"card\"><div class=\"k\">下载</div><div class=\"v rx\">{ByteFormat.Format(data.TotalRx)}</div></div>");
        sb.AppendLine($"<div class=\"card\"><div class=\"k\">上传</div><div class=\"v tx\">{ByteFormat.Format(data.TotalTx)}</div></div>");
        sb.AppendLine($"<div class=\"card\"><div class=\"k\">平均速率</div><div class=\"v\">{ByteFormat.Speed(data.AverageRate)}</div></div>");
        sb.AppendLine($"<div class=\"card\"><div class=\"k\">流量最高的进程</div><div class=\"v\" style=\"font-size:17px\">{WebUtility.HtmlEncode(data.TopProcess)}</div></div>");
        sb.AppendLine("</div>");

        sb.AppendLine("<h2>流量趋势</h2>");
        sb.AppendLine("<div class=\"panel\">");
        sb.AppendLine(BuildTrendSvg(data.Buckets));
        sb.AppendLine("<div class=\"legend\"><span class=\"bar rx\" style=\"width:10px;height:10px\"></span>下载　<span class=\"bar tx\" style=\"width:10px;height:10px\"></span>上传</div>");
        sb.AppendLine("</div>");

        sb.AppendLine("<h2>进程排行</h2>");
        sb.AppendLine("<div class=\"panel\"><table><thead><tr><th>#</th><th>进程</th><th>路径</th><th style=\"text-align:right\">下载</th><th style=\"text-align:right\">上传</th><th style=\"text-align:right\">合计</th><th>占比</th></tr></thead><tbody>");
        long max = Math.Max(1, data.Processes.Count > 0 ? data.Processes[0].Total : 1);
        int rank = 1;
        foreach (var p in data.Processes)
        {
            double share = data.Total > 0 ? p.Total * 100.0 / data.Total : 0;
            double width = Math.Max(2, 140.0 * p.Total / max);
            sb.AppendLine($"<tr><td class=\"rank\">{rank++}</td><td>{WebUtility.HtmlEncode(p.Name)}</td><td class=\"path\" title=\"{WebUtility.HtmlEncode(p.Path)}\">{WebUtility.HtmlEncode(p.Path)}</td>"
                + $"<td class=\"num\">{ByteFormat.Format(p.Rx)}</td><td class=\"num\">{ByteFormat.Format(p.Tx)}</td><td class=\"num\">{ByteFormat.Format(p.Total)}</td>"
                + $"<td><span class=\"bar\" style=\"width:{width:0}px;background:linear-gradient(90deg,var(--rx),var(--tx))\"></span>{share:0.0}%</td></tr>");
        }
        if (data.Processes.Count == 0)
        {
            sb.AppendLine("<tr><td colspan=\"7\" style=\"color:var(--muted)\">该时间段内没有记录到流量。</td></tr>");
        }
        sb.AppendLine("</tbody></table></div>");

        sb.AppendLine("<div class=\"note\">数据说明：<br>1. 实时流量在内存中按秒聚合，历史数据按进程会话持久化到本地 SQLite 数据库（默认保留 30 天）。<br>2. 增强模式（管理员 + 内核网络 ETW）提供精确的按进程字节统计；标准模式基于系统网卡计数器与进程套接字加权估算。<br>3. 报告由 NetToolkits 自动生成，可离线查看。</div>");
        sb.AppendLine($"<footer>NetToolkits v1.0.0 · 生成于 {DateTime.Now:yyyy-MM-dd HH:mm:ss}</footer>");
        sb.AppendLine("</body></html>");
        return sb.ToString();
    }

    private static string BuildTrendSvg(IReadOnlyList<ReportBucket> buckets)
    {
        const int width = 960, height = 260, padL = 66, padR = 16, padT = 12, padB = 26;
        int n = Math.Max(1, buckets.Count);
        double plotW = width - padL - padR, plotH = height - padT - padB;
        double max = 1;
        foreach (var b in buckets) max = Math.Max(max, Math.Max(b.Rx, b.Tx));
        max *= 1.1;

        var sb = new StringBuilder();
        sb.AppendLine($"<svg viewBox=\"0 0 {width} {height}\" width=\"100%\" height=\"{height}\" xmlns=\"http://www.w3.org/2000/svg\" font-family=\"'Segoe UI','Microsoft YaHei UI',sans-serif\">");
        for (int i = 0; i <= 4; i++)
        {
            double y = padT + plotH * i / 4.0;
            double v = max * (4 - i) / 4.0;
            sb.AppendLine($"<line x1=\"{padL}\" y1=\"{y:0.#}\" x2=\"{width - padR}\" y2=\"{y:0.#}\" stroke=\"#24314d\" stroke-dasharray=\"3 4\"/>");
            sb.AppendLine($"<text x=\"{padL - 8}\" y=\"{y + 4:0.#}\" fill=\"#8494ad\" font-size=\"11\" text-anchor=\"end\">{ByteFormat.Axis(v)}</text>");
        }
        double groupW = plotW / n;
        double barW = Math.Max(2, Math.Min(18, groupW * 0.32));
        for (int i = 0; i < n; i++)
        {
            var b = buckets[i];
            double x = padL + groupW * i + groupW / 2;
            double rxH = plotH * b.Rx / max;
            double txH = plotH * b.Tx / max;
            sb.AppendLine($"<rect x=\"{x - barW - 1:0.#}\" y=\"{padT + plotH - b.Rx / max * plotH:0.#}\" width=\"{barW:0.#}\" height=\"{Math.Max(0, plotH * b.Rx / max):0.#}\" fill=\"#22d3ee\" rx=\"2\"><title>{b.Label} 下载 {ByteFormat.Format(b.Rx)}</title></rect>");
            sb.AppendLine($"<rect x=\"{x + 1:0.#}\" y=\"{padT + plotH - txH:0.#}\" width=\"{barW:0.#}\" height=\"{Math.Max(0, txH):0.#}\" fill=\"#3ddc97\" rx=\"2\"><title>{b.Label} 上传 {ByteFormat.Format(b.Tx)}</title></rect>");
            if (n <= 31 || i % Math.Max(1, n / 12) == 0)
            {
                sb.AppendLine($"<text x=\"{x:0.#}\" y=\"{height - 8}\" fill=\"#8494ad\" font-size=\"10.5\" text-anchor=\"middle\">{WebUtility.HtmlEncode(b.Label)}</text>");
            }
        }
        sb.AppendLine("</svg>");
        return sb.ToString();
    }
}

