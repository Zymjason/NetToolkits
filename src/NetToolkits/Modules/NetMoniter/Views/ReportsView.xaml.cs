using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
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

public sealed class TopProcessEntry
{
    public int Index { get; init; }
    public required string Name { get; init; }
    public required string Amount { get; init; }
}

public sealed class RecentReportEntry
{
    public required string Name { get; init; }
    public required string When { get; init; }
}

public partial class ReportsView : UserControl
{
    public TrafficStore? Store { get; set; }
    private string? _lastExport;
    private static readonly List<(string path, DateTime when)> Recent = new();
    private DateTime _lastPreview = DateTime.MinValue;

    public ReportsView()
    {
        InitializeComponent();
        FromPicker.SelectedDate = DateTime.Today.AddDays(-6);
        ToPicker.SelectedDate = DateTime.Today;
        RefreshPreview();
    }

    private void OnPresetChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CustomPanel == null) return;
        CustomPanel.Visibility = PresetCombo.SelectedIndex == 6 ? Visibility.Visible : Visibility.Collapsed;
        RefreshPreview();
    }

    private void OnDateChanged(object? sender, SelectionChangedEventArgs e) => RefreshPreview();

    private void OnRefreshPreview(object sender, RoutedEventArgs e) => RefreshPreview();

    private ReportRange CurrentRange()
    {
        DateTime now = DateTime.Now;
        return PresetCombo.SelectedIndex switch
        {
            1 => new ReportRange(now.Date.AddDays(-1), now.Date, "昨日流量报告"),
            2 => new ReportRange(now.Date.AddDays(-6), now, "近 7 天流量报告"),
            3 => new ReportRange(now.Date.AddDays(-29), now, "近 30 天流量报告"),
            4 => new ReportRange(new DateTime(now.Year, now.Month, 1), now, "本月流量报告"),
            5 => new ReportRange(new DateTime(2000, 1, 1), now, "全部流量报告"),
            6 => BuildCustom(),
            _ => new ReportRange(now.Date, now, "今日流量报告"),
        };
    }

    private ReportRange BuildCustom()
    {
        DateTime from = FromPicker.SelectedDate ?? DateTime.Today.AddDays(-6);
        DateTime to = ToPicker.SelectedDate ?? DateTime.Today;
        if (to < from) (from, to) = (to, from);
        return new ReportRange(from.Date, to.Date.AddDays(1), "自定义流量报告");
    }

    public void RefreshPreview()
    {
        if (Store == null) return;
        if ((DateTime.Now - _lastPreview).TotalMilliseconds < 400 && _lastPreview != DateTime.MinValue) return;
        _lastPreview = DateTime.Now;
        var range = CurrentRange();
        var data = ReportBuilder.Build(Store, range);
        PreviewRange.Text = range.Title + " · " + range.Display;
        PreviewTotal.Text = ByteFormat.Format(data.Total);
        PreviewSplit.Text = $"↓ 下载 {ByteFormat.Format(data.TotalRx)}　 ↑ 上传 {ByteFormat.Format(data.TotalTx)}";
        PreviewCount.Text = $"统计进程数：{data.ProcessCount}";
        PreviewTop.Text = data.ProcessCount > 0 ? "流量最高：" + data.TopProcess : "暂无历史数据";
        TopList.ItemsSource = data.Processes.Take(5).Select((p, i) => new TopProcessEntry
        {
            Index = i + 1,
            Name = p.Name,
            Amount = ByteFormat.Format(p.Total),
        }).ToList();

        bool estimate = App.Instance.Traffic.Mode == CollectionMode.Standard;
        EstimateHint.Text = estimate
            ? "当前为标准模式，导出的报告会注明数值为估算值。切换到增强模式可获得精确的按进程统计。"
            : "当前为增强模式（ETW），报告中的数值为精确的按进程字节数。";
        UpdateRecent();
    }

    private void UpdateRecent()
    {
        RecentList.ItemsSource = Recent.Take(5).OrderByDescending(r => r.when)
            .Select(r => new RecentReportEntry { Name = Path.GetFileName(r.path), When = r.when.ToString("MM-dd HH:mm") })
            .ToList();
        RecentEmpty.Visibility = Recent.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnGenerateClick(object sender, RoutedEventArgs e)
    {
        if (Store == null) return;
        var range = CurrentRange();
        var data = ReportBuilder.Build(Store, range);
        bool html = FormatHtml.IsChecked == true;
        bool csv = FormatCsv.IsChecked == true;
        string ext = html ? ".html" : csv ? ".csv" : ".json";
        string filter = html ? "HTML 报告|*.html" : csv ? "CSV 表格|*.csv" : "JSON 数据|*.json";
        var dialog = new SaveFileDialog
        {
            Filter = filter,
            FileName = $"NetToolkits-{range.From:yyyyMMdd}-{DateTime.Now:yyyyMMdd}{ext}",
            Title = "保存流量报告",
        };
        if (dialog.ShowDialog() != true) return;

        try
        {
            string path = dialog.FileName;
            bool estimate = App.Instance.Traffic.Mode == CollectionMode.Standard;
            if (html) ReportBuilder.ExportHtml(data, path, estimate);
            else if (csv) ReportBuilder.ExportCsv(data, path);
            else ReportBuilder.ExportJson(data, path);

            _lastExport = path;
            Recent.Insert(0, (path, DateTime.Now));
            UpdateRecent();
            var result = MessageBox.Show("报告已保存到：\n" + path + "\n\n是否立即打开？", "导出完成", MessageBoxButton.YesNo, MessageBoxImage.Information);
            if (result == MessageBoxResult.Yes) StatsView.OpenFile(path);
        }
        catch (Exception ex)
        {
            MessageBox.Show("导出失败：" + ex.Message, "NetToolkits", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void OnOpenLastClick(object sender, RoutedEventArgs e)
    {
        if (_lastExport != null && File.Exists(_lastExport))
        {
            StatsView.OpenFile(_lastExport);
            return;
        }
        if (Recent.Count > 0 && File.Exists(Recent[0].path))
        {
            StatsView.OpenFile(Recent[0].path);
            return;
        }
        var dialog = new OpenFileDialog { Filter = "报告文件|*.html;*.csv;*.json", Title = "选择要打开的报告" };
        if (dialog.ShowDialog() == true) StatsView.OpenFile(dialog.FileName);
    }
}

