namespace VirtualWheelClient;

/// <summary>
/// Maps one Logitech G920 button to one iBus channel.
///
/// Button is the G920 button number 1..19 (DirectInput reports it as button
/// 0..18, so DirectInput index = Button - 1). Channel is the zero-based iBus
/// channel 0..8 (CH1..CH9). The button is pressed when the channel value,
/// optionally inverted (active-low), reaches Threshold. Several buttons may
/// share the same channel; buttons without a binding stay released.
/// </summary>
internal sealed class ButtonBinding
{
    public int Button { get; set; } = 1;

    public int Channel { get; set; }

    /// <summary>Active-low input: treat 65535 as released and 0 as pressed.</summary>
    public bool Invert { get; set; }

    /// <summary>Pressed when the (possibly inverted) raw value is at least this.</summary>
    public int Threshold { get; set; } = WheelProtocol.DefaultButtonThreshold;

    /// <summary>
    /// Default wiring of the included firmware: CH8 (index 7) is the downshift
    /// trigger and presses G920 button 6 (left paddle); CH9 (index 8) is the
    /// upshift trigger and presses G920 button 5 (right paddle).
    /// </summary>
    public static List<ButtonBinding> CreateDefaults()
    {
        return new List<ButtonBinding>
        {
            new()
            {
                Button = WheelProtocol.UpshiftButtonNumber,
                Channel = WheelProtocol.UpshiftChannelIndex,
                Threshold = WheelProtocol.DefaultButtonThreshold
            },
            new()
            {
                Button = WheelProtocol.DownshiftButtonNumber,
                Channel = WheelProtocol.DownshiftChannelIndex,
                Threshold = WheelProtocol.DefaultButtonThreshold
            }
        };
    }

    /// <summary>
    /// Returns a clean, sorted copy of the supplied bindings: invalid button
    /// numbers and channel indices are dropped, duplicate buttons keep the
    /// first entry, and thresholds are clamped to 1..65535.
    /// </summary>
    public static List<ButtonBinding> NormalizeList(IEnumerable<ButtonBinding>? bindings)
    {
        var result = new List<ButtonBinding>();
        if (bindings == null)
        {
            return result;
        }

        var seen = new bool[WheelProtocol.ButtonCount + 1];
        foreach (ButtonBinding? binding in bindings)
        {
            if (binding == null)
            {
                continue;
            }

            int button = binding.Button;
            int channel = binding.Channel;
            if (button < 1 || button > WheelProtocol.ButtonCount)
            {
                continue;
            }

            if (channel < 0 || channel > WheelProtocol.MaxChannelIndex)
            {
                continue;
            }

            if (seen[button])
            {
                continue;
            }

            seen[button] = true;
            int threshold = Math.Clamp(binding.Threshold, 1, 65535);
            result.Add(new ButtonBinding
            {
                Button = button,
                Channel = channel,
                Invert = binding.Invert,
                Threshold = threshold
            });
        }

        result.Sort(static (a, b) => a.Button.CompareTo(b.Button));
        return result;
    }
}
