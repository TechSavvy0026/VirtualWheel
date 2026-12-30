param(
    [switch]$Elevated,
    [switch]$NoPause
)

# Stops and removes the VirtualWheelService game visibility helper and its
# files under %ProgramFiles%\VirtualWheel. The driver, device and OEM keys are
# removed separately by uninstall-driver.ps1.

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

$serviceName = 'VirtualWheelPresence'
$installDir = Join-Path $env:ProgramFiles 'VirtualWheel'
$logDir = Join-Path $env:ProgramData 'VirtualWheel'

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

Write-Host ''
Write-Host 'Virtual Wheel game visibility helper removal' -ForegroundColor White
Write-Host '=============================================' -ForegroundColor White

try {
    Write-Step 'Stopping the Virtual Wheel client'
    $clients = @(Get-Process -Name 'VirtualWheelClient' -ErrorAction SilentlyContinue)
    if ($clients.Count -gt 0) {
        $clients | Stop-Process -Force -ErrorAction SilentlyContinue
        Start-Sleep -Milliseconds 700
        Write-Ok "Stopped $($clients.Count) client process(es)"
    }
    else {
        Write-Ok 'Client is not running'
    }

    Write-Step 'Stopping and deleting the helper service'
    $existing = Get-Service -Name $serviceName -ErrorAction SilentlyContinue
    if ($null -eq $existing) {
        Write-Ok "Service $serviceName is not installed"
    }
    else {
        if ($existing.Status -ne 'Stopped') {
            try { Stop-Service -Name $serviceName -Force -ErrorAction SilentlyContinue } catch { }
            $deadline = (Get-Date).AddSeconds(12)
            do {
                Start-Sleep -Milliseconds 300
                $existing = Get-Service -Name $serviceName -ErrorAction SilentlyContinue
            }
            while ($null -ne $existing -and $existing.Status -ne 'Stopped' -and (Get-Date) -lt $deadline)
        }
        $r = Invoke-Native -FilePath 'sc.exe' -Arguments @('delete', $serviceName)
        if ($r.Output) { Write-Host $r.Output }
        $deadline = (Get-Date).AddSeconds(10)
        do {
            Start-Sleep -Milliseconds 300
            $still = Get-Service -Name $serviceName -ErrorAction SilentlyContinue
        }
        while ($null -ne $still -and (Get-Date) -lt $deadline)

        if ($null -eq $still) {
            Write-Ok "Removed service $serviceName"
        }
        else {
            Write-Warn "Service $serviceName is still marked for deletion; it will disappear after the next reboot."
        }
    }

    Write-Step 'Re-enabling the virtual wheel device'
    # The helper disables root\VirtualWheel while disconnected. Without the
    # helper nothing would re-enable it, so restore the old always-visible
    # behaviour before removing the service files.
    $wheelDevices = @()
    $candidates = @(Get-PnpDevice -ErrorAction SilentlyContinue |
        Where-Object { $_.InstanceId -like 'ROOT\HIDCLASS\*' -or $_.InstanceId -like 'ROOT\VIRTUALWHEEL\*' })
    foreach ($candidate in $candidates) {
        try {
            $hw = @((Get-PnpDeviceProperty -InstanceId $candidate.InstanceId -KeyName 'DEVPKEY_Device_HardwareIds' -ErrorAction Stop).Data)
        }
        catch { $hw = @() }
        if (@($hw | Where-Object { $_ -ieq 'root\VirtualWheel' }).Count -gt 0) {
            $wheelDevices += $candidate
        }
    }

    if ($wheelDevices.Count -eq 0) {
        Write-Ok 'No root\VirtualWheel device found'
    }
    else {
        foreach ($dev in $wheelDevices) {
            $alreadyOk = $false
            try {
                $problem = Get-PnpDeviceProperty -InstanceId $dev.InstanceId -KeyName 'DEVPKEY_Device_ProblemCode' -ErrorAction Stop
                if ($problem.Data -eq 0) { $alreadyOk = $true }
            }
            catch { }

            if ($alreadyOk) {
                Write-Ok "$($dev.InstanceId) is already enabled"
                continue
            }

            $r = Invoke-Native -FilePath 'pnputil.exe' -Arguments @('/enable-device', $dev.InstanceId)
            if ($r.ExitCode -eq 0) {
                Write-Ok "Enabled $($dev.InstanceId) (wheel is visible again without the helper)"
            }
            else {
                Write-Warn "Could not enable $($dev.InstanceId) automatically; run 'pnputil /enable-device $($dev.InstanceId)' as administrator."
            }
        }
    }

    Write-Step 'Removing helper files'
    if (Test-Path -LiteralPath $installDir) {
        Remove-Item -LiteralPath $installDir -Recurse -Force -ErrorAction SilentlyContinue
        if (Test-Path -LiteralPath $installDir) {
            Write-Warn "Could not remove $installDir completely; remove it manually if needed."
        }
        else {
            Write-Ok "Removed $installDir"
        }
    }
    else {
        Write-Ok 'No helper files to remove'
    }

    if (Test-Path -LiteralPath $logDir) {
        Get-ChildItem -LiteralPath $logDir -File -ErrorAction SilentlyContinue | Where-Object { $_.Name -like 'service.log*' } | Remove-Item -Force -ErrorAction SilentlyContinue
        $left = @(Get-ChildItem -LiteralPath $logDir -Force -ErrorAction SilentlyContinue)
        if ($left.Count -eq 0) {
            Remove-Item -LiteralPath $logDir -Force -ErrorAction SilentlyContinue
        }
    }

    Write-Host ''
    Write-Host 'Helper removal finished.' -ForegroundColor Green
    Finish 0
}
catch {
    Write-Host ('ERROR: ' + $_.Exception.Message) -ForegroundColor Red
    Write-Host $_.ScriptStackTrace -ForegroundColor DarkGray
    Finish 1
}
