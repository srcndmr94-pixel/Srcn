using System.Drawing.Imaging;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace SniperZoom;

// High-quality external magnifier renderer. It never injects into or modifies the game.
internal sealed class ZoomOverlay : Form
{
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;
    private Bitmap? _frame;
    private readonly object _frameLock = new();

    public ZoomOverlay()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;
        BackColor = Color.Black;
        // The magnifier is a circular lens, so its window and captured image are square.
        Size = new Size(420, 420);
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

        // 1080p => 420x420; 1440p/2K => 560x560. Keep the lens perfectly circular.
        var scale = Math.Clamp(area.Height / 1080.0, 0.85, 1.60);
        var diameter = Math.Min((int)Math.Round(420 * scale), Math.Min(area.Width, area.Height) - 32);
        diameter = Math.Max(240, diameter);
        Size = new Size(diameter, diameter);
        UpdateCircularRegion();
        Location = new Point(area.Left + (area.Width - Width) / 2,
                             area.Top + (area.Height - Height) / 2);
        Show();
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
        if (!Visible) return;

        var bounds = Screen.FromPoint(cursor).Bounds;
        var diameter = Math.Min(Width, Height);
        var sw = Math.Max(1, diameter / zoom);
        var sh = sw;
        var left = Math.Clamp(cursor.X - sw / 2, bounds.Left, bounds.Right - sw);
        var top = Math.Clamp(cursor.Y - sh / 2, bounds.Top, bounds.Bottom - sh);
        var captureRect = new Rectangle(left, top, sw, sh);

        using var source = new Bitmap(sw, sh, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(source))
            g.CopyFromScreen(captureRect.Location, Point.Empty, captureRect.Size, CopyPixelOperation.SourceCopy);

        var next = Lanczos3.Resample(source, Width, Height);
        lock (_frameLock)
        {
            var old = _frame;
            _frame = next;
            old?.Dispose();
        }
        Invalidate();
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
            lock (_frameLock)
            {
                _frame?.Dispose();
                _frame = null;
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

internal static class Lanczos3
{
    private const double Radius = 3.0;

    public static Bitmap Resample(Bitmap source, int width, int height)
    {
        var input = Read(source);
        int sw = source.Width, sh = source.Height;
        var horizontal = new double[width * sh * 4];

        // Horizontal Lanczos-3 pass.
        for (int y = 0; y < sh; y++)
        for (int x = 0; x < width; x++)
        {
            double center = (x + 0.5) * sw / width - 0.5;
            int first = Math.Max(0, (int)Math.Floor(center - Radius + 1));
            int last = Math.Min(sw - 1, (int)Math.Ceiling(center + Radius));
            double sum = 0, b = 0, g = 0, r = 0, a = 0;
            for (int sx = first; sx <= last; sx++)
            {
                double w = Kernel(center - sx);
                int p = (y * sw + sx) * 4;
                b += input[p] * w; g += input[p + 1] * w;
                r += input[p + 2] * w; a += input[p + 3] * w;
                sum += w;
            }
            if (Math.Abs(sum) < 1e-9) sum = 1;
            int d = (y * width + x) * 4;
            horizontal[d] = b / sum; horizontal[d + 1] = g / sum;
            horizontal[d + 2] = r / sum; horizontal[d + 3] = a / sum;
        }

        // Vertical Lanczos-3 pass.
        var pixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            double center = (y + 0.5) * sh / height - 0.5;
            int first = Math.Max(0, (int)Math.Floor(center - Radius + 1));
            int last = Math.Min(sh - 1, (int)Math.Ceiling(center + Radius));
            for (int x = 0; x < width; x++)
            {
                double sum = 0, b = 0, g = 0, r = 0, a = 0;
                for (int sy = first; sy <= last; sy++)
                {
                    double w = Kernel(center - sy);
                    int p = (sy * width + x) * 4;
                    b += horizontal[p] * w; g += horizontal[p + 1] * w;
                    r += horizontal[p + 2] * w; a += horizontal[p + 3] * w;
                    sum += w;
                }
                if (Math.Abs(sum) < 1e-9) sum = 1;
                int d = (y * width + x) * 4;
                pixels[d] = Clamp(b / sum); pixels[d + 1] = Clamp(g / sum);
                pixels[d + 2] = Clamp(r / sum); pixels[d + 3] = Clamp(a / sum);
            }
        }

        // Gentle edge sharpening after resampling; intentionally avoids hard halos.
        var sharp = (byte[])pixels.Clone();
        for (int y = 1; y < height - 1; y++)
        for (int x = 1; x < width - 1; x++)
        {
            int p = (y * width + x) * 4;
            for (int c = 0; c < 3; c++)
            {
                double blur = (pixels[p - 4 + c] + pixels[p + 4 + c] +
                               pixels[p - width * 4 + c] + pixels[p + width * 4 + c]) * 0.25;
                sharp[p + c] = Clamp(pixels[p + c] + (pixels[p + c] - blur) * 0.28);
            }
        }

        var result = new Bitmap(width, height, PixelFormat.Format32bppArgb);
        Write(result, sharp);
        return result;
    }

    private static double Kernel(double value)
    {
        value = Math.Abs(value);
        if (value < 1e-9) return 1;
        if (value >= Radius) return 0;
        double p = Math.PI * value;
        return (Math.Sin(p) / p) * (Math.Sin(p / Radius) / (p / Radius));
    }

    private static byte Clamp(double value) => (byte)Math.Clamp((int)Math.Round(value), 0, 255);

    private static byte[] Read(Bitmap bitmap)
    {
        var rect = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
        var data = bitmap.LockBits(rect, ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
        try
        {
            var bytes = new byte[bitmap.Width * bitmap.Height * 4];
            for (int y = 0; y < bitmap.Height; y++)
                Marshal.Copy(IntPtr.Add(data.Scan0, y * data.Stride), bytes,
                    y * bitmap.Width * 4, bitmap.Width * 4);
            return bytes;
        }
        finally { bitmap.UnlockBits(data); }
    }

    private static void Write(Bitmap bitmap, byte[] bytes)
    {
        var rect = new Rectangle(0, 0, bitmap.Width, bitmap.Height);
        var data = bitmap.LockBits(rect, ImageLockMode.WriteOnly, PixelFormat.Format32bppArgb);
        try
        {
            for (int y = 0; y < bitmap.Height; y++)
                Marshal.Copy(bytes, y * bitmap.Width * 4, IntPtr.Add(data.Scan0, y * data.Stride),
                    bitmap.Width * 4);
        }
        finally { bitmap.UnlockBits(data); }
    }
}
