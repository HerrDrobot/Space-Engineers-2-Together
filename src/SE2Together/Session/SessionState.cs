using System;
using System.Threading;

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
/// </summary>
public sealed class SessionStateTracker
{
    private readonly object _gate = new();
    private long _sessionGeneration;
    private long _controlGeneration;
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
        lock (_gate)
        {
            _sessionGeneration++;
            _controlGeneration++;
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
            if (_sessionGeneration != expectedGeneration)
            {
                return false;
            }
            if (_lifecycle == SessionLifecycleState.Disconnecting || _lifecycle == SessionLifecycleState.Disconnected)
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
            if (_sessionGeneration != expectedSessionGeneration)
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
            if (_sessionGeneration != expectedGeneration)
            {
                return false;
            }

            _lifecycle = SessionLifecycleState.Faulted;
            _lastError = error;
            return true;
        }
    }

    public void EndSession(long expectedGeneration)
    {
        lock (_gate)
        {
            if (_sessionGeneration != expectedGeneration)
            {
                return;
            }

            _lifecycle = SessionLifecycleState.Disconnected;
            _role = SessionRole.None;
            _controlGeneration++;
        }
    }
}
