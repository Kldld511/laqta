using System.Diagnostics;
using System.Globalization;
using System.Text;
using Laqta.Audio;

namespace Laqta.Core;

/// <summary>The detailed encode settings, as the user set them.</summary>
public sealed record VideoParams(bool BitrateMode, int Level, int Mbps, string Effort)
{
    public static VideoParams From(AppSettings s) => new(s.RateMode == "Bitrate", s.QualityLevel, s.VideoBitrateMbps, s.EncoderEffort);
}

/// <summary>How the screen is grabbed and which encoder compresses it.</summary>
public sealed record EncoderChoice(string Label, bool DesktopDuplication, bool Download, string Codec)
{
    /// <summary>The height to scale to, or 0 to keep the display's own size (never upscales).</summary>
    public static int ScaleHeight(DisplayInfo d, int requested) => requested > 0 && requested < d.Height ? requested - requested % 2 : 0;

    public string InputArgs(DisplayInfo d, int fps, bool cursor, int height = 0, WindowInfo? window = null)
    {
        int mouse = cursor ? 1 : 0;
        int scale = ScaleHeight(window != null ? d with { Height = window.Height } : d, height);
        if (window != null)
        {
            // One window on its own (Windows.Graphics.Capture): still captured when other windows cover it.
            // The frame keeps its starting size; if the window is resized it is scaled to fit.
            string tail = "";
            if (Download || scale > 0)
            {
                tail = ",hwdownload,format=bgra";
                if (scale > 0) tail += $",scale=-2:{scale}:flags=bicubic";
                tail += Codec switch { "h264_nvenc" => "", "libx264" => ",format=yuv420p", _ => ",format=nv12" };
            }
            return $"-f lavfi -i \"gfxcapture=hwnd={window.Hwnd.ToInt64()}:max_framerate={fps}:capture_cursor={mouse}:resize_mode=scale_aspect:width=-2:height=-2{tail}\"";
        }
        if (!DesktopDuplication)
            return $"-f gdigrab -framerate {fps} -draw_mouse {mouse} -offset_x {d.X} -offset_y {d.Y} -video_size {d.Width}x{d.Height} -i desktop";
        // Scaling happens on the CPU, so GPU frames are downloaded first even on the zero-copy paths.
        string chain = "";
        if (Download || scale > 0)
        {
            chain = ",hwdownload,format=bgra";
            if (scale > 0) chain += $",scale=-2:{scale}:flags=bicubic";
            chain += Codec switch { "h264_nvenc" => "", "libx264" => ",format=yuv420p", _ => ",format=nv12" };
        }
        return $"-f lavfi -i \"ddagrab=output_idx={d.Index}:framerate={fps}:draw_mouse={mouse}{chain}\"";
    }

    /// <summary>Output-side scaling, only needed for GDI capture (desktop duplication scales in its input chain).</summary>
    public string ScaleArgs(DisplayInfo d, int height)
    {
        int scale = ScaleHeight(d, height);
        return DesktopDuplication || scale == 0 ? "" : $"-vf scale=-2:{scale}:flags=bicubic ";
    }

    private static int MaxMbps(int q) => q >= 30 ? 12 : q >= 26 ? 25 : q >= 22 ? 50 : 100;

    /// <param name="pixelsPerSecond">width × height × fps of what is encoded; 0 = unknown.</param>
    public string CodecArgs(int fps, VideoParams v, long pixelsPerSecond = 0)
    {
        int q = v.Level, m = v.Mbps, peak = Math.Max(m + 1, m * 3 / 2);
        string Effort(string fast, string balanced, string quality) => v.Effort switch { "Fast" => fast, "Quality" => quality, _ => balanced };
        string rate = $"-b:v {m}M -maxrate {peak}M -bufsize {m * 2}M";
        // A slow preset cannot keep up with high resolution × high frame rate (measured: an RTX 5070 does only
        // ~90 fps of 1440p on p5), and a late encoder drops frames, so the video stutters. Lighten it as the load grows.
        int load = pixelsPerSecond > 400_000_000 ? 2 : pixelsPerSecond > 250_000_000 ? 1 : 0;
        string nvPreset = load switch
        {
            2 => Effort("p1", "p3", "p4"),
            1 => Effort("p2", "p4", "p5"),
            _ => Effort("p3", "p5", "p7"),
        };
        string amfQuality = load > 0 ? Effort("speed", "speed", "balanced") : Effort("speed", "balanced", "quality");
        return Codec switch
        {
            "h264_nvenc" => $"-c:v h264_nvenc -preset {nvPreset} -tune hq -rc vbr "
                + (v.BitrateMode ? rate : $"-cq {q} -b:v 0 -maxrate {MaxMbps(q)}M -bufsize {MaxMbps(q) * 2}M") + $" -g {fps}",
            "h264_amf" => $"-c:v h264_amf -usage transcoding -quality {amfQuality} "
                + (v.BitrateMode ? "-rc vbr_peak " + rate : $"-rc cqp -qp_i {q} -qp_p {q} -qp_b {q}") + $" -g {fps}",
            "h264_qsv" => $"-c:v h264_qsv -preset {Effort("veryfast", "medium", "slow")} "
                + (v.BitrateMode ? rate : $"-global_quality {q}") + $" -g {fps}",
            _ => $"-c:v libx264 -preset {Effort("superfast", "veryfast", "faster")} "
                + (v.BitrateMode ? rate : $"-crf {q}") + $" -g {fps} -keyint_min {fps} -sc_threshold 0 -pix_fmt yuv420p",
        };
    }

    public static readonly EncoderChoice[] Candidates =
    {
        new("NVIDIA NVENC", true, false, "h264_nvenc"),
        new("AMD AMF", true, false, "h264_amf"),
        new("NVIDIA NVENC", true, true, "h264_nvenc"),
        new("AMD AMF", true, true, "h264_amf"),
        new("Intel Quick Sync", true, true, "h264_qsv"),
        new("x264 (CPU)", true, true, "libx264"),
        new("NVIDIA NVENC", false, false, "h264_nvenc"),
        new("x264 (CPU)", false, false, "libx264"),
    };

    /// <summary>
    /// Tries each capture/encoder combination with a tiny real encode and returns the first that works.
    /// A preferred encoder is tried first; if it does not work on this machine, the others are used.
    /// </summary>
    public static async Task<EncoderChoice?> DetectAsync(string ffmpeg, DisplayInfo display, string preferred = "Auto",
        ICollection<EncoderChoice>? exclude = null, WindowInfo? window = null)
    {
        var probe = new VideoParams(false, 28, 8, "Balanced");
        var order = Candidates.Where(c => c.Codec == preferred).Concat(Candidates.Where(c => c.Codec != preferred))
            .Where(c => exclude == null || !exclude.Contains(c))
            .Where(c => window == null || c.DesktopDuplication);   // window capture hands over GPU frames, like duplication
        foreach (var c in order)
        {
            var args = $"-hide_banner -loglevel error {c.InputArgs(display, 30, true, 0, window)} -frames:v 6 {c.CodecArgs(30, probe)} -f null -";
            var (code, err) = await FfmpegRunner.RunAsync(ffmpeg, args, null, 12000);
            Log.Write($"Encoder probe [{c.Label}, dda={c.DesktopDuplication}, download={c.Download}] exit={code}");
            if (code == 0)
            {
                if (preferred != "Auto" && c.Codec != preferred) Log.Write($"Preferred encoder {preferred} is not usable here, using {c.Codec}");
                return c;
            }
        }
        return null;
    }
}

public static class FfmpegRunner
{
    public static async Task<(int Code, string Err)> RunAsync(string ffmpeg, string args, string? workDir, int timeoutMs)
    {
        var psi = new ProcessStartInfo(ffmpeg, args)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = workDir ?? AppContext.BaseDirectory,
        };
        using var p = Process.Start(psi)!;
        var errTask = p.StandardError.ReadToEndAsync();
        using var cts = new CancellationTokenSource(timeoutMs);
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException)
        {
            try { p.Kill(true); } catch { }
            return (-1, "timeout");
        }
        return (p.ExitCode, await errTask);
    }
}

/// <summary>
/// Runs one FFmpeg process that continuously writes short MPEG-TS segments (video + every audio track).
/// Instant replay and normal recording are both just "cut a time range out of those segments",
/// so saving is a fast stream copy with no re-encoding.
/// </summary>
public sealed class CaptureEngine : IDisposable
{
    private const int SegmentSeconds = 4;

    private readonly AppSettings _s;
    private readonly AudioEngine _audio;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Queue<string> _stderr = new();
    private Process? _ff;
    private AudioPipe? _pipe;
    private string? _sessionDir;
    private List<string> _trackTitles = new();
    private Timer? _pruneTimer;
    private int _exports;
    private volatile bool _stopping;
    private bool _startedForRecording;

    public EncoderChoice? Encoder { get; private set; }
    public DisplayInfo? Display { get; private set; }
    public bool IsRunning => _ff != null;
    public bool IsStarting { get; private set; }
    public bool IsRecording { get; private set; }
    public DateTime RecordStartUtc { get; private set; }
    public DateTime EngineStartUtc { get; private set; }

    /// <summary>Raised (on any thread) whenever running / recording state changes.</summary>
    public event Action? StateChanged;
    /// <summary>Raised when FFmpeg dies unexpectedly.</summary>
    public event Action<string>? Faulted;

    public CaptureEngine(AppSettings settings, AudioEngine audio)
    {
        _s = settings;
        _audio = audio;
    }

    public static void CleanStaleBuffers()
    {
        try { if (Directory.Exists(AppPaths.BufferRoot)) Directory.Delete(AppPaths.BufferRoot, true); } catch { }
    }

    public void InvalidateEncoder() { Encoder = null; _windowRetryAt = default; _grabFallback = false; _upgradeTries = 0; }

    public async Task StartAsync()
    {
        await _gate.WaitAsync();
        try { await StartCoreAsync(); }
        finally { _gate.Release(); }
    }

    private async Task StartCoreAsync()
    {
        if (IsRunning) return;
        IsStarting = true;
        StateChanged?.Invoke();
        try
        {
            var ffmpeg = FfmpegLocator.Find() ?? throw new FileNotFoundException("FFmpeg not found");
            Display = Displays.Get(_s.Monitor);

            // A combination can pass the short probe and still fail in the real run (seen on some PCs with
            // desktop duplication). Try it once more, then fall back to the next combination that works.
            var failed = new HashSet<EncoderChoice>();
            int tries = 0;

            // Capture one chosen window if it is open (and not minimized: a minimized window gives no picture);
            // otherwise the whole screen, until the window shows up.
            Window = WindowList.Find(_s.CaptureWindowExe, _s.CaptureWindowTitle);
            if (Window != null && (WindowList.IsMinimized(Window.Hwnd) || Window.Width < 16 || Window.Height < 16)) Window = null;
            if (Window != null && DateTime.UtcNow < _windowRetryAt) Window = null;
            WindowMissing = _s.CaptureWindowExe.Length > 0 && Window == null;
            if (Window != null && Encoder is { DesktopDuplication: false }) Encoder = null;

            while (true)
            {
                Encoder ??= await EncoderChoice.DetectAsync(ffmpeg, Display, _s.Encoder, failed, Window);
                if (Encoder == null && Window != null)
                {
                    Log.Write("Window capture is not usable here, capturing the whole screen instead");
                    Window = null; WindowMissing = true; _windowRetryAt = DateTime.UtcNow.AddMinutes(5);
                    failed.Clear();
                    continue;
                }
                if (Encoder == null) throw new InvalidOperationException("No working screen capture / encoder combination was found");
                try
                {
                    await RunPipelineAsync(ffmpeg);
                    if (Encoder.DesktopDuplication) { _grabFallback = false; _upgradeTries = 0; }
                    break;
                }
                catch (InvalidOperationException ex)
                {
                    var choice = Encoder!;
                    Log.Write($"Start failed with [{choice.Label}, dda={choice.DesktopDuplication}, download={choice.Download}]: {ex.Message}");
                    bool grabFailed = choice.DesktopDuplication && ex.Message.Contains("ddagrab");
                    await StopCoreAsync();
                    if (Window != null)
                    {
                        // The window could not be captured (closed, minimized, protected): use the screen for now.
                        if (++tries < 2) { await Task.Delay(1000); continue; }
                        tries = 0;
                        Window = null; WindowMissing = true; _windowRetryAt = DateTime.UtcNow.AddMinutes(5);
                        continue;
                    }
                    // The display is often unavailable for several seconds while a game switches mode,
                    // so be patient with the screen grab before giving up on it.
                    if (++tries < (grabFailed ? 6 : 2)) { await Task.Delay(grabFailed ? 2000 : 1500); continue; }
                    tries = 0;
                    // When the screen grab itself is what failed, every desktop-duplication combination will fail too.
                    foreach (var c in EncoderChoice.Candidates)
                        if (c == choice || (grabFailed && c.DesktopDuplication)) failed.Add(c);
                    if (grabFailed)
                    {
                        _grabFallback = true;
                        _upgradeAt = DateTime.UtcNow.AddSeconds(_upgradeTries switch { 0 => 30, 1 => 120, _ => 600 });
                    }
                    Encoder = null;
                }
            }
        }
        catch
        {
            await StopCoreAsync();
            throw;
        }
        finally
        {
            IsStarting = false;
            StateChanged?.Invoke();
        }
        // The picture was lost in the instant between the start check and now.
        if (_videoLost && _ff is { } lost) Recover(lost, "picture lost right after start");
    }

    /// <summary>The window being captured, or null when the whole screen is.</summary>
    public WindowInfo? Window { get; private set; }
    /// <summary>A window was chosen but is not open / capturable right now, so the screen is captured.</summary>
    public bool WindowMissing { get; private set; }
    private DateTime _windowRetryAt;

    /// <summary>Follows the chosen window: back to the screen when it closes, back to the window when it returns.</summary>
    private void WatchWindow()
    {
        var p = _ff;
        if (p == null || IsStarting) return;
        if (Window != null)
        {
            if (!WindowList.Exists(Window.Hwnd)) Recover(p, "the captured window was closed");
            else if (WindowList.IsMinimized(Window.Hwnd)) Recover(p, "the captured window was minimized");
        }
        else if (WindowMissing && !IsRecording && Volatile.Read(ref _exports) == 0 && DateTime.UtcNow >= _windowRetryAt)
        {
            var w = WindowList.Find(_s.CaptureWindowExe, _s.CaptureWindowTitle);
            if (w != null && !WindowList.IsMinimized(w.Hwnd) && w.Width >= 16) Recover(p, "the chosen window is open now");
        }
    }

    private volatile bool _videoLost;
    private bool _grabFallback;      // running on GDI because desktop duplication failed
    private DateTime _upgradeAt;     // when to try desktop duplication again
    private int _upgradeTries;
    private int _upgrading;

    private static bool IsVideoLoss(string line) =>
        line.Contains("AcquireNextFrame failed") || line.Contains("ReleaseFrame failed") || line.Contains("Error during demuxing");

    /// <summary>While on the GDI fallback, checks now and then whether desktop duplication works again
    /// (it is much lighter) and switches back to it.</summary>
    private void TryUpgrade()
    {
        if (!_grabFallback || IsRecording || !IsRunning || Volatile.Read(ref _exports) > 0 || DateTime.UtcNow < _upgradeAt) return;
        if (Interlocked.Exchange(ref _upgrading, 1) == 1) return;
        _upgradeTries++;
        _upgradeAt = DateTime.UtcNow.AddSeconds(_upgradeTries switch { 1 => 120, _ => 600 });
        Task.Run(async () =>
        {
            try
            {
                var ffmpeg = FfmpegLocator.Find();
                var display = Display;
                if (ffmpeg == null || display == null) return;
                var v = VideoParams.From(_s);
                var order = EncoderChoice.Candidates.Where(c => c.DesktopDuplication)
                    .OrderByDescending(c => c.Codec == _s.Encoder);
                foreach (var c in order)
                {
                    // Three seconds with the real settings: the short start-up probe can pass where the real run fails.
                    var args = $"-hide_banner -loglevel error {c.InputArgs(display, _s.Fps, _s.CaptureCursor, _s.ResolutionHeight)} -t 3 {c.CodecArgs(_s.Fps, v, PixelsPerSecond())} -f null -";
                    var (code, err) = await FfmpegRunner.RunAsync(ffmpeg, args, null, 15000);
                    bool ok = code == 0 && !err.Contains("failed") && !err.Contains("Error");
                    Log.Write($"Desktop duplication re-check [{c.Label}, download={c.Download}] ok={ok}");
                    if (!ok) continue;
                    await _gate.WaitAsync();
                    try
                    {
                        if (!IsRunning || IsRecording || !_grabFallback) return;
                        await StopCoreAsync();
                        Encoder = c;
                        await StartCoreAsync();
                    }
                    catch (Exception ex) { Log.Write("Switching back to desktop duplication failed: " + ex.Message); Faulted?.Invoke(ex.Message); }
                    finally { _gate.Release(); }
                    return;
                }
            }
            finally { Interlocked.Exchange(ref _upgrading, 0); }
        });
    }

    private async Task RunPipelineAsync(string ffmpeg)
    {
        {
            _videoLost = false;
            _sessionDir = Path.Combine(AppPaths.BufferRoot, DateTime.Now.ToString("yyyyMMdd_HHmmss_fff"));
            Directory.CreateDirectory(_sessionDir);

            _audio.Start();
            var tracks = _audio.EnabledTracks();
            _pipe = tracks.Count > 0 ? _audio.OpenPipe(tracks) : null;

            var args = BuildArgs(tracks);
            Log.Write("ffmpeg " + args);
            var psi = new ProcessStartInfo(ffmpeg, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardInput = true,
                StandardErrorEncoding = Encoding.UTF8,
                WorkingDirectory = _sessionDir,
            };
            lock (_stderr) _stderr.Clear();
            _stopping = false;
            var p = new Process { StartInfo = psi, EnableRaisingEvents = true };
            p.ErrorDataReceived += (_, e) =>
            {
                if (string.IsNullOrWhiteSpace(e.Data)) return;
                lock (_stderr) { _stderr.Enqueue(e.Data); while (_stderr.Count > 25) _stderr.Dequeue(); }
                Log.Write("[ffmpeg] " + e.Data);
                // The screen input can end on its own (resolution / fullscreen switch, UAC, lock screen).
                // FFmpeg then keeps writing audio with no picture, so restart the whole pipeline.
                if (IsVideoLoss(e.Data))
                {
                    _videoLost = true;
                    Recover(p, e.Data);
                }
            };
            p.Exited += (_, _) => OnExited(p);
            p.Start();
            ChildJob.Adopt(p);
            p.BeginErrorReadLine();
            try { p.PriorityClass = ProcessPriorityClass.AboveNormal; } catch { }
            _ff = p;

            // Ready once the first segment file exists.
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 15000)
            {
                if (p.HasExited) throw new InvalidOperationException("FFmpeg exited: " + StderrTail());
                if (_videoLost) break;
                if (Directory.EnumerateFiles(_sessionDir, "seg_*.ts").Any()) break;
                await Task.Delay(100);
            }
            // FFmpeg keeps running with audio only when the screen grab dies, so that is a failed start too.
            if (!_videoLost) await Task.Delay(400);
            if (_videoLost) throw new InvalidOperationException("Screen grab failed (ddagrab): " + StderrTail());
            if (!Directory.EnumerateFiles(_sessionDir, "seg_*.ts").Any())
                throw new InvalidOperationException("FFmpeg produced no output: " + StderrTail());

            EngineStartUtc = SegmentList()[0].Start;
            _pruneTimer = new Timer(_ => Prune(), null, 5000, 5000);
        }
    }

    private string BuildArgs(List<AudioTrack> tracks)
    {
        var sb = new StringBuilder("-hide_banner -loglevel warning -nostats -y ");
        var input = Encoder!.InputArgs(Display!, _s.Fps, _s.CaptureCursor, _s.ResolutionHeight, Window);
        // Developer aid: LAQTA_TEST_FAIL_DDA=1 breaks desktop duplication in the real run (not the probe),
        // to exercise the fallback to the next capture method.
        if (Environment.GetEnvironmentVariable("LAQTA_TEST_FAIL_DDA") == "1")
            input = input.Replace($"output_idx={Display!.Index}", "output_idx=99");
        sb.Append(input).Append(' ');
        _trackTitles = new List<string>();

        if (_pipe != null)
        {
            int n = tracks.Count;
            sb.Append($"-thread_queue_size 1024 -f s16le -ar {CoreAudio.SampleRate} -ac {n * 2} -i {_pipe.FullPath} ");

            bool mix = _s.IncludeMix && n > 1;
            int outputs = n + (mix ? 1 : 0);
            var fc = new StringBuilder();
            fc.Append("[1:a]asplit=").Append(outputs);
            for (int i = 0; i < outputs; i++) fc.Append($"[s{i}]");
            fc.Append(';');
            var maps = new List<string>();
            int idx = 0;
            if (mix)
            {
                // "Speakers" already carries the game, Discord and the browser, so those are left out of the mix
                // when it is on (adding them again would double them).
                bool speakers = tracks.Any(t => t.Kind == TrackKind.System);
                var inMix = Enumerable.Range(0, n).Where(i => !speakers || tracks[i].Kind is TrackKind.System or TrackKind.Mic).ToList();
                var left = string.Join("+", inMix.Select(i => "c" + i * 2));
                var right = string.Join("+", inMix.Select(i => "c" + (i * 2 + 1)));
                // Float samples + a limiter: summing several loud sources would otherwise clip and distort the mix.
                fc.Append($"[s{idx}]aformat=sample_fmts=fltp,pan=stereo|c0={left}|c1={right},alimiter=limit=0.95:level=disabled[mix];");
                maps.Add("[mix]");
                _trackTitles.Add("Mix");
                idx++;
            }
            for (int i = 0; i < n; i++, idx++)
            {
                fc.Append($"[s{idx}]pan=stereo|c0=c{i * 2}|c1=c{i * 2 + 1}[t{i}];");
                maps.Add($"[t{i}]");
                _trackTitles.Add(tracks[i].EnglishName);
            }
            fc.Length--; // trailing ';'
            sb.Append($"-filter_complex \"{fc}\" -map 0:v ");
            foreach (var m in maps) sb.Append($"-map {m} ");
            sb.Append($"-c:a aac -b:a {_s.AudioBitrateKbps}k ");
        }
        else sb.Append("-map 0:v ");

        sb.Append(Encoder.ScaleArgs(Display!, _s.ResolutionHeight));
        sb.Append(Encoder.CodecArgs(_s.Fps, VideoParams.From(_s), PixelsPerSecond())).Append(' ');
        sb.Append($"-fps_mode cfr -r {_s.Fps} ");
        sb.Append($"-f segment -segment_time {SegmentSeconds} -segment_format mpegts -reset_timestamps 0 -flush_packets 1 seg_%06d.ts");
        return sb.ToString();
    }

    /// <summary>Encoded width × height × fps, after any downscale.</summary>
    private long PixelsPerSecond()
    {
        var d = Display;
        if (d == null) return 0;
        long w = Window?.Width ?? d.Width, h = Window?.Height ?? d.Height;
        int scaled = EncoderChoice.ScaleHeight(d with { Height = (int)h }, _s.ResolutionHeight);
        if (scaled > 0 && h > 0) { w = w * scaled / h; h = scaled; }
        return w * h * _s.Fps;
    }

    private string StderrTail()
    {
        lock (_stderr) return string.Join(" | ", _stderr.TakeLast(8));
    }

    private void OnExited(Process p)
    {
        if (_stopping || _ff != p || IsStarting) return;   // while starting, the start loop handles it
        var tail = StderrTail();
        Log.Write("FFmpeg exited unexpectedly: " + tail);
        // Died right after starting: restarting would only loop, so report it instead.
        if ((DateTime.UtcNow - EngineStartUtc).TotalSeconds >= 20) { Recover(p, tail); return; }
        Task.Run(async () =>
        {
            await _gate.WaitAsync();
            try { if (_ff == p) await StopCoreAsync(); }
            finally { _gate.Release(); }
            Faulted?.Invoke(tail);
        });
    }

    private int _recovering;

    /// <summary>Restarts capture after the picture was lost. A recording in progress is saved up to
    /// that point and continues in a new file.</summary>
    private void Recover(Process p, string why)
    {
        if (_stopping || _ff != p || IsStarting) return;
        if (Interlocked.Exchange(ref _recovering, 1) == 1) return;
        Log.Write("Screen capture lost, restarting: " + why);
        Task.Run(async () =>
        {
            try
            {
                bool wasRecording = IsRecording, startedForRecording = _startedForRecording;
                if (wasRecording)
                {
                    try { Log.Write("Recording saved before restart: " + await StopRecordingAsync()); }
                    catch (Exception ex) { Log.Write("Could not save the recording before restart: " + ex.Message); }
                }
                await _gate.WaitAsync();
                try
                {
                    if (_ff != null && _ff != p) return;          // someone else already restarted it
                    await StopCoreAsync();
                    Exception? last = null;
                    for (int attempt = 0; attempt < 15; attempt++)
                    {
                        // The display is often unavailable for a few seconds while it switches mode.
                        await Task.Delay(attempt == 0 ? 500 : 2000);
                        try
                        {
                            await StartCoreAsync();
                            if (wasRecording)
                            {
                                _startedForRecording = startedForRecording;
                                RecordStartUtc = EngineStartUtc;
                                IsRecording = true;
                                StateChanged?.Invoke();
                            }
                            Log.Write("Screen capture restarted");
                            return;
                        }
                        catch (Exception ex) { last = ex; Log.Write("Restart attempt failed: " + ex.Message); }
                    }
                    Faulted?.Invoke(last?.Message ?? why);
                }
                finally { _gate.Release(); }
            }
            finally { Interlocked.Exchange(ref _recovering, 0); }
        });
    }

    public async Task StopAsync()
    {
        await _gate.WaitAsync();
        try { await StopCoreAsync(); }
        finally { _gate.Release(); }
    }

    private async Task StopCoreAsync()
    {
        _stopping = true;
        _pruneTimer?.Dispose();
        _pruneTimer = null;
        var p = _ff;
        _ff = null;
        IsRecording = false;
        if (p != null)
        {
            try
            {
                if (!p.HasExited)
                {
                    try { p.StandardInput.Write("q"); p.StandardInput.Flush(); } catch { }
                    using var cts = new CancellationTokenSource(4000);
                    try { await p.WaitForExitAsync(cts.Token); }
                    catch (OperationCanceledException) { try { p.Kill(true); } catch { } }
                }
            }
            catch { }
            p.Dispose();
        }
        _pipe?.Dispose();
        _pipe = null;
        _audio.Stop();

        // Wait for any in-flight export before deleting the buffer.
        var dir = _sessionDir;
        _sessionDir = null;
        if (dir != null)
            _ = Task.Run(async () =>
            {
                while (Volatile.Read(ref _exports) > 0) await Task.Delay(100);
                try { Directory.Delete(dir, true); } catch { }
            });
        StateChanged?.Invoke();
    }

    /// <summary>Applies changed settings by restarting the pipeline (skipped while recording).</summary>
    public async Task RestartAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (!IsRunning || IsRecording) return;
            await StopCoreAsync();
            await StartCoreAsync();
        }
        finally { _gate.Release(); }
    }

    private sealed record Segment(string Path, DateTime Start);

    private List<Segment> SegmentList()
    {
        var dir = _sessionDir;
        if (dir == null || !Directory.Exists(dir)) return new List<Segment>();
        return Directory.GetFiles(dir, "seg_*.ts").OrderBy(f => f, StringComparer.Ordinal)
            .Select(f => new Segment(f, File.GetCreationTimeUtc(f))).ToList();
    }

    private void Prune()
    {
        TryUpgrade();
        WatchWindow();
        if (Volatile.Read(ref _exports) > 0) return;
        try
        {
            var keepFrom = DateTime.UtcNow.AddSeconds(-(_s.ReplayEnabled ? _s.ReplaySeconds : 0) - 3 * SegmentSeconds);
            if (IsRecording && RecordStartUtc.AddSeconds(-SegmentSeconds) < keepFrom) keepFrom = RecordStartUtc.AddSeconds(-SegmentSeconds);
            var segs = SegmentList();
            for (int i = 0; i < segs.Count - 1; i++)
            {
                if (segs[i + 1].Start < keepFrom) { try { File.Delete(segs[i].Path); } catch { } }
                else break;
            }
        }
        catch { }
    }

    public async Task StartRecordingAsync()
    {
        await _gate.WaitAsync();
        try
        {
            if (IsRecording) return;
            if (!IsRunning)
            {
                await StartCoreAsync();
                _startedForRecording = true;
                RecordStartUtc = EngineStartUtc;
            }
            else
            {
                _startedForRecording = false;
                RecordStartUtc = DateTime.UtcNow;
            }
            IsRecording = true;
        }
        finally { _gate.Release(); }
        StateChanged?.Invoke();
    }

    public async Task<string?> StopRecordingAsync()
    {
        if (!IsRecording || !IsRunning) return null;
        var to = DateTime.UtcNow;
        var from = RecordStartUtc;
        var path = NewFile("Rec");
        Interlocked.Increment(ref _exports);
        try
        {
            IsRecording = false;
            StateChanged?.Invoke();
            await ExportAsync(from, to, path);
        }
        finally { Interlocked.Decrement(ref _exports); }
        if (!_s.ReplayEnabled || (_startedForRecording && !_s.ReplayEnabled)) await StopAsync();
        return path;
    }

    /// <summary>Saves the last N seconds (the instant-replay window) to a file.</summary>
    public async Task<string?> SaveReplayAsync()
    {
        if (!IsRunning) return null;
        var to = DateTime.UtcNow;
        var from = to.AddSeconds(-_s.ReplaySeconds);
        if (from < EngineStartUtc) from = EngineStartUtc;
        var path = NewFile("Replay");
        Interlocked.Increment(ref _exports);
        try { await ExportAsync(from, to, path); }
        finally { Interlocked.Decrement(ref _exports); }
        return path;
    }

    /// <summary>A new clip path in the folder of the game being played (see <see cref="GameTracker"/>).</summary>
    private string NewFile(string kind)
    {
        string game;
        try { game = GameTracker.Current(_s, Window); }
        catch (Exception ex) { Log.Write("Game name: " + ex.Message); game = GameTracker.Fallback; }
        return GameTracker.NewPath(_s.OutputDir, game, kind, ".mp4");
    }

    private async Task ExportAsync(DateTime from, DateTime to, string outPath)
    {
        var dir = _sessionDir ?? throw new InvalidOperationException("Capture is not running");
        var ffmpeg = FfmpegLocator.Find() ?? throw new FileNotFoundException("FFmpeg not found");

        // Give the encoder and muxer a moment to flush everything up to "now" to disk.
        var wait = to.AddMilliseconds(1300) - DateTime.UtcNow;
        if (wait > TimeSpan.Zero) await Task.Delay(wait);

        var segs = SegmentList();
        var chosen = new List<Segment>();
        for (int i = 0; i < segs.Count; i++)
        {
            var end = i + 1 < segs.Count ? segs[i + 1].Start : DateTime.MaxValue;
            if (end > from && segs[i].Start < to) chosen.Add(segs[i]);
        }
        // A captured window gives no frames while it is minimised, so its segments stay empty and there is nothing to save.
        chosen.RemoveAll(s => { try { using var f = new FileStream(s.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); return f.Length < 188 * 4; } catch { return true; } });
        if (chosen.Count == 0) throw new NoPictureException();

        var first = chosen[0].Start;
        // Keyframes sit on whole seconds from the start of a segment (GOP = 1 s), so cut on a whole
        // second: a stream copy can only begin on a keyframe, and anything else leaves audio with no picture.
        double offset = Math.Floor(Math.Max(0, (from - first).TotalSeconds));
        double duration = Math.Max(0.5, (to - first).TotalSeconds - offset);
        if (offset > 0) offset -= 0.03;

        // TS segments are byte-concatenable, so join them physically: timestamps stay continuous.
        var listName = $"export_{Guid.NewGuid():N}.txt";
        var listPath = Path.Combine(dir, listName);
        await File.WriteAllLinesAsync(listPath, chosen.Select(c => Path.GetFileName(c.Path)));

        var inv = CultureInfo.InvariantCulture;
        var sb = new StringBuilder("-hide_banner -loglevel error -y ");
        if (offset > 0.05) sb.Append($"-ss {offset.ToString("0.###", inv)} ");
        sb.Append($"-i \"concatf:{listName}\" -t {duration.ToString("0.###", inv)} -map 0 -c copy -movflags +faststart ");
        for (int i = 0; i < _trackTitles.Count; i++)
            sb.Append($"-metadata:s:a:{i} title=\"{_trackTitles[i]}\" -metadata:s:a:{i} handler_name=\"{_trackTitles[i]}\" ");
        sb.Append($"\"{outPath}\"");

        try
        {
            // Long recordings on a slow disk need more than a fixed limit.
            int timeout = (int)Math.Max(10 * 60, duration * 2) * 1000;
            var (code, err) = await FfmpegRunner.RunAsync(ffmpeg, sb.ToString(), dir, timeout);
            // The faststart pass rewrites the whole file, so try once without it before giving up.
            if (code != 0) (code, err) = await FfmpegRunner.RunAsync(ffmpeg, sb.ToString().Replace("-movflags +faststart ", ""), dir, timeout);
            if (code != 0 || !File.Exists(outPath))
            {
                Log.Write($"Export failed ({code}): {err}");
                try { File.Delete(outPath); } catch { }   // do not leave an empty file behind
                await RescueAsync(chosen, Path.ChangeExtension(outPath, ".ts"));
                throw new InvalidOperationException("Export failed: " + err.Trim().Split('\n').LastOrDefault());
            }
        }
        finally { try { File.Delete(listPath); } catch { } }
    }

    /// <summary>Nothing was captured in the time asked for.</summary>
    public sealed class NoPictureException() : InvalidOperationException("Nothing was captured in this time");

    /// <summary>The buffer is deleted later, so when an export fails the raw segments are joined into a
    /// playable .ts file next to where the clip would have been.</summary>
    private static async Task RescueAsync(List<Segment> segments, string path)
    {
        try
        {
            await using var target = File.Create(path);
            foreach (var s in segments)
            {
                await using var source = new FileStream(s.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                await source.CopyToAsync(target);
            }
            Log.Write("Raw copy kept after the failed export: " + path);
        }
        catch (Exception ex) { Log.Write("Could not keep a raw copy: " + ex.Message); }
    }

    public void Dispose()
    {
        try { StopAsync().Wait(6000); } catch { }
    }
}
