using System.Text;
using System.Runtime.InteropServices;
using System.Diagnostics;
using Microsoft.Win32;

namespace Laqta.Core;

/// <summary>
/// Laqta installs itself: the same exe, shipped as "LaqtaSetup.exe", copies itself (and the FFmpeg it carries)
/// to the folder the user picks, adds Start-menu / desktop shortcuts, an entry in Windows "Installed apps"
/// and, if wanted, starts with Windows. Per-user folders need no admin rights; a folder such as Program Files
/// is written by a second, elevated copy of the setup (see <see cref="InstallElevatedAsync"/>).
/// </summary>
public static class Installer
{
    // Developer aid: LAQTA_INSTALL_ROOT puts the program, shortcuts and entry in a sandbox folder / test key.
    private static string? TestRoot
    {
        get { var v = Environment.GetEnvironmentVariable("LAQTA_INSTALL_ROOT"); return string.IsNullOrWhiteSpace(v) ? null : v; }
    }
    public static bool IsTestInstall => TestRoot != null;

    private static string UninstallKey => @"Software\Microsoft\Windows\CurrentVersion\Uninstall\Laqta" + (TestRoot != null ? "_Test" : "");

    public static string DefaultDir => Path.Combine(TestRoot ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "Laqta");

    /// <summary>Where Laqta is installed: the folder recorded in "Installed apps", or the default one.</summary>
    public static string InstallDir
    {
        get
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(UninstallKey);
                if (key?.GetValue("InstallLocation") is string dir && dir.Length > 3 && Path.IsPathFullyQualified(dir)) return dir;
            }
            catch { }
            return DefaultDir;
        }
    }
    public static string InstalledExe => Path.Combine(InstallDir, "Laqta.exe");
    private static string StartMenuLink => Path.Combine(TestRoot is { } r ? Path.Combine(r, "StartMenu") : Environment.GetFolderPath(Environment.SpecialFolder.Programs), "Laqta.lnk");
    private static string DesktopLink => Path.Combine(TestRoot is { } r ? Path.Combine(r, "Desktop") : Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Laqta.lnk");

    private static string? SelfPath => Environment.ProcessPath;

    public static bool SamePath(string? a, string? b) =>
        a != null && b != null && Path.GetFullPath(a).TrimEnd('\\').Equals(Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);

    public static bool IsRunningInstalledCopy => SamePath(SelfPath, InstalledExe);

    /// <summary>Run as the installer when started as "...Setup.exe" (or with --install) from outside the install folder.</summary>
    public static bool ShouldRunSetup(string[] args)
    {
        if (IsRunningInstalledCopy) return false;
        if (args.Contains("--install")) return true;
        var name = Path.GetFileNameWithoutExtension(SelfPath ?? "");
        return name.Contains("setup", StringComparison.OrdinalIgnoreCase) || name.Contains("install", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsInstalled => File.Exists(InstalledExe);

    /// <summary>Update without any window: reinstall over the current install, keep its shortcuts, start the new version.</summary>
    public static async Task<bool> SilentUpdateAsync()
    {
        try
        {
            var dir = IsInstalled ? InstallDir : DefaultDir;
            if (!CanWrite(dir)) return false;
            bool desktop = File.Exists(DesktopLink);
            bool autostart = AppSettings.Load().StartWithWindows;
            await InstallAsync(dir, desktop, autostart);
            LaunchInstalled();
            return true;
        }
        catch (Exception ex) { Log.Write("Silent update failed: " + ex); return false; }
    }

    /// <summary>
    /// The folder Laqta goes into when the user picks <paramref name="picked"/>: a "Laqta" folder inside it,
    /// unless the picked folder already is one. Laqta never installs straight into a drive root or a shared folder.
    /// </summary>
    public static string FolderFor(string picked)
    {
        var full = Path.GetFullPath(picked).TrimEnd('\\');
        return Path.GetFileName(full).Equals("Laqta", StringComparison.OrdinalIgnoreCase) ? full : Path.Combine(full + "\\", "Laqta");
    }

    /// <summary>True when this process can create files in <paramref name="dir"/> (or in the nearest folder that exists).</summary>
    public static bool CanWrite(string dir)
    {
        var probeDir = dir;
        while (!Directory.Exists(probeDir))
        {
            var parent = Path.GetDirectoryName(probeDir);
            if (string.IsNullOrEmpty(parent)) return false;
            probeDir = parent;
        }
        var probe = Path.Combine(probeDir, ".laqta-" + Guid.NewGuid().ToString("N") + ".tmp");
        try { File.WriteAllBytes(probe, []); File.Delete(probe); return true; }
        catch { return false; }
    }

    /// <summary>Copies the program and FFmpeg, makes the shortcuts, the "Installed apps" entry and the autostart entry.</summary>
    public static async Task InstallAsync(string dir, bool desktopShortcut, bool startWithWindows)
    {
        var self = SelfPath ?? throw new InvalidOperationException("Unknown program path");
        dir = Path.GetFullPath(dir);
        var oldDir = IsInstalled ? InstallDir : null;
        var exe = Path.Combine(dir, "Laqta.exe");
        CloseInstalledCopies();
        Directory.CreateDirectory(dir);

        if (!SamePath(self, exe))
        {
            // A copy that was just closed can hold the file for a moment.
            for (int i = 0; ; i++)
            {
                try { File.Copy(self, exe, true); break; }
                catch (IOException) when (i < 20) { await Task.Delay(250); }
            }
        }

        // FFmpeg goes next to Laqta.exe, where the app looks first (FfmpegLocator).
        var ffmpeg = Path.Combine(dir, "ffmpeg.exe");
        if (FfmpegInstaller.HasBundled && !await FfmpegInstaller.ExtractBundledAsync(ffmpeg))
            throw new IOException("FFmpeg could not be unpacked");

        WriteEntry(dir, exe);
        CreateShortcut(StartMenuLink, exe, dir);
        if (desktopShortcut) CreateShortcut(DesktopLink, exe, dir);
        else TryDelete(DesktopLink);
        Autostart.Apply(startWithWindows, exe);

        // Moved to another folder: remove what the old install left behind.
        if (oldDir != null && !SamePath(oldDir, dir)) RemoveProgramFiles(oldDir, waitForExit: false);
        Log.Write("Installed to " + dir);
    }

    private static void WriteEntry(string dir, string exe)
    {
        using var key = Registry.CurrentUser.CreateSubKey(UninstallKey);
        var version = typeof(Installer).Assembly.GetName().Version;
        long size = new FileInfo(exe).Length;
        var ffmpeg = Path.Combine(dir, "ffmpeg.exe");
        if (File.Exists(ffmpeg)) size += new FileInfo(ffmpeg).Length;
        key.SetValue("DisplayName", "Laqta");
        key.SetValue("DisplayVersion", version == null ? "1.0" : $"{version.Major}.{version.Minor}.{version.Build}");
        key.SetValue("Publisher", "Laqta");
        key.SetValue("DisplayIcon", exe);
        key.SetValue("InstallLocation", dir);
        key.SetValue("UninstallString", $"\"{exe}\" --uninstall");
        key.SetValue("NoModify", 1, RegistryValueKind.DWord);
        key.SetValue("NoRepair", 1, RegistryValueKind.DWord);
        key.SetValue("EstimatedSize", (int)(size / 1024), RegistryValueKind.DWord);
    }

    /// <summary>
    /// Installs into a folder this user cannot write (e.g. Program Files): Windows asks for admin rights and a second
    /// copy of the setup does the work. Returns null on success, otherwise why it failed ("cancelled" when the user said no).
    /// </summary>
    public static async Task<string?> InstallElevatedAsync(string dir, bool desktopShortcut, bool startWithWindows, string language)
    {
        var self = SelfPath ?? throw new InvalidOperationException("Unknown program path");
        var psi = new ProcessStartInfo(self) { UseShellExecute = true, Verb = "runas" };
        foreach (var a in new[] { "--install-elevated", dir, desktopShortcut ? "1" : "0", startWithWindows ? "1" : "0", language })
            psi.ArgumentList.Add(a);
        try
        {
            using var p = Process.Start(psi)!;
            await p.WaitForExitAsync();
            return p.ExitCode == 0 ? null : "exit code " + p.ExitCode;
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223) { return "cancelled"; }
    }

    /// <summary>Removes the program, shortcuts, entries and app data. Saved videos and screenshots are kept.</summary>
    public static void Uninstall()
    {
        var dir = InstallDir; // read before the entry that records it is deleted
        CloseInstalledCopies();
        TryDelete(StartMenuLink);
        TryDelete(DesktopLink);
        Autostart.Remove();
        try { Registry.CurrentUser.DeleteSubKeyTree(UninstallKey, false); } catch { }
        try { if (Directory.Exists(AppPaths.DataDir)) Directory.Delete(AppPaths.DataDir, true); } catch { }
        RemoveProgramFiles(dir, waitForExit: true);
    }

    /// <summary>
    /// Deletes only the files Laqta put in <paramref name="dir"/>, then the folder if it is left empty, so a folder
    /// the user also keeps other things in is never wiped. When this exe is one of them, the delete waits for it to exit.
    /// </summary>
    private static void RemoveProgramFiles(string dir, bool waitForExit)
    {
        var exe = Path.Combine(dir, "Laqta.exe");
        var ffmpeg = Path.Combine(dir, "ffmpeg.exe");
        if (!waitForExit && !SamePath(SelfPath, exe))
        {
            TryDelete(exe);
            TryDelete(ffmpeg);
            try { Directory.Delete(dir); } catch { }
            return;
        }
        // This exe is inside the folder, so a hidden helper deletes it a moment after this process has exited.
        Process.Start(new ProcessStartInfo("cmd.exe",
            $"/c ping 127.0.0.1 -n 3 > nul & del /f /q \"{exe}\" \"{ffmpeg}\" & rmdir \"{dir}\"")
        {
            CreateNoWindow = true, UseShellExecute = false, WindowStyle = ProcessWindowStyle.Hidden,
        });
    }

    public static void LaunchInstalled() =>
        Process.Start(new ProcessStartInfo(InstalledExe) { UseShellExecute = true, WorkingDirectory = InstallDir });

    /// <summary>Other running copies of Laqta (they lock the file and keep the capture busy).</summary>
    public static List<Process> RunningCopies()
    {
        var list = new List<Process>();
        var installed = InstalledExe;
        foreach (var p in Process.GetProcessesByName("Laqta"))
        {
            if (p.Id == Environment.ProcessId) { p.Dispose(); continue; }
            string? path = null;
            try { path = p.MainModule?.FileName; } catch { }
            if (SamePath(path, installed)) list.Add(p); else p.Dispose();
        }
        return list;
    }

    private static void CloseInstalledCopies()
    {
        foreach (var p in RunningCopies())
        {
            try { p.Kill(true); p.WaitForExit(5000); } catch { }
            p.Dispose();
        }
    }

    // WScript.Shell cannot save to a path with Arabic letters (e.g. a desktop folder named in Arabic), so the shell's own Unicode interface is used.
    private static void CreateShortcut(string link, string exe, string dir)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        var shell = (IShellLinkW)new ShellLinkCom();
        try
        {
            shell.SetPath(exe);
            shell.SetWorkingDirectory(dir);
            shell.SetIconLocation(exe, 0);
            shell.SetDescription("Laqta");
            ((System.Runtime.InteropServices.ComTypes.IPersistFile)shell).Save(link, true);
        }
        finally { Marshal.FinalReleaseComObject(shell); }
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLinkCom { }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int max, IntPtr data, uint flags);
        void GetIDList(out IntPtr list);
        void SetIDList(IntPtr list);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder name, int max);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder dir, int max);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string dir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder args, int max);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string args);
        void GetHotkey(out short key);
        void SetHotkey(short key);
        void GetShowCmd(out int show);
        void SetShowCmd(int show);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder icon, int max, out int index);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string icon, int index);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);
        void Resolve(IntPtr window, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string file);
    }

    private static void TryDelete(string file)
    {
        try { if (File.Exists(file)) File.Delete(file); } catch { }
    }
}
