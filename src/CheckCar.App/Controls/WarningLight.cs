using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace CheckCar.App.Controls;

/// <summary>État visuel d'un voyant de tableau de bord.</summary>
public enum WarningLightState
{
    Off,
    Ok,
    Warning,
    Danger,
}

/// <summary>
/// Voyant lumineux de tableau de bord : icône Segoe Fluent dans un boîtier sombre,
/// éteint en gris ou allumé en vert / ambre / rouge avec une lueur radiale.
/// </summary>
public sealed class WarningLight : FrameworkElement
{
    private static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr-FR");
    private static readonly FontFamily IconFamily = new("Segoe Fluent Icons, Segoe MDL2 Assets");
    private static readonly FontFamily BodyFamily = new("Segoe UI Variable, Segoe UI");

    private static DependencyProperty Register(string name, Type type, object? defaultValue, bool affectsMeasure = false) =>
        DependencyProperty.Register(name, type, typeof(WarningLight),
            new FrameworkPropertyMetadata(defaultValue,
                affectsMeasure
                    ? FrameworkPropertyMetadataOptions.AffectsRender | FrameworkPropertyMetadataOptions.AffectsMeasure
                    : FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty GlyphProperty = Register(nameof(Glyph), typeof(string), "\uE7BA");
    public static readonly DependencyProperty StateProperty = Register(nameof(State), typeof(WarningLightState), WarningLightState.Off);
    public static readonly DependencyProperty LabelProperty = Register(nameof(Label), typeof(string), "", affectsMeasure: true);
    public static readonly DependencyProperty IconSizeProperty = Register(nameof(IconSize), typeof(double), 22.0, affectsMeasure: true);
    public static readonly DependencyProperty SurfaceBrushProperty = Register(nameof(SurfaceBrush), typeof(Brush), Brushes.Black);
    public static readonly DependencyProperty OffBrushProperty = Register(nameof(OffBrush), typeof(Brush), Brushes.DimGray);
    public static readonly DependencyProperty OkBrushProperty = Register(nameof(OkBrush), typeof(Brush), Brushes.LimeGreen);
    public static readonly DependencyProperty WarnBrushProperty = Register(nameof(WarnBrush), typeof(Brush), Brushes.Orange);
    public static readonly DependencyProperty DangerBrushProperty = Register(nameof(DangerBrush), typeof(Brush), Brushes.Red);
    public static readonly DependencyProperty TextBrushProperty = Register(nameof(TextBrush), typeof(Brush), Brushes.LightGray);

    public string Glyph { get => (string)GetValue(GlyphProperty); set => SetValue(GlyphProperty, value); }
    public WarningLightState State { get => (WarningLightState)GetValue(StateProperty); set => SetValue(StateProperty, value); }
    public string Label { get => (string)GetValue(LabelProperty); set => SetValue(LabelProperty, value); }
    public double IconSize { get => (double)GetValue(IconSizeProperty); set => SetValue(IconSizeProperty, value); }
    public Brush SurfaceBrush { get => (Brush)GetValue(SurfaceBrushProperty); set => SetValue(SurfaceBrushProperty, value); }
    public Brush OffBrush { get => (Brush)GetValue(OffBrushProperty); set => SetValue(OffBrushProperty, value); }
    public Brush OkBrush { get => (Brush)GetValue(OkBrushProperty); set => SetValue(OkBrushProperty, value); }
    public Brush WarnBrush { get => (Brush)GetValue(WarnBrushProperty); set => SetValue(WarnBrushProperty, value); }
    public Brush DangerBrush { get => (Brush)GetValue(DangerBrushProperty); set => SetValue(DangerBrushProperty, value); }
    public Brush TextBrush { get => (Brush)GetValue(TextBrushProperty); set => SetValue(TextBrushProperty, value); }

    protected override Size MeasureOverride(Size availableSize)
    {
        var diameter = Math.Max(30, IconSize * 2.0);
        var hasLabel = !string.IsNullOrEmpty(Label);
        var desiredW = hasLabel ? Math.Max(diameter, 64) : diameter;
        var desiredH = hasLabel ? diameter + 20 : diameter;
        return new Size(
            double.IsInfinity(availableSize.Width) ? desiredW : Math.Min(desiredW, availableSize.Width),
            double.IsInfinity(availableSize.Height) ? desiredH : Math.Min(desiredH, availableSize.Height));
    }

    protected override void OnRender(DrawingContext dc)
    {
        var w = RenderSize.Width;
        var h = RenderSize.Height;
        if (w < 16 || h < 16)
            return;

        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var hasLabel = !string.IsNullOrEmpty(Label);
        var availH = hasLabel ? Math.Max(16, h - 18) : h;
        var radius = Math.Min(w, availH) / 2 - 1.5;
        if (radius < 6)
            return;

        var center = new Point(w / 2, radius + 1.5);
        var activeBrush = State switch
        {
            WarningLightState.Ok => OkBrush,
            WarningLightState.Warning => WarnBrush,
            WarningLightState.Danger => DangerBrush,
            _ => OffBrush,
        };

        // Contour du boîtier (teinté si allumé, discret si éteint)
        var borderBrush = activeBrush.Clone();
        borderBrush.Opacity = State == WarningLightState.Off ? 0.35 : 0.60;
        borderBrush.Freeze();
        var borderPen = new Pen(borderBrush, State == WarningLightState.Off ? 1.0 : 1.5);
        borderPen.Freeze();
        dc.DrawEllipse(SurfaceBrush, borderPen, center, radius, radius);

        // Lueur radiale douce quand le voyant est allumé
        if (State != WarningLightState.Off && activeBrush is SolidColorBrush scb)
        {
            var c = scb.Color;
            var glow = new RadialGradientBrush(
                Color.FromArgb(92, c.R, c.G, c.B),
                Color.FromArgb(0, c.R, c.G, c.B))
            {
                Center = new Point(0.5, 0.5),
                GradientOrigin = new Point(0.5, 0.5),
                RadiusX = 0.5,
                RadiusY = 0.5,
            };
            glow.Freeze();
            dc.DrawEllipse(glow, null, center, radius - 0.5, radius - 0.5);
        }

        // Icône Segoe Fluent centrée
        if (!string.IsNullOrEmpty(Glyph))
        {
            var iconFontSize = Math.Min(IconSize, radius * 1.15);
            var glyphText = new FormattedText(
                Glyph, Fr, FlowDirection.LeftToRight,
                new Typeface(IconFamily, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal),
                iconFontSize, activeBrush, dpi);
            dc.DrawText(glyphText, new Point(center.X - glyphText.Width / 2, center.Y - glyphText.Height / 2));
        }

        // Légende optionnelle sous le voyant
        if (hasLabel)
        {
            var labelText = new FormattedText(
                Label, Fr, FlowDirection.LeftToRight,
                new Typeface(BodyFamily, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal),
                11, TextBrush, dpi);
            dc.DrawText(labelText, new Point(w / 2 - labelText.Width / 2, center.Y + radius + 4));
        }
    }
}
