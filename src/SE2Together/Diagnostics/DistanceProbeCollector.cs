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
/// Bounded, sequence- and generation-correlated diagnostic probe for investigating
/// distance-dependent input/camera delay (e.g. 6 km -> 200 m -> 100 m -> 6 km).
/// </summary>
public sealed class DistanceProbeCollector
{
    private sealed class OpenInputEntry
    {
        public long Sequence;
        public long SessionGeneration;
        public long ControlGeneration;
        public ControlContextKind Mode;
        public long InputStartTimestamp;
        public bool ControlConsumed;
        public bool PitchConsumed;
        public bool YawConsumed;
        public double? ControlDelayMs;
        public double? PitchDelayMs;
        public double? YawDelayMs;
    }

    private const int MaxOpenInputs = 64;
    private const int MaxSnapshots = 256;

    private readonly object _gate = new();
    private readonly Queue<OpenInputEntry> _openInputs = new();
    private readonly Queue<DistanceProbeSample> _samples = new();
    private long _nextSequence;

    public long RecordInputStart(long sessionGeneration, long controlGeneration, ControlContextKind mode, long? timestampOverride = null)
    {
        lock (_gate)
        {
            long seq = ++_nextSequence;
            while (_openInputs.Count >= MaxOpenInputs)
            {
                _openInputs.Dequeue();
            }

            _openInputs.Enqueue(new OpenInputEntry
            {
                Sequence = seq,
                SessionGeneration = sessionGeneration,
                ControlGeneration = controlGeneration,
                Mode = mode,
                InputStartTimestamp = timestampOverride ?? Stopwatch.GetTimestamp()
            });

            return seq;
        }
    }

    public double? MarkControlApplied(long sessionGeneration, long controlGeneration, long? timestampOverride = null)
    {
        long now = timestampOverride ?? Stopwatch.GetTimestamp();
        lock (_gate)
        {
            foreach (OpenInputEntry entry in _openInputs)
            {
                if (entry.SessionGeneration == sessionGeneration &&
                    entry.ControlGeneration == controlGeneration &&
                    !entry.ControlConsumed)
                {
                    entry.ControlConsumed = true;
                    entry.ControlDelayMs = ElapsedMs(entry.InputStartTimestamp, now);
                    return entry.ControlDelayMs;
                }
            }
            return null;
        }
    }

    public double? MarkCameraPitchApplied(long sessionGeneration, long controlGeneration, long? timestampOverride = null)
    {
        long now = timestampOverride ?? Stopwatch.GetTimestamp();
        lock (_gate)
        {
            foreach (OpenInputEntry entry in _openInputs)
            {
                if (entry.SessionGeneration == sessionGeneration &&
                    entry.ControlGeneration == controlGeneration &&
                    !entry.PitchConsumed)
                {
                    entry.PitchConsumed = true;
                    entry.PitchDelayMs = ElapsedMs(entry.InputStartTimestamp, now);
                    PruneCompletedLocked();
                    return entry.PitchDelayMs;
                }
            }
            return null;
        }
    }

    public double? MarkCameraYawApplied(long sessionGeneration, long controlGeneration, long? timestampOverride = null)
    {
        long now = timestampOverride ?? Stopwatch.GetTimestamp();
        lock (_gate)
        {
            foreach (OpenInputEntry entry in _openInputs)
            {
                if (entry.SessionGeneration == sessionGeneration &&
                    entry.ControlGeneration == controlGeneration &&
                    !entry.YawConsumed)
                {
                    entry.YawConsumed = true;
                    entry.YawDelayMs = ElapsedMs(entry.InputStartTimestamp, now);
                    PruneCompletedLocked();
                    return entry.YawDelayMs;
                }
            }
            return null;
        }
    }

    public void RecordSnapshot(DistanceProbeSample sample)
    {
        lock (_gate)
        {
            while (_samples.Count >= MaxSnapshots)
            {
                _samples.Dequeue();
            }
            _samples.Enqueue(sample);
        }
    }

    public IReadOnlyList<DistanceProbeSample> GetRecentSnapshots()
    {
        lock (_gate)
        {
            return _samples.ToArray();
        }
    }

    public void ClearForGeneration(long newSessionGeneration)
    {
        lock (_gate)
        {
            _openInputs.Clear();
        }
    }

    private void PruneCompletedLocked()
    {
        while (_openInputs.Count > 0)
        {
            OpenInputEntry head = _openInputs.Peek();
            if (head.ControlConsumed && head.PitchConsumed && head.YawConsumed)
            {
                _openInputs.Dequeue();
            }
            else
            {
                break;
            }
        }
    }

    private static double ElapsedMs(long startTimestamp, long endTimestamp)
    {
        return Math.Max(0.0, (endTimestamp - startTimestamp) * 1000.0 / Stopwatch.Frequency);
    }
}
