namespace CheckCar.App.Controls;

/// <summary>Un point d'une série : secondes depuis le début de l'enregistrement, valeur.</summary>
public readonly record struct ChartPoint(double Seconds, double Value);

/// <summary>Historique d'une mesure, limité en durée pour ne pas grossir sans fin.</summary>
public sealed class SeriesBuffer(double maxSeconds = 1800)
{
    private readonly List<ChartPoint> _points = [];

    public IReadOnlyList<ChartPoint> Points => _points;

    public double MaxSeconds { get; } = maxSeconds;

    public void Add(double seconds, double value)
    {
        _points.Add(new ChartPoint(seconds, value));

        // On retire par paquets pour éviter de décaler la liste à chaque point.
        if (_points.Count > 64 && _points[0].Seconds < seconds - MaxSeconds - 30)
            _points.RemoveAll(p => p.Seconds < seconds - MaxSeconds);
    }

    public void Clear() => _points.Clear();

    /// <summary>Index du premier point dont le temps est &gt;= <paramref name="seconds"/> (recherche dichotomique).</summary>
    public int IndexAtOrAfter(double seconds)
    {
        int lo = 0, hi = _points.Count;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            if (_points[mid].Seconds < seconds)
                lo = mid + 1;
            else
                hi = mid;
        }

        return lo;
    }
}
