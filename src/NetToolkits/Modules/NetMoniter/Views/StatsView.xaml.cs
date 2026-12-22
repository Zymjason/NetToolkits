using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using NetToolkits.Modules.NetMoniter.Data;
using NetToolkits.Modules.NetMoniter.Reports;
using NetToolkits.Modules.NetMoniter.Services;
using UserControl = System.Windows.Controls.UserControl;
using ComboBoxItem = System.Windows.Controls.ComboBoxItem;
using SelectionChangedEventArgs = System.Windows.Controls.SelectionChangedEventArgs;

using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using MessageBoxResult = System.Windows.MessageBoxResult;
using SaveFileDialog = Microsoft.Win32.SaveFileDialog;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;
using SaveFileDialogWin = Microsoft.Win32.SaveFileDialog;
namespace NetToolkits.Modules.NetMoniter.Views;

public sealed class RankRow
{
    public int Rank { get; init; }
    public required string Name { get; init; }
    public required string Path { get; init; }
    public string Rx { get; init; } = "0 B";
    public string Tx { get; init; } = "0 B";
    public string Total { get; init; } = "0 B";
    public string Share { get; init; } = "0%";
    public double BarWidth { get; init; }
}

public partial class StatsView : UserControl
{
    public TrafficStore? Store { get; set; }
    private bool _ready;

    public StatsView()
    {
        InitializeComponent();
        if (FromPicker != null) FromPicker.SelectedDate = DateTime.Today.AddDays(-6);
        if (ToPicker != null) ToPicker.SelectedDate = DateTime.Today;
        _ready = true;
    }

    private void OnRangeChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || RangeCombo == null || CustomPanel == null) return;
        CustomPanel.Visibility = RangeCombo.SelectedIndex == 5 ? Visibility.Visible : Visibility.Collapsed;
        RefreshAll();
    }

    private void OnDateChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_ready || RangeCombo == null || RangeCombo.SelectedIndex != 5) return;
        RefreshAll();
    }

    private void OnRefreshClick(object sender, RoutedEventArgs e) => RefreshAll();

    private ReportRange CurrentRange()
    {
        DateTime now = DateTime.Now;
        return (RangeCombo?.SelectedIndex ?? 0) switch
        {
            1 => new ReportRange(now.Date.AddDays(-1), now.Date, "昨日"),
            2 => new ReportRange(now.Date.AddDays(-6), now, "近 7 天"),
            3 => new ReportRange(now.Date.AddDays(-29), now, "近 30 天"),
            4 => new ReportRange(new DateTime(now.Year, now.Month, 1), now, "本月"),
            5 => BuildCustomRange(),
            _ => new ReportRange(now.Date, now, "今日"),
        };
    }

    private ReportRange BuildCustomRange()
    {
        DateTime from = FromPicker?.SelectedDate ?? DateTime.Today.AddDays(-6);
        DateTime to = ToPicker?.SelectedDate ?? DateTime.Today;
        if (to < from) (from, to) = (to, from);
        return new ReportRange(from.Date, to.Date.AddDays(1), "自定义范围");
    }

    public void RefreshAll()
    {
        if (Store == null) return;
        var range = CurrentRange();
        if (RangeLabel != null) RangeLabel.Text = range.From.ToString("yyyy-MM-dd HH:mm") + " ~ " + range.To.ToString("yyyy-MM-dd HH:mm");

        var data = ReportBuilder.Build(Store, range);
        if (SumTotal != null) SumTotal.Text = ByteFormat.Format(data.Total);
        if (SumRx != null) SumRx.Text = ByteFormat.Format(data.TotalRx);
        if (SumTx != null) SumTx.Text = ByteFormat.Format(data.TotalTx);
        if (SumCount != null) SumCount.Text = data.ProcessCount.ToString();
        if (SumTop != null) SumTop.Text = data.TopProcess == "—" ? "暂无数据" : data.TopProcess;

        if (TrendHint != null) TrendHint.Text = range.Duration.TotalDays > 2 ? "按天聚合" : "按小时聚合";
        if (TrendChart != null) TrendChart.Bars = data.Buckets.Select(b => (b.Label, (double)b.Rx, (double)b.Tx)).ToList();

        double max = Math.Max(1, data.Processes.Count > 0 ? data.Processes[0].Total : 1);
        var rows = new List<RankRow>();
        int rank = 1;
        foreach (var p in data.Processes)
        {
            double share = data.Total > 0 ? p.Total * 100.0 / data.Total : 0;
            rows.Add(new RankRow
            {
                Rank = rank++,
                Name = p.Name,
                Path = p.Path,
                Rx = ByteFormat.Format(p.Rx),
                Tx = ByteFormat.Format(p.Tx),
                Total = ByteFormat.Format(p.Total),
                Share = share.ToString("0.0") + "%",
                BarWidth = Math.Max(3, 110.0 * p.Total / max),
            });
        }
        if (RankGrid != null) RankGrid.ItemsSource = rows;
        if (TableHint != null) TableHint.Text = rows.Count == 0 ? "该时间段没有记录到进程流量" : $"共 {rows.Count} 个进程";
    }

    private void OnExportClick(object sender, RoutedEventArgs e)
    {
        if (Store == null) return;
        var range = CurrentRange();
        var data = ReportBuilder.Build(Store, range);
        var dialog = new SaveFileDialog
        {
            Filter = "HTML 报告|*.html|CSV 表格|*.csv|JSON 数据|*.json",
            FileName = $"NetToolkits-{range.From:yyyyMMdd}-{(range.To > DateTime.Now ? DateTime.Now : range.To):yyyyMMdd}.html",
            Title = "导出流量统计报告",
        };
        if (dialog.ShowDialog() != true) return;
        try
        {
            string path = dialog.FileName;
            bool estimate = App.Instance.Traffic.Mode == CollectionMode.Standard;
            if (path.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)) ReportBuilder.ExportCsv(data, path);
            else if (path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) ReportBuilder.ExportJson(data, path);
            else ReportBuilder.ExportHtml(data, path, estimate);

            var result = MessageBox.Show("报告已导出到：\n" + path + "\n\n是否立即打开？", "导出完成", MessageBoxButton.YesNo, MessageBoxImage.Information);
            if (result == MessageBoxResult.Yes) OpenFile(path);
        }
        catch (Exception ex)
        {
            MessageBox.Show("导出失败：" + ex.Message, "NetToolkits", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    internal static void OpenFile(string path)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show("无法打开文件：" + ex.Message, "NetToolkits", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
