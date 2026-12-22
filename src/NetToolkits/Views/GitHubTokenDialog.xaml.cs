using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Input;

namespace NetToolkits.Views;

/// <summary>Manual GitHub token entry (device flow requires a registered OAuth app the user owns).</summary>
public partial class GitHubTokenDialog : Window
{
    public string Token { get; private set; } = string.Empty;

    public GitHubTokenDialog() => InitializeComponent();

    private void OnHeaderMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) { try { DragMove(); } catch { } }
    }

    private void OnOpenTokens(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("https://github.com/settings/tokens/new?scopes=public_repo&description=NetToolkits") { UseShellExecute = true }); }
        catch (Exception ex) { HintText.Text = "无法打开浏览器：" + ex.Message; }
    }

    private void OnSave(object sender, RoutedEventArgs e)
    {
        string token = TokenBox.Password?.Trim() ?? string.Empty;
        if (token.Length < 20)
        {
            HintText.Text = "令牌格式不正确，请确认已复制完整内容。";
            return;
        }
        Token = token;
        DialogResult = true;
        Close();
    }

    private void OnCancel(object sender, RoutedEventArgs e) => DialogResult = false;
}
