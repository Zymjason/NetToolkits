# NetToolkits build script: build.ps1 [-Version 0.1.0-beta]
# Requires the .NET 11 SDK on Windows x64. Outputs to artifacts/:
#   NetToolkits-Setup-<ver>.exe        installer (preferred download)
#   NetToolkits-<ver>-portable.zip     portable package (NetToolkits.exe + DLLs)
#   SHA256SUMS.txt                     checksums of every artifact
#
# Version rule (docs/VERSIONING.md): a.b.c[-beta]
#   a major = new module, b minor = new module capability, c patch = fixes/polish
#   a == 0 must keep the -beta suffix, a >= 1 must not.
param(
    [string]$Version = ""
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$props = Join-Path $root "Directory.Build.props"

if ([string]::IsNullOrWhiteSpace($Version)) {
    [xml]$xml = Get-Content $props
    $major = ($xml.Project.PropertyGroup.NetToolkitsMajor | Select-Object -First 1).ToString()
    $minor = ($xml.Project.PropertyGroup.NetToolkitsMinor | Select-Object -First 1).ToString()
    $patch = ($xml.Project.PropertyGroup.NetToolkitsPatch | Select-Object -First 1).ToString()
    $Version = "$major.$minor.$patch"
    if ($major -eq "0") { $Version = "$Version-beta" }
}

if ($Version -notmatch '^(\d+)\.(\d+)\.(\d+)(-beta)?$') {
    throw "Version must be a.b.c or a.b.c-beta (got: $Version), see docs/VERSIONING.md"
}
$majorNum = [int]$Matches[1]
$isBeta = [bool]$Matches[4]
if ($majorNum -eq 0 -and -not $isBeta) { throw "A test build (major 0) must carry the -beta suffix (got: $Version)" }
if ($majorNum -ge 1 -and $isBeta) { throw "A stable build (major >= 1) must not carry -beta (got: $Version)" }

$numeric = ($Version -replace '-beta$', '') + ".0"

$project = Join-Path $root "src\NetToolkits\NetToolkits.csproj"
$publish = Join-Path $root "artifacts\publish"
$zip = Join-Path $root ("artifacts\NetToolkits-{0}-portable.zip" -f $Version)
$setup = Join-Path $root ("artifacts\NetToolkits-Setup-{0}.exe" -f $Version)
$sums = Join-Path $root "artifacts\SHA256SUMS.txt"

Write-Host "==> NetToolkits $Version" -ForegroundColor Cyan
Remove-Item $publish -Recurse -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force (Join-Path $root "artifacts") | Out-Null

dotnet publish $project -c Release -r win-x64 `
    -p:Version=$Version -p:FileVersion=$numeric -p:AssemblyVersion=$numeric `
    -o $publish
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }

Copy-Item (Join-Path $root "README.md") (Join-Path $publish "README.md") -Force
Copy-Item (Join-Path $root "LICENSE") (Join-Path $publish "LICENSE") -Force
New-Item -ItemType Directory -Force (Join-Path $publish "data") | Out-Null
Copy-Item (Join-Path $root "data\*.json") (Join-Path $publish "data") -Force

if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path (Join-Path $publish "*") -DestinationPath $zip -CompressionLevel Optimal
Write-Host "==> portable: $zip ($([math]::Round((Get-Item $zip).Length / 1MB, 1)) MB)" -ForegroundColor Green

# Installer: Inno Setup when present, otherwise the bundled C# bootstrapper produces the same exe.
$iscc = $null
foreach ($candidate in @("${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 6\ISCC.exe")) {
    if ($candidate -and (Test-Path $candidate)) { $iscc = $candidate; break }
}
if ($iscc) {
    & $iscc "/DMyVersion=$Version" "/DMyNumeric=$numeric" "/DSourceDir=$publish" "/DOutputDir=$(Join-Path $root 'artifacts')" (Join-Path $root "installer\NetToolkitsSetup.iss")
    if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed" }
} else {
    Write-Host "==> Inno Setup not found, building the bundled installer" -ForegroundColor Yellow
    dotnet run --project (Join-Path $root "installer\Pack\Pack.csproj") -c Release -- $Version $zip (Join-Path $root "install.ps1") $setup
    if ($LASTEXITCODE -ne 0) { throw "installer bootstrapper failed" }
}
Write-Host "==> installer: $setup ($([math]::Round((Get-Item $setup).Length / 1MB, 1)) MB)" -ForegroundColor Green

$lines = @()
foreach ($f in Get-ChildItem (Join-Path $root "artifacts") -File | Where-Object { $_.Name -ne "SHA256SUMS.txt" }) {
    $lines += ("{0}  {1}" -f (Get-FileHash $f.FullName -Algorithm SHA256).Hash, $f.Name)
}
Set-Content -Path $sums -Value ($lines -join "`r`n") -Encoding ascii
Write-Host "==> checksums: $sums" -ForegroundColor Green
$lines | ForEach-Object { Write-Host "   $_" }
