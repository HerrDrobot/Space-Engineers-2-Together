using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Keen.Game2.Client.WorldObjects.Character;
using Keen.Game2.Simulation;
using Keen.Game2.Simulation.GameSystems.Control;
using Keen.Game2.Simulation.GameSystems.SceneSubset;
using Keen.Game2.Simulation.RuntimeSystems.CoreConfigurations;
using Keen.VRage.Core.Services.Networking;
using SE2Together.Core;

namespace SE2Together.Compatibility;

public sealed record CompatibilityCheckResult(
    bool IsCompatible,
    string DetectedGameBuild,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Validates native engine metadata and contracts at startup against the expected game build.
/// </summary>
public static class EngineCompatibilityChecker
{
    public static CompatibilityCheckResult Check()
    {
        List<string> errors = new();
        List<string> warnings = new();

        Assembly gameSimAsm = typeof(GameFeatureConfig).Assembly;
        string detectedBuild = gameSimAsm.GetName().Version?.ToString() ?? "unknown";
        if (!string.Equals(detectedBuild, TogetherProductInfo.ExpectedGameBuild, StringComparison.Ordinal))
        {
            warnings.Add($"Game build mismatch: expected {TogetherProductInfo.ExpectedGameBuild}, detected {detectedBuild}.");
        }

        CheckField(typeof(GameFeatureConfig), nameof(GameFeatureConfig.MultiplayerEnabled), typeof(bool), isStatic: true, errors);
        CheckField(typeof(GameCoreConfigurationObjectBuilder), nameof(GameCoreConfigurationObjectBuilder.MaxPlayers), typeof(int), isStatic: false, errors);
        CheckProperty(typeof(ControlPerPlayerData), nameof(ControlPerPlayerData.LastControlledEntity), expectedType: null, errors);

        if (typeof(SceneSubsetObserverSessionComponent).GetMethod("OnPlayerBodyCreated", BindingFlags.Public | BindingFlags.Instance) is null)
        {
            errors.Add("Missing SceneSubsetObserverSessionComponent.OnPlayerBodyCreated.");
        }

        if (typeof(CharacterMovementInputHandlerComponent).GetMethod("UpdateMovement", BindingFlags.NonPublic | BindingFlags.Instance) is null)
        {
            errors.Add("Missing CharacterMovementInputHandlerComponent.UpdateMovement.");
        }

        if (typeof(CharacterMovementControlComponent).GetMethod("RequestMovementChange", BindingFlags.Public | BindingFlags.Instance) is null)
        {
            errors.Add("Missing CharacterMovementControlComponent.RequestMovementChange.");
        }

        CheckField(typeof(StatCountingPeerToPeerSession), "_impl", typeof(IPeerToPeerSession), isStatic: false, errors);

        Type? cockpitHandlerType = FindTypeInLoadedAssemblies("Keen.Game2.Client.GameSystems.PlayerControl.PlayerInput.InputHandlers.CockpitInputHandlerComponent")
            ?? FindTypeInLoadedAssemblies("CockpitInputHandlerComponent");
        if (cockpitHandlerType is null)
        {
            warnings.Add("CockpitInputHandlerComponent not yet loaded or moved.");
        }
        else
        {
            FieldInfo? obsField = cockpitHandlerType.GetField("_observerChildTransform", BindingFlags.NonPublic | BindingFlags.Instance);
            if (obsField is null)
            {
                errors.Add("CockpitInputHandlerComponent._observerChildTransform field missing.");
            }
            else if (!obsField.FieldType.Name.Contains("ChildTransformComponent", StringComparison.Ordinal))
            {
                errors.Add($"CockpitInputHandlerComponent._observerChildTransform has unexpected type '{obsField.FieldType.FullName}'.");
            }
        }

        return new CompatibilityCheckResult(errors.Count == 0, detectedBuild, errors, warnings);
    }

    private static void CheckField(Type type, string fieldName, Type expectedType, bool isStatic, List<string> errors)
    {
        BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | (isStatic ? BindingFlags.Static : BindingFlags.Instance);
        FieldInfo? field = type.GetField(fieldName, flags);
        if (field is null)
        {
            errors.Add($"Missing field {type.Name}.{fieldName}.");
        }
        else if (field.FieldType != expectedType)
        {
            errors.Add($"Field {type.Name}.{fieldName} has type {field.FieldType.Name}, expected {expectedType.Name}.");
        }
    }

    private static void CheckProperty(Type type, string propName, Type? expectedType, List<string> errors)
    {
        PropertyInfo? prop = type.GetProperty(propName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static);
        if (prop is null)
        {
            errors.Add($"Missing property {type.Name}.{propName}.");
        }
        else if (expectedType is not null && prop.PropertyType != expectedType)
        {
            errors.Add($"Property {type.Name}.{propName} has type {prop.PropertyType.Name}, expected {expectedType.Name}.");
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
