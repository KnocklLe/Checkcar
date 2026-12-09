using System.IO;
using System.Runtime.InteropServices;

namespace CheckCar.App.Services;

/// <summary>Envoie un fichier à la Corbeille de Windows (récupérable), plutôt que de le supprimer définitivement.</summary>
internal static class RecycleBin
{
    private const uint FoDelete = 3;
    private const ushort FofSilent = 0x0004;
    private const ushort FofNoConfirmation = 0x0010;
    private const ushort FofAllowUndo = 0x0040;
    private const ushort FofNoErrorUi = 0x0400;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ShFileOpStruct
    {
        public IntPtr Hwnd;
        public uint Func;
        public string From;
        public string? To;
        public ushort Flags;
        public int AnyOperationsAborted;
        public IntPtr NameMappings;
        public string? ProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperation(ref ShFileOpStruct op);

    public static void Send(string path)
    {
        var op = new ShFileOpStruct
        {
            Func = FoDelete,
            From = Path.GetFullPath(path) + "\0\0", // liste terminée par deux zéros
            Flags = FofAllowUndo | FofNoConfirmation | FofSilent | FofNoErrorUi,
        };

        var result = SHFileOperation(ref op);
        if (result != 0 || op.AnyOperationsAborted != 0)
            throw new IOException($"Windows n'a pas pu placer le fichier dans la Corbeille (code {result}).");
    }
}
