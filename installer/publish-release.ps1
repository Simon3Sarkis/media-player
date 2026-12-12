# Publishes a new version on GitHub: builds the installer and creates a release with it.
# Installed copies of Media Player find it at startup and under Settings > About > Check for updates.
#
# 1. Raise <Version> in ReelPlayer.csproj and commit your changes.
# 2. powershell -ExecutionPolicy Bypass -File installer\publish-release.ps1 -Notes "What's new in this version"
#    (or -NotesFile notes.md for longer notes)
param(
    [string]$Notes = "",
    [string]$NotesFile = ""
)
$ErrorActionPreference = "Stop"
$root = Split-Path $PSScriptRoot -Parent

[xml]$proj = Get-Content (Join-Path $root "ReelPlayer.csproj")
$version = ($proj.Project.PropertyGroup | Where-Object { $_.Version } | Select-Object -First 1).Version
$tag = "v$version"

$published = gh release list --limit 1000 --json tagName --jq '.[].tagName'
if ($published -contains $tag) { throw "$tag is already published. Raise <Version> in ReelPlayer.csproj first." }
if (git -C $root status --porcelain) { throw "There are uncommitted changes. Commit them first, so the release matches the code." }

& (Join-Path $PSScriptRoot "build-installer.ps1")
$setup = Join-Path $root "dist\MediaPlayer-Setup-$version.exe"

Write-Host "== Pushing and publishing $tag"
git -C $root push
if ($LASTEXITCODE) { throw "git push failed" }
$notesArgs = if ($NotesFile) { @("--notes-file", $NotesFile) } elseif ($Notes) { @("--notes", $Notes) } else { @("--generate-notes") }
gh release create $tag $setup --title "Media Player $version" --target (git -C $root rev-parse HEAD) @notesArgs
if ($LASTEXITCODE) { throw "gh release create failed" }
