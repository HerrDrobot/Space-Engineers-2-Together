using System;
using System.Collections.Generic;

namespace SE2Together.Distribution;

public enum UpdateChannel
{
    Stable = 0,
    Alpha = 1
}

/// <summary>
/// SemVer 2.0 parser and comparator supporting prerelease tags like alpha.9 vs alpha.10.
/// </summary>
public readonly struct SemVerVersion : IComparable<SemVerVersion>, IEquatable<SemVerVersion>
{
    public int Major { get; }
    public int Minor { get; }
    public int Patch { get; }
    public string PreRelease { get; }
    public string Raw { get; }

    public bool IsPreRelease => !string.IsNullOrEmpty(PreRelease);
    public UpdateChannel Channel => IsPreRelease ? UpdateChannel.Alpha : UpdateChannel.Stable;

    private SemVerVersion(int major, int minor, int patch, string preRelease, string raw)
    {
        Major = major;
        Minor = minor;
        Patch = patch;
        PreRelease = preRelease;
        Raw = raw;
    }

    public static bool TryParse(string? input, out SemVerVersion version)
    {
        version = default;
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        string trimmed = input.Trim();
        if (trimmed.StartsWith("v", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed.Substring(1);
        }

        int plusIdx = trimmed.IndexOf('+');
        string withoutBuild = plusIdx >= 0 ? trimmed.Substring(0, plusIdx) : trimmed;

        int dashIdx = withoutBuild.IndexOf('-');
        string corePart = dashIdx >= 0 ? withoutBuild.Substring(0, dashIdx) : withoutBuild;
        string prePart = dashIdx >= 0 ? withoutBuild.Substring(dashIdx + 1) : string.Empty;

        string[] coreSegs = corePart.Split('.');
        if (coreSegs.Length != 3 ||
            !int.TryParse(coreSegs[0], out int major) || major < 0 ||
            !int.TryParse(coreSegs[1], out int minor) || minor < 0 ||
            !int.TryParse(coreSegs[2], out int patch) || patch < 0)
        {
            return false;
        }

        if (dashIdx >= 0 && string.IsNullOrWhiteSpace(prePart))
        {
            return false;
        }

        version = new SemVerVersion(major, minor, patch, prePart, trimmed);
        return true;
    }

    public static SemVerVersion Parse(string input)
    {
        if (!TryParse(input, out SemVerVersion v))
        {
            throw new FormatException($"Invalid SemVer version: '{input}'.");
        }
        return v;
    }

    public static UpdateChannel ParseChannel(string? channel)
    {
        return string.Equals(channel?.Trim(), "stable", StringComparison.OrdinalIgnoreCase)
            ? UpdateChannel.Stable
            : UpdateChannel.Alpha;
    }

    public int CompareTo(SemVerVersion other)
    {
        int c = Major.CompareTo(other.Major);
        if (c != 0) return c;
        c = Minor.CompareTo(other.Minor);
        if (c != 0) return c;
        c = Patch.CompareTo(other.Patch);
        if (c != 0) return c;

        if (!IsPreRelease && !other.IsPreRelease) return 0;
        if (!IsPreRelease) return 1;
        if (!other.IsPreRelease) return -1;

        string[] left = PreRelease.Split('.');
        string[] right = other.PreRelease.Split('.');
        int count = Math.Min(left.Length, right.Length);

        for (int i = 0; i < count; i++)
        {
            bool leftNum = int.TryParse(left[i], out int li);
            bool rightNum = int.TryParse(right[i], out int ri);

            if (leftNum && rightNum)
            {
                int nc = li.CompareTo(ri);
                if (nc != 0) return nc;
            }
            else if (leftNum != rightNum)
            {
                // Numeric identifiers always have lower precedence than non-numeric identifiers in SemVer 2.0.
                return leftNum ? -1 : 1;
            }
            else
            {
                int sc = string.CompareOrdinal(left[i], right[i]);
                if (sc != 0) return sc;
            }
        }

        return left.Length.CompareTo(right.Length);
    }

    public bool Equals(SemVerVersion other) => CompareTo(other) == 0;
    public override bool Equals(object? obj) => obj is SemVerVersion other && Equals(other);
    public override int GetHashCode() => HashCode.Combine(Major, Minor, Patch, PreRelease);
    public override string ToString() => Raw;

    public static bool operator <(SemVerVersion left, SemVerVersion right) => left.CompareTo(right) < 0;
    public static bool operator >(SemVerVersion left, SemVerVersion right) => left.CompareTo(right) > 0;
    public static bool operator <=(SemVerVersion left, SemVerVersion right) => left.CompareTo(right) <= 0;
    public static bool operator >=(SemVerVersion left, SemVerVersion right) => left.CompareTo(right) >= 0;
}
