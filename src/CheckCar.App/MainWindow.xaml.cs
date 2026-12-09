using System.ComponentModel;
using System.Windows;
using CheckCar.App.ViewModels;

namespace CheckCar.App;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        Loaded += async (_, _) =>
        {
            // Recherche discrète d'une nouvelle version (seulement si une adresse est réglée).
            if (DataContext is MainViewModel vm)
                await vm.Updates.CheckAtStartupAsync();
        };
    }

    /// <summary>À la fermeture : un trajet en cours d'enregistrement est sauvegardé.</summary>
    protected override void OnClosing(CancelEventArgs e)
    {
        base.OnClosing(e);
        if (DataContext is MainViewModel vm)
            vm.Live.FinishRecording();
    }
}
