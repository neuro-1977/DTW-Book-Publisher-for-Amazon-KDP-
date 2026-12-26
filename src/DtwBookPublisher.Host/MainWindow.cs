using System.Drawing;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace DtwBookPublisher.Host;

public sealed class MainWindow : Form
{
    private readonly string _serverUrl;
    private readonly WebView2 _webView;

    public MainWindow(string serverUrl)
    {
        _serverUrl = serverUrl;
        Text = "DTW Book Publisher — Amazon KDP Companion";
        Width = 1280;
        Height = 820;
        MinimumSize = new Size(960, 640);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(11, 15, 20);
        ForeColor = Color.FromArgb(238, 242, 246);

        try
        {
            var exePath = Environment.ProcessPath;
            if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
            {
                Icon = Icon.ExtractAssociatedIcon(exePath);
            }
        }
        catch
        {
            // Keep default window icon if extraction fails.
        }

        _webView = new WebView2
        {
            Dock = DockStyle.Fill,
            DefaultBackgroundColor = Color.FromArgb(11, 15, 20)
        };
        Controls.Add(_webView);

        Load += OnFormLoadAsync;
    }

    private async void OnFormLoadAsync(object? sender, EventArgs e)
    {
        try
        {
            var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var webViewCacheDir = Path.Combine(localAppData, "DtwBookPublisher", "webview2-cache");
            Directory.CreateDirectory(webViewCacheDir);

            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: webViewCacheDir);
            await _webView.EnsureCoreWebView2Async(environment);

            _webView.CoreWebView2.Settings.IsStatusBarEnabled = false;
            _webView.CoreWebView2.Settings.AreDefaultContextMenusEnabled = true;
            _webView.Source = new Uri(_serverUrl);
        }
        catch (Exception ex)
        {
            Controls.Clear();
            var fallback = new Label
            {
                Dock = DockStyle.Fill,
                TextAlign = ContentAlignment.MiddleCenter,
                Font = new Font("Segoe UI", 12f, FontStyle.Regular),
                ForeColor = Color.FromArgb(238, 242, 246),
                Text = $"WebView2 runtime could not initialize ({ex.Message}).\n\n" +
                       $"The local DTW Book Publisher server is running at:\n{_serverUrl}\n\n" +
                       "Install Microsoft Edge WebView2 Runtime or open the URL above in your browser."
            };
            Controls.Add(fallback);
        }
    }

    public Task<string?> PickLocalFileAsync(string title, string filter)
    {
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);

        void ShowDialog()
        {
            try
            {
                using var dialog = new OpenFileDialog
                {
                    Title = title,
                    Filter = filter,
                    CheckFileExists = true,
                    Multiselect = false
                };
                var result = dialog.ShowDialog(this);
                tcs.TrySetResult(result == DialogResult.OK ? dialog.FileName : null);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        }

        if (InvokeRequired)
        {
            BeginInvoke((Action)ShowDialog);
        }
        else
        {
            ShowDialog();
        }

        return tcs.Task;
    }
}
