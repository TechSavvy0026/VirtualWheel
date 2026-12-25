using System.Text;
using System.Windows.Forms;

namespace VirtualWheelClient;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        bool startMinimized = args.Any(arg =>
            string.Equals(arg, AutoStart.MinimizedArgument, StringComparison.OrdinalIgnoreCase));

        using var mutex = new Mutex(true, @"Local\VirtualWheelClient", out bool createdNew);
        if (!createdNew)
        {
            if (!startMinimized)
            {
                MessageBox.Show(
                    "The Virtual Wheel client is already running. Look for its icon in the notification area (system tray).",
                    "G920 Virtual Racing Wheel",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
            }

            return;
        }

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => ReportCrash(e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception exception)
            {
                ReportCrash(exception);
            }
        };

        try
        {
            Application.Run(new MainForm(startMinimized));
        }
        catch (Exception ex)
        {
            ReportCrash(ex);
        }
    }

    private static void ReportCrash(Exception exception)
    {
        try
        {
            string directory = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "VirtualWheel");
            Directory.CreateDirectory(directory);
            File.AppendAllText(
                Path.Combine(directory, "crash.log"),
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {exception}{Environment.NewLine}{Environment.NewLine}",
                Encoding.UTF8);
        }
        catch
        {
            // Reporting must never throw.
        }

        MessageBox.Show(
            "Virtual Wheel hit an unexpected error:\n\n" + exception.Message +
            "\n\nDetails were written to %LocalAppData%\\VirtualWheel\\crash.log.",
            "G920 Virtual Racing Wheel",
            MessageBoxButtons.OK,
            MessageBoxIcon.Error);
    }
}
