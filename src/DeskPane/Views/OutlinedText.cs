using System;
using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace DeskPane.Views;

/// <summary>
/// Lightweight vector-outlined text element with zero shader/DropShadowEffect overhead.
/// Draws a thin, rounded translucent halo behind crisp native WPF DrawText so labels stay
/// effortlessly readable over bright or busy glass backgrounds without looking heavy.
/// </summary>
public sealed class OutlinedText : FrameworkElement
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text), typeof(string), typeof(OutlinedText),
        new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ForegroundProperty = DependencyProperty.Register(
        nameof(Foreground), typeof(Brush), typeof(OutlinedText),
        new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty OutlineBrushProperty = DependencyProperty.Register(
        nameof(OutlineBrush), typeof(Brush), typeof(OutlinedText),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ShadowBrushProperty = DependencyProperty.Register(
        nameof(ShadowBrush), typeof(Brush), typeof(OutlinedText),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty OutlineThicknessProperty = DependencyProperty.Register(
        nameof(OutlineThickness), typeof(double), typeof(OutlinedText),
        new FrameworkPropertyMetadata(1.6, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FontFamilyProperty = DependencyProperty.Register(
        nameof(FontFamily), typeof(FontFamily), typeof(OutlinedText),
        new FrameworkPropertyMetadata(SystemFonts.MessageFontFamily, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FontSizeProperty = DependencyProperty.Register(
        nameof(FontSize), typeof(double), typeof(OutlinedText),
        new FrameworkPropertyMetadata(12.0, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty FontWeightProperty = DependencyProperty.Register(
        nameof(FontWeight), typeof(FontWeight), typeof(OutlinedText),
        new FrameworkPropertyMetadata(FontWeights.Normal, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TextAlignmentProperty = DependencyProperty.Register(
        nameof(TextAlignment), typeof(TextAlignment), typeof(OutlinedText),
        new FrameworkPropertyMetadata(TextAlignment.Left, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TextWrappingProperty = DependencyProperty.Register(
        nameof(TextWrapping), typeof(TextWrapping), typeof(OutlinedText),
        new FrameworkPropertyMetadata(TextWrapping.NoWrap, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty TextTrimmingProperty = DependencyProperty.Register(
        nameof(TextTrimming), typeof(TextTrimming), typeof(OutlinedText),
        new FrameworkPropertyMetadata(TextTrimming.CharacterEllipsis, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty LineHeightProperty = DependencyProperty.Register(
        nameof(LineHeight), typeof(double), typeof(OutlinedText),
        new FrameworkPropertyMetadata(double.NaN, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty MaxLinesProperty = DependencyProperty.Register(
        nameof(MaxLines), typeof(int), typeof(OutlinedText),
        new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));

    public string Text { get => (string)GetValue(TextProperty); set => SetValue(TextProperty, value); }
    public Brush Foreground { get => (Brush)GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }
    public Brush? OutlineBrush { get => (Brush?)GetValue(OutlineBrushProperty); set => SetValue(OutlineBrushProperty, value); }
    public Brush? ShadowBrush { get => (Brush?)GetValue(ShadowBrushProperty); set => SetValue(ShadowBrushProperty, value); }
    public double OutlineThickness { get => (double)GetValue(OutlineThicknessProperty); set => SetValue(OutlineThicknessProperty, value); }
    public FontFamily FontFamily { get => (FontFamily)GetValue(FontFamilyProperty); set => SetValue(FontFamilyProperty, value); }
    public double FontSize { get => (double)GetValue(FontSizeProperty); set => SetValue(FontSizeProperty, value); }
    public FontWeight FontWeight { get => (FontWeight)GetValue(FontWeightProperty); set => SetValue(FontWeightProperty, value); }
    public TextAlignment TextAlignment { get => (TextAlignment)GetValue(TextAlignmentProperty); set => SetValue(TextAlignmentProperty, value); }
    public TextWrapping TextWrapping { get => (TextWrapping)GetValue(TextWrappingProperty); set => SetValue(TextWrappingProperty, value); }
    public TextTrimming TextTrimming { get => (TextTrimming)GetValue(TextTrimmingProperty); set => SetValue(TextTrimmingProperty, value); }
    public double LineHeight { get => (double)GetValue(LineHeightProperty); set => SetValue(LineHeightProperty, value); }
    public int MaxLines { get => (int)GetValue(MaxLinesProperty); set => SetValue(MaxLinesProperty, value); }

    private FormattedText CreateFormattedText(double maxWidth, double maxHeight)
    {
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        if (dpi <= 0) dpi = 1.0;

        var typeface = new Typeface(FontFamily, FontStyles.Normal, FontWeight, FontStretches.Normal);
        var ft = new FormattedText(
            Text ?? string.Empty,
            CultureInfo.CurrentUICulture,
            FlowDirection,
            typeface,
            Math.Max(1.0, FontSize),
            Foreground ?? Brushes.White,
            null,
            TextFormattingMode.Display,
            dpi)
        {
            TextAlignment = TextAlignment,
            Trimming = TextTrimming,
        };

        if (!double.IsNaN(LineHeight) && LineHeight > 0)
            ft.LineHeight = LineHeight;

        if (!double.IsInfinity(maxWidth) && maxWidth > 0)
            ft.MaxTextWidth = maxWidth;

        if (TextWrapping == TextWrapping.NoWrap)
        {
            ft.MaxLineCount = 1;
        }
        else if (MaxLines > 0)
        {
            ft.MaxLineCount = MaxLines;
        }

        if (!double.IsInfinity(maxHeight) && maxHeight > 0)
            ft.MaxTextHeight = maxHeight;

        return ft;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (string.IsNullOrEmpty(Text))
            return new Size(0, !double.IsNaN(LineHeight) && LineHeight > 0 ? LineHeight : FontSize);

        double maxW = double.IsInfinity(availableSize.Width) ? 0 : Math.Max(1, availableSize.Width);
        double maxH = double.IsInfinity(availableSize.Height) ? 0 : Math.Max(1, availableSize.Height);
        var ft = CreateFormattedText(maxW, maxH);

        double w = maxW > 0 && TextAlignment != TextAlignment.Left
            ? Math.Min(maxW, Math.Max(ft.WidthIncludingTrailingWhitespace, maxW))
            : Math.Ceiling(ft.WidthIncludingTrailingWhitespace);
        double h = Math.Ceiling(ft.Height);
        if (!double.IsInfinity(availableSize.Width)) w = Math.Min(w, availableSize.Width);
        if (!double.IsInfinity(availableSize.Height)) h = Math.Min(h, availableSize.Height);
        return new Size(w, h);
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (string.IsNullOrEmpty(Text)) return;

        double maxW = ActualWidth > 0 ? ActualWidth : double.PositiveInfinity;
        double maxH = ActualHeight > 0 ? ActualHeight : double.PositiveInfinity;
        var ft = CreateFormattedText(maxW, maxH);

        var origin = new Point(0, 0);
        double thickness = OutlineThickness;

        if (thickness > 0 && (OutlineBrush != null || ShadowBrush != null))
        {
            var geo = ft.BuildGeometry(origin);
            if (!geo.IsEmpty())
            {
                if (ShadowBrush != null)
                {
                    var shadowPen = new Pen(ShadowBrush, thickness + 0.5)
                    {
                        LineJoin = PenLineJoin.Round,
                        StartLineCap = PenLineCap.Round,
                        EndLineCap = PenLineCap.Round,
                    };
                    shadowPen.Freeze();
                    dc.PushTransform(new TranslateTransform(0, 0.8));
                    dc.DrawGeometry(null, shadowPen, geo);
                    dc.Pop();
                }

                if (OutlineBrush != null)
                {
                    var outlinePen = new Pen(OutlineBrush, thickness)
                    {
                        LineJoin = PenLineJoin.Round,
                        StartLineCap = PenLineCap.Round,
                        EndLineCap = PenLineCap.Round,
                    };
                    outlinePen.Freeze();
                    dc.DrawGeometry(null, outlinePen, geo);
                }
            }
        }

        // Draw crisp native hinted text on top so small UI labels stay razor-sharp.
        dc.DrawText(ft, origin);
    }
}
