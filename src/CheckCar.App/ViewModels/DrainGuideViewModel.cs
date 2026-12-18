using System.Collections.ObjectModel;
using System.Globalization;
using CheckCar.App.Services;
using CheckCar.Core.Checkup;
using CheckCar.Core.Electrical;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CheckCar.App.ViewModels;

/// <summary>Point à cocher du guide (retenu dans le carnet).</summary>
public sealed partial class GuideItemViewModel(GuideItem item, DrainGuideViewModel owner) : ObservableObject
{
    public string Id => item.Id;

    public string Text => item.Text;

    public string? Help => item.Help;

    public bool HasHelp => !string.IsNullOrEmpty(item.Help);

    [ObservableProperty]
    private bool _isChecked;

    partial void OnIsCheckedChanged(bool value) => owner.SetChecked(Id, value);
}

/// <summary>Étape du guide.</summary>
public sealed class GuideStepViewModel(GuideStep step, DrainGuideViewModel owner)
{
    public int Number => step.Number;

    public string Title => $"{step.Number}. {step.Title}";

    public string Intro => step.Intro;

    public IReadOnlyList<GuideItemViewModel> Items { get; } = step.Items.Select(i => new GuideItemViewModel(i, owner)).ToList();

    public IReadOnlyList<string> Notes => step.Notes;

    public bool HasNotes => step.Notes.Count > 0;

    public bool IsAccessoriesStep => step.Number == 2;

    public bool IsCodesStep => step.Number == 4;

    public bool IsCurrentStep => step.Number == 5;
}

/// <summary>Équipement ajouté (case à cocher).</summary>
public sealed partial class AccessoryViewModel(string name, DrainGuideViewModel owner) : ObservableObject
{
    public string Name => name;

    [ObservableProperty]
    private bool _isChecked;

    partial void OnIsCheckedChanged(bool value) => owner.SetAccessory(Name, value);
}

/// <summary>Ligne de la liste des courants mesurés.</summary>
public sealed class CurrentRow(CurrentReading reading)
{
    private static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr-FR");

    public CurrentReading Reading { get; } = reading;

    public string WhenText => Reading.Time.ToLocalTime().ToString("ddd d MMM yyyy 'à' HH:mm", Fr);

    public string ValueText => Reading.Milliamps.ToString("0", Fr) + " mA";

    public string Details
    {
        get
        {
            var parts = new List<string>
            {
                Reading.Method switch
                {
                    CurrentMethod.ClampMeter => "pince ampèremétrique",
                    CurrentMethod.ExternalDevice => "appareil de mesure",
                    _ => "multimètre",
                },
            };
            parts.Add(Reading.MinutesAfterLocking is { } m ? $"{m.ToString("0", Fr)} min après la fermeture" : "délai après fermeture inconnu");
            if (!string.IsNullOrWhiteSpace(Reading.Note))
                parts.Add(Reading.Note.Trim());
            return string.Join(" · ", parts);
        }
    }

    public FindingLevel Level => Reading.Milliamps switch
    {
        > BatteryDrainAnalyzer.HighSleepMilliamps => FindingLevel.Danger,
        > BatteryDrainAnalyzer.NormalSleepMilliamps => FindingLevel.Warning,
        _ => FindingLevel.Ok,
    };
}

/// <summary>
/// Onglet « Recherche de fuite » : parcours guidé (ce qui est coché est retenu dans le carnet),
/// équipements ajoutés, et saisie du courant mesuré au multimètre ou à la pince.
/// </summary>
public sealed partial class DrainGuideViewModel : ObservableObject
{
    private static readonly CultureInfo Fr = CultureInfo.GetCultureInfo("fr-FR");

    private readonly BatteryLogViewModel _carnet;
    private bool _reloading;

    public DrainGuideViewModel(BatteryLogViewModel carnet)
    {
        _carnet = carnet;
        Steps = DrainGuide.Steps.Select(s => new GuideStepViewModel(s, this)).ToList();
        Procedure = DrainGuide.MultimeterProcedure.Select((text, i) => $"{i + 1}. {text}").ToList();
        _carnet.Changed += Reload;
        Session.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(VehicleSession.IsConnected) or nameof(VehicleSession.IsVehicleConnected))
            {
                OnPropertyChanged(nameof(IsConnected));
                ShowEcusCommand.NotifyCanExecuteChanged();
            }
        };
        Reload();
    }

    public VehicleSession Session { get; } = VehicleSession.Current;

    public bool IsConnected => Session.IsVehicleConnected;

    public IReadOnlyList<GuideStepViewModel> Steps { get; }

    public IReadOnlyList<string> Procedure { get; }

    public string ClampNote => DrainGuide.ClampNote;

    public string VehicleTitle => _carnet.Selected?.Title ?? "";

    public ObservableCollection<AccessoryViewModel> Accessories { get; } = [];

    [ObservableProperty]
    private string _newAccessoryText = "";

    // ------------------------------------------------------------------ courant mesuré

    public IReadOnlyList<Choice<CurrentMethod>> Methods { get; } =
    [
        new(CurrentMethod.Multimeter, "Multimètre (calibre 10 A)"),
        new(CurrentMethod.ClampMeter, "Pince ampèremétrique continue (DC)"),
    ];

    public IReadOnlyList<Choice<bool>> Units { get; } =
    [
        new(true, "A (ampères, l'écran affiche par exemple 0,03)"),
        new(false, "mA (milliampères, par exemple 30)"),
    ];

    [ObservableProperty]
    private string _currentText = "";

    [ObservableProperty]
    private bool _currentInAmps = true;

    [ObservableProperty]
    private CurrentMethod _currentMethod = CurrentMethod.Multimeter;

    [ObservableProperty]
    private string _minutesText = "";

    [ObservableProperty]
    private string _currentNote = "";

    public ObservableCollection<CurrentRow> Currents { get; } = [];

    public bool HasCurrents => Currents.Count > 0;

    [ObservableProperty]
    private string? _statusMessage;

    [ObservableProperty]
    private string? _errorMessage;

    /// <summary>Demande d'ouvrir la page « Tous les calculateurs ».</summary>
    public event Action? ShowEcusRequested;

    [RelayCommand(CanExecute = nameof(IsConnected))]
    private void ShowEcus() => ShowEcusRequested?.Invoke();

    [RelayCommand]
    private void AddCurrent()
    {
        ErrorMessage = null;
        StatusMessage = null;
        if (BatteryLogViewModel.ParseNumber(CurrentText) is not { } value || value < 0)
        {
            ErrorMessage = "Tapez la valeur lue sur l'appareil, par exemple 0,03 (en A) ou 30 (en mA).";
            return;
        }

        var milliamps = CurrentInAmps ? value * 1000 : value;
        if (milliamps > 20_000)
        {
            ErrorMessage = "Valeur trop grande pour une voiture fermée : vérifiez l'unité (A ou mA).";
            return;
        }

        double? minutes = null;
        if (!string.IsNullOrWhiteSpace(MinutesText))
        {
            if (BatteryLogViewModel.ParseNumber(MinutesText) is not { } m || m < 0 || m > 24 * 60)
            {
                ErrorMessage = "Tapez le nombre de minutes écoulées depuis la fermeture de la voiture (par exemple 45), ou laissez vide.";
                return;
            }

            minutes = m;
        }

        var reading = new CurrentReading
        {
            Time = DateTimeOffset.Now,
            Milliamps = Math.Round(milliamps, 1),
            Method = CurrentMethod,
            MinutesAfterLocking = minutes,
            Note = string.IsNullOrWhiteSpace(CurrentNote) ? null : CurrentNote.Trim(),
        };
        _carnet.Update(log =>
        {
            log.Currents.Add(reading);
            if (!log.CheckedGuideItems.Contains("measured"))
                log.CheckedGuideItems.Add("measured");
        });

        CurrentText = "";
        CurrentNote = "";
        StatusMessage = milliamps switch
        {
            > BatteryDrainAnalyzer.HighSleepMilliamps =>
                $"{milliamps.ToString("0", Fr)} mA noté : c'est élevé. Si la voiture était bien endormie, cherchez le circuit en retirant les fusibles un par un.",
            > BatteryDrainAnalyzer.NormalSleepMilliamps =>
                $"{milliamps.ToString("0", Fr)} mA noté : un peu au-dessus du repère courant. Vérifiez que la voiture était bien endormie.",
            _ => $"{milliamps.ToString("0", Fr)} mA noté : dans le repère courant. L'onglet « Analyse » en tient compte.",
        };
    }

    [RelayCommand]
    private void DeleteCurrent(CurrentRow? row)
    {
        if (row is null)
            return;
        _carnet.Update(log => log.Currents.Remove(row.Reading));
    }

    [RelayCommand]
    private void AddAccessory()
    {
        var name = NewAccessoryText.Trim();
        if (name.Length == 0)
            return;
        NewAccessoryText = "";
        if (Accessories.FirstOrDefault(a => string.Equals(a.Name, name, StringComparison.CurrentCultureIgnoreCase)) is { } existing)
        {
            existing.IsChecked = true;
            return;
        }

        _carnet.Update(log => log.Accessories.Add(name));
    }

    // ------------------------------------------------------------------ synchronisation avec le carnet

    internal void SetChecked(string id, bool on)
    {
        if (_reloading)
            return;
        _carnet.Update(log =>
        {
            log.CheckedGuideItems.RemoveAll(i => i == id);
            if (on)
                log.CheckedGuideItems.Add(id);
        }, refreshList: false);
    }

    internal void SetAccessory(string name, bool on)
    {
        if (_reloading)
            return;
        _carnet.Update(log =>
        {
            log.Accessories.RemoveAll(a => string.Equals(a, name, StringComparison.CurrentCultureIgnoreCase));
            if (on)
                log.Accessories.Add(name);
        });
    }

    private void Reload()
    {
        _reloading = true;
        try
        {
            var log = _carnet.Selected;
            var checkedItems = log?.CheckedGuideItems ?? [];
            foreach (var item in Steps.SelectMany(s => s.Items))
                item.IsChecked = checkedItems.Contains(item.Id);

            // Équipements : la liste proposée, plus ceux ajoutés par l'utilisateur.
            var chosen = log?.Accessories ?? [];
            var names = DrainGuide.CommonAccessories
                .Concat(chosen.Where(a => !DrainGuide.CommonAccessories.Contains(a, StringComparer.CurrentCultureIgnoreCase)))
                .ToList();
            if (!names.SequenceEqual(Accessories.Select(a => a.Name)))
            {
                Accessories.Clear();
                foreach (var name in names)
                    Accessories.Add(new AccessoryViewModel(name, this));
            }

            foreach (var a in Accessories)
                a.IsChecked = chosen.Contains(a.Name, StringComparer.CurrentCultureIgnoreCase);

            Currents.Clear();
            foreach (var c in (log?.Currents ?? []).OrderByDescending(c => c.Time))
                Currents.Add(new CurrentRow(c));
            OnPropertyChanged(nameof(HasCurrents));
            OnPropertyChanged(nameof(VehicleTitle));
        }
        finally
        {
            _reloading = false;
        }
    }
}
