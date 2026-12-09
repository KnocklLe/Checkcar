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
public sealed class HistoryRow(HistoryEntry entry)
{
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

/// <summary>Page « Historique » : check-ups enregistrés, détail, export PDF, suppression.</summary>
public sealed partial class HistoryViewModel : ObservableObject
{
    private readonly CheckupHistory _history = new();
    private List<HistoryRow> _all = [];

    public ObservableCollection<HistoryRow> Entries { get; } = [];

    public string Folder => _history.Folder;

    [ObservableProperty]
    private string _filter = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    [NotifyCanExecuteChangedFor(nameof(ExportPdfCommand), nameof(DeleteCommand))]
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

        ApplyFilter(selectedPath);
    }

    partial void OnFilterChanged(string value) => ApplyFilter(Selected?.Entry.Path);

    partial void OnSelectedChanged(HistoryRow? value)
    {
        Summary = value is null ? null : new ReportSummary(value.Report);
        StatusMessage = null;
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
