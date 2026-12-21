using System;
using System.Runtime.InteropServices;

namespace DeskPane.Interop;

/// <summary>
/// Manages DWM backdrop blur and corner preference without 1-bit Win32 regions
/// so WPF layered transparency keeps smooth, anti-aliased rounded corners.
/// </summary>
internal static class Composition
{
    private const int WCA_ACCENT_POLICY = 19;
    private const int ACCENT_DISABLED = 0;
    private const int ACCENT_ENABLE_ACRYLICBLURBEHIND = 4;

    [StructLayout(LayoutKind.Sequential)]
    private struct AccentPolicy
    {
        public int AccentState;
        public int AccentFlags;
        public uint GradientColor;
        public int AnimationId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WindowCompositionAttributeData
    {
        public int Attribute;
        public IntPtr Data;
        public int SizeOfData;
    }

    [DllImport("user32.dll")]
    private static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WindowCompositionAttributeData data);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWCP_DONOTROUND = 1;
    private const int DWMWCP_ROUND = 2;

    /// <summary>
    /// When Acrylic blur is enabled, DWM's hardware anti-aliased 8px round clip is used.
    /// When disabled (macOS Liquid Glass mode), DWM rounding is turned off so WPF renders
    /// crisp, fully anti-aliased transparent corners at any radius (e.g. 20px).
    /// </summary>
    public static void SetBlur(IntPtr hwnd, bool enabled)
    {
        if (hwnd == IntPtr.Zero) return;

        if (Environment.OSVersion.Version.Build >= 22000)
        {
            int pref = enabled ? DWMWCP_ROUND : DWMWCP_DONOTROUND;
            try { DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref pref, sizeof(int)); }
            catch (DllNotFoundException) { }
        }

        // Reset any previous Win32 clip region so anti-aliased transparency works cleanly.
        NativeMethods.SetWindowRgn(hwnd, IntPtr.Zero, true);

        var accent = new AccentPolicy
        {
            AccentState = enabled ? ACCENT_ENABLE_ACRYLICBLURBEHIND : ACCENT_DISABLED,
            AccentFlags = enabled ? 2 : 0,
            // Minimal alpha activates Acrylic blur without muddying our WPF glass gradient.
            GradientColor = enabled ? 0x01000000u : 0u,
        };
        int size = Marshal.SizeOf<AccentPolicy>();
        IntPtr ptr = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.StructureToPtr(accent, ptr, false);
            var data = new WindowCompositionAttributeData { Attribute = WCA_ACCENT_POLICY, Data = ptr, SizeOfData = size };
            SetWindowCompositionAttribute(hwnd, ref data);
        }
        catch (EntryPointNotFoundException)
        {
            // Not available on this OS; silently ignore.
        }
        finally
        {
            Marshal.FreeHGlobal(ptr);
        }
    }
}
