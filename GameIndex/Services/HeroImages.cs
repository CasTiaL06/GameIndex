using System.Text.Json;
using GameIndex.Core;
using GameIndex.Core.Services;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage;

namespace GameIndex.Services;

/// <summary>
/// Everything the background needs, prepared away from the UI thread and kept:
///  * the <see cref="HeroProfile"/> of every hero (size + where its detail is) - analysed once from a 320 px thumbnail, stored in Cache\hero-focus.json, so the next start needs no analysis at all;
///  * a few decoded bitmaps (the selected game and its neighbours), so moving the selection shows the next background without decoding anything.
/// The GPU scales the bitmap to the window; no pixel is ever copied or recomputed on the CPU while the user browses.
/// </summary>
internal sealed class HeroImages
{
    private const int MaxImages = 4;
    private readonly string _storeFile;
    private readonly object _gate = new();
    private readonly Dictionary<string, HeroProfile> _profiles = new();
    private readonly Dictionary<string, Task<HeroProfile?>> _running = new();
    private readonly List<(string Key, int Width, BitmapImage Image)> _images = new();      // least recently used first
    private bool _loaded, _dirty, _saveQueued;

    public HeroImages(string cacheDir) => _storeFile = Path.Combine(cacheDir, "hero-focus.json");

    private static string Key(string path)
    {
        try { return path + "|" + File.GetLastWriteTimeUtc(path).Ticks; }       // a replaced picture is a new key
        catch { return path; }
    }

    // ---------------- profiles ----------------
    public Task<HeroProfile?> GetProfileAsync(string path)
    {
        var key = Key(path);
        lock (_gate)
        {
            if (_profiles.TryGetValue(key, out var known)) return Task.FromResult<HeroProfile?>(known);        // known pictures: instant
            if (_running.TryGetValue(key, out var running)) return running;
            var task = Task.Run(() => LoadProfileAsync(path, key));
            _running[key] = task;
            return task;
        }
    }

    private async Task<HeroProfile?> LoadProfileAsync(string path, string key)
    {
        try
        {
            EnsureLoaded();
            lock (_gate) if (_profiles.TryGetValue(key, out var stored)) return stored;
            var profile = await AnalyseAsync(path);
            if (profile is not null) { lock (_gate) { _profiles[key] = profile; _dirty = true; } QueueSave(); }
            return profile;
        }
        catch (Exception ex) { Log.Warn("Hero analysis failed for " + path + ": " + ex.Message); return null; }
        finally { lock (_gate) _running.Remove(key); }
    }

    private static async Task<HeroProfile?> AnalyseAsync(string path)
    {
        var file = await StorageFile.GetFileFromPathAsync(path);
        using var stream = await file.OpenReadAsync();
        var decoder = await BitmapDecoder.CreateAsync(stream);
        int sw = (int)decoder.PixelWidth, sh = (int)decoder.PixelHeight;
        if (sw <= 0 || sh <= 0) return null;
        int tw = Math.Min(320, sw), th = Math.Max(3, (int)Math.Round(tw * (double)sh / sw));
        var transform = new BitmapTransform { ScaledWidth = (uint)tw, ScaledHeight = (uint)th, InterpolationMode = BitmapInterpolationMode.Fant };
        var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, transform, ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
        return HeroBackdrop.Analyse(pixels.DetachPixelData(), tw, th, sw, sh);
    }

    private void EnsureLoaded()
    {
        lock (_gate)
        {
            if (_loaded) return;
            _loaded = true;
            try
            {
                if (!File.Exists(_storeFile)) return;
                var stored = JsonSerializer.Deserialize<Dictionary<string, HeroProfile>>(File.ReadAllText(_storeFile));
                if (stored is not null) foreach (var (k, v) in stored) _profiles[k] = v;
            }
            catch { /* an unreadable store is simply analysed again */ }
        }
    }

    private void QueueSave()
    {
        lock (_gate) { if (_saveQueued) return; _saveQueued = true; }
        _ = Task.Run(async () =>
        {
            await Task.Delay(2500);                                                   // one write for a burst of new pictures
            try
            {
                Dictionary<string, HeroProfile> copy;
                lock (_gate) { _saveQueued = false; if (!_dirty) return; _dirty = false; copy = _profiles.Where(p => File.Exists(p.Key[..Math.Max(0, p.Key.LastIndexOf('|'))])).ToDictionary(p => p.Key, p => p.Value); }
                Directory.CreateDirectory(Path.GetDirectoryName(_storeFile)!);
                File.WriteAllText(_storeFile, JsonSerializer.Serialize(copy));
            }
            catch { lock (_gate) _saveQueued = false; }
        });
    }

    // ---------------- bitmaps (UI thread) ----------------
    /// <summary>The bitmap if it is already decoded and wide enough - then selecting the game shows its background at once.</summary>
    public BitmapImage? TryGetReady(string path, int decodeWidth)
    {
        var key = Key(path);
        lock (_gate)
        {
            var i = _images.FindIndex(e => e.Key == key);
            if (i < 0 || _images[i].Width < decodeWidth * 0.85 || _images[i].Image.PixelWidth <= 0) return null;
            var hit = _images[i]; _images.RemoveAt(i); _images.Add(hit);
            return hit.Image;
        }
    }

    /// <summary>A bitmap that could not be decoded must not be handed out again (it would never open): the next request decodes afresh.</summary>
    public void Forget(string path)
    {
        var key = Key(path);
        lock (_gate) _images.RemoveAll(e => e.Key == key);
    }

    /// <summary>Starts decoding (in the background) or returns the one that is already there. Must be called on the UI thread.</summary>
    public BitmapImage GetImage(string path, int decodeWidth)
    {
        var key = Key(path);
        lock (_gate)
        {
            var i = _images.FindIndex(e => e.Key == key);
            if (i >= 0)
            {
                var hit = _images[i];
                if (hit.Width >= decodeWidth * 0.85) { _images.RemoveAt(i); _images.Add(hit); return hit.Image; }
                _images.RemoveAt(i);                                                    // decoded too small for this window now: decode again, wider
            }
        }
        var bitmap = new BitmapImage { DecodePixelWidth = decodeWidth, DecodePixelType = DecodePixelType.Physical };
        bitmap.UriSource = new Uri(path);
        lock (_gate) { _images.Add((key, decodeWidth, bitmap)); while (_images.Count > MaxImages) _images.RemoveAt(0); }
        return bitmap;
    }
}
