using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Laqta.Audio;
using Laqta.Core;

namespace Laqta;

public partial class MainWindow : Window
{
    private readonly AppSettings _s;
    private readonly AudioEngine _audio;
    private readonly CaptureEngine _engine;
    private readonly HotkeyManager _hotkeys = new();
    private readonly ObservableCollection<TrackVM> _tracks = new();
    private readonly ObservableCollection<MediaItem> _media = new();
    private readonly DispatcherTimer _uiTimer, _restartTimer, _saveTimer;
    private System.Windows.Forms.NotifyIcon? _tray;
    private bool _loading = true, _exiting, _trayHintShown, _savingReplay, _togglingRecord;
    private string? _error;
    private int _galleryVersion;

    /// <summary>One rebindable global hotkey: where it is stored, shown, and what it does.</summary>
    private sealed record HotkeyDef(int Id, string Tag, string LabelKey, Button Button, TextBlock Chip,
        Func<string> Get, Action<string> Set, string Default, Action Fire);
    private readonly HotkeyDef[] _hk;
    private HotkeyDef? _capturing;
    private DisplayInfo? _display;
    private string _replayUnit;
    private bool _syncQueued;

    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    public MainWindow(AppSettings settings)
    {
        _s = settings;
        _audio = new AudioEngine(_s);
        _engine = new CaptureEngine(_s, _audio);
        InitializeComponent();
        FlowDirection = Loc.IsRtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;

        var defaults = new AppSettings();
        _hk = new[]
        {
            new HotkeyDef(1, "Record", "S_HkRecord", HkRecordBtn, HkRecordChip, () => _s.HotkeyRecord, v => _s.HotkeyRecord = v,
                defaults.HotkeyRecord, () => _ = ToggleRecordAsync()),
            new HotkeyDef(2, "Replay", "S_HkReplay", HkReplayBtn, HkReplayChip, () => _s.HotkeyReplay, v => _s.HotkeyReplay = v,
                defaults.HotkeyReplay, () => _ = SaveReplayAsync()),
            new HotkeyDef(3, "Screenshot", "S_HkShot", HkShotBtn, HkShotChip, () => _s.HotkeyScreenshot, v => _s.HotkeyScreenshot = v,
                defaults.HotkeyScreenshot, () => _ = TakeScreenshotAsync()),
        };
        _replayUnit = _s.ReplaySeconds % 60 == 0 ? "m" : "s";
        Deactivated += (_, _) => { if (_capturing != null) EndCapture(); };

        foreach (var t in _audio.Tracks)
        {
            var vm = new TrackVM(t, restart => { SaveSoon(); if (restart) ScheduleRestart(); });
            vm.RefreshOptions();
            _tracks.Add(vm);
        }
        TrackList.ItemsSource = _tracks;
        MediaList.ItemsSource = _media;

        Themes.Apply(_s.Theme);
        BuildCombos();
        ReplayToggle.IsChecked = _s.ReplayEnabled;
        CursorToggle.IsChecked = _s.CaptureCursor;
        MixToggle.IsChecked = _s.IncludeMix;
        TrayToggle.IsChecked = _s.MinimizeToTray;
        AutostartToggle.IsChecked = _s.StartWithWindows;
        SoundToggle.IsChecked = _s.Sounds;
        Sounds.Enabled = _s.Sounds;
        OutputDirText.Text = _s.OutputDir;
        PhoneToggle.IsChecked = _s.PhoneEnabled;
        _loading = false;

        PhoneServer.Changed += UpdatePhoneCard;
        // What the phone app shows and can do: the replay state, and saving a replay from the phone.
        PhoneServer.GetStatus = () => new PhoneServer.Status(
            _engine.IsRunning && _s.ReplayEnabled, _s.ReplaySeconds, _engine.IsRecording);
        PhoneServer.SaveReplay = () => Dispatcher.InvokeAsync(SaveReplayAsync).Task.Unwrap();
        PhoneServer.Deleted = () => Dispatcher.BeginInvoke(RefreshGalleryIfVisible);
        System.Net.NetworkInformation.NetworkChange.NetworkAddressChanged += (_, _) => { UpdatePhoneCard(); _ = PhoneServer.RefreshHttpsAsync(); };
        // Picks up `tailscale serve` being turned on or off while Laqta runs, so the link shown is the right one.
        Activated += (_, _) => { if (PhoneServer.IsRunning) _ = PhoneServer.RefreshHttpsAsync(); };
        if (_s.PhoneEnabled) _ = PhoneServer.ApplyAsync(_s);

        _engine.StateChanged += () => Dispatcher.BeginInvoke(UpdateStatus);
        _engine.Faulted += msg => Dispatcher.BeginInvoke(() => { _error = msg; UpdateStatus(); });

        _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
        _uiTimer.Tick += (_, _) => UiTick();
        _uiTimer.Start();
        _restartTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        _restartTimer.Tick += async (_, _) => { _restartTimer.Stop(); await RestartEngineAsync(); };
        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _saveTimer.Tick += (_, _) => { _saveTimer.Stop(); _s.Save(); };

        SourceInitialized += (_, _) =>
        {
            int round = 2; // DWMWCP_ROUND
            DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 33, ref round, sizeof(int));
        };
        StateChanged += (_, _) =>
        {
            RootBorder.Padding = new Thickness(WindowState == WindowState.Maximized ? 7 : 0);
            MaxBtn.Content = WindowState == WindowState.Maximized ? "" : "";
        };

        ApplyHotkeys();
        BuildTray();
        UpdateStatus();
        if (_s.ReplayEnabled) _ = StartEngineAsync();
    }

    // ---------------------------------------------------------------- setup

    private static void Fill(ComboBox combo, IEnumerable<Option> options, string selected)
    {
        var list = options.ToList();
        combo.ItemsSource = list;
        combo.SelectedItem = list.FirstOrDefault(o => o.Value == selected) ?? list.FirstOrDefault();
    }

    private void BuildCombos()
    {
        bool was = _loading;
        _loading = true;
        Fill(ReplayUnitCombo, new[] { new Option("s", Loc.T("S_UnitSec")), new Option("m", Loc.T("S_UnitMin")) }, _replayUnit);
        FillSources();
        Fill(MonitorCombo, Displays.List().Select(d => new Option(d.Index.ToString(), d.Label)), _s.Monitor.ToString());
        Fill(EncoderCombo, new[]
        {
            new Option("Auto", Loc.T("S_EncAuto")), new Option("h264_nvenc", "NVIDIA NVENC"), new Option("h264_amf", "AMD AMF"),
            new Option("h264_qsv", "Intel Quick Sync"), new Option("libx264", Loc.T("S_EncCpu")),
        }, _s.Encoder);
        Fill(RateModeCombo, new[] { new Option("Quality", Loc.T("S_RateQuality")), new Option("Bitrate", Loc.T("S_RateBitrate")) }, _s.RateMode);
        Fill(EffortCombo, new[]
        {
            new Option("Fast", Loc.T("S_EffortFast")), new Option("Balanced", Loc.T("S_EffortBalanced")), new Option("Quality", Loc.T("S_EffortQuality")),
        }, _s.EncoderEffort);
        Fill(AudioBitrateCombo, AppSettings.AudioBitrates.Select(k => new Option(k.ToString(), k + " kbps")), _s.AudioBitrateKbps.ToString());
        Fill(LangCombo, new[] { new Option("ar", "العربية"), new Option("en", "English") }, _s.Language);
        Fill(ThemeCombo, Themes.All.Select(t => new Option(t.Id, Loc.IsRtl ? t.NameAr : t.Name)), _s.Theme);
        _loading = was;
        SyncVideoUi();
        ShowReplayLength();
    }

    private static void Select(ComboBox combo, string value)
    {
        if (combo.ItemsSource is List<Option> list) combo.SelectedItem = list.FirstOrDefault(o => o.Value == value) ?? list.FirstOrDefault();
    }

    /// <summary>Pushes the stored video / audio values into every control (both modes) and shows the right mode.</summary>
    private void SyncVideoUi()
    {
        _syncQueued = false;
        bool was = _loading;
        _loading = true;
        bool adv = _s.SettingsMode == "Advanced";
        ModeSimple.IsChecked = !adv;
        ModeAdvanced.IsChecked = adv;
        ModeSub.Text = Loc.T(adv ? "S_ModeAdvancedSub" : "S_ModeSimpleSub");
        AdvVideoPanel.Visibility = AudioBitrateRow.Visibility = adv ? Visibility.Visible : Visibility.Collapsed;

        var fps = new List<int>(adv ? new[] { 24, 30, 48, 60, 90, 120, 144, 165, 240 } : new[] { 30, 60, 120 });
        if (!fps.Contains(_s.Fps)) { fps.Add(_s.Fps); fps.Sort(); }
        Fill(FpsCombo, fps.Select(f => new Option(f.ToString(), f.ToString())), _s.Fps.ToString());

        var presets = new List<Option>
        {
            new("Low", Loc.T("S_QLow")), new("Medium", Loc.T("S_QMedium")), new("High", Loc.T("S_QHigh")), new("Ultra", Loc.T("S_QUltra")),
        };
        if (_s.Quality == "Custom") presets.Add(new Option("Custom", Loc.T("S_QCustom")));
        Fill(QualityCombo, presets, _s.Quality);

        var d = _display ??= Displays.Get(_s.Monitor);
        var res = new List<Option> { new("0", string.Format(Loc.T("S_ResNative"), $"{d.Width}×{d.Height}")) };
        foreach (int h in new[] { 2160, 1440, 1080, 900, 720, 540, 480 })
            if (h < d.Height || h == _s.ResolutionHeight) res.Add(new Option(h.ToString(), h + "p"));
        if (res.All(o => o.Value != _s.ResolutionHeight.ToString())) res.Add(new Option(_s.ResolutionHeight.ToString(), _s.ResolutionHeight + "p"));
        Fill(ResolutionCombo, res, _s.ResolutionHeight.ToString());

        Select(EncoderCombo, _s.Encoder);
        Select(RateModeCombo, _s.RateMode);
        Select(EffortCombo, _s.EncoderEffort);
        Select(AudioBitrateCombo, _s.AudioBitrateKbps.ToString());
        bool bitrate = _s.RateMode == "Bitrate";
        QualityLevelRow.Visibility = bitrate ? Visibility.Collapsed : Visibility.Visible;
        BitrateRow.Visibility = bitrate ? Visibility.Visible : Visibility.Collapsed;
        QualityLevelSlider.Value = _s.QualityLevel;
        QualityLevelText.Text = _s.QualityLevel.ToString();
        BitrateBox.Text = _s.VideoBitrateMbps.ToString();

        bool native = EncoderChoice.ScaleHeight(d, _s.ResolutionHeight) == 0;
        QualitySummary.Text = string.Join("  ·  ",
            native ? Loc.T("S_ResNativeShort") : _s.ResolutionHeight + "p",
            bitrate ? _s.VideoBitrateMbps + " Mbps" : string.Format(Loc.T("S_QualityLevelShort"), _s.QualityLevel),
            (EffortCombo.SelectedItem as Option)?.Label ?? "",
            _s.AudioBitrateKbps + " kbps");
        _loading = was;
    }

    /// <summary>Re-syncs after the current event: a combo must not get new items from inside its own change handler.</summary>
    private void SyncSoon()
    {
        if (_syncQueued) return;
        _syncQueued = true;
        Dispatcher.BeginInvoke(SyncVideoUi);
    }

    // ---------------------------------------------------------------- hotkeys

    private void ApplyHotkeys()
    {
        var failed = new List<string>();
        foreach (var h in _hk)
        {
            var gesture = h.Get();
            bool ok = true;
            if (gesture.Length == 0) _hotkeys.Unregister(h.Id);
            else ok = _hotkeys.Register(h.Id, gesture, h.Fire);
            var shown = gesture.Length == 0 ? "" : HotkeyManager.Display(gesture);
            if (!ok) failed.Add(shown);
            h.Button.Content = gesture.Length == 0 ? Loc.T("S_HkNone") : shown;
            h.Chip.Text = gesture.Length == 0 ? "—" : shown;
            if (ok) h.Button.ClearValue(BorderBrushProperty);
            else h.Button.BorderBrush = (Brush)FindResource("RedBrush");
        }
        ShowHotkeyWarn(failed.Count > 0 ? string.Format(Loc.T("S_HkNotWorking"), string.Join(" , ", failed)) : null);
    }

    private void ShowHotkeyWarn(string? text)
    {
        HotkeyWarn.Text = text ?? "";
        HotkeyWarn.Visibility = text == null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void BeginCapture(HotkeyDef h)
    {
        if (_capturing != null) EndCapture();
        // Release the global hotkeys so the new combination reaches this window.
        foreach (var o in _hk) _hotkeys.Unregister(o.Id);
        _capturing = h;
        h.Button.Content = Loc.T("S_PressKeys");
        h.Button.BorderBrush = (Brush)FindResource("AccentBrush");
        ShowHotkeyWarn(null);
    }

    /// <summary>Leaves capture mode and (re-)registers whatever is stored now.</summary>
    private void EndCapture()
    {
        _capturing = null;
        ApplyHotkeys();
    }

    private void ResetHotkeys(HotkeyDef[] which)
    {
        if (_capturing != null) EndCapture();
        string? problem = null;
        foreach (var h in which)
        {
            var other = _hk.FirstOrDefault(o => o != h && !which.Contains(o) && o.Get().Equals(h.Default, StringComparison.OrdinalIgnoreCase));
            if (other != null) problem = string.Format(Loc.T("S_HkDuplicate"), HotkeyManager.Display(h.Default), Loc.T(other.LabelKey));
            else h.Set(h.Default);
        }
        _s.Save();
        ApplyHotkeys();
        if (problem != null) ShowHotkeyWarn(problem);
    }

    private void BuildTray()
    {
        _tray ??= new System.Windows.Forms.NotifyIcon { Text = "Laqta", Visible = true };
        try { _tray.Icon ??= System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!); } catch { }
        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add(Loc.T("S_TrayShow"), null, (_, _) => ShowFromTray());
        menu.Items.Add(Loc.T("S_SaveReplay"), null, (_, _) => _ = SaveReplayAsync());
        menu.Items.Add(Loc.T("S_Screenshot"), null, (_, _) => _ = TakeScreenshotAsync());
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add(Loc.T("S_TrayExit"), null, (_, _) => ExitApp());
        _tray.ContextMenuStrip = menu;
        Core.Updater.Notify = (title, text, onClick) =>
        {
            if (_tray == null) return;
            EventHandler? clicked = null, closed = null;
            void Detach() { if (_tray != null) { _tray.BalloonTipClicked -= clicked; _tray.BalloonTipClosed -= closed; } }
            clicked = (_, _) => { Detach(); Dispatcher.BeginInvoke(onClick); };
            closed = (_, _) => Detach();
            _tray.BalloonTipClicked += clicked;
            _tray.BalloonTipClosed += closed;
            _tray.ShowBalloonTip(8000, title, text, System.Windows.Forms.ToolTipIcon.Info);
        };
        _tray.DoubleClick -= TrayDoubleClick;
        _tray.DoubleClick += TrayDoubleClick;
    }

    private void TrayDoubleClick(object? sender, EventArgs e) => ShowFromTray();

    private void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    // ---------------------------------------------------------------- engine

    private async Task StartEngineAsync()
    {
        try
        {
            _error = null;
            await _engine.StartAsync();
        }
        catch (FileNotFoundException) { _error = Loc.T("S_NoFfmpeg"); }
        catch (Exception ex) { _error = ex.Message; Log.Write("Start failed: " + ex); }
        UpdateStatus();
    }

    private async Task RestartEngineAsync()
    {
        try
        {
            _error = null;
            await _engine.RestartAsync();
        }
        catch (Exception ex) { _error = ex.Message; Log.Write("Restart failed: " + ex); }
        UpdateStatus();
    }

    private void ScheduleRestart()
    {
        _restartTimer.Stop();
        _restartTimer.Start();
    }

    private void SaveSoon()
    {
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private DispatcherTimer? _diskTimer;
    private bool _diskWarned;

    private static long FreeBytes(string dir)
    {
        if (long.TryParse(Environment.GetEnvironmentVariable("LAQTA_FAKE_FREE_MB"), out var fake)) return fake * 1048576; // test hook
        try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(dir))!).AvailableFreeSpace; }
        catch { return long.MaxValue; }
    }

    /// <summary>While recording: warns when the disk is nearly full and saves the clip before it runs out.</summary>
    private void StartDiskGuard()
    {
        _diskWarned = false;
        _diskTimer ??= new DispatcherTimer { Interval = TimeSpan.FromSeconds(Environment.GetEnvironmentVariable("LAQTA_FAKE_FREE_MB") != null ? 2 : 10) };
        _diskTimer.Tick -= DiskTick; _diskTimer.Tick += DiskTick;
        _diskTimer.Start();
    }

    private async void DiskTick(object? sender, EventArgs e)
    {
        if (!_engine.IsRecording) { _diskTimer?.Stop(); return; }
        long free = FreeBytes(_s.OutputDir);
        if (free < 500L * 1024 * 1024)
        {
            _diskTimer?.Stop();
            Log.Write($"Disk almost full ({free / 1048576} MB free): stopping the recording to keep it.");
            await ToggleRecordAsync();
            ToastWindow.Show("", Loc.T("S_ToastDiskFull"), null, ToastWindow.Tone.Record);
        }
        else if (free < 3L * 1024 * 1024 * 1024 && !_diskWarned)
        {
            _diskWarned = true;
            ToastWindow.Show("", Loc.T("S_ToastDiskLow"), string.Format(Loc.T("S_ToastDiskLowSub"), (free / 1073741824.0).ToString("0.0")), ToastWindow.Tone.Record);
        }
    }

    private async Task ToggleRecordAsync()
    {
        if (_togglingRecord) return;
        _togglingRecord = true;
        try
        {
            _error = null;
            if (_engine.IsRecording)
            {
                Sounds.PlayStop();
                ToastWindow.Show("", Loc.T("S_ToastRecSaving"));
                var path = await _engine.StopRecordingAsync();
                var mic = _audio.Tracks.First(t => t.Kind == Audio.TrackKind.Mic);
                if (path != null && mic.Settings.Enabled && mic.Max < 0.002f)
                    ToastWindow.Show("", Loc.T("S_ToastMicSilent"), Path.GetFileName(path), ToastWindow.Tone.Record);
                else if (path != null) ToastWindow.Show("", Loc.T("S_ToastRecSaved"), Path.GetFileName(path), ToastWindow.Tone.Good);
                RefreshGalleryIfVisible();
            }
            else
            {
                foreach (var t in _audio.Tracks) t.Max = 0;
                await _engine.StartRecordingAsync();
                StartDiskGuard();
                Sounds.PlayStart();
                ToastWindow.Show("", Loc.T("S_ToastRecStarted"), null, ToastWindow.Tone.Record);
            }
        }
        catch (FileNotFoundException) { _error = Loc.T("S_NoFfmpeg"); ToastWindow.Show("", Loc.T("S_Error"), null, ToastWindow.Tone.Record); }
        catch (Exception ex)
        {
            _error = ex is CaptureEngine.NoPictureException ? Loc.T("S_NoPicture") : ex.Message;
            Log.Write("Record toggle failed: " + ex);
            ToastWindow.Show("", Loc.T("S_Error"), ex is CaptureEngine.NoPictureException ? Loc.T("S_NoPicture") : null, ToastWindow.Tone.Record);
        }
        finally { _togglingRecord = false; UpdateStatus(); }
    }

    /// <summary>Saves the instant replay; the path of the new clip, or null when nothing was saved.</summary>
    private async Task<string?> SaveReplayAsync()
    {
        if (_savingReplay) return null;
        if (!_engine.IsRunning)
        {
            ToastWindow.Show("", Loc.T("S_ToastReplayOff"));
            return null;
        }
        _savingReplay = true;
        try
        {
            ToastWindow.Show("", Loc.T("S_ToastReplaySaving"));
            var path = await _engine.SaveReplayAsync();
            if (path != null) Sounds.PlaySaved();
            if (path != null) ToastWindow.Show("", Loc.T("S_ToastReplaySaved"), Path.GetFileName(path), ToastWindow.Tone.Good);
            RefreshGalleryIfVisible();
            return path;
        }
        catch (Exception ex)
        {
            Log.Write("Replay save failed: " + ex);
            ToastWindow.Show("", Loc.T("S_Error"), ex is CaptureEngine.NoPictureException ? Loc.T("S_NoPicture") : null, ToastWindow.Tone.Record);
            return null;
        }
        finally { _savingReplay = false; }
    }

    private async Task TakeScreenshotAsync()
    {
        try
        {
            // The chosen window on its own when it is open; otherwise the whole screen.
            string? path = null;
            var target = await Task.Run(() => WindowList.Find(_s.CaptureWindowExe, _s.CaptureWindowTitle));
            if (target != null && WindowList.IsMinimized(target.Hwnd)) target = null;
            Screenshot.Game = await Task.Run(() => GameTracker.Current(_s, target));
            if (target != null) path = await Screenshot.CaptureWindowAsync(target, _s.OutputDir);
            path ??= await Task.Run(() => Screenshot.Capture(Displays.Get(_s.Monitor), _s.OutputDir));
            Sounds.PlayShutter();
            ToastWindow.Show("", Loc.T("S_ToastShotSaved"), Path.GetFileName(path), ToastWindow.Tone.Good);
            RefreshGalleryIfVisible();
        }
        catch (Exception ex)
        {
            Log.Write("Screenshot failed: " + ex);
            ToastWindow.Show("", Loc.T("S_Error"), null, ToastWindow.Tone.Record);
        }
    }

    // ---------------------------------------------------------------- status + meters

    private void UpdateStatus()
    {
        bool rec = _engine.IsRecording, running = _engine.IsRunning;
        string dot, halo, title, sub;
        if (_error != null && !running) { dot = "RedBrush"; halo = "RedSoftBrush"; title = Loc.T("S_Error"); sub = _error; }
        else if (_engine.IsStarting) { dot = "AccentBrush"; halo = "AccentSoftBrush"; title = Loc.T("S_Starting"); sub = Loc.T("S_StartingSub"); }
        else if (rec) { dot = "RedBrush"; halo = "RedSoftBrush"; title = Loc.T("S_Recording"); sub = Loc.T("S_RecordingSub"); }
        else if (running)
        {
            dot = "MintBrush"; halo = "MintSoftBrush"; title = Loc.T("S_ReplayOn");
            sub = string.Format(Loc.T("S_ReplayOnSub"), FormatDuration(_s.ReplaySeconds));
        }
        else { dot = "MutedBrush"; halo = "AccentSoftBrush"; title = Loc.T("S_Ready"); sub = Loc.T("S_ReadySub"); }

        StatusDot.Fill = (Brush)FindResource(dot);
        StatusHalo.Background = (Brush)FindResource(halo);
        StatusTitle.Text = title;
        StatusSub.Text = sub;
        SourceHint.Text = _engine.WindowMissing && running ? Loc.T("S_SourceMissing")
            : _engine.Window != null && running ? string.Format(Loc.T("S_SourceWindowOn"), _engine.Window.Exe)
            : Loc.T("S_SourceSub");
        TimerText.Visibility = rec ? Visibility.Visible : Visibility.Collapsed;
        RecordLabel.Text = Loc.T(rec ? "S_StopRecord" : "S_Record");
        RecordIcon.Text = rec ? "" : "";
        RecordIconBg.Background = (Brush)FindResource(rec ? "RedBrush" : "RedSoftBrush");
        RecordIcon.Foreground = rec ? Brushes.White : (Brush)FindResource("RedBrush");
        ReplayBtn.IsEnabled = running;
        EncoderText.Text = _engine.Encoder?.Label ?? "—";
        EncoderDot.Fill = (Brush)FindResource(_engine.Encoder != null ? "MintBrush" : "MutedBrush");
        // The chosen encoder is only a preference: say so when this PC could not use it.
        bool fallback = _s.Encoder != "Auto" && _engine.Encoder != null && _engine.Encoder.Codec != _s.Encoder;
        EncoderNote.Visibility = fallback ? Visibility.Visible : Visibility.Collapsed;
        if (fallback)
            EncoderNote.Text = string.Format(Loc.T("S_EncoderFallback"),
                ((List<Option>)EncoderCombo.ItemsSource).FirstOrDefault(o => o.Value == _s.Encoder)?.Label ?? _s.Encoder, _engine.Encoder!.Label);
        if (_tray != null) _tray.Text = rec ? "Laqta — REC" : "Laqta";
    }

    private void UiTick()
    {
        bool running = _engine.IsRunning;
        foreach (var vm in _tracks)
        {
            var t = vm.Track;
            float peak = t.Peak;
            t.Peak = 0;
            double shown = running && t.Settings.Enabled ? Math.Sqrt(Math.Min(1f, peak)) : 0;
            vm.Level = Math.Max(shown, vm.Level * 0.82);

            if (!t.Settings.Enabled) vm.Source = Loc.T("S_Off");
            else if (!running) vm.Source = Loc.T("S_Idle");
            else if (t.Kind == TrackKind.Mic) vm.Source = vm.Selected?.Label ?? "";
            else vm.Source = t.SourceLabel.Length > 0 ? t.SourceLabel : Loc.T("S_Waiting");
        }
        if (_engine.IsRecording)
        {
            var e = DateTime.UtcNow - _engine.RecordStartUtc;
            TimerText.Text = e.TotalHours >= 1 ? e.ToString(@"h\:mm\:ss") : e.ToString(@"mm\:ss");
        }
    }

    // ---------------------------------------------------------------- home page events

    private void Record_Click(object sender, RoutedEventArgs e) => _ = ToggleRecordAsync();
    private void SaveReplay_Click(object sender, RoutedEventArgs e) => _ = SaveReplayAsync();
    private void Screenshot_Click(object sender, RoutedEventArgs e) => _ = TakeScreenshotAsync();

    private void ReplayToggle_Click(object sender, RoutedEventArgs e)
    {
        _s.ReplayEnabled = ReplayToggle.IsChecked == true;
        _s.Save();
        if (_s.ReplayEnabled) _ = StartEngineAsync();
        else if (!_engine.IsRecording) _ = _engine.StopAsync();
    }

    // ---- replay length: any value the user types, in seconds or minutes

    private static string FormatDuration(int seconds)
    {
        if (seconds < 60) return string.Format(Loc.T(seconds is >= 3 and <= 10 ? "S_DurSecFew" : "S_DurSec"), seconds);
        if (seconds % 60 != 0) return string.Format(Loc.T("S_DurMixed"), seconds / 60, seconds % 60);
        int m = seconds / 60;
        return m == 1 ? Loc.T("S_DurMin1") : m == 2 ? Loc.T("S_DurMin2") : string.Format(Loc.T(m <= 10 ? "S_DurMinFew" : "S_DurMin"), m);
    }

    /// <summary>Reads a number typed with Latin or Arabic-Indic digits and either decimal separator.</summary>
    private static bool TryNumber(string text, out double value)
    {
        var sb = new StringBuilder();
        foreach (char c in text.Trim())
        {
            if (char.IsDigit(c)) sb.Append((char)('0' + (int)char.GetNumericValue(c)));
            else if (c is '.' or ',' or '٫') sb.Append('.');
            else { value = 0; return false; }
        }
        return double.TryParse(sb.ToString(), System.Globalization.NumberStyles.AllowDecimalPoint,
            System.Globalization.CultureInfo.InvariantCulture, out value);
    }

    private void ShowReplayLength()
    {
        ReplayLenBox.Text = _replayUnit == "m"
            ? (_s.ReplaySeconds / 60.0).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)
            : _s.ReplaySeconds.ToString();
    }

    private void ReplayHint(string key, bool problem)
    {
        ReplayLenHint.SetResourceReference(TextBlock.TextProperty, key);
        ReplayLenHint.Foreground = (Brush)FindResource(problem ? "RedBrush" : "MutedBrush");
    }

    private void SetReplaySeconds(double seconds)
    {
        int wanted = (int)Math.Round(Math.Min(seconds, 1e7));
        int clamped = Math.Clamp(wanted, AppSettings.MinReplaySeconds, AppSettings.MaxReplaySeconds);
        ReplayHint(clamped != wanted ? "S_ReplayRangeFixed" : "S_ReplayRange", clamped != wanted);
        if (clamped != _s.ReplaySeconds)
        {
            // The buffer reads this value live: pruning and saving use the new length from now on.
            _s.ReplaySeconds = clamped;
            _s.Save();
            UpdateStatus();
        }
        ShowReplayLength();
    }

    private void CommitReplayLength()
    {
        if (TryNumber(ReplayLenBox.Text, out double v)) SetReplaySeconds(v * (_replayUnit == "m" ? 60 : 1));
        else
        {
            ReplayHint("S_ReplayInvalid", true);
            ShowReplayLength();
        }
    }

    private void ReplayLen_Commit(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (!_loading) CommitReplayLength();
    }

    private void ReplayLen_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Up or Key.Down)) return;
        e.Handled = true;
        CommitReplayLength();
        if (e.Key != Key.Enter) SetReplaySeconds(_s.ReplaySeconds + (e.Key == Key.Up ? 1 : -1) * (_replayUnit == "m" ? 60 : 1));
        ReplayLenBox.SelectAll();
    }

    private void ReplayLen_Wheel(object sender, MouseWheelEventArgs e)
    {
        if (!ReplayLenBox.IsKeyboardFocused) return;
        e.Handled = true;
        CommitReplayLength();
        SetReplaySeconds(_s.ReplaySeconds + Math.Sign(e.Delta) * (_replayUnit == "m" ? 60 : 1));
    }

    private void ReplayUnit_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || ReplayUnitCombo.SelectedItem is not Option o) return;
        _replayUnit = o.Value; // same length, shown in the other unit
        ShowReplayLength();
    }

    // ---------------------------------------------------------------- capture source (screen or one window)

    private const char SourceSep = '\u001f';

    /// <summary>Lists the whole screen plus every open window; the saved choice stays listed even when it is closed.</summary>
    private void FillSources()
    {
        bool was = _loading;
        _loading = true;
        var options = new List<Option> { new("", Loc.T("S_SourceScreen")) };
        string current = _s.CaptureWindowExe.Length > 0 ? _s.CaptureWindowExe + SourceSep + _s.CaptureWindowTitle : "";
        foreach (var w in WindowList.List().OrderBy(w => w.Exe, StringComparer.OrdinalIgnoreCase))
            options.Add(new Option(w.Exe + SourceSep + w.Title, w.Label));
        if (current.Length > 0 && options.All(o => o.Value != current))
        {
            // Same program, different title (a game changes its title between menus): select that window.
            var same = options.FirstOrDefault(o => o.Value.StartsWith(_s.CaptureWindowExe + SourceSep, StringComparison.OrdinalIgnoreCase));
            if (same != null) current = same.Value;
            else options.Add(new Option(current, string.Format(Loc.T("S_SourceNotOpen"), _s.CaptureWindowExe)));
        }
        Fill(SourceCombo, options, current);
        _loading = was;
    }

    private void SourceCombo_DropDownOpened(object sender, EventArgs e) => FillSources();

    private void Source_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || SourceCombo.SelectedItem is not Option o) return;
        var parts = o.Value.Split(SourceSep);
        string exe = parts[0], title = parts.Length > 1 ? parts[1] : "";
        if (exe == _s.CaptureWindowExe && (exe.Length == 0 || title == _s.CaptureWindowTitle)) return;
        _s.CaptureWindowExe = exe;
        _s.CaptureWindowTitle = title;
        _s.Save();
        _engine.InvalidateEncoder();
        ScheduleRestart();
    }

    private void TrackCombo_DropDownOpened(object sender, EventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is TrackVM vm) vm.RefreshOptions();
    }

    // ---------------------------------------------------------------- settings page events

    private void Setting_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        if (MonitorCombo.SelectedItem is Option m && int.Parse(m.Value) != _s.Monitor)
        {
            _s.Monitor = int.Parse(m.Value);
            _display = null;
            _engine.InvalidateEncoder();
        }
        if (FpsCombo.SelectedItem is Option f) _s.Fps = int.Parse(f.Value);
        if (EncoderCombo.SelectedItem is Option enc && enc.Value != _s.Encoder)
        {
            _s.Encoder = enc.Value;
            _engine.InvalidateEncoder();
        }
        if (ResolutionCombo.SelectedItem is Option r) _s.ResolutionHeight = int.Parse(r.Value);
        if (RateModeCombo.SelectedItem is Option rm) _s.RateMode = rm.Value;
        if (EffortCombo.SelectedItem is Option ef) _s.EncoderEffort = ef.Value;
        if (AudioBitrateCombo.SelectedItem is Option ab) _s.AudioBitrateKbps = int.Parse(ab.Value);
        DetailChanged();
    }

    /// <summary>A detailed value changed: work out which preset (if any) it now equals, save, re-sync and restart capture.</summary>
    private void DetailChanged()
    {
        _s.Quality = _s.MatchPreset();
        _s.Save();
        SyncSoon();
        ScheduleRestart();
    }

    private void Preset_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || QualityCombo.SelectedItem is not Option q || q.Value == "Custom" || q.Value == _s.Quality) return;
        _s.ApplyPreset(q.Value); // fills in the detailed values, so Advanced shows what the preset means
        _s.Save();
        SyncSoon();
        ScheduleRestart();
    }

    private void Mode_Checked(object sender, RoutedEventArgs e)
    {
        if (_loading) return;
        _s.SettingsMode = sender == ModeAdvanced ? "Advanced" : "Simple";
        _s.Save();
        SyncVideoUi();
    }

    private void QualityLevel_Changed(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_loading || (int)e.NewValue == _s.QualityLevel) return;
        _s.QualityLevel = (int)e.NewValue;
        QualityLevelText.Text = _s.QualityLevel.ToString();
        DetailChanged();
    }

    private void CommitBitrate(int nudge = 0)
    {
        int value = TryNumber(BitrateBox.Text, out double v) ? (int)Math.Round(Math.Min(v, 1e6)) : _s.VideoBitrateMbps;
        value = Math.Clamp(value + nudge, AppSettings.MinVideoMbps, AppSettings.MaxVideoMbps);
        BitrateBox.Text = value.ToString();
        if (value == _s.VideoBitrateMbps) return;
        _s.VideoBitrateMbps = value;
        DetailChanged();
    }

    private void Bitrate_Commit(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (!_loading) CommitBitrate();
    }

    private void Bitrate_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Up or Key.Down)) return;
        e.Handled = true;
        CommitBitrate(e.Key == Key.Enter ? 0 : e.Key == Key.Up ? 1 : -1);
        BitrateBox.SelectAll();
    }

    private void Setting_Clicked(object sender, RoutedEventArgs e)
    {
        _s.CaptureCursor = CursorToggle.IsChecked == true;
        _s.IncludeMix = MixToggle.IsChecked == true;
        _s.MinimizeToTray = TrayToggle.IsChecked == true;
        _s.Sounds = Sounds.Enabled = SoundToggle.IsChecked == true;
        _s.StartWithWindows = AutostartToggle.IsChecked == true;
        _s.Save();
        if (sender == SoundToggle) Sounds.PlaySaved();
        if (sender == AutostartToggle) Autostart.Apply(_s.StartWithWindows, Installer.IsInstalled ? Installer.InstalledExe : null);
        if (sender != TrayToggle && sender != SoundToggle && sender != AutostartToggle) ScheduleRestart();
    }

    // ---------- phone app ----------

    private void Phone_Clicked(object sender, RoutedEventArgs e)
    {
        _s.PhoneEnabled = PhoneToggle.IsChecked == true;
        _s.Save();
        _ = PhoneServer.ApplyAsync(_s);
    }

    private void UpdatePhoneCard()
    {
        if (!Dispatcher.CheckAccess()) { Dispatcher.BeginInvoke(UpdatePhoneCard); return; }
        bool on = _s.PhoneEnabled && PhoneServer.IsRunning;
        PhonePanel.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        var error = _s.PhoneEnabled && !PhoneServer.IsRunning ? PhoneServer.Error : null;
        PhoneError.Text = error == null ? "" : string.Format(Loc.T("S_PhoneError"), error);
        PhoneError.Visibility = error == null ? Visibility.Collapsed : Visibility.Visible;
        if (!on) return;

        var best = PhoneServer.Addresses().FirstOrDefault();
        if (best == null)
        {
            PhoneUrl.Text = "";
            PhoneQr.Source = null;
            PhoneHint.Text = Loc.T("S_PhoneNoNetwork");
            return;
        }
        if (PhoneUrl.Text != best.Url)
        {
            PhoneUrl.Text = best.Url;
            PhoneQr.Source = QrImage(best.Url);
        }
        PhoneHint.Text = Loc.T(best.Tailscale ? "S_PhoneTailscaleOn" : "S_PhoneHomeOnly");
    }

    private static ImageSource? QrImage(string text)
    {
        try
        {
            using var gen = new QRCoder.QRCodeGenerator();
            using var data = gen.CreateQrCode(text, QRCoder.QRCodeGenerator.ECCLevel.M);
            var png = new QRCoder.PngByteQRCode(data).GetGraphic(8);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = new MemoryStream(png);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch (Exception ex) { Log.Write("QR: " + ex.Message); return null; }
    }

    private void PhoneCopy_Click(object sender, RoutedEventArgs e)
    {
        if (PhoneUrl.Text.Length == 0) return;
        try { Clipboard.SetText(PhoneUrl.Text); ToastWindow.Show("", Loc.T("S_PhoneCopied"), null, ToastWindow.Tone.Good); } catch { }
    }

    private void PhoneNewLink_Click(object sender, RoutedEventArgs e)
    {
        // The server checks the key on every request, so the old link stops working at once.
        _s.PhoneKey = PhoneServer.NewKey();
        _s.Save();
        PhoneUrl.Text = "";
        UpdatePhoneCard();
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog();
        try { if (Directory.Exists(_s.OutputDir)) dlg.InitialDirectory = _s.OutputDir; } catch { }
        if (dlg.ShowDialog(this) == true)
        {
            _s.OutputDir = dlg.FolderName;
            OutputDirText.Text = _s.OutputDir;
            _s.Save();
        }
    }

    private void Theme_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || ThemeCombo.SelectedItem is not Option o || o.Value == _s.Theme) return;
        _s.Theme = o.Value;
        _s.Save();
        Themes.Apply(_s.Theme);
    }

    private void Lang_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_loading || LangCombo.SelectedItem is not Option o || o.Value == _s.Language) return;
        _s.Language = o.Value;
        _s.Save();
        Loc.Apply(_s.Language);
        FlowDirection = Loc.IsRtl ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        BuildCombos();
        foreach (var t in _tracks) t.RefreshTexts();
        BuildTray();
        _capturing = null;
        ApplyHotkeys();
        UpdateStatus();
        UpdatePhoneCard();
    }

    private void Hotkey_Click(object sender, RoutedEventArgs e)
    {
        var h = _hk.First(o => o.Button == sender);
        if (_capturing == h) EndCapture();
        else BeginCapture(h);
    }

    private void HotkeyReset_Click(object sender, RoutedEventArgs e) =>
        ResetHotkeys(new[] { _hk.First(o => o.Tag == (string)((Button)sender).Tag) });

    private void HotkeyResetAll_Click(object sender, RoutedEventArgs e) => ResetHotkeys(_hk);

    protected override void OnPreviewMouseDown(MouseButtonEventArgs e)
    {
        // Clicking anywhere else abandons a hotkey capture (the old combination stays).
        if (_capturing != null && !_capturing.Button.IsMouseOver) EndCapture();
        base.OnPreviewMouseDown(e);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        if (_capturing is { } h)
        {
            e.Handled = true;
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin
                or Key.ImeProcessed or Key.DeadCharProcessed or Key.None)
                return;
            var mods = Keyboard.Modifiers;
            if (mods == ModifierKeys.None && key == Key.Escape) { EndCapture(); return; }
            if (mods == ModifierKeys.None && key is Key.Delete or Key.Back)
            {
                h.Set("");
                _s.Save();
                EndCapture();
                return;
            }

            var gesture = HotkeyManager.Format(mods, key);
            var shown = HotkeyManager.Display(gesture);
            string? problem = null;
            if (mods == ModifierKeys.None && !HotkeyManager.WorksWithoutModifier(key))
                problem = string.Format(Loc.T("S_HkNeedModifier"), shown);
            else if (_hk.FirstOrDefault(o => o != h && o.Get().Equals(gesture, StringComparison.OrdinalIgnoreCase)) is { } other)
                problem = string.Format(Loc.T("S_HkDuplicate"), shown, Loc.T(other.LabelKey));
            else if (!_hotkeys.Register(h.Id, gesture, h.Fire))
                problem = string.Format(Loc.T("S_HkTaken"), shown);

            if (problem != null)
            {
                ShowHotkeyWarn(problem); // stay in capture mode: the old combination is untouched until a valid one is pressed
                return;
            }
            h.Set(gesture);
            _s.Save();
            EndCapture();
            return;
        }
        base.OnPreviewKeyDown(e);
    }

    // ---------------------------------------------------------------- navigation + gallery

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (HomePage == null || GalleryPage == null || SettingsPage == null) return;
        HomePage.Visibility = NavHome.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        GalleryPage.Visibility = NavGallery.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        SettingsPage.Visibility = NavSettings.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        if (NavGallery.IsChecked == true) RefreshGallery();
    }

    private void RefreshGalleryIfVisible()
    {
        if (GalleryPage.Visibility == Visibility.Visible) RefreshGallery();
    }

    private void RefreshGallery()
    {
        int version = ++_galleryVersion;
        _media.Clear();
        string filter = (GallerySearch?.Text ?? "").Trim();
        long totalBytes = 0; int totalCount = 0;
        try
        {
            if (Directory.Exists(_s.OutputDir))
            {
                // Clips live in one folder per game; older ones may still sit at the top level.
                var root = new DirectoryInfo(_s.OutputDir);
                var files = root.EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 1, IgnoreInaccessible = true })
                    .Where(f => f.Extension.Equals(".mp4", StringComparison.OrdinalIgnoreCase) || f.Extension.Equals(".png", StringComparison.OrdinalIgnoreCase))
                    .Where(f => f.Length > 0).ToList();
                foreach (var f0 in files) { totalBytes += f0.Length; totalCount++; }
                files = files.Where(f => filter.Length == 0 || f.Name.Contains(filter, StringComparison.OrdinalIgnoreCase) || (f.Directory?.Name ?? "").Contains(filter, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(f => f.LastWriteTime).Take(80).ToList();
                foreach (var f in files)
                {
                    double mb = f.Length / 1048576.0;
                    string game = f.Directory != null && !f.Directory.FullName.TrimEnd('\\').Equals(root.FullName.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)
                        ? f.Directory.Name + "  ·  " : "";
                    _media.Add(new MediaItem
                    {
                        Path = f.FullName,
                        Name = f.Name,
                        IsVideo = f.Extension.Equals(".mp4", StringComparison.OrdinalIgnoreCase),
                        Info = $"{game}{f.LastWriteTime:yyyy-MM-dd HH:mm}  ·  {(mb >= 1024 ? $"{mb / 1024:0.0} GB" : $"{mb:0.0} MB")}",
                    });
                }
            }
        }
        catch (Exception ex) { Log.Write("Gallery: " + ex.Message); }
        double gb = totalBytes / 1073741824.0;
        StorageText.Text = string.Format(Loc.T("S_StorageSummary"), totalCount, gb >= 1 ? gb.ToString("0.0") + " GB" : (totalBytes / 1048576.0).ToString("0") + " MB");
        EmptyState.Visibility = _media.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        var items = _media.ToList();
        Task.Run(async () =>
        {
            foreach (var item in items)
            {
                if (version != _galleryVersion) return;
                var img = await LoadThumbAsync(item);
                if (img != null) _ = Dispatcher.BeginInvoke(() => item.Thumb = img);
            }
        });
    }

    private static async Task<ImageSource?> LoadThumbAsync(MediaItem item)
    {
        try
        {
            string? source = item.IsVideo ? await Thumbs.GetAsync(item.Path) : item.Path;
            if (source == null) return null;
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 456;
            bmp.UriSource = new Uri(source);
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch { return null; }
    }

    private const string SupportUrl = "https://creators.sa/nsun7779";

    private void Support_Click(object sender, RoutedEventArgs e) => OpenPath(SupportUrl);
    private void Report_Click(object sender, RoutedEventArgs e) => Feedback.Show(this);

    private static void OpenPath(string path)
    {
        try { Process.Start(new ProcessStartInfo(path) { UseShellExecute = true }); } catch { }
    }

    private void Media_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is MediaItem m) OpenPath(m.Path);
    }

    private void MediaOpen_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is MediaItem m) OpenPath(m.Path);
    }

    private void MediaReveal_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is MediaItem m)
            try { Process.Start("explorer.exe", $"/select,\"{m.Path}\""); } catch { }
    }

    private void GallerySearch_Changed(object sender, TextChangedEventArgs e)
    {
        if (SearchHint != null) SearchHint.Visibility = GallerySearch.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (IsLoaded) RefreshGallery();
    }

    private void MediaCopy_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not MediaItem m) return;
        try
        {
            var list = new System.Collections.Specialized.StringCollection { m.Path };
            Clipboard.SetFileDropList(list);
            ToastWindow.Show("", Loc.T("S_ToastCopied"), m.Name, ToastWindow.Tone.Good);
        }
        catch (Exception ex) { Log.Write("Copy failed: " + ex.Message); }
    }

    private void MediaRename_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not MediaItem m) return;
        string ext = Path.GetExtension(m.Path);
        var name = AskName(Loc.T("S_RenameTitle"), Path.GetFileNameWithoutExtension(m.Path));
        if (name == null) return;
        foreach (var ch in Path.GetInvalidFileNameChars()) name = name.Replace(ch.ToString(), "");
        name = name.Trim().TrimEnd('.');
        if (name.Length == 0) return;
        string target = Path.Combine(Path.GetDirectoryName(m.Path)!, name + ext);
        if (File.Exists(target) && !target.Equals(m.Path, StringComparison.OrdinalIgnoreCase)) { ToastWindow.Show("", Loc.T("S_RenameExists"), null, ToastWindow.Tone.Record); return; }
        try { File.Move(m.Path, target); RefreshGallery(); }
        catch (Exception ex) { Log.Write("Rename failed: " + ex.Message); ToastWindow.Show("", Loc.T("S_Error"), null, ToastWindow.Tone.Record); }
    }

    /// <summary>A small themed box asking for one line of text; null when cancelled.</summary>
    private string? AskName(string title, string initial)
    {
        var box = new TextBox { Text = initial, Style = (Style)FindResource("Input"), Margin = new Thickness(0, 0, 0, 14), MinWidth = 320 };
        string? result = null;
        var ok = new Button { Content = Loc.T("S_RenameOk"), Style = (Style)FindResource("BaseButton"), Padding = new Thickness(20, 8, 20, 8), IsDefault = true };
        var cancel = new Button { Content = Loc.T("S_SetupCancel"), Style = (Style)FindResource("BaseButton"), Padding = new Thickness(20, 8, 20, 8), IsCancel = true, Margin = new Thickness(8, 0, 0, 0) };
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        row.Children.Add(ok); row.Children.Add(cancel);
        var panel = new StackPanel { Margin = new Thickness(22) };
        panel.Children.Add(new TextBlock { Text = title, FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 12), Foreground = (Brush)FindResource("TextBrush") });
        panel.Children.Add(box); panel.Children.Add(row);
        var win = new Window
        {
            Owner = this, WindowStartupLocation = WindowStartupLocation.CenterOwner, SizeToContent = SizeToContent.WidthAndHeight, ResizeMode = ResizeMode.NoResize,
            WindowStyle = WindowStyle.ToolWindow, Background = (Brush)FindResource("BgBrush"), Title = title, FlowDirection = FlowDirection,
            Content = panel, ShowInTaskbar = false,
        };
        ok.Click += (_, _) => { result = box.Text; win.DialogResult = true; };
        win.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
        win.ShowDialog();
        return result;
    }

    private void MediaDelete_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not MediaItem m) return;
        try
        {
            Microsoft.VisualBasic.FileIO.FileSystem.DeleteFile(m.Path,
                Microsoft.VisualBasic.FileIO.UIOption.OnlyErrorDialogs, Microsoft.VisualBasic.FileIO.RecycleOption.SendToRecycleBin);
            _media.Remove(m);
            EmptyState.Visibility = _media.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        catch (Exception ex) { Log.Write("Delete failed: " + ex.Message); }
    }

    private void OpenFolder_Click(object sender, RoutedEventArgs e)
    {
        try { Directory.CreateDirectory(_s.OutputDir); } catch { }
        OpenPath(_s.OutputDir);
    }

    /// <summary>Renders every page of the window to PNG files (used for docs and UI checks), then exits.</summary>
    public async Task SnapshotAsync(string dir)
    {
        Directory.CreateDirectory(dir);
        void Save(string name)
        {
            var dpi = VisualTreeHelper.GetDpi(this);
            var rtb = new RenderTargetBitmap((int)(RootBorder.ActualWidth * dpi.DpiScaleX), (int)(RootBorder.ActualHeight * dpi.DpiScaleY),
                dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
            rtb.Render(RootBorder);
            // Rendering a child visual skips the window's right-to-left mirror, so re-apply it.
            BitmapSource image = Loc.IsRtl ? new TransformedBitmap(rtb, new ScaleTransform(-1, 1)) : rtb;
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(image));
            using var fs = File.Create(Path.Combine(dir, name + ".png"));
            enc.Save(fs);
        }
        await Task.Delay(6000);
        var original = _s.Language;
        foreach (var lang in new[] { original, original == "ar" ? "en" : "ar" })
        {
            LangCombo.SelectedItem = ((List<Option>)LangCombo.ItemsSource).First(o => o.Value == lang);
            NavHome.IsChecked = true;
            await Task.Delay(700);
            Save("home-" + lang);
            NavGallery.IsChecked = true;
            await Task.Delay(3000);
            Save("gallery-" + lang);
            NavSettings.IsChecked = true;
            await Task.Delay(500);
            var mode = _s.SettingsMode;
            foreach (var m in new[] { "Simple", "Advanced" })
            {
                _s.SettingsMode = m;
                SyncVideoUi();
                SettingsPage.ScrollToHome();
                await Task.Delay(400);
                Save($"settings-{m.ToLowerInvariant()}-{lang}");
                SettingsPage.ScrollToEnd();
                await Task.Delay(400);
                Save($"settings-{m.ToLowerInvariant()}-end-{lang}");
            }
            _s.SettingsMode = mode;
            SyncVideoUi();
        }
        foreach (var th in Themes.All)
        {
            Themes.Apply(th.Id);
            NavHome.IsChecked = true; await Task.Delay(500); Save("theme-" + th.Id + "-home");
            NavGallery.IsChecked = true; await Task.Delay(1200); Save("theme-" + th.Id + "-gallery");
            NavSettings.IsChecked = true; await Task.Delay(500); SettingsPage.ScrollToEnd(); await Task.Delay(300); Save("theme-" + th.Id + "-settings");
        }
        Themes.Apply(_s.Theme);
        _s.Language = original;
        _exiting = true;
        Cleanup();
    }

    // ---------------------------------------------------------------- window chrome + lifetime

    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void Maximize_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void Close_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_exiting && _s.MinimizeToTray)
        {
            e.Cancel = true;
            Hide();
            if (!_trayHintShown)
            {
                _trayHintShown = true;
                ToastWindow.Show("", Loc.T("S_ToastTray"));
            }
            return;
        }
        if (!_exiting && _engine.IsRecording)
        {
            e.Cancel = true;
            ExitApp();
            return;
        }
        base.OnClosing(e);
        if (!_exiting) Cleanup();
    }

    private bool _savingBeforeExit;

    private async void ExitApp()
    {
        if (_exiting || _savingBeforeExit) return;
        if (_engine.IsRecording)
        {
            // Quitting must not throw away the recording in progress.
            _savingBeforeExit = true;
            Hide();
            ToastWindow.Show("", Loc.T("S_ToastRecSaving"));
            try { await _engine.StopRecordingAsync(); }
            catch (Exception ex) { Log.Write("Saving the recording on exit failed: " + ex.Message); }
        }
        Cleanup();
        Close();
    }

    private void Cleanup()
    {
        _exiting = true;
        _uiTimer.Stop();
        _s.Save();
        if (_tray != null) { _tray.Visible = false; _tray.Dispose(); _tray = null; }
        _hotkeys.Dispose();
        _engine.Dispose();
        Application.Current.Shutdown();
    }
}
