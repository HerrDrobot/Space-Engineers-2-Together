using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Keen.VRage.Core.Services.GameSessions;
using Keen.VRage.DCS.Components;
using SE2Together.Compatibility;
using SE2Together.Core;
using SE2Together.Diagnostics;
using SE2Together.Distribution;
using SE2Together.Plugin;
using SE2Together.Session;
using SE2Together.UI;

namespace SE2Together.Tests;

internal static class Program
{
    private static int _passed;
    private static int _failed;

    private static int Main(string[] args)
    {
        string gameDir = Environment.GetEnvironmentVariable("SE2_GAME_DIR")
            ?? @"F:\SteamLibrary\steamapps\common\SpaceEngineers2\Game2";

        if (Directory.Exists(gameDir))
        {
            AssemblyLoadContext.Default.Resolving += (_, name) =>
            {
                string candidate = Path.Combine(gameDir, name.Name + ".dll");
                return File.Exists(candidate) ? AssemblyLoadContext.Default.LoadFromAssemblyPath(candidate) : null;
            };
        }

        Console.WriteLine($"=== SE2Together Test Runner (GameDir={gameDir}) ===");

        RunTest("ProductInfo_IdentifiersAndVersion", TestProductInfo);
        RunTest("Config_DefaultsAndUpdaterDisabled", TestConfigDefaults);
        RunTest("ConflictDetector_InactiveFolderAllowed_ActiveArgBlocked", TestConflictDetector);
        RunTest("EngineCompatibility_RealGameAssemblies", TestEngineCompatibility);
        RunTest("CompatibilityGate_FailedBindingPreventsActivation", TestCompatibilityGate);
        RunTest("TickManagementAdapter_MutatesRealPauseWhenInMenuField", TestTickManagementAdapter);
        RunTest("SessionState_EndedTokenCannotBeRevivedOrFaulted", TestSessionStateTokenInvalidation);
        RunTest("SessionState_LobbyReadyVsLocalPlayerReady_AndAbort", TestLobbyReadyVsLocalPlayerReady);
        RunTest("Bridge_LateLobbyResultAfterEnd_NoSideEffects", TestLateLobbyResultAfterEnd);
        RunTest("Bridge_OldEntityRemoval_DoesNotEndReplacingSessionB", TestOldEntityRemovalDoesNotEndB);
        RunTest("DistanceProbe_SequenceEntityOutOfOrderAndStaleGen", TestDistanceProbeCorrelation);
        RunTest("Distribution_SemVerValidationOverflowAndChannelConsistency", TestSemVerAndChannels);
        RunTest("Distribution_SteamLibraryDiscoveryAndValidation", TestSteamLibraryDiscovery);
        RunTest("Distribution_UninstallRootBound_RejectsTraversalAndPreservesForeign", TestUninstallRootBound);
        RunTest("Distribution_TransactionRollbackAfterPartialSwap_AndFailedRollbackKeepsBackup", TestTransactionRollbackAndObsoleteRemoval);
        RunTest("Distribution_UpdaterChecksSourceOfflineHashTraversalAndStallTimeout", TestUpdaterAndStallTimeout);
        RunTest("Distribution_ExternalUpdateHelper_TimeoutInvalidManifestAndFailedRestart", TestExternalUpdateHelper);
        RunTest("Distribution_ExclusiveTogetherLaunchArgument", TestExclusiveLaunchArg);
        RunTest("MainMenuCoordinator_ResolvesGame2AndManifest_UpdatesOpenMenu_AndIgnoresStale", TestMainMenuCoordinator);

        Console.WriteLine($"=== Summary: {_passed} passed, {_failed} failed ===");
        return _failed == 0 ? 0 : 1;
    }

    private static void RunTest(string name, Action test)
    {
        try
        {
            test();
            _passed++;
            Console.WriteLine($"[PASS] {name}");
        }
        catch (Exception ex)
        {
            _failed++;
            Console.WriteLine($"[FAIL] {name}: {ex.Message}");
        }
    }

    private static void AssertTrue(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException(message);
        }
    }

    private static void TestProductInfo()
    {
        AssertTrue(TogetherProductInfo.ProductName == "Space Engineers 2 Together", "Unexpected ProductName");
        AssertTrue(TogetherProductInfo.AssemblyName == "SE2Together", "Unexpected AssemblyName");
        AssertTrue(TogetherProductInfo.CandidateVersion == "0.1.0-alpha.5", "Unexpected CandidateVersion");
        AssertTrue(TogetherProductInfo.NumericAssemblyVersion == "0.1.0.5", "Unexpected NumericAssemblyVersion");
        AssertTrue(!TogetherProductInfo.ProtocolId.Contains("Coop", StringComparison.OrdinalIgnoreCase), "ProtocolId must not use legacy name");
    }

    private static void TestConfigDefaults()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "SE2Together_CfgTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            TogetherConfig cfg = TogetherConfig.LoadOrCreate(tempDir);
            AssertTrue(cfg.MaxPlayers == 4, $"Expected MaxPlayers=4, got {cfg.MaxPlayers}");
            AssertTrue(cfg.DefaultLobbyVisibility == "FriendsOnly", $"Expected FriendsOnly, got {cfg.DefaultLobbyVisibility}");
            AssertTrue(!cfg.IsUpdaterConfigured, "Updater must be disabled when UpdateRepository is empty");
            AssertTrue(File.Exists(Path.Combine(tempDir, TogetherProductInfo.ConfigFileName)), "together_config.json not created");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    private static void TestConflictDetector()
    {
        string tempRoot = Path.Combine(Path.GetTempPath(), "SE2Together_ConflictTest_" + Guid.NewGuid().ToString("N"));
        string legacyDir = Path.Combine(tempRoot, "SE2Coop4P");
        string currentDir = Path.Combine(tempRoot, "SE2Together");
        try
        {
            Directory.CreateDirectory(legacyDir);
            Directory.CreateDirectory(currentDir);

            ConflictReport inactiveOnly = PluginConflictDetector.Detect(
                host: null,
                currentDir,
                pluginsRootOverride: tempRoot,
                commandLineArgsOverride: new[] { @"-plugins:Game2\Plugins\SE2Together\SE2Together.dll" },
                devPluginsOverride: string.Empty);

            AssertTrue(!inactiveOnly.HasActiveConflict, "Inactive SE2Coop4P folder must not trigger active conflict");
            AssertTrue(inactiveOnly.InformationalNotes.Count > 0, "Expected informational note for inactive folder");
            AssertTrue(Directory.Exists(legacyDir), "Conflict detector must never delete legacy folder");

            ConflictReport requestedAfter = PluginConflictDetector.Detect(
                host: null,
                currentDir,
                pluginsRootOverride: tempRoot,
                commandLineArgsOverride: new[] { @"-plugins:Game2\Plugins\SE2Together\SE2Together.dll;Game2\Plugins\SE2Coop4P\SE2CoopMod.dll" },
                devPluginsOverride: string.Empty);

            AssertTrue(requestedAfter.HasActiveConflict, "Legacy plugin requested in -plugins must trigger active conflict");
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    private static void TestEngineCompatibility()
    {
        CompatibilityCheckResult result = EngineCompatibilityChecker.Check();
        foreach (string w in result.Warnings) Console.WriteLine($"       [WARN] {w}");
        foreach (string e in result.Errors) Console.WriteLine($"       [ERR]  {e}");
        AssertTrue(result.IsCompatible, $"Engine compatibility check failed for build {result.DetectedGameBuild}");
    }

    private static void TestCompatibilityGate()
    {
        CompatibilityCheckResult failedCompat = new(
            IsCompatible: false,
            DetectedGameBuild: "4.0.0.3169",
            Errors: new[] { "Simulated missing required binding" },
            Warnings: Array.Empty<string>());

        AssertTrue(!TogetherPlugin.ShouldActivateBridge(ConflictReport.Clean, failedCompat),
            "Failed required compatibility binding must prevent bridge activation");

        CompatibilityCheckResult warningOnlyCompat = new(
            IsCompatible: true,
            DetectedGameBuild: "4.0.0.3169",
            Errors: Array.Empty<string>(),
            Warnings: new[] { "Optional diagnostic target missing" });

        AssertTrue(TogetherPlugin.ShouldActivateBridge(ConflictReport.Clean, warningOnlyCompat),
            "Optional warning alone should still allow bridge activation");
    }

    private static void TestTickManagementAdapter()
    {
        TickManagementAdapter adapter = new();
        AssertTrue(adapter.IsBound, "TickManagementAdapter must bind to real TickManagementComponent.PauseWhenInMenu field");

        object instance = RuntimeHelpers.GetUninitializedObject(adapter.ComponentType!);
        AssertTrue(adapter.TrySetPauseWhenInMenu(instance, true, out _), "Setting PauseWhenInMenu=true failed");
        AssertTrue(adapter.TryGetPauseWhenInMenu(instance, out bool val1) && val1, "Expected PauseWhenInMenu=true");

        AssertTrue(adapter.TrySetPauseWhenInMenu(instance, false, out bool prev) && prev, "Expected previous=true when setting false");
        AssertTrue(adapter.TryGetPauseWhenInMenu(instance, out bool val2) && !val2, "Expected PauseWhenInMenu=false after mutation");
    }

    private static void TestSessionStateTokenInvalidation()
    {
        SessionStateTracker tracker = new();

        long gen1 = tracker.BeginSession(SessionRole.Client);
        AssertTrue(tracker.EndSession(gen1), "First EndSession(gen1) must succeed");
        AssertTrue(!tracker.EndSession(gen1), "Double EndSession(gen1) must be idempotent/false");
        AssertTrue(!tracker.TryFault(gen1, "late callback"), "TryFault after EndSession must be rejected");
        AssertTrue(!tracker.TryAdvance(gen1, SessionLifecycleState.Ready), "TryAdvance(Ready) after EndSession must be rejected");
        AssertTrue(!tracker.IsActiveSession(gen1), "Ended token must report IsActiveSession=false");
        AssertTrue(tracker.IncrementControlGeneration(gen1) == -1, "Control generation must not increment on ended session");
        AssertTrue(tracker.Snapshot.Lifecycle == SessionLifecycleState.Disconnected, "FinalLifecycle must remain Disconnected");
        AssertTrue(tracker.Snapshot.Role == SessionRole.None, "FinalRole must remain None");

        long gen2 = tracker.BeginSession(SessionRole.Host);
        AssertTrue(gen2 > gen1, "SessionGeneration must be monotonic");
        AssertTrue(!tracker.TryFault(gen1, "stale"), "Old gen1 must not fault gen2");
        AssertTrue(tracker.TryAdvance(gen2, SessionLifecycleState.LoadingWorld), "gen2 must advance to LoadingWorld");
        AssertTrue(tracker.IncrementControlGeneration(gen2) > 0, "Active gen2 must increment control generation");
    }

    private static void TestLobbyReadyVsLocalPlayerReady()
    {
        SessionStateTracker tracker = new();
        long gen1 = tracker.BeginSession(SessionRole.Client);

        AssertTrue(tracker.TryMarkLobbyReady(gen1, out bool full1) && !full1, "Lobby alone must not mark Ready");
        AssertTrue(tracker.Snapshot.Lifecycle == SessionLifecycleState.LobbyReady, $"Expected LobbyReady, got {tracker.Snapshot.Lifecycle}");
        AssertTrue(!tracker.TryAdvance(gen1, SessionLifecycleState.Ready), "Direct TryAdvance(Ready) without LocalPlayerReady must fail");

        AssertTrue(tracker.TryMarkLocalPlayerReady(gen1, out bool full2) && full2, "Local player after lobby must mark Ready");
        AssertTrue(tracker.Snapshot.Lifecycle == SessionLifecycleState.Ready, $"Expected Ready, got {tracker.Snapshot.Lifecycle}");

        long cgBefore = tracker.Snapshot.ControlGeneration;
        long cgAfter = tracker.IncrementControlGeneration(gen1);
        AssertTrue(cgAfter == cgBefore + 1, "Control switch must increment ControlGeneration");

        long gen2 = tracker.BeginSession(SessionRole.Client);
        AssertTrue(tracker.EndSession(gen2), "Aborting gen2 must succeed");
        AssertTrue(!tracker.TryMarkLocalPlayerReady(gen2, out _), "Late LocalPlayerReady after abort must be rejected");
        AssertTrue(!tracker.TryMarkLobbyReady(gen2, out _), "Late LobbyReady after abort must be rejected");
        AssertTrue(tracker.Snapshot.Lifecycle == SessionLifecycleState.Disconnected, "Aborted session must remain Disconnected");
    }

    private static void TestLateLobbyResultAfterEnd()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "SE2Together_BridgeLate_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            TogetherConfig cfg = new();
            using TogetherLogger logger = new(tempDir);
            using NativeSessionBridge bridge = new(cfg, logger);

            Entity entityA = (Entity)RuntimeHelpers.GetUninitializedObject(typeof(Entity));
            long genA = bridge.BeginManagedSessionForTest(entityA, SessionRole.Host);
            bridge.RemoveManagedSessionEntityForTest(entityA);

            AssertTrue(!bridge.CanApplySessionCallback(genA, entityA), "Ended session callback must be rejected");

            IHostedGameSession proxy = DispatchProxy.Create<IHostedGameSession, RecordingHostedSessionProxy>();
            RecordingHostedSessionProxy recorder = (RecordingHostedSessionProxy)(object)proxy;

            bridge.OnHostedSessionReady(genA, entityA, proxy);

            AssertTrue(recorder.Calls.Count == 0, $"Expected 0 lobby calls after EndSession, got {recorder.Calls.Count}");
            AssertTrue(bridge.State.Snapshot.Lifecycle == SessionLifecycleState.Disconnected, "Lifecycle must remain Disconnected");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    private static void TestOldEntityRemovalDoesNotEndB()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "SE2Together_BridgeReplace_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            TogetherConfig cfg = new() { DisableAutoPauseInMultiplayer = true };
            using TogetherLogger logger = new(tempDir);
            using NativeSessionBridge bridge = new(cfg, logger);

            TickManagementAdapter adapter = new();
            object tickInstance = RuntimeHelpers.GetUninitializedObject(adapter.ComponentType!);
            adapter.TrySetPauseWhenInMenu(tickInstance, true, out _);
            bridge.RegisterTickManagementForTest(tickInstance);

            Entity entityA = (Entity)RuntimeHelpers.GetUninitializedObject(typeof(Entity));
            Entity entityB = (Entity)RuntimeHelpers.GetUninitializedObject(typeof(Entity));

            long genA = bridge.BeginManagedSessionForTest(entityA, SessionRole.Host);
            AssertTrue(adapter.TryGetPauseWhenInMenu(tickInstance, out bool pauseDuringA) && !pauseDuringA, "PauseWhenInMenu must be false during A");

            long genB = bridge.BeginManagedSessionForTest(entityB, SessionRole.Client);
            AssertTrue(genB > genA, "Session B must have newer generation");

            bridge.RemoveManagedSessionEntityForTest(entityA);
            SessionSnapshot snapAfterARemoved = bridge.State.Snapshot;
            AssertTrue(snapAfterARemoved.IsActive, "Session B must remain active when old entity A is removed");
            AssertTrue(snapAfterARemoved.SessionGeneration == genB, "Active generation must remain genB");
            AssertTrue(snapAfterARemoved.Role == SessionRole.Client, "Active role must remain Client");
            AssertTrue(adapter.TryGetPauseWhenInMenu(tickInstance, out bool pauseAfterARemoved) && !pauseAfterARemoved,
                "PauseWhenInMenu must remain false while B is active");

            bridge.RemoveManagedSessionEntityForTest(entityB);
            SessionSnapshot snapAfterBRemoved = bridge.State.Snapshot;
            AssertTrue(!snapAfterBRemoved.IsActive, "Session B must end when entity B is removed");
            AssertTrue(snapAfterBRemoved.Lifecycle == SessionLifecycleState.Disconnected, "Lifecycle must be Disconnected after B removed");
            AssertTrue(adapter.TryGetPauseWhenInMenu(tickInstance, out bool pauseAfterBRemoved) && pauseAfterBRemoved,
                "PauseWhenInMenu must be restored to true when B ends");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    private static void TestDistanceProbeCorrelation()
    {
        DistanceProbeCollector probes = new();
        probes.ClearForGeneration(1);

        long s1 = probes.RecordInputStart(1, 1, "Char_A", ControlContextKind.Character, timestampOverride: 1000);
        long s2 = probes.RecordInputStart(1, 1, "Char_A", ControlContextKind.Character, timestampOverride: 2000);

        double? c1 = probes.MarkControlApplied(1, 1, "Char_A", s1, timestampOverride: 1500);
        double? c1Dup = probes.MarkControlApplied(1, 1, "Char_A", s1, timestampOverride: 1600);
        AssertTrue(c1.HasValue, "s1 control apply must succeed");
        AssertTrue(!c1Dup.HasValue, "Duplicate s1 control apply must be ignored");

        double? p2 = probes.MarkCameraPitchApplied(1, 1, "Char_A", s2, timestampOverride: 2300);
        double? c2 = probes.MarkControlApplied(1, 1, "Char_A", s2, timestampOverride: 2400);
        double? y2 = probes.MarkCameraYawApplied(1, 1, "Char_A", s2, timestampOverride: 2500);
        AssertTrue(p2.HasValue && c2.HasValue && y2.HasValue, "s2 separate Pitch/Control/Yaw must all complete");
        AssertTrue(probes.OpenEntryCount == 0, $"Superseded s1 and completed s2 should be pruned, got {probes.OpenEntryCount}");

        long s3 = probes.RecordInputStart(1, 2, "Cockpit_B", ControlContextKind.Cockpit, timestampOverride: 3000);
        AssertTrue(!probes.MarkControlApplied(1, 2, "Char_A", s3, timestampOverride: 3100).HasValue, "Wrong entity must not match");
        AssertTrue(probes.MarkControlApplied(1, 2, "Cockpit_B", s3, timestampOverride: 3200).HasValue, "Matching entity must succeed");

        probes.ClearForGeneration(2);
        AssertTrue(probes.RecordInputStart(1, 2, "Cockpit_B", ControlContextKind.Cockpit, timestampOverride: 4000) == -1,
            "Stale session generation input must be rejected");
        AssertTrue(!probes.MarkCameraPitchApplied(1, 2, "Cockpit_B", s3, timestampOverride: 4100).HasValue,
            "Stale session generation mark must be rejected");
    }

    private static void TestSemVerAndChannels()
    {
        SemVerVersion a9 = SemVerVersion.Parse("0.1.0-alpha.9");
        SemVerVersion a10 = SemVerVersion.Parse("0.1.0-alpha.10");
        SemVerVersion stable = SemVerVersion.Parse("0.1.0");
        AssertTrue(a9 < a10, "alpha.9 must be < alpha.10");
        AssertTrue(a10 < stable, "alpha.10 must be < 0.1.0 stable");
        AssertTrue(a10.Channel == UpdateChannel.Alpha, "alpha.10 must be Alpha channel");
        AssertTrue(stable.Channel == UpdateChannel.Stable, "0.1.0 must be Stable channel");

        // Invalid SemVer cases
        AssertTrue(!SemVerVersion.TryParse("01.0.0", out _), "Leading zero in core must be rejected");
        AssertTrue(!SemVerVersion.TryParse("1.0.0-alpha..1", out _), "Empty prerelease identifier must be rejected");
        AssertTrue(!SemVerVersion.TryParse("1.0.0+", out _), "Empty build metadata must be rejected");
        AssertTrue(!SemVerVersion.TryParse("1.0.0-01", out _), "Leading zero in numeric prerelease must be rejected");

        // Valid build metadata & leading v
        AssertTrue(SemVerVersion.TryParse("v0.1.0-alpha.5+commit.123", out SemVerVersion tagged) && tagged.BuildMetadata == "commit.123",
            "Leading v and build metadata must parse cleanly");

        // Large numeric identifiers > int.MaxValue must sort numerically
        SemVerVersion big1 = SemVerVersion.Parse("1.0.0-alpha.99999999999999999999");
        SemVerVersion big2 = SemVerVersion.Parse("1.0.0-alpha.100000000000000000000");
        AssertTrue(big1 < big2, "Large numeric prerelease identifiers must compare numerically without overflow");

        // Contradictory channel + version in ReleaseManifest must be rejected
        ReleaseManifest contradictory = new()
        {
            Version = "1.0.0-alpha.1",
            AssemblyVersion = "1.0.0.1",
            Channel = "stable",
            PackageSizeBytes = 100,
            PackageSha256 = new string('A', 64),
            InstalledArtifacts = new List<ArtifactHashEntry> { new() { RelativePath = "SE2Together/SE2Together.dll", SizeBytes = 10, Sha256 = new string('B', 64) } }
        };
        AssertTrue(!contradictory.IsValid(out _), "Stable channel with prerelease version must be rejected");
    }

    private static void TestSteamLibraryDiscovery()
    {
        string tempSteam = Path.Combine(Path.GetTempPath(), "SE2Together_SteamTest_" + Guid.NewGuid().ToString("N"));
        string lib2 = Path.Combine(tempSteam, "Lib2");
        string game2 = Path.Combine(lib2, "steamapps", "common", "SpaceEngineers2", "Game2");
        try
        {
            Directory.CreateDirectory(Path.Combine(tempSteam, "steamapps"));
            Directory.CreateDirectory(game2);
            File.WriteAllText(Path.Combine(game2, "SpaceEngineers2.exe"), "dummy");
            File.WriteAllText(Path.Combine(game2, "VRage.Library.dll"), "dummy");

            string vdf = "\"libraryfolders\"\n{\n  \"1\"\n  {\n    \"path\" \"" + lib2.Replace("\\", "\\\\") + "\"\n  }\n}";
            File.WriteAllText(Path.Combine(tempSteam, "steamapps", "libraryfolders.vdf"), vdf);

            IReadOnlyList<GameInstallationCandidate> found = SteamGameLocator.DiscoverInstallations(new[] { tempSteam });
            bool matched = false;
            foreach (GameInstallationCandidate c in found)
            {
                if (string.Equals(c.Game2Dir, Path.GetFullPath(game2), StringComparison.OrdinalIgnoreCase)) matched = true;
            }
            AssertTrue(matched, "Expected Steam library discovery to find temp Game2 directory");
        }
        finally
        {
            if (Directory.Exists(tempSteam)) Directory.Delete(tempSteam, recursive: true);
        }
    }

    private static (string ZipPath, ReleaseManifest Manifest) BuildRealManagedPackageZip(
        string zipPath,
        string version,
        string? extraPluginEntryName = null,
        string? extraPluginEntryContent = null)
    {
        string baseDir = AppContext.BaseDirectory;
        string modDll = Path.Combine(baseDir, "SE2Together.dll");
        string distDll = Path.Combine(baseDir, "SE2Together.Distribution.dll");
        if (!File.Exists(modDll) || !File.Exists(distDll))
        {
            throw new FileNotFoundException("Built SE2Together.dll / SE2Together.Distribution.dll not found in test output.");
        }

        byte[] modBytes = File.ReadAllBytes(modDll);
        byte[] distBytes = File.ReadAllBytes(distDll);
        PackageValidator.TryReadManagedAssemblyVersion(modBytes, out string? actualAsmVer, out _);

        List<ArtifactHashEntry> artifacts = new()
        {
            new ArtifactHashEntry
            {
                RelativePath = "SE2Together/SE2Together.dll",
                SizeBytes = modBytes.LongLength,
                Sha256 = PackageValidator.ComputeBytesSha256(modBytes)
            },
            new ArtifactHashEntry
            {
                RelativePath = "SE2Together/SE2Together.Distribution.dll",
                SizeBytes = distBytes.LongLength,
                Sha256 = PackageValidator.ComputeBytesSha256(distBytes)
            }
        };

        if (File.Exists(zipPath)) File.Delete(zipPath);
        using (ZipArchive zip = ZipFile.Open(zipPath, ZipArchiveMode.Create))
        {
            WriteZipBytes(zip, "SE2Together/SE2Together.dll", modBytes);
            WriteZipBytes(zip, "SE2Together/SE2Together.Distribution.dll", distBytes);
            if (!string.IsNullOrEmpty(extraPluginEntryName) && extraPluginEntryContent is not null)
            {
                byte[] extraBytes = System.Text.Encoding.UTF8.GetBytes(extraPluginEntryContent);
                WriteZipBytes(zip, extraPluginEntryName, extraBytes);
                artifacts.Add(new ArtifactHashEntry
                {
                    RelativePath = extraPluginEntryName,
                    SizeBytes = extraBytes.LongLength,
                    Sha256 = PackageValidator.ComputeBytesSha256(extraBytes)
                });
            }
        }

        ReleaseManifest manifest = new()
        {
            Version = version,
            AssemblyVersion = actualAsmVer ?? "0.1.0.5",
            Channel = "alpha",
            ProtocolId = ReleaseManifest.ExpectedProtocolId,
            TargetGameBuild = ReleaseManifest.ExpectedGameBuild,
            PackageFileName = Path.GetFileName(zipPath),
            DownloadUrl = new Uri(zipPath).AbsoluteUri,
            PackageSizeBytes = new FileInfo(zipPath).Length,
            PackageSha256 = PackageValidator.ComputeFileSha256(zipPath),
            InstalledArtifacts = artifacts
        };
        return (zipPath, manifest);
    }

    private static void WriteZipBytes(ZipArchive zip, string entryName, byte[] data)
    {
        ZipArchiveEntry entry = zip.CreateEntry(entryName);
        using Stream s = entry.Open();
        s.Write(data, 0, data.Length);
    }

    private static void TestUninstallRootBound()
    {
        string root = Path.Combine(Path.GetTempPath(), "SE2Together_UninstTest_" + Guid.NewGuid().ToString("N"));
        string game2 = Path.Combine(root, "Game2");
        string launcher = Path.Combine(root, "Launcher");
        string legacyDir = Path.Combine(game2, "Plugins", "SE2Coop4P");
        string zipPath = Path.Combine(root, "pkg.zip");
        try
        {
            Directory.CreateDirectory(game2);
            Directory.CreateDirectory(legacyDir);
            Directory.CreateDirectory(launcher);
            File.WriteAllText(Path.Combine(game2, "SpaceEngineers2.exe"), "exe");
            File.WriteAllText(Path.Combine(game2, "VRage.Library.dll"), "dll");
            string legacySentinel = Path.Combine(legacyDir, "sentinel.dll");
            File.WriteAllText(legacySentinel, "keep-me");
            string foreignLauncherFile = Path.Combine(launcher, "foreign.txt");
            File.WriteAllText(foreignLauncherFile, "keep-foreign");

            (_, ReleaseManifest manifest) = BuildRealManagedPackageZip(zipPath, "0.1.0-alpha.5");
            string configPath = Path.Combine(TogetherInstaller.GetPluginDirectory(game2), "together_config.json");
            Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
            File.WriteAllText(configPath, "{\"MaxPlayers\":3}");

            InstallOperationResult inst = TogetherInstaller.InstallOrUpdateFromZip(
                zipPath, game2, launcher, manifest, createShortcuts: false);
            AssertTrue(inst.Success, $"Install failed: {inst.Message}");

            // Inject traversal entry into together_install.json -> Uninstall MUST reject without deleting anything
            string recordPath = Path.Combine(TogetherInstaller.GetPluginDirectory(game2), TogetherInstaller.InstallRecordFileName);
            LocalInstallRecord corruptRec = TogetherInstaller.TryLoadInstallRecord(game2)!;
            corruptRec.OwnedPluginFiles.Add(@"..\SE2Coop4P\sentinel.dll");
            File.WriteAllText(recordPath, JsonSerializer.Serialize(corruptRec, ReleaseManifest.JsonOptions));

            InstallOperationResult rejectedTraversal = TogetherInstaller.Uninstall(game2, launcher, removeShortcuts: false);
            AssertTrue(!rejectedTraversal.Success, "Traversal entry in together_install.json must abort uninstall");
            AssertTrue(File.Exists(legacySentinel), "Legacy sentinel must not be touched");
            AssertTrue(File.Exists(Path.Combine(TogetherInstaller.GetPluginDirectory(game2), "SE2Together.dll")),
                "Abort on invalid record must not partially delete own DLL");

            // Inject rooted entry -> Uninstall MUST reject
            corruptRec.OwnedPluginFiles[corruptRec.OwnedPluginFiles.Count - 1] = @"C:\Windows\win.ini";
            File.WriteAllText(recordPath, JsonSerializer.Serialize(corruptRec, ReleaseManifest.JsonOptions));
            InstallOperationResult rejectedRooted = TogetherInstaller.Uninstall(game2, launcher, removeShortcuts: false);
            AssertTrue(!rejectedRooted.Success, "Rooted entry in together_install.json must abort uninstall");

            // Restore valid record -> normal uninstall removes own files, preserves config, foreign file, and SE2Coop4P
            corruptRec.OwnedPluginFiles.RemoveAt(corruptRec.OwnedPluginFiles.Count - 1);
            File.WriteAllText(recordPath, JsonSerializer.Serialize(corruptRec, ReleaseManifest.JsonOptions));

            InstallOperationResult uninst = TogetherInstaller.Uninstall(game2, launcher, removeShortcuts: false);
            AssertTrue(uninst.Success, $"Valid uninstall failed: {uninst.Message}");
            AssertTrue(!File.Exists(Path.Combine(TogetherInstaller.GetPluginDirectory(game2), "SE2Together.dll")), "Own DLL must be deleted");
            AssertTrue(File.Exists(configPath), "together_config.json must be preserved");
            AssertTrue(File.Exists(foreignLauncherFile), "Foreign file in launcher dir must be preserved");
            AssertTrue(Directory.Exists(launcher), "Non-empty launcher dir must be preserved");
            AssertTrue(File.Exists(legacySentinel), "SE2Coop4P sentinel must remain untouched");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static void TestTransactionRollbackAndObsoleteRemoval()
    {
        string root = Path.Combine(Path.GetTempPath(), "SE2Together_TxTest_" + Guid.NewGuid().ToString("N"));
        string game2 = Path.Combine(root, "Game2");
        string launcher = Path.Combine(root, "Launcher");
        string zipV1 = Path.Combine(root, "v1.zip");
        string zipV2 = Path.Combine(root, "v2.zip");
        try
        {
            Directory.CreateDirectory(game2);
            File.WriteAllText(Path.Combine(game2, "SpaceEngineers2.exe"), "exe");
            File.WriteAllText(Path.Combine(game2, "VRage.Library.dll"), "dll");

            (_, ReleaseManifest m1) = BuildRealManagedPackageZip(zipV1, "0.1.0-alpha.4", "SE2Together/obsolete.txt", "old-extra");
            (_, ReleaseManifest m2) = BuildRealManagedPackageZip(zipV2, "0.1.0-alpha.5");

            InstallOperationResult r1 = TogetherInstaller.InstallOrUpdateFromZip(zipV1, game2, launcher, m1, createShortcuts: false);
            AssertTrue(r1.Success, $"Initial v1 install failed: {r1.Message}");

            string dllPath = Path.Combine(TogetherInstaller.GetPluginDirectory(game2), "SE2Together.dll");
            string extraPath = Path.Combine(TogetherInstaller.GetPluginDirectory(game2), "obsolete.txt");
            string origDllHash = PackageValidator.ComputeFileSha256(dllPath);
            AssertTrue(File.Exists(extraPath), "obsolete.txt should exist in v1");

            // 1) Failure AFTER 1st file swapped -> must roll back DLL AND together_install.json to v1!
            InstallOperationResult partialFail = TogetherInstaller.InstallOrUpdateFromZip(
                zipV2, game2, launcher, m2, createShortcuts: false,
                onFileSwappedTestHook: count => { if (count >= 1) throw new IOException("Simulated mid-swap failure"); });

            AssertTrue(!partialFail.Success, "Simulated mid-swap failure must fail");
            AssertTrue(PackageValidator.ComputeFileSha256(dllPath) == origDllHash, "DLL hash must match v1 after rollback");
            LocalInstallRecord? recAfterRb = TogetherInstaller.TryLoadInstallRecord(game2);
            AssertTrue(recAfterRb?.InstalledVersion == "0.1.0-alpha.4", $"Install record must roll back to alpha.4, got {recAfterRb?.InstalledVersion}");
            AssertTrue(File.Exists(extraPath), "obsolete.txt must still exist after rollback");

            // 2) Failed rollback must retain backup directory!
            InstallOperationResult failedRb = TogetherInstaller.InstallOrUpdateFromZip(
                zipV2, game2, launcher, m2, createShortcuts: false,
                onFileSwappedTestHook: count => { if (count >= 1) throw new IOException("Simulated swap failure"); },
                onRollbackTargetTestHook: _ => throw new IOException("Simulated rollback failure"));

            AssertTrue(!failedRb.Success, "Failed rollback must fail");
            AssertTrue(!string.IsNullOrEmpty(failedRb.RetainedBackupPath) && Directory.Exists(failedRb.RetainedBackupPath),
                "Failed rollback must retain backup directory on disk");
            if (!string.IsNullOrEmpty(failedRb.RetainedBackupPath) && Directory.Exists(failedRb.RetainedBackupPath))
            {
                Directory.Delete(failedRb.RetainedBackupPath, recursive: true);
            }

            // 3) Clean v1 -> v2 update removes obsolete.txt and updates record to alpha.5
            InstallOperationResult r2 = TogetherInstaller.InstallOrUpdateFromZip(zipV2, game2, launcher, m2, createShortcuts: false);
            AssertTrue(r2.Success, $"Update v1->v2 failed: {r2.Message}");
            AssertTrue(!File.Exists(extraPath), "Obsolete file from v1 must be removed on clean update to v2");
            AssertTrue(TogetherInstaller.TryLoadInstallRecord(game2)?.InstalledVersion == "0.1.0-alpha.5", "Record must be alpha.5");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static void TestUpdaterAndStallTimeout()
    {
        string root = Path.Combine(Path.GetTempPath(), "SE2Together_UpdTest_" + Guid.NewGuid().ToString("N"));
        string zipV5 = Path.Combine(root, "v5.zip");
        string badZip = Path.Combine(root, "bad.zip");
        string manifestPath = Path.Combine(root, "manifest.json");
        try
        {
            Directory.CreateDirectory(root);

            UpdateCheckResult notCfg = TogetherUpdater.CheckForUpdatesAsync(null, "0.1.0-alpha.4", UpdateChannel.Alpha).GetAwaiter().GetResult();
            AssertTrue(notCfg.Status == UpdateCheckStatus.NotConfigured, "Empty URL must return NotConfigured");

            using HttpClient failClient = new(new FailingHttpHandler());
            UpdateCheckResult netErr = TogetherUpdater.CheckForUpdatesAsync("https://invalid.example.test/m.json", "0.1.0-alpha.4", UpdateChannel.Alpha, CancellationToken.None, failClient).GetAwaiter().GetResult();
            AssertTrue(netErr.Status == UpdateCheckStatus.NetworkError, "Network error must not return UpToDate");

            (_, ReleaseManifest m5) = BuildRealManagedPackageZip(zipV5, "0.1.0-alpha.5");
            File.WriteAllText(manifestPath, JsonSerializer.Serialize(m5, ReleaseManifest.JsonOptions));

            UpdateCheckResult avail = TogetherUpdater.CheckForUpdatesAsync(manifestPath, "0.1.0-alpha.4", UpdateChannel.Alpha).GetAwaiter().GetResult();
            AssertTrue(avail.Status == UpdateCheckStatus.UpdateAvailable, $"Expected UpdateAvailable, got {avail.Status}");

            // Stalling body stream after headers -> must abort via inactivity timeout!
            using HttpClient stallClient = new(new StallingBodyHttpHandler());
            ReleaseManifest httpManifest = new()
            {
                Version = m5.Version,
                AssemblyVersion = m5.AssemblyVersion,
                Channel = m5.Channel,
                ProtocolId = m5.ProtocolId,
                TargetGameBuild = m5.TargetGameBuild,
                PackageFileName = m5.PackageFileName,
                DownloadUrl = "https://stall.example.test/v5.zip",
                PackageSizeBytes = m5.PackageSizeBytes,
                PackageSha256 = m5.PackageSha256,
                InstalledArtifacts = m5.InstalledArtifacts
            };
            UpdateDownloadResult stalled = TogetherUpdater.DownloadAndVerifyPackageAsync(
                httpManifest,
                CancellationToken.None,
                stallClient,
                inactivityTimeoutOverride: TimeSpan.FromMilliseconds(200)).GetAwaiter().GetResult();
            AssertTrue(!stalled.Success, "Stalled body download must abort via inactivity timeout");
            AssertTrue(stalled.StagedZipPath is null, "Stalled download must not leave staged path");

            // Path traversal rejected
            using (ZipArchive z = ZipFile.Open(badZip, ZipArchiveMode.Create))
            {
                WriteZipBytes(z, "../evil.txt", new byte[] { 1, 2, 3 });
            }
            PackageValidationResult travCheck = PackageValidator.ValidateZipFile(badZip, m5);
            AssertTrue(!travCheck.IsValid, "Path traversal entry must be rejected");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static void TestExternalUpdateHelper()
    {
        string root = Path.Combine(Path.GetTempPath(), "SE2Together_HelperTest_" + Guid.NewGuid().ToString("N"));
        string game2 = Path.Combine(root, "Game2");
        string launcher = Path.Combine(root, "Launcher");
        string zipPath = Path.Combine(root, "v5.zip");
        string manifestPath = Path.Combine(root, "m.json");
        string logPath = Path.Combine(root, "updater.log");
        try
        {
            Directory.CreateDirectory(game2);
            Directory.CreateDirectory(launcher);
            File.WriteAllText(Path.Combine(game2, "SpaceEngineers2.exe"), "exe");
            File.WriteAllText(Path.Combine(game2, "VRage.Library.dll"), "dll");

            (_, ReleaseManifest m5) = BuildRealManagedPackageZip(zipPath, "0.1.0-alpha.5");
            File.WriteAllText(manifestPath, JsonSerializer.Serialize(m5, ReleaseManifest.JsonOptions));

            // 1) Wait timeout against a real running child process -> exit code 3
            using Process sleeper = Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = "/c ping -n 6 127.0.0.1 >nul",
                CreateNoWindow = true,
                UseShellExecute = false
            })!;
            try
            {
                int rcTimeout = ExternalUpdateHelper.RunApplyUpdateWorker(
                    new[] { "--apply-update", sleeper.Id.ToString(), zipPath, game2, launcher, manifestPath, "none" },
                    waitTimeoutMs: 100,
                    logPathOverride: logPath);
                AssertTrue(rcTimeout == 3, $"Expected exit code 3 on WaitForExit timeout, got {rcTimeout}");
            }
            finally
            {
                if (!sleeper.HasExited) sleeper.Kill();
            }

            // 2) Missing/invalid manifest -> exit code 5
            int rcBadManifest = ExternalUpdateHelper.RunApplyUpdateWorker(
                new[] { "--apply-update", "0", zipPath, game2, launcher, Path.Combine(root, "missing.json"), "none" },
                waitTimeoutMs: 500,
                logPathOverride: logPath);
            AssertTrue(rcBadManifest == 5, $"Expected exit code 5 on missing manifest, got {rcBadManifest}");

            // 3) Restart failure (SpaceEngineers2.exe is dummy text, not valid PE) -> exit code 6
            int rcRestartFail = ExternalUpdateHelper.RunApplyUpdateWorker(
                new[] { "--apply-update", "0", zipPath, game2, launcher, manifestPath, "game" },
                waitTimeoutMs: 500,
                logPathOverride: logPath);
            AssertTrue(rcRestartFail == 6, $"Expected exit code 6 on failed game restart, got {rcRestartFail}");
            AssertTrue(File.Exists(logPath) && File.ReadAllText(logPath).Contains("RESTART FAILED"), "Updater log must record restart failure");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static void TestExclusiveLaunchArg()
    {
        string arg = GameLauncherService.BuildExclusivePluginArgument(@"C:\Games\SE2\Game2");
        AssertTrue(arg == "-plugins:\"C:\\Games\\SE2\\Game2\\Plugins\\SE2Together\\SE2Together.dll\"", $"Unexpected launch arg: {arg}");
        AssertTrue(!arg.Contains("SE2Coop", StringComparison.OrdinalIgnoreCase), "Launch arg must never reference legacy mod");
    }

    private static void TestMainMenuCoordinator()
    {
        string root = Path.Combine(Path.GetTempPath(), "SE2Together_MenuTest_" + Guid.NewGuid().ToString("N"));
        string game2 = Path.Combine(root, "Game2");
        string pluginDir = TogetherInstaller.GetPluginDirectory(game2);
        try
        {
            Directory.CreateDirectory(pluginDir);

            // 1) Game2 resolution (2 levels up, NOT 3!)
            string resolved = MainMenuUpdateCoordinator.ResolveGame2Directory(pluginDir);
            AssertTrue(string.Equals(resolved, Path.GetFullPath(game2), StringComparison.OrdinalIgnoreCase),
                $"Expected Game2 '{game2}', got '{resolved}'");

            // 2) Manifest URL resolved from together_install.json when TogetherConfig.UpdateRepository is empty
            LocalInstallRecord rec = new()
            {
                ProductId = ReleaseManifest.ExpectedProductId,
                InstalledVersion = "0.1.0-alpha.5",
                UpdateManifestUrl = "https://example.test/together-manifest.json"
            };
            File.WriteAllText(Path.Combine(pluginDir, TogetherInstaller.InstallRecordFileName),
                JsonSerializer.Serialize(rec, ReleaseManifest.JsonOptions));

            TogetherConfig emptyCfg = new();
            string? resolvedUrl = MainMenuUpdateCoordinator.ResolveManifestUrl(emptyCfg, pluginDir);
            AssertTrue(resolvedUrl == "https://example.test/together-manifest.json", $"Expected URL from install record, got '{resolvedUrl}'");

            // 3) Delayed check updates already-open menu, and stale menu generation is ignored after menu switch
            MainMenuUpdateCoordinator coord = new();
            UpdateCheckResult? menu1Received = null;
            UpdateCheckResult? menu2Received = null;

            long gen1 = coord.RegisterOpenMenu(r => menu1Received = r);
            UpdateCheckResult check1 = new(UpdateCheckStatus.NotConfigured, "Updatequelle noch nicht eingerichtet", "0.1.0-alpha.5", UpdateChannel.Alpha, null);
            coord.PublishCheckResult(check1);
            AssertTrue(menu1Received == check1, "Open menu must receive delayed background check result");

            // Switch menu -> invalidate gen1, open gen2
            coord.InvalidateOpenMenu(gen1);
            AssertTrue(!coord.IsMenuGenerationCurrent(gen1), "Invalidated menu1 generation must be false");

            long gen2 = coord.RegisterOpenMenu(r => menu2Received = r);
            AssertTrue(menu2Received == check1, "Newly opened menu2 must receive cached latest check");

            menu1Received = null;
            UpdateCheckResult check2 = new(UpdateCheckStatus.UpToDate, "Aktuell", "0.1.0-alpha.5", UpdateChannel.Alpha, null);
            coord.PublishCheckResult(check2);
            AssertTrue(menu1Received is null, "Stale menu1 must not receive updates after invalidation");
            AssertTrue(menu2Received == check2, "Active menu2 must receive check2");

            coord.Dispose();
            AssertTrue(!coord.IsMenuGenerationCurrent(gen2), "Disposed coordinator must invalidate menu2");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    public class RecordingHostedSessionProxy : DispatchProxy
    {
        public List<string> Calls { get; } = new();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is not null) Calls.Add(targetMethod.Name);
            return null;
        }
    }

    private sealed class FailingHttpHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            throw new HttpRequestException("Simulated offline error", null, HttpStatusCode.ServiceUnavailable);
        }
    }

    private sealed class StallingBodyHttpHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            HttpResponseMessage resp = new(HttpStatusCode.OK)
            {
                Content = new StreamContent(new StallingStream())
            };
            return Task.FromResult(resp);
        }
    }

    private sealed class StallingStream : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => 1024;
        public override long Position { get => 0; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }
}
