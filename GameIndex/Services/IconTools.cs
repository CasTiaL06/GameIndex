using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Security.Cryptography;
using System.Text;

namespace GameIndex.Services;

/// <summary>Imports user-supplied icons (PNG, JPG, BMP, GIF, ICO): fitted into a square canvas with the aspect ratio kept, saved as PNG; app icons also as a multi-size .ico.</summary>
public static class IconTools
{
    public static readonly string[] SupportedExtensions = [".png", ".jpg", ".jpeg", ".bmp", ".gif", ".ico"];

    public static Bitmap Load(string path)
    {
        if (Path.GetExtension(path).Equals(".ico", StringComparison.OrdinalIgnoreCase))
        {
            using var icon = new Icon(path, new Size(256, 256));      // picks the best frame
            return icon.ToBitmap();
        }
        using var fs = File.OpenRead(path);
        using var img = Image.FromStream(fs);
        return new Bitmap(img);                                        // detached from the file
    }

    private static Bitmap Canvas(Bitmap src, int size, double content)
    {
        var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using var g = Graphics.FromImage(bmp);
        g.Clear(Color.Transparent);
        g.InterpolationMode = InterpolationMode.HighQualityBicubic; g.SmoothingMode = SmoothingMode.HighQuality; g.PixelOffsetMode = PixelOffsetMode.HighQuality;
        var scale = size * content / Math.Max(src.Width, src.Height);
        int w = Math.Max(1, (int)(src.Width * scale)), h = Math.Max(1, (int)(src.Height * scale));
        g.DrawImage(src, (size - w) / 2, (size - h) / 2, w, h);
        return bmp;
    }

    private static string Slug(string s)
    {
        var sb = new StringBuilder();
        foreach (var c in s) sb.Append(char.IsLetterOrDigit(c) ? c : '_');
        var r = sb.ToString().Trim('_');
        return r.Length == 0 ? "icon" : (r.Length > 24 ? r[..24] : r);
    }

    /// <summary>Adds a floating-icon style. Returns its id ("custom:&lt;name&gt;").</summary>
    public static string ImportFloating(string source, string dir)
    {
        Directory.CreateDirectory(dir);
        using var src = Load(source);
        var name = Slug(Path.GetFileNameWithoutExtension(source)) + "_" + Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(source + File.GetLastWriteTimeUtc(source).Ticks)))[..6].ToLowerInvariant();
        using var canvas = Canvas(src, 512, 0.86);
        canvas.Save(Path.Combine(dir, name + "_base.png"), ImageFormat.Png);
        return "custom:" + name;
    }

    /// <summary>Creates the app/tray icon files (unique name per import so image caches never show a stale picture). Returns the base name.</summary>
    public static string ImportApp(string source, string dir)
    {
        Directory.CreateDirectory(dir);
        using var src = Load(source);
        var name = "app_icon_" + DateTime.UtcNow.Ticks;
        using (var png = Canvas(src, 512, 1.0)) png.Save(Path.Combine(dir, name + ".png"), ImageFormat.Png);
        CreateIco(src, Path.Combine(dir, name + ".ico"));
        return name;
    }

    public static void DeleteApp(string dir, string name)
    {
        foreach (var ext in new[] { ".png", ".ico" })
            try { File.Delete(Path.Combine(dir, name + ext)); } catch { }
    }

    /// <summary>Multi-size .ico with PNG-compressed frames (supported since Windows Vista).</summary>
    public static void CreateIco(Bitmap src, string path)
    {
        int[] sizes = [256, 128, 64, 48, 32, 24, 16];
        var frames = new List<byte[]>();
        foreach (var s in sizes)
        {
            using var c = Canvas(src, s, 1.0);
            using var ms = new MemoryStream();
            c.Save(ms, ImageFormat.Png);
            frames.Add(ms.ToArray());
        }
        using var fs = File.Create(path);
        using var w = new BinaryWriter(fs);
        w.Write((short)0); w.Write((short)1); w.Write((short)sizes.Length);
        var offset = 6 + 16 * sizes.Length;
        for (var i = 0; i < sizes.Length; i++)
        {
            var dim = (byte)(sizes[i] >= 256 ? 0 : sizes[i]);
            w.Write(dim); w.Write(dim); w.Write((byte)0); w.Write((byte)0);
            w.Write((short)1); w.Write((short)32);
            w.Write(frames[i].Length); w.Write(offset);
            offset += frames[i].Length;
        }
        foreach (var f in frames) w.Write(f);
    }
}
