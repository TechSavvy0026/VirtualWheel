# Build, install and troubleshooting

Run the commands in this guide from the repository root (the folder containing
`README.md`, `client\`, `driver\`, `scripts\` and `firmware\`). Paths with
spaces are fine.

The driver presents the virtual wheel as a **Logitech G920 Driving Force
Racing Wheel for Xbox One** (VID `0x046D`, PID `0xC262`, bcdDevice `0x9601`,
exact 168-byte G920 HID report descriptor). It is a personal/educational,
unlicensed identity match for game compatibility; see
[COMPATIBILITY.md](COMPATIBILITY.md) section 8 and
[../THIRD_PARTY_NOTICES.md](../THIRD_PARTY_NOTICES.md).

## 1. Requirements

| Requirement | Notes |
| --- | --- |
| Windows 11, build 22000 (21H2) or newer | The driver INF uses `MsHidUmdf.inf`, introduced in build 22000. x64 or ARM64. |
| Arduino gyro wheel on a COM port | Default `COM6`, 115200 8N1. Firmware is unchanged. |
| .NET 10 SDK (to build) / .NET 10 Desktop Runtime (to run) | Client targets `net10.0-windows` (WinForms). |
| Visual Studio 2022 (Community or Build Tools) with **Desktop development with C++** | Needed to build the driver DLL (MSVC `cl.exe`/`link.exe`). |
| **Windows Driver Kit Build Tools** component for VS 2022 | Optional: adds the standard MSBuild driver toolset (`WindowsUserModeDriver10.0`). A standalone WDK install alone does not add it to VS, so without it `build-driver.ps1` automatically falls back to compiling/linking directly with `cl.exe`/`link.exe` and the WDK headers/libraries. |
| Windows 11 SDK + matching **Windows 11 WDK** | Provides `hidport.h`, WDF/UMDF headers and `WdfDriverStubUm.lib`, Stampinf, Inf2Cat, signtool and devcon. |
| Administrator rights | Only for `install-driver.ps1` / `uninstall-driver.ps1` and `install-service.ps1` / `uninstall-service.ps1` (they self-elevate). Not needed to run the client. |
| **Secure Boot disabled** (for test signing) | Test-signed drivers cannot load with Secure Boot on. See section 6 for the production-signing alternative. |
| **VBS / Memory integrity (HVCI) off** (on newer Windows 11 builds) | While VBS/HVCI is running, `bcdedit /set testsigning on` can fail with `Access denied` even in an elevated prompt. Turn Memory integrity off (Windows Security -> Device security -> Core isolation details) or enable test signing from Safe Mode; see section 4. |

The client build and the protocol tests only need the .NET 10 SDK. Building
the driver needs the VS C++ tools + Windows 11 WDK; the **Windows Driver Kit
Build Tools** component is recommended but not strictly required because
`scripts\build-driver.ps1` has a direct-compile fallback (see section 3).

### Toolchain installation checklist

1. **.NET 10 SDK** (if not already present): install from
   <https://dotnet.microsoft.com/download/dotnet/10.0> or `winget install --id Microsoft.DotNet.SDK.10`.
2. **Visual Studio 2022 Build Tools (or Community) + C++ workload**:
   - GUI: Visual Studio Installer -> Build Tools / Community 2022 -> Modify ->
     check **Desktop development with C++** (includes MSVC v143 and a Windows
     SDK). In Individual components also check:
     - **Windows 11 SDK** matching the WDK you will install (for example 10.0.26100)
     - **Windows Driver Kit Build Tools** (under SDKs, libraries, and frameworks)
   - Command line (Build Tools):
     ```powershell
     winget install --id Microsoft.VisualStudio.2022.BuildTools --override "--wait --passive --add Microsoft.VisualStudio.Workload.VCTools --includeRecommended"
     ```
   - To add the driver component to an existing VS 2022 instance, run this
     from an **elevated** PowerShell (VS Installer will not need a reboot):
     ```powershell
     & "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer\vs_installer.exe" modify `
       --installPath "C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools" `
       --add Component.Microsoft.Windows.DriverKit.BuildTools --passive --norestart
     ```
     Without this component MSBuild stops with
     `MSB8020: The build tools for WindowsUserModeDriver10.0 ... cannot be found`,
     even when the standalone WDK is installed. `scripts\build-driver.ps1`
     detects that specific failure and automatically uses the direct
     `cl.exe`/`link.exe` fallback instead, so the component is optional for
     building the driver on this PC.
3. **Windows 11 WDK** (same or newer SDK version than the one installed):
   - Download: <https://learn.microsoft.com/windows-hardware/drivers/download-the-wdk>
     (the WDK download page includes the matching Visual Studio extension and
     SDK links), or `winget install --id Microsoft.WindowsWDK.10.0.26100`.
   - `winget` installs the standalone WDK (headers, libraries, tools such as
     Stampinf, Inf2Cat and devcon) but may not register the driver platform
     toolset in an already-installed VS Build Tools instance. If
     `scripts\check-prereqs.ps1` reports `Driver toolset` missing, add the
     **Windows Driver Kit Build Tools** component from step 2.
   - If `scripts\check-prereqs.ps1` reports missing `hidport.h`,
     `inf2cat.exe` or `signtool.exe`, re-run `wdksetup.exe` from the WDK
     download and make sure the WDK tools are selected.
4. **Verify**:
   ```powershell
   powershell -ExecutionPolicy Bypass -File scripts\check-prereqs.ps1
   ```
   It reports Windows build, Secure Boot, test signing state, .NET SDK/runtime,
   MSBuild, the `WindowsUserModeDriver10.0` driver toolset, WDK headers,
   Inf2Cat, signtool, devcon and whether the client and driver are built. It
   changes nothing.

## 2. Build the client and run the self-tests

```powershell
powershell -ExecutionPolicy Bypass -File scripts\build-client.ps1
dotnet run --project tests\ProtocolTests -c Release
```

- Outputs:
  `client\bin\Release\net10.0-windows\VirtualWheelClient.exe` (v2.0.0, product
  "G920 Virtual Racing Wheel") and
  `service\bin\Release\net10.0-windows\VirtualWheelService.exe` (the game
  visibility helper described below). The first restore downloads the
  `System.IO.Ports` NuGet package, so the first build needs network/NuGet
  access; afterwards it works offline.
- `ProtocolTests` is a dependency-free console app that checks the iBus
  parser (split reads, garbage, bad checksum, truncated frame, back-to-back
  frames), the 9-byte G920 state payload, the 10-byte input report and 20-byte
  control report layouts, steering invert mapping, 8-bit inverted pedal
  mapping, the G920 buttons (default Shift-paddle bits 5 and 6, binding any
  of the 19 buttons, shared channels, active-low/threshold, normalization) and
  the failsafe window. It exits with code 0 and prints `ALL TESTS PASSED`.

## 3. Build the driver

```powershell
powershell -ExecutionPolicy Bypass -File scripts\build-driver.ps1
```

What it does:

1. Finds MSBuild via `vswhere` (or `PATH`) and builds
   `driver\VirtualWheel.vcxproj` for `Release|x64` (use `-Platform ARM64` on an
   ARM64 device, or `-Configuration Debug`, `-Rebuild` if needed).
2. **Direct fallback:** if MSBuild fails because the
   `WindowsUserModeDriver10.0` toolset/component is missing (`MSB8020`), the
   script compiles the same sources directly without MSBuild, using the
   newest installed MSVC toolchain (`cl.exe`, `link.exe`) and the standalone
   WDK 10.0.26100 headers/libraries (`km`, `km\crt`, `um`, `shared`, `ucrt`,
   `Include\wdf\umdf\2.15`, `WdfDriverStubUm.lib`, `mincore.lib`, `ntdll.lib`,
   `OneCoreUAP.lib`) plus `rc.exe`. Output goes to `build\direct\VirtualWheel.dll`
   (the linked DLL exports `FxDriverEntryUm`, the UMDF entry point). This is
   what lets the package build on a PC that has only the standalone WDK.
3. Locates the produced `VirtualWheel.dll`, the stamped `VirtualWheel.inf`
   and (if the WDK Inf2Cat target ran) `VirtualWheel.cat`. With the direct
   fallback the DLL comes from `build\direct` and the catalog is created later
   by `install-driver.ps1`.
4. If MSBuild did not produce a stamped INF, copies `VirtualWheel.inx` to
   `build\stampinf\VirtualWheel.inf` (so the source `.inx` is never modified)
   and runs `stampinf.exe -f <copy> -a amd64 -u 2.15.0 -v 1.0.1.0 -d *` itself
   (tries `x64` as a second spelling; checks that
   `[VirtualWheelMfr.NTamd64.10.0...22000]` is present and no directive still
   uses `$ARCH$` / `$UMDFVERSION$`). Note that Stampinf requires a three-part
   UMDF version (`2.15.0`) and edits the file passed to `-f` in place.
5. Copies the artefacts to `build\driver\VirtualWheel.{inf,dll,cat}` and
   copies `devcon.exe` to `build\tools\devcon.exe`.

Success ends with:

```
Driver package ready in: ...\VirtualWheel\build\driver
```

Common build failures:

| Message | Cause / fix |
| --- | --- |
| `MSB8020 ... build tools for WindowsUserModeDriver10.0 ... cannot be found` | The VS 2022 instance lacks the **Windows Driver Kit Build Tools** component. `build-driver.ps1` automatically falls back to the direct `cl.exe`/`link.exe` build; if that fallback also fails, check the printed compiler errors or add the component via Visual Studio Installer -> Modify -> Individual components, or run the elevated `vs_installer.exe modify ... --add Component.Microsoft.Windows.DriverKit.BuildTools` command from section 1. |
| `MSB4019 ... Microsoft.Cpp.Default.props` or `MSB6004 ... stampinf.exe could not be run` | Visual Studio lacks the C++ workload, or the WDK platform toolset / VS extension is missing. Install per the checklist above. |
| `Cannot open include file: 'hidport.h'` | WDK not installed or does not match the Windows SDK / VS toolset. |
| `Inf2Cat` date error during the MSBuild step | Run `scripts\build-driver.ps1` again or continue: `install-driver.ps1` runs Inf2Cat itself with `/uselocaltime`. |
| Stampinf error about `-a` values | The fallback tries `amd64` then `x64`. If both fail, check the Stampinf output printed by the script and confirm `VirtualWheel.inx` is in `driver\`. |

The WDK build may also try to sign the package with a certificate from an
environment variable; that is optional. `install-driver.ps1` always creates
its own test certificate and signs the catalog explicitly.

## 4. Install the driver (test signing)

> **Before you start:** disable **Secure Boot** in the UEFI/BIOS firmware
> settings if it is enabled. With Secure Boot on, Windows refuses to load
> test-signed drivers. The install script also checks this and stops with an
> explanation.

Close vJoySerialFeeder first (it should not hold COM6 while you test). If a
real Logitech G920 is connected, consider unplugging it during install/tests so
two devices with the same VID/PID do not confuse bindings; the installer will
not overwrite a real G920's OEM registration.

```powershell
powershell -ExecutionPolicy Bypass -File scripts\install-driver.ps1
```

The script self-elevates (UAC). It is safe to re-run; every step is
idempotent. Use `-NoPause` when running unattended.

### First run (test signing is normally off)

1. Checks Windows build >= 22000, Secure Boot state, the staged build output
   and the WDK tools.
2. Reuses or creates a self-signed code-signing certificate
   `CN=DIY Virtual Wheel Test Signing` in `LocalMachine\My` (valid 3 years,
   RSA 2048, SHA-256, Code Signing EKU, DigitalSignature key usage). The
   subject is a project label kept from the earlier generic build.
3. Trusts the certificate in `LocalMachine\Root` and
   `LocalMachine\TrustedPublisher`, and exports the public part to
   `build\certs\VirtualWheelTestSigning.cer`.
4. Copies the build output to a clean `build\package` and rewrites the INF's
   `DriverVer` version to `1.0.<hours since 2025-01-01>.<seconds within the
   hour>`, so every install is a new, higher-ranked driver package (see
   section 7 for why). Then runs
   `Inf2Cat /driver:...\build\package /os:<os-id> /uselocaltime /verbose`
   and signs `VirtualWheel.cat` with
   `signtool sign /v /sm /s My /sha1 <thumbprint> /fd sha256`.
   The OS identifier is auto-detected: on x64 the script tries
   `10_CO_X64`, `10_NI_X64`, `10_GE_X64`, `10_25H2_X64` in that order until
   one works (ARM64 hosts try `10_CO_ARM64`, `10_NI_ARM64`, `10_GE_ARM64`,
   `10_25H2_ARM64`). Override with `-OsId <id>` if needed.
5. Checks the kernel's test-signing state (via
   `NtQuerySystemInformation(SystemCodeIntegrityInformation)`). When test
   signing is not active it runs `bcdedit /set testsigning on` (falling back to
   `bcdedit /set {current} testsigning on`), explains that a reboot is
   required, and exits with **code 3010** (reboot required).
   If bcdedit reports `Access is denied` even though the script is elevated
   and Secure Boot is off, the cause is usually **VBS / Memory integrity
   (HVCI)**, which newer Windows 11 builds use to protect boot settings. The
   script prints the options and stops without changing anything:
   - **Option A (easiest):** Windows Security -> Device security -> Core
     isolation details -> switch **Memory integrity** off, restart Windows,
     then run `scripts\install-driver.ps1` again. The certificate and signed
     catalog already created by the first run are reused.
   - **Option B (keep Memory integrity):** enable test signing from Safe Mode:
     run `msconfig`, Boot tab -> check **Safe boot** (Minimal), restart, open
     an elevated Command Prompt and run `bcdedit /set testsigning on`, then run
     `msconfig` again, clear **Safe boot**, restart Windows normally, and
     re-run `scripts\install-driver.ps1`.
   - `scripts\check-prereqs.ps1` reports whether VBS / Memory integrity is
     currently running.

### Reboot, then run it again

After restarting Windows (a "Test Mode" watermark appears on the desktop),
start the script again:

```powershell
powershell -ExecutionPolicy Bypass -File scripts\install-driver.ps1
```

Now test signing is active. The script re-verifies the certificate/package,
then:

- if no device with hardware ID `root\VirtualWheel` exists:
  `devcon install build\package\VirtualWheel.inf root\VirtualWheel`
- if it already exists: `devcon update build\package\VirtualWheel.inf root\VirtualWheel`
  (falls back to `devcon remove` + `devcon install` if update fails)

and finally polls for up to 20 seconds for both:

- a root-enumerated device whose hardware ID is `root\VirtualWheel` (normally
  `ROOT\HIDCLASS\0001`, since the root enumerator names HID devices
  `ROOT\HIDCLASS\000x`; vJoy is `ROOT\HIDCLASS\0000`) with status `OK`
- at least one HID child in class `HIDClass` with hardware IDs
  `HID\VirtualWheel&Col01`, `HID\VID_046D&UP:0001_U:0004` (joystick),
  `HID\VirtualWheel&Col02`, `HID\VID_046D&UP:FF43_U:0602` (vendor `0x11`) or
  `HID\VirtualWheel&Col03`, `HID\VID_046D&UP:FF43_U:0604` (vendor `0x12`) and
  status `OK`. On Windows 11 all three children normally appear as
  `HID\HIDCLASS&Col01\...`, `...Col02\...` and `...Col03\...`.

Expected success (instance hashes and `oemNN` vary):

```
   OK    Root device: ROOT\HIDCLASS\0001  Status=OK
   OK    HID child:   HID\HIDCLASS&Col01\1&4784345&0&0000  Status=OK
   OK    Device name: G920 Driving Force Racing Wheel for Xbox One
   OK    Driver package: oem56.inf
   OK    HKLM\...\Joystick\OEM\VID_046D&PID_C262 created (Logitech G920 Driving Force Racing Wheel USB)
   OK    HKCU\...\Joystick\OEM\VID_046D&PID_C262 created (Logitech G920 Driving Force Racing Wheel USB)

Installation complete.
```

### DirectInput OEM identity written by the installer

In addition to the HID identity, the script writes the legacy DirectInput OEM
registration under both:

```
HKLM\SYSTEM\CurrentControlSet\Control\MediaProperties\PrivateProperties\Joystick\OEM\VID_046D&PID_C262
HKCU\SYSTEM\CurrentControlSet\Control\MediaProperties\PrivateProperties\Joystick\OEM\VID_046D&PID_C262
```

with `OEMName = Logitech G920 Driving Force Racing Wheel USB`, `OEMData = 43
00 08 10 12 00 00 00` (driving device), `Version = 1`, the ownership marker
`VirtualWheel = 1`, axes `Axes\0` (Wheel), `Axes\2` (Accelerator), `Axes\5`
(Brake), `Axes\6` (Clutch) and `Buttons\0..18` (all 19 G920 buttons). No
`OEMForceFeedback` key is written.

Rules the script follows:

- Key absent: created and marked `VirtualWheel=1`.
- Key present and carries `VirtualWheel=1`: updated in place.
- Key present as a **bare Windows-auto-created per-user key** (only
  `OEMName` equal to the G920 product string, no other values, no subkeys):
  completed with the full identity and marked `VirtualWheel=1`. Windows
  creates this bare key per user as soon as a new HID game controller
  enumerates.
- Key present with any other content (for example a real G920 registration
  from Logitech software or a previous proper G920 install): **left unchanged**
  and logged as "already exists (not created by VirtualWheel); left
  unchanged". Uninstall will also leave it unchanged.

If the registry step fails, the script only warns: DirectInput still sees the
wheel by its HID product string, but axis names in some games may differ.
Re-running the script as administrator retries the registry step.

### Game-visibility helper service (`VirtualWheelPresence`)

At the end of `install-driver.ps1` (or separately with
`powershell -ExecutionPolicy Bypass -File scripts\install-service.ps1`) the
script installs a small LocalSystem Windows service from the `service\`
build:

- Service name `VirtualWheelPresence`, display name "Virtual Wheel Game
  Visibility", startup type Automatic, binary
  `"%ProgramFiles%\VirtualWheel\VirtualWheelService.exe" --service`. It
  restarts automatically on failure and is a single small .NET executable
  copied from `service\bin\Release\net10.0-windows` (no NuGet dependencies).
- Why it exists: disabling/enabling the root-enumerated virtual HID device
  requires administrator rights, but the client normally runs as a standard
  user at sign-in. The service owns the PnP presence; the client talks to it
  over the named pipe `\\.\pipe\VirtualWheelPresence` (Authenticated Users may
  read/write the pipe).
- Protocol: the client sends `ACQUIRE` once live Arduino frames have arrived
  and keeps the pipe open; the service enables `root\VirtualWheel` and replies
  `OK ENABLED`. On Disconnect/exit the client sends `RELEASE`, the service
  disables the device (`OK DISABLED`) and the pipe closes. If the client
  crashes, is killed, or closes the pipe without `RELEASE`, the service
  disables the device in its handler cleanup. `PING`/`STATUS` are diagnostic.
- At service start it disables the device, so after a reboot the G920 is not
  visible to games until the client connects to the Arduino. At service stop
  it disables the device again.
- While the device is disabled (`ROOT\HIDCLASS\000x`, problem code 22
  `CM_PROB_DISABLED`), Windows removes its three HID children; `joy.cpl`,
  DirectInput and games do not enumerate the G920. Enabling it brings back the
  same device and children without reinstalling anything.
- While the client still wants a connection but serial frames merely stop
  arriving (failsafe), the service keeps the device enabled deliberately: all
  axes/buttons are held neutral instead of the wheel vanishing from the game.
- If the helper service is not installed at all, the client logs
  "Visibility helper unavailable ... falling back to an always-visible wheel"
  and keeps working like before (wheel always visible, neutral failsafe).
  Install/update the helper with `scripts\install-service.ps1` to enable
  hide-on-disconnect. If the helper is installed but currently stopped or not
  yet listening, the client keeps retrying (status "Not exposed - the Virtual
  Wheel visibility helper service is not running") and exposes the wheel as
  soon as the service is running again. Service activity is logged to
  `%ProgramData%\VirtualWheel\service.log`.

`install-driver.ps1` stops the helper (and any running client) before updating
the driver and reinstalls/starts it afterwards, so the device is enabled during
the driver update check. `uninstall-driver.ps1` removes the helper first.

### Verify by hand

```powershell
# Root device (hardware ID root\VirtualWheel)
Get-PnpDevice -Class HIDClass -PresentOnly | Where-Object {
    (Get-PnpDeviceProperty -InstanceId $_.InstanceId -KeyName 'DEVPKEY_Device_HardwareIds').Data -contains 'root\VirtualWheel'
} | Format-List FriendlyName, Status, InstanceId

# HID children (hardware ID HID\VirtualWheel*)
Get-PnpDevice -Class HIDClass -PresentOnly | Where-Object {
    $hw = (Get-PnpDeviceProperty -InstanceId $_.InstanceId -KeyName 'DEVPKEY_Device_HardwareIds').Data
    @($hw | Where-Object { $_ -like 'HID\VirtualWheel*' }).Count -gt 0
} | Format-Table Status, InstanceId, FriendlyName

# OEM keys (both hives)
foreach ($h in 'HKLM:','HKCU:') {
    $p = $h + '\SYSTEM\CurrentControlSet\Control\MediaProperties\PrivateProperties\Joystick\OEM\VID_046D&PID_C262'
    if (Test-Path $p) {
        $v = Get-ItemProperty $p
        "$h OEMName='$($v.OEMName)' VirtualWheel=$($v.VirtualWheel)"
    } else { "$h missing" }
}
```

The root device's FriendlyName is **G920 Driving Force Racing Wheel for Xbox
One**. Its three HID children appear in Device Manager under **Human Interface
Devices** as:

- `HID\HIDCLASS&Col01\...` - "HID-compliant game controller" (the G920
  joystick; this is what `joy.cpl` / DirectInput / games use)
- `HID\HIDCLASS&Col02\...` - "HID-compliant vendor-defined device" (vendor
  report `0x11`; the client writes its control report here)
- `HID\HIDCLASS&Col03\...` - "HID-compliant vendor-defined device" (vendor
  report `0x12`; ignored)

Manual checks:

- `joy.cpl` ("Set up USB game controllers"): right after install with the
  helper service running and the client not yet connected, the G920 should
  **not** be listed (device disabled, hidden from games). Start the client and
  let it receive frames: **Logitech G920 Driving Force Racing Wheel USB** then
  appears (OEM name; if the OEM key was left from a real G920 or could not be
  written, the HID product string **G920 Driving Force Racing Wheel for Xbox
  One** appears). Open Properties -> Test: X (Wheel) follows the wheel; Y
  (Accelerator) and Rz (Brake) follow the pedals; Slider (Clutch) stays at its
  released end unless `ClutchChannel` is configured; by default buttons 6 and 5
  light when CH8/CH9 shift joysticks are pushed (use **Buttons...** in the
  client to bind any of the 19 buttons to any channel). If serial frames stop
  while the client is still connected the device stays visible and neutral
  (X centred, pedals
  released, no buttons). Clicking Disconnect or closing the client makes the
  wheel disappear from `joy.cpl`/games again. Note that Windows' DirectInput
  test tab may label axes by their DirectInput names: X/axis 1 = steering,
  Y/axis 2 = accelerator, Rz = brake, Slider = clutch - the same mapping a
  real G920 produces.
- Start `client\bin\Release\net10.0-windows\VirtualWheelClient.exe`, make sure
  the "Virtual wheel HID" status is green ("Connected - G920 Driving Force
  Racing Wheel for Xbox One (VID_046D, PID_C262) - visible to games") and
  "Arduino serial" turns green once frames arrive (rate around 100 Hz), then
  turn the wheel: the status bar and `joy.cpl` X axis should follow. The
  coloured axis meters show live X steering, Y accelerator, Z brake and Rz
  clutch values; the line below also shows the 19-bit button bitmask (with the
  default bindings `0x0020` = button 6 downshift/paddle left, `0x0010` =
  button 5 upshift/paddle right; other bits appear for custom bindings, up to
  `0x40000` for button 19). While disconnected the HID line shows "Hidden -
  virtual wheel not detected by games" in grey.

## 5. Running the client

1. Close **vJoySerialFeeder** (and any serial monitor using `COM6`).
2. Run `client\bin\Release\net10.0-windows\VirtualWheelClient.exe`.
3. The client connects to `COM6` at 115200 baud automatically (unless
   `AutoConnect` is false in `%LocalAppData%\VirtualWheel\settings.json`). The
   virtual G920 is exposed to games only after the first live Arduino frame
   arrives (opening the COM port alone is not enough).
   - "Virtual wheel HID: Connected - G920 Driving Force Racing Wheel for Xbox
     One (VID_046D, PID_C262) - visible to games"
   - "Virtual wheel HID: Hidden - virtual wheel not detected by games" (while
     disconnected, disabled in Device Manager, or before frames arrive)
   - "Virtual wheel HID: Not exposed - ..." (helper service refused or is not
     running properly)
   - "Arduino serial: Connected - COM6 @ 115200 baud (8N1, iBus)"
   - Frame rate around 100 Hz, Bad bytes normally 0 (a few during connect are
     harmless).
   - **First frames take a few seconds:** opening COM6 pulses the Arduino's
     DTR auto-reset line, so the board reboots and runs its gyro calibration
     (LED on solid for roughly 5-9 seconds, depending on the board). Keep the
     wheel still during calibration; the frame rate then rises from 0 Hz to
     around 100 Hz and steering starts moving. The client keeps the port open,
     so this happens only once per client start (or reconnect).
4. If steering pulls in the wrong direction, untick "Invert steering
   direction" (or edit `InvertSteering` in `settings.json`).
5. Default mapping: X = CH1 steering; Y = CH2 accelerator (inverted 8-bit
   G920 pedal); Z = CH3 brake (inverted 8-bit G920 pedal); Rz clutch disabled
   by default; buttons 6/5 = CH8 downshift (LB / left paddle) / CH9 upshift
   (RB / right paddle). CH4-CH7 are **not** separate G920 axes because the real G920
   descriptor has no Rx/Ry/Slider; they can still be chosen as the source for
   steering, accelerator, brake, clutch or buttons in
   `%LocalAppData%\VirtualWheel\settings.json` by setting `SteeringChannel`,
   `ThrottleChannel`, `BrakeChannel`, `ClutchChannel` (0-based 0..8;
   `ClutchChannel:-1` disables the clutch), `ButtonBindings` (see below) and
   optionally `InvertSteering`, `InvertThrottle`, `InvertBrake`,
   `InvertClutch`; restart the client after editing. Deadband/expo/curve
   shaping is not implemented.
6. **Bind all 19 G920 buttons:** click **Buttons...** to open the
   **G920 Button Bindings** dialog. Each row is labelled with the original
   Logitech G920 button name and its number in brackets: A (1), B (2), X (3),
   Y (4), RB - right paddle (5), LB - left paddle (6), Menu (7), View (8),
   RSB - right stick (9), LSB - left stick (10), Xbox (11), Reverse -
   shifter (12), Gear 1 (13) through Gear 6 (18), and Reverse alt. / unused
   (19). The D-pad is a hat and is not one of these buttons. Each button
   (G920 button N = DirectInput button N-1) can be set to `(not bound)` or to
   any iBus channel `CH1..CH9`, with an **Active low** checkbox (invert the
   raw channel; press when `65535 - raw >= Threshold`) and a **Threshold**
   (1..65535, default 32768; without inversion press when `raw >= Threshold`).
   Several buttons may share one channel, and unbound buttons always stay
   released. The **Live** column shows `pressed`/`released` (or `unbound`)
   from the current output state. **Reset defaults** restores CH8 ->
   button 6 (LB/left paddle) and CH9 -> button 5 (RB/right paddle), not
   inverted, threshold 32768; **Clear all** unbinds every button. **OK**
   applies the bindings on the next serial frame, saves them immediately and
   logs the list; **Cancel** discards the edits. The names are display labels
   only: the stored list still uses numeric buttons 1..19, so existing
   settings files keep working. Button 12 is where G920 hardware reports the
   shifter's Reverse gear; button 19 is a spare bit (Logitech's older shifter
   table lists Reverse as 19), so both are bindable and the labels have
   tooltips explaining this. The same list is stored as `ButtonBindings` in
   `%LocalAppData%\VirtualWheel\settings.json`, e.g.
   `{ "Button": 1, "Channel": 3, "Invert": true, "Threshold": 32768 }` binds
   A (G920 button 1) to CH4 active-low. Settings files from older versions
   without `ButtonBindings` keep the two default paddle bindings.
7. Minimizing hides the window to the notification area; double-click the
   tray icon to restore. Use the tray menu -> **Exit** to quit. Closing the
   window also exits. Settings (port, steering invert, button bindings) are
   saved on exit and whenever you press OK in the Buttons dialog.
   **Disconnect** or exiting tells the helper service to disable the virtual
   wheel: games/DirectInput stop detecting it until the client connects and
   receives live frames again. If the client crashes or is killed, the helper
   sees the pipe close and disables the device as well.
8. Tick **Start with Windows** to launch the client automatically at sign-in.
   It creates a per-user shortcut named `G920 Virtual Racing Wheel.lnk` in
   `%APPDATA%\Microsoft\Windows\Start Menu\Programs\Startup` whose target is
   the client exe and whose arguments are `--minimized`. With
   `MinimizeToTray` true the startup launch stays hidden in the notification
   area; with it false the window starts minimized in the taskbar. Untick the
   checkbox to remove the shortcut. No administrator rights are needed. To
   test it immediately, launch that shortcut from the Startup folder.
9. In the game, look for **Logitech G920 Driving Force Racing Wheel USB**
   (or the G920 entry if the game has a predefined profile). If manual
   binding is available: steering = X, throttle = Y, brake = Rz, clutch =
   Slider (only if you configured `ClutchChannel`), and by default upshift =
   button 5, downshift = button 6. If you changed **Buttons...**, bind the
   game to the G920 button numbers you assigned there. Any action not mapped
   here (the hat and any unbound buttons) still comes from the keyboard. See
   [COMPATIBILITY.md](COMPATIBILITY.md).

### Forza / games that reject test signing

Some Forza titles refuse to launch while Windows test signing is active.
After the driver is installed and working, try:

```powershell
bcdedit /set testsigning off
```

then restart Windows. The already-installed UMDF driver package keeps loading
with test signing off because the test certificate is already trusted in the
machine stores. Verified in this workspace: after switching test signing off
and rebooting, the `ROOT\HIDCLASS\0001` device and its three HID children
stayed OK, the client still connected to the G920 control collection, and COM6
kept delivering Arduino frames (about 74 Hz). Forza's own launch behavior was
not tested here.

- While test signing is off, **other test-signed drivers on the PC will not
  load**.
- If the virtual wheel stops working after the reboot (for example Code 52 or
  device missing), turn test signing back on with `bcdedit /set testsigning on`
  and restart, or run `scripts\install-driver.ps1` again.
- `scripts\uninstall-driver.ps1 -DisableTestSigning` does the same switch-off
  as part of uninstall.

## 6. Production signing (optional, instead of test signing)

The local certificate + test signing path is intended for your own PC only.
A PC with Secure Boot enabled, or other users' PCs, need a properly signed
package:

1. Obtain an **EV code-signing certificate** for a registered organisation.
2. Create a hardware dev centre account, sign the **attestation** submission
   (or HLK/WHQL if you want full certification) and upload the `.cab` built
   from `VirtualWheel.inf`, `VirtualWheel.dll` and a catalog created by
   Inf2Cat. Microsoft returns a Microsoft-signed catalog.
3. Sign `VirtualWheel.cat` and `VirtualWheel.dll` with your EV certificate
   using the same names; keep `CatalogFile=VirtualWheel.cat`.
4. Then `devcon install` / `pnputil /add-driver ... /install` works without
   test signing or disabling Secure Boot, and without the Test Mode watermark.

Note: this package advertises itself as a Logitech G920 (Logitech VID/PID,
name and descriptor). That identity is intended for personal/educational DIY
use; a vendor-identity spoof is unlikely to be accepted for attestation and
must not be submitted as a Logitech product. For personal use, test signing is
sufficient.

## 7. Updating after changing the driver or client

- **Client and/or helper service:** rerun `scripts\build-client.ps1` (the
  running client locks the exe/dll; exit it first), then run
  `scripts\install-service.ps1` to update the installed helper files/service,
  then start the client again. No driver reinstall needed. (If you only
  changed the client and not the service, updating the service is optional but
  harmless.)
- **Driver:** rerun `scripts\build-driver.ps1`, then
  `scripts\install-driver.ps1`. The script stops the helper/client, updates
  the driver, and re-runs the helper install so the helper ends up running
  with the new helper build as well. The script re-stages, assigns a new
  package version, re-creates and re-signs the catalog and runs `devcon update`, then
  removes older `virtualwheel.inf` packages from the DriverStore. A reboot is
  normally not required after a driver update, but is required if the old
  driver file is still loaded (the script will report a failed verification if
  so).
  **Why the package version changes:** Windows decides that a package "is
  already imported" from the INF itself, not from the catalog or the DLL. If
  the INF is byte-identical after a rebuild (same `DriverVer` date and
  version), `devcon update` reports `Drivers installed successfully` but keeps
  the old `VirtualWheel.dll` in the DriverStore. Stamping a time-based version
  into `build\package\VirtualWheel.inf` forces Windows to import the new DLL
  and bind it to the device. You can check which binary is installed by
  comparing the SHA-256 of `build\package\VirtualWheel.dll` with
  `C:\Windows\System32\DriverStore\FileRepository\virtualwheel.inf_amd64_*\VirtualWheel.dll`.

- **Updating from the old generic profile (VID 1209:5757, 17-byte report):**
  run `scripts\build-driver.ps1` then `scripts\install-driver.ps1` (and rebuild
  the client). The device hardware ID is unchanged (`root\VirtualWheel`), so
  the installer updates the existing root device and its HID children are
  re-enumerated with the G920 hardware IDs, and the G920 OEM registry identity
  is written. After the update, `joy.cpl` should list the G920 name and
  DirectInput should show 4 axes / 19 buttons instead of the old 7 axes / 16
  buttons. A stale bare HKCU OEM key for `VID_1209&PID_5757` may remain from
  the old profile if the old installer created one; it is harmless and not
  used by the G920 device.

## 8. Uninstall

```powershell
powershell -ExecutionPolicy Bypass -File scripts\uninstall-driver.ps1
```

It self-elevates and:

1. Runs `scripts\uninstall-service.ps1` to stop and remove the
   `VirtualWheelPresence` helper service, its files under
   `%ProgramFiles%\VirtualWheel` and its `%ProgramData%\VirtualWheel` log, and
   stops `VirtualWheelClient` if it is running. (You can also remove just the
   helper with `powershell -ExecutionPolicy Bypass -File scripts\uninstall-service.ps1`
   while keeping the driver.)
2. Removes every root-enumerated device whose hardware ID is
   `root\VirtualWheel` (`ROOT\HIDCLASS\000x`; `devcon remove`, fallback
   `pnputil /remove-device`) and any leftover HID children whose hardware ID
   is `HID\VirtualWheel*` or one of the three G920 collection hardware IDs
   (`HID\VID_046D&UP:0001_U:0004`, `HID\VID_046D&UP:FF43_U:0602`,
   `HID\VID_046D&UP:FF43_U:0604`).
3. Removes the DirectInput OEM identity under `VID_046D&PID_C262` in HKLM and
   HKCU **only if it carries the `VirtualWheel` marker value**. A registration
   not created by this installer (for example a real G920's) is reported as
   "was not created by VirtualWheel; left unchanged".
4. Finds `oemNN.inf` packages whose original name is `VirtualWheel.inf` in
   `pnputil /enum-drivers` output and deletes them with
   `pnputil /delete-driver oemNN.inf /uninstall /force` (fallback without
   `/uninstall`).
5. Removes every certificate with subject `CN=DIY Virtual Wheel Test Signing`
   from `LocalMachine\Root`, `TrustedPublisher` and `My`, and deletes
   `build\certs`. Keep the certificate with `-KeepCertificate`.
6. Leaves test signing enabled unless you pass `-DisableTestSigning`
   (`bcdedit /set {current} testsigning off`, reboot required). It stays on
   because other test-signed drivers on the PC might need it; switch it off
   if you no longer need it.

`build\`, `client\bin\obj` and `%LocalAppData%\VirtualWheel\` (settings and
optional `crash.log`) can be deleted manually afterwards.

## 9. Troubleshooting

| Symptom | What to check / do |
| --- | --- |
| `install-driver.ps1` stops with "Secure Boot is ENABLED" | Disable Secure Boot in UEFI firmware settings, then re-run. `Confirm-SecureBootUEFI` requires elevation, which the script has. |
| First install exits with code 3010 | Expected: test signing was just enabled. Reboot Windows, then run the script again. |
| `bcdedit` fails with "An error has occurred setting the element data. Access is denied." | The session is elevated and Secure Boot is off, but VBS / Memory integrity (HVCI) is running and blocks the BCD change. Turn Memory integrity off in Windows Security -> Device security -> Core isolation details and reboot, or enable test signing from Safe Mode (`msconfig` -> Safe boot Minimal -> elevated `bcdedit /set testsigning on` -> clear Safe boot -> reboot). Then run `scripts\install-driver.ps1` again; the existing certificate and catalog are reused. |
| `bcdedit` fails with "The value is protected by Secure Boot policy..." | Secure Boot is still enabled in firmware. Disable it in UEFI settings, boot Windows, then re-run the script. |
| Device shows Code 52 ("Windows cannot verify the digital signature...") | Test signing is not active (reboot after enabling, or Secure Boot is on), or the catalog was not signed correctly. Check with `scripts\check-prereqs.ps1`; verify the `signtool sign` step succeeded; check that the certificate in `LocalMachine\Root` and `TrustedPublisher` matches the thumbprint used for signing. If this happens right after you switched test signing off for a Forza test, re-enable test signing (`bcdedit /set testsigning on` + reboot) or reinstall. |
| Forza will not launch / exits immediately while test signing is on | Switch test signing off (`bcdedit /set testsigning off`), reboot, verify the wheel still appears in `joy.cpl`; see section 5. Remember other test-signed drivers stop loading. |
| Device is missing / "not found" after install | Check `devcon` output and `%windir%\INF\setupapi.dev.log`. Verify with `Get-PnpDevice -Class HIDClass -PresentOnly` and the hardware-ID checks in section 4 (root device: hardware ID `root\VirtualWheel`, normally `ROOT\HIDCLASS\000x`; HID children: hardware ID `HID\VirtualWheel*`); look in Event Viewer -> Applications and Services Logs -> Microsoft -> Windows -> UserModeDriverFramework -> Operational for WUDFHost/driver load errors. |
| Installer prints "already exists (not created by VirtualWheel); left unchanged" for the OEM key | An existing `VID_046D&PID_C262` OEM registration without our marker is present (usually a real G920 / Logitech software). The installer deliberately leaves it untouched; DirectInput will use that registration. If it belongs to a real G920 and causes wrong axis names, unplug/remove the real wheel's registration manually, or test on a PC without Logitech software. |
| Client: "Virtual wheel HID: Not found - install the virtual wheel driver" or log "Virtual wheel HID control collection not found (looking for VID_046D&PID_C262, usage page 0xFF43 usage 0x0602)" | The driver is not installed/started, or `Col02` (`HID\HIDCLASS&Col02\...`, vendor `0x11`) is missing. Check Device Manager for the three children and the root G920 device; run `scripts\check-prereqs.ps1`. The client retries every second. Also make sure the client is the current G920 build (the old generic client looked for VID 1209:5757). |
| Client: "Writing the wheel report failed: The parameter is incorrect (error 87)" | The client and driver report sizes do not match, or the client opened the wrong collection. The G920 client must write a 20-byte control report (Report ID `0x11` + 19 bytes) to `Col02` (usage page `0xFF43`, usage `0x0602`, output report length 20). Rebuild the client (`scripts\build-client.ps1`) and driver (`scripts\build-driver.ps1`, `scripts\install-driver.ps1`) so both are current. |
| `joy.cpl` shows "DIY Virtual Racing Wheel" or 7 axes (X/Y/Z/Rx/Ry/Rz/Slider) / 16 buttons | The old generic driver build is still bound. Rerun `scripts\build-driver.ps1` and `scripts\install-driver.ps1`; the new package gets a new `DriverVer` and replaces the old one. Check that three HID children exist and that the client is the G920 build. |
| `joy.cpl` shows "Logitech G920 Driving Force Racing Wheel USB" but only 4 axes (X/Y/Z/Rz in joy.cpl or X/Y/Rz/Slider in DirectInput) | That is expected - the real G920 has 4 axes. Brake is DirectInput Rz and clutch is DirectInput Slider; X steering, Y accelerator. |
| Rebuilt the driver but the old behaviour persists | `devcon update` reported `Drivers installed successfully` while `setupapi.dev.log` says `Driver package ... is already imported` and `Driver package already imported as 'oemNN.inf'`. Windows reuses the stored package when the INF is unchanged, so the old `VirtualWheel.dll` stays installed. Current `install-driver.ps1` avoids this by assigning a new time-based `DriverVer` version on every run and cleaning up old packages; if you installed manually, run `pnputil /delete-driver oemNN.inf /uninstall /force` and install again. |
| HID child appears but with a yellow mark, or Code 10/39 | Look at the UMDF Operational log. Reinstall with `install-driver.ps1`; if the DLL is still locked, reboot and rerun. Make sure `VirtualWheel.dll` in the package is the x64 (or ARM64) build for this OS. |
| `devcon.exe was not found` | The WDK did not install DevCon under `Windows Kits\10\Tools` or `\bin`. Install/repair the WDK, or copy `devcon.exe` (WDK tools) into `build\tools\devcon.exe` and rerun. |
| `Inf2Cat` fails with "DriverVer set to a date in the future" | The script already passes `/uselocaltime`. If it still fails, check the system clock/time zone and rebuild the driver so Stampinf stamps today's date. |
| `Inf2Cat` rejects the OS list | The script automatically tries `10_CO_X64`, `10_NI_X64`, `10_GE_X64`, `10_25H2_X64` (or the `*_ARM64` equivalents) and stops only if all fail. Make sure the WDK and SDK are from the same Windows 11 WDK release, that the INF targets `NTamd64.10.0...22000` / `NTarm64.10.0...22000`, and check the Inf2Cat output printed above the error. You can also force one identifier with e.g. `-OsId 10_NI_X64`. |
| `signtool` fails with "No certificates were found that meet all the given criteria" | The certificate was not created in `LocalMachine\My` (needs elevation) or its private key is missing/expired. Delete `CN=DIY Virtual Wheel Test Signing` certificates and re-run; or run the script from an elevated 64-bit PowerShell. |
| Client: "cannot open COM6 because it is in use" | Close vJoySerialFeeder or any other program using COM6 (Arduino IDE Serial Monitor, PuTTY, another terminal). The client retries every second. |
| Client: "cannot open COM6: ... does not exist" | Wrong port or Arduino not plugged in / driver not enumerated. Pick the port in the drop-down and click Refresh, or change `ComPort`. |
| Rate is 0 Hz / failsafe warning stays on | The port opens but no checksum-valid frames arrive. Opening the port resets the Arduino via DTR; allow 5-9 seconds for the LED to stay on during gyro calibration and then turn off. If it still stays at 0 Hz: the LED blinking every 250 ms means `setupMPU()` failed (MPU-6050 not answering on I2C: SDA=A4, SCL=A5, VCC, GND); LED permanently off with no data points to Arduino TX -> CH340 RX wiring or the board not running the sketch. A few bad bytes at connect are normal; continuous bad bytes means wrong baud/port or wrong firmware. |
| Steering is mirrored | Untick "Invert steering direction" in the client (or set `InvertSteering` to `false`). |
| Accelerator, brake or clutch moves the wrong way | Set `InvertThrottle`, `InvertBrake` or `InvertClutch` to `true` in `%LocalAppData%\VirtualWheel\settings.json` and restart the client. The client already converts logical pedal values to the G920's inverted 8-bit raw byte, so DirectInput values rise when a pedal is pressed; check in `joy.cpl` before changing game-side inversion. |
| Clutch stays released / Slider axis never moves | Expected by default: `ClutchChannel` is `-1` (disabled). Set `"ClutchChannel": 3` (for CH4) or another 0..8 channel in `settings.json` and restart. CH2/CH3 are already used by accelerator/brake by default. |
| Y or Z follows the wrong channel | Edit `ThrottleChannel` (default 1 = CH2) or `BrakeChannel` (2 = CH3) in `settings.json` and restart. Channels are 0-based, 0..8. To use CH4-CH7 as an extra source, point one of `SteeringChannel`, `ThrottleChannel`, `BrakeChannel` or `ClutchChannel` at it - they are not exposed as separate G920 axes. |
| Shift paddles do not press buttons | By default CH8/CH9 map to G920 buttons 6/5 when their raw value is >= 32768 (the firmware sends 0 or 65535). Open **Buttons...** and check buttons 6 and 5 are bound to CH8/CH9 (or **Reset defaults**); the dialog's **Live** column shows whether each button sees the channel as pressed. The client's `Buttons:` bitmask should show `0x0020` downshift/left paddle and `0x0010` upshift/right paddle; if it stays 0 the firmware is not triggering the shift threshold on the joystick Y pins. In DirectInput the buttons are numbered 0-based, so G920 button 6 = DirectInput index 5 and button 5 = index 4. |
| A custom-bound G920 button does nothing in a game | Check the button is bound in **Buttons...** (not `(not bound)`), that the serial stream is live, and that the dialog's **Live** column switches to `pressed`. Without `Active low`, the raw channel must be `>= Threshold`; with `Active low` it must be `<= 65535 - Threshold` (for threshold 32768, raw `<= 32767`). The client's `Buttons:` bitmask uses bit `N-1` for G920 button N. Remember DirectInput numbers buttons from 0, so G920 button N appears as DirectInput button N-1, and many games show buttons 1-based (matching the G920 number). If the game still does not react, bind that control manually in the game's controller settings and confirm it in `joy.cpl`. |
| Throttle/brake/joystick inputs twitch or drift at rest | The Arduino analog pins (accelerator, brake, joystick inputs) are mapped raw with no deadzone. A floating/unconnected input or missing pull-down resistor produces noisy ADC readings. Check the FSR/joystick wiring and pull-downs; if the hardware is fine, bind the game with a small deadzone. |
| Steering drifts or does not reach full lock | That is the firmware's gyro integration and steering limits (game-limit pins/modes), not the client: the client passes CH1 through linearly. Use the firmware reset button (D2) as before. |
| Game does not list the wheel | See [COMPATIBILITY.md](COMPATIBILITY.md): some games only use XInput; check that the game has DirectInput wheel support and look for "Logitech G920 Driving Force Racing Wheel USB" / "G920" in its controller settings. |
| `joy.cpl` shows the wheel but X does not move | The client must be running and receiving serial frames. Without live serial frames the state stays neutral/failsafe by design (X 32767, pedals released); with the helper service installed and no connection the wheel is hidden entirely. |
| `joy.cpl` / games never show the G920 even while the client runs | Check the client's "Virtual wheel HID" line. "Hidden - virtual wheel not detected by games" means no live Arduino stream has arrived yet (or you clicked Disconnect): verify COM6, frames/rate > 0 Hz. "Not exposed - ..." means the helper service refused: check `Get-Service VirtualWheelPresence` and `%ProgramData%\VirtualWheel\service.log`. "Visibility helper unavailable ... falling back to an always-visible wheel" means the service is not installed: run `scripts\install-service.ps1`. If it says "Not exposed - the Virtual Wheel visibility helper service is not running", the helper is installed but stopped: start it (`Start-Service VirtualWheelPresence`) or rerun `scripts\install-service.ps1`; the client retries automatically. If the HID line says "Not found - install the virtual wheel driver" while the device is disabled (problem code 22), the helper disabled it because the client is not connected — click Connect or start the client with live frames. |
| The G920 is still listed in `joy.cpl` after clicking Disconnect | Check `Get-Service VirtualWheelPresence` is Running and `%ProgramData%\VirtualWheel\service.log`. If the service is missing/stopped, the client falls back to an always-visible wheel (the log line says "Visibility helper unavailable"); run `scripts\install-service.ps1`. Also check that the client is the current build (the status line should include "visible to games" when connected and show "Hidden ..." on Disconnect). |
| Stuck disabled device / "This device is disabled. (Code 22)" in Device Manager | Expected while the client is disconnected: the helper service disables `root\VirtualWheel` on purpose. It re-enables when the client connects and receives live Arduino frames. If you want the wheel always visible (old behaviour), stop and remove the helper with `scripts\uninstall-service.ps1` (or temporarily `pnputil /enable-device "ROOT\HIDCLASS\0001"` as administrator; the service re-disables it on next start/RELEASE unless stopped). |
| Service won't start / "VirtualWheelPresence" missing after driver install | Rebuild with `scripts\build-client.ps1` (builds `service\...\VirtualWheelService.exe`), then run `scripts\install-service.ps1` (self-elevates). Check `%ProgramData%\VirtualWheel\service.log` for the reason. Install order is: build client+service -> build/install driver -> install helper; `install-driver.ps1` does the helper step automatically when the service build exists. |
| "Test Mode" watermark | Expected with test signing. It disappears when test signing is switched off (`bcdedit /set testsigning off` + reboot, or `uninstall-driver.ps1 -DisableTestSigning` + reboot) or when using a production-signed package. |

Useful log locations:

- `%windir%\INF\setupapi.dev.log` - device installation detail.
- Event Viewer -> Applications and Services Logs -> Microsoft -> Windows ->
  UserModeDriverFramework -> Operational - UMDF host/driver start failures.
- Event Viewer -> Windows Logs -> System - PnP and driver load errors
  (Code 52, Code 39, ...).
- `%LocalAppData%\VirtualWheel\crash.log` - unexpected client exceptions.
- `%LocalAppData%\VirtualWheel\settings.json` - client settings.
