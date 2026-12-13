using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using CheckCar.App.Controls;
using CheckCar.App.Services;
using CheckCar.Core.Checkup;
using CheckCar.Core.Live;
using CheckCar.Transport.Simulation;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Win32;

namespace CheckCar.App.ViewModels;

/// <summary>Un trajet dans la liste.</summary>
public sealed class TripRow(TripFile file)
{
    private static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr-FR");

    public TripFile File => file;

    public string DateText => file.Trip.Start.ToString("dd/MM/yyyy · HH'h'mm", Fr);

    public string Title => file.Trip.VehicleTitle;

    public string SummaryText => file.Summary.ShortText;
}

/// <summary>Une mesure du trajet pendant la relecture : valeur à l'instant choisi et statistiques.</summary>
public sealed partial class TripChannelTile(TripChannel channel, int index, TripChannelStats? stats) : ObservableObject
{
    public TripChannel Channel => channel;

    public int Index => index;

    public string Name => channel.Name;

    public string Unit => channel.Unit;

    /// <summary>Écart minimal affiché sur le graphique (comme en direct).</summary>
    public double MinSpan => PidRegistry.Get(channel.Pid)?.MinSpan ?? 1;

    public string StatsText => stats is null ? "aucune valeur"
        : $"min {channel.Format(stats.Min)} · moy. {channel.Format(stats.Average)} · max {channel.Format(stats.Max)}";

    [ObservableProperty]
    private string _valueText = "—";

    [ObservableProperty]
    private bool _isFocused;
}

/// <summary>Page « Trajets » : trajets enregistrés, résumé et relecture des mesures.</summary>
public sealed partial class TripsViewModel : ObservableObject
{
    private static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr-FR");
    private const double TickSeconds = 0.1;

    private readonly TripStore _store = new();
    private readonly Func<string, string, bool> _confirm;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(TickSeconds) };
    private TripRecording? _trip;

    public TripsViewModel()
        : this((message, title) =>
            MessageBox.Show(message, title, MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes)
    {
    }

    public TripsViewModel(Func<string, string, bool> confirm)
    {
        _confirm = confirm;
        _timer.Tick += (_, _) => Advance();
    }

    public ObservableCollection<TripRow> Trips { get; } = [];

    public ObservableCollection<TripChannelTile> Tiles { get; } = [];

    public ObservableCollection<LabeledValue> Facts { get; } = [];

    public ObservableCollection<string> Alerts { get; } = [];

    /// <summary>Analyse automatique du trajet choisi.</summary>
    public ObservableCollection<TripFinding> Findings { get; } = [];

    /// <summary>Contrôles que l'analyse n'a pas pu faire, avec la raison.</summary>
    public ObservableCollection<string> NotChecked { get; } = [];

    [ObservableProperty]
    private string _diagnosisTitle = "";

    /// <summary>Niveau du point le plus grave (pour la couleur du titre) ; null si rien n'a pu être contrôlé.</summary>
    [ObservableProperty]
    private FindingLevel? _diagnosisLevel;

    [ObservableProperty]
    private bool _hasNotChecked;

    public string Folder => _store.Folder;

    public IReadOnlyList<int> Speeds { get; } = [1, 5, 20, 60];

    /// <summary>Fenêtre du graphique de relecture (secondes avant l'instant choisi).</summary>
    public IReadOnlyList<int> WindowOptions { get; } = [30, 60, 120, 300];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    [NotifyCanExecuteChangedFor(nameof(DeleteCommand), nameof(ExportCsvCommand), nameof(PlayPauseCommand))]
    private TripRow? _selected;

    public bool HasSelection => Selected is not null;

    [ObservableProperty]
    private bool _isEmpty;

    [ObservableProperty]
    private double _duration;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PositionText))]
    private double _position;

    public string PositionText =>
        $"{Clock(Position)} / {Clock(Duration)}";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PlayLabel))]
    private bool _isPlaying;

    public string PlayLabel => IsPlaying ? "⏸  Pause" : "▶  Lecture";

    [ObservableProperty]
    private int _speed = 5;

    [ObservableProperty]
    private int _windowSeconds = 60;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFocus))]
    private TripChannelTile? _focused;

    public bool HasFocus => Focused is not null;

    /// <summary>Le trajet entier de la mesure choisie.</summary>
    [ObservableProperty]
    private SeriesBuffer? _overviewSeries;

    /// <summary>La mesure choisie jusqu'à l'instant de relecture.</summary>
    [ObservableProperty]
    private SeriesBuffer? _replaySeries;

    [ObservableProperty]
    private int _revision;

    [ObservableProperty]
    private string? _message;

    public void OnNavigatedTo() => Reload();

    public void OnNavigatedFrom() => IsPlaying = false;

    private void Reload()
    {
        var path = Selected?.File.Path;
        Trips.Clear();
        foreach (var file in _store.List())
            Trips.Add(new TripRow(file));
        IsEmpty = Trips.Count == 0;
        Selected = Trips.FirstOrDefault(t => t.File.Path == path) ?? Trips.FirstOrDefault();
    }

    partial void OnSelectedChanged(TripRow? value)
    {
        IsPlaying = false;
        Tiles.Clear();
        Facts.Clear();
        Alerts.Clear();
        Findings.Clear();
        NotChecked.Clear();
        HasNotChecked = false;
        DiagnosisLevel = null;
        DiagnosisTitle = "";
        Focused = null;
        OverviewSeries = ReplaySeries = null;
        Message = null;
        _trip = value?.File.Trip;
        if (value is null || _trip is null)
            return;

        var summary = value.File.Summary;
        Facts.Add(new LabeledValue("Durée", summary.DurationText));
        if (summary.DistanceKm is { } km)
            Facts.Add(new LabeledValue("Distance", $"{km.ToString(km < 10 ? "N1" : "N0", Fr)} km"));
        if (summary.AverageSpeed is { } avg)
            Facts.Add(new LabeledValue("Vitesse moyenne", $"{avg.ToString("N0", Fr)} km/h"));
        if (summary.MaxSpeed is { } vmax)
            Facts.Add(new LabeledValue("Vitesse maxi", $"{vmax.ToString("N0", Fr)} km/h"));
        if (summary.MaxRpm is { } rpm)
            Facts.Add(new LabeledValue("Régime maxi", $"{rpm.ToString("N0", Fr)} tr/min"));
        if (summary.MaxCoolant is { } t)
            Facts.Add(new LabeledValue("Température moteur maxi", $"{t.ToString("N0", Fr)} °C"));
        if (summary.MinVoltage is { } u)
            Facts.Add(new LabeledValue("Tension mini", $"{u.ToString("N1", Fr)} V"));
        foreach (var alert in summary.Alerts)
            Alerts.Add(alert);

        var diagnosis = TripAnalyzer.Analyze(_trip);
        foreach (var finding in diagnosis.Findings)
            Findings.Add(finding);
        foreach (var item in diagnosis.NotChecked)
            NotChecked.Add(item);
        HasNotChecked = NotChecked.Count > 0;
        DiagnosisLevel = diagnosis.Level;
        DiagnosisTitle = diagnosis.Title;

        for (var i = 0; i < _trip.Channels.Count; i++)
        {
            var channel = _trip.Channels[i];
            Tiles.Add(new TripChannelTile(channel, i, summary.Channels.FirstOrDefault(s => s.Channel.Pid == channel.Pid)));
        }

        Duration = _trip.DurationSeconds;
        Position = 0;
        Focus(Tiles.FirstOrDefault(t => t.Channel.Pid == 0x0D) ?? Tiles.FirstOrDefault());
        Refresh();
    }

    partial void OnPositionChanged(double value) => Refresh();

    partial void OnWindowSecondsChanged(int value) => Refresh();

    partial void OnIsPlayingChanged(bool value)
    {
        if (value)
            _timer.Start();
        else
            _timer.Stop();
    }

    // ------------------------------------------------------------------ commandes

    [RelayCommand]
    private void Focus(TripChannelTile? tile)
    {
        if (Focused is not null)
            Focused.IsFocused = false;
        Focused = tile;
        if (tile is null || _trip is null)
            return;

        tile.IsFocused = true;
        var overview = new SeriesBuffer(Math.Max(Duration, 1) + 60);
        foreach (var (s, v) in _trip.Points(tile.Index))
            overview.Add(s, v);
        OverviewSeries = overview;
        Refresh();
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void PlayPause()
    {
        if (!IsPlaying && Position >= Duration - 0.01)
            Position = 0;
        IsPlaying = !IsPlaying;
    }

    [RelayCommand]
    private void Rewind()
    {
        Position = 0;
    }

    private void Advance()
    {
        var next = Position + TickSeconds * Speed;
        if (next >= Duration)
        {
            Position = Duration;
            IsPlaying = false;
            return;
        }

        Position = next;
    }

    /// <summary>Met à jour les valeurs des tuiles et le graphique de relecture à l'instant choisi.</summary>
    private void Refresh()
    {
        if (_trip is null)
            return;

        foreach (var tile in Tiles)
        {
            tile.ValueText = _trip.ValueAt(tile.Index, Position) is { } v ? tile.Channel.Format(v) : "—";
        }

        if (Focused is { } focused)
        {
            var replay = new SeriesBuffer(WindowSeconds + 10);
            var from = Position - WindowSeconds - 5;
            foreach (var (s, v) in _trip.Points(focused.Index))
            {
                if (s > Position)
                    break;
                if (s >= from)
                    replay.Add(s, v);
            }

            ReplaySeries = replay;
        }

        OnPropertyChanged(nameof(PositionText));
        Revision++;
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void Delete()
    {
        if (Selected is not { } row)
            return;
        if (!_confirm($"Supprimer le trajet du {row.DateText} ?\n\nLe fichier sera mis à la Corbeille.", "Supprimer le trajet"))
            return;

        try
        {
            if (File.Exists(row.File.Path))
                RecycleBin.Send(row.File.Path);
            Selected = null;
            Reload();
            Message = "Trajet placé dans la Corbeille.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Message = "Impossible de supprimer le fichier : " + ex.Message;
        }
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void ExportCsv()
    {
        if (_trip is null)
            return;

        var dialog = new SaveFileDialog
        {
            Title = "Exporter le trajet",
            Filter = "Fichier CSV (Excel)|*.csv",
            FileName = $"checkcar-trajet-{_trip.Start:yyyyMMdd-HHmm}.csv",
        };
        if (dialog.ShowDialog() != true)
            return;

        try
        {
            File.WriteAllText(dialog.FileName, _trip.ToCsv(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            Message = $"Exporté : {Path.GetFileName(dialog.FileName)}.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Message = "Impossible d'écrire le fichier : " + ex.Message;
        }
    }

    /// <summary>Ajoute (ou remplace) les trajets de démonstration, pour voir l'analyse sans voiture.</summary>
    [RelayCommand]
    private void AddDemoTrips()
    {
        try
        {
            var start = DateTime.Today.AddHours(8);
            string? first = null;
            for (var i = 0; i < TripScenarios.All.Count; i++)
            {
                var scenario = TripScenarios.All[i];
                var path = _store.SaveAs(scenario.Build(start.AddMinutes(-30 * i)), scenario.Id);
                first ??= path;
            }

            Selected = null;
            Reload();
            Selected = Trips.FirstOrDefault(t => t.File.Path == first) ?? Selected;
            Message = $"{TripScenarios.All.Count} trajets de démonstration ajoutés (fichiers « demo-… » du dossier des trajets).";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Message = "Impossible d'écrire les trajets de démonstration : " + ex.Message;
        }
    }

    [RelayCommand]
    private void OpenFolder()
    {
        Directory.CreateDirectory(Folder);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{Folder}\"") { UseShellExecute = true });
    }

    private static string Clock(double seconds)
    {
        var span = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return span.TotalHours >= 1 ? span.ToString(@"h\:mm\:ss") : span.ToString(@"mm\:ss");
    }
}
