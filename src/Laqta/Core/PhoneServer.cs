using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Laqta.Core;

/// <summary>
/// A small private web server inside Laqta: the phone app (a home-screen web app) lists, plays and
/// saves the clips and screenshots in the save folder. Everything stays on this PC. Every address
/// starts with a long random key (/&lt;key&gt;/...); without it the server answers 404 to everything.
/// </summary>
public static class PhoneServer
{
    private static WebApplication? _app;
    private static AppSettings? _s;
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static bool IsRunning => _app != null;
    public static int Port { get; private set; }
    public static string? Error { get; private set; }
    public static event Action? Changed;

    /// <summary>Recorder state shown in the phone app.</summary>
    public sealed record Status(bool Replay, int ReplaySeconds, bool Recording);
    /// <summary>Set by the main window: the recorder state, saving a replay, and refreshing its gallery after a delete.</summary>
    public static Func<Status>? GetStatus;
    public static Func<Task<string?>>? SaveReplay;
    public static Action? Deleted;

    public static string NewKey() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(24)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>Starts or stops the server to match the setting. Safe to call again after a change.</summary>
    public static async Task ApplyAsync(AppSettings s)
    {
        await Gate.WaitAsync();
        try
        {
            _s = s;
            await StopCoreAsync();
            Error = null;
            if (s.PhoneEnabled)
            {
                if (string.IsNullOrEmpty(s.PhoneKey)) { s.PhoneKey = NewKey(); s.Save(); }
                await StartCoreAsync(s);
            }
        }
        finally { Gate.Release(); Changed?.Invoke(); }
    }

    public static async Task StopAsync()
    {
        await Gate.WaitAsync();
        try { await StopCoreAsync(); }
        finally { Gate.Release(); }
    }

    private static async Task StopCoreAsync()
    {
        var app = _app;
        _app = null;
        if (app == null) return;
        try { using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2)); await app.StopAsync(cts.Token); } catch { }
        try { await app.DisposeAsync(); } catch { }
    }

    private static async Task StartCoreAsync(AppSettings s)
    {
        Exception? last = null;
        // The saved port first, then a few next to it if another program holds it.
        for (int port = s.PhonePort, tries = 0; tries < 10; port++, tries++)
        {
            try
            {
                var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory, Args = [] });
                builder.Logging.ClearProviders();
                int p = port;
                builder.WebHost.UseKestrel(o =>
                {
                    o.AddServerHeader = false;
                    o.ListenAnyIP(p);
                });
                var app = builder.Build();
                app.Run(HandleAsync);
                await app.StartAsync();
                _app = app;
                Port = port;
                if (s.PhonePort != port) { s.PhonePort = port; s.Save(); }
                Log.Write($"Phone server listening on port {port}");
                _ = RefreshHttpsAsync(force: true);
                return;
            }
            catch (Exception ex) { last = ex; }
        }
        Error = last?.Message ?? "could not start";
        Log.Write("Phone server failed: " + last);
    }

    // ---------- addresses ----------

    public sealed record Address(string Url, bool Tailscale);

    /// <summary>Addresses the phone can open: Tailscale first (works away from home), then the home network.</summary>
    public static List<Address> Addresses()
    {
        var list = new List<Address>();
        if (_app == null || _s == null) return list;
        // HTTPS through `tailscale serve` comes first: iPhone only saves straight to Photos from a secure page.
        if (_httpsHost != null) list.Add(new Address($"https://{_httpsHost}/{_s.PhoneKey}/", true));
        try
        {
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;
                foreach (var a in nic.GetIPProperties().UnicastAddresses)
                {
                    if (a.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                    var b = a.Address.GetAddressBytes();
                    bool tailscale = nic.Description.Contains("Tailscale", StringComparison.OrdinalIgnoreCase)
                        || (b[0] == 100 && b[1] >= 64 && b[1] <= 127);
                    bool home = b[0] == 10 || (b[0] == 192 && b[1] == 168) || (b[0] == 172 && b[1] >= 16 && b[1] <= 31);
                    if (!tailscale && !home) continue;
                    // Virtual switches (Hyper-V, WSL, VirtualBox) are not reachable from the phone.
                    if (!tailscale && (nic.Description.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase)
                        || nic.Description.Contains("VirtualBox", StringComparison.OrdinalIgnoreCase)
                        || nic.Name.Contains("vEthernet", StringComparison.OrdinalIgnoreCase))) continue;
                    // Wi-Fi / Ethernet with a gateway are the real home network.
                    bool hasGateway = nic.GetIPProperties().GatewayAddresses.Any(g => !g.Address.Equals(IPAddress.Any));
                    if (!tailscale && !hasGateway) continue;
                    list.Add(new Address($"http://{a.Address}:{Port}/{_s.PhoneKey}/", tailscale));
                }
            }
        }
        catch (Exception ex) { Log.Write("Phone addresses: " + ex.Message); }
        return list.OrderByDescending(a => a.Tailscale).ToList();
    }

    private static string? _httpsHost;
    private static long _httpsCheckedAt;

    /// <summary>
    /// Looks for `tailscale serve` forwarding HTTPS to this server and, when found, offers its
    /// https://&lt;pc&gt;.&lt;tailnet&gt;.ts.net address first. Checked at most every 15 s unless forced.
    /// </summary>
    public static async Task RefreshHttpsAsync(bool force = false)
    {
        long now = Environment.TickCount64;
        if (!force && now - Interlocked.Read(ref _httpsCheckedAt) < 15_000) return;
        Interlocked.Exchange(ref _httpsCheckedAt, now);

        string? host = null;
        var exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Tailscale", "tailscale.exe");
        if (_app != null && File.Exists(exe))
        {
            try
            {
                var json = await RunAsync(exe, "serve status --json");
                if (!string.IsNullOrWhiteSpace(json))
                {
                    using var doc = JsonDocument.Parse(json);
                    if (doc.RootElement.TryGetProperty("Web", out var web) && web.ValueKind == JsonValueKind.Object)
                        foreach (var site in web.EnumerateObject())
                        {
                            if (!site.Value.TryGetProperty("Handlers", out var handlers) || handlers.ValueKind != JsonValueKind.Object
                                || !handlers.TryGetProperty("/", out var root) || !root.TryGetProperty("Proxy", out var proxy)) continue;
                            var target = proxy.GetString() ?? "";
                            if (!target.Contains("://")) target = "http://" + target;
                            if (!Uri.TryCreate(target, UriKind.Absolute, out var u) || !u.IsLoopback || u.Port != Port) continue;
                            host = site.Name.EndsWith(":443", StringComparison.Ordinal) ? site.Name[..^4] : site.Name;
                            break;
                        }
                }
            }
            catch (Exception ex) { Log.Write("Tailscale serve check: " + ex.Message); }
        }
        if (host != _httpsHost)
        {
            _httpsHost = host;
            Log.Write("Phone HTTPS: " + (host ?? "off"));
            Changed?.Invoke();
        }
    }

    private static async Task<string> RunAsync(string exe, string args)
    {
        var psi = new System.Diagnostics.ProcessStartInfo(exe, args)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        using var p = System.Diagnostics.Process.Start(psi)!;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var output = p.StandardOutput.ReadToEndAsync(cts.Token);
        _ = p.StandardError.ReadToEndAsync(cts.Token);
        try { await p.WaitForExitAsync(cts.Token); }
        catch (OperationCanceledException) { try { p.Kill(); } catch { } return ""; }
        return await output;
    }

    // ---------- requests ----------

    private static async Task HandleAsync(HttpContext ctx)
    {
        // Only this PC, the home network and Tailscale. Somebody on the internet is turned away before the key is even looked at.
        if (!IsNearby(ctx.Connection.RemoteIpAddress)) { ctx.Abort(); return; }
        var s = _s;
        var path = ctx.Request.Path.Value ?? "/";
        var parts = path.Split('/', 3, StringSplitOptions.None); // "", key, rest
        if (s == null || parts.Length < 2 || !KeyMatches(parts[1], s.PhoneKey))
        {
            ctx.Response.StatusCode = 404;
            return;
        }
        if (parts.Length == 2) { ctx.Response.Redirect($"/{parts[1]}/"); return; }
        var rest = parts[2];
        ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
        ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
        ctx.Response.Headers["X-Frame-Options"] = "DENY";
        ctx.Response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
        // The page may only talk to this server, whatever ends up in it.
        ctx.Response.Headers["Content-Security-Policy"] = "default-src 'self'; script-src 'unsafe-inline'; style-src 'unsafe-inline'; img-src 'self' data: blob:; media-src 'self' blob:; object-src 'none'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";

        try
        {
            bool post = HttpMethods.IsPost(ctx.Request.Method);
            if (rest is "" or "index.html") await SendPageAsync(ctx, s);
            else if (rest == "manifest.webmanifest") await SendManifestAsync(ctx, s);
            else if (rest is "icon.png" or "icon-512.png") await SendIconAsync(ctx, rest == "icon.png" ? 180 : 512);
            else if (rest.StartsWith("splash/")) await SendSplashAsync(ctx, s, rest[7..]);
            else if (rest == "api/clips") await SendListAsync(ctx, s);
            else if (rest == "api/status") await SendStatusAsync(ctx);
            else if (rest == "api/replay" && post) await SaveReplayAsync(ctx, s);
            else if (rest.StartsWith("api/delete/") && post) await DeleteAsync(ctx, s, rest[11..]);
            else if (rest.StartsWith("thumb/")) await SendThumbAsync(ctx, s, rest[6..]);
            else if (rest.StartsWith("file/")) await SendFileAsync(ctx, s, rest[5..]);
            else ctx.Response.StatusCode = 404;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Log.Write($"Phone request {rest}: {ex.Message}");
            if (!ctx.Response.HasStarted) ctx.Response.StatusCode = 500;
        }
    }

    /// <summary>Private, link-local, loopback and Tailscale (100.64/10, fd7a::) addresses.</summary>
    public static bool IsNearby(IPAddress? a)
    {
        if (a == null) return false;
        if (a.IsIPv4MappedToIPv6) a = a.MapToIPv4();
        if (IPAddress.IsLoopback(a)) return true;
        if (a.AddressFamily == AddressFamily.InterNetworkV6) return a.IsIPv6LinkLocal || a.IsIPv6UniqueLocal;
        var b = a.GetAddressBytes();
        return b[0] == 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168)
            || (b[0] == 169 && b[1] == 254) || (b[0] == 100 && b[1] is >= 64 and <= 127);
    }

    private static bool KeyMatches(string given, string key) =>
        key.Length > 0 && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(given), Encoding.UTF8.GetBytes(key));

    private static string? _page;

    private static async Task SendPageAsync(HttpContext ctx, AppSettings s)
    {
        // Developer aid: LAQTA_PHONE_PAGE points at Phone/index.html on disk, read fresh on every request.
        var devPage = Environment.GetEnvironmentVariable("LAQTA_PHONE_PAGE");
        if (!string.IsNullOrEmpty(devPage) && File.Exists(devPage)) _page = await File.ReadAllTextAsync(devPage);
        else if (_page == null)
        {
            using var stream = typeof(PhoneServer).Assembly.GetManifestResourceStream("Laqta.Phone.index.html")
                ?? throw new InvalidOperationException("phone page missing");
            using var reader = new StreamReader(stream);
            _page = await reader.ReadToEndAsync();
        }
        var lang = s.Language == "en" ? "en" : "ar";
        var html = _page.Replace("{{LANG}}", lang).Replace("{{DIR}}", lang == "ar" ? "rtl" : "ltr")
            .Replace("{{TITLE}}", lang == "ar" ? "لقطة" : "Laqta");
        ctx.Response.ContentType = "text/html; charset=utf-8";
        ctx.Response.Headers.CacheControl = "no-cache";
        await ctx.Response.WriteAsync(html);
    }

    private static async Task SendManifestAsync(HttpContext ctx, AppSettings s)
    {
        var title = s.Language == "en" ? "Laqta" : "لقطة";
        var json = JsonSerializer.Serialize(new
        {
            name = title,
            short_name = title,
            lang = s.Language == "en" ? "en" : "ar",
            dir = s.Language == "en" ? "ltr" : "rtl",
            start_url = "./",
            scope = "./",
            display = "standalone",
            background_color = "#08090D",
            theme_color = "#08090D",
            icons = new[]
            {
                new { src = "icon.png", sizes = "180x180", type = "image/png" },
                new { src = "icon-512.png", sizes = "512x512", type = "image/png" },
            },
        });
        ctx.Response.ContentType = "application/manifest+json";
        await ctx.Response.WriteAsync(json);
    }

    private static readonly Dictionary<int, byte[]> Icons = new();

    /// <summary>The app icon on a solid background (iOS shows transparent corners as black).</summary>
    private static async Task SendIconAsync(HttpContext ctx, int size)
    {
        byte[] png;
        lock (Icons)
        {
            if (!Icons.TryGetValue(size, out png!))
            {
                using var src = LargestIconFrame();
                using var bmp = new System.Drawing.Bitmap(size, size);
                using (var g = System.Drawing.Graphics.FromImage(bmp))
                {
                    g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                    g.Clear(System.Drawing.Color.FromArgb(255, 104, 76, 236));
                    // The icon's rounded corners are cut off by the phone's own mask, so draw it slightly larger.
                    int over = size / 14;
                    g.DrawImage(src, -over, -over, size + 2 * over, size + 2 * over);
                }
                using var ms = new MemoryStream();
                bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                Icons[size] = png = ms.ToArray();
            }
        }
        ctx.Response.ContentType = "image/png";
        ctx.Response.Headers.CacheControl = "public, max-age=86400";
        await ctx.Response.Body.WriteAsync(png);
    }

    /// <summary>The 256 px frame of the app icon. Its frames are stored as PNG, which Icon.ToBitmap cannot read.</summary>
    private static System.Drawing.Image LargestIconFrame()
    {
        var info = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/icon.ico"));
        using var ms = new MemoryStream();
        info.Stream.CopyTo(ms);
        var b = ms.ToArray();
        int count = BitConverter.ToUInt16(b, 4), bestSize = 0, off = 0, len = 0;
        for (int i = 0; i < count; i++)
        {
            int e = 6 + 16 * i, size = b[e] == 0 ? 256 : b[e];
            if (size > bestSize) { bestSize = size; len = (int)BitConverter.ToUInt32(b, e + 8); off = (int)BitConverter.ToUInt32(b, e + 12); }
        }
        return System.Drawing.Image.FromStream(new MemoryStream(b, off, len));
    }

    private static string Id(string root, string file) =>
        Convert.ToBase64String(Encoding.UTF8.GetBytes(Path.GetRelativePath(root, file))).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>The saved file an id points to, only inside the save folder and only clips or screenshots.</summary>
    private static string? Resolve(AppSettings s, string id)
    {
        try
        {
            var b64 = id.Replace('-', '+').Replace('_', '/');
            b64 = b64.PadRight(b64.Length + (4 - b64.Length % 4) % 4, '=');
            var rel = Encoding.UTF8.GetString(Convert.FromBase64String(b64));
            var root = Path.GetFullPath(s.OutputDir).TrimEnd('\\') + "\\";
            var full = Path.GetFullPath(Path.Combine(root, rel));
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return null;
            if (full[root.Length..].Count(c => c == '\\') > 1) return null; // the save folder or one game folder deep
            var ext = Path.GetExtension(full);
            if (!ext.Equals(".mp4", StringComparison.OrdinalIgnoreCase) && !ext.Equals(".png", StringComparison.OrdinalIgnoreCase)) return null;
            return File.Exists(full) ? full : null;
        }
        catch { return null; }
    }

    private static async Task SendListAsync(HttpContext ctx, AppSettings s)
    {
        var items = new List<object>();
        if (Directory.Exists(s.OutputDir))
        {
            var root = new DirectoryInfo(s.OutputDir);
            var rootPath = root.FullName.TrimEnd('\\');
            var files = root.EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 1, IgnoreInaccessible = true })
                .Where(f => (f.Extension.Equals(".mp4", StringComparison.OrdinalIgnoreCase) || f.Extension.Equals(".png", StringComparison.OrdinalIgnoreCase)) && f.Length > 0)
                .OrderByDescending(f => f.LastWriteTimeUtc).Take(600);
            foreach (var f in files)
            {
                var inGameFolder = f.Directory != null && !f.Directory.FullName.TrimEnd('\\').Equals(rootPath, StringComparison.OrdinalIgnoreCase);
                items.Add(new
                {
                    id = Id(root.FullName, f.FullName),
                    name = f.Name,
                    game = inGameFolder ? f.Directory!.Name : "",
                    video = f.Extension.Equals(".mp4", StringComparison.OrdinalIgnoreCase),
                    size = f.Length,
                    dur = f.Extension.Equals(".mp4", StringComparison.OrdinalIgnoreCase) ? Mp4Info.Duration(f) : 0,
                    time = new DateTimeOffset(f.LastWriteTimeUtc).ToUnixTimeMilliseconds(),
                });
            }
        }
        ctx.Response.ContentType = "application/json";
        ctx.Response.Headers.CacheControl = "no-store";
        await ctx.Response.WriteAsync(JsonSerializer.Serialize(items));
    }

    private static async Task SendThumbAsync(HttpContext ctx, AppSettings s, string id)
    {
        var file = Resolve(s, id);
        // Two sizes only: the grid (456 px) and the large card at the top (960 px).
        int width = ctx.Request.Query["w"] == "960" ? 960 : Thumbs.Width;
        var thumb = file == null ? null : await Thumbs.GetAsync(file, width);
        if (thumb == null) { ctx.Response.StatusCode = 404; return; }
        ctx.Response.Headers.CacheControl = "private, max-age=604800";
        await Results.File(thumb, "image/jpeg").ExecuteAsync(ctx);
    }

    private static async Task SendStatusAsync(HttpContext ctx)
    {
        var st = GetStatus?.Invoke();
        ctx.Response.ContentType = "application/json";
        ctx.Response.Headers.CacheControl = "no-store";
        await ctx.Response.WriteAsync(JsonSerializer.Serialize(new
        {
            replay = st?.Replay ?? false,
            seconds = st?.ReplaySeconds ?? 0,
            recording = st?.Recording ?? false,
        }));
    }

    private static async Task SaveReplayAsync(HttpContext ctx, AppSettings s)
    {
        var save = SaveReplay;
        string? path = save == null ? null : await save();
        ctx.Response.ContentType = "application/json";
        ctx.Response.Headers.CacheControl = "no-store";
        await ctx.Response.WriteAsync(JsonSerializer.Serialize(path == null
            ? (object)new { ok = false }
            : new { ok = true, id = Id(Path.GetFullPath(s.OutputDir), path), name = Path.GetFileName(path) }));
    }

    /// <summary>Moves a clip to the Recycle Bin, so a delete from the phone can still be undone on the PC.</summary>
    private static async Task DeleteAsync(HttpContext ctx, AppSettings s, string id)
    {
        var file = Resolve(s, id);
        if (file == null) { ctx.Response.StatusCode = 404; return; }
        bool ok = false;
        // A phone may still be reading the file for a moment after it stopped playing it.
        for (int attempt = 0; attempt < 4 && !ok; attempt++)
        {
            if (attempt > 0) await Task.Delay(500);
            ok = await Task.Run(() => Recycle(file));
        }
        Log.Write($"Phone: moved to Recycle Bin{(ok ? "" : " FAILED")}: {file}");
        if (ok) Deleted?.Invoke();
        ctx.Response.ContentType = "application/json";
        ctx.Response.StatusCode = ok ? 200 : 409;
        await ctx.Response.WriteAsync(JsonSerializer.Serialize(new { ok }));
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        public string pFrom;
        public string? pTo;
        public ushort fFlags;
        public int fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string? lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHFileOperationW(ref SHFILEOPSTRUCT op);

    private static bool Recycle(string file)
    {
        const uint FO_DELETE = 3;
        const ushort FOF_SILENT = 0x4, FOF_NOCONFIRMATION = 0x10, FOF_ALLOWUNDO = 0x40, FOF_NOERRORUI = 0x400;
        var op = new SHFILEOPSTRUCT
        {
            wFunc = FO_DELETE,
            pFrom = file + "\0\0", // the list of paths ends with two NULs
            fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI,
        };
        return SHFileOperationW(ref op) == 0 && op.fAnyOperationsAborted == 0 && !File.Exists(file);
    }

    // iPhone screens in pixels, for the launch image shown while the home-screen app opens.
    private static readonly HashSet<string> SplashSizes = new()
    {
        "1320x2868", "1290x2796", "1260x2736", "1206x2622", "1179x2556", "1170x2532", "1284x2778",
        "1125x2436", "1242x2688", "828x1792", "1080x2340", "750x1334", "1242x2208",
    };
    private static readonly Dictionary<string, byte[]> Splashes = new();

    private static async Task SendSplashAsync(HttpContext ctx, AppSettings s, string name)
    {
        var size = name.EndsWith(".png") ? name[..^4] : name;
        if (!SplashSizes.Contains(size)) { ctx.Response.StatusCode = 404; return; }
        var lang = s.Language == "en" ? "en" : "ar";
        byte[] png;
        lock (Splashes)
        {
            if (!Splashes.TryGetValue(size + lang, out png!))
            {
                var wh = size.Split('x');
                Splashes[size + lang] = png = DrawSplash(int.Parse(wh[0]), int.Parse(wh[1]), lang == "ar" ? "لقطة" : "Laqta");
            }
        }
        ctx.Response.ContentType = "image/png";
        ctx.Response.Headers.CacheControl = "public, max-age=604800";
        await ctx.Response.Body.WriteAsync(png);
    }

    private static byte[] DrawSplash(int w, int h, string title)
    {
        using var bmp = new System.Drawing.Bitmap(w, h);
        using (var g = System.Drawing.Graphics.FromImage(bmp))
        {
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.AntiAliasGridFit;
            g.Clear(System.Drawing.Color.FromArgb(255, 8, 9, 13));
            int size = (int)(w * 0.24);
            float cy = h * 0.45f;
            // Soft violet glow behind the logo.
            using (var path = new System.Drawing.Drawing2D.GraphicsPath())
            {
                float r = w * 0.75f;
                path.AddEllipse(w / 2f - r, cy - r, 2 * r, 2 * r);
                using var glow = new System.Drawing.Drawing2D.PathGradientBrush(path)
                {
                    CenterColor = System.Drawing.Color.FromArgb(255, 34, 26, 70),
                    SurroundColors = new[] { System.Drawing.Color.FromArgb(255, 8, 9, 13) },
                };
                g.FillPath(glow, path);
            }
            using var logo = LargestIconFrame();
            g.DrawImage(logo, (w - size) / 2, (int)cy - size / 2, size, size);
            using var font = new System.Drawing.Font("Segoe UI Semibold", w * 0.056f, System.Drawing.GraphicsUnit.Pixel);
            using var brush = new System.Drawing.SolidBrush(System.Drawing.Color.FromArgb(255, 238, 240, 245));
            using var fmt = new System.Drawing.StringFormat { Alignment = System.Drawing.StringAlignment.Center };
            g.DrawString(title, font, brush, new System.Drawing.RectangleF(0, cy + size * 0.72f, w, w * 0.14f), fmt);
        }
        using var ms = new MemoryStream();
        bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
        return ms.ToArray();
    }

    private static async Task SendFileAsync(HttpContext ctx, AppSettings s, string id)
    {
        var file = Resolve(s, id);
        if (file == null) { ctx.Response.StatusCode = 404; return; }
        var type = file.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase) ? "video/mp4" : "image/png";
        ctx.Response.Headers.CacheControl = "private, max-age=3600";
        var download = ctx.Request.Query.ContainsKey("dl") ? Path.GetFileName(file) : null;
        // Opened so the file can still be moved to the Recycle Bin while a phone is playing it.
        var info = new FileInfo(file);
        var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await Results.Stream(stream, type, download, new DateTimeOffset(info.LastWriteTimeUtc),
            new Microsoft.Net.Http.Headers.EntityTagHeaderValue($"\"{info.LastWriteTimeUtc.Ticks:x}-{info.Length:x}\""), enableRangeProcessing: true).ExecuteAsync(ctx);
    }
}
