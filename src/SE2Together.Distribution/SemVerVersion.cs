using System;
using System.Numerics;

namespace SE2Together.Distribution;

public enum UpdateChannel
{
    Stable = 0,
    Alpha = 1
}

/// <summary>
/// Strict SemVer 2.0 parser and comparator supporting prerelease tags (e.g. alpha.9 vs alpha.10)
/// and arbitrary-length numeric prerelease identifiers without integer overflow.
/// </summary>
public readonly struct SemVerVersion : IComparable<SemVerVersion>, IEquatable<SemVerVersion>
{
    public int Major { get; }
    public int Minor { get; }
    public int Patch { get; }
    public string PreRelease { get; }
    public string BuildMetadata { get; }
    public string Raw { get; }

    public bool IsPreRelease => !string.IsNullOrEmpty(PreRelease);
    public UpdateChannel Channel => IsPreRelease ? UpdateChannel.Alpha : UpdateChannel.Stable;

    private SemVerVersion(int major, int minor, int patch, string preRelease, string buildMetadata, string raw)
    {
        Major = major;
        Minor = minor;
        Patch = patch;
        PreRelease = preRelease;
        BuildMetadata = buildMetadata;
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
        // Normalize optional leading 'v' from git tags before strict SemVer parsing.
        if (trimmed.StartsWith("v", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed.Substring(1);
        }

        int plusIdx = trimmed.IndexOf('+');
        string withoutBuild = plusIdx >= 0 ? trimmed.Substring(0, plusIdx) : trimmed;
        string buildMeta = plusIdx >= 0 ? trimmed.Substring(plusIdx + 1) : string.Empty;

        if (plusIdx >= 0 && !ValidateBuildMetadata(buildMeta))
        {
            return false;
        }

        int dashIdx = withoutBuild.IndexOf('-');
        string corePart = dashIdx >= 0 ? withoutBuild.Substring(0, dashIdx) : withoutBuild;
        string prePart = dashIdx >= 0 ? withoutBuild.Substring(dashIdx + 1) : string.Empty;

        string[] coreSegs = corePart.Split('.');
        if (coreSegs.Length != 3 ||
            !TryParseCoreNumber(coreSegs[0], out int major) ||
            !TryParseCoreNumber(coreSegs[1], out int minor) ||
            !TryParseCoreNumber(coreSegs[2], out int patch))
        {
            return false;
        }

        if (dashIdx >= 0 && !ValidatePreRelease(prePart))
        {
            return false;
        }

        version = new SemVerVersion(major, minor, patch, prePart, buildMeta, trimmed);
        return true;
    }

    private static bool TryParseCoreNumber(string seg, out int value)
    {
        value = 0;
        if (string.IsNullOrEmpty(seg))
        {
            return false;
        }
        // Leading zeros are forbidden in SemVer 2.0 (except "0" itself).
        if (seg.Length > 1 && seg[0] == '0')
        {
            return false;
        }
        for (int i = 0; i < seg.Length; i++)
        {
            if (seg[i] < '0' || seg[i] > '9')
            {
                return false;
            }
        }
        return int.TryParse(seg, out value) && value >= 0;
    }

    private static bool ValidatePreRelease(string prePart)
    {
        if (string.IsNullOrEmpty(prePart))
        {
            return false;
        }

        string[] ids = prePart.Split('.');
        foreach (string id in ids)
        {
            if (string.IsNullOrEmpty(id))
            {
                return false;
            }

            bool allDigits = true;
            for (int i = 0; i < id.Length; i++)
            {
                char c = id[i];
                bool isDigit = c >= '0' && c <= '9';
                bool isAlphaOrHyphen = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c == '-';
                if (!isDigit && !isAlphaOrHyphen)
                {
                    return false;
                }
                if (!isDigit)
                {
                    allDigits = false;
                }
            }

            // Numeric prerelease identifiers must not have leading zeros.
            if (allDigits && id.Length > 1 && id[0] == '0')
            {
                return false;
            }
        }

        return true;
    }

    private static bool ValidateBuildMetadata(string buildMeta)
    {
        if (string.IsNullOrEmpty(buildMeta))
        {
            return false;
        }

        string[] ids = buildMeta.Split('.');
        foreach (string id in ids)
        {
            if (string.IsNullOrEmpty(id))
            {
                return false;
            }
            for (int i = 0; i < id.Length; i++)
            {
                char c = id[i];
                bool valid = (c >= '0' && c <= '9') ||
                             (c >= 'a' && c <= 'z') ||
                             (c >= 'A' && c <= 'Z') ||
                             c == '-';
                if (!valid)
                {
                    return false;
                }
            }
        }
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
            bool leftNum = IsAsciiDigits(left[i]);
            bool rightNum = IsAsciiDigits(right[i]);

            if (leftNum && rightNum)
            {
                BigInteger li = BigInteger.Parse(left[i]);
                BigInteger ri = BigInteger.Parse(right[i]);
                int nc = li.CompareTo(ri);
                if (nc != 0) return nc;
            }
            else if (leftNum != rightNum)
            {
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

    private static bool IsAsciiDigits(string s)
    {
        if (string.IsNullOrEmpty(s)) return false;
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] < '0' || s[i] > '9') return false;
        }
        return true;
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
