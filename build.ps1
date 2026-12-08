param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"
Set-Location $PSScriptRoot

# Pinned dependency commits. Update these together with the submodule pointers and VERSION.txt.
$DarkUiCommit = "7df6f4a5b4e4109d684ffcca67466170f5bd8cf0"
$EngineCommit = "2ab6d45f2509dc474c347f7f72fa57b921776e3a"
$DarkUiUrl = "https://github.com/pearlxcore/DarkUI.git"
$EngineUrl = "https://github.com/pearlxcore/ProsperoPkgTool.git"

function Assert-Command([string]$name) {
    if (-not (Get-Command $name -ErrorAction SilentlyContinue)) {
        throw "$name was not found. Install it and try again."
    }
}

function Ensure-Dependency([string]$path, [string]$url, [string]$commit, [string]$label) {
    if (-not (Test-Path (Join-Path $path ".git"))) {
        if (Test-Path $path) {
            throw "$path exists but is not a git checkout. Remove it and run this script again."
        }
        $parent = Split-Path $path -Parent
        if ($parent -and -not (Test-Path $parent)) {
            New-Item -ItemType Directory -Force $parent | Out-Null
        }
        Write-Host "Cloning $label..."
        & git clone $url $path
        if ($LASTEXITCODE -ne 0) { throw "Could not clone $label from $url." }
        & git -C $path checkout $commit
        if ($LASTEXITCODE -ne 0) { throw "Could not check out $label at $commit." }
    }

    $actual = (& git -C $path rev-parse HEAD).Trim()
    if ($LASTEXITCODE -ne 0) { throw "Could not read the $label commit." }
    if ($actual -ne $commit) {
        throw "$label is at $actual, but this project pins $commit. " +
              "Run 'git submodule update --init --recursive', or update the pin in build.ps1 if the change is intentional."
    }
    Write-Host "${label}: $actual"
}

Assert-Command "git"
Assert-Command "dotnet"

if (Test-Path ".git") {
    Write-Host "Initializing submodules..."
    & git submodule update --init --recursive
    if ($LASTEXITCODE -ne 0) { throw "git submodule update failed." }
}

Ensure-Dependency "extern/DarkUI" $DarkUiUrl $DarkUiCommit "DarkUI"
Ensure-Dependency "extern/ProsperoPkgTool" $EngineUrl $EngineCommit "ProsperoPkgTool"

Write-Host "Building PS5 PKG Tool ($Configuration)..."
& dotnet build ".\PS5PKGTool.slnx" -c $Configuration
if ($LASTEXITCODE -ne 0) { throw "The build failed." }
