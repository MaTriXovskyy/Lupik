using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Lupik.Core;

/// <summary>
/// Registers Lupik's built-in PDF thumbnail provider (shell\LupikPdfThumb.dll) in HKCU so Windows Explorer
/// shows thumbnails of the first page of PDF files without needing admin rights or external PDF libraries.
/// </summary>
public static class PdfThumbnails
{
    public const string ClsidString = "{B8C5E3F2-9D04-4E7B-A6F1-4E20D3E958B7}";
    private const string ThumbHandlerGuid = "{E357FCCD-A995-4576-B01F-234630154E96}";
    private const string ClassName = "LupikPdfThumb.PdfThumbnailProvider";
    private const string AssemblyFullName = "LupikPdfThumb, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null";
    private const string RuntimeVersion = "v4.0.30319";
    private const string AssemblyVersionKey = "1.0.0.0";
    private const string ApprovedSubKey = @"Software\Microsoft\Windows\CurrentVersion\Shell Extensions\Approved";

    private const int SHCNE_ASSOCCHANGED = 0x08000000;

    private static readonly string[] AssociationKeys =
    {
        $@"Software\Classes\.pdf\ShellEx\{ThumbHandlerGuid}",
        $@"Software\Classes\SystemFileAssociations\.pdf\ShellEx\{ThumbHandlerGuid}",
    };

    private static string ClsidSubKey => $@"Software\Classes\CLSID\{ClsidString}";

    /// <summary>Stable path outside Velopack's versioned app-X.Y.Z folder so updates never break COM CodeBase.</summary>
    public static string InstallDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Lupik", "shell");

    public static string InstalledDllPath => Path.Combine(InstallDir, "LupikPdfThumb.dll");

    public static string BundledDllPath => Path.Combine(AppContext.BaseDirectory, "shell", "LupikPdfThumb.dll");

    public static bool IsAvailable => File.Exists(BundledDllPath) || File.Exists(InstalledDllPath);

    public static bool IsEnabled
    {
        get
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(AssociationKeys[0], false);
                return string.Equals(key?.GetValue(null) as string, ClsidString, StringComparison.OrdinalIgnoreCase)
                       && File.Exists(InstalledDllPath);
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>Enables or disables PDF thumbnails in Explorer for the current user (no admin required).</summary>
    public static bool Set(bool enabled)
    {
        try
        {
            if (enabled)
            {
                if (!InstallOrUpdateDll())
                    return false;

                WriteRegistration();
                NotifyShell();
                App.Log("[PdfThumbnails] Enabled PDF thumbnails in Explorer.");
                return true;
            }

            RemoveRegistration();
            TryDeleteInstallDir();
            NotifyShell();
            App.Log("[PdfThumbnails] Disabled PDF thumbnails in Explorer.");
            return true;
        }
        catch (Exception ex)
        {
            App.Log($"[PdfThumbnails] Could not change: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Called on startup: enables PDF thumbnails automatically on first run (when the setting is null),
    /// refreshes the copied DLL and CodeBase when enabled, and leaves them off if the user disabled them.
    /// </summary>
    public static void EnsureOnStartup()
    {
        try
        {
            CleanupOldBackups();

            bool? pref = Settings.Current.PdfThumbnailsEnabled;
            if (pref == false)
                return;

            if (pref == null)
            {
                if (!File.Exists(BundledDllPath))
                    return;

                if (Set(true))
                    Settings.Update(s => s.PdfThumbnailsEnabled = true);
                return;
            }

            if (File.Exists(BundledDllPath))
                InstallOrUpdateDll();

            if (File.Exists(InstalledDllPath))
                WriteRegistration();
        }
        catch (Exception ex)
        {
            App.Log($"[PdfThumbnails] EnsureOnStartup failed: {ex.Message}");
        }
    }

    /// <summary>Clears Explorer's thumbnail cache and restarts explorer.exe so old PDF icons update right away.</summary>
    public static void ClearCacheAndRestartExplorer()
    {
        try
        {
            NotifyShell();

            foreach (var proc in Process.GetProcessesByName("explorer"))
            {
                try
                {
                    proc.Kill();
                    proc.WaitForExit(3000);
                }
                catch { }
            }

            string cacheDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft", "Windows", "Explorer");

            if (Directory.Exists(cacheDir))
            {
                foreach (string db in Directory.GetFiles(cacheDir, "thumbcache_*.db"))
                {
                    try { File.Delete(db); } catch { }
                }
            }

            Process.Start(new ProcessStartInfo("explorer.exe") { UseShellExecute = true });
            App.Log("[PdfThumbnails] Cleared thumbnail cache and restarted Explorer.");
        }
        catch (Exception ex)
        {
            App.Log($"[PdfThumbnails] ClearCacheAndRestartExplorer failed: {ex.Message}");
            try { Process.Start(new ProcessStartInfo("explorer.exe") { UseShellExecute = true }); } catch { }
        }
    }

    private static bool InstallOrUpdateDll()
    {
        bool hasBundled = File.Exists(BundledDllPath);
        bool hasInstalled = File.Exists(InstalledDllPath);

        if (!hasBundled)
            return hasInstalled;

        if (hasInstalled && FilesMatch(BundledDllPath, InstalledDllPath))
            return true;

        Directory.CreateDirectory(InstallDir);
        try
        {
            File.Copy(BundledDllPath, InstalledDllPath, overwrite: true);
        }
        catch (IOException)
        {
            // Likely loaded inside dllhost.exe: move aside and copy the fresh DLL in place.
            string backup = $"{InstalledDllPath}.old.{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";
            File.Move(InstalledDllPath, backup);
            File.Copy(BundledDllPath, InstalledDllPath, overwrite: true);
        }
        catch (UnauthorizedAccessException)
        {
            string backup = $"{InstalledDllPath}.old.{DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";
            File.Move(InstalledDllPath, backup);
            File.Copy(BundledDllPath, InstalledDllPath, overwrite: true);
        }
        return true;
    }

    private static bool FilesMatch(string a, string b)
    {
        var ia = new FileInfo(a);
        var ib = new FileInfo(b);
        return ia.Length == ib.Length && ia.LastWriteTimeUtc == ib.LastWriteTimeUtc;
    }

    private static void WriteRegistration()
    {
        // CLR/mscoree.dll expects an unescaped file:/// URI — percent-encoding non-ASCII characters
        // (e.g. Polish letters in the username) causes CoCreateInstance to fail with 0x80070002.
        string codeBase = "file:///" + InstalledDllPath.Replace('\\', '/');

        using (var clsid = Registry.CurrentUser.CreateSubKey(ClsidSubKey, true))
        {
            clsid.SetValue(null, ClassName);
            clsid.SetValue("DisableProcessIsolation", 0, RegistryValueKind.DWord);
        }

        using (var inproc = Registry.CurrentUser.CreateSubKey($@"{ClsidSubKey}\InprocServer32", true))
        {
            inproc.SetValue(null, "mscoree.dll");
            inproc.SetValue("ThreadingModel", "Both");
            inproc.SetValue("Class", ClassName);
            inproc.SetValue("Assembly", AssemblyFullName);
            inproc.SetValue("RuntimeVersion", RuntimeVersion);
            inproc.SetValue("CodeBase", codeBase);
        }

        using (var ver = Registry.CurrentUser.CreateSubKey($@"{ClsidSubKey}\InprocServer32\{AssemblyVersionKey}", true))
        {
            ver.SetValue("Class", ClassName);
            ver.SetValue("Assembly", AssemblyFullName);
            ver.SetValue("RuntimeVersion", RuntimeVersion);
            ver.SetValue("CodeBase", codeBase);
        }

        using (var approved = Registry.CurrentUser.CreateSubKey(ApprovedSubKey, true))
        {
            approved.SetValue(ClsidString, "Lupik PDF Thumbnail Provider");
        }

        foreach (string assoc in AssociationKeys)
        {
            using var key = Registry.CurrentUser.CreateSubKey(assoc, true);
            key.SetValue(null, ClsidString);
        }
    }

    private static void RemoveRegistration()
    {
        foreach (string assoc in AssociationKeys)
        {
            using var key = Registry.CurrentUser.OpenSubKey(assoc, false);
            if (string.Equals(key?.GetValue(null) as string, ClsidString, StringComparison.OrdinalIgnoreCase))
            {
                Registry.CurrentUser.DeleteSubKeyTree(assoc, throwOnMissingSubKey: false);
            }
        }

        Registry.CurrentUser.DeleteSubKeyTree(ClsidSubKey, throwOnMissingSubKey: false);

        using (var approved = Registry.CurrentUser.OpenSubKey(ApprovedSubKey, true))
        {
            approved?.DeleteValue(ClsidString, throwOnMissingValue: false);
        }

        using (var lupikKey = Registry.CurrentUser.OpenSubKey(@"Software\Lupik", true))
        {
            lupikKey?.DeleteValue("PdfThumbDebugLog", throwOnMissingValue: false);
        }
    }

    private static void CleanupOldBackups()
    {
        if (!Directory.Exists(InstallDir)) return;
        foreach (string old in Directory.GetFiles(InstallDir, "LupikPdfThumb.dll.old.*"))
        {
            try { File.Delete(old); } catch { }
        }
    }

    private static void TryDeleteInstallDir()
    {
        if (!Directory.Exists(InstallDir)) return;
        try { Directory.Delete(InstallDir, recursive: true); } catch { }
    }

    private static void NotifyShell()
    {
        try { SHChangeNotify(SHCNE_ASSOCCHANGED, 0, IntPtr.Zero, IntPtr.Zero); }
        catch { }
    }

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int wEventId, uint uFlags, IntPtr dwItem1, IntPtr dwItem2);
}
