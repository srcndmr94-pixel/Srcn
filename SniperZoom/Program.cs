using System.Runtime.InteropServices;
using System.Diagnostics;

namespace SniperZoom;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        ApplicationConfiguration.Initialize();
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041))
        {
            MessageBox.Show("Sniper Zoom için Windows 10 (2004) veya üzeri gerekiyor.",
                "Sniper Zoom", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        using var app = new ZoomController();
        app.Run();
    }
}

internal sealed class ZoomController : IDisposable
{
    private readonly ZoomOverlay _overlay = new();
    private readonly LowLevelMouseHook _mouseHook;
    private readonly HotKeyWindow _hotKeys;
    private readonly System.Windows.Forms.Timer _mouseClickTimer = new();
    private MouseButtons _pendingMouseButton = MouseButtons.None;
    private readonly System.Threading.Timer _refreshTimer;
    private readonly PresentMonTracker _presentMon = new();
    private long _lastTargetCheck;
    private double _gameFps;
    public double GameFps => Volatile.Read(ref _gameFps);
    private readonly int[] _levels = [2, 4, 6, 8];
    private int _levelIndex = 0;
    private volatile bool _enabled;
    private volatile bool _disposed;
    private int _updateInProgress;
    private double _averageUpdateMs = 8.0;
    private long _lastUpdateTimestamp;
    private double _averageFrameIntervalMs = 16.0;
    public double CaptureFps => 1000.0 / Math.Max(1.0, _averageFrameIntervalMs);
    private NotifyIcon? _tray;
    public bool IsEnabled => _enabled;
    public int CurrentZoom => _levels[_levelIndex];

    public ZoomController()
    {
        _presentMon.FpsUpdated += fps => Volatile.Write(ref _gameFps, fps);
        _mouseHook = new LowLevelMouseHook(OnMouseButton);
        _mouseClickTimer.Interval = SystemInformation.DoubleClickTime;
        _mouseClickTimer.Tick += (_, _) => ProcessPendingMouseClick();
        _hotKeys = new HotKeyWindow();
        _hotKeys.HotKeyPressed += OnHotKey;
        // Capture runs on a worker thread; the WinForms UI remains responsive.
        // One-shot scheduling prevents overlapping capture/processing frames.
        _refreshTimer = new System.Threading.Timer(OnRefreshTimer, null,
            Timeout.Infinite, Timeout.Infinite);
    }

    public void Run()
    {
        _hotKeys.Register();
        _mouseHook.Install();
        var menu = new ContextMenuStrip();
        menu.Items.Add("Arayüzü aç", null, (_, _) => MainForm.Current?.ShowFromTray());
        menu.Items.Add("Fare yan tuşuna çift tıkla: Aç / Kapat", null, (_, _) => Toggle());
        menu.Items.Add("Büyütmeyi değiştir (F9)", null, (_, _) => CycleZoom());
        menu.Items.Add("Termal görüş (F1)", null, (_, _) => _overlay.ToggleThermal());
        menu.Items.Add("Görüntü kalitesini değiştir (F2)", null, (_, _) => CycleQualityFromUi());
        menu.Items.Add("Çıkış", null, (_, _) => Application.Exit());
        _tray = new NotifyIcon { Icon = SystemIcons.Application, Text = "Sniper Zoom", ContextMenuStrip = menu, Visible = true };
        _tray.DoubleClick += (_, _) => MainForm.Current?.ShowFromTray();
        Application.Run(new MainForm(this));
    }

    private void OnHotKey(int id)
    {
        if (id == 2) CycleZoom();
        if (id == 3) _overlay.ToggleThermal();
        if (id == 4) CycleQualityFromUi();
    }

    // A double-click on either mouse side button toggles the magnifier.
    // A single click keeps the existing zoom-level adjustment behavior.
    private void OnMouseButton(MouseButtons button)
    {
        if (_disposed) return;

        if (_pendingMouseButton != MouseButtons.None)
        {
            if (_pendingMouseButton == button)
            {
                _mouseClickTimer.Stop();
                _pendingMouseButton = MouseButtons.None;
                Toggle();
                return;
            }

            _mouseClickTimer.Stop();
            var previous = _pendingMouseButton;
            _pendingMouseButton = MouseButtons.None;
            ApplySingleMouseButton(previous);
        }

        _pendingMouseButton = button;
        _mouseClickTimer.Start();
    }

    private void ProcessPendingMouseClick()
    {
        _mouseClickTimer.Stop();
        var button = _pendingMouseButton;
        _pendingMouseButton = MouseButtons.None;
        if (button != MouseButtons.None) ApplySingleMouseButton(button);
    }

    private void ApplySingleMouseButton(MouseButtons button)
    {
        if (!_enabled) return;
        if (button == MouseButtons.XButton1) SetLevel(Math.Max(0, _levelIndex - 1));
        if (button == MouseButtons.XButton2) SetLevel(Math.Min(_levels.Length - 1, _levelIndex + 1));
    }

    private void Toggle()
    {
        _enabled = !_enabled;
        if (_enabled)
        {
            _lastUpdateTimestamp = 0;
            _lastTargetCheck = 0;
            _overlay.ShowOverlay();
            _refreshTimer.Change(0, Timeout.Infinite);
        }
        else
        {
            _refreshTimer.Change(Timeout.Infinite, Timeout.Infinite);
            _presentMon.Stop();
            _overlay.HideOverlay();
        }
    }

    private void CycleZoom() => SetLevel((_levelIndex + 1) % _levels.Length);

    public void SetZoom(int zoom) { var i = Array.IndexOf(_levels, zoom); SetLevel(i >= 0 ? i : 0); }
    public int LensSize => _overlay.LensSize;
    public void SetLensSize(int size) => _overlay.SetLensSize(size);
    public bool SdrToneMapEnabled => _overlay.SdrToneMapEnabled;
    public void SetSdrToneMap(bool enabled) => _overlay.SetSdrToneMap(enabled);
    public int ThermalMode => _overlay.ThermalMode;
    public void SetThermalMode(int mode) => _overlay.SetThermalMode(mode);
    public void ToggleFromUi() => Toggle();
    public int QualityIndex => (int)_overlay.Quality;
    public void SetQualityFromUi(int index) => _overlay.SetQuality((ScaleMode)Math.Clamp(index, 0, 2));
    public void CycleQualityFromUi() => _overlay.CycleQuality();
    public void CycleFromUi() => CycleZoom();

    private void SetLevel(int index)
    {
        _levelIndex = index;
        if (_enabled) _refreshTimer.Change(0, Timeout.Infinite);
    }

    private void OnRefreshTimer(object? state)
    {
        if (!_enabled || _disposed) return;
        if (Interlocked.Exchange(ref _updateInProgress, 1) != 0) return;

        int nextDelayMs = 16;
        try
        {
            long started = Stopwatch.GetTimestamp();
            if (started - _lastTargetCheck > Stopwatch.Frequency / 2)
            {
                _lastTargetCheck = started;
                IntPtr foreground = Native.GetForegroundWindow();
                Native.GetWindowThreadProcessId(foreground, out uint foregroundPid);
                int targetPid = foregroundPid == (uint)Environment.ProcessId ? 0 : (int)foregroundPid;
                if (targetPid > 0) _presentMon.Start(targetPid); else _presentMon.Stop();
            }
            if (_lastUpdateTimestamp != 0)
            {
                double intervalMs = (started - _lastUpdateTimestamp) * 1000.0 / Stopwatch.Frequency;
                _averageFrameIntervalMs = _averageFrameIntervalMs * 0.80 + intervalMs * 0.20;
            }
            _lastUpdateTimestamp = started;

            _overlay.UpdateView(Cursor.Position, _levels[_levelIndex]);

            double elapsedMs = (Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency;
            _averageUpdateMs = _averageUpdateMs * 0.80 + elapsedMs * 0.20;

            // Match the foreground application's measured Present cadence.
            // Use 60 FPS until PresentMon has enough samples; cap scheduling at 360 FPS.
            double targetFps = _presentMon.Fps;
            if (targetFps < 15 || double.IsNaN(targetFps) || double.IsInfinity(targetFps)) targetFps = 60;
            targetFps = Math.Clamp(targetFps, 15, 360);
            double targetFrameMs = 1000.0 / targetFps;
            nextDelayMs = Math.Max(1, (int)Math.Ceiling(targetFrameMs - elapsedMs));
        }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }
        catch (System.Runtime.InteropServices.ExternalException) { }
        finally
        {
            Interlocked.Exchange(ref _updateInProgress, 0);
            if (_enabled && !_disposed)
            {
                try { _refreshTimer.Change(nextDelayMs, Timeout.Infinite); }
                catch (ObjectDisposedException) { }
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _enabled = false;
        _refreshTimer.Change(Timeout.Infinite, Timeout.Infinite);
        _refreshTimer.Dispose();
        _presentMon.Dispose();
        _mouseClickTimer.Stop();
        _mouseClickTimer.Dispose();
        _mouseHook.Dispose();
        _hotKeys.HotKeyPressed -= OnHotKey;
        _hotKeys.Dispose();
        _overlay.Dispose();
        if (_tray is not null) { _tray.Visible = false; _tray.Dispose(); }
    }


}

internal sealed class LegacyZoomOverlay : Form
{
    private const int WS_EX_TRANSPARENT = 0x20;
    private const int WS_EX_TOOLWINDOW = 0x80;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_CHILD = 0x40000000;
    private const int WS_VISIBLE = 0x10000000;
    private const int WS_CLIPSIBLINGS = 0x04000000;
    private const int WS_CLIPCHILDREN = 0x02000000;
    private const string MagnifierClass = "Magnifier";
    private IntPtr _magnifier;
    private bool _magInitialized;

    public LegacyZoomOverlay()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.Black;
        Size = new Size(360, 240);
        Opacity = 0.98;
        _magInitialized = Native.MagInitialize();
        if (!_magInitialized)
            throw new InvalidOperationException("Windows Magnification API başlatılamadı.");
    }

    protected override bool ShowWithoutActivation => true;
    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        _magnifier = Native.CreateWindowEx(0, MagnifierClass, null,
            WS_CHILD | WS_VISIBLE | WS_CLIPSIBLINGS | WS_CLIPCHILDREN,
            0, 0, ClientSize.Width, ClientSize.Height, Handle, IntPtr.Zero,
            Native.GetModuleHandle(null), IntPtr.Zero);
        if (_magnifier == IntPtr.Zero)
            throw new InvalidOperationException("Windows büyüteç kontrolü oluşturulamadı.");
    }

    public void ShowOverlay()
    {
        var area = Screen.FromPoint(Cursor.Position).WorkingArea;
        Location = new Point(area.Left + (area.Width - Width) / 2,
                             area.Top + (area.Height - Height) / 2);
        Show();
        Native.SetWindowPos(Handle, Native.HWND_TOPMOST, Left, Top, Width, Height,
            Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
    }

    public void HideOverlay()
    {
        if (Visible) Hide();
    }

    public void UpdateView(Point cursor, int zoom)
    {
        if (!Visible || _magnifier == IntPtr.Zero) return;
        var width = Math.Max(1, (int)(Width / (double)zoom));
        var height = Math.Max(1, (int)(Height / (double)zoom));
        var source = new Native.RECT
        {
            Left = cursor.X - width / 2,
            Top = cursor.Y - height / 2,
            Right = cursor.X + width / 2,
            Bottom = cursor.Y + height / 2
        };
        var transform = new Native.MAGTRANSFORM { v = new float[9] };
        transform.v[0] = zoom;
        transform.v[4] = zoom;
        transform.v[8] = 1;
        Native.MagSetWindowSource(_magnifier, source);
        Native.MagSetWindowTransform(_magnifier, ref transform);
        Native.SetWindowPos(Handle, Native.HWND_TOPMOST, Left, Top, Width, Height,
            Native.SWP_NOACTIVATE | Native.SWP_SHOWWINDOW);
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (_magnifier != IntPtr.Zero)
            Native.SetWindowPos(_magnifier, IntPtr.Zero, 0, 0, ClientSize.Width,
                ClientSize.Height, Native.SWP_NOZORDER | Native.SWP_NOACTIVATE);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && _magInitialized) Native.MagUninitialize();
        base.Dispose(disposing);
    }
}

internal sealed class HotKeyWindow : NativeWindow, IDisposable
{
    private const int WM_HOTKEY = 0x0312;
    public event Action<int>? HotKeyPressed;
    public HotKeyWindow() => CreateHandle(new CreateParams());
    public void Register()
    {
        Native.RegisterHotKey(Handle, 2, 0, (int)Keys.F9);
        Native.RegisterHotKey(Handle, 3, 0, (int)Keys.F1);
        Native.RegisterHotKey(Handle, 4, 0, (int)Keys.F2);
    }
    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_HOTKEY) HotKeyPressed?.Invoke(m.WParam.ToInt32());
        base.WndProc(ref m);
    }
    public void Dispose()
    {
        Native.UnregisterHotKey(Handle, 2);
        Native.UnregisterHotKey(Handle, 3);
        Native.UnregisterHotKey(Handle, 4);
        DestroyHandle();
    }
}

internal sealed class LowLevelMouseHook : IDisposable
{
    private const int WH_MOUSE_LL = 14;
    private const int WM_XBUTTONDOWN = 0x020B;
    private readonly Native.LowLevelMouseProc _callback;
    private IntPtr _hook;
    private readonly Action<MouseButtons> _onButton;

    public LowLevelMouseHook(Action<MouseButtons> onButton)
    {
        _onButton = onButton;
        _callback = HookCallback;
    }

    public void Install()
    {
        _hook = Native.SetWindowsHookEx(WH_MOUSE_LL, _callback,
            Native.GetModuleHandle(null), 0);
        if (_hook == IntPtr.Zero)
            throw new InvalidOperationException("Fare makro tuşları dinlenemedi.");
    }

    private IntPtr HookCallback(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0 && wParam.ToInt32() == WM_XBUTTONDOWN)
        {
            var data = Marshal.PtrToStructure<Native.MSLLHOOKSTRUCT>(lParam);
            var high = (data.mouseData >> 16) & 0xffff;
            if (high == 1) _onButton(MouseButtons.XButton1);
            if (high == 2) _onButton(MouseButtons.XButton2);
        }
        return Native.CallNextHookEx(_hook, code, wParam, lParam);
    }

    public void Dispose()
    {
        if (_hook != IntPtr.Zero) Native.UnhookWindowsHookEx(_hook);
        _hook = IntPtr.Zero;
        GC.KeepAlive(_callback);
    }
}

internal static class Native
{
    internal const uint SWP_NOZORDER = 0x0004;
    internal const uint SWP_NOACTIVATE = 0x0010;
    internal const uint SWP_SHOWWINDOW = 0x0040;
    internal static readonly IntPtr HWND_TOPMOST = new(-1);

    [StructLayout(LayoutKind.Sequential)]
    internal struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MAGTRANSFORM { [MarshalAs(UnmanagedType.ByValArray, SizeConst = 9)] public float[] v; }

    [StructLayout(LayoutKind.Sequential)]
    internal struct MSLLHOOKSTRUCT
    {
        public Point pt;
        public uint mouseData, flags, time;
        public IntPtr dwExtraInfo;
    }

    internal delegate IntPtr LowLevelMouseProc(int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    internal static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")]
    internal static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("Magnification.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool MagInitialize();
    [DllImport("Magnification.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool MagUninitialize();
    [DllImport("Magnification.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool MagSetWindowSource(IntPtr hwnd, RECT source);
    [DllImport("Magnification.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static extern bool MagSetWindowTransform(IntPtr hwnd, ref MAGTRANSFORM transform);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    internal static extern IntPtr CreateWindowEx(int exStyle, string className, string? windowName,
        int style, int x, int y, int width, int height, IntPtr parent, IntPtr menu,
        IntPtr instance, IntPtr param);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    internal static extern IntPtr GetModuleHandle(string? moduleName);
    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y,
        int cx, int cy, uint flags);
    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, int key);
    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool UnregisterHotKey(IntPtr hwnd, int id);
    [DllImport("user32.dll", SetLastError = true)]
    internal static extern IntPtr SetWindowsHookEx(int idHook, LowLevelMouseProc callback,
        IntPtr module, uint threadId);
    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")]
    internal static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
}