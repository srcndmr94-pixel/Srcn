using System.Drawing.Imaging;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace SniperZoom;

// High-quality external magnifier renderer. It never injects into or modifies the game.
internal sealed class ZoomOverlay : Form
{
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;
    private const int WS_CHILD = 0x40000000, WS_VISIBLE = 0x10000000;
    private const int WS_CLIPSIBLINGS = 0x04000000, WS_CLIPCHILDREN = 0x02000000;
    private const int WS_EX_TRANSPARENT = 0x00000020, WS_EX_TOOLWINDOW = 0x00000080, WS_EX_NOACTIVATE = 0x08000000;
    private IntPtr _magnifier;
    private bool _magInitialized;
    private ReticleOverlay? _reticle;
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct MagTransform
    {
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 9)]
        public float[] Values;
    }
    private Bitmap? _frame;
    private Bitmap? _workingFrame;
    private Bitmap? _capture;
    private readonly object _frameLock = new();
    private readonly object _renderLock = new();
    private byte[] _thermalPixels = Array.Empty<byte>();
    private int _paintPending;
    private volatile bool _thermalEnabled;
    private volatile bool _isVisible;
    private volatile bool _disposed;
    private int _lensSize = 300;

    public void ToggleThermal()
    {
        _thermalEnabled = !_thermalEnabled;
        // The native magnifier and software thermal renderer must never overlap.
        if (_magnifier != IntPtr.Zero) ShowWindow(_magnifier, _thermalEnabled ? 0 : 5);
        if (_reticle != null)
        {
            if (_thermalEnabled) _reticle.Hide();
            else if (_isVisible) { _reticle.Bounds = Bounds; _reticle.Show(); _reticle.BringToFront(); }
        }
        Invalidate();
    }

    public ZoomOverlay()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.Black;
        // The magnifier is a circular lens, so its window and captured image are square.
        Size = new Size(300, 300);
        DoubleBuffered = true;
    }

    protected override bool ShowWithoutActivation => true;

    // Force hit-testing to pass through this overlay to the game window.
    protected override void WndProc(ref Message m)
    {
        const int WM_NCHITTEST = 0x0084;
        const int HTTRANSPARENT = -1;
        if (m.Msg == WM_NCHITTEST)
        {
            m.Result = new IntPtr(HTTRANSPARENT);
            return;
        }
        base.WndProc(ref m);
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            // WS_EX_TRANSPARENT + WS_EX_LAYERED makes the visual overlay
            // pass mouse input through to the game underneath.
            // A layered parent breaks the native Magnifier child on some Windows
            // compositor paths. Keep it non-layered and clip child drawing correctly.
            cp.ExStyle |= WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
            cp.Style |= WS_CLIPCHILDREN;
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        // Windows Magnification control uses the desktop compositor instead of
        // repeatedly copying a tiny bitmap and stretching it in GDI+.
        _magInitialized = MagInitialize();
        if (_magInitialized)
        {
            _magnifier = CreateWindowEx(0, "Magnifier", null,
                WS_CHILD | WS_VISIBLE | WS_CLIPSIBLINGS,
                0, 0, ClientSize.Width, ClientSize.Height, Handle, IntPtr.Zero,
                GetModuleHandle(null), IntPtr.Zero);
            if (_magnifier == IntPtr.Zero)
            {
                MagUninitialize();
                _magInitialized = false;
            }
        }
        SetWindowDisplayAffinity(Handle, WDA_EXCLUDEFROMCAPTURE);
    }

    public void ShowOverlay()
    {
        var area = Screen.FromPoint(Cursor.Position).WorkingArea;

        // A larger lens gives the eye more displayed pixels. At 8x, a 300px
        // lens only has ~37 source pixels; 45% of screen height is a better
        // practical viewport on 1080p/1440p displays.
        var diameter = Math.Clamp((int)Math.Round(area.Height * 0.45), 480, 720);
        diameter = Math.Min(diameter, Math.Min(area.Width, area.Height) - 32);
        _lensSize = diameter;
        Size = new Size(diameter, diameter);
        UpdateCircularRegion();
        Location = new Point(area.Left + (area.Width - Width) / 2,
                             area.Top + (area.Height - Height) / 2);
        Show();
        _isVisible = true;
        if (_magnifier != IntPtr.Zero)
        {
            _reticle ??= new ReticleOverlay();
            _reticle.Bounds = Bounds;
            _reticle.Show();
            _reticle.BringToFront();
        }
        SetLayeredWindowAttributes(Handle, 0, 255, 0x00000002); // fully opaque, click-through
        SetWindowPos(Handle, new IntPtr(-1), Left, Top, Width, Height, 0x0010 | 0x0040);
        if (!_cursorHidden)
        {
            Cursor.Hide();
            _cursorHidden = true;
        }
    }

    private bool _cursorHidden;

    public void HideOverlay()
    {
        _isVisible = false;
        _reticle?.Hide();
        if (Visible) Hide();
        RestoreCursor();
    }

    private void RestoreCursor()
    {
        if (!_cursorHidden) return;
        Cursor.Show();
        _cursorHidden = false;
    }

    public void UpdateView(Point cursor, int zoom)
    {
        if (!_isVisible || _disposed) return;

        var bounds = Screen.FromPoint(cursor).Bounds;
        var diameter = _lensSize;
        var sourceSize = Math.Max(1, diameter / Math.Max(1, zoom));
        sourceSize = Math.Min(sourceSize, Math.Min(bounds.Width, bounds.Height));
        var left = Math.Clamp(cursor.X - sourceSize / 2, bounds.Left, bounds.Right - sourceSize);
        var top = Math.Clamp(cursor.Y - sourceSize / 2, bounds.Top, bounds.Bottom - sourceSize);
        var captureRect = new Rectangle(left, top, sourceSize, sourceSize);

        // Default view: compositor-backed Windows magnifier. Software rendering
        // remains available for thermal false-colour mode.
        if (!_thermalEnabled && _magnifier != IntPtr.Zero)
        {
            var source = new NativeRect { Left = left, Top = top,
                Right = left + sourceSize, Bottom = top + sourceSize };
            var transform = new MagTransform { Values = new float[9] };
            transform.Values[0] = zoom;
            transform.Values[4] = zoom;
            transform.Values[8] = 1f;
            // Set the source crop and transform together; check both native calls
            // so a failed update never silently leaves an unzoomed desktop view.
            if (!MagSetWindowSource(_magnifier, source) ||
                !MagSetWindowTransform(_magnifier, ref transform))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            return;
        }

        lock (_renderLock)
        {
            if (_disposed || !_isVisible) return;

            // The worker owns the capture and work bitmap. The UI paints a separate
            // published frame, so expensive scaling never holds the paint lock.
            if (_capture == null || _capture.Width != sourceSize || _capture.Height != sourceSize)
            {
                _capture?.Dispose();
                _capture = new Bitmap(sourceSize, sourceSize, PixelFormat.Format32bppArgb);
            }
            if (_frame == null || _frame.Width != diameter || _frame.Height != diameter)
            {
                lock (_frameLock)
                {
                    _frame?.Dispose();
                    _frame = new Bitmap(diameter, diameter, PixelFormat.Format32bppArgb);
                }
            }
            if (_workingFrame == null || _workingFrame.Width != diameter || _workingFrame.Height != diameter)
            {
                _workingFrame?.Dispose();
                _workingFrame = new Bitmap(diameter, diameter, PixelFormat.Format32bppArgb);
            }

            using (var captureGraphics = Graphics.FromImage(_capture))
                captureGraphics.CopyFromScreen(captureRect.Location, Point.Empty, captureRect.Size,
                    CopyPixelOperation.SourceCopy);

            using (var outputGraphics = Graphics.FromImage(_workingFrame))
            {
                // Bicubic keeps edges more defined than the softer high-quality bicubic
                // filter while avoiding nearest-neighbour pixel blocks.
                outputGraphics.CompositingQuality = CompositingQuality.HighSpeed;
                outputGraphics.InterpolationMode = InterpolationMode.Bicubic;
                outputGraphics.PixelOffsetMode = PixelOffsetMode.Half;
                outputGraphics.SmoothingMode = SmoothingMode.None;
                outputGraphics.DrawImage(_capture, new Rectangle(0, 0, diameter, diameter));
                if (_thermalEnabled) ApplyThermal(_workingFrame);
            }

            lock (_frameLock)
            {
                if (_disposed || !_isVisible) return;
                // Swap completed frames; OnPaint only holds this lock for the quick draw.
                (_frame, _workingFrame) = (_workingFrame, _frame);
            }
        }

        // Never paint directly from the worker thread.
        // Coalesce UI invalidations: never let slow painting accumulate a queue of
        // stale frames while the mouse is moving.
        if (!_disposed && IsHandleCreated && !IsDisposed &&
            Interlocked.Exchange(ref _paintPending, 1) == 0)
        {
            try
            {
                BeginInvoke((Action)(() =>
                {
                    Interlocked.Exchange(ref _paintPending, 0);
                    if (!_disposed && !IsDisposed) Invalidate();
                }));
            }
            catch (InvalidOperationException) { Interlocked.Exchange(ref _paintPending, 0); }
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        base.OnPaint(e);
        lock (_frameLock)
        {
            if (_frame != null) e.Graphics.DrawImageUnscaled(_frame, 0, 0);
        }
        // Fixed center reticle: stays aligned with the center of the magnified view.
        // Dark outline keeps the thin white crosshair visible on both bright and dark scenes.
        float cx = Width / 2f;
        float cy = Height / 2f;
        float arm = Math.Clamp(Math.Min(Width, Height) * 0.045f, 10f, 22f);
        float gap = Math.Clamp(arm * 0.38f, 4f, 8f);
        using (var outline = new Pen(Color.FromArgb(210, 0, 0, 0), 3.2f))
        using (var reticle = new Pen(Color.FromArgb(245, 255, 255, 255), 1.35f))
        {
            e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            DrawReticleLines(e.Graphics, outline, cx, cy, arm, gap);
            DrawReticleLines(e.Graphics, reticle, cx, cy, arm, gap);
            e.Graphics.FillEllipse(Brushes.Black, cx - 2.1f, cy - 2.1f, 4.2f, 4.2f);
            e.Graphics.FillEllipse(Brushes.White, cx - 0.9f, cy - 0.9f, 1.8f, 1.8f);
        }

        // No second circular outline here: it created the stray purple arc
        // over the game image. The magnifier host owns the lens boundary.
    }


    private void ApplyThermal(Bitmap bitmap)
    {
        var rect = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
        var data = bitmap.LockBits(rect, ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
        try
        {
            int stride = data.Stride;
            int length = Math.Abs(stride) * bitmap.Height;
            if (_thermalPixels.Length != length) _thermalPixels = new byte[length];
            byte[] pixels = _thermalPixels;
            Marshal.Copy(data.Scan0, pixels, 0, length);
            for (int y = 0; y < bitmap.Height; y++)
            {
                int row = y * stride;
                for (int x = 0; x < bitmap.Width; x++)
                {
                    int i = row + x * 4;
                    double v = (pixels[i + 2] * 0.299 + pixels[i + 1] * 0.587 + pixels[i] * 0.114) / 255.0;
                    // False-color thermal palette: black -> violet -> red -> orange -> yellow -> white.
                    double r, g, b;
                    if (v < 0.25) { double t = v / 0.25; r = 20 + 80*t; g = 0; b = 35 + 150*t; }
                    else if (v < 0.50) { double t = (v-0.25)/0.25; r = 100 + 155*t; g = 0; b = 185*(1-t); }
                    else if (v < 0.75) { double t = (v-0.50)/0.25; r = 255; g = 150*t; b = 0; }
                    else { double t = (v-0.75)/0.25; r = 255; g = 150 + 105*t; b = 255*t; }
                    pixels[i] = (byte)Math.Clamp((int)b, 0, 255);
                    pixels[i + 1] = (byte)Math.Clamp((int)g, 0, 255);
                    pixels[i + 2] = (byte)Math.Clamp((int)r, 0, 255);
                }
            }
            Marshal.Copy(pixels, 0, data.Scan0, length);
        }
        finally { bitmap.UnlockBits(data); }
    }

    protected override void OnSizeChanged(EventArgs e)
    {
        base.OnSizeChanged(e);
        UpdateCircularRegion();
        if (_magnifier != IntPtr.Zero)
        {
            SetWindowPos(_magnifier, IntPtr.Zero, 0, 0, ClientSize.Width,
                ClientSize.Height, 0x0004 | 0x0010);
            if (_reticle != null) _reticle.Bounds = Bounds;
        }
    }

    private void UpdateCircularRegion()
    {
        if (Width <= 0 || Height <= 0) return;
        var oldRegion = Region;
        using var path = new GraphicsPath();
        path.AddEllipse(0, 0, Width, Height);
        Region = new Region(path);
        oldRegion?.Dispose();
    }

    private static void DrawReticleLines(Graphics graphics, Pen pen, float cx, float cy, float arm, float gap)
    {
        graphics.DrawLine(pen, cx - arm, cy, cx - gap, cy);
        graphics.DrawLine(pen, cx + gap, cy, cx + arm, cy);
        graphics.DrawLine(pen, cx, cy - arm, cx, cy - gap);
        graphics.DrawLine(pen, cx, cy + gap, cx, cy + arm);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            RestoreCursor();
            _isVisible = false;
            _reticle?.Close();
            _reticle?.Dispose();
            _reticle = null;
            if (_magnifier != IntPtr.Zero)
            {
                DestroyWindow(_magnifier);
                _magnifier = IntPtr.Zero;
            }
            if (_magInitialized)
            {
                MagUninitialize();
                _magInitialized = false;
            }
            lock (_renderLock)
            {
                _disposed = true;
                lock (_frameLock)
                {
                    _frame?.Dispose();
                    _frame = null;
                    _workingFrame?.Dispose();
                    _workingFrame = null;
                }
                _capture?.Dispose();
                _capture = null;
                _thermalPixels = Array.Empty<byte>();
            }
        }
        base.Dispose(disposing);
    }

    [DllImport("Magnification.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MagInitialize();
    [DllImport("Magnification.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MagUninitialize();
    [DllImport("Magnification.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MagSetWindowSource(IntPtr hwnd, NativeRect source);
    [DllImport("Magnification.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MagSetWindowTransform(IntPtr hwnd, ref MagTransform transform);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(int exStyle, string className, string? windowName,
        int style, int x, int y, int width, int height, IntPtr parent, IntPtr menu,
        IntPtr instance, IntPtr param);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? moduleName);
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hwnd, int command);

    [DllImport("user32.dll")]
    private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint colorKey, byte alpha, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y,
        int width, int height, uint flags);
}



internal sealed class ReticleOverlay : Form
{
    private const int WM_NCHITTEST = 0x0084;
    public ReticleOverlay()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.Magenta;
        TransparencyKey = Color.Magenta;
        DoubleBuffered = true;
    }
    protected override bool ShowWithoutActivation => true;
    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x20 | 0x80 | 0x08000000;
            return cp;
        }
    }
    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_NCHITTEST) { m.Result = new IntPtr(-1); return; }
        base.WndProc(ref m);
    }
    protected override void OnPaint(PaintEventArgs e)
    {
        float cx = Width / 2f, cy = Height / 2f;
        float arm = Math.Clamp(Math.Min(Width, Height) * 0.045f, 10f, 22f);
        float gap = Math.Clamp(arm * 0.38f, 4f, 8f);
        using var outline = new Pen(Color.FromArgb(210, 0, 0, 0), 3.2f);
        using var reticle = new Pen(Color.FromArgb(245, 255, 255, 255), 1.35f);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        Draw(e.Graphics, outline, cx, cy, arm, gap);
        Draw(e.Graphics, reticle, cx, cy, arm, gap);
        using var border = new Pen(Color.FromArgb(235, 92, 184, 255), 3);
        e.Graphics.DrawEllipse(border, 2, 2, Width - 5, Height - 5);
    }
    private static void Draw(Graphics g, Pen p, float x, float y, float arm, float gap)
    {
        g.DrawLine(p, x-arm, y, x-gap, y); g.DrawLine(p, x+gap, y, x+arm, y);
        g.DrawLine(p, x, y-arm, x, y-gap); g.DrawLine(p, x, y+gap, x, y+arm);
    }
}
