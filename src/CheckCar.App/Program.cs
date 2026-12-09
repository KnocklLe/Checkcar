using Velopack;

namespace CheckCar.App;

/// <summary>
/// Point d'entrée de l'application.
/// Velopack passe en premier : quand l'installateur lance CheckCar pour l'installer, le mettre à jour
/// ou le désinstaller, il fait son travail puis quitte. Le reste du temps, il ne fait rien.
/// </summary>
public static class Program
{
    [STAThread]
    public static void Main()
    {
        VelopackApp.Build().Run();

        var app = new App();
        app.InitializeComponent();
        app.Run();
    }
}
