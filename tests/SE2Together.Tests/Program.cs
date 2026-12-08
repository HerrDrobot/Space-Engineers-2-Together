using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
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
        RunTest("Distribution_UninstallRootBound_RejectsTamperedLauncherDirAndTraversal", TestUninstallRootBound);
        RunTest("Distribution_TransactionRollback_DistinctDlls_PostRecordAndTempCleanup", TestTransactionRollbackAndTempCleanup);
        RunTest("Distribution_PackageValidator_ExactTraversalAsmVerProtocolBuildAndArtifactHash", TestPackageValidatorNegatives);
        RunTest("Distribution_UpdaterChecksSourceOfflineAndStallTimeout", TestUpdaterAndStallTimeout);
        RunTest("Distribution_ExternalUpdateHelper_TimeoutInvalidManifestAndFailedRestarts", TestExternalUpdateHelper);
        RunTest("Distribution_ExclusiveTogetherLaunchArgument", TestExclusiveLaunchArg);
        RunTest("MainMenuCoordinator_ResolvesGame2AndManifest_RetriesAfterError_AndIgnoresStale", TestMainMenuCoordinatorAndRetries);
        RunTest("MainMenuOverlay_GridPlacement_Spans1920Viewport", TestMainMenuGridPlacement);
        RunTest("Distribution_FeedWiring_AutoCheck_DowngradeGuard_AndRealHttpRedirect404", TestFeedWiringAndRealHttpRedirect);
        RunTest("Distribution_LauncherAndMainMenu_SharedSourceAndAutoCheckCounter", TestLauncherAndMainMenuAutoCheckCounter);
        RunTest("Session_HostLobby_DelayedCode_DummyFallback_AndStaleA", TestHostLobbyAndStaleSession);
        RunTest("Session_JoinCoordinator_InvalidNullFaultTimeoutAndSingleFlight", TestJoinCoordinator);
        RunTest("UI_InGameSessionPanel_DeduplicatedAndNonBlocking", TestInGameSessionPanelLayout);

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
        AssertTrue(TogetherProductInfo.CandidateVersion == "0.1.0-alpha.11", "Unexpected CandidateVersion");
        AssertTrue(TogetherProductInfo.NumericAssemblyVersion == "0.1.0.11", "Unexpected NumericAssemblyVersion");
        AssertTrue(TogetherProductInfo.ExpectedGameBuild == ReleaseManifest.ExpectedGameBuild, "ExpectedGameBuild must match ReleaseManifest.ExpectedGameBuild");
        AssertTrue(ReleaseManifest.ExpectedGameBuild == "4.1.1.84", "Target game build must be 4.1.1.84");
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
            AssertTrue(cfg.AutoCheckUpdates, "AutoCheckUpdates should default to true so installed feed works");
            AssertTrue(!cfg.IsCustomRepositoryConfigured, "Custom repository must be false when UpdateRepository is empty");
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
        AssertTrue(result.DetectedGameBuild == "4.1.1.84", $"Expected detected build 4.1.1.84, got {result.DetectedGameBuild}");
        AssertTrue(result.IsCompatible, $"Engine compatibility check failed for build {result.DetectedGameBuild}");

        // Unapproved build (e.g. old 4.0.0.3169) must fail compatibility and block bridge activation
        CompatibilityCheckResult oldBuildCompat = EngineCompatibilityChecker.Check("4.0.0.3169");
        AssertTrue(!oldBuildCompat.IsCompatible, "Unapproved game build 4.0.0.3169 must fail EngineCompatibilityChecker");
        AssertTrue(!TogetherPlugin.ShouldActivateBridge(ConflictReport.Clean, oldBuildCompat),
            "Unsupported game build must prevent bridge activation");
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

        AssertTrue(!SemVerVersion.TryParse("01.0.0", out _), "Leading zero in core must be rejected");
        AssertTrue(!SemVerVersion.TryParse("1.0.0-alpha..1", out _), "Empty prerelease identifier must be rejected");
        AssertTrue(!SemVerVersion.TryParse("1.0.0+", out _), "Empty build metadata must be rejected");
        AssertTrue(!SemVerVersion.TryParse("1.0.0-01", out _), "Leading zero in numeric prerelease must be rejected");

        AssertTrue(SemVerVersion.TryParse("v0.1.0-alpha.6+commit.123", out SemVerVersion tagged) && tagged.BuildMetadata == "commit.123",
            "Leading v and build metadata must parse cleanly");

        SemVerVersion big1 = SemVerVersion.Parse("1.0.0-alpha.99999999999999999999");
        SemVerVersion big2 = SemVerVersion.Parse("1.0.0-alpha.100000000000000000000");
        AssertTrue(big1 < big2, "Large numeric prerelease identifiers must compare numerically without overflow");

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

    private static byte[] EmitManagedTestAssemblyBytes(string assemblyName, string asmVersion)
    {
        AssemblyName name = new(assemblyName) { Version = Version.Parse(asmVersion) };
        PersistedAssemblyBuilder ab = new(name, typeof(object).Assembly);
        ModuleBuilder mb = ab.DefineDynamicModule(assemblyName + ".dll");
        TypeBuilder tb = mb.DefineType("TestMarker", TypeAttributes.Public);
        tb.CreateType();
        using MemoryStream ms = new();
        ab.Save(ms);
        return ms.ToArray();
    }

    private static (string ZipPath, ReleaseManifest Manifest, byte[] ModDllBytes) BuildDistinctManagedPackageZip(
        string zipPath,
        string semVer,
        string asmVersion,
        Dictionary<string, byte[]>? extraEntries = null)
    {
        byte[] modBytes = EmitManagedTestAssemblyBytes("SE2Together", asmVersion);
        byte[] distBytes = EmitManagedTestAssemblyBytes("SE2Together.Distribution", asmVersion);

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
            if (extraEntries is not null)
            {
                foreach (KeyValuePair<string, byte[]> kv in extraEntries)
                {
                    WriteZipBytes(zip, kv.Key, kv.Value);
                    artifacts.Add(new ArtifactHashEntry
                    {
                        RelativePath = kv.Key,
                        SizeBytes = kv.Value.LongLength,
                        Sha256 = PackageValidator.ComputeBytesSha256(kv.Value)
                    });
                }
            }
        }

        ReleaseManifest manifest = new()
        {
            Version = semVer,
            AssemblyVersion = asmVersion,
            Channel = "alpha",
            ProtocolId = ReleaseManifest.ExpectedProtocolId,
            TargetGameBuild = ReleaseManifest.ExpectedGameBuild,
            PackageFileName = Path.GetFileName(zipPath),
            DownloadUrl = new Uri(zipPath).AbsoluteUri,
            PackageSizeBytes = new FileInfo(zipPath).Length,
            PackageSha256 = PackageValidator.ComputeFileSha256(zipPath),
            InstalledArtifacts = artifacts
        };
        return (zipPath, manifest, modBytes);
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

            (_, ReleaseManifest manifest, _) = BuildDistinctManagedPackageZip(zipPath, "0.1.0-alpha.6", "0.1.0.6");
            string configPath = Path.Combine(TogetherInstaller.GetPluginDirectory(game2), "together_config.json");
            Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
            File.WriteAllText(configPath, "{\"MaxPlayers\":3}");

            InstallOperationResult inst = TogetherInstaller.InstallOrUpdateFromZip(
                zipPath, game2, launcher, manifest, createShortcuts: false);
            AssertTrue(inst.Success, $"Install failed: {inst.Message}");

            // Tamper LauncherDir in together_install.json to point to SE2Coop4P + OwnedLauncherFiles=["sentinel.dll"]
            string recordPath = Path.Combine(TogetherInstaller.GetPluginDirectory(game2), TogetherInstaller.InstallRecordFileName);
            LocalInstallRecord tampered = TogetherInstaller.TryLoadInstallRecord(game2)!;
            tampered.LauncherDir = legacyDir;
            tampered.OwnedLauncherFiles = new List<string> { "sentinel.dll" };
            File.WriteAllText(recordPath, JsonSerializer.Serialize(tampered, ReleaseManifest.JsonOptions));

            InstallOperationResult rejectedTamperedDir = TogetherInstaller.Uninstall(game2, launcher, removeShortcuts: false);
            AssertTrue(!rejectedTamperedDir.Success, "Tampered LauncherDir in record must abort uninstall before any deletion");
            AssertTrue(File.Exists(legacySentinel), "Legacy sentinel must remain untouched when LauncherDir is tampered");
            AssertTrue(File.Exists(Path.Combine(TogetherInstaller.GetPluginDirectory(game2), "SE2Together.dll")),
                "Own DLL must remain untouched when uninstall aborts");

            // Restore valid LauncherDir, inject traversal in OwnedPluginFiles -> must abort
            tampered.LauncherDir = launcher;
            tampered.OwnedLauncherFiles.Clear();
            tampered.OwnedPluginFiles.Add(@"..\SE2Coop4P\sentinel.dll");
            File.WriteAllText(recordPath, JsonSerializer.Serialize(tampered, ReleaseManifest.JsonOptions));
            InstallOperationResult rejectedTraversal = TogetherInstaller.Uninstall(game2, launcher, removeShortcuts: false);
            AssertTrue(!rejectedTraversal.Success, "Traversal entry in OwnedPluginFiles must abort uninstall");
            AssertTrue(File.Exists(legacySentinel), "Legacy sentinel must remain untouched");

            // Restore valid record -> normal uninstall removes own files, preserves config, foreign file, and SE2Coop4P
            tampered.OwnedPluginFiles.RemoveAt(tampered.OwnedPluginFiles.Count - 1);
            File.WriteAllText(recordPath, JsonSerializer.Serialize(tampered, ReleaseManifest.JsonOptions));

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

    private static void TestTransactionRollbackAndTempCleanup()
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

            (_, ReleaseManifest m1, byte[] v1Bytes) = BuildDistinctManagedPackageZip(
                zipV1, "0.1.0-alpha.4", "0.1.0.4",
                new Dictionary<string, byte[]> { ["SE2Together/obsolete.txt"] = System.Text.Encoding.UTF8.GetBytes("old-extra") });

            (_, ReleaseManifest m2, byte[] v2Bytes) = BuildDistinctManagedPackageZip(
                zipV2, "0.1.0-alpha.6", "0.1.0.6");

            string v1Hash = PackageValidator.ComputeBytesSha256(v1Bytes);
            string v2Hash = PackageValidator.ComputeBytesSha256(v2Bytes);
            AssertTrue(v1Hash != v2Hash, "v1 and v2 managed DLLs must have distinct hashes");

            string pluginDir = TogetherInstaller.GetPluginDirectory(game2);
            string dllPath = Path.Combine(pluginDir, "SE2Together.dll");
            string extraPath = Path.Combine(pluginDir, "obsolete.txt");

            // 1) Failed fresh install (abort after record write) -> must leave NO DLL and NO record!
            InstallOperationResult freshFail = TogetherInstaller.InstallOrUpdateFromZip(
                zipV1, game2, launcher, m1, createShortcuts: false,
                onAfterRecordWriteTestHook: () => throw new IOException("Simulated post-record failure on fresh install"));
            AssertTrue(!freshFail.Success, "Fresh install failure must fail");
            AssertTrue(!File.Exists(dllPath), "Failed fresh install must remove newly created DLL");
            AssertTrue(TogetherInstaller.TryLoadInstallRecord(game2) is null, "Failed fresh install must remove newly created record");

            // 2) Successful v1 install
            InstallOperationResult r1 = TogetherInstaller.InstallOrUpdateFromZip(zipV1, game2, launcher, m1, createShortcuts: false);
            AssertTrue(r1.Success, $"Initial v1 install failed: {r1.Message}");
            AssertTrue(PackageValidator.ComputeFileSha256(dllPath) == v1Hash, "Installed v1 hash mismatch");

            // 3) Failure AFTER obsolete removal AND AFTER together_install.json write -> verify v2 was written, then rolled back!
            bool sawV2BeforeRollback = false;
            bool sawRecordV2BeforeRollback = false;
            bool sawObsoleteDeletedBeforeRollback = false;

            InstallOperationResult postRecordFail = TogetherInstaller.InstallOrUpdateFromZip(
                zipV2, game2, launcher, m2, createShortcuts: false,
                onAfterRecordWriteTestHook: () =>
                {
                    sawV2BeforeRollback = PackageValidator.ComputeFileSha256(dllPath) == v2Hash;
                    sawRecordV2BeforeRollback = TogetherInstaller.TryLoadInstallRecord(game2)?.InstalledVersion == "0.1.0-alpha.6";
                    sawObsoleteDeletedBeforeRollback = !File.Exists(extraPath);
                    throw new IOException("Simulated failure after record write");
                });

            AssertTrue(!postRecordFail.Success, "Post-record failure must fail");
            AssertTrue(sawV2BeforeRollback && sawRecordV2BeforeRollback && sawObsoleteDeletedBeforeRollback,
                "Test must prove v2 DLL, v2 record, and obsolete deletion occurred BEFORE rollback");
            AssertTrue(PackageValidator.ComputeFileSha256(dllPath) == v1Hash, "DLL hash must roll back to v1");
            AssertTrue(TogetherInstaller.TryLoadInstallRecord(game2)?.InstalledVersion == "0.1.0-alpha.4", "Record must roll back to alpha.4");
            AssertTrue(File.Exists(extraPath), "obsolete.txt must be restored after rollback");

            // 4) Read-shared lock blocking File.Move replacement -> must fail cleanly AND leave ZERO .tmp files!
            using (FileStream readLock = new(dllPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                InstallOperationResult lockedFail = TogetherInstaller.InstallOrUpdateFromZip(zipV2, game2, launcher, m2, createShortcuts: false);
                AssertTrue(!lockedFail.Success, "Read-shared lock preventing overwrite must fail");
            }
            AssertTrue(PackageValidator.ComputeFileSha256(dllPath) == v1Hash, "Locked failure must preserve v1 DLL");
            AssertTrue(Directory.GetFiles(pluginDir, "*.tmp").Length == 0, "Failed File.Move must not leave orphaned .tmp files");

            // 5) Failed rollback retains backup directory
            InstallOperationResult failedRb = TogetherInstaller.InstallOrUpdateFromZip(
                zipV2, game2, launcher, m2, createShortcuts: false,
                onAfterRecordWriteTestHook: () => throw new IOException("Trigger rollback"),
                onRollbackTargetTestHook: _ => throw new IOException("Simulated rollback failure"));
            AssertTrue(!failedRb.Success && !string.IsNullOrEmpty(failedRb.RetainedBackupPath) && Directory.Exists(failedRb.RetainedBackupPath),
                "Failed rollback must retain backup directory");
            if (!string.IsNullOrEmpty(failedRb.RetainedBackupPath) && Directory.Exists(failedRb.RetainedBackupPath))
            {
                Directory.Delete(failedRb.RetainedBackupPath, recursive: true);
            }
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static void TestPackageValidatorNegatives()
    {
        string root = Path.Combine(Path.GetTempPath(), "SE2Together_ValNeg_" + Guid.NewGuid().ToString("N"));
        string travZip = Path.Combine(root, "trav.zip");
        string normalZip = Path.Combine(root, "norm.zip");
        try
        {
            Directory.CreateDirectory(root);

            // 1) Traversal ZIP with matching outer size & SHA256 + valid managed DLLs -> MUST fail specifically on path traversal!
            (_, ReleaseManifest travManifest, _) = BuildDistinctManagedPackageZip(
                travZip, "0.1.0-alpha.6", "0.1.0.6",
                new Dictionary<string, byte[]> { ["../evil.txt"] = System.Text.Encoding.UTF8.GetBytes("bad") });
            PackageValidationResult travRes = PackageValidator.ValidateZipFile(travZip, travManifest);
            AssertTrue(!travRes.IsValid && (travRes.Error?.Contains("Ungültiger Archivpfad", StringComparison.Ordinal) ?? false),
                $"Expected exact path traversal error, got: {travRes.Error}");

            // 2) Valid ZIP tested against wrong AssemblyVersion, wrong ProtocolId, wrong TargetGameBuild, and wrong artifact hash
            (_, ReleaseManifest baseManifest, _) = BuildDistinctManagedPackageZip(normalZip, "0.1.0-alpha.6", "0.1.0.6");

            ReleaseManifest wrongAsmVer = CloneManifest(baseManifest);
            wrongAsmVer.AssemblyVersion = "9.9.9.9";
            AssertTrue(!PackageValidator.ValidateZipFile(normalZip, wrongAsmVer).IsValid, "Wrong AssemblyVersion must be rejected");

            ReleaseManifest wrongProto = CloneManifest(baseManifest);
            wrongProto.ProtocolId = "WRONG_PROTO";
            AssertTrue(!PackageValidator.ValidateZipFile(normalZip, wrongProto).IsValid, "Wrong ProtocolId must be rejected");

            AssertTrue(!PackageValidator.ValidateZipFile(normalZip, baseManifest, installedGameBuild: "4.0.0.3169").IsValid,
                "Old unapproved build 4.0.0.3169 must be rejected against 4.1.1.84 manifest");

            // Also verify that an alpha.7 manifest targeting 4.0.0.3169 is rejected against installed 4.1.1.84
            ReleaseManifest oldTargetManifest = CloneManifest(baseManifest);
            oldTargetManifest.TargetGameBuild = "4.0.0.3169";
            AssertTrue(!PackageValidator.ValidateZipFile(normalZip, oldTargetManifest, installedGameBuild: "4.1.1.84").IsValid,
                "Package targeting 4.0.0.3169 must be rejected on installed 4.1.1.84");

            ReleaseManifest wrongArtHash = CloneManifest(baseManifest);
            wrongArtHash.InstalledArtifacts[0].Sha256 = new string('F', 64);
            AssertTrue(!PackageValidator.ValidateZipFile(normalZip, wrongArtHash).IsValid,
                "Wrong individual artifact hash with matching overall ZIP hash must be rejected");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static ReleaseManifest CloneManifest(ReleaseManifest src) =>
        JsonSerializer.Deserialize<ReleaseManifest>(JsonSerializer.Serialize(src, ReleaseManifest.JsonOptions), ReleaseManifest.JsonOptions)!;

    private static void TestUpdaterAndStallTimeout()
    {
        string root = Path.Combine(Path.GetTempPath(), "SE2Together_UpdTest_" + Guid.NewGuid().ToString("N"));
        string zipV6 = Path.Combine(root, "v6.zip");
        string manifestPath = Path.Combine(root, "manifest.json");
        try
        {
            Directory.CreateDirectory(root);

            UpdateCheckResult notCfg = TogetherUpdater.CheckForUpdatesAsync(null, "0.1.0-alpha.5", UpdateChannel.Alpha).GetAwaiter().GetResult();
            AssertTrue(notCfg.Status == UpdateCheckStatus.NotConfigured, "Empty URL must return NotConfigured");

            using HttpClient failClient = new(new FailingHttpHandler());
            UpdateCheckResult netErr = TogetherUpdater.CheckForUpdatesAsync("https://invalid.example.test/m.json", "0.1.0-alpha.5", UpdateChannel.Alpha, CancellationToken.None, failClient).GetAwaiter().GetResult();
            AssertTrue(netErr.Status == UpdateCheckStatus.NetworkError, "Network error must not return UpToDate");

            (_, ReleaseManifest m6, _) = BuildDistinctManagedPackageZip(zipV6, "0.1.0-alpha.6", "0.1.0.6");
            File.WriteAllText(manifestPath, JsonSerializer.Serialize(m6, ReleaseManifest.JsonOptions));

            UpdateCheckResult avail = TogetherUpdater.CheckForUpdatesAsync(manifestPath, "0.1.0-alpha.5", UpdateChannel.Alpha).GetAwaiter().GetResult();
            AssertTrue(avail.Status == UpdateCheckStatus.UpdateAvailable, $"Expected UpdateAvailable, got {avail.Status}");

            using HttpClient stallClient = new(new StallingBodyHttpHandler());
            ReleaseManifest httpManifest = CloneManifest(m6);
            httpManifest.DownloadUrl = "https://stall.example.test/v6.zip";

            UpdateDownloadResult stalled = TogetherUpdater.DownloadAndVerifyPackageAsync(
                httpManifest, CancellationToken.None, stallClient, inactivityTimeoutOverride: TimeSpan.FromMilliseconds(200)).GetAwaiter().GetResult();
            AssertTrue(!stalled.Success, "Stalled body download must abort via inactivity timeout");
            AssertTrue(stalled.StagedZipPath is null, "Stalled download must not leave staged path");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static (bool Exists, long Length, string? Sha256) SnapshotShortcut(string path)
    {
        if (!File.Exists(path)) return (false, 0, null);
        return (true, new FileInfo(path).Length, PackageValidator.ComputeFileSha256(path));
    }

    private static void TestExternalUpdateHelper()
    {
        string desktopLink = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), TogetherInstaller.ShortcutName);
        string startMenuLink = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs", "Space Engineers 2 Together", TogetherInstaller.ShortcutName);
        var desktopBefore = SnapshotShortcut(desktopLink);
        var startMenuBefore = SnapshotShortcut(startMenuLink);

        string root = Path.Combine(Path.GetTempPath(), "SE2Together_HelperTest_" + Guid.NewGuid().ToString("N"));
        string game2 = Path.Combine(root, "Game2");
        string launcher = Path.Combine(root, "Launcher");
        string zipPath = Path.Combine(root, "v7.zip");
        string manifestPath = Path.Combine(root, "m.json");
        string logPath = Path.Combine(root, "updater.log");
        try
        {
            Directory.CreateDirectory(game2);
            Directory.CreateDirectory(launcher);
            File.WriteAllText(Path.Combine(game2, "SpaceEngineers2.exe"), "exe");
            File.WriteAllText(Path.Combine(game2, "VRage.Library.dll"), "dll");

            (_, ReleaseManifest m7, _) = BuildDistinctManagedPackageZip(
                zipPath, "0.1.0-alpha.7", "0.1.0.7",
                new Dictionary<string, byte[]> { ["Launcher/SE2Together.Launcher.exe"] = System.Text.Encoding.UTF8.GetBytes("not-a-pe-exe") });
            File.WriteAllText(manifestPath, JsonSerializer.Serialize(m7, ReleaseManifest.JsonOptions));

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
                    logPathOverride: logPath,
                    createShortcuts: false);
                AssertTrue(rcTimeout == 3, $"Expected exit code 3 on WaitForExit timeout, got {rcTimeout}");
            }
            finally
            {
                if (!sleeper.HasExited) sleeper.Kill();
            }

            int rcBadManifest = ExternalUpdateHelper.RunApplyUpdateWorker(
                new[] { "--apply-update", "0", zipPath, game2, launcher, Path.Combine(root, "missing.json"), "none" },
                waitTimeoutMs: 500,
                logPathOverride: logPath,
                createShortcuts: false);
            AssertTrue(rcBadManifest == 5, $"Expected exit code 5 on missing manifest, got {rcBadManifest}");

            // Non-executable launcher restart target must return exit code 6 and log RESTART FAILED (launcher)
            int rcLauncherRestartFail = ExternalUpdateHelper.RunApplyUpdateWorker(
                new[] { "--apply-update", "0", zipPath, game2, launcher, manifestPath, "launcher" },
                waitTimeoutMs: 500,
                logPathOverride: logPath,
                createShortcuts: false);
            AssertTrue(rcLauncherRestartFail == 6, $"Expected exit code 6 on failed launcher restart, got {rcLauncherRestartFail}");
            string logText = File.ReadAllText(logPath);
            AssertTrue(logText.Contains("RESTART FAILED (launcher)"), "Updater log must record failed launcher restart");

            var desktopAfter = SnapshotShortcut(desktopLink);
            var startMenuAfter = SnapshotShortcut(startMenuLink);
            AssertTrue(desktopBefore == desktopAfter, "TestExternalUpdateHelper must not modify user Desktop shortcut");
            AssertTrue(startMenuBefore == startMenuAfter, "TestExternalUpdateHelper must not modify user Start Menu shortcut");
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

    private static void TestMainMenuCoordinatorAndRetries()
    {
        string root = Path.Combine(Path.GetTempPath(), "SE2Together_MenuTest_" + Guid.NewGuid().ToString("N"));
        string game2 = Path.Combine(root, "Game2");
        string pluginDir = TogetherInstaller.GetPluginDirectory(game2);
        string stagedTempZip = Path.Combine(root, "downloaded.zip");
        try
        {
            Directory.CreateDirectory(pluginDir);

            string resolved = MainMenuUpdateCoordinator.ResolveGame2Directory(pluginDir);
            AssertTrue(string.Equals(resolved, Path.GetFullPath(game2), StringComparison.OrdinalIgnoreCase),
                $"Expected Game2 '{game2}', got '{resolved}'");

            LocalInstallRecord rec = new()
            {
                ProductId = ReleaseManifest.ExpectedProductId,
                InstalledVersion = "0.1.0-alpha.6",
                UpdateManifestUrl = "https://example.test/together-manifest.json"
            };
            File.WriteAllText(Path.Combine(pluginDir, TogetherInstaller.InstallRecordFileName),
                JsonSerializer.Serialize(rec, ReleaseManifest.JsonOptions));

            TogetherConfig emptyCfg = new();
            string? resolvedUrl = MainMenuUpdateCoordinator.ResolveManifestUrl(emptyCfg, pluginDir);
            AssertTrue(resolvedUrl == "https://example.test/together-manifest.json", $"Expected URL from install record, got '{resolvedUrl}'");

            MainMenuUpdateCoordinator coord = new();
            UpdateCheckResult? menu1Received = null;
            long gen1 = coord.RegisterOpenMenu(r => menu1Received = r);
            UpdateCheckResult check1 = new(UpdateCheckStatus.NotConfigured, "Updatequelle noch nicht eingerichtet", "0.1.0-alpha.6", UpdateChannel.Alpha, null);
            coord.PublishCheckResult(check1);
            AssertTrue(menu1Received == check1, "Open menu must receive delayed background check result");

            // Retry behavior:
            // 1) Download failure -> ButtonShouldBeEnabled must be true so user can retry in the SAME menu!
            ReleaseManifest dummyManifest = new() { Version = "0.1.0-alpha.7", AssemblyVersion = "0.1.0.7" };
            AssertTrue(coord.TryBeginUpdateAttempt(gen1), "Attempt 1 must start");
            MainMenuAttemptResult failDl = MainMenuUpdateOverlay.ExecuteOrderedUpdateAndRestartCoreAsync(
                gen1, dummyManifest, () => false, pluginDir,
                () => Task.FromResult(new UpdateDownloadResult(false, "Download fehlgeschlagen", null, null)),
                (_, _, _, _, _, _) => false,
                () => { },
                coord).GetAwaiter().GetResult();
            AssertTrue(!failDl.ShutdownInitiated && failDl.ButtonShouldBeEnabled, "Download failure must re-enable update button");

            // 2) Helper spawn failure -> must clean up staged ZIP AND re-enable button!
            File.WriteAllText(stagedTempZip, "temp-zip");
            File.WriteAllText(Path.Combine(root, "fakeLauncher.exe"), "exe");
            rec.LauncherExePath = Path.Combine(root, "fakeLauncher.exe");
            File.WriteAllText(Path.Combine(pluginDir, TogetherInstaller.InstallRecordFileName),
                JsonSerializer.Serialize(rec, ReleaseManifest.JsonOptions));

            AssertTrue(coord.TryBeginUpdateAttempt(gen1), "Attempt 2 after download failure must be allowed");
            MainMenuAttemptResult failSpawn = MainMenuUpdateOverlay.ExecuteOrderedUpdateAndRestartCoreAsync(
                gen1, dummyManifest, () => false, pluginDir,
                () => Task.FromResult(new UpdateDownloadResult(true, "OK", stagedTempZip, dummyManifest)),
                (_, _, _, _, _, _) => false,
                () => { },
                coord).GetAwaiter().GetResult();
            AssertTrue(!failSpawn.ShutdownInitiated && failSpawn.ButtonShouldBeEnabled, "Helper spawn failure must re-enable update button");
            AssertTrue(!File.Exists(stagedTempZip), "Failed helper spawn must delete orphaned downloaded ZIP");

            // 3) Successful spawn -> ShutdownInitiated=true, ButtonShouldBeEnabled=false, no second attempt allowed
            File.WriteAllText(stagedTempZip, "temp-zip");
            AssertTrue(coord.TryBeginUpdateAttempt(gen1), "Attempt 3 must be allowed");
            MainMenuAttemptResult successAttempt = MainMenuUpdateOverlay.ExecuteOrderedUpdateAndRestartCoreAsync(
                gen1, dummyManifest, () => false, pluginDir,
                () => Task.FromResult(new UpdateDownloadResult(true, "OK", stagedTempZip, dummyManifest)),
                (_, _, _, _, _, _) => true,
                () => { },
                coord).GetAwaiter().GetResult();
            AssertTrue(successAttempt.ShutdownInitiated && !successAttempt.ButtonShouldBeEnabled, "Successful handoff must lock button during shutdown");
            AssertTrue(!coord.TryBeginUpdateAttempt(gen1), "Second attempt during shutdown must be blocked");

            coord.InvalidateOpenMenu(gen1);
            AssertTrue(!coord.IsMenuGenerationCurrent(gen1), "Invalidated menu1 generation must be false");
            coord.Dispose();
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static void TestMainMenuGridPlacement()
    {
        Grid rootGrid = new()
        {
            ColumnDefinitions = ColumnDefinitions.Parse("*,1920,*"),
            RowDefinitions = RowDefinitions.Parse("*")
        };
        Border centerMenuStub = new();
        Grid.SetColumn(centerMenuStub, 1);
        rootGrid.Children.Add(centerMenuStub);

        Border badge = new() { Name = MainMenuUpdateOverlay.BadgeName, Width = 240, Height = 64 };
        MainMenuUpdateOverlay.PlaceBadgeInRootPanel(rootGrid, badge);

        AssertTrue(Grid.GetColumn(badge) == 0, "Badge must start at column 0");
        AssertTrue(Grid.GetColumnSpan(badge) == 3, "Badge must span all 3 columns (*, 1920, *)");

        rootGrid.Measure(new Size(1920, 1080));
        rootGrid.Arrange(new Rect(0, 0, 1920, 1080));
        AssertTrue(badge.Bounds.Width > 0 && badge.Bounds.Height > 0, $"Badge must have non-zero bounds at 1920px, got {badge.Bounds}");

        rootGrid.Measure(new Size(2560, 1440));
        rootGrid.Arrange(new Rect(0, 0, 2560, 1440));
        AssertTrue(badge.Bounds.Width > 0 && badge.Bounds.Right <= 2560, $"Badge must arrange cleanly at 2560px, got {badge.Bounds}");
    }

    private static int GetFreeTcpPort()
    {
        using TcpListener l = new(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    private static void TestFeedWiringAndRealHttpRedirect()
    {
        string root = Path.Combine(Path.GetTempPath(), "SE2Together_HttpFeedTest_" + Guid.NewGuid().ToString("N"));
        string game2 = Path.Combine(root, "Game2");
        string launcher = Path.Combine(root, "Launcher");
        string zipV8 = Path.Combine(root, "v8.zip");
        string zipV9 = Path.Combine(root, "v9.zip");
        try
        {
            Directory.CreateDirectory(game2);
            Directory.CreateDirectory(launcher);
            File.WriteAllText(Path.Combine(game2, "SpaceEngineers2.exe"), "exe");
            File.WriteAllText(Path.Combine(game2, "VRage.Library.dll"), "dll");

            int port = GetFreeTcpPort();
            string baseUrl = $"http://127.0.0.1:{port}/";
            string feedUrl = baseUrl + "updates/alpha.json";
            string redirectDownloadUrl = baseUrl + "releases/download/v0.1.0-alpha.9/SE2Together-0.1.0-alpha.9-stage.zip";
            string cdnPath = "/cdn/SE2Together-0.1.0-alpha.9-stage.zip";

            (_, ReleaseManifest m8, _) = BuildDistinctManagedPackageZip(zipV8, "0.1.0-alpha.8", "0.1.0.8");
            m8.FeedUrl = feedUrl;

            (_, ReleaseManifest m9, byte[] v9DllBytes) = BuildDistinctManagedPackageZip(zipV9, "0.1.0-alpha.9", "0.1.0.9");
            m9.FeedUrl = feedUrl;
            m9.DownloadUrl = redirectDownloadUrl;
            byte[] zipV9Bytes = File.ReadAllBytes(zipV9);
            string feedJson = JsonSerializer.Serialize(m9, ReleaseManifest.JsonOptions);

            // 1) Fresh install sets LocalInstallRecord.UpdateManifestUrl
            string pluginDir = TogetherInstaller.GetPluginDirectory(game2);
            Directory.CreateDirectory(pluginDir);
            string configPath = Path.Combine(pluginDir, "together_config.json");
            File.WriteAllText(configPath, "{\"MaxPlayers\":3,\"AutoCheckUpdates\":true,\"UpdateRepository\":\"\"}");

            InstallOperationResult instV8 = TogetherInstaller.InstallOrUpdateFromZip(
                zipV8, game2, launcher, m8, updateManifestUrl: feedUrl, createShortcuts: false);
            AssertTrue(instV8.Success, $"Initial v8 install failed: {instV8.Message}");

            TogetherConfig cfg = TogetherConfig.LoadOrCreate(pluginDir);
            (string? resolvedFeed, bool autoEnabled) = MainMenuUpdateCoordinator.ResolveUpdateSource(cfg, pluginDir);
            AssertTrue(resolvedFeed == feedUrl, $"Expected resolved feed '{feedUrl}', got '{resolvedFeed}'");
            AssertTrue(autoEnabled, "AutoCheckUpdates=true must remain enabled when feed comes from install record");

            // User disabling AutoCheckUpdates must be respected while preserving feed URL
            cfg.AutoCheckUpdates = false;
            (string? resolvedWhenOff, bool autoOff) = MainMenuUpdateCoordinator.ResolveUpdateSource(cfg, pluginDir);
            AssertTrue(resolvedWhenOff == feedUrl && !autoOff, "AutoCheckUpdates=false must be respected");

            // 2) Start real local HttpListener with no-cache check, 302 redirect, and 404
            bool sawNoCacheHeader = false;
            bool sawRedirectHit = false;
            bool sawCdnHit = false;

            using HttpListener listener = new();
            listener.Prefixes.Add(baseUrl);
            listener.Start();

            using CancellationTokenSource serverCts = new();
            Task serverTask = Task.Run(async () =>
            {
                while (!serverCts.Token.IsCancellationRequested)
                {
                    HttpListenerContext ctx;
                    try
                    {
                        ctx = await listener.GetContextAsync().ConfigureAwait(false);
                    }
                    catch
                    {
                        break;
                    }

                    string path = ctx.Request.Url?.AbsolutePath ?? "/";
                    if (path == "/updates/alpha.json")
                    {
                        string? cc = ctx.Request.Headers["Cache-Control"];
                        if (!string.IsNullOrEmpty(cc) && cc.Contains("no-cache", StringComparison.OrdinalIgnoreCase))
                        {
                            sawNoCacheHeader = true;
                        }
                        byte[] buf = System.Text.Encoding.UTF8.GetBytes(feedJson);
                        ctx.Response.StatusCode = 200;
                        ctx.Response.ContentType = "application/json";
                        ctx.Response.ContentLength64 = buf.Length;
                        await ctx.Response.OutputStream.WriteAsync(buf).ConfigureAwait(false);
                    }
                    else if (path == "/releases/download/v0.1.0-alpha.9/SE2Together-0.1.0-alpha.9-stage.zip")
                    {
                        sawRedirectHit = true;
                        ctx.Response.StatusCode = 302;
                        ctx.Response.RedirectLocation = baseUrl.TrimEnd('/') + cdnPath;
                    }
                    else if (path == cdnPath)
                    {
                        sawCdnHit = true;
                        ctx.Response.StatusCode = 200;
                        ctx.Response.ContentType = "application/zip";
                        ctx.Response.ContentLength64 = zipV9Bytes.Length;
                        await ctx.Response.OutputStream.WriteAsync(zipV9Bytes).ConfigureAwait(false);
                    }
                    else
                    {
                        ctx.Response.StatusCode = 404;
                    }
                    ctx.Response.Close();
                }
            }, serverCts.Token);

            try
            {
                // 404 must report NetworkError, NOT UpToDate
                UpdateCheckResult notFoundRes = TogetherUpdater.CheckForUpdatesAsync(
                    baseUrl + "updates/missing.json", "0.1.0-alpha.8", UpdateChannel.Alpha).GetAwaiter().GetResult();
                AssertTrue(notFoundRes.Status == UpdateCheckStatus.NetworkError, $"404 must return NetworkError, got {notFoundRes.Status}");

                // Live alpha.json check
                UpdateCheckResult avail = TogetherUpdater.CheckForUpdatesAsync(
                    resolvedFeed, "0.1.0-alpha.8", UpdateChannel.Alpha).GetAwaiter().GetResult();
                AssertTrue(avail.Status == UpdateCheckStatus.UpdateAvailable && avail.AvailableManifest?.Version == "0.1.0-alpha.9",
                    $"Expected UpdateAvailable alpha.9, got {avail.Status}");
                AssertTrue(sawNoCacheHeader, "Manifest request must send Cache-Control: no-cache");

                // Download following 302 redirect + install alpha.9
                UpdateDownloadResult dl = TogetherUpdater.DownloadAndVerifyPackageAsync(
                    avail.AvailableManifest!, installedGameBuild: ReleaseManifest.ExpectedGameBuild).GetAwaiter().GetResult();
                AssertTrue(dl.Success && dl.StagedZipPath is not null, $"HTTP redirect download failed: {dl.Message}");
                AssertTrue(sawRedirectHit && sawCdnHit, "Download must follow 302 redirect to CDN endpoint");

                InstallOperationResult upg = TogetherInstaller.InstallOrUpdateFromZip(
                    dl.StagedZipPath!, game2, launcher, avail.AvailableManifest!, createShortcuts: false);
                AssertTrue(upg.Success, $"Upgrade v8->v9 failed: {upg.Message}");
                if (File.Exists(dl.StagedZipPath!)) File.Delete(dl.StagedZipPath!);

                // Config & feed URL preserved
                TogetherConfig cfgAfter = TogetherConfig.LoadOrCreate(pluginDir);
                AssertTrue(cfgAfter.MaxPlayers == 3, "together_config.json MaxPlayers must be preserved after update");
                AssertTrue(TogetherInstaller.TryLoadInstallRecord(game2)?.UpdateManifestUrl == feedUrl, "Feed URL must be preserved after update");

                // Older setup/package (alpha.8) must NOT silently downgrade installed alpha.9
                InstallOperationResult downgradeBlocked = TogetherInstaller.InstallOrUpdateFromZip(
                    zipV8, game2, launcher, m8, createShortcuts: false, allowDowngrade: false);
                AssertTrue(!downgradeBlocked.Success, "Downgrade from alpha.9 to alpha.8 must be blocked by default");
                AssertTrue(TogetherInstaller.TryLoadInstallRecord(game2)?.InstalledVersion == "0.1.0-alpha.9",
                    "Installed version must remain alpha.9 after blocked downgrade");
            }
            finally
            {
                serverCts.Cancel();
                listener.Stop();
                try { serverTask.Wait(1000); } catch { }
            }
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static void TestLauncherAndMainMenuAutoCheckCounter()
    {
        string root = Path.Combine(Path.GetTempPath(), "SE2Together_AutoCheckTest_" + Guid.NewGuid().ToString("N"));
        string game2 = Path.Combine(root, "Game2");
        string pluginDir = TogetherInstaller.GetPluginDirectory(game2);
        try
        {
            Directory.CreateDirectory(pluginDir);

            // Persist together_install.json with FeedUrl AND together_config.json with AutoCheckUpdates=false
            string installFeed = "https://feed.example.test/updates/alpha.json";
            File.WriteAllText(
                Path.Combine(pluginDir, TogetherInstaller.InstallRecordFileName),
                JsonSerializer.Serialize(new LocalInstallRecord
                {
                    ProductId = ReleaseManifest.ExpectedProductId,
                    InstalledVersion = "0.1.0-alpha.10",
                    UpdateManifestUrl = installFeed
                }, ReleaseManifest.JsonOptions));

            string configPath = Path.Combine(pluginDir, TogetherProductInfo.ConfigFileName);
            File.WriteAllText(configPath, "{\"MaxPlayers\":4,\"AutoCheckUpdates\":false,\"UpdateRepository\":\"\"}");

            CountingHttpHandler counter = new();
            using HttpClient countingClient = new(counter);

            // 1) Automatic Launcher startup check with AutoCheckUpdates=false -> 0 HTTP requests!
            UpdateCheckResult autoRes = UpdateSourceResolver.ExecuteConfiguredCheckAsync(
                game2, "0.1.0-alpha.10", UpdateChannel.Alpha, isManual: false, CancellationToken.None, countingClient)
                .GetAwaiter().GetResult();
            AssertTrue(counter.RequestCount == 0, $"AutoCheckUpdates=false must make 0 HTTP requests on startup, got {counter.RequestCount}");
            AssertTrue(autoRes.Message.Contains("deaktiviert", StringComparison.OrdinalIgnoreCase), "Expected disabled auto-check message");

            // 2) Manual check button -> 1 HTTP request to the exact effective feed URL!
            _ = UpdateSourceResolver.ExecuteConfiguredCheckAsync(
                game2, "0.1.0-alpha.10", UpdateChannel.Alpha, isManual: true, CancellationToken.None, countingClient)
                .GetAwaiter().GetResult();
            AssertTrue(counter.RequestCount == 1, $"Manual check must make 1 HTTP request, got {counter.RequestCount}");
            AssertTrue(counter.LastUri?.ToString() == installFeed, $"Expected request to '{installFeed}', got '{counter.LastUri}'");

            // 3) Both Launcher (UpdateSourceResolver.Resolve) and MainMenu (MainMenuUpdateCoordinator.ResolveUpdateSource)
            //    must select the same URL when UpdateRepository is empty vs set.
            TogetherConfig cfgEmpty = TogetherConfig.LoadOrCreate(pluginDir);
            AssertTrue(!cfgEmpty.AutoCheckUpdates, "Existing AutoCheckUpdates=false must be preserved on LoadOrCreate");
            AssertTrue(UpdateSourceResolver.Resolve(game2).FeedUrl == installFeed, "Launcher must use install feed");
            AssertTrue(MainMenuUpdateCoordinator.ResolveUpdateSource(cfgEmpty, pluginDir).ManifestUrl == installFeed, "MainMenu must use install feed");

            string customFeed = "https://custom.example.test/updates/alpha.json";
            File.WriteAllText(configPath, $"{{\"MaxPlayers\":4,\"AutoCheckUpdates\":false,\"UpdateRepository\":\"{customFeed}\"}}");
            TogetherConfig cfgCustom = TogetherConfig.LoadOrCreate(pluginDir);
            AssertTrue(UpdateSourceResolver.Resolve(game2).FeedUrl == customFeed, "Launcher must prefer custom UpdateRepository");
            AssertTrue(MainMenuUpdateCoordinator.ResolveUpdateSource(cfgCustom, pluginDir).ManifestUrl == customFeed, "MainMenu must prefer custom UpdateRepository");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private sealed class CountingHttpHandler : HttpMessageHandler
    {
        public int RequestCount { get; private set; }
        public Uri? LastUri { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            LastUri = request.RequestUri;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }

    private static void TestHostLobbyAndStaleSession()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "SE2Together_LobbyTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            TogetherConfig cfg = new() { DefaultLobbyVisibility = "FriendsOnly", MaxPlayers = 4 };
            using TogetherLogger logger = new(tempDir);
            using NativeSessionBridge bridge = new(cfg, logger);

            Entity hostA = (Entity)RuntimeHelpers.GetUninitializedObject(typeof(Entity));
            Entity hostB = (Entity)RuntimeHelpers.GetUninitializedObject(typeof(Entity));

            // 1) Real lobby with delayed JoinCode
            long genA = bridge.BeginManagedSessionForTest(hostA, SessionRole.Host);
            IHostedGameSession proxyA = DispatchProxy.Create<IHostedGameSession, ConfigurableHostedSessionProxy>();
            var recA = (ConfigurableHostedSessionProxy)(object)proxyA;
            recA.IsLobby = true;
            recA.JoinCode = null;

            bridge.OnHostedSessionReady(genA, hostA, proxyA);
            AssertTrue(bridge.LobbySnapshot.Phase == HostLobbyPhase.WaitingForCode, "Expected WaitingForCode when JoinCode is initially null");
            AssertTrue(bridge.LobbySnapshot.JoinCodeDisplay is null, "JoinCodeDisplay must be null while waiting");

            SessionJoinCode code = SessionJoinCode.NewRandom();
            recA.JoinCode = code;
            bridge.PollJoinCodeOnceForTest();
            AssertTrue(bridge.LobbySnapshot.Phase == HostLobbyPhase.Ready, "Expected Ready once JoinCode appears");
            AssertTrue(bridge.LobbySnapshot.JoinCodeDisplay == code.ToDisplayString(), "Expected matching display code");

            // 2) Dummy / non-lobby session -> DummyOrOffline, invite disabled
            long genB = bridge.BeginManagedSessionForTest(hostB, SessionRole.Host);
            IHostedGameSession dummyProxy = DispatchProxy.Create<IHostedGameSession, ConfigurableHostedSessionProxy>();
            var dummyRec = (ConfigurableHostedSessionProxy)(object)dummyProxy;
            dummyRec.IsLobby = false;

            bridge.OnHostedSessionReady(genB, hostB, dummyProxy);
            AssertTrue(bridge.LobbySnapshot.Phase == HostLobbyPhase.DummyOrOffline, "Expected DummyOrOffline when IsLobby=false");
            AssertTrue(!bridge.TryInviteSteamFriend(out _), "Steam invite must be rejected on dummy/offline session");

            // 3) Late completion from old session A must NOT overwrite B!
            recA.JoinCode = SessionJoinCode.NewRandom();
            bridge.OnHostedSessionReady(genA, hostA, proxyA);
            AssertTrue(bridge.LobbySnapshot.SessionGeneration == genB, "Late A callback must not overwrite active session B");
            AssertTrue(bridge.LobbySnapshot.Phase == HostLobbyPhase.DummyOrOffline, "B phase must remain unchanged");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    private static void TestJoinCoordinator()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "SE2Together_JoinTest_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            using TogetherLogger logger = new(tempDir);
            using JoinCoordinator coord = new(logger);

            // 1) Invalid code
            JoinStateSnapshot badCode = coord.TryJoinByCodeCoreAsync("INVALID!", _ => Task.FromResult<GameSessionID?>(null), _ => Task.CompletedTask, TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            AssertTrue(badCode.Phase == JoinPhase.Failed, "Invalid code must fail");

            SessionJoinCode validCode = SessionJoinCode.NewRandom();
            string codeStr = validCode.ToDisplayString();
            int loadCalls = 0;

            // 2) Null sessionId -> Failed, 0 load calls
            JoinStateSnapshot notFound = coord.TryJoinByCodeCoreAsync(codeStr, _ => Task.FromResult<GameSessionID?>(null), _ => { loadCalls++; return Task.CompletedTask; }, TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            AssertTrue(notFound.Phase == JoinPhase.Failed && loadCalls == 0, "Null GameSessionID must fail without calling LoadNetworkClientAsync");

            // 3) Async exception -> Failed
            JoinStateSnapshot faulted = coord.TryJoinByCodeCoreAsync(codeStr, _ => Task.FromException<GameSessionID?>(new InvalidOperationException("Steam down")), _ => { loadCalls++; return Task.CompletedTask; }, TimeSpan.FromSeconds(2)).GetAwaiter().GetResult();
            AssertTrue(faulted.Phase == JoinPhase.Failed && loadCalls == 0, "Faulted search must fail cleanly");

            // 4) Timeout with late completion -> must NOT call LoadNetworkClientAsync!
            TaskCompletionSource<GameSessionID?> lateTcs = new();
            JoinStateSnapshot timedOut = coord.TryJoinByCodeCoreAsync(codeStr, _ => lateTcs.Task, _ => { loadCalls++; return Task.CompletedTask; }, TimeSpan.FromMilliseconds(80)).GetAwaiter().GetResult();
            AssertTrue(timedOut.Phase == JoinPhase.Failed, "Timed out search must fail");
            GameSessionID fakeId = new FakeGameSessionId();
            lateTcs.SetResult(fakeId);
            Thread.Sleep(30);
            AssertTrue(loadCalls == 0, "Late search result after timeout must NOT trigger LoadNetworkClientAsync");

            // 5) Double-click single-flight -> at most 1 LoadNetworkClientAsync call!
            TaskCompletionSource<GameSessionID?> slowValid = new();
            Task<JoinStateSnapshot> t1 = coord.TryJoinByCodeCoreAsync(codeStr, _ => slowValid.Task, _ => { Interlocked.Increment(ref loadCalls); return Task.CompletedTask; }, TimeSpan.FromSeconds(5));
            Task<JoinStateSnapshot> t2 = coord.TryJoinByCodeCoreAsync(codeStr, _ => slowValid.Task, _ => { Interlocked.Increment(ref loadCalls); return Task.CompletedTask; }, TimeSpan.FromSeconds(5));
            slowValid.SetResult(fakeId);
            Task.WhenAll(t1, t2).GetAwaiter().GetResult();
            AssertTrue(loadCalls == 1, $"Double-click must produce exactly 1 LoadNetworkClientAsync call, got {loadCalls}");
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    private static void TestInGameSessionPanelLayout()
    {
        Grid rootGrid = new()
        {
            ColumnDefinitions = ColumnDefinitions.Parse("*,1920,*"),
            RowDefinitions = RowDefinitions.Parse("*")
        };

        Border p1 = InGameMenuSessionPanel.CreateSessionPanelControl(out var h1, out var s1, out var d1, out var c1, out var copy1, out var inv1, out _);
        Border p2 = InGameMenuSessionPanel.CreateSessionPanelControl(out _, out _, out _, out _, out _, out _, out _);

        // Calling PlaceBadgeInRootPanel twice must deduplicate to 1 panel
        MainMenuUpdateOverlay.PlaceBadgeInRootPanel(rootGrid, p1, InGameMenuSessionPanel.PanelName);
        MainMenuUpdateOverlay.PlaceBadgeInRootPanel(rootGrid, p2, InGameMenuSessionPanel.PanelName);
        AssertTrue(rootGrid.Children.Count == 1, $"Expected deduplicated 1 panel, got {rootGrid.Children.Count}");

        // Measure/Arrange on *,1920px,* Grid with non-text Border stub (headless Avalonia has no IFontManagerImpl)
        Border layoutStub = new()
        {
            Name = InGameMenuSessionPanel.PanelName,
            Width = 340,
            Height = 140,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Bottom
        };
        MainMenuUpdateOverlay.PlaceBadgeInRootPanel(rootGrid, layoutStub, InGameMenuSessionPanel.PanelName);
        AssertTrue(rootGrid.Children.Count == 1, $"Expected deduplicated 1 panel, got {rootGrid.Children.Count}");

        rootGrid.Measure(new Size(1920, 1080));
        rootGrid.Arrange(new Rect(0, 0, 1920, 1080));
        AssertTrue(layoutStub.Bounds.Width > 0 && layoutStub.Bounds.Height > 0 && layoutStub.Bounds.Width < 500,
            $"Session panel must be compact non-fullscreen in 1920x1080, got {layoutStub.Bounds}");

        // Verify Client snapshot hides Host code/invite controls
        HostLobbySnapshot clientSnap = new(1, SessionRole.Client, HostLobbyPhase.Ready, "ClientLobby", true, false, 0, null, "Client", 4, "Verbunden");
        InGameMenuSessionPanel.ApplySnapshotToControls(clientSnap, h1, s1, d1, c1, copy1, inv1);
        AssertTrue(!c1.IsVisible && !copy1.IsVisible && !inv1.IsVisible, "Client mode must not require or show Host code/invite controls");
    }

    private sealed class FakeGameSessionId : GameSessionID
    {
        public override bool Equals(GameSessionID? other) => ReferenceEquals(this, other);
        public override int GetHashCode() => RuntimeHelpers.GetHashCode(this);
    }

    public class ConfigurableHostedSessionProxy : DispatchProxy
    {
        public bool IsLobby { get; set; }
        public SessionJoinCode? JoinCode { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is null) return null;
            return targetMethod.Name switch
            {
                "get_IsLobby" => IsLobby,
                "get_JoinCode" => JoinCode,
                "get_IsDedicated" => false,
                _ => null
            };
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
