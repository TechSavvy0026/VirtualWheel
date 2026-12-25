param()

# Read-only environment check for building/running the Virtual Wheel project.
# Nothing is installed or changed by this script.

$ErrorActionPreference = 'Continue'
$kitsRoot = Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Windows Kits\10'
$vswhere = Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Microsoft Visual Studio\Installer\vswhere.exe'

function Write-Check {
    param([string]$State, [string]$Name, [string]$Detail)
    $color = switch ($State) {
        'OK'   { 'Green' }
        'WARN' { 'Yellow' }
        default { 'Red' }
    }
    Write-Host ("[{0,-4}] {1}: {2}" -f $State, $Name, $Detail) -ForegroundColor $color
}

function Find-KitTool {
    param([string]$Name)
    foreach ($sub in @('bin', 'Tools')) {
        $root = Join-Path $kitsRoot $sub
        if (-not (Test-Path -LiteralPath $root)) { continue }
        $hits = @(Get-ChildItem -LiteralPath $root -Recurse -File -Filter $Name -ErrorAction SilentlyContinue)
        if ($hits.Count -eq 0) { continue }
        $x64 = $hits | Where-Object { $_.FullName -match '\\x64\\' } | Sort-Object FullName -Descending | Select-Object -First 1
        if ($x64) { return $x64.FullName }
        return ($hits | Sort-Object FullName -Descending | Select-Object -First 1).FullName
    }
    return $null
}

Write-Host ''
Write-Host 'Virtual Wheel environment check' -ForegroundColor Cyan
Write-Host '================================' -ForegroundColor Cyan

# OS
$os = [Environment]::OSVersion.Version
$osOk = $os.Build -ge 22000
Write-Check ($(if ($osOk) { 'OK' } else { 'WARN' })) 'Windows build' ("{0} (build {1}); the driver INF targets Windows 11 build 22000+" -f $os, $os.Build)

# Administrator
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if ($isAdmin) {
    Write-Check 'OK' 'Administrator' 'current session is elevated'
} else {
    Write-Check 'WARN' 'Administrator' 'not elevated; driver install/uninstall scripts will ask for elevation themselves'
}

# Secure Boot
$secureBoot = $null
try {
    $secureBoot = Confirm-SecureBootUEFI -ErrorAction Stop
} catch {
    $secureBoot = $null
}

if ($null -eq $secureBoot) {
    Write-Check 'WARN' 'Secure Boot' 'could not be queried (needs admin or UEFI may be unavailable)'
} elseif ($secureBoot) {
    Write-Check 'WARN' 'Secure Boot' 'ENABLED - a test-signed driver will not load until Secure Boot is disabled in UEFI (or the package is production/attestation signed)'
} else {
    Write-Check 'OK' 'Secure Boot' 'disabled or not supported'
}

# Test signing: kernel state via NtQuerySystemInformation(SystemCodeIntegrityInformation)
# (CodeIntegrityOptions bit 0x02 = TESTSIGN). Language independent.
$testSigning = $false
$testSigningProbeOk = $false
try {
    if (-not ('VirtualWheelCiProbe' -as [type])) {
        Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class VirtualWheelCiProbe
{
    [DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(int SystemInformationClass, IntPtr SystemInformation, int SystemInformationLength, out int ReturnLength);
    public static int GetOptions()
    {
        int size = 8;
        IntPtr buffer = Marshal.AllocHGlobal(size);
        try
        {
            Marshal.WriteInt32(buffer, 0, size);
            Marshal.WriteInt32(buffer, 4, 0);
            int returned;
            int status = NtQuerySystemInformation(103, buffer, size, out returned);
            if (status != 0) return -1;
            return Marshal.ReadInt32(buffer, 4);
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }
}
'@
    }
    $ciOptions = [VirtualWheelCiProbe]::GetOptions()
    if ($ciOptions -ge 0) {
        $testSigningProbeOk = $true
        $testSigning = (($ciOptions -band 0x02) -ne 0)
    }
} catch { }

if (-not $testSigningProbeOk) {
    Write-Check 'WARN' 'Test signing' 'state could not be read'
} elseif ($testSigning) {
    Write-Check 'OK' 'Test signing' 'enabled and active in the running kernel'
} else {
    Write-Check 'WARN' 'Test signing' 'not active; scripts\install-driver.ps1 enables it with bcdedit (one reboot required)'
}

# VBS / Memory integrity (HVCI): on newer Windows 11 builds these can make
# "bcdedit /set testsigning on" fail with Access denied even when elevated.
$dgQueried = $false
$vbsRunning = $false
$hvciRunning = $false
try {
    $dg = Get-CimInstance -ClassName Win32_DeviceGuard -Namespace 'root\Microsoft\Windows\DeviceGuard' -ErrorAction Stop
    $dgQueried = $true
    $vbsRunning = ($dg.VirtualizationBasedSecurityStatus -eq 2)
    $hvciRunning = (@($dg.SecurityServicesRunning) -contains 2)
} catch { }
if (-not $dgQueried) {
    Write-Check 'WARN' 'VBS / Memory integrity' 'state could not be queried'
} elseif ($vbsRunning -or $hvciRunning) {
    Write-Check 'WARN' 'VBS / Memory integrity' ("running (VBS={0}, HVCI={1}); if 'bcdedit /set testsigning on' says Access denied, turn Memory integrity off or enable test signing from Safe Mode (docs\INSTALL.md)" -f $vbsRunning, $hvciRunning)
} else {
    Write-Check 'OK' 'VBS / Memory integrity' 'not running'
}

# .NET SDK / runtime
$dotnet = Get-Command dotnet -ErrorAction SilentlyContinue
if ($dotnet) {
    $sdks = @(& dotnet --list-sdks 2>$null)
    $runtimes = @(& dotnet --list-runtimes 2>$null)
    $hasSdk = [bool]($sdks | Where-Object { $_ -match '^10\.' })
    $hasDesktop = [bool]($runtimes | Where-Object { $_ -match '^Microsoft\.WindowsDesktop\.App 10\.' })
    if ($hasSdk) {
        Write-Check 'OK' '.NET SDK' (($sdks | Where-Object { $_ -match '^10\.' }) -join '; ')
    } else {
        Write-Check 'WARN' '.NET SDK' ('no .NET 10 SDK found; found: ' + ($sdks -join '; '))
    }
    if ($hasDesktop) {
        Write-Check 'OK' '.NET Desktop Runtime' (($runtimes | Where-Object { $_ -match '^Microsoft\.WindowsDesktop\.App 10\.' }) -join '; ')
    } else {
        Write-Check 'WARN' '.NET Desktop Runtime' 'Microsoft.WindowsDesktop.App 10.x not found; the client exe needs it to run'
    }
} else {
    Write-Check 'FAIL' '.NET SDK' 'dotnet not found; install the .NET 10 SDK to build the client'
}

# Visual Studio / MSBuild
$vsPath = $null
$msbuild = $null
if (Test-Path -LiteralPath $vswhere) {
    $vsPath = (& $vswhere -latest -products * -property installationPath 2>$null | Select-Object -First 1)
    if ($vsPath) {
        $msbuild = (& $vswhere -latest -products * -requires Microsoft.Component.MSBuild -find 'MSBuild\**\Bin\MSBuild.exe' 2>$null | Select-Object -First 1)
    }
}
if (-not $msbuild) {
    $cmd = Get-Command msbuild -ErrorAction SilentlyContinue
    if ($cmd) { $msbuild = $cmd.Source }
}
if ($msbuild) {
    Write-Check 'OK' 'MSBuild' $msbuild
} else {
    Write-Check 'FAIL' 'MSBuild' 'not found; install Visual Studio 2022 (Community or Build Tools) with "Desktop development with C++"'
}

# Driver platform toolset (comes from the Visual Studio WDK component, not just the standalone WDK)
$driverToolset = $null
if ($vsPath) {
    $driverToolset = Get-ChildItem -Path (Join-Path $vsPath 'MSBuild\Microsoft\VC\*\Platforms\*\PlatformToolsets\WindowsUserModeDriver10.0') -ErrorAction SilentlyContinue |
        Select-Object -First 1
}
if ($driverToolset) {
    Write-Check 'OK' 'Driver toolset' $driverToolset.FullName
} else {
    Write-Check 'WARN' 'Driver toolset' 'WindowsUserModeDriver10.0 not installed in Visual Studio; build-driver.ps1 will use the direct cl.exe/link.exe fallback. For the standard MSBuild driver build add the "Windows Driver Kit Build Tools" component (Visual Studio Installer -> Modify -> Individual components)'
}

# WDK
$inf2cat = Find-KitTool 'inf2cat.exe'
$signtool = Find-KitTool 'signtool.exe'
$devcon = Find-KitTool 'devcon.exe'
if (-not $devcon) {
    $stagedDevcon = Join-Path (Split-Path -Parent $PSScriptRoot) 'build\tools\devcon.exe'
    if (Test-Path -LiteralPath $stagedDevcon) { $devcon = $stagedDevcon }
}
$hidport = $null
if (Test-Path -LiteralPath (Join-Path $kitsRoot 'Include')) {
    $hidport = Get-ChildItem -LiteralPath (Join-Path $kitsRoot 'Include') -Recurse -File -Filter 'hidport.h' -ErrorAction SilentlyContinue | Select-Object -First 1
}

Write-Check ($(if ($hidport) { 'OK' } else { 'FAIL' })) 'WDK headers' ($(if ($hidport) { $hidport.FullName } else { 'hidport.h not found; install the Windows 11 WDK matching your SDK' }))
Write-Check ($(if ($inf2cat) { 'OK' } else { 'FAIL' })) 'Inf2Cat' ($(if ($inf2cat) { $inf2cat } else { 'not found (WDK not installed?)' }))
Write-Check ($(if ($signtool) { 'OK' } else { 'FAIL' })) 'signtool' ($(if ($signtool) { $signtool } else { 'not found (WDK not installed?)' }))
Write-Check ($(if ($devcon) { 'OK' } else { 'WARN' })) 'devcon' ($(if ($devcon) { $devcon } else { 'not found; needed to create the root\VirtualWheel device (normally installed with the WDK)' }))

# Built artifacts
$projectRoot = Split-Path -Parent $PSScriptRoot
$exe = Join-Path $projectRoot 'client\bin\Release\net10.0-windows\VirtualWheelClient.exe'
$pkg = Join-Path $projectRoot 'build\driver\VirtualWheel.inf'
Write-Check ($(if (Test-Path -LiteralPath $exe) { 'OK' } else { 'WARN' })) 'Client build' ($(if (Test-Path -LiteralPath $exe) { $exe } else { 'not built yet; run scripts\build-client.ps1' }))
Write-Check ($(if (Test-Path -LiteralPath $pkg) { 'OK' } else { 'WARN' })) 'Driver package' ($(if (Test-Path -LiteralPath $pkg) { $pkg } else { 'not built yet; run scripts\build-driver.ps1 (needs Visual Studio + WDK)' }))

Write-Host ''
