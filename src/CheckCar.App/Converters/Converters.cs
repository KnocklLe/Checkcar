using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using CheckCar.App.ViewModels;
using CheckCar.Core.Checkup;
using CheckCar.Core.Dtc;
using CheckCar.Core.Elm327;

namespace CheckCar.App.Converters;

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public bool Invert { get; set; }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var flag = value is true;
        return flag ^ Invert ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Visible si le nombre (ou la liste) n'est pas vide : masque les sections sans contenu.</summary>
public sealed class CountToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value switch
    {
        int n => n > 0 ? Visibility.Visible : Visibility.Collapsed,
        System.Collections.ICollection c => c.Count > 0 ? Visibility.Visible : Visibility.Collapsed,
        _ => Visibility.Collapsed,
    };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => value is not true;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => value is not true;
}

public sealed class NullToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is null || (value is string s && s.Length == 0) ? Visibility.Collapsed : Visibility.Visible;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// Compare une valeur d'énumération au nom donné en paramètre.
/// Renvoie un booléen (boutons radio) ou une visibilité (panneaux) selon la cible.
/// </summary>
public sealed class EnumMatchConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var match = value is not null && parameter is string name && value.ToString() == name;
        return targetType == typeof(Visibility)
            ? match ? Visibility.Visible : Visibility.Collapsed
            : match;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true && parameter is string name ? Enum.Parse(targetType, name) : Binding.DoNothing;
}

/// <summary>
/// Couleur d'un état (OK, info, à surveiller, à traiter), quel que soit son type
/// (niveau d'un point relevé, verdict, gravité d'un code…).
/// Paramètre : « Text » (texte, par défaut), « Mark » (pastille) ou « Background » (fond teinté).
/// </summary>
public sealed class StatusBrushConverter : IValueConverter
{
    private enum Status { Ok, Info, Warn, Danger }

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        var status = value switch
        {
            FindingLevel.Ok or ResultLevel.Ok or CheckupVerdict.Good or AdapterVerdict.Good or true => Status.Ok,
            FindingLevel.Warning or ResultLevel.Warning or CheckupVerdict.Watch or DtcSeverity.Moderate
                or AdapterVerdict.Limited => Status.Warn,
            FindingLevel.Danger or ResultLevel.Danger or CheckupVerdict.Repair or DtcSeverity.High
                or AdapterVerdict.Poor or false => Status.Danger,
            _ => Status.Info,
        };

        var key = (parameter as string, status) switch
        {
            ("Mark", Status.Ok) => "OkBrush",
            ("Mark", Status.Warn) => "WarnBrush",
            ("Mark", Status.Danger) => "DangerBrush",
            ("Mark", _) => "InfoBrush",
            ("Background", Status.Ok) => "SystemFillColorSuccessBackgroundBrush",
            ("Background", Status.Warn) => "SystemFillColorCautionBackgroundBrush",
            ("Background", Status.Danger) => "SystemFillColorCriticalBackgroundBrush",
            ("Background", _) => "SystemFillColorNeutralBackgroundBrush",
            (_, Status.Ok) => "OkTextBrush",
            (_, Status.Warn) => "WarnTextBrush",
            (_, Status.Danger) => "DangerTextBrush",
            _ => "TextFillColorSecondaryBrush",
        };
        return Application.Current.TryFindResource(key) as Brush ?? Brushes.Gray;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
