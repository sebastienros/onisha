using System.Runtime.CompilerServices;

namespace Onisha.Unicode;

/// <summary>
/// Inclusive code point range [Start..End].
/// </summary>
public readonly record struct CodePointRange(int Start, int End);

/// <summary>
/// Set algebra on sorted, disjoint, inclusive <see cref="CodePointRange"/> arrays.
/// </summary>
public static class CodePointRangeOps
{
    public const int MaxBmp = 0xFFFF;
    public const int MaxUnicode = 0x10FFFF;

    public static CodePointRange[] Normalize(List<CodePointRange> ranges)
    {
        if (ranges.Count == 0) return [];
        if (ranges.Count == 1) return [ranges[0]];

        ranges.Sort(static (a, b) =>
        {
            int c = a.Start.CompareTo(b.Start);
            return c != 0 ? c : a.End.CompareTo(b.End);
        });

        var result = new List<CodePointRange>(ranges.Count);
        int curStart = ranges[0].Start;
        int curEnd = ranges[0].End;
        for (int i = 1; i < ranges.Count; i++)
        {
            var r = ranges[i];
            if (r.Start <= curEnd + 1)
            {
                if (r.End > curEnd) curEnd = r.End;
            }
            else
            {
                result.Add(new CodePointRange(curStart, curEnd));
                curStart = r.Start;
                curEnd = r.End;
            }
        }
        result.Add(new CodePointRange(curStart, curEnd));
        return result.ToArray();
    }

    public static CodePointRange[] FromFlatPairs(ReadOnlySpan<int> pairs)
    {
        int count = pairs.Length >> 1;
        if (count == 0) return [];
        var list = new List<CodePointRange>(count);
        for (int i = 0; i < pairs.Length; i += 2)
        {
            list.Add(new CodePointRange(pairs[i], pairs[i + 1]));
        }
        return Normalize(list);
    }

    public static CodePointRange[] Union(CodePointRange[] a, CodePointRange[] b)
    {
        if (a.Length == 0) return b;
        if (b.Length == 0) return a;
        var list = new List<CodePointRange>(a.Length + b.Length);
        list.AddRange(a);
        list.AddRange(b);
        return Normalize(list);
    }

    public static CodePointRange[] Intersect(CodePointRange[] a, CodePointRange[] b)
    {
        if (a.Length == 0 || b.Length == 0) return [];
        var result = new List<CodePointRange>(Math.Min(a.Length, b.Length));
        int i = 0, j = 0;
        while (i < a.Length && j < b.Length)
        {
            int s = Math.Max(a[i].Start, b[j].Start);
            int e = Math.Min(a[i].End, b[j].End);
            if (s <= e) result.Add(new CodePointRange(s, e));
            if (a[i].End < b[j].End) i++;
            else j++;
        }
        return result.ToArray();
    }

    public static CodePointRange[] Complement(CodePointRange[] sorted, int maxCp = MaxUnicode)
    {
        if (sorted.Length == 0) return [new CodePointRange(0, maxCp)];
        var result = new List<CodePointRange>(sorted.Length + 1);
        int next = 0;
        for (int i = 0; i < sorted.Length; i++)
        {
            var r = sorted[i];
            if (r.Start > next)
            {
                result.Add(new CodePointRange(next, r.Start - 1));
            }
            next = r.End + 1;
            if (next > maxCp) break;
        }
        if (next <= maxCp)
        {
            result.Add(new CodePointRange(next, maxCp));
        }
        return result.ToArray();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool Contains(CodePointRange[] sorted, int cp)
    {
        int lo = 0;
        int hi = sorted.Length - 1;
        while (lo <= hi)
        {
            int mid = (int)((uint)(lo + hi) >> 1);
            var r = sorted[mid];
            if (cp < r.Start) hi = mid - 1;
            else if (cp > r.End) lo = mid + 1;
            else return true;
        }
        return false;
    }

    public static bool AreDisjoint(CodePointRange[] a, CodePointRange[] b)
    {
        int i = 0, j = 0;
        while (i < a.Length && j < b.Length)
        {
            if (a[i].End < b[j].Start) i++;
            else if (b[j].End < a[i].Start) j++;
            else return false;
        }
        return true;
    }

    public static bool IsAsciiOnly(CodePointRange[] sorted) =>
        sorted.Length == 0 || sorted[sorted.Length - 1].End <= 0x7F;

    public static bool HasAstral(CodePointRange[] sorted) =>
        sorted.Length > 0 && sorted[sorted.Length - 1].End > 0xFFFF;

    public static bool Overlaps(CodePointRange[] sorted, int first, int last)
    {
        for (int i = 0; i < sorted.Length; i++)
        {
            if (sorted[i].Start <= last && sorted[i].End >= first) return true;
        }
        return false;
    }

    public static bool AllNonAscii(CodePointRange[] sorted) =>
        sorted.Length > 0 && sorted[sorted.Length - 1].End == MaxUnicode && sorted[sorted.Length - 1].Start <= 0x80;

    public static int TotalCount(CodePointRange[] sorted)
    {
        long total = 0;
        for (int i = 0; i < sorted.Length; i++)
        {
            total += (long)sorted[i].End - sorted[i].Start + 1;
            if (total >= int.MaxValue) return int.MaxValue;
        }
        return (int)total;
    }

    public static void BuildAsciiBitmap(CodePointRange[] sorted, out ulong lo, out ulong hi)
    {
        lo = 0;
        hi = 0;
        for (int i = 0; i < sorted.Length; i++)
        {
            int s = sorted[i].Start;
            if (s >= 128) break;
            int e = Math.Min(sorted[i].End, 127);
            for (int c = s; c <= e; c++)
            {
                if (c < 64) lo |= 1UL << c;
                else hi |= 1UL << (c - 64);
            }
        }
    }

    public static bool SequenceEqual(CodePointRange[] a, CodePointRange[] b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
            if (a[i] != b[i]) return false;
        return true;
    }
}
