using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using NetToolkits.Services;
using NetToolkits.Services.NetNoder;

namespace NetToolkits.Views;

/// <summary>
/// Review-before-submit dialog. Shows the exact JSON that will be posted to the data repository,
/// requires an explicit confirmation, and only then opens a GitHub issue for owner review.
/// </summary>
public partial class AnonReportDialog : Window
{
    private readonly PayloadKind _kind;
    private readonly object _payload;
    private readonly ReportSubmitter _submitter;
    private string _token;

    public AnonReportDialog(PayloadKind kind, object payloadSource)
    {
        InitializeComponent();
        _kind = kind;
        _submitter = new ReportSubmitter(App.Instance.Settings.Root);
        _token = _submitter.LoadToken();

        _payload = kind == PayloadKind.NodeObservation
            ? NodeReports.BuildPayload(string.Empty, null, (IReadOnlyList<NodeResult>)payloadSource)
            : payloadSource;

        TitleText.Text = kind == PayloadKind.NodeObservation ? "提交观测结果到数据仓库" : "提交风险报告到数据仓库";
        NickBox.Text = Environment.UserName.Length > 0 ? Environment.UserName[..Math.Min(20, Environment.UserName.Length)] : "anonymous";
        RefreshPayload();
        UpdateAuthState();
    }

    private void RefreshPayload()
    {
        object payload = _payload;
        if (_kind == PayloadKind.NodeObservation && _payload is JsonElement)
        {
            payload = _payload;
        }
        var options = new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
        PayloadBox.Text = JsonSerializer.Serialize(payload, options);
    }

    private void UpdateAuthState()
    {
        bool signedIn = !string.IsNullOrEmpty(_token);
        AuthState.Text = signedIn ? "已登录（可提交）" : "未登录";
        AuthState.Foreground = (System.Windows.Media.Brush)FindResource(signedIn ? "TxBrush" : "MutedBrush");
        LoginButton.Visibility = signedIn ? Visibility.Collapsed : Visibility.Visible;
        LogoutButton.Visibility = signedIn ? Visibility.Visible : Visibility.Collapsed;
        StatusText.Text = signedIn
            ? "提交将创建公开 Issue（标签 pending-review），所有者添加 approved 标签后才会并入数据集。"
            : "提交需要 GitHub 授权（仅公开仓库读写），授权令牌加密保存在本机。";
    }

    private void OnHeaderMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) { try { DragMove(); } catch { } }
    }

    private void OnTextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) => OnConfirmChanged(sender, new RoutedEventArgs());

    private void OnConfirmChanged(object sender, RoutedEventArgs e)
    {
        bool ready = ConfirmBox.IsChecked == true && !string.IsNullOrWhiteSpace(NickBox.Text);
        SubmitButton.IsEnabled = ready && !string.IsNullOrEmpty(_token);
        if (!ready) return;
        if (string.IsNullOrEmpty(_token)) SubmitButton.IsEnabled = false;
    }

    private async void OnLogin(object sender, RoutedEventArgs e)
    {
        // Device flow needs a registered OAuth app; without one we point the user at a manual token.
        var dialog = new GitHubTokenDialog { Owner = this };
        if (dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.Token))
        {
            _submitter.SaveToken(dialog.Token);
            _token = dialog.Token;
            UpdateAuthState();
            OnConfirmChanged(sender, e);
        }
        await Task.CompletedTask;
    }

    private void OnLogout(object sender, RoutedEventArgs e)
    {
        _submitter.SignOut();
        _token = string.Empty;
        UpdateAuthState();
        SubmitButton.IsEnabled = false;
    }

    private async void OnSubmit(object sender, RoutedEventArgs e)
    {
        if (ConfirmBox.IsChecked != true || string.IsNullOrEmpty(_token)) return;
        SubmitButton.IsEnabled = false;
        StatusText.Text = "正在提交…";

        string nickname = NickBox.Text.Trim();
        string? city = string.IsNullOrWhiteSpace(CityBox.Text) ? null : CityBox.Text.Trim();
        object payload = _kind == PayloadKind.NodeObservation
            ? NodeReports.BuildPayload(nickname, city, App.Instance.NodeResults)
            : _payload;

        string body = ReportSubmitter.BuildIssueBody(_kind, payload, nickname, city);
        string title = _kind == PayloadKind.NodeObservation
            ? $"[noder] 观测结果 {DateTime.Now:yyyy-MM-dd HH:mm} · {nickname}"
            : $"[risk] 风险报告 {DateTime.Now:yyyy-MM-dd HH:mm} · {nickname}";

        try
        {
            var (ok, message, url) = await _submitter.SubmitAsync(_token, title, body,
                new[] { "pending-review", _kind == PayloadKind.NodeObservation ? "noder" : "risk" }, CancellationToken.None);
            StatusText.Text = message + (url == null ? string.Empty : " " + url);
            if (ok)
            {
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url!) { UseShellExecute = true }); } catch { }
                DialogResult = true;
            }
        }
        catch (Exception ex)
        {
            StatusText.Text = "提交失败：" + ex.Message;
        }
        finally
        {
            SubmitButton.IsEnabled = true;
        }
    }

    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;
}
