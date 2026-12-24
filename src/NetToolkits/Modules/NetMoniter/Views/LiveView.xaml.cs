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

public sealed class ProcessRow : System.ComponentModel.INotifyPropertyChanged
{
    private string _name = "";
    private string _path = "";
    private int _rank;
    private double _rxRate;
    private double _txRate;
    private long _sessionRx;
    private long _sessionTx;
    private double _rxBar;
    private double _txBar;

    public int Pid { get; init; }
    public string Name { get => _name; private set { _name = value; Raise(nameof(Name)); } }
    public string Path { get => _path; private set { _path = value; Raise(nameof(Path)); } }
    public string PidText => $"PID {Pid}";
    public int Rank { get => _rank; set { _rank = value; Raise(nameof(Rank)); } }
    public double RxRateValue => _rxRate;
    public double TxRateValue => _txRate;
    public long SessionRxValue => _sessionRx;
    public long SessionTxValue => _sessionTx;
    public string RxRate => ByteFormat.Speed(_rxRate);
    public string TxRate => ByteFormat.Speed(_txRate);
    public string SessionRx => ByteFormat.Format(_sessionRx);
    public string SessionTx => ByteFormat.Format(_sessionTx);
    public string SessionTotal => ByteFormat.Format(_sessionRx + _sessionTx);
    public long SessionTotalValue => _sessionRx + _sessionTx;
    public double RxBar { get => _rxBar; set { _rxBar = value; Raise(nameof(RxBar)); } }
    public double TxBar { get => _txBar; set { _txBar = value; Raise(nameof(TxBar)); } }
    public bool IsActive => _rxRate + _txRate > 0;

    /// <summary>Updates a recycled row in place so the grid does not allocate hundreds of objects a second.</summary>
    public void Update(ProcessSampleView sample, double rxRate, double txRate)
    {
        Name = sample.Name;
        Path = sample.Path;
        _rxRate = rxRate;
        _txRate = txRate;
        _sessionRx = sample.SessionRx;
        _sessionTx = sample.SessionTx;
        Raise(nameof(RxRate));
        Raise(nameof(TxRate));
        Raise(nameof(RxRateValue));
        Raise(nameof(TxRateValue));
        Raise(nameof(SessionRx));
        Raise(nameof(SessionTx));
        Raise(nameof(SessionRxValue));
        Raise(nameof(SessionTxValue));
        Raise(nameof(SessionTotal));
        Raise(nameof(IsActive));
    }

    public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

    private void Raise(string name) => PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(name));
}

public partial class LiveView : UserControl
{
    private readonly ObservableCollection<ProcessRow> _rows = new();
    private readonly Dictionary<int, ProcessRow> _rowPool = new();
    private readonly RateHistory _history = new(600);
    private TrafficService? _traffic;
    private SampleSnapshot? _last;
    private string _filter = string.Empty;
    private string _sortMember = "RxRateValue";
    private System.ComponentModel.ListSortDirection _sortDirection = System.ComponentModel.ListSortDirection.Descending;
    private readonly Dictionary<int, (double Rx, double Tx, DateTime At)> _smoothed = new();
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

    /// <summary>Header clicks sort the live list; the same column toggles ascending/descending.</summary>
    private void OnGridSorting(object sender, DataGridSortingEventArgs e)
    {
        e.Handled = true;
        string path = e.Column?.SortMemberPath ?? string.Empty;
        if (string.IsNullOrEmpty(path)) return;

        if (string.Equals(_sortMember, path, StringComparison.Ordinal))
        {
            _sortDirection = _sortDirection == System.ComponentModel.ListSortDirection.Ascending
                ? System.ComponentModel.ListSortDirection.Descending
                : System.ComponentModel.ListSortDirection.Ascending;
        }
        else
        {
            _sortMember = path;
            // Text columns read naturally ascending; byte counters are most useful biggest-first.
            _sortDirection = path is "Name" or "Path" ? System.ComponentModel.ListSortDirection.Ascending : System.ComponentModel.ListSortDirection.Descending;
        }

        foreach (var column in ProcessGrid.Columns)
        {
            column.SortDirection = string.Equals(column.SortMemberPath, _sortMember, StringComparison.Ordinal)
                ? _sortDirection
                : null;
        }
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
        // Cards and chart show the full interface volume (attributed + unattributed), so they stay
        // consistent with the "NIC mode" line instead of dropping sub-threshold chatter to zero.
        long totalRx = snapshot.TotalRx + snapshot.UnattributedRx;
        long totalTx = snapshot.TotalTx + snapshot.UnattributedTx;
        _history.Add(snapshot.Time, totalRx, totalTx);
        var points = _history.Points.Select(p => (p.Time, p.Rx, p.Tx)).ToList();
        if (LiveChart != null) LiveChart.Points = points;
        if (ModeBadge != null) ModeBadge.Text = snapshot.Mode == CollectionMode.Enhanced ? "增强模式（ETW 精确）" : "标准模式（估算）";
        if (AdapterStrip != null) AdapterStrip.ItemsSource = snapshot.Adapters;

        if ((snapshot.Time - _lastCardsUpdate).TotalMilliseconds >= 500)
        {
            _lastCardsUpdate = snapshot.Time;
            UpdateCards(snapshot);
        }

        RebuildRows();
    }

    private void UpdateCards(SampleSnapshot snapshot)
    {
        if (TotalDown != null) TotalDown.Text = ByteFormat.Speed(snapshot.TotalRx + snapshot.UnattributedRx);
        if (TotalUp != null) TotalUp.Text = ByteFormat.Speed(snapshot.TotalTx + snapshot.UnattributedTx);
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

        var rows = new List<ProcessRow>();
        var now = DateTime.Now;
        foreach (var sample in source)
        {
            if (!_rowPool.TryGetValue(sample.Pid, out var row))
            {
                row = new ProcessRow { Pid = sample.Pid };
                _rowPool[sample.Pid] = row;
            }
            var (rx, tx) = Smooth(sample.Pid, sample.RxRate, sample.TxRate, now);
            row.Update(sample, rx, tx);
            rows.Add(row);
        }

        SortRows(rows);

        double peak = 1;
        foreach (var row in rows) peak = Math.Max(peak, Math.Max(row.RxRateValue, row.TxRateValue));

        _rows.Clear();
        int rank = 1;
        foreach (var row in rows)
        {
            row.Rank = rank++;
            row.RxBar = Math.Max(0, Math.Min(100, row.RxRateValue / peak * 100));
            row.TxBar = Math.Max(0, Math.Min(100, row.TxRateValue / peak * 100));
            _rows.Add(row);
        }

        // Forget rows that left the process table so the pools cannot grow without bound.
        if (_rowPool.Count > 1200)
        {
            var active = new HashSet<int>(rows.Select(r => r.Pid));
            foreach (int pid in _rowPool.Keys.Where(pid => !active.Contains(pid)).ToList())
                _rowPool.Remove(pid);
        }
        if (_smoothed.Count > 1200) _smoothed.Clear();
        if (EmptyHint != null) EmptyHint.Visibility = _rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// Rate smoothing for display only. A single quiet second used to drop every row back to 0 B/s,
    /// which looked like the numbers were broken; now a row glides down over a few seconds instead.
    /// The stored session totals still come straight from the sampler.
    /// </summary>
    private (double Rx, double Tx) Smooth(int pid, double rx, double tx, DateTime now)
    {
        if (_smoothed.TryGetValue(pid, out var previous))
        {
            if (rx + tx > 0)
            {
                rx = rx * 0.65 + previous.Rx * 0.35;
                tx = tx * 0.65 + previous.Tx * 0.35;
            }
            else if ((now - previous.At).TotalSeconds <= 3)
            {
                rx = previous.Rx * 0.55;
                tx = previous.Tx * 0.55;
                if (rx + tx < 1) rx = tx = 0;
            }
        }
        _smoothed[pid] = (rx, tx, now);
        return (rx, tx);
    }

    /// <summary>Applies the header-click sort (column + direction) to the recycled row objects.</summary>
    private void SortRows(List<ProcessRow> rows)
    {
        bool ascending = _sortDirection == System.ComponentModel.ListSortDirection.Ascending;
        Func<ProcessRow, object> key = _sortMember switch
        {
            "Name" => row => row.Name,
            "Path" => row => row.Path,
            "TxRateValue" => row => row.TxRateValue,
            "SessionRxValue" => row => row.SessionRxValue,
            "SessionTxValue" => row => row.SessionTxValue,
            "SessionTotalValue" => row => row.SessionTotalValue,
            _ => row => row.RxRateValue,
        };

        rows.Sort((left, right) =>
        {
            object a = key(left);
            object b = key(right);
            int compare = a is string sa && b is string sb
                ? StringComparer.CurrentCultureIgnoreCase.Compare(sa, sb)
                : Comparer<object>.Default.Compare(a, b);
            if (compare == 0) compare = left.SessionTotalValue.CompareTo(right.SessionTotalValue);
            return ascending ? compare : -compare;
        });
    }
}

