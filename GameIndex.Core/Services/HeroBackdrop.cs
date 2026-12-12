namespace GameIndex.Core.Services;

/// <summary>
/// Builds the whole background of a game in ONE raster: the hero picture at the top (never cropped, never mirrored, never repeated), its lower part dissolving into the picture's own
/// bottom-edge colours, and those colours continuing - slowly spreading out horizontally - down to the bottom of the window.
/// Because it is a single bitmap computed pixel by pixel, there is no layer boundary, no rounding difference and no alpha/interpolation behaviour of a control that could show a line.
/// </summary>
public static class HeroBackdrop
{
    private static float Smooth(float t) { t = Math.Clamp(t, 0f, 1f); return t * t * (3 - 2 * t); }

    private static float[,] Blur(float[,] source, int n, int radius)
    {
        var result = (float[,])source.Clone();
        for (var pass = 0; pass < 2; pass++)
            for (var c = 0; c < 3; c++)
            {
                var copy = new float[n];
                for (var x = 0; x < n; x++) copy[x] = result[x, c];
                for (var x = 0; x < n; x++)
                {
                    float sum = 0; var count = 0;
                    for (var k = Math.Max(0, x - radius); k <= Math.Min(n - 1, x + radius); k++) { sum += copy[k]; count++; }
                    result[x, c] = sum / count;
                }
            }
        return result;
    }

    /// <param name="hero">Straight BGRA pixels of the hero, already scaled to heroW x heroH.</param>
    /// <returns>Opaque BGRA pixels, width x height.</returns>
    public static byte[] Compose(byte[] hero, int heroW, int heroH, int width, int height, byte baseB, byte baseG, byte baseR)
    {
        var output = new byte[width * height * 4];
        var left = (width - heroW) / 2;

        // Colours of the picture's bottom band (the last ~5 % of its rows, per column), in two spread-out versions:
        //   mid  = lightly blurred horizontally  -> what the picture dissolves into (no single-row stripes, no hard columns)
        //   soft = strongly blurred horizontally -> what the colours become further down (a wide, quiet glow instead of stretched streaks)
        var rows = Math.Max(3, Math.Min(heroH, (int)(heroH * 0.05)));
        var edge = new float[heroW, 3];
        for (var x = 0; x < heroW; x++)
            for (var c = 0; c < 3; c++)
            {
                float sum = 0;
                for (var k = 1; k <= rows; k++) sum += hero[((heroH - k) * heroW + x) * 4 + c];
                edge[x, c] = sum / rows;
            }
        var mid = Blur(edge, heroW, Math.Max(2, heroW / 40));
        var soft = Blur(mid, heroW, Math.Max(3, heroW / 10));

        // the last 16 % of the picture dissolves into the mid colour; the last 3 % is already exactly that colour
        var dissolve = Math.Max(8, (int)(heroH * 0.16));
        var tail = Math.Max(2, (int)(heroH * 0.03));
        var dStart = heroH - dissolve;
        var dFull = Math.Max(dStart + 1, heroH - tail);
        var spreadLength = Math.Max(1, (int)((height - heroH) * 0.35));          // the colours have spread out after the first third of the extension

        Parallel.For(0, height, y =>
        {
            for (var x = 0; x < width; x++)
            {
                var o = (y * width + x) * 4;
                var hx = x - left;
                if (hx < 0 || hx >= heroW) { output[o] = baseB; output[o + 1] = baseG; output[o + 2] = baseR; output[o + 3] = 255; continue; }
                for (var c = 0; c < 3; c++)
                {
                    float value;
                    if (y < heroH)
                    {
                        var p = hero[(y * heroW + hx) * 4 + c];
                        value = y < dStart ? p : p + (mid[hx, c] - p) * Smooth((y - dStart) / (float)(dFull - dStart));
                    }
                    else
                    {
                        var spread = Smooth((y - heroH + 1) / (float)spreadLength);       // right below the picture: exactly where it ended; then the colours spread out
                        value = mid[hx, c] + (soft[hx, c] - mid[hx, c]) * spread;
                    }
                    output[o + c] = (byte)Math.Clamp((int)(value + 0.5f), 0, 255);
                }
                output[o + 3] = 255;
            }
        });
        return output;
    }
}
