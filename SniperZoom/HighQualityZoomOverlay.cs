using System.Drawing.Imaging;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace SniperZoom;

// High-quality external magnifier renderer. It never injects into or modifies the game.
internal sealed class ZoomOverlay : Form
{
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;
    private Bitmap? _frame;
    private Bitmap? _workingFrame;
    private Bitmap? _capture;
    private readonly object _frameLock = new();
    private readonly object _renderLock = new();
    private byte[] _sharpenSource = Array.Empty<byte>();
    private byte[] _sharpenDestination = Array.Empty<byte>();
    private byte[] _thermalPixels = Array.Empty<byte>();
    private volatile bool _thermalEnabled;
    private volatile bool _isVisible;
    private volatile bool _disposed;
    private int _lensSize = 300;

    public void ToggleThermal()
    {
        _thermalEnabled = !_thermalEnabled;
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
            cp.ExStyle |= 0x20 | 0x80 | 0x08000000 | 0x00080000;
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        // Prevent the magnifier window from being captured into its own image.
        SetWindowDisplayAffinity(Handle, WDA_EXCLUDEFROMCAPTURE);
    }

    public void ShowOverlay()
    {
        var area = Screen.FromPoint(Cursor.Position).WorkingArea;

        // Smaller circular lens reduces capture and drawing cost: 1080p=300px, 1440p/2K=360px.
        var scale = Math.Clamp(area.Height / 1080.0, 1.0, 1.20);
        var diameter = Math.Min((int)Math.Round(300 * scale), Math.Min(area.Width, area.Height) - 32);
        diameter = Math.Max(240, diameter);
        _lensSize = diameter;
        Size = new Size(diameter, diameter);
        UpdateCircularRegion();
        Location = new Point(area.Left + (area.Width - Width) / 2,
                             area.Top + (area.Height - Height) / 2);
        Show();
        _isVisible = true;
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
                outputGraphics.CompositingQuality = CompositingQuality.HighQuality;
                outputGraphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
                outputGraphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
                outputGraphics.SmoothingMode = SmoothingMode.HighQuality;
                outputGraphics.DrawImage(_capture, new Rectangle(0, 0, diameter, diameter));
                ApplySharpening(_workingFrame);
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
        if (!_disposed && IsHandleCreated && !IsDisposed)
        {
            try { BeginInvoke((Action)Invalidate); }
            catch (InvalidOperationException) { }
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

        using var border = new Pen(Color.FromArgb(235, 92, 184, 255), 3);
        e.Graphics.DrawEllipse(border, 2, 2, Width - 5, Height - 5);
    }


    // Mild unsharp mask after scaling counters the softness introduced by interpolation.
    // It improves edge contrast but cannot recreate detail absent from the source pixels.
    private void ApplySharpening(Bitmap bitmap)
    {
        var rect = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
        var data = bitmap.LockBits(rect, ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
        try
        {
            int stride = data.Stride;
            int length = Math.Abs(stride) * bitmap.Height;
            if (_sharpenSource.Length != length) _sharpenSource = new byte[length];
            if (_sharpenDestination.Length != length) _sharpenDestination = new byte[length];
            byte[] src = _sharpenSource;
            byte[] dst = _sharpenDestination;
            Marshal.Copy(data.Scan0, src, 0, length);
            Buffer.BlockCopy(src, 0, dst, 0, length);
            for (int y = 1; y < bitmap.Height - 1; y++)
            for (int x = 1; x < bitmap.Width - 1; x++)
            {
                int i = y * stride + x * 4;
                for (int ch = 0; ch < 3; ch++)
                {
                    int blur = (src[i - stride - 4 + ch] + src[i - stride + ch] + src[i - stride + 4 + ch] +
                                src[i - 4 + ch] + src[i + ch] + src[i + 4 + ch] +
                                src[i + stride - 4 + ch] + src[i + stride + ch] + src[i + stride + 4 + ch]) / 9;
                    int value = src[i + ch] + (int)((src[i + ch] - blur) * 0.85);
                    dst[i + ch] = (byte)Math.Clamp(value, 0, 255);
                }
            }
            Marshal.Copy(dst, 0, data.Scan0, length);
        }
        finally { bitmap.UnlockBits(data); }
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
                _sharpenSource = Array.Empty<byte>();
                _sharpenDestination = Array.Empty<byte>();
                _thermalPixels = Array.Empty<byte>();
            }
        }
        base.Dispose(disposing);
    }

    [DllImport("user32.dll")]
    private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint colorKey, byte alpha, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y,
        int width, int height, uint flags);
}

