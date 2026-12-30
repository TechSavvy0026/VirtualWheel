param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release'
)

# Builds the Windows Forms client and the VirtualWheelPresence helper service.
# Requires the .NET 10 SDK.
# The protocol self-tests are separate: dotnet run --project tests\ProtocolTests -c Release

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'client\VirtualWheelClient.csproj'
$serviceProject = Join-Path $root 'service\VirtualWheelService.csproj'

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    Write-Host 'ERROR: dotnet was not found. Install the .NET 10 SDK.' -ForegroundColor Red
    exit 1
}

Write-Host "Building VirtualWheelClient ($Configuration)..." -ForegroundColor Cyan
& dotnet build $project -c $Configuration --nologo
if ($LASTEXITCODE -ne 0) {
    Write-Host "Client build failed (exit code $LASTEXITCODE)." -ForegroundColor Red
    exit $LASTEXITCODE
}

Write-Host "Building VirtualWheelService ($Configuration)..." -ForegroundColor Cyan
& dotnet build $serviceProject -c $Configuration --nologo
if ($LASTEXITCODE -ne 0) {
    Write-Host "Service build failed (exit code $LASTEXITCODE)." -ForegroundColor Red
    exit $LASTEXITCODE
}

$output = Join-Path $root "client\bin\$Configuration\net10.0-windows"
$serviceOutput = Join-Path $root "service\bin\$Configuration\net10.0-windows"
Write-Host ''
Write-Host "Client built:  $(Join-Path $output 'VirtualWheelClient.exe')" -ForegroundColor Green
Write-Host "Service built: $(Join-Path $serviceOutput 'VirtualWheelService.exe')" -ForegroundColor Green
Write-Host 'Install/update the visibility helper with: powershell -ExecutionPolicy Bypass -File scripts\install-service.ps1' -ForegroundColor Cyan
exit 0
