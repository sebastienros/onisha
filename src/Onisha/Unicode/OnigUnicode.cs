using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Onisha.Unicode;

/// <summary>
/// Oniguruma 6.9.10 Unicode 16.0 property ranges, names, simple &amp; multi-code-point case folds,
/// and UAX #29 extended grapheme cluster boundaries — with O(1) ASCII fast paths!
/// </summary>
public static class OnigUnicode
{
    public const int Newline = 0, Alpha = 1, Blank = 2, Cntrl = 3, Digit = 4, Graph = 5, Lower = 6, Print = 7,
        Punct = 8, Space = 9, Upper = 10, XDigit = 11, Word = 12, Alnum = 13, Ascii = 14;

    public const int GbOther = 0, GbCR = 1, GbLF = 2, GbControl = 3, GbExtend = 4, GbPrepend = 5,
        GbRegionalIndicator = 6, GbSpacingMark = 7, GbZWJ = 8, GbL = 13, GbLV = 14, GbLVT = 15, GbT = 16, GbV = 17;

    private static readonly CodePointRange[]?[] s_properties = new CodePointRange[]?[OnigurumaUnicodeData.PropertyCount];
    private static CodePointRange[]? s_standaloneWord;
    private static CodePointRange[]? s_pictographic;

    // Fast precomputed ASCII word bitmap (matches Oniguruma ASCII word = 0-9, A-Z, _, a-z)
    public const ulong AsciiWordLo = 0x03FF000000000000UL; // '0'-'9'
    public const ulong AsciiWordHi = 0x07FFFFFE87FFFFFEUL; // 'A'-'Z', '_', 'a'-'z'

    public static readonly CodePointRange[] AsciiWordRanges =
    [
        new('0', '9'), new('A', 'Z'), new('_', '_'), new('a', 'z')
    ];

    public static readonly CodePointRange[] AsciiDigitRanges = [new('0', '9')];

    public static readonly CodePointRange[] AsciiSpaceRanges = [new('\t', '\r'), new(' ', ' ')];

    public static readonly CodePointRange[] DotNonNewlineRanges =
    [
        new(0, '\n' - 1), new('\n' + 1, CodePointRangeOps.MaxUnicode)
    ];

    public static readonly CodePointRange[] DotAllRanges = [new(0, CodePointRangeOps.MaxUnicode)];

    private static Dictionary<int, int[]>? s_classes;
    private static int[][]? s_asciiCaseClasses; // Direct O(1) lookup for cp < 128

    // Multi-code-point fold structures (built lazily once on first ignore-case pattern)
    private static (int[] Fold, int[] Members)[]? s_multiFolds;
    private static Dictionary<int, (int[] Fold, int[] Members)[]>? s_multiFoldsByFirst;
    private static (int[] Fold, int[] Members)[][]? s_asciiMultiFoldsByFirst; // Direct O(1) for cp < 128!
    private static Dictionary<int, int>? s_multiFoldByMember;
    private static int s_minMultiFoldMember = int.MaxValue;

    // Fast ASCII simple fold lookup (populated from OnigurumaUnicodeData.Folds on first touch, verified 1:1)
    private static readonly int[] s_asciiFold = BuildAsciiFold();

    private static int[] BuildAsciiFold()
    {
        var arr = new int[128];
        for (int i = 0; i < 128; i++) arr[i] = i;
        var folds = OnigurumaUnicodeData.Folds;
        for (int i = 0; i < folds.Length; i += 2)
        {
            int k = folds[i];
            if (k >= 128) break;
            arr[k] = folds[i + 1];
        }
        return arr;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsAsciiWordChar(char c) =>
        c < 128 && (((c < 64 ? AsciiWordLo : AsciiWordHi) & (1UL << (c & 63))) != 0);

    public static string ToUtf16(int cp) =>
        cp is >= 0xD800 and <= 0xDFFF ? ((char)cp).ToString() : char.ConvertFromUtf32(cp);

    public static bool TryGetProperty(ReadOnlySpan<char> name, out int property)
    {
        property = -1;
        Span<char> buffer = stackalloc char[64];
        int length = 0;
        for (int i = 0; i < name.Length; i++)
        {
            char c = name[i];
            if (c >= 0x80) return false;
            if (c is ' ' or '-' or '_') continue;
            if (length == buffer.Length) return false;
            buffer[length++] = c is >= 'A' and <= 'Z' ? (char)(c + 32) : c;
        }

        ReadOnlySpan<char> key = buffer.Slice(0, length);
        var offsets = OnigurumaUnicodeData.NameOffsets;
        var blob = OnigurumaUnicodeData.NameBlob.AsSpan();
        int lo = 0, hi = offsets.Length - 2;
        while (lo <= hi)
        {
            int mid = (lo + hi) >> 1;
            var candidate = blob.Slice(offsets[mid], offsets[mid + 1] - offsets[mid]);
            int order = candidate.SequenceCompareTo(key);
            if (order == 0)
            {
                property = OnigurumaUnicodeData.NameProperties[mid];
                return true;
            }
            if (order < 0) lo = mid + 1;
            else hi = mid - 1;
        }
        return false;
    }

    /// <summary>
    /// Oniguruma's standalone word characters (\w, \W, \p{Word}, \P{Word}, \b, \B outside bracket classes):
    /// includes Latin-1 General_Category No characters U+00B2, U+00B3, U+00B9, U+00BC-U+00BE.
    /// </summary>
    public static CodePointRange[] StandaloneWordRanges =>
        s_standaloneWord ??= CodePointRangeOps.Union(
            GetPropertyRanges(Word),
            [new(0xB2, 0xB3), new(0xB9, 0xB9), new(0xBC, 0xBE)]);

    public static CodePointRange[] GetPropertyRanges(int property)
    {
        var ranges = Volatile.Read(ref s_properties[property]);
        if (ranges is not null) return ranges;

        int table = OnigurumaUnicodeData.PropertyTables[property];
        int offset = OnigurumaUnicodeData.Tables[2 * table];
        int count = OnigurumaUnicodeData.Tables[2 * table + 1];
        ranges = CodePointRangeOps.FromFlatPairs(OnigurumaUnicodeData.Ranges.Slice(2 * offset, 2 * count));
        Volatile.Write(ref s_properties[property], ranges);
        return ranges;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int Fold(int cp)
    {
        if ((uint)cp < 128) return s_asciiFold[cp];
        return FoldSlow(cp);
    }

    private static int FoldSlow(int cp)
    {
        var folds = OnigurumaUnicodeData.Folds;
        int lo = 0, hi = (folds.Length >> 1) - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >> 1;
            int key = folds[2 * mid];
            if (key == cp) return folds[2 * mid + 1];
            if (key < cp) lo = mid + 1;
            else hi = mid - 1;
        }
        return cp;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsStandaloneWordCodePoint(int cp)
    {
        if ((uint)cp < 128) return (((cp < 64 ? AsciiWordLo : AsciiWordHi) & (1UL << (cp & 63))) != 0);
        return CodePointRangeOps.Contains(StandaloneWordRanges, cp);
    }

    public static int GraphemeBreak(int cp)
    {
        var table = OnigurumaUnicodeData.GraphemeBreaks;
        int lo = 0, hi = table.Length / 3 - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >> 1;
            if (cp < table[3 * mid]) hi = mid - 1;
            else if (cp > table[3 * mid + 1]) lo = mid + 1;
            else return table[3 * mid + 2];
        }
        return GbOther;
    }

    public static bool IsExtendedPictographic(int cp)
    {
        if (s_pictographic is null)
        {
            TryGetProperty("ExtendedPictographic".AsSpan(), out int prop);
            s_pictographic = GetPropertyRanges(prop);
        }
        return CodePointRangeOps.Contains(s_pictographic, cp);
    }

    public static ReadOnlySpan<(int[] Fold, int[] Members)> MultiFolds =>
        s_multiFolds ?? EnsureMultiFolds();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ReadOnlySpan<(int[] Fold, int[] Members)> MultiFoldsStartingWith(int cp)
    {
        var ascii = s_asciiMultiFoldsByFirst;
        if (ascii is null)
        {
            EnsureMultiFolds();
            ascii = s_asciiMultiFoldsByFirst!;
        }
        if ((uint)cp < 128)
            return ascii[cp];
        return s_multiFoldsByFirst!.TryGetValue(cp, out var arr) ? arr : default;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static (int[] Fold, int[] Members)? MultiFoldOf(int cp)
    {
        var byMember = s_multiFoldByMember;
        if (byMember is null)
        {
            EnsureMultiFolds();
            byMember = s_multiFoldByMember!;
        }
        if (cp < s_minMultiFoldMember) return null;
        return byMember.TryGetValue(cp, out int idx) ? s_multiFolds![idx] : null;
    }

    private static (int[] Fold, int[] Members)[] EnsureMultiFolds()
    {
        var existing = Volatile.Read(ref s_multiFolds);
        if (existing is not null && Volatile.Read(ref s_multiFoldByMember) is not null)
            return existing;

        var data = OnigurumaUnicodeData.MultiFolds;
        var list = new List<(int[] Fold, int[] Members)>(128);
        int i = 0;
        while (i < data.Length)
        {
            int width = data[i];
            int[] fold = data.Slice(i + 1, width).ToArray();
            int count = data[i + 1 + width];
            int[] members = data.Slice(i + 2 + width, count).ToArray();
            list.Add((fold, members));
            i += 2 + width + count;
        }
        var foldsArr = list.ToArray();

        var lists = new Dictionary<int, List<(int[] Fold, int[] Members)>>();
        var byMember = new Dictionary<int, int>();
        int minMember = int.MaxValue;

        for (int entryIdx = 0; entryIdx < foldsArr.Length; entryIdx++)
        {
            var entry = foldsArr[entryIdx];
            int first = entry.Fold[0];
            if (!lists.TryGetValue(first, out var bucket))
            {
                lists[first] = bucket = new List<(int[], int[])>(4);
            }
            bucket.Add(entry);

            var members = entry.Members;
            for (int m = 0; m < members.Length; m++)
            {
                int cp = members[m];
                if (cp < minMember) minMember = cp;
                if (!byMember.ContainsKey(cp))
                    byMember[cp] = entryIdx;
            }
        }

        var byFirst = new Dictionary<int, (int[] Fold, int[] Members)[]>(lists.Count);
        var asciiFirst = new (int[] Fold, int[] Members)[128][];
        var emptyArr = Array.Empty<(int[] Fold, int[] Members)>();
        for (int c = 0; c < 128; c++) asciiFirst[c] = emptyArr;

        foreach (var pair in lists)
        {
            var arr = pair.Value.ToArray();
            byFirst[pair.Key] = arr;
            if ((uint)pair.Key < 128) asciiFirst[pair.Key] = arr;
        }

        s_minMultiFoldMember = minMember;
        s_multiFolds = foldsArr;
        s_multiFoldsByFirst = byFirst;
        s_asciiMultiFoldsByFirst = asciiFirst;
        Volatile.Write(ref s_multiFoldByMember, byMember);
        return foldsArr;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int[] CaseClass(int cp)
    {
        var ascii = s_asciiCaseClasses;
        if (ascii is null)
        {
            BuildClasses();
            ascii = s_asciiCaseClasses!;
        }
        if ((uint)cp < 128) return ascii[cp];
        return s_classes!.TryGetValue(Fold(cp), out var members) ? members : [cp];
    }

    /// <summary>
    /// Closes a character class under Oniguruma simple AND multi-code-point fold equivalence (before negation).
    /// </summary>
    public static CodePointRange[] CaseClose(CodePointRange[] ranges)
    {
        if (ranges.Length == 0) return ranges;
        var classes = s_classes ?? BuildClasses();
        var mf = MultiFolds;

        List<CodePointRange>? added = null;
        foreach (var members in classes.Values)
        {
            AddVariants(ranges, members, ref added);
        }
        for (int i = 0; i < mf.Length; i++)
        {
            AddVariants(ranges, mf[i].Members, ref added);
        }
        if (added is null) return ranges;

        var combined = new List<CodePointRange>(ranges.Length + added.Count);
        combined.AddRange(ranges);
        combined.AddRange(added);
        return CodePointRangeOps.Normalize(combined);
    }

    private static void AddVariants(CodePointRange[] ranges, int[] members, ref List<CodePointRange>? added)
    {
        bool any = false;
        bool all = true;
        for (int i = 0; i < members.Length; i++)
        {
            if (CodePointRangeOps.Contains(ranges, members[i])) any = true;
            else all = false;
        }
        if (!any || all) return;

        added ??= new List<CodePointRange>(16);
        for (int i = 0; i < members.Length; i++)
        {
            int m = members[i];
            added.Add(new CodePointRange(m, m));
        }
    }

    private static Dictionary<int, int[]> BuildClasses()
    {
        var existing = Volatile.Read(ref s_classes);
        if (existing is not null && Volatile.Read(ref s_asciiCaseClasses) is not null)
            return existing;

        var lists = new Dictionary<int, List<int>>();
        var folds = OnigurumaUnicodeData.Folds;
        for (int i = 0; i < folds.Length; i += 2)
        {
            int target = folds[i + 1];
            if (!lists.TryGetValue(target, out var list))
            {
                lists[target] = list = [target];
            }
            list.Add(folds[i]);
        }

        var classes = new Dictionary<int, int[]>(lists.Count);
        foreach (var kv in lists)
        {
            var list = kv.Value;
            list.Sort();
            int unique = 1;
            for (int j = 1; j < list.Count; j++)
            {
                if (list[j] != list[unique - 1])
                    list[unique++] = list[j];
            }
            var arr = new int[unique];
            list.CopyTo(0, arr, 0, unique);
            classes[kv.Key] = arr;
        }

        var ascii = new int[128][];
        for (int c = 0; c < 128; c++)
        {
            int folded = s_asciiFold[c];
            ascii[c] = classes.TryGetValue(folded, out var m) ? m : [c];
        }

        s_classes = classes;
        Volatile.Write(ref s_asciiCaseClasses, ascii);
        return classes;
    }

    /// <summary>
    /// Oniguruma UTF-16LE decoding: a high surrogate always starts a two-unit character (whatever follows);
    /// at the last unit the character is incomplete (width=2 passes end). Any other unit has width=1.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int CodePointAt(ReadOnlySpan<char> input, int pos, out int width)
    {
        char c = input[pos];
        if (!char.IsHighSurrogate(c))
        {
            width = 1;
            return c;
        }
        width = 2;
        return pos + 1 < input.Length ? 0x10000 + ((c & 0x3FF) << 10) + (input[pos + 1] & 0x3FF) : c;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int CodePointAt(ref char textRef, int textLen, int pos, out int width)
    {
        char c = Unsafe.Add(ref textRef, pos);
        if (!char.IsHighSurrogate(c))
        {
            width = 1;
            return c;
        }
        width = 2;
        return pos + 1 < textLen ? 0x10000 + ((c & 0x3FF) << 10) + (Unsafe.Add(ref textRef, pos + 1) & 0x3FF) : c;
    }

    /// <summary>
    /// Oniguruma's left_adjust_char_head: a low surrogate with a unit before it belongs to that unit.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int CodePointBefore(ref char textRef, int pos)
    {
        char c = Unsafe.Add(ref textRef, pos - 1);
        if (char.IsLowSurrogate(c) && pos >= 2)
        {
            char h = Unsafe.Add(ref textRef, pos - 2);
            return char.IsHighSurrogate(h) ? 0x10000 + ((h & 0x3FF) << 10) + (c & 0x3FF) : h;
        }
        return c;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int PreviousHead(ref char textRef, int pos)
    {
        if (pos <= 0) return -1;
        return char.IsLowSurrogate(Unsafe.Add(ref textRef, pos - 1)) && pos >= 2 ? pos - 2 : pos - 1;
    }

    [MethodImpl(Polyfill.AggressiveOptimization)]
    public static bool IsGraphemeBreak(ref char textRef, int textLen, int pos)
    {
        if (pos == 0 || pos >= textLen) return true;

        int prev = PreviousHead(ref textRef, pos);
        int fromCode = CodePointAt(ref textRef, textLen, prev, out _);
        int toCode = CodePointAt(ref textRef, textLen, pos, out _);
        int from = GraphemeBreak(fromCode);
        int to = GraphemeBreak(toCode);
        if (from == 0 && to == 0) return true;
        if (from == GbCR && to == GbLF) return false;
        if (from is >= GbCR and <= GbControl || to is >= GbCR and <= GbControl) return true;
        if (from >= GbL && to >= GbL)
        {
            return !((from == GbL && to != GbT)
                || ((from == GbLV || from == GbV) && (to == GbV || to == GbT))
                || (to == GbT && (from == GbLVT || from == GbT)));
        }
        if (to is GbExtend or GbZWJ or GbSpacingMark || from == GbPrepend) return false;
        if (from == GbZWJ)
        {
            if (!IsExtendedPictographic(toCode)) return true;
            while ((prev = PreviousHead(ref textRef, prev)) >= 0)
            {
                int code = CodePointAt(ref textRef, textLen, prev, out _);
                if (IsExtendedPictographic(code)) return false;
                if (GraphemeBreak(code) != GbExtend) break;
            }
            return true;
        }
        if (from == GbRegionalIndicator && to == GbRegionalIndicator)
        {
            int n = 0;
            while ((prev = PreviousHead(ref textRef, prev)) >= 0
                && GraphemeBreak(CodePointAt(ref textRef, textLen, prev, out _)) == GbRegionalIndicator)
            {
                n++;
            }
            return (n & 1) != 0;
        }
        return true;
    }
}
