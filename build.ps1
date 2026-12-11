# Build both halves of In-Raid Menus and produce the release zip.
param(
    [string]$GameDir = "",
    [switch]$SkipClient
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path

if (-not $GameDir) { $GameDir = $env:SPT_GAME_DIR }
if (-not $GameDir) {
    $candidate = 'D:\game\Client.1.0.6.5.46221'
    if (Test-Path $candidate) { $GameDir = $candidate }
}

Write-Host "== Building server mod"
Push-Location (Join-Path $root 'server')
dotnet build -c Release
Pop-Location

if (-not $SkipClient) {
    if (-not $GameDir) { throw 'GameDir not set. Pass -GameDir "D:\path\to\SPT" or set SPT_GAME_DIR.' }
    Write-Host "== Building client plugin (GameDir=$GameDir)"
    Push-Location (Join-Path $root 'client')
    dotnet build -c Release -p:GameDir="$GameDir"
    Pop-Location
}

$serverOut = Join-Path $root 'server\bin\Release\InRaidMenus.Server'
$clientOut = Join-Path $root 'client\bin\Release\InRaidMenusClient.dll'
$release = Join-Path $root 'Release'
$stage = Join-Path $release 'stage'
$zip = Join-Path $release 'InRaidMenus-0.1.54.zip'

if (Test-Path $stage) { Remove-Item -Recurse -Force $stage }
New-Item -ItemType Directory -Force (Join-Path $stage 'SPT_Runtime\user\mods\InRaidMenus.Server') | Out-Null
Copy-Item (Join-Path $serverOut 'InRaidMenus.Server.dll') (Join-Path $stage 'SPT_Runtime\user\mods\InRaidMenus.Server')
Copy-Item (Join-Path $serverOut 'config.json') (Join-Path $stage 'SPT_Runtime\user\mods\InRaidMenus.Server')

if (-not $SkipClient) {
    New-Item -ItemType Directory -Force (Join-Path $stage 'BepInEx\plugins\InRaidMenus') | Out-Null
    Copy-Item $clientOut (Join-Path $stage 'BepInEx\plugins\InRaidMenus')
}

New-Item -ItemType Directory -Force $release | Out-Null
if (Test-Path $zip) { Remove-Item -Force $zip }
Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $zip
Remove-Item -Recurse -Force $stage
Write-Host "== Created $zip"
