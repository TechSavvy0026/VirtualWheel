# Game compatibility, anti-cheat and FFB caveats

This page is deliberately conservative: VirtualWheel presents a virtual HID
device that copies the identity and report descriptor of a Logitech G920
Driving Force Racing Wheel. That is designed to make G920-aware games treat it
as a real wheel, but game support still depends on how each title enumerates,
classifies and talks to wheels. Test with `joy.cpl` first, then in the game
itself. No game has been tested in this workspace yet (no game installs were
available).

## 1. What games actually see

### HID device

- A **HID game controller** whose joystick top-level collection is Generic
  Desktop / Usage `Joystick (0x04)` with Report ID `0x01` and 10-byte input
  reports:
  - HID product string `G920 Driving Force Racing Wheel for Xbox One`,
    manufacturer `Logitech`, VID `0x046D`, PID `0xC262`, bcdDevice `0x9601`.
  - The exact 168-byte Logitech G920 report descriptor, verified byte-for-byte
    against the reference descriptor from `camborambo/SteeringWheelEmulator`.
  - Four axes: X steering (16-bit, 0..65535, centre 32767), Y accelerator
    (8-bit, `0xFF` released .. `0x00` pressed), Z brake (8-bit, same), Rz
    clutch (8-bit, same; released `0xFF` when no clutch channel is configured).
  - One 4-bit hat switch (always null `0x0F`), 19 buttons (all 19 can be bound
    through the client's **Buttons...** dialog or `ButtonBindings`; by default
    only button 5 = upshift/right paddle and button 6 = downshift/left paddle
    are bound, and unbound buttons stay released), and a vendor data byte
    (always `0x07`).
- The descriptor also declares two vendor top-level collections that a real
  G920 has: Report ID `0x11` (vendor page `0xFF43`, usage `0x0602`, 19-byte
  payload) and Report ID `0x12` (`0xFF43`, usage `0x0604`, 63-byte payload).
  Windows exposes them as separate HID devices (`Col02`, `Col03`), not as game
  controllers. The driver accepts and ignores arbitrary vendor traffic on them
  and does **not** implement Logitech HID++ firmware/telemetry protocol.
- Windows Device Manager shows the root device as **G920 Driving Force Racing
  Wheel for Xbox One**; `joy.cpl` / DirectInput show the controller under its
  OEM name **Logitech G920 Driving Force Racing Wheel USB** (from the OEM
  registry key written by the installer; if that key was kept from a real G920
  or could not be written, the HID product string is used instead).
- The client holds everything neutral when serial frames are stale (failsafe):
  steering centred (`32767`), raw pedals `0xFF` (released), no buttons, hat
  null. The driver also starts in that neutral state.

### DirectInput view

With the OEM identity in place, DirectInput (and `joy.cpl`) enumerates it as:

| Property | Value |
| --- | --- |
| Instance / product name | `Logitech G920 Driving Force Racing Wheel USB` |
| ProductGuid | `c262046d-0000-0000-0000-504944564944` |
| Type | `Driving` (`DI8DEVTYPE_DRIVING`), subtype `0x103` |
| Axes | 4 |
| Buttons | 19 |
| POVs | 1 |
| Flags | `Attached, Emulated`, `IsHid=True` |
| Force feedback | none (`FfbPeriod=0`, null FFB driver GUID) |

DirectInput object mapping for this exact descriptor (the same mapping a real
G920 produces on Windows):

| HID usage in descriptor | DirectInput object | Name | Notes |
| --- | --- | --- | --- |
| Generic Desktop X (`0x30`), 16-bit | `GUID_XAxis` | `Wheel` | steering, centre 32767, left/right full range |
| Generic Desktop Y (`0x31`), 8-bit | `GUID_YAxis` | `Accelerator` | inverted pedal at HID level; rises in DirectInput as pressed |
| Generic Desktop Z (`0x32`), 8-bit | `GUID_RzAxis` | `Brake` | yes, HID Z is reported as DirectInput Rz for this descriptor |
| Generic Desktop Rz (`0x35`), 8-bit | `GUID_Slider` (Slider[0]) | `Clutch` | optional clutch channel, released by default |
| Hat switch (`0x39`) | POV | `Hat Switch` | always centred (`-1` in Vortice); no hat mapping |
| Buttons 1..19 | Buttons 0..18 | `Button 0` .. `Button 18` | 1:1; by default upshift = DirectInput button 5 (G920 button 5 = RB), downshift = button 6 (G920 button 6 = LB); any G920 button N appears as DirectInput button N-1 and can be bound in the client |

The client's **Buttons...** dialog labels each row with the original Logitech
G920 button name and keeps the button number in brackets:

| G920 / DirectInput button | Dialog label | Physical control |
| --- | --- | --- |
| 1 | A (1) | A face button |
| 2 | B (2) | B face button |
| 3 | X (3) | X face button |
| 4 | Y (4) | Y face button |
| 5 | RB - right paddle (5) | Right paddle, gear up / upshift |
| 6 | LB - left paddle (6) | Left paddle, gear down / downshift |
| 7 | Menu (7) | Menu button |
| 8 | View (8) | View button |
| 9 | RSB - right stick (9) | Right stick button |
| 10 | LSB - left stick (10) | Left stick button |
| 11 | Xbox (11) | Xbox / guide button |
| 12 | Reverse - shifter (12) | Driving Force Shifter Reverse gear |
| 13-18 | Gear 1 (13) .. Gear 6 (18) | Shifter gears 1st-6th |
| 19 | Reverse alt. / unused (19) | Spare report bit; Logitech's older shifter table lists Reverse here |

The D-pad is reported as the 4-bit POV hat, not as one of buttons 1..19.
Current G920 hardware reports the shifter's Reverse gear on button 12; some
games and Logitech's older shifter table expect Reverse on button 19, so both
buttons remain bindable. The labels are display-only: `ButtonBindings` in
`settings.json` still stores numeric `Button` values 1..19, so existing
settings files and the default paddle entries are unchanged.

This Rz/Slider naming can look surprising, but it is exactly what DirectInput
derives from the real G920 report descriptor and is not a bug. In games that
let you bind axes manually, pick the "Rz" / "Brake" axis for braking and the
"Slider" / "Clutch" axis for the clutch. In games with a built-in G920 profile,
the game maps its own controls to these DirectInput objects.

### What it is not

- It is **not an XInput device**. Games that only enumerate XInput controllers
  will not see it (unless the title also enumerates DirectInput wheels).
- It is **not a Logitech HID++ device**: the vendor collections exist because
  they are part of the real descriptor, but the driver does not answer vendor
  queries with firmware data (it returns zeroed vendor reports on
  `HidD_GetInputReport` and ignores vendor output writes).
- It has **no force feedback**: the descriptor has no PID/FFB usages and the
  installer writes no `OEMForceFeedback` key.
- It does not emulate a Logitech driver or Logitech G HUB; no vendor driver is
  needed or used.

## 2. Why the G920 identity matters, and where it can still fail

Games such as The Crew and Forza keep built-in wheel profiles keyed by
vendor/product IDs, product names, axis/button layouts and/or report
descriptors. The old generic VirtualWheel profile (VID `0x1209`, PID `0x5757`,
17-byte report, seven axes) looked like an unknown joystick. Presenting the
exact G920 VID/PID, strings and 168-byte descriptor makes the device look like
a G920 to any code that checks those identifiers.

Reasons a G920-aware game can still ignore or mis-handle it:

- **Missing force feedback.** Some games require an FFB-capable device to
  enable wheel mode, or show wheel settings differently without FFB.
- **Vendor HID traffic.** A few titles or the Logitech software may open the
  vendor collections (`0x11`/`0x12`) expecting firmware/telemetry replies; our
  driver accepts and ignores that traffic rather than emulating it.
- **Virtual-device / integrity checks.** Kernel anti-cheat or platform checks
  may reject test-signed or virtual HID devices, or an emulated G920 without
  real Logitech hardware behind it.
- **Test signing vs Forza.** Forza titles have been reported to refuse to
  launch while Windows test signing is enabled. After installing, try
  `bcdedit /set testsigning off` and reboot; the already-installed UMDF driver
  is expected to keep loading (verify in `joy.cpl`). This is a workaround to
  try and was not verified in this workspace; if the device shows an error
  (for example Code 52) after switching test signing off, re-enable it with
  `bcdedit /set testsigning on` and reboot. Other test-signed drivers on the PC
  would stop loading while test signing is off.
- **XInput-only titles.** The device is HID/DirectInput; titles that only
  accept XInput controllers will not see it.
- **Real G920 also connected.** A real G920 and this virtual device share the
  same VID/PID, product name and OEM registry key; use one at a time to avoid
  confusing bindings or OEM key ownership.

## 3. Anti-cheat and online play

There is **no way to guarantee** that a locally installed, test-signed
virtual HID minidriver that impersonates a Logitech G920 is acceptable to a
game's anti-cheat system.

- The driver is a user-mode UMDF HID minidriver with a self-signed test
  certificate; test signing is enabled system-wide and Secure Boot is
  disabled. Anti-cheat systems enumerate loaded drivers, device stacks,
  certificates and virtual devices and may block, flag or refuse to run with
  such a setup. vJoy and other virtual controller drivers have a history of
  being blocked or flagged in protected games.
- Presenting another vendor's VID/PID and descriptor does not make the device
  undetectable; it is an identity match, not an anti-cheat bypass. Do not
  attempt to hide the device, bypass anti-cheat checks, or evade detection;
  that is out of scope and can get accounts banned.
- Treat VirtualWheel as suitable for single-player, offline, hot-lap and
  private/community servers that do not use intrusive anti-cheat. Use your own
  judgement (and preferably a secondary/offline setup) before using it in
  ranked or competitive online modes.
- With test signing enabled, any program can load any test-signed driver on
  this PC, and Windows shows a "Test Mode" watermark. Switch test signing off
  again when you no longer need it
  (`scripts\uninstall-driver.ps1 -DisableTestSigning`, then reboot).

If you need a cleaner setup for protected games, the remaining path is a
production-signed package (EV certificate + Microsoft attestation/WHQL), see
[INSTALL.md](INSTALL.md) section 6. That removes test signing and Secure Boot
changes but does not guarantee any anti-cheat's acceptance, and a G920
identity spoof may not be acceptable for attestation.

## 4. Keyboard controls and mixing devices

The intended setup is:

- **Steering (X):** CH1 from the gyro firmware (inverted by default).
- **Accelerator (Y):** CH2 from the accelerator FSR.
- **Brake (Z):** CH3 from the brake FSR.
- **Clutch (HID Rz / DirectInput Slider):** disabled by default; set
  `ClutchChannel` in `settings.json` to a spare channel (for example CH4) if
  you want one.
- **Shift paddles (buttons 6/5 by default):** CH8 downshift -> G920 button 6
  (LB / left paddle), CH9 upshift -> G920 button 5 (RB / right paddle).
- **Any of the 19 G920 buttons:** open **Buttons...** in the client (or edit
  `ButtonBindings` in `settings.json`) to bind any G920 button (A, B, X, Y,
  RB, LB, Menu, View, RSB, LSB, Xbox, Reverse, Gear 1..6, spare 19) to any
  iBus channel CH1..CH9, with optional active-low inversion and threshold. Several
  buttons can share a channel; unbound buttons stay released. This is intended
  for other firmware/projects that send buttons or switches on different iBus
  channels (for example CH4-CH7). The client's own test firmware only sends
  shift triggers on CH8/CH9, so buttons bound to other channels stay released
  until a firmware drives those channels.
- **CH4-CH7** are not extra G920 axes. They can still be selected as the
  source for steering, accelerator, brake, clutch or any bound button.
- **Everything else** (keyboard actions, hat, any unbound buttons, camera,
  menus) stays on the keyboard/other devices; the game reads the keyboard
  directly, exactly as before.

Things to keep in mind:

- Many games let you mix input devices freely (steer with the wheel, use
  mapped pedals/buttons, press `W`/`Up` for throttle, etc.). That is the target
  use case.
- Some games detect a wheel and switch the whole control scheme to the wheel,
  or assign a default G920 button layout. Out of the box our active controls
  are steering (X), accelerator (Y), brake (Rz in DirectInput), optional clutch
  (Slider), upshift (button 5, RB / right paddle) and downshift (button 6,
  LB / left paddle); the hat and the other 17 buttons stay released. You can
  bind any of the other 17 G920 buttons (A, B, X, Y, Menu, View, RSB, LSB,
  Xbox, Reverse, Gear 1..6, spare 19) to an iBus channel in the client's
  **Buttons...** dialog if your firmware provides one; otherwise bind any
  other action (handbrake, camera, menus) to the keyboard or a second device.
- If a game shows pedals reversed, do not invert them in the game blindly:
  the G920 pedal bytes are already inverted by the client so DirectInput values
  rise when pressed. Check in `joy.cpl` first; use `InvertThrottle` /
  `InvertBrake` / `InvertClutch` in `settings.json` only if your raw input is
  wired the other way.
- The client never sends keystrokes and never blocks, hooks or remaps the
  keyboard. Nothing changes for games that ignore the wheel.

## 5. vJoy / vJoySerialFeeder relationship

- For steering, the old chain **Arduino -> vJoySerialFeeder -> vJoy -> game**
  is replaced by **Arduino -> VirtualWheelClient -> Virtual G920 HID ->
  game**.
- **Close vJoySerialFeeder before starting the client.** It opens COM6 and
  the second opener gets "access denied"; only one program can own the port.
- vJoy itself can stay installed if other apps use it, but it appears as a
  separate controller (for example "vJoy Device", type FirstPerson). In each
  game make sure steering is bound to **Logitech G920 Driving Force Racing
  Wheel USB** (the virtual G920), not "vJoy Device". If you no longer need
  vJoy, uninstalling it avoids duplicate controllers in `joy.cpl`.
- The client reads the same COM port settings as the old profile (COM6,
  115200 8N1), the same steering channel (CH1 / zero-based 0) and the same
  invert setting (`InvertSteering: true`), plus a 500 ms failsafe to neutral.
  CH2/CH3 map to accelerator/brake, and by default CH8/CH9 map to the two G920
  paddles (buttons 6/5); `ButtonBindings` can map any of the 19 G920 buttons to
  any channel. CH4-CH7 are optional source channels only, and the old
  profile's per-axis deadband/expo/min-max curves are not applied.
- Firmware features (gyro calibration, steering reset button on D2, game
  limit modes selected by the mode pins, gear shifting inputs) keep working
  unchanged because CH1 is consumed exactly as the firmware sends it.

## 6. Force feedback

- There is **no force feedback**: no FFB motor commands are sent, no FFB
  effects are exposed, no PID usages are in the descriptor and no
  `OEMForceFeedback` registry key is written. The wheel is your physical DIY
  wheel with whatever friction/centring it has.
- Games will usually show "no force feedback device" / disable FFB options
  and run with spring/centring off. Some games still steer fine without FFB.
- Games that insist on an FFB-capable wheel to enable wheel mode may not
  accept this device; this is one of the main remaining unknowns for
  G920-aware titles.
- Adding FFB would require a real FFB hardware path and PID output reports,
  and would also change the exact G920 descriptor (the real G920 descriptor
  itself does not include PID usages here); that is not implemented.

## 7. Game notes

These notes describe what to expect and how to try; they are not guarantees
of compatibility and game behaviour changes across updates, launchers
(Steam/Epic/MS Store) and anti-cheat versions. None of these titles were
installed in the workspace where the G920 profile was built, so treat the
status column as "expected / to test".

| Game | Notes / suggested approach |
| --- | --- |
| **The Crew / The Crew 2** | Main target. The device now presents Logitech G920 VID/PID, strings, descriptor and DirectInput driving-device identity, which is what G920 profiles key on. Try it, open `joy.cpl` first, and see whether the game lists a G920 / Logitech wheel. If it still ignores the wheel, suspect XInput-only handling, FFB requirements or test-signing/platform checks (see sections 2-3). |
| **Forza Horizon 4/5, Forza Motorsport** | Main target. Should enumerate as a G920 through DirectInput. Forza titles may refuse to launch while Windows test signing is on; after install try `bcdedit /set testsigning off` + reboot (installed UMDF driver expected to keep loading; verify in `joy.cpl`). If the game offers a G920 profile, select it; otherwise bind manually if allowed. No FFB. |
| **BeamNG.drive** | Usually the easiest sim: select the DirectInput device in Controls and bind steering to X, throttle to Y, brake to Rz and clutch to Slider; shift paddles are buttons 5/6. No FFB will be available. |
| **Assetto Corsa** | DirectInput-based; lets you pick the device and bind steering/pedals/buttons. Select `Logitech G920 Driving Force Racing Wheel USB` (or the G920 entry if the profile list matches), bind steering to X, throttle to Y, brake to Rz, clutch to Slider and shift to buttons 6/5. FFB is absent. Content Manager or the stock launcher both let you choose axes; a generic/G920 wheel profile may be needed. |
| **Assetto Corsa Competizione / iRacing / rFactor 2 / Automobilista 2** | Sim-racing titles that generally bind DirectInput axes, but several also expect FFB and/or run anti-cheat (ACC uses Easy Anti-Cheat online). Test offline first and review anti-cheat expectations; no FFB. DirectInput axis naming (brake = Rz, clutch = Slider) usually means picking the matching axis in their wizard. |
| **Euro Truck Simulator 2 / American Truck Simulator** | DirectInput wheel support: choose `Logitech G920 Driving Force Racing Wheel USB` in the controller/steering settings and bind steering, throttle, brake and paddles. The firmware's ATS limit mode still applies to CH1. No FFB effects. |
| **Need for Speed: Most Wanted (2005)** | DirectInput-era title: steering can usually be bound to a DirectInput device/axis in controller settings. Use keyboard for pedals and buttons if needed; no FFB. |
| **Need for Speed: Most Wanted (2012)** | DirectInput wheel support exists but is limited to recognized devices on some launchers; the G920 identity may help. Try the in-game controller settings; no FFB. |
| **Trackmania / other code bases using the firmware's Trackmania mode** | The firmware's Trackmania steering limit continues to shape CH1; bind steering to the virtual wheel's X axis and any other mapped controls as needed, keeping other keys on keyboard. |
| **Xbox / Game Pass titles and XInput-only games** | Not supported by this device. VirtualWheel exposes a HID/DirectInput device with G920 identity, not XInput. |

General test recipe:

1. `joy.cpl` -> select **Logitech G920 Driving Force Racing Wheel USB** and
   confirm the axes and buttons move (X steering, Y accelerator, Rz brake,
   Slider clutch, and by default buttons 6/5 for downshift/upshift; check any
   custom bindings you made in **Buttons...** there too).
2. Start the game, open controller settings, and see whether a G920/Logitech
   wheel appears or can be selected.
3. If manual binding is available: steering = X, throttle = Y, brake = Rz,
   clutch = Slider, and by default downshift = button 6, upshift = button 5
   (or the buttons you assigned in **Buttons...**); keep any unmapped actions
   on keyboard keys.
4. If Forza will not launch: switch test signing off (`bcdedit /set
   testsigning off`), reboot, re-check `joy.cpl`, then try again.
5. If the game ignores the device, does not list it, or only offers XInput,
   the game is not compatible with this profile without additional work (FFB
   emulation, vendor protocol emulation or XInput emulation), which is out of
   scope here.

## 8. Distribution and identity notes

- **Unlicensed vendor identity.** The virtual device uses Logitech's real VID
  (`0x046D`), PID (`0xC262`), product/manufacturer strings and G920 report
  descriptor so games treat it as a real G920. This is an impersonation of a
  commercial product identity, published for personal, educational DIY use;
  it is not licensed, endorsed by or affiliated with Logitech. Do not sell this
  package or represent it as a Logitech product or as a genuine G920 device.
  Logitech's trademarks and descriptors belong to Logitech.
- **Real hardware conflict.** A real G920 uses the same VID/PID and the same
  OEM registry key. The installer writes the full OEM identity only when the
  key does not exist or is a bare Windows-created key; it never overwrites an
  existing full registration. Uninstall removes only keys carrying the
  `VirtualWheel=1` marker, so a real G920's registration is left alone. Do not
  use the virtual and a real G920 simultaneously unless you have checked how
  the game handles duplicate IDs.
- **No Logitech drivers or software are included.** Do not install G HUB or
  Logitech Gaming Software expecting this virtual device to be supported by
  them; they may probe or write to the vendor collections, which the driver
  ignores.
- **Test-signed package.** The driver package is self-signed with a locally
  generated certificate (`CN=DIY Virtual Wheel Test Signing`, a project label
  kept from the earlier generic build). Do not publish or distribute the
  locally built test-signed binaries or private key; build them locally from
  source. For other PCs you would need a production-signed
  (attestation/WHQL) package, and a G920 identity spoof may not be accepted
  for attestation.
- The driver is based on Microsoft's MIT-licensed `vhidmini2` sample; see the
  header comments in `driver\VirtualWheel.c` and `driver\VirtualWheel.h`. The
  report descriptor mirrors the G920 descriptor as published in
  `camborambo/SteeringWheelEmulator` (`G920HidDescriptor.Bytes`).
