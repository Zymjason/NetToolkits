using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text;
using NetToolkits.Services.NetNoder;

namespace NetToolkits.Services.NetNoder;

/// <summary>Renders an offline HTML report and the sanitised contribution payload.</summary>
public static class NodeReports
{
    public static string BuildHtml(IReadOnlyList<NodeResult> results, BaselineStore baseline)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<!doctype html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\">");
        sb.AppendLine("<title>NetNoder 观测报告</title><style>");
        sb.AppendLine("body{background:#0b1120;color:#e6edf7;font-family:'Microsoft YaHei UI',system-ui,sans-serif;margin:0;padding:32px}");
        sb.AppendLine("h1{font-size:22px;margin:0 0 6px}.sub{color:#8494ad;font-size:12.5px;margin-bottom:24px}");
        sb.AppendLine("table{border-collapse:collapse;width:100%;margin-top:12px;font-size:12.5px}");
        sb.AppendLine("th,td{text-align:left;padding:8px 10px;border-bottom:1px solid #1f2c49}");
        sb.AppendLine("th{color:#8494ad;font-weight:500;font-size:12px}.ok{color:#3ddc97}.warn{color:#ffb02e}.bad{color:#f26d6d}.info{color:#8494ad}");
        sb.AppendLine("details{margin:6px 0}summary{cursor:pointer;color:#22d3ee;font-size:12px}li{font-size:11.5px;color:#a9b6cc}");
        sb.AppendLine(".card{background:#111a2e;border:1px solid #1f2c49;border-radius:12px;padding:18px 20px;margin-bottom:18px}");
        sb.AppendLine("</style></head><body>");
        sb.AppendLine("<h1>NetNoder 观测报告</h1>");
        sb.AppendLine($"<div class=\"sub\">本机观测节点 · 生成于 {DateTime.Now:yyyy-MM-dd HH:mm:ss} · 共 {results.Count} 项</div>");

        var groups = results.GroupBy(r => r.Verdict).OrderBy(g => g.Key);
        sb.AppendLine("<div class=\"card\"><b>判定汇总</b><table><tr><th>判定</th><th>数量</th></tr>");
        foreach (var group in groups)
        {
            sb.AppendLine($"<tr><td class=\"{CssFor(group.Key)}\">{NameFor(group.Key)}</td><td>{group.Count()}</td></tr>");
        }
        sb.AppendLine("</table></div>");

        sb.AppendLine("<div class=\"card\"><b>逐项结果</b><table>");
        sb.AppendLine("<tr><th>站点</th><th>判定</th><th>置信度</th><th>DNS</th><th>TCP</th><th>HTTP</th><th>失败环节</th><th>基线成功率</th></tr>");
        foreach (var r in results)
        {
            double rate = baseline.SuccessRate(r.Id);
            string baselineText = rate > 0 ? (rate * 100).ToString("0") + "%" : "—";
            sb.AppendLine("<tr>");
            sb.AppendLine($"<td>{WebUtility.HtmlEncode(r.Name)}<div class=\"sub\" style=\"margin:0\">{WebUtility.HtmlEncode(r.Host)}</div></td>");
            sb.AppendLine($"<td class=\"{CssFor(r.Verdict)}\">{r.VerdictText}</td>");
            sb.AppendLine($"<td>{r.Confidence}%</td><td>{Ms(r.DnsMs)}</td><td>{Ms(r.TcpMs)}</td><td>{Ms(r.HttpMs)}</td>");
            sb.AppendLine($"<td>{WebUtility.HtmlEncode(string.IsNullOrEmpty(r.FailureStage) ? "—" : r.FailureStage)}</td><td>{baselineText}</td>");
            sb.AppendLine("</tr>");
            sb.AppendLine("<tr><td colspan=\"8\"><details><summary>证据链</summary><ul>");
            foreach (var step in r.Steps)
            {
                sb.AppendLine($"<li>{(step.Ok ? "✓" : "✕")} {WebUtility.HtmlEncode(step.Name)} — {WebUtility.HtmlEncode(step.Detail)} ({step.Milliseconds:0} ms)</li>");
            }
            sb.AppendLine("</ul></details></td></tr>");
        }
        sb.AppendLine("</table></div>");
        sb.AppendLine("<div class=\"sub\">说明：判定基于本机网络在检测时刻的观测，可能受本地网络、运营商与中间设备影响；<b>BLOCKED</b> 表示 TCP 可达但 HTTP 被重定向离开白名单域或出现重置。报告不含 IP 地址、DNS 应答与证书信息。</div>");
        sb.AppendLine("</body></html>");
        return sb.ToString();
    }

    /// <summary>Only enumerated fields survive; any address or host text is dropped by construction.</summary>
    public static object BuildPayload(string nickname, string optionalCity, IReadOnlyList<NodeResult> results) => new
    {
        schema = "nettoolkits-noder/1",
        nickname,
        city = optionalCity,
        submittedAt = DateTime.UtcNow.ToString("o"),
        results = results.Select(r => new
        {
            site = r.Id,
            verdict = r.Verdict.ToString().ToLowerInvariant(),
            confidence = r.Confidence,
            dnsBucket = Bucket(r.DnsMs),
            tcpBucket = Bucket(r.TcpMs),
            httpBucket = Bucket(r.HttpMs),
            failureStage = r.FailureStage,
            baselineDeviation = r.BaselineDeviation,
            controlFailed = r.ControlFailed,
            observedAt = r.StartedAt.ToUniversalTime().ToString("o"),
        }).ToList(),
    };

    private static string Bucket(int ms) => ms switch
    {
        <= 0 => "none",
        < 100 => "<100ms",
        < 300 => "<300ms",
        < 1000 => "<1s",
        < 3000 => "<3s",
        _ => ">=3s",
    };

    private static string Ms(int ms) => ms <= 0 ? "—" : ms + " ms";

    private static string NameFor(NodeVerdict verdict) => verdict switch
    {
        NodeVerdict.Up => "正常",
        NodeVerdict.Degraded => "降级",
        NodeVerdict.Down => "不可达",
        NodeVerdict.Blocked => "疑似被拦截",
        _ => "无法判定",
    };

    private static string CssFor(NodeVerdict verdict) => verdict switch
    {
        NodeVerdict.Up => "ok",
        NodeVerdict.Degraded => "warn",
        NodeVerdict.Down => "bad",
        NodeVerdict.Blocked => "bad",
        _ => "info",
    };
}
