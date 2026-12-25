using System.Buffers.Binary;

namespace VirtualWheelClient;

/// <summary>
/// Logical G920 wheel state. Steering is 16-bit; pedals are 16-bit logical
/// press amounts (0 = released, 65535 = fully pressed) that are quantized and
/// inverted to the G920's 8-bit pedal bytes when packed. Buttons is the
/// 19-bit G920 button mask (bit 0 = DI button 1).
/// </summary>
internal readonly record struct WheelState(
    ushort Steering,
    ushort Throttle,
    ushort Brake,
    ushort Clutch,
    uint Buttons = 0,
    byte Hat = WheelProtocol.HatNull)
{
    /// <summary>Safe neutral state: centred steering, pedals released, no buttons.</summary>
    public static WheelState Neutral => new(
        WheelProtocol.SteeringCentre,
        0,
        0,
        0,
        0,
        WheelProtocol.HatNull);
}

/// <summary>
/// Builds the G920 report payloads. All byte layouts mirror driver/common.h
/// and the real G920 HID report descriptor.
/// </summary>
internal static class WheelReport
{
    /// <summary>Length of the control output report (Report ID + magic header + state + padding).</summary>
    public const int Length = WheelProtocol.ControlReportLength;

    /// <summary>
    /// Packs the 9-byte G920 joystick state payload (input report bytes 1..9):
    ///   0..2  packed hat (bits 0..3) + 19 buttons (bits 4..22), little-endian
    ///   3..4  X steering, 16-bit little-endian
    ///   5     Y accelerator, inverted 8-bit (0xFF released, 0x00 pressed)
    ///   6     Z brake, inverted 8-bit
    ///   7     Rz clutch, inverted 8-bit
    ///   8     vendor bits = 0x07
    /// </summary>
    public static void BuildStatePayload(Span<byte> payload, WheelState state)
    {
        if (payload.Length < WheelProtocol.StatePayloadLength)
        {
            throw new ArgumentException(
                $"State payload buffer must be at least {WheelProtocol.StatePayloadLength} bytes.",
                nameof(payload));
        }

        Span<byte> p = payload[..WheelProtocol.StatePayloadLength];
        p.Clear();

        byte hat = (byte)(state.Hat & 0x0F);
        uint buttons = state.Buttons & WheelProtocol.ButtonMask;
        uint packed = (uint)hat | (buttons << 4);
        p[0] = (byte)(packed & 0xFF);
        p[1] = (byte)((packed >> 8) & 0xFF);
        p[2] = (byte)((packed >> 16) & 0xFF);

        BinaryPrimitives.WriteUInt16LittleEndian(p[3..], state.Steering);
        p[5] = SteeringMath.AxisToG920Pedal(state.Throttle);
        p[6] = SteeringMath.AxisToG920Pedal(state.Brake);
        p[7] = SteeringMath.AxisToG920Pedal(state.Clutch);
        p[8] = WheelProtocol.VendorFlags;
    }

    /// <summary>Builds the 10-byte HID input report for the given state (Report ID 0x01 + payload).</summary>
    public static byte[] BuildInputReport(WheelState state)
    {
        var report = new byte[WheelProtocol.InputReportLength];
        report[0] = WheelProtocol.ReportId;
        BuildStatePayload(report.AsSpan(1), state);
        return report;
    }

    /// <summary>
    /// Builds the 20-byte control output report written to HID:
    ///   0       Report ID = 0x11 (vendor collection 0x11 output report)
    ///   1..4    Magic "VWG9"
    ///   5       Protocol version = 0x01
    ///   6..14   G920 state payload (9 bytes)
    ///   15..19  Reserved zero padding
    /// </summary>
    public static void BuildControlReport(Span<byte> report, WheelState state)
    {
        if (report.Length < Length)
        {
            throw new ArgumentException($"Report buffer must be at least {Length} bytes.", nameof(report));
        }

        Span<byte> r = report[..Length];
        r.Clear();
        r[0] = WheelProtocol.ControlReportId;
        WheelProtocol.ControlMagic.CopyTo(r[1..5]);
        r[5] = WheelProtocol.ControlVersion;
        BuildStatePayload(r[6..], state);
    }

    public static byte[] BuildControlReport(WheelState state)
    {
        var report = new byte[Length];
        BuildControlReport(report, state);
        return report;
    }
}
