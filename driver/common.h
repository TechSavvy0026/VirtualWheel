/*++

Module Name:

    common.h

Abstract:

    Definitions shared between the VirtualWheel UMDF HID minidriver and
    the VirtualWheel client (and kept in sync with WheelProtocol.cs).

    Device identity
    ---------------
    The virtual device presents itself as a Logitech G920 Driving Force
    Racing Wheel for Xbox One (VID 046D, PID C262, bcdDevice 9601) using the
    real G920 HID report descriptor (168 bytes), so games with a built-in
    G920 profile recognize it without vendor drivers. No force feedback
    hardware or effect driver is provided.

    Windows sees one HID joystick collection with these reports:

        Input report  : 10 bytes (including Report ID 0x01)
            byte  0     Report ID          : 0x01
            byte  1..3  Hat + buttons      : packed little-endian 24 bits:
                                             bits 0..3   hat (0x0F = null)
                                             bits 4..22  buttons 1..19
                                             bit  23     constant padding 0
            byte  4..5  X (steering)       : 16-bit little-endian, 0..65535,
                                             32767 = centre
            byte  6     Y (accelerator)    : 8-bit inverted pedal,
                                             0xFF = released, 0x00 = pressed
            byte  7     Z (brake)          : 8-bit inverted pedal
            byte  8     Rz (clutch)        : 8-bit inverted pedal
            byte  9     Vendor bits        : 0x07 (3 data bits + 5 pad bits)

        A real G920 also declares vendor collections with Report IDs 0x11
        (19-byte input/output) and 0x12 (63-byte input/output). The exact
        real descriptor is kept. The client -> driver wheel state uses the
        vendor output report 0x11 (20 bytes including Report ID):

        Control output report : 20 bytes (including Report ID 0x11)
            byte  0     Report ID          : 0x11
            byte  1..4  Magic              : 'V' 'W' 'G' '9'
            byte  5     Version            : 0x01
            byte  6..14 Wheel state        : same 9 bytes as input bytes 1..9
            byte 15..19 Reserved           : 0x00

        Output reports addressed to 0x11 or 0x12 that do not carry the magic
        above are accepted and ignored (vendor traffic from games). Report
        0x12 (64 bytes including ID) is ignored and accepted.

    By default CH8 (downshift) maps to G920 button 6 (left paddle, DI bit 5)
    and CH9 (upshift) maps to G920 button 5 (right paddle, DI bit 4). The
    client can bind any of the 19 G920 buttons to any iBus channel in its
    settings; the driver simply carries the 19-bit button mask. The hat is
    always null.

    Keyboard controls are NOT part of this device. The game keeps reading
    its own keyboard bindings directly.

    NOTE: keep these values in sync with client/WheelProtocol.cs,
    client/WheelReport.cs and client/SteeringMath.cs.

--*/

#ifndef __VIRTUALWHEEL_COMMON_H__
#define __VIRTUALWHEEL_COMMON_H__

//
// Device identity (Logitech G920, real device IDs).
// Reported in HID_DEVICE_ATTRIBUTES, the INF and the HID strings.
//
#define WHEEL_VID            0x046D
#define WHEEL_PID            0xC262
#define WHEEL_VERSION        0x9601

//
// Strings reported to HID / DirectInput / joy.cpl.
// The DirectInput OEM name and OEMData are registered separately by
// scripts\install-driver.ps1 under:
//   HKLM\SYSTEM\CurrentControlSet\Control\MediaProperties\PrivateProperties\
//        Joystick\OEM\VID_046D&PID_C262
//
#define WHEEL_MANUFACTURER_STRING   L"Logitech"
#define WHEEL_PRODUCT_STRING        L"G920 Driving Force Racing Wheel for Xbox One"
#define WHEEL_SERIAL_STRING         L"VW-0001"
#define WHEEL_DEVICE_STRING         L"G920 Driving Force Racing Wheel for Xbox One"
#define WHEEL_DEVICE_STRING_INDEX   5

#define WHEEL_STEERING_CENTRE       32767
#define WHEEL_HAT_NULL              0x0F
#define WHEEL_VENDOR_FLAGS          0x07
#define WHEEL_PEDAL_RELEASED        0xFF
#define WHEEL_BUTTON_COUNT          19
#define WHEEL_BUTTON_MASK           0x0007FFFFUL

#define WHEEL_INPUT_REPORT_ID       0x01
#define WHEEL_OUTPUT_REPORT_ID      0x11
#define WHEEL_OUTPUT_LONG_ID        0x12
#define WHEEL_OUTPUT_PAYLOAD_SIZE   19
#define WHEEL_OUTPUT_LONG_PAYLOAD   63

#define WHEEL_CONTROL_VERSION       0x01
#define WHEEL_CONTROL_MAGIC_0       0x56  /* 'V' */
#define WHEEL_CONTROL_MAGIC_1       0x57  /* 'W' */
#define WHEEL_CONTROL_MAGIC_2       0x47  /* 'G' */
#define WHEEL_CONTROL_MAGIC_3       0x39  /* '9' */

#pragma pack(push, 1)

//
// Wire layout of the 9-byte G920 input report payload (bytes 1..9 after the
// Report ID byte). Also carried verbatim inside the client control report.
//
typedef struct _WHEEL_STATE {

    UCHAR   HatButtons[3];  // packed hat (low nibble) + 19 buttons, little-endian
    USHORT  Steering;       // X  0..65535, 32767 = straight ahead
    UCHAR   Throttle;       // Y  raw G920 pedal: 0xFF released, 0x00 pressed
    UCHAR   Brake;          // Z  raw G920 pedal
    UCHAR   Clutch;         // Rz raw G920 pedal
    UCHAR   Vendor;         // always WHEEL_VENDOR_FLAGS (0x07)

} WHEEL_STATE, *PWHEEL_STATE;

//
// Full G920 joystick input report (Report ID + 9-byte payload). This is what
// the minidriver hands to HIDClass for IOCTL_HID_READ_REPORT and
// IOCTL_HID_GET_INPUT_REPORT; the Report ID byte is part of the buffer.
//
typedef struct _WHEEL_INPUT_REPORT {

    UCHAR       ReportId;   // WHEEL_INPUT_REPORT_ID (0x01)
    WHEEL_STATE State;      // bytes 1..9

} WHEEL_INPUT_REPORT, *PWHEEL_INPUT_REPORT;

//
// Client -> driver wheel state, sent as vendor output report 0x11.
// Includes the leading Report ID byte because that is what the HID minidriver
// receives in HID_XFER_PACKET.reportBuffer.
//
typedef struct _WHEEL_CONTROL_REPORT {

    UCHAR       ReportId;           // WHEEL_OUTPUT_REPORT_ID (0x11)
    UCHAR       Magic[4];           // 'V' 'W' 'G' '9'
    UCHAR       Version;            // WHEEL_CONTROL_VERSION (0x01)
    WHEEL_STATE State;              // 9 bytes
    UCHAR       Reserved[5];        // zero padding to 19-byte output payload

} WHEEL_CONTROL_REPORT, *PWHEEL_CONTROL_REPORT;

#pragma pack(pop)

#define WHEEL_INPUT_REPORT_SIZE   ((USHORT)sizeof(WHEEL_INPUT_REPORT))
#define WHEEL_OUTPUT_REPORT_SIZE  ((USHORT)sizeof(WHEEL_CONTROL_REPORT))
#define WHEEL_OUTPUT_LONG_SIZE    ((USHORT)(1 + WHEEL_OUTPUT_LONG_PAYLOAD))

//
// Verify the binary layouts at compile time (classic C typedef trick;
// compile error if a size is wrong).
//
typedef char WheelStateSizeCheck[(sizeof(WHEEL_STATE) == 9) ? 1 : -1];
typedef char WheelInputReportSizeCheck[(sizeof(WHEEL_INPUT_REPORT) == 10) ? 1 : -1];
typedef char WheelControlReportSizeCheck[(sizeof(WHEEL_CONTROL_REPORT) == 20) ? 1 : -1];

#endif //__VIRTUALWHEEL_COMMON_H__
