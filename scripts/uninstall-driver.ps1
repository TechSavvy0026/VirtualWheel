param(
    [switch]$Elevated,
    [switch]$KeepCertificate,
    [switch]$DisableTestSigning,
    [switch]$NoPause
)

# Removes the VirtualWheel virtual HID device, its driver package(s), the
# DirectInput OEM identity it created for VID_046D&PID_C262 and (unless
# -KeepCertificate) the self-signed test certificate from the
# LocalMachine certificate stores.
#
# Test signing is left enabled by default because other test-signed drivers
# on the PC may depend on it. Pass -DisableTestSigning to switch it off
# (requires a reboot).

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
    if ($KeepCertificate) { $argList += '-KeepCertificate' }
    if ($DisableTestSigning) { $argList += '-DisableTestSigning' }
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
$toolsStage = Join-Path $root 'build\tools'
$kitsRoot = Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Windows Kits\10'

$certSubject = 'CN=DIY Virtual Wheel Test Signing'
$deviceHwid = 'root\VirtualWheel'
# The root bus enumerator names root HID devices ROOT\HIDCLASS\000x (for
# example vJoy is ROOT\HIDCLASS\0000); the hardware ID is root\VirtualWheel.
$rootInstancePattern = 'ROOT\HIDCLASS\*'
# DirectInput OEM identity written by install-driver.ps1 (only keys carrying
# the 'VirtualWheel' value are removed; a real G920's registration is kept).
$oemRelPath = 'System\CurrentControlSet\Control\MediaProperties\PrivateProperties\Joystick\OEM\VID_046D&PID_C262'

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
        if (@($hw | Where-Object { $_ -ieq $deviceHwid }).Count -gt 0) { $found += $candidate }
    }
    return $found
}

# Finds the HID children created by the VirtualWheel minidriver. On Windows 11
# they are HID\HIDCLASS\<hash> with hardware IDs HID\VirtualWheel and
# HID\VID_046D&UP:0001_U:0004 (joystick), HID\VID_046D&UP:FF43_U:0602 and
# HID\VID_046D&UP:FF43_U:0604 (vendor collections, Report IDs 0x11 and 0x12).
function Get-WheelHidChildren {
    $found = @()
    $candidates = @(Get-PnpDevice -Class HIDClass -ErrorAction SilentlyContinue |
        Where-Object { $_.InstanceId -like 'HID\HIDCLASS*' })
    foreach ($candidate in $candidates) {
        $hw = @(Get-DeviceHardwareIds -InstanceId $candidate.InstanceId)
        $isWheel = @($hw | Where-Object {
            $_ -like 'HID\VirtualWheel*' -or
            $_ -match '^HID\\VID_046D&UP:0001_U:0004' -or
            $_ -match '^HID\\VID_046D&UP:FF43_U:0602' -or
            $_ -match '^HID\\VID_046D&UP:FF43_U:0604' -or
            $_ -match '^HID\\VID_046D&PID_C262'
        }).Count -gt 0
        if ($isWheel) { $found += $candidate }
    }
    return $found
}

Write-Host ''
Write-Host 'Virtual Wheel driver removal' -ForegroundColor White
Write-Host '============================' -ForegroundColor White

try {
    # -----------------------------------------------------------------------
    # 1. Stop the client and remove the visibility helper service
    # -----------------------------------------------------------------------
    Write-Step 'Stopping the Virtual Wheel client and helper service'

    $serviceScript = Join-Path $PSScriptRoot 'uninstall-service.ps1'
    if (Test-Path -LiteralPath $serviceScript) {
        $psExe = Join-Path $env:SystemRoot 'System32\WindowsPowerShell\v1.0\powershell.exe'
        if ([Environment]::Is64BitOperatingSystem -and -not [Environment]::Is64BitProcess) {
            $psExe = Join-Path $env:SystemRoot 'Sysnative\WindowsPowerShell\v1.0\powershell.exe'
        }
        $serviceResult = Invoke-Native -FilePath $psExe -Arguments @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $serviceScript, '-NoPause')
        if ($serviceResult.Output) { Write-Host $serviceResult.Output }
        if ($serviceResult.ExitCode -ne 0) {
            Write-Warn "Helper removal exited with code $($serviceResult.ExitCode); continuing with driver removal."
        }
    }
    else {
        $helperServiceName = 'VirtualWheelPresence'
        $helper = Get-Service -Name $helperServiceName -ErrorAction SilentlyContinue
        if ($null -ne $helper) {
            try { Stop-Service -Name $helperServiceName -Force -ErrorAction SilentlyContinue } catch { }
            Start-Sleep -Milliseconds 700
            $null = Invoke-Native -FilePath 'sc.exe' -Arguments @('delete', $helperServiceName)
        }
        $helperDir = Join-Path $env:ProgramFiles 'VirtualWheel'
        if (Test-Path -LiteralPath $helperDir) {
            Remove-Item -LiteralPath $helperDir -Recurse -Force -ErrorAction SilentlyContinue
        }
    }

    $clients = @(Get-Process -Name 'VirtualWheelClient' -ErrorAction SilentlyContinue)
    if ($clients.Count -gt 0) {
        $clients | Stop-Process -Force -ErrorAction SilentlyContinue
        Start-Sleep -Milliseconds 700
        Write-Ok "Stopped $($clients.Count) client process(es)"
    }
    else {
        Write-Ok 'Client is not running'
    }

    # -----------------------------------------------------------------------
    # 2. Remove the root-enumerated device node
    # -----------------------------------------------------------------------
    Write-Step 'Removing the virtual wheel device'

    $devcon = Join-Path $toolsStage 'devcon.exe'
    if (-not (Test-Path -LiteralPath $devcon)) {
        $devcon = Find-KitTool 'devcon.exe'
    }
    if (-not $devcon) {
        $cmd = Get-Command devcon.exe -ErrorAction SilentlyContinue
        if ($cmd) { $devcon = $cmd.Source }
    }

    $existing = @(Get-WheelRootDevices)
    $deviceRemoved = $false

    if ($existing.Count -eq 0) {
        Write-Ok "No device instance with hardware ID $deviceHwid was found"
        $deviceRemoved = $true
    }
    else {
        if ($devcon -and (Test-Path -LiteralPath $devcon)) {
            $r = Invoke-Native -FilePath $devcon -Arguments @('remove', $deviceHwid)
            if ($r.Output) { Write-Host $r.Output }
            if ($r.ExitCode -eq 0) { $deviceRemoved = $true }
        }

        if (-not $deviceRemoved) {
            $allGone = $true
            foreach ($dev in $existing) {
                $r = Invoke-Native -FilePath 'pnputil.exe' -Arguments @('/remove-device', $dev.InstanceId)
                if ($r.Output) { Write-Host $r.Output }
                if ($r.ExitCode -ne 0) { $allGone = $false }
            }
            if ($allGone) { $deviceRemoved = $true }
        }

        if ($deviceRemoved) {
            foreach ($dev in $existing) {
                Write-Ok "Removed $($dev.InstanceId)"
            }
            Start-Sleep -Seconds 1
        }
        else {
            foreach ($dev in $existing) {
                Write-Warn "Could not remove $($dev.InstanceId) automatically; remove 'G920 Driving Force Racing Wheel for Xbox One' in Device Manager"
            }
        }
    }

    # Also clean up any HID child that might linger without the root device.
    $hidLeftovers = @(Get-WheelHidChildren)
    foreach ($child in $hidLeftovers) {
        $r = Invoke-Native -FilePath 'pnputil.exe' -Arguments @('/remove-device', $child.InstanceId)
        if ($r.Output) { Write-Host $r.Output }
    }

    # -----------------------------------------------------------------------
    # 3. Remove the DirectInput OEM identity (only if VirtualWheel created it)
    # -----------------------------------------------------------------------
    Write-Step 'Removing the DirectInput OEM wheel identity'

    foreach ($pair in @(@('HKLM', [Microsoft.Win32.Registry]::LocalMachine), @('HKCU', [Microsoft.Win32.Registry]::CurrentUser))) {
        $hiveName = $pair[0]
        $hive = $pair[1]
        $oemKey = $hive.OpenSubKey($oemRelPath, $false)
        if ($null -eq $oemKey) {
            Write-Ok "No OEM key under $hiveName"
            continue
        }
        $owned = $false
        try { $owned = ($null -ne $oemKey.GetValue('VirtualWheel')) } finally { $oemKey.Close() }
        if ($owned) {
            $hive.DeleteSubKeyTree($oemRelPath, $false)
            Write-Ok "Removed $hiveName\...\Joystick\OEM\VID_046D&PID_C262"
        }
        else {
            Write-Ok "$hiveName\...\Joystick\OEM\VID_046D&PID_C262 was not created by VirtualWheel; left unchanged"
        }
    }

    # -----------------------------------------------------------------------
    # 4. Delete the OEM driver package(s)
    # -----------------------------------------------------------------------
    Write-Step 'Deleting the VirtualWheel driver package(s)'

    $published = New-Object System.Collections.Generic.List[string]
    $enum = Invoke-Native -FilePath 'pnputil.exe' -Arguments @('/enum-drivers')
    if ($enum.ExitCode -eq 0) {
        $text = $enum.Output
        $oemMatches = [regex]::Matches($text, '(?im)\boem\d+\.inf\b')
        for ($i = 0; $i -lt $oemMatches.Count; $i++) {
            $start = $oemMatches[$i].Index
            if ($i + 1 -lt $oemMatches.Count) { $end = $oemMatches[$i + 1].Index } else { $end = $text.Length }
            $window = $text.Substring($start, $end - $start)
            if ($window -match '(?i)VirtualWheel\.inf') {
                $name = $oemMatches[$i].Value.ToLowerInvariant()
                if (-not $published.Contains($name)) { $published.Add($name) }
            }
        }
    }
    else {
        Write-Warn 'pnputil /enum-drivers failed; cannot list installed driver packages.'
        if ($enum.Output) { Write-Host $enum.Output }
    }

    if ($published.Count -eq 0) {
        Write-Ok 'No VirtualWheel driver package found in the driver store'
    }
    else {
        foreach ($name in $published) {
            $r = Invoke-Native -FilePath 'pnputil.exe' -Arguments @('/delete-driver', $name, '/uninstall', '/force')
            if ($r.ExitCode -ne 0) {
                $r = Invoke-Native -FilePath 'pnputil.exe' -Arguments @('/delete-driver', $name, '/force')
            }
            if ($r.Output) { Write-Host $r.Output }
            if ($r.ExitCode -eq 0) {
                Write-Ok "Deleted driver package $name"
            }
            else {
                Write-Warn "Could not delete driver package $name (it may still be in use until the next reboot)"
            }
        }
    }

    # -----------------------------------------------------------------------
    # 5. Remove our test certificate from the machine stores
    # -----------------------------------------------------------------------
    Write-Step 'Removing the test certificate'

    if ($KeepCertificate) {
        Write-Warn "Keeping certificate '$certSubject' because -KeepCertificate was specified"
    }
    else {
        $removedAny = $false
        foreach ($storeName in @('Root', 'TrustedPublisher', 'My')) {
            $store = New-Object System.Security.Cryptography.X509Certificates.X509Store($storeName, 'LocalMachine')
            $store.Open([System.Security.Cryptography.X509Certificates.OpenFlags]::ReadWrite)
            try {
                $found = @($store.Certificates | Where-Object { $_.Subject -eq $certSubject })
                foreach ($c in $found) {
                    $store.Remove($c)
                    Write-Ok "Removed $($c.Thumbprint) from LocalMachine\$storeName"
                    $removedAny = $true
                }
            }
            finally {
                $store.Close()
            }
        }

        if (-not $removedAny) {
            Write-Ok "No certificate with subject '$certSubject' was found"
        }

        $certDir = Join-Path $root 'build\certs'
        if (Test-Path -LiteralPath $certDir) {
            Remove-Item -LiteralPath $certDir -Recurse -Force -ErrorAction SilentlyContinue
        }
    }

    # -----------------------------------------------------------------------
    # 6. Optionally switch test signing back off
    # -----------------------------------------------------------------------
    Write-Step 'Test signing'

    if ($DisableTestSigning) {
        $r = Invoke-Native -FilePath 'bcdedit.exe' -Arguments @('/set', '{current}', 'testsigning', 'off')
        if ($r.Output) { Write-Host $r.Output }
        if ($r.ExitCode -eq 0) {
            Write-Warn 'Test signing was switched off in the boot configuration; restart Windows for it to take effect.'
            Write-Warn 'Other test-signed drivers on this PC will stop loading once test signing is off.'
        }
        else {
            Write-Warn "Could not change test signing (bcdedit exit $($r.ExitCode))"
        }
    }
    else {
        Write-Ok 'Test signing was left unchanged (use -DisableTestSigning to switch it off)'
    }

    Write-Host ''
    Write-Host 'Uninstall finished.' -ForegroundColor Green
    if ($published.Count -gt 0 -or -not $deviceRemoved) {
        Write-Host 'Some items could not be removed immediately; restarting Windows and running this script again usually finishes the cleanup.' -ForegroundColor Yellow
    }
    Finish 0
}
catch {
    Write-Err ('Unexpected failure: ' + $_.Exception.Message)
    Write-Host $_.ScriptStackTrace -ForegroundColor DarkGray
    Finish 1
}
