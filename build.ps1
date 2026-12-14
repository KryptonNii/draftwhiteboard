# Builds the release artifacts into .\artifacts:
#   artifacts\installer\DraftWhiteboard-<version>-win-x64.msi            (installer, self-contained)
#   artifacts\portable\DraftWhiteboard-<version>-win-x64-portable.exe    (single file, no install)
# Requires the .NET 10 SDK. The WiX toolset is restored from NuGet automatically.
param([string]$Version = "1.2.0")

$ErrorActionPreference = "Stop"
$root = $PSScriptRoot
$project = Join-Path $root "src\DraftWhiteboard\DraftWhiteboard.csproj"
$artifacts = Join-Path $root "artifacts"
$publish = Join-Path $artifacts "publish"
$portable = Join-Path $artifacts "portable"

function Invoke-Step([string]$What, [scriptblock]$Action) {
    Write-Host "==> $What"
    & $Action
    if ($LASTEXITCODE -ne 0) { throw "$What failed (exit code $LASTEXITCODE)" }
}

if (Test-Path $artifacts) { Remove-Item $artifacts -Recurse -Force }

Invoke-Step "Publish self-contained app" {
    dotnet publish $project -c Release -r win-x64 --self-contained true `
        -p:Version=$Version -p:PublishReadyToRun=true -p:DebugType=none -o $publish
}

Invoke-Step "Publish portable single-file exe" {
    dotnet publish $project -c Release -r win-x64 --self-contained true `
        -p:Version=$Version -p:PublishReadyToRun=true -p:DebugType=none `
        -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true `
        -p:EnableCompressionInSingleFile=true -o $portable
}
Rename-Item (Join-Path $portable "DraftWhiteboard.exe") "DraftWhiteboard-$Version-win-x64-portable.exe"

Invoke-Step "Build MSI installer" {
    dotnet build (Join-Path $root "installer\DraftWhiteboard.Installer.wixproj") -c Release `
        -p:Version=$Version "-p:AppPublishDir=$publish" -o (Join-Path $artifacts "installer")
}

Write-Host ""
Get-ChildItem (Join-Path $artifacts "installer\*.msi"), (Join-Path $portable "*.exe") |
    ForEach-Object { "{0,8:N1} MB  {1}" -f ($_.Length / 1MB), $_.FullName }
