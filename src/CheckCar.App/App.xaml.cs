using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace CheckCar.App;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        DispatcherUnhandledException += OnUnhandledException;
        ApplyChartPalette(IsWindowsDarkTheme());
        base.OnStartup(e);
    }

    /// <summary>
    /// Couleurs des graphiques, choisies pour chaque thème (et non inversées automatiquement) :
    /// fond, encre principale et secondaire, grille fine, ligne de base, couleur de la série.
    /// </summary>
    private void ApplyChartPalette(bool dark)
    {
        void Set(string key, string hex)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            brush.Freeze();
            Resources[key] = brush;
        }

        if (dark)
        {
            Set("ChartSurfaceBrush", "#191919");
            Set("ChartTooltipBrush", "#262626");
            Set("ChartSeriesBrush", "#338CED");
            Set("ChartMutedBrush", "#9C9C9C");
            Set("ChartGridBrush", "#303030");
            Set("ChartAxisBrush", "#474747");
            Set("ChartTextBrush", "#EFEFEF");
            Set("ChartTextMutedBrush", "#9C9C9C");
            Set("OkTextBrush", "#6CCB5F");
            Set("WarnTextBrush", "#FCE100");
            Set("DangerTextBrush", "#FF99A4");
        }
        else
        {
            Set("ChartSurfaceBrush", "#FFFFFF");
            Set("ChartTooltipBrush", "#FFFFFF");
            Set("ChartSeriesBrush", "#257DE0");
            Set("ChartMutedBrush", "#666666");
            Set("ChartGridBrush", "#E7E7E7");
            Set("ChartAxisBrush", "#C2C2C2");
            Set("ChartTextBrush", "#191919");
            Set("ChartTextMutedBrush", "#666666");
            Set("OkTextBrush", "#0F7B0F");
            Set("WarnTextBrush", "#9D5D00");
            Set("DangerTextBrush", "#C42B1C");
        }
    }

    private static bool IsWindowsDarkTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return key?.GetValue("AppsUseLightTheme") is int light && light == 0;
        }
        catch (System.Security.SecurityException)
        {
            return false;
        }
    }

    private static void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        MessageBox.Show(
            "Une erreur inattendue s'est produite :\n\n" + e.Exception.Message,
            "CheckCar",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        e.Handled = true;
    }
}
