namespace VirtualWheelClient;

/// <summary>
/// Pure axis mapping helpers. Kept free of I/O so they can be unit-tested
/// without hardware.
/// </summary>
internal static class SteeringMath
{
    /// <summary>
    /// Maps a raw iBus channel value to a 16-bit logical axis. Inverting mirrors
    /// the value around 65535 (0xFFFF - raw). Steering defaults to inverted
    /// because the original vJoySerialFeeder profile had Invert=true on channel 0.
    /// </summary>
    public static ushort RawToAxis(ushort raw, bool invert)
    {
        return invert ? (ushort)(0xFFFF - raw) : raw;
    }

    /// <summary>Maps the raw iBus steering channel to the HID X axis.</summary>
    public static ushort RawToSteering(ushort raw, bool invert)
    {
        return RawToAxis(raw, invert);
    }

    /// <summary>
    /// Converts a 16-bit logical pedal value (0 = released, 65535 = pressed)
    /// to the G920's 8-bit inverted pedal byte (0xFF = released, 0x00 = pressed).
    /// </summary>
    public static byte AxisToG920Pedal(ushort axis)
    {
        int pressed = (((int)axis * 255) + 32767) / 65535;
        if (pressed < 0)
        {
            pressed = 0;
        }
        else if (pressed > 255)
        {
            pressed = 255;
        }

        return (byte)(255 - pressed);
    }

    /// <summary>
    /// Maps the supplied button bindings to the 19-bit G920 button mask
    /// (bit 0 = G920 button 1 = DirectInput button 0).
    ///
    /// Each binding selects an iBus channel, optionally treats it as active-low
    /// (Invert), and presses the button when the resulting value reaches its
    /// Threshold. Several buttons may share a channel. Buttons without a
    /// binding, and bindings with out-of-range values, stay released.
    /// </summary>
    public static uint RawToButtons(ReadOnlySpan<ushort> channels, IReadOnlyList<ButtonBinding> bindings)
    {
        uint buttons = 0;

        for (int i = 0; i < bindings.Count; i++)
        {
            ButtonBinding? binding = bindings[i];
            if (binding == null)
            {
                continue;
            }

            int bit = binding.Button - 1;
            int channelIndex = binding.Channel;
            if (bit < 0 || bit >= WheelProtocol.ButtonCount ||
                channelIndex < 0 || channelIndex >= channels.Length)
            {
                continue;
            }

            int value = binding.Invert ? 65535 - channels[channelIndex] : channels[channelIndex];
            if (value >= binding.Threshold)
            {
                buttons |= 1u << bit;
            }
        }

        return buttons & WheelProtocol.ButtonMask;
    }

    /// <summary>
    /// Default mapping used by the included firmware: CH8 (downshift) -> G920
    /// button 6 (left paddle), CH9 (upshift) -> G920 button 5 (right paddle),
    /// pressed when raw >= 32768.
    /// </summary>
    public static uint RawToButtons(ReadOnlySpan<ushort> channels)
    {
        return RawToButtons(channels, ButtonBinding.CreateDefaults());
    }

    /// <summary>
    /// True when no valid iBus frame has arrived yet, or the newest one is
    /// older than the failsafe window.
    /// </summary>
    public static bool IsStale(long nowMs, long lastFrameMs, int failsafeMs)
    {
        if (lastFrameMs <= 0)
        {
            return true;
        }

        return (nowMs - lastFrameMs) > failsafeMs;
    }
}
