using GameIndex.Core;
using GameIndex.Core.Database;
using GameIndex.Core.Discovery;
using GameIndex.Core.Integrations;
using GameIndex.Core.Launching;
using GameIndex.Core.Services;
using GameIndex.Core.Settings;
using GameIndex.Core.Tracking;

namespace GameIndex;

/// <summary>Composition root: builds and owns all long-lived services.</summary>
public sealed class AppHost : IDisposable
{
    public static AppHost Instance { get; private set; } = null!;

    public AppPaths Paths { get; private init; } = null!;
    public SettingsService Settings { get; private init; } = null!;
    public Db Db { get; private init; } = null!;
    public HttpClient Http { get; private init; } = null!;
    public IReadOnlyList<IPlatformIntegration> Integrations { get; private init; } = null!;
    public ArtworkService Artwork { get; private init; } = null!;
    public DiscoveryService Discovery { get; private init; } = null!;
    public GameInfoService Info { get; private init; } = null!;
    public PlaytimeTracker Tracker { get; private init; } = null!;
    public GameLauncher Launcher { get; private init; } = new();

    public static AppHost Create()
    {
        var paths = new AppPaths();
        Log.Init(paths.LogsDir);
        StartupTrace.Begin(paths.LogsDir);
        Log.Info($"GameIndex starting. Root={paths.Root} Portable={paths.IsPortable}");
        foreach (var m in paths.Migrated) Log.Info("Moved user data of the previous layout: " + m);
        if (paths.Warning is not null) Log.Warn(paths.Warning);

        var settings = StartupTrace.Measure("settings loaded", () => new SettingsService(paths.SettingsFile));
        GameIndex.Services.Loc.SetLanguage(settings.Current.Language);
        var db = new Db(paths.DatabaseFile, paths.BackupsDir, paths.Root);
        // The database is initialized in the background (App.OnLaunched calls Db.BeginInitialize once this is the only instance); every Db.Open() waits for it.
        // The daily backup (VACUUM INTO) is not needed to show the window either: MainWindow runs it shortly after the first frame.

        var cookies = new System.Net.CookieContainer();
        var steamCommunity = new Uri("https://steamcommunity.com");
        foreach (var (k, v) in new[] { ("birthtime", "-2208988799"), ("lastagecheckage", "1-0-1900"), ("wants_mature_content", "1"), ("Steam_Language", "english") })
            cookies.Add(steamCommunity, new System.Net.Cookie(k, v));      // mature-content games are otherwise redirected to an age gate
        var handler = new HttpClientHandler { CookieContainer = cookies, UseCookies = true, AutomaticDecompression = System.Net.DecompressionMethods.All };
        var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("GameIndex/1.0");

        var integrations = new List<IPlatformIntegration>
        {
            new SteamIntegration(), new EpicIntegration(), new GogIntegration(), new UbisoftIntegration(), new EaIntegration(),
            new XboxIntegration(), new BattleNetIntegration(), new RockstarIntegration(), new RiotIntegration(),
            new StandaloneScanner(() => settings.Current.ScanDirectories)
        };
        var artwork = new ArtworkService(paths, db, http);
        Instance = new AppHost
        {
            Paths = paths, Settings = settings, Db = db, Http = http, Integrations = integrations, Artwork = artwork,
            Discovery = new DiscoveryService(db, integrations, settings),
            Info = new GameInfoService(db, settings, integrations, artwork, http),
            Tracker = new PlaytimeTracker(db)
        };
        StartupTrace.Mark("AppHost ready (paths, settings, services; database still to be initialized)");
        return Instance;
    }

    public void Dispose() { Tracker.Dispose(); Discovery.Dispose(); Http.Dispose(); Db.MarkCleanShutdown(); Log.Info("GameIndex closed normally."); Log.Flush(); }
}
