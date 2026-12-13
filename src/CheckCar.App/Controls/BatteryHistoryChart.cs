using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace CheckCar.App.Controls;

/// <summary>Point du carnet batterie : un relevé de tension, rattaché à une immobilisation (Group).</summary>
/// <param name="Muted">Relevé non utilisé pour le calcul (pris trop tôt après un trajet, écarté…) : point creux.</param>
public sealed record HistoryPoint(DateTimeOffset Time, double Volts, int Group, bool Muted, string Detail);

/// <summary>
/// Tension au repos sur plusieurs jours : un seul axe (volts), une ligne par immobilisation,
/// repères d'état de charge en pointillés, info-bulle au survol du point le plus proche.
/// </summary>
public sealed class BatteryHistoryChart : FrameworkElement
{
    private static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr-FR");
    private static readonly FontFamily BodyFamily = new("Segoe UI Variable, Segoe UI");
    private static readonly FontFamily DisplayFamily = new("Bahnschrift, Segoe UI Variable, Segoe UI");

    /// <summary>Repères d'état de charge d'une batterie au plomb au repos (vers 20 °C).</summary>
    private static readonly (double Volts, string Label)[] References =
    [
        (12.6, "100 %"),
        (12.4, "75 %"),
        (12.2, "50 %"),
        (12.0, "25 %"),
    ];

    private Point? _hover;

    public static readonly DependencyProperty PointsProperty = Register(nameof(Points), typeof(IReadOnlyList<HistoryPoint>), null);
    public static readonly DependencyProperty SurfaceBrushProperty = Register(nameof(SurfaceBrush), typeof(Brush), null);
    public static readonly DependencyProperty LineBrushProperty = Register(nameof(LineBrush), typeof(Brush), Brushes.SteelBlue);
    public static readonly DependencyProperty GridBrushProperty = Register(nameof(GridBrush), typeof(Brush), Brushes.Gray);
    public static readonly DependencyProperty AxisBrushProperty = Register(nameof(AxisBrush), typeof(Brush), Brushes.Gray);
    public static readonly DependencyProperty TextBrushProperty = Register(nameof(TextBrush), typeof(Brush), Brushes.Black);
    public static readonly DependencyProperty MutedTextBrushProperty = Register(nameof(MutedTextBrush), typeof(Brush), Brushes.Gray);
    public static readonly DependencyProperty TooltipBrushProperty = Register(nameof(TooltipBrush), typeof(Brush), Brushes.White);

    private static DependencyProperty Register(string name, Type type, object? defaultValue) =>
        DependencyProperty.Register(name, type, typeof(BatteryHistoryChart),
            new FrameworkPropertyMetadata(defaultValue, FrameworkPropertyMetadataOptions.AffectsRender));

    public IReadOnlyList<HistoryPoint>? Points { get => (IReadOnlyList<HistoryPoint>?)GetValue(PointsProperty); set => SetValue(PointsProperty, value); }
    public Brush? SurfaceBrush { get => (Brush?)GetValue(SurfaceBrushProperty); set => SetValue(SurfaceBrushProperty, value); }
    public Brush LineBrush { get => (Brush)GetValue(LineBrushProperty); set => SetValue(LineBrushProperty, value); }
    public Brush GridBrush { get => (Brush)GetValue(GridBrushProperty); set => SetValue(GridBrushProperty, value); }
    public Brush AxisBrush { get => (Brush)GetValue(AxisBrushProperty); set => SetValue(AxisBrushProperty, value); }
    public Brush TextBrush { get => (Brush)GetValue(TextBrushProperty); set => SetValue(TextBrushProperty, value); }
    public Brush MutedTextBrush { get => (Brush)GetValue(MutedTextBrushProperty); set => SetValue(MutedTextBrushProperty, value); }
    public Brush TooltipBrush { get => (Brush)GetValue(TooltipBrushProperty); set => SetValue(TooltipBrushProperty, value); }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        _hover = e.GetPosition(this);
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _hover = null;
        InvalidateVisual();
    }

    private const double Left = 56;
    private const double Right = 56;
    private const double Top = 28;
    private const double Bottom = 28;

    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth;
        var h = ActualHeight;
        if (w < 80 || h < 60)
            return;

        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var bounds = new Rect(0, 0, w, h);
        if (SurfaceBrush is not null)
            dc.DrawRoundedRectangle(SurfaceBrush, null, bounds, 6, 6);
        else
            dc.DrawRectangle(Brushes.Transparent, null, bounds);

        var points = Points;
        if (points is null || points.Count == 0)
        {
            var t = Text("Aucun relevé pour l'instant : ajoutez-en un ci-dessus.", MutedTextBrush, 13, dpi);
            dc.DrawText(t, new Point((w - t.Width) / 2, (h - t.Height) / 2));
            return;
        }

        var plot = new Rect(Left, Top, Math.Max(10, w - Left - Right), Math.Max(10, h - Top - Bottom));

        // Échelle de temps : au moins une journée, marges de 4 %.
        var t0 = points.Min(p => p.Time);
        var t1 = points.Max(p => p.Time);
        if ((t1 - t0).TotalHours < 24)
        {
            var mid = t0 + (t1 - t0) / 2;
            t0 = mid - TimeSpan.FromHours(12);
            t1 = mid + TimeSpan.FromHours(12);
        }

        var pad = TimeSpan.FromTicks((long)((t1 - t0).Ticks * 0.04));
        t0 -= pad;
        t1 += pad;

        // Échelle de tension : englobe les points et les repères 12,0 – 12,6 V.
        var lo = Math.Min(points.Min(p => p.Volts), 11.9);
        var hi = Math.Max(points.Max(p => p.Volts), 12.7);
        var step = TimeSeriesChart.NiceStep(hi - lo, 5);
        lo = Math.Floor(lo / step) * step;
        hi = Math.Ceiling(hi / step) * step;

        double X(DateTimeOffset t) => plot.Left + (t - t0).TotalSeconds / (t1 - t0).TotalSeconds * plot.Width;
        double Y(double v) => plot.Bottom - (v - lo) / (hi - lo) * plot.Height;

        DrawAxes(dc, plot, lo, hi, step, t0, t1, dpi);

        // Repères d'état de charge : pointillés, libellé à droite (la grille ne passe pas sur ces valeurs).
        var refPen = new Pen(AxisBrush, 1) { DashStyle = new DashStyle([4, 4], 0) };
        refPen.Freeze();
        foreach (var (volts, label) in References)
        {
            if (volts < lo || volts > hi)
                continue;
            var y = Snap(Y(volts));
            dc.DrawLine(refPen, new Point(plot.Left, y), new Point(plot.Right, y));
            var t = NumericText(label, MutedTextBrush, 11, dpi);
            dc.DrawText(t, new Point(plot.Right + 8, y - t.Height / 2));
        }

        // Une ligne par immobilisation (points pleins seulement).
        var pen = new Pen(LineBrush, 2) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        pen.Freeze();
        foreach (var group in points.Where(p => !p.Muted).GroupBy(p => p.Group))
        {
            var ordered = group.OrderBy(p => p.Time).ToList();
            for (var i = 1; i < ordered.Count; i++)
                dc.DrawLine(pen, new Point(X(ordered[i - 1].Time), Y(ordered[i - 1].Volts)), new Point(X(ordered[i].Time), Y(ordered[i].Volts)));
        }

        // Points : plein avec anneau couleur du fond, creux pour les relevés non utilisés.
        var mutedPen = new Pen(MutedTextBrush, 1.5);
        mutedPen.Freeze();
        foreach (var p in points)
        {
            var c = new Point(X(p.Time), Y(p.Volts));
            if (SurfaceBrush is not null)
                dc.DrawEllipse(SurfaceBrush, null, c, 6, 6);
            if (p.Muted)
                dc.DrawEllipse(SurfaceBrush ?? Brushes.Transparent, mutedPen, c, 4, 4);
            else
                dc.DrawEllipse(LineBrush, null, c, 4, 4);
        }

        if (_hover is { } hover)
            DrawHover(dc, points, plot, hover, X, Y, dpi);
    }

    private void DrawAxes(DrawingContext dc, Rect plot, double lo, double hi, double step, DateTimeOffset t0, DateTimeOffset t1, double dpi)
    {
        var gridPen = new Pen(GridBrush, 1);
        gridPen.Freeze();
        var axisPen = new Pen(AxisBrush, 1);
        axisPen.Freeze();

        var decimals = step >= 1 ? 0 : (int)Math.Ceiling(-Math.Log10(step) - 1e-9);
        for (var v = lo; v <= hi + step / 2; v += step)
        {
            var y = Snap(plot.Bottom - (v - lo) / (hi - lo) * plot.Height);
            var isReference = References.Any(r => Math.Abs(r.Volts - v) < step / 10);
            if (Math.Abs(v - lo) > step / 2 && !isReference)
                dc.DrawLine(gridPen, new Point(plot.Left, y), new Point(plot.Right, y));
            var t = NumericText(v.ToString("N" + decimals, Fr), MutedTextBrush, 11, dpi);
            dc.DrawText(t, new Point(plot.Left - 8 - t.Width, y - t.Height / 2));
        }

        var baseY = Snap(plot.Bottom);
        dc.DrawLine(axisPen, new Point(plot.Left, baseY), new Point(plot.Right, baseY));
        var unit = Text("V", MutedTextBrush, 11, dpi);
        dc.DrawText(unit, new Point(plot.Left - 8 - unit.Width, Math.Max(0, plot.Top - unit.Height * 1.5 - 2)));

        // Graduations de dates : chaque jour, ou tous les 2, 7, 14, 30 jours selon la durée.
        var days = (t1 - t0).TotalDays;
        int[] steps = [1, 2, 7, 14, 30, 60, 90];
        var tick = steps.FirstOrDefault(s => days / s <= 7, 180);
        var first = t0.ToLocalTime().Date.AddDays(1);
        var format = tick >= 30 ? "MMM yyyy" : "ddd d MMM";
        for (var d = first; d <= t1.ToLocalTime().DateTime; d = d.AddDays(tick))
        {
            var x = plot.Left + (new DateTimeOffset(d) - t0).TotalSeconds / (t1 - t0).TotalSeconds * plot.Width;
            if (x < plot.Left || x > plot.Right)
                continue;
            dc.DrawLine(gridPen, new Point(Snap(x), plot.Bottom), new Point(Snap(x), plot.Bottom + 4));
            var t = Text(d.ToString(format, Fr), MutedTextBrush, 11, dpi);
            dc.DrawText(t, new Point(Math.Clamp(x - t.Width / 2, plot.Left - 30, plot.Right + 30 - t.Width), plot.Bottom + 6));
        }
    }

    private void DrawHover(DrawingContext dc, IReadOnlyList<HistoryPoint> points, Rect plot, Point mouse,
        Func<DateTimeOffset, double> xOf, Func<double, double> yOf, double dpi)
    {
        // Point le plus proche du curseur (zone de survol plus large que le point).
        HistoryPoint? best = null;
        var bestDistance = double.MaxValue;
        foreach (var p in points)
        {
            var dx = xOf(p.Time) - mouse.X;
            var dy = yOf(p.Volts) - mouse.Y;
            var d = dx * dx * 1 + dy * dy * 0.25;
            if (d < bestDistance)
            {
                bestDistance = d;
                best = p;
            }
        }

        if (best is null || Math.Abs(xOf(best.Time) - mouse.X) > 40)
            return;

        var x = Snap(xOf(best.Time));
        var y = yOf(best.Volts);
        var cross = new Pen(AxisBrush, 1);
        cross.Freeze();
        dc.DrawLine(cross, new Point(x, plot.Top), new Point(x, plot.Bottom));
        if (SurfaceBrush is not null)
            dc.DrawEllipse(SurfaceBrush, null, new Point(x, y), 7, 7);
        dc.DrawEllipse(LineBrush, null, new Point(x, y), 5, 5);

        var value = NumericText(best.Volts.ToString("0.00", Fr) + " V", TextBrush, 14, dpi, FontWeights.SemiBold);
        var when = Text(best.Time.ToLocalTime().ToString("dddd d MMMM 'à' HH:mm", Fr), MutedTextBrush, 11, dpi);
        var detail = Text(best.Detail, MutedTextBrush, 11, dpi);
        var boxW = Math.Max(value.Width, Math.Max(when.Width, detail.Width)) + 20;
        var boxH = value.Height + when.Height + detail.Height + 16;
        var boxX = x + 14 + boxW > ActualWidth ? x - 14 - boxW : x + 14;
        var boxY = Math.Clamp(y - boxH / 2, 0, ActualHeight - boxH);
        var box = new Rect(boxX, boxY, boxW, boxH);

        var border = new Pen(AxisBrush, 1);
        border.Freeze();
        dc.DrawRoundedRectangle(TooltipBrush, border, box, 6, 6);
        dc.DrawText(value, new Point(box.Left + 10, box.Top + 6));
        dc.DrawText(when, new Point(box.Left + 10, box.Top + 8 + value.Height));
        dc.DrawText(detail, new Point(box.Left + 10, box.Top + 10 + value.Height + when.Height));
    }

    private static double Snap(double v) => Math.Round(v) + 0.5;

    private FormattedText Text(string s, Brush brush, double size, double dpi, FontWeight? weight = null) =>
        new(s, Fr, FlowDirection.LeftToRight,
            new Typeface(BodyFamily, FontStyles.Normal, weight ?? FontWeights.Normal, FontStretches.Normal),
            size, brush, dpi);

    private FormattedText NumericText(string s, Brush brush, double size, double dpi, FontWeight? weight = null) =>
        new(s, Fr, FlowDirection.LeftToRight,
            new Typeface(DisplayFamily, FontStyles.Normal, weight ?? FontWeights.Normal, FontStretches.Normal),
            size, brush, dpi);
}
