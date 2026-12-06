using System;
using System.Collections.Generic;
using Keen.Game2.Client.GameSystems.PlayerControl;
using Keen.Game2.Game.RuntimeSystems.GameSessions;
using Keen.Game2.Game.SessionComponents;
using Keen.Game2.Simulation;
using Keen.Game2.Simulation.RuntimeSystems.CoreConfigurations;
using Keen.Game2.Simulation.RuntimeSystems.CoreScenes;
using Keen.VRage.Core.EngineComponents;
using Keen.VRage.Core.Services.GameSessions;
using Keen.VRage.DCS.Components;
using Keen.VRage.Library.Threading;
using SE2Together.Core;
using SE2Together.Diagnostics;

namespace SE2Together.Session;

/// <summary>
/// Connects SE2Together to the native GameCoreScene lifecycle, TickManagementComponent,
/// GameSessionHostComponent / GameSessionClientComponent, lobby visibility, and possession changes.
/// </summary>
public sealed class NativeSessionBridge : IDisposable
{
    private readonly TogetherConfig _config;
    private readonly TogetherLogger _logger;
    private readonly SessionStateTracker _sessionState;
    private readonly DistanceProbeCollector _probes;
    private readonly TickManagementAdapter _tickAdapter;
    private readonly object _gate = new();

    private GameCoreScene? _coreScene;
    private Action<Entity>? _onCoreEntityAdded;
    private readonly HashSet<Entity> _trackedSessionEntities = new();
    private readonly Action<Entity> _onSessionEntityRemoved;

    private object? _tickManagementComponent;
    private bool? _originalPauseWhenInMenu;
    private long _activeSessionGeneration;

    private Entity? _trackedControllerEntity;
    private PlayerControllerComponent.PossessionChangedSignal.ExternalApi? _possessionChangedHandler;

    private bool _disposed;

    public SessionStateTracker State => _sessionState;
    public DistanceProbeCollector Probes => _probes;

    public NativeSessionBridge(TogetherConfig config, TogetherLogger logger)
    {
        _config = config;
        _logger = logger;
        _sessionState = new SessionStateTracker();
        _probes = new DistanceProbeCollector();
        _tickAdapter = new TickManagementAdapter();
        _onSessionEntityRemoved = OnSessionEntityRemoved;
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

        GameCoreScene? coreScene = engineBuilder.SceneBuilder.UserObject as GameCoreScene;
        if (coreScene is null)
        {
            _logger.Error("[SessionBridge] EngineBuilder.SceneBuilder.UserObject is not GameCoreScene; lifecycle hooks skipped.");
            return;
        }

        lock (_gate)
        {
            _coreScene = coreScene;
            _onCoreEntityAdded = OnCoreEntityAdded;
            coreScene.OnEntityAdded.Add(_onCoreEntityAdded);
        }

        _logger.Info("[SessionBridge] Subscribed to GameCoreScene.OnEntityAdded.");
    }

    private void OnCoreEntityAdded(Entity entity)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            object? tickComp = _tickAdapter.TryFindInEntity(entity);
            if (tickComp is not null)
            {
                lock (_gate)
                {
                    _tickManagementComponent = tickComp;
                    if (_tickAdapter.TryGetPauseWhenInMenu(tickComp, out bool initialValue))
                    {
                        _originalPauseWhenInMenu = initialValue;
                        _logger.Info($"[SessionBridge] Bound TickManagementComponent (PauseWhenInMenu={initialValue}).");
                        if (_activeSessionGeneration > 0 && _config.DisableAutoPauseInMultiplayer)
                        {
                            ApplyMultiplayerPauseSettingLocked();
                        }
                    }
                }
            }

            GameSessionHostComponent? hostComp = entity.TryGet<GameSessionHostComponent>();
            if (hostComp is not null)
            {
                HandleHostEntityAdded(entity, hostComp);
                return;
            }

            GameSessionClientComponent? clientComp = entity.TryGet<GameSessionClientComponent>();
            if (clientComp is not null)
            {
                HandleClientEntityAdded(entity, clientComp);
                return;
            }

            // Host's local GameClient entity has WorldSessionComponent (without GameSessionClientComponent).
            if (_activeSessionGeneration > 0 &&
                _sessionState.Snapshot.Role == SessionRole.Host &&
                entity.TryGet<WorldSessionComponent>() is not null)
            {
                TryAttachControlTracking(_activeSessionGeneration, entity);
            }
        }
        catch (Exception ex)
        {
            _logger.Warn($"[SessionBridge] Error inspecting CoreScene entity: {ex.Message}");
        }
    }

    private void HandleHostEntityAdded(Entity entity, GameSessionHostComponent hostComp)
    {
        long gen;
        lock (_gate)
        {
            if (!_trackedSessionEntities.Add(entity))
            {
                return;
            }

            EndActiveSessionLocked("Replaced by new Host session");
            gen = _sessionState.BeginSession(SessionRole.Host);
            _activeSessionGeneration = gen;
            _probes.ClearForGeneration(gen);
            _sessionState.TryAdvance(gen, SessionLifecycleState.LoadingWorld);
            ApplyMultiplayerPauseSettingLocked();
            _coreScene?.OnBeforeEntityRemoved.Add(entity, _onSessionEntityRemoved);
        }

        _logger.Info($"[SessionBridge] Host session started (SessionGen={gen}, Entity='{entity.DebugName}').");
        ObserveTask(
            ((IHostedGameSessionProvider)hostComp).HostedGameSession,
            hostedSession => OnHostedSessionReady(gen, entity, hostedSession),
            ex =>
            {
                if (_sessionState.TryFault(gen, ex.Message))
                {
                    _logger.Error($"[SessionBridge] Hosted session failed (SessionGen={gen}): {ex.Message}");
                }
            });
    }

    private void HandleClientEntityAdded(Entity entity, GameSessionClientComponent clientComp)
    {
        long gen;
        lock (_gate)
        {
            if (!_trackedSessionEntities.Add(entity))
            {
                return;
            }

            EndActiveSessionLocked("Replaced by new Client session");
            gen = _sessionState.BeginSession(SessionRole.Client);
            _activeSessionGeneration = gen;
            _probes.ClearForGeneration(gen);
            _sessionState.TryAdvance(gen, SessionLifecycleState.Handshaking);
            ApplyMultiplayerPauseSettingLocked();
            _coreScene?.OnBeforeEntityRemoved.Add(entity, _onSessionEntityRemoved);
        }

        _logger.Info($"[SessionBridge] Client session started (SessionGen={gen}, Entity='{entity.DebugName}').");
        ObserveTask(
            clientComp.GameSession,
            _ => OnClientSessionReady(gen, entity),
            ex =>
            {
                if (_sessionState.TryFault(gen, ex.Message))
                {
                    _logger.Error($"[SessionBridge] Client session failed (SessionGen={gen}): {ex.Message}");
                }
            });
    }

    private void OnHostedSessionReady(long sessionGen, Entity hostEntity, IHostedGameSession hostedSession)
    {
        if (_disposed || _sessionState.Snapshot.SessionGeneration != sessionGen)
        {
            return;
        }

        JoinableSessionType targetVisibility = ParseVisibility(_config.DefaultLobbyVisibility);
        hostedSession.SetJoinableType(targetVisibility);
        hostedSession.SetJoinableMaxPlayers(_config.MaxPlayers);

        _sessionState.TryAdvance(sessionGen, SessionLifecycleState.Ready);
        _logger.Info($"[SessionBridge] Hosted session ready (SessionGen={sessionGen}, Visibility={targetVisibility}, MaxPlayers={_config.MaxPlayers}).");
        TryAttachControlTracking(sessionGen, hostEntity);
    }

    private void OnClientSessionReady(long sessionGen, Entity clientEntity)
    {
        if (_disposed || _sessionState.Snapshot.SessionGeneration != sessionGen)
        {
            return;
        }

        _sessionState.TryAdvance(sessionGen, SessionLifecycleState.LoadingWorld);
        TryAttachControlTracking(sessionGen, clientEntity);
        _sessionState.TryAdvance(sessionGen, SessionLifecycleState.Ready);
        _logger.Info($"[SessionBridge] Client session ready (SessionGen={sessionGen}).");
    }

    private static void ObserveTask<T>(Task<T> task, Action<T> onSuccess, Action<Exception> onError)
    {
        var awaiter = task.GetAwaiter();
        if (awaiter.IsCompleted)
        {
            try
            {
                onSuccess(awaiter.GetResult());
            }
            catch (Exception ex)
            {
                onError(ex);
            }
            return;
        }

        awaiter.OnCompleted(() =>
        {
            try
            {
                onSuccess(awaiter.GetResult());
            }
            catch (Exception ex)
            {
                onError(ex);
            }
        });
    }

    private void TryAttachControlTracking(long sessionGen, Entity coreEntity)
    {
        WorldSessionComponent? worldSession = coreEntity.TryGet<WorldSessionComponent>();
        Keen.VRage.Core.Game.Systems.Session? ownedSession = worldSession?.OwnedSession;
        if (ownedSession is null)
        {
            return;
        }

        ClientPlayersSessionComponent? players = ownedSession.SessionComponents.Get<ClientPlayersSessionComponent>();
        Entity? controllerEntity = players?.LocalPlayerController?.Entity;
        if (controllerEntity is null)
        {
            return;
        }

        lock (_gate)
        {
            if (_sessionState.Snapshot.SessionGeneration != sessionGen || _trackedControllerEntity == controllerEntity)
            {
                return;
            }

            DetachControlTrackingLocked();
            _trackedControllerEntity = controllerEntity;
            _possessionChangedHandler = (_, controllable, isPossessed) =>
            {
                if (!isPossessed)
                {
                    return;
                }

                long controlGen = _sessionState.IncrementControlGeneration(sessionGen);
                if (controlGen > 0)
                {
                    _logger.Info($"[SessionBridge] Possession changed (SessionGen={sessionGen}, ControlGen={controlGen}, Controllable='{controllable?.GetType().Name ?? "unknown"}').");
                }
            };
            PlayerControllerComponent.PossessionChangedSignal.Subscribe(controllerEntity, _possessionChangedHandler);
        }
    }

    private void OnSessionEntityRemoved(Entity entity)
    {
        lock (_gate)
        {
            _trackedSessionEntities.Remove(entity);
            _coreScene?.OnBeforeEntityRemoved.Remove(entity, _onSessionEntityRemoved);
            EndActiveSessionLocked("Session entity removed from GameCoreScene");
        }
    }

    private void EndActiveSessionLocked(string reason)
    {
        DetachControlTrackingLocked();
        RestorePauseSettingLocked();

        if (_activeSessionGeneration > 0)
        {
            long gen = _activeSessionGeneration;
            _activeSessionGeneration = 0;
            if (_sessionState.EndSession(gen))
            {
                _logger.Info($"[SessionBridge] Session ended (SessionGen={gen}, Reason={reason}).");
            }
        }
    }

    private void DetachControlTrackingLocked()
    {
        if (_trackedControllerEntity is not null && _possessionChangedHandler is not null)
        {
            PlayerControllerComponent.PossessionChangedSignal.Unsubscribe(_trackedControllerEntity, _possessionChangedHandler);
        }
        _trackedControllerEntity = null;
        _possessionChangedHandler = null;
    }

    private void ApplyMultiplayerPauseSettingLocked()
    {
        if (!_config.DisableAutoPauseInMultiplayer || _tickManagementComponent is null)
        {
            return;
        }

        if (_tickAdapter.TrySetPauseWhenInMenu(_tickManagementComponent, false, out bool prev))
        {
            _logger.Info($"[SessionBridge] TickManagementComponent.PauseWhenInMenu: {prev} -> False (Multiplayer active).");
        }
    }

    private void RestorePauseSettingLocked()
    {
        if (_tickManagementComponent is null || !_originalPauseWhenInMenu.HasValue)
        {
            return;
        }

        bool target = _originalPauseWhenInMenu.Value;
        if (_tickAdapter.TrySetPauseWhenInMenu(_tickManagementComponent, target, out bool prev) && prev != target)
        {
            _logger.Info($"[SessionBridge] TickManagementComponent.PauseWhenInMenu restored: {prev} -> {target}.");
        }
    }

    public static JoinableSessionType ParseVisibility(string visibility)
    {
        return visibility switch
        {
            "Public" => JoinableSessionType.Public,
            "Hidden" => JoinableSessionType.Hidden,
            "Private" => JoinableSessionType.Private,
            _ => JoinableSessionType.FriendsOnly
        };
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

            if (_coreScene is not null)
            {
                if (_onCoreEntityAdded is not null)
                {
                    _coreScene.OnEntityAdded.Remove(_onCoreEntityAdded);
                    _onCoreEntityAdded = null;
                }

                foreach (Entity entity in _trackedSessionEntities)
                {
                    _coreScene.OnBeforeEntityRemoved.Remove(entity, _onSessionEntityRemoved);
                }
                _trackedSessionEntities.Clear();
                _coreScene = null;
            }

            EndActiveSessionLocked("Plugin disposed");
        }
    }
}
