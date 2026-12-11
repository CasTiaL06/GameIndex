namespace GameIndex.Core.Services;

/// <summary>Finds and caches artwork locally (Assets/Covers, Assets/Backgrounds, Assets/Icons). Custom artwork is never replaced by automatic artwork.</summary>
public sealed class ArtworkService
{
    private readonly AppPaths _paths;
    private readonly Db _db;
    private readonly HttpClient _http;

    /// <summary>Set by the UI layer: extracts the shell icon of an EXE into a PNG and returns its path.</summary>
    public Func<Game, IReadOnlyList<string>, CancellationToken, Task<string?>>? ExeIconProvider { get; set; }

    public ArtworkService(AppPaths paths, Db db, HttpClient http) { _paths = paths; _db = db; _http = http; }

    public async Task EnsureAsync(Game g, CancellationToken ct)
    {
        try
        {
            if (g.PlatformId == PlatformIds.Steam && !g.IsManual)
            {
                if (!Has(g.CoverPath)) await SteamAsync(g, "cover", "library_600x900.jpg", _paths.CoversDir, ct);
                if (!Has(g.BackgroundPath)) await SteamAsync(g, "background", "library_hero.jpg", _paths.BackgroundsDir, ct);
                if (!Has(g.LogoPath)) await SteamAsync(g, "logo", "logo.png", _paths.IconsDir, ct);
            }
            else if (!g.IsManual && !Has(g.BackgroundPath)) await OtherPlatformArtAsync(g, ct);
            if (!Has(g.CoverPath) && !Has(g.IconPath)) await TryIconAsync(g, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { Log.Warn($"Artwork for '{g.Title}' failed: {ex.Message}"); }
        // remember that we tried, so scans do not repeat expensive searches every 15 minutes (manual refresh ignores this)
        try { _db.SetSetting($"art_tried_{g.Id}", Format.NowUnix().ToString()); } catch { }
    }

    // ---------- original wide art + logo for the other platforms (each source is optional and silently skipped when unavailable) ----------
    private async Task OtherPlatformArtAsync(Game g, CancellationToken ct)
    {
        switch (g.PlatformId)
        {
            case PlatformIds.Gog: await GogAsync(g, ct); break;
            case PlatformIds.Epic: await EpicAsync(g, ct); break;
            case PlatformIds.Riot: await RiotAsync(g, ct); break;
            case PlatformIds.Xbox: XboxHero(g); break;
        }
    }

    private async Task<bool> DownloadAsync(string url, string dest, CancellationToken ct)
    {
        using var resp = await _http.GetAsync(url, ct);
        if (!resp.IsSuccessStatusCode) return false;
        var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
        if (bytes.Length < 2048) return false;
        await File.WriteAllBytesAsync(dest, bytes, ct);
        return true;
    }

    private static string Ext(string url) { var e = Path.GetExtension(new Uri(url).AbsolutePath); return string.IsNullOrEmpty(e) ? ".jpg" : e; }

    /// <summary>GOG's public product API: images.background (wide art) and images.logo2x.</summary>
    public static (string? Hero, string? Logo) ParseGogImages(string json)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("images", out var im)) return (null, null);
        string? U(string n)
        {
            if (!im.TryGetProperty(n, out var v) || v.ValueKind != System.Text.Json.JsonValueKind.String) return null;
            var s = v.GetString();
            return string.IsNullOrEmpty(s) ? null : (s.StartsWith("//") ? "https:" + s : s);
        }
        return (U("background"), U("logo2x") ?? U("logo"));
    }

    private async Task GogAsync(Game g, CancellationToken ct)
    {
        var json = await _http.GetStringAsync($"https://api.gog.com/products/{g.ExternalId}", ct);
        var (hero, logo) = ParseGogImages(json);
        if (hero is not null)
        {
            var dest = Path.Combine(_paths.BackgroundsDir, $"gog_{g.ExternalId}_hero{Ext(hero)}");
            if (File.Exists(dest) || await DownloadAsync(hero, dest, ct)) _db.SetArtwork(g.Id, "background", dest, false);
        }
        if (logo is not null && !Has(g.LogoPath))
        {
            var dest = Path.Combine(_paths.IconsDir, $"gog_{g.ExternalId}_logo{Ext(logo)}");
            if (File.Exists(dest) || await DownloadAsync(logo, dest, ct)) _db.SetArtwork(g.Id, "logo", dest, false);
        }
    }

    /// <summary>Epic's catalog key images: a wide key art and (when present) a separate logo.</summary>
    public static (string? Hero, string? Logo) ParseEpicKeyImages(string json)
    {
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        foreach (var item in doc.RootElement.EnumerateObject())
        {
            if (!item.Value.TryGetProperty("keyImages", out var arr) || arr.ValueKind != System.Text.Json.JsonValueKind.Array) continue;
            string? Pick(params string[] types)
            {
                foreach (var t in types)
                    foreach (var k in arr.EnumerateArray())
                        if (k.TryGetProperty("type", out var ty) && ty.GetString() == t && k.TryGetProperty("url", out var u)) return u.GetString();
                return null;
            }
            return (Pick("DieselGameBox", "OfferImageWide", "DieselStoreFrontWide", "featuredMedia"), Pick("DieselGameBoxLogo"));
        }
        return (null, null);
    }

    private async Task EpicAsync(Game g, CancellationToken ct)
    {
        var m = System.Text.RegularExpressions.Regex.Match(g.LaunchUri ?? "", "apps/([^%/]+)%3A([^%/]+)%3A");      // namespace and catalog item id are inside the launch URI
        if (!m.Success) return;
        var json = await _http.GetStringAsync($"https://catalog-public-service-prod06.ol.epicgames.com/catalog/api/shared/namespace/{m.Groups[1].Value}/bulk/items?id={m.Groups[2].Value}&country=US&locale=en-US", ct);
        var (hero, logo) = ParseEpicKeyImages(json);
        if (hero is not null)
        {
            var dest = Path.Combine(_paths.BackgroundsDir, $"epic_{m.Groups[2].Value}_hero{Ext(hero)}");
            if (File.Exists(dest) || await DownloadAsync(hero, dest, ct)) _db.SetArtwork(g.Id, "background", dest, false);
        }
        if (logo is not null && !Has(g.LogoPath))
        {
            var dest = Path.Combine(_paths.IconsDir, $"epic_{m.Groups[2].Value}_logo{Ext(logo)}");
            if (File.Exists(dest) || await DownloadAsync(logo, dest, ct)) _db.SetArtwork(g.Id, "logo", dest, false);
        }
    }

    // ---------- Riot: no key, no account. League of Legends only (Riot publishes no art for its other products through an open endpoint) ----------
    /// <summary>Stable choice of a champion for one install (same game id -> same splash forever; the file is cached).</summary>
    public static string PickChampion(IReadOnlyList<string> championIds, long gameId)
    {
        var sorted = championIds.OrderBy(x => x, StringComparer.Ordinal).ToList();
        return sorted[(int)((uint)(gameId * 2654435761L) % (uint)sorted.Count)];
    }

    /// <summary>
    /// Official Riot art: a champion splash from Riot's Data Dragon CDN (wide, 1215x717) and the League of Legends logo from Wikimedia Commons.
    /// Riot has no open "game key art" endpoint, so the splash stands in for it; the logo is a separate transparent layer like on Steam.
    /// </summary>
    private async Task RiotAsync(Game g, CancellationToken ct)
    {
        if (!g.ExternalId.StartsWith("league_of_legends", StringComparison.OrdinalIgnoreCase)) return;
        if (!Has(g.BackgroundPath))
        {
            using var versions = System.Text.Json.JsonDocument.Parse(await _http.GetStringAsync("https://ddragon.leagueoflegends.com/api/versions.json", ct));
            var version = versions.RootElement[0].GetString();
            using var champs = System.Text.Json.JsonDocument.Parse(await _http.GetStringAsync($"https://ddragon.leagueoflegends.com/cdn/{version}/data/en_US/champion.json", ct));
            var ids = champs.RootElement.GetProperty("data").EnumerateObject().Select(p => p.Name).ToList();
            if (ids.Count > 0)
            {
                var pick = PickChampion(ids, g.Id);
                var dest = Path.Combine(_paths.BackgroundsDir, $"lol_splash_{pick}.jpg");
                if (File.Exists(dest) || await DownloadAsync($"https://ddragon.leagueoflegends.com/cdn/img/champion/splash/{pick}_0.jpg", dest, ct)) _db.SetArtwork(g.Id, "background", dest, false);
            }
        }
        if (!Has(g.LogoPath))
        {
            var dest = Path.Combine(_paths.IconsDir, "lol_logo.png");
            if (File.Exists(dest) || await DownloadAsync("https://commons.wikimedia.org/wiki/Special:FilePath/League_of_Legends_2019_vector.svg?width=1200", dest, ct)) _db.SetArtwork(g.Id, "logo", dest, false);
        }
    }

    /// <summary>Xbox / Store packages ship their splash screen (wide art) inside the game folder.</summary>
    private void XboxHero(Game g)
    {
        try
        {
            var dir = g.InstallDir;
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
            var best = new[] { dir, Path.Combine(dir, "Assets") }.Where(Directory.Exists)
                .SelectMany(d => Directory.EnumerateFiles(d, "*Splash*.png")).OrderByDescending(f => new FileInfo(f).Length).FirstOrDefault();
            if (best is null) return;
            var dest = Path.Combine(_paths.BackgroundsDir, $"xbox_{g.Id}_hero.png");
            File.Copy(best, dest, true);
            _db.SetArtwork(g.Id, "background", dest, false);
        }
        catch { }
    }

    /// <summary>
    /// Icon search, best first: (1) logo/icon files shipped with the game (Xbox package logos, GOG/other .ico files),
    /// (2) embedded icons of the game's executables – several candidates are tried, never a generic icon.
    /// If nothing is found the UI draws a coloured initials card.
    /// </summary>
    private async Task<bool> TryIconAsync(Game g, CancellationToken ct)
    {
        var file = FindShippedImage(g);
        if (file is not null)
        {
            var dest = Path.Combine(_paths.IconsDir, $"file_{g.Id}{Path.GetExtension(file)}");
            File.Copy(file, dest, true);
            _db.SetArtwork(g.Id, "icon", dest, false);
            return true;
        }
        if (ExeIconProvider is not null)
        {
            var candidates = IconCandidatesFor(g);
            if (candidates.Count > 0)
            {
                var icon = await ExeIconProvider(g, candidates, ct);
                if (icon is not null) { _db.SetArtwork(g.Id, "icon", icon, false); return true; }
            }
        }
        return false;
    }

    private static string? FindShippedImage(Game g)
    {
        try
        {
            var dir = g.InstallDir;
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return null;
            var places = new List<string> { dir, Path.Combine(dir, "Assets") };
            foreach (var d in places.Where(Directory.Exists))
                foreach (var pattern in new[] { "Square310x310Logo*.png", "Square150x150Logo*.png", "StoreLogo*.png", "Logo*.png", "SmallLogo*.png" })
                {
                    var hit = Directory.EnumerateFiles(d, pattern).FirstOrDefault();
                    if (hit is not null) return hit;
                }
            return Directory.EnumerateFiles(dir, "*.ico").Where(f => !Path.GetFileName(f).StartsWith("unins", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(f => new FileInfo(f).Length).FirstOrDefault();
        }
        catch { return null; }
    }

    /// <summary>Executables whose icon can represent the game. Epic/Riot report launcher stubs, so several candidates from the game folder are tried.</summary>
    public static IReadOnlyList<string> IconCandidatesFor(Game g)
    {
        var list = new List<string>();
        try
        {
            var dir = g.InstallDir;
            if (!string.IsNullOrEmpty(g.ExePath) && File.Exists(g.ExePath) && (string.IsNullOrEmpty(dir) || PathUtil.IsUnder(g.ExePath, dir))) list.Add(g.ExePath);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                foreach (var c in ExeFinder.FindCandidates(dir)) if (!list.Contains(c, StringComparer.OrdinalIgnoreCase)) list.Add(c);
            if (list.Count == 0 && !string.IsNullOrEmpty(g.ExePath) && File.Exists(g.ExePath)) list.Add(g.ExePath);
        }
        catch { }
        return list;
    }

    private static bool Has(string? p) => !string.IsNullOrEmpty(p) && File.Exists(p);

    private async Task SteamAsync(Game g, string kind, string fileName, string targetDir, CancellationToken ct)
    {
        var dest = Path.Combine(targetDir, $"steam_{g.ExternalId}_{fileName}");
        if (File.Exists(dest)) { _db.SetArtwork(g.Id, kind, dest, false); return; }

        var local = FindLocalSteamArt(g.ExternalId, fileName);
        if (local is not null) { File.Copy(local, dest, true); _db.SetArtwork(g.Id, kind, dest, false); return; }

        var url = $"https://cdn.cloudflare.steamstatic.com/steam/apps/{g.ExternalId}/{fileName}";
        using var resp = await _http.GetAsync(url, ct);
        if (!resp.IsSuccessStatusCode) return;
        var bytes = await resp.Content.ReadAsByteArrayAsync(ct);
        if (bytes.Length < 512) return;
        await File.WriteAllBytesAsync(dest, bytes, ct);
        _db.SetArtwork(g.Id, kind, dest, false);
    }

    private static string? FindLocalSteamArt(string appId, string fileName)
    {
        try
        {
            var steam = SteamIntegration.FindSteamPath();
            if (steam is null) return null;
            var cache = Path.Combine(steam, "appcache", "librarycache");
            var legacy = Path.Combine(cache, $"{appId}_{fileName}");
            if (File.Exists(legacy)) return legacy;
            var dir = Path.Combine(cache, appId); // newer layout: librarycache/<appid>/<hash>/<file>
            if (Directory.Exists(dir)) return Directory.EnumerateFiles(dir, fileName, SearchOption.AllDirectories).FirstOrDefault();
        }
        catch { }
        return null;
    }

    /// <summary>Copies a user-picked image into the portable Assets folder and registers it as custom artwork.</summary>
    public string ImportCustom(long gameId, string kind, string sourceFile)
    {
        var dir = kind == "background" ? _paths.BackgroundsDir : _paths.CoversDir;
        Directory.CreateDirectory(dir);
        var dest = Path.Combine(dir, $"custom_{gameId}_{kind}_{Guid.NewGuid():N}".Substring(0, 40) + Path.GetExtension(sourceFile));
        File.Copy(sourceFile, dest, true);
        _db.SetArtwork(gameId, kind, dest, true);
        return dest;
    }

    public void ClearAutomatic()
    {
        foreach (var p in _db.ClearAutomaticArtwork()) { try { if (File.Exists(p)) File.Delete(p); } catch { } }
        try { foreach (var f in Directory.EnumerateFiles(_paths.CacheDir)) File.Delete(f); } catch { }
    }
}
