using System;
using System.Collections.Generic;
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
        RunTest("Distribution_SemVerAlpha9VsAlpha10AndChannels", TestSemVerAndChannels);
        RunTest("Distribution_SteamLibraryDiscoveryAndValidation", TestSteamLibraryDiscovery);
        RunTest("Distribution_OfflineInstallRepairUninstall_PreservesConfigAndLegacy", TestInstallRepairUninstall);
        RunTest("Distribution_UpdaterChecksSourceOfflineHashTraversalAndLockedRollback", TestUpdaterAndRollback);
        RunTest("Distribution_ExclusiveTogetherLaunchArgument", TestExclusiveLaunchArg);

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
        AssertTrue(TogetherProductInfo.CandidateVersion == "0.1.0-alpha.4", "Unexpected CandidateVersion");
        AssertTrue(TogetherProductInfo.NumericAssemblyVersion == "0.1.0.4", "Unexpected NumericAssemblyVersion");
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
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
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
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    private static void TestEngineCompatibility()
    {
        CompatibilityCheckResult result = EngineCompatibilityChecker.Check();
        foreach (string w in result.Warnings)
        {
            Console.WriteLine($"       [WARN] {w}");
        }
        foreach (string e in result.Errors)
        {
            Console.WriteLine($"       [ERR]  {e}");
        }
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

        // Lobby ready before local player -> NOT Ready yet!
        AssertTrue(tracker.TryMarkLobbyReady(gen1, out bool full1) && !full1, "Lobby alone must not mark Ready");
        AssertTrue(tracker.Snapshot.Lifecycle == SessionLifecycleState.LobbyReady, $"Expected LobbyReady, got {tracker.Snapshot.Lifecycle}");
        AssertTrue(!tracker.TryAdvance(gen1, SessionLifecycleState.Ready), "Direct TryAdvance(Ready) without LocalPlayerReady must fail");

        // Local player appears later -> becomes Ready
        AssertTrue(tracker.TryMarkLocalPlayerReady(gen1, out bool full2) && full2, "Local player after lobby must mark Ready");
        AssertTrue(tracker.Snapshot.Lifecycle == SessionLifecycleState.Ready, $"Expected Ready, got {tracker.Snapshot.Lifecycle}");

        // Control switch increments ControlGeneration
        long cgBefore = tracker.Snapshot.ControlGeneration;
        long cgAfter = tracker.IncrementControlGeneration(gen1);
        AssertTrue(cgAfter == cgBefore + 1, "Control switch must increment ControlGeneration");

        // Abort before player init -> late signals must not mutate ended session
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
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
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

            // Removing old entity A must NOT end B or restore PauseWhenInMenu!
            bridge.RemoveManagedSessionEntityForTest(entityA);
            SessionSnapshot snapAfterARemoved = bridge.State.Snapshot;
            AssertTrue(snapAfterARemoved.IsActive, "Session B must remain active when old entity A is removed");
            AssertTrue(snapAfterARemoved.SessionGeneration == genB, "Active generation must remain genB");
            AssertTrue(snapAfterARemoved.Role == SessionRole.Client, "Active role must remain Client");
            AssertTrue(adapter.TryGetPauseWhenInMenu(tickInstance, out bool pauseAfterARemoved) && !pauseAfterARemoved,
                "PauseWhenInMenu must remain false while B is active");

            // Removing entity B must end B and restore PauseWhenInMenu!
            bridge.RemoveManagedSessionEntityForTest(entityB);
            SessionSnapshot snapAfterBRemoved = bridge.State.Snapshot;
            AssertTrue(!snapAfterBRemoved.IsActive, "Session B must end when entity B is removed");
            AssertTrue(snapAfterBRemoved.Lifecycle == SessionLifecycleState.Disconnected, "Lifecycle must be Disconnected after B removed");
            AssertTrue(adapter.TryGetPauseWhenInMenu(tickInstance, out bool pauseAfterBRemoved) && pauseAfterBRemoved,
                "PauseWhenInMenu must be restored to true when B ends");
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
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

    public class RecordingHostedSessionProxy : DispatchProxy
    {
        public List<string> Calls { get; } = new();

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is not null)
            {
                Calls.Add(targetMethod.Name);
            }
            return null;
        }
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
                if (string.Equals(c.Game2Dir, Path.GetFullPath(game2), StringComparison.OrdinalIgnoreCase))
                {
                    matched = true;
                }
            }
            AssertTrue(matched, "Expected Steam library discovery to find temp Game2 directory");
        }
        finally
        {
            if (Directory.Exists(tempSteam)) Directory.Delete(tempSteam, recursive: true);
        }
    }

    private static string CreateTestPackageZip(string path, Dictionary<string, string> entries)
    {
        if (File.Exists(path)) File.Delete(path);
        using (ZipArchive zip = ZipFile.Open(path, ZipArchiveMode.Create))
        {
            foreach (KeyValuePair<string, string> kv in entries)
            {
                ZipArchiveEntry entry = zip.CreateEntry(kv.Key);
                using StreamWriter writer = new(entry.Open());
                writer.Write(kv.Value);
            }
        }
        return PackageValidator.ComputeFileSha256(path);
    }

    private static void TestInstallRepairUninstall()
    {
        string root = Path.Combine(Path.GetTempPath(), "SE2Together_InstTest_" + Guid.NewGuid().ToString("N"));
        string game2 = Path.Combine(root, "Game2");
        string launcher = Path.Combine(root, "Launcher");
        string legacyDir = Path.Combine(game2, "Plugins", "SE2Coop4P");
        string zipPath = Path.Combine(root, "pkg.zip");
        try
        {
            Directory.CreateDirectory(game2);
            Directory.CreateDirectory(legacyDir);
            File.WriteAllText(Path.Combine(game2, "SpaceEngineers2.exe"), "exe");
            File.WriteAllText(Path.Combine(game2, "VRage.Library.dll"), "dll");
            File.WriteAllText(Path.Combine(legacyDir, "SE2CoopMod.dll"), "legacy");

            string configPath = Path.Combine(TogetherInstaller.GetPluginDirectory(game2), "together_config.json");
            Directory.CreateDirectory(Path.GetDirectoryName(configPath)!);
            File.WriteAllText(configPath, "{\"MaxPlayers\":3}");

            string sha = CreateTestPackageZip(zipPath, new Dictionary<string, string>
            {
                ["SE2Together/SE2Together.dll"] = "dll-v4",
                ["Launcher/SE2Together.Launcher.exe"] = "launcher-v4"
            });

            ReleaseManifest manifest = new()
            {
                Version = "0.1.0-alpha.4",
                AssemblyVersion = "0.1.0.4",
                Channel = "alpha",
                PackageFileName = "pkg.zip",
                PackageSizeBytes = new FileInfo(zipPath).Length,
                PackageSha256 = sha
            };

            InstallOperationResult inst = TogetherInstaller.InstallOrUpdateFromZip(
                zipPath, game2, launcher, manifest, createShortcuts: false);
            AssertTrue(inst.Success, $"Install failed: {inst.Message}");
            AssertTrue(File.Exists(Path.Combine(TogetherInstaller.GetPluginDirectory(game2), "SE2Together.dll")), "SE2Together.dll missing");
            AssertTrue(File.Exists(Path.Combine(launcher, "SE2Together.Launcher.exe")), "Launcher missing");
            AssertTrue(File.ReadAllText(configPath).Contains("3"), "together_config.json must be preserved");
            AssertTrue(File.Exists(Path.Combine(legacyDir, "SE2CoopMod.dll")), "Legacy SE2Coop4P must remain untouched");

            // Repair
            File.Delete(Path.Combine(TogetherInstaller.GetPluginDirectory(game2), "SE2Together.dll"));
            InstallOperationResult repair = TogetherInstaller.InstallOrUpdateFromZip(
                zipPath, game2, launcher, manifest, createShortcuts: false);
            AssertTrue(repair.Success, "Repair failed");
            AssertTrue(File.Exists(Path.Combine(TogetherInstaller.GetPluginDirectory(game2), "SE2Together.dll")), "Repair must restore DLL");

            // Uninstall
            InstallOperationResult uninst = TogetherInstaller.Uninstall(game2, launcher, removeShortcuts: false);
            AssertTrue(uninst.Success, "Uninstall failed");
            AssertTrue(!File.Exists(Path.Combine(TogetherInstaller.GetPluginDirectory(game2), "SE2Together.dll")), "SE2Together.dll must be removed");
            AssertTrue(!Directory.Exists(launcher), "Launcher dir must be removed");
            AssertTrue(File.Exists(configPath), "together_config.json must be preserved on uninstall");
            AssertTrue(File.Exists(Path.Combine(legacyDir, "SE2CoopMod.dll")), "Legacy SE2Coop4P must remain untouched on uninstall");
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private static void TestUpdaterAndRollback()
    {
        string root = Path.Combine(Path.GetTempPath(), "SE2Together_UpdTest_" + Guid.NewGuid().ToString("N"));
        string game2 = Path.Combine(root, "Game2");
        string launcher = Path.Combine(root, "Launcher");
        string zipV4 = Path.Combine(root, "v4.zip");
        string badZip = Path.Combine(root, "bad.zip");
        string manifestPath = Path.Combine(root, "manifest.json");
        try
        {
            Directory.CreateDirectory(game2);
            File.WriteAllText(Path.Combine(game2, "SpaceEngineers2.exe"), "exe");
            File.WriteAllText(Path.Combine(game2, "VRage.Library.dll"), "dll");

            // 1) NotConfigured
            UpdateCheckResult notCfg = TogetherUpdater.CheckForUpdatesAsync(null, "0.1.0-alpha.3", UpdateChannel.Alpha).GetAwaiter().GetResult();
            AssertTrue(notCfg.Status == UpdateCheckStatus.NotConfigured, "Empty URL must return NotConfigured");

            // 2) NetworkError (not UpToDate!)
            using HttpClient failClient = new(new FailingHttpHandler());
            UpdateCheckResult netErr = TogetherUpdater.CheckForUpdatesAsync("https://invalid.example.test/m.json", "0.1.0-alpha.3", UpdateChannel.Alpha, CancellationToken.None, failClient).GetAwaiter().GetResult();
            AssertTrue(netErr.Status == UpdateCheckStatus.NetworkError, "Network error must not return UpToDate");

            // 3) Valid update from alpha.3 -> alpha.4 via local file:// manifest
            string sha4 = CreateTestPackageZip(zipV4, new Dictionary<string, string>
            {
                ["SE2Together/SE2Together.dll"] = "dll-v4-content"
            });
            ReleaseManifest m4 = new()
            {
                Version = "0.1.0-alpha.4",
                AssemblyVersion = "0.1.0.4",
                Channel = "alpha",
                PackageFileName = "v4.zip",
                DownloadUrl = new Uri(zipV4).AbsoluteUri,
                PackageSizeBytes = new FileInfo(zipV4).Length,
                PackageSha256 = sha4
            };
            File.WriteAllText(manifestPath, JsonSerializer.Serialize(m4, ReleaseManifest.JsonOptions));

            UpdateCheckResult avail = TogetherUpdater.CheckForUpdatesAsync(manifestPath, "0.1.0-alpha.3", UpdateChannel.Alpha).GetAwaiter().GetResult();
            AssertTrue(avail.Status == UpdateCheckStatus.UpdateAvailable, $"Expected UpdateAvailable, got {avail.Status}");

            // Channel mismatch (Stable checking Alpha manifest)
            UpdateCheckResult chanMismatch = TogetherUpdater.CheckForUpdatesAsync(manifestPath, "0.1.0", UpdateChannel.Stable).GetAwaiter().GetResult();
            AssertTrue(chanMismatch.Status == UpdateCheckStatus.ChannelMismatch, "Channel mismatch must be rejected");

            // Downgrade protection (alpha.5 checking alpha.4)
            UpdateCheckResult noDowngrade = TogetherUpdater.CheckForUpdatesAsync(manifestPath, "0.1.0-alpha.5", UpdateChannel.Alpha).GetAwaiter().GetResult();
            AssertTrue(noDowngrade.Status == UpdateCheckStatus.UpToDate, "Older manifest must not trigger downgrade");

            // Download & verify
            UpdateDownloadResult dl = TogetherUpdater.DownloadAndVerifyPackageAsync(m4).GetAwaiter().GetResult();
            AssertTrue(dl.Success && dl.StagedZipPath is not null, $"Download/verify failed: {dl.Message}");

            // Bad hash rejected
            ReleaseManifest badHashManifest = new()
            {
                Version = "0.1.0-alpha.4",
                Channel = "alpha",
                PackageSizeBytes = m4.PackageSizeBytes,
                PackageSha256 = new string('0', 64),
                DownloadUrl = m4.DownloadUrl
            };
            UpdateDownloadResult dlBadHash = TogetherUpdater.DownloadAndVerifyPackageAsync(badHashManifest).GetAwaiter().GetResult();
            AssertTrue(!dlBadHash.Success, "Mismatched SHA256 must be rejected");

            // Path traversal rejected
            CreateTestPackageZip(badZip, new Dictionary<string, string>
            {
                ["SE2Together/SE2Together.dll"] = "ok",
                ["../evil.txt"] = "bad"
            });
            PackageValidationResult travCheck = PackageValidator.ValidateZipFile(badZip);
            AssertTrue(!travCheck.IsValid, "Path traversal entry must be rejected");

            // Locked file rollback
            InstallOperationResult initial = TogetherInstaller.InstallOrUpdateFromZip(zipV4, game2, launcher, m4, createShortcuts: false);
            AssertTrue(initial.Success, "Initial install failed");
            string targetDll = Path.Combine(TogetherInstaller.GetPluginDirectory(game2), "SE2Together.dll");
            using (FileStream lockStream = new(targetDll, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                InstallOperationResult lockedFail = TogetherInstaller.InstallOrUpdateFromZip(zipV4, game2, launcher, m4, createShortcuts: false);
                AssertTrue(!lockedFail.Success, "Locked target DLL must fail cleanly");
            }
            AssertTrue(File.ReadAllText(targetDll) == "dll-v4-content", "Rollback must preserve intact original DLL");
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

    private sealed class FailingHttpHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            throw new HttpRequestException("Simulated offline error", null, HttpStatusCode.ServiceUnavailable);
        }
    }
}
