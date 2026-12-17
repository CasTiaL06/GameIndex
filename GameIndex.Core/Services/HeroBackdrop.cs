namespace GameIndex.Core.Services;

/// <summary>
/// The background of a game: its hero picture, scaled to cover the window, sharp. Nothing is blurred, mirrored, repeated, stretched out of proportion, faded or painted over:
/// every output pixel is a pixel of the (high-quality, codec-scaled) picture. If the window is not exactly as wide as the picture, the part that stays visible is chosen
/// around the busiest region of the picture (where its characters and detail are), not blindly around the centre.
/// </summary>
public static class HeroBackdrop
{
    /// <summary>Size of the picture when it just covers the window (aspect ratio kept).</summary>
    public static (int Width, int Height) CoverSize(int sourceWidth, int sourceHeight, int width, int height)
    {
        var scale = Math.Max(width / (double)sourceWidth, height / (double)sourceHeight);
        return (Math.Max(width, (int)Math.Ceiling(sourceWidth * scale)), Math.Max(height, (int)Math.Ceiling(sourceHeight * scale)));
    }

    /// <summary>
    /// Where to cut the window out of the scaled picture. Along the axis that is cropped, the window that contains the most detail
    /// (luminance edges + colour saturation) wins; a mild pull towards the middle keeps the choice calm for pictures whose detail is spread evenly.
    /// </summary>
    public static (int X, int Y) FocalCrop(byte[] bgra, int scaledWidth, int scaledHeight, int width, int height)
    {
        int extraX = scaledWidth - width, extraY = scaledHeight - height;
        if (extraX <= 0 && extraY <= 0) return (0, 0);

        const int step = 4;
        var cols = new double[scaledWidth]; var rows = new double[scaledHeight];
        for (var y = step; y < scaledHeight - step; y += step)
            for (var x = step; x < scaledWidth - step; x += step)
            {
                int i = (y * scaledWidth + x) * 4;
                var lum = Lum(bgra, i);
                var dx = Math.Abs(lum - Lum(bgra, i + step * 4));
                var dy = Math.Abs(lum - Lum(bgra, i + step * scaledWidth * 4));
                var sat = Math.Max(bgra[i], Math.Max(bgra[i + 1], bgra[i + 2])) - Math.Min(bgra[i], Math.Min(bgra[i + 1], bgra[i + 2]));
                var e = dx + dy + 0.25 * sat;
                cols[x] += e; rows[y] += e;
            }
        return (extraX > 0 ? BestWindow(cols, width, extraX) : 0, extraY > 0 ? BestWindow(rows, height, extraY) : 0);
    }

    private static double Lum(byte[] p, int i) => 0.114 * p[i] + 0.587 * p[i + 1] + 0.299 * p[i + 2];

    private static int BestWindow(double[] energy, int window, int maxOffset)
    {
        // prefix sums -> energy inside any window in O(1)
        var prefix = new double[energy.Length + 1];
        for (var i = 0; i < energy.Length; i++) prefix[i + 1] = prefix[i] + energy[i];
        var total = prefix[^1];
        var best = maxOffset / 2; var bestScore = double.MinValue;
        for (var o = 0; o <= maxOffset; o++)
        {
            var inside = prefix[Math.Min(energy.Length, o + window)] - prefix[o];
            var pull = 1.0 - 0.12 * Math.Abs(o - maxOffset / 2.0) / Math.Max(1.0, maxOffset / 2.0);        // at most 12 % in favour of the middle
            var score = inside * pull;
            if (score > bestScore) { bestScore = score; best = o; }
        }
        return total <= 0 ? maxOffset / 2 : best;
    }

    /// <summary>Copies the window out of the scaled picture. Output is opaque BGRA, width x height (written into <paramref name="destination"/> when given - e.g. a pooled buffer, at least width*height*4 long).</summary>
    public static byte[] Crop(byte[] bgra, int scaledWidth, int scaledHeight, int x0, int y0, int width, int height, byte[]? destination = null)
    {
        x0 = Math.Clamp(x0, 0, Math.Max(0, scaledWidth - width)); y0 = Math.Clamp(y0, 0, Math.Max(0, scaledHeight - height));
        var output = destination is not null && destination.Length >= width * height * 4 ? destination : new byte[width * height * 4];
        Parallel.For(0, height, y =>
        {
            Buffer.BlockCopy(bgra, ((y0 + y) * scaledWidth + x0) * 4, output, y * width * 4, width * 4);
            for (var o = y * width * 4 + 3; o < (y + 1) * width * 4; o += 4) output[o] = 255;
        });
        return output;
    }
}
