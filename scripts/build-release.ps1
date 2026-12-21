param(
    [string]$Version = "1.0.0",
    [string]$DistRoot = "",
    [string]$RegistryBaseUrl = "",
    [switch]$SkipRustBuild,
    [switch]$SkipUiBuild
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
$CoreDir = Join-Path $RepoRoot "core"
$UiProj = Join-Path $RepoRoot "ui\Traygent.UI\Traygent.UI.csproj"
$RustReleaseDir = Join-Path $CoreDir "target\release"
$UiReleaseDir = Join-Path $RepoRoot "ui\Traygent.UI\bin\x64\Release\net10.0-windows10.0.26100.0\win-x64"
if ([string]::IsNullOrWhiteSpace($DistRoot)) {
    $DistRoot = Join-Path $RepoRoot "dist"
}

if (-not $SkipRustBuild) {
    Write-Host "=== [1/5] Building Rust Core (release) ===" -ForegroundColor Cyan
    Push-Location $CoreDir
    try {
        cargo build --workspace --release
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    } finally {
        Pop-Location
    }
}

if (-not $SkipUiBuild) {
    Write-Host "=== [2/5] Building Traygent.UI (Release x64) ===" -ForegroundColor Cyan
    dotnet build $UiProj -c Release -p:Platform=x64 -v minimal
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}

Write-Host "=== [3/5] Packing separated .tgcomp components & registry.json ===" -ForegroundColor Cyan
$CompDistDir = Join-Path $DistRoot "components"
& (Join-Path $PSScriptRoot "pack-components.ps1") -OutDir $CompDistDir -BaseUrl $RegistryBaseUrl -SkipBuild
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "=== [4/5] Assembling Core staging & Portable ZIP ===" -ForegroundColor Cyan
$CoreStage = Join-Path $DistRoot "staging\core"
$PortableStage = Join-Path $DistRoot "staging\portable"
foreach ($d in @($CoreStage, $PortableStage)) {
    if (Test-Path $d) { Remove-Item $d -Recurse -Force }
    New-Item -ItemType Directory -Path $d -Force | Out-Null
}

$excludeExts = @(".pdb")
Get-ChildItem -Path $UiReleaseDir -Force | ForEach-Object {
    if ($_.Name -eq "DefaultComponents") { return }
    if (-not $_.PSIsContainer -and ($excludeExts -contains $_.Extension.ToLowerInvariant())) { return }
    Copy-Item -Path $_.FullName -Destination (Join-Path $CoreStage $_.Name) -Recurse -Force
}

foreach ($bin in @("dock-hub.exe", "dock-ctl.exe", "dock-hook.exe")) {
    $srcBin = Join-Path $RustReleaseDir $bin
    if (-not (Test-Path $srcBin)) { throw "Missing Core binary: $srcBin" }
    Copy-Item $srcBin (Join-Path $CoreStage $bin) -Force
}

Copy-Item (Join-Path $RepoRoot "docs\COMPONENT_SDK.md") (Join-Path $CoreStage "COMPONENT_SDK.md") -Force

Copy-Item (Join-Path $CoreStage "*") $PortableStage -Recurse -Force
Set-Content -Path (Join-Path $PortableStage "portable.flag") -Value "Portable mode: Traygent stores all data under .\data\" -Encoding UTF8
$PortableCompDir = Join-Path $PortableStage "components"
New-Item -ItemType Directory -Path $PortableCompDir -Force | Out-Null
Copy-Item (Join-Path $CompDistDir "*") $PortableCompDir -Force

$PortableZip = Join-Path $DistRoot "Traygent-v$Version-win-x64-portable.zip"
if (Test-Path $PortableZip) { Remove-Item $PortableZip -Force }
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory($PortableStage, $PortableZip, [System.IO.Compression.CompressionLevel]::Optimal, $false)
Write-Host "Created Portable ZIP: $PortableZip ($([math]::Round((Get-Item $PortableZip).Length / 1MB, 2)) MB)" -ForegroundColor Green

Write-Host "=== [5/5] Building Inno Setup installer (if ISCC installed) & SHA256SUMS ===" -ForegroundColor Cyan
$isccCandidates = @(
    "${env:ProgramFiles}\Inno Setup 7\ISCC.exe",
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    "${env:ProgramFiles}\Inno Setup 6\ISCC.exe"
)
$iscc = $isccCandidates | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) {
    $cmd = Get-Command "ISCC.exe" -ErrorAction SilentlyContinue
    if ($cmd) { $iscc = $cmd.Source }
}

$IssPath = Join-Path $RepoRoot "installer\Traygent.iss"
if ($iscc) {
    & $iscc "/DAppVersion=$Version" "/DSourceDir=$CoreStage" "/DOutputDir=$DistRoot" $IssPath
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
} else {
    Write-Host "Inno Setup (ISCC.exe) not found in PATH; compile installer later with: iscc /DAppVersion=$Version `"$IssPath`"" -ForegroundColor Yellow
}

$sumLines = New-Object System.Collections.Generic.List[string]
Get-ChildItem -Path $DistRoot -File | Where-Object { $_.Name -ne "SHA256SUMS.txt" } | Sort-Object Name | ForEach-Object {
    $h = (Get-FileHash -Path $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    $sumLines.Add("$h  $($_.Name)")
}
Get-ChildItem -Path $CompDistDir -File | Sort-Object Name | ForEach-Object {
    $h = (Get-FileHash -Path $_.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    $sumLines.Add("$h  components/$($_.Name)")
}
$SumFile = Join-Path $DistRoot "SHA256SUMS.txt"
[System.IO.File]::WriteAllLines($SumFile, $sumLines, (New-Object System.Text.UTF8Encoding($false)))
Write-Host "Release artifacts written to $DistRoot" -ForegroundColor Green