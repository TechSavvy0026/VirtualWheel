using System.Runtime.InteropServices;

namespace VirtualWheelClient;

/// <summary>
/// Per-user Windows sign-in startup entry. The client creates a shortcut in the
/// current user's Startup folder, so no elevation or machine-wide change is
/// needed. The shortcut passes --minimized so a normal sign-in goes straight to
/// the tray while the bridge keeps running.
/// </summary>
internal static class AutoStart
{
    public const string MinimizedArgument = "--minimized";

    private const string ShortcutFileName = "G920 Virtual Racing Wheel.lnk";

    public static string ShortcutPath =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Startup),
            ShortcutFileName);

    public static bool IsEnabled => File.Exists(ShortcutPath);

    public static bool TryEnable(out string error)
    {
        error = string.Empty;

        try
        {
            string shortcutPath = ShortcutPath;
            string? startupFolder = Path.GetDirectoryName(shortcutPath);
            if (string.IsNullOrEmpty(startupFolder) || !Directory.Exists(startupFolder))
            {
                error = "The Windows Startup folder was not found.";
                return false;
            }

            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath))
            {
                error = "The client executable path could not be determined.";
                return false;
            }

            Type? shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null)
            {
                error = "Windows Script Host (WScript.Shell) is not available.";
                return false;
            }

            object? shellObject = null;
            object? shortcutObject = null;
            try
            {
                shellObject = Activator.CreateInstance(shellType);
                if (shellObject == null)
                {
                    error = "Windows Script Host (WScript.Shell) could not be started.";
                    return false;
                }

                dynamic shell = shellObject;
                shortcutObject = shell.CreateShortcut(shortcutPath);
                dynamic shortcut = shortcutObject;
                shortcut.TargetPath = exePath;
                shortcut.Arguments = MinimizedArgument;
                shortcut.WorkingDirectory = AppContext.BaseDirectory;
                shortcut.Description = "G920 Virtual Racing Wheel";
                shortcut.WindowStyle = 7; // minimized; the client also handles --minimized itself
                shortcut.IconLocation = exePath + ",0";
                shortcut.Save();
            }
            finally
            {
                if (shortcutObject != null && Marshal.IsComObject(shortcutObject))
                {
                    Marshal.FinalReleaseComObject(shortcutObject);
                }

                if (shellObject != null && Marshal.IsComObject(shellObject))
                {
                    Marshal.FinalReleaseComObject(shellObject);
                }
            }

            if (!File.Exists(shortcutPath))
            {
                error = "Windows did not create the startup shortcut.";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            try
            {
                if (File.Exists(ShortcutPath))
                {
                    File.Delete(ShortcutPath);
                }
            }
            catch
            {
                // Best effort cleanup only.
            }

            return false;
        }
    }

    public static bool TryDisable(out string error)
    {
        error = string.Empty;

        try
        {
            string shortcutPath = ShortcutPath;
            if (File.Exists(shortcutPath))
            {
                File.Delete(shortcutPath);
            }

            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }
}
