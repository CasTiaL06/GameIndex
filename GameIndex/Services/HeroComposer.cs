using System.Buffers;
using GameIndex.Core.Services;
using Windows.Graphics.Imaging;
using Windows.Storage;

namespace GameIndex.Services;

/// <summary>The cut-out background. <see cref="Bgra"/> comes from a pool and is at least Width*Height*4 long: call <see cref="Release"/> when it has been copied.</summary>
internal sealed record ComposedHero(byte[] Bgra, int Width, int Height, double Aspect)
{
    public int ByteCount => Width * Height * 4;
    public void Release() => ArrayPool<byte>.Shared.Return(Bgra);
}

/// <summary>
/// Decodes a hero straight to the size at which it covers the window (the scaling happens inside the codec, off the UI thread, with the high-quality Fant filter),
/// lets <see cref="HeroBackdrop"/> pick the part around the picture's detail and copies exactly that part. The result is a sharp, unaltered section of the original picture.
/// </summary>
internal static class HeroComposer
{
    public static async Task<ComposedHero?> ComposeAsync(string path, int width, int height, Func<bool> isStale)
    {
        try
        {
            var file = await StorageFile.GetFileFromPathAsync(path);
            using var stream = await file.OpenReadAsync();
            var decoder = await BitmapDecoder.CreateAsync(stream);
            if (decoder.PixelWidth == 0 || decoder.PixelHeight == 0) return null;
            if (isStale()) return null;                                              // the selection moved on: do not spend CPU or memory on this one
            var (cw, ch) = HeroBackdrop.CoverSize((int)decoder.PixelWidth, (int)decoder.PixelHeight, width, height);
            var transform = new BitmapTransform { ScaledWidth = (uint)cw, ScaledHeight = (uint)ch, InterpolationMode = BitmapInterpolationMode.Fant };
            var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, transform, ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
            var scaled = pixels.DetachPixelData();
            if (isStale()) return null;
            var buffer = ArrayPool<byte>.Shared.Rent(width * height * 4);            // the 6 MB result is recycled instead of being a new large object for every selection
            try
            {
                await Task.Run(() =>
                {
                    var (x, y) = HeroBackdrop.FocalCrop(scaled, cw, ch, width, height);
                    HeroBackdrop.Crop(scaled, cw, ch, x, y, width, height, buffer);
                });
            }
            catch { ArrayPool<byte>.Shared.Return(buffer); throw; }
            if (isStale()) { ArrayPool<byte>.Shared.Return(buffer); return null; }
            return new ComposedHero(buffer, width, height, (double)decoder.PixelHeight / decoder.PixelWidth);
        }
        catch { return null; }
    }
}
