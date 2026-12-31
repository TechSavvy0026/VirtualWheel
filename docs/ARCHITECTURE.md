# Architecture and protocol

This document describes how the VirtualWheel driver and client work together,
the exact G920 identity, report layouts and wire formats, and the reasoning
behind the main design choices.

## 1. Components

```
+----------------------------+   WriteFile(20-byte control report 0x11)    +---------------------------+
| VirtualWheelClient.exe     | -------------------------------------------> | VirtualWheel.dll          |
| (user mode, WinForms)      |   to Col02: vendor 0xFF43 / usage 0x0602      | UMDF 2 HID minidriver     |
|                            |                                              | host process: WUDFHost    |
|  IbusReader  <-- COM6      |                                              | device: root\VirtualWheel |
|  SteeringMath / failsafe   |                                              |                           |
|  WheelReport               |                                              |  168-byte G920 descriptor |
|  HidWheelDevice            |                                              |  InputReport (10 bytes)   |
|                            |                                              |  ManualQueue + 10 ms timer|
+----------------------------+                                              +-------------+-------------+
                                                                                          |
                                                                        HID children via mshidumdf /
                                                                        hidclass.sys (no USB stack):
                                                                          Col01 - joystick report 0x01
                                                                                  (10-byte input report)
                                                                          Col02 - vendor report 0x11
                                                                                  (20-byte in/out)
                                                                          Col03 - vendor report 0x12
                                                                                  (64-byte in/out)
                                                                                          v
                                                                        Games, DirectInput, joy.cpl
                                                                        (Col01 only; Col02/Col03 are
                                                                         vendor-defined HID devices)
```

- The **client** owns the COM port and is the only writer of wheel state.
- The **visibility helper service** (`VirtualWheelService.exe`, service name
  `VirtualWheelPresence`, LocalSystem) owns whether the root-enumerated
  `root\VirtualWheel` device is enabled or disabled. It exposes a named pipe
  `\\.\pipe\VirtualWheelPresence`: `ACQUIRE` enables the device, `RELEASE`
  disables it, and closing the pipe (client exit/crash) also disables it. While
  disabled the HID children disappear and DirectInput/games cannot enumerate
  the G920.
- The **driver** is a HID minidriver only: it does not know about COM ports,
  iBus or axis semantics. It stores the current 10-byte G920 input report and
  returns it for every joystick input report request. Client -> driver data
  arrives as vendor output report `0x11` on `Col02`, carrying a 9-byte G920
  state payload (the same 9 bytes as input report bytes 1..9) after a small
  magic/version header.
- **Failsafe** is therefore a client responsibility (the client sends the
  neutral state when serial data is missing), while the driver starts with a
  neutral `InputReport` so the device is safe before the client connects:
  Report ID `0x01`, hat `0x0F`, X `32767`, Y/Z/Rz `0xFF` (released), vendor
  flags `0x07`. As a complete 10-byte report this is
  `01 0F 00 00 FF 7F FF FF FF 07`.

## 2. Hardware serial protocol (unchanged firmware)

Source of truth: `firmware\sketch_steeringwheel_sep1a\sketch_steeringwheel_sep1a.ino`
(`sendIBUS()`, `loop()`). The client parses this exactly.

Serial settings: **115200 baud, 8 data bits, no parity, 1 stop bit, no
handshake**. The Arduino sends one frame per loop (~100 Hz, `delay(10)`).

22-byte frame:

| Byte(s) | Meaning |
| --- | --- |
| 0 | `0x16` - frame length (22) |
| 1 | `0x40` - iBus command |
| 2..3 | CH1 (index 0), 16-bit little-endian - **steering** -> HID X (16-bit) |
| 4..5 | CH2 (index 1) - accelerator FSR -> HID Y (8-bit inverted pedal) |
| 6..7 | CH3 (index 2) - brake FSR -> HID Z (8-bit inverted pedal) |
| 8..9 | CH4 (index 3) - joystick 1 X (not a separate G920 axis; optional source channel) |
| 10..11 | CH5 (index 4) - joystick 1 Y (not a separate G920 axis; optional source channel) |
| 12..13 | CH6 (index 5) - joystick 2 X (not a separate G920 axis; optional source channel) |
| 14..15 | CH7 (index 6) - joystick 2 Y (not a separate G920 axis; optional source channel) |
| 16..17 | CH8 (index 7) - downshift button, 0 or 65535 -> G920 button 6 (bit 5) |
| 18..19 | CH9 (index 8) - upshift button, 0 or 65535 -> G920 button 5 (bit 4) |
| 20..21 | checksum, little-endian: `(0xFFFF - sum(bytes[0..19])) & 0xFFFF` |

Firmware details that matter for the client:

- CH1 is the filtered integrated gyro angle mapped to 0..65535 with the
  centre around 32767/32768. The firmware's game-limits/modes and the steering
  reset button act before the frame is sent, so the client inherits them.
- At boot all channels are initialised to 32768; CH8/CH9 to 0.
- The frame has no escaping: the parser must resynchronise on `0x16 0x40` and
  validate the checksum.

### IbusReader behaviour (`client/IbusReader.cs`)

- Accumulates bytes in a small buffer.
- While the first two bytes are not `0x16 0x40`, discards bytes up to the next
  `0x16` and counts them as bad bytes.
- Once at least 22 bytes are buffered, validates the checksum.
  - Valid: stores all nine channels, increments `ValidFrames`, removes the
    frame.
  - Invalid: counts one bad byte, removes one byte and retries (resync).
- Handles arbitrary chunking (split reads), truncated frames, corrupt frames
  and back-to-back frames. Covered by `tests/ProtocolTests`.

### Axis and button mapping (`client/SteeringMath.cs`, `client/WheelReport.cs`)

Analog inputs first become logical 16-bit values:

```
axis = InvertAxis ? (65535 - raw) : raw
```

The G920 itself has only four axes in its report descriptor: X (16-bit),
Y, Z and Rz (8-bit inverted pedals). The real descriptor has no Rx, Ry,
Slider or extra axes, so CH4-CH7 are not bridged to extra controls; they can
still be chosen as the source for X, Y, Z or clutch in `settings.json`.

Defaults (from `AppSettings`):

| HID field | iBus channel | Setting | Invert setting | Default mapping |
| --- | --- | --- | --- | --- |
| X steering, 16-bit | CH1 (index 0) | `SteeringChannel` | `InvertSteering` (default `true`) | `65535 - raw`; firmware centre `32768 -> 32767` |
| Y accelerator, 8-bit pedal | CH2 (index 1) | `ThrottleChannel` | `InvertThrottle` (default `false`) | logical `raw`, then `AxisToG920Pedal` |
| Z brake, 8-bit pedal | CH3 (index 2) | `BrakeChannel` | `InvertBrake` (default `false`) | logical `raw`, then `AxisToG920Pedal` |
| Rz clutch, 8-bit pedal | disabled (`ClutchChannel = -1`) | `ClutchChannel` (0..8 or -1) | `InvertClutch` (default `false`) | logical `0` (released) when disabled; otherwise `raw`, then `AxisToG920Pedal` |
| Button 6 (DI bit 5, LB / left paddle), default | CH8 (index 7) | `ButtonBindings` entry | per-binding `Invert` (default `false`) | pressed when effective value `>= Threshold` (default 32768) |
| Button 5 (DI bit 4, RB / right paddle), default | CH9 (index 8) | `ButtonBindings` entry | per-binding `Invert` (default `false`) | pressed when effective value `>= Threshold` (default 32768) |
| Any other G920 button 1..19 (A, B, X, Y, RB, LB, Menu, View, RSB, LSB, Xbox, Reverse, Gear 1..6, spare 19) | unbound by default | `ButtonBindings` entry `{ Button, Channel, Invert, Threshold }` | per-binding `Invert` | `(not bound)` stays released; bound buttons use any channel 0..8 and default threshold 32768 |
| Hat | - | fixed | n/a | always `0x0F` (null) |

- The default `InvertSteering = true` mirrors the live vJoySerialFeeder profile
  (`Channel 0 -> Axis 0`, `Invert: true`, `Center: 32768`). The old feeder's
  deadband/expo/symmetric/min-max shaping is intentionally **not** reproduced;
  mapping is linear so behaviour is predictable.
- The FSR firmware maps 0 (released) to 0 and 1023 (fully pressed) to 65535,
  so the default non-inverted Y/Z logical values rest at 0 and rise with pedal
  travel. The G920 reports pedals inverted at the HID level, so
  `SteeringMath.AxisToG920Pedal` converts:
  - `pressed = ((axis * 255) + 32767) / 65535` (rounded to 8 bits, clamped
    0..255)
  - `byte = 255 - pressed`
  - logical `0` (released) -> `0xFF`; logical `65535` (fully pressed) -> `0x00`.
  - In DirectInput, the Y (accelerator), Rz (brake) and Slider (clutch) axis
    values therefore appear as normal 8-bit axis values rising when pressed.
- Clutch is disabled by default: logical value 0 -> raw pedal byte `0xFF`
  (released). To use a spare channel (for example CH4), set
  `"ClutchChannel": 3` in `settings.json` and restart.
- Any of the 19 G920 buttons can be mapped to any iBus channel by
  `ButtonBindings` (`client/ButtonBinding.cs`, `AppSettings.Normalize`):
  - `Button` 1..19 (G920/DirectInput 1-based numbering; bit index is
    `Button - 1`, DirectInput reports it 0-based as button `Button - 1`).
  - `Channel` 0..8 (CH1..CH9).
  - `Invert` = active-low: effective value is `65535 - raw`; otherwise `raw`.
  - `Threshold` 1..65535 (default 32768): pressed when
    `effective >= Threshold`.
  - Multiple entries may share a channel; each button has at most one
    binding (invalid buttons/channels are dropped, first duplicate per button
    wins, threshold is clamped, entries are sorted by button).
  - `ButtonBinding.CreateDefaults()` gives CH8 -> button 6 and CH9 -> button 5,
    both not inverted with threshold 32768. Missing `ButtonBindings` in an old
    settings file falls back to those defaults; `"ButtonBindings": []` leaves
    every button released.
  - `SteeringMath.RawToButtons(ReadOnlySpan<ushort>, IReadOnlyList<ButtonBinding>)`
    builds the 19-bit mask; the parameterless overload uses the defaults. The
    client and `ProtocolTests` share the same code. `WheelBridge` keeps a
    volatile immutable array snapshot; `SetButtonBindings` swaps it so changes
    from the Buttons dialog apply on the next frame without restarting.
- Default channel indices can be overridden per source in `settings.json`
  (0..8); the client does not reshape the values.
- Old generic-profile keys (`RxChannel`, `RyChannel`, `RzChannel`,
  `SliderChannel`, `InvertRx`, `InvertRy`, `InvertRz`, `InvertSlider`) are
  ignored when loading a settings file.

### Failsafe

- `SteeringMath.IsStale(now, lastFrameMs, failsafeMs)`: no frame yet, or
  `now - lastFrameMs > failsafeMs` (default 500 ms).
- While stale, the client keeps writing the neutral state: X = 32767, logical
  Y/Z/clutch = 0 (raw pedal bytes `0xFF`), buttons = 0, hat null, at least
  every 10 ms. When valid frames return, all axes and buttons follow within
  one loop iteration (<= 5 ms + HID write).
- The UI shows an orange warning while the failsafe is active and a
  connection is wanted.
- Serial errors and unplug/replug are handled by closing the port, retrying
  every 1000 ms, resetting the parser buffer and starting again in failsafe.
- **Failsafe versus disconnection:** once a live Arduino stream has been seen
  in the current connection session, the virtual G920 stays enabled while the
  connection is still wanted — including when frames stop arriving or the COM
  port errors — so games see a present, neutral wheel (failsafe). An
  intentional **Disconnect**, app exit, crash or reboot releases the presence
  session and disables the device, so games stop detecting the wheel entirely.
  Before the first live frame arrives in a session the wheel stays hidden
  (`hadLiveStream == false`), so merely opening a COM port (or a wrong port)
  does not expose it.

## 3. Virtual HID device

### Identity

| Property | Value |
| --- | --- |
| VID / PID | `0x046D` / `0xC262` (Logitech G920) |
| bcdDevice | `0x9601` |
| Manufacturer string | `Logitech` |
| Product string | `G920 Driving Force Racing Wheel for Xbox One` |
| Serial string | `VW-0001` |
| Device string (index 5) | `G920 Driving Force Racing Wheel for Xbox One` |
| INF Provider / Manufacturer | `Logitech` |
| INF DeviceDesc | `G920 Driving Force Racing Wheel for Xbox One` |
| Root device instance | `ROOT\HIDCLASS\000x` (hardware ID `root\VirtualWheel`; the root enumerator names root HID devices `ROOT\HIDCLASS\000x`, e.g. vJoy is `ROOT\HIDCLASS\0000`) |
| Setup class | `HIDClass` |
| HID children | Windows exposes each top-level collection as its own child: `HID\HIDCLASS&Col01\<hash>` (hardware IDs `HID\VirtualWheel&Col01`, `HID\VID_046D&UP:0001_U:0004`, `HID_DEVICE_SYSTEM_GAME`), `...\Col02` (`HID\VirtualWheel&Col02`, `HID\VID_046D&UP:FF43_U:0602`), `...\Col03` (`HID\VirtualWheel&Col03`, `HID\VID_046D&UP:FF43_U:0604`) |

### DirectInput OEM identity (registry, written by the installer)

The HID device attributes above give Windows the hardware identity; DirectInput
additionally reads a legacy "OEM" joystick registration keyed by VID/PID.
`scripts\install-driver.ps1` writes the G920 identity under:

```
HKLM\SYSTEM\CurrentControlSet\Control\MediaProperties\PrivateProperties\Joystick\OEM\VID_046D&PID_C262
HKCU\SYSTEM\CurrentControlSet\Control\MediaProperties\PrivateProperties\Joystick\OEM\VID_046D&PID_C262
```

Contents (both hives):

| Value / key | Data |
| --- | --- |
| `OEMName` (REG_SZ) | `Logitech G920 Driving Force Racing Wheel USB` |
| `OEMData` (REG_BINARY) | `43 00 08 10 12 00 00 00` (game controller, `DI8DEVTYPE_DRIVING` 0x12) |
| `Version` (REG_DWORD) | `1` |
| `VirtualWheel` (REG_DWORD) | `1` (ownership marker used by uninstall) |
| `Axes\0` | default `Wheel`, `Attributes = 01 81 00 00` |
| `Axes\2` | default `Accelerator`, `Attributes = 00 00 00 00 01 00 31 00` |
| `Axes\5` | default `Brake`, `Attributes = 00 00 00 00 01 00 32 00` |
| `Axes\6` | default `Clutch`, `Attributes = 00 00 00 00 01 00 35 00` |
| `Buttons\0` .. `Buttons\18` | `Attributes = 02 80 00 00` (all 19 G920 buttons) |

- No `OEMForceFeedback` key and no FFB-related values are written.
- The installer only creates the key when it is absent, or completes a bare
  auto-created per-user key that contains only `OEMName` matching the G920
  product name and no subkeys. Any existing full registration (for example
  from a real Logitech G920 / G HUB) is left completely untouched.
- After the installer writes this key, DirectInput reports the instance /
  product name as `Logitech G920 Driving Force Racing Wheel USB`, ProductGuid
  `c262046d-0000-0000-0000-504944564944`, Type `Driving` (subtype `0x103`),
  4 axes, 19 buttons, 1 POV, no FFB driver.
- DirectInput's GUID mapping for this exact descriptor (identical to a real
  G920) is:
  - HID Generic Desktop X (`0x30`, 16-bit) -> `GUID_XAxis` "Wheel"
  - HID Generic Desktop Y (`0x31`, 8-bit pedal) -> `GUID_YAxis` "Accelerator"
  - HID Generic Desktop Z (`0x32`, 8-bit pedal) -> `GUID_RzAxis` "Brake"
  - HID Generic Desktop Rz (`0x35`, 8-bit pedal) -> `GUID_Slider` (Slider[0])
    "Clutch"
  - HID Hat switch -> POV (always centered; `-1` in Vortice)
  - HID buttons 1..19 -> DirectInput buttons 0..18 (1:1); by default shift
    paddles are buttons 6 (downshift, left) and 5 (upshift, right), and any
    other button can be enabled through `ButtonBindings`.
  This is DirectInput's normal mapping for the real G920 descriptor, not a
  mismatch in the driver.

### Report descriptor (`driver/VirtualWheel.c`, `G_DefaultReportDescriptor`)

The descriptor is the exact 168-byte Logitech G920 descriptor, verified
byte-for-byte against the reference `G920HidDescriptor.Bytes` from
`camborambo/SteeringWheelEmulator`. It contains three top-level collections
and no PID/force-feedback usages:

**Collection 1 - Generic Desktop / Joystick (`0x01/0x04`), Report ID `0x01`**

| Item | Value | Notes |
| --- | --- | --- |
| Report ID | `0x01` | |
| Hat switch | 4-bit, Logical 0..7, Physical 0..315, Null flag | low nibble of payload byte 0; `0x0F` = null (always null) |
| Buttons | 19 x 1-bit, Usage Page Button (`0x09`), Button 1..19 | payload bits 4..22 |
| Padding | 1 bit constant | payload bit 23 |
| X | 16-bit absolute, Logical/Physical 0..65535 | steering (CH1) |
| Y | 8-bit absolute, Logical/Physical 0..255 | accelerator (CH2) |
| Z | 8-bit absolute | brake (CH3) |
| Rz | 8-bit absolute | clutch (optional channel; `0xFF` released) |
| Vendor data | 3 x 1-bit, Usage Page `0xFF09`, usages 1..3 | driver sets all three (`0x07`) |
| Padding | 5 bits constant | |

Report size for this collection: `4 + 19 + 1 + 16 + 3*8 + 3 + 5 = 80 bits =
10 bytes` including the Report ID byte (9-byte payload).

**Collection 2 - Vendor `0xFF43 / 0x0602`, Report ID `0x11`**

19 bytes of 8-bit input and 19 bytes of 8-bit output (plus Report ID: 20-byte
input and output reports). This is the vendor HID++-style report that the
client uses as its control channel.

**Collection 3 - Vendor `0xFF43 / 0x0604`, Report ID `0x12`**

63 bytes of 8-bit input and 63 bytes of 8-bit output (plus Report ID: 64-byte
input and output reports). Accepted and ignored by the driver.

**Windows user-mode report sizes (`HidP_GetCaps`):**

| Child | Usage page / usage | Input | Output | Feature |
| --- | --- | --- | --- | --- |
| `Col01` | `0x0001 / 0x0004` joystick | 10 bytes | 0 | 0 |
| `Col02` | `0xFF43 / 0x0602` vendor | 20 bytes | 20 bytes | 0 |
| `Col03` | `0xFF43 / 0x0604` vendor | 64 bytes | 64 bytes | 0 |

Because the joystick collection uses Report ID `0x01`, the user-mode input
buffer already starts with the Report ID byte (`01 ...`); there is no extra
`0x00` prefix as in Report-ID-less descriptors.

### Joystick input report layout (10 bytes, Report ID `0x01`, `WHEEL_INPUT_REPORT`)

| Offset | Size | Field | Live source |
| --- | --- | --- | --- |
| 0 | 1 | Report ID = `0x01` | fixed |
| 1..3 | 3 | packed little-endian 24 bits: bits 0..3 hat (`0x0F` = null), bits 4..22 buttons 1..19, bit 23 constant 0 | hat always `0x0F`; buttons 1..19 set from `SteeringMath.RawToButtons` for the configured `ButtonBindings` (defaults: bit 5 = CH8 downshift/button 6, bit 4 = CH9 upshift/button 5) |
| 4..5 | 2 | X steering, little-endian | CH1, 16-bit, default inverted, centre 32767 |
| 6 | 1 | Y accelerator, raw G920 8-bit inverted pedal | CH2 logical 0..65535 -> `0xFF` released .. `0x00` pressed |
| 7 | 1 | Z brake, raw G920 8-bit inverted pedal | CH3 |
| 8 | 1 | Rz clutch, raw G920 8-bit inverted pedal | `ClutchChannel` or `0xFF` when disabled |
| 9 | 1 | vendor data bits + padding | always `0x07` |

The 9-byte `WHEEL_STATE` structure (`driver/common.h`, `#pragma pack(1)`) is
the payload (bytes 1..9) and is reused verbatim inside the control report.
Compile-time checks fail the build if `sizeof(WHEEL_STATE) != 9`,
`sizeof(WHEEL_INPUT_REPORT) != 10` or `sizeof(WHEEL_CONTROL_REPORT) != 20`.
The client mirrors these layouts in `WheelProtocol.cs` / `WheelReport.cs` and
they are covered by `ProtocolTests`.

Neutral report: `01 0F 00 00 FF 7F FF FF FF 07` (hat null, no buttons,
X 32767, all pedals released `0xFF`, vendor `0x07`).

### Client -> driver control report (20 bytes, Report ID `0x11`, `WHEEL_CONTROL_REPORT`)

Written with `WriteFile` to the `Col02` vendor collection handle; the buffer
includes the Report ID as its first byte, which is what the minidriver
receives in `HID_XFER_PACKET.reportBuffer` for a report-ID collection:

| Offset | Size | Field | Value |
| --- | --- | --- | --- |
| 0 | 1 | Report ID | `0x11` |
| 1..4 | 4 | Magic | `'V' 'W' 'G' '9'` (`56 57 47 39`) |
| 5 | 1 | Protocol version | `0x01` |
| 6..14 | 9 | Wheel state payload | same 9 bytes as input report bytes 1..9 (`WheelReport.BuildStatePayload`) |
| 15..19 | 5 | Reserved | zero |

A `0x11` report is accepted and its state applied only when **all** of the
following hold: `reportBufferLen >= 20`, Report ID byte is `0x11`, magic is
`VWG9`, version is `0x01`, state vendor byte is `0x07`, and the low nibble of
state byte 0 (hat) is `0x0F`. Anything else sent to `0x11` (for example
Logitech software or game vendor traffic) is acknowledged as a successful
write and ignored, leaving the current state unchanged. `0x12` reports of at
least 64 bytes are accepted and ignored. Unknown report IDs fail with
`STATUS_INVALID_PARAMETER`; too-short buffers fail with
`STATUS_INVALID_BUFFER_SIZE`.

### Driver internals (`driver/VirtualWheel.c`)

The driver is derived from Microsoft's `vhidmini2` UMDF 2 sample
(`driver/umdf2`), with the sample's control-collection data replaced by the
G920 identity and wheel state:

- **`DriverEntry`** -> `WdfDriverCreate` -> `EvtDeviceAdd`.
- **`EvtDeviceAdd`**: marks the device as a filter (`WdfFdoInitSetFilter`),
  creates the device context, fills `HID_DEVICE_ATTRIBUTES` from `WHEEL_VID /
  WHEEL_PID / WHEEL_VERSION`, creates the default queue and the manual queue,
  selects the hard-coded G920 descriptor (unless the sample's registry
  `ReadFromRegistry` / `MyReportDescriptor` override is present), and
  initialises the neutral `InputReport` described above.
- **Default queue** (`QueueCreate`): parallel dispatch; handles HID IOCTLs.
  - `IOCTL_HID_GET_DEVICE_DESCRIPTOR`, `GET_DEVICE_ATTRIBUTES`,
    `GET_REPORT_DESCRIPTOR`: copy the descriptor/attributes to the request.
  - `IOCTL_HID_READ_REPORT` -> `ReadReport`: forwards the request to the
    manual queue and does not complete it yet.
  - `IOCTL_HID_WRITE_REPORT` -> `WriteReport` and
    `IOCTL_UMDF_HID_SET_OUTPUT_REPORT` -> `SetOutputReport`: both call
    `HandleOutputReport`, which implements the report ID / vendor control
    handling above and completes the write request with information =
    expected report size (20 for `0x11`, 64 for `0x12`).
  - `IOCTL_HID_GET_STRING` / `IOCTL_HID_GET_INDEXED_STRING`: return the
    manufacturer, product, serial strings and string index 5
    (`WHEEL_DEVICE_STRING` = the G920 product string).
  - `IOCTL_UMDF_HID_GET_INPUT_REPORT` -> `GetInputReport`: Report ID `0x01`
    returns the current 10-byte `InputReport`; Report ID `0x11` returns a
    zero-filled 20-byte vendor report starting with `0x11`; Report ID `0x12`
    returns a zero-filled 64-byte vendor report starting with `0x12`.
  - `IOCTL_UMDF_HID_GET_FEATURE` / `SET_FEATURE`: return
    `STATUS_NOT_SUPPORTED`; the G920 descriptor declares no feature reports.
  - `RequestGetHidXferPacket_ToWriteToDevice` (`driver/util.c`) reads the
    report ID from `WDF_REQUEST_PARAMETERS.Parameters.DeviceIoControl.OutputBufferLength`
    instead of calling `WdfRequestRetrieveOutputMemory`, and takes the report
    buffer from the request's input memory (which includes the Report ID
    byte). HIDClass puts the report ID into the output-buffer-length field for
    UMDF HID writes; the request itself has no output buffer, so retrieving
    output memory would fail.
- **Manual queue** (`ManualQueueCreate`): manual dispatch, with a periodic
  `WDFTIMER` (`EvtTimerFunc`) running every **10 ms**:
  - `ReadReport` parks pending read requests here.
  - `SubmitWheelState(DeviceContext, Force)` takes **one** pending read request
    from the manual queue, copies the current 10-byte `InputReport` into it
    with `RequestCopyFromBuffer` (which also sets the information length), and
    completes it. Unless `Force` is set, it returns immediately when
    `InputReport` equals `LastSubmittedReport` (after the first report), so
    unchanged states are not reported. Completing only one request per report
    matters: HIDClass keeps several read requests outstanding (8 observed), and
    completing all of them with the same state makes HIDClass queue that many
    duplicate reports, which delays steering in slower-polling games by
    hundreds of milliseconds.
  - Called from `HandleOutputReport` with `Force = FALSE` right after a valid
    state update, so steering changes reach HIDClass immediately, and from
    `EvtTimerFunc`: `Force = FALSE` normally and `Force = TRUE` once every 16
    ticks (nominal 10 ms ticks, ~15.6 ms real granularity, so roughly every
    250 ms) as a keep-alive, so the first report is produced as soon as a game
    opens the device and the joystick input stream never stalls while the
    wheel is stationary or no client is running.
- **Concurrency**: `WdfIoQueueRetrieveNextRequest` ensures each pending read
  is completed exactly once even if state updates and the timer race. The
  10-byte `InputReport` copy is not guarded by a lock; the worst case is one
  report containing a transient mix of bytes from the old and new state while
  all controls are updated, and the next report is coherent, which is harmless
  for game input.
- **No power management / no FFB / no registry sideband** is implemented. The
  two vendor collections accept and ignore non-control vendor traffic; no
  Logitech HID++ protocol, firmware handshake or telemetry is emulated.

### Driver package (`driver/VirtualWheel.inx`, `VirtualWheel.vcxproj`)

- `VirtualWheel.inx` is an INX template for a UMDF 2 HID device; it is
  converted to `VirtualWheel.inf` by WDK **Stampinf** during the build.
  - `Class=HIDClass`, `ClassGuid={745a17a0-74d3-11d0-b6fe-00a0c90f57da}`,
    `CatalogFile=VirtualWheel.cat`, `PnpLockdown=1`.
  - Models section: `%ManufacturerString%=VirtualWheelMfr, NTamd64.10.0...22000`
    -> `[VirtualWheelMfr.NTamd64.10.0...22000]` contains
    `%DeviceDesc%=VirtualWheel, root\VirtualWheel`. (Stampinf rewrites the
    decoration to `NTarm64` for ARM64 builds.)
  - Strings: `ProviderString` and `ManufacturerString` are `Logitech`,
    `ClassName` is `Racing Wheel`, `DeviceDesc` is `G920 Driving Force Racing
    Wheel for Xbox One`, `Disk_Description` is `G920 Virtual Racing Wheel
    Installation Disk`.
  - Install section `[VirtualWheel.NT]` copies `VirtualWheel.dll` (via
    `UMDriverCopy`) and pulls in `MsHidUmdf.inf` (`MsHidUmdf.NT`,
    `.NT.hw`, `.NT.Services`) plus `WUDFRD.inf`
    (`WUDFRD_LowerFilter.NT...`) with the same `Include=`/`Needs=` pattern as
    the vhidmini2 sample.
  - WDF section `[VirtualWheel.NT.Wdf]` registers
    `UmdfService=VirtualWheel, VirtualWheel_Install` and the sample's policies;
    `[VirtualWheel_Install]` sets `UmdfLibraryVersion=2.15.0` and
    `ServiceBinary="%13%\VirtualWheel.dll"` (DIRID 13: the file is run from
    the driver store; `[DestinationDirs] DefaultDestDir = 13`).
  - **Requires Windows 11 build 22000+** because `MsHidUmdf.inf` was introduced
    in build 22000. Windows 10 is not supported by this INF.
- `VirtualWheel.vcxproj` is the sample project with renamed targets/sources
  (`VirtualWheel`), new project GUID, x64/ARM64 Debug/Release configurations,
  `WindowsUserModeDriver10.0` toolset, `UMDF_VERSION_MAJOR=2`.

### Package build and install pipeline

1. **MSBuild** (WDK platform toolset) compiles `VirtualWheel.c` + `util.c`,
   links `VirtualWheel.dll` (UMDF 2 user-mode DLL, `mincore.lib`), runs rc on
   `VirtualWheel.rc`, runs **Stampinf** on `VirtualWheel.inx` and typically
   runs WDK **Inf2Cat** to produce `VirtualWheel.cat`.
2. `scripts\build-driver.ps1` copies the artefacts into `build\driver` and
   also copies `devcon.exe` into `build\tools`. If MSBuild did not emit a
   stamped INF, the script invokes `stampinf.exe -a amd64 (or arm64) -u 2.15.0`
   itself as a fallback. When the VS `WindowsUserModeDriver10.0` toolset is
   missing, the script instead compiles/links directly with `cl.exe`/`link.exe`
   + the standalone WDK headers/libs into `build\direct`, then stamps the INF
   with Stampinf; the catalog is left to `install-driver.ps1`.
3. `scripts\install-driver.ps1` builds a clean `build\package` containing
   `VirtualWheel.inf`, `VirtualWheel.dll`, rewrites the INF `DriverVer` version
   to a time-based `1.0.<hours since 2025-01-01>.<seconds within the hour>` so
   each build is a distinct package (Windows otherwise treats an unchanged INF
   as already imported and keeps the old DLL), and runs
   `Inf2Cat /driver:build\package /os:<os-id> /uselocaltime /verbose`.
   The OS identifier is tried in order until one succeeds:
   `10_CO_X64`, `10_NI_X64`, `10_GE_X64`, `10_25H2_X64` on x64, or the
   matching `*_ARM64` identifiers on ARM64. `10_CO_X64` = Windows 11 21H2,
   matching the INF's `NTamd64.10.0...22000` target; newer identifiers cover
   the same target on newer WDKs. Pass `-OsId` to force one. It then signs
   `VirtualWheel.cat` with
   `signtool sign /sm /s My /sha1 <thumbprint> /fd sha256`.
4. **devcon** creates or updates the root-enumerated device:
   - fresh install: `devcon install VirtualWheel.inf root\VirtualWheel`
   - existing device: `devcon update VirtualWheel.inf root\VirtualWheel`
     (falls back to remove + install).
   After verification the script deletes older `virtualwheel.inf` packages from
   the DriverStore (`pnputil /delete-driver oemNN.inf /force`), keeping only
   the package bound to the device.
5. PnP reads the INF, copies `VirtualWheel.dll` to the driver store, starts
   the UMDF reflector/host, and hidclass creates the three HID children
   (`Col01` joystick, `Col02` vendor `0x11`, `Col03` vendor `0x12`). DirectInput
   and `joy.cpl` list the joystick collection as the G920 controller.
6. The script then writes the DirectInput OEM identity (section above) into
   HKLM and HKCU when the key does not exist or is a bare auto-created key;
   existing third-party/real-G920 registrations are kept. The key carries the
   `VirtualWheel=1` marker that `uninstall-driver.ps1` uses to decide whether
   it may delete it.

Because the driver adapter is UMDF (user-mode), no kernel-mode driver
development is needed, but test signing still has to be enabled to install
the self-signed package and Secure Boot must be OFF. After installation, some
games (notably Forza titles) may refuse to run while test signing is on; see
`docs/INSTALL.md` section 6 and `docs/COMPATIBILITY.md`. Verified here: after
switching test signing off and rebooting, the installed UMDF virtual wheel
still enumerated and the client still received Arduino frames.

## 4. Client internals

- **`Program.cs`**: `[STAThread]`, named mutex `Local\VirtualWheelClient`
  (warns if already running; silent exit if the duplicate launch is the
  startup launch with `--minimized`), per-monitor-V2 DPI, global exception
  handlers writing `%LocalAppData%\VirtualWheel\crash.log`, then runs
  `MainForm(startMinimized: args contains --minimized)`.
- **`AutoStart.cs`**: per-user startup shortcut helper, no elevation. Uses
  `WScript.Shell` COM to create/remove
  `%APPDATA%\Microsoft\Windows\Start Menu\Programs\Startup\G920 Virtual Racing Wheel.lnk`
  with target `Environment.ProcessPath`, argument `--minimized`, working
  directory `AppContext.BaseDirectory`, window style 7 and the exe icon.
  `IsEnabled` is simply whether that shortcut file exists; failures delete any
  partial shortcut and return an error message for the UI.
- **`MainForm.cs`** (WinForms):
  - Status group: virtual wheel HID message, Arduino serial message, failsafe
    warning label.
  - Controls: COM port combo (editable, lists `SerialPort.GetPortNames()` plus
    the configured port), Refresh, Connect/Disconnect toggle, "Invert
    steering direction" checkbox, "Start with Windows" checkbox, and
    **Buttons...**. The startup checkbox creates/removes the `AutoStart`
    shortcut, shows a warning and reverts on failure, and logs the change.
    **Buttons...** opens `ButtonBindingsForm` (modal, centred on the main
    window):
    - 19 rows (G920 buttons 1..19, labelled with their original G920 names and
      the button number in brackets: A (1), B (2), X (3), Y (4), RB - right
      paddle (5), LB - left paddle (6), Menu (7), View (8), RSB - right stick
      (9), LSB - left stick (10), Xbox (11), Reverse - shifter (12), Gear 1
      (13)..Gear 6 (18), Reverse alt. / unused (19); buttons 12 and 19 have
      explanatory tooltips), each with a channel dropdown
      `(not bound)`/`CH1`..`CH9`, an Active low checkbox, a Threshold numeric
      box (1..65535, default 32768) and a Live label (`unbound`, `released`,
      `pressed`; 100 ms WinForms timer reading `BridgeSnapshot.OutputButtons`
      from the bridge). Channel/invert/threshold controls are disabled while a
      row is unbound. Labels are display-only; `ButtonBinding.Button` stays
      numeric 1..19 and the serialized JSON is unchanged.
    - **Reset defaults** fills the two default paddle bindings; **Clear all**
      sets every row to `(not bound)`; **OK** normalizes the rows and returns
      them; **Cancel** discards edits.
    - On OK, `MainForm` normalizes the result, calls
      `WheelBridge.SetButtonBindings`, refreshes the axis tooltip, logs
      `Button bindings updated: ...` and saves `settings.json` immediately (in
      addition to the normal save on exit).
    - The axis-meter tooltip describes the active channel sources and the
      current button bindings (e.g. `buttons: CH8->button 6, CH9->button 5`).
    When started with `--minimized`
    the constructor sets `ShowInTaskbar=false` (if `MinimizeToTray`) and
    `WindowState=Minimized`, then `OnShown` hides the window without the
    "still running" balloon; the tray icon and bridge run normally.
  - `AxisPanel` custom control: coloured bar meters for the four G920 output
    axes (X steering with centre marker, Y accelerator, Z brake, Rz clutch)
    with numeric readouts. A second line shows raw CH1 -> Wheel X, logical
    Y/Z/clutch values and the buttons bitmask; valid frames, bad bytes and the
    1-second average frame rate (Hz) are shown on the right. A tooltip on the
    meters shows the configured source channels.
  - Scrolling activity log (last ~400 lines) fed from the bridge's log queue.
  - Tray icon with "Open Virtual Wheel" / "Exit"; minimizing hides the window
    to the notification area while the bridge keeps running. Closing the
    window exits the app. Settings are saved on close.
- **`WheelBridge.cs`**: one background worker thread (`IsBackground = true`)
  owns both the `SerialPort` and the `HidWheelDevice`:
  - Snapshots shared fields (`_desiredSerial`, `_portName`, `_baudRate`,
    `_invert`, steering/throttle/brake/clutch channel indices, per-axis invert
    flags, `_failsafeMs` and the volatile `_buttonBindings` array); publishes
    an immutable `BridgeSnapshot`
    (including live steering, throttle, brake, clutch and buttons values)
    under a lock and logs via `ConcurrentQueue<string>`.
  - Opens the port with `SerialPort(port, baud, None, 8, One)`, no
    handshake/DTR/RTS, calls `DiscardInBuffer()`, reads `BytesToRead` in
    <= 5 ms loop iterations and feeds `IbusReader`. `UnauthorizedAccessException`
    is reported as "port in use - close vJoySerialFeeder".
  - Every 1000 ms retries opening a missing/errored/failed port or HID
    device. Serial exceptions close the port and trigger failsafe.
  - Whenever a fresh frame is present, maps the configured steering channel to
    X (default CH1, optional invert), configured throttle channel to logical Y
    (default CH2), configured brake channel to logical Z (default CH3), the
    configured clutch channel to logical Rz if `ClutchChannel >= 0` (otherwise
    logical 0), and maps buttons with `SteeringMath.RawToButtons(channels,
    buttonBindingsSnapshot)` using the current binding snapshot. When the stream is stale
    (failsafe) or no frames have arrived it uses the neutral state (X centre
    32767, logical pedals 0, buttons 0). Builds a 20-byte control report with
    `WheelReport.BuildControlReport` and opens HID lazily via
    `HidWheelDevice.TryOpen(0x046D, 0xC262, ...)`.
  - Writes the report immediately on a loop iteration that parsed frames, and
    otherwise at least every 10 ms (failsafe neutral and keep-alive).
  - On HID write failure: disposes the handle, logs, resets any `WheelPresence`
    session (so a restarted/wedged helper re-enables the device on the next
    acquire), retries after 1000 ms while continuing to send the neutral state
    once reconnected (until serial frames arrive).
  - **Game visibility:** `presenceDesired = _desiredSerial && hadLiveStream`
    (`hadLiveStream` becomes true on the first parsed frame and is reset by an
    intentional Disconnect/exit or a new session). When desired, the worker
    calls `WheelPresence.TryAcquire` (pipe `ACQUIRE`) which makes the helper
    enable `root\VirtualWheel`; it then opens the HID collection. When not
    desired, it disposes the HID handle first and then releases the presence
    session (pipe `RELEASE`), which disables the device so games no longer see
    it. The UI's `BridgeSnapshot.HidHidden` is true while no presence session
    is held and the helper is available; its HID status line shows "Hidden -
    virtual wheel not detected by games" in grey. If the helper pipe is not
    reachable and the service is not installed at all
    (`HKLM\SYSTEM\CurrentControlSet\Services\VirtualWheelPresence` absent),
    the client logs "Visibility helper unavailable ... falling back to an
    always-visible wheel" and keeps the old always-visible behaviour. If the
    service is installed but stopped/not listening yet, the client keeps
    retrying once per second ("Not exposed - the Virtual Wheel visibility
    helper service is not running") and exposes the wheel as soon as the
    service answers.
  - `Dispose()` sets the stop flag and joins the thread up to 2 s; the loop
    closes the port, disposes the HID handle and then releases the presence
    session on exit (and closing the pipe also makes the service disable the
    device if the process dies abruptly).
- **`WheelPresence.cs`**: named-pipe client for the helper service. Connects
  with an 800 ms timeout, sends `ACQUIRE`, waits up to 10 s for an `OK ...`
  reply and keeps the pipe open; `Dispose` sends `RELEASE`, waits up to 3 s
  for the reply (the service disables the device before answering
  `OK DISABLED`), then closes the pipe. When the pipe cannot be reached, it
  checks whether the `VirtualWheelPresence` service is installed: absent ->
  `serviceUnavailable=true` (permanent always-visible fallback); installed
  but not answering -> `serviceUnavailable=false` (retry next second).
- **`HidWheelDevice.cs`**: direct P/Invoke, no HID NuGet dependency:
  - `HidD_GetHidGuid` -> `SetupDiGetClassDevs(DIGCF_PRESENT |
    DIGCF_DEVICEINTERFACE)` -> enumerate interfaces with
    `SetupDiEnumDeviceInterfaces` / `SetupDiGetDeviceInterfaceDetail` ->
    `CreateFile(GENERIC_READ|GENERIC_WRITE, FILE_SHARE_READ|WRITE,
    OPEN_EXISTING)` -> `HidD_GetAttributes` to match VID `0x046D` / PID
    `0xC262` -> `HidD_GetPreparsedData` + `HidP_GetCaps` to select the exact
    vendor output collection: usage page `0xFF43`, usage `0x0602`,
    `OutputReportByteLength == 20`. That picks `Col02` and rejects `Col01`
    (joystick, no output) and `Col03` (`0x0604`, 64-byte).
  - `HidD_GetProductString` fills the friendly status line
    (`Connected - G920 Driving Force Racing Wheel for Xbox One (VID_046D,
    PID_C262)`).
  - `Send(report)`: validates the 20-byte control report and that byte 0 is
    Report ID `0x11`, then calls `WriteFile(handle, buffer, 20, ...)` on the
    `Col02` handle, treating a failed or partial write as a connection loss.
- **`AppSettings.cs`**: JSON (case-insensitive read, comments/trailing commas
  tolerated) at `%LocalAppData%\VirtualWheel\settings.json`; missing/corrupt
  files fall back to defaults; values are normalised (port non-empty, source
  channel indices 0..8, `ClutchChannel` -1 or 0..8, `ButtonBindings` via
  `ButtonBinding.NormalizeList`, failsafe 100..10000 ms).
  Settings: `ComPort`, `BaudRate`, `SteeringChannel`, `InvertSteering`,
  `ThrottleChannel`, `BrakeChannel`, `ClutchChannel`, `InvertThrottle`,
  `InvertBrake`, `InvertClutch`, `ButtonBindings`, `FailsafeMs`,
  `AutoConnect`, `MinimizeToTray`. Channel mapping and non-steering invert
  flags are read at startup; the UI edits port, steering invert and button
  bindings (the Buttons dialog updates the live binding snapshot and saves
  immediately). Unknown/old properties are ignored by `System.Text.Json`.
- **`IbusReader.cs`, `SteeringMath.cs`, `ButtonBinding.cs`,
  `WheelReport.cs`, `WheelProtocol.cs`**: pure logic, linked into
  `tests/ProtocolTests`.
  `WheelState` holds steering (16-bit), logical throttle/brake/clutch
  (16-bit, 0 = released), the 19-bit button mask and the hat byte;
  `WheelReport.BuildStatePayload` packs them into the 9-byte G920 payload and
  `BuildControlReport` wraps it in the 20-byte `0x11` report.

## 4.1 Visibility helper service (`service/`)

- **`VirtualWheelService.csproj`**: `net10.0-windows` console executable, no
  NuGet packages. Installed to `%ProgramFiles%\VirtualWheel` by
  `scripts\install-service.ps1`, registered as Windows service
  `VirtualWheelPresence` (display name "Virtual Wheel Game Visibility",
  Automatic start, LocalSystem, restart-on-failure) with binary path
  `"...\VirtualWheelService.exe" --service`.
- **`Program.cs`**: `--service` runs the SCM host; `--console` runs the pipe
  server in the foreground for diagnostics; no arguments prints usage and
  exits with 1063 (ERROR_FAILED_SERVICE_CONTROLLER_CONNECT).
- **`ServiceHost.cs`**: minimal P/Invoke SCM host (`StartServiceCtrlDispatcher`
  + `RegisterServiceCtrlHandlerEx` + `SetServiceStatus`) with no
  `System.ServiceProcess` dependency; stop/shutdown cancels a
  `CancellationToken`.
- **`PresenceServer.cs`**: at startup calls
  `WheelDeviceControl.SetEnabled(false, "Startup")` so a reboot does not leave
  a visible ghost G920 before the client starts, then creates the named pipe
  `VirtualWheelPresence` with a `PipeSecurity` ACL (LocalSystem and
  Administrators full control, Authenticated Users read/write). One client at
  a time (single-instance client): expects `ACQUIRE` as the first line, calls
  `SetEnabled(true)`, replies `OK ENABLED`, then serves `PING`/`STATUS` until
  `RELEASE` (calls `SetEnabled(false)`, replies `OK DISABLED`), the client
  closes the pipe, or the service stops. The `finally` block disables the
  device whenever the session had acquired it, so a crashed/killed client
  leaves the wheel hidden. When the service stops it disables the device
  again.
- **`WheelDeviceControl.cs`**: enumerates devices with
  `SetupDiGetClassDevs(0, null, 0, DIGCF_ALLCLASSES)`, filters by
  `SPDRP_HARDWAREID == "root\VirtualWheel"` (so it does not depend on the
  `ROOT\HIDCLASS\000x` index or vJoy's index), and calls
  `CM_Disable_DevNode(devInst, 0)` / `CM_Enable_DevNode(devInst, 0)`.
  Disabling the root device yields Status=Error, problem code 22
  (`CM_PROB_DISABLED`), removes its three HID children and HID interfaces
  (`g920probe` sees 0 interfaces; DirectInput lists no G920). Enabling brings
  back the same instance and children without reinstalling anything.
- **`ServiceLog.cs`**: appends timestamped lines to
  `%ProgramData%\VirtualWheel\service.log` (512 KB rotation to `.old`).

## 5. Design decisions and alternatives

- **Why present as a G920 instead of a generic HID joystick?** Games such as
  The Crew and Forza decide whether a device is a wheel and which wheel
  settings to apply using VID/PID whitelists, product strings, axis/button
  layout and report descriptor shape. The earlier generic profile (VID
  `0x1209`, PID `0x5757`, 17-byte report, seven axes) was a plain joystick that
  those games did not recognize as a wheel. Presenting the exact G920
  descriptor and IDs makes the HID/DirectInput view match what a real G920
  exposes on Windows without vendor drivers.
- **Why drop CH4-CH7 as extra axes?** The real G920 has exactly four axes
  (X, Y, Z, Rz). Adding Rx/Ry/Slider would change the report descriptor and
  the 10-byte report layout, breaking the byte-for-byte G920 match. They remain
  selectable as source channels for steering/throttle/brake/clutch so existing
  analog hardware can still be used if wired to those pins.
- **Why keep the vendor collections `0x11`/`0x12`?** They are part of the real
  168-byte G920 descriptor. Keeping them preserves the exact descriptor; the
  client reuses `0x11` as its private control channel with a magic/version
  header, and the driver accepts and ignores arbitrary vendor traffic so games
  or Logitech software probing the wheel do not break the state.
- **Why Route B (own virtual HID) instead of vJoy?** vJoy is a generic
  DirectInput joystick driver plus a feeder; it always presents as vJoy and
  depends on a third-party kernel driver that is not being maintained. A
  dedicated UMDF HID minidriver gives full control over the device name,
  report descriptor and report layout, runs in user mode, and needs no
  kernel driver development.
- **Why UMDF `vhidmini2` instead of VirtualHIDFramework (VHF)?** VHF is a
  kernel-mode framework requiring a KMDF driver, kernel debugging/test
  signing of a kernel binary, and more complex build/install. The UMDF 2 HID
  minidriver (`MsHidUmdf`) reaches the same result in user mode.
- **Why an output report for client -> driver data?** HID input reports are
  read-only from hidclass's perspective; output reports are the standard
  channel for host -> device data. Reusing vendor report `0x11` lets the
  driver keep one state structure and avoids adding a non-G920 collection;
  `WriteFile` on the `Col02` handle is the simplest dependency-free way to
  send it (no `HidD_SetOutputReport` needed).
- **Why is the control report 20 bytes?** The G920 vendor report `0x11` is 19
  payload bytes plus its Report ID. The control uses the first 6 bytes for
  Report ID + magic + version, the next 9 for the G920 state payload, and
  leaves the remaining 5 bytes zero for padding while keeping the exact
  declared report length.
- **Why client-side failsafe?** Only the client knows whether serial frames
  are still arriving. The driver's timer only re-sends the stored state, so
  the client actively writes the neutral state (centre steering, released
  pedals, no buttons) when data is stale.
- **Why hide the wheel by disabling the root device (helper service) instead
  of removing the device or changing the descriptor?** A root-enumerated
  device node stays present across reboots and client restarts. Disabling it
  through `CM_Disable_DevNode` tears down its HID children and interfaces so
  `joy.cpl`, DirectInput and games no longer enumerate the G920, while
  enabling it restores the identical device/instance with no reinstall, no
  re-enumeration of a different identity and no driver change. Doing it from a
  small LocalSystem service lets the normal user-level client (including
  sign-in auto-start) toggle visibility without UAC prompts; the pipe
  protocol is deliberately tiny and its failure mode is safe (client warns
  and keeps the wheel always visible; closing the pipe or exiting disables
  it). Removing the device node (`pnputil /remove-device`) was rejected
  because restarting would need `devcon`/install and could leave a disabled
  yellow-marked device; a driver-side "hide" would require changing the
  descriptor or failing HID IOCTLs, which breaks the exact G920 match and
  cannot distinguish an intentional Disconnect from a game probing the
  device.
- **Why System.IO.Ports?** It is a small, supported NuGet package and avoids
  hand-rolled Win32 serial overlapped I/O. The client is framework-dependent
  on .NET 10 (needs the .NET 10 Desktop Runtime on target PCs; the helper
  service needs the .NET 10 runtime as well).
- **Why write the OEM registry key from the installer?** Windows creates only
  a bare per-user key with the HID product string on first enumeration, which
  makes DirectInput show the HID product string but not all wheel metadata.
  The installer adds `OEMData` (driving device), axis/button names and the
  canonical `Logitech G920 Driving Force Racing Wheel USB` name in HKLM and
  HKCU, while refusing to overwrite an existing full registration and marking
  its own keys for clean uninstall.
