using System.Text;

namespace GameIndex.Core.Integrations;

/// <summary>Reader for Valve's binary KeyValues files (appcache/stats/*.bin).</summary>
public static class BinaryVdf
{
    public static Dictionary<string, object> Parse(byte[] data)
    {
        var pos = 0;
        return ReadDict(data, ref pos);
    }

    private static Dictionary<string, object> ReadDict(byte[] d, ref int p)
    {
        var r = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        while (p < d.Length)
        {
            var type = d[p++];
            if (type == 8 || type == 0x0B) break;                    // end of this dictionary
            var key = CString(d, ref p);
            switch (type)
            {
                case 0: r[key] = ReadDict(d, ref p); break;
                case 1: r[key] = CString(d, ref p); break;
                case 2: case 4: case 6: r[key] = BitConverter.ToInt32(d, p); p += 4; break;
                case 3: r[key] = BitConverter.ToSingle(d, p); p += 4; break;
                case 5: r[key] = WString(d, ref p); break;
                case 7: r[key] = BitConverter.ToUInt64(d, p); p += 8; break;
                case 10: r[key] = BitConverter.ToInt64(d, p); p += 8; break;
                default: throw new InvalidDataException($"Unknown binary VDF value type {type}");
            }
        }
        return r;
    }

    private static string CString(byte[] d, ref int p)
    {
        var start = p;
        while (p < d.Length && d[p] != 0) p++;
        var s = Encoding.UTF8.GetString(d, start, p - start);
        p++;                                                          // skip the terminator
        return s;
    }

    private static string WString(byte[] d, ref int p)
    {
        var start = p;
        while (p + 1 < d.Length && (d[p] != 0 || d[p + 1] != 0)) p += 2;
        var s = Encoding.Unicode.GetString(d, start, p - start);
        p += 2;
        return s;
    }
}

/// <summary>
/// Achievements straight from the Steam client's own cache (no network, no privacy setting, no rate limit):
/// UserGameStatsSchema_&lt;app&gt;.bin lists the achievements, UserGameStats_&lt;account&gt;_&lt;app&gt;.bin holds the unlocked bit masks.
/// Available for games the Steam client has loaded stats for (every game you have launched).
/// </summary>
public static class SteamLocalStats
{
    public static Result<AchievementData> Read(string steamPath, string accountId, string appId)
    {
        try
        {
            var dir = Path.Combine(steamPath, "appcache", "stats");
            var schemaFile = Path.Combine(dir, $"UserGameStatsSchema_{appId}.bin");
            var userFile = Path.Combine(dir, $"UserGameStats_{accountId}_{appId}.bin");
            if (!File.Exists(schemaFile)) return Result<AchievementData>.Fail("Steam has not cached this game's achievement list yet (start the game once).");
            if (!File.Exists(userFile)) return Result<AchievementData>.Fail("Steam has no local achievement progress for this game yet.");
            return Build(BinaryVdf.Parse(File.ReadAllBytes(schemaFile)), BinaryVdf.Parse(File.ReadAllBytes(userFile)), appId);
        }
        catch (Exception ex) { return Result<AchievementData>.Fail("Steam's local achievement cache could not be read (" + ex.GetType().Name + ")."); }
    }

    private static Dictionary<string, object>? Child(Dictionary<string, object>? d, string key) =>
        d is not null && d.TryGetValue(key, out var v) ? v as Dictionary<string, object> : null;

    private static string? Str(Dictionary<string, object>? d, string key) => d is not null && d.TryGetValue(key, out var v) ? v?.ToString() : null;

    private static long ToLong(object? v) => v switch { int i => i, long l => l, ulong u => (long)u, float f => (long)f, string s when long.TryParse(s, out var n) => n, _ => 0 };

    private static string? Localized(Dictionary<string, object>? display, string key)
    {
        if (display is null || !display.TryGetValue(key, out var v)) return null;
        if (v is string s) return s;
        if (v is Dictionary<string, object> d)
            return Str(d, "english") ?? d.Values.OfType<string>().FirstOrDefault();
        return null;
    }

    public static Result<AchievementData> Build(Dictionary<string, object> schema, Dictionary<string, object> user, string appId)
    {
        var root = Child(schema, appId) ?? schema.Values.OfType<Dictionary<string, object>>().FirstOrDefault();
        var stats = Child(root, "stats");
        if (stats is null) return Result<AchievementData>.Fail("Steam's achievement list for this game has an unexpected format.");
        var cache = Child(user, "cache") ?? user;
        var items = new List<AchievementRecord>();
        foreach (var (statId, statObj) in stats)
        {
            if (statObj is not Dictionary<string, object> stat) continue;
            var bits = Child(stat, "bits");
            if (bits is null) continue;
            var statUser = Child(cache, statId);
            var data = statUser is not null && statUser.TryGetValue("data", out var dv) ? ToLong(dv) : 0;
            var times = Child(statUser, "AchievementTimes");
            foreach (var (bitKey, bitObj) in bits)
            {
                if (bitObj is not Dictionary<string, object> bit || !int.TryParse(bitKey, out var bitIndex) || bitIndex is < 0 or > 63) continue;
                var api = Str(bit, "name");
                if (string.IsNullOrEmpty(api)) continue;
                var display = Child(bit, "display");
                var unlocked = ((data >> bitIndex) & 1) == 1;
                DateTime? when = unlocked && times is not null && times.TryGetValue(bitKey, out var tv) && ToLong(tv) > 0 ? Format.FromUnix(ToLong(tv)) : null;
                string? Icon(string name) { var i = Str(bit, name) ?? Str(display, name); return string.IsNullOrEmpty(i) ? null : $"https://cdn.cloudflare.steamstatic.com/steamcommunity/public/images/apps/{appId}/{(i.Contains('.') ? i : i + ".jpg")}"; }
                items.Add(new AchievementRecord(api, Localized(display, "name") ?? api, Localized(display, "desc"), Icon("icon"), Icon("icon_gray"), unlocked, when));
            }
        }
        return items.Count == 0
            ? Result<AchievementData>.Fail("Steam's local cache lists no achievements for this game.")
            : new Result<AchievementData>(new AchievementData(items));
    }
}
