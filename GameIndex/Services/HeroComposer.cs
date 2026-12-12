using GameIndex.Core.Services;
using Windows.Graphics.Imaging;
using Windows.Storage;

namespace GameIndex.Services;

internal sealed record ComposedHero(byte[] Bgra, int Width, int Height, double Aspect);

/// <summary>Decodes a hero straight to the size it is shown at (the scaling happens in the codec, off the UI thread) and lets <see cref="HeroBackdrop"/> build the complete background from it.</summary>
internal static class HeroComposer
{
    public static async Task<ComposedHero?> ComposeAsync(string path, int width, int height)
    {
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(path);
            using var stream = await file.OpenReadAsync();
            var decoder = await BitmapDecoder.CreateAsync(stream);
            if (decoder.PixelWidth == 0 || decoder.PixelHeight == 0) return null;
            var aspect = (double)decoder.PixelHeight / decoder.PixelWidth;
            var scale = Math.Min(1.0, height / (width * aspect));                  // only a very short window shrinks the picture; it is never cropped
            var heroW = Math.Max(1, (int)Math.Round(width * scale));
            var heroH = Math.Max(1, (int)Math.Round(width * aspect * scale));
            var transform = new BitmapTransform { ScaledWidth = (uint)heroW, ScaledHeight = (uint)heroH, InterpolationMode = BitmapInterpolationMode.Fant };
            var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, transform, ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
            var hero = pixels.DetachPixelData();
            var bytes = await Task.Run(() => HeroBackdrop.Compose(hero, heroW, heroH, width, height, 0x12, 0x0D, 0x0B));      // base colour #0B0D12 (B, G, R)
            return new ComposedHero(bytes, width, height, aspect);
        }
        catch { return null; }
    }
}
