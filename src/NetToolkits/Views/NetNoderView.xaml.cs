using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using NetToolkits.Services.NetNoder;
using UserControl = System.Windows.Controls.UserControl;

namespace NetToolkits.Views;

public sealed class SiteRow
{
    public required WhitelistEntry Entry { get; init; }
    public bool Selected { get; set; }
    public string Name => Entry.Name;
    public string Host => Entry.Host;
    public string Category => Entry.Category;
    public NodeResult? Result { get; set; }

    public string Summary => Result?.Summary ?? "未检测";
    public string ConfidenceText => Result?.ConfidenceText ?? "-";
    public string DnsText => Result == null || Result.DnsMs == 0 ? "-" : Result.DnsMs + " ms";
    public string TcpText => Result == null || Result.TcpMs == 0 ? "-" : Result.TcpMs + " ms";
    public string HttpText => Result == null || Result.HttpMs == 0 ? "-" : Result.HttpMs + " ms";
    public string BaselineText => "—";

    public Brush VerdictBackground => (Brush)Application.Current.FindResource(Result?.Verdict switch
    {
        NodeVerdict.Up => "PillOkBrush",
        NodeVerdict.Degraded => "PillWarnBrush",
        NodeVerdict.Down => "PillDangerBrush",
        NodeVerdict.Blocked => "PillDangerBrush",
        _ => "PillInfoBrush",
    });

    public Brush VerdictForeground => (Brush)Application.Current.FindResource(Result?.Verdict switch
    {
        NodeVerdict.Up => "TxBrush",
        NodeVerdict.Degraded => "AccentBrush",
        NodeVerdict.Down => "DangerBrush",
        NodeVerdict.Blocked => "DangerBrush",
        _ => "MutedBrush",
    });
}

public sealed class StepRow
{
    public required ProbeStep Step { get; init; }
    public string Mark => Step.Ok ? "✓" : "✕";
    public Brush MarkBrush => (Brush)Application.Current.FindResource(Step.Ok ? "TxBrush" : "DangerBrush");
    public string Name => Step.Name;
    public string Detail => Step.Detail;
    public string TimeText => Step.Milliseconds > 0 ? (int)Step.Milliseconds + " ms" : "-";
}

/// <summary>NetNoder module: local availability observations of whitelisted services.</summary>
public partial class NetNoderView : UserControl
{
    private readonly ObservableCollection<SiteRow> _rows = new();
    private readonly List<NodeResult> _results = new();
    private CancellationTokenSource? _cts;
    private BaselineStore _baseline = null!;
    private NodeProber _prober = null!;

    public NetNoderView()
    {
        InitializeComponent();
        SiteGrid.ItemsSource = _rows;
        SiteGrid.SelectionChanged += (_, _) => ShowSteps();
        Loaded += async (_, _) => await LoadWhitelistAsync();
    }

    private async Task LoadWhitelistAsync()
    {
        if (_prober != null) return;
        string dataDir = App.Instance.Settings.Root;
        _prober = new NodeProber();
        _baseline = new BaselineStore(dataDir);
        try
        {
            var file = await _prober.LoadWhitelistAsync(dataDir, CancellationToken.None);
            foreach (var entry in file.Entries) _rows.Add(new SiteRow { Entry = entry, Selected = true });
            StatusText.Text = $"白名单 v{file.Version} · {_rows.Count} 个站点";

        }
        catch (Exception ex)
        {
            StatusText.Text = "加载白名单失败：" + ex.Message;
        }
    }

    private async void OnRunAll(object sender, RoutedEventArgs e) => await RunAsync(_rows.ToList());

    private async void OnRunSelected(object sender, RoutedEventArgs e)
    {
        var selected = _rows.Where(r => r.Selected).ToList();
        if (selected.Count == 0)
        {
            MessageBox.Show("请先在列表中勾选要检测的站点。", "NetNoder", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        await RunAsync(selected);
    }

    private void OnStop(object sender, RoutedEventArgs e)
    {
        _cts?.Cancel();
        StatusText.Text = "已停止";
    }

    private async Task RunAsync(List<SiteRow> targets)
    {
        if (_prober == null) await LoadWhitelistAsync();
        if (_prober == null || targets.Count == 0) return;

        _cts?.Dispose();
        _cts = new CancellationTokenSource();
        RunButton.IsEnabled = RunSelectedButton.IsEnabled = false;
        StopButton.IsEnabled = true;
        Progress.Visibility = Visibility.Visible;
        Progress.Value = 0;
        _results.Clear();
        string runId = Guid.NewGuid().ToString("N");

        int done = 0;
        foreach (var row in targets)
        {
            if (_cts.IsCancellationRequested) break;
            StatusText.Text = $"正在检测 {row.Name}（{done + 1}/{targets.Count}）";
            try
            {
                var result = await _prober.ProbeAsync(row.Entry, _baseline, IcmpBox.IsChecked == true,
                    stage => StatusText.Text = $"{row.Name} · {stage}", _cts.Token);
                row.Result = result;
                _results.Add(result);
                RefreshRow(row);
                // Persist each result as it lands so the 观测记录 page tracks the run live.
                App.Instance.NodeHistory?.AppendRun(runId, _results);
                App.Instance.NotifyNodeRun(_results);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                StatusText.Text = row.Name + " 检测失败：" + ex.Message;
            }
            done++;
            Progress.Value = done * 100.0 / targets.Count;
        }

        RunButton.IsEnabled = RunSelectedButton.IsEnabled = true;
        StopButton.IsEnabled = false;
        Progress.Visibility = Visibility.Collapsed;
        StatusText.Text = $"完成 {_results.Count} 个站点 · {DateTime.Now:HH:mm:ss}（结果仅保存在本机）";
        App.Instance.RecordNodeResults(_results);
        App.Instance.NodeHistory?.AppendRun(runId, _results);
        App.Instance.NotifyNodeRun(_results);
    }

    private void RefreshRow(SiteRow row)
    {
        int index = _rows.IndexOf(row);
        if (index >= 0)
        {
            _rows[index] = row;
            SiteGrid.SelectedIndex = index;
            SiteGrid.ScrollIntoView(row); // keep the freshly measured site in view while running
        }
        // Live追踪：每完成一个站点就立即刷新证据面板与汇总。
        ShowSteps();
        int up = _results.Count(r => r.Verdict == NodeVerdict.Up);
        StatusText.Text = $"{SiteRowLiveSummary(up, _results.Count)} · 已完成 {_results.Count}/…";
    }

    private static string SiteRowLiveSummary(int up, int total) => total == 0
        ? string.Empty
        : (up == total ? $"全部正常（{up}）" : $"正常 {up} / 已测 {total}");

    private void ShowSteps()
    {
        if (SiteGrid.SelectedItem is not SiteRow row)
        {
            StepList.ItemsSource = null;
            return;
        }
        DetailTitle.Text = "检测证据 · " + row.Name;
        if (row.Result == null)
        {
            StepList.ItemsSource = null;
            DetailHint.Text = "尚未检测";
            return;
        }
        DetailHint.Text = $"{row.Result.VerdictText} · 置信度 {row.Result.Confidence}% · {row.Result.StartedAt:HH:mm:ss}";
        StepList.ItemsSource = row.Result.Steps.Select(s => new StepRow { Step = s }).ToList();
    }

    // ---------------- reports ----------------

    private void OnLocalReport(object sender, RoutedEventArgs e)
    {
        if (_results.Count == 0)
        {
            MessageBox.Show("请先完成至少一次检测。", "NetNoder", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        string html = NodeReports.BuildHtml(_results, _baseline);
        string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), $"NetNoder-{DateTime.Now:yyyyMMdd-HHmm}.html");
        try
        {
            File.WriteAllText(path, html, new UTF8Encoding(true));
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            StatusText.Text = "本地报告已生成：" + path;
        }
        catch (Exception ex)
        {
            MessageBox.Show("写入报告失败：" + ex.Message, "NetNoder", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnContribute(object sender, RoutedEventArgs e)
    {
        if (_results.Count == 0)
        {
            MessageBox.Show("请先完成至少一次检测，再提交贡献。", "NetNoder", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        App.Instance.ContributeNodeResults(_results);
    }
}
