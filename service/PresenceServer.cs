using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;

namespace VirtualWheelService;

/// <summary>
/// Named-pipe server that owns the virtual wheel's PnP presence.
///
/// The client opens \\.\pipe\VirtualWheelPresence and sends ACQUIRE while it
/// has a live Arduino serial stream. The service enables the root VirtualWheel
/// device and keeps the pipe open; when the client sends RELEASE, closes the
/// pipe, crashes or exits, the service disables the device again so games stop
/// detecting it. At service start the device is also disabled so a reboot does
/// not leave a ghost G920 behind before the client starts.
/// </summary>
internal static class PresenceServer
{
    public const string PipeName = "VirtualWheelPresence";

    public static async Task RunAsync(CancellationToken token)
    {
        ServiceLog.Write("Presence service starting");
        SetDeviceEnabled(false, "Startup");

        try
        {
            while (!token.IsCancellationRequested)
            {
                NamedPipeServerStream? pipe = null;
                try
                {
                    pipe = NamedPipeServerStreamAcl.Create(
                        PipeName,
                        PipeDirection.InOut,
                        maxNumberOfServerInstances: 1,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous,
                        inBufferSize: 4096,
                        outBufferSize: 4096,
                        pipeSecurity: CreatePipeSecurity());

                    await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
                    ServiceLog.Write("Client connected");
                    await HandleClientAsync(pipe, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    ServiceLog.Write("Pipe server error: " + ex);
                    try
                    {
                        await Task.Delay(500, token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
                finally
                {
                    pipe?.Dispose();
                }
            }
        }
        finally
        {
            // A stopped helper must not leave a visible ghost G920 behind.
            SetDeviceEnabled(false, "Service stopping");
        }

        ServiceLog.Write("Presence service stopped");
    }

    private static async Task HandleClientAsync(NamedPipeServerStream pipe, CancellationToken token)
    {
        using var reader = new StreamReader(pipe, new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false, 1024, leaveOpen: true);
        using var writer = new StreamWriter(pipe, new UTF8Encoding(false), 1024, leaveOpen: true)
        {
            AutoFlush = true,
            NewLine = "\n"
        };

        bool acquired = false;
        try
        {
            string? line = await reader.ReadLineAsync(token).ConfigureAwait(false);
            if (line == null)
            {
                return;
            }

            string command = line.Trim().ToUpperInvariant();
            if (command != "ACQUIRE")
            {
                ServiceLog.Write($"Unexpected first command: {command}");
                await writer.WriteLineAsync("ERR expected ACQUIRE").ConfigureAwait(false);
                return;
            }

            if (!WheelDeviceControl.SetEnabled(true, out string enableError))
            {
                ServiceLog.Write("ACQUIRE: " + enableError);
                await writer.WriteLineAsync("ERR " + enableError).ConfigureAwait(false);
                return;
            }

            acquired = true;
            ServiceLog.Write("ACQUIRE: virtual wheel enabled and visible to games");
            await writer.WriteLineAsync("OK ENABLED").ConfigureAwait(false);

            while (!token.IsCancellationRequested)
            {
                string? next = await reader.ReadLineAsync(token).ConfigureAwait(false);
                if (next == null)
                {
                    ServiceLog.Write("Client closed the pipe without RELEASE");
                    break;
                }

                string cmd = next.Trim().ToUpperInvariant();
                if (cmd == "RELEASE")
                {
                    bool ok = WheelDeviceControl.SetEnabled(false, out string disableError);
                    acquired = !ok;
                    if (ok)
                    {
                        ServiceLog.Write("RELEASE: virtual wheel disabled and hidden from games");
                        await writer.WriteLineAsync("OK DISABLED").ConfigureAwait(false);
                    }
                    else
                    {
                        ServiceLog.Write("RELEASE: " + disableError);
                        await writer.WriteLineAsync("ERR " + disableError).ConfigureAwait(false);
                    }

                    break;
                }

                if (cmd == "PING")
                {
                    await writer.WriteLineAsync("PONG").ConfigureAwait(false);
                }
                else if (cmd == "STATUS")
                {
                    await writer.WriteLineAsync(acquired ? "OK ENABLED" : "OK DISABLED").ConfigureAwait(false);
                }
                else
                {
                    await writer.WriteLineAsync("ERR unknown command").ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Service is stopping; the finally block removes the wheel.
        }
        catch (IOException ex)
        {
            ServiceLog.Write("Client pipe error: " + ex.Message);
        }
        catch (Exception ex)
        {
            ServiceLog.Write("Client handler error: " + ex);
        }
        finally
        {
            if (acquired)
            {
                SetDeviceEnabled(false, "Client disconnected");
            }
        }
    }

    private static void SetDeviceEnabled(bool enable, string reason)
    {
        try
        {
            if (WheelDeviceControl.SetEnabled(enable, out string error))
            {
                ServiceLog.Write($"{reason}: device {(enable ? "enabled" : "disabled")}");
            }
            else
            {
                ServiceLog.Write($"{reason}: {error}");
            }
        }
        catch (Exception ex)
        {
            ServiceLog.Write($"{reason}: {ex.Message}");
        }
    }

    private static PipeSecurity CreatePipeSecurity()
    {
        var security = new PipeSecurity();
        var localSystem = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
        var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
        var authenticatedUsers = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);

        security.AddAccessRule(new PipeAccessRule(localSystem, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(administrators, PipeAccessRights.FullControl, AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(authenticatedUsers, PipeAccessRights.ReadWrite, AccessControlType.Allow));
        return security;
    }
}
