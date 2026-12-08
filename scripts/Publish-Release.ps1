param(
    [string]$Repo = "HerrDrobot/Space-Engineers-2-Together",
    [string]$Branch = "main",
    [string]$Channel = "alpha",
    [string]$GameDir = $env:SE2_GAME_DIR,
    [switch]$Publish,
    [string]$RepoRootOverride = "",
    [string]$ExpectedRemoteOverride = "",
    [string]$SkipBuildWithStageDir = "",
    [string]$GhMockScript = "",
    [string]$AssetDownloadBaseUrlOverride = "",
    [string]$FeedReadbackUrlOverride = ""
)

$ErrorActionPreference = "Stop"

function Invoke-GitChecked {
    param([string]$RepoPath, [string[]]$GitArgs)
    $prevEap = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    try {
        $out = & git -C $RepoPath @GitArgs 2>&1
        $code = $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $prevEap
    }
    if ($code -ne 0) {
        throw "git $($GitArgs -join ' ') failed (exit $code): $($out -join ' ')"
    }
    return ($out | Out-String).Trim()
}

function Invoke-GhCommand {
    param([string[]]$GhArgs)
    $prevEap = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    try {
        if (-not [string]::IsNullOrWhiteSpace($GhMockScript)) {
            $out = & $GhMockScript @GhArgs 2>&1
        } else {
            $out = & gh @GhArgs 2>&1
        }
        $code = $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $prevEap
    }
    if ($code -ne 0) {
        throw "gh $($GhArgs -join ' ') failed (exit $code): $($out -join ' ')"
    }
    return ($out | Out-String).Trim()
}

function Download-AndVerifyFile {
    param([string]$Url, [string]$OutFile, [string]$ExpectedSha256, [string]$Label)
    if ($Url -match "^file://") {
        $localPath = ([System.Uri]$Url).LocalPath
        if (-not (Test-Path $localPath)) { throw "$Label not found at '$localPath'." }
        Copy-Item $localPath $OutFile -Force
    } elseif (Test-Path $Url) {
        Copy-Item $Url $OutFile -Force
    } else {
        Invoke-WebRequest -Uri $Url -OutFile $OutFile -UseBasicParsing
    }
    $actualHash = (Get-FileHash $OutFile -Algorithm SHA256).Hash
    if ($actualHash -ne $ExpectedSha256) {
        throw "$Label hash mismatch! Expected $ExpectedSha256, got $actualHash."
    }
}

$repoRoot = if ([string]::IsNullOrWhiteSpace($RepoRootOverride)) { Split-Path -Parent $PSScriptRoot } else { $RepoRootOverride }
$versionJson = Get-Content (Join-Path $repoRoot "version.json") -Raw | ConvertFrom-Json
$ver = $versionJson.candidateVersion
$prefix = $versionJson.packagePrefix
$tag = "v$ver"
$zipName = "$prefix$ver-stage.zip"
$setupName = "$($prefix)Setup-$ver.exe"
$manifestAssetName = "$prefix$ver-manifest.json"

# 1) Validate channel vs SemVer before any build or mutation
$isPreRelease = $ver -match "-"
if ($Channel -eq "alpha" -and -not $isPreRelease) {
    throw "Channel mismatch: -Channel alpha requires a prerelease SemVer, got '$ver'."
}
if ($Channel -eq "stable" -and $isPreRelease) {
    throw "Channel mismatch: -Channel stable cannot publish prerelease version '$ver'."
}
if ($Channel -ne "alpha" -and $Channel -ne "stable") {
    throw "Unsupported channel '$Channel'. Expected 'alpha' or 'stable'."
}

$feedUrl = "https://raw.githubusercontent.com/$Repo/$Branch/updates/$Channel.json"
$downloadUrl = "https://github.com/$Repo/releases/download/$tag/$zipName"

# Capture source branch & commit before build
$sourceBranch = Invoke-GitChecked -RepoPath $repoRoot -GitArgs @("rev-parse", "--abbrev-ref", "HEAD")
$sourceCommit = Invoke-GitChecked -RepoPath $repoRoot -GitArgs @("rev-parse", "HEAD")
$shortCommit = Invoke-GitChecked -RepoPath $repoRoot -GitArgs @("rev-parse", "--short", "HEAD")

if ($Publish) {
    $dirty = Invoke-GitChecked -RepoPath $repoRoot -GitArgs @("status", "--porcelain")
    if (-not [string]::IsNullOrWhiteSpace($dirty)) {
        throw "Working tree is not clean. Commit or stash changes before publishing.`n$dirty"
    }

    $remoteUrl = Invoke-GitChecked -RepoPath $repoRoot -GitArgs @("remote", "get-url", "origin")
    if (-not [string]::IsNullOrWhiteSpace($ExpectedRemoteOverride)) {
        if ($remoteUrl -ne $ExpectedRemoteOverride) {
            throw "Remote 'origin' mismatch: expected '$ExpectedRemoteOverride', got '$remoteUrl'."
        }
    } else {
        $allowedHttps = "https://github.com/$Repo.git"
        $allowedHttpsNoExt = "https://github.com/$Repo"
        $allowedSsh = "git@github.com:$Repo.git"
        if ($remoteUrl -notin @($allowedHttps, $allowedHttpsNoExt, $allowedSsh)) {
            throw "Remote 'origin' ('$remoteUrl') does not match target repository '$Repo'."
        }
    }
}

$stageDir = if ([string]::IsNullOrWhiteSpace($SkipBuildWithStageDir)) { Join-Path $repoRoot "artifacts\stage" } else { $SkipBuildWithStageDir }
if ([string]::IsNullOrWhiteSpace($SkipBuildWithStageDir)) {
    Write-Host "=== Step 1 & 2: Build, Test, and Stage Artifacts ($ver) ==="
    & (Join-Path $PSScriptRoot "Stage-Candidate.ps1") -Configuration "Release" -GameDir $GameDir -FeedUrl $feedUrl -DownloadUrl $downloadUrl
    if ($LASTEXITCODE -ne 0) { throw "Stage-Candidate.ps1 failed." }
}

$releaseDir = Join-Path $repoRoot "artifacts\release"
if (-not (Test-Path $releaseDir)) { New-Item -ItemType Directory -Path $releaseDir -Force | Out-Null }

$stageManifestPath = Join-Path $stageDir "manifest.candidate.json"
if (-not (Test-Path $stageManifestPath)) { throw "Candidate manifest not found at $stageManifestPath" }

$zipPath = Join-Path $stageDir $zipName
$setupPath = Join-Path $stageDir $setupName
if (-not (Test-Path $zipPath)) { throw "Stage ZIP not found at $zipPath" }
if (-not (Test-Path $setupPath)) { throw "Setup EXE not found at $setupPath" }

$zipHash = (Get-FileHash $zipPath -Algorithm SHA256).Hash
$setupHash = (Get-FileHash $setupPath -Algorithm SHA256).Hash

# Produce release/feed manifest with stageOnly = false (keeping manifest.candidate.json untouched as stageOnly = true)
$pubManifestObj = Get-Content $stageManifestPath -Raw | ConvertFrom-Json
$pubManifestObj | Add-Member -NotePropertyName "stageOnly" -NotePropertyValue $false -Force
$pubManifestObj | Add-Member -NotePropertyName "gitCommit" -NotePropertyValue $shortCommit -Force
$pubManifestObj | Add-Member -NotePropertyName "feedUrl" -NotePropertyValue $feedUrl -Force
$pubManifestObj | Add-Member -NotePropertyName "downloadUrl" -NotePropertyValue $downloadUrl -Force
$releaseManifestPath = Join-Path $releaseDir $manifestAssetName
$channelFeedPath = Join-Path $releaseDir "$Channel.json"
$pubManifestJson = $pubManifestObj | ConvertTo-Json -Depth 6
Set-Content $releaseManifestPath $pubManifestJson -Encoding UTF8
Set-Content $channelFeedPath $pubManifestJson -Encoding UTF8

Write-Host "=== Release Plan ==="
Write-Host "Mode:          $(if ($Publish) { 'PUBLISH (LIVE)' } else { 'STAGEONLY / DRY-RUN' })"
Write-Host "Repository:    $Repo (expected visibility: public)"
Write-Host "Source Branch: $sourceBranch ($shortCommit)"
Write-Host "Target Branch: $Branch (explicit push HEAD:refs/heads/$Branch)"
Write-Host "Tag/Release:   $tag (prerelease: $($Channel -eq 'alpha'))"
Write-Host "Feed URL:      $feedUrl"
Write-Host "Download URL:  $downloadUrl"
Write-Host "Assets:"
Write-Host "  - $setupName (SHA256: $setupHash)"
Write-Host "  - $zipName (SHA256: $zipHash)"
Write-Host "  - $manifestAssetName (stageOnly=false)"
Write-Host "Feed file:     $channelFeedPath"

if (-not $Publish) {
    Write-Host "=== StageOnly Dry-Run Complete (no GitHub changes made) ==="
    exit 0
}

Write-Host "=== Step 3: Verifying GitHub CLI & Public Repository ==="
if ([string]::IsNullOrWhiteSpace($GhMockScript)) {
    if (-not (Get-Command gh -ErrorAction SilentlyContinue)) { throw "GitHub CLI (gh) not found." }
    & gh auth status 2>&1 | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "GitHub CLI is not authenticated (run 'gh auth login')." }
}
$repoJson = Invoke-GhCommand -GhArgs @("repo", "view", $Repo, "--json", "isPrivate")
$repoInfo = $repoJson | ConvertFrom-Json
if ($repoInfo.isPrivate) { throw "Repository '$Repo' is private; public read access is required." }

# Check existing release conflict BEFORE pushing tag
$releaseExists = $false
if (-not [string]::IsNullOrWhiteSpace($GhMockScript)) {
    & $GhMockScript "release" "view" $tag "--repo" $Repo 2>&1 | Out-Null
    $releaseExists = ($LASTEXITCODE -eq 0)
} else {
    & gh release view $tag --repo $Repo 2>&1 | Out-Null
    $releaseExists = ($LASTEXITCODE -eq 0)
}
if ($releaseExists) {
    throw "Release '$tag' already exists in '$Repo'. Refusing to overwrite existing release."
}

Write-Host "=== Step 4: Pushing Source Branch & Immutable Tag ==="
Invoke-GitChecked -RepoPath $repoRoot -GitArgs @("push", "origin", "HEAD:refs/heads/$Branch") | Out-Null

# Check local tag immutability
$localTagCheck = & git -C $repoRoot rev-parse -q --verify "refs/tags/$tag" 2>$null
if ($LASTEXITCODE -eq 0) {
    $localTagTarget = $localTagCheck.Trim()
    if ($localTagTarget -ne $sourceCommit) {
        throw "Local tag '$tag' already exists and points to '$localTagTarget' instead of '$sourceCommit'."
    }
} else {
    Invoke-GitChecked -RepoPath $repoRoot -GitArgs @("tag", $tag, $sourceCommit) | Out-Null
}

# Check remote tag immutability before push
$remoteTagLine = & git -C $repoRoot ls-remote --tags origin "refs/tags/$tag" 2>$null
if ($LASTEXITCODE -ne 0) { throw "Failed to query remote tags on origin." }
if (-not [string]::IsNullOrWhiteSpace($remoteTagLine)) {
    $remoteTagCommit = ($remoteTagLine -split "\s+")[0]
    if ($remoteTagCommit -ne $sourceCommit) {
        throw "Remote tag '$tag' already exists on origin pointing to '$remoteTagCommit' instead of '$sourceCommit'."
    }
} else {
    Invoke-GitChecked -RepoPath $repoRoot -GitArgs @("push", "origin", "refs/tags/$tag") | Out-Null
}

# Confirm remote tag resolves to exact sourceCommit
$verifiedRemoteTag = Invoke-GitChecked -RepoPath $repoRoot -GitArgs @("ls-remote", "--tags", "origin", "refs/tags/$tag")
$verifiedCommit = ($verifiedRemoteTag -split "\s+")[0]
if ($verifiedCommit -ne $sourceCommit) {
    throw "Remote tag '$tag' resolved to '$verifiedCommit', expected '$sourceCommit'."
}

Write-Host "=== Step 5: Creating Release & Verifying All Uploaded Assets ==="
$ghCreateArgs = @("release", "create", $tag, $setupPath, $zipPath, $releaseManifestPath, "--repo", $Repo, "--title", "Space Engineers 2 Together $ver", "--notes", "Release $ver (Target Game Build: $($versionJson.targetGameBuild), Source Commit: $shortCommit)")
if ($Channel -eq "alpha") { $ghCreateArgs += "--prerelease" }
Invoke-GhCommand -GhArgs $ghCreateArgs | Out-Null

$verifyTempDir = Join-Path ([System.IO.Path]::GetTempPath()) ("SE2Together_PubVerify_" + [System.Guid]::NewGuid().ToString("N"))
New-Item -ItemType Directory -Path $verifyTempDir -Force | Out-Null
try {
    $baseAssetUrl = if ([string]::IsNullOrWhiteSpace($AssetDownloadBaseUrlOverride)) {
        "https://github.com/$Repo/releases/download/$tag"
    } else {
        $AssetDownloadBaseUrlOverride.TrimEnd('/')
    }

    Download-AndVerifyFile -Url "$baseAssetUrl/$zipName" -OutFile (Join-Path $verifyTempDir $zipName) -ExpectedSha256 $zipHash -Label "Uploaded ZIP"
    Download-AndVerifyFile -Url "$baseAssetUrl/$setupName" -OutFile (Join-Path $verifyTempDir $setupName) -ExpectedSha256 $setupHash -Label "Uploaded Setup EXE"

    $dlManifestPath = Join-Path $verifyTempDir $manifestAssetName
    $expectedManifestHash = (Get-FileHash $releaseManifestPath -Algorithm SHA256).Hash
    Download-AndVerifyFile -Url "$baseAssetUrl/$manifestAssetName" -OutFile $dlManifestPath -ExpectedSha256 $expectedManifestHash -Label "Uploaded Manifest"
    $dlManifestObj = Get-Content $dlManifestPath -Raw | ConvertFrom-Json
    if ($dlManifestObj.version -ne $ver -or $dlManifestObj.packageSha256 -ne $zipHash -or $dlManifestObj.stageOnly -ne $false) {
        throw "Uploaded manifest content validation failed."
    }

    Write-Host "=== Step 6: Updating & Verifying Public Feed ($Channel.json) ==="
    $targetFeedFile = Join-Path $repoRoot "updates\$Channel.json"
    New-Item -ItemType Directory -Path (Split-Path -Parent $targetFeedFile) -Force | Out-Null
    Copy-Item $channelFeedPath $targetFeedFile -Force

    Invoke-GitChecked -RepoPath $repoRoot -GitArgs @("add", "updates/$Channel.json") | Out-Null
    Invoke-GitChecked -RepoPath $repoRoot -GitArgs @("commit", "-m", "Publish $Channel feed for $ver") | Out-Null
    Invoke-GitChecked -RepoPath $repoRoot -GitArgs @("push", "origin", "HEAD:refs/heads/$Branch") | Out-Null

    $readbackUrl = if ([string]::IsNullOrWhiteSpace($FeedReadbackUrlOverride)) { $feedUrl } else { $FeedReadbackUrlOverride }
    $readbackFile = Join-Path $verifyTempDir "$Channel.readback.json"
    $expectedFeedHash = (Get-FileHash $targetFeedFile -Algorithm SHA256).Hash
    Download-AndVerifyFile -Url $readbackUrl -OutFile $readbackFile -ExpectedSha256 $expectedFeedHash -Label "Public Feed ($Channel.json)"
    $readbackObj = Get-Content $readbackFile -Raw | ConvertFrom-Json
    if ($readbackObj.version -ne $ver -or $readbackObj.downloadUrl -ne $downloadUrl -or $readbackObj.packageSha256 -ne $zipHash -or $readbackObj.stageOnly -ne $false) {
        throw "Public feed readback content mismatch."
    }
}
finally {
    Remove-Item $verifyTempDir -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host "=== Published $ver and verified $Channel feed successfully ==="
