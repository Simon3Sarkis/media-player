# Builds dist\MediaPlayer-Setup-<version>.exe:
#   1. publishes a self-contained MediaPlayer.exe (no .NET install needed on the target PC)
#   2. bundles mpv next to it
#   3. compiles the Inno Setup installer
# Usage:  powershell -ExecutionPolicy Bypass -File installer\build-installer.ps1 [-MpvDir "C:\Program Files\MPV Player"]
param(
    [string]$MpvDir = "C:\Program Files\MPV Player",
    [string]$Iscc = "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
)
$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent
$stage = Join-Path $root "dist\stage"

[xml]$proj = Get-Content (Join-Path $root "ReelPlayer.csproj")
$version = ($proj.Project.PropertyGroup | Where-Object { $_.Version } | Select-Object -First 1).Version

if (-not (Test-Path (Join-Path $MpvDir "mpv.exe"))) { throw "mpv.exe not found in $MpvDir (winget install shinchiro.mpv)" }
if (-not (Test-Path $Iscc)) {
    $Iscc = "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe"
    if (-not (Test-Path $Iscc)) { throw "Inno Setup not found (winget install JRSoftware.InnoSetup)" }
}

Write-Host "== Publishing Media Player $version"
if (Test-Path $stage) { Remove-Item -Recurse -Force $stage }
dotnet publish (Join-Path $root "ReelPlayer.csproj") -c Release -o $stage -nologo
if ($LASTEXITCODE) { throw "dotnet publish failed" }

Write-Host "== Bundling mpv from $MpvDir"
New-Item -ItemType Directory -Force (Join-Path $stage "mpv\mpv") | Out-Null
Copy-Item (Join-Path $MpvDir "mpv.exe") (Join-Path $stage "mpv")
Get-ChildItem $MpvDir -Filter *.dll | Copy-Item -Destination (Join-Path $stage "mpv")
if (Test-Path (Join-Path $MpvDir "mpv\fonts.conf")) { Copy-Item (Join-Path $MpvDir "mpv\fonts.conf") (Join-Path $stage "mpv\mpv") }

Write-Host "== Writing file associations"
$extensions = ".mkv", ".mp4", ".m4v", ".mov", ".avi", ".wmv", ".webm", ".ts", ".m2ts", ".mts", ".mpg", ".mpeg",
              ".vob", ".flv", ".3gp", ".ogv", ".mxf", ".divx"
$lines = foreach ($ext in $extensions) {
    "Root: HKA; Subkey: `"Software\Classes\$ext\OpenWithProgids`"; ValueType: string; ValueName: `"{#ProgId}`"; ValueData: `"`"; Flags: uninsdeletevalue"
    "Root: HKA; Subkey: `"Software\Classes\Applications\{#AppExe}\SupportedTypes`"; ValueType: string; ValueName: `"$ext`"; ValueData: `"`""
    "Root: HKA; Subkey: `"Software\MediaPlayerApp\Capabilities\FileAssociations`"; ValueType: string; ValueName: `"$ext`"; ValueData: `"{#ProgId}`""
}
Set-Content -Path (Join-Path $PSScriptRoot "associations.iss") -Value $lines -Encoding UTF8

Write-Host "== Compiling installer"
& $Iscc "/DAppVersion=$version" (Join-Path $PSScriptRoot "MediaPlayer.iss")
if ($LASTEXITCODE) { throw "ISCC failed" }
Get-Item (Join-Path $root "dist\MediaPlayer-Setup-$version.exe")
