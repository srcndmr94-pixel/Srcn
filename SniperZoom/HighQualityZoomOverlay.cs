using System.Drawing.Imaging;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace SniperZoom;

// High-quality external magnifier renderer. It never injects into or modifies the game.
internal sealed class ZoomOverlay : Form
{
    private const int WS_EX_TRANSPARENT = 0x00000020, WS_EX_TOOLWINDOW = 0x00000080, WS_EX_NOACTIVATE = 0x08000000, WS_EX_LAYERED = 0x00080000;
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;
    private Bitmap? _frame;
    private Bitmap? _workingFrame;
    private Bitmap? _capture;
    private readonly object _frameLock = new();
    private readonly object _renderLock = new();
    private byte[] _thermalPixels = Array.Empty<byte>();
    private byte[] _filterPixels = Array.Empty<byte>();
    private byte[] _sharpSrc = Array.Empty<byte>();
    private byte[] _sharpDst = Array.Empty<byte>();
    private int _paintPending;
    private volatile bool _thermalEnabled;
    private volatile int _thermalMode;
    private volatile bool _sdrToneMapEnabled;
    private volatile bool _sharpenEnabled = true;
    private readonly Resampler _resampler = new();
    private byte[] _srcBytes = Array.Empty<byte>();
    private byte[] _dstBytes = Array.Empty<byte>();
    private volatile int _quality = (int)ScaleMode.Sharp;

    public ScaleMode Quality => (ScaleMode)_quality;

    public string QualityName => Quality switch
    {
        ScaleMode.Sharp => "Net (Lanczos)",
        ScaleMode.Smooth => "Yumuşak (Bikübik)",
        _ => "Piksel (Keskin kare)",
    };

    public void SetQuality(ScaleMode mode) => _quality = (int)mode;

    public void CycleQuality() => _quality = (_quality + 1) % 3;
    private volatile bool _isVisible;
    private volatile bool _disposed;
    private int _lensSize = 300;
    public int LensSize => _lensSize;
    public bool SdrToneMapEnabled => _sdrToneMapEnabled;
    public int ThermalMode => _thermalMode;
    public void SetLensSize(int size)
    {
        int bounded = (int)Math.Round(Math.Clamp(size, 160, 1000) / 16.0) * 16;
        _lensSize = bounded;
        if (IsHandleCreated && _isVisible)
        {
            var center = new Point(Left + Width / 2, Top + Height / 2);
            Size = new Size(bounded, bounded);
            Location = new Point(center.X - bounded / 2, center.Y - bounded / 2);
            UpdateCircularRegion();
            SetWindowPos(Handle, new IntPtr(-1), Left, Top, Width, Height, 0x0010 | 0x0040);
        }
    }
    public void SetSdrToneMap(bool enabled) => _sdrToneMapEnabled = enabled;
    public void SetThermalMode(int mode) => _thermalMode = Math.Clamp(mode, 0, 5);

    public void ToggleThermal()
    {
        _thermalEnabled = !_thermalEnabled;
        Invalidate();
    }

    public void ToggleSharpen()
    {
        _sharpenEnabled = !_sharpenEnabled;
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
            // Layered + transparent is required to pass mouse input through
            // to the game in another process. This renderer has no child HWND.
            cp.ExStyle |= WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_LAYERED;
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        // Keep the layered surface fully opaque while WS_EX_TRANSPARENT forwards
        // mouse input to the game underneath.
        SetLayeredWindowAttributes(Handle, 0, 255, 0x00000002);
    }

    public void ShowOverlay()
    {
        var area = Screen.FromPoint(Cursor.Position).WorkingArea;

        // Lens çapı 24'ün katıdır: 2x/4x/6x/8x için kaynak alan TAM sayı olur. Aksi halde
        // (ör. 260/6 = 43,3) her kaynak piksel farklı genişlikte çizilir ve görüntü "bozuk piksel" olur.
        // Çap, ekran ölçeklemesine (DPI) göre büyür; böylece 4K / %150 ekranda lens minicik kalmaz.
        var diameter = Math.Clamp(_lensSize, 160, Math.Min(1000, Math.Min(area.Width, area.Height) - 32));
        _lensSize = diameter;
        Size = new Size(diameter, diameter);
        UpdateCircularRegion();
        Location = new Point(area.Left + (area.Width - Width) / 2,
                             area.Top + (area.Height - Height) / 2);
        Show();
        _isVisible = true;
        // Keep this overlay out of desktop capture so the next frame cannot
        // capture the previous magnified frame and recursively blur itself.
        SetWindowDisplayAffinity(Handle, WDA_EXCLUDEFROMCAPTURE);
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
        // Keep the expensive CPU resampling surface capped; the visible lens can still grow to 1000 px.
        // The final enlargement is a lightweight paint operation instead of a larger Lanczos pass.
        int renderDiameter = Math.Min(diameter, 640);
        int safeZoom = Math.Max(1, zoom);
        // Use ceiling/rounded division so high zoom levels keep every available source pixel.
        var sourceSize = Math.Max(1, (int)Math.Round(diameter / (double)safeZoom));
        sourceSize = Math.Min(sourceSize, Math.Min(bounds.Width, bounds.Height));
        var left = Math.Clamp(cursor.X - sourceSize / 2, bounds.Left, bounds.Right - sourceSize);
        var top = Math.Clamp(cursor.Y - sourceSize / 2, bounds.Top, bounds.Bottom - sourceSize);
        var captureRect = new Rectangle(left, top, sourceSize, sourceSize);

        lock (_renderLock)
        {
            if (_disposed || !_isVisible) return;

            if (_capture == null || _capture.Width != sourceSize || _capture.Height != sourceSize)
            {
                _capture?.Dispose();
                _capture = new Bitmap(sourceSize, sourceSize, PixelFormat.Format32bppArgb);
            }
            if (_frame == null || _frame.Width != renderDiameter || _frame.Height != renderDiameter)
            {
                lock (_frameLock)
                {
                    _frame?.Dispose();
                    _frame = new Bitmap(renderDiameter, renderDiameter, PixelFormat.Format32bppArgb);
                }
            }
            if (_workingFrame == null || _workingFrame.Width != renderDiameter || _workingFrame.Height != renderDiameter)
            {
                _workingFrame?.Dispose();
                _workingFrame = new Bitmap(renderDiameter, renderDiameter, PixelFormat.Format32bppArgb);
            }

            using (var captureGraphics = Graphics.FromImage(_capture))
            {
                captureGraphics.CompositingMode = CompositingMode.SourceCopy;
                captureGraphics.CopyFromScreen(captureRect.Location, Point.Empty, captureRect.Size,
                    CopyPixelOperation.SourceCopy);
            }

            // GDI+ DrawImage yerine kendi büyütücümüz: kenar gölgesi yok, tam sayı oran, artı işaretiyle hizalı.
            // Apply thermal color mapping to the small captured source BEFORE upscaling.
            // This processes up to 64x fewer pixels at 8x zoom, avoiding the thermal-mode FPS hit.
            if (_thermalEnabled) ApplyThermal(_capture);
            ScaleCapture(_capture, _workingFrame, sourceSize, renderDiameter);
            if (_sdrToneMapEnabled) ApplySdrToneMap(_workingFrame);

            lock (_frameLock)
            {
                if (_disposed || !_isVisible) return;
                (_frame, _workingFrame) = (_workingFrame, _frame);
            }
        }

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
            if (_frame != null)
            {
                e.Graphics.CompositingMode = CompositingMode.SourceCopy;
                e.Graphics.InterpolationMode = InterpolationMode.HighQualityBilinear;
                e.Graphics.PixelOffsetMode = PixelOffsetMode.HighQuality;
                // The cached frame is at most 640x640; paint scales it to the visible lens size.
                e.Graphics.DrawImage(_frame, ClientRectangle, 0, 0, _frame.Width, _frame.Height, GraphicsUnit.Pixel);
            }
        }

        float cx = Width / 2f;
        float cy = Height / 2f;
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        float arm = Math.Clamp(Math.Min(Width, Height) * 0.045f, 10f, 22f);
        float gap = Math.Clamp(arm * 0.38f, 4f, 8f);
        using (var outline = new Pen(Color.FromArgb(210, 0, 0, 0), 3.2f))
        using (var reticle = new Pen(Color.FromArgb(245, 255, 255, 255), 1.35f))
        {
            e.Graphics.CompositingMode = CompositingMode.SourceOver;
            e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
            DrawReticleLines(e.Graphics, outline, cx, cy, arm, gap);
            DrawReticleLines(e.Graphics, reticle, cx, cy, arm, gap);
            e.Graphics.FillEllipse(Brushes.Black, cx - 2.1f, cy - 2.1f, 4.2f, 4.2f);
            e.Graphics.FillEllipse(Brushes.White, cx - 0.9f, cy - 0.9f, 1.8f, 1.8f);
        }
    }

    private void ScaleCapture(Bitmap capture, Bitmap output, int sourceSize, int diameter)
    {
        int srcLen = sourceSize * sourceSize * 4;
        int dstLen = diameter * diameter * 4;
        if (_srcBytes.Length != srcLen) _srcBytes = new byte[srcLen];
        if (_dstBytes.Length != dstLen) _dstBytes = new byte[dstLen];

        var srcRect = new Rectangle(0, 0, sourceSize, sourceSize);
        var sd = capture.LockBits(srcRect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try { Marshal.Copy(sd.Scan0, _srcBytes, 0, srcLen); }
        finally { capture.UnlockBits(sd); }

        _resampler.Scale(_srcBytes, sourceSize, sourceSize, _dstBytes, diameter, diameter, (ScaleMode)_quality, 0.5);

        var dstRect = new Rectangle(0, 0, diameter, diameter);
        var dd = output.LockBits(dstRect, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try { Marshal.Copy(_dstBytes, 0, dd.Scan0, dstLen); }
        finally { output.UnlockBits(dd); }
    }

    private void ApplyEdgeSharpen(Bitmap bitmap, float amount)
    {
        int w = bitmap.Width, h = bitmap.Height;
        if (w < 3 || h < 3) return;
        var rect = new Rectangle(0, 0, w, h);
        var data = bitmap.LockBits(rect, ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
        try
        {
            int stride = data.Stride;
            int length = Math.Abs(stride) * h;
            if (_sharpSrc.Length != length) _sharpSrc = new byte[length];
            if (_sharpDst.Length != length) _sharpDst = new byte[length];

            Marshal.Copy(data.Scan0, _sharpSrc, 0, length);
            Array.Copy(_sharpSrc, _sharpDst, length);

            for (int y = 1; y < h - 1; y++)
            {
                int row = y * stride;
                int rowUp = (y - 1) * stride;
                int rowDn = (y + 1) * stride;
                for (int x = 1; x < w - 1; x++)
                {
                    int i = row + x * 4;
                    int iL = i - 4;
                    int iR = i + 4;
                    int iU = rowUp + x * 4;
                    int iD = rowDn + x * 4;

                    for (int c = 0; c < 3; c++)
                    {
                        float center = _sharpSrc[i + c];
                        float avg = (_sharpSrc[iL + c] + _sharpSrc[iR + c] + _sharpSrc[iU + c] + _sharpSrc[iD + c]) * 0.25f;
                        float sharpened = center + (center - avg) * amount;
                        _sharpDst[i + c] = (byte)Math.Clamp((int)Math.Round(sharpened), 0, 255);
                    }
                }
            }
            Marshal.Copy(_sharpDst, 0, data.Scan0, length);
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
            for (int x = 0; x < bitmap.Width; x++)
            {
                int i = y * stride + x * 4;
                int lum = (pixels[i + 2] * 77 + pixels[i + 1] * 150 + pixels[i] * 29) >> 8;
                byte rr, gg, bb;
                switch (_thermalMode)
                {
                    case 1: rr = gg = bb = (byte)lum; break;
                    case 2: rr = gg = bb = (byte)(255 - lum); break;
                    case 3: rr = (byte)(lum / 7); gg = (byte)lum; bb = (byte)(lum / 5); break;
                    case 4: rr = (byte)lum; gg = (byte)(lum * 3 / 4); bb = (byte)(lum / 12); break;
                    case 5: rr = gg = bb = lum >= 122 ? (byte)255 : (byte)0; break;
                    default:
                        if (lum < 64) { rr = (byte)(lum * 2); gg = 0; bb = (byte)(lum * 3); }
                        else if (lum < 128) { rr = (byte)(128 + (lum - 64) * 2); gg = 0; bb = (byte)(192 - (lum - 64) * 3); }
                        else if (lum < 192) { rr = 255; gg = (byte)((lum - 128) * 2); bb = 0; }
                        else { rr = 255; gg = (byte)Math.Min(255, 128 + (lum - 192) * 2); bb = (byte)((lum - 192) * 4); }
                        break;
                }
                pixels[i] = bb; pixels[i + 1] = gg; pixels[i + 2] = rr;
            }
            Marshal.Copy(pixels, 0, data.Scan0, length);
        }
        finally { bitmap.UnlockBits(data); }
    }

    // Highlight roll-off for the 8-bit desktop capture. Cannot restore HDR data
    // already clipped by the Windows capture path.
    private void ApplySdrToneMap(Bitmap bitmap)
    {
        var rect = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
        var data = bitmap.LockBits(rect, ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
        try
        {
            int stride = data.Stride, length = Math.Abs(stride) * bitmap.Height;
            if (_filterPixels.Length != length) _filterPixels = new byte[length];
            var pixels = _filterPixels;
            Marshal.Copy(data.Scan0, pixels, 0, length);
            for (int y = 0; y < bitmap.Height; y++)
            for (int x = 0; x < bitmap.Width; x++)
            {
                int i = y * stride + x * 4;
                pixels[i] = ToneMapChannel(pixels[i]);
                pixels[i + 1] = ToneMapChannel(pixels[i + 1]);
                pixels[i + 2] = ToneMapChannel(pixels[i + 2]);
            }
            Marshal.Copy(pixels, 0, data.Scan0, length);
        }
        finally { bitmap.UnlockBits(data); }
    }

    private static byte ToneMapChannel(byte value)
    {
        if (value <= 173) return value;
        return (byte)(173 + (value - 173) * 42 / 100);
    }

    // Brightness threshold only; not person segmentation or human detection.
    private static void ApplyMonochromeThreshold(Bitmap bitmap)
    {
        var rect = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
        var data = bitmap.LockBits(rect, ImageLockMode.ReadWrite, PixelFormat.Format32bppArgb);
        try
        {
            int stride = data.Stride, length = Math.Abs(stride) * bitmap.Height;
            var pixels = new byte[length];
            Marshal.Copy(data.Scan0, pixels, 0, length);
            for (int y = 0; y < bitmap.Height; y++)
            for (int x = 0; x < bitmap.Width; x++)
            {
                int i = y * stride + x * 4;
                double lum = (pixels[i + 2] * 0.299 + pixels[i + 1] * 0.587 + pixels[i] * 0.114) / 255.0;
                byte v = lum >= 0.48 ? (byte)255 : (byte)0;
                pixels[i] = pixels[i + 1] = pixels[i + 2] = v;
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
                _thermalPixels = Array.Empty<byte>();
                _filterPixels = Array.Empty<byte>();
                _sharpSrc = Array.Empty<byte>();
                _sharpDst = Array.Empty<byte>();
            }
        }
        base.Dispose(disposing);
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y,
        int width, int height, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowDisplayAffinity(IntPtr hwnd, uint affinity);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint colorKey, byte alpha, uint flags);
}