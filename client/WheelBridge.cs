using System.Collections.Concurrent;
using System.IO.Ports;

namespace VirtualWheelClient;

/// <summary>Immutable view of the bridge state for the UI.</summary>
internal sealed record BridgeSnapshot(
    bool SerialDesired,
    bool SerialConnected,
    string SerialMessage,
    bool HidConnected,
    string HidMessage,
    long ValidFrames,
    long BadBytes,
    int RawSteering,
    int OutputSteering,
    int OutputThrottle,
    int OutputBrake,
    int OutputClutch,
    int OutputButtons,
    double FramesPerSecond,
    bool FailsafeActive,
    bool HidHidden);

/// <summary>
/// Background worker that owns the COM port and the virtual G920 HID handle.
///
///   COM6 iBus CH1  --(optional invert / failsafe)--> HID X       steering
///   COM6 iBus CH2  --> HID Y       accelerator (inverted 8-bit pedal)
///   COM6 iBus CH3  --> HID Z       brake       (inverted 8-bit pedal)
///   COM6 iBus CHx  --> HID Rz      clutch      (optional, disabled by default)
///   COM6 iBus CHx  --> any G920 button 1..19    (configurable ButtonBindings;
///                                                 default: CH8 -> button 6
///                                                 left paddle, CH9 -> button 5
///                                                 right paddle)
///
/// The real G920 has no Rx, Ry or Slider axes, so CH4-CH7 are not exposed as
/// extra joystick axes in this G920-compatible profile. CH4-CH7 can still be
/// selected as steering/throttle/brake/clutch/button sources in settings.json.
///
/// Keyboard input is deliberately untouched: games keep reading their own
/// keyboard bindings for any action that is not mapped here.
/// </summary>
internal sealed class WheelBridge : IDisposable
{
    private const int LoopSleepMs = 5;
    private const int HidWriteIntervalMs = 10;
    private const int RetryIntervalMs = 1000;

    private readonly ConcurrentQueue<string> _log = new();
    private readonly object _snapshotLock = new();
    private readonly IbusReader _reader = new();
    private readonly byte[] _serialBuffer = new byte[1024];
    private readonly byte[] _report = new byte[WheelReport.Length];
    private readonly Thread _thread;

    private volatile bool _stop;
    private volatile bool _desiredSerial;
    private volatile bool _invert;
    private volatile int _channel;
    private volatile int _throttleChannel;
    private volatile int _brakeChannel;
    private volatile int _clutchChannel;
    private volatile bool _invertThrottle;
    private volatile bool _invertBrake;
    private volatile bool _invertClutch;
    private volatile int _failsafeMs;
    private volatile int _baudRate;
    private volatile string _portName;
    private volatile ButtonBinding[] _buttonBindings;

    // Owned exclusively by the worker thread while it runs.
    private SerialPort? _port;
    private HidWheelDevice? _hid;
    private WheelPresence? _presence;

    private BridgeSnapshot _snapshot;

    public WheelBridge(AppSettings settings)
    {
        _invert = settings.InvertSteering;
        _channel = settings.SteeringChannel;
        _throttleChannel = settings.ThrottleChannel;
        _brakeChannel = settings.BrakeChannel;
        _clutchChannel = settings.ClutchChannel;
        _invertThrottle = settings.InvertThrottle;
        _invertBrake = settings.InvertBrake;
        _invertClutch = settings.InvertClutch;
        _failsafeMs = settings.FailsafeMs;
        _baudRate = settings.BaudRate;
        _portName = settings.ComPort;
        _buttonBindings = ButtonBinding.NormalizeList(settings.ButtonBindings).ToArray();

        _snapshot = new BridgeSnapshot(
            SerialDesired: false,
            SerialConnected: false,
            SerialMessage: "Disconnected",
            HidConnected: false,
            HidMessage: "Hidden - virtual wheel not detected by games",
            ValidFrames: 0,
            BadBytes: 0,
            RawSteering: WheelProtocol.SteeringCentre,
            OutputSteering: WheelProtocol.SteeringCentre,
            OutputThrottle: 0,
            OutputBrake: 0,
            OutputClutch: 0,
            OutputButtons: 0,
            FramesPerSecond: 0,
            FailsafeActive: false,
            HidHidden: true);

        _thread = new Thread(WorkerLoop)
        {
            IsBackground = true,
            Name = "VirtualWheel bridge"
        };
    }

    /// <summary>Steering channel selected in settings (0-based).</summary>
    public int Channel => _channel;

    /// <summary>Meters shown in the window (0-based channel indices).</summary>
    public int ThrottleChannel => _throttleChannel;
    public int BrakeChannel => _brakeChannel;
    public int ClutchChannel => _clutchChannel;

    public void Start()
    {
        _thread.Start();
    }

    public void SetSerialDesired(bool desired)
    {
        if (_desiredSerial == desired)
        {
            return;
        }

        _desiredSerial = desired;
        Log(desired ? $"Connect requested on {_portName}" : "Disconnect requested");
    }

    public void SetPort(string portName)
    {
        string trimmed = portName.Trim();
        if (trimmed.Length == 0)
        {
            return;
        }

        _portName = trimmed;
    }

    public void SetInvert(bool invert)
    {
        _invert = invert;
    }

    public void SetChannel(int channel)
    {
        _channel = Math.Clamp(channel, 0, WheelProtocol.MaxChannelIndex);
    }

    public void SetThrottleChannel(int channel)
    {
        _throttleChannel = Math.Clamp(channel, 0, WheelProtocol.MaxChannelIndex);
    }

    public void SetBrakeChannel(int channel)
    {
        _brakeChannel = Math.Clamp(channel, 0, WheelProtocol.MaxChannelIndex);
    }

    public void SetClutchChannel(int channel)
    {
        _clutchChannel = channel < 0 ? -1 : Math.Clamp(channel, 0, WheelProtocol.MaxChannelIndex);
    }

    public void SetInvertThrottle(bool invert)
    {
        _invertThrottle = invert;
    }

    public void SetInvertBrake(bool invert)
    {
        _invertBrake = invert;
    }

    public void SetInvertClutch(bool invert)
    {
        _invertClutch = invert;
    }

    public void SetFailsafeMs(int failsafeMs)
    {
        _failsafeMs = Math.Clamp(failsafeMs, 100, 10000);
    }

    /// <summary>
    /// Replaces the G920 button bindings at runtime. The worker reads a fresh
    /// immutable snapshot on its next loop iteration, so the change applies to
    /// the next serial frame without reconnecting.
    /// </summary>
    public void SetButtonBindings(IEnumerable<ButtonBinding> bindings)
    {
        _buttonBindings = ButtonBinding.NormalizeList(bindings).ToArray();
    }

    public BridgeSnapshot GetSnapshot()
    {
        lock (_snapshotLock)
        {
            return _snapshot;
        }
    }

    public bool TryDequeueLog(out string line)
    {
        if (_log.TryDequeue(out string? message))
        {
            line = message;
            return true;
        }

        line = string.Empty;
        return false;
    }

    public void Dispose()
    {
        if (_stop)
        {
            return;
        }

        _stop = true;

        try
        {
            if (_thread.IsAlive)
            {
                _thread.Join(2000);
            }
        }
        catch (ThreadStateException)
        {
            // Never started.
        }
    }

    private void Log(string message)
    {
        _log.Enqueue($"{DateTime.Now:HH:mm:ss.fff}  {message}");
    }

    private void WorkerLoop()
    {
        long lastFrameTick = 0;
        long lastHidWriteTick = 0;
        long windowStart = Environment.TickCount64;
        long framesAtWindowStart = 0;
        long nextSerialOpenAttempt = 0;
        long nextHidOpenAttempt = 0;
        long nextPresenceAttempt = 0;
        long presenceAcquiredAt = 0;

        double fps = 0;
        bool everHadFrame = false;
        bool hadLiveStream = false;
        int rawSteering = WheelProtocol.SteeringCentre;
        int outputSteering = WheelProtocol.SteeringCentre;
        int outputThrottle = 0;
        int outputBrake = 0;
        int outputClutch = 0;
        int outputButtons = 0;

        string serialMessage = "Disconnected";
        string hidMessage = "Hidden - virtual wheel not detected by games";
        string lastSerialOpenError = string.Empty;
        string lastHidOpenError = string.Empty;
        string lastPresenceError = string.Empty;
        bool presenceUnavailable = false;

        while (!_stop)
        {
            try
            {
                long now = Environment.TickCount64;
                bool framesThisIteration = false;
                int failsafeMs = _failsafeMs;
                ButtonBinding[] buttonBindings = _buttonBindings;

                // ------------------------------------------------------------
                // Serial connection management
                // ------------------------------------------------------------
                if (!_desiredSerial)
                {
                    if (_port != null)
                    {
                        CloseSerial(ref serialMessage, "Disconnected");
                        lastFrameTick = 0;
                        everHadFrame = false;
                    }

                    else if (serialMessage != "Disconnected")
                    {
                        serialMessage = "Disconnected";
                    }

                    // An intentional Disconnect (or app exit) must hide the
                    // wheel; only a new live Arduino stream makes it appear
                    // again.
                    hadLiveStream = false;
                }
                else if (_port == null && now >= nextSerialOpenAttempt)
                {
                    if (TryOpenSerial(out string openError))
                    {
                        serialMessage = $"Connected - {_portName} @ {_baudRate} baud (8N1, iBus)";
                        Log(serialMessage);
                        _reader.ResetBuffer();
                        lastFrameTick = 0;
                        everHadFrame = false;
                        lastSerialOpenError = string.Empty;
                    }
                    else
                    {
                        if (openError != lastSerialOpenError)
                        {
                            Log(openError);
                            lastSerialOpenError = openError;
                        }

                        serialMessage = "Waiting for " + _portName + " - " + openError;
                        nextSerialOpenAttempt = now + RetryIntervalMs;
                    }
                }

                // ------------------------------------------------------------
                // Read whatever the Arduino sent since the last pass
                // ------------------------------------------------------------
                if (_port != null)
                {
                    try
                    {
                        int available = _port.BytesToRead;
                        if (available > 0)
                        {
                            int read = _port.Read(_serialBuffer, 0, Math.Min(available, _serialBuffer.Length));
                            if (read > 0)
                            {
                                int parsed = _reader.Feed(_serialBuffer.AsSpan(0, read));
                                if (parsed > 0)
                                {
                                    framesThisIteration = true;
                                    lastFrameTick = now;
                                    everHadFrame = true;
                                    hadLiveStream = true;
                                }
                            }
                        }
                    }
                    catch (Exception ex) when (IsSerialError(ex))
                    {
                        Log("Serial error: " + ex.Message);
                        CloseSerial(ref serialMessage, "Serial error - waiting to reconnect");
                        lastFrameTick = 0;
                        nextSerialOpenAttempt = now + RetryIntervalMs;
                        lastSerialOpenError = string.Empty;
                    }
                }

                // ------------------------------------------------------------
                // Game visibility (virtual G920 presence)
                // ------------------------------------------------------------
                // Expose the wheel only after a real Arduino stream has been
                // seen in this connection session. Opening a COM port alone is
                // not enough (it could be another device, or the Arduino may
                // not be sending iBus frames). Once live frames have arrived,
                // keep the wheel exposed while connected is still desired,
                // even if frames go stale or the port errors: the neutral
                // failsafe holds the wheel centred instead of making it vanish.
                // Clicking Disconnect or closing the client resets the session
                // and hides the wheel from games.
                bool presenceDesired = _desiredSerial && hadLiveStream;

                if (presenceDesired)
                {
                    if (_presence == null && !presenceUnavailable && now >= nextPresenceAttempt)
                    {
                        if (WheelPresence.TryAcquire(out WheelPresence? acquiredPresence, out bool serviceUnavailable, out string presenceError))
                        {
                            _presence = acquiredPresence;
                            presenceAcquiredAt = now;
                            nextHidOpenAttempt = 0;
                            lastHidOpenError = string.Empty;
                            lastPresenceError = string.Empty;
                            Log("Virtual wheel exposed to games (G920 visible)");
                        }
                        else if (serviceUnavailable)
                        {
                            presenceUnavailable = true;
                            Log("Visibility helper unavailable (" + presenceError + "); falling back to an always-visible wheel. Run scripts\\install-service.ps1 to enable hide-on-disconnect.");
                        }
                        else
                        {
                            if (presenceError != lastPresenceError)
                            {
                                lastPresenceError = presenceError;
                                Log("Could not expose virtual wheel: " + presenceError);
                            }

                            nextPresenceAttempt = now + RetryIntervalMs;
                        }
                    }
                }
                else if (!presenceUnavailable)
                {
                    if (_hid != null)
                    {
                        _hid.Dispose();
                        _hid = null;
                    }

                    if (_presence != null)
                    {
                        _presence.Dispose();
                        _presence = null;
                        presenceAcquiredAt = 0;
                        Log("Virtual wheel hidden from games (not connected)");
                    }

                    nextPresenceAttempt = 0;
                    lastPresenceError = string.Empty;
                }

                bool exposureAllowed = _presence != null || presenceUnavailable;

                // ------------------------------------------------------------
                // Steering + failsafe
                // ------------------------------------------------------------
                bool freshFrame =
                    _port != null &&
                    lastFrameTick > 0 &&
                    !SteeringMath.IsStale(now, lastFrameTick, failsafeMs);

                // Only warn about the failsafe while the wheel is exposed.
                // After an intentional Disconnect the wheel is hidden.
                bool failsafeActive = !freshFrame && presenceDesired;

                if (freshFrame)
                {
                    ReadOnlySpan<ushort> channels = _reader.LastChannels;
                    rawSteering = channels[_channel];
                    outputSteering = SteeringMath.RawToAxis((ushort)rawSteering, _invert);
                    outputThrottle = SteeringMath.RawToAxis(channels[_throttleChannel], _invertThrottle);
                    outputBrake = SteeringMath.RawToAxis(channels[_brakeChannel], _invertBrake);
                    outputClutch = _clutchChannel >= 0
                        ? SteeringMath.RawToAxis(channels[_clutchChannel], _invertClutch)
                        : 0;
                    outputButtons = (int)SteeringMath.RawToButtons(channels, buttonBindings);
                }
                else
                {
                    // Failsafe / no data: every axis, pedal and button returns to neutral.
                    outputSteering = WheelProtocol.SteeringCentre;
                    outputThrottle = 0;
                    outputBrake = 0;
                    outputClutch = 0;
                    outputButtons = 0;
                    if (!everHadFrame)
                    {
                        rawSteering = WheelProtocol.SteeringCentre;
                    }
                }

                // ------------------------------------------------------------
                // HID connection management
                // ------------------------------------------------------------
                if (!exposureAllowed)
                {
                    hidMessage = presenceDesired
                        ? (lastPresenceError.Length > 0
                            ? "Not exposed - " + lastPresenceError
                            : "Exposing virtual wheel to games...")
                        : "Hidden - virtual wheel not detected by games";
                }
                else if (_hid == null && now >= nextHidOpenAttempt)
                {
                    if (HidWheelDevice.TryOpen(WheelProtocol.VendorId, WheelProtocol.ProductId, out HidWheelDevice? device, out string hidError))
                    {
                        _hid = device!;
                        string product = string.IsNullOrWhiteSpace(device!.ProductName)
                            ? "G920 Driving Force Racing Wheel for Xbox One"
                            : device.ProductName;

                        hidMessage = $"Connected - {product} (VID_{WheelProtocol.VendorId:X4}, PID_{WheelProtocol.ProductId:X4})" +
                            (_presence != null ? " - visible to games" : string.Empty);
                        Log("Virtual wheel found: " + hidMessage);
                        lastHidOpenError = string.Empty;
                        lastHidWriteTick = 0;
                    }
                    else
                    {
                        bool startupGrace = _presence != null && now - presenceAcquiredAt < 3000;
                        hidMessage = startupGrace
                            ? "Exposing virtual wheel to games..."
                            : "Not found - install the virtual wheel driver";

                        if (hidError != lastHidOpenError && !startupGrace)
                        {
                            Log(hidError);
                            lastHidOpenError = hidError;
                        }

                        nextHidOpenAttempt = now + (_presence != null && now - presenceAcquiredAt < 5000
                            ? 200
                            : RetryIntervalMs);
                    }
                }

                // ------------------------------------------------------------
                // Push the current state into the virtual wheel
                // ------------------------------------------------------------
                if (_hid != null &&
                    (framesThisIteration || lastHidWriteTick == 0 || now - lastHidWriteTick >= HidWriteIntervalMs))
                {
                    WheelReport.BuildControlReport(_report, new WheelState(
                        Steering: (ushort)outputSteering,
                        Throttle: (ushort)outputThrottle,
                        Brake: (ushort)outputBrake,
                        Clutch: (ushort)outputClutch,
                        Buttons: (uint)outputButtons));

                    try
                    {
                        _hid.Send(_report);
                        lastHidWriteTick = now;
                    }
                    catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                    {
                        Log("Virtual wheel write failed: " + ex.Message);
                        _hid.Dispose();
                        _hid = null;
                        hidMessage = "Connection lost - retrying";
                        nextHidOpenAttempt = now + RetryIntervalMs;
                        lastHidOpenError = string.Empty;

                        // Re-acquire the visibility session so a restarted or
                        // wedged helper re-enables the device cleanly.
                        if (_presence != null)
                        {
                            _presence.Dispose();
                            _presence = null;
                            presenceAcquiredAt = 0;
                            nextPresenceAttempt = 0;
                            Log("Game visibility session reset after HID write failure");
                        }
                    }
                }

                // ------------------------------------------------------------
                // Throughput measurement (1 second window)
                // ------------------------------------------------------------
                long windowMs = now - windowStart;
                if (windowMs >= 1000)
                {
                    long framesInWindow = _reader.ValidFrames - framesAtWindowStart;
                    fps = framesInWindow * 1000.0 / windowMs;
                    framesAtWindowStart = _reader.ValidFrames;
                    windowStart = now;
                }

                // ------------------------------------------------------------
                // Publish snapshot for the UI
                // ------------------------------------------------------------
                var snapshot = new BridgeSnapshot(
                    SerialDesired: _desiredSerial,
                    SerialConnected: _port != null,
                    SerialMessage: serialMessage,
                    HidConnected: _hid != null,
                    HidMessage: hidMessage,
                    ValidFrames: _reader.ValidFrames,
                    BadBytes: _reader.BadBytes,
                    RawSteering: rawSteering,
                    OutputSteering: outputSteering,
                    OutputThrottle: outputThrottle,
                    OutputBrake: outputBrake,
                    OutputClutch: outputClutch,
                    OutputButtons: outputButtons,
                    FramesPerSecond: fps,
                    FailsafeActive: failsafeActive,
                    HidHidden: _presence == null && !presenceUnavailable);

                lock (_snapshotLock)
                {
                    _snapshot = snapshot;
                }
            }
            catch (Exception ex)
            {
                // Never let an unexpected error kill the bridge thread.
                Log("Unexpected bridge error: " + ex.Message);
                CloseSerial(ref serialMessage, "Disconnected");
                lastFrameTick = 0;
                everHadFrame = false;
                if (!_desiredSerial)
                {
                    hadLiveStream = false;
                }

                if (_hid != null)
                {
                    _hid.Dispose();
                    _hid = null;
                }

                if (_presence != null)
                {
                    _presence.Dispose();
                    _presence = null;
                }

                presenceAcquiredAt = 0;
                hidMessage = presenceUnavailable
                    ? "Connection lost - retrying"
                    : "Hidden - virtual wheel not detected by games";
                nextSerialOpenAttempt = Environment.TickCount64 + RetryIntervalMs;
                nextHidOpenAttempt = Environment.TickCount64 + RetryIntervalMs;
                nextPresenceAttempt = Environment.TickCount64 + RetryIntervalMs;
                lastSerialOpenError = string.Empty;
                lastHidOpenError = string.Empty;
                lastPresenceError = string.Empty;
                Thread.Sleep(500);
            }

            Thread.Sleep(LoopSleepMs);
        }

        // Cleanup when the worker stops.
        if (_hid != null)
        {
            _hid.Dispose();
            _hid = null;
        }

        if (_presence != null)
        {
            _presence.Dispose();
            _presence = null;
        }

        if (_port != null)
        {
            try
            {
                _port.Close();
            }
            catch
            {
                // Ignore errors while shutting down.
            }

            try
            {
                _port.Dispose();
            }
            catch
            {
                // Ignore errors while shutting down.
            }

            _port = null;
        }
    }

    private bool TryOpenSerial(out string error)
    {
        error = string.Empty;
        string portName = _portName;

        if (string.IsNullOrWhiteSpace(portName))
        {
            error = "No COM port configured";
            return false;
        }

        SerialPort? port = null;

        try
        {
            port = new SerialPort(portName, _baudRate, Parity.None, 8, StopBits.One)
            {
                Handshake = Handshake.None,
                ReadTimeout = 100,
                WriteTimeout = 100,
                DtrEnable = false,
                RtsEnable = false
            };

            port.Open();
            port.DiscardInBuffer();
            _port = port;
            return true;
        }
        catch (Exception ex) when (IsSerialError(ex) || ex is ArgumentException)
        {
            try
            {
                port?.Dispose();
            }
            catch
            {
                // Ignore.
            }

            if (ex is UnauthorizedAccessException)
            {
                error = $"cannot open {portName} because it is in use - close vJoySerialFeeder (or any other program using the port) and retry";
            }
            else
            {
                error = $"cannot open {portName}: {ex.Message}";
            }

            return false;
        }
    }

    private void CloseSerial(ref string serialMessage, string message)
    {
        SerialPort? port = _port;
        if (port == null)
        {
            return;
        }

        _port = null;

        try
        {
            port.Close();
        }
        catch
        {
            // Ignore errors while closing a broken port.
        }

        try
        {
            port.Dispose();
        }
        catch
        {
            // Ignore.
        }

        serialMessage = message;
        Log(message);
    }

    private static bool IsSerialError(Exception ex)
    {
        return ex is IOException
            or InvalidOperationException
            or UnauthorizedAccessException
            or TimeoutException
            or System.ComponentModel.Win32Exception;
    }
}
