using System.Diagnostics;
using Laqta.Audio;

namespace Laqta.Core;

/// <summary>
/// Remembers which game (or app) the user is in, so saved clips and screenshots can be named after it
/// and sorted into a folder per game. A fullscreen app wins over windowed ones until another fullscreen
/// app takes focus or it closes, so alt-tabbing to Discord does not change the name.
/// </summary>
public static class GameTracker
{
    private sealed record Seen(int Pid, string Exe, string Title);

    private static readonly object Lock = new();
    private static Seen? _fullscreen, _lastApp;
    private static Timer? _timer;

    /// <summary>Folder used when no game or app could be told apart (desktop, shell only).</summary>
    public const string Fallback = "Desktop";

    public static void Start() => _timer ??= new Timer(_ => Poll(), null, 0, 1500);

    private static void Poll()
    {
        try
        {
            var (hwnd, pid, fullscreen) = ProcessResolver.Foreground();
            if (pid == 0 || pid == Environment.ProcessId) return;
            string exe, title;
            try { using var p = Process.GetProcessById(pid); exe = p.ProcessName; title = p.MainWindowTitle; }
            catch { return; }
            if (ProcessResolver.IsShell(exe)) return;
            var seen = new Seen(pid, exe, title);
            lock (Lock)
            {
                // A fullscreen Discord or browser is still not a game; remember it only as a plain app.
                if (fullscreen && !ProcessResolver.IsDiscord(exe) && !ProcessResolver.IsBrowser(exe)) _fullscreen = seen;
                _lastApp = seen;
            }
        }
        catch { }
    }

    private static bool Alive(Seen s)
    {
        try { using var p = Process.GetProcessById(s.Pid); return !p.HasExited && p.ProcessName == s.Exe; }
        catch { return false; }
    }

    /// <summary>
    /// The name to file a clip under: the window being captured, else the fullscreen game the user is in,
    /// else the game picked for the game audio track (when it is running), else the last app they used.
    /// What is actually on screen wins over settings, so a different game gets its own folder.
    /// </summary>
    public static string Current(AppSettings s, WindowInfo? capturedWindow)
    {
        Poll();
        if (capturedWindow != null) return FriendlyName(capturedWindow.Exe, capturedWindow.Title);
        Seen? fullscreen, last;
        lock (Lock)
        {
            if (_fullscreen != null && !Alive(_fullscreen)) _fullscreen = null;
            fullscreen = _fullscreen;
            last = _lastApp;
        }
        if (fullscreen != null) return FriendlyName(fullscreen.Exe, fullscreen.Title);
        var target = s.Game?.Target;
        if (!string.IsNullOrWhiteSpace(target) && Process.GetProcessesByName(target).Length > 0) return FriendlyName(target, "");
        return last == null ? Fallback : FriendlyName(last.Exe, last.Title);
    }

    private static readonly Dictionary<string, string> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        ["java"] = "Minecraft", ["javaw"] = "Minecraft", ["minecraft.windows"] = "Minecraft",
        ["robloxplayerbeta"] = "Roblox", ["valorant-win64-shipping"] = "VALORANT", ["cs2"] = "Counter-Strike 2",
        ["fortniteclient-win64-shipping"] = "Fortnite", ["r5apex"] = "Apex Legends", ["r5apex_dx12"] = "Apex Legends",
        ["gta5"] = "GTA V", ["gta5_enhanced"] = "GTA V", ["rocketleague"] = "Rocket League",
        ["overwatch"] = "Overwatch 2", ["league of legends"] = "League of Legends", ["eldenring"] = "ELDEN RING",
        ["cod"] = "Call of Duty", ["fc25"] = "EA SPORTS FC", ["fc26"] = "EA SPORTS FC",
        ["discord"] = "Discord", ["brave"] = "Brave", ["chrome"] = "Chrome", ["msedge"] = "Edge", ["firefox"] = "Firefox",
    };

    private static readonly string[] GenericProducts =
        { "Microsoft", "Windows", "Java", "Unreal", "Unity", "Electron", "Chromium", "Operating System", "Platform", "Launcher" };

    /// <summary>A readable game name that is also a safe folder / file name.</summary>
    public static string FriendlyName(string exe, string title)
    {
        string name = "";
        if (Known.TryGetValue(exe, out var known)) name = known;
        else
        {
            try
            {
                var path = Process.GetProcessesByName(exe).Select(p => { try { return p.MainModule?.FileName; } catch { return null; } finally { p.Dispose(); } })
                    .FirstOrDefault(f => f != null);
                if (path != null)
                {
                    var v = FileVersionInfo.GetVersionInfo(path);
                    foreach (var candidate in new[] { v.ProductName, v.FileDescription })
                        if (!string.IsNullOrWhiteSpace(candidate) && !GenericProducts.Any(g => candidate.Contains(g, StringComparison.OrdinalIgnoreCase)))
                        { name = candidate.Trim(); break; }
                }
            }
            catch { }
            if (name.Length == 0) name = exe.Length > 0 ? char.ToUpperInvariant(exe[0]) + exe[1..] : Fallback;
        }
        return Safe(name);
    }

    public static string Safe(string name)
    {
        var bad = Path.GetInvalidFileNameChars();
        var clean = new string(name.Select(c => bad.Contains(c) || c is '™' or '®' or '©' ? ' ' : c).ToArray());
        clean = string.Join(' ', clean.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Trim(' ', '.');
        if (clean.Length > 40) clean = clean[..40].Trim();
        return clean.Length == 0 ? Fallback : clean;
    }

    /// <summary>A new file path inside the game's own folder: &lt;output&gt;\&lt;Game&gt;\&lt;Game&gt;_&lt;Kind&gt;_&lt;time&gt;.&lt;ext&gt;</summary>
    public static string NewPath(string outputDir, string game, string kind, string ext)
    {
        var dir = Path.Combine(outputDir, game);
        Directory.CreateDirectory(dir);
        var stem = $"{game}_{kind}_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}";
        var path = Path.Combine(dir, stem + ext);
        for (int n = 2; File.Exists(path); n++) path = Path.Combine(dir, $"{stem}_{n}{ext}");
        return path;
    }
}
