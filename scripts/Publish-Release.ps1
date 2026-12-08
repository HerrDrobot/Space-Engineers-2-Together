param(
    [string]$Repo = "HerrDrobot/Space-Engineers-2-Together",
    [string]$Branch = "main",
    [string]$Channel = "alpha",
    [string]$GameDir = $env:SE2_GAME_DIR,
    [switch]$Publish
)

$ErrorActionPreference = "Stop"
$repoRoot = Split-Path -Parent $PSScriptRoot
$versionJson = Get-Content (Join-Path $repoRoot "version.json") -Raw | ConvertFrom-Json
$ver = $versionJson.candidateVersion
$prefix = $versionJson.packagePrefix
$tag = "v$ver"
$zipName = "$prefix$ver-stage.zip"
$setupName = "$($prefix)Setup-$ver.exe"
$manifestAssetName = "$prefix$ver-manifest.json"

$feedUrl = "https://raw.githubusercontent.com/$Repo/$Branch/updates/$Channel.json"
$downloadUrl = "https://github.com/$Repo/releases/download/$tag/$zipName"

Write-Host "=== Step 1 & 2: Build, Test, and Stage Artifacts ($ver) ==="
& (Join-Path $PSScriptRoot "Stage-Candidate.ps1") -Configuration "Release" -GameDir $GameDir -FeedUrl $feedUrl -DownloadUrl $downloadUrl
if ($LASTEXITCODE -ne 0) { throw "Stage-Candidate.ps1 failed." }

$stageDir = Join-Path $repoRoot "artifacts\stage"
$releaseDir = Join-Path $repoRoot "artifacts\release"
if (-not (Test-Path $releaseDir)) { New-Item -ItemType Directory -Path $releaseDir -Force | Out-Null }

$stageManifestPath = Join-Path $stageDir "manifest.candidate.json"
$releaseManifestPath = Join-Path $releaseDir $manifestAssetName
$channelFeedPath = Join-Path $releaseDir "$Channel.json"

Copy-Item $stageManifestPath $releaseManifestPath -Force
Copy-Item $stageManifestPath $channelFeedPath -Force

$zipPath = Join-Path $stageDir $zipName
$setupPath = Join-Path $stageDir $setupName
$zipHash = (Get-FileHash $zipPath -Algorithm SHA256).Hash
$setupHash = (Get-FileHash $setupPath -Algorithm SHA256).Hash

Write-Host "=== Release Plan ==="
Write-Host "Mode:         $(if ($Publish) { 'PUBLISH (LIVE)' } else { 'STAGEONLY / DRY-RUN' })"
Write-Host "Repository:   $Repo (expected visibility: public)"
Write-Host "Branch:       $Branch"
Write-Host "Tag/Release:  $tag (prerelease: $($Channel -eq 'alpha'))"
Write-Host "Feed URL:     $feedUrl"
Write-Host "Download URL: $downloadUrl"
Write-Host "Assets:"
Write-Host "  - $setupName (SHA256: $setupHash)"
Write-Host "  - $zipName (SHA256: $zipHash)"
Write-Host "  - $manifestAssetName"
Write-Host "Feed file:    $channelFeedPath"

if (-not $Publish) {
    Write-Host "=== StageOnly Dry-Run Complete (no GitHub changes made) ==="
    exit 0
}

Write-Host "=== Step 3: Verifying GitHub CLI & Public Repository ==="
$gh = Get-Command gh -ErrorAction SilentlyContinue
if (-not $gh) { throw "GitHub CLI (gh) not found." }
$repoInfo = gh repo view $Repo --json isPrivate,defaultBranchRef | ConvertFrom-Json
if ($LASTEXITCODE -ne 0) { throw "Repository '$Repo' not found or inaccessible." }
if ($repoInfo.isPrivate) { throw "Repository '$Repo' is private; public read access is required for player downloads." }

Write-Host "=== Step 4: Creating Tag & Release and Uploading Assets ==="
git -C $repoRoot tag -f $tag
git -C $repoRoot push origin $tag
$prereleaseFlag = if ($Channel -eq "alpha") { "--prerelease" } else { "" }
gh release create $tag $setupPath $zipPath $releaseManifestPath --repo $Repo --title "Space Engineers 2 Together $ver" --notes "Release $ver (Target Game Build: $($versionJson.targetGameBuild))" $prereleaseFlag
if ($LASTEXITCODE -ne 0) { throw "gh release create failed." }

Write-Host "=== Step 5: Verifying Uploaded Asset Reachability & SHA-256 ==="
$verifyZip = Join-Path $env:TEMP "SE2Together_Verify_$ver.zip"
Invoke-WebRequest -Uri $downloadUrl -OutFile $verifyZip -UseBasicParsing
$downloadedHash = (Get-FileHash $verifyZip -Algorithm SHA256).Hash
Remove-Item $verifyZip -Force -ErrorAction SilentlyContinue
if ($downloadedHash -ne $zipHash) {
    throw "Uploaded asset hash mismatch! Expected $zipHash, got $downloadedHash. Feed NOT updated."
}

$targetFeedFile = Join-Path $repoRoot "updates\$Channel.json"
New-Item -ItemType Directory -Path (Split-Path -Parent $targetFeedFile) -Force | Out-Null
Copy-Item $channelFeedPath $targetFeedFile -Force
git -C $repoRoot add $targetFeedFile
git -C $repoRoot commit -m "Publish $Channel feed for $ver"
git -C $repoRoot push origin $Branch
Write-Host "=== Published $ver and updated $Channel feed successfully ==="
