using System;
using System.Linq;

namespace AutoOrg.Launcher;

internal static class SemVer
{
    /// <summary>
    /// True when <paramref name="have"/> can stand in for the pinned version: SemVer order, and no change to the
    /// leftmost non-zero part of major.minor.
    /// </summary>
    public static bool IsCompatible(string have, string want)
    {
        if (!TryParse(have, out var h, out var hPre) || !TryParse(want, out var w, out var wPre)) return false;
        if (h[0] != w[0] || (w[0] == 0 && h[1] != w[1])) return false;

        for (var i = 0; i < 3; i++)
            if (h[i] != w[i]) return h[i] > w[i];

        if (hPre.Length == 0 || wPre.Length == 0) return hPre.Length == 0;
        for (var i = 0; i < Math.Min(hPre.Length, wPre.Length); i++)
        {
            var order = ComparePart(hPre[i], wPre[i]);
            if (order != 0) return order > 0;
        }
        return hPre.Length >= wPre.Length;
    }

    private static bool TryParse(string text, out int[] core, out string[] prerelease)
    {
        var parts = text.TrimStart('v').Split('+')[0].Split(['-'], 2);
        prerelease = parts.Length == 2 ? parts[1].Split('.') : [];
        var numbers = parts[0].Split('.').Select(p => int.TryParse(p, out var n) ? n : -1).ToArray();
        core = numbers;
        return numbers.Length == 3 && numbers.All(n => n >= 0);
    }

    private static int ComparePart(string a, string b)
    {
        var aIsNumber = long.TryParse(a, out var x);
        var bIsNumber = long.TryParse(b, out var y);
        if (aIsNumber && bIsNumber) return x.CompareTo(y);
        if (aIsNumber != bIsNumber) return aIsNumber ? -1 : 1;
        return string.CompareOrdinal(a, b);
    }
}
