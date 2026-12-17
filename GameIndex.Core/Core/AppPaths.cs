namespace GameIndex.Core;

/// <summary>
/// Resolves every directory GameIndex uses. Portable layout:
///   GameIndex.exe   - small native launcher
///   Runtime\        - the application and all its dependencies (read-only)
///   Data\           - EVERYTHING the user creates: database, backups, settings, artwork, custom icons, cache, logs
/// The root is the folder that contains Runtime\; when the app is started from elsewhere (development, the previous flat layout) it is the folder of the executable.
/// Only if that folder is read-only does it fall back to %LocalAppData%\GameIndex (and says so in <see cref="Warning"/>).
/// </summary>
public sealed class AppPaths
{
    public string Root { get; private set; } = "";
    public bool IsPortable { get; private set; }
    public string? Warning { get; private set; }

    public string DataDir => Path.Combine(Root, "Data");
    public string BackupsDir => Path.Combine(DataDir, "Backups");
    public string CoversDir => Path.Combine(DataDir, "Assets", "Covers");
    public string BackgroundsDir => Path.Combine(DataDir, "Assets", "Backgrounds");
    public string IconsDir => Path.Combine(DataDir, "Assets", "Icons");
    /// <summary>User-imported icons (floating icon styles, app/tray icon). Inside the portable folder.</summary>
    public string CustomIconsDir => Path.Combine(DataDir, "Assets", "CustomIcons");
    public string SettingsDir => Path.Combine(DataDir, "Settings");
    public string CacheDir => Path.Combine(DataDir, "Cache");
    public string LogsDir => Path.Combine(DataDir, "Logs");
    public string DatabaseFile => Path.Combine(DataDir, "gameindex.db");
    public string SettingsFile => Path.Combine(SettingsDir, "settings.json");

    /// <summary>The portable root for an executable folder: the parent of "Runtime" in the packaged layout, otherwise the folder itself.</summary>
    public static string ResolveRoot(string baseDirectory)
    {
        var dir = baseDirectory.TrimEnd('\\', '/');
        if (string.Equals(Path.GetFileName(dir), "Runtime", StringComparison.OrdinalIgnoreCase))
        {
            var parent = Path.GetDirectoryName(dir);
            if (!string.IsNullOrEmpty(parent)) return parent;
        }
        return dir;
    }

    /// <summary>Folders the previous (flat) layout kept next to the executable, and where they live now.</summary>
    private static readonly (string Old, string New)[] LegacyFolders =
    [
        ("Settings", Path.Combine("Data", "Settings")), ("Cache", Path.Combine("Data", "Cache")), ("Logs", Path.Combine("Data", "Logs")),
        (Path.Combine("Assets", "Covers"), Path.Combine("Data", "Assets", "Covers")), (Path.Combine("Assets", "Backgrounds"), Path.Combine("Data", "Assets", "Backgrounds")),
        (Path.Combine("Assets", "Icons"), Path.Combine("Data", "Assets", "Icons")), (Path.Combine("Assets", "CustomIcons"), Path.Combine("Data", "Assets", "CustomIcons")),
    ];

    /// <summary>
    /// Moves user data of the previous layout into Data\ (never deletes anything the user has: files are moved, existing files in Data\ win). Returns what it moved, for the log.
    /// </summary>
    public static List<string> MigrateLegacyLayout(string root)
    {
        var moved = new List<string>();
        foreach (var (oldRel, newRel) in LegacyFolders)
        {
            try
            {
                var oldDir = Path.Combine(root, oldRel); var newDir = Path.Combine(root, newRel);
                if (!Directory.Exists(oldDir)) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(newDir)!);
                if (!Directory.Exists(newDir)) { Directory.Move(oldDir, newDir); moved.Add(oldRel + " -> " + newRel); continue; }
                foreach (var file in Directory.EnumerateFiles(oldDir, "*", SearchOption.AllDirectories))
                {
                    var target = Path.Combine(newDir, Path.GetRelativePath(oldDir, file));
                    if (File.Exists(target)) continue;                                   // the new location already has this file: keep it, leave the old one alone
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.Move(file, target);
                }
                TryDeleteEmpty(oldDir);
                moved.Add(oldRel + " (merged) -> " + newRel);
            }
            catch { /* a folder that cannot be moved stays where it is; nothing is lost */ }
        }
        return moved;
    }

    private static void TryDeleteEmpty(string dir)
    {
        try
        {
            foreach (var d in Directory.EnumerateDirectories(dir, "*", SearchOption.AllDirectories).OrderByDescending(x => x.Length))
                if (!Directory.EnumerateFileSystemEntries(d).Any()) Directory.Delete(d);
            if (!Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
        }
        catch { }
    }

    /// <summary>What <see cref="MigrateLegacyLayout"/> moved during construction (logged once the log exists).</summary>
    public IReadOnlyList<string> Migrated { get; private set; } = [];

    public AppPaths(string? rootOverride = null)
    {
        var preferred = rootOverride is not null ? rootOverride.TrimEnd('\\', '/') : ResolveRoot(AppContext.BaseDirectory);
        Root = preferred;
        if (CanWrite(preferred)) { Migrated = MigrateLegacyLayout(Root); if (TryPrepare()) { IsPortable = true; return; } }

        Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GameIndex");
        IsPortable = false;
        Warning = $"The folder '{preferred}' is not writable, so GameIndex stores its data in '{Root}' instead (not portable).";
        Migrated = MigrateLegacyLayout(Root);
        if (!TryPrepare()) Warning += " That location is not writable either; changes cannot be saved.";
    }

    private static bool CanWrite(string root)
    {
        try
        {
            Directory.CreateDirectory(Path.Combine(root, "Data"));
            var probe = Path.Combine(root, "Data", ".write-test");
            File.WriteAllText(probe, "ok"); File.Delete(probe);
            return true;
        }
        catch { return false; }
    }

    private bool TryPrepare()
    {
        try
        {
            foreach (var d in new[] { DataDir, BackupsDir, CoversDir, BackgroundsDir, IconsDir, CustomIconsDir, SettingsDir, CacheDir, LogsDir })
                Directory.CreateDirectory(d);
            var probe = Path.Combine(DataDir, ".write-test");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch { return false; }
    }
}
