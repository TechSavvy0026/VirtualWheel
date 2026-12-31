# G920 Virtual Racing Wheel (VirtualWheel)

Route B software for the DIY gyro steering wheel: the PC gets its **own virtual
HID racing wheel that presents itself as a Logitech G920** instead of going
through vJoy. Games with a built-in G920 profile (The Crew, Forza, and most
sim-racing titles) are meant to recognize it as a real G920 without Logitech
drivers.

The package contains three pieces:

1. **`VirtualWheel.dll`** - a UMDF 2 HID minidriver (based on Microsoft's MIT
   licensed `hid/vhidmini2` sample) that creates a root-enumerated virtual HID
   device:
   - Manufacturer: `Logitech`
   - Product: `G920 Driving Force Racing Wheel for Xbox One`
   - VID `0x046D`, PID `0xC262`, bcdDevice `0x9601` (the real G920 IDs)
   - The **exact 168-byte Logitech G920 HID report descriptor** (verified
     byte-for-byte against the reference descriptor from
     `camborambo/SteeringWheelEmulator`). It defines three top-level
     collections, which Windows exposes as three HID children:
     - `Col01`: joystick usage `Generic Desktop / Joystick (0x01/0x04)`,
       Report ID `0x01` - 10-byte input report (hat + 19 buttons, 16-bit X,
       8-bit Y/Z/Rz pedals, vendor flag byte). This is the game controller.
     - `Col02`: vendor usage page `0xFF43`, usage `0x0602`, Report ID `0x11` -
       20-byte input/output report (the client sends its control report here).
     - `Col03`: vendor usage page `0xFF43`, usage `0x0604`, Report ID `0x12` -
       64-byte input/output report (accepted and ignored).
   - No force feedback: the exact G920 descriptor has no PID/FFB usages and the
     installer writes no `OEMForceFeedback` key.
   - The device is deliberately **hidden from games whenever the wheel is not
     connected**: `scripts\install-driver.ps1` also installs the small
     `VirtualWheelPresence` helper service, which disables the root
     `root\VirtualWheel` device (so Windows removes its HID children and
     DirectInput/games no longer enumerate the G920) until the client reports
     a live Arduino stream. Clicking **Disconnect** or closing/exiting the
     client disables it again; while a connection is wanted but serial frames
     go stale, the device stays enabled and the neutral failsafe holds all
     axes/buttons at rest.
2. **`VirtualWheelClient.exe`** - a small WinForms tray application that opens
   the Arduino on `COM6` (115200 8N1), parses its 22-byte iBus frames and
   pushes the wheel state to the virtual G920 through vendor output report
   `0x11` on `Col02`:

   | iBus channel | Firmware signal | G920 HID field |
   | --- | --- | --- |
   | CH1 | gyro steering | X steering, 16-bit (optional invert, default on; centre 32767) |
   | CH2 | FSR accelerator | Y accelerator, 8-bit inverted pedal (`0xFF` released, `0x00` pressed) |
   | CH3 | FSR brake | Z brake, 8-bit inverted pedal |
   | CH4 | joystick 1 X | not exposed by the G920 descriptor; selectable as an optional source channel in settings |
   | CH5 | joystick 1 Y | not exposed by the G920 descriptor; selectable as an optional source channel in settings |
   | CH6 | joystick 2 X | not exposed by the G920 descriptor; selectable as an optional source channel in settings |
   | CH7 | joystick 2 Y | not exposed by the G920 descriptor; selectable as an optional source channel in settings |
   | CH8 | downshift trigger | G920 button 6 by default (left paddle, DirectInput bit 5); rebindable |
   | CH9 | upshift trigger | G920 button 5 by default (right paddle, DirectInput bit 4); rebindable |
   | (any) | any channel 0..8 via `ButtonBindings` | any of the 19 G920 buttons (A, B, X, Y, RB, LB, Menu, View, RSB, LSB, Xbox, Reverse, Gear 1..6, spare 19), optional active-low inversion and threshold; edited in the **Buttons...** dialog or `settings.json` |
   | (optional) | any channel 0..8 via `ClutchChannel` | Rz clutch, 8-bit inverted pedal; disabled by default (released) |

   The matching Arduino firmware is included for reference at
   `firmware/sketch_steeringwheel_sep1a/sketch_steeringwheel_sep1a.ino`
   (unchanged from the working sketch).

   The real G920 report descriptor has only four axes (X, Y, Z, Rz) and no
   Rx/Ry/Slider, so **CH4-CH7 are deliberately not mapped to extra axes**:
   adding them would change the report descriptor and lose the exact G920
   identity. They remain usable as the source for steering, accelerator, brake,
   clutch or buttons via `settings.json`. All 19 buttons of the G920 can be
   bound to any iBus channel in the **Buttons...** dialog (or with
   `ButtonBindings` in `settings.json`); the dialog shows the original G920
   names (A, B, X, Y, RB/LB paddles, Menu, View, RSB, LSB, Xbox, Reverse,
   Gear 1..6, plus spare button 19) with the button number in brackets. By
   default only CH8 -> button 6 (LB/left paddle) and CH9 -> button 5
   (RB/right paddle) are bound, and unbound buttons stay released. The hat is
   always null (`0x0F`). Keyboard keys are untouched: the client never blocks,
   hooks or remaps the keyboard, so games keep reading their own keyboard
   bindings as before. No Arduino firmware changes are needed.
3. **`VirtualWheelService.exe`** - a tiny LocalSystem Windows service
   (`VirtualWheelPresence`, automatic start, installed to
   `%ProgramFiles%\VirtualWheel` by `scripts\install-service.ps1`) that owns
   the virtual wheel's PnP presence. The client connects to the named pipe
   `\\.\pipe\VirtualWheelPresence` and sends `ACQUIRE` once live Arduino frames
   have arrived (the service re-enables the root device), and `RELEASE` on
   Disconnect/exit (the service disables it). If the client crashes or is
   killed, the pipe closes and the service disables the device as well. At
   service start the device is disabled, so a reboot does not leave a ghost
   G920 visible before the client starts. Because the service runs with the
   required privileges, the user-mode client never needs administrator rights
   or a UAC prompt at runtime.

> **Status:** the client builds cleanly with .NET 10 (2.0.0) and all protocol
> self-tests pass. The driver builds with the VS C++ tools + Windows 11 WDK
> (via the direct fallback in `scripts\build-driver.ps1` when the VS WDK
> toolset component is absent) and is installed on this PC with test signing
> via `scripts\install-driver.ps1`. Windows/PnP, `joy.cpl`, HID probing and
> DirectInput all see **Logitech G920 Driving Force Racing Wheel** /
> **G920 Driving Force Racing Wheel for Xbox One** with the G920 axes, 19
> buttons and no FFB. Games have not been tested here yet (no game installs);
> see [docs/COMPATIBILITY.md](docs/COMPATIBILITY.md) and
> [docs/INSTALL.md](docs/INSTALL.md).

## Architecture

```
  Arduino gyro wheel                  Windows PC
  ------------------                  ----------
  MPU-6050 + game-limit
  buttons (firmware as-is)
        |
        |  USB serial COM6, 115200 8N1
        |  22-byte iBus frames:
        |  [0]=0x16 [1]=0x40, CH1..CH9 (16-bit LE), checksum
        v
  +---------------------+  20-byte control report 0x11  +------------------------------+
  | VirtualWheelClient  | ----------------------------> | VirtualWheel.dll             |
  | (WinForms, tray)    |   via Col02 (vendor 0xFF43)   | UMDF 2 HID minidriver        |
  |                     |   magic VWG9 + 9-byte state   | (root\VirtualWheel)          |
  |                     |                               +---------------+--------------+
  |  CH1 -> X steering (16-bit, optional invert)                       |
  |  CH2 -> Y accelerator (8-bit inverted pedal)                       |
  |  CH3 -> Z brake (8-bit inverted pedal)                             |
  |  CH4..CH7 -> not mapped; selectable as source channels in settings |
  |  CHx -> Rz clutch (optional, disabled by default)                  |
  |  CH8/CH9 -> G920 button 6/5 (left/right paddle)                    |
  |  failsafe -> neutral                                               |
  +---------------------+                                             |
                                                                      |
                                                       HID input report 0x01 (10 bytes)
                                                       X/Y/Z/Rz = live axes, hat = null,
                                                       buttons 5/6 = shift paddles
                                                                      v
                                                          Games / joy.cpl / DirectInput
                                                          (DirectInput sees X, Y, Rz, Slider
                                                           and 19 buttons, no FFB;
                                                           keyboard input still works
                                                           independently in the game)
```

- **Driver:** [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) explains the exact
  G920 report descriptor, report layouts, the control protocol, the read/write
  queue handling, the client push model, the driver fallback timer and the
  DirectInput OEM registry identity.
- **Install:** [docs/INSTALL.md](docs/INSTALL.md) covers the toolchain
  (Visual Studio 2022 C++ build tools, Windows 11 WDK, .NET 10 SDK), build,
  test signing, Secure Boot, install/uninstall, Forza/test-signing notes and
  troubleshooting.
- **Games / anti-cheat:** [docs/COMPATIBILITY.md](docs/COMPATIBILITY.md) covers
  what games see, DirectInput axis mapping, anti-cheat, the Logitech identity
  caveat, missing force feedback, keyboard controls and notes for specific
  games.

## What it does and does not do

| Area | Current behaviour |
| --- | --- |
| Device identity | Real Logitech G920 IDs and strings: VID `0x046D`, PID `0xC262`, bcdDevice `0x9601`, manufacturer `Logitech`, product `G920 Driving Force Racing Wheel for Xbox One`, exact 168-byte G920 report descriptor. |
| Steering (X) | COM6 CH1 (raw 0..65535) -> 16-bit X; inverted by default (`65535 - raw`) like the old vJoySerialFeeder profile; centre 32767. |
| Accelerator (Y) | COM6 CH2 (FSR accelerator, raw 0..65535) -> logical 0..65535 -> 8-bit inverted G920 pedal (`0xFF` released, `0x00` fully pressed). Default settings value: `ThrottleChannel: 1`. |
| Brake (Z) | COM6 CH3 (FSR brake, raw 0..65535) -> 8-bit inverted G920 pedal. Default settings value: `BrakeChannel: 2`. |
| Clutch (HID Rz) | Disabled/released by default (`ClutchChannel: -1`). Set `ClutchChannel` to 0..8 to map a spare iBus channel (for example 3 = CH4), optionally with `InvertClutch`. |
| CH4-CH7 | Not exposed as separate axes on the G920 (no Rx/Ry/Slider in the real descriptor). Still selectable as the source channel for steering, accelerator, brake or clutch in `settings.json`. |
| Default buttons | COM6 CH8 -> G920 button 6 (left paddle / downshift, DI bit 5); CH9 -> G920 button 5 (right paddle / upshift, DI bit 4); threshold 32768, not inverted. |
| Button bindings | Any of the 19 G920 buttons can be bound to any iBus channel CH1..CH9 in the **Buttons...** dialog or `ButtonBindings` in `settings.json`, with an optional active-low inversion (`Invert`) and press threshold (`Threshold`, 1..65535). The dialog labels rows with the original G920 names and numbers: 1 A, 2 B, 3 X, 4 Y, 5 RB/right paddle, 6 LB/left paddle, 7 Menu, 8 View, 9 RSB, 10 LSB, 11 Xbox, 12 Reverse (shifter), 13-18 Gear 1-6, 19 spare/alternate Reverse; the D-pad is a hat, not a button. Several buttons may share a channel; unbound buttons stay released. A custom binding applies immediately to the next serial frame; the dialog also shows live pressed/released state. |
| Hat | Always null `0x0F` (the G920's hat/d-pad is not mapped). |
| Failsafe | After 500 ms without a valid frame, X returns to centre (32767), logical pedals/clutch to 0 (raw pedal bytes `0xFF`, released), buttons 0, hat null. The virtual wheel stays visible while the connection is still wanted, so games hold the last device and see it go neutral; intentional Disconnect or client exit hides it instead. |
| Game visibility | The virtual G920 exists to DirectInput/games only while the client is connected to a live Arduino stream. Clicking Disconnect or closing/exiting the client disables the root device (its HID children disappear) so games stop detecting it; reconnecting or restarting the client makes it appear again. Implemented by the `VirtualWheelPresence` helper service; if the helper is not installed the client logs a warning and falls back to an always-visible wheel. |
| DirectInput view | Device type `Driving`, 4 axes, 19 buttons, 1 POV, no FFB. DirectInput maps the exact descriptor as X = `Wheel`, Y = `Accelerator`, Rz = `Brake`, Slider[0] = `Clutch` (the same mapping a real G920 produces; HID Z becomes DI Rz and HID Rz becomes DI Slider). |
| Client window | Coloured bar meters for the four G920 axes (X steering, Y accelerator, Z brake, Rz clutch) with numeric readouts, plus button bitmask, frame/bad-byte counters and frame rate. The **Buttons...** dialog binds all 19 G920 buttons to iBus channels with active-low/threshold options and live state. |
| Firmware | Included unchanged at `firmware\sketch_steeringwheel_sep1a\sketch_steeringwheel_sep1a.ino`. Its game steering limits, reset button and modes still shape CH1 before it leaves the Arduino. |
| Force feedback | None (no PID / FFB usages in the descriptor, no `OEMForceFeedback`). |
| Keyboard | Untouched. No key injection, no remapping, no macros. |
| vJoy / vJoySerialFeeder | Not used for steering any more. vJoySerialFeeder must be closed so it does not hold COM6. vJoy itself may still appear as a separate controller; bind the G920 in games. |

The firmware sends CH1-CH9 every frame. The client maps CH1-CH3 to X/Y/Z,
optionally one channel to Rz clutch, and by default CH8/CH9 to buttons 6/5.
`SteeringChannel`, `ThrottleChannel`, `BrakeChannel`, `ClutchChannel` and
`InvertSteering`, `InvertThrottle`, `InvertBrake`, `InvertClutch` in the
settings file can point at any 0-based channel 0..8 if the wiring or firmware
changes later. `ButtonBindings` maps any of the 19 G920 buttons to any channel
0..8 with optional `Invert` (active-low) and `Threshold`; see the example in
[Client settings](#client-settings). Old generic-profile keys (`RxChannel`,
`RyChannel`, `RzChannel`, `SliderChannel`, `InvertRx`, `InvertRy`, `InvertRz`,
`InvertSlider`) are ignored.

## Folder layout

```
VirtualWheel/
  README.md
  THIRD_PARTY_NOTICES.md   Microsoft vhidmini2 MIT notice, G920 reference and trademark notes
  .gitignore               excludes build outputs, generated binaries/certificates and local files
  docs/
    ARCHITECTURE.md        G920 descriptor, report layouts, control protocol, driver/client internals
    INSTALL.md             toolchain, build, test signing, install, troubleshooting
    COMPATIBILITY.md       anti-cheat, detection, DirectInput mapping, FFB, game-by-game notes
  firmware/
    sketch_steeringwheel_sep1a/
      sketch_steeringwheel_sep1a.ino   Arduino gyro steering wheel firmware (CH1-CH9 iBus output)
  driver/
    VirtualWheel.c         UMDF 2 HID minidriver (adapted from vhidmini2), 168-byte G920 descriptor
    VirtualWheel.h
    common.h               WHEEL_STATE (9 bytes), G920 report structs and identity constants
    util.c                 UMDF HID transfer helpers
    VirtualWheel.inx       INF template processed by Stampinf
    VirtualWheel.rc
    VirtualWheel.vcxproj
  client/
    VirtualWheelClient.csproj  (net10.0-windows, WinForms, System.IO.Ports, v2.0.0)
    Program.cs             entry point, single-instance mutex, --minimized startup flag, crash log
    MainForm.cs            status, COM port picker, Connect, axis meters, log, Start with Windows, Buttons...
    ButtonBindingsForm.cs  Buttons... dialog: bind all 19 G920 buttons with live state
    ButtonBinding.cs       per-button channel/invert/threshold binding + defaults/normalization
    AutoStart.cs           per-user Startup-folder shortcut create/remove (no elevation)
    WheelBridge.cs         background worker: serial + HID + failsafe + game visibility session
    WheelPresence.cs       named-pipe client for the VirtualWheelPresence helper service
    IbusReader.cs          iBus frame parser / resynchroniser
    SteeringMath.cs        invert mapping, 8-bit pedal conversion, configurable buttons, failsafe test
    WheelReport.cs         9-byte G920 state payload + 20-byte control report builder
    WheelProtocol.cs       shared VID/PID/report constants
    HidWheelDevice.cs      SetupAPI + HID P/Invoke (find Col02, WriteFile 20 bytes)
    AppSettings.cs         settings.json load/save
    AxisPanel.cs           coloured bar meters for X/Y/Z/Rz
    app.manifest           per-monitor DPI awareness, asInvoker
  service/
    VirtualWheelService.csproj  (net10.0-windows) LocalSystem helper service
    Program.cs             --service / --console entry point
    ServiceHost.cs         minimal SCM service host (no NuGet dependencies)
    PresenceServer.cs      named-pipe server; enables/disables the root device
    WheelDeviceControl.cs  SetupAPI device lookup + CM_Enable/Disable_DevNode
    ServiceLog.cs          %ProgramData%\VirtualWheel\service.log logger
  tests/
    ProtocolTests/         dependency-free console self-tests
  scripts/
    check-prereqs.ps1      read-only toolchain/environment report
    build-client.ps1       dotnet build of the WinForms client + visibility helper service
    build-driver.ps1       MSBuild driver build (+ direct cl/link fallback) + Stampinf + staging (x64 or ARM64)
    install-driver.ps1     cert + Inf2Cat + signtool + test signing + devcon + OEM registry identity + helper
    uninstall-driver.ps1   remove helper, device, marked OEM keys, driver package, test certificate
    install-service.ps1    install/update and start the VirtualWheelPresence helper service
    uninstall-service.ps1  stop and remove the helper service and its files
  build/                   created by the scripts (driver/package/certs/tools)
```

## Quick start (PC with Visual Studio 2022 C++ tools + Windows 11 WDK)

```powershell
# 0. Environment report (read-only)
powershell -ExecutionPolicy Bypass -File scripts\check-prereqs.ps1

# 1. Client + protocol self-tests
powershell -ExecutionPolicy Bypass -File scripts\build-client.ps1
dotnet run --project tests\ProtocolTests -c Release

# 2. Driver (needs VS 2022 C++ build tools, Windows 11 SDK, standalone WDK, and an x64 host)
powershell -ExecutionPolicy Bypass -File scripts\build-driver.ps1

# 3. Install the driver and visibility helper (self-elevates; disable Secure Boot first)
#    First run creates a test certificate, signs the package and turns on test
#    signing, then exits with 3010 asking for a reboot. Reboot and run again.
#    The second run installs the driver and starts the VirtualWheelPresence service.
powershell -ExecutionPolicy Bypass -File scripts\install-driver.ps1

# Optional later: update just the helper service after rebuilding the client/service
powershell -ExecutionPolicy Bypass -File scripts\install-service.ps1

# 4. Close vJoySerialFeeder, then start the client
client\bin\Release\net10.0-windows\VirtualWheelClient.exe
```

While the client is disconnected (not started, Disconnect clicked, or the
client closed), the virtual G920 is **not listed** in `joy.cpl`, DirectInput or
games. It appears once the client connects to COM6 and receives live Arduino
frames, and disappears again when you click Disconnect or exit the client.

Verify with `joy.cpl` ("Set up USB game controllers"): **Logitech G920 Driving
Force Racing Wheel USB** should be listed (that name comes from the OEM
registry identity; Device Manager shows the root device as **G920 Driving Force
Racing Wheel for Xbox One**). In Properties -> Test, X should follow the wheel,
the accelerator/brake/clutch axes should follow the pedals, and buttons 5 and
6 should light when the shift joysticks are pushed. DirectInput tools may label
the axes `X`/`Y`/`Rz`/`Slider` as described above.

```powershell
# Useful live checks
#   Get-PnpDevice -Class HIDClass -PresentOnly | Where-Object { $_.FriendlyName -like '*G920*' -or $_.InstanceId -like 'HID\HIDCLASS*' }
#   joy.cpl
```

Uninstall:

```powershell
powershell -ExecutionPolicy Bypass -File scripts\uninstall-driver.ps1
# add -DisableTestSigning to switch test signing off again (requires reboot)
# add -KeepCertificate to leave the test certificate in the machine stores
```

## Client settings

Stored in `%LocalAppData%\VirtualWheel\settings.json` (defaults shown):

```json
{
  "ComPort": "COM6",
  "BaudRate": 115200,
  "SteeringChannel": 0,
  "InvertSteering": true,
  "ThrottleChannel": 1,
  "BrakeChannel": 2,
  "ClutchChannel": -1,
  "InvertThrottle": false,
  "InvertBrake": false,
  "InvertClutch": false,
  "ButtonBindings": [
    { "Button": 5, "Channel": 8, "Invert": false, "Threshold": 32768 },
    { "Button": 6, "Channel": 7, "Invert": false, "Threshold": 32768 }
  ],
  "FailsafeMs": 500,
  "AutoConnect": true,
  "MinimizeToTray": true
}
```

- Channels are 0-based (0 = CH1, 1 = CH2, 2 = CH3, 3 = CH4, ... 8 = CH9).
  Defaults: X = CH1 (steering), Y = CH2 (accelerator/throttle), Z = CH3
  (brake), clutch disabled. CH4-CH7 are not separate G920 axes; point
  `SteeringChannel`, `ThrottleChannel`, `BrakeChannel` or `ClutchChannel` at
  them if your wiring uses those inputs instead.
- `InvertSteering` mirrors the raw value: `axis = 65535 - raw`. It defaults to
  `true`, matching the `Invert: true` setting on X in the old vJoySerialFeeder
  profile. The same mirroring can be enabled independently with
  `InvertThrottle`, `InvertBrake` and `InvertClutch` (all `false` by default).
  Deadband/expo/curve shaping is not implemented; mapped inputs are 1:1 linear.
- Pedal packing: logical 0 (released) -> `0xFF`, logical 65535 (fully pressed)
  -> `0x00`, rounded to 8 bits. This is the real G920 convention, so in-game
  pedal readouts rise as the pedal is pressed.
- `ClutchChannel`: `-1` disables the clutch (logical 0 -> `0xFF` released).
  Set it to 0..8 to map a spare iBus channel to the G920 clutch (HID Rz,
  DirectInput Slider[0]).
- Default buttons: CH8 (downshift) -> G920 button 6 (DirectInput bit 5), CH9
  (upshift) -> G920 button 5 (DirectInput bit 4) when the channel is at least
  32768 (the firmware sends 0 or 65535).
- `ButtonBindings`: a list of `{ "Button": 1..19, "Channel": 0..8, "Invert": bool, "Threshold": 1..65535 }`
  entries. `Button` is the G920 button number shown by `joy.cpl` (DirectInput
  reports it 0-based, so G920 button N = DirectInput button N-1). The
  **Buttons...** dialog uses the original Logitech G920 names as labels:
  1 = A, 2 = B, 3 = X, 4 = Y, 5 = RB (right paddle / gear up),
  6 = LB (left paddle / gear down), 7 = Menu, 8 = View, 9 = RSB (right stick
  button), 10 = LSB (left stick button), 11 = Xbox, 12 = Reverse (shifter),
  13-18 = Gear 1..6, 19 = spare / alternate Reverse. The D-pad is a POV hat,
  not one of these buttons. The names are display labels only; `Button` stays
  numeric 1..19, so existing settings files and defaults are unchanged. A button is
  pressed when its channel's raw value is at least `Threshold`; with
  `"Invert": true` (active-low) the value is mirrored first (`65535 - raw`).
  Several buttons may use the same channel; a button with no entry stays
  released, and `"ButtonBindings": []` disables all button mapping. The
  **Buttons...** dialog edits the same list, displays live pressed/released
  state, and has **Reset defaults** / **Clear all** buttons; it saves when you
  press OK. Invalid/duplicate entries in a hand-edited file are ignored during
  load (first entry per button wins, threshold clamped to 1..65535). Example
  for custom firmware that sends four buttons on CH4-CH7 (active-low):
  `{ "Button": 1, "Channel": 3, "Invert": true }`, `{ "Button": 2, "Channel": 4, "Invert": true }`,
  `{ "Button": 3, "Channel": 5, "Invert": true }`, `{ "Button": 4, "Channel": 6, "Invert": true }`.
  If a settings file from an older version has no `ButtonBindings` key, the
  two default paddle bindings are used.
- `FailsafeMs` is the time without a valid iBus frame after which the client
  writes the neutral state: X = 32767, pedals/clutch logical 0 (raw `0xFF`),
  buttons = 0, hat null. The driver itself starts with a neutral state so a
  game never sees a stale hard-over, throttle or brake value.
- `AutoConnect` and `MinimizeToTray` are read at startup; the COM port and
  steering invert checkbox are also editable in the window and saved on exit.
  Channel mapping and the other invert flags are edited in `settings.json`
  (restart the client to apply them).
- Game visibility is tied to the connection, not a settings key: with
  `AutoConnect` true the client connects at start, and the virtual G920 appears
  only after the first live Arduino frame. Clicking **Disconnect** closes COM6,
  sends neutral and tells the helper service to disable the device; the wheel
  is then hidden from DirectInput/games. Closing the window, tray **Exit**, a
  crash or a reboot likewise leave the device hidden. If serial frames merely
  stop while the connection stays open, the wheel remains visible and the
  neutral failsafe holds it at rest.
- **Start with Windows** is a checkbox in the window. Its state is the
  presence of a per-user startup shortcut, not a `settings.json` property.
  Ticking it creates
  `%APPDATA%\Microsoft\Windows\Start Menu\Programs\Startup\G920 Virtual Racing Wheel.lnk`
  with the argument `--minimized`; the client then starts at sign-in hidden in
  the notification area when `MinimizeToTray` is true (or minimized in the
  taskbar when it is false). Untick it to remove the shortcut. No administrator
  rights are needed.

## Verified in this workspace

- `dotnet build client\VirtualWheelClient.csproj -c Release` succeeds with
  0 warnings / 0 errors on .NET SDK 10.0.204 (client version 2.0.0, product
  "G920 Virtual Racing Wheel").
- `dotnet run --project tests\ProtocolTests -c Release` passes all checks
  (iBus split reads, garbage resync, bad checksum, truncated frame, 9-byte
  G920 state payload / 10-byte input report / 20-byte control report layouts,
  invert/steering mapping, 8-bit inverted pedal mapping, default shift-paddle
  button bits 5/6, configurable bindings for all 19 G920 buttons including
  active-low/threshold/shared channels/normalization, failsafe window).
- All PowerShell scripts parse without syntax errors and are ASCII-only
  (Windows PowerShell 5.1 safe).
- `scripts\build-driver.ps1` succeeds through its direct `cl.exe`/`link.exe`/
  `rc.exe` + Stampinf fallback (the VS Build Tools instance lacks the optional
  WDK toolset component, so MSBuild stops with MSB8020). It produces
  `build\driver\VirtualWheel.inf` + `VirtualWheel.dll` and stages
  `build\tools\devcon.exe`. The library's PE exports `FxDriverEntryUm`.
- The 168-byte descriptor was compared byte-for-byte with the reference
  `G920HidDescriptor.Bytes` from `camborambo/SteeringWheelEmulator`
  (168/168 identical).
- Elevated `scripts\install-driver.ps1` installs and loads the driver on this
  PC: root device `ROOT\HIDCLASS\0001` ("G920 Driving Force Racing Wheel for
  Xbox One", status OK) with three healthy HID children (`Col01`, `Col02`,
  `Col03`) and an `oemNN.inf` package bound to it.
- Live HID probe: `Col01` input=10/out=0, `Col02` input=20/out=20, `Col03`
  input=64/out=64. Sending a valid 20-byte control report produces the exact
  expected 10-byte input report; neutral is
  `01 0F 00 00 FF 7F FF FF FF 07`. Bad magic/version/vendor/hat and unknown
  Report ID traffic leave the state unchanged; a `0x12` report is accepted and
  ignored.
- DirectInput (Vortice) enumerates it as `Logitech G920 Driving Force Racing
  Wheel USB`, ProductGuid `c262046d-0000-0000-0000-504944564944`, Type
  `Driving`, Subtype `0x103`, 4 axes, 19 buttons, 1 POV, `IsHid=True`, no FFB
  driver. Objects: `XAxis` "Wheel", `YAxis` "Accelerator", `RzAxis` "Brake",
  `Slider` "Clutch", `Hat Switch` POV, buttons 0..18. Live state checks passed
  for X, Y, Rz, Slider, buttons 5/6 and null POV.
- OEM registry identity (`VID_046D&PID_C262`, `OEMName='Logitech G920 Driving
  Force Racing Wheel USB'`, `OEMData=43 00 08 10 12 00 00 00`, axes 0/2/5/6,
  buttons 0..18, `VirtualWheel=1` marker) is written to both HKLM and HKCU
  by the installer.
- The rebuilt client finds the virtual G920 control collection (`Col02`) and
  logs "Connected - G920 Driving Force Racing Wheel for Xbox One (VID_046D,
  PID_C262)". With the CH340 Arduino on COM6 it also logs "Connected - COM6 @
  115200 baud (8N1, iBus)" and receives live iBus frames (about 74 Hz in this
  test, 0 bad bytes), updating wheel X and the pedals. While no fresh serial
  frames arrive it holds the neutral state.
- With Windows test signing switched off and after a reboot, the already
  installed UMDF virtual wheel stayed present and OK (`ROOT\HIDCLASS\0001` and
  its three HID children) and the client still connected to it and processed
  Arduino frames. Forza itself was not available for testing here.
- The **Start with Windows** checkbox was tested live: toggling it created and
  removed the startup shortcut (target the Release client exe, arguments
  `--minimized`, working directory its folder), and launching through the
  shortcut started the client hidden in the tray while HID stayed connected
  and COM6 stayed open at about 74 Hz. Game-specific recognition and
  anti-cheat compatibility are still game-dependent and were not tested here
  (see caveats below).
- **Hide-on-disconnect** was verified live end to end: with the helper service
  running and the client connected to the Arduino (~73 Hz), DirectInput listed
  `Logitech G920 Driving Force Racing Wheel USB` alongside vJoy. Clicking
  **Disconnect** (or closing the client) disabled `ROOT\HIDCLASS\0001`
  (problem code 22), removed its three HID interfaces and DirectInput listed
  only vJoy; clicking **Connect**/reopening the client re-enabled the device
  and DirectInput listed the G920 again. Killing a process holding an
  `ACQUIRE` pipe session without sending `RELEASE` also disabled the device
  within about a second, and the service disables it at startup/stop. The
  client's UI shows "Hidden - virtual wheel not detected by games" in grey
  while disconnected and "Connected - ... - visible to games" in green while
  exposed. `ProtocolTests` still pass and both client and service build with
  0 warnings / 0 errors.
- **Button bindings** were verified live with the **Buttons...** dialog while
  the client was connected to COM6: binding G920 buttons 1 and 19 (A and the
  spare button) to CH8 with
  `Active low` checked immediately produced `Buttons: 0x40001` in the client,
  and DirectInput reported `Buttons=[1,19]`; pressing **Reset defaults**
  restored the two default paddle bindings (`Button 5 <- CH9`, `Button 6 <- CH8`)
  and DirectInput returned to no buttons pressed. The dialog's live column
  showed the bound buttons as `pressed`/`released` while serial frames were
  flowing. All 19 buttons are accepted by the protocol/report layer
  (`ProtocolTests`). After the labels were changed to the original G920 names,
  the dialog was reopened and screenshotted with all 19 rows (A, B, X, Y,
  RB/right paddle, LB/left paddle, Menu, View, RSB, LSB, Xbox, Reverse,
  Gear 1-6, spare 19), the standard numeric `ButtonBindings` defaults still
  selected on 5 and 6, and no change to the stored JSON schema.

## Important caveats (short version)

- **G920 identity is an unlicensed impersonation.** The virtual device copies
  Logitech's VID/PID, product name, report descriptor and DirectInput OEM
  identity so games treat it as a real G920. This source is published for
  personal/educational DIY use only; it is not licensed, endorsed by or
  affiliated with Logitech, and must not be sold or presented as a Logitech
  product. Do not expect Logitech software (G HUB / Gaming Software) to
  support it. A real G920 plugged into the same PC uses the same VID/PID and
  OEM key; the installer leaves an existing registration untouched. See
  [docs/COMPATIBILITY.md](docs/COMPATIBILITY.md) section 8 and
  [THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md).
- **Test signing is required** for the self-signed driver: Secure Boot must be
  off and Windows shows a "Test Mode" watermark. For distribution, sign the
  package through Microsoft's attestation/WHQL process with an EV certificate;
  that removes test signing and the watermark, but a vendor-identity spoof may
  not be accepted for attestation. See [docs/INSTALL.md](docs/INSTALL.md).
- **Forza and test signing:** Forza titles may refuse to launch while Windows
  test signing is on. After installing, try
  `bcdedit /set testsigning off` and a reboot. Verified here: the
  already-installed UMDF virtual wheel kept working with test signing off and
  the client still received Arduino frames (other test-signed drivers on the
  PC would stop loading). Forza's own launch behavior with this setup was not
  tested here.
- **Anti-cheat / online games:** a locally built, test-signed virtual HID
  driver in the input path may be blocked or flagged by kernel anti-cheat
  systems. There is no guarantee of compatibility. Details and game notes are
  in [docs/COMPATIBILITY.md](docs/COMPATIBILITY.md).
- **No force feedback.** Games may disable FFB or refuse to treat the wheel as
  an FFB-capable wheel; the device still identifies as a G920.
- **Not XInput.** It is a HID/DirectInput wheel with G920 identity; games that
  only enumerate XInput will not see it.
- **vJoySerialFeeder must not run at the same time** - only one program can
  own COM6.

## License

No license file has been added for the original VirtualWheel code yet, so it
remains all rights reserved by its author unless a license is added. Third-party
components and references are listed in
[THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md); in particular, the UMDF
minidriver is adapted from Microsoft's MIT-licensed `vhidmini2` sample, whose
notice must be kept.
