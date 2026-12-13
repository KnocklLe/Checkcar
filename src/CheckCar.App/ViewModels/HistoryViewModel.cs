using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Windows;
using CheckCar.App.Services;
using CheckCar.Core.Checkup;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CheckCar.App.ViewModels;

/// <summary>Un check-up dans la liste de l'historique.</summary>
public sealed partial class HistoryRow(HistoryEntry entry) : ObservableObject
{
    /// <summary>Check-up choisi comme référence « bon état » de ce véhicule.</summary>
    [ObservableProperty]
    private bool _isReference;

    private static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr-FR");

    public HistoryEntry Entry => entry;

    public CheckupReport Report => entry.Report;

    public string DateText => Report.Date.ToString("dd/MM/yyyy · HH'h'mm", Fr);

    public string Title => Report.VehicleTitle;

    public CheckupVerdict Verdict => Report.Verdict;

    public string VerdictTitle => Report.VerdictTitle;

    public string DetailText
    {
        get
        {
            var parts = new List<string>();
            if (Report.Purchase is { } purchase)
                parts.Add($"Avant achat : {purchase.VerdictTitle.ToLowerInvariant()}");
            parts.AddRange(
            [
                !Report.CodesRead ? "codes non lus"
                    : Report.Codes.Count == 0 ? "aucun code"
                    : Report.Codes.Count == 1 ? "1 code" : $"{Report.Codes.Count} codes",
            ]);
            if (Report.Input.OdometerKm is { } km)
                parts.Add($"{km.ToString("N0", Fr)} km");
            if (Report.Vehicle.Vin is { } vin)
                parts.Add(vin);
            return string.Join(" · ", parts);
        }
    }

    /// <summary>Recherche par immatriculation, n° de châssis, constructeur ou remarques.</summary>
    public bool Matches(string filter)
    {
        if (string.IsNullOrWhiteSpace(filter))
            return true;

        var f = filter.Trim();
        // Les plaques s'écrivent avec ou sans tirets/espaces : on compare sans.
        static string Compact(string s) => new(s.Where(char.IsLetterOrDigit).ToArray());

        return new[] { Report.Input.Plate, Report.Vehicle.Vin, Report.Vehicle.Manufacturer, Report.Input.Notes }
            .Any(s => s is not null &&
                      (s.Contains(f, StringComparison.OrdinalIgnoreCase) ||
                       (Compact(f).Length > 0 && Compact(s).Contains(Compact(f), StringComparison.OrdinalIgnoreCase))));
    }
}

/// <summary>Un choix de la liste « Comparer avec » (null : comparaison automatique).</summary>
public sealed record CompareOption(string Text, HistoryRow? Row);

/// <summary>Page « Historique » : check-ups enregistrés, détail, export PDF, suppression.</summary>
public sealed partial class HistoryViewModel : ObservableObject
{
    private static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr-FR");

    private readonly CheckupHistory _history = new();
    private readonly CheckupReferenceStore _references = new();
    private List<HistoryRow> _all = [];

    public ObservableCollection<HistoryRow> Entries { get; } = [];

    /// <summary>Autres check-ups du même véhicule, pour le suivi après réparation.</summary>
    public ObservableCollection<CompareOption> CompareOptions { get; } = [];

    [ObservableProperty]
    private CompareOption? _compareWith;

    [ObservableProperty]
    private bool _canCompare;

    public string ReferenceLabel => Selected?.IsReference == true
        ? "Ne plus utiliser comme référence"
        : "Utiliser comme référence (bon état)";

    public string Folder => _history.Folder;

    [ObservableProperty]
    private string _filter = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection), nameof(ReferenceLabel))]
    [NotifyCanExecuteChangedFor(nameof(ExportPdfCommand), nameof(DeleteCommand), nameof(ToggleReferenceCommand))]
    private HistoryRow? _selected;

    [ObservableProperty]
    private ReportSummary? _summary;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ExportPdfCommand))]
    private bool _isBusy;

    [ObservableProperty]
    private bool _isEmpty;

    [ObservableProperty]
    private bool _noMatch;

    [ObservableProperty]
    private string? _countText;

    [ObservableProperty]
    private string? _statusMessage;

    [ObservableProperty]
    private string? _errorMessage;

    public bool HasSelection => Selected is not null;

    /// <summary>À chaque ouverture de la page : relit le dossier (un check-up a pu être ajouté).</summary>
    public void OnNavigatedTo() => _ = ReloadAsync();

    [RelayCommand]
    private Task RefreshAsync() => ReloadAsync();

    private async Task ReloadAsync()
    {
        var selectedPath = Selected?.Entry.Path;
        IsBusy = true;
        try
        {
            var entries = await Task.Run(_history.List);
            _all = entries.Select(e => new HistoryRow(e)).ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _all = [];
            ErrorMessage = "Impossible de lire l'historique : " + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }

        MarkReferences();
        ApplyFilter(selectedPath);
    }

    partial void OnFilterChanged(string value) => ApplyFilter(Selected?.Entry.Path);

    partial void OnSelectedChanged(HistoryRow? value)
    {
        StatusMessage = null;
        _rebuilding = true;
        try
        {
            CompareOptions.Clear();
            if (value is not null)
            {
                CompareOptions.Add(new CompareOption("Automatique (référence et check-up précédent)", null));
                foreach (var other in _all.Where(r => r != value && CheckupComparer.SameVehicle(r.Report, value.Report) == true))
                {
                    var text = $"Check-up du {other.Report.Date.ToString("dd/MM/yyyy · HH'h'mm", Fr)}"
                               + (other.IsReference ? " (référence)" : "") + $" · {other.VerdictTitle.ToLowerInvariant()}";
                    CompareOptions.Add(new CompareOption(text, other));
                }
            }

            CanCompare = CompareOptions.Count > 1;
            CompareWith = CompareOptions.FirstOrDefault();
        }
        finally
        {
            _rebuilding = false;
        }

        BuildSummary();
    }

    /// <summary>Vrai pendant la reconstruction de la liste « Comparer avec » (évite de recalculer le bilan à chaque ligne).</summary>
    private bool _rebuilding;

    partial void OnCompareWithChanged(CompareOption? value)
    {
        if (!_rebuilding)
            BuildSummary();
    }

    /// <summary>Bilan du check-up choisi, avec la comparaison demandée (ou les comparaisons automatiques).</summary>
    private void BuildSummary()
    {
        if (Selected is not { } row)
        {
            Summary = null;
            return;
        }

        IReadOnlyList<CheckupComparison> comparisons;
        try
        {
            comparisons = CompareWith?.Row is { } other
                ? [CheckupComparer.Compare(other.Report, row.Report, other.IsReference ? ComparisonKind.Reference : ComparisonKind.Repair)]
                : CheckupComparer.Automatic(row.Report, row.Entry.Path, _all.Select(r => r.Entry).ToList(), _references);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            comparisons = [];
        }

        Summary = new ReportSummary(row.Report) { Comparisons = comparisons.Select(c => new ComparisonSummary(c)).ToList() };
    }

    private void MarkReferences()
    {
        foreach (var row in _all)
            row.IsReference = _references.IsReference(row.Entry);
        OnPropertyChanged(nameof(ReferenceLabel));
    }

    /// <summary>Choisit (ou retire) ce check-up comme référence « bon état » du véhicule.</summary>
    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void ToggleReference()
    {
        if (Selected is not { } row)
            return;

        ErrorMessage = null;
        if (CheckupComparer.VehicleKey(row.Report) is not { } key)
        {
            ErrorMessage = "Ce check-up n'a ni numéro de châssis ni immatriculation : impossible de le rattacher au véhicule.";
            return;
        }

        try
        {
            if (row.IsReference)
            {
                _references.Remove(key);
                StatusMessage = "Ce check-up n'est plus la référence du véhicule.";
            }
            else
            {
                if (row.Report.Verdict != CheckupVerdict.Good || !row.Report.EngineRunning)
                {
                    var answer = MessageBox.Show(
                        "Une référence se fait quand la voiture va bien, moteur chaud au ralenti : les check-ups suivants " +
                        "seront comparés à celui-ci.\n\n" +
                        (row.Report.Verdict != CheckupVerdict.Good ? "Ce check-up signale des points à surveiller ou à traiter. " : "") +
                        (!row.Report.EngineRunning ? "Le moteur ne tournait pas : les mesures ne pourront pas être comparées. " : "") +
                        "\n\nL'utiliser quand même comme référence ?",
                        "Référence « bon état »", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
                    if (answer != MessageBoxResult.Yes)
                        return;
                }

                _references.Set(key, row.Entry.Path);
                StatusMessage = "Référence enregistrée : les prochains check-ups de ce véhicule y seront comparés.";
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ErrorMessage = "Impossible d'enregistrer la référence : " + ex.Message;
            return;
        }

        var message = StatusMessage;
        MarkReferences();
        OnSelectedChanged(row);
        StatusMessage = message;
    }

    private void ApplyFilter(string? keepPath)
    {
        var shown = _all.Where(r => r.Matches(Filter)).ToList();
        Entries.Clear();
        foreach (var row in shown)
            Entries.Add(row);

        IsEmpty = _all.Count == 0;
        NoMatch = !IsEmpty && shown.Count == 0;
        CountText = _all.Count switch
        {
            0 => null,
            1 => "1 check-up enregistré",
            _ when shown.Count == _all.Count => $"{_all.Count} check-ups enregistrés",
            _ => $"{shown.Count} sur {_all.Count} check-ups",
        };

        Selected = shown.FirstOrDefault(r => r.Entry.Path == keepPath) ?? shown.FirstOrDefault();
    }

    private bool CanExport() => Selected is not null && !IsBusy;

    [RelayCommand(CanExecute = nameof(CanExport))]
    private async Task ExportPdfAsync()
    {
        if (Selected is null)
            return;

        IsBusy = true;
        ErrorMessage = null;
        try
        {
            var path = await ReportExport.ExportPdfAsync(Selected.Report);
            if (path is not null)
                StatusMessage = $"Rapport PDF enregistré : {path}";
        }
        catch (IOException ex)
        {
            ErrorMessage = "Le PDF n'a pas pu être enregistré (est-il ouvert dans un autre programme ?) : " + ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private void Delete()
    {
        var row = Selected;
        if (row is null)
            return;

        var answer = MessageBox.Show(
            $"Supprimer le check-up du {row.DateText.Replace(" · ", " à ")} ({row.Title}) ?\n\n" +
            "Le fichier sera placé dans la Corbeille de Windows : vous pourrez le récupérer si besoin.",
            "Supprimer de l'historique",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question,
            MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes)
            return;

        try
        {
            RecycleBin.Send(row.Entry.Path);
        }
        catch (IOException ex)
        {
            ErrorMessage = ex.Message;
            return;
        }

        // On sélectionne le check-up suivant (ou le précédent s'il s'agissait du dernier).
        var index = Entries.IndexOf(row);
        var next = index + 1 < Entries.Count ? Entries[index + 1] : index > 0 ? Entries[index - 1] : null;
        _all.Remove(row);
        ErrorMessage = null;
        ApplyFilter(next?.Entry.Path);
        StatusMessage = "Check-up placé dans la Corbeille.";
    }

    [RelayCommand]
    private void OpenFolder()
    {
        try
        {
            Directory.CreateDirectory(Folder);
            ReportExport.Open(Folder);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ErrorMessage = "Impossible d'ouvrir le dossier : " + ex.Message;
        }
    }
}
