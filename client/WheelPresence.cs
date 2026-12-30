using System.IO.Pipes;
using System.Text;

namespace VirtualWheelClient;

/// <summary>
/// Holds a session with the VirtualWheelPresence Windows service. While the
/// session is open the service keeps the virtual G920 enabled and visible to
/// games; when the session is released (or this process exits/crashes) the
/// service disables the device so games no longer detect it.
/// </summary>
internal sealed class WheelPresence : IDisposable
{
    public const string PipeName = "VirtualWheelPresence";
    public const string ServiceName = "VirtualWheelPresence";

    private const int ConnectTimeoutMs = 800;
    private const int CommandTimeoutMs = 10000;
    private const int ReleaseTimeoutMs = 3000;

    private NamedPipeClientStream? _pipe;
    private StreamReader? _reader;
    private StreamWriter? _writer;

    private WheelPresence(NamedPipeClientStream pipe, StreamReader reader, StreamWriter writer)
    {
        _pipe = pipe;
        _reader = reader;
        _writer = writer;
    }

    /// <summary>
    /// Opens the helper pipe and asks it to expose the virtual wheel. Returns
    /// false with serviceUnavailable=true when the helper is not installed or
    /// not running, and with serviceUnavailable=false for any other failure.
    /// </summary>
    public static bool TryAcquire(
        out WheelPresence? presence,
        out bool serviceUnavailable,
        out string error)
    {
        presence = null;
        serviceUnavailable = false;
        error = string.Empty;

        NamedPipeClientStream? pipe = null;
        StreamReader? reader = null;
        StreamWriter? writer = null;

        try
        {
            pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            try
            {
                pipe.Connect(ConnectTimeoutMs);
            }
            catch (Exception ex) when (ex is TimeoutException or IOException)
            {
                // If the helper is installed but just slow/stopped (for
                // example during sign-in startup or a service restart), keep
                // retrying instead of permanently falling back to an
                // always-visible wheel. Only fall back when the helper has
                // never been installed at all.
                if (IsServiceInstalled())
                {
                    serviceUnavailable = false;
                    error = "the Virtual Wheel visibility helper service is not running";
                }
                else
                {
                    serviceUnavailable = true;
                    error = "the Virtual Wheel visibility helper service is not installed";
                }

                return false;
            }

            reader = new StreamReader(pipe, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, 1024, leaveOpen: true);
            writer = new StreamWriter(pipe, new UTF8Encoding(false), 1024, leaveOpen: true)
            {
                AutoFlush = true,
                NewLine = "\n"
            };

            writer.WriteLine("ACQUIRE");
            string? response = ReadLineWithTimeout(reader, CommandTimeoutMs);
            if (response == null)
            {
                error = "the visibility helper closed the pipe before replying";
                return false;
            }

            response = response.Trim();
            if (!response.StartsWith("OK", StringComparison.OrdinalIgnoreCase))
            {
                error = "the visibility helper refused to show the wheel: " + response;
                return false;
            }

            presence = new WheelPresence(pipe, reader, writer);
            pipe = null;
            reader = null;
            writer = null;
            return true;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException or ObjectDisposedException)
        {
            error = ex.Message;
            return false;
        }
        finally
        {
            try { writer?.Dispose(); } catch { }
            try { reader?.Dispose(); } catch { }
            try { pipe?.Dispose(); } catch { }
        }
    }

    public void Dispose()
    {
        NamedPipeClientStream? pipe = _pipe;
        StreamReader? reader = _reader;
        StreamWriter? writer = _writer;
        _pipe = null;
        _reader = null;
        _writer = null;

        if (pipe == null)
        {
            return;
        }

        try
        {
            writer?.WriteLine("RELEASE");
            if (reader != null)
            {
                // The helper disables the PnP device before answering OK DISABLED.
                ReadLineWithTimeout(reader, ReleaseTimeoutMs);
            }
        }
        catch
        {
            // If the service is already gone, closing the pipe still lets the
            // service clean up if it is alive. Never block shutdown.
        }

        try { writer?.Dispose(); } catch { }
        try { reader?.Dispose(); } catch { }
        try { pipe.Dispose(); } catch { }
    }

    private static bool IsServiceInstalled()
    {
        try
        {
            using Microsoft.Win32.RegistryKey? key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(
                @"SYSTEM\CurrentControlSet\Services\" + ServiceName,
                writable: false);
            return key != null;
        }
        catch
        {
            return false;
        }
    }

    private static string? ReadLineWithTimeout(StreamReader reader, int timeoutMs)
    {
        Task<string?> task = reader.ReadLineAsync();
        try
        {
            return task.WaitAsync(TimeSpan.FromMilliseconds(timeoutMs)).GetAwaiter().GetResult();
        }
        catch (TimeoutException)
        {
            return null;
        }
    }
}
