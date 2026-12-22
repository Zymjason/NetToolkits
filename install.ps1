# NetToolkits installer (PowerShell)
#
# Usage:
#   powershell -ExecutionPolicy Bypass -File install.ps1                 # install to %LOCALAPPDATA%\Programs\NetToolkits
#   powershell -ExecutionPolicy Bypass -File install.ps1 -Target "D:\Apps\NetToolkits"
#   powershell -ExecutionPolicy Bypass -File install.ps1 -Uninstall
#
# The release also ships "NetToolkits-Setup-<version>.exe", a self-extracting wrapper around this
# script and the portable package, for users who prefer a single file.
param(
    [string]$Target = (Join-Path $env:LOCALAPPDATA "Programs\NetToolkits"),
    [string]$Package = "",
    [switch]$Uninstall,
    [switch]$NoShortcut,
    [switch]$DisableAutoStart
)

$ErrorActionPreference = "Stop"

function Write-Info($message) { Write-Host "  $message" -ForegroundColor Gray }
function Write-Ok($message) { Write-Host "  $message" -ForegroundColor Green }

function New-Shortcut([string]$linkPath, [string]$exePath, [string]$workDir) {
    try {
        $parent = Split-Path -Parent $linkPath
        if (-not (Test-Path -LiteralPath $parent)) { New-Item -ItemType Directory -Force -Path $parent | Out-Null }
        $shell = New-Object -ComObject WScript.Shell
        $shortcut = $shell.CreateShortcut($linkPath)
        $shortcut.TargetPath = $exePath
        $shortcut.WorkingDirectory = $workDir
        $shortcut.Description = "NetToolkits network toolset"
        $shortcut.Save()
        return $true
    } catch {
        return $false
    }
}

if ($Uninstall) {
    Write-Host "==> Uninstalling NetToolkits" -ForegroundColor Cyan
    foreach ($link in @(
            (Join-Path ([Environment]::GetFolderPath("Programs")) "NetToolkits.lnk"),
            (Join-Path ([Environment]::GetFolderPath("Desktop")) "NetToolkits.lnk"))) {
        if (Test-Path -LiteralPath $link) { Remove-Item -LiteralPath $link -Force }
    }
    if (Test-Path -LiteralPath $Target) { Remove-Item -LiteralPath $Target -Recurse -Force }
    Write-Ok "Removed: $Target"
    Write-Info "Flow history in %LOCALAPPDATA%\NetToolkits was kept."
    exit 0
}

Write-Host "==> Installing NetToolkits" -ForegroundColor Cyan
if (-not $Package) {
    $local = Join-Path $PSScriptRoot "NetToolkits-0.1.0-beta-portable.zip"
    if (Test-Path -LiteralPath $local) {
        $Package = $local
    } else {
        throw "Package not found next to the script. Pass -Package <path to portable zip>."
    }
}
if (-not (Test-Path -LiteralPath $Package)) { throw "Package not found: $Package" }

if (Test-Path -LiteralPath $Target) { Remove-Item -LiteralPath $Target -Recurse -Force }
New-Item -ItemType Directory -Force -Path $Target | Out-Null
# Windows PowerShell 5.1's Expand-Archive cannot read some zips (it needs a .NET Framework overload),
# so prefer the .NET API and fall back to the cmdlet only when the assembly is unavailable.
$extracted = $false
try {
    Add-Type -AssemblyName System.IO.Compression.FileSystem -ErrorAction Stop
    [System.IO.Compression.ZipFile]::ExtractToDirectory($Package, $Target)
    $extracted = $true
} catch {
    Write-Info "ZipFile unavailable, falling back to Expand-Archive"
}
if (-not $extracted) {
    Expand-Archive -LiteralPath $Package -DestinationPath $Target -Force
}
Write-Info "Extracted to $Target"

$exe = Join-Path $Target "NetToolkits.exe"
if (-not (Test-Path -LiteralPath $exe)) { throw "NetToolkits.exe missing after extraction." }

if (-not $NoShortcut) {
    $startMenu = New-Shortcut (Join-Path ([Environment]::GetFolderPath("Programs")) "NetToolkits.lnk") $exe $Target
    $desktop = New-Shortcut (Join-Path ([Environment]::GetFolderPath("Desktop")) "NetToolkits.lnk") $exe $Target
    if ($startMenu) { Write-Info "Start menu shortcut created" }
    if ($desktop) { Write-Info "Desktop shortcut created" }
}

$runtime = & dotnet --list-runtimes 2>$null | Select-String "Microsoft.WindowsDesktop.App 11"
if (-not $runtime) {
    Write-Host "  ! .NET 11 Desktop Runtime not detected." -ForegroundColor Yellow
    Write-Info "Install it from https://dotnet.microsoft.com/download/dotnet/11.0/runtime"
}

Write-Ok "NetToolkits installed: $exe"
if (-not $DisableAutoStart) { Start-Process -FilePath $exe -WorkingDirectory $Target }
Start-Process -FilePath $exe -WorkingDirectory $Target
