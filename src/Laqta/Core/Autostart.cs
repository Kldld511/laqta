using Microsoft.Win32;

namespace Laqta.Core;

/// <summary>Starts Laqta in the tray when the user signs in to Windows, through the per-user Run key (no admin rights).</summary>
public static class Autostart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "Laqta";

    /// <summary>Test copies (LAQTA_DATA_DIR / LAQTA_INSTALL_ROOT) never touch the real Run key.</summary>
    private static bool Sandboxed => AppPaths.DataDirOverride != null || Installer.IsTestInstall;

    /// <summary>Adds or removes the Run entry. <paramref name="exe"/> defaults to the running program.</summary>
    public static void Apply(bool on, string? exe = null)
    {
        if (Sandboxed) return;
        exe ??= Environment.ProcessPath;
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (on && exe != null) key.SetValue(ValueName, $"\"{exe}\" --minimized");
            else key.DeleteValue(ValueName, false);
        }
        catch (Exception ex) { Log.Write("Autostart: " + ex.Message); }
    }

    public static void Remove()
    {
        if (Sandboxed) return;
        try { Registry.CurrentUser.OpenSubKey(RunKey, true)?.DeleteValue(ValueName, false); } catch { }
    }
}
