param(
    [switch]$Elevated,
    [switch]$NoPause
)

# Installs (or updates) and starts the VirtualWheelService Windows service.
#
# The service is a tiny LocalSystem helper that owns the virtual wheel's
# PnP presence. It disables the root\VirtualWheel device while the client is
# disconnected (so games stop detecting the G920) and enables it again while
# the client has a live Arduino serial stream. Running it as a service means
# the client never needs administrator rights or a UAC prompt at run time.
#
# Prerequisites:
#   - driver already installed with scripts\install-driver.ps1
#   - service built with scripts\build-client.ps1 (builds client + service)
#   - administrator rights (this script self-elevates)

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
    if ($NoPause) { $argList += '-NoPause' }

    Write-Host 'Requesting administrator rights (a UAC prompt will appear)...' -ForegroundColor Cyan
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
$serviceSource = Join-Path $root 'service\bin\Release\net10.0-windows'
$serviceSourceExe = Join-Path $serviceSource 'VirtualWheelService.exe'
$installDir = Join-Path $env:ProgramFiles 'VirtualWheel'
$serviceExe = Join-Path $installDir 'VirtualWheelService.exe'
$serviceName = 'VirtualWheelPresence'
$serviceDisplayName = 'Virtual Wheel Game Visibility'
$serviceDescription = 'Hides the virtual G920 wheel from games while the Virtual Wheel client is disconnected and exposes it while Arduino serial frames are live.'
$logPath = Join-Path $env:ProgramData 'VirtualWheel\service.log'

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

function Get-DeviceHardwareIds {
    param([string]$InstanceId)
    try {
        return @((Get-PnpDeviceProperty -InstanceId $InstanceId -KeyName 'DEVPKEY_Device_HardwareIds' -ErrorAction Stop).Data)
    }
    catch {
        return @()
    }
}

function Get-WheelRootDevices {
    $found = @()
    $candidates = @(Get-PnpDevice -ErrorAction SilentlyContinue |
        Where-Object { $_.InstanceId -like 'ROOT\HIDCLASS\*' -or $_.InstanceId -like 'ROOT\VIRTUALWHEEL\*' })
    foreach ($candidate in $candidates) {
        $hw = @(Get-DeviceHardwareIds -InstanceId $candidate.InstanceId)
        if (@($hw | Where-Object { $_ -ieq 'root\VirtualWheel' }).Count -gt 0) { $found += $candidate }
    }
    return $found
}

Write-Host ''
Write-Host 'Virtual Wheel game visibility helper installation' -ForegroundColor White
Write-Host '=================================================' -ForegroundColor White

try {
    Write-Step 'Checking the helper build'
    if (-not (Test-Path -LiteralPath $serviceSourceExe)) {
        Write-Err "Service build not found: $serviceSourceExe"
        Write-Host '   Build it first: powershell -ExecutionPolicy Bypass -File scripts\build-client.ps1' -ForegroundColor Yellow
        Finish 1
    }
    Write-Ok "Service build: $serviceSourceExe"

    $wheelDevices = @(Get-WheelRootDevices)
    if ($wheelDevices.Count -eq 0) {
        Write-Warn 'No root\VirtualWheel device found yet; install the driver with scripts\install-driver.ps1 first.'
        Write-Warn 'The helper can still be installed; it will look for the device again when the client connects.'
    }
    else {
        Write-Ok "Virtual wheel device: $($wheelDevices[0].InstanceId)"
    }

    Write-Step 'Stopping the client and any previous helper'
    $clients = @(Get-Process -Name 'VirtualWheelClient' -ErrorAction SilentlyContinue)
    if ($clients.Count -gt 0) {
        $clients | Stop-Process -Force -ErrorAction SilentlyContinue
        Start-Sleep -Milliseconds 700
        Write-Ok "Stopped $($clients.Count) client process(es)"
    }
    else {
        Write-Ok 'Client is not running'
    }

    $existing = Get-Service -Name $serviceName -ErrorAction SilentlyContinue
    if ($null -ne $existing) {
        if ($existing.Status -ne 'Stopped') {
            Write-Host "   Stopping old service $serviceName..."
            try { Stop-Service -Name $serviceName -Force -ErrorAction SilentlyContinue } catch { }
            $deadline = (Get-Date).AddSeconds(12)
            do {
                Start-Sleep -Milliseconds 300
                $existing = Get-Service -Name $serviceName -ErrorAction SilentlyContinue
            }
            while ($null -ne $existing -and $existing.Status -ne 'Stopped' -and (Get-Date) -lt $deadline)
        }
        if ($null -ne $existing -and $existing.Status -ne 'Stopped') {
            Write-Warn "Service $serviceName did not stop cleanly; deleting it anyway."
        }

        $r = Invoke-Native -FilePath 'sc.exe' -Arguments @('delete', $serviceName)
        if ($r.Output) { Write-Host $r.Output }
        $deadline = (Get-Date).AddSeconds(10)
        do {
            Start-Sleep -Milliseconds 300
            $still = Get-Service -Name $serviceName -ErrorAction SilentlyContinue
        }
        while ($null -ne $still -and (Get-Date) -lt $deadline)
        Write-Ok "Removed old service registration $serviceName"
    }
    else {
        Write-Ok 'No previous helper service found'
    }

    Write-Step 'Installing the helper service files'
    if (Test-Path -LiteralPath $installDir) {
        Remove-Item -LiteralPath $installDir -Recurse -Force
    }
    New-Item -ItemType Directory -Force -Path $installDir | Out-Null
    Get-ChildItem -LiteralPath $serviceSource -File | Where-Object { $_.Extension -ne '.pdb' } | ForEach-Object {
        Copy-Item -LiteralPath $_.FullName -Destination (Join-Path $installDir $_.Name) -Force
    }
    Write-Ok "Copied service files to $installDir"

    Write-Step 'Registering and starting the helper service'
    $binaryPath = '"' + $serviceExe + '" --service'
    New-Service -Name $serviceName -BinaryPathName $binaryPath -DisplayName $serviceDisplayName -StartupType Automatic | Out-Null
    $null = Invoke-Native -FilePath 'sc.exe' -Arguments @('description', $serviceName, $serviceDescription)
    $null = Invoke-Native -FilePath 'sc.exe' -Arguments @('failure', $serviceName, 'reset=', '86400', 'actions=', 'restart/5000/restart/5000/restart/5000')
    Write-Ok "Registered $serviceName (automatic start at boot)"

    try {
        Start-Service -Name $serviceName -ErrorAction Stop
    }
    catch {
        Write-Err "Could not start $serviceName`: $($_.Exception.Message)"
        if (Test-Path -LiteralPath $logPath) {
            Write-Host '   Service log:' -ForegroundColor Yellow
            Get-Content -LiteralPath $logPath -Tail 12 | ForEach-Object { Write-Host ("   " + $_) }
        }
        Finish 1
    }

    $deadline = (Get-Date).AddSeconds(10)
    do {
        Start-Sleep -Milliseconds 300
        $svc = Get-Service -Name $serviceName -ErrorAction SilentlyContinue
    }
    while (($null -eq $svc -or $svc.Status -ne 'Running') -and (Get-Date) -lt $deadline)

    if ($null -eq $svc -or $svc.Status -ne 'Running') {
        Write-Err "Service $serviceName did not reach the Running state."
        if (Test-Path -LiteralPath $logPath) {
            Get-Content -LiteralPath $logPath -Tail 12 | ForEach-Object { Write-Host ("   " + $_) }
        }
        Finish 1
    }
    Write-Ok "Service $serviceName is running"

    Start-Sleep -Milliseconds 700
    $disabled = $false
    foreach ($dev in @(Get-WheelRootDevices)) {
        try {
            $problem = Get-PnpDeviceProperty -InstanceId $dev.InstanceId -KeyName 'DEVPKEY_Device_ProblemCode' -ErrorAction Stop
            if ($problem.Data -eq 22) { $disabled = $true }
        }
        catch { }
    }
    if ($disabled) {
        Write-Ok 'Virtual wheel is currently hidden from games (device disabled until the client connects)'
    }
    elseif ($wheelDevices.Count -gt 0) {
        Write-Warn 'Helper is running, but the device is not disabled yet; check the service log after starting the client.'
    }

    Write-Host ''
    Write-Host 'Helper installation complete.' -ForegroundColor Green
    Write-Host 'The virtual G920 is now disabled whenever the client is disconnected.'
    Write-Host 'Start VirtualWheelClient.exe: the wheel appears to games once Arduino frames arrive,'
    Write-Host 'and disappears when you click Disconnect or close the client.'
    Finish 0
}
catch {
    Write-Err ('Unexpected failure: ' + $_.Exception.Message)
    Write-Host $_.ScriptStackTrace -ForegroundColor DarkGray
    Finish 1
}
