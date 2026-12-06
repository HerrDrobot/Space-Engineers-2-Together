param(
    [string]$Configuration = "Release",
    [string]$GameDir = $env:SE2_GAME_DIR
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
$packagePrefix = $versionJson.packagePrefix

Write-Host "=== Building SE2Together ($Configuration) ==="
& $dotnet build (Join-Path $repoRoot "src\SE2Together\SE2Together.csproj") -c $Configuration -p:SE2GameDir="$GameDir" --no-restore
if ($LASTEXITCODE -ne 0) {
    # Fallback with restore if obj/assets missing
    & $dotnet build (Join-Path $repoRoot "src\SE2Together\SE2Together.csproj") -c $Configuration -p:SE2GameDir="$GameDir"
    if ($LASTEXITCODE -ne 0) { throw "Build failed." }
}

Write-Host "=== Running SE2Together.Tests ==="
$env:SE2_GAME_DIR = $GameDir
& $dotnet run --project (Join-Path $repoRoot "tests\SE2Together.Tests\SE2Together.Tests.csproj") -c $Configuration -p:SE2GameDir="$GameDir"
if ($LASTEXITCODE -ne 0) { throw "Tests failed." }

$dllPath = Join-Path $repoRoot "src\SE2Together\bin\$Configuration\SE2Together.dll"
if (-not (Test-Path $dllPath)) {
    throw "Built DLL not found at $dllPath"
}
$dllHash = (Get-FileHash $dllPath -Algorithm SHA256).Hash

$stageDir = Join-Path $repoRoot "artifacts\stage"
$payloadDir = Join-Path $stageDir "payload\SE2Together"
if (Test-Path $payloadDir) { Remove-Item $payloadDir -Recurse -Force }
New-Item -ItemType Directory -Path $payloadDir -Force | Out-Null

Copy-Item $dllPath (Join-Path $payloadDir "SE2Together.dll") -Force
$pdbPath = Join-Path $repoRoot "src\SE2Together\bin\$Configuration\SE2Together.pdb"
if (Test-Path $pdbPath) {
    Copy-Item $pdbPath (Join-Path $payloadDir "SE2Together.pdb") -Force
}

$zipName = "$packagePrefix$candidateVersion-stage.zip"
$zipPath = Join-Path $stageDir $zipName
if (Test-Path $zipPath) { Remove-Item $zipPath -Force }
Compress-Archive -Path (Join-Path $stageDir "payload\*") -DestinationPath $zipPath -Force
$zipHash = (Get-FileHash $zipPath -Algorithm SHA256).Hash

$gitCommit = "uninitialized"
try {
    $gitOut = git -C $repoRoot rev-parse --short HEAD 2>$null
    if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($gitOut)) {
        $gitCommit = $gitOut.Trim()
    }
} catch {}

$manifest = [ordered]@{
    productName      = $versionJson.productName
    candidateVersion = $candidateVersion
    assemblyVersion  = $versionJson.assemblyVersion
    protocolId       = $versionJson.protocolId
    targetGameBuild  = $versionJson.targetGameBuild
    gitCommit        = $gitCommit
    stageOnly        = $true
    dllName          = "SE2Together.dll"
    dllSha256        = $dllHash
    zipName          = $zipName
    zipSha256        = $zipHash
    generatedAtUtc   = [DateTimeOffset]::UtcNow.ToString("o")
}

$manifestPath = Join-Path $stageDir "manifest.candidate.json"
$manifest | ConvertTo-Json -Depth 4 | Set-Content $manifestPath -Encoding UTF8

Write-Host "=== StageOnly Candidate Ready ==="
Write-Host "DLL: $dllPath ($dllHash)"
Write-Host "ZIP: $zipPath ($zipHash)"
Write-Host "Manifest: $manifestPath"
