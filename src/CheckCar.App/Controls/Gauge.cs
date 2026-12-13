using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace CheckCar.App.Controls;

/// <summary>
/// Jauge circulaire 240° façon compteur automobile (fond sombre, arc actif coloré selon la zone,
/// graduations radiales et chiffre central en Bahnschrift).
/// </summary>
public sealed class Gauge : FrameworkElement
{
    private const double StartAngleDeg = 150.0;
    private const double SweepAngleDeg = 240.0;

    private static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr-FR");
    private static readonly FontFamily DisplayFamily = new("Bahnschrift, Segoe UI Variable, Segoe UI");
    private static readonly FontFamily BodyFamily = new("Segoe UI Variable, Segoe UI");

    private static DependencyProperty Register(string name, Type type, object? defaultValue) =>
        DependencyProperty.Register(name, type, typeof(Gauge),
            new FrameworkPropertyMetadata(defaultValue, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ValueProperty = Register(nameof(Value), typeof(double?), null);
    public static readonly DependencyProperty MinimumProperty = Register(nameof(Minimum), typeof(double), 0.0);
    public static readonly DependencyProperty MaximumProperty = Register(nameof(Maximum), typeof(double), 100.0);
    public static readonly DependencyProperty LowDangerProperty = Register(nameof(LowDanger), typeof(double), double.NaN);
    public static readonly DependencyProperty LowWarningProperty = Register(nameof(LowWarning), typeof(double), double.NaN);
    public static readonly DependencyProperty HighWarningProperty = Register(nameof(HighWarning), typeof(double), double.NaN);
    public static readonly DependencyProperty HighDangerProperty = Register(nameof(HighDanger), typeof(double), double.NaN);
    public static readonly DependencyProperty UnitProperty = Register(nameof(Unit), typeof(string), "");
    public static readonly DependencyProperty LabelProperty = Register(nameof(Label), typeof(string), "");
    public static readonly DependencyProperty FormatProperty = Register(nameof(Format), typeof(string), "0.0");
    public static readonly DependencyProperty TickCountProperty = Register(nameof(TickCount), typeof(int), 8);
    public static readonly DependencyProperty ShowGlowProperty = Register(nameof(ShowGlow), typeof(bool), true);
    public static readonly DependencyProperty SurfaceBrushProperty = Register(nameof(SurfaceBrush), typeof(Brush), null);
    public static readonly DependencyProperty TrackBrushProperty = Register(nameof(TrackBrush), typeof(Brush), Brushes.DimGray);
    public static readonly DependencyProperty ArcBrushProperty = Register(nameof(ArcBrush), typeof(Brush), Brushes.DeepSkyBlue);
    public static readonly DependencyProperty WarnBrushProperty = Register(nameof(WarnBrush), typeof(Brush), Brushes.Orange);
    public static readonly DependencyProperty DangerBrushProperty = Register(nameof(DangerBrush), typeof(Brush), Brushes.Red);
    public static readonly DependencyProperty TickBrushProperty = Register(nameof(TickBrush), typeof(Brush), Brushes.Gray);
    public static readonly DependencyProperty TextBrushProperty = Register(nameof(TextBrush), typeof(Brush), Brushes.White);
    public static readonly DependencyProperty MutedTextBrushProperty = Register(nameof(MutedTextBrush), typeof(Brush), Brushes.LightGray);

    public double? Value { get => (double?)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public double Minimum { get => (double)GetValue(MinimumProperty); set => SetValue(MinimumProperty, value); }
    public double Maximum { get => (double)GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }
    public double LowDanger { get => (double)GetValue(LowDangerProperty); set => SetValue(LowDangerProperty, value); }
    public double LowWarning { get => (double)GetValue(LowWarningProperty); set => SetValue(LowWarningProperty, value); }
    public double HighWarning { get => (double)GetValue(HighWarningProperty); set => SetValue(HighWarningProperty, value); }
    public double HighDanger { get => (double)GetValue(HighDangerProperty); set => SetValue(HighDangerProperty, value); }
    public string Unit { get => (string)GetValue(UnitProperty); set => SetValue(UnitProperty, value); }
    public string Label { get => (string)GetValue(LabelProperty); set => SetValue(LabelProperty, value); }
    public string Format { get => (string)GetValue(FormatProperty); set => SetValue(FormatProperty, value); }
    public int TickCount { get => (int)GetValue(TickCountProperty); set => SetValue(TickCountProperty, value); }
    public bool ShowGlow { get => (bool)GetValue(ShowGlowProperty); set => SetValue(ShowGlowProperty, value); }
    public Brush? SurfaceBrush { get => (Brush?)GetValue(SurfaceBrushProperty); set => SetValue(SurfaceBrushProperty, value); }
    public Brush TrackBrush { get => (Brush)GetValue(TrackBrushProperty); set => SetValue(TrackBrushProperty, value); }
    public Brush ArcBrush { get => (Brush)GetValue(ArcBrushProperty); set => SetValue(ArcBrushProperty, value); }
    public Brush WarnBrush { get => (Brush)GetValue(WarnBrushProperty); set => SetValue(WarnBrushProperty, value); }
    public Brush DangerBrush { get => (Brush)GetValue(DangerBrushProperty); set => SetValue(DangerBrushProperty, value); }
    public Brush TickBrush { get => (Brush)GetValue(TickBrushProperty); set => SetValue(TickBrushProperty, value); }
    public Brush TextBrush { get => (Brush)GetValue(TextBrushProperty); set => SetValue(TextBrushProperty, value); }
    public Brush MutedTextBrush { get => (Brush)GetValue(MutedTextBrushProperty); set => SetValue(MutedTextBrushProperty, value); }

    protected override Size MeasureOverride(Size availableSize)
    {
        var w = double.IsInfinity(availableSize.Width) ? 160 : availableSize.Width;
        var h = double.IsInfinity(availableSize.Height) ? 160 : availableSize.Height;
        var side = Math.Max(60, Math.Min(w, h));
        return new Size(side, side);
    }

    protected override void OnRender(DrawingContext dc)
    {
        var size = Math.Min(RenderSize.Width, RenderSize.Height);
        if (size < 40)
            return;

        var cx = RenderSize.Width / 2;
        var cy = RenderSize.Height / 2;
        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;

        var stroke = Math.Clamp(size * 0.062, 5.0, 12.0);
        var outerR = size / 2 - stroke * 0.9;
        var arcR = outerR - stroke * 0.45;
        var zoneR = arcR + stroke * 0.72;

        // Cadran circulaire de fond
        if (SurfaceBrush is not null)
        {
            var rimPen = new Pen(TrackBrush, 1);
            rimPen.Freeze();
            dc.DrawEllipse(SurfaceBrush, rimPen, new Point(cx, cy), outerR + stroke * 0.4, outerR + stroke * 0.4);
        }

        var min = Minimum;
        var max = Maximum > Minimum ? Maximum : Minimum + 1;
        var span = max - min;

        // Fins repères de zones d'attention et de danger en périphérie
        DrawZones(dc, cx, cy, zoneR, min, max, span);

        // Rail de fond 240°
        var trackGeo = BuildArc(cx, cy, arcR, StartAngleDeg, SweepAngleDeg);
        var trackPen = new Pen(TrackBrush, stroke)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
        };
        trackPen.Freeze();
        dc.DrawGeometry(null, trackPen, trackGeo);

        // Graduations radiales
        DrawTicks(dc, cx, cy, arcR, stroke, size);

        // Arc actif (non dessiné si absent ou <= Minimum)
        var hasValue = Value is { } raw && !double.IsNaN(raw) && !double.IsInfinity(raw);
        if (hasValue)
        {
            var clamped = Math.Clamp(Value!.Value, min, max);
            var ratio = (clamped - min) / span;
            var sweep = ratio * SweepAngleDeg;
            var activeBrush = ResolveZoneBrush(Value.Value);

            if (sweep > 0.5)
            {
                var valueGeo = BuildArc(cx, cy, arcR, StartAngleDeg, sweep);
                if (ShowGlow)
                {
                    var glowBrush = activeBrush.Clone();
                    glowBrush.Opacity = 0.20;
                    glowBrush.Freeze();
                    var glowPen = new Pen(glowBrush, stroke * 2.1)
                    {
                        StartLineCap = PenLineCap.Round,
                        EndLineCap = PenLineCap.Round,
                    };
                    glowPen.Freeze();
                    dc.DrawGeometry(null, glowPen, valueGeo);
                }

                var valuePen = new Pen(activeBrush, stroke)
                {
                    StartLineCap = PenLineCap.Round,
                    EndLineCap = PenLineCap.Round,
                };
                valuePen.Freeze();
                dc.DrawGeometry(null, valuePen, valueGeo);

                // Repère lumineux en bout d'arc
                var tip = PointOnCircle(cx, cy, arcR, StartAngleDeg + sweep);
                dc.DrawEllipse(TextBrush, null, tip, stroke * 0.24, stroke * 0.24);
            }
        }

        // Chiffre central en Bahnschrift
        var fmt = string.IsNullOrEmpty(Format) ? "0.0" : Format;
        var valueStr = hasValue ? Value!.Value.ToString(fmt, Fr) : "—";
        var valueSize = Math.Clamp(size * 0.22, 16, 36);
        var valueBrush = hasValue ? TextBrush : MutedTextBrush;
        var valueText = MakeText(valueStr, DisplayFamily, FontWeights.SemiBold, valueSize, valueBrush, dpi);

        var hasUnit = !string.IsNullOrEmpty(Unit);
        var unitText = hasUnit
            ? MakeText(Unit, BodyFamily, FontWeights.Normal, Math.Clamp(size * 0.088, 10, 15), MutedTextBrush, dpi)
            : null;

        var totalTextH = valueText.Height + (unitText is null ? 0 : unitText.Height - 2);
        var valueY = cy - totalTextH / 2 - size * 0.02;
        dc.DrawText(valueText, new Point(cx - valueText.Width / 2, valueY));

        if (unitText is not null)
            dc.DrawText(unitText, new Point(cx - unitText.Width / 2, valueY + valueText.Height - 2));

        // Libellé dans l'ouverture basse des 120°
        if (!string.IsNullOrEmpty(Label))
        {
            var labelText = MakeText(Label, DisplayFamily, FontWeights.SemiBold,
                Math.Clamp(size * 0.078, 10, 13), MutedTextBrush, dpi);
            dc.DrawText(labelText, new Point(cx - labelText.Width / 2, cy + arcR * 0.62 - labelText.Height / 2));
        }
    }

    private void DrawZones(DrawingContext dc, double cx, double cy, double r, double min, double max, double span)
    {
        var hasLowDanger = !double.IsNaN(LowDanger);
        var hasLowWarn = !double.IsNaN(LowWarning);
        var hasHighWarn = !double.IsNaN(HighWarning);
        var hasHighDanger = !double.IsNaN(HighDanger);

        if (hasLowDanger)
            DrawZoneSegment(dc, cx, cy, r, min, LowDanger, min, max, span, DangerBrush);

        if (hasLowWarn)
        {
            var from = hasLowDanger ? Math.Max(min, LowDanger) : min;
            DrawZoneSegment(dc, cx, cy, r, from, LowWarning, min, max, span, WarnBrush);
        }

        if (hasHighWarn)
        {
            var to = hasHighDanger ? Math.Min(max, HighDanger) : max;
            DrawZoneSegment(dc, cx, cy, r, HighWarning, to, min, max, span, WarnBrush);
        }

        if (hasHighDanger)
            DrawZoneSegment(dc, cx, cy, r, HighDanger, max, min, max, span, DangerBrush);
    }

    private static void DrawZoneSegment(DrawingContext dc, double cx, double cy, double r,
        double fromVal, double toVal, double min, double max, double span, Brush brush)
    {
        var a = Math.Clamp(fromVal, min, max);
        var b = Math.Clamp(toVal, min, max);
        if (b - a <= 1e-6)
            return;

        var startDeg = StartAngleDeg + (a - min) / span * SweepAngleDeg;
        var sweepDeg = (b - a) / span * SweepAngleDeg;
        if (sweepDeg < 1.0)
            return;

        var geo = BuildArc(cx, cy, r, startDeg, sweepDeg);
        var zoneBrush = brush.Clone();
        zoneBrush.Opacity = 0.55;
        zoneBrush.Freeze();
        var pen = new Pen(zoneBrush, 2.2)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
        };
        pen.Freeze();
        dc.DrawGeometry(null, pen, geo);
    }

    private void DrawTicks(DrawingContext dc, double cx, double cy, double arcR, double stroke, double size)
    {
        var count = Math.Clamp(TickCount, 2, 24);
        var outerTickR = arcR - stroke * 0.65;
        var minorLen = Math.Clamp(size * 0.032, 3, 6);
        var majorLen = minorLen * 1.65;

        var minorPen = new Pen(TickBrush, 1.0);
        minorPen.Freeze();
        var majorPen = new Pen(TickBrush, 1.5);
        majorPen.Freeze();

        for (var i = 0; i <= count; i++)
        {
            var angle = StartAngleDeg + SweepAngleDeg * i / count;
            var major = i == 0 || i == count || i * 2 == count || (count >= 6 && i % 2 == 0);
            var len = major ? majorLen : minorLen;
            var p1 = PointOnCircle(cx, cy, outerTickR, angle);
            var p2 = PointOnCircle(cx, cy, outerTickR - len, angle);
            dc.DrawLine(major ? majorPen : minorPen, p1, p2);
        }
    }

    private Brush ResolveZoneBrush(double value)
    {
        if ((!double.IsNaN(LowDanger) && value < LowDanger)
            || (!double.IsNaN(HighDanger) && value > HighDanger))
            return DangerBrush;
        if ((!double.IsNaN(LowWarning) && value < LowWarning)
            || (!double.IsNaN(HighWarning) && value > HighWarning))
            return WarnBrush;
        return ArcBrush;
    }

    private static StreamGeometry BuildArc(double cx, double cy, double radius, double startDeg, double sweepDeg)
    {
        var start = PointOnCircle(cx, cy, radius, startDeg);
        var end = PointOnCircle(cx, cy, radius, startDeg + sweepDeg);
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            ctx.BeginFigure(start, false, false);
            ctx.ArcTo(end, new Size(radius, radius), 0, sweepDeg > 180.0, SweepDirection.Clockwise, true, false);
        }

        geo.Freeze();
        return geo;
    }

    private static Point PointOnCircle(double cx, double cy, double radius, double angleDeg)
    {
        var rad = angleDeg * Math.PI / 180.0;
        return new Point(cx + radius * Math.Cos(rad), cy + radius * Math.Sin(rad));
    }

    private static FormattedText MakeText(string text, FontFamily family, FontWeight weight, double size, Brush brush, double dpi) =>
        new(text, Fr, FlowDirection.LeftToRight,
            new Typeface(family, FontStyles.Normal, weight, FontStretches.Normal),
            size, brush, dpi);
}
