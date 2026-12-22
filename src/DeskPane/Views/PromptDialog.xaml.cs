using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using static DeskPane.Interop.NativeMethods;

namespace DeskPane.Views;

/// <summary>Small dark dialog used for text input and confirmations, anchored over the active pane.</summary>
public partial class PromptDialog : Window
{
    private Func<string, string?>? _validate;

    private PromptDialog()
    {
        InitializeComponent();
    }

    /// <summary>Asks for a line of text. Returns null when cancelled.</summary>
    public static string? Ask(string title, string? message, string initial, int selectLength = -1,
        Func<string, string?>? validate = null, Window? anchor = null)
    {
        var dlg = new PromptDialog { _validate = validate };
        dlg.TitleText.Text = title;
        dlg.SetMessage(message);
        dlg.Input.Text = initial;
        dlg.PositionOver(anchor);
        dlg.Loaded += (_, _) =>
        {
            dlg.PositionOver(anchor);
            dlg.Activate();
            dlg.Input.Focus();
            if (selectLength >= 0 && selectLength <= initial.Length) dlg.Input.Select(0, selectLength);
            else dlg.Input.SelectAll();
        };
        return dlg.ShowDialog() == true ? dlg.Input.Text.Trim() : null;
    }

    /// <summary>Yes/No confirmation.</summary>
    public static bool Confirm(string title, string message, string okText = "확인", Window? anchor = null)
    {
        var dlg = new PromptDialog();
        dlg.TitleText.Text = title;
        dlg.SetMessage(message);
        dlg.Input.Visibility = Visibility.Collapsed;
        dlg.OkButton.Content = okText;
        dlg.PositionOver(anchor);
        dlg.Loaded += (_, _) =>
        {
            dlg.PositionOver(anchor);
            dlg.Activate();
            dlg.OkButton.Focus();
        };
        return dlg.ShowDialog() == true;
    }

    /// <summary>Centers this dialog over <paramref name="anchor"/> (or the cursor if null), clamped to the monitor work area.</summary>
    private void PositionOver(Window? anchor)
    {
        int cx, cy;
        RECT work;

        IntPtr anchorHwnd = anchor != null ? new WindowInteropHelper(anchor).Handle : IntPtr.Zero;
        if (anchorHwnd != IntPtr.Zero && GetWindowRect(anchorHwnd, out var ar))
        {
            cx = ar.Left + ar.Width / 2;
            cy = ar.Top + ar.Height / 2;
            work = GetWorkArea(ar);
        }
        else
        {
            GetCursorPos(out var pt);
            cx = pt.X;
            cy = pt.Y;
            var mon = MonitorFromPoint(pt, MONITOR_DEFAULTTONEAREST);
            var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            GetMonitorInfo(mon, ref mi);
            work = mi.rcWork;
        }

        double scale = 1.0;
        var monAtPt = MonitorFromPoint(new POINT { X = cx, Y = cy }, MONITOR_DEFAULTTONEAREST);
        if (GetDpiForMonitor(monAtPt, 0, out var dpiX, out _) == 0 && dpiX > 0)
            scale = dpiX / 96.0;

        double wDip = ActualWidth > 0 ? ActualWidth : Width;
        double hDip = ActualHeight > 0 ? ActualHeight : 190;
        int wPx = (int)Math.Round(wDip * scale);
        int hPx = (int)Math.Round(hDip * scale);
        int pad = (int)Math.Round(12 * scale);

        int xPx = Math.Clamp(cx - wPx / 2, work.Left + pad, Math.Max(work.Left + pad, work.Right - wPx - pad));
        int yPx = Math.Clamp(cy - hPx / 2, work.Top + pad, Math.Max(work.Top + pad, work.Bottom - hPx - pad));

        Left = xPx / scale;
        Top = yPx / scale;
    }

    private void SetMessage(string? message)
    {
        MessageText.Text = message ?? string.Empty;
        MessageText.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
    }

    private void OkButton_Click(object sender, RoutedEventArgs e)
    {
        if (Input.Visibility == Visibility.Visible && _validate != null)
        {
            var error = _validate(Input.Text.Trim());
            if (error != null)
            {
                ErrorText.Text = error;
                ErrorText.Visibility = Visibility.Visible;
                return;
            }
        }
        DialogResult = true;
    }

    private void Input_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e) =>
        ErrorText.Visibility = Visibility.Collapsed;

    private void Border_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }
}
