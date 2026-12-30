using System.Runtime.InteropServices;

namespace VirtualWheelService;

/// <summary>
/// Minimal Windows service host (no NuGet dependencies): registers a service
/// main routine with the SCM and forwards stop/shutdown to a CancellationToken.
/// </summary>
internal static class ServiceHost
{
    private const uint SERVICE_WIN32_OWN_PROCESS = 0x00000010;
    private const uint SERVICE_START_PENDING = 0x00000002;
    private const uint SERVICE_STOP_PENDING = 0x00000003;
    private const uint SERVICE_RUNNING = 0x00000004;
    private const uint SERVICE_STOPPED = 0x00000001;
    private const uint SERVICE_ACCEPT_STOP = 0x00000001;
    private const uint SERVICE_ACCEPT_SHUTDOWN = 0x00000004;
    private const uint SERVICE_CONTROL_STOP = 0x00000001;
    private const uint SERVICE_CONTROL_INTERROGATE = 0x00000004;
    private const uint SERVICE_CONTROL_SHUTDOWN = 0x00000005;

    private delegate void ServiceMainDelegate(uint argc, IntPtr argv);
    private delegate uint ServiceCtrlHandlerExDelegate(uint control, uint eventType, IntPtr eventData, IntPtr context);

    private static ServiceMainDelegate? _serviceMain;
    private static ServiceCtrlHandlerExDelegate? _handler;
    private static IntPtr _statusHandle;
    private static CancellationTokenSource? _stopCts;
    private static uint _checkPoint;

    public static void Run()
    {
        _serviceMain = ServiceMain;
        _handler = ControlHandler;

        var table = new SERVICE_TABLE_ENTRY[]
        {
            new() { lpServiceName = "VirtualWheelPresence", lpServiceProc = _serviceMain },
            new() { lpServiceName = null, lpServiceProc = null }
        };

        if (!StartServiceCtrlDispatcher(table))
        {
            Environment.ExitCode = Marshal.GetLastWin32Error();
            ServiceLog.Write("StartServiceCtrlDispatcher failed: " + Environment.ExitCode);
        }
    }

    private static void ServiceMain(uint argc, IntPtr argv)
    {
        _statusHandle = RegisterServiceCtrlHandlerEx("VirtualWheelPresence", _handler!, IntPtr.Zero);
        if (_statusHandle == IntPtr.Zero)
        {
            return;
        }

        _checkPoint = 0;
        SetStatus(SERVICE_START_PENDING, 0, 5000);

        using var cts = new CancellationTokenSource();
        _stopCts = cts;
        SetStatus(SERVICE_RUNNING, SERVICE_ACCEPT_STOP | SERVICE_ACCEPT_SHUTDOWN, 0);

        try
        {
            PresenceServer.RunAsync(cts.Token).GetAwaiter().GetResult();
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
        catch (Exception ex)
        {
            ServiceLog.Write("Fatal service error: " + ex);
        }
        finally
        {
            _stopCts = null;
            SetStatus(SERVICE_STOPPED, 0, 0);
        }
    }

    private static uint ControlHandler(uint control, uint eventType, IntPtr eventData, IntPtr context)
    {
        switch (control)
        {
            case SERVICE_CONTROL_STOP:
            case SERVICE_CONTROL_SHUTDOWN:
                SetStatus(SERVICE_STOP_PENDING, 0, 10000);
                try
                {
                    _stopCts?.Cancel();
                }
                catch (ObjectDisposedException)
                {
                    // Service is already stopping.
                }

                return 0;

            case SERVICE_CONTROL_INTERROGATE:
                return 0;

            default:
                return 0;
        }
    }

    private static void SetStatus(uint state, uint acceptedControls, uint waitHint)
    {
        if (_statusHandle == IntPtr.Zero)
        {
            return;
        }

        var status = new SERVICE_STATUS
        {
            dwServiceType = SERVICE_WIN32_OWN_PROCESS,
            dwCurrentState = state,
            dwControlsAccepted = acceptedControls,
            dwWin32ExitCode = 0,
            dwServiceSpecificExitCode = 0,
            dwCheckPoint = (state == SERVICE_START_PENDING || state == SERVICE_STOP_PENDING) ? ++_checkPoint : 0,
            dwWaitHint = waitHint
        };

        SetServiceStatus(_statusHandle, ref status);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SERVICE_TABLE_ENTRY
    {
        public string? lpServiceName;
        public ServiceMainDelegate? lpServiceProc;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
    }

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool StartServiceCtrlDispatcher([In] SERVICE_TABLE_ENTRY[] serviceTable);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr RegisterServiceCtrlHandlerEx(
        string serviceName,
        ServiceCtrlHandlerExDelegate handler,
        IntPtr context);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetServiceStatus(IntPtr serviceStatusHandle, ref SERVICE_STATUS serviceStatus);
}
