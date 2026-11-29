using System.Runtime.InteropServices;

namespace Glide.App.Platform;

/// <summary>Tells the shell that an item came back out of the Recycle Bin, so open File Explorer windows and the Recycle Bin window refresh.</summary>
internal static partial class RecycleBinShellNotifier
{
    private const int ShcneCreate = 0x00000002;
    private const int ShcneMkDir = 0x00000008;
    private const int ShcneUpdateDir = 0x00001000;
    private const uint ShcnfPathW = 0x0005;
    private const uint ShcnfFlushNoWait = 0x3000;

    [LibraryImport("shell32.dll", EntryPoint = "SHChangeNotify", StringMarshalling = StringMarshalling.Utf16)]
    private static partial void SHChangeNotify(int eventId, uint flags, string item1, nint item2);

    /// <summary>Notifies about the restored item and about the bin folder it left.</summary>
    public static void Notify(string restoredPath, bool isDirectory, string binFolder)
    {
        if (!OperatingSystem.IsWindows()) return;
        try
        {
            SHChangeNotify(isDirectory ? ShcneMkDir : ShcneCreate, ShcnfPathW | ShcnfFlushNoWait, restoredPath, 0);
            if (!string.IsNullOrEmpty(binFolder))
                SHChangeNotify(ShcneUpdateDir, ShcnfPathW | ShcnfFlushNoWait, binFolder, 0);
        }
        catch { /* the refresh is cosmetic; the restore itself already succeeded */ }
    }
}
