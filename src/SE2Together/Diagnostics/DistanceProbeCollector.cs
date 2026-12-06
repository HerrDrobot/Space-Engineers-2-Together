using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace SE2Together.Diagnostics;

public enum ControlContextKind
{
    Unknown = 0,
    Character = 1,
    Jetpack = 2,
    Cockpit = 3
}

public sealed record DistanceProbeSample(
    DateTimeOffset TimestampUtc,
    long SessionGeneration,
    long ControlGeneration,
    string Role,
    string? LocalPlayerId,
    string? ControlledEntityId,
    ControlContextKind ControlMode,
    double? HostDistanceMeters,
    int? PingMs,
    bool? IsSimulated,
    string PhysicsMode,
    bool? ObserverBound,
    double? ControlApplyDelayMs,
    double? PitchApplyDelayMs,
    double? YawApplyDelayMs);

/// <summary>
/// Bounded, sequence-, entity-, and generation-correlated diagnostic collector.
/// Note: Live game hooks are not yet attached in 0.1.0-alpha.3; this collector provides
/// the verified correlation engine for upcoming live distance probes.
/// Hook contract for the 6-km live test: a newer Control confirmation must NOT discard an older
/// still-pending Pitch/Yaw camera phase; live hooks must track phase-independent sequences or
/// supersede only within the same completed phase.
/// </summary>
public sealed class DistanceProbeCollector
{
    private sealed class OpenInputEntry
    {
        public long Sequence;
        public long SessionGeneration;
        public long ControlGeneration;
        public string EntityId = string.Empty;
        public ControlContextKind Mode;
        public long InputStartTimestamp;
        public bool ControlConsumed;
        public bool PitchConsumed;
        public bool YawConsumed;
        public bool Superseded;
        public double? ControlDelayMs;
        public double? PitchDelayMs;
        public double? YawDelayMs;
    }

    private const int MaxOpenInputs = 64;
    private const int MaxSnapshots = 256;

    private readonly object _gate = new();
    private readonly List<OpenInputEntry> _openInputs = new();
    private readonly Queue<DistanceProbeSample> _samples = new();
    private long _activeSessionGeneration;
    private long _nextSequence;

    public long ActiveSessionGeneration
    {
        get
        {
            lock (_gate)
            {
                return _activeSessionGeneration;
            }
        }
    }

    public int OpenEntryCount
    {
        get
        {
            lock (_gate)
            {
                return _openInputs.Count;
            }
        }
    }

    public void ClearForGeneration(long newSessionGeneration)
    {
        lock (_gate)
        {
            _activeSessionGeneration = newSessionGeneration;
            _openInputs.Clear();
        }
    }

    public long RecordInputStart(
        long sessionGeneration,
        long controlGeneration,
        string entityId,
        ControlContextKind mode,
        long? timestampOverride = null)
    {
        if (string.IsNullOrEmpty(entityId))
        {
            return -1;
        }

        lock (_gate)
        {
            if (_activeSessionGeneration != 0 && sessionGeneration != _activeSessionGeneration)
            {
                return -1;
            }

            long seq = ++_nextSequence;
            while (_openInputs.Count >= MaxOpenInputs)
            {
                _openInputs.RemoveAt(0);
            }

            _openInputs.Add(new OpenInputEntry
            {
                Sequence = seq,
                SessionGeneration = sessionGeneration,
                ControlGeneration = controlGeneration,
                EntityId = entityId,
                Mode = mode,
                InputStartTimestamp = timestampOverride ?? Stopwatch.GetTimestamp()
            });

            return seq;
        }
    }

    public double? MarkControlApplied(
        long sessionGeneration,
        long controlGeneration,
        string entityId,
        long sequence,
        long? timestampOverride = null)
    {
        return MarkPhaseApplied(sessionGeneration, controlGeneration, entityId, sequence, Phase.Control, timestampOverride);
    }

    public double? MarkCameraPitchApplied(
        long sessionGeneration,
        long controlGeneration,
        string entityId,
        long sequence,
        long? timestampOverride = null)
    {
        return MarkPhaseApplied(sessionGeneration, controlGeneration, entityId, sequence, Phase.Pitch, timestampOverride);
    }

    public double? MarkCameraYawApplied(
        long sessionGeneration,
        long controlGeneration,
        string entityId,
        long sequence,
        long? timestampOverride = null)
    {
        return MarkPhaseApplied(sessionGeneration, controlGeneration, entityId, sequence, Phase.Yaw, timestampOverride);
    }

    private enum Phase { Control, Pitch, Yaw }

    private double? MarkPhaseApplied(
        long sessionGeneration,
        long controlGeneration,
        string entityId,
        long sequence,
        Phase phase,
        long? timestampOverride)
    {
        if (sequence <= 0 || string.IsNullOrEmpty(entityId))
        {
            return null;
        }

        long now = timestampOverride ?? Stopwatch.GetTimestamp();
        lock (_gate)
        {
            if (_activeSessionGeneration != 0 && sessionGeneration != _activeSessionGeneration)
            {
                return null;
            }

            OpenInputEntry? target = null;
            for (int i = 0; i < _openInputs.Count; i++)
            {
                OpenInputEntry candidate = _openInputs[i];
                if (candidate.Sequence == sequence &&
                    candidate.SessionGeneration == sessionGeneration &&
                    candidate.ControlGeneration == controlGeneration &&
                    string.Equals(candidate.EntityId, entityId, StringComparison.Ordinal) &&
                    !candidate.Superseded)
                {
                    target = candidate;
                    break;
                }
            }

            if (target is null)
            {
                return null;
            }

            double delay = ElapsedMs(target.InputStartTimestamp, now);
            switch (phase)
            {
                case Phase.Control:
                    if (target.ControlConsumed) return null;
                    target.ControlConsumed = true;
                    target.ControlDelayMs = delay;
                    break;
                case Phase.Pitch:
                    if (target.PitchConsumed) return null;
                    target.PitchConsumed = true;
                    target.PitchDelayMs = delay;
                    break;
                case Phase.Yaw:
                    if (target.YawConsumed) return null;
                    target.YawConsumed = true;
                    target.YawDelayMs = delay;
                    break;
            }

            // Mark any older uncompleted entries for the same entity/control generation as superseded
            // so overwritten input states do not stay open indefinitely.
            for (int i = 0; i < _openInputs.Count; i++)
            {
                OpenInputEntry older = _openInputs[i];
                if (older.Sequence < sequence &&
                    older.SessionGeneration == sessionGeneration &&
                    older.ControlGeneration == controlGeneration &&
                    string.Equals(older.EntityId, entityId, StringComparison.Ordinal))
                {
                    older.Superseded = true;
                }
            }

            PruneLocked();
            return delay;
        }
    }

    public bool RecordSnapshot(DistanceProbeSample sample)
    {
        lock (_gate)
        {
            if (_activeSessionGeneration != 0 && sample.SessionGeneration != _activeSessionGeneration)
            {
                return false;
            }

            while (_samples.Count >= MaxSnapshots)
            {
                _samples.Dequeue();
            }
            _samples.Enqueue(sample);
            return true;
        }
    }

    public IReadOnlyList<DistanceProbeSample> GetRecentSnapshots()
    {
        lock (_gate)
        {
            return _samples.ToArray();
        }
    }

    private void PruneLocked()
    {
        _openInputs.RemoveAll(e =>
            e.Superseded || (e.ControlConsumed && e.PitchConsumed && e.YawConsumed));
    }

    private static double ElapsedMs(long startTimestamp, long endTimestamp)
    {
        return Math.Max(0.0, (endTimestamp - startTimestamp) * 1000.0 / Stopwatch.Frequency);
    }
}
