# Builds a self-contained, single-file Windows x64 release of the overlay and zips it.
# Usage:  ./publish.ps1            (version defaults to 'dev')
#         ./publish.ps1 v0.1.0
param([string]$Version = "dev")

$ErrorActionPreference = "Stop"
$root = $PSScriptRoot

dotnet publish "$root/src/POE2Radar.Overlay/POE2Radar.Overlay.csproj" `
    -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:DebugType=none -p:DebugSymbols=false `
    -p:Deterministic=true -p:ContinuousIntegrationBuild=true `
    -o "$root/publish"

# Research ships next to the overlay (publish/research) so the Control Center's Recover offsets / Map check
# buttons can run it. Same flags; it stays a separate exe, never linked into the overlay.
dotnet publish "$root/src/POE2Radar.Research/POE2Radar.Research.csproj" `
    -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true `
    -p:IncludeNativeLibrariesForSelfExtract=true `
    -p:EnableCompressionInSingleFile=true `
    -p:DebugType=none -p:DebugSymbols=false `
    -p:Deterministic=true -p:ContinuousIntegrationBuild=true `
    -o "$root/publish/research"

# Belt-and-suspenders: never ship .pdb (they embed the build path / dev username).
Remove-Item "$root/publish/*.pdb", "$root/publish/research/*.pdb" -Force -ErrorAction SilentlyContinue

Copy-Item "$root/README.md", "$root/LICENSE" "$root/publish/" -Force
$zip = "$root/POE2Radar-$Version-win-x64.zip"
Compress-Archive -Path "$root/publish/*" -DestinationPath $zip -Force
Write-Host "Built: $zip"
