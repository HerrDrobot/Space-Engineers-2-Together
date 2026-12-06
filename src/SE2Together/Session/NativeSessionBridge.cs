using System;
using System.Collections.Generic;
using System.Reflection;
using Keen.Game2.Simulation;
using Keen.Game2.Simulation.RuntimeSystems.CoreConfigurations;
using Keen.VRage.Core.EngineComponents;
using Keen.VRage.Core.Game.Systems;
using Keen.VRage.DCS.Components;
using Keen.VRage.DCS.Scenes;
using SE2Together.Core;
using SE2Together.Diagnostics;

namespace SE2Together.Session;

/// <summary>
/// Minimal native session bridge for Etappe A:
/// enables native multiplayer, configures MaxPlayers=4, prevents ESC auto-pause in multiplayer,
/// and tracks session/control generations cleanly.
/// </summary>
public sealed class NativeSessionBridge : IDisposable
{
    private static readonly Type? TickManagementType =
        Type.GetType("Keen.Game2.TickManagementComponent, SpaceEngineers2");
    private static readonly PropertyInfo? PauseWhenInMenuProp =
        TickManagementType?.GetProperty("PauseWhenInMenu", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

    private readonly TogetherConfig _config;
    private readonly TogetherLogger _logger;
    private readonly SessionStateTracker _sessionState;
    private readonly DistanceProbeCollector _probes;
    private readonly object _gate = new();
    private Scene? _coreScene;
    private bool _disposed;

    public SessionStateTracker State => _sessionState;
    public DistanceProbeCollector Probes => _probes;

    public NativeSessionBridge(TogetherConfig config, TogetherLogger logger)
    {
        _config = config;
        _logger = logger;
        _sessionState = new SessionStateTracker();
        _probes = new DistanceProbeCollector();
    }

    public void OnBeforeEngineInstantiated(EngineBuilder engineBuilder)
    {
        if (_disposed)
        {
            return;
        }

        GameFeatureConfig.MultiplayerEnabled = true;
        GameCoreConfigurationObjectBuilder coreConfig = engineBuilder.Configure<GameCoreConfigurationObjectBuilder>();
        coreConfig.MaxPlayers = _config.MaxPlayers;

        _logger.Info($"[SessionBridge] Enabled GameFeatureConfig.MultiplayerEnabled=true, MaxPlayers={coreConfig.MaxPlayers}");

        lock (_gate)
        {
            _coreScene = engineBuilder.SceneBuilder.UserObject as Scene;
        }

        engineBuilder.EntityBuilder.OnEntityAllocatedCallback += OnCoreEntityAllocated;
    }

    private void OnCoreEntityAllocated(Entity entity)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            if (_config.DisableAutoPauseInMultiplayer && TickManagementType is not null && PauseWhenInMenuProp is not null)
            {
                foreach (Component comp in entity.Components)
                {
                    if (TickManagementType.IsInstanceOfType(comp))
                    {
                        if (PauseWhenInMenuProp.GetValue(comp) is true)
                        {
                            PauseWhenInMenuProp.SetValue(comp, false);
                            _logger.Info("[SessionBridge] Set TickManagementComponent.PauseWhenInMenu = false so ESC does not pause multiplayer.");
                        }
                        break;
                    }
                }
            }

            string entityName = entity.DebugName ?? entity.GetHashCode().ToString();
            if (entity.TryGet<Keen.Game2.Game.RuntimeSystems.GameSessions.GameSessionHostComponent>() is not null)
            {
                long gen = _sessionState.BeginSession(SessionRole.Host);
                _probes.ClearForGeneration(gen);
                _sessionState.TryAdvance(gen, SessionLifecycleState.LoadingWorld);
                _logger.Info($"[SessionBridge] Detected GameSessionHostComponent on '{entityName}' (SessionGen={gen}).");
            }
            else if (entity.TryGet<Keen.Game2.Game.RuntimeSystems.GameSessions.GameSessionClientComponent>() is not null)
            {
                long gen = _sessionState.BeginSession(SessionRole.Client);
                _probes.ClearForGeneration(gen);
                _sessionState.TryAdvance(gen, SessionLifecycleState.Connecting);
                _logger.Info($"[SessionBridge] Detected GameSessionClientComponent on '{entityName}' (SessionGen={gen}).");
            }
        }
        catch (Exception ex)
        {
            _logger.Warn($"[SessionBridge] Error inspecting allocated core entity: {ex.Message}");
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _coreScene = null;
        }

        SessionSnapshot snap = _sessionState.Snapshot;
        if (snap.Lifecycle != SessionLifecycleState.Disconnected)
        {
            _sessionState.EndSession(snap.SessionGeneration);
        }
    }
}
