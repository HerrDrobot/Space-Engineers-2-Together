using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Keen.Game2.Client.GameSystems.PlayerControl;
using Keen.Game2.Client.UI.Menu.InGameMenu;
using Keen.Game2.Client.UI.Menu.MainMenu;
using Keen.Game2.Client.WorldObjects.Character;
using Keen.Game2.Game.RuntimeSystems.GameSessions;
using Keen.Game2.Game.SessionComponents;
using Keen.Game2.Simulation;
using Keen.Game2.Simulation.GameSystems.Control;
using Keen.Game2.Simulation.GameSystems.SceneSubset;
using Keen.Game2.Simulation.RuntimeSystems;
using Keen.Game2.Simulation.RuntimeSystems.CoreConfigurations;
using Keen.Game2.Simulation.RuntimeSystems.CoreScenes;
using Keen.VRage.Core.Services.GameSessions;
using Keen.VRage.Core.Services.Networking;
using Keen.VRage.UI.EngineComponents;
using SE2Together.Core;
using SE2Together.Session;

namespace SE2Together.Compatibility;

public sealed record CompatibilityCheckResult(
    bool IsCompatible,
    string DetectedGameBuild,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Validates required native engine metadata/bindings and supported game build at startup.
/// Any required binding error or unsupported game build sets IsCompatible=false and blocks engine activation.
/// </summary>
public static class EngineCompatibilityChecker
{
    public static CompatibilityCheckResult Check(string? detectedBuildOverride = null)
    {
        List<string> errors = new();
        List<string> warnings = new();

        Assembly gameSimAsm = typeof(GameFeatureConfig).Assembly;
        string detectedBuild = detectedBuildOverride ?? (gameSimAsm.GetName().Version?.ToString() ?? "unknown");
        if (!string.Equals(detectedBuild, TogetherProductInfo.ExpectedGameBuild, StringComparison.Ordinal))
        {
            errors.Add($"Unsupported game build: expected {TogetherProductInfo.ExpectedGameBuild}, detected {detectedBuild}.");
        }

        // Required core multiplayer & session lifecycle contracts
        CheckField(typeof(GameFeatureConfig), nameof(GameFeatureConfig.MultiplayerEnabled), typeof(bool), isStatic: true, errors);
        CheckField(typeof(GameCoreConfigurationObjectBuilder), nameof(GameCoreConfigurationObjectBuilder.MaxPlayers), typeof(int), isStatic: false, errors);
        CheckField(typeof(GameCoreScene), nameof(GameCoreScene.OnEntityAdded), expectedType: null, isStatic: false, errors);
        CheckField(typeof(GameCoreScene), nameof(GameCoreScene.OnBeforeEntityRemoved), expectedType: null, isStatic: false, errors);
        CheckProperty(typeof(GameCoreScene), nameof(GameCoreScene.GameServer), expectedType: null, errors);
        CheckProperty(typeof(GameCoreScene), nameof(GameCoreScene.GameClient), expectedType: null, errors);
        CheckProperty(typeof(IHostedGameSessionProvider), nameof(IHostedGameSessionProvider.HostedGameSession), expectedType: null, errors);
        CheckMethod(typeof(IHostedGameSession), nameof(IHostedGameSession.SetJoinableType), errors);
        CheckMethod(typeof(IGameSessionsService), nameof(IGameSessionsService.TryFindSessionByCode), errors);
        CheckMethod(typeof(SessionJoinCode), nameof(SessionJoinCode.TryParse), errors);
        CheckProperty(typeof(WorldSessionComponent), nameof(WorldSessionComponent.OwnedSession), expectedType: null, errors);
        CheckProperty(typeof(UIEngineComponent), nameof(UIEngineComponent.ScreenManager), expectedType: null, errors);
        CheckMethod(typeof(IGameApp), nameof(IGameApp.ExitGame), errors);
        CheckMethod(typeof(IGameApp), nameof(IGameApp.LoadNetworkClientAsync), errors);
        if (typeof(MainMenuScreen) is null || typeof(InGameMenuScreen) is null)
        {
            errors.Add("Missing MainMenuScreen or InGameMenuScreen.");
        }

        TickManagementAdapter tickAdapter = new();
        if (!tickAdapter.IsBound)
        {
            errors.Add($"Missing required field {TickManagementAdapter.TargetTypeName}.{TickManagementAdapter.PauseWhenInMenuFieldName} (bool).");
        }

        // Required player control & replication observer contracts
        CheckProperty(typeof(ControlPerPlayerData), nameof(ControlPerPlayerData.LastControlledEntity), expectedType: null, errors);
        CheckMethod(typeof(SceneSubsetObserverSessionComponent), nameof(SceneSubsetObserverSessionComponent.OnPlayerBodyCreated), errors);
        CheckProperty(typeof(ClientPlayersSessionComponent), nameof(ClientPlayersSessionComponent.LocalPlayerController), expectedType: null, errors);
        CheckProperty(typeof(ClientPlayersSessionComponent), nameof(ClientPlayersSessionComponent.LocalPlayerIdentity), expectedType: null, errors);

        // Optional / diagnostic contracts (warnings only until live hooks are attached)
        if (typeof(CharacterMovementInputHandlerComponent).GetMethod("UpdateMovement", BindingFlags.NonPublic | BindingFlags.Instance) is null)
        {
            warnings.Add("Optional diagnostic target missing: CharacterMovementInputHandlerComponent.UpdateMovement.");
        }

        if (typeof(CharacterMovementControlComponent).GetMethod("RequestMovementChange", BindingFlags.Public | BindingFlags.Instance) is null)
        {
            warnings.Add("Optional diagnostic target missing: CharacterMovementControlComponent.RequestMovementChange.");
        }

        CheckField(typeof(StatCountingPeerToPeerSession), "_impl", typeof(IPeerToPeerSession), isStatic: false, warnings);

        Type? cockpitHandlerType = FindTypeInLoadedAssemblies("Keen.Game2.Client.GameSystems.PlayerControl.PlayerInput.InputHandlers.CockpitInputHandlerComponent")
            ?? FindTypeInLoadedAssemblies("CockpitInputHandlerComponent");
        if (cockpitHandlerType is null)
        {
            warnings.Add("Optional diagnostic target not loaded: CockpitInputHandlerComponent.");
        }
        else
        {
            FieldInfo? obsField = cockpitHandlerType.GetField("_observerChildTransform", BindingFlags.NonPublic | BindingFlags.Instance);
            if (obsField is null || !obsField.FieldType.Name.Contains("ChildTransformComponent", StringComparison.Ordinal))
            {
                warnings.Add("CockpitInputHandlerComponent._observerChildTransform has unexpected signature.");
            }
        }

        return new CompatibilityCheckResult(errors.Count == 0, detectedBuild, errors, warnings);
    }

    private static void CheckField(Type type, string fieldName, Type? expectedType, bool isStatic, List<string> issues)
    {
        BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | (isStatic ? BindingFlags.Static : BindingFlags.Instance);
        FieldInfo? field = type.GetField(fieldName, flags);
        if (field is null)
        {
            issues.Add($"Missing field {type.Name}.{fieldName}.");
        }
        else if (expectedType is not null && field.FieldType != expectedType)
        {
            issues.Add($"Field {type.Name}.{fieldName} has type {field.FieldType.Name}, expected {expectedType.Name}.");
        }
    }

    private static void CheckProperty(Type type, string propName, Type? expectedType, List<string> issues)
    {
        PropertyInfo? prop = type.GetProperty(propName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static);
        if (prop is null)
        {
            issues.Add($"Missing property {type.Name}.{propName}.");
        }
        else if (expectedType is not null && prop.PropertyType != expectedType)
        {
            issues.Add($"Property {type.Name}.{propName} has type {prop.PropertyType.Name}, expected {expectedType.Name}.");
        }
    }

    private static void CheckMethod(Type type, string methodName, List<string> issues)
    {
        MethodInfo? method = type.GetMethod(methodName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static);
        if (method is null)
        {
            issues.Add($"Missing method {type.Name}.{methodName}.");
        }
    }

    private static Type? FindTypeInLoadedAssemblies(string fullOrSimpleName)
    {
        foreach (Assembly asm in AppDomain.CurrentDomain.GetAssemblies())
        {
            Type? direct = asm.GetType(fullOrSimpleName, throwOnError: false);
            if (direct is not null)
            {
                return direct;
            }

            if (!fullOrSimpleName.Contains('.'))
            {
                Type? byName = asm.GetTypes().FirstOrDefault(t => t.Name == fullOrSimpleName);
                if (byName is not null)
                {
                    return byName;
                }
            }
        }
        return null;
    }
}
