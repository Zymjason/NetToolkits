# NetToolkits installer (PowerShell)
#
# Usage:
#   powershell -ExecutionPolicy Bypass -File install.ps1                 # install/update to %LOCALAPPDATA%\Programs\NetToolkits
#   powershell -ExecutionPolicy Bypass -File install.ps1 -Target "D:\Apps\NetToolkits"
#   powershell -ExecutionPolicy Bypass -File install.ps1 -Update -Quiet  # silent in-place update
#   powershell -ExecutionPolicy Bypass -File install.ps1 -Uninstall      # remove the app (keeps traffic history)
#   powershell -ExecutionPolicy Bypass -File install.ps1 -Uninstall -PurgeData
#
# The release also ships "NetToolkits-Setup-<version>.exe", a self-extracting wrapper around this
# script and the portable package. Double-clicking that exe updates an existing installation without
# asking anything; the same exe runs the uninstaller when started with --uninstall.
param(
    [string]$Target = (Join-Path $env:LOCALAPPDATA "Programs\NetToolkits"),
    [string]$Package = "",
    [switch]$Uninstall,
    [switch]$PurgeData,
    [switch]$NoShortcut,
    [switch]$DisableAutoStart,
    [switch]$Update,
    [switch]$Quiet
)

$ErrorActionPreference = "Stop"

$UninstallKey = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\NetToolkits"
$DataDir = Join-Path $env:LOCALAPPDATA "NetToolkits"
$StartMenu = [Environment]::GetFolderPath("Programs")
$DesktopDir = [Environment]::GetFolderPath("Desktop")

function Write-Step($message) { if (-not $Quiet) { Write-Host "==> $message" -ForegroundColor Cyan } }
function Write-Info($message) { if (-not $Quiet) { Write-Host "  $message" -ForegroundColor Gray } }
function Write-Ok($message) { if (-not $Quiet) { Write-Host "  $message" -ForegroundColor Green } }

function New-Shortcut([string]$linkPath, [string]$exePath, [string]$workDir, [string]$arguments = "") {
    try {
        $parent = Split-Path -Parent $linkPath
        if (-not (Test-Path -LiteralPath $parent)) { New-Item -ItemType Directory -Force -Path $parent | Out-Null }
        $shell = New-Object -ComObject WScript.Shell
        $shortcut = $shell.CreateShortcut($linkPath)
        $shortcut.TargetPath = $exePath
        $shortcut.WorkingDirectory = $workDir
        $shortcut.Arguments = $arguments
        $shortcut.Description = "NetToolkits network toolset"
        $shortcut.IconLocation = "$exePath,0"
        $shortcut.Save()
        return $true
    } catch {
        return $false
    }
}

function Stop-NetToolkits {
    $running = @(Get-Process -Name NetToolkits -ErrorAction SilentlyContinue)
    if ($running.Count -eq 0) { return }
    foreach ($process in $running) {
        try { $process.CloseMainWindow() | Out-Null } catch { }
    }
    Start-Sleep -Milliseconds 900
    foreach ($process in @(Get-Process -Name NetToolkits -ErrorAction SilentlyContinue)) {
        try { Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue } catch { }
    }
    Start-Sleep -Milliseconds 400
}

function Remove-Shortcuts {
    foreach ($link in @(
            (Join-Path $StartMenu "NetToolkits.lnk"),
            (Join-Path $StartMenu "卸载 NetToolkits.lnk"),
            (Join-Path $DesktopDir "NetToolkits.lnk"))) {
        if (Test-Path -LiteralPath $link) { Remove-Item -LiteralPath $link -Force -ErrorAction SilentlyContinue }
    }
}

# A standalone uninstaller next to NetToolkits.exe: the "Apps & features" entry keeps working even
# after the setup exe has been deleted, and it can remove its own folder.
function Write-Uninstaller([string]$dir) {
    $script = @'
param([switch]$Quiet)
$ErrorActionPreference = "SilentlyContinue"
$target = Split-Path -Parent $MyInvocation.MyCommand.Path
$key = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\NetToolkits"
Get-Process -Name NetToolkits | ForEach-Object { try { $_.CloseMainWindow() | Out-Null } catch { } }
Start-Sleep -Milliseconds 900
Get-Process -Name NetToolkits | ForEach-Object { try { Stop-Process -Id $_.Id -Force } catch { } }
foreach ($link in @(
        (Join-Path ([Environment]::GetFolderPath("Programs")) "NetToolkits.lnk"),
        (Join-Path ([Environment]::GetFolderPath("Programs")) "卸载 NetToolkits.lnk"),
        (Join-Path ([Environment]::GetFolderPath("Desktop")) "NetToolkits.lnk"))) {
    Remove-Item -LiteralPath $link -Force
}
Remove-Item -Path $key -Recurse -Force
$command = "ping 127.0.0.1 -n 3 >nul & rmdir /s /q ""$target"""
Start-Process -WindowStyle Hidden -FilePath "cmd.exe" -ArgumentList "/c", $command
'@
    Set-Content -Path (Join-Path $dir "uninstall.ps1") -Value $script -Encoding UTF8
}

function Register-UninstallEntry([string]$dir, [string]$version) {
    New-Item -Path $UninstallKey -Force | Out-Null
    $size = 0
    try {
        $size = [int](((Get-ChildItem -LiteralPath $dir -Recurse -File -ErrorAction SilentlyContinue |
                        Measure-Object -Property Length -Sum).Sum) / 1KB)
    } catch { }
    $uninstaller = Join-Path $dir "uninstall.ps1"
    Set-ItemProperty -Path $UninstallKey -Name "DisplayName" -Value "NetToolkits"
    Set-ItemProperty -Path $UninstallKey -Name "DisplayVersion" -Value $version
    Set-ItemProperty -Path $UninstallKey -Name "Publisher" -Value "NetToolkits"
    Set-ItemProperty -Path $UninstallKey -Name "DisplayIcon" -Value (Join-Path $dir "NetToolkits.exe")
    Set-ItemProperty -Path $UninstallKey -Name "InstallLocation" -Value $dir
    Set-ItemProperty -Path $UninstallKey -Name "InstallDate" -Value (Get-Date -Format "yyyyMMdd")
    Set-ItemProperty -Path $UninstallKey -Name "EstimatedSize" -Value $size -Type DWord
    Set-ItemProperty -Path $UninstallKey -Name "NoModify" -Value 1 -Type DWord
    Set-ItemProperty -Path $UninstallKey -Name "NoRepair" -Value 1 -Type DWord
    Set-ItemProperty -Path $UninstallKey -Name "UninstallString" -Value "powershell.exe -NoProfile -ExecutionPolicy Bypass -File `"$uninstaller`""
    Set-ItemProperty -Path $UninstallKey -Name "QuietUninstallString" -Value "powershell.exe -NoProfile -ExecutionPolicy Bypass -File `"$uninstaller`" -Quiet"
}

function Remove-DeleteDirectory([string]$path) {
    for ($attempt = 0; $attempt -lt 10; $attempt++) {
        try {
            if (-not (Test-Path -LiteralPath $path)) { return $true }
            Remove-Item -LiteralPath $path -Recurse -Force -ErrorAction Stop
            return $true
        } catch {
            Start-Sleep -Milliseconds 400
        }
    }
    return $false
}

if ($Uninstall) {
    Write-Step "Uninstalling NetToolkits"
    Stop-NetToolkits
    Remove-Shortcuts
    Remove-Item -Path $UninstallKey -Recurse -Force -ErrorAction SilentlyContinue
    if ($PurgeData) {
        if (Test-Path -LiteralPath $DataDir) { Remove-Item -LiteralPath $DataDir -Recurse -Force -ErrorAction SilentlyContinue }
        Write-Info "Removed traffic history ($DataDir)"
    } else {
        Write-Info "Traffic history in $DataDir was kept."
    }
    if (-not (Remove-DeleteDirectory $Target)) {
        # The installer may be running from inside the target folder; let a detached command finish.
        Start-Process -WindowStyle Hidden -FilePath "cmd.exe" -ArgumentList "/c", "ping 127.0.0.1 -n 3 >nul & rmdir /s /q ""$Target"""
    }
    Write-Ok "NetToolkits removed"
    exit 0
}

Write-Step $(if ($Update) { "Updating NetToolkits" } else { "Installing NetToolkits" })

if (-not $Package) {
    $local = Get-ChildItem -LiteralPath $PSScriptRoot -Filter "NetToolkits-*-portable.zip" -ErrorAction SilentlyContinue |
        Sort-Object Name -Descending | Select-Object -First 1
    if ($local) {
        $Package = $local.FullName
    } else {
        throw "Package not found next to the script. Pass -Package <path to portable zip>."
    }
}
if (-not (Test-Path -LiteralPath $Package)) { throw "Package not found: $Package" }

# Stop the running app first: overwriting a loaded exe/dll would fail with a sharing violation.
Stop-NetToolkits

if (Test-Path -LiteralPath $Target) {
    if (-not (Remove-DeleteDirectory $Target)) { throw "Cannot replace $Target (files are still in use)." }
}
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

$version = ""
try { $version = (Get-Item -LiteralPath $exe).VersionInfo.ProductVersion } catch { }
if ($version -match '^(\d+\.\d+\.\d+(-beta)?)') { $version = $Matches[1] }

Write-Uninstaller $Target
Register-UninstallEntry $Target $version

if (-not $NoShortcut) {
    $startMenuLink = Join-Path $StartMenu "NetToolkits.lnk"
    $startMenuOk = New-Shortcut $startMenuLink $exe $Target
    New-Shortcut (Join-Path $StartMenu "卸载 NetToolkits.lnk") "powershell.exe" $Target `
        "-NoProfile -ExecutionPolicy Bypass -File `"$Target\uninstall.ps1`"" | Out-Null
    $desktopLink = Join-Path $DesktopDir "NetToolkits.lnk"
    # An update must not resurrect a desktop shortcut the user deleted on purpose.
    if ((-not $Update) -or (Test-Path -LiteralPath $desktopLink)) {
        $desktop = New-Shortcut $desktopLink $exe $Target
        if ($desktop) { Write-Info "Desktop shortcut created" }
    }
    if ($startMenuOk) { Write-Info "Start menu shortcut created" }
}

$runtime = & dotnet --list-runtimes 2>$null | Select-String "Microsoft.WindowsDesktop.App 11"
if (-not $runtime) {
    Write-Host "  ! .NET 11 Desktop Runtime not detected." -ForegroundColor Yellow
    Write-Info "Install it from https://dotnet.microsoft.com/download/dotnet/11.0/runtime"
}

Write-Ok ("NetToolkits " + $version + " installed: " + $exe)
if (-not $DisableAutoStart) { Start-Process -FilePath $exe -WorkingDirectory $Target }
