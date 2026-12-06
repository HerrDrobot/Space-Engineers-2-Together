using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Keen.VRage.Core.Services.GameSessions;
using Keen.VRage.DCS.Components;
using SE2Together.Compatibility;
using SE2Together.Core;
using SE2Together.Diagnostics;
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
        AssertTrue(TogetherProductInfo.CandidateVersion == "0.1.0-alpha.3", "Unexpected CandidateVersion");
        AssertTrue(TogetherProductInfo.NumericAssemblyVersion == "0.1.0.3", "Unexpected NumericAssemblyVersion");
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
}
