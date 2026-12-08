param(
    [string]$Configuration = "Release",
    [string]$GameDir = $env:SE2_GAME_DIR,
    [string]$FeedUrl = "",
    [string]$DownloadUrl = ""
)

$ErrorActionPreference = "Stop"

if ([string]::IsNullOrWhiteSpace($GameDir)) {
    $GameDir = "F:\SteamLibrary\steamapps\common\SpaceEngineers2\Game2"
}

$repoRoot = Split-Path -Parent $PSScriptRoot
$dotnet = "E:\Antigravity Projekte\.tools\dotnet\dotnet.exe"
if (-not (Test-Path $dotnet)) {
    $dotnet = "dotnet"
}

$versionJson = Get-Content (Join-Path $repoRoot "version.json") -Raw | ConvertFrom-Json
$candidateVersion = $versionJson.candidateVersion
$assemblyVersion = $versionJson.assemblyVersion
$packagePrefix = $versionJson.packagePrefix
$expectedTargetGameBuild = $versionJson.targetGameBuild

$vrageLibPath = Join-Path $GameDir "VRage.Library.dll"
if (-not (Test-Path $vrageLibPath)) { throw "Game2 VRage.Library.dll not found at $vrageLibPath" }
$detectedGameBuild = [System.Reflection.AssemblyName]::GetAssemblyName($vrageLibPath).Version.ToString()
if ($detectedGameBuild -ne $expectedTargetGameBuild) {
    throw "Game build mismatch before staging: version.json expects '$expectedTargetGameBuild', but '$GameDir' contains '$detectedGameBuild'."
}
Write-Host "=== Verified GameDir build: $detectedGameBuild ==="

$stageDir = Join-Path $repoRoot "artifacts\stage"
if (-not (Test-Path $stageDir)) { New-Item -ItemType Directory -Path $stageDir -Force | Out-Null }

Write-Host "=== 1. Building SE2Together.dll ($Configuration) ==="
& $dotnet build (Join-Path $repoRoot "src\SE2Together\SE2Together.csproj") -c $Configuration -p:SE2GameDir="$GameDir"
if ($LASTEXITCODE -ne 0) { throw "SE2Together build failed." }

Write-Host "=== 2. Publishing SE2Together.Launcher.exe (win-x64 self-contained) ==="
$launcherPublishDir = Join-Path $repoRoot "src\SE2Together.Launcher\bin\$Configuration\publish-win-x64"
if (Test-Path $launcherPublishDir) { Remove-Item $launcherPublishDir -Recurse -Force }
& $dotnet publish (Join-Path $repoRoot "src\SE2Together.Launcher\SE2Together.Launcher.csproj") -c $Configuration -r win-x64 --self-contained true -p:PublishSingleFile=true -o $launcherPublishDir
if ($LASTEXITCODE -ne 0) { throw "SE2Together.Launcher publish failed." }

$launcherExe = Join-Path $launcherPublishDir "SE2Together.Launcher.exe"
if (-not (Test-Path $launcherExe)) { throw "Published Launcher EXE not found at $launcherExe" }

Write-Host "=== 3. Running SE2Together.Tests ==="
$env:SE2_GAME_DIR = $GameDir
& $dotnet run --project (Join-Path $repoRoot "tests\SE2Together.Tests\SE2Together.Tests.csproj") -c $Configuration -p:SE2GameDir="$GameDir"
if ($LASTEXITCODE -ne 0) { throw "Tests failed." }

Write-Host "=== 4. Creating StageOnly Update/Payload ZIP ==="
$dllPath = Join-Path $repoRoot "src\SE2Together\bin\$Configuration\SE2Together.dll"
$distDllPath = Join-Path $repoRoot "src\SE2Together\bin\$Configuration\SE2Together.Distribution.dll"
$pdbPath = Join-Path $repoRoot "src\SE2Together\bin\$Configuration\SE2Together.pdb"
if (-not (Test-Path $dllPath)) { throw "Built DLL not found at $dllPath" }

$dllHash = (Get-FileHash $dllPath -Algorithm SHA256).Hash
$distDllHash = (Get-FileHash $distDllPath -Algorithm SHA256).Hash
$launcherHash = (Get-FileHash $launcherExe -Algorithm SHA256).Hash

$payloadRoot = Join-Path $stageDir "payload"
$payloadPluginDir = Join-Path $payloadRoot "SE2Together"
$payloadLauncherDir = Join-Path $payloadRoot "Launcher"
if (Test-Path $payloadRoot) { Remove-Item $payloadRoot -Recurse -Force }
New-Item -ItemType Directory -Path $payloadPluginDir -Force | Out-Null
New-Item -ItemType Directory -Path $payloadLauncherDir -Force | Out-Null

Copy-Item $dllPath (Join-Path $payloadPluginDir "SE2Together.dll") -Force
if (Test-Path $distDllPath) { Copy-Item $distDllPath (Join-Path $payloadPluginDir "SE2Together.Distribution.dll") -Force }
if (Test-Path $pdbPath) { Copy-Item $pdbPath (Join-Path $payloadPluginDir "SE2Together.pdb") -Force }
Copy-Item $launcherExe (Join-Path $payloadLauncherDir "SE2Together.Launcher.exe") -Force

$zipName = "$packagePrefix$candidateVersion-stage.zip"
$zipPath = Join-Path $stageDir $zipName
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
Compress-Archive -Path (Join-Path $payloadRoot "*") -DestinationPath $zipPath -Force
$zipHash = (Get-FileHash $zipPath -Algorithm SHA256).Hash
$zipSize = (Get-Item $zipPath).Length

$gitCommit = "uninitialized"
try {
    $gitOut = git -C $repoRoot rev-parse --short HEAD 2>$null
    if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($gitOut)) {
        $gitCommit = $gitOut.Trim()
    }
} catch {}

$manifest = [ordered]@{
    productName      = $versionJson.productName
    productId        = $versionJson.assemblyName
    version          = $candidateVersion
    assemblyVersion  = $assemblyVersion
    channel          = "alpha"
    protocolId       = $versionJson.protocolId
    targetGameBuild  = $versionJson.targetGameBuild
    packageFileName  = $zipName
    feedUrl          = $FeedUrl
    downloadUrl      = $DownloadUrl
    packageSizeBytes = $zipSize
    packageSha256    = $zipHash
    gitCommit        = $gitCommit
    stageOnly        = $true
    installedArtifacts = @(
        @{
            relativePath = "SE2Together/SE2Together.dll"
            sizeBytes    = (Get-Item $dllPath).Length
            sha256       = $dllHash
        },
        @{
            relativePath = "SE2Together/SE2Together.Distribution.dll"
            sizeBytes    = (Get-Item $distDllPath).Length
            sha256       = $distDllHash
        },
        @{
            relativePath = "Launcher/SE2Together.Launcher.exe"
            sizeBytes    = (Get-Item $launcherExe).Length
            sha256       = $launcherHash
        }
    )
    publishedAtUtc   = [DateTimeOffset]::UtcNow.ToString("o")
}

$manifestPath = Join-Path $stageDir "manifest.candidate.json"
$manifest | ConvertTo-Json -Depth 6 | Set-Content $manifestPath -Encoding UTF8

Write-Host "=== 5. Embedding Payload & Publishing Setup EXE ==="
$setupProjDir = Join-Path $repoRoot "src\SE2Together.Setup"
$embeddedZip = Join-Path $setupProjDir "Payload.zip"
$embeddedManifest = Join-Path $setupProjDir "Payload.manifest.json"
Copy-Item $zipPath $embeddedZip -Force
Copy-Item $manifestPath $embeddedManifest -Force

$setupPublishDir = Join-Path $setupProjDir "bin\$Configuration\publish-win-x64"
if (Test-Path $setupPublishDir) { Remove-Item $setupPublishDir -Recurse -Force }
& $dotnet publish (Join-Path $setupProjDir "SE2Together.Setup.csproj") -c $Configuration -r win-x64 --self-contained true -p:PublishSingleFile=true -o $setupPublishDir
if ($LASTEXITCODE -ne 0) { throw "SE2Together.Setup publish failed." }

$builtSetupExe = Join-Path $setupPublishDir "SE2Together-Setup.exe"
if (-not (Test-Path $builtSetupExe)) { throw "Published Setup EXE not found at $builtSetupExe" }

$stagedSetupName = "$($packagePrefix)Setup-$candidateVersion.exe"
$stagedSetupPath = Join-Path $stageDir $stagedSetupName
Copy-Item $builtSetupExe $stagedSetupPath -Force
$setupHash = (Get-FileHash $stagedSetupPath -Algorithm SHA256).Hash

$stagedLauncherPath = Join-Path $stageDir "SE2Together.Launcher.exe"
Copy-Item $launcherExe $stagedLauncherPath -Force

# Remove temporary embedded copies from source tree so git stays clean
Remove-Item $embeddedZip -Force -ErrorAction SilentlyContinue
Remove-Item $embeddedManifest -Force -ErrorAction SilentlyContinue

Write-Host "=== StageOnly Artifacts Ready ==="
Write-Host "DLL:      $dllPath ($dllHash)"
Write-Host "Launcher: $stagedLauncherPath ($launcherHash)"
Write-Host "ZIP:      $zipPath ($zipHash)"
Write-Host "Setup:    $stagedSetupPath ($setupHash)"
Write-Host "Manifest: $manifestPath"
