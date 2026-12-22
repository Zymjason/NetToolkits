using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using NetToolkits.Modules.NetMoniter.Data;
using NetToolkits.Modules.NetMoniter.Services;
using UserControl = System.Windows.Controls.UserControl;
using ComboBoxItem = System.Windows.Controls.ComboBoxItem;
using TextChangedEventArgs = System.Windows.Controls.TextChangedEventArgs;
using SelectionChangedEventArgs = System.Windows.Controls.SelectionChangedEventArgs;
using SelectedCellsChangedEventArgs = System.Windows.Controls.SelectedCellsChangedEventArgs;

using MessageBox = System.Windows.MessageBox;
using MessageBoxButton = System.Windows.MessageBoxButton;
using MessageBoxImage = System.Windows.MessageBoxImage;
using MessageBoxResult = System.Windows.MessageBoxResult;
using SaveFileDialog = Microsoft.Win32.SaveFileDialog;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;
using SaveFileDialogWin = Microsoft.Win32.SaveFileDialog;
namespace NetToolkits.Modules.NetMoniter.Views;

public sealed class ProcessRow
{
    public required int Pid { get; init; }
    public required string Name { get; init; }
    public required string Path { get; init; }
    public int Rank { get; set; }
    public string PidText => $"PID {Pid}";
    public double RxRateValue { get; init; }
    public double TxRateValue { get; init; }
    public long SessionRxValue { get; init; }
    public long SessionTxValue { get; init; }
    public string RxRate => ByteFormat.Speed(RxRateValue);
    public string TxRate => ByteFormat.Speed(TxRateValue);
    public string SessionRx => ByteFormat.Format(SessionRxValue);
    public string SessionTx => ByteFormat.Format(SessionTxValue);
    public string SessionTotal => ByteFormat.Format(SessionRxValue + SessionTxValue);
    public double RxBar { get; set; }
    public double TxBar { get; set; }
    public bool IsActive => RxRateValue + TxRateValue > 0;
}

public partial class LiveView : UserControl
{
    private readonly ObservableCollection<ProcessRow> _rows = new();
    private readonly RateHistory _history = new(600);
    private TrafficService? _traffic;
    private SampleSnapshot? _last;
    private string _filter = string.Empty;
    private int _sort = 0;
    private DateTime _lastCardsUpdate = DateTime.MinValue;

    public LiveView()
    {
        InitializeComponent();
        if (ProcessGrid != null) ProcessGrid.ItemsSource = _rows;
        if (LiveChart != null) LiveChart.Points = Array.Empty<(DateTime, double, double)>();
    }

    public void Bind(TrafficService traffic)
    {
        _traffic = traffic;
        if (ModeBadge != null) ModeBadge.Text = traffic.Mode == CollectionMode.Enhanced ? "增强模式（ETW 精确）" : "标准模式（估算）";
    }

    private void OnWindowChanged(object sender, SelectionChangedEventArgs e)
    {
        if (LiveChart == null || WindowCombo?.SelectedItem is not ComboBoxItem item) return;
        if (double.TryParse(item.Tag?.ToString(), out double seconds))
        {
            LiveChart.TimeWindowSeconds = seconds;
        }
    }

    private void OnFilterChanged(object sender, TextChangedEventArgs e)
    {
        _filter = FilterBox?.Text.Trim() ?? string.Empty;
        RebuildRows();
    }

    private void OnSortChanged(object sender, SelectionChangedEventArgs e)
    {
        _sort = Math.Max(0, SortCombo?.SelectedIndex ?? 0);
        RebuildRows();
    }

    private void OnProcessSelected(object sender, SelectedCellsChangedEventArgs e)
    {
        // Selection is only used for copying details; no extra work needed.
    }

    public void Apply(SampleSnapshot snapshot)
    {
        try
        {
            ApplyCore(snapshot);
        }
        catch (Exception ex)
        {
            App.Log("LiveView.Apply failed: " + ex);
        }
    }

    private void ApplyCore(SampleSnapshot snapshot)
    {
        _last = snapshot;
        _history.Add(snapshot.Time, snapshot.TotalRx, snapshot.TotalTx);
        var points = _history.Points.Select(p => (p.Time, p.Rx, p.Tx)).ToList();
        if (LiveChart != null) LiveChart.Points = points;
        if (ModeBadge != null) ModeBadge.Text = snapshot.Mode == CollectionMode.Enhanced ? "增强模式（ETW 精确）" : "标准模式（估算）";

        if ((snapshot.Time - _lastCardsUpdate).TotalMilliseconds >= 500)
        {
            _lastCardsUpdate = snapshot.Time;
            UpdateCards(snapshot);
        }

        RebuildRows();
    }

    private void UpdateCards(SampleSnapshot snapshot)
    {
        if (TotalDown != null) TotalDown.Text = ByteFormat.Speed(snapshot.TotalRx);
        if (TotalUp != null) TotalUp.Text = ByteFormat.Speed(snapshot.TotalTx);
        if (TotalDownTotal != null) TotalDownTotal.Text = $"本次会话 {ByteFormat.Format(snapshot.SessionRx)}";
        if (TotalUpTotal != null) TotalUpTotal.Text = $"本次会话 {ByteFormat.Format(snapshot.SessionTx)}";
        long session = snapshot.SessionRx + snapshot.SessionTx;
        if (SessionTotal != null) SessionTotal.Text = ByteFormat.Format(session);
        if (SessionSplit != null) SessionSplit.Text = $"↓ {ByteFormat.Format(snapshot.SessionRx)} · ↑ {ByteFormat.Format(snapshot.SessionTx)}";
        if (UnattributedRate != null) UnattributedRate.Text = ByteFormat.Speed(snapshot.UnattributedRx + snapshot.UnattributedTx);
        if (AttributionText != null) AttributionText.Text = snapshot.Mode == CollectionMode.Enhanced ? "精确统计（ETW）" : $"归属率 {snapshot.Coverage:P0}";

        if (snapshot.Time.Second % 5 == 0 || TodayTotal?.Text == "0 B")
        {
            RefreshTotals();
        }
    }

    public void RefreshTotals()
    {
        if (App.Instance?.Store == null) return;
        try
        {
            DateTime now = DateTime.Now;
            var today = App.Instance.Store.GetDaily(now.Date, now.Date.AddDays(1)).FirstOrDefault();
            long todayRx = today?.Rx ?? 0;
            long todayTx = today?.Tx ?? 0;
            if (TodayTotal != null) TodayTotal.Text = ByteFormat.Format(todayRx + todayTx);
            if (TodaySplit != null) TodaySplit.Text = $"↓ {ByteFormat.Format(todayRx)} · ↑ {ByteFormat.Format(todayTx)}";

            // Month totals stay in the footer/statistics page; the 5th card now shows attribution quality.
        }
        catch
        {
            // Storage may be busy; totals refresh on the next tick.
        }
    }

    private void RebuildRows()
    {
        if (_last == null) return;
        IEnumerable<ProcessSampleView> source = _last.Processes;
        if (_filter.Length > 0)
        {
            source = source.Where(p => p.Name.Contains(_filter, StringComparison.OrdinalIgnoreCase)
                                       || p.Path.Contains(_filter, StringComparison.OrdinalIgnoreCase)
                                       || p.Pid.ToString().Contains(_filter));
        }

        source = _sort switch
        {
            1 => source.OrderByDescending(p => p.SessionRx),
            2 => source.OrderByDescending(p => p.SessionTx),
            3 => source.OrderByDescending(p => p.SessionRx + p.SessionTx),
            _ => source.OrderByDescending(p => p.RxRate + p.TxRate).ThenByDescending(p => p.SessionRx + p.SessionTx),
        };

        var list = source.ToList();
        double peak = 1;
        foreach (var p in list) peak = Math.Max(peak, Math.Max(p.RxRate, p.TxRate));

        _rows.Clear();
        int rank = 1;
        foreach (var p in list)
        {
            _rows.Add(new ProcessRow
            {
                Pid = p.Pid,
                Name = p.Name,
                Path = p.Path,
                Rank = rank++,
                RxRateValue = p.RxRate,
                TxRateValue = p.TxRate,
                SessionRxValue = p.SessionRx,
                SessionTxValue = p.SessionTx,
                RxBar = Math.Max(0, Math.Min(100, p.RxRate / peak * 100)),
                TxBar = Math.Max(0, Math.Min(100, p.TxRate / peak * 100)),
            });
        }
        if (EmptyHint != null) EmptyHint.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }
}