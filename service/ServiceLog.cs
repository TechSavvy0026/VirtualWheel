namespace VirtualWheelService;

/// <summary>
/// Tiny file logger for the service. The service runs as LocalSystem, so the
/// log lives under ProgramData rather than in any one user's profile.
/// </summary>
internal static class ServiceLog
{
    private const long MaxBytes = 512 * 1024;
    private static readonly object Sync = new();

    public static string LogPath
    {
        get
        {
            string directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "VirtualWheel");
            return Path.Combine(directory, "service.log");
        }
    }

    public static void Write(string message)
    {
        try
        {
            lock (Sync)
            {
                string path = LogPath;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);

                try
                {
                    var info = new FileInfo(path);
                    if (info.Exists && info.Length > MaxBytes)
                    {
                        string oldPath = path + ".old";
                        File.Copy(path, oldPath, overwrite: true);
                        File.Delete(path);
                    }
                }
                catch
                {
                    // Rotating the log must never stop the service.
                }

                File.AppendAllText(
                    path,
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // Logging must never stop the service.
        }
    }
}
