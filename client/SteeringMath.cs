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
    /// Maps the firmware's shift channels to G920 paddle button bits:
    /// CH8 (downshift) -> bit 5 = DI button 6 (left paddle / LB),
    /// CH9 (upshift)   -> bit 4 = DI button 5 (right paddle / RB).
    /// Other button bits stay 0.
    /// </summary>
    public static uint RawToButtons(ReadOnlySpan<ushort> channels)
    {
        uint buttons = 0;

        if (channels.Length > WheelProtocol.DownshiftChannelIndex &&
            channels[WheelProtocol.DownshiftChannelIndex] >= WheelProtocol.ButtonPressedThreshold)
        {
            buttons |= 1u << WheelProtocol.DownshiftButtonBit;
        }

        if (channels.Length > WheelProtocol.UpshiftChannelIndex &&
            channels[WheelProtocol.UpshiftChannelIndex] >= WheelProtocol.ButtonPressedThreshold)
        {
            buttons |= 1u << WheelProtocol.UpshiftButtonBit;
        }

        return buttons;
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
