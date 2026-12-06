using System;

namespace SE2Together.Session;

public enum SessionLifecycleState
{
    Disconnected = 0,
    Connecting = 1,
    Handshaking = 2,
    LobbyReady = 3,
    LoadingWorld = 4,
    Ready = 5,
    Disconnecting = 6,
    Faulted = 7
}

public enum SessionRole
{
    None = 0,
    Host = 1,
    Client = 2
}

public readonly record struct SessionSnapshot(
    long SessionGeneration,
    long ControlGeneration,
    SessionLifecycleState Lifecycle,
    SessionRole Role,
    bool IsActive,
    bool IsLobbyReady,
    bool IsLocalPlayerReady,
    string? LastError);

/// <summary>
/// Thread-safe, generation-tracked session lifecycle state.
/// Ended or faulted session tokens are irrevocably invalidated so late callbacks cannot revive them
/// or trigger side effects.
/// </summary>
public sealed class SessionStateTracker
{
    private readonly object _gate = new();
    private long _sessionGeneration;
    private long _controlGeneration;
    private bool _activeSessionOpen;
    private bool _lobbyReady;
    private bool _localPlayerReady;
    private SessionLifecycleState _lifecycle = SessionLifecycleState.Disconnected;
    private SessionRole _role = SessionRole.None;
    private string? _lastError;

    public SessionSnapshot Snapshot
    {
        get
        {
            lock (_gate)
            {
                return new SessionSnapshot(
                    _sessionGeneration,
                    _controlGeneration,
                    _lifecycle,
                    _role,
                    _activeSessionOpen,
                    _lobbyReady,
                    _localPlayerReady,
                    _lastError);
            }
        }
    }

    public bool IsActiveSession(long expectedGeneration)
    {
        lock (_gate)
        {
            return _activeSessionOpen &&
                   _sessionGeneration == expectedGeneration &&
                   _lifecycle is not (SessionLifecycleState.Disconnected or SessionLifecycleState.Faulted or SessionLifecycleState.Disconnecting);
        }
    }

    public long BeginSession(SessionRole role)
    {
        if (role == SessionRole.None)
        {
            throw new ArgumentException("Session role must be Host or Client.", nameof(role));
        }

        lock (_gate)
        {
            _sessionGeneration++;
            _controlGeneration++;
            _activeSessionOpen = true;
            _lobbyReady = false;
            _localPlayerReady = false;
            _role = role;
            _lifecycle = SessionLifecycleState.Connecting;
            _lastError = null;
            return _sessionGeneration;
        }
    }

    public bool TryAdvance(long expectedGeneration, SessionLifecycleState nextState)
    {
        lock (_gate)
        {
            if (!_activeSessionOpen || _sessionGeneration != expectedGeneration)
            {
                return false;
            }

            if (nextState == SessionLifecycleState.Ready && (!_lobbyReady || !_localPlayerReady))
            {
                return false;
            }

            if (!IsValidTransition(_lifecycle, nextState))
            {
                return false;
            }

            _lifecycle = nextState;
            return true;
        }
    }

    public bool TryMarkLobbyReady(long expectedGeneration, out bool becameFullyReady)
    {
        becameFullyReady = false;
        lock (_gate)
        {
            if (!IsActiveSessionLocked(expectedGeneration))
            {
                return false;
            }

            if (_lobbyReady)
            {
                return false;
            }

            _lobbyReady = true;
            if (_localPlayerReady)
            {
                _lifecycle = SessionLifecycleState.Ready;
                becameFullyReady = true;
            }
            else if (_lifecycle is SessionLifecycleState.Connecting or SessionLifecycleState.Handshaking)
            {
                _lifecycle = SessionLifecycleState.LobbyReady;
            }

            return true;
        }
    }

    public bool TryMarkLocalPlayerReady(long expectedGeneration, out bool becameFullyReady)
    {
        becameFullyReady = false;
        lock (_gate)
        {
            if (!IsActiveSessionLocked(expectedGeneration))
            {
                return false;
            }

            if (_localPlayerReady)
            {
                return false;
            }

            _localPlayerReady = true;
            if (_lobbyReady)
            {
                _lifecycle = SessionLifecycleState.Ready;
                becameFullyReady = true;
            }
            else if (_lifecycle is SessionLifecycleState.Connecting or SessionLifecycleState.Handshaking)
            {
                _lifecycle = SessionLifecycleState.LoadingWorld;
            }

            return true;
        }
    }

    public long IncrementControlGeneration(long expectedSessionGeneration)
    {
        lock (_gate)
        {
            if (!IsActiveSessionLocked(expectedSessionGeneration))
            {
                return -1;
            }

            return ++_controlGeneration;
        }
    }

    public bool TryFault(long expectedGeneration, string error)
    {
        lock (_gate)
        {
            if (!_activeSessionOpen || _sessionGeneration != expectedGeneration)
            {
                return false;
            }

            _activeSessionOpen = false;
            _lobbyReady = false;
            _localPlayerReady = false;
            _lifecycle = SessionLifecycleState.Faulted;
            _lastError = error;
            return true;
        }
    }

    public bool EndSession(long expectedGeneration)
    {
        lock (_gate)
        {
            if (!_activeSessionOpen || _sessionGeneration != expectedGeneration)
            {
                return false;
            }

            _activeSessionOpen = false;
            _lobbyReady = false;
            _localPlayerReady = false;
            _lifecycle = SessionLifecycleState.Disconnected;
            _role = SessionRole.None;
            _controlGeneration++;
            return true;
        }
    }

    private bool IsActiveSessionLocked(long expectedGeneration)
    {
        return _activeSessionOpen &&
               _sessionGeneration == expectedGeneration &&
               _lifecycle is not (SessionLifecycleState.Disconnected or SessionLifecycleState.Faulted or SessionLifecycleState.Disconnecting);
    }

    private static bool IsValidTransition(SessionLifecycleState current, SessionLifecycleState next)
    {
        if (current == next)
        {
            return true;
        }

        return (current, next) switch
        {
            (SessionLifecycleState.Connecting, SessionLifecycleState.Handshaking) => true,
            (SessionLifecycleState.Connecting, SessionLifecycleState.LobbyReady) => true,
            (SessionLifecycleState.Connecting, SessionLifecycleState.LoadingWorld) => true,
            (SessionLifecycleState.Connecting, SessionLifecycleState.Disconnecting) => true,
            (SessionLifecycleState.Handshaking, SessionLifecycleState.LobbyReady) => true,
            (SessionLifecycleState.Handshaking, SessionLifecycleState.LoadingWorld) => true,
            (SessionLifecycleState.Handshaking, SessionLifecycleState.Disconnecting) => true,
            (SessionLifecycleState.LobbyReady, SessionLifecycleState.LoadingWorld) => true,
            (SessionLifecycleState.LobbyReady, SessionLifecycleState.Ready) => true,
            (SessionLifecycleState.LobbyReady, SessionLifecycleState.Disconnecting) => true,
            (SessionLifecycleState.LoadingWorld, SessionLifecycleState.Ready) => true,
            (SessionLifecycleState.LoadingWorld, SessionLifecycleState.Disconnecting) => true,
            (SessionLifecycleState.Ready, SessionLifecycleState.Disconnecting) => true,
            _ => false
        };
    }
}
