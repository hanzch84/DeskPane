using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using DeskPane.Core;
using static DeskPane.Interop.NativeMethods;

namespace DeskPane.Services;

/// <summary>
/// Per-pane reusable full-resolution WriteableBitmap, cached rounded-rect SDF table,
/// and reusable GDI DIBSection for lossless 1:1 atomic UpdateLayeredWindow dragging.
/// </summary>
internal sealed class PaneGlassSurface : IDisposable
{
    public WriteableBitmap? Bitmap { get; private set; }
    internal byte[]? PixelBuffer;
    internal int CachedW, CachedH;
    internal double CachedRadius, CachedRefraction;
    internal PixelGeom[]? Geom;

    // Reusable full-resolution GDI surface for atomic drag (UpdateLayeredWindow)
    internal IntPtr DragMemDc;
    internal IntPtr DragBitmap;
    internal IntPtr DragOldBitmap;
    internal IntPtr DragBits;
    internal int DragW, DragH;

    internal struct PixelGeom
    {
        public byte Coverage;      // 0 = outside, 255 = fully inside
        public byte IsBevel;       // 0 = interior (fast path), 1 = convex bevel
        public float OffsetX;      // refraction sample offset X in physical pixels
        public float OffsetY;      // refraction sample offset Y in physical pixels
        public float ChromX;       // chromatic dispersion delta X in physical pixels
        public float ChromY;       // chromatic dispersion delta Y in physical pixels
        public float SharpMix;     // 0..1 blend between blurred and sharp wallpaper
        public float Highlight;    // specular + dome brightness (0..255)
        public float Shade;        // inner bevel depth multiplier (0.94..1.0)
    }

    internal WriteableBitmap EnsureBitmap(int w, int h)
    {
        if (Bitmap == null || CachedW != w || CachedH != h || PixelBuffer == null)
        {
            Bitmap = new WriteableBitmap(w, h, 96, 96, PixelFormats.Pbgra32, null);
            PixelBuffer = new byte[w * h * 4];
            CachedW = w;
            CachedH = h;
            Geom = null;
        }
        return Bitmap;
    }

    internal bool EnsureDragSurface(int physW, int physH)
    {
        if (DragMemDc != IntPtr.Zero && DragBitmap != IntPtr.Zero && DragBits != IntPtr.Zero
            && DragW == physW && DragH == physH)
            return true;

        ReleaseDragSurface();

        IntPtr screenDc = LiquidGlassRenderer.GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero) return false;
        try
        {
            DragMemDc = LiquidGlassRenderer.CreateCompatibleDC(screenDc);
            if (DragMemDc == IntPtr.Zero) return false;

            var bmi = new LiquidGlassRenderer.BITMAPINFO
            {
                bmiHeader = new LiquidGlassRenderer.BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<LiquidGlassRenderer.BITMAPINFOHEADER>(),
                    biWidth = physW,
                    biHeight = -physH, // top-down Pbgra32 DIB
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0,
                },
            };

            DragBitmap = LiquidGlassRenderer.CreateDIBSection(DragMemDc, ref bmi, 0, out DragBits, IntPtr.Zero, 0);
            if (DragBitmap == IntPtr.Zero || DragBits == IntPtr.Zero)
            {
                ReleaseDragSurface();
                return false;
            }
            DragOldBitmap = LiquidGlassRenderer.SelectObject(DragMemDc, DragBitmap);
            DragW = physW;
            DragH = physH;
            return true;
        }
        finally
        {
            LiquidGlassRenderer.ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    public void ReleaseDragSurface()
    {
        if (DragMemDc != IntPtr.Zero && DragOldBitmap != IntPtr.Zero)
            LiquidGlassRenderer.SelectObject(DragMemDc, DragOldBitmap);
        if (DragBitmap != IntPtr.Zero) DeleteObject(DragBitmap);
        if (DragMemDc != IntPtr.Zero) LiquidGlassRenderer.DeleteDC(DragMemDc);
        DragMemDc = IntPtr.Zero;
        DragBitmap = IntPtr.Zero;
        DragOldBitmap = IntPtr.Zero;
        DragBits = IntPtr.Zero;
        DragW = DragH = 0;
    }

    public void Dispose() => ReleaseDragSurface();
}

/// <summary>
/// Full 1:1 native-resolution Liquid Glass renderer supporting both static wallpapers
/// and real-time live wallpapers (Lively Wallpaper / Wallpaper Engine) via zero-alloc
/// reusable PrintWindow capture, dirty-frame skip, and ROI-only frosted blur.
/// </summary>
internal sealed class LiquidGlassRenderer : IDisposable
{
    public static LiquidGlassRenderer Instance { get; } = new();

    private readonly object _gate = new();
    private int _screenLeft, _screenTop, _screenW, _screenH;
    private byte[]? _sharpFull;     // 1:1 full native physical resolution wallpaper
    private byte[]? _blurredHalf;   // 1/2 resolution frosted blur cache (only used when blurRadius > 0)
    private byte[]? _blurScratch;   // reusable scratch buffer for zero-alloc ROI blur
    private int _halfW, _halfH;
    private int _cachedBlurRadius = -1;

    // Reusable GDI capture surface for zero-alloc live wallpaper frame capture
    private IntPtr _capMemDc;
    private IntPtr _capBitmap;
    private IntPtr _capOldBitmap;
    private IntPtr _capBits;
    private int _capW, _capH;
    private ulong _lastFrameHash;

    public bool IsLiveWallpaperDetected { get; private set; }
    public IntPtr LiveWallpaperHwnd { get; private set; }
    public string LiveWallpaperSourceName { get; private set; } = "정적 배경화면";

    private LiquidGlassRenderer() { }

    public void ResetFrameHash()
    {
        lock (_gate) _lastFrameHash = 0;
    }

    public void InvalidateWallpaper()
    {
        lock (_gate)
        {
            _sharpFull = null;
            _blurredHalf = null;
            _cachedBlurRadius = -1;
            _lastFrameHash = 0;
        }
    }

    /// <summary>
    /// Returns a lightweight fingerprint of the static Windows wallpaper
    /// (TranscodedWallpaper mtime + registry path + fit/tile style + solid background color).
    /// </summary>
    public static string GetStaticWallpaperStamp()
    {
        try
        {
            var transcoded = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                @"Microsoft\Windows\Themes\TranscodedWallpaper");
            long ticks = File.Exists(transcoded) ? File.GetLastWriteTimeUtc(transcoded).Ticks : 0;
            using var desktopKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop");
            var regPath = desktopKey?.GetValue("Wallpaper") as string ?? string.Empty;
            var style = desktopKey?.GetValue("WallpaperStyle")?.ToString() ?? string.Empty;
            var tile = desktopKey?.GetValue("TileWallpaper")?.ToString() ?? string.Empty;
            using var colorKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Control Panel\Colors");
            var bgColor = colorKey?.GetValue("Background")?.ToString() ?? string.Empty;
            return $"{ticks}|{regPath}|{style}|{tile}|{bgColor}";
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// Detects whether a live wallpaper host (e.g. Lively Wallpaper WebView2/mpv or Wallpaper Engine)
    /// is currently attached inside the desktop WorkerW layer.
    /// </summary>
    public bool DetectLiveWallpaper(out string sourceDescription)
    {
        IntPtr child = FindLiveWallpaperChild(out string cls);
        LiveWallpaperHwnd = child;
        if (child != IntPtr.Zero)
        {
            IsLiveWallpaperDetected = true;
            sourceDescription = string.IsNullOrEmpty(cls) ? "라이브 월페이퍼 감지됨" : $"라이브 월페이퍼 ({cls})";
            LiveWallpaperSourceName = sourceDescription;
            return true;
        }

        IsLiveWallpaperDetected = false;
        sourceDescription = "정적 배경화면";
        LiveWallpaperSourceName = sourceDescription;
        return false;
    }

    /// <summary>
    /// Captures one live frame from the wallpaper layer (Lively / Wallpaper Engine / WorkerW) with zero
    /// per-frame GDI/array allocations. Returns true only when visible pane pixels actually changed.
    /// </summary>
    public unsafe bool CaptureLiveFrame(
        IReadOnlyList<Rect32> visiblePaneRects,
        int blurStrength,
        bool fullBlur = false,
        bool allowDarkPaneRegion = false)
    {
        if (visiblePaneRects.Count == 0 && !fullBlur) return false;

        lock (_gate)
        {
            IntPtr liveChild = FindLiveWallpaperChild(out _);
            IntPtr target = liveChild != IntPtr.Zero ? liveChild : FindWallpaperWindow();
            if (target == IntPtr.Zero) return false;
            if (!GetWindowRect(target, out var wr) || wr.Width <= 0 || wr.Height <= 0) return false;

            // If a child live wallpaper window is smaller or offset, fall back to its parent WorkerW if needed.
            if (!EnsureCaptureSurfaceLocked(wr.Width, wr.Height)) return false;

            const uint PW_RENDERFULLCONTENT = 2;
            bool ok = PrintWindow(target, _capMemDc, PW_RENDERFULLCONTENT);
            if (!ok && liveChild != IntPtr.Zero)
            {
                target = FindWallpaperWindow();
                if (target == IntPtr.Zero || !GetWindowRect(target, out wr) || wr.Width <= 0 || wr.Height <= 0)
                    return false;
                if (!EnsureCaptureSurfaceLocked(wr.Width, wr.Height)) return false;
                ok = PrintWindow(target, _capMemDc, PW_RENDERFULLCONTENT);
            }
            if (!ok) return false;

            int w = wr.Width, h = wr.Height;
            int fullStride = w * 4;
            int totalBytes = fullStride * h;

            // Quick sparse hash inside the panes' union bounding box to detect paused wallpapers.
            int rx0 = 0, ry0 = 0, rx1 = w - 1, ry1 = h - 1;
            if (visiblePaneRects.Count > 0)
            {
                var union = GroupLayoutMath.BoundingBox(visiblePaneRects);
                rx0 = Math.Clamp(union.Left - wr.Left, 0, w - 1);
                ry0 = Math.Clamp(union.Top - wr.Top, 0, h - 1);
                rx1 = Math.Clamp(union.Right - wr.Left, rx0, w - 1);
                ry1 = Math.Clamp(union.Bottom - wr.Top, ry0, h - 1);
            }

            byte* pBits = (byte*)_capBits;
            ulong hash = 14695981039346656037UL;
            bool hasColor = false;
            int stepX = Math.Max(1, (rx1 - rx0) / 16);
            int stepY = Math.Max(1, (ry1 - ry0) / 16);
            for (int y = ry0; y <= ry1; y += stepY)
            {
                byte* row = pBits + y * fullStride;
                for (int x = rx0; x <= rx1; x += stepX)
                {
                    uint px = *(uint*)(row + (x << 2));
                    if ((px & 0x00FFFFFFu) != 0) hasColor = true;
                    hash = (hash ^ px) * 1099511628211UL;
                }
            }

            // In Fit/Center wallpaper modes, panes can sit over black letterbox margins even though
            // the full desktop wallpaper is valid. Sample the whole screen before rejecting.
            if (!hasColor && allowDarkPaneRegion)
            {
                int fullStepX = Math.Max(1, w / 16);
                int fullStepY = Math.Max(1, h / 16);
                for (int y = fullStepY / 2; y < h; y += fullStepY)
                {
                    byte* row = pBits + y * fullStride;
                    for (int x = fullStepX / 2; x < w; x += fullStepX)
                    {
                        uint px = *(uint*)(row + (x << 2));
                        if ((px & 0x00FFFFFFu) != 0) hasColor = true;
                        hash = (hash ^ px) * 1099511628211UL;
                    }
                }
                // Even a solid-black desktop background is valid during static transitions.
                hasColor = true;
            }

            if (!hasColor) return false;
            if (!fullBlur && hash == _lastFrameHash && _sharpFull != null && _screenW == w && _screenH == h)
                return false; // Live wallpaper is paused/static this frame -> skip redraw!

            _lastFrameHash = hash;
            _screenLeft = wr.Left;
            _screenTop = wr.Top;
            _screenW = w;
            _screenH = h;

            if (_sharpFull == null || _sharpFull.Length != totalBytes)
                _sharpFull = new byte[totalBytes];

            // Keep the entire screen buffer fresh so dragging any pane anywhere never hits stale/black rows.
            Marshal.Copy(_capBits, _sharpFull, 0, totalBytes);

            int radius = Math.Clamp(blurStrength, 0, 28);
            if (radius > 0)
            {
                if (fullBlur)
                {
                    var half = DownsampleHalf(_sharpFull, _screenW, _screenH, out _halfW, out _halfH);
                    _blurredHalf = FastBoxBlur(half, _halfW, _halfH, radius);
                }
                else
                {
                    UpdateHalfBlurRoiLocked(rx0, ry0, rx1, ry1, radius);
                }
                _cachedBlurRadius = radius;
            }
            return true;
        }
    }

    private bool EnsureCaptureSurfaceLocked(int w, int h)
    {
        if (_capMemDc != IntPtr.Zero && _capBitmap != IntPtr.Zero && _capBits != IntPtr.Zero
            && _capW == w && _capH == h)
            return true;

        ReleaseCaptureSurfaceLocked();
        IntPtr screenDc = GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero) return false;
        try
        {
            _capMemDc = CreateCompatibleDC(screenDc);
            if (_capMemDc == IntPtr.Zero) return false;

            var bmi = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = w,
                    biHeight = -h,
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0,
                },
            };

            _capBitmap = CreateDIBSection(_capMemDc, ref bmi, 0, out _capBits, IntPtr.Zero, 0);
            if (_capBitmap == IntPtr.Zero || _capBits == IntPtr.Zero)
            {
                ReleaseCaptureSurfaceLocked();
                return false;
            }
            _capOldBitmap = SelectObject(_capMemDc, _capBitmap);
            _capW = w;
            _capH = h;
            return true;
        }
        finally
        {
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private void ReleaseCaptureSurfaceLocked()
    {
        if (_capMemDc != IntPtr.Zero && _capOldBitmap != IntPtr.Zero)
            SelectObject(_capMemDc, _capOldBitmap);
        if (_capBitmap != IntPtr.Zero) DeleteObject(_capBitmap);
        if (_capMemDc != IntPtr.Zero) DeleteDC(_capMemDc);
        _capMemDc = _capBitmap = _capOldBitmap = _capBits = IntPtr.Zero;
        _capW = _capH = 0;
    }

    /// <summary>Downsamples and blurs ONLY the region-of-interest (visible panes + padding) for fast live mode.</summary>
    private void UpdateHalfBlurRoiLocked(int rx0, int ry0, int rx1, int ry1, int radius)
    {
        int hw = Math.Max(16, _screenW / 2);
        int hh = Math.Max(16, _screenH / 2);
        int halfBytes = hw * hh * 4;
        if (_blurredHalf == null || _blurredHalf.Length != halfBytes || _halfW != hw || _halfH != hh)
        {
            _halfW = hw;
            _halfH = hh;
            _blurredHalf = new byte[halfBytes];
            _blurScratch = new byte[halfBytes];
        }
        _blurScratch ??= new byte[halfBytes];

        int r = Math.Max(1, radius / 2);
        int pad = r * 3 + 16;
        int hx0 = Math.Clamp((rx0 / 2) - pad, 0, hw - 1);
        int hy0 = Math.Clamp((ry0 / 2) - pad, 0, hh - 1);
        int hx1 = Math.Clamp((rx1 / 2) + pad, hx0, hw - 1);
        int hy1 = Math.Clamp((ry1 / 2) + pad, hy0, hh - 1);

        var full = _sharpFull!;
        int fullStride = _screenW * 4;
        var half = _blurredHalf;

        for (int y = hy0; y <= hy1; y++)
        {
            int sy0 = Math.Min(y * 2, _screenH - 1);
            int sy1 = Math.Min(sy0 + 1, _screenH - 1);
            for (int x = hx0; x <= hx1; x++)
            {
                int sx0 = Math.Min(x * 2, _screenW - 1);
                int sx1 = Math.Min(sx0 + 1, _screenW - 1);
                int i00 = sy0 * fullStride + sx0 * 4;
                int i10 = sy0 * fullStride + sx1 * 4;
                int i01 = sy1 * fullStride + sx0 * 4;
                int i11 = sy1 * fullStride + sx1 * 4;
                int o = (y * hw + x) * 4;
                half[o + 0] = (byte)((full[i00 + 0] + full[i10 + 0] + full[i01 + 0] + full[i11 + 0]) >> 2);
                half[o + 1] = (byte)((full[i00 + 1] + full[i10 + 1] + full[i01 + 1] + full[i11 + 1]) >> 2);
                half[o + 2] = (byte)((full[i00 + 2] + full[i10 + 2] + full[i01 + 2] + full[i11 + 2]) >> 2);
                half[o + 3] = 255;
            }
        }

        // 2-pass separable box blur strictly inside [hx0..hx1, hy0..hy1]
        for (int pass = 0; pass < 2; pass++)
        {
            BoxBlurHRoi(half, _blurScratch, hw, hx0, hy0, hx1, hy1, r);
            BoxBlurVRoi(_blurScratch, half, hw, hx0, hy0, hx1, hy1, r);
        }
    }

    /// <summary>Renders 1:1 full-resolution glass into the pane's reusable WriteableBitmap.</summary>
    public unsafe BitmapSource? RenderPaneBackdrop(
        PaneGlassSurface surface,
        Rect32 paneRect,
        double dpiScale,
        double cornerRadiusDip,
        double opacity,
        int blurStrength,
        double refractionStrength,
        AppTheme theme)
    {
        if (!PrepareRenderState(surface, paneRect, dpiScale, cornerRadiusDip, blurStrength, refractionStrength,
                out var state))
            return null;

        var wb = surface.EnsureBitmap(state.OutW, state.OutH);
        var dst = surface.PixelBuffer!;

        fixed (byte* pDst = dst)
        {
            SynthesizePixels(pDst, null, in state, opacity, theme);
        }

        wb.WritePixels(new Int32Rect(0, 0, state.OutW, state.OutH), dst, state.OutW * 4, 0);
        return wb;
    }

    /// <summary>
    /// Single-pass fused 1:1 full-resolution glass + UI overlay directly into GDI DIBSection,
    /// committed atomically with the new window position via UpdateLayeredWindow.
    /// </summary>
    public unsafe bool UpdateLayeredDragFrame(
        IntPtr hwnd,
        PaneGlassSurface surface,
        Rect32 paneRect,
        byte[] overlayPbgra,
        int overlayW,
        int overlayH,
        double dpiScale,
        double cornerRadiusDip,
        double opacity,
        int blurStrength,
        double refractionStrength,
        AppTheme theme)
    {
        if (hwnd == IntPtr.Zero || paneRect.Width != overlayW || paneRect.Height != overlayH)
            return false;

        if (!PrepareRenderState(surface, paneRect, dpiScale, cornerRadiusDip, blurStrength, refractionStrength,
                out var state))
            return false;

        if (!surface.EnsureDragSurface(overlayW, overlayH))
            return false;

        fixed (byte* pOver = overlayPbgra)
        {
            SynthesizePixels((byte*)surface.DragBits, pOver, in state, opacity, theme);
        }

        var dstPt = new POINT { X = paneRect.Left, Y = paneRect.Top };
        var size = new SIZE { cx = overlayW, cy = overlayH };
        var srcPt = new POINT { X = 0, Y = 0 };
        var blend = new BLENDFUNCTION
        {
            BlendOp = 0,
            BlendFlags = 0,
            SourceConstantAlpha = 255,
            AlphaFormat = 1,
        };

        return UpdateLayeredWindow(hwnd, IntPtr.Zero, ref dstPt, ref size, surface.DragMemDc, ref srcPt, 0, ref blend, 2);
    }

    private readonly struct RenderState
    {
        public readonly byte[] SharpFull;
        public readonly byte[]? BlurredHalf;
        public readonly int FullW, FullH, HalfW, HalfH;
        public readonly int OriginX, OriginY;
        public readonly int OutW, OutH;
        public readonly PaneGlassSurface.PixelGeom[] Geom;
        public readonly bool UseBlur;

        public RenderState(byte[] sharpFull, byte[]? blurredHalf, int fullW, int fullH, int halfW, int halfH,
            int originX, int originY, int outW, int outH, PaneGlassSurface.PixelGeom[] geom, bool useBlur)
        {
            SharpFull = sharpFull;
            BlurredHalf = blurredHalf;
            FullW = fullW;
            FullH = fullH;
            HalfW = halfW;
            HalfH = halfH;
            OriginX = originX;
            OriginY = originY;
            OutW = outW;
            OutH = outH;
            Geom = geom;
            UseBlur = useBlur;
        }
    }

    private bool PrepareRenderState(
        PaneGlassSurface surface,
        Rect32 paneRect,
        double dpiScale,
        double cornerRadiusDip,
        int blurStrength,
        double refractionStrength,
        out RenderState state)
    {
        state = default;
        int outW = paneRect.Width, outH = paneRect.Height;
        if (outW <= 4 || outH <= 4) return false;

        byte[] sharpFull;
        byte[]? blurredHalf;
        int sLeft, sTop, fullW, fullH, halfW, halfH;
        bool useBlur = blurStrength > 0;

        lock (_gate)
        {
            EnsureWallpaperLocked(paneRect, blurStrength);
            if (_sharpFull == null) return false;
            sharpFull = _sharpFull;
            blurredHalf = useBlur ? _blurredHalf : null;
            sLeft = _screenLeft;
            sTop = _screenTop;
            fullW = _screenW;
            fullH = _screenH;
            halfW = _halfW;
            halfH = _halfH;
        }

        double radPx = Math.Clamp(cornerRadiusDip * dpiScale, 6.0, Math.Min(outW, outH) * 0.45);
        double refractMax = Math.Clamp(refractionStrength, 0.0, 1.0) * (16.0 * dpiScale);

        if (surface.Geom == null
            || surface.CachedW != outW
            || surface.CachedH != outH
            || Math.Abs(surface.CachedRadius - radPx) > 0.01
            || Math.Abs(surface.CachedRefraction - refractMax) > 0.01)
        {
            surface.EnsureBitmap(outW, outH);
            BuildGeometryCache(surface, outW, outH, radPx, dpiScale, refractMax);
        }

        state = new RenderState(
            sharpFull, blurredHalf, fullW, fullH, halfW, halfH,
            paneRect.Left - sLeft, paneRect.Top - sTop,
            outW, outH, surface.Geom!, useBlur && blurredHalf != null);
        return true;
    }

    private static unsafe void SynthesizePixels(
        byte* pDstBase,
        byte* pOverlayBase,
        in RenderState st,
        double opacity,
        AppTheme theme)
    {
        double tintR, tintG, tintB;
        double tintAlpha = Math.Clamp(opacity, 0.05, 0.88);
        if (theme == AppTheme.LightGlass)
        {
            tintR = 248; tintG = 250; tintB = 254;
        }
        else if (theme == AppTheme.DarkGlass)
        {
            tintR = 18; tintG = 20; tintB = 26;
        }
        else
        {
            tintR = 242; tintG = 247; tintB = 255;
            tintAlpha *= 0.55;
        }

        float invTint = (float)(1.0 - tintAlpha);
        float addR = (float)(tintR * tintAlpha);
        float addG = (float)(tintG * tintAlpha);
        float addB = (float)(tintB * tintAlpha);

        int outW = st.OutW, outH = st.OutH;
        int fullW = st.FullW, fullH = st.FullH;
        int halfW = st.HalfW, halfH = st.HalfH;
        int originX = st.OriginX, originY = st.OriginY;
        int maxFx = fullW - 1, maxFy = fullH - 1;
        bool useBlur = st.UseBlur;
        bool hasOverlay = pOverlayBase != null;

        var geom = st.Geom;
        var sharpFull = st.SharpFull;
        var blurredHalf = st.BlurredHalf;

        Parallel.For(0, outH, y =>
        {
            int rowBase = y * outW;
            int rowByteOff = rowBase << 2;
            int wy = originY + y;
            int wyClamped = wy < 0 ? 0 : (wy > maxFy ? maxFy : wy);
            int fullRowBase = wyClamped * fullW;

            fixed (PaneGlassSurface.PixelGeom* pGeom = geom)
            fixed (byte* pSharp = sharpFull)
            fixed (byte* pBlur = blurredHalf)
            {
                byte* dstRow = pDstBase + rowByteOff;
                byte* ovRow = hasOverlay ? pOverlayBase + rowByteOff : null;
                PaneGlassSurface.PixelGeom* gRow = pGeom + rowBase;

                for (int x = 0; x < outW; x++)
                {
                    PaneGlassSurface.PixelGeom* g = gRow + x;
                    byte* dPx = dstRow + (x << 2);

                    if (g->Coverage == 0)
                    {
                        if (hasOverlay)
                        {
                            byte* oPx = ovRow + (x << 2);
                            *(uint*)dPx = *(uint*)oPx;
                        }
                        else
                        {
                            *(uint*)dPx = 0u;
                        }
                        continue;
                    }

                    byte* oPtr = null;
                    uint oa = 0;
                    if (hasOverlay)
                    {
                        oPtr = ovRow + (x << 2);
                        oa = oPtr[3];
                        if (oa == 255)
                        {
                            *(uint*)dPx = *(uint*)oPtr;
                            continue;
                        }
                    }

                    float r, gr, b;
                    int wx = originX + x;

                    if (g->IsBevel == 0)
                    {
                        if (!useBlur)
                        {
                            int wxc = wx < 0 ? 0 : (wx > maxFx ? maxFx : wx);
                            byte* sPx = pSharp + ((fullRowBase + wxc) << 2);
                            b = sPx[0];
                            gr = sPx[1];
                            r = sPx[2];
                        }
                        else
                        {
                            SampleBilinearPtr(pBlur, halfW, halfH, wx * 0.5, wy * 0.5, out b, out gr, out r);
                        }
                    }
                    else
                    {
                        double sx = wx + g->OffsetX;
                        double sy = wy + g->OffsetY;

                        if (!useBlur)
                        {
                            SampleBilinearPtr(pSharp, fullW, fullH, sx + g->ChromX, sy + g->ChromY, out _, out _, out r);
                            SampleBilinearPtr(pSharp, fullW, fullH, sx, sy, out _, out gr, out _);
                            SampleBilinearPtr(pSharp, fullW, fullH, sx - g->ChromX, sy - g->ChromY, out b, out _, out _);
                        }
                        else
                        {
                            SampleBilinearPtr(pBlur, halfW, halfH, (sx + g->ChromX) * 0.5, (sy + g->ChromY) * 0.5, out _, out _, out float brR);
                            SampleBilinearPtr(pBlur, halfW, halfH, sx * 0.5, sy * 0.5, out _, out float brG, out _);
                            SampleBilinearPtr(pBlur, halfW, halfH, (sx - g->ChromX) * 0.5, (sy - g->ChromY) * 0.5, out float brB, out _, out _);

                            if (g->SharpMix > 0.02f)
                            {
                                SampleBilinearPtr(pSharp, fullW, fullH, sx + g->ChromX, sy + g->ChromY, out _, out _, out float shR);
                                SampleBilinearPtr(pSharp, fullW, fullH, sx, sy, out _, out float shG, out _);
                                SampleBilinearPtr(pSharp, fullW, fullH, sx - g->ChromX, sy - g->ChromY, out float shB, out _, out _);
                                r = brR + (shR - brR) * g->SharpMix;
                                gr = brG + (shG - brG) * g->SharpMix;
                                b = brB + (shB - brB) * g->SharpMix;
                            }
                            else
                            {
                                r = brR; gr = brG; b = brB;
                            }
                        }
                    }

                    r = (r * invTint + addR) * g->Shade + g->Highlight;
                    gr = (gr * invTint + addG) * g->Shade + g->Highlight;
                    b = (b * invTint + addB) * g->Shade + g->Highlight;

                    if (r > 255f) r = 255f; else if (r < 0f) r = 0f;
                    if (gr > 255f) gr = 255f; else if (gr < 0f) gr = 0f;
                    if (b > 255f) b = 255f; else if (b < 0f) b = 0f;

                    byte gb, gg, grb, ga;
                    if (g->Coverage == 255)
                    {
                        gb = (byte)b;
                        gg = (byte)gr;
                        grb = (byte)r;
                        ga = 255;
                    }
                    else
                    {
                        float cov = g->Coverage * (1f / 255f);
                        gb = (byte)(b * cov);
                        gg = (byte)(gr * cov);
                        grb = (byte)(r * cov);
                        ga = g->Coverage;
                    }

                    if (oa == 0)
                    {
                        dPx[0] = gb;
                        dPx[1] = gg;
                        dPx[2] = grb;
                        dPx[3] = ga;
                    }
                    else
                    {
                        uint inv = 255u - oa;
                        dPx[0] = (byte)(oPtr[0] + ((gb * inv + 127u) / 255u));
                        dPx[1] = (byte)(oPtr[1] + ((gg * inv + 127u) / 255u));
                        dPx[2] = (byte)(oPtr[2] + ((grb * inv + 127u) / 255u));
                        dPx[3] = (byte)(oa + ((ga * inv + 127u) / 255u));
                    }
                }
            }
        });
    }

    private static unsafe void SampleBilinearPtr(byte* buf, int w, int h, double x, double y, out float b, out float g, out float r)
    {
        if (x < 0) x = 0; else if (x > w - 1.001) x = w - 1.001;
        if (y < 0) y = 0; else if (y > h - 1.001) y = h - 1.001;
        int x0 = (int)x, y0 = (int)y;
        int x1 = x0 + 1 < w ? x0 + 1 : x0;
        int y1 = y0 + 1 < h ? y0 + 1 : y0;
        float fx = (float)(x - x0), fy = (float)(y - y0);
        float w00 = (1f - fx) * (1f - fy), w10 = fx * (1f - fy), w01 = (1f - fx) * fy, w11 = fx * fy;

        byte* p00 = buf + ((y0 * w + x0) << 2);
        byte* p10 = buf + ((y0 * w + x1) << 2);
        byte* p01 = buf + ((y1 * w + x0) << 2);
        byte* p11 = buf + ((y1 * w + x1) << 2);

        b = p00[0] * w00 + p10[0] * w10 + p01[0] * w01 + p11[0] * w11;
        g = p00[1] * w00 + p10[1] * w10 + p01[1] * w01 + p11[1] * w11;
        r = p00[2] * w00 + p10[2] * w10 + p01[2] * w01 + p11[2] * w11;
    }

    private static void BuildGeometryCache(
        PaneGlassSurface surface, int outW, int outH, double radPx, double dpiScale, double refractMax)
    {
        var geom = new PaneGlassSurface.PixelGeom[outW * outH];
        double bevelPx = Math.Clamp(18.0 * dpiScale, 10.0, radPx * 1.35);
        double chromatic = refractMax * 0.16;
        double halfW = outW * 0.5;
        double halfH = outH * 0.5;
        double boxHalfW = halfW - radPx;
        double boxHalfH = halfH - radPx;

        Parallel.For(0, outH, y =>
        {
            double cy = (y + 0.5) - halfH;
            double qy = Math.Abs(cy) - boxHalfH;
            int rowBase = y * outW;

            for (int x = 0; x < outW; x++)
            {
                double cx = (x + 0.5) - halfW;
                double qx = Math.Abs(cx) - boxHalfW;

                double ox = Math.Max(qx, 0.0);
                double oy = Math.Max(qy, 0.0);
                double outLen = Math.Sqrt(ox * ox + oy * oy);
                double sdf = outLen + Math.Min(Math.Max(qx, qy), 0.0) - radPx;

                if (sdf > 1.0) continue;

                double cov = sdf <= -0.5 ? 1.0 : Math.Clamp(0.5 - sdf, 0.0, 1.0);
                double edgeDist = Math.Max(0.0, -sdf);
                double dome = Math.Clamp(1.0 - ((x / (double)outW) * 0.6 + (y / (double)outH) * 0.6), 0.0, 1.0) * 0.07;

                ref var cell = ref geom[rowBase + x];
                cell.Coverage = (byte)Math.Round(cov * 255.0);
                cell.Shade = 1.0f;
                cell.Highlight = (float)(dome * 255.0);

                if (edgeDist < bevelPx && refractMax > 0.1)
                {
                    double nx, ny;
                    if (outLen > 1e-4)
                    {
                        nx = (ox / outLen) * (cx >= 0 ? 1.0 : -1.0);
                        ny = (oy / outLen) * (cy >= 0 ? 1.0 : -1.0);
                    }
                    else if (qx > qy)
                    {
                        nx = cx >= 0 ? 1.0 : -1.0;
                        ny = 0.0;
                    }
                    else
                    {
                        nx = 0.0;
                        ny = cy >= 0 ? 1.0 : -1.0;
                    }

                    double t = 1.0 - (edgeDist / bevelPx);
                    double curve = t * t * (3.0 - 2.0 * t);
                    double bend = curve * t * refractMax;

                    cell.IsBevel = 1;
                    cell.OffsetX = (float)(-nx * bend);
                    cell.OffsetY = (float)(-ny * bend);
                    cell.ChromX = (float)(-nx * chromatic);
                    cell.ChromY = (float)(-ny * chromatic);
                    cell.SharpMix = (float)(t * t * 0.65);

                    double lightDot = -(nx * 0.707 + ny * 0.707);
                    double fresnel = t * t * t;
                    double rimSpec = lightDot > 0
                        ? fresnel * (0.28 + 0.52 * lightDot)
                        : fresnel * (0.12 + 0.24 * (-lightDot));

                    cell.Highlight = (float)((rimSpec + dome) * 255.0);
                    cell.Shade = (float)(1.0 - Math.Sin(t * Math.PI) * 0.06);
                }
            }
        });

        surface.Geom = geom;
        surface.CachedRadius = radPx;
        surface.CachedRefraction = refractMax;
    }

    private void EnsureWallpaperLocked(Rect32 paneRect, int blurStrength)
    {
        int radius = Math.Clamp(blurStrength, 0, 28);

        if (_sharpFull == null)
        {
            if (!TryCaptureDesktopWallpaperLocked())
            {
                var wpPath = GetCurrentWallpaperPath();
                if (!string.IsNullOrEmpty(wpPath) && File.Exists(wpPath))
                    LoadWallpaperFromFileLocked(wpPath, paneRect);
            }
            _cachedBlurRadius = -1;
            _blurredHalf = null;
        }

        if (_sharpFull != null && radius > 0 && (_blurredHalf == null || _cachedBlurRadius != radius))
        {
            var half = DownsampleHalf(_sharpFull, _screenW, _screenH, out _halfW, out _halfH);
            _blurredHalf = FastBoxBlur(half, _halfW, _halfH, radius);
            _cachedBlurRadius = radius;
        }
    }

    private static byte[] DownsampleHalf(byte[] full, int w, int h, out int hw, out int hh)
    {
        hw = Math.Max(16, w / 2);
        hh = Math.Max(16, h / 2);
        int fullStride = w * 4;
        var half = new byte[hw * hh * 4];
        for (int y = 0; y < hh; y++)
        {
            int sy0 = Math.Min(y * 2, h - 1);
            int sy1 = Math.Min(sy0 + 1, h - 1);
            for (int x = 0; x < hw; x++)
            {
                int sx0 = Math.Min(x * 2, w - 1);
                int sx1 = Math.Min(sx0 + 1, w - 1);
                int i00 = sy0 * fullStride + sx0 * 4;
                int i10 = sy0 * fullStride + sx1 * 4;
                int i01 = sy1 * fullStride + sx0 * 4;
                int i11 = sy1 * fullStride + sx1 * 4;
                int o = (y * hw + x) * 4;
                half[o + 0] = (byte)((full[i00 + 0] + full[i10 + 0] + full[i01 + 0] + full[i11 + 0]) >> 2);
                half[o + 1] = (byte)((full[i00 + 1] + full[i10 + 1] + full[i01 + 1] + full[i11 + 1]) >> 2);
                half[o + 2] = (byte)((full[i00 + 2] + full[i10 + 2] + full[i01 + 2] + full[i11 + 2]) >> 2);
                half[o + 3] = 255;
            }
        }
        return half;
    }

    private bool TryCaptureDesktopWallpaperLocked()
    {
        try
        {
            IntPtr liveChild = FindLiveWallpaperChild(out _);
            IntPtr target = liveChild != IntPtr.Zero ? liveChild : FindWallpaperWindow();
            if (target == IntPtr.Zero) return false;
            if (!GetWindowRect(target, out var wr) || wr.Width <= 0 || wr.Height <= 0) return false;

            int w = wr.Width, h = wr.Height;
            if (!EnsureCaptureSurfaceLocked(w, h)) return false;

            const uint PW_RENDERFULLCONTENT = 2;
            if (!PrintWindow(target, _capMemDc, PW_RENDERFULLCONTENT))
                return false;

            int fullStride = w * 4;
            var fullPixels = new byte[fullStride * h];
            Marshal.Copy(_capBits, fullPixels, 0, fullPixels.Length);

            bool hasColor = false;
            int stepY = Math.Max(1, h / 16);
            int stepX = Math.Max(1, w / 16);
            for (int y = stepY / 2; y < h && !hasColor; y += stepY)
            {
                for (int x = stepX / 2; x < w; x += stepX)
                {
                    int i = y * fullStride + x * 4;
                    if (fullPixels[i] != 0 || fullPixels[i + 1] != 0 || fullPixels[i + 2] != 0)
                    {
                        hasColor = true;
                        break;
                    }
                }
            }
            if (!hasColor) return false;

            _screenLeft = wr.Left;
            _screenTop = wr.Top;
            _screenW = w;
            _screenH = h;
            _sharpFull = fullPixels;
            Log.Info($"Captured 1:1 desktop wallpaper via PrintWindow: {w}x{h} at ({wr.Left},{wr.Top})");
            return true;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "PrintWindow wallpaper capture failed");
            return false;
        }
    }

    /// <summary>
    /// Finds a visible live wallpaper child window (e.g. Lively Wallpaper WebView2/mpv or Wallpaper Engine)
    /// embedded inside the background WorkerW or Progman (excluding SHELLDLL_DefView and WorkerW itself).
    /// </summary>
    private static IntPtr FindLiveWallpaperChild(out string className)
    {
        className = string.Empty;
        IntPtr worker = FindWallpaperWindow();
        if (worker == IntPtr.Zero) return IntPtr.Zero;

        IntPtr found = IntPtr.Zero;
        string foundClass = string.Empty;

        IntPtr child = FindWindowEx(worker, IntPtr.Zero, null, null);
        while (child != IntPtr.Zero)
        {
            if (IsWindowVisible(child))
            {
                string cls = ClassOf(child);
                if (!string.Equals(cls, "SHELLDLL_DefView", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(cls, "WorkerW", StringComparison.OrdinalIgnoreCase)
                    && GetWindowRect(child, out var r) && r.Width >= 200 && r.Height >= 200)
                {
                    found = child;
                    foundClass = cls;
                    break;
                }
            }
            child = FindWindowEx(worker, child, null, null);
        }

        // Also check direct children of Progman on Windows 11 24H2+ where Lively attaches directly under Progman.
        if (found == IntPtr.Zero)
        {
            IntPtr progman = FindWindow("Progman", null);
            if (progman != IntPtr.Zero && progman != worker)
            {
                child = FindWindowEx(progman, IntPtr.Zero, null, null);
                while (child != IntPtr.Zero)
                {
                    if (IsWindowVisible(child))
                    {
                        string cls = ClassOf(child);
                        if (!string.Equals(cls, "SHELLDLL_DefView", StringComparison.OrdinalIgnoreCase)
                            && !string.Equals(cls, "WorkerW", StringComparison.OrdinalIgnoreCase)
                            && GetWindowRect(child, out var r) && r.Width >= 200 && r.Height >= 200)
                        {
                            found = child;
                            foundClass = cls;
                            break;
                        }
                    }
                    child = FindWindowEx(progman, child, null, null);
                }
            }
        }

        className = foundClass;
        return found;
    }

    private static IntPtr FindWallpaperWindow()
    {
        IntPtr progman = FindWindow("Progman", null);
        if (progman == IntPtr.Zero) return IntPtr.Zero;

        IntPtr childWorker = IntPtr.Zero;
        while ((childWorker = FindWindowEx(progman, childWorker, "WorkerW", null)) != IntPtr.Zero)
        {
            if (FindWindowEx(childWorker, IntPtr.Zero, "SHELLDLL_DefView", null) == IntPtr.Zero)
                return childWorker;
        }

        IntPtr wallpaperWorker = IntPtr.Zero;
        EnumWindows((hwnd, _) =>
        {
            if (ClassOf(hwnd) == "WorkerW" && FindWindowEx(hwnd, IntPtr.Zero, "SHELLDLL_DefView", null) != IntPtr.Zero)
            {
                var next = FindWindowEx(IntPtr.Zero, hwnd, "WorkerW", null);
                if (next != IntPtr.Zero)
                {
                    wallpaperWorker = next;
                    return false;
                }
            }
            return true;
        }, IntPtr.Zero);

        return wallpaperWorker != IntPtr.Zero ? wallpaperWorker : progman;
    }

    private void LoadWallpaperFromFileLocked(string path, Rect32 paneRect)
    {
        try
        {
            var r = paneRect.ToRECT();
            var mon = MonitorFromRect(ref r, MONITOR_DEFAULTTONEAREST);
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (!GetMonitorInfo(mon, ref mi)) return;

            _screenLeft = mi.rcMonitor.Left;
            _screenTop = mi.rcMonitor.Top;
            _screenW = Math.Max(16, mi.rcMonitor.Width);
            _screenH = Math.Max(16, mi.rcMonitor.Height);

            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var decoder = BitmapDecoder.Create(fs, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var frame = decoder.Frames[0];

            ReadWallpaperStyle(out string style, out bool tile, out System.Windows.Media.Color bgColor);

            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                dc.DrawRectangle(new SolidColorBrush(bgColor), null, new Rect(0, 0, _screenW, _screenH));

                if (tile)
                {
                    int iw = Math.Max(1, frame.PixelWidth);
                    int ih = Math.Max(1, frame.PixelHeight);
                    for (int y = 0; y < _screenH; y += ih)
                        for (int x = 0; x < _screenW; x += iw)
                            dc.DrawImage(frame, new Rect(x, y, iw, ih));
                }
                else
                {
                    var drawRect = ComputeWallpaperDrawRect(frame.PixelWidth, frame.PixelHeight, _screenW, _screenH, style);
                    dc.DrawImage(frame, drawRect);
                }
            }
            var rtb = new RenderTargetBitmap(_screenW, _screenH, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(dv);

            int stride = _screenW * 4;
            var pixels = new byte[stride * _screenH];
            rtb.CopyPixels(pixels, stride, 0);
            _sharpFull = pixels;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "Wallpaper load failed");
            _sharpFull = null;
        }
    }

    public static Rect ComputeWallpaperDrawRect(int imgW, int imgH, int screenW, int screenH, string wallpaperStyle)
    {
        if (imgW <= 0 || imgH <= 0 || screenW <= 0 || screenH <= 0)
            return new Rect(0, 0, screenW, screenH);

        switch (wallpaperStyle)
        {
            case "2": // Stretch
                return new Rect(0, 0, screenW, screenH);
            case "0": // Center
                return new Rect((screenW - imgW) * 0.5, (screenH - imgH) * 0.5, imgW, imgH);
            case "6": // Fit
            {
                double scale = Math.Min(screenW / (double)imgW, screenH / (double)imgH);
                double drawW = imgW * scale;
                double drawH = imgH * scale;
                return new Rect((screenW - drawW) * 0.5, (screenH - drawH) * 0.5, drawW, drawH);
            }
            default: // "10" Fill, "22" Span, or unknown
            {
                double scale = Math.Max(screenW / (double)imgW, screenH / (double)imgH);
                double drawW = imgW * scale;
                double drawH = imgH * scale;
                return new Rect((screenW - drawW) * 0.5, (screenH - drawH) * 0.5, drawW, drawH);
            }
        }
    }

    private static void ReadWallpaperStyle(out string style, out bool tile, out System.Windows.Media.Color bgColor)
    {
        style = "10";
        tile = false;
        bgColor = Colors.Black;
        try
        {
            using var desktopKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Control Panel\Desktop");
            style = desktopKey?.GetValue("WallpaperStyle")?.ToString() ?? "10";
            tile = string.Equals(desktopKey?.GetValue("TileWallpaper")?.ToString(), "1", StringComparison.Ordinal);

            using var colorKey = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Control Panel\Colors");
            var bgStr = colorKey?.GetValue("Background")?.ToString();
            if (!string.IsNullOrWhiteSpace(bgStr))
            {
                var parts = bgStr.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length >= 3
                    && byte.TryParse(parts[0], out byte r)
                    && byte.TryParse(parts[1], out byte g)
                    && byte.TryParse(parts[2], out byte b))
                {
                    bgColor = System.Windows.Media.Color.FromRgb(r, g, b);
                }
            }
        }
        catch { }
    }

    private static byte[] FastBoxBlur(byte[] src, int w, int h, int radius)
    {
        var a = (byte[])src.Clone();
        var b = new byte[src.Length];
        int r = Math.Max(1, radius / 2);

        for (int pass = 0; pass < 3; pass++)
        {
            BoxBlurHRoi(a, b, w, 0, 0, w - 1, h - 1, r);
            BoxBlurVRoi(b, a, w, 0, 0, w - 1, h - 1, r);
        }
        return a;
    }

    private static void BoxBlurHRoi(byte[] src, byte[] dst, int strideW, int x0, int y0, int x1, int y1, int r)
    {
        double inv = 1.0 / (r + r + 1);
        for (int y = y0; y <= y1; y++)
        {
            int row = y * strideW;
            int sb = 0, sg = 0, sr = 0;
            for (int dx = -r; dx <= r; dx++)
            {
                int idx = (row + Math.Clamp(x0 + dx, x0, x1)) * 4;
                sb += src[idx]; sg += src[idx + 1]; sr += src[idx + 2];
            }
            for (int x = x0; x <= x1; x++)
            {
                int outIdx = (row + x) * 4;
                dst[outIdx] = (byte)(sb * inv);
                dst[outIdx + 1] = (byte)(sg * inv);
                dst[outIdx + 2] = (byte)(sr * inv);
                dst[outIdx + 3] = 255;

                int addIdx = (row + Math.Min(x + r + 1, x1)) * 4;
                int subIdx = (row + Math.Max(x - r, x0)) * 4;
                sb += src[addIdx] - src[subIdx];
                sg += src[addIdx + 1] - src[subIdx + 1];
                sr += src[addIdx + 2] - src[subIdx + 2];
            }
        }
    }

    private static void BoxBlurVRoi(byte[] src, byte[] dst, int strideW, int x0, int y0, int x1, int y1, int r)
    {
        double inv = 1.0 / (r + r + 1);
        for (int x = x0; x <= x1; x++)
        {
            int sb = 0, sg = 0, sr = 0;
            for (int dy = -r; dy <= r; dy++)
            {
                int idx = (Math.Clamp(y0 + dy, y0, y1) * strideW + x) * 4;
                sb += src[idx]; sg += src[idx + 1]; sr += src[idx + 2];
            }
            for (int y = y0; y <= y1; y++)
            {
                int outIdx = (y * strideW + x) * 4;
                dst[outIdx] = (byte)(sb * inv);
                dst[outIdx + 1] = (byte)(sg * inv);
                dst[outIdx + 2] = (byte)(sr * inv);
                dst[outIdx + 3] = 255;

                int addIdx = (Math.Min(y + r + 1, y1) * strideW + x) * 4;
                int subIdx = (Math.Max(y - r, y0) * strideW + x) * 4;
                sb += src[addIdx] - src[subIdx];
                sg += src[addIdx + 1] - src[subIdx + 1];
                sr += src[addIdx + 2] - src[subIdx + 2];
            }
        }
    }

    private static string? GetCurrentWallpaperPath()
    {
        var transcoded = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            @"Microsoft\Windows\Themes\TranscodedWallpaper");
        if (File.Exists(transcoded)) return transcoded;

        var buf = new char[260];
        if (SystemParametersInfo(0x0073, (uint)buf.Length, buf, 0))
        {
            var p = new string(buf).TrimEnd('\0');
            if (File.Exists(p)) return p;
        }
        return null;
    }

    public void Dispose()
    {
        lock (_gate) ReleaseCaptureSurfaceLocked();
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth, biHeight;
        public ushort biPlanes, biBitCount;
        public uint biCompression, biSizeImage;
        public int biXPelsPerMeter, biYPelsPerMeter;
        public uint biClrUsed, biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE { public int cx, cy; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BLENDFUNCTION
    {
        public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat;
    }

    [DllImport("user32.dll")] internal static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll")] internal static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
    [DllImport("gdi32.dll")] internal static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll")] internal static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);
    [DllImport("gdi32.dll")] internal static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint nFlags);
    [DllImport("user32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize, IntPtr hdcSrc, ref POINT pptSrc, uint crKey, ref BLENDFUNCTION pblend, uint dwFlags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, [Out] char[] pvParam, uint fWinIni);
}
