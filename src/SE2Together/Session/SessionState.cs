using System;
using System.Collections.Generic;

namespace SE2Together.Session;

public enum SessionLifecycleState
{
    Disconnected = 0,
    Connecting = 1,
    Handshaking = 2,
    LoadingWorld = 3,
    Ready = 4,
    Disconnecting = 5,
    Faulted = 6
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
    string? LastError);

/// <summary>
/// Thread-safe, generation-tracked session lifecycle state.
/// Ended or faulted session tokens are irrevocably invalidated so late callbacks cannot revive them.
/// </summary>
public sealed class SessionStateTracker
{
    private readonly object _gate = new();
    private long _sessionGeneration;
    private long _controlGeneration;
    private bool _activeSessionOpen;
    private SessionLifecycleState _lifecycle = SessionLifecycleState.Disconnected;
    private SessionRole _role = SessionRole.None;
    private string? _lastError;

    public SessionSnapshot Snapshot
    {
        get
        {
            lock (_gate)
            {
                return new SessionSnapshot(_sessionGeneration, _controlGeneration, _lifecycle, _role, _lastError);
            }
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

            if (!IsValidTransition(_lifecycle, nextState))
            {
                return false;
            }

            _lifecycle = nextState;
            return true;
        }
    }

    public long IncrementControlGeneration(long expectedSessionGeneration)
    {
        lock (_gate)
        {
            if (!_activeSessionOpen || _sessionGeneration != expectedSessionGeneration)
            {
                return -1;
            }

            if (_lifecycle is SessionLifecycleState.Disconnecting or SessionLifecycleState.Disconnected or SessionLifecycleState.Faulted)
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
            _lifecycle = SessionLifecycleState.Disconnected;
            _role = SessionRole.None;
            _controlGeneration++;
            return true;
        }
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
            (SessionLifecycleState.Connecting, SessionLifecycleState.LoadingWorld) => true,
            (SessionLifecycleState.Connecting, SessionLifecycleState.Ready) => true,
            (SessionLifecycleState.Connecting, SessionLifecycleState.Disconnecting) => true,
            (SessionLifecycleState.Handshaking, SessionLifecycleState.LoadingWorld) => true,
            (SessionLifecycleState.Handshaking, SessionLifecycleState.Ready) => true,
            (SessionLifecycleState.Handshaking, SessionLifecycleState.Disconnecting) => true,
            (SessionLifecycleState.LoadingWorld, SessionLifecycleState.Ready) => true,
            (SessionLifecycleState.LoadingWorld, SessionLifecycleState.Disconnecting) => true,
            (SessionLifecycleState.Ready, SessionLifecycleState.Disconnecting) => true,
            _ => false
        };
    }
}
