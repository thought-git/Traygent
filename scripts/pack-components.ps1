param(
    [string]$OutDir = "",
    [string]$BaseUrl = "",
    [switch]$SkipBuild
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
$CoreDir = Join-Path $RepoRoot "core"
$ReleaseDir = Join-Path $CoreDir "target\release"
if ([string]::IsNullOrWhiteSpace($OutDir)) {
    $OutDir = Join-Path $RepoRoot "dist\components"
}

if (-not $SkipBuild) {
    Push-Location $CoreDir
    try {
        cargo build --workspace --release
        if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
    } finally {
        Pop-Location
    }
}

$DockCtl = Join-Path $ReleaseDir "dock-ctl.exe"
if (-not (Test-Path $DockCtl)) {
    throw "dock-ctl.exe not found at $DockCtl"
}

$StageRoot = Join-Path $OutDir "_stage"
if (Test-Path $StageRoot) { Remove-Item $StageRoot -Recurse -Force }
New-Item -ItemType Directory -Path $OutDir -Force | Out-Null
New-Item -ItemType Directory -Path $StageRoot -Force | Out-Null

function Pack-One {
    param([string]$Id, [scriptblock]$PreparePayload)
    $manifestSrc = Join-Path $RepoRoot "components\agent-adapter\$Id\manifest.json"
    $m = Get-Content $manifestSrc -Raw | ConvertFrom-Json
    $ver = $m.version
    $stage = Join-Path $StageRoot "$Id-$ver"
    New-Item -ItemType Directory -Path (Join-Path $stage "payload") -Force | Out-Null
    Copy-Item $manifestSrc (Join-Path $stage "manifest.json") -Force
    & $PreparePayload $stage
    $outFile = Join-Path $OutDir "$Id-$ver.tgcomp"
    Write-Host "Packing $Id@$ver -> $outFile"
    & $DockCtl component pack $stage --out $outFile
    if ($LASTEXITCODE -ne 0) { throw "Failed to pack $Id@$ver" }
}

Pack-One "antigravity" {
    param($stage)
    Copy-Item (Join-Path $ReleaseDir "adapter-antigravity.exe") (Join-Path $stage "payload\adapter-antigravity.exe") -Force
}

Pack-One "codex" {
    param($stage)
    Copy-Item (Join-Path $ReleaseDir "adapter-codex.exe") (Join-Path $stage "payload\adapter-codex.exe") -Force
}

Pack-One "deepseek_harness" {
    param($stage)
    $dshSrc = Join-Path $RepoRoot "integrations\dsh-traygent"
    $dshDst = Join-Path $stage "payload\dsh-traygent"
    Copy-Item $dshSrc $dshDst -Recurse -Force
}

foreach ($extraKind in @("theme-pack", "extension-pack")) {
    $kindDir = Join-Path $RepoRoot "components\$extraKind"
    if (Test-Path $kindDir) {
        Get-ChildItem -Path $kindDir -Directory | ForEach-Object {
            $mPath = Join-Path $_.FullName "manifest.json"
            if (-not (Test-Path $mPath)) { return }
            $m = Get-Content $mPath -Raw | ConvertFrom-Json
            $id = $m.id
            $ver = $m.version
            $outFile = Join-Path $OutDir "$id-$ver.tgcomp"
            Write-Host "Packing $extraKind/$id@$ver -> $outFile"
            & $DockCtl component pack $_.FullName --out $outFile
            if ($LASTEXITCODE -ne 0) { throw "Failed to pack $extraKind/$id@$ver" }
        }
    }
}

Remove-Item $StageRoot -Recurse -Force

$regOut = Join-Path $OutDir "registry.json"
Write-Host "Building registry -> $regOut"
& $DockCtl component build-registry --dir $OutDir --base-url $BaseUrl --out $regOut
if ($LASTEXITCODE -ne 0) { throw "Failed to build registry.json" }