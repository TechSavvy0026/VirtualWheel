param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release',

    [ValidateSet('x64', 'ARM64')]
    [string]$Platform = 'x64',

    [switch]$Rebuild
)

# Builds the UMDF 2 HID minidriver with Visual Studio MSBuild + the WDK and
# stages VirtualWheel.inf / VirtualWheel.dll / VirtualWheel.cat into
# build\driver, together with a copy of devcon.exe in build\tools.
#
# If Visual Studio lacks the WDK driver platform toolset
# (WindowsUserModeDriver10.0 -> MSB8020), the script falls back to compiling
# and linking the driver directly with cl.exe/link.exe and the standalone
# WDK headers/libraries. That still needs the VS C++ tools and the WDK.
#
# Prerequisites:
#   * Visual Studio 2022 (Community or Build Tools) with "Desktop development with C++"
#   * Windows 11 SDK + matching Windows 11 WDK (gives hidport.h, stampinf,
#     inf2cat, signtool and usually devcon)
#   * Optional for the MSBuild driver build: the "Windows Driver Kit Build Tools"
#     component for VS 2022 (adds the WindowsUserModeDriver10.0 toolset)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$driverDir = Join-Path $root 'driver'
$project = Join-Path $driverDir 'VirtualWheel.vcxproj'
$stage = Join-Path $root 'build\driver'
$toolsStage = Join-Path $root 'build\tools'
$kitsRoot = Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Windows Kits\10'
$vswhere = Join-Path ([Environment]::GetFolderPath('ProgramFilesX86')) 'Microsoft Visual Studio\Installer\vswhere.exe'

function Find-KitTool {
    param([string]$Name)
    foreach ($sub in @('bin', 'Tools')) {
        $kitRoot = Join-Path $kitsRoot $sub
        if (-not (Test-Path -LiteralPath $kitRoot)) { continue }
        $hits = @(Get-ChildItem -LiteralPath $kitRoot -Recurse -File -Filter $Name -ErrorAction SilentlyContinue)
        if ($hits.Count -eq 0) { continue }
        $x64 = @($hits | Where-Object { $_.FullName -match '\\x64\\' } | Sort-Object FullName -Descending)
        if ($x64.Count -gt 0) { return $x64[0].FullName }
        return ($hits | Sort-Object FullName -Descending | Select-Object -First 1).FullName
    }
    return $null
}

function Invoke-Native {
    param(
        [string]$FilePath,
        [string[]]$Arguments = @(),
        [string]$WorkingDirectory = ''
    )
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    $pushed = $false
    if ($WorkingDirectory) {
        Push-Location -LiteralPath $WorkingDirectory
        $pushed = $true
    }
    try {
        $lines = @(& $FilePath @Arguments 2>&1 | ForEach-Object { "$_" })
        $code = $LASTEXITCODE
    }
    finally {
        if ($pushed) { Pop-Location }
        $ErrorActionPreference = $previous
    }
    return [pscustomobject]@{
        ExitCode = $code
        Output   = ($lines -join [Environment]::NewLine)
    }
}

# Compiles and links the driver without MSBuild's driver toolset. Uses the
# installed MSVC compiler and the standalone WDK headers/libraries/stub lib.
function Invoke-DirectBuild {
    param(
        [ValidateSet('Debug', 'Release')]
        [string]$Configuration = 'Release',

        [ValidateSet('x64', 'ARM64')]
        [string]$Platform = 'x64',

        [string]$OutDir = ''
    )

    $log = New-Object System.Collections.Generic.List[string]
    $result = [pscustomobject]@{
        Success = $false
        Output  = ''
        DllPath = ''
    }

    try {
        $arch = if ($Platform -eq 'ARM64') { 'arm64' } else { 'x64' }
        $machine = if ($Platform -eq 'ARM64') { 'ARM64' } else { 'X64' }
        $archDefs = if ($Platform -eq 'ARM64') { @('_ARM64_', 'ARM64') } else { @('_AMD64_', 'AMD64') }

        # MSVC toolchain from the Visual Studio C++ workload
        if (-not (Test-Path -LiteralPath $vswhere)) {
            throw 'vswhere.exe was not found; Visual Studio 2022 C++ Build Tools are required.'
        }
        $vsInstall = @(& $vswhere -latest -products * -requires Microsoft.VisualStudio.Component.VC.Tools.x86.x64 -property installationPath 2>$null) | Select-Object -First 1
        if (-not $vsInstall) {
            throw 'Visual Studio C++ tools (MSVC) were not found.'
        }
        $msvcBase = Join-Path $vsInstall 'VC\Tools\MSVC'
        $msvc = $null
        if (Test-Path -LiteralPath $msvcBase) {
            $msvc = @(Get-ChildItem -LiteralPath $msvcBase -Directory -ErrorAction SilentlyContinue |
                Sort-Object Name -Descending |
                Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName "bin\Hostx64\$arch\cl.exe") } |
                Select-Object -First 1)
            if ($msvc.Count -gt 0) { $msvc = $msvc[0] } else { $msvc = $null }
        }
        if (-not $msvc) {
            throw "cl.exe for Hostx64/$arch was not found under $msvcBase."
        }
        $cl = Join-Path $msvc.FullName "bin\Hostx64\$arch\cl.exe"
        $link = Join-Path $msvc.FullName "bin\Hostx64\$arch\link.exe"

        $rc = Find-KitTool 'rc.exe'
        if (-not $rc) {
            throw 'rc.exe was not found under the Windows Kits folder.'
        }

        # Windows SDK / WDK headers (pick the newest installed kit that has hidport.h)
        $sdkRoot = Join-Path $kitsRoot 'Include'
        $sdk = $null
        if (Test-Path -LiteralPath $sdkRoot) {
            $sdk = @(Get-ChildItem -LiteralPath $sdkRoot -Directory -ErrorAction SilentlyContinue |
                Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'km\hidport.h') } |
                Sort-Object Name -Descending |
                Select-Object -First 1)
            if ($sdk.Count -gt 0) { $sdk = $sdk[0] } else { $sdk = $null }
        }
        if (-not $sdk) {
            throw 'No Windows SDK/WDK include directory with km\hidport.h was found. Install the Windows 11 WDK.'
        }
        $sdkVer = $sdk.Name
        $sdkInc = $sdk.FullName

        # UMDF 2.15 headers and stub library (matches UmdfLibraryVersion=2.15.0 in the INX)
        $wdfVer = '2.15'
        $wdfInc = Join-Path $kitsRoot "Include\wdf\umdf\$wdfVer"
        $wdfLib = Join-Path $kitsRoot "Lib\wdf\umdf\$arch\$wdfVer"
        if (-not (Test-Path -LiteralPath (Join-Path $wdfInc 'wdf.h')) -or
            -not (Test-Path -LiteralPath (Join-Path $wdfLib 'WdfDriverStubUm.lib'))) {
            throw "UMDF $wdfVer headers/libs were not found under $kitsRoot (needed by the driver INF)."
        }

        if (-not $OutDir) {
            $OutDir = Join-Path $root 'build\direct'
        }
        if (Test-Path -LiteralPath $OutDir) {
            Remove-Item -LiteralPath $OutDir -Recurse -Force
        }
        New-Item -ItemType Directory -Force -Path $OutDir | Out-Null

        # WDK/SDK include directories must come before the MSVC include
        # directory: the WDK's km\crt headers have to be paired with the WDK's
        # own crtdefs.h, not with MSVC's standalone one.
        $includes = @(
            (Join-Path $sdkInc 'km'),
            (Join-Path $sdkInc 'km\crt'),
            (Join-Path $sdkInc 'um'),
            (Join-Path $sdkInc 'shared'),
            (Join-Path $sdkInc 'ucrt'),
            $wdfInc,
            $driverDir,
            (Join-Path $msvc.FullName 'include')
        )
        $incArgs = @()
        foreach ($dir in $includes) { $incArgs += ('/I' + $dir) }

        $libPaths = @(
            $wdfLib,
            (Join-Path $kitsRoot "Lib\$sdkVer\um\$arch"),
            (Join-Path $kitsRoot "Lib\$sdkVer\ucrt\$arch"),
            (Join-Path $msvc.FullName "lib\$arch")
        )
        foreach ($dir in $libPaths) {
            if (-not (Test-Path -LiteralPath $dir)) {
                throw "Required library directory not found: $dir"
            }
        }

        $log.Add("Direct build ($Platform|$Configuration)")
        $log.Add("  cl:   $cl")
        $log.Add("  link: $link")
        $log.Add("  rc:   $rc")
        $log.Add("  SDK/WDK: $sdkVer, UMDF $wdfVer, out: $OutDir")

        # 1. Compile C sources
        $optFlags = if ($Configuration -eq 'Debug') { @('/Od', '/Zi', '/DDBG=1') } else { @('/O2') }
        $defs = @('_UNICODE', 'UNICODE', '_WIN64', '_ATL_NO_WIN_SUPPORT') + $archDefs
        $defArgs = @()
        foreach ($d in $defs) { $defArgs += ('/D' + $d) }

        $objs = @()
        foreach ($srcName in @('VirtualWheel.c', 'util.c')) {
            $srcPath = Join-Path $driverDir $srcName
            $objPath = Join-Path $OutDir ([IO.Path]::GetFileNameWithoutExtension($srcName) + '.obj')
            $clArgs = @('/nologo', '/c', '/W3', '/wd4005', '/GS', '/Gy', '/Gd', '/Zc:wchar_t-') + $optFlags + $defArgs + $incArgs + @("/Fo$objPath", $srcPath)
            $r = Invoke-Native -FilePath $cl -Arguments $clArgs -WorkingDirectory $OutDir
            if ($r.Output) { $log.Add($r.Output) }
            if ($r.ExitCode -ne 0 -or -not (Test-Path -LiteralPath $objPath)) {
                $log.Add("Compiling $srcName failed (exit $($r.ExitCode)).")
                $result.Output = ($log -join [Environment]::NewLine)
                return $result
            }
            $objs += $objPath
        }

        # 2. Compile resources
        $resPath = Join-Path $OutDir 'VirtualWheel.res'
        $rcFile = Join-Path $driverDir 'VirtualWheel.rc'
        $rcInc = @(
            (Join-Path $sdkInc 'um'),
            (Join-Path $sdkInc 'shared'),
            (Join-Path $sdkInc 'km'),
            (Join-Path $msvc.FullName 'include')
        )
        # MSVC include last here too, so SDK/WDK headers win over MSVC's.
        $rcArgs = @('/nologo')
        foreach ($dir in $rcInc) { $rcArgs += ('/I' + $dir) }
        $rcArgs += @("/fo$resPath", $rcFile)
        $r = Invoke-Native -FilePath $rc -Arguments $rcArgs -WorkingDirectory $OutDir
        if ($r.Output) { $log.Add($r.Output) }
        if ($r.ExitCode -ne 0 -or -not (Test-Path -LiteralPath $resPath)) {
            $log.Add("Compiling VirtualWheel.rc failed (exit $($r.ExitCode)).")
            $result.Output = ($log -join [Environment]::NewLine)
            return $result
        }

        # 3. Link the UMDF DLL (WdfDriverStubUm.lib exports FxDriverEntryUm)
        $dllPath = Join-Path $OutDir 'VirtualWheel.dll'
        $linkArgs = @('/nologo', '/DLL', "/OUT:$dllPath", "/MACHINE:$machine", '/SUBSYSTEM:WINDOWS', '/INCREMENTAL:NO')
        foreach ($dir in $libPaths) { $linkArgs += ('/LIBPATH:' + $dir) }
        $linkArgs += '/IGNORE:4198,4010,4037,4039,4065,4070,4078,4087,4089,4221,4108,4088,4218,4235'
        $linkArgs += $objs
        $linkArgs += $resPath
        $linkArgs += @('WdfDriverStubUm.lib', 'ntdll.lib', 'mincore.lib', 'OneCoreUAP.lib')
        $r = Invoke-Native -FilePath $link -Arguments $linkArgs -WorkingDirectory $OutDir
        if ($r.Output) { $log.Add($r.Output) }
        if ($r.ExitCode -ne 0 -or -not (Test-Path -LiteralPath $dllPath)) {
            $log.Add("Linking VirtualWheel.dll failed (exit $($r.ExitCode)).")
            $result.Output = ($log -join [Environment]::NewLine)
            return $result
        }

        $result.Success = $true
        $result.DllPath = $dllPath
        $result.Output = ($log -join [Environment]::NewLine)
        return $result
    }
    catch {
        $log.Add('ERROR: ' + $_.Exception.Message)
        $result.Output = ($log -join [Environment]::NewLine)
        return $result
    }
}

# ---------------------------------------------------------------------------
# Locate MSBuild
# ---------------------------------------------------------------------------
$msbuild = $null
if (Test-Path -LiteralPath $vswhere) {
    $msbuild = (& $vswhere -latest -products * -requires Microsoft.Component.MSBuild -find 'MSBuild\**\Bin\MSBuild.exe' 2>$null | Select-Object -First 1)
}
if (-not $msbuild) {
    $cmd = Get-Command msbuild -ErrorAction SilentlyContinue
    if ($cmd) { $msbuild = $cmd.Source }
}

if (-not $msbuild) {
    Write-Host 'ERROR: MSBuild was not found.' -ForegroundColor Red
    Write-Host ''
    Write-Host 'Install the driver toolchain first:'
    Write-Host '  1. Visual Studio 2022 (Community or Build Tools) with the "Desktop development with C++"'
    Write-Host '     workload and the Windows 11 SDK.'
    Write-Host '  2. The Windows 11 WDK matching that SDK (provides hidport.h, driver MSBuild targets,'
    Write-Host '     stampinf, inf2cat, signtool and devcon).'
    Write-Host 'Then run scripts\check-prereqs.ps1 and try again.'
    exit 1
}

$inf2cat = Find-KitTool 'inf2cat.exe'
if (-not $inf2cat) {
    Write-Host 'WARNING: inf2cat.exe was not found under the Windows Kits folder.' -ForegroundColor Yellow
    Write-Host '         If the build fails with missing hidport.h or stampinf, install the Windows 11 WDK.' -ForegroundColor Yellow
}

Write-Host "Building $project ($Configuration|$Platform)..." -ForegroundColor Cyan
Write-Host "MSBuild: $msbuild"

$msbuildArgs = @($project, "/p:Configuration=$Configuration", "/p:Platform=$Platform", '/m', '/verbosity:minimal')
if ($Rebuild) { $msbuildArgs += '/t:Rebuild' }

$build = Invoke-Native -FilePath $msbuild -Arguments $msbuildArgs
$directBuilt = $false
$directDll = $null

if ($build.ExitCode -ne 0) {
    $missingToolset = ($build.Output -match 'WindowsUserModeDriver10\.0|MSB8020')
    if ($missingToolset) {
        Write-Host 'MSBuild cannot load the WindowsUserModeDriver10.0 driver toolset.' -ForegroundColor Yellow
        Write-Host 'Trying the direct cl.exe/link.exe fallback with the standalone WDK...' -ForegroundColor Yellow
        $direct = Invoke-DirectBuild -Configuration $Configuration -Platform $Platform -OutDir (Join-Path $root 'build\direct')
        if ($direct.Output) { Write-Host $direct.Output }
        if ($direct.Success) {
            $directBuilt = $true
            $directDll = $direct.DllPath
            Write-Host 'Direct driver build succeeded.' -ForegroundColor Green
        }
        else {
            Write-Host "Driver build failed: both MSBuild and the direct fallback failed (MSBuild exit $($build.ExitCode))." -ForegroundColor Red
            Write-Host ''
            Write-Host 'The direct fallback needs the VS C++ toolchain (cl.exe/link.exe) and the' -ForegroundColor Yellow
            Write-Host 'standalone Windows 11 WDK. If those are installed, check the errors above.' -ForegroundColor Yellow
            Write-Host 'For the standard MSBuild driver build, add the "Windows Driver Kit Build Tools"' -ForegroundColor Yellow
            Write-Host 'component to Visual Studio 2022 and run scripts\check-prereqs.ps1.' -ForegroundColor Yellow
            exit $build.ExitCode
        }
    }
    else {
        Write-Host $build.Output
        Write-Host "Driver build failed (exit code $($build.ExitCode))." -ForegroundColor Red
        if ($build.Output -match 'stampinf\.exe.*could not be run|MSB6004|MSB4019') {
            Write-Host 'The Windows 11 WDK / driver platform toolset does not seem to be installed for this Visual Studio.' -ForegroundColor Yellow
            Write-Host 'Install the WDK matching the Windows SDK, then run scripts\check-prereqs.ps1.' -ForegroundColor Yellow
        }
        exit $build.ExitCode
    }
}
else {
    Write-Host $build.Output
}

# ---------------------------------------------------------------------------
# Locate build artifacts (never pick up stale files sitting in driver\ itself)
# ---------------------------------------------------------------------------
function Find-Artifact {
    param([string]$Name, [string]$PreferDir = '')
    # Never pick up source files sitting in driver\ itself; only build output.
    $files = @(Get-ChildItem -LiteralPath $driverDir -Recurse -File -Filter $Name -ErrorAction SilentlyContinue |
        Where-Object { $_.DirectoryName -ne $driverDir } |
        Sort-Object LastWriteTime -Descending)
    if ($files.Count -eq 0) { return $null }
    if ($PreferDir) {
        $preferred = @($files | Where-Object { $_.DirectoryName -eq $PreferDir })
        if ($preferred.Count -gt 0) { return $preferred[0].FullName }
    }
    return $files[0].FullName
}

function Test-StampedInf {
    param([string]$Path, [string]$Decor)
    if (-not $Path) { return $false }
    if (-not (Test-Path -LiteralPath $Path)) { return $false }
    $text = Get-Content -LiteralPath $Path -Raw
    # Only inspect directive lines, not comments (the header text mentions placeholders).
    $directives = [regex]::Replace($text, '(?m)^\s*;.*$', '')
    if ($directives -match '\$ARCH\$' -or $directives -match '\$UMDFVERSION\$') { return $false }
    return ($directives -match ("(?m)^\[VirtualWheelMfr\." + [regex]::Escape($Decor) + '\.10\.0\.\.\.22000\]'))
}

New-Item -ItemType Directory -Force -Path $stage | Out-Null

if ($directBuilt) {
    $dll = $directDll
    # Direct build does not stamp the INF; the Stampinf step below creates it.
    $inf = $null
    $cat = $null
}
else {
    $dll = Find-Artifact 'VirtualWheel.dll'

    if (-not $dll) {
        Write-Host 'ERROR: VirtualWheel.dll was not produced by the build.' -ForegroundColor Red
        Write-Host '       Look in the build output above for the failing compiler/linker step.' -ForegroundColor Red
        exit 1
    }

    # Prefer the INF and catalog sitting next to the freshly built DLL.
    $dllDir = Split-Path -Parent $dll
    $inf = Find-Artifact 'VirtualWheel.inf' -PreferDir $dllDir
    $cat = Find-Artifact 'VirtualWheel.cat' -PreferDir $dllDir
}

# ---------------------------------------------------------------------------
# Fallback: run Stampinf ourselves if MSBuild did not emit a stamped INF
# ---------------------------------------------------------------------------
$decor = if ($Platform -eq 'ARM64') { 'NTarm64' } else { 'NTamd64' }

if (-not (Test-StampedInf -Path $inf -Decor $decor)) {
    if ($inf) {
        Write-Host "Build output INF at $inf is not stamped for $decor; running Stampinf manually..." -ForegroundColor Yellow
    }
    $inf = $null

    $stampinf = Find-KitTool 'stampinf.exe'
    if (-not $stampinf) {
        Write-Host 'ERROR: no stamped VirtualWheel.inf was produced and stampinf.exe was not found.' -ForegroundColor Red
        Write-Host '       Install the Windows 11 WDK so that the INX file can be converted to an INF.' -ForegroundColor Red
        exit 1
    }

    $inx = Join-Path $driverDir 'VirtualWheel.inx'
    $workDir = Join-Path $root 'build\stampinf'
    New-Item -ItemType Directory -Force -Path $workDir | Out-Null
    $workInf = Join-Path $workDir 'VirtualWheel.inf'

    # Stampinf edits the file given to -f in place. Work on a copy named
    # VirtualWheel.inf so the source .inx is never touched.
    # Older Stampinf builds expect -a amd64, newer documentation says x64.
    # Try candidates and keep the first output that has the right decoration.
    $archCandidates = if ($Platform -eq 'ARM64') { @('arm64') } else { @('amd64', 'x64') }

    foreach ($arch in $archCandidates) {
        Copy-Item -LiteralPath $inx -Destination $workInf -Force
        # -u needs three components (2.15.0), -v pins the package version.
        $stamp = Invoke-Native -FilePath $stampinf -Arguments @('-f', $workInf, '-a', $arch, '-u', '2.15.0', '-v', '1.0.1.0', '-d', '*') -WorkingDirectory $workDir

        if (Test-StampedInf -Path $workInf -Decor $decor) {
            $inf = $workInf
            Write-Host "Stamped VirtualWheel.inf with Stampinf (-a $arch)." -ForegroundColor Green
            break
        }

        Write-Host "Stampinf attempt with -a $arch did not yield a usable INF (exit $($stamp.ExitCode))." -ForegroundColor Yellow
        if ($stamp.Output) { Write-Host $stamp.Output }
    }
}

if (-not $inf) {
    Write-Host 'ERROR: could not produce a stamped VirtualWheel.inf.' -ForegroundColor Red
    Write-Host '       Check that the WDK Stampinf tool works and that VirtualWheel.inx is valid.' -ForegroundColor Red
    exit 1
}

# ---------------------------------------------------------------------------
# Stage the driver package
# ---------------------------------------------------------------------------
Copy-Item -LiteralPath $inf -Destination (Join-Path $stage 'VirtualWheel.inf') -Force
Copy-Item -LiteralPath $dll -Destination (Join-Path $stage 'VirtualWheel.dll') -Force
Write-Host "Staged VirtualWheel.inf  <- $inf"
Write-Host "Staged VirtualWheel.dll  <- $dll"
if ($cat) {
    Copy-Item -LiteralPath $cat -Destination (Join-Path $stage 'VirtualWheel.cat') -Force
    Write-Host "Staged VirtualWheel.cat  <- $cat"
}
else {
    # Do not leave a stale catalog from an earlier build next to a new DLL.
    Remove-Item -LiteralPath (Join-Path $stage 'VirtualWheel.cat') -Force -ErrorAction SilentlyContinue
    Write-Host 'No VirtualWheel.cat from the build; install-driver.ps1 creates and signs it with Inf2Cat.' -ForegroundColor Yellow
}

# ---------------------------------------------------------------------------
# Copy devcon for the install/uninstall scripts
# ---------------------------------------------------------------------------
$devcon = Find-KitTool 'devcon.exe'
if (-not $devcon) {
    $cmd = Get-Command devcon.exe -ErrorAction SilentlyContinue
    if ($cmd) { $devcon = $cmd.Source }
}
if ($devcon) {
    New-Item -ItemType Directory -Force -Path $toolsStage | Out-Null
    Copy-Item -LiteralPath $devcon -Destination (Join-Path $toolsStage 'devcon.exe') -Force
    Write-Host "Staged devcon.exe        <- $devcon"
}
else {
    Write-Host 'devcon.exe was not found under the WDK; install-driver.ps1 needs it to create root\VirtualWheel.' -ForegroundColor Yellow
    Write-Host 'If your WDK really has no devcon.exe, download it from the WDK tools or place it in build\tools\devcon.exe.' -ForegroundColor Yellow
}

Write-Host ''
Write-Host "Driver package ready in: $stage" -ForegroundColor Green
Write-Host 'Next: run scripts\install-driver.ps1 (it will ask for elevation).'
exit 0
