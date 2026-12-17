using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace GameIndex.Core.Settings;

public sealed class AppSettings
{
    // Appearance
    public string Theme { get; set; } = "Dark";            // Dark | Light | System
    public string AccentColor { get; set; } = "#65D9FF";
    public string Language { get; set; } = "system";        // system | en | tr
    public bool TransparencyEnabled { get; set; } = true;   // false = solid, fully opaque windows
    public int OverlayOpacityPercent { get; set; } = 95;    // Settings / Details / Quick switch windows
    public int TransparencyPercent { get; set; } = 72;     // opacity of glass panels
    public string Backdrop { get; set; } = "Mica";         // Mica | MicaAlt | Acrylic | None
    public int BackgroundDimPercent { get; set; } = 10;      // uniform dimming of the artwork (0-90); the artwork keeps its own colours
    public string? CustomBackgroundImage { get; set; }
    public bool AnimationsEnabled { get; set; } = true;
    public int AnimationSpeedPercent { get; set; } = 100;
    public bool SidebarCompact { get; set; } = true;
    // Application
    public bool StartWithWindows { get; set; }
    public bool MinimizeToTray { get; set; }
    public bool HotkeyEnabled { get; set; } = true;        // global show/hide hotkey
    public string Hotkey { get; set; } = "Alt+G";
    public bool FloatingIconEnabled { get; set; } = true;
    public string FloatingMode { get; set; } = "desktop";   // desktop = only on the desktop (behind other apps) | always = on top of everything
    public int FloatingSize { get; set; } = 84;             // orb diameter in DIP
    public int FloatingOpacity { get; set; } = 92;          // percent
    public string FloatingStyle { get; set; } = "g_ref";    // g_ref | g_play | g_neon | g_gradient | g_orb | g_hex | g_shield | g_minimal | planet | crystal | star | atom | pad | ember
    public string FloatingAnimation { get; set; } = "classic"; // classic | breathe | float | flip | orbit | ripples | sparkle | jelly | off (static)
    public string CustomAppIcon { get; set; } = "";         // base name of an imported app/tray icon in Assets/CustomIcons ("" = built-in)
    public bool KeepRunningInBackground { get; set; } = true; // closing the window keeps tray + desktop icon + tracking alive
    public string StartupSound { get; set; } = "aurora";    // aurora | crystal | deep | pulse | retro | zen | off
    public int MaterialVisibility { get; set; } = 0;               // 0-100: how much of the Mica/Acrylic backdrop shows through the artwork layer
    public bool IntroAnimation { get; set; } = true;         // animated splash when GameIndex starts
    public string ArtFit { get; set; } = "fit";             // fit = whole image, aspect ratio kept | fill = crop to fill
    public int WindowRoundness { get; set; } = 2;           // 0 = square, 1 = slightly rounded, 2 = rounded (Windows 11 only)
    public bool FloatingHideWhenOpen { get; set; }          // hide the desktop icon while the main window is open  // draggable animated desktop icon
    public int FloatingX { get; set; } = int.MinValue;     // remembered position (int.MinValue = default corner)
    public int FloatingY { get; set; } = int.MinValue;
    public bool SoundsEnabled { get; set; } = true;
    public bool TaskbarJumpList { get; set; } = true;     // recent/favorite games in the taskbar right-click menu
    public bool AutoDetectGames { get; set; } = true;
    public int ScanIntervalMinutes { get; set; } = 15;
    public string DefaultLibraryView { get; set; } = "Carousel"; // Carousel | Grid | List | Banner  (also remembers the last view the user picked)
    /// <summary>0 = a file written before the setting existed. Used for one-time migrations of changed defaults.</summary>
    public int SettingsVersion { get; set; }
    public bool AutoMetadataRefresh { get; set; } = true;
    public List<string> ScanDirectories { get; set; } = new();
    // Data
    public string? BackupDirectory { get; set; }
    // Integrations (secrets are DPAPI-protected, never plain text)
    public string? SteamApiKeyProtected { get; set; }
    public string? SteamId64 { get; set; }
    public List<string> DisabledPlatforms { get; set; } = new();
}

public sealed class SettingsService
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly string _file;
    private readonly object _gate = new();
    public AppSettings Current { get; private set; } = new();
    public event Action? Changed;

    public SettingsService(string file) { _file = file; Load(); }

    /// <summary>
    /// Version 2: the artwork is no longer dimmed by 35 % and no longer 25 % see-through by default (that made every picture look dark and washed out).
    /// Only values still equal to the OLD defaults are moved to the new ones - a value the user chose on purpose is never touched.
    /// </summary>
    public static void MigrateDefaults(AppSettings s)
    {
        if (s.SettingsVersion < 2)
        {
            if (s.BackgroundDimPercent == 35) s.BackgroundDimPercent = 10;
            if (s.MaterialVisibility == 25) s.MaterialVisibility = 0;
            s.SettingsVersion = 2;
        }
    }

    public void Load()
    {
        try
        {
            if (File.Exists(_file))
                Current = JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(_file)) ?? new AppSettings();
            MigrateDefaults(Current);
        }
        catch (Exception ex)
        {
            Log.Error("Settings unreadable, using defaults", ex);
            try { File.Move(_file, _file + ".corrupt-" + DateTime.Now.ToString("yyyyMMddHHmmss"), true); } catch { }
            Current = new AppSettings();
        }
    }

    public void Save()
    {
        try
        {
            lock (_gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
                var tmp = _file + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(Current, Json));
                File.Move(tmp, _file, true);
            }
        }
        catch (Exception ex) { Log.Error("Could not save settings", ex); }
        Changed?.Invoke();
    }

    public string? GetSteamApiKey()
    {
        var p = Current.SteamApiKeyProtected;
        if (string.IsNullOrEmpty(p)) return null;
        try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(p), null, DataProtectionScope.CurrentUser)); }
        catch { return null; } // e.g. portable folder moved to another Windows user/PC: key must be re-entered
    }

    public void SetSteamApiKey(string? key)
    {
        Current.SteamApiKeyProtected = string.IsNullOrWhiteSpace(key) ? null :
            Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(key.Trim()), null, DataProtectionScope.CurrentUser));
        Save();
    }
}
