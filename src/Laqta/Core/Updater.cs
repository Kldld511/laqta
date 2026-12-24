using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace Laqta.Core;

/// <summary>Checks the GitHub releases of Laqta once per start and tells the user when a newer version exists, and why.</summary>
public static class Updater
{
    private const string Repo = "Kldld511/laqta";
    private static string SkipFile => Path.Combine(AppPaths.DataDir, "update-skip.txt");

    /// <summary>Shows a system notification (title, text, what a click does). Set by the main window, which owns the tray icon.</summary>
    public static Action<string, string, Action>? Notify;
    private static string _notified = "";
    private static System.Windows.Threading.DispatcherTimer? _timer;

    public static async Task CheckAsync(Window? owner)
    {
        if (_timer == null)
        {
            // Laqta stays in the tray for days, so checking only at startup would miss releases. One small request every 6 hours.
            _timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromHours(6) };
            _timer.Tick += (_, _) => _ = CheckAsync(null);
            _timer.Start();
        }
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd("Laqta-updater");
            var json = await http.GetStringAsync($"https://api.github.com/repos/{Repo}/releases/latest");
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string tag = root.GetProperty("tag_name").GetString() ?? "";
            string url = root.GetProperty("html_url").GetString() ?? $"https://github.com/{Repo}/releases";
            string notes = root.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "";
            if (!Version.TryParse(tag.TrimStart('v', 'V'), out var latest)) return;
            var cur = typeof(Updater).Assembly.GetName().Version ?? new Version(0, 0, 0);
            var current = new Version(cur.Major, cur.Minor, Math.Max(cur.Build, 0));
            if (latest <= current) return;
            try { if (File.Exists(SkipFile) && File.ReadAllText(SkipFile).Trim() == tag) return; } catch { }
            if (!url.StartsWith("https://github.com/")) return;
            string? asset = null, sha = null;
            if (root.TryGetProperty("assets", out var assets))
                foreach (var a in assets.EnumerateArray())
                {
                    var name = a.GetProperty("name").GetString() ?? "";
                    var dl = a.GetProperty("browser_download_url").GetString() ?? "";
                    if (name.EndsWith("Setup.exe", StringComparison.OrdinalIgnoreCase) && dl.StartsWith("https://github.com/Kldld511/laqta/"))
                    {
                        asset = dl;
                        sha = a.TryGetProperty("digest", out var dg) && dg.GetString() is { } d && d.StartsWith("sha256:") ? d[7..] : null;
                    }
                }
            if (tag == _notified) return;
            _notified = tag;
            if (owner is { IsVisible: true } || Notify == null) Show(owner, tag, notes, url, asset, sha);
            else Notify(Loc.T("S_UpdTitle"), string.Format(Loc.T("S_UpdToast"), tag), () => Show(null, tag, notes, url, asset, sha));
        }
        catch (Exception ex) { Log.Write("Update check: " + ex.Message); }
    }

    private static void Show(Window? owner, string tag, string notes, string url, string? asset, string? sha)
    {
        var win = new Window
        {
            Title = Loc.T("S_UpdTitle"), Width = 500, SizeToContent = SizeToContent.Height, MaxHeight = 640, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            Owner = owner, FlowDirection = Loc.IsRtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight,
            Background = System.Windows.Media.Brushes.White,
        };
        var panel = new StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(new TextBlock { Text = string.Format(Loc.T("S_UpdHeader"), tag), FontSize = 17, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) });
        panel.Children.Add(new TextBlock { Text = Loc.T("S_UpdWhy"), FontWeight = FontWeights.SemiBold });
        panel.Children.Add(new TextBox
        {
            Text = string.IsNullOrWhiteSpace(notes) ? Loc.T("S_UpdNoNotes") : notes.Trim(), IsReadOnly = true, TextWrapping = TextWrapping.Wrap,
            Height = 220, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 6, 0, 12),
        });
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        var get = new Button { Content = Loc.T("S_UpdGet"), Padding = new Thickness(18, 6, 18, 6), Margin = new Thickness(0, 0, 8, 0), IsDefault = true };
        var later = new Button { Content = Loc.T("S_UpdLater"), Padding = new Thickness(18, 6, 18, 6), Margin = new Thickness(0, 0, 8, 0), IsCancel = true };
        var skip = new Button { Content = Loc.T("S_UpdSkip"), Padding = new Thickness(18, 6, 18, 6) };
        get.Click += async (_, _) =>
        {
            if (asset != null && Installer.IsRunningInstalledCopy)
            {
                get.IsEnabled = later.IsEnabled = skip.IsEnabled = false;
                var ar = Loc.IsRtl;
                try
                {
                    var tmp = Path.Combine(Path.GetTempPath(), "LaqtaSetup-update.exe");
                    using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
                    http.DefaultRequestHeaders.UserAgent.ParseAdd("Laqta-updater");
                    using (var resp = await http.GetAsync(asset, HttpCompletionOption.ResponseHeadersRead))
                    {
                        resp.EnsureSuccessStatusCode();
                        long total = resp.Content.Headers.ContentLength ?? 0, got = 0;
                        await using var src = await resp.Content.ReadAsStreamAsync();
                        await using var dst = File.Create(tmp);
                        var buf = new byte[1 << 16]; int n;
                        while ((n = await src.ReadAsync(buf)) > 0)
                        {
                            await dst.WriteAsync(buf.AsMemory(0, n)); got += n;
                            if (total > 0) get.Content = (got * 100 / total) + "%";
                        }
                    }
                    // Run it only if it is exactly the file GitHub has.
                    if (sha != null)
                    {
                        await using var check = File.OpenRead(tmp);
                        var hash = Convert.ToHexString(await System.Security.Cryptography.SHA256.HashDataAsync(check));
                        if (!hash.Equals(sha, StringComparison.OrdinalIgnoreCase)) { check.Close(); File.Delete(tmp); throw new InvalidDataException("The downloaded setup does not match GitHub's checksum"); }
                    }
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(tmp, "--silent-update") { UseShellExecute = true });
                    Application.Current.Shutdown();
                    return;
                }
                catch (Exception ex) { Log.Write("In-app update failed: " + ex.Message); get.IsEnabled = later.IsEnabled = skip.IsEnabled = true; get.Content = Loc.T("S_UpdGet"); }
            }
            try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); } catch { }
            win.Close();
        };
        skip.Click += (_, _) => { try { Directory.CreateDirectory(AppPaths.DataDir); File.WriteAllText(SkipFile, tag); } catch { } win.Close(); };
        row.Children.Add(get); row.Children.Add(later); row.Children.Add(skip);
        panel.Children.Add(row);
        win.Content = panel;
        win.ShowDialog();
    }
}
