$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$publishScript = Join-Path $repoRoot "scripts\Publish-Release.ps1"

function Assert-True {
    param([bool]$Cond, [string]$Msg)
    if (-not $Cond) { throw "ASSERTION FAILED: $Msg" }
}

function New-IsolatedPublishEnv {
    param([string]$TestName, [string]$InitialBranch = "master")
    $root = Join-Path ([System.IO.Path]::GetTempPath()) ("SE2Together_PubTest_" + $TestName + "_" + [System.Guid]::NewGuid().ToString("N"))
    $bare = Join-Path $root "origin.git"
    $work = Join-Path $root "work"
    $stage = Join-Path $root "stage"
    $assets = Join-Path $root "assets"
    $feedServe = Join-Path $root "feed_serve"
    New-Item -ItemType Directory -Path $bare, $work, $stage, $assets, $feedServe -Force | Out-Null

    git init --bare $bare | Out-Null
    git -C $work init -b $InitialBranch | Out-Null
    git -C $work config user.email "test@example.local"
    git -C $work config user.name "Test Runner"
    git -C $work remote add origin $bare

    $ver = "0.1.0-alpha.10"
    $verJson = @{
        productName = "Space Engineers 2 Together"
        assemblyName = "SE2Together"
        candidateVersion = $ver
        assemblyVersion = "0.1.0.10"
        protocolId = "SE2TOGETHER_PROTO_V1"
        targetGameBuild = "4.1.1.84"
        packagePrefix = "SE2Together-"
    } | ConvertTo-Json
    Set-Content (Join-Path $work "version.json") $verJson -Encoding UTF8

    $zipName = "SE2Together-$ver-stage.zip"
    $setupName = "SE2Together-Setup-$ver.exe"
    Set-Content (Join-Path $stage $zipName) "dummy-zip-content" -Encoding ASCII
    Set-Content (Join-Path $stage $setupName) "dummy-setup-content" -Encoding ASCII
    $zipHash = (Get-FileHash (Join-Path $stage $zipName) -Algorithm SHA256).Hash

    $candManifest = @{
        productName = "Space Engineers 2 Together"
        productId = "SE2Together"
        version = $ver
        assemblyVersion = "0.1.0.10"
        channel = "alpha"
        protocolId = "SE2TOGETHER_PROTO_V1"
        targetGameBuild = "4.1.1.84"
        packageFileName = $zipName
        feedUrl = ""
        downloadUrl = ""
        packageSizeBytes = (Get-Item (Join-Path $stage $zipName)).Length
        packageSha256 = $zipHash
        stageOnly = $true
    } | ConvertTo-Json
    Set-Content (Join-Path $stage "manifest.candidate.json") $candManifest -Encoding UTF8

    git -C $work add -A | Out-Null
    git -C $work commit -m "Initial commit" | Out-Null
    $srcCommit = (git -C $work rev-parse HEAD).Trim()

    # Create mock gh script
    $ghMock = Join-Path $root "gh-mock.ps1"
    $ghMockBody = @"
param([Parameter(ValueFromRemainingArguments=`$true)][string[]]`$ArgsList)
`$cmd = (`$ArgsList -join ' ')
if (`$ArgsList.Count -ge 2 -and `$ArgsList[0] -eq 'repo' -and `$ArgsList[1] -eq 'view') {
    Write-Output '{"isPrivate":false}'
    exit 0
}
if (`$ArgsList.Count -ge 2 -and `$ArgsList[0] -eq 'release' -and `$ArgsList[1] -eq 'view') {
    exit 1
}
if (`$ArgsList.Count -ge 2 -and `$ArgsList[0] -eq 'release' -and `$ArgsList[1] -eq 'create') {
    foreach (`$a in `$ArgsList) {
        if (Test-Path `$a) {
            Copy-Item `$a "$assets\" -Force
        }
    }
    exit 0
}
exit 0
"@
    Set-Content $ghMock $ghMockBody -Encoding UTF8

    return @{
        Root = $root; Bare = $bare; Work = $work; Stage = $stage; Assets = $assets
        FeedServe = $feedServe; GhMock = $ghMock; SourceCommit = $srcCommit; Version = $ver
        ZipName = $zipName; SetupName = $setupName; ZipHash = $zipHash
    }
}

Write-Host "=== Publish-Release.ps1 Isolated Tests ==="

# 1) Channel mismatch (stable with alpha.10) must abort immediately
$e1 = New-IsolatedPublishEnv -TestName "ChannelMismatch"
try {
    $failed = $false
    try {
        & $publishScript -Channel "stable" -RepoRootOverride $e1.Work -SkipBuildWithStageDir $e1.Stage
    } catch { $failed = $true }
    Assert-True $failed "Contradictory -Channel stable with alpha version must fail"
    Write-Host "[PASS] Publish_ContradictoryChannelAborts"
} finally { Remove-Item $e1.Root -Recurse -Force -ErrorAction SilentlyContinue }

# 2) Wrong origin remote must abort before release creation
$e2 = New-IsolatedPublishEnv -TestName "WrongRemote"
try {
    $failed = $false
    try {
        & $publishScript -Publish -RepoRootOverride $e2.Work -ExpectedRemoteOverride "https://github.com/Other/Repo.git" -SkipBuildWithStageDir $e2.Stage -GhMockScript $e2.GhMock
    } catch { $failed = $true }
    Assert-True $failed "Wrong origin remote must abort before release"
    Assert-True ((Get-ChildItem $e2.Assets).Count -eq 0) "No release assets may be uploaded on wrong remote"
    Write-Host "[PASS] Publish_WrongRemoteAbortsBeforeRelease"
} finally { Remove-Item $e2.Root -Recurse -Force -ErrorAction SilentlyContinue }

# 3) Existing conflicting version tag must abort before release creation
$e3 = New-IsolatedPublishEnv -TestName "ConflictingTag"
try {
    git -C $e3.Work commit --allow-empty -m "Second commit" | Out-Null
    $oldCommit = (git -C $e3.Work rev-parse HEAD~1).Trim()
    git -C $e3.Work tag "v$($e3.Version)" $oldCommit | Out-Null
    $failed = $false
    try {
        & $publishScript -Publish -RepoRootOverride $e3.Work -ExpectedRemoteOverride $e3.Bare -SkipBuildWithStageDir $e3.Stage -GhMockScript $e3.GhMock
    } catch { $failed = $true }
    Assert-True $failed "Conflicting existing tag must abort"
    Assert-True ((Get-ChildItem $e3.Assets).Count -eq 0) "No release assets may be uploaded on conflicting tag"
    Write-Host "[PASS] Publish_ConflictingTagAbortsBeforeRelease"
} finally { Remove-Item $e3.Root -Recurse -Force -ErrorAction SilentlyContinue }

# 4) Missing Setup-EXE after upload must abort and NOT update feed
$e4 = New-IsolatedPublishEnv -TestName "MissingSetupAsset"
try {
    $ghDropSetup = Join-Path $e4.Root "gh-drop-setup.ps1"
    Set-Content $ghDropSetup @"
param([Parameter(ValueFromRemainingArguments=`$true)][string[]]`$ArgsList)
if (`$ArgsList[0] -eq 'repo' -and `$ArgsList[1] -eq 'view') { Write-Output '{"isPrivate":false}'; exit 0 }
if (`$ArgsList[0] -eq 'release' -and `$ArgsList[1] -eq 'view') { exit 1 }
if (`$ArgsList[0] -eq 'release' -and `$ArgsList[1] -eq 'create') {
    foreach (`$a in `$ArgsList) {
        if ((Test-Path `$a) -and (`$a -notlike '*Setup*')) { Copy-Item `$a "$($e4.Assets)\" -Force }
    }
    exit 0
}
"@ -Encoding UTF8

    $failed = $false
    try {
        & $publishScript -Publish -RepoRootOverride $e4.Work -ExpectedRemoteOverride $e4.Bare -SkipBuildWithStageDir $e4.Stage -GhMockScript $ghDropSetup -AssetDownloadBaseUrlOverride ([System.Uri]$e4.Assets).AbsoluteUri
    } catch { $failed = $true }
    Assert-True $failed "Missing uploaded Setup-EXE must fail"
    Assert-True (-not (Test-Path (Join-Path $e4.Work "updates\alpha.json"))) "Feed must NOT be updated when Setup asset verification fails"
    Write-Host "[PASS] Publish_MissingSetupAssetPreservesFeed"
} finally { Remove-Item $e4.Root -Recurse -Force -ErrorAction SilentlyContinue }

# 5) Failed public feed readback must fail
$e5 = New-IsolatedPublishEnv -TestName "FeedReadbackFail"
try {
    $failed = $false
    try {
        & $publishScript -Publish -RepoRootOverride $e5.Work -ExpectedRemoteOverride $e5.Bare -SkipBuildWithStageDir $e5.Stage -GhMockScript $e5.GhMock -AssetDownloadBaseUrlOverride ([System.Uri]$e5.Assets).AbsoluteUri -FeedReadbackUrlOverride (Join-Path $e5.FeedServe "nonexistent.json")
    } catch { $failed = $true }
    Assert-True $failed "Failed feed readback must exit non-zero"
    Write-Host "[PASS] Publish_FailedFeedReadbackReportsError"
} finally { Remove-Item $e5.Root -Recurse -Force -ErrorAction SilentlyContinue }

# 6) Failed branch push must abort before release creation
$e6FailPush = New-IsolatedPublishEnv -TestName "FailedPush"
try {
    git -C $e6FailPush.Work remote set-url origin "Z:\nonexistent_bare_repo\origin.git" | Out-Null
    $failed = $false
    try {
        & $publishScript -Publish -RepoRootOverride $e6FailPush.Work -ExpectedRemoteOverride "Z:\nonexistent_bare_repo\origin.git" -SkipBuildWithStageDir $e6FailPush.Stage -GhMockScript $e6FailPush.GhMock
    } catch { $failed = $true }
    Assert-True $failed "Failed branch push must abort"
    Assert-True ((Get-ChildItem $e6FailPush.Assets).Count -eq 0) "No release may be created when push fails"
    Write-Host "[PASS] Publish_FailedPushAbortsBeforeRelease"
} finally { Remove-Item $e6FailPush.Root -Recurse -Force -ErrorAction SilentlyContinue }

# 7) Full success: master -> main, tag points to exact sourceCommit, public feed on bare main has stageOnly=false & exact hashes
$e6 = New-IsolatedPublishEnv -TestName "FullSuccess" -InitialBranch "master"
try {
    $feedReadback = Join-Path $e6.Work "updates\alpha.json"
    & $publishScript -Publish -Branch "main" -RepoRootOverride $e6.Work -ExpectedRemoteOverride $e6.Bare -SkipBuildWithStageDir $e6.Stage -GhMockScript $e6.GhMock -AssetDownloadBaseUrlOverride ([System.Uri]$e6.Assets).AbsoluteUri -FeedReadbackUrlOverride ([System.Uri]$feedReadback).AbsoluteUri
    Assert-True ($LASTEXITCODE -eq 0) "Full publish should succeed"

    $remoteTagCommit = ((git -C $e6.Work ls-remote --tags origin "refs/tags/v$($e6.Version)") -split "\s+")[0]
    Assert-True ($remoteTagCommit -eq $e6.SourceCommit) "Remote tag must point to exact built source commit ($($e6.SourceCommit)), got $remoteTagCommit"

    $bareMainFeedRaw = (git -C $e6.Bare show "main:updates/alpha.json") | Out-String
    $publishedFeed = $bareMainFeedRaw | ConvertFrom-Json
    Assert-True ($publishedFeed.version -eq $e6.Version) "Published feed version mismatch on bare main"
    Assert-True ($publishedFeed.stageOnly -eq $false) "Published feed on bare main must have stageOnly=false"
    Assert-True ($publishedFeed.packageSha256 -eq $e6.ZipHash) "Published feed SHA256 mismatch on bare main"
    Write-Host "[PASS] Publish_MasterToMain_ImmutableTag_AndFeedReadback"
} finally { Remove-Item $e6.Root -Recurse -Force -ErrorAction SilentlyContinue }

Write-Host "=== Publish-Release.ps1 Tests: 7 passed, 0 failed ==="
