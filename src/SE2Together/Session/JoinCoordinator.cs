using System;
using System.Threading;
using System.Threading.Tasks;
using Keen.Game2.Simulation.RuntimeSystems;
using Keen.VRage.Core.Services.GameSessions;
using SE2Together.Core;

namespace SE2Together.Session;

public enum JoinPhase
{
    Idle = 0,
    Searching = 1,
    Connecting = 2,
    Succeeded = 3,
    Failed = 4
}

public sealed record JoinStateSnapshot(
    long Generation,
    JoinPhase Phase,
    bool IsBusy,
    string StatusMessage);

/// <summary>
/// Single-flight, generation-bound coordinator for joining via native SessionJoinCode.
/// Prevents duplicate LoadNetworkClientAsync calls and discards late/timed-out search results.
/// </summary>
public sealed class JoinCoordinator : IDisposable
{
    private readonly TogetherLogger _logger;
    private readonly object _gate = new();
    private long _generation;
    private bool _inFlight;
    private bool _disposed;
    private JoinStateSnapshot _state = new(0, JoinPhase.Idle, false, "Bereit für Beitritt");

    public event Action<JoinStateSnapshot>? StateChanged;

    public JoinStateSnapshot CurrentState
    {
        get { lock (_gate) { return _state; } }
    }

    public JoinCoordinator(TogetherLogger logger)
    {
        _logger = logger;
    }

    public void InvalidatePendingAttempts()
    {
        lock (_gate)
        {
            _generation++;
            _inFlight = false;
            SetStateLocked(new JoinStateSnapshot(_generation, JoinPhase.Idle, false, "Bereit für Beitritt"));
        }
    }

    public Task<JoinStateSnapshot> TryJoinByCodeAsync(
        string? rawCode,
        IGameSessionsService? sessionsService,
        IGameApp? gameApp,
        TimeSpan? searchTimeout = null)
    {
        if (sessionsService is null || gameApp is null)
        {
            return Task.FromResult(PublishImmediateFailure("Nativer Sitzungs-/Spieldienst nicht verfügbar."));
        }

        return TryJoinByCodeCoreAsync(
            rawCode,
            code => WrapVrageTask(sessionsService.TryFindSessionByCode(code)),
            sessionId => WrapVrageVoidTask(gameApp.LoadNetworkClientAsync(sessionId)),
            searchTimeout ?? TimeSpan.FromSeconds(15));
    }

    internal async Task<JoinStateSnapshot> TryJoinByCodeCoreAsync(
        string? rawCode,
        Func<SessionJoinCode, Task<GameSessionID?>> findSessionFunc,
        Func<GameSessionID, Task> loadClientFunc,
        TimeSpan searchTimeout)
    {
        string trimmed = rawCode?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(trimmed) || !SessionJoinCode.TryParse(trimmed.AsSpan(), out SessionJoinCode parsedCode))
        {
            return PublishImmediateFailure("Ungültiger Beitrittscode (z. B. ABCD-EFGH).");
        }

        long attemptGen;
        lock (_gate)
        {
            if (_disposed)
            {
                return _state;
            }
            if (_inFlight)
            {
                return _state;
            }

            _inFlight = true;
            attemptGen = ++_generation;
            SetStateLocked(new JoinStateSnapshot(attemptGen, JoinPhase.Searching, true, $"Suche Sitzung {parsedCode.ToDisplayString()}..."));
        }

        _logger.Info($"[JoinCoordinator] Searching session by code '{parsedCode.ToDisplayString()}' (Gen={attemptGen}).");

        try
        {
            Task<GameSessionID?> searchTask = findSessionFunc(parsedCode);
            Task completed = await Task.WhenAny(searchTask, Task.Delay(searchTimeout)).ConfigureAwait(false);

            if (completed != searchTask)
            {
                _logger.Warn($"[JoinCoordinator] Search timed out for '{parsedCode.ToDisplayString()}' (Gen={attemptGen}).");
                return CompleteAttempt(attemptGen, JoinPhase.Failed, "Zeitüberschreitung bei der Sitzungssuche.");
            }

            GameSessionID? sessionId = await searchTask.ConfigureAwait(false);
            if (!IsAttemptCurrent(attemptGen))
            {
                _logger.Info($"[JoinCoordinator] Discarded stale search result (Gen={attemptGen}).");
                return CurrentState;
            }

            if ((object?)sessionId is null)
            {
                _logger.Info($"[JoinCoordinator] No session found for code '{parsedCode.ToDisplayString()}' (Gen={attemptGen}).");
                return CompleteAttempt(attemptGen, JoinPhase.Failed, "Keine passende Sitzung für diesen Code gefunden.");
            }

            lock (_gate)
            {
                if (!IsAttemptCurrentLocked(attemptGen))
                {
                    return _state;
                }
                SetStateLocked(new JoinStateSnapshot(attemptGen, JoinPhase.Connecting, true, "Sitzung gefunden, verbinde..."));
            }

            _logger.Info($"[JoinCoordinator] Session found (Gen={attemptGen}); starting LoadNetworkClientAsync.");
            await loadClientFunc(sessionId).ConfigureAwait(false);

            if (!IsAttemptCurrent(attemptGen))
            {
                return CurrentState;
            }

            return CompleteAttempt(attemptGen, JoinPhase.Succeeded, "Verbindung gestartet.");
        }
        catch (Exception ex)
        {
            _logger.Warn($"[JoinCoordinator] Join failed (Gen={attemptGen}): {ex.Message}");
            return CompleteAttempt(attemptGen, JoinPhase.Failed, $"Beitritt fehlgeschlagen: {ex.Message}");
        }
    }

    private JoinStateSnapshot PublishImmediateFailure(string message)
    {
        lock (_gate)
        {
            if (_inFlight || _disposed)
            {
                return _state;
            }
            JoinStateSnapshot snap = new(_generation, JoinPhase.Failed, false, message);
            SetStateLocked(snap);
            return snap;
        }
    }

    private JoinStateSnapshot CompleteAttempt(long attemptGen, JoinPhase phase, string message)
    {
        lock (_gate)
        {
            if (!IsAttemptCurrentLocked(attemptGen))
            {
                return _state;
            }
            _inFlight = false;
            JoinStateSnapshot snap = new(attemptGen, phase, false, message);
            SetStateLocked(snap);
            return snap;
        }
    }

    private bool IsAttemptCurrent(long attemptGen)
    {
        lock (_gate) { return IsAttemptCurrentLocked(attemptGen); }
    }

    private bool IsAttemptCurrentLocked(long attemptGen) =>
        !_disposed && _generation == attemptGen;

    private void SetStateLocked(JoinStateSnapshot snapshot)
    {
        _state = snapshot;
        Action<JoinStateSnapshot>? handler = StateChanged;
        if (handler is not null)
        {
            ThreadPool.QueueUserWorkItem(_ => handler.Invoke(snapshot));
        }
    }

    private static Task<T> WrapVrageTask<T>(Keen.VRage.Library.Threading.Task<T> vrageTask)
    {
        TaskCompletionSource<T> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var awaiter = vrageTask.GetAwaiter();
        if (awaiter.IsCompleted)
        {
            try { tcs.SetResult(awaiter.GetResult()); }
            catch (OperationCanceledException) { tcs.SetCanceled(); }
            catch (Exception ex) { tcs.SetException(ex); }
            return tcs.Task;
        }

        awaiter.OnCompleted(() =>
        {
            try { tcs.SetResult(awaiter.GetResult()); }
            catch (OperationCanceledException) { tcs.SetCanceled(); }
            catch (Exception ex) { tcs.SetException(ex); }
        });
        return tcs.Task;
    }

    private static Task WrapVrageVoidTask(Keen.VRage.Library.Threading.Task vrageTask)
    {
        TaskCompletionSource<bool> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var awaiter = vrageTask.GetAwaiter();
        if (awaiter.IsCompleted)
        {
            try { awaiter.GetResult(); tcs.SetResult(true); }
            catch (OperationCanceledException) { tcs.SetCanceled(); }
            catch (Exception ex) { tcs.SetException(ex); }
            return tcs.Task;
        }

        awaiter.OnCompleted(() =>
        {
            try { awaiter.GetResult(); tcs.SetResult(true); }
            catch (OperationCanceledException) { tcs.SetCanceled(); }
            catch (Exception ex) { tcs.SetException(ex); }
        });
        return tcs.Task;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _generation++;
            _inFlight = false;
        }
    }
}
