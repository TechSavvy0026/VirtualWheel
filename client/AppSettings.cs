using System.Text.Json;

namespace VirtualWheelClient;

/// <summary>
/// User settings stored in %LocalAppData%\VirtualWheel\settings.json.
/// Defaults mirror the Arduino firmware wiring: COM6 @ 115200, CH1 steering
/// (inverted), CH2 accelerator (Y), CH3 brake (Z), CH8/CH9 shift paddles
/// (G920 buttons 6/5), 500 ms failsafe. The G920 clutch (Rz) is disabled by
/// default (reported released); set ClutchChannel to 0..8 to use a spare iBus
/// channel (for example 3 = CH4). Any of the 19 G920 buttons can be bound to
/// any iBus channel through ButtonBindings (edited in the Buttons... dialog or
/// directly in settings.json).
/// </summary>
internal sealed class AppSettings
{
    public string ComPort { get; set; } = "COM6";
    public int BaudRate { get; set; } = 115200;

    /// <summary>Zero-based iBus channel index used for steering (0 = CH1).</summary>
    public int SteeringChannel { get; set; } = 0;

    /// <summary>Invert the steering axis X (matches the old vJoySerialFeeder profile).</summary>
    public bool InvertSteering { get; set; } = true;

    /// <summary>Zero-based iBus channel index for Y accelerator (1 = CH2).</summary>
    public int ThrottleChannel { get; set; } = 1;

    /// <summary>Zero-based iBus channel index for Z brake (2 = CH3).</summary>
    public int BrakeChannel { get; set; } = 2;

    /// <summary>Zero-based iBus channel index for Rz clutch, or -1 for disabled (released).</summary>
    public int ClutchChannel { get; set; } = -1;

    /// <summary>Invert the throttle/accelerator input before packing.</summary>
    public bool InvertThrottle { get; set; }

    /// <summary>Invert the brake input before packing.</summary>
    public bool InvertBrake { get; set; }

    /// <summary>Invert the clutch input before packing.</summary>
    public bool InvertClutch { get; set; }

    /// <summary>
    /// G920 button bindings: each entry maps one G920 button (1..19) to an iBus
    /// channel (0..8 = CH1..CH9) with an optional active-low inversion and
    /// threshold. Defaults: button 6 (left paddle/downshift) &lt;- CH8 (index 7)
    /// and button 5 (right paddle/upshift) &lt;- CH9 (index 8). Unbound buttons
    /// stay released; an explicit empty array disables all button mapping.
    /// </summary>
    public List<ButtonBinding> ButtonBindings { get; set; } = ButtonBinding.CreateDefaults();

    /// <summary>Send neutral (centre steering, pedals released, no buttons) when no valid iBus frame arrived for this long.</summary>
    public int FailsafeMs { get; set; } = 500;

    /// <summary>Open the configured COM port automatically at startup.</summary>
    public bool AutoConnect { get; set; } = true;

    /// <summary>Minimizing hides the window to the notification area.</summary>
    public bool MinimizeToTray { get; set; } = true;

    public static string FilePath =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "VirtualWheel",
            "settings.json");

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true
    };

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
            {
                string json = File.ReadAllText(FilePath);
                AppSettings? loaded = JsonSerializer.Deserialize<AppSettings>(json, ReadOptions);
                if (loaded != null)
                {
                    loaded.Normalize();
                    return loaded;
                }
            }
        }
        catch
        {
            // A broken settings file must never stop the bridge from starting;
            // fall back to defaults.
        }

        var defaults = new AppSettings();
        defaults.Normalize();
        return defaults;
    }

    public void Save()
    {
        string path = FilePath;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, JsonSerializer.Serialize(this, WriteOptions));
    }

    public void Normalize()
    {
        ComPort = string.IsNullOrWhiteSpace(ComPort) ? "COM6" : ComPort.Trim();
        if (BaudRate <= 0)
        {
            BaudRate = 115200;
        }

        SteeringChannel = Math.Clamp(SteeringChannel, 0, WheelProtocol.MaxChannelIndex);
        ThrottleChannel = Math.Clamp(ThrottleChannel, 0, WheelProtocol.MaxChannelIndex);
        BrakeChannel = Math.Clamp(BrakeChannel, 0, WheelProtocol.MaxChannelIndex);
        if (ClutchChannel < 0)
        {
            ClutchChannel = -1;
        }
        else
        {
            ClutchChannel = Math.Clamp(ClutchChannel, 0, WheelProtocol.MaxChannelIndex);
        }
        ButtonBindings = ButtonBinding.NormalizeList(ButtonBindings ?? ButtonBinding.CreateDefaults());
        FailsafeMs = Math.Clamp(FailsafeMs, 100, 10000);
    }
}
