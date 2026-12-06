using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Loader;
using SE2Together.Compatibility;
using SE2Together.Core;
using SE2Together.Diagnostics;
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
        RunTest("ConflictDetector_DetectsLegacyFolderWithoutDeleting", TestConflictDetector);
        RunTest("EngineCompatibility_RealGameAssemblies", TestEngineCompatibility);
        RunTest("SessionState_GenerationIsolation", TestSessionStateGenerations);
        RunTest("DistanceProbe_IsolatedSequenceAndNoDoubleCount", TestDistanceProbeIsolated);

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
        AssertTrue(TogetherProductInfo.CandidateVersion == "0.1.0-alpha.1", "Unexpected CandidateVersion");
        AssertTrue(TogetherProductInfo.NumericAssemblyVersion == "0.1.0.1", "Unexpected NumericAssemblyVersion");
        AssertTrue(!TogetherProductInfo.ProtocolId.Contains("Coop", StringComparison.OrdinalIgnoreCase), "ProtocolId must not use legacy name");
    }

    private static void TestConfigDefaults()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "SE2Together_CfgTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            TogetherConfig cfg = TogetherConfig.LoadOrCreate(tempDir);
            AssertTrue(cfg.MaxPlayers == 4, $"Expected MaxPlayers=4, got {cfg.MaxPlayers}");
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

            ConflictReport report = PluginConflictDetector.Detect(host: null, currentDir, tempRoot);
            AssertTrue(report.HasConflict, "Expected conflict when SE2Coop4P folder exists");
            AssertTrue(Directory.Exists(legacyDir), "Conflict detector must never delete legacy folder");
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

    private static void TestSessionStateGenerations()
    {
        SessionStateTracker tracker = new();
        long gen1 = tracker.BeginSession(SessionRole.Host);
        AssertTrue(tracker.TryAdvance(gen1, SessionLifecycleState.Ready), "Gen1 should advance to Ready");

        long gen2 = tracker.BeginSession(SessionRole.Client);
        AssertTrue(gen2 > gen1, "SessionGeneration must be monotonic");
        AssertTrue(!tracker.TryFault(gen1, "stale error"), "Stale generation must not fault new session");
        AssertTrue(tracker.Snapshot.Lifecycle == SessionLifecycleState.Connecting, "Gen2 should remain Connecting");

        tracker.EndSession(gen1);
        AssertTrue(tracker.Snapshot.Lifecycle == SessionLifecycleState.Connecting, "EndSession with stale gen must be ignored");

        tracker.EndSession(gen2);
        AssertTrue(tracker.Snapshot.Lifecycle == SessionLifecycleState.Disconnected, "EndSession with current gen must disconnect");
    }

    private static void TestDistanceProbeIsolated()
    {
        DistanceProbeCollector probes = new();
        long s1 = probes.RecordInputStart(1, 1, ControlContextKind.Character, timestampOverride: 1000);
        long s2 = probes.RecordInputStart(1, 1, ControlContextKind.Character, timestampOverride: 2000);
        AssertTrue(s2 > s1, "Input sequences must increase");

        double? firstDelay = probes.MarkControlApplied(1, 1, timestampOverride: 1500);
        AssertTrue(firstDelay.HasValue && firstDelay.Value > 0, "First open input should be consumed");

        double? secondDelay = probes.MarkControlApplied(1, 1, timestampOverride: 2500);
        AssertTrue(secondDelay.HasValue && firstDelay.HasValue && Math.Abs(secondDelay.Value - firstDelay.Value) < 1e-6,
            "Second control apply should consume second open input, not double-count first");

        double? thirdDelay = probes.MarkControlApplied(1, 1, timestampOverride: 3000);
        AssertTrue(!thirdDelay.HasValue, "No open input left -> must return null");
    }
}
