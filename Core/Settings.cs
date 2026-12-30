using System;
using System.IO;
using System.Text.Json;
using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace Lupik.Core;

/// <summary>User preferences, stored in %AppData%\Lupik\settings.json.</summary>
public class Settings
{
    /// <summary>Opens the preview of the file selected in Explorer/Desktop (and closes it). Null = off.</summary>
    public KeyCombo? PreviewKey { get; set; } = KeyCombo.DefaultPreview;

    /// <summary>Win+Shift+S opens Lupik's own region capture instead of Windows Snipping Tool.</summary>
    public bool ScreenCaptureEnabled { get; set; } = true;
    /// <summary>Last window/rectangle mode; fullscreen, lasso and scrolling captures are one-shot choices.</summary>
    public string ScreenCaptureMode { get; set; } = "Region";

    /// <summary>PDF thumbnails in Explorer: null = not chosen yet (enabled by default on startup), false = user turned it off.</summary>
    public bool? PdfThumbnailsEnabled { get; set; }

    /// <summary>Close the preview when another app comes to the front.</summary>
    public bool CloseOnFocusLoss { get; set; }

    /// <summary>New pinned previews use the last chosen always-on-top mode.</summary>
    public bool PinnedOnTop { get; set; } = true;

    /// <summary>Size of the preview window, 0.6–1 of the default.</summary>
    public double WindowScale { get; set; } = 1.0;

    /// <summary>Audio and video start playing as soon as they open.</summary>
    public bool AutoplayMedia { get; set; } = true;

    /// <summary>The strip of the folder's images under a picture (T).</summary>
    public bool ShowFilmstrip { get; set; } = true;

    /// <summary>Look for a new version on GitHub (at start and every few hours).</summary>
    public bool CheckForUpdates { get; set; } = true;

    /// <summary>Printer used last time (preselected in the print dialog, like Chrome).</summary>
    public string? LastPrinter { get; set; }

    /// <summary>"auto" = the Windows display language (if Lupik has it), or a language code like "de".</summary>
    public string Language { get; set; } = "auto";

    /// <summary>Lupik's accent color ("#RRGGBB"), "system" = Windows' accent; null = the original gold.</summary>
    public string? AccentColor { get; set; }

    /// <summary>"dark", "light" or "system" (follows Windows' app mode).</summary>
    public string Theme { get; set; } = "dark";

    /// <summary>Behind the preview window: "none", "mica" or "acrylic" (Windows 11).</summary>
    public string Backdrop { get; set; } = "none";

    /// <summary>Behind pictures: "theme", "checker", "black" or "white" (B).</summary>
    public string ImageBackground { get; set; } = "theme";

    /// <summary>Markdown opens as a document (true) or as its source (false); M switches.</summary>
    public bool MarkdownRendered { get; set; } = true;

    /// <summary>The preview remembers its size and place separately for each kind of file.</summary>
    public bool RememberBounds { get; set; } = true;

    /// <summary>Size and place per kind of file ("image", "pdf", ...), in DIPs.</summary>
    public Dictionary<string, SavedBounds> WindowBounds { get; set; } = new();

    // Older settings files: migrated in Load
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? SpaceInExplorer { get; set; }

    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Lupik", "settings.json");

    public static Settings Current { get; private set; } = Load();

    public static event Action? Changed;

    private static Settings Load()
    {
        try
        {
            // The app used to be called QuickPeek: carry its settings over once
            string old = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "QuickPeek", "settings.json");
            if (!File.Exists(FilePath) && File.Exists(old))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                File.Copy(old, FilePath);
            }

            if (File.Exists(FilePath))
                return Migrate(JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new Settings());
        }
        catch (Exception ex)
        {
            App.Log($"[Settings] Could not read settings, using defaults: {ex.Message}");
        }
        return new Settings();
    }

    private static Settings Migrate(Settings s)
    {
        s.ScreenCaptureMode=ScreenshotModes.Restore(s.ScreenCaptureMode).ToString();
        if (s.SpaceInExplorer == false) s.PreviewKey = null;
        s.SpaceInExplorer = null;
        s.WindowScale = Math.Clamp(s.WindowScale, 0.6, 1.0);
        return s;
    }

    public static void Update(Action<Settings> change)
    {
        change(Current);
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(Current, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch (Exception ex)
        {
            App.Log($"[Settings] Could not save settings: {ex.Message}");
        }
        Changed?.Invoke();
    }
}

/// <summary>A window rectangle in DIPs.</summary>
public record SavedBounds(double Left, double Top, double Width, double Height);
