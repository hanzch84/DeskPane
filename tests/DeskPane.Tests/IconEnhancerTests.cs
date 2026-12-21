using DeskPane.Interop;
using Xunit;

namespace DeskPane.Tests;

public class IconEnhancerTests
{
    [Fact]
    public void TryEnhanceSmallIcon_Upscales32x32To128x128Cleanly()
    {
        int w = 32, h = 32;
        var buf = new byte[w * h * 4];
        // Draw a solid blue 24x24 square in the center
        for (int y = 4; y < 28; y++)
        for (int x = 4; x < 28; x++)
        {
            int i = (y * w + x) * 4;
            buf[i + 0] = 240; // B
            buf[i + 1] = 120; // G
            buf[i + 2] = 30;  // R
            buf[i + 3] = 255; // A
        }

        bool ok = IconEnhancer.TryEnhanceSmallIcon(buf, w, h, 128, out var dst, out int ow, out int oh);
        Assert.True(ok);
        Assert.Equal(128, ow);
        Assert.Equal(128, oh);

        // Center pixel stays bright blue & opaque
        int center = (64 * 128 + 64) * 4;
        Assert.Equal(255, dst[center + 3]);
        Assert.True(dst[center + 0] > 200);

        // Corner remains transparent
        Assert.Equal(0, dst[3]);
    }

    [Fact]
    public void TryEnhanceSmallIcon_DetectsAndCropsBoxedTinyIconIn256Canvas()
    {
        int w = 256, h = 256;
        var buf = new byte[w * h * 4];
        // Tiny 48x48 icon sitting in top-left of a 256x256 canvas
        for (int y = 8; y < 56; y++)
        for (int x = 8; x < 56; x++)
        {
            int i = (y * w + x) * 4;
            buf[i + 2] = 220;
            buf[i + 3] = 255;
        }

        bool ok = IconEnhancer.TryEnhanceSmallIcon(buf, w, h, 128, out var dst, out int ow, out int oh);
        Assert.True(ok);
        Assert.Equal(128, ow);
        Assert.Equal(128, oh);

        // After cropping and upscaling, the center of the 128x128 output should now be filled red!
        int center = (64 * 128 + 64) * 4;
        Assert.Equal(255, dst[center + 3]);
        Assert.True(dst[center + 2] > 180);
    }

    [Fact]
    public void TryEnhanceSmallIcon_StripsHollowExplorerJumboFrameAndUpscalesCenterIcon()
    {
        int w = 256, h = 256;
        var buf = new byte[w * h * 4];

        // Draw Windows Explorer's inset 1px hollow gray frame at 12..243
        for (int i = 12; i <= 243; i++)
        {
            SetPx(buf, w, i, 12, 160, 160, 160, 200);
            SetPx(buf, w, i, 243, 160, 160, 160, 200);
            SetPx(buf, w, 12, i, 160, 160, 160, 200);
            SetPx(buf, w, 243, i, 160, 160, 160, 200);
        }

        // Draw a tiny 32x32 white/purple icon in the center (112..144) like Beam Eye Tracker
        for (int y = 112; y < 144; y++)
        for (int x = 112; x < 144; x++)
            SetPx(buf, w, x, y, 250, 240, 255, 255);

        bool ok = IconEnhancer.TryEnhanceSmallIcon(buf, w, h, 128, out var dst, out int ow, out int oh);
        Assert.True(ok);
        Assert.Equal(128, ow);
        Assert.Equal(128, oh);

        // The upscaled icon should fill most of the 128x128 canvas (pixel at 32,32 is now filled, not empty moat!)
        int inner = (32 * 128 + 32) * 4;
        Assert.Equal(255, dst[inner + 3]);
        // Outer corner remains clean transparent (hollow gray frame completely stripped!)
        Assert.Equal(0, dst[3]);
    }

    private static void SetPx(byte[] buf, int w, int x, int y, byte b, byte g, byte r, byte a)
    {
        int i = (y * w + x) * 4;
        buf[i] = b; buf[i + 1] = g; buf[i + 2] = r; buf[i + 3] = a;
    }

    [Fact]
    public void TryEnhanceSmallIcon_LeavesFullRes256IconUntouched()
    {
        int w = 256, h = 256;
        var buf = new byte[w * h * 4];
        for (int y = 20; y < 236; y++)
        for (int x = 20; x < 236; x++)
        {
            int i = (y * w + x) * 4;
            buf[i + 1] = 200;
            buf[i + 3] = 255;
        }

        bool ok = IconEnhancer.TryEnhanceSmallIcon(buf, w, h, 128, out _, out _, out _);
        Assert.False(ok);
    }
}
