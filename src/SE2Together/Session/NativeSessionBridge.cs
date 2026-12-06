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
/// GameSessionHostComponent / GameSessionClientComponent, lobby visibility, local player binding,
/// and possession changes.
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
    private readonly Dictionary<Entity, long> _sessionEntityGenerations = new();
    private readonly Action<Entity> _onSessionEntityRemoved;

    private object? _tickManagementComponent;
    private bool? _originalPauseWhenInMenu;
    private long _activeSessionGeneration;
    private Entity? _activeSessionEntity;

    private Entity? _trackedPlayersEntity;
    private ClientPlayersSessionComponent.LocalPlayerChangedSignal.ExternalApi? _localPlayerChangedHandler;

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

    internal void RegisterTickManagementForTest(object tickComponent)
    {
        lock (_gate)
        {
            _tickManagementComponent = tickComponent;
            if (_tickAdapter.TryGetPauseWhenInMenu(tickComponent, out bool initial))
            {
                _originalPauseWhenInMenu = initial;
            }
        }
    }

    internal long BeginManagedSessionForTest(Entity sessionEntity, SessionRole role)
    {
        lock (_gate)
        {
            return BeginManagedSessionLocked(sessionEntity, role);
        }
    }

    internal void RemoveManagedSessionEntityForTest(Entity sessionEntity)
    {
        OnSessionEntityRemoved(sessionEntity);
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

            // Host's local GameClient entity carries WorldSessionComponent without GameSessionClientComponent.
            WorldSessionComponent? worldComp = entity.TryGet<WorldSessionComponent>();
            if (worldComp is not null)
            {
                long activeGen;
                SessionRole role;
                lock (_gate)
                {
                    activeGen = _activeSessionGeneration;
                    role = _sessionState.Snapshot.Role;
                }

                if (activeGen > 0 && role == SessionRole.Host && _sessionState.IsActiveSession(activeGen))
                {
                    TryAttachClientWorld(activeGen, entity);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Warn($"[SessionBridge] Error inspecting CoreScene entity: {ex.Message}");
        }
    }

    private long BeginManagedSessionLocked(Entity entity, SessionRole role)
    {
        if (_sessionEntityGenerations.ContainsKey(entity))
        {
            return _sessionEntityGenerations[entity];
        }

        EndActiveSessionLocked($"Replaced by new {role} session");
        long gen = _sessionState.BeginSession(role);
        _activeSessionGeneration = gen;
        _activeSessionEntity = entity;
        _sessionEntityGenerations[entity] = gen;
        _probes.ClearForGeneration(gen);
        ApplyMultiplayerPauseSettingLocked();
        _coreScene?.OnBeforeEntityRemoved.Add(entity, _onSessionEntityRemoved);
        return gen;
    }

    private void HandleHostEntityAdded(Entity entity, GameSessionHostComponent hostComp)
    {
        long gen;
        lock (_gate)
        {
            if (_sessionEntityGenerations.ContainsKey(entity))
            {
                return;
            }

            gen = BeginManagedSessionLocked(entity, SessionRole.Host);
            _sessionState.TryAdvance(gen, SessionLifecycleState.LoadingWorld);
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
            if (_sessionEntityGenerations.ContainsKey(entity))
            {
                return;
            }

            gen = BeginManagedSessionLocked(entity, SessionRole.Client);
            _sessionState.TryAdvance(gen, SessionLifecycleState.Handshaking);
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

    internal bool CanApplySessionCallback(long sessionGen, Entity sessionEntity)
    {
        lock (_gate)
        {
            return !_disposed &&
                   _activeSessionGeneration == sessionGen &&
                   ReferenceEquals(_activeSessionEntity, sessionEntity) &&
                   _sessionState.IsActiveSession(sessionGen);
        }
    }

    internal void OnHostedSessionReady(long sessionGen, Entity hostEntity, IHostedGameSession hostedSession)
    {
        if (!CanApplySessionCallback(sessionGen, hostEntity))
        {
            return;
        }

        JoinableSessionType targetVisibility = ParseVisibility(_config.DefaultLobbyVisibility);
        hostedSession.SetJoinableType(targetVisibility);
        hostedSession.SetJoinableMaxPlayers(_config.MaxPlayers);

        if (_sessionState.TryMarkLobbyReady(sessionGen, out bool becameFullyReady))
        {
            _logger.Info($"[SessionBridge] Lobby ready (SessionGen={sessionGen}, Visibility={targetVisibility}, MaxPlayers={_config.MaxPlayers}, FullyReady={becameFullyReady}).");
        }
    }

    private void OnClientSessionReady(long sessionGen, Entity clientEntity)
    {
        if (!CanApplySessionCallback(sessionGen, clientEntity))
        {
            return;
        }

        if (_sessionState.TryMarkLobbyReady(sessionGen, out bool becameFullyReady))
        {
            _logger.Info($"[SessionBridge] Client lobby/connection ready (SessionGen={sessionGen}, FullyReady={becameFullyReady}).");
        }

        TryAttachClientWorld(sessionGen, clientEntity);
    }

    private void TryAttachClientWorld(long sessionGen, Entity clientWorldEntity)
    {
        if (!_sessionState.IsActiveSession(sessionGen))
        {
            return;
        }

        WorldSessionComponent? worldSession = clientWorldEntity.TryGet<WorldSessionComponent>();
        Keen.VRage.Core.Game.Systems.Session? ownedSession = worldSession?.OwnedSession;
        if (ownedSession is null)
        {
            return;
        }

        ClientPlayersSessionComponent? players = ownedSession.SessionComponents.Get<ClientPlayersSessionComponent>();
        if (players is null)
        {
            return;
        }

        lock (_gate)
        {
            if (!_sessionState.IsActiveSession(sessionGen) || _activeSessionGeneration != sessionGen)
            {
                return;
            }

            if (_trackedPlayersEntity != players.Entity)
            {
                DetachPlayersSignalLocked();
                _trackedPlayersEntity = players.Entity;
                _localPlayerChangedHandler = _ => OnLocalPlayerChanged(sessionGen, players);
                ClientPlayersSessionComponent.LocalPlayerChangedSignal.Subscribe(players.Entity, _localPlayerChangedHandler);
                _logger.Info($"[SessionBridge] Subscribed to LocalPlayerChangedSignal (SessionGen={sessionGen}).");
            }
        }

        if (players.LocalPlayerController is not null)
        {
            OnLocalPlayerChanged(sessionGen, players);
        }
    }

    private void OnLocalPlayerChanged(long sessionGen, ClientPlayersSessionComponent players)
    {
        if (!_sessionState.IsActiveSession(sessionGen))
        {
            return;
        }

        Entity? controllerEntity = players.LocalPlayerController?.Entity;
        if (controllerEntity is null)
        {
            return;
        }

        lock (_gate)
        {
            if (!_sessionState.IsActiveSession(sessionGen) || _activeSessionGeneration != sessionGen)
            {
                return;
            }

            if (_trackedControllerEntity != controllerEntity)
            {
                DetachControlTrackingLocked();
                _trackedControllerEntity = controllerEntity;
                _possessionChangedHandler = (_, controllable, isPossessed) =>
                {
                    if (!isPossessed || !_sessionState.IsActiveSession(sessionGen))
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
                _logger.Info($"[SessionBridge] Bound LocalPlayerController (SessionGen={sessionGen}).");
            }
        }

        if (_sessionState.TryMarkLocalPlayerReady(sessionGen, out bool becameFullyReady))
        {
            _logger.Info($"[SessionBridge] Local player ready (SessionGen={sessionGen}, FullyReady={becameFullyReady}).");
        }
    }

    private void OnSessionEntityRemoved(Entity entity)
    {
        lock (_gate)
        {
            if (!_sessionEntityGenerations.TryGetValue(entity, out long removedGen))
            {
                return;
            }

            _sessionEntityGenerations.Remove(entity);
            _coreScene?.OnBeforeEntityRemoved.Remove(entity, _onSessionEntityRemoved);

            // Only end the active session if this removed entity owns the active generation.
            if (removedGen == _activeSessionGeneration && ReferenceEquals(entity, _activeSessionEntity))
            {
                EndActiveSessionLocked($"Session entity removed (SessionGen={removedGen})");
            }
            else
            {
                _logger.Info($"[SessionBridge] Ignored removal of superseded session entity (RemovedGen={removedGen}, ActiveGen={_activeSessionGeneration}).");
            }
        }
    }

    private void EndActiveSessionLocked(string reason)
    {
        DetachControlTrackingLocked();
        DetachPlayersSignalLocked();
        RestorePauseSettingLocked();

        if (_activeSessionGeneration > 0)
        {
            long gen = _activeSessionGeneration;
            _activeSessionGeneration = 0;
            _activeSessionEntity = null;
            if (_sessionState.EndSession(gen))
            {
                _logger.Info($"[SessionBridge] Session ended (SessionGen={gen}, Reason={reason}).");
            }
        }
    }

    private void DetachPlayersSignalLocked()
    {
        if (_trackedPlayersEntity is not null && _localPlayerChangedHandler is not null)
        {
            ClientPlayersSessionComponent.LocalPlayerChangedSignal.Unsubscribe(_trackedPlayersEntity, _localPlayerChangedHandler);
        }
        _trackedPlayersEntity = null;
        _localPlayerChangedHandler = null;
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

                foreach (Entity entity in _sessionEntityGenerations.Keys)
                {
                    _coreScene.OnBeforeEntityRemoved.Remove(entity, _onSessionEntityRemoved);
                }
                _sessionEntityGenerations.Clear();
                _coreScene = null;
            }

            EndActiveSessionLocked("Plugin disposed");
        }
    }
}
