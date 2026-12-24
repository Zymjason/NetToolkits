using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using NetToolkits.Services.NetCapture;

namespace NetToolkits.Views;

/// <summary>One decrypted exchange as a tree row. Colour cues are exposed as semantic kinds so the
/// XAML can map them onto the active theme's brushes.</summary>
public sealed class CaptureRow
{
    public CaptureRow(HttpExchange exchange) => Exchange = exchange;

    public HttpExchange Exchange { get; }

    public string TimeText => Exchange.Time.ToString("HH:mm:ss");
    public string Method => Exchange.Method;
    public string Path => string.IsNullOrEmpty(Exchange.Path) ? "/" : Exchange.Path;
    public string StatusText => Exchange.Status > 0 ? Exchange.Status.ToString() : "—";
    public string SizeText => Exchange.ResponseLength > 0 ? Exchange.LengthText : "—";
    public string Url => $"{(Exchange.TlsInfo == "HTTP 明文" ? "http" : "https")}://{Exchange.Host}{Path}";

    public string StatusKind => Exchange.Status switch
    {
        >= 200 and < 300 => "ok",
        >= 300 and < 400 => "info",
        >= 400 and < 500 => "warn",
        >= 500 => "danger",
        _ => "none",
    };

    public string MethodKind => Exchange.Method.ToUpperInvariant() switch
    {
        "GET" => "get",
        "POST" => "post",
        "PUT" or "PATCH" => "put",
        "DELETE" => "delete",
        _ => "other",
    };
}

/// <summary>All requests for one host, collapsed by default in the capture tree.</summary>
public sealed class CaptureGroup : INotifyPropertyChanged
{
    private bool _isExpanded = true;
    private bool _hasUnseen;

    public CaptureGroup(string host) => Host = host;

    public string Host { get; }
    public ObservableCollection<CaptureRow> Rows { get; } = new();

    /// <summary>True while the group is open. Collapsing keeps the rows, so expanding is instant.</summary>
    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (_isExpanded == value) return;
            _isExpanded = value;
            if (value) HasUnseen = false;
            Raise();
        }
    }

    /// <summary>Set when a request arrives while the group is collapsed (highlighted in the tree).</summary>
    public bool HasUnseen
    {
        get => _hasUnseen;
        private set
        {
            if (_hasUnseen == value) return;
            _hasUnseen = value;
            Raise();
        }
    }

    public string MetaText => $"{Rows.Count} 个请求 · {NetToolkits.Modules.NetMoniter.Services.ByteFormat.Format(Rows.Sum(r => (long)r.Exchange.ResponseLength))}";
    public string CountText => Rows.Count.ToString();
    public int Count => Rows.Count;

    public void Add(CaptureRow row)
    {
        Rows.Add(row);
        if (!IsExpanded) HasUnseen = true;
        Raise(nameof(MetaText));
        Raise(nameof(CountText));
        Raise(nameof(Count));
    }

    public void ClearUnseen() => HasUnseen = false;

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Raise([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
