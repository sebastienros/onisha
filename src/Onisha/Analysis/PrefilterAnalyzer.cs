using System.Buffers;
using System.Runtime.CompilerServices;
using Onisha.Ast;
using Onisha.Simd;
using Onisha.Unicode;

namespace Onisha.Analysis;

public enum PrefilterKind : byte
{
    None = 0,
    BufferStart,                 // \A
    SearchStart,                 // \G
    LineStart,                   // ^ (at 0 or after '\n', not at end after final '\n')
    LeadingLiteral,              // Exact case-sensitive literal at offset 0 (2-anchor AVX2 / Span.IndexOf)
    LeadingLiteralIgnoreCase,    // BMP case-insensitive literal at offset 0 (AVX2 ASCII / 2-anchor Unicode IC)
    LeadingMultiLiteral,         // Top-level alternation of literals -> AVX2 UTF-16 Slim Teddy!
    LeadingCharClass,            // Selective start character class -> AVX2 / SearchValues
    LookbehindLiteral,           // Positive fixed-literal lookbehind at start: (?<=\$)\d+ -> AVX2 IndexOf('$') + 1
    PrecededCharSet,             // Positive lookbehind ASCII preceding-unit set (e.g. (?<=\s|^), (?<=\bconst\b))
    FixedDistanceLiteral,        // Required literal at fixed offset d > 0 (e.g. \d{4}-\d{2}-\d{2})
    InnerLiteralWithPrefixClass, // 1 or 2 prefix char-class runs + required inner literal (Email @, IPv4 ., \s*//)
    BoundedInnerLiteral,         // Bounded prefix (minBack..maxBack) + required literal
    BoundedInnerMultiLiteral,    // Bounded prefix + required multi-literal Teddy
}

/// <summary>
/// Precomputed multi-strategy SIMD prefilter (combining Regine's 13 prefilter strategies
/// with Oniguruma's RequiredLiteral/RequiredUnits tail-cutoff &amp; PrecededBy lookbehind filter!).
/// </summary>
public sealed class Prefilter
{
    public static readonly Prefilter None = new() { Kind = PrefilterKind.None };

    public required PrefilterKind Kind { get; init; }
    public string? Literal { get; init; }
    public SimdScanners.UnicodeIgnoreCaseLiteral? IgnoreCaseLiteral { get; init; }
    public TeddyScanner? MultiLiteralTeddy { get; init; }
    public SimdScanners.CompiledCharClass? CharClass { get; init; }
    public int FixedOffset { get; init; }

    // Required text anywhere in the match (tail cutoff: no start > LastIndexOf(required) can match!)
    public string? RequiredLiteral { get; init; }
    public SimdScanners.CompiledCharClass? RequiredUnitsClass { get; init; }
    public bool HasRequired => RequiredLiteral is not null || RequiredUnitsClass is not null;

    // Optional PrecededBy filter (verified in addition to LeadingLiteral when both exist!)
    public ulong PrecededLo { get; init; }
    public ulong PrecededHi { get; init; }
    public bool HasPrecededBy { get; init; }
    public bool PrecededAtStart { get; init; }
    public SimdScanners.CompiledCharClass? PrecededClass { get; init; }
    public StartBits StartBits { get; init; } = StartBits.Any;

    // InnerLiteralWithPrefixClass fields
    public SimdScanners.CompiledCharClass? InnerClass { get; init; }
    public SimdScanners.CompiledCharClass? PrefixLoopClass { get; init; }
    public int PrefixLoopMin { get; init; }
    public int PrefixLoopMax { get; init; }
    public SimdScanners.CompiledCharClass? PrefixLoopClass2 { get; init; }
    public int PrefixLoopMin2 { get; init; }
    public int PrefixLoopMax2 { get; init; }
    public bool SkipPastInnerLiteralOnFail { get; init; }
    public bool PrefixRequiresLineStart { get; init; }

    // BoundedInnerLiteral / BoundedInnerMultiLiteral fields
    public int MinBack { get; init; }
    public int MaxBack { get; init; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool MatchesPrecededAt(ReadOnlySpan<char> text, int pos)
    {
        if (pos == 0) return PrecededAtStart;
        char c = text[pos - 1];
        return c < 128 && (((c < 64 ? PrecededLo : PrecededHi) & (1UL << (c & 63))) != 0);
    }

    /// <summary>
    /// Computes the last occurrence of RequiredLiteral or RequiredUnits in <paramref name="text"/>,
    /// or -1 if absent (meaning the pattern cannot match anywhere from or after scanStart!).
    /// </summary>
    [MethodImpl(Polyfill.AggressiveOptimization)]
    public int FindLastRequired(ReadOnlySpan<char> text)
    {
        if (RequiredLiteral is { } reqLit)
        {
            return reqLit.Length == 1
                ? text.LastIndexOf(reqLit[0])
                : text.LastIndexOf(reqLit.AsSpan());
        }
        if (RequiredUnitsClass is { } cc)
        {
            return cc.LastIndexOfMatch(text);
        }
        return text.Length;
    }

    [MethodImpl(Polyfill.AggressiveOptimization)]
    public int FindNextCandidate(ReadOnlySpan<char> text, int pos, int maxStart, int searchStart, out int failAdvanceTo)
    {
        int len = text.Length;
        failAdvanceTo = pos + 1;
        if (pos > maxStart) return -1;

        switch (Kind)
        {
            case PrefilterKind.None:
                return pos;

            case PrefilterKind.BufferStart:
                failAdvanceTo = len + 1;
                return pos == 0 ? 0 : -1;

            case PrefilterKind.SearchStart:
                failAdvanceTo = len + 1;
                return pos == searchStart ? searchStart : -1;

            case PrefilterKind.LineStart:
                {
                    if (pos == 0) return 0;
                    if (pos < len && text[pos - 1] == '\n') return pos;
                    if (pos >= maxStart) return -1;
                    int nl = text.Slice(pos, maxStart - pos).IndexOf('\n');
                    if (nl < 0) return -1;
                    int next = pos + nl + 1;
                    failAdvanceTo = next + 1;
                    return next <= maxStart && next < len ? next : -1;
                }

            case PrefilterKind.LeadingLiteral:
                {
                    string lit = Literal!;
                    int searchEnd = Math.Min(len, maxStart + lit.Length);
                    while (pos <= maxStart)
                    {
                        var slice = text.Slice(pos, searchEnd - pos);
                        int idx = lit.Length == 1 ? slice.IndexOf(lit[0]) : SimdScanners.IndexOfLiteralFast(slice, lit);
                        if (idx < 0) return -1;
                        int cand = pos + idx;
                        if (cand > maxStart) return -1;
                        if (HasPrecededBy && !MatchesPrecededAt(text, cand))
                        {
                            pos = cand + 1;
                            continue;
                        }
                        failAdvanceTo = cand + 1;
                        return cand;
                    }
                    return -1;
                }

            case PrefilterKind.LeadingLiteralIgnoreCase:
                {
                    var ic = IgnoreCaseLiteral!;
                    int searchEnd = Math.Min(len, maxStart + ic.Length);
                    while (pos <= maxStart)
                    {
                        int idx = SimdScanners.IndexOfIgnoreCaseUnicode(text.Slice(pos, searchEnd - pos), ic);
                        if (idx < 0) return -1;
                        int cand = pos + idx;
                        if (cand > maxStart) return -1;
                        if (HasPrecededBy && !MatchesPrecededAt(text, cand))
                        {
                            pos = cand + 1;
                            continue;
                        }
                        failAdvanceTo = cand + 1;
                        return cand;
                    }
                    return -1;
                }

            case PrefilterKind.LeadingMultiLiteral:
                {
                    int idx = MultiLiteralTeddy!.IndexOfAny(text.Slice(pos), out _);
                    if (idx < 0) return -1;
                    int cand = pos + idx;
                    if (cand > maxStart) return -1;
                    failAdvanceTo = cand + 1;
                    return cand;
                }

            case PrefilterKind.LookbehindLiteral:
                {
                    string lit = Literal!;
                    int litLen = lit.Length;
                    int searchFrom = pos >= litLen ? pos - litLen : 0;
                    int searchEnd = Math.Min(len, maxStart);
                    if (searchFrom + litLen > searchEnd) return -1;
                    var slice = text.Slice(searchFrom, searchEnd - searchFrom);
                    int idx = IgnoreCaseLiteral is not null
                        ? SimdScanners.IndexOfIgnoreCaseUnicode(slice, IgnoreCaseLiteral)
                        : (litLen == 1 ? slice.IndexOf(lit[0]) : SimdScanners.IndexOfLiteralFast(slice, lit));
                    if (idx < 0) return -1;
                    int cand = searchFrom + idx + litLen;
                    failAdvanceTo = cand + 1;
                    return cand <= maxStart ? cand : -1;
                }

            case PrefilterKind.PrecededCharSet:
                {
                    var pc = PrecededClass!;
                    while (pos <= maxStart)
                    {
                        if (!MatchesPrecededAt(text, pos))
                        {
                            int from = Math.Max(pos - 1, 0);
                            int scanEnd = maxStart < len ? maxStart : len;
                            if (from >= scanEnd) return -1;
                            int idx = pc.IndexOfMatch(text.Slice(from, scanEnd - from));
                            if (idx < 0) return -1;
                            pos = from + idx + 1;
                            if (pos > maxStart) return -1;
                        }
                        if (!StartBits.CanStartWith(pos < len ? text[pos] : -1))
                        {
                            pos++;
                            continue;
                        }
                        failAdvanceTo = pos + 1;
                        return pos;
                    }
                    return -1;
                }

            case PrefilterKind.LeadingCharClass:
                {
                    int windowEnd = maxStart < len ? maxStart + 1 : len;
                    if (pos < windowEnd)
                    {
                        int idx = CharClass!.IndexOfMatch(text.Slice(pos, windowEnd - pos));
                        if (idx >= 0)
                        {
                            int cand = pos + idx;
                            failAdvanceTo = cand + 1;
                            return cand;
                        }
                    }
                    // If pattern can match empty at end of input (e.g. $), try len!
                    if (StartBits.End && maxStart == len && pos <= len)
                    {
                        failAdvanceTo = len + 1;
                        return len;
                    }
                    return -1;
                }

            case PrefilterKind.FixedDistanceLiteral:
                {
                    int searchFrom = pos + FixedOffset;
                    if (searchFrom >= len) return -1;
                    int idx = IgnoreCaseLiteral is not null
                        ? SimdScanners.IndexOfIgnoreCaseUnicode(text.Slice(searchFrom), IgnoreCaseLiteral)
                        : (Literal!.Length == 1
                            ? text.Slice(searchFrom).IndexOf(Literal[0])
                            : SimdScanners.IndexOfLiteralFast(text.Slice(searchFrom), Literal));
                    if (idx < 0) return -1;
                    int cand = searchFrom + idx - FixedOffset;
                    failAdvanceTo = cand + 1;
                    return cand <= maxStart ? cand : -1;
                }

            case PrefilterKind.InnerLiteralWithPrefixClass:
                return FindNextInnerLiteralWithPrefix(text, pos, maxStart, out failAdvanceTo);

            case PrefilterKind.BoundedInnerLiteral:
                return FindNextBoundedInnerLiteral(text, pos, maxStart, out failAdvanceTo);

            case PrefilterKind.BoundedInnerMultiLiteral:
                return FindNextBoundedInnerMultiLiteral(text, pos, maxStart, out failAdvanceTo);

            default:
                return pos;
        }
    }

    private int FindNextInnerLiteralWithPrefix(ReadOnlySpan<char> text, int pos, int maxStart, out int failAdvanceTo)
    {
        int len = text.Length;
        int pMin = PrefixLoopMin, pMax = PrefixLoopMax;
        var pClass = PrefixLoopClass!;
        var pClass2 = PrefixLoopClass2;
        int pMin2 = PrefixLoopMin2, pMax2 = PrefixLoopMax2;
        var innerCc = InnerClass;
        string? lit = Literal;
        bool singleChar = innerCc is null && IgnoreCaseLiteral is null && lit!.Length == 1;
        char litCh = singleChar ? lit![0] : '\0';
        int litSearchStart = pos + pMin + pMin2;
        failAdvanceTo = pos + 1;

        ref char textRef = ref System.Runtime.InteropServices.MemoryMarshal.GetReference(text);
        ref byte pTbl = ref Polyfill.GetArrayDataReference(pClass.AsciiTable);
        bool pHasNonAscii = !pClass.IsAsciiOnly;

        while (litSearchStart < len)
        {
            int idx;
            if (innerCc is not null)
                idx = innerCc.IndexOfMatch(text.Slice(litSearchStart));
            else if (singleChar)
                idx = text.Slice(litSearchStart).IndexOf(litCh);
            else if (IgnoreCaseLiteral is not null)
                idx = SimdScanners.IndexOfIgnoreCaseUnicode(text.Slice(litSearchStart), IgnoreCaseLiteral);
            else
                idx = SimdScanners.IndexOfLiteralFast(text.Slice(litSearchStart), lit!);
            if (idx < 0) return -1;

            int litPos = litSearchStart + idx;
            if (pClass2 is not null)
            {
                int minMid = pMax2 == int.MaxValue ? pos + pMin : Math.Max(pos + pMin, litPos - pMax2);
                int mid = litPos;
                ref byte pTbl2 = ref Polyfill.GetArrayDataReference(pClass2.AsciiTable);
                bool p2HasNonAscii = !pClass2.IsAsciiOnly;
                while (mid > minMid)
                {
                    char prev = System.Runtime.CompilerServices.Unsafe.Add(ref textRef, mid - 1);
                    if (prev < 128)
                    {
                        if (System.Runtime.CompilerServices.Unsafe.Add(ref pTbl2, prev) == 0) break;
                        mid--;
                    }
                    else if (!p2HasNonAscii) break;
                    else if (char.IsSurrogate(prev) || pClass2.MatchesBmp(prev)) mid--;
                    else break;
                }
                if (litPos - mid < pMin2) { litSearchStart = litPos + 1; continue; }

                int minStart = pMax == int.MaxValue ? pos : Math.Max(pos, mid - pMax);
                int cur = mid;
                while (cur > minStart)
                {
                    char prev = System.Runtime.CompilerServices.Unsafe.Add(ref textRef, cur - 1);
                    if (prev < 128)
                    {
                        if (System.Runtime.CompilerServices.Unsafe.Add(ref pTbl, prev) == 0) break;
                        cur--;
                    }
                    else if (!pHasNonAscii) break;
                    else if (char.IsSurrogate(prev) || pClass.MatchesBmp(prev)) cur--;
                    else break;
                }
                if (mid - cur >= pMin)
                {
                    if (!StartBits.Empty)
                    {
                        while (cur < mid)
                        {
                            char ch = System.Runtime.CompilerServices.Unsafe.Add(ref textRef, cur);
                            if (StartBits.CanStartWith(ch)) break;
                            cur++;
                        }
                    }
                    if (mid - cur >= pMin)
                    {
                        failAdvanceTo = SkipPastInnerLiteralOnFail ? litPos + 1 : cur + 1;
                        return cur <= maxStart ? cur : -1;
                    }
                }
            }
            else
            {
                int minPossible = pMax == int.MaxValue ? pos : Math.Max(pos, litPos - pMax);
                int cur = litPos;
                while (cur > minPossible)
                {
                    char prev = System.Runtime.CompilerServices.Unsafe.Add(ref textRef, cur - 1);
                    if (prev < 128)
                    {
                        if (System.Runtime.CompilerServices.Unsafe.Add(ref pTbl, prev) == 0) break;
                        cur--;
                    }
                    else if (!pHasNonAscii)
                    {
                        break;
                    }
                    else if (char.IsSurrogate(prev) || pClass.MatchesBmp(prev))
                    {
                        cur--;
                    }
                    else
                    {
                        break;
                    }
                }
                if (litPos - cur >= pMin)
                {
                    if (PrefixRequiresLineStart && cur < litPos)
                    {
                        if (!(cur == 0 || System.Runtime.CompilerServices.Unsafe.Add(ref textRef, cur - 1) == '\n'))
                            cur = litPos;
                    }
                    else if (!StartBits.Empty)
                    {
                        while (cur < litPos)
                        {
                            char ch = System.Runtime.CompilerServices.Unsafe.Add(ref textRef, cur);
                            if (StartBits.CanStartWith(ch)) break;
                            cur++;
                        }
                    }
                    if (litPos - cur >= pMin)
                    {
                        if (cur <= maxStart)
                        {
                            failAdvanceTo = SkipPastInnerLiteralOnFail ? litPos + 1 : cur + 1;
                            return cur;
                        }
                        return -1;
                    }
                }
            }
            litSearchStart = litPos + 1;
        }
        return -1;
    }

    private int FindNextBoundedInnerLiteral(ReadOnlySpan<char> text, int pos, int maxStart, out int failAdvanceTo)
    {
        int len = text.Length;
        string lit = Literal!;
        bool singleChar = IgnoreCaseLiteral is null && lit.Length == 1;
        char litCh = singleChar ? lit[0] : '\0';
        int searchFrom = pos + MinBack;
        failAdvanceTo = pos + 1;
        if (searchFrom >= len) return -1;

        int idx = singleChar
            ? text.Slice(searchFrom).IndexOf(litCh)
            : (IgnoreCaseLiteral is not null
                ? SimdScanners.IndexOfIgnoreCaseUnicode(text.Slice(searchFrom), IgnoreCaseLiteral)
                : SimdScanners.IndexOfLiteralFast(text.Slice(searchFrom), lit));
        if (idx < 0) return -1;
        int hit = searchFrom + idx;
        int cand = Math.Max(pos, hit - MaxBack);
        if (cand > maxStart) return -1;
        failAdvanceTo = cand + 1;
        return cand;
    }

    private int FindNextBoundedInnerMultiLiteral(ReadOnlySpan<char> text, int pos, int maxStart, out int failAdvanceTo)
    {
        int searchFrom = pos + MinBack;
        failAdvanceTo = pos + 1;
        if (searchFrom >= text.Length) return -1;

        int idx = MultiLiteralTeddy!.IndexOfAny(text.Slice(searchFrom), out _);
        if (idx < 0) return -1;
        int hit = searchFrom + idx;
        int cand = Math.Max(pos, hit - MaxBack);
        if (cand > maxStart) return -1;
        failAdvanceTo = cand + 1;
        return cand;
    }
}

public static class PrefilterAnalyzer
{
    public static Prefilter Extract(
        OnigNode root,
        OnigStartAnchor startAnchor,
        StartBits startBits,
        string? leadingPrefix,
        string? requiredLiteral,
        StartBits? requiredUnits,
        ulong precLo,
        ulong precHi,
        bool hasPrecededBy,
        bool precededAtStart,
        bool hasBackrefs,
        bool hasLookbehind,
        bool hasCalls,
        bool hasKeep)
    {
        // Note: \K can make match start differ from attempt start, but attempt still starts at candidate!
        SimdScanners.CompiledCharClass? reqUnitsCc = null;
        if (requiredLiteral is null && requiredUnits is { } ru)
            reqUnitsCc = BuildClassFromStartBits(ru);

        SimdScanners.CompiledCharClass? precCc = hasPrecededBy ? BuildClassFromAsciiBits(precLo, precHi) : null;

        if (startAnchor == OnigStartAnchor.BufferStart)
        {
            return new Prefilter
            {
                Kind = PrefilterKind.BufferStart,
                RequiredLiteral = requiredLiteral,
                RequiredUnitsClass = reqUnitsCc,
                StartBits = startBits,
            };
        }

        if (startAnchor == OnigStartAnchor.SearchStart)
        {
            return new Prefilter
            {
                Kind = PrefilterKind.SearchStart,
                RequiredLiteral = requiredLiteral,
                RequiredUnitsClass = reqUnitsCc,
                StartBits = startBits,
            };
        }

        if (startAnchor == OnigStartAnchor.LineStart)
        {
            return new Prefilter
            {
                Kind = PrefilterKind.LineStart,
                RequiredLiteral = requiredLiteral,
                RequiredUnitsClass = reqUnitsCc,
                StartBits = startBits,
            };
        }

        // 1. Leading case-sensitive literal >= 2 chars (with optional PrecededBy verification!)
        if (leadingPrefix is { Length: >= 2 } && !HasSurrogate(leadingPrefix))
        {
            return new Prefilter
            {
                Kind = PrefilterKind.LeadingLiteral,
                Literal = leadingPrefix,
                RequiredLiteral = requiredLiteral,
                RequiredUnitsClass = reqUnitsCc,
                HasPrecededBy = hasPrecededBy,
                PrecededLo = precLo,
                PrecededHi = precHi,
                PrecededAtStart = precededAtStart,
                PrecededClass = precCc,
                StartBits = startBits,
            };
        }

        // 2. Leading literal (including ignore-case >= 2 chars)
        if (TryExtractLeadingLiteral(root, out string? leadLit, out bool leadIc) && leadLit!.Length >= 2 && !HasSurrogate(leadLit))
        {
            if (!leadIc)
            {
                return new Prefilter
                {
                    Kind = PrefilterKind.LeadingLiteral,
                    Literal = leadLit,
                    RequiredLiteral = requiredLiteral,
                    RequiredUnitsClass = reqUnitsCc,
                    HasPrecededBy = hasPrecededBy,
                    PrecededLo = precLo,
                    PrecededHi = precHi,
                    PrecededAtStart = precededAtStart,
                    PrecededClass = precCc,
                    StartBits = startBits,
                };
            }
            if (SimdScanners.CanUseUnicodeIgnoreCaseFast(leadLit))
            {
                return new Prefilter
                {
                    Kind = PrefilterKind.LeadingLiteralIgnoreCase,
                    Literal = leadLit,
                    IgnoreCaseLiteral = new SimdScanners.UnicodeIgnoreCaseLiteral(leadLit),
                    RequiredLiteral = requiredLiteral,
                    RequiredUnitsClass = reqUnitsCc,
                    HasPrecededBy = hasPrecededBy,
                    PrecededLo = precLo,
                    PrecededHi = precHi,
                    PrecededAtStart = precededAtStart,
                    PrecededClass = precCc,
                    StartBits = startBits,
                };
            }
        }

        // 3. Leading positive fixed-literal lookbehind (e.g. (?<=\$)\d+)
        if (TryExtractLeadingLookbehindLiteral(root, out string? lbLit, out bool lbIc) && lbLit!.Length >= 1 && !HasSurrogate(lbLit))
        {
            if (!lbIc)
            {
                return new Prefilter
                {
                    Kind = PrefilterKind.LookbehindLiteral,
                    Literal = lbLit,
                    RequiredLiteral = requiredLiteral,
                    RequiredUnitsClass = reqUnitsCc,
                    StartBits = startBits,
                };
            }
            if (SimdScanners.CanUseUnicodeIgnoreCaseFast(lbLit))
            {
                return new Prefilter
                {
                    Kind = PrefilterKind.LookbehindLiteral,
                    Literal = lbLit,
                    IgnoreCaseLiteral = new SimdScanners.UnicodeIgnoreCaseLiteral(lbLit),
                    RequiredLiteral = requiredLiteral,
                    RequiredUnitsClass = reqUnitsCc,
                    StartBits = startBits,
                };
            }
        }

        // 4. Leading multi-literal alternation (2..16 BMP literals -> AVX2 UTF-16 Slim Teddy!
        //    Larger keyword lists use LeadingCharClass + inline \b skip + O(1) CompiledLiteralAlt.)
        if (!hasPrecededBy && TryExtractLeadingMultiLiterals(root, out string[]? multiLits, out bool multiIc)
            && multiLits!.Length is >= 2 and <= 16)
        {
            bool allOk = true;
            for (int i = 0; i < multiLits.Length; i++)
            {
                string ml = multiLits[i];
                if (ml.Length < 2 || HasSurrogate(ml) || (multiIc && !SimdScanners.CanUseUnicodeIgnoreCaseFast(ml)))
                {
                    allOk = false;
                    break;
                }
            }
            if (allOk)
            {
                return new Prefilter
                {
                    Kind = PrefilterKind.LeadingMultiLiteral,
                    MultiLiteralTeddy = new TeddyScanner(multiLits, multiIc),
                    RequiredLiteral = requiredLiteral,
                    RequiredUnitsClass = reqUnitsCc,
                    StartBits = startBits,
                };
            }
        }

        // 5. PrecededBy char set from leading lookbehind (e.g. (?<=\s|^)(?:var|int|...))
        if (hasPrecededBy && precCc is not null)
        {
            return new Prefilter
            {
                Kind = PrefilterKind.PrecededCharSet,
                HasPrecededBy = true,
                PrecededLo = precLo,
                PrecededHi = precHi,
                PrecededAtStart = precededAtStart,
                PrecededClass = precCc,
                RequiredLiteral = requiredLiteral,
                RequiredUnitsClass = reqUnitsCc,
                StartBits = startBits,
            };
        }

        // 6. Inner literal preceded by 1 or 2 char-class runs (e.g. Email @, IPv4 ., [\t ]*+(alias), \w+\s+Holmes)
        //    Safe even when hasCalls == true because TryCollectPrefixRanges rejects any CallNode before the inner anchor!
        if (!hasKeep && TryExtractInnerLiteralWithPrefix(root, hasBackrefs, hasLookbehind, requiredLiteral, reqUnitsCc, startBits, out var innerPf))
            return innerPf!;

        // 7. Fixed-distance literal (e.g. \d{4}-\d{2}-\d{2})
        if (!hasCalls && TryExtractFixedDistanceLiteral(root, requiredLiteral, reqUnitsCc, startBits, out var fixedPf))
            return fixedPf!;

        // 8. Leading 1-char literal
        if (leadLit is { Length: 1 } && !HasSurrogate(leadLit))
        {
            if (!leadIc)
            {
                return new Prefilter
                {
                    Kind = PrefilterKind.LeadingLiteral,
                    Literal = leadLit,
                    RequiredLiteral = requiredLiteral,
                    RequiredUnitsClass = reqUnitsCc,
                    StartBits = startBits,
                };
            }
            if (SimdScanners.CanUseUnicodeIgnoreCaseFast(leadLit))
            {
                return new Prefilter
                {
                    Kind = PrefilterKind.LeadingLiteralIgnoreCase,
                    Literal = leadLit,
                    IgnoreCaseLiteral = new SimdScanners.UnicodeIgnoreCaseLiteral(leadLit),
                    RequiredLiteral = requiredLiteral,
                    RequiredUnitsClass = reqUnitsCc,
                    StartBits = startBits,
                };
            }
        }

        // 9. Selective leading StartBits character class (e.g. @?[_[:alpha:]], (?=\[), \b(?!_)[a-z]+)
        if (!startBits.Empty && !startBits.IsAny)
        {
            bool selective = !startBits.NonAscii || (startBits.Low != ulong.MaxValue || startBits.High != ulong.MaxValue);
            if (selective)
            {
                int asciiCount = Polyfill.PopCount(startBits.Low) + Polyfill.PopCount(startBits.High);
                if (!startBits.NonAscii || asciiCount < 110)
                {
                    return new Prefilter
                    {
                        Kind = PrefilterKind.LeadingCharClass,
                        CharClass = BuildClassFromStartBits(startBits),
                        RequiredLiteral = requiredLiteral,
                        RequiredUnitsClass = reqUnitsCc,
                        StartBits = startBits,
                    };
                }
            }
        }

        if (requiredLiteral is not null || reqUnitsCc is not null)
        {
            return new Prefilter
            {
                Kind = PrefilterKind.None,
                RequiredLiteral = requiredLiteral,
                RequiredUnitsClass = reqUnitsCc,
                StartBits = startBits,
            };
        }

        return Prefilter.None;
    }

    private static bool HasSurrogate(string s)
    {
        for (int i = 0; i < s.Length; i++)
            if (char.IsSurrogate(s[i])) return true;
        return false;
    }

    private static SimdScanners.CompiledCharClass BuildClassFromAsciiBits(ulong lo, ulong hi)
    {
        var ranges = new List<CodePointRange>(16);
        int runStart = -1;
        for (int c = 0; c < 128; c++)
        {
            bool set = (((c < 64 ? lo : hi) & (1UL << (c & 63))) != 0);
            if (set && runStart < 0) runStart = c;
            else if (!set && runStart >= 0) { ranges.Add(new CodePointRange(runStart, c - 1)); runStart = -1; }
        }
        if (runStart >= 0) ranges.Add(new CodePointRange(runStart, 127));
        return SimdScanners.CompiledCharClass.GetOrCreate(ranges.ToArray(), negated: false);
    }

    private static SimdScanners.CompiledCharClass BuildClassFromStartBits(StartBits bits)
    {
        var ranges = new List<CodePointRange>(16);
        int runStart = -1;
        for (int c = 0; c < 128; c++)
        {
            bool set = bits.CanStartWith(c);
            if (set && runStart < 0) runStart = c;
            else if (!set && runStart >= 0) { ranges.Add(new CodePointRange(runStart, c - 1)); runStart = -1; }
        }
        if (bits.NonAscii)
        {
            if (runStart >= 0) ranges.Add(new CodePointRange(runStart, CodePointRangeOps.MaxUnicode));
            else ranges.Add(new CodePointRange(128, CodePointRangeOps.MaxUnicode));
        }
        else if (runStart >= 0)
        {
            ranges.Add(new CodePointRange(runStart, 127));
        }
        return SimdScanners.CompiledCharClass.GetOrCreate(ranges.ToArray(), negated: bits.NonAscii);
    }

    private static bool TryExtractLeadingLookbehindLiteral(OnigNode root, out string? lit, out bool ic)
    {
        lit = null; ic = false;
        OnigNode cur = root;
        while (cur is CaptureNode or AtomicNode) cur = cur is CaptureNode c ? c.Body : ((AtomicNode)cur).Body;
        if (cur is SequenceNode seq && seq.Items.Length > 0) cur = seq.Items[0];
        if (cur is not LookaroundNode { IsPositive: true, IsLookbehind: true } lb) return false;
        if (lb.Body is not AtomNode a || a.Text.Length == 0 || a.HasSurrogate) return false;
        lit = a.Text;
        ic = a.IgnoreCase;
        return true;
    }

    private static bool TryExtractLeadingLiteral(OnigNode node, out string? lit, out bool ic)
    {
        lit = null; ic = false;
        switch (node)
        {
            case AtomNode a when a.Text.Length > 0 && !a.HasSurrogate:
                lit = a.Text; ic = a.IgnoreCase; return true;
            case CaptureNode c: return TryExtractLeadingLiteral(c.Body, out lit, out ic);
            case AtomicNode at: return TryExtractLeadingLiteral(at.Body, out lit, out ic);
            case LookaroundNode { IsPositive: true, IsLookbehind: false } la:
                return TryExtractLeadingLiteral(la.Body, out lit, out ic);
            case SequenceNode seq:
                for (int i = 0; i < seq.Items.Length; i++)
                {
                    if (seq.Items[i] is AssertionNode or KeepNode || (seq.Items[i] is LookaroundNode la && (!la.IsPositive || la.IsLookbehind)))
                        continue;
                    return TryExtractLeadingLiteral(seq.Items[i], out lit, out ic);
                }
                return false;
            case QuantifierNode { Min: >= 1 } q:
                return TryExtractLeadingLiteral(q.Body, out lit, out ic);
            default:
                return false;
        }
    }

    private static bool TryExtractLeadingMultiLiterals(OnigNode node, out string[]? literals, out bool ic)
    {
        literals = null; ic = false;
        while (node is CaptureNode or AtomicNode) node = node is CaptureNode c ? c.Body : ((AtomicNode)node).Body;
        if (node is SequenceNode seq)
        {
            int idx = 0;
            while (idx < seq.Items.Length && seq.Items[idx] is AssertionNode) idx++;
            if (idx < seq.Items.Length) node = seq.Items[idx];
            while (node is CaptureNode or AtomicNode) node = node is CaptureNode c ? c.Body : ((AtomicNode)node).Body;
        }
        if (node is not AlternativeNode alt || alt.Branches.Length is < 2 or > 64) return false;

        var list = new string[alt.Branches.Length];
        for (int i = 0; i < alt.Branches.Length; i++)
        {
            if (!TryExtractLeadingLiteral(alt.Branches[i], out string? l, out bool bic) || l is null || l.Length == 0)
                return false;
            if (i == 0) ic = bic;
            else if (bic != ic) return false;
            list[i] = l;
        }
        literals = list;
        return true;
    }

    private static bool TryExtractInnerLiteralWithPrefix(
        OnigNode root,
        bool hasBackrefs,
        bool hasLookbehind,
        string? requiredLit,
        SimdScanners.CompiledCharClass? reqUnitsCc,
        StartBits startBits,
        out Prefilter? prefilter)
    {
        prefilter = null;
        if (root is not SequenceNode seq || seq.Items.Length < 2) return false;

        int idx = 0;
        bool hadLeadingAssertion = false;
        while (idx < seq.Items.Length && seq.Items[idx] is AssertionNode)
        {
            hadLeadingAssertion = true;
            idx++;
        }
        if (idx + 1 >= seq.Items.Length) return false;

        static OnigNode Unwrap(OnigNode n)
        {
            while (n is CaptureNode or AtomicNode) n = n is CaptureNode c ? c.Body : ((AtomicNode)n).Body;
            return n;
        }

        // Check 1-stage prefix loop + required literal (e.g., [\t ]*+(alias), [\w.+-]+@, [a-zA-Z]+ing)
        var p0 = Unwrap(seq.Items[idx]);
        if (p0 is QuantifierNode q && q.Body is CharClassNode cc && !cc.IsEmpty && cc.GetCompiled().CanStepBmpFast
            && TryExtractLeadingLiteral(seq.Items[idx + 1], out string? lit, out bool litIc) && lit is { Length: >= 2 } && !HasSurrogate(lit)
            && (!litIc || SimdScanners.CanUseUnicodeIgnoreCaseFast(lit)))
        {
            bool disjoint = IsLiteralFirstCharDisjoint(lit, litIc, cc.Ranges);
            if (!disjoint && lit.Length < 2) return false;
            bool skipPast = disjoint && !hadLeadingAssertion && q.QuantifierType == QuantifierType.Possessive
                && q.Max == int.MaxValue && !hasBackrefs && !hasLookbehind;
            prefilter = new Prefilter
            {
                Kind = PrefilterKind.InnerLiteralWithPrefixClass,
                Literal = lit,
                IgnoreCaseLiteral = litIc ? new SimdScanners.UnicodeIgnoreCaseLiteral(lit) : null,
                PrefixLoopClass = cc.GetCompiled(),
                PrefixLoopMin = q.Min,
                PrefixLoopMax = q.Max,
                SkipPastInnerLiteralOnFail = skipPast,
                RequiredLiteral = requiredLit,
                RequiredUnitsClass = reqUnitsCc,
                StartBits = startBits,
            };
            return true;
        }

        // Check optional line-start char-class prefix + required literal: e.g. `(^\s+)?(//).*$`!
        if (!hadLeadingAssertion && !hasBackrefs && !hasLookbehind
            && p0 is QuantifierNode { Min: 0, Max: 1 } optLineQ
            && Unwrap(optLineQ.Body) is SequenceNode { Items.Length: 2 } optSeq
            && optSeq.Items[0] is AssertionNode { AssertionKind: OnigAssertionKind.LineStart }
            && Unwrap(optSeq.Items[1]) is QuantifierNode { Body: CharClassNode lineCc }
            && !lineCc.IsEmpty && !lineCc.IsDotAll
            && TryExtractLeadingLiteral(seq.Items[idx + 1], out string? lineLit, out bool lineLitIc)
            && lineLit is { Length: >= 2 } && !HasSurrogate(lineLit) && !lineLitIc)
        {
            prefilter = new Prefilter
            {
                Kind = PrefilterKind.InnerLiteralWithPrefixClass,
                Literal = lineLit,
                PrefixLoopClass = lineCc.GetCompiled(),
                PrefixLoopMin = 0,
                PrefixLoopMax = int.MaxValue,
                PrefixRequiresLineStart = true,
                SkipPastInnerLiteralOnFail = false,
                RequiredLiteral = requiredLit,
                RequiredUnitsClass = reqUnitsCc,
                StartBits = startBits,
            };
            return true;
        }

        // General Reverse-Reachable Inner Literal or Small Anchor Class (e.g. `tm-element-access`, `tm-member-ident`, `ident-not-prefixed`):
        // Sound even with leading assertions (\b) or lookbehinds when SkipPastInnerLiteralOnFail == false!
        if (!hasBackrefs)
        {
            for (int k = seq.Items.Length - 1; k >= 1; k--)
            {
                var anchorItem = seq.Items[k];
                if (TryExtractLeadingLiteral(anchorItem, out string? innerLit, out bool innerIc)
                    && innerLit is { Length: > 0 } && !innerIc && !HasSurrogate(innerLit))
                {
                    var unionRanges = new List<CodePointRange>(16);
                    int minPrefix = 0;
                    bool okPrefix = true;
                    for (int p = 0; p < k; p++)
                    {
                        if (!TryCollectPrefixRanges(seq.Items[p], unionRanges)) { okPrefix = false; break; }
                        minPrefix += seq.Items[p].MinLength;
                    }
                    if (!okPrefix || unionRanges.Count == 0) continue;

                    var normalized = CodePointRangeOps.Normalize(unionRanges);
                    if (innerLit.Length == 1 && CodePointRangeOps.Contains(normalized, innerLit[0]))
                        continue;
                    CodePointRangeOps.BuildAsciiBitmap(normalized, out ulong pLo, out ulong pHi);
                    if (Polyfill.PopCount(pLo) + Polyfill.PopCount(pHi) >= 110)
                        continue;

                    var prefixCc = SimdScanners.CompiledCharClass.GetOrCreate(normalized, negated: false);
                    prefilter = new Prefilter
                    {
                        Kind = PrefilterKind.InnerLiteralWithPrefixClass,
                        Literal = innerLit,
                        PrefixLoopClass = prefixCc,
                        PrefixLoopMin = minPrefix,
                        PrefixLoopMax = int.MaxValue,
                        SkipPastInnerLiteralOnFail = false,
                        RequiredLiteral = requiredLit,
                        RequiredUnitsClass = reqUnitsCc,
                        StartBits = startBits,
                    };
                    return true;
                }

                // 2-stage reverse walk inside positive lookahead (e.g. `tm-member-ident`: `ident(?=\s*(?:(?:\?\s*)?\.|->)...)`):
                if (anchorItem is LookaroundNode { IsPositive: true, IsLookbehind: false } posLa
                    && Unwrap(posLa.Body) is SequenceNode { Items.Length: >= 2 } laSeq
                    && Unwrap(laSeq.Items[0]) is QuantifierNode { Body: CharClassNode midCc } midQ
                    && !midCc.IsEmpty && !midCc.IsDotAll && !midCc.Negated)
                {
                    var second = laSeq.Items[1];
                    string? laLit = null;
                    SimdScanners.CompiledCharClass? laAnchorCc = null;
                    CodePointRange[]? anchorRanges = null;

                    if (TryExtractLeadingLiteral(second, out string? l2, out bool ic2) && l2 is { Length: > 0 } && !ic2 && !HasSurrogate(l2))
                    {
                        laLit = l2;
                        anchorRanges = [new CodePointRange(l2[0], l2[0])];
                    }
                    else if (OnigAnalyzer.ComputeBits(second) is var sb2 && !sb2.Empty && !sb2.NonAscii && !sb2.End)
                    {
                        int pop = Polyfill.PopCount(sb2.Low) + Polyfill.PopCount(sb2.High);
                        if (pop is >= 1 and <= 4)
                        {
                            anchorRanges = BuildRangesFromAsciiBits(sb2.Low, sb2.High);
                            laAnchorCc = SimdScanners.CompiledCharClass.GetOrCreate(anchorRanges, negated: false);
                        }
                    }

                    if (anchorRanges is not null)
                    {
                        var unionRanges = new List<CodePointRange>(16);
                        int minPrefix = 0;
                        bool okPrefix = true;
                        for (int p = 0; p < k; p++)
                        {
                            if (!TryCollectPrefixRanges(seq.Items[p], unionRanges)) { okPrefix = false; break; }
                            minPrefix += seq.Items[p].MinLength;
                        }
                        if (okPrefix && unionRanges.Count > 0)
                        {
                            var norm1 = CodePointRangeOps.Normalize(unionRanges);
                            var norm2 = midCc.Ranges;
                            if (CodePointRangeOps.AreDisjoint(norm1, norm2)
                                && CodePointRangeOps.AreDisjoint(anchorRanges, norm2)
                                && (laLit is { Length: >= 2 } || CodePointRangeOps.AreDisjoint(anchorRanges, norm1)))
                            {
                                var prefixCc1 = SimdScanners.CompiledCharClass.GetOrCreate(norm1, negated: false);
                                var prefixCc2 = midCc.GetCompiled();
                                prefilter = new Prefilter
                                {
                                    Kind = PrefilterKind.InnerLiteralWithPrefixClass,
                                    Literal = laLit,
                                    InnerClass = laAnchorCc,
                                    PrefixLoopClass = prefixCc1,
                                    PrefixLoopMin = minPrefix,
                                    PrefixLoopMax = int.MaxValue,
                                    PrefixLoopClass2 = prefixCc2,
                                    PrefixLoopMin2 = midQ.Min,
                                    PrefixLoopMax2 = midQ.Max,
                                    SkipPastInnerLiteralOnFail = false,
                                    RequiredLiteral = requiredLit,
                                    RequiredUnitsClass = reqUnitsCc,
                                    StartBits = startBits,
                                };
                                return true;
                            }
                        }
                    }
                }
            }
        }

        return false;
    }

    private static CodePointRange[] BuildRangesFromAsciiBits(ulong lo, ulong hi)
    {
        var list = new List<CodePointRange>(4);
        for (int c = 0; c < 128; c++)
        {
            if ((((c < 64 ? lo : hi) >> (c & 63)) & 1UL) != 0)
                list.Add(new CodePointRange(c, c));
        }
        return CodePointRangeOps.Normalize(list);
    }

    private static bool TryCollectPrefixRanges(OnigNode node, List<CodePointRange> output)
    {
        switch (node)
        {
            case EmptyNode or AssertionNode or KeepNode:
                return true;
            case AtomNode a when !a.HasSurrogate:
                for (int i = 0; i < a.Text.Length; i++)
                {
                    char c = a.Text[i];
                    if (a.IgnoreCase)
                    {
                        var eq = OnigUnicode.CaseClass(c);
                        for (int j = 0; j < eq.Length; j++) output.Add(new CodePointRange(eq[j], eq[j]));
                    }
                    else output.Add(new CodePointRange(c, c));
                }
                return true;
            case CharClassNode cc when !cc.IsDotAll && !cc.IsDotNonNewline && !cc.Negated:
                output.AddRange(cc.Ranges);
                return true;
            case CaptureNode c: return TryCollectPrefixRanges(c.Body, output);
            case AtomicNode at: return TryCollectPrefixRanges(at.Body, output);
            case QuantifierNode q: return TryCollectPrefixRanges(q.Body, output);
            case SequenceNode s:
                for (int i = 0; i < s.Items.Length; i++)
                    if (!TryCollectPrefixRanges(s.Items[i], output)) return false;
                return true;
            case AlternativeNode alt:
                for (int i = 0; i < alt.Branches.Length; i++)
                    if (!TryCollectPrefixRanges(alt.Branches[i], output)) return false;
                return true;
            case LookaroundNode { IsLookbehind: false }:
                return true;
            default:
                return false;
        }
    }

    private static bool TryExtractFixedDistanceLiteral(
        OnigNode root,
        string? requiredLit,
        SimdScanners.CompiledCharClass? reqUnitsCc,
        StartBits startBits,
        out Prefilter? prefilter)
    {
        prefilter = null;
        if (root is not SequenceNode seq || seq.Items.Length < 2) return false;
        int offset = 0;
        for (int i = 0; i < seq.Items.Length; i++)
        {
            var item = seq.Items[i];
            if (i > 0 && TryExtractLeadingLiteral(item, out string? lit, out bool ic) && lit is { Length: >= 1 } && !HasSurrogate(lit)
                && (!ic || SimdScanners.CanUseUnicodeIgnoreCaseFast(lit)))
            {
                if (lit.Length >= 2 || offset <= 8)
                {
                    prefilter = new Prefilter
                    {
                        Kind = PrefilterKind.FixedDistanceLiteral,
                        Literal = lit,
                        IgnoreCaseLiteral = ic ? new SimdScanners.UnicodeIgnoreCaseLiteral(lit) : null,
                        FixedOffset = offset,
                        RequiredLiteral = requiredLit,
                        RequiredUnitsClass = reqUnitsCc,
                        StartBits = startBits,
                    };
                    return true;
                }
            }
            if (!item.IsFixedLength) break;
            offset += item.MinLength;
            if (offset > 32) break;
        }
        return false;
    }

    private static bool IsLiteralFirstCharDisjoint(string lit, bool ic, CodePointRange[] ranges)
    {
        int cp = lit[0];
        if (!ic) return !CodePointRangeOps.Contains(ranges, cp);
        var eq = OnigUnicode.CaseClass(cp);
        for (int i = 0; i < eq.Length; i++)
            if (CodePointRangeOps.Contains(ranges, eq[i])) return false;
        return true;
    }
}
