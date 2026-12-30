param(
    [switch]$Elevated,
    [switch]$SkipSecureBootCheck,
    [string]$OsId = '',
    [switch]$NoPause
)

# Installs the VirtualWheel UMDF 2 HID minidriver on this PC using a locally
# created, self-signed test certificate.
#
# What it does (all idempotent):
#   1. Checks Windows 11 (build 22000+), Secure Boot and administrator rights.
#   2. Creates (or reuses) a code-signing certificate in LocalMachine\My and
#      trusts it in LocalMachine\Root and LocalMachine\TrustedPublisher.
#   3. Copies build\driver to build\package, runs Inf2Cat and signs
#      VirtualWheel.cat with signtool.
#   4. Switches on test signing (bcdedit) if it is not active yet. The first
#      run normally stops here and asks for a reboot (exit code 3010).
#   5. After the reboot, re-run this script: it installs/updates the
#      root\VirtualWheel device with devcon and verifies the HID device.
#
# Requirements: build\driver must contain VirtualWheel.inf + VirtualWheel.dll
# (run scripts\build-driver.ps1 first), and the WDK tools Inf2Cat, signtool
# and devcon must be available.

$ErrorActionPreference = 'Stop'

function Test-Administrator {
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object Security.Principal.WindowsPrincipal($identity)
    return $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
}

# ---------------------------------------------------------------------------
# Self-elevation
# ---------------------------------------------------------------------------
if (-not (Test-Administrator)) {
    if ($Elevated) {
        Write-Host 'ERROR: could not obtain administrator rights.' -ForegroundColor Red
        exit 1
    }

    $argList = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', "`"$PSCommandPath`"", '-Elevated')
    if ($SkipSecureBootCheck) { $argList += '-SkipSecureBootCheck' }
    if ($OsId) { $argList += @('-OsId', "`"$OsId`"") }
    if ($NoPause) { $argList += '-NoPause' }

    Write-Host 'Requesting administrator rights (a UAC prompt will appear)...' -ForegroundColor Cyan
    # Relaunch with 64-bit PowerShell even if this session is 32-bit.
    $psExe = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
    if ([Environment]::Is64BitOperatingSystem -and -not [Environment]::Is64BitProcess) {
        $psExe = Join-Path $env:SystemRoot 'Sysnative\WindowsPowerShell\v1.0\powershell.exe'
    }
    try {
        $proc = Start-Process -FilePath $psExe -Verb RunAs -ArgumentList $argList -Wait -PassThru
    }
    catch {
        Write-Host ('ERROR: elevation was cancelled or refused: ' + $_.Exception.Message) -ForegroundColor Red
        exit 1
    }
    exit $proc.ExitCode
}

$root = Split-Path -Parent $PSScriptRoot
$stage = Join-Path $root 'build\driver'
$packageDir = Join-Path $root 'build\package'
$certDir = Join-Path $root 'build\certs'
$toolsStage = Join-Path $root 'build\tools'
$kitsRoot = Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Windows Kits\10'

$certSubject = 'CN=DIY Virtual Wheel Test Signing'
$deviceHwid = 'root\VirtualWheel'
$wheelFriendlyName = 'G920 Driving Force Racing Wheel for Xbox One'
# DirectInput OEM identity for the spoofed G920 (VID 046D / PID C262). Keys
# created here carry a 'VirtualWheel' value so uninstall only removes keys that
# this installer created and leaves a real Logitech G920's registration alone.
$oemRelPath = 'System\CurrentControlSet\Control\MediaProperties\PrivateProperties\Joystick\OEM\VID_046D&PID_C262'
$oemName = 'Logitech G920 Driving Force Racing Wheel USB'
# The root bus enumerator names root HID devices ROOT\HIDCLASS\000x (for
# example vJoy is ROOT\HIDCLASS\0000); the hardware ID is root\VirtualWheel.
$rootInstancePattern = 'ROOT\HIDCLASS\*'

if (-not $OsId) {
    # Try OS identifiers from oldest to newest; a given WDK normally knows all
    # of these, but newer WDKs may drop the oldest or older WDKs lack the newest.
    if ($env:PROCESSOR_ARCHITECTURE -eq 'ARM64') {
        $osCandidates = @('10_CO_ARM64', '10_NI_ARM64', '10_GE_ARM64', '10_25H2_ARM64')
    }
    else {
        $osCandidates = @('10_CO_X64', '10_NI_X64', '10_GE_X64', '10_25H2_X64')
    }
}
else {
    # An explicit -OsId (even a comma-separated list) is passed through as-is.
    $osCandidates = @($OsId)
}

# ---------------------------------------------------------------------------
# Helpers
# ---------------------------------------------------------------------------
function Finish {
    param([int]$Code = 0)
    if ($Elevated -and -not $NoPause) {
        Write-Host ''
        [void](Read-Host 'Press Enter to close this window')
    }
    exit $Code
}

function Write-Step {
    param([string]$Text)
    Write-Host ''
    Write-Host ("== " + $Text) -ForegroundColor Cyan
}

function Write-Ok {
    param([string]$Text)
    Write-Host ("   OK    " + $Text) -ForegroundColor Green
}

function Write-Warn {
    param([string]$Text)
    Write-Host ("   WARN  " + $Text) -ForegroundColor Yellow
}

function Write-Err {
    param([string]$Text)
    Write-Host ("   ERROR " + $Text) -ForegroundColor Red
}

function Invoke-Native {
    param(
        [string]$FilePath,
        [string[]]$Arguments = @()
    )
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $lines = @(& $FilePath @Arguments 2>&1 | ForEach-Object { "$_" })
        $code = $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $previous
    }
    return [pscustomobject]@{
        ExitCode = $code
        Output   = ($lines -join [Environment]::NewLine)
    }
}

function Find-KitTool {
    param([string]$Name)
    foreach ($sub in @('bin', 'Tools')) {
        $kitDir = Join-Path $kitsRoot $sub
        if (-not (Test-Path -LiteralPath $kitDir)) { continue }
        $hits = @(Get-ChildItem -LiteralPath $kitDir -Recurse -File -Filter $Name -ErrorAction SilentlyContinue)
        if ($hits.Count -eq 0) { continue }
        $x64 = @($hits | Where-Object { $_.FullName -match '\\x64\\' } | Sort-Object FullName -Descending)
        if ($x64.Count -gt 0) { return $x64[0].FullName }
        return ($hits | Sort-Object FullName -Descending | Select-Object -First 1).FullName
    }
    return $null
}

function Get-DeviceHardwareIds {
    param([string]$InstanceId)
    try {
        return @((Get-PnpDeviceProperty -InstanceId $InstanceId -KeyName 'DEVPKEY_Device_HardwareIds' -ErrorAction Stop).Data)
    }
    catch {
        return @()
    }
}

# Finds the root-enumerated VirtualWheel device(s): ROOT\HIDCLASS\000x (or the
# legacy ROOT\VIRTUALWHEEL\* spelling) whose hardware ID is root\VirtualWheel.
function Get-WheelRootDevices {
    $found = @()
    $candidates = @(Get-PnpDevice -ErrorAction SilentlyContinue |
        Where-Object { $_.InstanceId -like $rootInstancePattern -or $_.InstanceId -like 'ROOT\VIRTUALWHEEL\*' })
    foreach ($candidate in $candidates) {
        $hw = @(Get-DeviceHardwareIds -InstanceId $candidate.InstanceId)
        $isWheel = ($candidate.FriendlyName -eq $wheelFriendlyName) -or
            (@($hw | Where-Object { $_ -ieq $deviceHwid }).Count -gt 0)
        if ($isWheel) { $found += $candidate }
    }
    return $found
}

# Finds the HID children created by the VirtualWheel minidriver. On Windows 11
# each top-level collection of the G920 descriptor becomes its own child:
#   HID\HIDCLASS&Col01\<hash>  hardware IDs HID\VirtualWheel&Col01,
#                              HID\VID_046D&UP:0001_U:0004 (joystick, Report ID 0x01)
#   HID\HIDCLASS&Col02\<hash>  hardware IDs HID\VirtualWheel&Col02,
#                              HID\VID_046D&UP:FF43_U:0602 (vendor, Report ID 0x11)
#   HID\HIDCLASS&Col03\<hash>  hardware IDs HID\VirtualWheel&Col03,
#                              HID\VID_046D&UP:FF43_U:0604 (vendor, Report ID 0x12)
function Get-WheelHidChildren {
    $found = @()
    $candidates = @(Get-PnpDevice -Class HIDClass -ErrorAction SilentlyContinue |
        Where-Object { $_.InstanceId -like 'HID\HIDCLASS*' })
    foreach ($candidate in $candidates) {
        $hw = @(Get-DeviceHardwareIds -InstanceId $candidate.InstanceId)
        $hasVirtualId = @($hw | Where-Object { $_ -like 'HID\VirtualWheel*' }).Count -gt 0
        $isWheel = $hasVirtualId -or @($hw | Where-Object {
            $_ -match '^HID\\VID_046D&UP:0001_U:0004' -or
            $_ -match '^HID\\VID_046D&UP:FF43_U:0602' -or
            $_ -match '^HID\\VID_046D&UP:FF43_U:0604' -or
            $_ -match '^HID\\VID_046D&PID_C262'
        }).Count -gt 0
        if ($isWheel) { $found += $candidate }
    }
    return $found
}

# Writes the DirectInput OEM identity (name, OEMData and axis/button names) for
# VID_046D&PID_C262 under the given registry hive. Returns 'created', 'updated'
# or 'kept' (an existing registration not owned by this installer).
function Register-OemTree {
    param([Microsoft.Win32.RegistryKey]$Hive)

    $existing = $Hive.OpenSubKey($oemRelPath, $false)
    $existed = ($null -ne $existing)
    $owned = $false
    $bareAutoKey = $false
    if ($existed) {
        $owned = ($null -ne $existing.GetValue('VirtualWheel'))
        if (-not $owned) {
            # Windows creates a bare per-user OEM key as soon as a new HID game
            # controller enumerates: only OEMName (the HID product string), no
            # OEMData and no Axes/Buttons/OEMForceFeedback subkeys. That is not
            # a real Logitech driver registration, so complete it with the full
            # G920 identity and mark it as ours. A genuine G920 registration
            # (which has OEMData/axes/buttons/FFB) is left untouched.
            $valueNames = @($existing.GetValueNames())
            $subKeyNames = @($existing.GetSubKeyNames())
            $existingOemName = $existing.GetValue('OEMName')
            if ($valueNames.Count -eq 1 -and $valueNames[0] -eq 'OEMName' -and
                $subKeyNames.Count -eq 0 -and
                ($existingOemName -eq $oemName -or $existingOemName -eq $wheelFriendlyName)) {
                $bareAutoKey = $true
                $owned = $true
            }
        }
        $existing.Close()
    }

    if ($existed -and -not $owned) {
        return 'kept'
    }

    $key = $Hive.CreateSubKey($oemRelPath)
    if (-not $key) { throw "Could not create OEM key HKLM/HKCU\$oemRelPath" }
    try {
        $key.SetValue('OEMName', $oemName, [Microsoft.Win32.RegistryValueKind]::String)
        # 0x43 0x00 0x08 0x10 0x12 0x00 0x00 0x00: game-controller OEMData with
        # DI8DEVTYPE_DRIVING (0x12) as the device type.
        $key.SetValue('OEMData', [byte[]](0x43, 0x00, 0x08, 0x10, 0x12, 0x00, 0x00, 0x00), [Microsoft.Win32.RegistryValueKind]::Binary)
        $key.SetValue('Version', 1, [Microsoft.Win32.RegistryValueKind]::DWord)
        $key.SetValue('VirtualWheel', 1, [Microsoft.Win32.RegistryValueKind]::DWord)

        $axes = @(
            @('0', 'Wheel',       [byte[]](0x01, 0x81, 0x00, 0x00)),
            @('2', 'Accelerator', [byte[]](0x00, 0x00, 0x00, 0x00, 0x01, 0x00, 0x31, 0x00)),
            @('5', 'Brake',       [byte[]](0x00, 0x00, 0x00, 0x00, 0x01, 0x00, 0x32, 0x00)),
            @('6', 'Clutch',      [byte[]](0x00, 0x00, 0x00, 0x00, 0x01, 0x00, 0x35, 0x00))
        )
        foreach ($axis in $axes) {
            $axisKey = $key.CreateSubKey("Axes\" + $axis[0])
            if (-not $axisKey) { continue }
            try {
                $axisKey.SetValue('', $axis[1], [Microsoft.Win32.RegistryValueKind]::String)
                $axisKey.SetValue('Attributes', $axis[2], [Microsoft.Win32.RegistryValueKind]::Binary)
            }
            finally { $axisKey.Close() }
        }

        for ($i = 0; $i -le 18; $i++) {
            $btn = $key.CreateSubKey("Buttons\$i")
            if (-not $btn) { continue }
            try {
                $btn.SetValue('Attributes', [byte[]](0x02, 0x80, 0x00, 0x00), [Microsoft.Win32.RegistryValueKind]::Binary)
            }
            finally { $btn.Close() }
        }
    }
    finally {
        $key.Close()
    }

    if ($existed) { return 'updated' }
    return 'created'
}

# Removes the OEM key from the given hive only when this installer created it.
function Unregister-OemTree {
    param([Microsoft.Win32.RegistryKey]$Hive)

    $key = $Hive.OpenSubKey($oemRelPath, $false)
    if ($null -eq $key) { return 'absent' }
    $owned = $false
    try { $owned = ($null -ne $key.GetValue('VirtualWheel')) } finally { $key.Close() }

    if (-not $owned) { return 'kept' }
    $Hive.DeleteSubKeyTree($oemRelPath, $false)
    return 'removed'
}

# Lists the published driver-store names (oemNN.inf) of every imported
# virtualwheel.inf package, including stale builds left behind by earlier
# installs.
function Get-PublishedWheelDriverPackages {
    $published = @()
    $r = Invoke-Native -FilePath 'pnputil.exe' -Arguments @('/enum-drivers')
    if ($r.ExitCode -ne 0) { return $published }
    $current = $null
    foreach ($line in ($r.Output -split "`r?`n")) {
        if ($line -match '^\s*Published Name\s*:\s*(\S+)') {
            $current = $Matches[1]
        }
        elseif ($line -match '^\s*Original Name\s*:\s*(\S+)') {
            if ($current -and $Matches[1] -ieq 'virtualwheel.inf') { $published += $current }
            $current = $null
        }
    }
    return $published
}

# Kernel-side test signing state (language independent).
# SYSTEM_CODEINTEGRITY_INFORMATION.CodeIntegrityOptions bit 0x02 = TESTSIGN.
if (-not ('VirtualWheelNative' -as [type])) {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;

public static class VirtualWheelNative
{
    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(
        int SystemInformationClass,
        IntPtr SystemInformation,
        int SystemInformationLength,
        out int ReturnLength);

    public static bool IsTestSigningActive()
    {
        const int SystemCodeIntegrityInformation = 103;
        const int CodeIntegrityOptionTestSign = 0x02;
        int size = 8;
        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.WriteInt32(buffer, 0, size);
            Marshal.WriteInt32(buffer, 4, 0);
            int returned;
            int status = NtQuerySystemInformation(
                SystemCodeIntegrityInformation, buffer, size, out returned);
            if (status != 0) return false;
            int options = Marshal.ReadInt32(buffer, 4);
            return (options & CodeIntegrityOptionTestSign) != 0;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }
}
'@
}

function Set-StoreCertificate {
    param(
        [string]$StoreName,
        [System.Security.Cryptography.X509Certificates.X509Certificate2]$Certificate
    )
    $store = New-Object System.Security.Cryptography.X509Certificates.X509Store($StoreName, 'LocalMachine')
    $store.Open([System.Security.Cryptography.X509Certificates.OpenFlags]::ReadWrite)
    try {
        $found = $store.Certificates.Find(
            [System.Security.Cryptography.X509Certificates.X509FindType]::FindByThumbprint,
            $Certificate.Thumbprint,
            $false)
        if ($found.Count -gt 0) {
            return $false
        }
        $store.Add($Certificate)
        return $true
    }
    finally {
        $store.Close()
    }
}

Write-Host ''
Write-Host 'Virtual Wheel driver installation' -ForegroundColor White
Write-Host '=================================' -ForegroundColor White

try {
    # -----------------------------------------------------------------------
    # 1. Preconditions
    # -----------------------------------------------------------------------
    Write-Step 'Checking the system'

    $osVersion = [Environment]::OSVersion.Version
    if ($osVersion.Build -lt 22000) {
        Write-Err ("Windows build {0} is not supported. The driver INF needs Windows 11 (build 22000 or newer)." -f $osVersion.Build)
        Finish 1
    }
    Write-Ok ("Windows build {0} (Windows 11 or newer)" -f $osVersion.Build)

    if (-not $SkipSecureBootCheck) {
        $secureBoot = $null
        try { $secureBoot = Confirm-SecureBootUEFI -ErrorAction Stop } catch { $secureBoot = $null }

        if ($secureBoot -eq $true) {
            Write-Err 'Secure Boot is ENABLED. Windows will not load a test-signed driver while Secure Boot is on.'
            Write-Host ''
            Write-Host '   Options:' -ForegroundColor Yellow
            Write-Host '     * Disable Secure Boot in your UEFI/BIOS firmware settings and run this script again.'
            Write-Host '     * Or sign the package for production (EV code-signing certificate + Microsoft'
            Write-Host '       attestation/WHQL submission); see docs\INSTALL.md.'
            Write-Host '   Pass -SkipSecureBootCheck to bypass this check (the driver will most likely fail to load).'
            Finish 1
        }
        elseif ($secureBoot -eq $false) {
            Write-Ok 'Secure Boot is disabled or not supported'
        }
        else {
            Write-Warn 'Could not determine the Secure Boot state; continuing anyway'
        }
    }
    else {
        Write-Warn 'Secure Boot check skipped'
    }

    $infSource = Join-Path $stage 'VirtualWheel.inf'
    $dllSource = Join-Path $stage 'VirtualWheel.dll'
    if (-not (Test-Path -LiteralPath $infSource) -or -not (Test-Path -LiteralPath $dllSource)) {
        Write-Err "Driver build output not found in $stage"
        Write-Host '   Build the driver first: powershell -ExecutionPolicy Bypass -File scripts\build-driver.ps1' -ForegroundColor Yellow
        Write-Host '   (Needs Visual Studio 2022 with C++ build tools and the Windows 11 WDK; see docs\INSTALL.md.)' -ForegroundColor Yellow
        Finish 1
    }

    $inf2cat = Find-KitTool 'inf2cat.exe'
    $signtool = Find-KitTool 'signtool.exe'
    $devcon = Join-Path $toolsStage 'devcon.exe'
    if (-not (Test-Path -LiteralPath $devcon)) {
        $devcon = Find-KitTool 'devcon.exe'
    }
    if (-not $devcon) {
        $cmd = Get-Command devcon.exe -ErrorAction SilentlyContinue
        if ($cmd) { $devcon = $cmd.Source }
    }

    if (-not $inf2cat) {
        Write-Err 'inf2cat.exe was not found under the Windows Kits folder. Install the Windows 11 WDK.'
        Finish 1
    }
    if (-not $signtool) {
        Write-Err 'signtool.exe was not found under the Windows Kits folder. Install the Windows SDK/WDK.'
        Finish 1
    }
    if (-not $devcon -or -not (Test-Path -LiteralPath $devcon)) {
        Write-Err 'devcon.exe was not found (looked in build\tools, the WDK and PATH). It is needed to create root\VirtualWheel.'
        Write-Host '   Re-run scripts\build-driver.ps1 after installing the WDK, or copy devcon.exe into build\tools\.' -ForegroundColor Yellow
        Finish 1
    }

    Write-Ok "Inf2Cat:  $inf2cat"
    Write-Ok "signtool: $signtool"
    Write-Ok "devcon:   $devcon"

    # -----------------------------------------------------------------------
    # 2. Test-signing certificate
    # -----------------------------------------------------------------------
    Write-Step 'Code-signing certificate'

    $cert = $null
    $existingCerts = @(Get-ChildItem -Path 'Cert:\LocalMachine\My' -ErrorAction SilentlyContinue | Where-Object {
        $_.Subject -eq $certSubject -and
        $_.HasPrivateKey -and
        $_.NotAfter -gt (Get-Date).AddDays(30) -and
        (@($_.EnhancedKeyUsageList | ForEach-Object { $_.ObjectId }) -contains '1.3.6.1.5.5.7.3.3')
    } | Sort-Object NotAfter -Descending)

    if ($existingCerts.Count -gt 0) {
        $cert = $existingCerts[0]
        Write-Ok "Reusing test certificate $($cert.Thumbprint) (valid until $($cert.NotAfter.ToString('yyyy-MM-dd')))"
    }
    else {
        $cert = New-SelfSignedCertificate `
            -Type CodeSigningCert `
            -Subject $certSubject `
            -CertStoreLocation 'Cert:\LocalMachine\My' `
            -KeyExportPolicy Exportable `
            -KeyUsage DigitalSignature `
            -KeyLength 2048 `
            -HashAlgorithm SHA256 `
            -NotAfter (Get-Date).AddYears(3) `
            -FriendlyName 'DIY Virtual Wheel test signing'
        Write-Ok "Created test certificate $($cert.Thumbprint) (valid until $($cert.NotAfter.ToString('yyyy-MM-dd')))"
    }

    if (Set-StoreCertificate -StoreName 'Root' -Certificate $cert) {
        Write-Ok 'Trusted certificate in LocalMachine\Root (Trusted Root Certification Authorities)'
    }
    else {
        Write-Ok 'Certificate already trusted in LocalMachine\Root'
    }

    if (Set-StoreCertificate -StoreName 'TrustedPublisher' -Certificate $cert) {
        Write-Ok 'Trusted certificate in LocalMachine\TrustedPublisher'
    }
    else {
        Write-Ok 'Certificate already trusted in LocalMachine\TrustedPublisher'
    }

    New-Item -ItemType Directory -Force -Path $certDir | Out-Null
    $cerPath = Join-Path $certDir 'VirtualWheelTestSigning.cer'
    Export-Certificate -Cert $cert -FilePath $cerPath -Type CERT | Out-Null
    Write-Ok "Public certificate exported to $cerPath"

    # -----------------------------------------------------------------------
    # 3. Build the catalog and sign it
    # -----------------------------------------------------------------------
    Write-Step 'Creating and signing the driver catalog'

    $packageInf = Join-Path $packageDir 'VirtualWheel.inf'
    $packageDll = Join-Path $packageDir 'VirtualWheel.dll'
    $packageCat = Join-Path $packageDir 'VirtualWheel.cat'

    if (Test-Path -LiteralPath $packageDir) {
        Remove-Item -LiteralPath $packageDir -Recurse -Force
    }
    New-Item -ItemType Directory -Force -Path $packageDir | Out-Null
    Copy-Item -LiteralPath $infSource -Destination $packageInf -Force
    Copy-Item -LiteralPath $dllSource -Destination $packageDll -Force

    $infText = Get-Content -LiteralPath $packageInf -Raw
    # Ignore comments; only directives must be fully stamped.
    $infDirectives = [regex]::Replace($infText, '(?m)^\s*;.*$', '')
    if ($infDirectives -match '\$ARCH\$' -or $infDirectives -match '\$UMDFVERSION\$') {
        Write-Err 'build\driver\VirtualWheel.inf still contains unstamped INX variables.'
        Write-Host '   Re-run scripts\build-driver.ps1 so that Stampinf generates a proper INF.' -ForegroundColor Yellow
        Finish 1
    }
    if ($infDirectives -notmatch '(?im)^\s*CatalogFile\s*=\s*VirtualWheel\.cat\s*$') {
        Write-Err 'VirtualWheel.inf does not declare CatalogFile=VirtualWheel.cat.'
        Finish 1
    }

    # Give every install a distinct, monotonically increasing package version.
    # Windows decides that a driver package "is already imported" from the INF
    # itself. If the INF is byte-identical (same DriverVer) after a rebuild,
    # devcon reports "Drivers installed successfully" but keeps the OLD
    # VirtualWheel.dll from the DriverStore, because the catalog is not part of
    # that identity check. Encoding the current time in the version makes each
    # run a new, higher-ranked package that Windows imports and binds.
    # Version layout: 1.0.<hours since 2025-01-01>.<seconds within the hour>.
    $now = Get-Date
    $hoursSince2025 = [int][Math]::Floor(($now - [datetime]'2025-01-01T00:00:00').TotalHours)
    $secondsInHour = $now.Minute * 60 + $now.Second
    if ($hoursSince2025 -lt 0 -or $hoursSince2025 -gt 65535 -or $secondsInHour -gt 65535) {
        Write-Err 'The system clock is outside the range supported by the package version scheme (2025-2032).'
        Finish 1
    }
    $packageVersion = "1.0.$hoursSince2025.$secondsInHour"
    $infText = [regex]::Replace(
        $infText,
        '(?m)^(\s*DriverVer\s*=\s*[^,\r\n]+,\s*)[0-9]+(?:\.[0-9]+){0,3}',
        ('${1}' + $packageVersion))
    if ($infText -notmatch ('(?im)^\s*DriverVer\s*=\s*[^,\r\n]+,' + [regex]::Escape($packageVersion) + '\s*$')) {
        Write-Err 'Could not set DriverVer in build\package\VirtualWheel.inf.'
        Finish 1
    }
    [System.IO.File]::WriteAllText($packageInf, $infText, (New-Object System.Text.ASCIIEncoding))
    Write-Ok "Package version: $packageVersion"

    $selectedOsId = ''
    $r = $null
    foreach ($candidate in $osCandidates) {
        if (Test-Path -LiteralPath $packageCat) {
            Remove-Item -LiteralPath $packageCat -Force
        }
        $r = Invoke-Native -FilePath $inf2cat -Arguments @("/driver:$packageDir", "/os:$candidate", '/uselocaltime', '/verbose')
        if ($r.ExitCode -eq 0 -and (Test-Path -LiteralPath $packageCat)) {
            $selectedOsId = $candidate
            break
        }
        if ($r.Output) { Write-Host $r.Output }
        if ($osCandidates.Count -gt 1) {
            Write-Warn "Inf2Cat rejected OS identifier '$candidate' (exit $($r.ExitCode)); trying the next one."
        }
    }
    if (-not $selectedOsId) {
        Write-Err "Inf2Cat failed for OS list '$($osCandidates -join ',')' (last exit $($r.ExitCode))."
        Write-Host '   Check that the WDK version supports one of those OS identifiers and that the INF targets Windows 11 (22000).' -ForegroundColor Yellow
        Write-Host '   You can override the auto-detection, e.g. -OsId 10_CO_X64 or -OsId 10_NI_X64.' -ForegroundColor Yellow
        Finish 1
    }
    if ($r.Output) { Write-Host $r.Output }
    Write-Ok "Inf2Cat generated $packageCat (OS identifier: $selectedOsId)"

    $r = Invoke-Native -FilePath $signtool -Arguments @('sign', '/v', '/sm', '/s', 'My', '/sha1', $cert.Thumbprint, '/fd', 'sha256', $packageCat)
    if ($r.Output) { Write-Host $r.Output }
    if ($r.ExitCode -ne 0) {
        Write-Err "signtool failed to sign the catalog (exit $($r.ExitCode))."
        Finish 1
    }
    Write-Ok "Signed $packageCat with test certificate $($cert.Thumbprint)"

    # -----------------------------------------------------------------------
    # 4. Test signing (kernel must have it active, otherwise a reboot is due)
    # -----------------------------------------------------------------------
    Write-Step 'Test signing'

    $testSigningActive = $false
    try { $testSigningActive = [VirtualWheelNative]::IsTestSigningActive() } catch { $testSigningActive = $false }

    if (-not $testSigningActive) {
        # Try implicitly-current first, then {current}; both name the same BCD object.
        $bcd = Invoke-Native -FilePath 'bcdedit.exe' -Arguments @('/set', 'testsigning', 'on')
        if ($bcd.ExitCode -ne 0) {
            $bcd = Invoke-Native -FilePath 'bcdedit.exe' -Arguments @('/set', '{current}', 'testsigning', 'on')
        }
        if ($bcd.Output) { Write-Host $bcd.Output }
        if ($bcd.ExitCode -ne 0) {
            Write-Err "Could not enable test signing with bcdedit (exit $($bcd.ExitCode))."
            $vbsRunning = $false
            $hvciRunning = $false
            $dgQueried = $false
            try {
                $dg = Get-CimInstance -ClassName Win32_DeviceGuard -Namespace 'root\Microsoft\Windows\DeviceGuard' -ErrorAction Stop
                $dgQueried = $true
                $vbsRunning = ($dg.VirtualizationBasedSecurityStatus -eq 2)
                $hvciRunning = (@($dg.SecurityServicesRunning) -contains 2)
            }
            catch { }
            if ($hvciRunning -or $vbsRunning) {
                Write-Host ("   Virtualization-Based Security is running on this PC (VBS={0}, Memory integrity/HVCI={1})." -f $vbsRunning, $hvciRunning) -ForegroundColor Yellow
            }
            Write-Host ''
            Write-Host '   bcdedit is denied even in an elevated session. On newer Windows 11 builds,' -ForegroundColor Yellow
            Write-Host '   Virtualization-Based Security / Memory integrity (HVCI) can block' -ForegroundColor Yellow
            Write-Host '   "bcdedit /set testsigning on" with Access denied while Secure Boot is off.' -ForegroundColor Yellow
            Write-Host ''
            Write-Host '   The certificate and signed catalog are already in place; only test signing is missing.' -ForegroundColor Cyan
            Write-Host '   Option A (easiest): open Windows Security -> Device security -> Core isolation details,' -ForegroundColor Cyan
            Write-Host '     switch Memory integrity OFF, restart Windows, then run this script again.' -ForegroundColor Cyan
            Write-Host '   Option B (keep Memory integrity): turn Safe boot on in msconfig -> Boot tab' -ForegroundColor Cyan
            Write-Host '     (Safe boot, Minimal), restart, open an elevated Command Prompt and run:' -ForegroundColor Cyan
            Write-Host '       bcdedit /set testsigning on' -ForegroundColor Cyan
            Write-Host '     then run msconfig again, clear Safe boot, restart Windows and re-run this script.' -ForegroundColor Cyan
            Write-Host '   More details: docs\INSTALL.md, section "Test signing".' -ForegroundColor Cyan
            Finish 1
        }

        Write-Warn 'Test signing has been switched on in the boot configuration, but it is NOT active yet.'
        Write-Host ''
        Write-Host '   The certificate and the signed driver package are ready.' -ForegroundColor Yellow
        Write-Host '   RESTART WINDOWS now, then run scripts\install-driver.ps1 again to finish' -ForegroundColor Yellow
        Write-Host '   installing the virtual wheel (exit code 3010 = reboot required).' -ForegroundColor Yellow
        Finish 3010
    }
    Write-Ok 'Test signing is active in the running kernel'

    # -----------------------------------------------------------------------
    # 5. Install / update the device
    # -----------------------------------------------------------------------
    Write-Step 'Installing the virtual wheel device'

    # The visibility helper disables the device while the client is not
    # connected; stop it (and the client) so devcon can update a healthy,
    # enabled device. It is reinstalled/started again at the end.
    $helperServiceName = 'VirtualWheelPresence'
    $helperService = Get-Service -Name $helperServiceName -ErrorAction SilentlyContinue
    if ($null -ne $helperService -and $helperService.Status -ne 'Stopped') {
        Write-Host "   Stopping helper service $helperServiceName..."
        try { Stop-Service -Name $helperServiceName -Force -ErrorAction SilentlyContinue } catch { }
        $helperDeadline = (Get-Date).AddSeconds(10)
        do {
            Start-Sleep -Milliseconds 300
            $helperService = Get-Service -Name $helperServiceName -ErrorAction SilentlyContinue
        }
        while ($null -ne $helperService -and $helperService.Status -ne 'Stopped' -and (Get-Date) -lt $helperDeadline)
    }
    $clients = @(Get-Process -Name 'VirtualWheelClient' -ErrorAction SilentlyContinue)
    if ($clients.Count -gt 0) {
        $clients | Stop-Process -Force -ErrorAction SilentlyContinue
        Start-Sleep -Milliseconds 700
        Write-Ok "Stopped $($clients.Count) running client process(es)"
    }

    $existing = @(Get-WheelRootDevices)
    $devconCode = 0
    if ($existing.Count -gt 0) {
        Write-Host "   Device $($existing[0].InstanceId) already exists; updating its driver..."
        $r = Invoke-Native -FilePath $devcon -Arguments @('update', $packageInf, $deviceHwid)
        $devconCode = $r.ExitCode
        if ($r.Output) { Write-Host $r.Output }
        if ($devconCode -ne 0) {
            Write-Warn "devcon update failed (exit $devconCode); removing and re-installing the device."
            $null = Invoke-Native -FilePath $devcon -Arguments @('remove', $deviceHwid)
            Start-Sleep -Seconds 2
            $r = Invoke-Native -FilePath $devcon -Arguments @('install', $packageInf, $deviceHwid)
            $devconCode = $r.ExitCode
            if ($r.Output) { Write-Host $r.Output }
        }
    }
    else {
        $r = Invoke-Native -FilePath $devcon -Arguments @('install', $packageInf, $deviceHwid)
        $devconCode = $r.ExitCode
        if ($r.Output) { Write-Host $r.Output }
    }

    if ($devconCode -ne 0) {
        Write-Warn "devcon reported exit code $devconCode; checking whether the device came up anyway..."
    }

    # -----------------------------------------------------------------------
    # 6. Verify
    # -----------------------------------------------------------------------
    Write-Step 'Verifying the device'

    $deadline = (Get-Date).AddSeconds(20)
    $rootDevice = $null
    $hidDevice = $null
    do {
        Start-Sleep -Milliseconds 750
        $rootDevice = @(Get-WheelRootDevices | Where-Object { $_.Present -and $_.Status -eq 'OK' }) | Select-Object -First 1
        $hidDevice = @(Get-WheelHidChildren | Where-Object { $_.Present -and $_.Status -eq 'OK' }) | Select-Object -First 1

        if ($rootDevice -and $rootDevice.Status -eq 'OK' -and $hidDevice) { break }
    }
    while ((Get-Date) -lt $deadline)

    $ok = ($rootDevice -and $rootDevice.Status -eq 'OK' -and $hidDevice)

    if (-not $ok) {
        Write-Err 'The virtual wheel device was installed but is not healthy (or its HID child did not appear).'
        if ($devconCode -ne 0) {
            Write-Host ("   devcon exit code: {0}" -f $devconCode)
        }
        if ($rootDevice) {
            Write-Host ("   Root device: {0}  Status={1}" -f $rootDevice.InstanceId, $rootDevice.Status)
            try {
                $problem = Get-PnpDeviceProperty -InstanceId $rootDevice.InstanceId -KeyName 'DEVPKEY_Device_ProblemCode' -ErrorAction Stop
                Write-Host ("   Problem code: {0}" -f $problem.Data)
            } catch { }
        }
        else {
            Write-Host "   No root device matching $rootInstancePattern with hardware ID $deviceHwid was found."
        }

        if ($hidDevice) {
            Write-Host ("   HID child: {0}  Status={1}" -f $hidDevice.InstanceId, $hidDevice.Status)
        }
        else {
            Write-Host '   Healthy HID child (hardware ID HID\VirtualWheel / HID\VID_046D&UP:0001_U:0004) did not appear under HIDClass.'
        }

        Write-Host ''
        Write-Host '   Things to check:' -ForegroundColor Yellow
        Write-Host '     * Secure Boot must be OFF and test signing must be active (run scripts\check-prereqs.ps1).'
        Write-Host '     * Did you reboot after test signing was enabled?'
        Write-Host '     * Look at %windir%\INF\setupapi.dev.log and Event Viewer ->'
        Write-Host '       Applications and Services Logs -> Microsoft -> Windows -> UserModeDriverFramework -> Operational.'
        Write-Host '     * See docs\INSTALL.md (Troubleshooting) for the devcon + setupapi output to look for.'
        Finish 1
    }

    Write-Ok "Root device: $($rootDevice.InstanceId)  Status=$($rootDevice.Status)"
    Write-Ok "HID child:   $($hidDevice.InstanceId)  Status=$($hidDevice.Status)"
    Write-Ok "Device name: $($rootDevice.FriendlyName)"

    # Remove older virtualwheel.inf packages (for example the previous build)
    # now that the new one is bound and healthy, so the DriverStore does not
    # accumulate stale copies of VirtualWheel.dll.
    $currentInf = $null
    try {
        $currentInf = (Get-PnpDeviceProperty -InstanceId $rootDevice.InstanceId -KeyName 'DEVPKEY_Device_DriverInfPath' -ErrorAction Stop).Data
    }
    catch { }
    if ($currentInf) {
        Write-Ok "Driver package: $currentInf"
        foreach ($oldInf in @(Get-PublishedWheelDriverPackages | Where-Object { $_ -ine $currentInf })) {
            $r = Invoke-Native -FilePath 'pnputil.exe' -Arguments @('/delete-driver', $oldInf, '/force')
            if ($r.ExitCode -eq 0) {
                Write-Ok "Removed old driver package $oldInf"
            }
            else {
                Write-Warn "Could not remove old driver package $oldInf (exit $($r.ExitCode)); it is harmless and can be removed later with 'pnputil /delete-driver $oldInf /force'."
            }
        }
    }

    # -----------------------------------------------------------------------
    # 7. Register the DirectInput OEM identity (name, axes, buttons)
    # -----------------------------------------------------------------------
    Write-Step 'Registering the DirectInput OEM wheel identity'

    try {
        $oemMachine = Register-OemTree -Hive ([Microsoft.Win32.Registry]::LocalMachine)
        $oemUser = Register-OemTree -Hive ([Microsoft.Win32.Registry]::CurrentUser)
        foreach ($pair in @(@('HKLM', $oemMachine), @('HKCU', $oemUser))) {
            $hiveName = $pair[0]
            $state = $pair[1]
            if ($state -eq 'created' -or $state -eq 'updated') {
                Write-Ok "$hiveName\...\Joystick\OEM\VID_046D&PID_C262 $state ($oemName)"
            }
            else {
                Write-Ok "$hiveName\...\Joystick\OEM\VID_046D&PID_C262 already exists (not created by VirtualWheel); left unchanged"
            }
        }
    }
    catch {
        Write-Warn ("Could not write the DirectInput OEM identity: " + $_.Exception.Message)
        Write-Warn 'DirectInput will still see the wheel by its HID product string, but axis names in some games may differ.'
    }

    # -----------------------------------------------------------------------
    # 8. Install / update the game-visibility helper service
    # -----------------------------------------------------------------------
    Write-Step 'Installing the game-visibility helper service'

    $serviceScript = Join-Path $PSScriptRoot 'install-service.ps1'
    $serviceExe = Join-Path $root 'service\bin\Release\net10.0-windows\VirtualWheelService.exe'
    if (-not (Test-Path -LiteralPath $serviceScript)) {
        Write-Warn "scripts\install-service.ps1 not found; skipping the hide-on-disconnect helper."
    }
    elseif (-not (Test-Path -LiteralPath $serviceExe)) {
        Write-Warn "Service build not found at $serviceExe; skipping the hide-on-disconnect helper."
        Write-Warn 'Run scripts\build-client.ps1 (builds client + service), then scripts\install-service.ps1.'
    }
    else {
        $psExe = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
        if ([Environment]::Is64BitOperatingSystem -and -not [Environment]::Is64BitProcess) {
            $psExe = Join-Path $env:SystemRoot 'Sysnative\WindowsPowerShell\v1.0\powershell.exe'
        }
        $helperResult = Invoke-Native -FilePath $psExe -Arguments @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $serviceScript, '-NoPause')
        if ($helperResult.Output) { Write-Host $helperResult.Output }
        if ($helperResult.ExitCode -eq 0) {
            Write-Ok 'Game-visibility helper installed and started (G920 hidden while disconnected)'
        }
        else {
            Write-Warn "Helper installation exited with code $($helperResult.ExitCode). The wheel stays visible while disconnected until scripts\install-service.ps1 succeeds."
        }
    }

    Write-Host ''
    Write-Host 'Installation complete.' -ForegroundColor Green
    Write-Host ''
    Write-Host 'Next steps:'
    Write-Host '  1. Close vJoySerialFeeder (and anything else using COM6); it must not run alongside the client.'
    Write-Host '  2. Start the client, e.g.:'
    $clientExe = Join-Path $root 'client\bin\Release\net10.0-windows\VirtualWheelClient.exe'
    if (Test-Path -LiteralPath $clientExe) {
        Write-Host "       `"$clientExe`""
    }
    else {
        Write-Host '       powershell -ExecutionPolicy Bypass -File scripts\build-client.ps1'
        Write-Host '       then run client\bin\Release\net10.0-windows\VirtualWheelClient.exe'
    }
    Write-Host '  3. The client connects to COM6 automatically (settings: %LocalAppData%\VirtualWheel\settings.json).'
    Write-Host '     The virtual G920 appears to games only while the client is connected to the Arduino,'
    Write-Host '     and disappears from games/DirectInput again when you click Disconnect or close the client.'
    Write-Host '  4. Open "Set up USB game controllers" (joy.cpl) to confirm the Logitech G920 Driving Force Racing Wheel appears'
    Write-Host '     and its X axis moves when you turn the wheel. Then configure steering in your game.'
    Write-Host '  5. Forza titles may refuse to start while Windows test signing is on. After installing you can run:'
    Write-Host '       bcdedit /set testsigning off'
    Write-Host '     and restart Windows. The already-installed UMDF driver keeps working with test signing off.'
    Write-Host '     (Other test-signed drivers on this PC would stop loading.)'
    Finish 0
}
catch {
    Write-Err ('Unexpected failure: ' + $_.Exception.Message)
    Write-Host $_.ScriptStackTrace -ForegroundColor DarkGray
    Finish 1
}
