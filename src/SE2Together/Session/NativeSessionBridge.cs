using System;
using System.Collections.Generic;
using System.Threading;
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
/// GameSessionHostComponent / GameSessionClientComponent, lobby visibility, join code tracking,
/// local player binding, and possession changes.
/// </summary>
public sealed class NativeSessionBridge : IDisposable
{
    private const int MaxJoinCodePollTicks = 24;
    private const int JoinCodePollIntervalMs = 250;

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
    private IHostedGameSession? _activeHostedSession;
    private Timer? _joinCodePollTimer;
    private int _joinCodePollCount;

    private HostLobbySnapshot _lobbySnapshot = HostLobbySnapshot.Empty;

    private Entity? _trackedPlayersEntity;
    private ClientPlayersSessionComponent.LocalPlayerChangedSignal.ExternalApi? _localPlayerChangedHandler;

    private Entity? _trackedControllerEntity;
    private PlayerControllerComponent.PossessionChangedSignal.ExternalApi? _possessionChangedHandler;

    private bool _disposed;

    public SessionStateTracker State => _sessionState;
    public DistanceProbeCollector Probes => _probes;

    public HostLobbySnapshot LobbySnapshot
    {
        get { lock (_gate) { return _lobbySnapshot; } }
    }

    public event Action<HostLobbySnapshot>? HostLobbyChanged;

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

        _logger.Info($"[SessionBridge] Enabled GameFeatureConfig.MultiplayerEnabled={GameFeatureConfig.MultiplayerEnabled}, MaxPlayers={coreConfig.MaxPlayers}");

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

    public bool TryInviteSteamFriend(out string statusMessage)
    {
        HostLobbySnapshot snap = LobbySnapshot;
        if (snap.Role != SessionRole.Host || !_sessionState.IsActiveSession(snap.SessionGeneration))
        {
            statusMessage = "Keine aktive Host-Sitzung für Steam-Einladung vorhanden.";
            return false;
        }

        if (!snap.IsLobby || !snap.HasValidSteamLobbyId)
        {
            statusMessage = "Keine gültige Steam-Lobby vorhanden (Offline-/Dummy-Sitzung).";
            return false;
        }

        bool ok = SteamInviteAdapter.TryOpenInviteOverlay(snap.SteamLobbyId, out statusMessage);
        _logger.Info($"[SessionBridge] Steam invite requested (SessionGen={snap.SessionGeneration}, LobbyId={snap.SteamLobbyId}, Ok={ok}): {statusMessage}");
        return ok;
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

        PublishLobbySnapshotLocked(new HostLobbySnapshot(
            SessionGeneration: gen,
            Role: role,
            Phase: HostLobbyPhase.CreatingSession,
            SessionTypeName: "pending",
            IsLobby: false,
            HasValidSteamLobbyId: false,
            SteamLobbyId: 0,
            JoinCodeDisplay: null,
            EffectiveVisibility: _config.DefaultLobbyVisibility,
            MaxPlayers: _config.MaxPlayers,
            StatusMessage: role == SessionRole.Host
                ? "Host-Sitzung wird erstellt..."
                : "Verbinde mit Host-Sitzung..."));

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

        _logger.Info($"[SessionBridge] Host session started (SessionGen={gen}, Entity='{entity.DebugName}', MultiplayerEnabled={GameFeatureConfig.MultiplayerEnabled}).");
        ObserveTask(
            ((IHostedGameSessionProvider)hostComp).HostedGameSession,
            hostedSession => OnHostedSessionReady(gen, entity, hostedSession),
            ex =>
            {
                if (_sessionState.TryFault(gen, ex.Message))
                {
                    lock (_gate)
                    {
                        if (_activeSessionGeneration == gen)
                        {
                            PublishLobbySnapshotLocked(new HostLobbySnapshot(
                                gen, SessionRole.Host, HostLobbyPhase.Faulted, "error", false, false, 0, null,
                                _config.DefaultLobbyVisibility, _config.MaxPlayers, $"Host-Sitzung fehlgeschlagen: {ex.Message}"));
                        }
                    }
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
            joinedSession => OnClientSessionReady(gen, entity, joinedSession),
            ex =>
            {
                if (_sessionState.TryFault(gen, ex.Message))
                {
                    lock (_gate)
                    {
                        if (_activeSessionGeneration == gen)
                        {
                            PublishLobbySnapshotLocked(new HostLobbySnapshot(
                                gen, SessionRole.Client, HostLobbyPhase.Faulted, "error", false, false, 0, null,
                                _config.DefaultLobbyVisibility, _config.MaxPlayers, $"Client-Verbindung fehlgeschlagen: {ex.Message}"));
                        }
                    }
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
        bool isLobby = hostedSession.IsLobby;
        bool hasLobbyId = SteamInviteAdapter.TryExtractSteamLobbyId(hostedSession, out ulong steamLobbyId, out string sessionTypeName);

        if (!isLobby)
        {
            lock (_gate)
            {
                if (!CanApplySessionCallback(sessionGen, hostEntity)) return;
                PublishLobbySnapshotLocked(new HostLobbySnapshot(
                    SessionGeneration: sessionGen,
                    Role: SessionRole.Host,
                    Phase: HostLobbyPhase.DummyOrOffline,
                    SessionTypeName: sessionTypeName,
                    IsLobby: false,
                    HasValidSteamLobbyId: false,
                    SteamLobbyId: 0,
                    JoinCodeDisplay: null,
                    EffectiveVisibility: targetVisibility.ToString(),
                    MaxPlayers: _config.MaxPlayers,
                    StatusMessage: $"Keine Steam-Lobby aktiv (Typ={sessionTypeName}, MultiplayerEnabled={GameFeatureConfig.MultiplayerEnabled}). Prüfe Steam und starte die Welt neu."));
            }
            _logger.Warn($"[SessionBridge] Hosted session is NOT a real lobby (SessionGen={sessionGen}, Type={sessionTypeName}, IsLobby={isLobby}, MultiplayerEnabled={GameFeatureConfig.MultiplayerEnabled}).");
            return;
        }

        hostedSession.SetJoinableType(targetVisibility);
        hostedSession.SetJoinableMaxPlayers(_config.MaxPlayers);

        string? codeDisplay = hostedSession.JoinCode?.ToDisplayString();
        HostLobbyPhase phase = string.IsNullOrEmpty(codeDisplay) ? HostLobbyPhase.WaitingForCode : HostLobbyPhase.Ready;

        lock (_gate)
        {
            if (!CanApplySessionCallback(sessionGen, hostEntity)) return;
            _activeHostedSession = hostedSession;
            _joinCodePollCount = 0;

            PublishLobbySnapshotLocked(new HostLobbySnapshot(
                SessionGeneration: sessionGen,
                Role: SessionRole.Host,
                Phase: phase,
                SessionTypeName: sessionTypeName,
                IsLobby: true,
                HasValidSteamLobbyId: hasLobbyId,
                SteamLobbyId: steamLobbyId,
                JoinCodeDisplay: codeDisplay,
                EffectiveVisibility: targetVisibility.ToString(),
                MaxPlayers: _config.MaxPlayers,
                StatusMessage: phase == HostLobbyPhase.Ready
                    ? "Steam-Lobby und Beitrittscode aktiv"
                    : "Steam-Lobby aktiv, warte auf Beitrittscode..."));

            if (phase == HostLobbyPhase.WaitingForCode)
            {
                StartJoinCodePollLocked(sessionGen, hostEntity);
            }
        }

        if (_sessionState.TryMarkLobbyReady(sessionGen, out bool becameFullyReady))
        {
            _logger.Info($"[SessionBridge] Hosted lobby ready (SessionGen={sessionGen}, Type={sessionTypeName}, IsLobby={isLobby}, HasSteamLobbyId={hasLobbyId}, JoinCode={codeDisplay ?? "pending"}, Visibility={targetVisibility}, MaxPlayers={_config.MaxPlayers}, FullyReady={becameFullyReady}).");
        }
    }

    internal void PollJoinCodeOnceForTest()
    {
        OnJoinCodePollTick();
    }

    private void StartJoinCodePollLocked(long sessionGen, Entity hostEntity)
    {
        _joinCodePollTimer?.Dispose();
        _joinCodePollTimer = new Timer(_ => OnJoinCodePollTick(), null, JoinCodePollIntervalMs, JoinCodePollIntervalMs);
    }

    private void OnJoinCodePollTick()
    {
        HostLobbySnapshot? updated = null;
        bool stopTimer = false;

        lock (_gate)
        {
            if (_disposed || _activeHostedSession is null || _activeSessionEntity is null ||
                !_sessionState.IsActiveSession(_activeSessionGeneration))
            {
                stopTimer = true;
            }
            else
            {
                string? codeDisplay = _activeHostedSession.JoinCode?.ToDisplayString();
                if (!string.IsNullOrEmpty(codeDisplay))
                {
                    stopTimer = true;
                    updated = _lobbySnapshot with
                    {
                        Phase = HostLobbyPhase.Ready,
                        JoinCodeDisplay = codeDisplay,
                        StatusMessage = "Steam-Lobby und Beitrittscode aktiv"
                    };
                    PublishLobbySnapshotLocked(updated);
                }
                else if (++_joinCodePollCount >= MaxJoinCodePollTicks)
                {
                    stopTimer = true;
                    updated = _lobbySnapshot with
                    {
                        Phase = HostLobbyPhase.WaitingForCode,
                        StatusMessage = _lobbySnapshot.HasValidSteamLobbyId
                            ? "Steam-Lobby aktiv; Beitrittscode noch nicht vergeben (Einladung über Steam möglich)"
                            : "Beitrittscode noch nicht vergeben"
                    };
                    PublishLobbySnapshotLocked(updated);
                }
            }

            if (stopTimer)
            {
                _joinCodePollTimer?.Dispose();
                _joinCodePollTimer = null;
            }
        }

        if (updated is not null && !string.IsNullOrEmpty(updated.JoinCodeDisplay))
        {
            _logger.Info($"[SessionBridge] Delayed JoinCode became available (SessionGen={updated.SessionGeneration}, JoinCode={updated.JoinCodeDisplay}).");
        }
    }

    private void OnClientSessionReady(long sessionGen, Entity clientEntity, IGameSession joinedSession)
    {
        if (!CanApplySessionCallback(sessionGen, clientEntity))
        {
            return;
        }

        string sessionTypeName = joinedSession?.GetType().Name ?? "unknown";
        string? codeDisplay = joinedSession?.JoinCode?.ToDisplayString();

        lock (_gate)
        {
            if (!CanApplySessionCallback(sessionGen, clientEntity)) return;
            PublishLobbySnapshotLocked(new HostLobbySnapshot(
                SessionGeneration: sessionGen,
                Role: SessionRole.Client,
                Phase: HostLobbyPhase.Ready,
                SessionTypeName: sessionTypeName,
                IsLobby: joinedSession?.IsLobby ?? false,
                HasValidSteamLobbyId: false,
                SteamLobbyId: 0,
                JoinCodeDisplay: codeDisplay,
                EffectiveVisibility: "Client",
                MaxPlayers: _config.MaxPlayers,
                StatusMessage: "Mit Host-Sitzung verbunden"));
        }

        if (_sessionState.TryMarkLobbyReady(sessionGen, out bool becameFullyReady))
        {
            _logger.Info($"[SessionBridge] Client connection ready (SessionGen={sessionGen}, Type={sessionTypeName}, FullyReady={becameFullyReady}).");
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
        _joinCodePollTimer?.Dispose();
        _joinCodePollTimer = null;
        _activeHostedSession = null;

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

        PublishLobbySnapshotLocked(HostLobbySnapshot.Empty);
    }

    private void PublishLobbySnapshotLocked(HostLobbySnapshot snapshot)
    {
        _lobbySnapshot = snapshot;
        Action<HostLobbySnapshot>? handler = HostLobbyChanged;
        if (handler is not null)
        {
            // Invoke outside lock via threadpool or directly? Snapshot is immutable; invoke safely via ThreadPool to prevent UI lock inversion.
            System.Threading.ThreadPool.QueueUserWorkItem(_ => handler.Invoke(snapshot));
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

    private static void ObserveTask<T>(Keen.VRage.Library.Threading.Task<T> task, Action<T> onSuccess, Action<Exception> onError)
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
