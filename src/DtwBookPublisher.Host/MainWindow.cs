using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;
using DtwBookPublisher.Core.Services;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace DtwBookPublisher.Host;

public sealed class MainWindow : Form
{
    private const int WmGetMinMaxInfo = 0x0024;
    private const int WmNcCalcSize = 0x0083;
    private const int WmNcHitTest = 0x0084;
    private const int WmNcLButtonDown = 0x00A1;
    private const int HtClient = 1;
    private const int HtCaption = 2;
    private const int HtLeft = 10;
    private const int HtRight = 11;
    private const int HtTop = 12;
    private const int HtTopLeft = 13;
    private const int HtTopRight = 14;
    private const int HtBottom = 15;
    private const int HtBottomLeft = 16;
    private const int HtBottomRight = 17;

    // Retained native window styles so Windows 11 owns Aero Snap, Win+Arrow, edge/corner snapping, and Snap Layouts.
    private const int WsThickFrame = 0x00040000;
    private const int WsMinimizeBox = 0x00020000;
    private const int WsMaximizeBox = 0x00010000;
    private const int WsSysMenu = 0x00080000;
    private const uint MonitorDefaultToNearest = 0x00000002;

    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaWindowCornerPreference = 33;
    private const int DwmwcpRound = 2;

    private readonly string _serverUrl;
    private readonly WebView2 _webView;

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr handle, uint flags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public NativePoint Reserved;
        public NativePoint MaxSize;
        public NativePoint MaxPosition;
        public NativePoint MinTrackSize;
        public NativePoint MaxTrackSize;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public NativeRect Monitor;
        public NativeRect WorkArea;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left; public int Top; public int Right; public int Bottom; }

    public MainWindow(string serverUrl)
    {
        _serverUrl = serverUrl;
        Text = "DTW Book Publisher";
        FormBorderStyle = FormBorderStyle.None;
        Padding = new Padding(1);
        Width = 1280;
        Height = 800;
        // 640x480 allows clean 50/50 side-by-side Windows Aero Snap on 1366px-17" laptop screens.
        MinimumSize = new Size(640, 480);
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

    protected override CreateParams CreateParams
    {
        get
        {
            var parameters = base.CreateParams;
            parameters.Style |= WsThickFrame | WsMinimizeBox | WsMaximizeBox | WsSysMenu;
            return parameters;
        }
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
        // Consume non-client border calculation while retaining WS_THICKFRAME so Windows
        // owns Aero Snap, Win+Arrow, edge/corner snapping, and resizing with zero white chrome.
        if (m.Msg == WmNcCalcSize && m.WParam != IntPtr.Zero)
        {
            m.Result = IntPtr.Zero;
            return;
        }

        base.WndProc(ref m);

        if (m.Msg == WmGetMinMaxInfo && m.LParam != IntPtr.Zero)
        {
            ApplyMonitorBounds(m.LParam);
        }

        if (m.Msg != WmNcHitTest
            || WindowState == FormWindowState.Maximized
            || m.Result.ToInt32() != HtClient)
        {
            return;
        }

        var client = PointToClient(Cursor.Position);
        var grip = Math.Max(6, LogicalToDeviceUnits(8));
        var left = client.X <= grip;
        var right = client.X >= ClientSize.Width - grip;
        var top = client.Y <= grip;
        var bottom = client.Y >= ClientSize.Height - grip;

        m.Result = (left, right, top, bottom) switch
        {
            (true, _, true, _) => new IntPtr(HtTopLeft),
            (_, true, true, _) => new IntPtr(HtTopRight),
            (true, _, _, true) => new IntPtr(HtBottomLeft),
            (_, true, _, true) => new IntPtr(HtBottomRight),
            (true, _, _, _) => new IntPtr(HtLeft),
            (_, true, _, _) => new IntPtr(HtRight),
            (_, _, true, _) => new IntPtr(HtTop),
            (_, _, _, true) => new IntPtr(HtBottom),
            _ => m.Result,
        };
    }

    private void ApplyMonitorBounds(IntPtr lParam)
    {
        var monitor = MonitorFromWindow(Handle, MonitorDefaultToNearest);
        if (monitor == IntPtr.Zero) return;
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfo(monitor, ref info)) return;

        var monitorRect = Rectangle.FromLTRB(info.Monitor.Left, info.Monitor.Top, info.Monitor.Right, info.Monitor.Bottom);
        var workRect = Rectangle.FromLTRB(info.WorkArea.Left, info.WorkArea.Top, info.WorkArea.Right, info.WorkArea.Bottom);
        var bounds = WindowSnapMath.CalculateMaximizeWorkAreaBounds(monitorRect, workRect);

        var minMax = Marshal.PtrToStructure<MinMaxInfo>(lParam);
        minMax.MaxPosition.X = bounds.X;
        minMax.MaxPosition.Y = bounds.Y;
        minMax.MaxSize.X = bounds.Width;
        minMax.MaxSize.Y = bounds.Height;
        minMax.MaxTrackSize = minMax.MaxSize;
        Marshal.StructureToPtr(minMax, lParam, true);
    }

    public void BeginNativeDrag()
    {
        if (IsDisposed) return;
        BeginInvoke((Action)(() =>
        {
            ReleaseCapture();
            SendMessage(Handle, WmNcLButtonDown, new IntPtr(HtCaption), IntPtr.Zero);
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
            var workArea = Screen.FromHandle(Handle).WorkingArea;
            if (WindowState == FormWindowState.Maximized)
            {
                var restore = WindowSnapMath.CalculateRestoreBounds(workArea, MinimumSize);
                WindowState = FormWindowState.Normal;
                Bounds = restore;
            }
            else
            {
                MaximizedBounds = workArea;
                WindowState = FormWindowState.Maximized;
            }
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
            Activate();
            BringToFront();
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
