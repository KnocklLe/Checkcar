using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace CheckCar.App.Controls;

/// <summary>
/// Courbe temps réel d'une seule mesure (un seul axe vertical, jamais deux).
/// Mode complet : axes, grille fine, aire légère, point final avec sa valeur, curseur + info-bulle au survol.
/// Mode compact : mini-courbe grise et point final coloré, sans axes (tuiles).
/// </summary>
public sealed class TimeSeriesChart : FrameworkElement
{
    private static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr-FR");
    private static readonly FontFamily BodyFamily = new("Segoe UI Variable, Segoe UI");
    private static readonly FontFamily DisplayFamily = new("Bahnschrift, Segoe UI Variable, Segoe UI");

    private Point? _hover;

    // ------------------------------------------------------------------ propriétés

    public static readonly DependencyProperty SeriesProperty = Register(nameof(Series), typeof(SeriesBuffer), null);
    public static readonly DependencyProperty RevisionProperty = Register(nameof(Revision), typeof(int), 0);
    public static readonly DependencyProperty WindowSecondsProperty = Register(nameof(WindowSeconds), typeof(double), 60.0);
    public static readonly DependencyProperty CompactProperty = Register(nameof(Compact), typeof(bool), false);
    public static readonly DependencyProperty UnitProperty = Register(nameof(Unit), typeof(string), "");
    public static readonly DependencyProperty DecimalsProperty = Register(nameof(Decimals), typeof(int), 0);
    public static readonly DependencyProperty MinSpanProperty = Register(nameof(MinSpan), typeof(double), 1.0);
    public static readonly DependencyProperty SurfaceBrushProperty = Register(nameof(SurfaceBrush), typeof(Brush), null);
    public static readonly DependencyProperty LineBrushProperty = Register(nameof(LineBrush), typeof(Brush), Brushes.SteelBlue);
    public static readonly DependencyProperty AccentBrushProperty = Register(nameof(AccentBrush), typeof(Brush), Brushes.SteelBlue);
    public static readonly DependencyProperty GridBrushProperty = Register(nameof(GridBrush), typeof(Brush), Brushes.Gray);
    public static readonly DependencyProperty AxisBrushProperty = Register(nameof(AxisBrush), typeof(Brush), Brushes.Gray);
    public static readonly DependencyProperty TextBrushProperty = Register(nameof(TextBrush), typeof(Brush), Brushes.Black);
    public static readonly DependencyProperty MutedTextBrushProperty = Register(nameof(MutedTextBrush), typeof(Brush), Brushes.Gray);
    public static readonly DependencyProperty TooltipBrushProperty = Register(nameof(TooltipBrush), typeof(Brush), Brushes.White);
    public static readonly DependencyProperty ElapsedTimeProperty = Register(nameof(ElapsedTime), typeof(bool), false);
    public static readonly DependencyProperty CursorSecondsProperty = Register(nameof(CursorSeconds), typeof(double), double.NaN);

    /// <summary>Axe du temps en temps écoulé (« 1:30 ») au lieu de « il y a… » (relecture d'un trajet).</summary>
    public bool ElapsedTime { get => (bool)GetValue(ElapsedTimeProperty); set => SetValue(ElapsedTimeProperty, value); }

    /// <summary>Repère vertical à cet instant (position de relecture) ; NaN = aucun.</summary>
    public double CursorSeconds { get => (double)GetValue(CursorSecondsProperty); set => SetValue(CursorSecondsProperty, value); }

    private static DependencyProperty Register(string name, Type type, object? defaultValue) =>
        DependencyProperty.Register(name, type, typeof(TimeSeriesChart),
            new FrameworkPropertyMetadata(defaultValue, FrameworkPropertyMetadataOptions.AffectsRender));

    public SeriesBuffer? Series { get => (SeriesBuffer?)GetValue(SeriesProperty); set => SetValue(SeriesProperty, value); }

    /// <summary>À incrémenter à chaque nouveau point pour redessiner.</summary>
    public int Revision { get => (int)GetValue(RevisionProperty); set => SetValue(RevisionProperty, value); }

    public double WindowSeconds { get => (double)GetValue(WindowSecondsProperty); set => SetValue(WindowSecondsProperty, value); }

    public bool Compact { get => (bool)GetValue(CompactProperty); set => SetValue(CompactProperty, value); }

    public string Unit { get => (string)GetValue(UnitProperty); set => SetValue(UnitProperty, value); }

    public int Decimals { get => (int)GetValue(DecimalsProperty); set => SetValue(DecimalsProperty, value); }

    /// <summary>Écart vertical minimal affiché (évite de grossir le bruit d'une valeur stable).</summary>
    public double MinSpan { get => (double)GetValue(MinSpanProperty); set => SetValue(MinSpanProperty, value); }

    public Brush? SurfaceBrush { get => (Brush?)GetValue(SurfaceBrushProperty); set => SetValue(SurfaceBrushProperty, value); }
    public Brush LineBrush { get => (Brush)GetValue(LineBrushProperty); set => SetValue(LineBrushProperty, value); }
    public Brush AccentBrush { get => (Brush)GetValue(AccentBrushProperty); set => SetValue(AccentBrushProperty, value); }
    public Brush GridBrush { get => (Brush)GetValue(GridBrushProperty); set => SetValue(GridBrushProperty, value); }
    public Brush AxisBrush { get => (Brush)GetValue(AxisBrushProperty); set => SetValue(AxisBrushProperty, value); }
    public Brush TextBrush { get => (Brush)GetValue(TextBrushProperty); set => SetValue(TextBrushProperty, value); }
    public Brush MutedTextBrush { get => (Brush)GetValue(MutedTextBrushProperty); set => SetValue(MutedTextBrushProperty, value); }
    public Brush TooltipBrush { get => (Brush)GetValue(TooltipBrushProperty); set => SetValue(TooltipBrushProperty, value); }

    // ------------------------------------------------------------------ survol

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (Compact)
            return;
        _hover = e.GetPosition(this);
        InvalidateVisual();
    }

    protected override void OnMouseLeave(MouseEventArgs e)
    {
        base.OnMouseLeave(e);
        _hover = null;
        InvalidateVisual();
    }

    // ------------------------------------------------------------------ dessin

    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth;
        var h = ActualHeight;
        if (w < 20 || h < 20)
            return;

        var dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var bounds = new Rect(0, 0, w, h);

        // Fond (aussi zone de survol)
        if (SurfaceBrush is not null)
            dc.DrawRoundedRectangle(SurfaceBrush, null, bounds, 6, 6);
        else
            dc.DrawRectangle(Brushes.Transparent, null, bounds);

        var series = Series;
        if (series is null || series.Points.Count < 2)
        {
            if (!Compact)
                DrawCentered(dc, "En attente de données…", MutedTextBrush, 13, bounds, dpi);
            return;
        }

        // Fenêtre de temps : les WindowSeconds dernières secondes.
        var end = series.Points[^1].Seconds;
        var start = end - WindowSeconds;
        var first = Math.Max(0, series.IndexAtOrAfter(start) - 1);
        var count = series.Points.Count - first;
        if (count < 2)
            return;

        // Échelle verticale
        double min = double.MaxValue, max = double.MinValue;
        for (var i = first; i < series.Points.Count; i++)
        {
            var v = series.Points[i].Value;
            if (v < min) min = v;
            if (v > max) max = v;
        }

        if (max - min < MinSpan)
        {
            var mid = (max + min) / 2;
            min = mid - MinSpan / 2;
            max = mid + MinSpan / 2;
        }

        // Marge de 5 % pour que les pics ne touchent pas le bord (sans passer sous zéro
        // pour une grandeur positive : une vitesse à 0 reste posée sur la ligne de base).
        var pad = (max - min) * 0.05;
        max += pad;
        min = min >= 0 ? Math.Max(0, min - pad) : min - pad;

        var step = NiceStep(max - min, Compact ? 2 : 4);
        var lo = Math.Floor(min / step) * step;
        var hi = Math.Ceiling(max / step) * step;
        if (hi - lo < step) hi = lo + step;

        var plot = Compact
            ? new Rect(3, 4, w - 6, h - 8)
            : new Rect(56, PlotTop, Math.Max(10, w - 56 - 72), Math.Max(10, h - PlotTop - 28));

        double X(double s) => plot.Left + (s - start) / WindowSeconds * plot.Width;
        double Y(double v) => plot.Bottom - (v - lo) / (hi - lo) * plot.Height;

        if (!Compact)
            DrawAxes(dc, plot, lo, hi, step, dpi, start);

        // Courbe
        var geometry = new StreamGeometry();
        var area = new StreamGeometry();
        using (var ctx = geometry.Open())
        using (var actx = area.Open())
        {
            var p0 = new Point(Math.Max(plot.Left, X(series.Points[first].Seconds)), Y(series.Points[first].Value));
            ctx.BeginFigure(p0, false, false);
            actx.BeginFigure(new Point(p0.X, plot.Bottom), true, true);
            actx.LineTo(p0, false, false);
            for (var i = first + 1; i < series.Points.Count; i++)
            {
                var p = new Point(Math.Max(plot.Left, X(series.Points[i].Seconds)), Y(series.Points[i].Value));
                ctx.LineTo(p, true, true);
                actx.LineTo(p, false, false);
            }

            actx.LineTo(new Point(X(end), plot.Bottom), false, false);
        }

        geometry.Freeze();
        area.Freeze();

        dc.PushClip(new RectangleGeometry(new Rect(plot.Left, plot.Top - 6, plot.Width + 8, plot.Height + 12)));
        if (!Compact)
        {
            Brush wash;
            if (LineBrush is SolidColorBrush scb)
            {
                var c = scb.Color;
                wash = new LinearGradientBrush(
                    Color.FromArgb(56, c.R, c.G, c.B),
                    Color.FromArgb(0, c.R, c.G, c.B),
                    new Point(0, 0), new Point(0, 1));
            }
            else
            {
                wash = LineBrush.Clone();
                wash.Opacity = 0.16;
            }

            wash.Freeze();
            dc.DrawGeometry(wash, null, area);
        }

        var pen = new Pen(Compact ? MutedTextBrush : LineBrush, Compact ? 1.5 : 2)
        {
            LineJoin = PenLineJoin.Round,
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
        };
        pen.Freeze();
        dc.DrawGeometry(null, pen, geometry);
        dc.Pop();

        // Repère de la position de relecture
        if (!Compact && !double.IsNaN(CursorSeconds))
        {
            var cx = Snap(Math.Clamp(X(CursorSeconds), plot.Left, plot.Right));
            var cursorPen = new Pen(TextBrush, 1.5);
            cursorPen.Freeze();
            dc.DrawLine(cursorPen, new Point(cx, plot.Top - 4), new Point(cx, plot.Bottom));
        }

        // Point final (accent) avec anneau couleur du fond
        var last = series.Points[^1];
        var endPoint = new Point(X(last.Seconds), Y(last.Value));
        if (!Compact && SurfaceBrush is not null)
            dc.DrawEllipse(SurfaceBrush, null, endPoint, 6, 6);
        dc.DrawEllipse(Compact ? AccentBrush : LineBrush, null, endPoint, Compact ? 3 : 4, Compact ? 3 : 4);

        if (Compact)
            return;

        // Étiquette de la dernière valeur, à droite du point
        var label = NumericText(FormatValue(last.Value), TextBrush, 12.5, dpi, FontWeights.SemiBold);
        dc.DrawText(label, new Point(endPoint.X + 10, Math.Clamp(endPoint.Y - label.Height / 2, 0, h - label.Height)));

        if (_hover is { } hover && plot.Contains(new Point(hover.X, plot.Top + 1)))
            DrawHover(dc, series, first, plot, start, hover.X, X, Y, dpi);
    }

    /// <summary>Marge haute du graphique : laisse la place à l'unité au-dessus de l'axe.</summary>
    private const double PlotTop = 28;

    private void DrawAxes(DrawingContext dc, Rect plot, double lo, double hi, double step, double dpi, double start)
    {
        var gridPen = new Pen(GridBrush, 1);
        gridPen.Freeze();
        var axisPen = new Pen(AxisBrush, 1);
        axisPen.Freeze();

        // Graduations verticales et grille horizontale
        var decimals = step >= 1 ? 0 : (int)Math.Ceiling(-Math.Log10(step));
        for (var v = lo; v <= hi + step / 2; v += step)
        {
            var y = Snap(plot.Bottom - (v - lo) / (hi - lo) * plot.Height);
            if (Math.Abs(v - lo) > step / 2)
                dc.DrawLine(gridPen, new Point(plot.Left, y), new Point(plot.Right, y));
            var t = NumericText(v.ToString("N" + decimals, Fr), MutedTextBrush, 11, dpi);
            dc.DrawText(t, new Point(plot.Left - 8 - t.Width, y - t.Height / 2));
        }

        // Ligne de base
        var baseY = Snap(plot.Bottom);
        dc.DrawLine(axisPen, new Point(plot.Left, baseY), new Point(plot.Right, baseY));

        // Unité au-dessus de l'axe vertical
        if (!string.IsNullOrEmpty(Unit))
        {
            var u = Text(Unit, MutedTextBrush, 11, dpi);
            // Au-dessus de la graduation du haut (centrée sur plot.Top), sans la chevaucher.
            dc.DrawText(u, new Point(plot.Left - 8 - u.Width, Math.Max(0, plot.Top - u.Height * 1.5 - 2)));
        }

        if (ElapsedTime)
        {
            // Temps écoulé depuis le début : graduations « rondes » (5 s, 15 s, 1 min, 5 min…)
            double[] steps = [5, 10, 15, 30, 60, 120, 300, 600, 900, 1800, 3600];
            var tickS = steps.FirstOrDefault(s => WindowSeconds / s <= 6, 7200);
            for (var s = Math.Ceiling(Math.Max(0, start) / tickS) * tickS; s <= start + WindowSeconds + 0.001; s += tickS)
            {
                var x = plot.Left + (s - start) / WindowSeconds * plot.Width;
                var t = Text(Clock(s), MutedTextBrush, 11, dpi);
                var tx = Math.Clamp(x - t.Width / 2, plot.Left - 20, plot.Right + 40 - t.Width);
                dc.DrawText(t, new Point(tx, plot.Bottom + 6));
            }

            return;
        }

        // Temps : graduations toutes les 15 s (ou 10 s / 30 s selon la fenêtre)
        var tick = WindowSeconds <= 30 ? 10 : WindowSeconds <= 90 ? 15 : 30;
        for (var s = 0; s <= WindowSeconds; s += tick)
        {
            var x = plot.Right - s / WindowSeconds * plot.Width;
            var text = s == 0 ? "maintenant" : $"−{s} s";
            var t = Text(text, MutedTextBrush, 11, dpi);
            var tx = Math.Clamp(x - t.Width / 2, plot.Left - 20, plot.Right + 40 - t.Width);
            dc.DrawText(t, new Point(tx, plot.Bottom + 6));
        }
    }

    private void DrawHover(DrawingContext dc, SeriesBuffer series, int first, Rect plot, double start,
        double mouseX, Func<double, double> xOf, Func<double, double> yOf, double dpi)
    {
        // Le curseur se cale sur le point le plus proche en temps.
        var seconds = start + (mouseX - plot.Left) / plot.Width * WindowSeconds;
        var idx = Math.Clamp(series.IndexAtOrAfter(seconds), first, series.Points.Count - 1);
        if (idx > first && Math.Abs(series.Points[idx - 1].Seconds - seconds) < Math.Abs(series.Points[idx].Seconds - seconds))
            idx--;

        var p = series.Points[idx];
        var x = Snap(xOf(p.Seconds));
        var y = yOf(p.Value);

        var crossPen = new Pen(AxisBrush, 1);
        crossPen.Freeze();
        dc.DrawLine(crossPen, new Point(x, plot.Top), new Point(x, plot.Bottom));
        if (SurfaceBrush is not null)
            dc.DrawEllipse(SurfaceBrush, null, new Point(x, y), 6, 6);
        dc.DrawEllipse(LineBrush, null, new Point(x, y), 4, 4);

        // Info-bulle : la valeur d'abord, puis le moment.
        var ago = series.Points[^1].Seconds - p.Seconds;
        var value = NumericText(FormatValue(p.Value), TextBrush, 14, dpi, FontWeights.SemiBold);
        var when = Text(ElapsedTime ? "à " + Clock(p.Seconds) : ago < 0.05 ? "maintenant" : $"il y a {ago.ToString("0.0", Fr)} s",
            MutedTextBrush, 11, dpi);
        var boxW = Math.Max(value.Width, when.Width) + 20;
        var boxH = value.Height + when.Height + 14;
        var boxX = x + 12 + boxW > plot.Right + 60 ? x - 12 - boxW : x + 12;
        var boxY = Math.Clamp(y - boxH / 2, 0, ActualHeight - boxH);
        var box = new Rect(boxX, boxY, boxW, boxH);

        var border = new Pen(AxisBrush, 1);
        border.Freeze();
        dc.DrawRoundedRectangle(TooltipBrush, border, box, 6, 6);
        dc.DrawText(value, new Point(box.Left + 10, box.Top + 6));
        dc.DrawText(when, new Point(box.Left + 10, box.Top + 8 + value.Height));
    }

    // ------------------------------------------------------------------ utilitaires

    private string FormatValue(double v)
    {
        var s = v.ToString("N" + Decimals, Fr);
        return string.IsNullOrEmpty(Unit) ? s : $"{s} {Unit}";
    }

    private static double Snap(double v) => Math.Round(v) + 0.5;

    /// <summary>« 1:05 » ou « 1:02:05 ».</summary>
    private static string Clock(double seconds)
    {
        var span = TimeSpan.FromSeconds(Math.Max(0, Math.Round(seconds)));
        return span.TotalHours >= 1 ? span.ToString(@"h\:mm\:ss") : $"{(int)span.TotalMinutes}:{span.Seconds:00}";
    }

    internal static double NiceStep(double span, int targetTicks)
    {
        if (span <= 0 || double.IsNaN(span))
            return 1;
        var raw = span / targetTicks;
        var magnitude = Math.Pow(10, Math.Floor(Math.Log10(raw)));
        var n = raw / magnitude;
        var nice = n < 1.5 ? 1 : n < 3 ? 2 : n < 7 ? 5 : 10;
        return nice * magnitude;
    }

    private FormattedText Text(string s, Brush brush, double size, double dpi, FontWeight? weight = null) =>
        new(s, Fr, FlowDirection.LeftToRight,
            new Typeface(BodyFamily, FontStyles.Normal, weight ?? FontWeights.Normal, FontStretches.Normal),
            size, brush, dpi);

    private FormattedText NumericText(string s, Brush brush, double size, double dpi, FontWeight? weight = null) =>
        new(s, Fr, FlowDirection.LeftToRight,
            new Typeface(DisplayFamily, FontStyles.Normal, weight ?? FontWeights.Normal, FontStretches.Normal),
            size, brush, dpi);

    private void DrawCentered(DrawingContext dc, string s, Brush brush, double size, Rect area, double dpi)
    {
        var t = Text(s, brush, size, dpi);
        dc.DrawText(t, new Point(area.Left + (area.Width - t.Width) / 2, area.Top + (area.Height - t.Height) / 2));
    }
}
