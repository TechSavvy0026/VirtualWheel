namespace VirtualWheelClient;

/// <summary>
/// Identity and report constants shared with driver/common.h.
/// Keep these values in sync with the driver.
/// </summary>
internal static class WheelProtocol
{
    // Real Logitech G920 IDs presented by the virtual device.
    public const int VendorId = 0x046D;
    public const int ProductId = 0xC262;
    public const int VersionNumber = 0x9601;

    /// <summary>G920 joystick input report ID (10-byte report including this ID).</summary>
    public const byte ReportId = 0x01;

    /// <summary>Length of the G920 joystick input report (Report ID + 9-byte payload).</summary>
    public const int InputReportLength = 10;

    /// <summary>Length of the 9-byte joystick state payload (without Report ID).</summary>
    public const int StatePayloadLength = 9;

    /// <summary>
    /// Vendor output report ID used by the client to push the wheel state.
    /// Report 0x11 is the 19-byte vendor report declared by the real G920
    /// descriptor; our control payload starts with a magic/version header.
    /// </summary>
    public const byte ControlReportId = 0x11;

    /// <summary>Length of the control output report including the Report ID (20).</summary>
    public const int ControlReportLength = 20;

    /// <summary>Client control header magic ("VWG9").</summary>
    public static ReadOnlySpan<byte> ControlMagic => new byte[] { 0x56, 0x57, 0x47, 0x39 };

    public const byte ControlVersion = 0x01;

    /// <summary>X axis value that means "straight ahead".</summary>
    public const ushort SteeringCentre = 32767;

    /// <summary>4-bit hat null value (0x0F). The virtual G920 hat is always null.</summary>
    public const byte HatNull = 0x0F;

    /// <summary>G920 vendor data bits in byte 9 of the input report (3 data + 5 pad).</summary>
    public const byte VendorFlags = 0x07;

    public const int ButtonCount = 19;
    public const uint ButtonMask = 0x0007FFFF; // 19 buttons (bits 0..18)

    // G920 DirectInput button bits (0-based):
    //   bit 4 = DI button 5 = right paddle / upshift (RB)
    //   bit 5 = DI button 6 = left paddle / downshift (LB)
    // G920 button names shown in ButtonBindingsForm (numbers unchanged):
    //   1 A, 2 B, 3 X, 4 Y, 5 RB/right paddle, 6 LB/left paddle, 7 Menu,
    //   8 View, 9 RSB, 10 LSB, 11 Xbox, 12 Reverse (shifter),
    //   13..18 Gear 1..6, 19 spare/alternate Reverse. The D-pad is the POV hat.
    public const int UpshiftButtonBit = 4;
    public const int DownshiftButtonBit = 5;

    // G920 button numbers as seen in joy.cpl / DirectInput (1-based).
    public const int UpshiftButtonNumber = UpshiftButtonBit + 1;     // 5
    public const int DownshiftButtonNumber = DownshiftButtonBit + 1; // 6

    public const int ChannelCount = 9;       // iBus channels CH1..CH9
    public const int MaxChannelIndex = 8;

    /// <summary>Default zero-based channel indices used for the firmware's shift paddles.</summary>
    public const int DownshiftChannelIndex = 7; // CH8 -> G920 button 6 (left paddle)
    public const int UpshiftChannelIndex = 8;   // CH9 -> G920 button 5 (right paddle)

    /// <summary>Default threshold: CH8/CH9 are 0 or 65535, upper half is pressed.</summary>
    public const int DefaultButtonThreshold = 0x8000;
}
