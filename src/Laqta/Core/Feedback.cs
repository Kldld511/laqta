using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;

namespace Laqta.Core;

/// <summary>
/// "Report a problem": the user writes what went wrong and sends it to the developer.
/// Nothing is sent without pressing Send; the window says exactly what goes along (version, Windows, the tail of the log).
/// </summary>
public static class Feedback
{
    /// <summary>Discord webhook that receives reports. Leave empty to fall back to opening a GitHub issue.
    /// Can also be set in report-webhook.txt next to Laqta.exe or inside the data folder.</summary>
    private static readonly string BuiltInWebhook = ReadBuiltIn();
    /// <summary>The address is packed in by the release build from packaging/private (not in git), never written in the source.</summary>
    private static string ReadBuiltIn()
    {
        try
        {
            using var s = typeof(Feedback).Assembly.GetManifestResourceStream("Laqta.report-hook.txt");
            if (s == null) return "";
            using var r = new StreamReader(s);
            return Encoding.UTF8.GetString(Convert.FromBase64String(r.ReadToEnd().Trim()));
        }
        catch (FormatException) { return ""; }
    }

    private const string IssuesUrl = "https://github.com/Kldld511/laqta/issues/new";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    private static string Webhook()
    {
        foreach (var p in new[] { Path.Combine(AppContext.BaseDirectory, "report-webhook.txt"), Path.Combine(AppPaths.DataDir, "report-webhook.txt") })
        {
            try { if (File.Exists(p)) { var t = File.ReadAllText(p).Trim(); if (t.StartsWith("https://")) return t; } } catch { }
        }
        return BuiltInWebhook;
    }

    private static string VersionText()
    {
        var v = typeof(Feedback).Assembly.GetName().Version;
        return v == null ? "?" : $"{v.Major}.{v.Minor}.{v.Build}";
    }

    private static string LogTail(int lines)
    {
        try
        {
            if (!File.Exists(AppPaths.LogFile)) return "";
            using var fs = new FileStream(AppPaths.LogFile, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var sr = new StreamReader(fs);
            var all = sr.ReadToEnd().Split('\n');
            // The log has file paths; the Windows user name in them is nobody's business.
            return string.Join("\n", all.Skip(Math.Max(0, all.Length - lines)))
                .Replace(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "%USERPROFILE%", StringComparison.OrdinalIgnoreCase);
        }
        catch { return ""; }
    }

    public static void Show(Window? owner)
    {
        var win = new Window
        {
            Title = Loc.T("S_ReportTitle"), Width = 480, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            Owner = owner, FlowDirection = Loc.IsRtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight,
            Background = System.Windows.Media.Brushes.White,
        };
        var panel = new StackPanel { Margin = new Thickness(18) };
        panel.Children.Add(new TextBlock { Text = Loc.T("S_ReportIntro"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) });
        var box = new TextBox { AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 150, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        panel.Children.Add(box);
        panel.Children.Add(new TextBlock
        {
            Text = Loc.T("S_ReportSends"), TextWrapping = TextWrapping.Wrap, FontSize = 11.5, Opacity = 0.7, Margin = new Thickness(0, 8, 0, 10),
        });
        var status = new TextBlock { Margin = new Thickness(0, 0, 0, 8), TextWrapping = TextWrapping.Wrap };
        panel.Children.Add(status);
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left };
        var send = new Button { Content = Loc.T("S_ReportSend"), Padding = new Thickness(18, 6, 18, 6), Margin = new Thickness(0, 0, 8, 0), IsDefault = true };
        var cancel = new Button { Content = Loc.T("S_ReportClose"), Padding = new Thickness(18, 6, 18, 6), IsCancel = true };
        row.Children.Add(send); row.Children.Add(cancel);
        panel.Children.Add(row);
        win.Content = panel;

        send.Click += async (_, _) =>
        {
            var text = box.Text.Trim();
            if (text.Length < 5) { status.Text = Loc.T("S_ReportEmpty"); return; }
            send.IsEnabled = false; status.Text = Loc.T("S_ReportSending");
            bool ok = await SendAsync(text);
            if (ok) { status.Text = Loc.T("S_ReportThanks"); await Task.Delay(1400); win.Close(); }
            else { status.Text = Loc.T("S_ReportFailed"); send.IsEnabled = true; }
        };
        win.ShowDialog();
    }

    private static async Task<bool> SendAsync(string text)
    {
        string header = $"Laqta {VersionText()} · Windows {Environment.OSVersion.Version} · {(Loc.IsRtl ? "ar" : "en")}";
        string hook = Webhook();
        if (hook.Length == 0)
        {
            // No webhook configured: open a prefilled GitHub issue (the user presses Submit there).
            try
            {
                string body = text + "\n\n---\n" + header;
                if (body.Length > 1500) body = body[..1500];
                Process.Start(new ProcessStartInfo($"{IssuesUrl}?title={Uri.EscapeDataString("Problem report")}&body={Uri.EscapeDataString(body)}") { UseShellExecute = true });
                return true;
            }
            catch { return false; }
        }
        try
        {
            string content = $"**{header}**\n{text}";
            if (content.Length > 1900) content = content[..1900];
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent(JsonSerializer.Serialize(new { content, allowed_mentions = new { parse = Array.Empty<string>() } }), Encoding.UTF8, "application/json"), "payload_json");
            var log = LogTail(80);
            if (log.Length > 0) form.Add(new ByteArrayContent(Encoding.UTF8.GetBytes(log)), "files[0]", "laqta-log.txt");
            using var resp = await Http.PostAsync(hook, form);
            return resp.IsSuccessStatusCode;
        }
        catch (Exception ex) { Log.Write("Report failed: " + ex.Message); return false; }
    }
}
