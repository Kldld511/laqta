using System.Text.Json;

namespace Laqta.Core;

public sealed class TrackSettings
{
    public bool Enabled { get; set; } = true;
    public double Gain { get; set; } = 1.0;
    /// <summary>Game: exe name ("" = auto). Mic: device id ("" = default).</summary>
    public string Target { get; set; } = "";
}

public sealed class AppSettings
{
    public string OutputDir { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "Laqta");
    public int Fps { get; set; } = 60;
    /// <summary>Name of the preset the detailed values below match: Low / Medium / High / Ultra, or Custom.</summary>
    public string Quality { get; set; } = "High";

    /// <summary>"Simple" shows presets only, "Advanced" shows every detailed control.</summary>
    public string SettingsMode { get; set; } = "Simple";
    /// <summary>"Auto" or an FFmpeg encoder name (h264_nvenc, h264_amf, h264_qsv, libx264).</summary>
    public string Encoder { get; set; } = "Auto";
    /// <summary>Output height in pixels; 0 = the display's own resolution. Never upscales.</summary>
    public int ResolutionHeight { get; set; } = 0;
    /// <summary>"Quality" (constant quality level) or "Bitrate" (target bitrate).</summary>
    public string RateMode { get; set; } = "Quality";
    /// <summary>CQ / CRF / QP value, lower = better picture and bigger files.</summary>
    public int QualityLevel { get; set; } = 22;
    public int VideoBitrateMbps { get; set; } = 20;
    /// <summary>Fast / Balanced / Quality — how hard the encoder works per frame.</summary>
    public string EncoderEffort { get; set; } = "Balanced";
    public int AudioBitrateKbps { get; set; } = 192;

    public bool ReplayEnabled { get; set; } = true;
    public int ReplaySeconds { get; set; } = 120;
    public int Monitor { get; set; } = 0;
    /// <summary>Program whose window is captured instead of the whole screen ("" = whole screen).</summary>
    public string CaptureWindowExe { get; set; } = "";
    /// <summary>Title of that window when it was picked, to tell several windows of one program apart.</summary>
    public string CaptureWindowTitle { get; set; } = "";
    public bool CaptureCursor { get; set; } = true;
    public bool IncludeMix { get; set; } = true;

    public TrackSettings Game { get; set; } = new();
    public TrackSettings Mic { get; set; } = new();
    public TrackSettings Discord { get; set; } = new();
    public TrackSettings Browser { get; set; } = new();
    /// <summary>Everything the speakers play (game, voice chat, music), as one track.</summary>
    public TrackSettings System { get; set; } = new();

    public string HotkeyRecord { get; set; } = "Ctrl+F9";
    public string HotkeyReplay { get; set; } = "Ctrl+F10";
    public string HotkeyScreenshot { get; set; } = "Ctrl+F12";

    public string Language { get; set; } = "ar";
    public string Theme { get; set; } = "Violet";
    public bool MinimizeToTray { get; set; } = true;
    /// <summary>Start Laqta in the tray when the user signs in to Windows (see Autostart).</summary>
    public bool StartWithWindows { get; set; } = true;
    public bool Sounds { get; set; } = true;

    /// <summary>Serve the clips to the phone app (see PhoneServer). Off until the user turns it on.</summary>
    public bool PhoneEnabled { get; set; } = false;
    public int PhonePort { get; set; } = 47800;
    /// <summary>Secret part of the phone address; a new one cuts off every phone that had the old link.</summary>
    public string PhoneKey { get; set; } = "";

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    public const int MinReplaySeconds = 5, MaxReplaySeconds = 3600;
    public const int MinQualityLevel = 14, MaxQualityLevel = 36;
    public const int MinVideoMbps = 1, MaxVideoMbps = 200;
    public static readonly string[] PresetNames = { "Low", "Medium", "High", "Ultra" };
    public static readonly string[] EncoderNames = { "Auto", "h264_nvenc", "h264_amf", "h264_qsv", "libx264" };
    public static readonly int[] AudioBitrates = { 96, 128, 160, 192, 256, 320 };

    private static (int Level, string Effort, int AudioKbps) PresetValues(string name) => name switch
    {
        "Low" => (30, "Balanced", 128),
        "Medium" => (26, "Balanced", 160),
        "Ultra" => (18, "Quality", 320),
        _ => (22, "Balanced", 192),
    };

    /// <summary>Sets every detailed quality value to what the named preset stands for.</summary>
    public void ApplyPreset(string name)
    {
        if (!PresetNames.Contains(name)) name = "High";
        var p = PresetValues(name);
        RateMode = "Quality";
        QualityLevel = p.Level;
        ResolutionHeight = 0;
        EncoderEffort = p.Effort;
        AudioBitrateKbps = p.AudioKbps;
        Quality = name;
    }

    /// <summary>The preset whose values equal the current detailed values, or "Custom".</summary>
    public string MatchPreset()
    {
        if (RateMode != "Quality" || ResolutionHeight != 0) return "Custom";
        foreach (var name in PresetNames)
            if (PresetValues(name) == (QualityLevel, EncoderEffort, AudioBitrateKbps)) return name;
        return "Custom";
    }

    /// <summary>Clamps everything to a supported value (hand-edited or older settings files).</summary>
    public void Normalize()
    {
        if (SettingsMode != "Advanced") SettingsMode = "Simple";
        if (!EncoderNames.Contains(Encoder)) Encoder = "Auto";
        if (RateMode != "Bitrate") RateMode = "Quality";
        if (EncoderEffort is not ("Fast" or "Quality")) EncoderEffort = "Balanced";
        if (!AudioBitrates.Contains(AudioBitrateKbps)) AudioBitrateKbps = 192;
        if (ResolutionHeight < 0) ResolutionHeight = 0;
        ResolutionHeight -= ResolutionHeight % 2;
        Fps = Math.Clamp(Fps, 10, 240);
        QualityLevel = Math.Clamp(QualityLevel, MinQualityLevel, MaxQualityLevel);
        VideoBitrateMbps = Math.Clamp(VideoBitrateMbps, MinVideoMbps, MaxVideoMbps);
        ReplaySeconds = Math.Clamp(ReplaySeconds, MinReplaySeconds, MaxReplaySeconds);
        CaptureWindowExe ??= ""; CaptureWindowTitle ??= "";
        PhoneKey ??= "";
        if (PhonePort is < 1024 or > 65000) PhonePort = 47800;
        HotkeyRecord ??= ""; HotkeyReplay ??= ""; HotkeyScreenshot ??= "";
        Quality = MatchPreset();
    }

    public static AppSettings Load()
    {
        AppSettings? s = null;
        try
        {
            if (File.Exists(AppPaths.SettingsFile))
            {
                var text = File.ReadAllText(AppPaths.SettingsFile);
                s = JsonSerializer.Deserialize<AppSettings>(text);
                // Files written before the detailed controls existed only carry the preset name.
                using var doc = JsonDocument.Parse(text);
                if (s != null && !doc.RootElement.TryGetProperty(nameof(QualityLevel), out _)) s.ApplyPreset(s.Quality);
            }
        }
        catch { s = null; }
        s ??= new AppSettings();
        s.Normalize();
        return s;
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(AppPaths.DataDir);
            File.WriteAllText(AppPaths.SettingsFile, JsonSerializer.Serialize(this, JsonOpts));
        }
        catch { }
    }
}

public static class AppPaths
{
    /// <summary>Set LAQTA_DATA_DIR to run a second, isolated copy (own settings, buffer and log) for testing.</summary>
    public static string? DataDirOverride
    {
        get
        {
            var v = Environment.GetEnvironmentVariable("LAQTA_DATA_DIR");
            return string.IsNullOrWhiteSpace(v) ? null : v;
        }
    }
    public static string DataDir => DataDirOverride
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Laqta");
    public static string SettingsFile => Path.Combine(DataDir, "settings.json");
    public static string BufferRoot => Path.Combine(DataDir, "buffer");
    public static string ThumbDir => Path.Combine(DataDir, "thumbs");
    public static string LogFile => Path.Combine(DataDir, "laqta.log");
}

public static class Log
{
    private static readonly object Lock = new();

    public static void Write(string message)
    {
        try
        {
            lock (Lock)
            {
                Directory.CreateDirectory(AppPaths.DataDir);
                var fi = new FileInfo(AppPaths.LogFile);
                if (fi.Exists && fi.Length > 2_000_000) fi.Delete();
                File.AppendAllText(AppPaths.LogFile, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {message}{Environment.NewLine}");
            }
        }
        catch { }
    }
}

public static class FfmpegLocator
{
    private static string? _cached;

    /// <summary>Forget the remembered path (after the first-run setup installed a copy).</summary>
    public static void Reset() => _cached = null;

    public static string? Find()
    {
        if (_cached != null && File.Exists(_cached)) return _cached;
        var candidates = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe"),
            Path.Combine(AppContext.BaseDirectory, "ffmpeg", "bin", "ffmpeg.exe"),
            FfmpegInstaller.InstalledExe,   // downloaded by the first-run setup
        };
        var pathVar = (Environment.GetEnvironmentVariable("PATH") ?? "") + ";" +
                      (Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User) ?? "") + ";" +
                      (Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine) ?? "");
        foreach (var dir in pathVar.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try { candidates.Add(Path.Combine(dir, "ffmpeg.exe")); } catch { }
        }
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        candidates.Add(Path.Combine(local, "Microsoft", "WinGet", "Links", "ffmpeg.exe"));
        foreach (var c in candidates)
        {
            try { if (File.Exists(c)) return _cached = c; } catch { }
        }
        try
        {
            var pkgs = Path.Combine(local, "Microsoft", "WinGet", "Packages");
            if (Directory.Exists(pkgs))
                foreach (var dir in Directory.GetDirectories(pkgs, "Gyan.FFmpeg*"))
                {
                    var hit = Directory.EnumerateFiles(dir, "ffmpeg.exe", SearchOption.AllDirectories).FirstOrDefault();
                    if (hit != null) return _cached = hit;
                }
        }
        catch { }
        return null;
    }
}
