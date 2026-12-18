using System.Windows;
using Laqta.Core;

namespace Laqta;

public partial class App : Application
{
    private Mutex? _single;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        if (e.Args.Length >= 2 && e.Args[0] == "--selftest")
        {
            int code = await SelfTest.RunAsync(e.Args[1], e.Args.Length > 2 ? e.Args[2] : "");
            Shutdown(code);
            return;
        }

        // The elevated half of an install into a folder that needs admin rights (see Installer.InstallElevatedAsync).
        if (e.Args.Length >= 5 && e.Args[0] == "--install-elevated")
        {
            int code = 0;
            try
            {
                Loc.Apply(e.Args[4]);
                await Installer.InstallAsync(e.Args[1], e.Args[2] == "1", e.Args[3] == "1");
                RememberSetupChoices(e.Args[4], e.Args[3] == "1");
            }
            catch (Exception ex) { Log.Write("Elevated install failed: " + ex); code = 1; }
            Shutdown(code);
            return;
        }

        // Started as LaqtaSetup.exe: install (or update) and exit. Started with --uninstall: remove and exit.
        if (Installer.ShouldRunSetup(e.Args) || e.Args.Contains("--uninstall") || e.Args.Contains("--uninstall-confirmed"))
        {
            Loc.Apply(SafeLanguage());
            if (e.Args.Contains("--silent-update") && Installer.ShouldRunSetup(e.Args))
            {
                if (!await Installer.SilentUpdateAsync()) new InstallWindow().ShowDialog();
                Shutdown();
                return;
            }
            if (e.Args.Contains("--uninstall-confirmed")) Installer.Uninstall();
            else if (e.Args.Contains("--uninstall"))
            {
                var answer = MessageBox.Show(Loc.T("S_UninstConfirm"), Loc.T("S_AppName"), MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (answer == MessageBoxResult.Yes)
                {
                    // Installed in a folder such as Program Files: removing it needs admin rights too.
                    if (!Installer.CanWrite(Installer.InstallDir))
                    {
                        try
                        {
                            var psi = new System.Diagnostics.ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" };
                            psi.ArgumentList.Add("--uninstall-confirmed");
                            System.Diagnostics.Process.Start(psi)?.WaitForExit();
                        }
                        catch (System.ComponentModel.Win32Exception) { Shutdown(); return; }
                    }
                    else Installer.Uninstall();
                    MessageBox.Show(Loc.T("S_UninstDone"), Loc.T("S_AppName"));
                }
            }
            else new InstallWindow().ShowDialog();
            Shutdown();
            return;
        }

        // A copy pointed at its own data folder (LAQTA_DATA_DIR) may run next to the normal one.
        var instance = "Laqta.SingleInstance";
        if (AppPaths.DataDirOverride is { } dir)
            instance += "." + new string(dir.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());
        _single = new Mutex(true, instance, out bool created);
        if (!created)
        {
            MessageBox.Show("Laqta is already running (check the system tray).", "Laqta");
            Shutdown();
            return;
        }

        DispatcherUnhandledException += (_, ev) =>
        {
            Log.Write("Unhandled: " + ev.Exception);
            ev.Handled = true;
        };

        GameTracker.Start();
        CaptureEngine.CleanStaleBuffers();
        var settings = AppSettings.Load();
        Loc.Apply(settings.Language);

        // Keep the autostart entry pointing at the installed copy (it may have moved or been switched off elsewhere).
        if (Installer.IsRunningInstalledCopy) Autostart.Apply(settings.StartWithWindows);

        // No FFmpeg yet: unpack the copy carried inside Laqta.exe (release builds). Only builds without one
        // download it. `--setup` forces the download window.
        if (FfmpegLocator.Find() == null && !e.Args.Contains("--setup") && FfmpegInstaller.HasBundled)
        {
            await FfmpegInstaller.ExtractBundledAsync();
            FfmpegLocator.Reset();
        }
        if (FfmpegLocator.Find() == null || e.Args.Contains("--setup"))
        {
            new SetupWindow().ShowDialog();
            FfmpegLocator.Reset();
        }

        var window = new MainWindow(settings);
        MainWindow = window;
        if (!e.Args.Contains("--minimized")) window.Show();
        _ = Updater.CheckAsync(window.IsVisible ? window : null);

        // Developer aid: `Laqta.exe --snapshot <dir>` renders each page to a PNG and exits.
        int snap = Array.IndexOf(e.Args, "--snapshot");
        if (snap >= 0 && snap + 1 < e.Args.Length) await window.SnapshotAsync(e.Args[snap + 1]);
    }
}

public partial class App
{
    /// <summary>The setup's language and autostart choice become the app's settings.</summary>
    public static void RememberSetupChoices(string language, bool startWithWindows)
    {
        try
        {
            var s = AppSettings.Load();
            s.Language = language == "en" ? "en" : "ar";
            s.StartWithWindows = startWithWindows;
            s.Save();
        }
        catch (Exception ex) { Log.Write("Saving setup choices failed: " + ex.Message); }
    }

    /// <summary>The saved language, or the Windows language on a PC that has never run Laqta.</summary>
    private static string SafeLanguage()
    {
        try
        {
            if (File.Exists(AppPaths.SettingsFile)) return AppSettings.Load().Language;
        }
        catch { }
        return System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "ar" ? "ar" : "en";
    }
}

/// <summary>Runtime-switchable UI strings (Arabic / English resource dictionaries).</summary>
public static class Loc
{
    public static string Language { get; private set; } = "ar";
    public static bool IsRtl => Language == "ar";

    public static void Apply(string language)
    {
        Language = language == "en" ? "en" : "ar";
        var dicts = Application.Current.Resources.MergedDictionaries;
        var strings = new ResourceDictionary { Source = new Uri($"Strings/Strings.{Language}.xaml", UriKind.Relative) };
        for (int i = dicts.Count - 1; i >= 0; i--)
            if (dicts[i].Source != null && dicts[i].Source.OriginalString.Contains("Strings/")) dicts.RemoveAt(i);
        dicts.Add(strings);
    }

    public static string T(string key) => Application.Current.TryFindResource(key) as string ?? key;
}
