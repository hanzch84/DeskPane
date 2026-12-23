using System;
using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DeskPane.Core;

namespace DeskPane.Interop;

/// <summary>Explorer-quality icons and thumbnails via IShellItemImageFactory, with Lanczos-3 + CAS upscaling for legacy small icons.</summary>
internal static class ShellIcons
{
    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(SIZE size, int flags, out IntPtr phbm);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE
    {
        public int cx, cy;
        public SIZE(int cx, int cy) { this.cx = cx; this.cy = cy; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAP
    {
        public int bmType, bmWidth, bmHeight, bmWidthBytes;
        public ushort bmPlanes, bmBitsPixel;
        public IntPtr bmBits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth, biHeight;
        public ushort biPlanes, biBitCount;
        public uint biCompression, biSizeImage;
        public int biXPelsPerMeter, biYPelsPerMeter;
        public uint biClrUsed, biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DIBSECTION
    {
        public BITMAP dsBm;
        public BITMAPINFOHEADER dsBmih;
        public uint dsBitfields0, dsBitfields1, dsBitfields2;
        public IntPtr dshSection;
        public uint dsOffset;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEINFO
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(string pszPath, IntPtr pbc, ref Guid riid, out IntPtr ppv);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(string pszPath, uint dwFileAttributes, ref SHFILEINFO psfi, uint cbFileInfo, uint uFlags);

    [DllImport("gdi32.dll", EntryPoint = "GetObjectW")]
    private static extern int GetObject(IntPtr h, int c, out DIBSECTION pv);

    [DllImport("gdi32.dll")]
    private static extern int GetDIBits(IntPtr hdc, IntPtr hbm, uint start, uint cLines, [Out] byte[] lpvBits, ref BITMAPINFOHEADER lpbmi, uint usage);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    private const uint DIB_RGB_COLORS = 0;
    private const uint BI_RGB = 0;

    private const int SIIGBF_RESIZETOFIT = 0x0;
    private const uint SHGFI_ICON = 0x100;
    private const uint SHGFI_LARGEICON = 0x0;

    public static BitmapSource? GetImage(string path, int size)
    {
        try
        {
            var iid = typeof(IShellItemImageFactory).GUID;
            if (SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out var ptr) != 0 || ptr == IntPtr.Zero)
                return GetFallbackIcon(path);

            try
            {
                var factory = (IShellItemImageFactory)Marshal.GetObjectForIUnknown(ptr);
                try
                {
                    if (factory.GetImage(new SIZE(size, size), SIIGBF_RESIZETOFIT, out var hbmp) == 0 && hbmp != IntPtr.Zero)
                    {
                        try { return FromHBitmap(hbmp) ?? GetFallbackIcon(path); }
                        finally { NativeMethods.DeleteObject(hbmp); }
                    }
                }
                finally
                {
                    Marshal.ReleaseComObject(factory);
                }
            }
            finally
            {
                Marshal.Release(ptr);
            }
        }
        catch (Exception ex)
        {
            Log.Error(ex, $"Icon load failed: {path}");
        }
        return GetFallbackIcon(path);
    }

    /// <summary>Converts an HBITMAP into a top-down Pbgra32 BitmapSource via GetDIBits, preserving alpha and enhancing small icons.</summary>
    private static BitmapSource? FromHBitmap(IntPtr hbmp)
    {
        int got = GetObject(hbmp, Marshal.SizeOf<DIBSECTION>(), out var ds);
        if (got < Marshal.SizeOf<BITMAP>() || ds.dsBm.bmBitsPixel != 32)
        {
            var src = Imaging.CreateBitmapSourceFromHBitmap(hbmp, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            src.Freeze();
            return src;
        }

        int width = ds.dsBm.bmWidth, height = ds.dsBm.bmHeight;
        if (width <= 0 || height <= 0) return null;

        int stride = width * 4;
        var buffer = new byte[stride * height];
        var bmi = new BITMAPINFOHEADER
        {
            biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
            biWidth = width,
            biHeight = -height, // Negative height requests guaranteed top-down rows from GDI regardless of source DIB orientation
            biPlanes = 1,
            biBitCount = 32,
            biCompression = BI_RGB,
        };

        IntPtr screenDc = GetDC(IntPtr.Zero);
        int lines;
        try
        {
            lines = GetDIBits(screenDc, hbmp, 0, (uint)height, buffer, ref bmi, DIB_RGB_COLORS);
        }
        finally
        {
            if (screenDc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, screenDc);
        }

        if (lines <= 0)
        {
            var src = Imaging.CreateBitmapSourceFromHBitmap(hbmp, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            src.Freeze();
            return src;
        }

        // Normalize to premultiplied Pbgra32 for clean resampling and enhancement.
        bool hasAlpha = false;
        bool isStraightAlpha = false;
        for (int i = 0; i < buffer.Length; i += 4)
        {
            byte a = buffer[i + 3];
            if (a != 0)
            {
                hasAlpha = true;
                if (buffer[i] > a || buffer[i + 1] > a || buffer[i + 2] > a)
                    isStraightAlpha = true;
            }
        }
        if (!hasAlpha)
        {
            for (int i = 3; i < buffer.Length; i += 4) buffer[i] = 0xFF;
        }
        else if (isStraightAlpha)
        {
            for (int i = 0; i < buffer.Length; i += 4)
            {
                int a = buffer[i + 3];
                if (a == 0) { buffer[i] = buffer[i + 1] = buffer[i + 2] = 0; }
                else if (a < 255)
                {
                    buffer[i] = (byte)((buffer[i] * a + 127) / 255);
                    buffer[i + 1] = (byte)((buffer[i + 1] * a + 127) / 255);
                    buffer[i + 2] = (byte)((buffer[i + 2] * a + 127) / 255);
                }
            }
        }

        // If this is a legacy small icon (<=64px, or boxed small inside a 256px canvas),
        // crop tight and upscale cleanly with Lanczos-3 + Contrast Adaptive Sharpening (CAS).
        if (IconEnhancer.TryEnhanceSmallIcon(buffer, width, height, targetSize: 128,
                out var enhanced, out int outW, out int outH))
        {
            var enhBmp = BitmapSource.Create(outW, outH, 96, 96, PixelFormats.Pbgra32, null, enhanced, outW * 4);
            enhBmp.Freeze();
            return enhBmp;
        }

        var bmp = BitmapSource.Create(width, height, 96, 96, PixelFormats.Pbgra32, null, buffer, stride);
        bmp.Freeze();
        return bmp;
    }

    private static BitmapSource? GetFallbackIcon(string path)
    {
        try
        {
            var info = new SHFILEINFO();
            SHGetFileInfo(path, 0, ref info, (uint)Marshal.SizeOf<SHFILEINFO>(), SHGFI_ICON | SHGFI_LARGEICON);
            if (info.hIcon == IntPtr.Zero) return null;
            try
            {
                var src = Imaging.CreateBitmapSourceFromHIcon(info.hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                int w = src.PixelWidth, h = src.PixelHeight;
                if (w > 0 && h > 0 && w <= 64 && h <= 64)
                {
                    var pbgra = new FormatConvertedBitmap(src, PixelFormats.Pbgra32, null, 0);
                    var raw = new byte[w * h * 4];
                    pbgra.CopyPixels(raw, w * 4, 0);
                    if (IconEnhancer.TryEnhanceSmallIcon(raw, w, h, 128, out var enh, out int ow, out int oh))
                    {
                        var outBmp = BitmapSource.Create(ow, oh, 96, 96, PixelFormats.Pbgra32, null, enh, ow * 4);
                        outBmp.Freeze();
                        return outBmp;
                    }
                }
                src.Freeze();
                return src;
            }
            finally
            {
                NativeMethods.DestroyIcon(info.hIcon);
            }
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>
/// Detects small legacy icons (either small bitmaps &lt;= 64px or small icons boxed inside a 256px
/// Windows Jumbo canvas) and upscales them with Lanczos-3 + Contrast Adaptive Sharpening (CAS)
/// + subtle alpha silhouette tightening so they look crisp at large icon sizes.
/// </summary>
internal static class IconEnhancer
{
    public static bool TryEnhanceSmallIcon(
        byte[] pbgra, int width, int height, int targetSize,
        out byte[] result, out int outW, out int outH)
    {
        result = Array.Empty<byte>();
        outW = width;
        outH = height;
        if (width <= 0 || height <= 0 || pbgra.Length < width * height * 4) return false;

        int cropX = 0, cropY = 0, cropW = width, cropH = height;
        bool isSmallNative = width <= 64 && height <= 64;

        if (!isSmallNative)
        {
            // Detect Windows Shell's legacy jumbo-box pattern: a tiny <=64px icon sitting inside a 256px canvas
            // (often top-left or centered, sometimes with a faint 1px outer frame).
            if (!TryFindTinyIconBounds(pbgra, width, height, out cropX, out cropY, out cropW, out cropH))
                return false;
        }

        // Extract tight crop into a square canvas with 2px transparent padding to prevent Lanczos edge clipping.
        int side = Math.Max(cropW, cropH) + 4;
        var sq = new byte[side * side * 4];
        int padX = (side - cropW) / 2;
        int padY = (side - cropH) / 2;
        for (int y = 0; y < cropH; y++)
        {
            Buffer.BlockCopy(
                pbgra, ((cropY + y) * width + cropX) * 4,
                sq, ((padY + y) * side + padX) * 4,
                cropW * 4);
        }

        outW = targetSize;
        outH = targetSize;
        var upscaled = ResampleLanczos3(sq, side, side, outW, outH);
        ApplyContrastAdaptiveSharpening(upscaled, outW, outH, sharpness: 0.62f);
        result = upscaled;
        return true;
    }

    private static bool TryFindTinyIconBounds(byte[] pbgra, int w, int h, out int bx, out int by, out int bw, out int bh)
    {
        bx = by = bw = bh = 0;

        // 1) Find outer non-transparent bounding box.
        if (!ScanBounds(pbgra, w, 0, 0, w - 1, h - 1, out int minX, out int minY, out int maxX, out int maxY))
            return false;

        int outerW = maxX - minX + 1;
        int outerH = maxY - minY + 1;

        // Case A: Small icon with no surrounding frame (pure transparent canvas around it).
        if (outerW <= 72 && outerH <= 72 && outerW <= w * 0.45 && outerH <= h * 0.45)
        {
            bx = minX; by = minY; bw = outerW; bh = outerH;
            return true;
        }

        // Case B: Windows Explorer "Jumbo box" — a thin 1~3px hollow gray frame drawn inset inside
        // the 256x256 canvas with a tiny 16~64px icon sitting inside the empty transparent interior.
        if (outerW >= 120 && outerH >= 120)
        {
            const int frameStrip = 5;
            int ix0 = minX + frameStrip, iy0 = minY + frameStrip;
            int ix1 = maxX - frameStrip, iy1 = maxY - frameStrip;
            if (ix1 > ix0 && iy1 > iy0
                && ScanBounds(pbgra, w, ix0, iy0, ix1, iy1, out int inMinX, out int inMinY, out int inMaxX, out int inMaxY))
            {
                int inW = inMaxX - inMinX + 1;
                int inH = inMaxY - inMinY + 1;
                if (inW <= 72 && inH <= 72 && inW <= outerW * 0.45 && inH <= outerH * 0.45)
                {
                    bx = inMinX; by = inMinY; bw = inW; bh = inH;
                    return true;
                }
            }
        }

        return false;
    }

    private static bool ScanBounds(byte[] pbgra, int stridePixels, int x0, int y0, int x1, int y1,
        out int minX, out int minY, out int maxX, out int maxY)
    {
        minX = x1 + 1; minY = y1 + 1; maxX = -1; maxY = -1;
        for (int y = y0; y <= y1; y++)
        {
            int row = y * stridePixels;
            for (int x = x0; x <= x1; x++)
            {
                if (pbgra[(row + x) * 4 + 3] >= 24)
                {
                    if (x < minX) minX = x;
                    if (x > maxX) maxX = x;
                    if (y < minY) minY = y;
                    if (y > maxY) maxY = y;
                }
            }
        }
        return maxX >= minX && maxY >= minY;
    }

    private static double Lanczos3(double x)
    {
        x = Math.Abs(x);
        if (x < 1e-6) return 1.0;
        if (x >= 3.0) return 0.0;
        double px = Math.PI * x;
        return (Math.Sin(px) / px) * (Math.Sin(px / 3.0) / (px / 3.0));
    }

    /// <summary>Separable 2-pass Lanczos-3 resampling in premultiplied Pbgra32 (halo-free transparency).</summary>
    private static byte[] ResampleLanczos3(byte[] src, int srcW, int srcH, int dstW, int dstH)
    {
        // Pass 1: horizontal srcW -> dstW (keep float precision between passes)
        var tmp = new float[dstW * srcH * 4];
        double scaleX = srcW / (double)dstW;

        for (int dx = 0; dx < dstW; dx++)
        {
            double cx = (dx + 0.5) * scaleX - 0.5;
            int left = (int)Math.Floor(cx) - 2;
            int right = left + 5;

            var weights = new double[6];
            double wSum = 0;
            for (int k = 0; k < 6; k++)
            {
                double w = Lanczos3(cx - (left + k));
                weights[k] = w;
                wSum += w;
            }
            double invW = wSum > 1e-6 ? 1.0 / wSum : 1.0;

            for (int y = 0; y < srcH; y++)
            {
                double b = 0, g = 0, r = 0, a = 0;
                int row = y * srcW;
                for (int k = 0; k < 6; k++)
                {
                    int sx = Math.Clamp(left + k, 0, srcW - 1);
                    int idx = (row + sx) * 4;
                    double w = weights[k] * invW;
                    b += src[idx + 0] * w;
                    g += src[idx + 1] * w;
                    r += src[idx + 2] * w;
                    a += src[idx + 3] * w;
                }
                int o = (y * dstW + dx) * 4;
                tmp[o + 0] = (float)b;
                tmp[o + 1] = (float)g;
                tmp[o + 2] = (float)r;
                tmp[o + 3] = (float)a;
            }
        }

        // Pass 2: vertical srcH -> dstH
        var dst = new byte[dstW * dstH * 4];
        double scaleY = srcH / (double)dstH;

        for (int dy = 0; dy < dstH; dy++)
        {
            double cy = (dy + 0.5) * scaleY - 0.5;
            int top = (int)Math.Floor(cy) - 2;

            var weights = new double[6];
            double wSum = 0;
            for (int k = 0; k < 6; k++)
            {
                double w = Lanczos3(cy - (top + k));
                weights[k] = w;
                wSum += w;
            }
            double invW = wSum > 1e-6 ? 1.0 / wSum : 1.0;

            for (int x = 0; x < dstW; x++)
            {
                double b = 0, g = 0, r = 0, a = 0;
                for (int k = 0; k < 6; k++)
                {
                    int sy = Math.Clamp(top + k, 0, srcH - 1);
                    int idx = (sy * dstW + x) * 4;
                    double w = weights[k] * invW;
                    b += tmp[idx + 0] * w;
                    g += tmp[idx + 1] * w;
                    r += tmp[idx + 2] * w;
                    a += tmp[idx + 3] * w;
                }

                // Tighten semi-transparent silhouette gently so upscaled icon outlines stay crisp.
                double an = Math.Clamp(a / 255.0, 0.0, 1.0);
                double tight = an <= 0.08 ? 0.0 : (an >= 0.92 ? 1.0 : SmoothStep(0.08, 0.92, an));
                double finalA = (an * 0.65 + tight * 0.35) * 255.0;
                double aScale = a > 1.0 ? finalA / a : 0.0;

                byte outA = (byte)Math.Clamp((int)Math.Round(finalA), 0, 255);
                byte outB = (byte)Math.Clamp((int)Math.Round(b * aScale), 0, outA);
                byte outG = (byte)Math.Clamp((int)Math.Round(g * aScale), 0, outA);
                byte outR = (byte)Math.Clamp((int)Math.Round(r * aScale), 0, outA);

                int o = (dy * dstW + x) * 4;
                dst[o + 0] = outB;
                dst[o + 1] = outG;
                dst[o + 2] = outR;
                dst[o + 3] = outA;
            }
        }
        return dst;
    }

    private static double SmoothStep(double e0, double e1, double x)
    {
        double t = Math.Clamp((x - e0) / (e1 - e0), 0.0, 1.0);
        return t * t * (3.0 - 2.0 * t);
    }

    /// <summary>
    /// FidelityFX-style Contrast Adaptive Sharpening (CAS) in-place on premultiplied Pbgra32:
    /// restores crispness on softened upscaled edges without introducing ringing halos.
    /// </summary>
    private static void ApplyContrastAdaptiveSharpening(byte[] pbgra, int w, int h, float sharpness)
    {
        var copy = (byte[])pbgra.Clone();
        float peak = -1.0f / (8.0f - 3.0f * Math.Clamp(sharpness, 0f, 1f));

        for (int y = 1; y < h - 1; y++)
        {
            for (int x = 1; x < w - 1; x++)
            {
                int c = (y * w + x) * 4;
                byte ca = copy[c + 3];
                if (ca < 20) continue;

                int n = ((y - 1) * w + x) * 4;
                int s = ((y + 1) * w + x) * 4;
                int l = (y * w + x - 1) * 4;
                int r = (y * w + x + 1) * 4;

                // Only sharpen where neighbors are also sufficiently opaque to avoid haloing transparent borders.
                if (copy[n + 3] < 20 || copy[s + 3] < 20 || copy[l + 3] < 20 || copy[r + 3] < 20)
                    continue;

                for (int ch = 0; ch < 3; ch++)
                {
                    float cv = copy[c + ch] / 255f;
                    float nv = copy[n + ch] / 255f;
                    float sv = copy[s + ch] / 255f;
                    float lv = copy[l + ch] / 255f;
                    float rv = copy[r + ch] / 255f;

                    float mn = MathF.Min(cv, MathF.Min(MathF.Min(nv, sv), MathF.Min(lv, rv)));
                    float mx = MathF.Max(cv, MathF.Max(MathF.Max(nv, sv), MathF.Max(lv, rv)));

                    float amp = MathF.Sqrt(Math.Clamp(MathF.Min(mn, 1f - mx) / MathF.Max(mx, 1e-4f), 0f, 1f));
                    float weight = amp * peak;
                    float outV = (cv + (nv + sv + lv + rv) * weight) / (1f + 4f * weight);

                    pbgra[c + ch] = (byte)Math.Clamp((int)MathF.Round(outV * 255f), 0, ca);
                }
            }
        }
    }
}

/// <summary>Loads icons on a dedicated STA thread so the UI never blocks on slow thumbnail providers.</summary>
internal sealed class IconLoader
{
    public static IconLoader Instance { get; } = new();

    private sealed record IconRequest(string Path, int Size, string Key, Action<BitmapSource?> Callback);

    private readonly BlockingCollection<IconRequest> _queue = new();
    private readonly ConcurrentDictionary<string, BitmapSource> _cache = new(StringComparer.OrdinalIgnoreCase);

    private IconLoader()
    {
        var thread = new Thread(Worker) { IsBackground = true, Name = "DeskPane.IconLoader" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    public void Request(string path, int size, long stamp, Action<BitmapSource?> callback)
    {
        var key = $"{path}|{stamp}|{size}";
        if (_cache.TryGetValue(key, out var cached))
        {
            callback(cached);
            return;
        }
        _queue.Add(new IconRequest(path, size, key, callback));
    }

    private void Worker()
    {
        foreach (var r in _queue.GetConsumingEnumerable())
        {
            if (!_cache.TryGetValue(r.Key, out var bmp))
            {
                bmp = ShellIcons.GetImage(r.Path, r.Size);
                if (bmp != null)
                {
                    if (_cache.Count > 4000) _cache.Clear();
                    _cache[r.Key] = bmp;
                }
            }

            try { r.Callback(bmp); }
            catch (Exception ex) { Log.Error(ex, "Icon callback"); }
        }
    }
}
