namespace SniperZoom;

internal enum ScaleMode
{
    /// <summary>Lanczos-3 + hafif netlik: en temiz ve keskin büyütme (varsayılan).</summary>
    Sharp = 0,
    /// <summary>Catmull-Rom bikübik: daha yumuşak, halka (ringing) yapmaz.</summary>
    Smooth = 1,
    /// <summary>En yakın komşu: her oyun pikseli düzgün bir kare olur, hiç bulanıklık yok.</summary>
    Pixel = 2,
}

/// <summary>
/// Windows/GDI+ bağımsız, CPU üzerinde çalışan büyütücü. Giriş ve çıkış 32bpp BGRA,
/// satırlar sıkı paketli (stride = genişlik * 4). Kenar pikselleri tekrarlanır, bu yüzden
/// GDI+ DrawImage'in kenarlarda yaptığı gölge/bulanıklık oluşmaz.
/// </summary>
internal sealed class Resampler
{
    private sealed class Taps
    {
        public int Count;
        public int[] Index = Array.Empty<int>();   // [dst * Count + k] -> kaynak indeksi
        public float[] Weight = Array.Empty<float>();
    }

    private Taps? _tx, _ty;
    private (int sw, int dw, ScaleMode mode, double shift) _kx, _ky;
    private float[] _tmp = Array.Empty<float>();
    private byte[] _snap = Array.Empty<byte>();

    /// <param name="shift">
    /// 0.5 verilirse kaynaktaki imleç pikselinin MERKEZİ lens merkezine oturur (artı işaretiyle tam hizalı).
    /// </param>
    public void Scale(byte[] src, int sw, int sh, byte[] dst, int dw, int dh, ScaleMode mode, double shift = 0.5)
    {
        if (src.Length < sw * sh * 4) throw new ArgumentException("Kaynak tampon küçük.");
        if (dst.Length < dw * dh * 4) throw new ArgumentException("Hedef tampon küçük.");

        EnsureTaps(ref _tx, ref _kx, sw, dw, mode, shift);
        EnsureTaps(ref _ty, ref _ky, sh, dh, mode, shift);
        var tx = _tx!; var ty = _ty!;

        int need = sh * dw * 3;
        if (_tmp.Length < need) _tmp = new float[need];
        var tmp = _tmp;

        // Yatay geçiş
        for (int y = 0; y < sh; y++)
        {
            int srow = y * sw * 4;
            for (int x = 0; x < dw; x++)
            {
                float b = 0, g = 0, r = 0;
                int baseT = x * tx.Count;
                for (int k = 0; k < tx.Count; k++)
                {
                    float w = tx.Weight[baseT + k];
                    int si = srow + tx.Index[baseT + k] * 4;
                    b += w * src[si]; g += w * src[si + 1]; r += w * src[si + 2];
                }
                int ti = (y * dw + x) * 3;
                tmp[ti] = b; tmp[ti + 1] = g; tmp[ti + 2] = r;
            }
        }

        // Dikey geçiş
        for (int y = 0; y < dh; y++)
        {
            int baseT = y * ty.Count;
            for (int x = 0; x < dw; x++)
            {
                float b = 0, g = 0, r = 0;
                for (int k = 0; k < ty.Count; k++)
                {
                    float w = ty.Weight[baseT + k];
                    int ti = (ty.Index[baseT + k] * dw + x) * 3;
                    b += w * tmp[ti]; g += w * tmp[ti + 1]; r += w * tmp[ti + 2];
                }
                int di = (y * dw + x) * 4;
                dst[di] = Clamp(b); dst[di + 1] = Clamp(g); dst[di + 2] = Clamp(r); dst[di + 3] = 255;
            }
        }

        // Lanczos-3 already gives a crisp reconstruction. Skip a second full-frame
        // unsharp pass: it adds substantial CPU cost at large lens sizes.
    }

    private static byte Clamp(float v) => v <= 0f ? (byte)0 : v >= 255f ? (byte)255 : (byte)(v + 0.5f);

    /// <summary>3x3 kutu bulanıklığına göre netlik (unsharp mask). Kenar pikselleri dokunulmaz.</summary>
    private void Sharpen(byte[] px, int w, int h, float amount)
    {
        int len = w * h * 4;
        if (_snap.Length < len) _snap = new byte[len];
        Buffer.BlockCopy(px, 0, _snap, 0, len);
        var s = _snap;
        for (int y = 1; y < h - 1; y++)
        {
            for (int x = 1; x < w - 1; x++)
            {
                int i = (y * w + x) * 4;
                for (int c = 0; c < 3; c++)
                {
                    int sum = 0;
                    for (int dy = -1; dy <= 1; dy++)
                    {
                        int row = i + dy * w * 4 + c;
                        sum += s[row - 4] + s[row] + s[row + 4];
                    }
                    float blur = sum / 9f;
                    px[i + c] = Clamp(s[i + c] + amount * (s[i + c] - blur));
                }
            }
        }
    }

    private static void EnsureTaps(ref Taps? taps, ref (int, int, ScaleMode, double) key,
                                   int sw, int dw, ScaleMode mode, double shift)
    {
        var k = (sw, dw, mode, shift);
        if (taps != null && key.Equals(k)) return;
        taps = Build(sw, dw, mode, shift);
        key = k;
    }

    private static Taps Build(int sw, int dw, ScaleMode mode, double shift)
    {
        double scale = (double)sw / dw;            // büyütmede < 1
        var t = new Taps();

        if (mode == ScaleMode.Pixel)
        {
            t.Count = 1;
            t.Index = new int[dw];
            t.Weight = new float[dw];
            for (int x = 0; x < dw; x++)
            {
                double p = (x + 0.5) * scale - 0.5 + shift;
                t.Index[x] = Math.Clamp((int)Math.Floor(p + 0.5), 0, sw - 1);
                t.Weight[x] = 1f;
            }
            return t;
        }

        int radius = mode == ScaleMode.Sharp ? 3 : 2;
        double fs = Math.Max(1.0, scale);          // küçültmede çekirdeği genişlet
        int r = (int)Math.Ceiling(radius * fs);
        t.Count = 2 * r;
        t.Index = new int[dw * t.Count];
        t.Weight = new float[dw * t.Count];
        for (int x = 0; x < dw; x++)
        {
            double p = (x + 0.5) * scale - 0.5 + shift;
            int first = (int)Math.Floor(p) - r + 1;
            double sum = 0;
            var ws = new double[t.Count];
            for (int k = 0; k < t.Count; k++)
            {
                double d = (first + k - p) / fs;
                ws[k] = mode == ScaleMode.Sharp ? Lanczos3(d) : CatmullRom(d);
                sum += ws[k];
            }
            for (int k = 0; k < t.Count; k++)
            {
                t.Index[x * t.Count + k] = Math.Clamp(first + k, 0, sw - 1);   // kenar piksellerini tekrarla
                t.Weight[x * t.Count + k] = (float)(ws[k] / sum);
            }
        }
        return t;
    }

    private static double Lanczos3(double x)
    {
        x = Math.Abs(x);
        if (x < 1e-9) return 1.0;
        if (x >= 3.0) return 0.0;
        double px = Math.PI * x;
        return 3.0 * Math.Sin(px) * Math.Sin(px / 3.0) / (px * px);
    }

    private static double CatmullRom(double x)
    {
        const double a = -0.5;
        x = Math.Abs(x);
        if (x <= 1.0) return (a + 2.0) * x * x * x - (a + 3.0) * x * x + 1.0;
        if (x < 2.0) return a * x * x * x - 5.0 * a * x * x + 8.0 * a * x - 4.0 * a;
        return 0.0;
    }
}