# Axon release packaging — publish + Velopack pack → dist\
# Usage:  .\tasks\release.ps1 [-Version 0.9.0]
# Prereq: dotnet tool install -g vpk     (Velopack CLI)
# Output: dist\Axon-win-Setup.exe (installer), dist\Axon-win-Portable.zip, dist\releases.win.json (update feed)
# Publishing a release: upload the dist\ artifacts to a GitHub Release, set UpdateFeedUrl in settings to the
# repo URL — installed apps then auto-update (silent download, applies on quit).
param([string]$Version = "0.9.0")

$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
$src = Join-Path $root "src"
$publish = Join-Path $root "dist\publish"
$dist = Join-Path $root "dist"

Write-Host "1/2 publish (framework-dependent win-x64; user machines get the .NET prompt if runtime missing)"
dotnet publish (Join-Path $src "Axon.App\Axon.App.csproj") -c Release -r win-x64 --self-contained false `
    -p:Version=$Version -o $publish
if ($LASTEXITCODE -ne 0) { throw "publish failed" }

Write-Host "2/2 vpk pack"
vpk pack --packId Axon --packTitle "Axon" --packVersion $Version --packAuthors "Axon" `
    --packDir $publish --mainExe Axon.exe --icon (Join-Path $src "Axon.App\Assets\axon.ico") `
    --outputDir $dist
if ($LASTEXITCODE -ne 0) { throw "vpk pack failed" }

Write-Host "done → $dist"
Get-ChildItem $dist -File | Format-Table Name, @{n="MB";e={[math]::Round($_.Length/1MB,1)}}
