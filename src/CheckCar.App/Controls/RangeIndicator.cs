using System.Windows;
using System.Windows.Media;

namespace CheckCar.App.Controls;

/// <summary>
/// Petite réglette : la plage autorisée (mini → maxi) en bande claire sur un rail,
/// et un point pour la valeur mesurée, rouge quand elle sort de la plage.
/// </summary>
public sealed class RangeIndicator : FrameworkElement
{
    private static DependencyProperty Register(string name, Type type, object defaultValue) =>
        DependencyProperty.Register(name, type, typeof(RangeIndicator),
            new FrameworkPropertyMetadata(defaultValue, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty ValueProperty = Register(nameof(Value), typeof(double), 0.0);
    public static readonly DependencyProperty MinimumProperty = Register(nameof(Minimum), typeof(double), 0.0);
    public static readonly DependencyProperty MaximumProperty = Register(nameof(Maximum), typeof(double), 1.0);
    public static readonly DependencyProperty OpenMaximumProperty = Register(nameof(OpenMaximum), typeof(bool), false);
    public static readonly DependencyProperty PassedProperty = Register(nameof(Passed), typeof(bool), true);
    public static readonly DependencyProperty TrackBrushProperty = Register(nameof(TrackBrush), typeof(Brush), Brushes.LightGray);
    public static readonly DependencyProperty BandBrushProperty = Register(nameof(BandBrush), typeof(Brush), Brushes.SteelBlue);
    public static readonly DependencyProperty MarkerBrushProperty = Register(nameof(MarkerBrush), typeof(Brush), Brushes.SteelBlue);
    public static readonly DependencyProperty FailBrushProperty = Register(nameof(FailBrush), typeof(Brush), Brushes.Firebrick);
    public static readonly DependencyProperty TickBrushProperty = Register(nameof(TickBrush), typeof(Brush), Brushes.Gray);

    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }

    public double Minimum { get => (double)GetValue(MinimumProperty); set => SetValue(MinimumProperty, value); }

    public double Maximum { get => (double)GetValue(MaximumProperty); set => SetValue(MaximumProperty, value); }

    /// <summary>Pas de limite haute réelle (maxi = valeur la plus grande possible).</summary>
    public bool OpenMaximum { get => (bool)GetValue(OpenMaximumProperty); set => SetValue(OpenMaximumProperty, value); }

    public bool Passed { get => (bool)GetValue(PassedProperty); set => SetValue(PassedProperty, value); }

    public Brush TrackBrush { get => (Brush)GetValue(TrackBrushProperty); set => SetValue(TrackBrushProperty, value); }

    public Brush BandBrush { get => (Brush)GetValue(BandBrushProperty); set => SetValue(BandBrushProperty, value); }

    public Brush MarkerBrush { get => (Brush)GetValue(MarkerBrushProperty); set => SetValue(MarkerBrushProperty, value); }

    public Brush FailBrush { get => (Brush)GetValue(FailBrushProperty); set => SetValue(FailBrushProperty, value); }

    public Brush TickBrush { get => (Brush)GetValue(TickBrushProperty); set => SetValue(TickBrushProperty, value); }

    protected override Size MeasureOverride(Size availableSize) =>
        new(double.IsInfinity(availableSize.Width) ? 140 : availableSize.Width, 16);

    protected override void OnRender(DrawingContext dc)
    {
        var w = ActualWidth;
        var h = ActualHeight;
        if (w < 20 || h < 6)
            return;

        // Domaine affiché : la plage et la valeur, avec une petite marge.
        var lo = Math.Min(Minimum, Value);
        var hi = OpenMaximum ? Math.Max(Value, Minimum) * 1.5 : Math.Max(Maximum, Value);
        if (hi - lo < 1e-9)
            hi = lo + Math.Max(1, Math.Abs(lo));
        var pad = (hi - lo) * 0.08;
        lo -= pad;
        hi += pad;

        const double r = 5;
        var left = r;
        var width = w - 2 * r;
        double X(double v) => left + (v - lo) / (hi - lo) * width;

        var cy = h / 2;
        dc.DrawRoundedRectangle(TrackBrush, null, new Rect(left, cy - 2, width, 4), 2, 2);

        // Plage autorisée
        var x1 = X(Minimum);
        var x2 = OpenMaximum ? left + width : X(Maximum);
        var band = BandBrush.Clone();
        band.Opacity = 0.45;
        band.Freeze();
        dc.DrawRoundedRectangle(band, null, new Rect(x1, cy - 2, Math.Max(2, x2 - x1), 4), 2, 2);

        var tick = new Pen(TickBrush, 1);
        tick.Freeze();
        dc.DrawLine(tick, new Point(Snap(x1), cy - 5), new Point(Snap(x1), cy + 5));
        if (!OpenMaximum)
            dc.DrawLine(tick, new Point(Snap(x2), cy - 5), new Point(Snap(x2), cy + 5));

        // Valeur mesurée
        dc.DrawEllipse(Passed ? MarkerBrush : FailBrush, null, new Point(X(Value), cy), r, r);
    }

    private static double Snap(double x) => Math.Round(x) + 0.5;
}
