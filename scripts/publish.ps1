# Publishes this version of Hoshi: copy into the git folder, build, push, release, update manifest.json.
# Run from the unzipped project:  powershell -ExecutionPolicy Bypass -File scripts\publish.ps1
# Safe to run again if a step fails.
param(
    [string]$Repo = "C:\Users\Chad\Desktop\stereo_project\Hoshi Plugin\Hoshi-repo",
    [string]$Version = "1.1.2.0",
    [string]$Changelog = "Pick individual movies and episodes on the dashboard and run only those, once."
)
$ErrorActionPreference = "Stop"
$source = Split-Path $PSScriptRoot -Parent
# Unpacked straight into the git folder: use that folder, wherever it is.
if (Test-Path (Join-Path $source ".git")) { $Repo = $source }
$tag = "v$Version"
$zipName = "Hoshi_$Version.zip"
$url = "https://github.com/CMHash/Hoshi/releases/download/$tag/$zipName"

function Step($text) { Write-Host "`n== $text" -ForegroundColor Cyan }
function Check($what) { if ($LASTEXITCODE -ne 0) { throw "$what failed. Nothing after this step was done." } }
function CommitAndPush($message) {
    git add -A; Check "git add"
    git diff --cached --quiet
    if ($LASTEXITCODE -ne 0) { git commit -m $message; Check "git commit" }
    git push origin main; Check "git push"
}

if (-not (Test-Path (Join-Path $source "build.yaml"))) { throw "Run the publish.ps1 that is inside the unzipped Hoshi project, in its scripts folder." }
if (-not (Test-Path (Join-Path $Repo ".git"))) { throw "No git folder at $Repo. Pass the right one with -Repo." }
if ((Resolve-Path $source).Path -eq (Resolve-Path $Repo).Path) { $copy = $false } else { $copy = $true }
Set-Location $Repo

Step "Getting the latest from GitHub"
git pull origin main --no-rebase --no-edit; Check "git pull"

if ($copy) {
    Step "Copying $Version into the git folder"
    robocopy $source $Repo /E /XD .git bin obj dist node_modules /XF manifest.json icon.png /NFL /NDL /NJH /NJS
    if ($LASTEXITCODE -ge 8) { throw "Copy failed." }
}

Step "Building"
$out = Join-Path $Repo "dist\Hoshi_$Version"
$zip = Join-Path $Repo "dist\$zipName"
dotnet publish src\Jellyfin.Plugin.Hoshi -c Release -o $out; Check "Build"
Compress-Archive -Path (Join-Path $out "Jellyfin.Plugin.Hoshi.dll"), (Join-Path $out "Hoshi.Core.dll") -DestinationPath $zip -Force

Step "Pushing the source"
CommitAndPush "Hoshi $Version"

Step "Creating release $tag"
if (Get-Command gh -ErrorAction SilentlyContinue) {
    $ErrorActionPreference = "Continue"
    gh release view $tag --repo CMHash/Hoshi *> $null
    $exists = ($LASTEXITCODE -eq 0)
    $ErrorActionPreference = "Stop"
    if ($exists) { Write-Host "$tag already exists, keeping its file."; $global:LASTEXITCODE = 0 }
    else { gh release create $tag $zip --repo CMHash/Hoshi --target main --title "Hoshi $Version" --notes $Changelog }
    Check "GitHub release (if you are not signed in, run: gh auth login)"
} else {
    Write-Host "In the browser: attach this file, then press Publish release:`n  $zip"
    Start-Process "https://github.com/CMHash/Hoshi/releases/new?tag=$tag&title=Hoshi%20$Version"
    Start-Process explorer.exe "/select,`"$zip`""
    Read-Host "Press Enter AFTER the release is published" | Out-Null
}

Step "Checking the released file"
# The checksum comes from the downloaded release, so it always matches what Jellyfin will fetch.
$check = Join-Path ([IO.Path]::GetTempPath()) $zipName
Invoke-WebRequest -Uri $url -OutFile $check -UseBasicParsing
$md5 = (Get-FileHash $check -Algorithm MD5).Hash.ToLower()

Step "Updating manifest.json"
$path = Join-Path $Repo "manifest.json"
$text = [IO.File]::ReadAllText($path)
if ($text -match ('"version"\s*:\s*"' + [regex]::Escape($Version) + '"')) {
    if ($text -notmatch $md5) { throw "manifest.json already lists $Version with another checksum. Set it to $md5 by hand." }
    Write-Host "Already listed."
} else {
    $entry = [ordered]@{
        version = $Version; changelog = $Changelog; targetAbi = "12.0.0.0"; sourceUrl = $url; checksum = $md5
        timestamp = (Get-Date).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ")
    } | ConvertTo-Json
    $match = [regex]::Match($text, '"versions"\s*:\s*\[')
    if (-not $match.Success) { throw "Could not find the versions list in manifest.json." }
    $new = $text.Insert($match.Index + $match.Length, "`n$entry,")
    $null = $new | ConvertFrom-Json   # stops here if the result is not valid JSON
    [IO.File]::WriteAllText($path, $new, (New-Object Text.UTF8Encoding $false))
}
CommitAndPush "Manifest: Hoshi $Version"

Write-Host "`nDone. In Jellyfin: Dashboard > Plugins > Catalog > Hoshi > update to $Version, restart, then Ctrl+F5." -ForegroundColor Green
Write-Host "Jellyfin caches the manifest, so the update can take a few minutes to appear."
