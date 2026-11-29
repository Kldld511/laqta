using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;

namespace Laqta.Core;

/// <summary>Downloads FFmpeg into the app's data folder on a PC that does not have it.</summary>
public static class FfmpegInstaller
{
    /// <param name="Sha256">Either the expected hash itself or a URL that returns it.</param>
    private record Source(string Zip, string? Sha256);

    private static readonly Source[] Sources =
    {
        // Same build as gyan.dev, served from GitHub (much faster). Hash as published on gyan.dev.
        new("https://github.com/GyanD/codexffmpeg/releases/download/9.0.2/ffmpeg-9.0.2-essentials_build.zip",
            "60f467265b1e312373dbcd92200c2618a74850f98d3d078e94296bb3fa2047ba"),
        new("https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip",
            "https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip.sha256"),
        new("https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-master-latest-win64-gpl.zip", null),
    };

    public static string InstallDir => Path.Combine(AppPaths.DataDir, "ffmpeg");
    public static string InstalledExe => Path.Combine(InstallDir, "ffmpeg.exe");

    // Release builds carry FFmpeg inside Laqta.exe (gzip, see Laqta.csproj), so nothing is downloaded.
    private const string BundledResource = "Laqta.ffmpeg.exe.gz";

    public static bool HasBundled => typeof(FfmpegInstaller).Assembly.GetManifestResourceInfo(BundledResource) != null;

    /// <summary>Unpacked size of the bundled FFmpeg (gzip keeps it in its last 4 bytes), 0 when there is none.</summary>
    public static long BundledSize
    {
        get
        {
            try
            {
                using var res = typeof(FfmpegInstaller).Assembly.GetManifestResourceStream(BundledResource);
                if (res == null || !res.CanSeek || res.Length < 4) return 0;
                res.Seek(-4, SeekOrigin.End);
                Span<byte> b = stackalloc byte[4];
                res.ReadExactly(b);
                return BitConverter.ToUInt32(b);
            }
            catch { return 0; }
        }
    }

    /// <summary>Unpacks the FFmpeg carried inside Laqta.exe to <paramref name="target"/> and checks that it runs.</summary>
    public static async Task<bool> ExtractBundledAsync(string? target = null)
    {
        target ??= InstalledExe;
        var tmp = Path.ChangeExtension(target, ".new.exe");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await using (var res = typeof(FfmpegInstaller).Assembly.GetManifestResourceStream(BundledResource)
                                   ?? throw new FileNotFoundException(BundledResource))
            await using (var gz = new GZipStream(res, CompressionMode.Decompress))
            await using (var output = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, true))
                await gz.CopyToAsync(output);
            if (!await RunsAsync(tmp)) throw new InvalidDataException("Bundled ffmpeg.exe does not run");
            File.Move(tmp, target, true);
            Log.Write("FFmpeg: unpacked the bundled copy to " + target);
            return true;
        }
        catch (Exception ex)
        {
            Log.Write("FFmpeg: unpacking the bundled copy failed: " + ex.Message);
            TryDelete(tmp);
            return false;
        }
    }

    /// <summary>Reports (bytes done, bytes total or 0 when unknown). Throws when every source fails.</summary>
    public static async Task InstallAsync(IProgress<(long Done, long Total)> progress, CancellationToken ct)
    {
        Directory.CreateDirectory(InstallDir);
        var zip = Path.Combine(InstallDir, "ffmpeg.zip.part");
        Exception? last = null;
        using var http = new HttpClient { Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Laqta/1.0");

        foreach (var src in Sources)
        {
            try
            {
                Log.Write("FFmpeg setup: downloading " + src.Zip);
                string hash = await DownloadAsync(http, src.Zip, zip, progress, ct);
                if (src.Sha256 != null)
                {
                    var expected = src.Sha256.StartsWith("http")
                        ? (await http.GetStringAsync(src.Sha256, ct)).Trim().Split(' ')[0]
                        : src.Sha256;
                    if (!expected.Equals(hash, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Checksum mismatch for " + src.Zip);
                }
                await Task.Run(() => Extract(zip), ct);
                if (!await RunsAsync(InstalledExe)) throw new InvalidDataException("Downloaded ffmpeg.exe does not run");
                Log.Write("FFmpeg setup: installed to " + InstalledExe);
                return;
            }
            catch (OperationCanceledException) { TryDelete(zip); throw; }
            catch (Exception ex)
            {
                last = ex;
                Log.Write("FFmpeg setup: " + src.Zip + " failed: " + ex.Message);
                TryDelete(InstalledExe);
            }
            finally { TryDelete(zip); }
        }
        throw last ?? new IOException("FFmpeg download failed");
    }

    private static async Task<string> DownloadAsync(HttpClient http, string url, string file,
        IProgress<(long, long)> progress, CancellationToken ct)
    {
        using var resp = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        resp.EnsureSuccessStatusCode();
        long total = resp.Content.Headers.ContentLength ?? 0;
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await using var input = await resp.Content.ReadAsStreamAsync(ct);
        await using var output = new FileStream(file, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, true);
        var buffer = new byte[1 << 16];
        long done = 0;
        var tick = Stopwatch.StartNew();
        int n;
        while ((n = await input.ReadAsync(buffer, ct)) > 0)
        {
            await output.WriteAsync(buffer.AsMemory(0, n), ct);
            sha.AppendData(buffer, 0, n);
            done += n;
            if (tick.ElapsedMilliseconds >= 100) { progress.Report((done, total)); tick.Restart(); }
        }
        progress.Report((done, total));
        return Convert.ToHexString(sha.GetHashAndReset());
    }

    private static void Extract(string zip)
    {
        using var archive = ZipFile.OpenRead(zip);
        var entry = archive.Entries.FirstOrDefault(e =>
                        e.FullName.Replace('\\', '/').EndsWith("/bin/ffmpeg.exe", StringComparison.OrdinalIgnoreCase))
                    ?? archive.Entries.FirstOrDefault(e => e.Name.Equals("ffmpeg.exe", StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidDataException("ffmpeg.exe is not in the archive");
        var tmp = InstalledExe + ".new";
        entry.ExtractToFile(tmp, true);
        File.Move(tmp, InstalledExe, true);
    }

    private static async Task<bool> RunsAsync(string exe)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(exe, "-hide_banner -version")
            {
                CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            })!;
            _ = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            await p.WaitForExitAsync(cts.Token);
            return p.ExitCode == 0;
        }
        catch { return false; }
    }

    private static void TryDelete(string file)
    {
        try { if (File.Exists(file)) File.Delete(file); } catch { }
    }
}
