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
    private const string Asset = "LaqtaSetup.exe";
    private const long MaxSize = 600L << 20;
#if TESTKEY
    private static readonly string Api = Environment.GetEnvironmentVariable("LAQTA_TEST_SERVER") + "latest", Downloads = Environment.GetEnvironmentVariable("LAQTA_TEST_SERVER")!;
#else
    private const string Api = $"https://api.github.com/repos/{Repo}/releases/latest", Downloads = $"https://github.com/{Repo}/releases/download/";
#endif

    /// <summary>What a release offers: the setup, GitHub's checksum of it, and the developer's signature.</summary>
    public sealed record Offer(string Tag, Version Version, string Notes, string Page, string? Setup, string? Sha256, string? Signature);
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
            var offer = await FindAsync();
            if (offer == null) return;
            try { if (File.Exists(SkipFile) && File.ReadAllText(SkipFile).Trim() == offer.Tag) return; } catch { }
            if (offer.Tag == _notified) return;
            _notified = offer.Tag;
            if (owner is { IsVisible: true } || Notify == null) Show(owner, offer);
            else Notify(Loc.T("S_UpdTitle"), string.Format(Loc.T("S_UpdToast"), offer.Tag), () => Show(null, offer));
        }
        catch (Exception ex) { Log.Write("Update check: " + ex.Message); }
    }

    private static HttpClient Web(TimeSpan timeout)
    {
        var http = new HttpClient { Timeout = timeout };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Laqta-updater");
        return http;
    }

    /// <summary>The newest release if it is newer than this copy, otherwise null.</summary>
    public static async Task<Offer?> FindAsync()
    {
        using var http = Web(TimeSpan.FromSeconds(12));
        using var doc = JsonDocument.Parse(await http.GetStringAsync(Api));
        var root = doc.RootElement;
        string tag = root.GetProperty("tag_name").GetString() ?? "";
        string notes = root.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "";
        if (!Version.TryParse(tag.TrimStart('v', 'V'), out var v)) return null;
        var latest = new Version(v.Major, v.Minor, Math.Max(v.Build, 0));
        var cur = typeof(Updater).Assembly.GetName().Version ?? new Version(0, 0, 0);
        if (latest <= new Version(cur.Major, cur.Minor, Math.Max(cur.Build, 0))) return null;
        string? setup = null, sha = null, sig = null;
        if (root.TryGetProperty("assets", out var assets))
            foreach (var a in assets.EnumerateArray())
            {
                var name = a.GetProperty("name").GetString() ?? "";
                var dl = a.GetProperty("browser_download_url").GetString() ?? "";
                if (!dl.StartsWith(Downloads, StringComparison.Ordinal)) continue;
                if (name == Asset + ".sig") sig = dl;
                if (name != Asset) continue;
                setup = dl;
                sha = a.TryGetProperty("digest", out var dg) && dg.GetString() is { } d && d.StartsWith("sha256:") ? d[7..] : null;
            }
        // The page address is built here, never taken from the answer.
        return new Offer(tag, latest, notes, $"https://github.com/{Repo}/releases/tag/v{v}", setup, sha, sig);
    }

    /// <summary>
    /// Downloads the setup and returns its path. Throws <see cref="InvalidDataException"/> unless it is exactly the file GitHub
    /// lists and carries the developer's signature for this app, version and file name.
    /// </summary>
    public static async Task<string> DownloadAsync(Offer offer, Action<int> progress)
    {
        if (offer.Setup == null || offer.Sha256 == null || offer.Signature == null) throw new InvalidDataException("The release has no signed setup");
        using var http = Web(TimeSpan.FromMinutes(15));
        string signature;
        using (var small = Web(TimeSpan.FromSeconds(20))) { small.MaxResponseContentBufferSize = 4096; signature = await small.GetStringAsync(offer.Signature); }
        var tmp = Path.Combine(Path.GetTempPath(), $"LaqtaSetup-{Guid.NewGuid():N}.exe");
        try
        {
            string hash;
            using (var resp = await http.GetAsync(offer.Setup, HttpCompletionOption.ResponseHeadersRead))
            {
                resp.EnsureSuccessStatusCode();
                long total = resp.Content.Headers.ContentLength ?? 0, got = 0;
                await using var src = await resp.Content.ReadAsStreamAsync();
                await using var dst = File.Create(tmp);
                using var sha = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
                var buf = new byte[1 << 16]; int n;
                while ((n = await src.ReadAsync(buf)) > 0)
                {
                    if ((got += n) > MaxSize) throw new InvalidDataException("The setup is larger than expected");
                    await dst.WriteAsync(buf.AsMemory(0, n)); sha.AppendData(buf, 0, n);
                    if (total > 0) progress((int)(got * 100 / total));
                }
                hash = Convert.ToHexString(sha.GetHashAndReset());
            }
            if (!hash.Equals(offer.Sha256, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("The downloaded setup does not match GitHub's checksum");
            if (!Publisher.Signed("Laqta", offer.Version, Asset, hash, signature)) throw new InvalidDataException("The setup is not signed by the developer");
            return tmp;
        }
        catch { try { File.Delete(tmp); } catch { } throw; }
    }

    private static void Show(Window? owner, Offer offer)
    {
        var (tag, notes, url) = (offer.Tag, offer.Notes, offer.Page);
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
            if (offer.Setup != null && Installer.IsRunningInstalledCopy)
            {
                get.IsEnabled = later.IsEnabled = skip.IsEnabled = false;
                try
                {
                    var setup = await DownloadAsync(offer, p => get.Content = p + "%");
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(setup, "--silent-update") { UseShellExecute = true });
                    Application.Current.Shutdown();
                    return;
                }
                catch (InvalidDataException ex)
                {
                    // Not the developer's file: stop here, and do not send the user to the page to get it by hand.
                    Log.Write("Update refused: " + ex.Message);
                    get.Content = Loc.T("S_UpdGet"); later.IsEnabled = skip.IsEnabled = true;
                    MessageBox.Show(win, Loc.T("S_UpdUnsigned"), Loc.T("S_UpdTitle"), MessageBoxButton.OK, MessageBoxImage.Warning);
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
