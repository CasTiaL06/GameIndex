using System.Text.Json;

namespace GameIndex.Core.Services;

/// <summary>
/// What the window needs to know about a hero picture, computed ONCE per picture from a 320 px thumbnail: its size and where its detail is
/// (luminance edges + colour saturation, summed per column and per row). Small enough to be stored; independent of the window size.
/// </summary>
public sealed class HeroProfile
{
    public int SourceWidth { get; set; }
    public int SourceHeight { get; set; }
    public int[] Columns { get; set; } = [];
    public int[] Rows { get; set; } = [];

    public double Aspect => SourceWidth == 0 ? 0 : (double)SourceHeight / SourceWidth;

    public string ToJson() => JsonSerializer.Serialize(this);
    public static HeroProfile? FromJson(string json) { try { return JsonSerializer.Deserialize<HeroProfile>(json); } catch { return null; } }
}

/// <summary>Where a hero picture is drawn so that it covers the window: size in the window's own units and the offset of the visible part.</summary>
public readonly record struct HeroPlacement(double Width, double Height, double OffsetX, double OffsetY);

/// <summary>
/// The background of a game is its hero picture scaled (by the GPU) to cover the window - sharp, never stretched out of proportion, never blurred, mirrored or faded.
/// If the window is not exactly as wide as the picture, the part that stays visible is the one that holds the most detail (where the characters are), not simply the middle.
/// </summary>
public static class HeroBackdrop
{
    private static double Lum(byte[] p, int i) => 0.114 * p[i] + 0.587 * p[i + 1] + 0.299 * p[i + 2];

    /// <summary>Analyses a thumbnail (straight BGRA) of the picture. <paramref name="sourceWidth"/>/<paramref name="sourceHeight"/> are the size of the ORIGINAL picture.</summary>
    public static HeroProfile Analyse(byte[] bgra, int thumbWidth, int thumbHeight, int sourceWidth, int sourceHeight)
    {
        var cols = new double[thumbWidth]; var rows = new double[thumbHeight];
        for (var y = 1; y < thumbHeight - 1; y++)
            for (var x = 1; x < thumbWidth - 1; x++)
            {
                var i = (y * thumbWidth + x) * 4;
                var lum = Lum(bgra, i);
                var e = Math.Abs(lum - Lum(bgra, i + 4)) + Math.Abs(lum - Lum(bgra, i + thumbWidth * 4))
                        + 0.25 * (Math.Max(bgra[i], Math.Max(bgra[i + 1], bgra[i + 2])) - Math.Min(bgra[i], Math.Min(bgra[i + 1], bgra[i + 2])));
                cols[x] += e; rows[y] += e;
            }
        return new HeroProfile
        {
            SourceWidth = sourceWidth, SourceHeight = sourceHeight,
            Columns = cols.Select(v => (int)Math.Min(int.MaxValue, v)).ToArray(), Rows = rows.Select(v => (int)Math.Min(int.MaxValue, v)).ToArray(),
        };
    }

    /// <summary>Position of the visible window along one axis as a fraction (0..1) of the free range; 0.5 = centred.</summary>
    public static double BestOffsetFraction(int[] energy, double visibleFraction)
    {
        var n = energy.Length;
        var window = (int)Math.Round(Math.Clamp(visibleFraction, 0.01, 1.0) * n);
        var range = n - window;
        if (n == 0 || range <= 0) return 0.5;
        var prefix = new long[n + 1];
        for (var i = 0; i < n; i++) prefix[i + 1] = prefix[i] + energy[i];
        if (prefix[n] <= 0) return 0.5;
        var best = range / 2.0; var bestScore = double.MinValue;
        for (var o = 0; o <= range; o++)
        {
            var inside = prefix[o + window] - prefix[o];
            var score = inside * (1.0 - 0.12 * Math.Abs(o - range / 2.0) / Math.Max(1.0, range / 2.0));      // at most 12 % in favour of the middle: calm for evenly detailed pictures
            if (score > bestScore) { bestScore = score; best = o; }
        }
        return best / range;
    }

    /// <summary>Scales the picture so that it just covers the window and positions the visible part around the detail.</summary>
    public static HeroPlacement Place(HeroProfile profile, double windowWidth, double windowHeight)
    {
        if (profile.SourceWidth <= 0 || profile.SourceHeight <= 0 || windowWidth <= 0 || windowHeight <= 0) return new(windowWidth, windowHeight, 0, 0);
        var scale = Math.Max(windowWidth / profile.SourceWidth, windowHeight / profile.SourceHeight);
        double w = profile.SourceWidth * scale, h = profile.SourceHeight * scale;
        var fx = w - windowWidth > 0.5 ? BestOffsetFraction(profile.Columns, windowWidth / w) : 0.5;
        var fy = h - windowHeight > 0.5 ? BestOffsetFraction(profile.Rows, windowHeight / h) : 0.5;
        return new HeroPlacement(w, h, (w - windowWidth) * fx, (h - windowHeight) * fy);
    }

    /// <summary>Pixel width at which the picture has to be decoded to look sharp in <paramref name="placement"/>: never more than the picture itself has.</summary>
    public static int DecodeWidth(HeroProfile profile, HeroPlacement placement, double pixelsPerUnit)
        => (int)Math.Min(profile.SourceWidth, Math.Ceiling(placement.Width * pixelsPerUnit));
}
