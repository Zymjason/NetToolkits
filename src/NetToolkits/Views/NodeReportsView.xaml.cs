using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using NetToolkits.Services;
using NetToolkits.Services.NetNoder;
using UserControl = System.Windows.Controls.UserControl;

namespace NetToolkits.Views;

public sealed class SiteSummaryRow
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string Host { get; init; }
    public required int Samples { get; init; }
    public required int Successes { get; init; }
    public required NodeVerdict? Verdict { get; init; }
    public required DateTime LastSeen { get; init; }
    public required int AverageTcpMs { get; init; }

    public string SuccessText => Samples == 0 ? "—" : $"{Successes}/{Samples} ({(double)Successes / Samples:P0})";
    public string AvgTcpText => AverageTcpMs <= 0 ? "—" : AverageTcpMs + " ms";
    public string LastTimeText => LastSeen == DateTime.MinValue ? "—" : LastSeen.ToString("MM-dd HH:mm:ss");
        public string VerdictKey => Verdict switch
    {
        NodeVerdict.Up => "up",
        NodeVerdict.Degraded => "degraded",
        NodeVerdict.Down => "down",
        NodeVerdict.Blocked => "blocked",
        _ => "unknown",
    };

    public string LastVerdictText => Verdict switch
    {
        NodeVerdict.Up => "正常",
        NodeVerdict.Degraded => "降级",
        NodeVerdict.Down => "不可达",
        NodeVerdict.Blocked => "疑似被拦截",
        NodeVerdict.Inconclusive => "无法判定",
        _ => "未检测",
    };


}

public sealed class RecentResultRow
{
    public required NodeResult Result { get; init; }
    public string TimeText => Result.StartedAt.ToString("MM-dd HH:mm:ss");
    public string Name => Result.Name;
    public string VerdictText => Result.Summary;
    public string ConfidenceText => Result.Confidence + "%";
    public string FailureText => string.IsNullOrEmpty(Result.FailureStage) ? "—" : Result.FailureStage;
    public string TimingText => $"{Result.DnsMs} / {Result.TcpMs} / {Result.HttpMs}";
}

/// <summary>Persistent NetNoder history: per-site summary plus the latest run's detail.</summary>
public partial class NodeReportsView : UserControl
{
    public NodeReportsView()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            Refresh();
            App.Instance.NodeRunFinished -= OnRunFinished;
            App.Instance.NodeRunFinished += OnRunFinished;
        };
        Unloaded += (_, _) => App.Instance.NodeRunFinished -= OnRunFinished;
    }

    private void OnRunFinished(IReadOnlyList<NodeResult> results) => Dispatcher.BeginInvoke(Refresh);

    public void Refresh()
    {
        var history = App.Instance.NodeHistory?.Entries ?? new List<NodeHistoryEntry>();
        if (history.Count == 0)
        {
            SummaryText.Text = "还没有观测记录。到「可用性检测」运行一次检测，结果会自动保存在这里。";
            LastUpdated.Text = string.Empty;
            SiteGrid.ItemsSource = null;
            RecentGrid.ItemsSource = null;
            return;
        }

        var bySite = history
            .GroupBy(e => new { e.SiteId, e.Name, e.Host })
            .Select(g => new SiteSummaryRow
            {
                Id = g.Key.SiteId,
                Name = g.Key.Name,
                Host = g.Key.Host,
                Samples = g.Count(),
                Successes = g.Count(e => e.Verdict == NodeVerdict.Up),
                Verdict = g.OrderByDescending(e => e.Time).First().Verdict,
                LastSeen = g.Max(e => e.Time),
                AverageTcpMs = (int)g.Where(e => e.TcpMs > 0).Select(e => (double)e.TcpMs).DefaultIfEmpty(0).Average(),
            })
            .OrderByDescending(s => s.LastSeen)
            .ToList();
        SiteGrid.ItemsSource = bySite;

        var lastRun = App.Instance.NodeHistory!.LastRunResults();
        RecentGrid.ItemsSource = lastRun.Select(r => new RecentResultRow { Result = r }).ToList();
        SummaryText.Text = $"共 {history.Count} 条记录 · {bySite.Count} 个站点 · 自动保存在本机";
        LastUpdated.Text = "最近更新：" + history.Max(e => e.Time).ToString("yyyy-MM-dd HH:mm");
    }

    private void OnExport(object sender, RoutedEventArgs e)
    {
        var lastRun = App.Instance.NodeHistory?.LastRunResults() ?? new List<NodeResult>();
        if (lastRun.Count == 0)
        {
            MessageBox.Show("暂无可导出的记录，请先运行一次检测。", "NetNoder", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
            $"NetNoder-{DateTime.Now:yyyyMMdd-HHmm}.html");
        try
        {
            var baseline = new BaselineStore(App.Instance.Settings.Root);
            File.WriteAllText(path, NodeReports.BuildHtml(lastRun, baseline), new UTF8Encoding(true));
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
            SummaryText.Text = "已导出：" + path;
        }
        catch (Exception ex)
        {
            MessageBox.Show("导出失败：" + ex.Message, "NetNoder", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnContribute(object sender, RoutedEventArgs e)
    {
        var lastRun = App.Instance.NodeHistory?.LastRunResults() ?? new List<NodeResult>();
        if (lastRun.Count == 0)
        {
            MessageBox.Show("暂无可贡献的记录。", "NetNoder", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        App.Instance.ContributeNodeResults(lastRun);
    }

    private void OnClear(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show("确定清空本机全部观测记录？", "NetNoder", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }
        App.Instance.NodeHistory?.Clear();
        Refresh();
    }
}
