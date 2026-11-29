using System.Windows;
using System.Windows.Input;
using Laqta.Core;

namespace Laqta;

/// <summary>
/// The installer: pick the language and the folder, choose autostart and a desktop shortcut, then one button
/// installs Laqta with the FFmpeg it carries (nothing is downloaded) and opens it.
/// </summary>
public partial class InstallWindow : Window
{
    private enum Stage { Ready, Working, Done, Failed }
    private Stage _stage = Stage.Ready;
    private CancellationTokenSource? _cts;
    private string _dir = Installer.InstallDir;

    public InstallWindow()
    {
        InitializeComponent();
        var v = typeof(InstallWindow).Assembly.GetName().Version;
        VersionText.Text = v == null ? "" : $"v{v.Major}.{v.Minor}.{v.Build}";
        try { AutostartToggle.IsChecked = !File.Exists(AppPaths.SettingsFile) || AppSettings.Load().StartWithWindows; } catch { }
        Refresh();
        Closed += (_, _) => _cts?.Cancel();
    }

    /// <summary>Texts set from code, layout direction and the folder note; called again after a language switch.</summary>
    private void Refresh()
    {
        FlowDirection = Loc.IsRtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        LangText.Text = Loc.IsRtl ? "English" : "العربية";
        FolderText.Text = _dir;
        FolderText.ToolTip = _dir;

        long need = 0;
        try { need = new FileInfo(Environment.ProcessPath!).Length + FfmpegInstaller.BundledSize; } catch { }
        var note = need > 0 ? string.Format(Loc.T("S_InstSpace"), Math.Ceiling(need / 1048576.0).ToString("0")) : "";
        if (!Installer.CanWrite(_dir)) note += (note.Length > 0 ? "  ·  " : "") + Loc.T("S_InstAdmin");
        FolderNote.Text = note;

        if (_stage == Stage.Ready) MainBtn.Content = Loc.T(Installer.IsInstalled ? "S_InstUpdate" : "S_InstInstall");
    }

    private void Lang_Click(object sender, RoutedEventArgs e)
    {
        if (_stage == Stage.Working) return;
        Loc.Apply(Loc.IsRtl ? "en" : "ar");
        Refresh();
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var parent = Path.GetDirectoryName(_dir);
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = Loc.T("S_InstPick"),
            InitialDirectory = parent != null && Directory.Exists(parent) ? parent : "",
        };
        if (dlg.ShowDialog(this) != true) return;
        try { _dir = Installer.FolderFor(dlg.FolderName); }
        catch (Exception ex) { Log.Write("Folder pick: " + ex.Message); return; }
        Refresh();
    }

    private async void Main_Click(object sender, RoutedEventArgs e)
    {
        switch (_stage)
        {
            case Stage.Done:
                try { Installer.LaunchInstalled(); } catch (Exception ex) { Log.Write("Launch failed: " + ex.Message); }
                Close();
                return;
            case Stage.Working:
                return;
        }
        await InstallAsync();
    }

    private void SetWorking(bool working)
    {
        OptionsPanel.Visibility = working || _stage == Stage.Done ? Visibility.Collapsed : Visibility.Visible;
        ProgressPanel.Visibility = Visibility.Visible;
        MainBtn.IsEnabled = !working;
        XBtn.IsEnabled = !working;
        LangBtn.IsEnabled = !working;
        SecondaryBtn.Visibility = working ? Visibility.Collapsed : Visibility.Visible;
    }

    private async Task InstallAsync()
    {
        _stage = Stage.Working;
        _cts = new CancellationTokenSource();
        SetWorking(true);
        Bar.Value = 0.25;
        StatusText.Text = Loc.T("S_InstCopying");
        bool desktop = DesktopToggle.IsChecked == true, autostart = AutostartToggle.IsChecked == true;
        string dir = _dir, lang = Loc.Language;
        try
        {
            if (Installer.CanWrite(dir))
                await Task.Run(() => Installer.InstallAsync(dir, desktop, autostart));
            else
            {
                // Program Files and the like: Windows asks for admin rights, a second copy of the setup installs.
                StatusText.Text = Loc.T("S_InstAdminAsk");
                var error = await Installer.InstallElevatedAsync(dir, desktop, autostart, lang);
                if (error == "cancelled")
                {
                    _stage = Stage.Ready;
                    SetWorking(false);
                    ProgressPanel.Visibility = Visibility.Collapsed;
                    FolderNote.Text = Loc.T("S_InstAdminCancelled");
                    SecondaryBtn.Content = Loc.T("S_SetupCancel");
                    return;
                }
                if (error != null) throw new IOException(error);
            }
            App.RememberSetupChoices(lang, autostart);
            Bar.Value = 0.6;

            // Builds without FFmpeg inside (developer builds) still fetch it.
            FfmpegLocator.Reset();
            if (!FfmpegInstaller.HasBundled && FfmpegLocator.Find() == null)
            {
                StatusText.Text = Loc.T("S_SetupConnecting");
                var progress = new Progress<(long Done, long Total)>(p =>
                {
                    if (p.Total <= 0) { StatusText.Text = string.Format(Loc.T("S_SetupProgressUnknown"), (p.Done / 1048576.0).ToString("0")); return; }
                    Bar.Value = 0.6 + 0.4 * p.Done / p.Total;
                    StatusText.Text = p.Done >= p.Total ? Loc.T("S_SetupInstalling")
                        : string.Format(Loc.T("S_SetupProgress"), (p.Done / 1048576.0).ToString("0"), (p.Total / 1048576.0).ToString("0"));
                });
                await FfmpegInstaller.InstallAsync(progress, _cts.Token);
                FfmpegLocator.Reset();
            }

            Bar.Value = 1;
            _stage = Stage.Done;
            SetWorking(false);
            StatusText.Text = Loc.T("S_InstDone");
            MainBtn.Content = Loc.T("S_InstOpen");
            SecondaryBtn.Content = Loc.T("S_InstClose");
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Log.Write("Install failed: " + ex);
            bool installed = Installer.IsInstalled && File.Exists(Path.Combine(dir, "Laqta.exe"));
            _stage = installed ? Stage.Done : Stage.Failed;
            SetWorking(false);
            OptionsPanel.Visibility = Visibility.Collapsed;
            StatusText.Text = installed ? Loc.T("S_InstFfmpegLater") : Loc.T("S_InstFailed") + "\n" + ex.Message;
            Bar.Value = installed ? 1 : 0;
            MainBtn.Content = Loc.T(installed ? "S_InstOpen" : "S_SetupRetry");
            SecondaryBtn.Content = Loc.T("S_InstClose");
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        if (_stage != Stage.Working) Close();
    }

    private void Window_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }
}
