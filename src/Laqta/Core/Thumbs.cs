using System.Security.Cryptography;
using System.Text;

namespace Laqta.Core;

/// <summary>Small JPEG previews of saved clips and screenshots, cached in the data folder.</summary>
public static class Thumbs
{
    public const int Width = 456;
    private static readonly SemaphoreSlim Slots = new(2);

    /// <summary>The cached preview of a file, made with FFmpeg the first time. Null when it cannot be made.</summary>
    public static async Task<string?> GetAsync(string path, int width = Width)
    {
        var info = new FileInfo(path);
        if (!info.Exists || info.Length == 0) return null;
        bool video = info.Extension.Equals(".mp4", StringComparison.OrdinalIgnoreCase);
        // The default size keeps the cache key it always had, so existing previews are reused.
        var keyText = path + info.LastWriteTimeUtc.Ticks + (width == Width ? "" : "|" + width);
        var hash = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(keyText)));
        var thumb = Path.Combine(AppPaths.ThumbDir, hash + ".jpg");
        if (File.Exists(thumb)) return thumb;

        await Slots.WaitAsync();
        try
        {
            if (File.Exists(thumb)) return thumb;
            var ffmpeg = FfmpegLocator.Find();
            if (ffmpeg == null) return null;
            Directory.CreateDirectory(AppPaths.ThumbDir);
            // A frame a little into the clip: the very first one can still be black.
            var seek = video ? "-ss 0.8 " : "";
            await FfmpegRunner.RunAsync(ffmpeg,
                $"-hide_banner -loglevel error -y {seek}-i \"{path}\" -frames:v 1 -vf scale={width}:-2 -q:v {(width > Width ? 3 : 4)} \"{thumb}\"", null, 15000);
            if (!File.Exists(thumb) && video)
                await FfmpegRunner.RunAsync(ffmpeg,
                    $"-hide_banner -loglevel error -y -i \"{path}\" -frames:v 1 -vf scale={width}:-2 -q:v 4 \"{thumb}\"", null, 15000);
            return File.Exists(thumb) ? thumb : null;
        }
        finally { Slots.Release(); }
    }
}
