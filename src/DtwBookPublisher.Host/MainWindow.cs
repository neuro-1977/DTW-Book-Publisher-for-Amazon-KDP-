using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace DtwBookPublisher.Host;

public sealed class MainWindow : Form
{
    private const int WmNcHitTest = 0x0084;
    private const int WmNcLButtonDown = 0x00A1;
    private const int HtCaption = 2;
    private const int HtLeft = 10;
    private const int HtRight = 11;
    private const int HtTop = 12;
    private const int HtTopLeft = 13;
    private const int HtTopRight = 14;
    private const int HtBottom = 15;
    private const int HtBottomLeft = 16;
    private const int HtBottomRight = 17;
    private const int ResizeGrip = 6;

    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwcpRound = 2;

    private readonly string _serverUrl;
    private readonly WebView2 _webView;

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, int wParam, int lParam);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    public MainWindow(string serverUrl)
    {
        _serverUrl = serverUrl;
        Text = "DTW Book Publisher";
        FormBorderStyle = FormBorderStyle.None;
        Padding = new Padding(1);
        Width = 1360;
        Height = 860;
        MinimumSize = new Size(980, 640);
        StartPosition = FormStartPosition.CenterScreen;
        BackColor = Color.FromArgb(6, 8, 12);
        ForeColor = Color.FromArgb(241, 245, 249);
        DoubleBuffered = true;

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
            // Keep default icon if extraction fails.
        }

        _webView = new WebView2
        {
            Dock = DockStyle.Fill,
            DefaultBackgroundColor = Color.FromArgb(6, 8, 12)
        };
        Controls.Add(_webView);

        HandleCreated += (_, _) => ApplyNativeDarkFrame();
        Load += OnFormLoadAsync;
    }

    private void ApplyNativeDarkFrame()
    {
        try
        {
            var dark = 1;
            _ = DwmSetWindowAttribute(Handle, DwmwaUseImmersiveDarkMode, ref dark, sizeof(int));
            var round = DwmwcpRound;
            _ = DwmSetWindowAttribute(Handle, DwmwaWindowCornerPreference, ref round, sizeof(int));
            MaximizedBounds = Screen.FromHandle(Handle).WorkingArea;
        }
        catch
        {
            // Older Windows builds safely ignore DWM corner preference.
        }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmNcHitTest && WindowState == FormWindowState.Normal)
        {
            var raw = m.LParam.ToInt64();
            var x = (short)(raw & 0xFFFF);
            var y = (short)((raw >> 16) & 0xFFFF);
            var pt = PointToClient(new Point(x, y));
            var left = pt.X <= ResizeGrip;
            var right = pt.X >= ClientSize.Width - ResizeGrip;
            var top = pt.Y <= ResizeGrip;
            var bottom = pt.Y >= ClientSize.Height - ResizeGrip;

            if (top && left) { m.Result = (IntPtr)HtTopLeft; return; }
            if (top && right) { m.Result = (IntPtr)HtTopRight; return; }
            if (bottom && left) { m.Result = (IntPtr)HtBottomLeft; return; }
            if (bottom && right) { m.Result = (IntPtr)HtBottomRight; return; }
            if (left) { m.Result = (IntPtr)HtLeft; return; }
            if (right) { m.Result = (IntPtr)HtRight; return; }
            if (top) { m.Result = (IntPtr)HtTop; return; }
            if (bottom) { m.Result = (IntPtr)HtBottom; return; }
        }

        base.WndProc(ref m);
    }

    public void BeginNativeDrag()
    {
        if (IsDisposed) return;
        BeginInvoke((Action)(() =>
        {
            ReleaseCapture();
            SendMessage(Handle, WmNcLButtonDown, HtCaption, 0);
        }));
    }

    public void MinimizeWindow()
    {
        if (IsDisposed) return;
        BeginInvoke((Action)(() => WindowState = FormWindowState.Minimized));
    }

    public void ToggleMaximizeWindow()
    {
        if (IsDisposed) return;
        BeginInvoke((Action)(() =>
        {
            MaximizedBounds = Screen.FromHandle(Handle).WorkingArea;
            WindowState = WindowState == FormWindowState.Maximized
                ? FormWindowState.Normal
                : FormWindowState.Maximized;
        }));
    }

    public void CloseWindow()
    {
        if (IsDisposed) return;
        BeginInvoke((Action)Close);
    }

    public void BringToFrontSafe()
    {
        if (IsDisposed) return;
        BeginInvoke((Action)(() =>
        {
            if (WindowState == FormWindowState.Minimized)
            {
                WindowState = FormWindowState.Normal;
            }
            TopMost = true;
            Activate();
            BringToFront();
            TopMost = false;
        }));
    }

    public void CopyTextToClipboardSafe(string text)
    {
        if (IsDisposed || string.IsNullOrEmpty(text)) return;
        BeginInvoke((Action)(() =>
        {
            try { Clipboard.SetText(text); } catch { }
        }));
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
                ForeColor = Color.FromArgb(241, 245, 249),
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
