using System.Diagnostics;
using System.IO;
using CheckCar.Core.Checkup;
using CheckCar.Reports;
using Microsoft.Win32;

namespace CheckCar.App.Services;

/// <summary>Export d'un check-up en PDF : choix du fichier, génération, ouverture.</summary>
public static class ReportExport
{
    /// <summary>Dernier dossier choisi (proposé à l'export suivant).</summary>
    private static string? _lastFolder;

    /// <summary>
    /// Demande où enregistrer le PDF, le crée puis l'ouvre.
    /// Renvoie le chemin du fichier, ou null si l'utilisateur a annulé.
    /// </summary>
    /// <exception cref="IOException">Fichier impossible à écrire (déjà ouvert dans un lecteur PDF, par exemple).</exception>
    public static async Task<string?> ExportPdfAsync(CheckupReport report)
    {
        var dialog = new SaveFileDialog
        {
            Title = "Enregistrer le rapport PDF",
            FileName = CheckupPdf.SuggestedFileName(report),
            DefaultExt = ".pdf",
            Filter = "Document PDF (*.pdf)|*.pdf",
            AddExtension = true,
            OverwritePrompt = true,
            InitialDirectory = _lastFolder ?? Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        };
        if (dialog.ShowDialog() != true)
            return null;

        var path = dialog.FileName;
        _lastFolder = Path.GetDirectoryName(path);

        try
        {
            // La mise en page prend un instant : on ne bloque pas la fenêtre.
            await Task.Run(() => CheckupPdf.Save(report, path));
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new IOException("Accès refusé à ce dossier : " + ex.Message, ex);
        }

        Open(path);
        return path;
    }

    /// <summary>Ouvre un fichier ou un dossier avec l'application prévue par Windows.</summary>
    public static void Open(string path)
    {
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or FileNotFoundException)
        {
            // Pas de lecteur PDF installé : le fichier est quand même enregistré.
        }
    }
}
