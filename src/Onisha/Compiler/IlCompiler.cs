using System.Buffers;
using System.Diagnostics;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Onisha.Analysis;
using Onisha.Ast;
using Onisha.Bytecode;
using Onisha.Simd;
using Onisha.Unicode;

namespace Onisha.Compiler;

/// <summary>
/// Return codes from Tier-1 compiled IL delegates:
/// 0 = NoMatch, 1 = Matched, 2 = BacktrackLimitExceeded, 3 = TimedOut, 4 = Cancelled, 6 = FallbackToVm (surrogate hit).
/// </summary>
internal static class IlStatus
{
    public const int NoMatch = 0;
    public const int Matched = 1;
    public const int BacktrackLimitExceeded = 2;
    public const int TimedOut = 3;
    public const int Cancelled = 4;
    public const int FallbackToVm = 6;
}

internal unsafe delegate int CompiledMatchDelegate(
    char* pText,
    int textLen,
    int startAt,
    int scanFrom,
    bool anchoredAtScanFrom,
    int* pCaps,
    CompiledResources res,
    int btBudget,
    ref int[]? btArr,
    long deadlineTicks);

internal sealed class CompiledIlArtifact
{
    public readonly CompiledMatchDelegate Delegate;
    public readonly CompiledResources Resources;

    public CompiledIlArtifact(CompiledMatchDelegate @delegate, CompiledResources resources)
    {
        Delegate = @delegate;
        Resources = resources;
    }
}

/// <summary>
/// Precomputed O(1) first-char bucketed literal alternation table with mathematically exact
/// <see cref="Entry.HasLaterOverlap"/> pruning (zero backtracking for prefix-disjoint keywords,
/// 100% exact Oniguruma ordered backtracking when prefixes overlap!).
/// </summary>
public sealed class CompiledLiteralAlt
{
    public readonly struct Entry
    {
        public readonly string Text;
        public readonly int Length;
        public readonly char SecondChar; // '\0' if Length == 1
        public readonly bool HasLaterOverlap;

        public Entry(string text, bool hasLaterOverlap)
        {
            Text = text;
            Length = text.Length;
            SecondChar = text.Length > 1 ? text[1] : '\0';
            HasLaterOverlap = hasLaterOverlap;
        }
    }

    private readonly Entry[][] _buckets; // 128 ASCII buckets
    private readonly Entry[] _nonAscii;
    private readonly bool _asciiIgnoreCase;
    public readonly bool CanMatchEmpty;
    public readonly bool AnyOverlap;

    public CompiledLiteralAlt(string[] literals, bool asciiIgnoreCase)
    {
        _asciiIgnoreCase = asciiIgnoreCase;
        var lists = new List<string>[128];
        var nonAsciiList = new List<string>();
        bool canEmpty = false;

        for (int i = 0; i < literals.Length; i++)
        {
            string s = literals[i];
            if (s.Length == 0)
            {
                canEmpty = true;
                continue;
            }
            string stored = asciiIgnoreCase ? ToLowerAscii(s) : s;
            char first = stored[0];
            if (first < 128)
            {
                lists[first] ??= new List<string>(4);
                lists[first].Add(stored);
            }
            else
            {
                nonAsciiList.Add(stored);
            }
        }

        CanMatchEmpty = canEmpty;
        bool anyOverlap = canEmpty;
        _buckets = new Entry[128][];
        for (int c = 0; c < 128; c++)
        {
            if (lists[c] is { } list)
            {
                var arr = BuildBucket(list, ref anyOverlap);
                _buckets[c] = arr;
            }
            else
            {
                _buckets[c] = [];
            }
        }

        if (asciiIgnoreCase)
        {
            // Point uppercase A-Z buckets directly to lowercase a-z buckets
            for (int c = 'A'; c <= 'Z'; c++)
                _buckets[c] = _buckets[c | 0x20];
        }

        _nonAscii = nonAsciiList.Count > 0 ? BuildBucket(nonAsciiList, ref anyOverlap) : [];
        AnyOverlap = anyOverlap;
    }

    private static string ToLowerAscii(string s)
    {
        char[] buf = new char[s.Length];
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            buf[i] = c is >= 'A' and <= 'Z' ? (char)(c | 0x20) : c;
        }
        return new string(buf);
    }

    private static Entry[] BuildBucket(List<string> items, ref bool anyOverlap)
    {
        var arr = new Entry[items.Count];
        for (int i = 0; i < items.Count; i++)
        {
            string a = items[i];
            bool overlap = false;
            for (int j = i + 1; j < items.Count; j++)
            {
                string b = items[j];
                if (a.Length <= b.Length
                    ? b.AsSpan().StartsWith(a.AsSpan(), StringComparison.Ordinal)
                    : a.AsSpan().StartsWith(b.AsSpan(), StringComparison.Ordinal))
                {
                    overlap = true;
                    anyOverlap = true;
                    break;
                }
            }
            arr[i] = new Entry(a, overlap);
        }
        return arr;
    }

    /// <summary>
    /// Searches the bucket starting at <paramref name="startIdx"/>.
    /// Returns matched length (>= 0) on match, or -1 if no remaining entry matches.
    /// Sets <paramref name="nextIdx"/> to the next index to try on backtrack (or -1 if no later entry can overlap!).
    /// </summary>
    [MethodImpl(Polyfill.AggressiveOptimization)]
    public unsafe int MatchNext(char* pText, int textLen, int pos, int startIdx, out int nextIdx)
    {
        nextIdx = -1;
        if (pos >= textLen) return -1;

        int rem = textLen - pos;
        char c0 = pText[pos];
        if (_asciiIgnoreCase && c0 >= 128) return -2; // FallbackToVm for Unicode folds ('ſ'/'K'/'ß'/'ﬀ'/...)
        var bucket = c0 < 128 ? _buckets[c0] : _nonAscii;
        int count = bucket.Length;
        if ((uint)startIdx >= (uint)count) return -1;

        if (!_asciiIgnoreCase)
        {
            char c1 = rem > 1 ? pText[pos + 1] : '\0';
            for (int i = startIdx; i < count; i++)
            {
                ref readonly var e = ref bucket[i];
                int len = e.Length;
                if (len > rem)
                {
                    // Near end of string: check if remaining tail has any non-ASCII char that could multi-fold (e.g. 'ﬀ'/'ß' matching 2 ASCII chars)!
                    for (int k = 2; k < rem; k++)
                        if (pText[pos + k] >= 128) return -2;
                    continue;
                }
                if (len == 1)
                {
                    if (c0 < 128 || c0 == e.Text[0])
                    {
                        nextIdx = e.HasLaterOverlap ? i + 1 : -1;
                        return 1;
                    }
                    continue;
                }
                if (e.SecondChar != c1) continue;
                if (len == 2 || EqualsTail(pText + pos + 2, e.Text, 2, len - 2))
                {
                    if (c0 < 128 || c0 == e.Text[0])
                    {
                        nextIdx = e.HasLaterOverlap ? i + 1 : -1;
                        return len;
                    }
                }
            }
            return -1;
        }
        else
        {
            char c1Raw = rem > 1 ? pText[pos + 1] : '\0';
            if (c1Raw >= 128) return -2;
            char c1Lower = c1Raw is >= 'A' and <= 'Z' ? (char)(c1Raw | 0x20) : c1Raw;
            for (int i = startIdx; i < count; i++)
            {
                ref readonly var e = ref bucket[i];
                int len = e.Length;
                if (len > rem)
                {
                    // Near end of string: check if remaining tail has any non-ASCII char that could multi-fold (e.g. 'ﬀ'/'ß' matching 2 ASCII chars)!
                    for (int k = 2; k < rem; k++)
                        if (pText[pos + k] >= 128) return -2;
                    continue;
                }
                if (len == 1)
                {
                    nextIdx = e.HasLaterOverlap ? i + 1 : -1;
                    return 1;
                }
                if (e.SecondChar != c1Lower) continue;
                if (len == 2)
                {
                    nextIdx = e.HasLaterOverlap ? i + 1 : -1;
                    return 2;
                }
                int eq = EqualsAsciiIcTail(pText + pos + 2, e.Text, 2, len - 2);
                if (eq < 0) return -2;
                if (eq > 0)
                {
                    nextIdx = e.HasLaterOverlap ? i + 1 : -1;
                    return len;
                }
            }
            return -1;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe bool EqualsTail(char* p, string lit, int offset, int count)
    {
        fixed (char* pLit = lit)
        {
            char* q = pLit + offset;
            int i = 0;
            while (i + 4 <= count)
            {
                if (*(ulong*)(p + i) != *(ulong*)(q + i)) return false;
                i += 4;
            }
            while (i < count)
            {
                if (p[i] != q[i]) return false;
                i++;
            }
            return true;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static unsafe int EqualsAsciiIcTail(char* p, string lowerLit, int offset, int count)
    {
        fixed (char* pLit = lowerLit)
        {
            char* q = pLit + offset;
            for (int i = 0; i < count; i++)
            {
                char ch = p[i];
                if (ch >= 128) return -1;
                char lc = ch is >= 'A' and <= 'Z' ? (char)(ch | 0x20) : ch;
                if (lc != q[i]) return 0;
            }
            return 1;
        }
    }
}

public sealed class CompiledResources
{
    public required Prefilter Prefilter;
    public required SimdScanners.CompiledCharClass[] CharClasses;
    public required byte[][] AsciiTables;
    public required string[] Literals;
    public required SimdScanners.AsciiIgnoreCaseLiteral[] AsciiIcLiterals;
    public required SimdScanners.UnicodeIgnoreCaseLiteral[] UnicodeIcLiterals;
    public required OnigLiteralTable[] LiteralTables;
    public required CompiledLiteralAlt[] LiteralAlts;
    public required StartBits[] StartBitsArr;
    public required int MinLength;
    public required int CaptureCount;
    public required bool NeedsBacktrack;
    public required bool UsesKeep;
    public required bool HasRequired;
}

/// <summary>
/// Engine 3: Tier-1 DynamicMethod IL JIT compiler (copied &amp; extended from Regine for Oniguruma 6.9.10!).
/// Uses raw pinned pointers (<c>char*</c>/<c>int*</c>) for zero-bounds-check x64 codegen that runs identically
/// on .NET 10, .NET 11, AND .NET Framework 4.8.1 (<c>netstandard2.0</c>)!
/// Supports both full search AND single-position <c>anchoredAtScanFrom</c> (<c>MatchAt</c>) for <see cref="OnigScanner"/>.
/// </summary>
public static unsafe class IlCompiler
{
    // Cached MethodInfos for fast IL emission
    private static readonly FieldInfo s_resPrefilter = typeof(CompiledResources).GetField(nameof(CompiledResources.Prefilter))!;
    private static readonly FieldInfo s_resCharClasses = typeof(CompiledResources).GetField(nameof(CompiledResources.CharClasses))!;
    private static readonly FieldInfo s_resAsciiTables = typeof(CompiledResources).GetField(nameof(CompiledResources.AsciiTables))!;
    private static readonly FieldInfo s_resLiterals = typeof(CompiledResources).GetField(nameof(CompiledResources.Literals))!;
    private static readonly FieldInfo s_resAsciiIcLiterals = typeof(CompiledResources).GetField(nameof(CompiledResources.AsciiIcLiterals))!;
    private static readonly FieldInfo s_resUnicodeIcLiterals = typeof(CompiledResources).GetField(nameof(CompiledResources.UnicodeIcLiterals))!;
    private static readonly FieldInfo s_resLiteralTables = typeof(CompiledResources).GetField(nameof(CompiledResources.LiteralTables))!;
    private static readonly FieldInfo s_resLiteralAlts = typeof(CompiledResources).GetField(nameof(CompiledResources.LiteralAlts))!;
    private static readonly FieldInfo s_resStartBitsArr = typeof(CompiledResources).GetField(nameof(CompiledResources.StartBitsArr))!;
    private static readonly FieldInfo s_asciiWordTable = typeof(IlHelpers).GetField(nameof(IlHelpers.AsciiWordTable))!;

    private static readonly MethodInfo s_findLastRequired = typeof(IlHelpers).GetMethod(nameof(IlHelpers.FindLastRequired))!;
    private static readonly MethodInfo s_findNextCandidate = typeof(IlHelpers).GetMethod(nameof(IlHelpers.FindNextCandidate))!;
    private static readonly MethodInfo s_isInsideSurrogatePair = typeof(IlHelpers).GetMethod(nameof(IlHelpers.IsInsideSurrogatePair))!;
    private static readonly MethodInfo s_matchLiteral = typeof(IlHelpers).GetMethod(nameof(IlHelpers.MatchLiteral))!;
    private static readonly MethodInfo s_matchAsciiIc = typeof(IlHelpers).GetMethod(nameof(IlHelpers.MatchAsciiIc))!;
    private static readonly MethodInfo s_matchUnicodeIc = typeof(IlHelpers).GetMethod(nameof(IlHelpers.MatchUnicodeIc))!;
    private static readonly MethodInfo s_matchesCharClass = typeof(IlHelpers).GetMethod(nameof(IlHelpers.MatchesCharClass))!;
    private static readonly MethodInfo s_countRunBmp = typeof(IlHelpers).GetMethod(nameof(IlHelpers.CountRunBmp))!;
    private static readonly MethodInfo s_countRunNegatedSafe = typeof(IlHelpers).GetMethod(nameof(IlHelpers.CountRunNegatedSafe))!;
    private static readonly MethodInfo s_countRunDotNlSafe = typeof(IlHelpers).GetMethod(nameof(IlHelpers.CountRunDotNlSafe))!;
    private static readonly MethodInfo s_countRunDotAllSafe = typeof(IlHelpers).GetMethod(nameof(IlHelpers.CountRunDotAllSafe))!;
    private static readonly MethodInfo s_findCharInRange = typeof(IlHelpers).GetMethod(nameof(IlHelpers.FindCharInRange))!;
    private static readonly MethodInfo s_findCharReverseInRange = typeof(IlHelpers).GetMethod(nameof(IlHelpers.FindCharReverseInRange))!;
    private static readonly MethodInfo s_evalAssertSet = typeof(IlHelpers).GetMethod(nameof(IlHelpers.EvalAssertSet))!;
    private static readonly MethodInfo s_evalAssertLiteralTable = typeof(IlHelpers).GetMethod(nameof(IlHelpers.EvalAssertLiteralTable))!;
    private static readonly MethodInfo s_isWordBoundary = typeof(IlHelpers).GetMethod(nameof(IlHelpers.IsWordBoundary))!;
    private static readonly MethodInfo s_matchBackRef = typeof(IlHelpers).GetMethod(nameof(IlHelpers.MatchBackRef))!;
    private static readonly MethodInfo s_matchLiteralAlt = typeof(CompiledLiteralAlt).GetMethod(nameof(CompiledLiteralAlt.MatchNext))!;
    private static readonly MethodInfo s_canStartWith = typeof(IlHelpers).GetMethod(nameof(IlHelpers.CanStartWith))!;
    private static readonly MethodInfo s_growBtStack = typeof(IlHelpers).GetMethod(nameof(IlHelpers.GrowBtStack))!;
    private static readonly MethodInfo s_getTimestamp = typeof(Stopwatch).GetMethod(nameof(Stopwatch.GetTimestamp))!;

    internal static CompiledIlArtifact? TryCompile(AnalyzedOnigPattern analyzed, int maxExpandedNodes = OnigOptions.DefaultMaxIlExpandedNodes)
    {
        if (!Polyfill.IsDynamicCodeSupported)
            return null;

        // Features handled exclusively by Tier-0 Bytecode VM
        if (analyzed.HasConditionals || analyzed.HasAbsent || analyzed.HasGraphemeBoundary)
            return null;

        // Verify eligibility & estimate IL node budget + backtracking need
        var capMap = new Dictionary<int, CaptureNode>();
        CollectAllCaptures(analyzed.OptimizedRoot, capMap);
        var check = new EligibilityChecker(maxExpandedNodes, analyzed.OptimizedRoot, capMap, analyzed.Parsed.CalledGroups);
        if (!check.CheckNode(analyzed.OptimizedRoot, insideQuantifierOrAlt: false, atEndOfRoot: !analyzed.Parsed.CalledGroups.Contains(0)))
            return null;

        bool usesCalls = analyzed.HasCalls;
        bool needsBacktrack = check.NeedsBacktrack || usesCalls;
        bool usesKeep = analyzed.HasKeep;
        int captureCount = analyzed.Parsed.CaptureCount;

#pragma warning disable IL3050 // Guarded by Polyfill.IsDynamicCodeSupported above
        var dm = new DynamicMethod(
            name: "Onisha_Match",
            returnType: typeof(int),
            parameterTypes:
            [
                typeof(char*),                // arg 0: pText
                typeof(int),                  // arg 1: textLen
                typeof(int),                  // arg 2: startAt
                typeof(int),                  // arg 3: scanFrom
                typeof(bool),                 // arg 4: anchoredAtScanFrom
                typeof(int*),                 // arg 5: pCaps
                typeof(CompiledResources),    // arg 6: res
                typeof(int),                  // arg 7: btBudget
                typeof(int[]).MakeByRefType(),// arg 8: ref btArr
                typeof(long),                 // arg 9: deadlineTicks
            ],
            m: typeof(IlCompiler).Module,
            skipVisibility: true);
#pragma warning restore IL3050

        var emitter = new Emitter(dm.GetILGenerator(), analyzed, needsBacktrack, usesKeep, usesCalls, captureCount, check.HasUnconditionalCaptures);
        if (!emitter.EmitFullMethod())
            return null;

        var resources = emitter.BuildResources();
        var del = (CompiledMatchDelegate)dm.CreateDelegate(typeof(CompiledMatchDelegate));
        return new CompiledIlArtifact(del, resources);
    }

    /// <summary>
    /// Detects if an AlternativeNode is a pure literal / prefix-factored literal trie
    /// (CS or ASCII-IC, no surrogates, no captures/assertions) with 4 to 2048 literals.
    /// </summary>
    private static bool TryFlattenLiteralTrie(AlternativeNode alt, out string[] literals, out bool asciiIgnoreCase)
    {
        literals = [];
        asciiIgnoreCase = false;
        var list = new List<string>(Math.Max(8, alt.Branches.Length));
        bool? icMode = null;

        if (!CollectLiteralTrie(alt, "", list, ref icMode, maxLiterals: 2048))
            return false;

        if (list.Count < 4)
            return false;

        // Ensure an empty branch (if any) only appears at the very end so left-to-right priority is preserved!
        for (int i = 0; i < list.Count - 1; i++)
            if (list[i].Length == 0) return false;

        literals = list.ToArray();
        asciiIgnoreCase = icMode ?? false;
        return true;
    }

    private static bool CollectLiteralTrie(OnigNode node, string prefix, List<string> output, ref bool? icMode, int maxLiterals)
    {
        if (output.Count >= maxLiterals) return false;

        switch (node)
        {
            case EmptyNode:
                output.Add(prefix);
                return true;

            case AtomNode a:
                if (a.HasSurrogate) return false;
                if (a.IgnoreCase)
                {
                    if (!a.IsAsciiOnly) return false;
                    if (icMode == false) return false;
                    icMode = true;
                }
                else
                {
                    if (icMode == true && HasAsciiLetter(a.Text)) return false;
                    if (icMode is null && HasAsciiLetter(a.Text)) icMode = false;
                }
                output.Add(prefix.Length == 0 ? a.Text : prefix + a.Text);
                return true;

            case SequenceNode seq:
                return CollectSequenceTrie(seq.Items, 0, prefix, output, ref icMode, maxLiterals);

            case AlternativeNode alt:
                if (TryExtractAsciiMultiFoldAtom(alt, out var mfAtom))
                {
                    if (icMode == false) return false;
                    icMode = true;
                    output.Add(prefix.Length == 0 ? mfAtom!.Text : prefix + mfAtom!.Text);
                    return true;
                }
                for (int i = 0; i < alt.Branches.Length; i++)
                {
                    if (!CollectLiteralTrie(alt.Branches[i], prefix, output, ref icMode, maxLiterals))
                        return false;
                }
                return true;

            case QuantifierNode { Min: 0, Max: 1, QuantifierType: QuantifierType.Greedy } opt:
                if (!CollectLiteralTrie(opt.Body, prefix, output, ref icMode, maxLiterals))
                    return false;
                if (output.Count >= maxLiterals) return false;
                output.Add(prefix);
                return true;

            default:
                return false;
        }
    }

    private static bool CollectSequenceTrie(OnigNode[] items, int idx, string prefix, List<string> output, ref bool? icMode, int maxLiterals)
    {
        if (output.Count >= maxLiterals) return false;
        if (idx >= items.Length)
        {
            output.Add(prefix);
            return true;
        }
        if (idx == items.Length - 1)
            return CollectLiteralTrie(items[idx], prefix, output, ref icMode, maxLiterals);

        var item = items[idx];
        if (item is AtomNode lead)
        {
            if (lead.HasSurrogate) return false;
            if (lead.IgnoreCase)
            {
                if (!lead.IsAsciiOnly) return false;
                if (icMode == false) return false;
                icMode = true;
            }
            else
            {
                if (icMode == true && HasAsciiLetter(lead.Text)) return false;
                if (icMode is null && HasAsciiLetter(lead.Text)) icMode = false;
            }
            string nextPrefix = prefix.Length == 0 ? lead.Text : prefix + lead.Text;
            return CollectSequenceTrie(items, idx + 1, nextPrefix, output, ref icMode, maxLiterals);
        }

        // Multi-char Unicode fold alternative emitted by OnigParser under (?i), e.g. (?:ff|ﬀ), (?:st|[ﬅﬆ])!
        // Safe because CompiledLiteralAlt bails out (-2 -> FallbackToVm) on ANY non-ASCII input char!
        if (TryExtractAsciiMultiFoldAtom(item, out var mfLead))
        {
            if (icMode == false) return false;
            icMode = true;
            string nextPrefix = prefix.Length == 0 ? mfLead!.Text : prefix + mfLead!.Text;
            return CollectSequenceTrie(items, idx + 1, nextPrefix, output, ref icMode, maxLiterals);
        }

        // Expand optional literal prefix e.g. `s?byte`, `n?u?int` in exact greedy order!
        if (item is QuantifierNode { Min: 0, Max: 1, QuantifierType: QuantifierType.Greedy } optQ
            && optQ.Body is AtomNode optA && !optA.HasSurrogate && optA.Text.Length <= 4)
        {
            if (optA.IgnoreCase)
            {
                if (!optA.IsAsciiOnly) return false;
                if (icMode == false) return false;
                icMode = true;
            }
            else
            {
                if (icMode == true && HasAsciiLetter(optA.Text)) return false;
                if (icMode is null && HasAsciiLetter(optA.Text)) icMode = false;
            }
            string withOpt = prefix.Length == 0 ? optA.Text : prefix + optA.Text;
            if (!CollectSequenceTrie(items, idx + 1, withOpt, output, ref icMode, maxLiterals)) return false;
            return CollectSequenceTrie(items, idx + 1, prefix, output, ref icMode, maxLiterals);
        }

        return false;
    }

    private static bool TryExtractAsciiMultiFoldAtom(OnigNode node, out AtomNode? asciiAtom)
    {
        asciiAtom = null;
        if (node is not AlternativeNode { Branches.Length: 2 } alt) return false;
        if (alt.Branches[0] is not AtomNode { IgnoreCase: true, IsAsciiOnly: true, HasSurrogate: false } a) return false;
        bool b1NonAscii = alt.Branches[1] switch
        {
            AtomNode b => !b.HasSurrogate && b.Text.Length == 1 && b.Text[0] >= 128,
            CharClassNode cc => !cc.Negated && !cc.IsEmpty && cc.AsciiBitmapLo == 0 && cc.AsciiBitmapHi == 0,
            _ => false,
        };
        if (!b1NonAscii) return false;
        asciiAtom = a;
        return true;
    }

    private static bool HasAsciiLetter(string s)
    {
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if ((uint)((c | 0x20) - 'a') <= ('z' - 'a')) return true;
        }
        return false;
    }

    private static bool ContainsCall(OnigNode node) => node switch
    {
        CallNode => true,
        CaptureNode c => ContainsCall(c.Body),
        AtomicNode a => ContainsCall(a.Body),
        QuantifierNode q => ContainsCall(q.Body),
        LookaroundNode l => ContainsCall(l.Body),
        SequenceNode s => s.Items.Any(ContainsCall),
        AlternativeNode a => a.Branches.Any(ContainsCall),
        _ => false,
    };

    private static bool ContainsCapture(OnigNode node) => node switch
    {
        CaptureNode => true,
        AtomicNode a => ContainsCapture(a.Body),
        QuantifierNode q => ContainsCapture(q.Body),
        LookaroundNode l => ContainsCapture(l.Body),
        SequenceNode s => s.Items.Any(ContainsCapture),
        AlternativeNode a => a.Branches.Any(ContainsCapture),
        _ => false,
    };

    private static bool ContainsCalledGroup(OnigNode node, HashSet<int> calledGroups)
    {
        if (calledGroups.Count == 0) return false;
        return node switch
        {
            CaptureNode c => calledGroups.Contains(c.Index) || ContainsCalledGroup(c.Body, calledGroups),
            AtomicNode a => ContainsCalledGroup(a.Body, calledGroups),
            QuantifierNode q => ContainsCalledGroup(q.Body, calledGroups),
            LookaroundNode l => ContainsCalledGroup(l.Body, calledGroups),
            SequenceNode s => s.Items.Any(item => ContainsCalledGroup(item, calledGroups)),
            AlternativeNode a => a.Branches.Any(b => ContainsCalledGroup(b, calledGroups)),
            _ => false,
        };
    }

    private static void CollectAllCaptures(OnigNode node, Dictionary<int, CaptureNode> map)
    {
        if (node is CaptureNode c) { map[c.Index] = c; CollectAllCaptures(c.Body, map); }
        else if (node is SequenceNode s) { for (int i = 0; i < s.Items.Length; i++) CollectAllCaptures(s.Items[i], map); }
        else if (node is AlternativeNode a) { for (int i = 0; i < a.Branches.Length; i++) CollectAllCaptures(a.Branches[i], map); }
        else if (node is QuantifierNode q) CollectAllCaptures(q.Body, map);
        else if (node is AtomicNode at) CollectAllCaptures(at.Body, map);
        else if (node is LookaroundNode la) CollectAllCaptures(la.Body, map);
    }

    /// <summary>
    /// Computes a sound lower bound on minimum match length through <see cref="CallNode"/>s
    /// (counting cyclic re-entry as 0). A positive result proves the node strictly consumes at least 1 char.
    /// </summary>
    private static int ComputeCallAwareMinLength(OnigNode node, OnigNode root, Dictionary<int, CaptureNode> captures, HashSet<int>? visiting = null)
    {
        if (node.MinLength > 0) return node.MinLength;
        switch (node)
        {
            case CallNode call:
                visiting ??= new HashSet<int>();
                if (!visiting.Add(call.TargetGroup)) return 0;
                int res = call.TargetGroup == 0
                    ? ComputeCallAwareMinLength(root, root, captures, visiting)
                    : (captures.TryGetValue(call.TargetGroup, out var cn) ? ComputeCallAwareMinLength(cn.Body, root, captures, visiting) : 0);
                visiting.Remove(call.TargetGroup);
                return res;
            case SequenceNode seq:
                int sum = 0;
                for (int i = 0; i < seq.Items.Length; i++)
                    sum = Math.Min(int.MaxValue / 2, sum + ComputeCallAwareMinLength(seq.Items[i], root, captures, visiting));
                return sum;
            case AlternativeNode alt:
                if (alt.Branches.Length == 0) return 0;
                int min = int.MaxValue;
                for (int i = 0; i < alt.Branches.Length; i++)
                {
                    int b = ComputeCallAwareMinLength(alt.Branches[i], root, captures, visiting);
                    if (b < min) min = b;
                    if (min == 0) return 0;
                }
                return min;
            case QuantifierNode q:
                if (q.Min == 0) return 0;
                int bodyMin = ComputeCallAwareMinLength(q.Body, root, captures, visiting);
                return (int)Math.Min((long)q.Min * bodyMin, int.MaxValue / 2);
            case CaptureNode c:
                return ComputeCallAwareMinLength(c.Body, root, captures, visiting);
            case AtomicNode at:
                return ComputeCallAwareMinLength(at.Body, root, captures, visiting);
            default:
                return node.MinLength;
        }
    }

    private sealed class EligibilityChecker
    {
        private int _budget;
        private readonly OnigNode _root;
        private readonly Dictionary<int, CaptureNode> _captures;
        private readonly HashSet<int> _calledGroups;
        public bool NeedsBacktrack { get; private set; }
        public bool HasUnconditionalCaptures { get; private set; } = true;

        public EligibilityChecker(int maxNodes, OnigNode root, Dictionary<int, CaptureNode> captures, HashSet<int> calledGroups)
        {
            _budget = maxNodes;
            _root = root;
            _captures = captures;
            _calledGroups = calledGroups;
        }

        public bool CheckNode(OnigNode node, bool insideQuantifierOrAlt, bool atEndOfRoot)
        {
            if (--_budget < 0) return false;

            switch (node)
            {
                case EmptyNode or KeepNode:
                    return true;

                case AtomNode a:
                    if (a.HasSurrogate) return false;
                    if (a.IgnoreCase && !SimdScanners.CanUseAsciiIgnoreCase(a.Text) && !SimdScanners.CanUseUnicodeIgnoreCaseFast(a.Text))
                        return false;
                    return true;

                case CharClassNode cc:
                    return !cc.HasAstral || cc.HasBmp; // pure astral classes -> Tier-0 VM

                case AssertionNode asrt:
                    return asrt.AssertionKind is not (OnigAssertionKind.TextSegmentBoundary or OnigAssertionKind.NotTextSegmentBoundary);

                case CallNode call:
                    if (call.TargetGroup != 0 && call.Callee is null) return false;
                    NeedsBacktrack = true;
                    HasUnconditionalCaptures = false;
                    return true;

                case CaptureNode cap:
                    if (insideQuantifierOrAlt || _calledGroups.Contains(cap.Index)) HasUnconditionalCaptures = false;
                    return CheckNode(cap.Body, insideQuantifierOrAlt, atEndOfRoot && !_calledGroups.Contains(cap.Index));

                case AtomicNode at:
                    // Atomic truncation of btSp must not drop call-return undo frames or inner captures when backtrackable
                    if (ContainsCall(at.Body) || ContainsCalledGroup(at.Body, _calledGroups)) return false;
                    if (ContainsCapture(at.Body) && insideQuantifierOrAlt) return false;
                    NeedsBacktrack = true;
                    return CheckNode(at.Body, insideQuantifierOrAlt: true, atEndOfRoot: false);

                case SequenceNode seq:
                    for (int i = 0; i < seq.Items.Length; i++)
                        if (!CheckNode(seq.Items[i], insideQuantifierOrAlt, atEndOfRoot && i == seq.Items.Length - 1)) return false;
                    return true;

                case AlternativeNode alt:
                    // Check pure literal / keyword trie fast path first (counts as 1 node!)
                    if (!ContainsCalledGroup(alt, _calledGroups) && TryFlattenLiteralTrie(alt, out var lits, out bool asciiIc))
                    {
                        var probe = new CompiledLiteralAlt(lits, asciiIc);
                        if (probe.AnyOverlap) NeedsBacktrack = true;
                        return true;
                    }

                    if (alt.Branches.Length > 1)
                    {
                        NeedsBacktrack = true;
                        HasUnconditionalCaptures = false;
                    }
                    for (int i = 0; i < alt.Branches.Length; i++)
                        if (!CheckNode(alt.Branches[i], insideQuantifierOrAlt: true, atEndOfRoot)) return false;
                    return true;

                case QuantifierNode q:
                    if (q.Max == 0)
                    {
                        if (ContainsCalledGroup(q.Body, _calledGroups))
                            return CheckNode(q.Body, insideQuantifierOrAlt: true, atEndOfRoot: false);
                        return true;
                    }
                    if (q.Min == 1 && q.Max == 1) return CheckNode(q.Body, insideQuantifierOrAlt, atEndOfRoot);

                    // Fast single-step charclass / dot / 1-char atom loops
                    if (IsSimpleLoopBody(q.Body))
                    {
                        if (q.QuantifierType != QuantifierType.Possessive)
                            NeedsBacktrack = true;
                        return CheckNode(q.Body, insideQuantifierOrAlt: true, atEndOfRoot: false);
                    }

                    // Disjoint-alt fast loop: (?:[^"\\]|\\.)*
                    if (!ContainsCalledGroup(q.Body, _calledGroups) && TryMatchDisjointAltLoop(q, out _, out _, out _, out _))
                    {
                        if (q.QuantifierType != QuantifierType.Possessive)
                            NeedsBacktrack = true;
                        return true;
                    }

                    // Optional ? (0..1)
                    if (q.Min == 0 && q.Max == 1)
                    {
                        if (q.QuantifierType == QuantifierType.Possessive && (ContainsCall(q.Body) || ContainsCalledGroup(q.Body, _calledGroups) || q.CaptureStart > 0))
                            return false;
                        HasUnconditionalCaptures = false;
                        NeedsBacktrack = true;
                        return CheckNode(q.Body, insideQuantifierOrAlt: true, atEndOfRoot: false);
                    }

                    // General complex loop: reject nullable body with captures or calls (needs EMPTY_CHECK_END_MEMST in Tier-0 VM)
                    bool bodyCanMatchEmpty = ComputeCallAwareMinLength(q.Body, _root, _captures) == 0;
                    if (bodyCanMatchEmpty && (q.CaptureStart > 0 || ContainsCall(q.Body)))
                        return false;

                    // Possessive complex loop truncates btSp -> must not contain captures or calls
                    if (q.QuantifierType == QuantifierType.Possessive && (q.CaptureStart > 0 || ContainsCall(q.Body) || ContainsCalledGroup(q.Body, _calledGroups)))
                        return false;

                    HasUnconditionalCaptures = false;
                    NeedsBacktrack = true;

                    // Small fixed repetition unroll check (never unroll a body containing a called group!)
                    if (q.Min == q.Max && q.Min <= 8 && !ContainsCalledGroup(q.Body, _calledGroups))
                    {
                        int bodyCost = EstimateCost(q.Body);
                        if (bodyCost * q.Min <= _budget)
                        {
                            _budget -= bodyCost * (q.Min - 1);
                            return CheckNode(q.Body, insideQuantifierOrAlt: true, atEndOfRoot: false);
                        }
                    }

                    return CheckNode(q.Body, insideQuantifierOrAlt: true, atEndOfRoot: false);

                case LookaroundNode la:
                    // Lookarounds with calls -> Tier-0 VM; captures inside positive lookahead are safe at root end!
                    if (ContainsCall(la.Body) || ContainsCalledGroup(la.Body, _calledGroups))
                        return false;
                    if (la.CaptureStart > 0 && !(atEndOfRoot && la.IsPositive && !la.IsLookbehind))
                        return false;

                    // Fast single-unit / literal / multi-literal lookaround (both ahead AND behind!)
                    if (la.CaptureStart == 0 && TryExtractSimpleLookaround(la, out _, out _, out _))
                        return true;

                    // General lookahead (ahead only; variable-length lookbehind -> Tier-0 VM)
                    if (la.IsLookbehind) return false;

                    if (la.CaptureStart > 0) HasUnconditionalCaptures = false;
                    NeedsBacktrack = true;
                    return CheckNode(la.Body, insideQuantifierOrAlt: true, atEndOfRoot: false);

                case BackReferenceNode br:
                    HasUnconditionalCaptures = false;
                    if (br.CaptureIndices.Length != 1 || br.IgnoreCase) return false;
                    return true;

                default:
                    return false;
            }
        }

        private static int EstimateCost(OnigNode node) => node switch
        {
            EmptyNode or AtomNode or CharClassNode or AssertionNode or KeepNode or BackReferenceNode or CallNode => 1,
            CaptureNode c => 1 + EstimateCost(c.Body),
            AtomicNode a => 1 + EstimateCost(a.Body),
            QuantifierNode q => 1 + EstimateCost(q.Body),
            SequenceNode s => s.Items.Sum(EstimateCost),
            AlternativeNode a => a.Branches.Sum(EstimateCost),
            LookaroundNode l => 1 + EstimateCost(l.Body),
            _ => 100,
        };
    }

    internal static bool IsSimpleLoopBody(OnigNode body) =>
        body switch
        {
            CharClassNode cc => !cc.IsEmpty && (!cc.HasAstral || cc.HasBmp),
            AtomNode a => !a.HasSurrogate && a.Text.Length == 1 && (!a.IgnoreCase || SimdScanners.CanUseAsciiIgnoreCase(a.Text)),
            _ => false,
        };

    internal static bool TryMatchDisjointAltLoop(
        QuantifierNode q,
        out CharClassNode? cc0,
        out CharClassNode? b1First,
        out CharClassNode? b1Second,
        out int capIndex)
    {
        cc0 = null; b1First = null; b1Second = null; capIndex = 0;
        if (q.Max != int.MaxValue || q.QuantifierType != QuantifierType.Possessive) return false;

        OnigNode body = q.Body;
        if (body is CaptureNode cap) { capIndex = cap.Index; body = cap.Body; }
        if (body is not AlternativeNode alt || alt.Branches.Length != 2) return false;

        CharClassNode? c0 = AsBmpStepClass(alt.Branches[0]);
        if (c0 is null) return false;

        if (alt.Branches[1] is not SequenceNode s1 || s1.Items.Length != 2) return false;
        CharClassNode? f1 = AsBmpStepClass(s1.Items[0]);
        CharClassNode? s2 = AsBmpStepClass(s1.Items[1]);
        if (f1 is null || s2 is null) return false;

        if (!CodePointRangeOps.AreDisjoint(c0.Ranges, f1.Ranges)) return false;

        cc0 = c0; b1First = f1; b1Second = s2;
        return true;
    }

    private static CharClassNode? AsBmpStepClass(OnigNode node)
    {
        if (node is CharClassNode cc && !cc.IsEmpty && (!cc.HasAstral || cc.HasBmp)) return cc;
        if (node is AtomNode a && a.Text.Length == 1 && !a.HasSurrogate && !a.IgnoreCase)
            return new CharClassNode([new CodePointRange(a.Text[0], a.Text[0])]);
        return null;
    }

    private enum SimpleLookKind : byte { None, Set, Literal, LiteralTable }

    private static bool TryExtractSimpleLookaround(
        LookaroundNode la,
        out SimpleLookKind kind,
        out object? payload,
        out int edgesMask)
    {
        kind = SimpleLookKind.None;
        payload = null;
        edgesMask = 0;

        OnigNode body = la.Body;
        if (body is CharClassNode cc && !cc.IsEmpty && (!cc.HasAstral || cc.HasBmp))
        {
            kind = SimpleLookKind.Set;
            payload = cc;
            return true;
        }
        if (body is AtomNode a && !a.IgnoreCase && !a.HasSurrogate && a.Text.Length > 0)
        {
            kind = SimpleLookKind.Literal;
            payload = a.Text;
            return true;
        }
        if (body is AlternativeNode alt && alt.Branches.Length >= 2)
        {
            // Check single-char set + line/buffer edge assertion (e.g. (?<=^|\s) or (?=$|\W))
            List<CodePointRange>? ranges = null;
            int edges = 0;
            bool okSet = true;
            bool anyNegated = false;
            for (int i = 0; i < alt.Branches.Length; i++)
            {
                var b = alt.Branches[i];
                if (b is AssertionNode asrt)
                {
                    if (la.IsLookbehind && asrt.AssertionKind == OnigAssertionKind.BufferStart) edges |= 1;
                    else if (la.IsLookbehind && asrt.AssertionKind == OnigAssertionKind.LineStart) edges |= 1 | 2;
                    else if (!la.IsLookbehind && asrt.AssertionKind == OnigAssertionKind.BufferEnd) edges |= 1;
                    else if (!la.IsLookbehind && asrt.AssertionKind == OnigAssertionKind.LineEnd) edges |= 1 | 2;
                    else { okSet = false; break; }
                }
                else if (b is CharClassNode bcc && !bcc.IsEmpty && (!bcc.HasAstral || bcc.HasBmp))
                {
                    ranges ??= new List<CodePointRange>();
                    ranges.AddRange(bcc.Ranges);
                    if (bcc.Negated) anyNegated = true;
                }
                else if (b is AtomNode ba && !ba.IgnoreCase && !ba.HasSurrogate && ba.Text.Length == 1)
                {
                    ranges ??= new List<CodePointRange>();
                    ranges.Add(new CodePointRange(ba.Text[0], ba.Text[0]));
                }
                else { okSet = false; break; }
            }
            if (okSet && ranges is not null)
            {
                var merged = CodePointRangeOps.Normalize(ranges);
                kind = SimpleLookKind.Set;
                payload = new CharClassNode(merged, negated: anyNegated);
                edgesMask = edges;
                return true;
            }

            // Check multi-literal table (e.g. (?!(?:if|else|for|while)))
            var entries = new List<(string Text, byte Anchors)>(alt.Branches.Length);
            bool okTable = true;
            for (int i = 0; i < alt.Branches.Length; i++)
            {
                if (!TryExtractLiteralTableEntry(alt.Branches[i], out string lit, out byte anc))
                {
                    okTable = false;
                    break;
                }
                entries.Add((lit, anc));
            }
            if (okTable && entries.Count >= 2)
            {
                kind = SimpleLookKind.LiteralTable;
                payload = new OnigLiteralTable(entries, la.IsLookbehind);
                return true;
            }
        }
        return false;
    }

    private static bool TryExtractLiteralTableEntry(OnigNode node, out string text, out byte anchors)
    {
        text = "";
        anchors = 0;
        if (node is EmptyNode) return true;
        if (node is AtomNode a && !a.IgnoreCase && !a.HasSurrogate)
        {
            text = a.Text;
            return true;
        }
        if (node is SequenceNode seq && seq.Items.Length is >= 2 and <= 3)
        {
            int idx = 0;
            if (seq.Items[idx] is AssertionNode sa && sa.AssertionKind == OnigAssertionKind.LineStart)
            {
                anchors |= OnigLiteralTable.LineStartBefore;
                idx++;
            }
            if (idx < seq.Items.Length && seq.Items[idx] is AtomNode mid && !mid.IgnoreCase && !mid.HasSurrogate)
            {
                text = mid.Text;
                idx++;
            }
            if (idx < seq.Items.Length && seq.Items[idx] is AssertionNode ea && ea.AssertionKind == OnigAssertionKind.LineEnd)
            {
                anchors |= OnigLiteralTable.LineEndAfter;
                idx++;
            }
            return idx == seq.Items.Length;
        }
        return false;
    }

    // ---- IL Emitter ----

    private sealed class Emitter
    {
        private const int ArgPText = 0;
        private const int ArgTextLen = 1;
        private const int ArgStartAt = 2;
        private const int ArgScanFrom = 3;
        private const int ArgAnchored = 4;
        private const int ArgPCaps = 5;
        private const int ArgRes = 6;
        private const int ArgBtBudget = 7;
        private const int ArgBtArr = 8; // ref int[]?
        private const int ArgDeadline = 9;

        private readonly ILGenerator _il;
        private readonly AnalyzedOnigPattern _analyzed;
        private readonly bool _needsBacktrack;
        private readonly bool _usesKeep;
        private readonly bool _usesCalls;
        private readonly int _captureCount;
        private readonly bool _allCapturesUnconditional;

        // Subexpression call (\g<name> / \g<0>) compilation state (empty when !_usesCalls)
        private readonly HashSet<int> _calledGroups;
        private readonly Dictionary<int, CaptureNode> _captureNodes = new();
        private readonly Dictionary<int, Label> _calleeEntryLabels = new();
        private readonly Dictionary<int, int[]> _callSaves = new();
        private readonly Dictionary<int, List<Label>> _returnLabelsByGroup = new();
        private readonly Dictionary<CallNode, (int RetId, Label AfterLabel)> _callSiteMap = new();
        private readonly Dictionary<QuantifierNode, (int IterSlot, int StartPosSlot)> _loopSlots = new();
        private readonly Dictionary<int, int> _btUndoCallRetIds = new();
        private readonly int _callSaveMax;
        private readonly int _frameStride;
        private readonly int _callFramesBase;
        private readonly int _loopBankBase;
        private readonly int _callLoopSlots;
        private readonly int _btBase;
        private int _btUndoOpenId = -1;
        private int _btUndoCallEntryId = -1;
        private int _btUndoLoopSlotId = -1;

        // Resources collected during emission
        private readonly List<SimdScanners.CompiledCharClass> _charClasses = new();
        private readonly Dictionary<SimdScanners.CompiledCharClass, int> _charClassMap = new();
        private readonly List<byte[]> _asciiTables = new();
        private readonly List<string> _literals = new();
        private readonly Dictionary<string, int> _literalMap = new(StringComparer.Ordinal);
        private readonly List<SimdScanners.AsciiIgnoreCaseLiteral> _asciiIcLiterals = new();
        private readonly List<SimdScanners.UnicodeIgnoreCaseLiteral> _unicodeIcLiterals = new();
        private readonly List<OnigLiteralTable> _literalTables = new();
        private readonly List<CompiledLiteralAlt> _literalAlts = new();
        private readonly List<StartBits> _startBits = new();

        // Core locals
        private readonly LocalBuilder _pos;
        private readonly LocalBuilder _startPos;
        private readonly LocalBuilder _maxStart;
        private readonly LocalBuilder _failAdvance;
        private readonly LocalBuilder _candChecks;
        private readonly LocalBuilder _tmpChar;
        private readonly LocalBuilder _tmpInt;
        private readonly LocalBuilder _tmpInt2;
        private readonly LocalBuilder? _keepPos;
        private readonly LocalBuilder? _callDepth;

        // Backtracking locals (ONLY allocated when _needsBacktrack == true!)
        private readonly LocalBuilder? _btLocal;    // int[]
        private readonly LocalBuilder? _btSp;       // int
        private readonly LocalBuilder? _btCount;    // int

        // Dispatch labels
        private readonly Label _lblBacktrack;
        private readonly Label _lblAttemptFailed;
        private readonly Label _lblMatched;
        private readonly Label _lblNoMatch;
        private readonly Label _lblTimedOut;
        private readonly Label _lblBtLimit;
        private readonly Label _lblFallbackVm;

        private readonly List<Label> _btTargets = new();
        private readonly List<Action> _btHandlers = new();

        public Emitter(
            ILGenerator il,
            AnalyzedOnigPattern analyzed,
            bool needsBacktrack,
            bool usesKeep,
            bool usesCalls,
            int captureCount,
            bool allCapturesUnconditional)
        {
            _il = il;
            _analyzed = analyzed;
            _needsBacktrack = needsBacktrack;
            _usesKeep = usesKeep;
            _usesCalls = usesCalls;
            _captureCount = captureCount;
            _allCapturesUnconditional = allCapturesUnconditional;
            _calledGroups = analyzed.Parsed.CalledGroups;

            _pos = il.DeclareLocal(typeof(int));
            _startPos = il.DeclareLocal(typeof(int));
            _maxStart = il.DeclareLocal(typeof(int));
            _failAdvance = il.DeclareLocal(typeof(int));
            _candChecks = il.DeclareLocal(typeof(int));
            _tmpChar = il.DeclareLocal(typeof(char));
            _tmpInt = il.DeclareLocal(typeof(int));
            _tmpInt2 = il.DeclareLocal(typeof(int));

            if (usesKeep) _keepPos = il.DeclareLocal(typeof(int));

            if (needsBacktrack)
            {
                _btLocal = il.DeclareLocal(typeof(int[]));
                _btSp = il.DeclareLocal(typeof(int));
                _btCount = il.DeclareLocal(typeof(int));
            }

            _lblBacktrack = il.DefineLabel();
            _lblAttemptFailed = il.DefineLabel();
            _lblMatched = il.DefineLabel();
            _lblNoMatch = il.DefineLabel();
            _lblTimedOut = il.DefineLabel();
            _lblBtLimit = il.DefineLabel();
            _lblFallbackVm = il.DefineLabel();

            if (usesCalls)
            {
                _callDepth = il.DeclareLocal(typeof(int));
                CollectAllCaptures(analyzed.OptimizedRoot, _captureNodes);
                int nextLoopSlot = 0;
                PrepareCallsPrePass(analyzed.OptimizedRoot, ref nextLoopSlot);

                int saveMax = 0;
                foreach (int g in _calledGroups)
                {
                    _calleeEntryLabels[g] = il.DefineLabel();
                    if (!_returnLabelsByGroup.ContainsKey(g))
                        _returnLabelsByGroup[g] = new List<Label>();

                    int[] saves = g == 0
                        ? CollectGroupIndices(analyzed.OptimizedRoot)
                        : (_captureNodes.TryGetValue(g, out var cn) ? CollectGroupIndices(cn) : []);
                    _callSaves[g] = saves;
                    if (saves.Length > saveMax) saveMax = saves.Length;
                }

                _callSaveMax = saveMax;
                _frameStride = 2 + saveMax;
                _callFramesBase = captureCount + 1;
                _callLoopSlots = nextLoopSlot;
                _loopBankBase = _callFramesBase + BytecodeProgram.MaxCallDepth * _frameStride;
                _btBase = _loopBankBase + BytecodeProgram.MaxCallDepth * _callLoopSlots;

                // Register shared undo handlers for openStarts, call entry, loopBank slots, and per-group call returns
                _btUndoOpenId = RegisterBtHandler(() =>
                {
                    // Pop oldOpen, pop g -> _btLocal[g] = oldOpen; Br _lblBacktrack
                    var oldOpen = _il.DeclareLocal(typeof(int));
                    var grp = _il.DeclareLocal(typeof(int));
                    EmitPopBtToLocal(oldOpen);
                    EmitPopBtToLocal(grp);
                    _il.Emit(OpCodes.Ldloc, _btLocal!);
                    _il.Emit(OpCodes.Ldloc, grp);
                    _il.Emit(OpCodes.Ldloc, oldOpen);
                    _il.Emit(OpCodes.Stelem_I4);
                    _il.Emit(OpCodes.Br, _lblBacktrack);
                });

                _btUndoCallEntryId = RegisterBtHandler(() =>
                {
                    _il.Emit(OpCodes.Ldloc, _callDepth!);
                    _il.Emit(OpCodes.Ldc_I4_1);
                    _il.Emit(OpCodes.Sub);
                    _il.Emit(OpCodes.Stloc, _callDepth!);
                    _il.Emit(OpCodes.Br, _lblBacktrack);
                });

                _btUndoLoopSlotId = RegisterBtHandler(() =>
                {
                    var oldVal = _il.DeclareLocal(typeof(int));
                    var slotIdx = _il.DeclareLocal(typeof(int));
                    EmitPopBtToLocal(oldVal);
                    EmitPopBtToLocal(slotIdx);
                    _il.Emit(OpCodes.Ldloc, _btLocal!);
                    _il.Emit(OpCodes.Ldloc, slotIdx);
                    _il.Emit(OpCodes.Ldloc, oldVal);
                    _il.Emit(OpCodes.Stelem_I4);
                    _il.Emit(OpCodes.Br, _lblBacktrack);
                });

                foreach (int g in _calledGroups)
                {
                    int groupId = g;
                    int[] saves = _callSaves[groupId];
                    _btUndoCallRetIds[groupId] = RegisterBtHandler(() =>
                    {
                        // Restore callFrames[_callDepth]: group = groupId, savedOpens, retId; restore openStarts = curOpens; _callDepth++!
                        var frameIdx = _il.DeclareLocal(typeof(int));
                        var tmpVal = _il.DeclareLocal(typeof(int));
                        EmitComputeCallFrameIndex(_callDepth!, frameIdx);

                        // callFrames[frameIdx + 0] = groupId
                        _il.Emit(OpCodes.Ldloc, _btLocal!);
                        _il.Emit(OpCodes.Ldloc, frameIdx);
                        _il.Emit(OpCodes.Ldc_I4, groupId);
                        _il.Emit(OpCodes.Stelem_I4);

                        for (int k = saves.Length - 1; k >= 0; k--)
                        {
                            // Pop curOpen -> _btLocal[saves[k]] = curOpen
                            EmitPopBtToLocal(tmpVal);
                            _il.Emit(OpCodes.Ldloc, _btLocal!);
                            _il.Emit(OpCodes.Ldc_I4, saves[k]);
                            _il.Emit(OpCodes.Ldloc, tmpVal);
                            _il.Emit(OpCodes.Stelem_I4);

                            // Pop savedOpen -> _btLocal[frameIdx + 2 + k] = savedOpen
                            EmitPopBtToLocal(tmpVal);
                            _il.Emit(OpCodes.Ldloc, _btLocal!);
                            _il.Emit(OpCodes.Ldloc, frameIdx);
                            _il.Emit(OpCodes.Ldc_I4, 2 + k);
                            _il.Emit(OpCodes.Add);
                            _il.Emit(OpCodes.Ldloc, tmpVal);
                            _il.Emit(OpCodes.Stelem_I4);
                        }

                        // Pop retId -> _btLocal[frameIdx + 1] = retId
                        EmitPopBtToLocal(tmpVal);
                        _il.Emit(OpCodes.Ldloc, _btLocal!);
                        _il.Emit(OpCodes.Ldloc, frameIdx);
                        _il.Emit(OpCodes.Ldc_I4_1);
                        _il.Emit(OpCodes.Add);
                        _il.Emit(OpCodes.Ldloc, tmpVal);
                        _il.Emit(OpCodes.Stelem_I4);

                        // _callDepth++
                        _il.Emit(OpCodes.Ldloc, _callDepth!);
                        _il.Emit(OpCodes.Ldc_I4_1);
                        _il.Emit(OpCodes.Add);
                        _il.Emit(OpCodes.Stloc, _callDepth!);
                        _il.Emit(OpCodes.Br, _lblBacktrack);
                    });
                }
            }
        }

        private void PrepareCallsPrePass(OnigNode node, ref int nextLoopSlot)
        {
            switch (node)
            {
                case CaptureNode cap:
                    _captureNodes[cap.Index] = cap;
                    PrepareCallsPrePass(cap.Body, ref nextLoopSlot);
                    break;
                case CallNode call:
                    if (!_returnLabelsByGroup.TryGetValue(call.TargetGroup, out var list))
                    {
                        list = new List<Label>();
                        _returnLabelsByGroup[call.TargetGroup] = list;
                    }
                    int retId = list.Count;
                    var afterLbl = _il.DefineLabel();
                    list.Add(afterLbl);
                    _callSiteMap[call] = (retId, afterLbl);
                    break;
                case SequenceNode seq:
                    for (int i = 0; i < seq.Items.Length; i++)
                        PrepareCallsPrePass(seq.Items[i], ref nextLoopSlot);
                    break;
                case AlternativeNode alt:
                    for (int i = 0; i < alt.Branches.Length; i++)
                        PrepareCallsPrePass(alt.Branches[i], ref nextLoopSlot);
                    break;
                case AtomicNode at:
                    PrepareCallsPrePass(at.Body, ref nextLoopSlot);
                    break;
                case LookaroundNode la:
                    PrepareCallsPrePass(la.Body, ref nextLoopSlot);
                    break;
                case QuantifierNode q:
                    if (q.Max != 0 && !(q.Min == 1 && q.Max == 1)
                        && !IsSimpleLoopBody(q.Body)
                        && !(!ContainsCalledGroup(q.Body, _calledGroups) && TryMatchDisjointAltLoop(q, out _, out _, out _, out _))
                        && !(q.Min == 0 && q.Max == 1))
                    {
                        bool canEmpty = ComputeCallAwareMinLength(q.Body, _analyzed.OptimizedRoot, _captureNodes) == 0;
                        bool needsIter = q.Min > 0 || q.Max != int.MaxValue || q.QuantifierType == QuantifierType.NonGreedy;
                        bool needsStart = canEmpty;
                        int iterSlot = needsIter ? nextLoopSlot++ : -1;
                        int startSlot = needsStart ? nextLoopSlot++ : -1;
                        _loopSlots[q] = (iterSlot, startSlot);
                    }
                    PrepareCallsPrePass(q.Body, ref nextLoopSlot);
                    break;
            }
        }

        private static int[] CollectGroupIndices(OnigNode root)
        {
            var set = new HashSet<int>();
            Walk(root, set);
            var arr = set.ToArray();
            Array.Sort(arr);
            return arr;

            static void Walk(OnigNode n, HashSet<int> acc)
            {
                if (n is CaptureNode c) { acc.Add(c.Index); Walk(c.Body, acc); }
                else if (n is SequenceNode s) { for (int i = 0; i < s.Items.Length; i++) Walk(s.Items[i], acc); }
                else if (n is AlternativeNode a) { for (int i = 0; i < a.Branches.Length; i++) Walk(a.Branches[i], acc); }
                else if (n is QuantifierNode q) Walk(q.Body, acc);
                else if (n is AtomicNode at) Walk(at.Body, acc);
                else if (n is LookaroundNode la) Walk(la.Body, acc);
            }
        }

        private void EmitComputeCallFrameIndex(LocalBuilder depthLoc, LocalBuilder destLoc)
        {
            _il.Emit(OpCodes.Ldc_I4, _callFramesBase);
            _il.Emit(OpCodes.Ldloc, depthLoc);
            if (_frameStride != 1)
            {
                _il.Emit(OpCodes.Ldc_I4, _frameStride);
                _il.Emit(OpCodes.Mul);
            }
            _il.Emit(OpCodes.Add);
            _il.Emit(OpCodes.Stloc, destLoc);
        }

        private void EmitComputeLoopBankIndex(int slot, LocalBuilder destLoc)
        {
            _il.Emit(OpCodes.Ldc_I4, _loopBankBase + slot);
            if (_callLoopSlots > 0)
            {
                _il.Emit(OpCodes.Ldloc, _callDepth!);
                if (_callLoopSlots != 1)
                {
                    _il.Emit(OpCodes.Ldc_I4, _callLoopSlots);
                    _il.Emit(OpCodes.Mul);
                }
                _il.Emit(OpCodes.Add);
            }
            _il.Emit(OpCodes.Stloc, destLoc);
        }

        private int AddCharClass(SimdScanners.CompiledCharClass cc)
        {
            if (_charClassMap.TryGetValue(cc, out int idx)) return idx;
            idx = _charClasses.Count;
            _charClasses.Add(cc);
            _charClassMap[cc] = idx;
            return idx;
        }

        private int AddAsciiTable(CharClassNode cc)
        {
            var table = new byte[128];
            ulong lo = cc.AsciiBitmapLo;
            ulong hi = cc.AsciiBitmapHi;
            for (int c = 0; c < 64; c++) table[c] = (byte)((lo >> c) & 1UL);
            for (int c = 0; c < 64; c++) table[c + 64] = (byte)((hi >> c) & 1UL);
            int idx = _asciiTables.Count;
            _asciiTables.Add(table);
            return idx;
        }

        private int AddAsciiTableBytes(byte[] table)
        {
            int idx = _asciiTables.Count;
            _asciiTables.Add(table);
            return idx;
        }

        private static bool HasLeadingWordBoundaryOnAsciiWordStart(AnalyzedOnigPattern analyzed)
        {
            var sb = analyzed.StartBits;
            if (sb.Empty || sb.End) return false;
            const ulong WordLo = 0x03FF_0000_0000_0000UL; // '0'..'9'
            const ulong WordHi = 0x07FF_FFFE_87FF_FFFEUL; // 'A'..'Z', '_', 'a'..'z'
            if ((sb.Low & ~WordLo) != 0 || (sb.High & ~WordHi) != 0) return false;

            OnigNode cur = analyzed.OptimizedRoot;
            while (cur is CaptureNode or AtomicNode)
                cur = cur is CaptureNode c ? c.Body : ((AtomicNode)cur).Body;
            if (cur is SequenceNode seq && seq.Items.Length > 0 && seq.Items[0] is AssertionNode asrt)
                return asrt.AssertionKind is OnigAssertionKind.WordBoundary or OnigAssertionKind.AsciiWordBoundary;
            return false;
        }

        private int AddLiteral(string lit)
        {
            if (_literalMap.TryGetValue(lit, out int idx)) return idx;
            idx = _literals.Count;
            _literals.Add(lit);
            _literalMap[lit] = idx;
            return idx;
        }

        private int AddAsciiIcLiteral(string lit)
        {
            int idx = _asciiIcLiterals.Count;
            _asciiIcLiterals.Add(new SimdScanners.AsciiIgnoreCaseLiteral(lit));
            return idx;
        }

        private int AddUnicodeIcLiteral(string lit)
        {
            int idx = _unicodeIcLiterals.Count;
            _unicodeIcLiterals.Add(new SimdScanners.UnicodeIgnoreCaseLiteral(lit));
            return idx;
        }

        private int AddLiteralTable(OnigLiteralTable tbl)
        {
            int idx = _literalTables.Count;
            _literalTables.Add(tbl);
            return idx;
        }

        private int AddLiteralAlt(CompiledLiteralAlt alt)
        {
            int idx = _literalAlts.Count;
            _literalAlts.Add(alt);
            return idx;
        }

        private int AddStartBits(StartBits sb)
        {
            int idx = _startBits.Count;
            _startBits.Add(sb);
            return idx;
        }

        private int RegisterBtHandler(Action emitHandler)
        {
            int id = _btTargets.Count;
            var lbl = _il.DefineLabel();
            _btTargets.Add(lbl);
            _btHandlers.Add(emitHandler);
            return id;
        }

        public CompiledResources BuildResources() => new()
        {
            Prefilter = _analyzed.Prefilter,
            CharClasses = _charClasses.ToArray(),
            AsciiTables = _asciiTables.ToArray(),
            Literals = _literals.ToArray(),
            AsciiIcLiterals = _asciiIcLiterals.ToArray(),
            UnicodeIcLiterals = _unicodeIcLiterals.ToArray(),
            LiteralTables = _literalTables.ToArray(),
            LiteralAlts = _literalAlts.ToArray(),
            StartBitsArr = _startBits.ToArray(),
            MinLength = _analyzed.MinLength,
            CaptureCount = _captureCount,
            NeedsBacktrack = _needsBacktrack,
            UsesKeep = _usesKeep,
            HasRequired = _analyzed.Prefilter.HasRequired,
        };

        // ---- Entry / Outer Search Loop / Epilogue ----

        public bool EmitFullMethod()
        {
            int minLen = _analyzed.MinLength;
            var prefilter = _analyzed.Prefilter;

            // Compute maxStart = textLen - minLen
            _il.Emit(OpCodes.Ldarg_1); // textLen
            if (minLen > 0)
            {
                _il.Emit(OpCodes.Ldc_I4, minLen);
                _il.Emit(OpCodes.Sub);
            }
            _il.Emit(OpCodes.Stloc, _maxStart);

            // If scanFrom > maxStart -> NoMatch
            _il.Emit(OpCodes.Ldarg_3); // scanFrom
            _il.Emit(OpCodes.Ldloc, _maxStart);
            _il.Emit(OpCodes.Bgt, _lblNoMatch);

            // Zero-call fast entry for \G (SearchStart) and \A (BufferStart)!
            bool isInlineAnchorPrefilter = false;
            if (prefilter.Kind == PrefilterKind.SearchStart)
            {
                isInlineAnchorPrefilter = true;
                _il.Emit(OpCodes.Ldarg_3); // scanFrom
                _il.Emit(OpCodes.Ldarg_2); // startAt
                _il.Emit(OpCodes.Bne_Un, _lblNoMatch);
                _il.Emit(OpCodes.Ldarg_3);
                _il.Emit(OpCodes.Stloc, _maxStart);
            }
            else if (prefilter.Kind == PrefilterKind.BufferStart)
            {
                isInlineAnchorPrefilter = true;
                _il.Emit(OpCodes.Ldarg_3); // scanFrom
                _il.Emit(OpCodes.Brtrue, _lblNoMatch);
                _il.Emit(OpCodes.Ldc_I4_0);
                _il.Emit(OpCodes.Stloc, _maxStart);
            }

            // If anchoredAtScanFrom -> maxStart = scanFrom
            if (!isInlineAnchorPrefilter)
            {
                var lblNotAnchoredMax = _il.DefineLabel();
                _il.Emit(OpCodes.Ldarg_S, (byte)ArgAnchored);
                _il.Emit(OpCodes.Brfalse_S, lblNotAnchoredMax);
                _il.Emit(OpCodes.Ldarg_3);
                _il.Emit(OpCodes.Stloc, _maxStart);
                _il.MarkLabel(lblNotAnchoredMax);
            }

            // If RequiredLiteral/RequiredUnits and !anchoredAtScanFrom: tighten maxStart via FindLastRequired!
            // Skip redundant reverse scan when the forward prefilter already scans for the exact same literal/class!
            bool skipFindLastRequired = prefilter.Kind is PrefilterKind.LeadingLiteral or PrefilterKind.InnerLiteralWithPrefixClass
                && ((prefilter.RequiredLiteral is not null && prefilter.Literal == prefilter.RequiredLiteral && prefilter.IgnoreCaseLiteral is null)
                    || (prefilter.InnerClass is not null && prefilter.RequiredLiteral is null));
            if (prefilter.HasRequired && !skipFindLastRequired && !isInlineAnchorPrefilter)
            {
                var lblSkipReq = _il.DefineLabel();
                _il.Emit(OpCodes.Ldarg_S, (byte)ArgAnchored);
                _il.Emit(OpCodes.Brtrue_S, lblSkipReq);

                _il.Emit(OpCodes.Ldarg_S, (byte)ArgRes);
                _il.Emit(OpCodes.Ldfld, s_resPrefilter);
                _il.Emit(OpCodes.Ldarg_0);
                _il.Emit(OpCodes.Ldarg_1);
                _il.Emit(OpCodes.Call, s_findLastRequired);
                _il.Emit(OpCodes.Stloc, _tmpInt);

                // if (req < scanFrom) return NoMatch;
                _il.Emit(OpCodes.Ldloc, _tmpInt);
                _il.Emit(OpCodes.Ldarg_3);
                _il.Emit(OpCodes.Blt, _lblNoMatch);

                // if (req < maxStart) maxStart = req;
                _il.Emit(OpCodes.Ldloc, _tmpInt);
                _il.Emit(OpCodes.Ldloc, _maxStart);
                _il.Emit(OpCodes.Bge_S, lblSkipReq);
                _il.Emit(OpCodes.Ldloc, _tmpInt);
                _il.Emit(OpCodes.Stloc, _maxStart);

                _il.MarkLabel(lblSkipReq);
            }

            // Load btLocal from ref btArr if backtracking needed
            if (_needsBacktrack)
            {
                int minBtLen = _btBase + 128;
                _il.Emit(OpCodes.Ldarg_S, (byte)ArgBtArr);
                _il.Emit(OpCodes.Ldind_Ref);
                _il.Emit(OpCodes.Stloc, _btLocal!);

                // Grow immediately if null or smaller than _btBase + 128
                var lblGrowBt = _il.DefineLabel();
                var lblBtReady = _il.DefineLabel();
                _il.Emit(OpCodes.Ldloc, _btLocal!);
                _il.Emit(OpCodes.Brfalse_S, lblGrowBt);
                if (_btBase > 0)
                {
                    _il.Emit(OpCodes.Ldloc, _btLocal!);
                    _il.Emit(OpCodes.Ldlen);
                    _il.Emit(OpCodes.Conv_I4);
                    _il.Emit(OpCodes.Ldc_I4, minBtLen);
                    _il.Emit(OpCodes.Bge_S, lblBtReady);
                }
                else
                {
                    _il.Emit(OpCodes.Br_S, lblBtReady);
                }

                _il.MarkLabel(lblGrowBt);
                _il.Emit(OpCodes.Ldarg_S, (byte)ArgBtArr);
                _il.Emit(OpCodes.Ldc_I4, minBtLen);
                _il.Emit(OpCodes.Call, s_growBtStack);
                _il.Emit(OpCodes.Stloc, _btLocal!);
                _il.MarkLabel(lblBtReady);

                _il.Emit(OpCodes.Ldc_I4_0);
                _il.Emit(OpCodes.Stloc, _btCount!);
            }

            // Determine if we can emit an inline zero-call 128-byte ASCII scan loop for LeadingCharClass
            bool hasWordBoundarySkip = HasLeadingWordBoundaryOnAsciiWordStart(_analyzed);
            int leadPop = Polyfill.PopCount(prefilter.StartBits.Low) + Polyfill.PopCount(prefilter.StartBits.High);
            bool useInlineLeadClass = !isInlineAnchorPrefilter
                && prefilter.Kind == PrefilterKind.LeadingCharClass
                && prefilter.CharClass is { } leadCc
                && !prefilter.StartBits.End
                && (hasWordBoundarySkip || leadPop >= 4);

            LocalBuilder? leadTblLoc = null;
            LocalBuilder? wordTblLoc = null;
            LocalBuilder? scanEndLoc = null;
            if (useInlineLeadClass)
            {
                int leadTblIdx = AddAsciiTableBytes(prefilter.CharClass!.AsciiTable);
                leadTblLoc = _il.DeclareLocal(typeof(byte[]));
                _il.Emit(OpCodes.Ldarg_S, (byte)ArgRes);
                _il.Emit(OpCodes.Ldfld, s_resAsciiTables);
                _il.Emit(OpCodes.Ldc_I4, leadTblIdx);
                _il.Emit(OpCodes.Ldelem_Ref);
                _il.Emit(OpCodes.Stloc, leadTblLoc);

                if (hasWordBoundarySkip)
                {
                    wordTblLoc = _il.DeclareLocal(typeof(byte[]));
                    _il.Emit(OpCodes.Ldsfld, s_asciiWordTable);
                    _il.Emit(OpCodes.Stloc, wordTblLoc);
                }

                // scanEnd = Math.Min(maxStart, textLen - 1)
                scanEndLoc = _il.DeclareLocal(typeof(int));
                _il.Emit(OpCodes.Ldloc, _maxStart);
                _il.Emit(OpCodes.Stloc, scanEndLoc);
                var lblScanEndOk = _il.DefineLabel();
                _il.Emit(OpCodes.Ldloc, scanEndLoc);
                _il.Emit(OpCodes.Ldarg_1);
                _il.Emit(OpCodes.Blt_S, lblScanEndOk);
                _il.Emit(OpCodes.Ldarg_1);
                _il.Emit(OpCodes.Ldc_I4_1);
                _il.Emit(OpCodes.Sub);
                _il.Emit(OpCodes.Stloc, scanEndLoc);
                _il.MarkLabel(lblScanEndOk);
            }

            // Initialize startPos = scanFrom, candChecks = 0
            _il.Emit(OpCodes.Ldarg_3);
            _il.Emit(OpCodes.Stloc, _startPos);
            _il.Emit(OpCodes.Ldc_I4_0);
            _il.Emit(OpCodes.Stloc, _candChecks);

            // ---- Outer Candidate Search Loop ----
            var lblLoopTop = _il.DefineLabel();
            var lblTryAtStartPos = _il.DefineLabel();
            _il.MarkLabel(lblLoopTop);

            // if (startPos > maxStart) return NoMatch;
            _il.Emit(OpCodes.Ldloc, _startPos);
            _il.Emit(OpCodes.Ldloc, _maxStart);
            _il.Emit(OpCodes.Bgt, _lblNoMatch);

            // Periodic deadline check every 256 candidates
            var lblNoDeadline = _il.DefineLabel();
            _il.Emit(OpCodes.Ldarg_S, (byte)ArgDeadline);
            _il.Emit(OpCodes.Ldc_I4_0);
            _il.Emit(OpCodes.Conv_I8);
            _il.Emit(OpCodes.Beq_S, lblNoDeadline);
            _il.Emit(OpCodes.Ldloc, _candChecks);
            _il.Emit(OpCodes.Dup);
            _il.Emit(OpCodes.Ldc_I4_1);
            _il.Emit(OpCodes.Add);
            _il.Emit(OpCodes.Stloc, _candChecks);
            _il.Emit(OpCodes.Ldc_I4, 255);
            _il.Emit(OpCodes.And);
            _il.Emit(OpCodes.Brtrue_S, lblNoDeadline);
            _il.Emit(OpCodes.Call, s_getTimestamp);
            _il.Emit(OpCodes.Ldarg_S, (byte)ArgDeadline);
            _il.Emit(OpCodes.Bge, _lblTimedOut);
            _il.MarkLabel(lblNoDeadline);

            // Prefilter lookup (skip when anchoredAtScanFrom == true or inline anchor prefilter!)
            if (isInlineAnchorPrefilter)
            {
                _il.Emit(OpCodes.Ldloc, _maxStart);
                _il.Emit(OpCodes.Ldc_I4_1);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Stloc, _failAdvance);
            }
            else if (useInlineLeadClass)
            {
                var lblRunPrefilter = _il.DefineLabel();
                _il.Emit(OpCodes.Ldarg_S, (byte)ArgAnchored);
                _il.Emit(OpCodes.Brfalse_S, lblRunPrefilter);

                _il.Emit(OpCodes.Ldloc, _maxStart);
                _il.Emit(OpCodes.Ldc_I4_1);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Stloc, _failAdvance);
                _il.Emit(OpCodes.Br, lblTryAtStartPos);

                _il.MarkLabel(lblRunPrefilter);
                var lblScanTop = _il.DefineLabel();
                var lblScanNext = _il.DefineLabel();
                var lblFoundCand = _il.DefineLabel();
                var lblNonAsciiCand = _il.DefineLabel();
                bool leadAsciiOnly = prefilter.CharClass!.IsAsciiOnly;

                _il.MarkLabel(lblScanTop);
                _il.Emit(OpCodes.Ldloc, _startPos);
                _il.Emit(OpCodes.Ldloc, scanEndLoc!);
                _il.Emit(OpCodes.Bgt, _lblNoMatch);

                // ch = pText[startPos]
                _il.Emit(OpCodes.Ldarg_0);
                _il.Emit(OpCodes.Ldloc, _startPos);
                _il.Emit(OpCodes.Conv_I);
                _il.Emit(OpCodes.Ldc_I4_1);
                _il.Emit(OpCodes.Shl);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Ldind_U2);
                _il.Emit(OpCodes.Stloc, _tmpChar);

                _il.Emit(OpCodes.Ldloc, _tmpChar);
                _il.Emit(OpCodes.Ldc_I4, 128);
                _il.Emit(OpCodes.Bge_Un, leadAsciiOnly ? lblScanNext : lblNonAsciiCand);

                // if (leadTbl[ch] == 0) goto lblScanNext;
                _il.Emit(OpCodes.Ldloc, leadTblLoc!);
                _il.Emit(OpCodes.Ldloc, _tmpChar);
                _il.Emit(OpCodes.Ldelem_U1);
                _il.Emit(OpCodes.Brfalse_S, lblScanNext);

                if (hasWordBoundarySkip)
                {
                    // If startPos > 0 && pText[startPos - 1] < 128 && wordTbl[prev] != 0 -> skip!
                    var lblWbOk = _il.DefineLabel();
                    _il.Emit(OpCodes.Ldloc, _startPos);
                    _il.Emit(OpCodes.Brfalse_S, lblWbOk);

                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldloc, _startPos);
                    _il.Emit(OpCodes.Ldc_I4_1);
                    _il.Emit(OpCodes.Sub);
                    _il.Emit(OpCodes.Conv_I);
                    _il.Emit(OpCodes.Ldc_I4_1);
                    _il.Emit(OpCodes.Shl);
                    _il.Emit(OpCodes.Add);
                    _il.Emit(OpCodes.Ldind_U2);
                    _il.Emit(OpCodes.Stloc, _tmpChar);

                    _il.Emit(OpCodes.Ldloc, _tmpChar);
                    _il.Emit(OpCodes.Ldc_I4, 128);
                    _il.Emit(OpCodes.Bge_Un_S, lblWbOk);

                    _il.Emit(OpCodes.Ldloc, wordTblLoc!);
                    _il.Emit(OpCodes.Ldloc, _tmpChar);
                    _il.Emit(OpCodes.Ldelem_U1);
                    _il.Emit(OpCodes.Brtrue_S, lblScanNext);

                    _il.MarkLabel(lblWbOk);
                }

                // Candidate found!
                _il.Emit(OpCodes.Ldloc, _startPos);
                _il.Emit(OpCodes.Ldc_I4_1);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Stloc, _failAdvance);
                _il.Emit(OpCodes.Br, lblFoundCand);

                _il.MarkLabel(lblScanNext);
                _il.Emit(OpCodes.Ldloc, _startPos);
                _il.Emit(OpCodes.Ldc_I4_1);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Stloc, _startPos);
                _il.Emit(OpCodes.Br, lblScanTop);

                if (!leadAsciiOnly)
                {
                    _il.MarkLabel(lblNonAsciiCand);
                    _il.Emit(OpCodes.Ldarg_S, (byte)ArgRes);
                    _il.Emit(OpCodes.Ldfld, s_resPrefilter);
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldloc, _startPos);
                    _il.Emit(OpCodes.Ldloc, _maxStart);
                    _il.Emit(OpCodes.Ldarg_2); // startAt
                    _il.Emit(OpCodes.Ldloca, _failAdvance);
                    _il.Emit(OpCodes.Call, s_findNextCandidate);
                    _il.Emit(OpCodes.Stloc, _startPos);
                    _il.Emit(OpCodes.Ldloc, _startPos);
                    _il.Emit(OpCodes.Ldc_I4_0);
                    _il.Emit(OpCodes.Blt, _lblNoMatch);
                }

                _il.MarkLabel(lblFoundCand);
            }
            else if (prefilter.Kind != PrefilterKind.None)
            {
                var lblRunPrefilter = _il.DefineLabel();
                _il.Emit(OpCodes.Ldarg_S, (byte)ArgAnchored);
                _il.Emit(OpCodes.Brfalse_S, lblRunPrefilter);

                // Anchored: failAdvance = maxStart + 1
                _il.Emit(OpCodes.Ldloc, _maxStart);
                _il.Emit(OpCodes.Ldc_I4_1);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Stloc, _failAdvance);
                _il.Emit(OpCodes.Br_S, lblTryAtStartPos);

                _il.MarkLabel(lblRunPrefilter);
                _il.Emit(OpCodes.Ldarg_S, (byte)ArgRes);
                _il.Emit(OpCodes.Ldfld, s_resPrefilter);
                _il.Emit(OpCodes.Ldarg_0);
                _il.Emit(OpCodes.Ldarg_1);
                _il.Emit(OpCodes.Ldloc, _startPos);
                _il.Emit(OpCodes.Ldloc, _maxStart);
                _il.Emit(OpCodes.Ldarg_2); // startAt
                _il.Emit(OpCodes.Ldloca, _failAdvance);
                _il.Emit(OpCodes.Call, s_findNextCandidate);
                _il.Emit(OpCodes.Stloc, _startPos);

                _il.Emit(OpCodes.Ldloc, _startPos);
                _il.Emit(OpCodes.Ldc_I4_0);
                _il.Emit(OpCodes.Blt, _lblNoMatch);
            }
            else
            {
                _il.Emit(OpCodes.Ldloc, _startPos);
                _il.Emit(OpCodes.Ldc_I4_1);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Stloc, _failAdvance);
            }

            // Skip mid-surrogate-pair start positions when !anchoredAtScanFrom and startPos > startAt && startPos < textLen!
            // Fast check: if (startPos > startAt && startPos < textLen && char.IsLowSurrogate(pText[startPos]) && char.IsHighSurrogate(pText[startPos - 1]))
            var lblNotMidSurr = _il.DefineLabel();
            _il.Emit(OpCodes.Ldarg_S, (byte)ArgAnchored);
            _il.Emit(OpCodes.Brtrue_S, lblNotMidSurr);
            _il.Emit(OpCodes.Ldloc, _startPos);
            _il.Emit(OpCodes.Ldarg_2); // startAt
            _il.Emit(OpCodes.Ble_S, lblNotMidSurr);
            _il.Emit(OpCodes.Ldloc, _startPos);
            _il.Emit(OpCodes.Ldarg_1); // textLen
            _il.Emit(OpCodes.Bge_S, lblNotMidSurr);

            // Check pText[startPos] is low surrogate (0xDC00..0xDFFF)
            _il.Emit(OpCodes.Ldarg_0);
            _il.Emit(OpCodes.Ldloc, _startPos);
            _il.Emit(OpCodes.Conv_I);
            _il.Emit(OpCodes.Ldc_I4_1);
            _il.Emit(OpCodes.Shl);
            _il.Emit(OpCodes.Add);
            _il.Emit(OpCodes.Ldind_U2);
            _il.Emit(OpCodes.Ldc_I4, 0xDC00);
            _il.Emit(OpCodes.Sub);
            _il.Emit(OpCodes.Ldc_I4, 0x3FF);
            _il.Emit(OpCodes.Bgt_Un_S, lblNotMidSurr);

            // Check pText[startPos - 1] is high surrogate (0xD800..0xDBFF)
            _il.Emit(OpCodes.Ldarg_0);
            _il.Emit(OpCodes.Ldloc, _startPos);
            _il.Emit(OpCodes.Ldc_I4_1);
            _il.Emit(OpCodes.Sub);
            _il.Emit(OpCodes.Conv_I);
            _il.Emit(OpCodes.Ldc_I4_1);
            _il.Emit(OpCodes.Shl);
            _il.Emit(OpCodes.Add);
            _il.Emit(OpCodes.Ldind_U2);
            _il.Emit(OpCodes.Ldc_I4, 0xD800);
            _il.Emit(OpCodes.Sub);
            _il.Emit(OpCodes.Ldc_I4, 0x3FF);
            _il.Emit(OpCodes.Bgt_Un_S, lblNotMidSurr);

            _il.Emit(OpCodes.Ldloc, _startPos);
            _il.Emit(OpCodes.Ldc_I4_1);
            _il.Emit(OpCodes.Add);
            _il.Emit(OpCodes.Stloc, _startPos);
            _il.Emit(OpCodes.Br, lblLoopTop);

            _il.MarkLabel(lblNotMidSurr);
            _il.MarkLabel(lblTryAtStartPos);

            // Initialize per-attempt state: pos = startPos, keepPos = startPos, btSp = _btBase, callDepth = 0
            _il.Emit(OpCodes.Ldloc, _startPos);
            _il.Emit(OpCodes.Stloc, _pos);
            if (_usesKeep)
            {
                _il.Emit(OpCodes.Ldloc, _startPos);
                _il.Emit(OpCodes.Stloc, _keepPos!);
            }
            if (_needsBacktrack)
            {
                _il.Emit(OpCodes.Ldc_I4, _btBase);
                _il.Emit(OpCodes.Stloc, _btSp!);
            }
            if (_usesCalls)
            {
                _il.Emit(OpCodes.Ldc_I4_0);
                _il.Emit(OpCodes.Stloc, _callDepth!);
            }

            // Reset optional captures to -1 at start of each attempt
            if (_captureCount > 0 && !_allCapturesUnconditional)
            {
                var lblSkipCapClear = _il.DefineLabel();
                _il.Emit(OpCodes.Ldarg_S, (byte)ArgPCaps);
                _il.Emit(OpCodes.Ldc_I4_0);
                _il.Emit(OpCodes.Conv_U);
                _il.Emit(OpCodes.Beq, lblSkipCapClear);

                for (int g = 1; g <= _captureCount; g++)
                {
                    EmitStoreCapConst(g * 2, -1);
                    EmitStoreCapConst(g * 2 + 1, -1);
                }
                _il.MarkLabel(lblSkipCapClear);
            }

            // ---- Emit Root Pattern Body ----
            if (_usesCalls && _calledGroups.Contains(0))
                _il.MarkLabel(_calleeEntryLabels[0]);

            if (!EmitNode(_analyzed.OptimizedRoot, insideBacktrackable: false, follow: StartBits.Any))
                return false;

            if (_usesCalls && _calledGroups.Contains(0))
                EmitRetIfCalled(0);

            // Match succeeded!
            _il.MarkLabel(_lblMatched);
            var lblSkipCap0 = _il.DefineLabel();
            _il.Emit(OpCodes.Ldarg_S, (byte)ArgPCaps);
            _il.Emit(OpCodes.Ldc_I4_0);
            _il.Emit(OpCodes.Conv_U);
            _il.Emit(OpCodes.Beq, lblSkipCap0);
            if (_usesKeep)
            {
                // Oniguruma: if \K was set past match end (e.g. inside positive lookahead a(?=b\K)), start = Math.Min(keepPos, pos)
                var lblKeepOk = _il.DefineLabel();
                _il.Emit(OpCodes.Ldloc, _keepPos!);
                _il.Emit(OpCodes.Ldloc, _pos);
                _il.Emit(OpCodes.Ble_S, lblKeepOk);
                _il.Emit(OpCodes.Ldloc, _pos);
                _il.Emit(OpCodes.Stloc, _keepPos!);
                _il.MarkLabel(lblKeepOk);
                EmitStoreCapLocal(0, _keepPos!);
            }
            else
            {
                EmitStoreCapLocal(0, _startPos);
            }
            EmitStoreCapLocal(1, _pos);
            _il.MarkLabel(lblSkipCap0);
            _il.Emit(OpCodes.Ldc_I4, IlStatus.Matched);
            _il.Emit(OpCodes.Ret);

            // ---- Backtrack Dispatcher ----
            _il.MarkLabel(_lblBacktrack);
            if (_needsBacktrack && _btTargets.Count > 0)
            {
                // If btSp <= _btBase -> AttemptFailed
                _il.Emit(OpCodes.Ldloc, _btSp!);
                _il.Emit(OpCodes.Ldc_I4, _btBase);
                _il.Emit(OpCodes.Ble, _lblAttemptFailed);

                // Increment btCount & check budget + periodic timeout
                _il.Emit(OpCodes.Ldloc, _btCount!);
                _il.Emit(OpCodes.Ldc_I4_1);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Dup);
                _il.Emit(OpCodes.Stloc, _btCount!);

                var lblBudgetOk = _il.DefineLabel();
                _il.Emit(OpCodes.Ldarg_S, (byte)ArgBtBudget);
                _il.Emit(OpCodes.Dup);
                _il.Emit(OpCodes.Ldc_I4_0);
                _il.Emit(OpCodes.Ble_S, lblBudgetOk); // btBudget <= 0 means unlimited
                _il.Emit(OpCodes.Bgt, _lblBtLimit);   // btCount > btBudget -> BacktrackLimitExceeded!
                var lblAfterBudget = _il.DefineLabel();
                _il.Emit(OpCodes.Br_S, lblAfterBudget);
                _il.MarkLabel(lblBudgetOk);
                _il.Emit(OpCodes.Pop);
                _il.Emit(OpCodes.Pop);
                _il.MarkLabel(lblAfterBudget);

                // Timeout check every 1024 backtracks
                var lblBtNoTimeout = _il.DefineLabel();
                _il.Emit(OpCodes.Ldarg_S, (byte)ArgDeadline);
                _il.Emit(OpCodes.Ldc_I4_0);
                _il.Emit(OpCodes.Conv_I8);
                _il.Emit(OpCodes.Beq_S, lblBtNoTimeout);
                _il.Emit(OpCodes.Ldloc, _btCount!);
                _il.Emit(OpCodes.Ldc_I4, 1023);
                _il.Emit(OpCodes.And);
                _il.Emit(OpCodes.Brtrue_S, lblBtNoTimeout);
                _il.Emit(OpCodes.Call, s_getTimestamp);
                _il.Emit(OpCodes.Ldarg_S, (byte)ArgDeadline);
                _il.Emit(OpCodes.Bge, _lblTimedOut);
                _il.MarkLabel(lblBtNoTimeout);

                // Pop btId: btSp--; switch (btLocal[btSp])
                EmitPopBtToStack();
                _il.Emit(OpCodes.Switch, _btTargets.ToArray());
                _il.Emit(OpCodes.Br, _lblAttemptFailed);

                // Emit all registered backtrack handlers
                for (int i = 0; i < _btTargets.Count; i++)
                {
                    _il.MarkLabel(_btTargets[i]);
                    _btHandlers[i]();
                }
            }

            // ---- Attempt Failed -> Advance startPos (stepping 2 units past high surrogate, matching BytecodeInterpreter.NextStart) ----
            _il.MarkLabel(_lblAttemptFailed);
            _il.Emit(OpCodes.Ldarg_S, (byte)ArgAnchored);
            _il.Emit(OpCodes.Brtrue, _lblNoMatch);

            var lblNormalAdv = _il.DefineLabel();
            _il.Emit(OpCodes.Ldloc, _startPos);
            _il.Emit(OpCodes.Ldc_I4_1);
            _il.Emit(OpCodes.Add);
            _il.Emit(OpCodes.Ldarg_1); // startPos + 1 < textLen
            _il.Emit(OpCodes.Bge_S, lblNormalAdv);

            // Check char.IsHighSurrogate(pText[startPos])
            _il.Emit(OpCodes.Ldarg_0);
            _il.Emit(OpCodes.Ldloc, _startPos);
            _il.Emit(OpCodes.Conv_I);
            _il.Emit(OpCodes.Ldc_I4_1);
            _il.Emit(OpCodes.Shl);
            _il.Emit(OpCodes.Add);
            _il.Emit(OpCodes.Ldind_U2);
            _il.Emit(OpCodes.Ldc_I4, 0xD800);
            _il.Emit(OpCodes.Sub);
            _il.Emit(OpCodes.Ldc_I4, 0x3FF);
            _il.Emit(OpCodes.Bgt_Un_S, lblNormalAdv);

            // High surrogate: ensure failAdvance >= startPos + 2
            _il.Emit(OpCodes.Ldloc, _startPos);
            _il.Emit(OpCodes.Ldc_I4_2);
            _il.Emit(OpCodes.Add);
            _il.Emit(OpCodes.Dup);
            _il.Emit(OpCodes.Ldloc, _failAdvance);
            var lblKeepFailAdv = _il.DefineLabel();
            _il.Emit(OpCodes.Ble_S, lblKeepFailAdv);
            _il.Emit(OpCodes.Stloc, _failAdvance);
            _il.Emit(OpCodes.Br_S, lblNormalAdv);
            _il.MarkLabel(lblKeepFailAdv);
            _il.Emit(OpCodes.Pop);

            _il.MarkLabel(lblNormalAdv);
            _il.Emit(OpCodes.Ldloc, _failAdvance);
            _il.Emit(OpCodes.Stloc, _startPos);
            _il.Emit(OpCodes.Br, lblLoopTop);

            // ---- Terminal Returns ----
            _il.MarkLabel(_lblNoMatch);
            _il.Emit(OpCodes.Ldc_I4, IlStatus.NoMatch);
            _il.Emit(OpCodes.Ret);

            _il.MarkLabel(_lblTimedOut);
            _il.Emit(OpCodes.Ldc_I4, IlStatus.TimedOut);
            _il.Emit(OpCodes.Ret);

            _il.MarkLabel(_lblBtLimit);
            _il.Emit(OpCodes.Ldc_I4, IlStatus.BacktrackLimitExceeded);
            _il.Emit(OpCodes.Ret);

            _il.MarkLabel(_lblFallbackVm);
            _il.Emit(OpCodes.Ldc_I4, IlStatus.FallbackToVm);
            _il.Emit(OpCodes.Ret);

            return true;
        }

        // ---- Node Emitters ----

        private bool EmitNode(OnigNode node, bool insideBacktrackable, StartBits follow)
        {
            switch (node)
            {
                case EmptyNode:
                    return true;

                case KeepNode:
                    _il.Emit(OpCodes.Ldloc, _pos);
                    _il.Emit(OpCodes.Stloc, _keepPos!);
                    return true;

                case AtomNode atom:
                    return EmitAtom(atom);

                case CharClassNode cc:
                    return EmitCharClass(cc);

                case AssertionNode asrt:
                    return EmitAssertion(asrt);

                case SequenceNode seq:
                    return EmitSequence(seq, insideBacktrackable, follow);

                case AlternativeNode alt:
                    return EmitAlternative(alt, insideBacktrackable, follow);

                case QuantifierNode q:
                    return EmitQuantifier(q, insideBacktrackable, stopChar: -1, follow);

                case CaptureNode cap:
                    return EmitCapture(cap, insideBacktrackable, follow);

                case AtomicNode at:
                    return EmitAtomic(at);

                case LookaroundNode la:
                    return EmitLookaround(la);

                case BackReferenceNode br:
                    return EmitBackReference(br);

                case CallNode call:
                    return EmitCall(call);

                default:
                    return false;
            }
        }

        private bool EmitAtom(AtomNode atom)
        {
            string text = atom.Text;
            int len = text.Length;
            if (len == 0) return true;

            // Bounds check: pos + len <= textLen
            _il.Emit(OpCodes.Ldloc, _pos);
            if (len > 0)
            {
                _il.Emit(OpCodes.Ldc_I4, len);
                _il.Emit(OpCodes.Add);
            }
            _il.Emit(OpCodes.Ldarg_1); // textLen
            _il.Emit(OpCodes.Bgt, _lblBacktrack);

            if (!atom.IgnoreCase)
            {
                if (len == 1)
                {
                    EmitLoadCharAtPos(0);
                    _il.Emit(OpCodes.Ldc_I4, (int)text[0]);
                    _il.Emit(OpCodes.Bne_Un, _lblBacktrack);
                }
                else if (len == 2)
                {
                    uint expected = (uint)text[0] | ((uint)text[1] << 16);
                    EmitLoadPtrAtPos(0);
                    _il.Emit(OpCodes.Ldind_U4);
                    _il.Emit(OpCodes.Ldc_I4, unchecked((int)expected));
                    _il.Emit(OpCodes.Bne_Un, _lblBacktrack);
                }
                else if (len == 3)
                {
                    uint first2 = (uint)text[0] | ((uint)text[1] << 16);
                    EmitLoadPtrAtPos(0);
                    _il.Emit(OpCodes.Ldind_U4);
                    _il.Emit(OpCodes.Ldc_I4, unchecked((int)first2));
                    _il.Emit(OpCodes.Bne_Un, _lblBacktrack);
                    EmitLoadCharAtPos(2);
                    _il.Emit(OpCodes.Ldc_I4, (int)text[2]);
                    _il.Emit(OpCodes.Bne_Un, _lblBacktrack);
                }
                else if (len == 4)
                {
                    ulong expected = (ulong)text[0] | ((ulong)text[1] << 16) | ((ulong)text[2] << 32) | ((ulong)text[3] << 48);
                    EmitLoadPtrAtPos(0);
                    _il.Emit(OpCodes.Ldind_I8);
                    _il.Emit(OpCodes.Ldc_I8, unchecked((long)expected));
                    _il.Emit(OpCodes.Bne_Un, _lblBacktrack);
                }
                else if (len <= 8)
                {
                    ulong first4 = (ulong)text[0] | ((ulong)text[1] << 16) | ((ulong)text[2] << 32) | ((ulong)text[3] << 48);
                    EmitLoadPtrAtPos(0);
                    _il.Emit(OpCodes.Ldind_I8);
                    _il.Emit(OpCodes.Ldc_I8, unchecked((long)first4));
                    _il.Emit(OpCodes.Bne_Un, _lblBacktrack);
                    int remOffset = len - 4;
                    ulong last4 = (ulong)text[remOffset] | ((ulong)text[remOffset + 1] << 16)
                        | ((ulong)text[remOffset + 2] << 32) | ((ulong)text[remOffset + 3] << 48);
                    EmitLoadPtrAtPos(remOffset);
                    _il.Emit(OpCodes.Ldind_I8);
                    _il.Emit(OpCodes.Ldc_I8, unchecked((long)last4));
                    _il.Emit(OpCodes.Bne_Un, _lblBacktrack);
                }
                else
                {
                    int litIdx = AddLiteral(text);
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldloc, _pos);
                    _il.Emit(OpCodes.Ldarg_S, (byte)ArgRes);
                    _il.Emit(OpCodes.Ldfld, s_resLiterals);
                    _il.Emit(OpCodes.Ldc_I4, litIdx);
                    _il.Emit(OpCodes.Ldelem_Ref);
                    _il.Emit(OpCodes.Call, s_matchLiteral);
                    _il.Emit(OpCodes.Brfalse, _lblBacktrack);
                }
            }
            else if (SimdScanners.CanUseAsciiIgnoreCase(text))
            {
                if (len == 1)
                {
                    char c = text[0];
                    char lower = c is >= 'A' and <= 'Z' ? (char)(c | 0x20) : c;
                    if (lower is >= 'a' and <= 'z')
                    {
                        EmitLoadCharAtPos(0);
                        _il.Emit(OpCodes.Ldc_I4, 0x20);
                        _il.Emit(OpCodes.Or);
                        _il.Emit(OpCodes.Ldc_I4, (int)lower);
                        _il.Emit(OpCodes.Bne_Un, _lblBacktrack);
                    }
                    else
                    {
                        EmitLoadCharAtPos(0);
                        _il.Emit(OpCodes.Ldc_I4, (int)c);
                        _il.Emit(OpCodes.Bne_Un, _lblBacktrack);
                    }
                }
                else
                {
                    int idx = AddAsciiIcLiteral(text);
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldloc, _pos);
                    _il.Emit(OpCodes.Ldarg_S, (byte)ArgRes);
                    _il.Emit(OpCodes.Ldfld, s_resAsciiIcLiterals);
                    _il.Emit(OpCodes.Ldc_I4, idx);
                    _il.Emit(OpCodes.Ldelem_Ref);
                    _il.Emit(OpCodes.Call, s_matchAsciiIc);
                    _il.Emit(OpCodes.Brfalse, _lblBacktrack);
                }
            }
            else
            {
                int idx = AddUnicodeIcLiteral(text);
                _il.Emit(OpCodes.Ldarg_0);
                _il.Emit(OpCodes.Ldloc, _pos);
                _il.Emit(OpCodes.Ldarg_S, (byte)ArgRes);
                _il.Emit(OpCodes.Ldfld, s_resUnicodeIcLiterals);
                _il.Emit(OpCodes.Ldc_I4, idx);
                _il.Emit(OpCodes.Ldelem_Ref);
                _il.Emit(OpCodes.Call, s_matchUnicodeIc);
                _il.Emit(OpCodes.Brfalse, _lblBacktrack);
            }

            EmitAdvancePos(len);
            return true;
        }

        private bool EmitCharClass(CharClassNode cc)
        {
            if (cc.IsEmpty)
            {
                _il.Emit(OpCodes.Br, _lblBacktrack);
                return true;
            }

            // Bounds check: pos < textLen
            _il.Emit(OpCodes.Ldloc, _pos);
            _il.Emit(OpCodes.Ldarg_1);
            _il.Emit(OpCodes.Bge, _lblBacktrack);

            EmitLoadCharAtPos(0);
            _il.Emit(OpCodes.Stloc, _tmpChar);

            var compiled = cc.GetCompiled();

            // If !CanStepBmpFast, bail out cleanly to VM if we hit a high surrogate!
            if (!compiled.CanStepBmpFast)
            {
                EmitSurrogateGuard(_tmpChar);
            }

            EmitCharClassTestOnLocal(_tmpChar, cc, compiled, _lblBacktrack);
            EmitAdvancePos(1);
            return true;
        }

        private void EmitSurrogateGuard(LocalBuilder charLocal)
        {
            var lblOk = _il.DefineLabel();
            _il.Emit(OpCodes.Ldloc, charLocal);
            _il.Emit(OpCodes.Ldc_I4, 0xD800);
            _il.Emit(OpCodes.Sub);
            _il.Emit(OpCodes.Ldc_I4, 0x3FF);
            _il.Emit(OpCodes.Bgt_Un_S, lblOk);
            _il.Emit(OpCodes.Br, _lblFallbackVm);
            _il.MarkLabel(lblOk);
        }

        /// <summary>
        /// Emits inline character-class membership test against <paramref name="chLoc"/>, jumping to <paramref name="onFail"/> if not matched.
        /// </summary>
        private void EmitCharClassTestOnLocal(LocalBuilder chLoc, CharClassNode cc, SimdScanners.CompiledCharClass compiled, Label onFail)
        {
            if (cc.IsDotAll)
                return; // any BMP char matches (surrogate already guarded)

            if (cc.IsDotNonNewline)
            {
                _il.Emit(OpCodes.Ldloc, chLoc);
                _il.Emit(OpCodes.Ldc_I4, (int)'\n');
                _il.Emit(OpCodes.Beq, onFail);
                return;
            }

            // Single BMP range [lo..hi] (e.g. [0-9], [a-z], [A-Z])
            if (compiled.CanStepBmpFast && cc.Ranges.Length == 1)
            {
                int lo = cc.Ranges[0].Start;
                int hi = cc.Ranges[0].End;
                if (lo == hi)
                {
                    _il.Emit(OpCodes.Ldloc, chLoc);
                    _il.Emit(OpCodes.Ldc_I4, lo);
                    _il.Emit(OpCodes.Bne_Un, onFail);
                }
                else
                {
                    _il.Emit(OpCodes.Ldloc, chLoc);
                    if (lo > 0)
                    {
                        _il.Emit(OpCodes.Ldc_I4, lo);
                        _il.Emit(OpCodes.Sub);
                    }
                    _il.Emit(OpCodes.Ldc_I4, hi - lo);
                    _il.Emit(OpCodes.Bgt_Un, onFail);
                }
                return;
            }

            // Two BMP ranges or 2 single chars
            if (compiled.CanStepBmpFast && cc.Ranges.Length == 2)
            {
                var lblPass = _il.DefineLabel();
                EmitRangeBranchIfMatch(chLoc, cc.Ranges[0].Start, cc.Ranges[0].End, lblPass);
                EmitRangeBranchIfFail(chLoc, cc.Ranges[1].Start, cc.Ranges[1].End, onFail);
                _il.MarkLabel(lblPass);
                return;
            }

            // Negated single char e.g. [^"], [^\n] (with complement of 1..2 BMP chars)
            if (cc.ComplementRanges is { Length: 1 } comp1 && comp1[0].Start == comp1[0].End)
            {
                _il.Emit(OpCodes.Ldloc, chLoc);
                _il.Emit(OpCodes.Ldc_I4, comp1[0].Start);
                _il.Emit(OpCodes.Beq, onFail);
                return;
            }
            if (cc.ComplementRanges is { Length: 2 } comp2 && comp2[0].Start == comp2[0].End && comp2[1].Start == comp2[1].End)
            {
                _il.Emit(OpCodes.Ldloc, chLoc);
                _il.Emit(OpCodes.Ldc_I4, comp2[0].Start);
                _il.Emit(OpCodes.Beq, onFail);
                _il.Emit(OpCodes.Ldloc, chLoc);
                _il.Emit(OpCodes.Ldc_I4, comp2[1].Start);
                _il.Emit(OpCodes.Beq, onFail);
                return;
            }

            // ASCII-only class -> 128-byte table lookup! (Zero calls, 3 instructions!)
            if (cc.IsAsciiOnly)
            {
                int tblIdx = AddAsciiTable(cc);
                _il.Emit(OpCodes.Ldloc, chLoc);
                _il.Emit(OpCodes.Ldc_I4, 128);
                _il.Emit(OpCodes.Bge_Un, onFail);
                _il.Emit(OpCodes.Ldarg_S, (byte)ArgRes);
                _il.Emit(OpCodes.Ldfld, s_resAsciiTables);
                _il.Emit(OpCodes.Ldc_I4, tblIdx);
                _il.Emit(OpCodes.Ldelem_Ref);
                _il.Emit(OpCodes.Ldloc, chLoc);
                _il.Emit(OpCodes.Ldelem_U1);
                _il.Emit(OpCodes.Brfalse, onFail);
                return;
            }

            // General Unicode BMP class -> O(1) inline ASCII table when ch < 128, fallback to compiled.MatchesBmp on ch >= 128!
            int asciiIdx = AddAsciiTable(cc);
            int ccIdx = AddCharClass(compiled);
            var lblNonAscii = _il.DefineLabel();
            var lblDone = _il.DefineLabel();

            _il.Emit(OpCodes.Ldloc, chLoc);
            _il.Emit(OpCodes.Ldc_I4, 128);
            _il.Emit(OpCodes.Bge_Un_S, lblNonAscii);

            _il.Emit(OpCodes.Ldarg_S, (byte)ArgRes);
            _il.Emit(OpCodes.Ldfld, s_resAsciiTables);
            _il.Emit(OpCodes.Ldc_I4, asciiIdx);
            _il.Emit(OpCodes.Ldelem_Ref);
            _il.Emit(OpCodes.Ldloc, chLoc);
            _il.Emit(OpCodes.Ldelem_U1);
            _il.Emit(OpCodes.Brfalse, onFail);
            _il.Emit(OpCodes.Br_S, lblDone);

            _il.MarkLabel(lblNonAscii);
            _il.Emit(OpCodes.Ldarg_S, (byte)ArgRes);
            _il.Emit(OpCodes.Ldfld, s_resCharClasses);
            _il.Emit(OpCodes.Ldc_I4, ccIdx);
            _il.Emit(OpCodes.Ldelem_Ref);
            _il.Emit(OpCodes.Ldloc, chLoc);
            _il.Emit(OpCodes.Call, s_matchesCharClass);
            _il.Emit(OpCodes.Brfalse, onFail);

            _il.MarkLabel(lblDone);
        }

        private void EmitRangeBranchIfMatch(LocalBuilder chLoc, int lo, int hi, Label onMatch)
        {
            _il.Emit(OpCodes.Ldloc, chLoc);
            if (lo == hi)
            {
                _il.Emit(OpCodes.Ldc_I4, lo);
                _il.Emit(OpCodes.Beq, onMatch);
            }
            else
            {
                if (lo > 0) { _il.Emit(OpCodes.Ldc_I4, lo); _il.Emit(OpCodes.Sub); }
                _il.Emit(OpCodes.Ldc_I4, hi - lo);
                _il.Emit(OpCodes.Ble_Un, onMatch);
            }
        }

        private void EmitRangeBranchIfFail(LocalBuilder chLoc, int lo, int hi, Label onFail)
        {
            _il.Emit(OpCodes.Ldloc, chLoc);
            if (lo == hi)
            {
                _il.Emit(OpCodes.Ldc_I4, lo);
                _il.Emit(OpCodes.Bne_Un, onFail);
            }
            else
            {
                if (lo > 0) { _il.Emit(OpCodes.Ldc_I4, lo); _il.Emit(OpCodes.Sub); }
                _il.Emit(OpCodes.Ldc_I4, hi - lo);
                _il.Emit(OpCodes.Bgt_Un, onFail);
            }
        }

        private bool EmitAssertion(AssertionNode asrt)
        {
            switch (asrt.AssertionKind)
            {
                case OnigAssertionKind.BufferStart:
                    _il.Emit(OpCodes.Ldloc, _pos);
                    _il.Emit(OpCodes.Brtrue, _lblBacktrack);
                    return true;

                case OnigAssertionKind.BufferEnd:
                    _il.Emit(OpCodes.Ldloc, _pos);
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Bne_Un, _lblBacktrack);
                    return true;

                case OnigAssertionKind.SearchStart:
                    _il.Emit(OpCodes.Ldloc, _pos);
                    _il.Emit(OpCodes.Ldarg_2); // startAt
                    _il.Emit(OpCodes.Bne_Un, _lblBacktrack);
                    return true;

                case OnigAssertionKind.LineStart:
                    // pos == 0 || (pos < textLen && pText[pos - 1] == '\n')
                    {
                        var lblOk = _il.DefineLabel();
                        _il.Emit(OpCodes.Ldloc, _pos);
                        _il.Emit(OpCodes.Brfalse_S, lblOk);
                        _il.Emit(OpCodes.Ldloc, _pos);
                        _il.Emit(OpCodes.Ldarg_1);
                        _il.Emit(OpCodes.Bge, _lblBacktrack);
                        EmitLoadCharAtPos(-1);
                        _il.Emit(OpCodes.Ldc_I4, (int)'\n');
                        _il.Emit(OpCodes.Bne_Un, _lblBacktrack);
                        _il.MarkLabel(lblOk);
                        return true;
                    }

                case OnigAssertionKind.LineEnd:
                    // pos == textLen || pText[pos] == '\n'
                    {
                        var lblOk = _il.DefineLabel();
                        _il.Emit(OpCodes.Ldloc, _pos);
                        _il.Emit(OpCodes.Ldarg_1);
                        _il.Emit(OpCodes.Beq_S, lblOk);
                        EmitLoadCharAtPos(0);
                        _il.Emit(OpCodes.Ldc_I4, (int)'\n');
                        _il.Emit(OpCodes.Bne_Un, _lblBacktrack);
                        _il.MarkLabel(lblOk);
                        return true;
                    }

                case OnigAssertionKind.SemiEnd:
                    // pos == textLen || (pos == textLen - 1 && pText[pos] == '\n')
                    {
                        var lblOk = _il.DefineLabel();
                        _il.Emit(OpCodes.Ldloc, _pos);
                        _il.Emit(OpCodes.Ldarg_1);
                        _il.Emit(OpCodes.Beq_S, lblOk);
                        _il.Emit(OpCodes.Ldloc, _pos);
                        _il.Emit(OpCodes.Ldc_I4_1);
                        _il.Emit(OpCodes.Add);
                        _il.Emit(OpCodes.Ldarg_1);
                        _il.Emit(OpCodes.Bne_Un, _lblBacktrack);
                        EmitLoadCharAtPos(0);
                        _il.Emit(OpCodes.Ldc_I4, (int)'\n');
                        _il.Emit(OpCodes.Bne_Un, _lblBacktrack);
                        _il.MarkLabel(lblOk);
                        return true;
                    }

                case OnigAssertionKind.WordBoundary:
                case OnigAssertionKind.NonWordBoundary:
                case OnigAssertionKind.AsciiWordBoundary:
                case OnigAssertionKind.AsciiNonWordBoundary:
                    {
                        bool asciiOnly = asrt.AssertionKind is OnigAssertionKind.AsciiWordBoundary or OnigAssertionKind.AsciiNonWordBoundary;
                        bool wantBoundary = asrt.AssertionKind is OnigAssertionKind.WordBoundary or OnigAssertionKind.AsciiWordBoundary;

                        var lblLeftDone = _il.DefineLabel();
                        var lblRightDone = _il.DefineLabel();
                        var lblSlowWb = _il.DefineLabel();
                        var lblWbDone = _il.DefineLabel();

                        // _tmpInt = leftIsWord (0 or 1)
                        _il.Emit(OpCodes.Ldc_I4_0);
                        _il.Emit(OpCodes.Stloc, _tmpInt);
                        _il.Emit(OpCodes.Ldloc, _pos);
                        _il.Emit(OpCodes.Brfalse_S, lblLeftDone);

                        EmitLoadCharAtPos(-1);
                        _il.Emit(OpCodes.Stloc, _tmpChar);
                        _il.Emit(OpCodes.Ldloc, _tmpChar);
                        _il.Emit(OpCodes.Ldc_I4, 128);
                        _il.Emit(OpCodes.Bge_Un, asciiOnly ? lblLeftDone : lblSlowWb);

                        _il.Emit(OpCodes.Ldsfld, s_asciiWordTable);
                        _il.Emit(OpCodes.Ldloc, _tmpChar);
                        _il.Emit(OpCodes.Ldelem_U1);
                        _il.Emit(OpCodes.Stloc, _tmpInt);
                        _il.MarkLabel(lblLeftDone);

                        // _tmpInt2 = rightIsWord (0 or 1)
                        _il.Emit(OpCodes.Ldc_I4_0);
                        _il.Emit(OpCodes.Stloc, _tmpInt2);
                        _il.Emit(OpCodes.Ldloc, _pos);
                        _il.Emit(OpCodes.Ldarg_1);
                        _il.Emit(OpCodes.Bge_S, lblRightDone);

                        EmitLoadCharAtPos(0);
                        _il.Emit(OpCodes.Stloc, _tmpChar);
                        _il.Emit(OpCodes.Ldloc, _tmpChar);
                        _il.Emit(OpCodes.Ldc_I4, 128);
                        _il.Emit(OpCodes.Bge_Un, asciiOnly ? lblRightDone : lblSlowWb);

                        _il.Emit(OpCodes.Ldsfld, s_asciiWordTable);
                        _il.Emit(OpCodes.Ldloc, _tmpChar);
                        _il.Emit(OpCodes.Ldelem_U1);
                        _il.Emit(OpCodes.Stloc, _tmpInt2);
                        _il.MarkLabel(lblRightDone);

                        _il.Emit(OpCodes.Ldloc, _tmpInt);
                        _il.Emit(OpCodes.Ldloc, _tmpInt2);
                        _il.Emit(wantBoundary ? OpCodes.Beq : OpCodes.Bne_Un, _lblBacktrack);

                        if (!asciiOnly)
                        {
                            _il.Emit(OpCodes.Br_S, lblWbDone);
                            _il.MarkLabel(lblSlowWb);
                            _il.Emit(OpCodes.Ldarg_0);
                            _il.Emit(OpCodes.Ldarg_1);
                            _il.Emit(OpCodes.Ldloc, _pos);
                            _il.Emit(OpCodes.Ldc_I4_0);
                            _il.Emit(wantBoundary ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
                            _il.Emit(OpCodes.Call, s_isWordBoundary);
                            _il.Emit(OpCodes.Stloc, _tmpInt);
                            _il.Emit(OpCodes.Ldloc, _tmpInt);
                            _il.Emit(OpCodes.Ldc_I4_0);
                            _il.Emit(OpCodes.Blt, _lblFallbackVm);
                            _il.Emit(OpCodes.Ldloc, _tmpInt);
                            _il.Emit(OpCodes.Brfalse, _lblBacktrack);
                            _il.MarkLabel(lblWbDone);
                        }
                        return true;
                    }

                default:
                    return false;
            }
        }

        private bool EmitSequence(SequenceNode seq, bool insideBacktrackable, StartBits follow)
        {
            var items = seq.Items;
            if (items.Length == 0) return true;

            var follows = new StartBits[items.Length];
            StartBits curFollow = follow;
            for (int i = items.Length - 1; i >= 0; i--)
            {
                follows[i] = curFollow;
                var itemBits = OnigAnalyzer.ComputeFollowBits(items[i]);
                curFollow = OnigAnalyzer.Then(itemBits, curFollow);
            }

            for (int i = 0; i < items.Length; i++)
            {
                // Follow-char fusion for greedy/lazy char-class or dot loops followed by a literal!
                if (items[i] is QuantifierNode q && q.QuantifierType != QuantifierType.Possessive && i + 1 < items.Length)
                {
                    int stopChar = ExtractLeadingCaseSensitiveChar(items[i + 1]);
                    if (stopChar >= 0 && IsSimpleLoopBody(q.Body))
                    {
                        if (!EmitQuantifier(q, insideBacktrackable, stopChar, follows[i])) return false;
                        continue;
                    }
                }

                if (!EmitNode(items[i], insideBacktrackable, follows[i])) return false;
            }
            return true;
        }

        private static int ExtractLeadingCaseSensitiveChar(OnigNode node) => node switch
        {
            AtomNode a when !a.IgnoreCase && !a.HasSurrogate && a.Text.Length > 0 => a.Text[0],
            CaptureNode c => ExtractLeadingCaseSensitiveChar(c.Body),
            SequenceNode s when s.Items.Length > 0 => ExtractLeadingCaseSensitiveChar(s.Items[0]),
            _ => -1,
        };

        private bool EmitAlternative(AlternativeNode alt, bool insideBacktrackable, StartBits follow)
        {
            var branches = alt.Branches;
            if (branches.Length == 0) return true;
            if (branches.Length == 1) return EmitNode(branches[0], insideBacktrackable, follow);

            // Fast Path: Pure literal / prefix-factored keyword trie -> O(1) CompiledLiteralAlt!
            if (!ContainsCalledGroup(alt, _calledGroups) && TryFlattenLiteralTrie(alt, out var literals, out bool asciiIc))
            {
                return EmitCompiledLiteralAlt(new CompiledLiteralAlt(literals, asciiIc));
            }

            // Precompute StartBits for each branch and suffix-union restBits[i] = union(branches[i+1..])
            var branchBits = new StartBits[branches.Length];
            var restBits = new StartBits[branches.Length];
            for (int i = 0; i < branches.Length; i++)
                branchBits[i] = OnigAnalyzer.ComputeBits(branches[i]);
            var suffixUnion = StartBits.None;
            for (int i = branches.Length - 1; i >= 0; i--)
            {
                restBits[i] = suffixUnion;
                suffixUnion = suffixUnion.Union(branchBits[i]);
            }

            // Standard ordered alternation with inline StartBits + restBits backtrack pruning!
            var lblDone = _il.DefineLabel();
            for (int i = 0; i < branches.Length; i++)
            {
                bool isLast = i == branches.Length - 1;
                var b = branches[i];
                var bBits = branchBits[i];

                if (isLast)
                {
                    if (!bBits.IsAny)
                        EmitStartBitsCheck(bBits, _lblBacktrack);
                    if (!EmitNode(b, insideBacktrackable: true, follow)) return false;
                    break;
                }

                var lblNextBranch = _il.DefineLabel();

                // Fast inline StartBits reject BEFORE pushing a backtrack frame!
                if (!bBits.IsAny)
                    EmitStartBitsCheck(bBits, lblNextBranch);

                int btId = RegisterBtHandler(() =>
                {
                    // Pop savedPos (and savedKeep if UsesKeep)
                    EmitPopBtToLocal(_pos);
                    if (_usesKeep) EmitPopBtToLocal(_keepPos!);
                    _il.Emit(OpCodes.Br, lblNextBranch);
                });

                // Skip pushing backtrack frame if current char CANNOT start ANY remaining branch!
                var rBits = restBits[i];
                if (!rBits.IsAny)
                {
                    var lblSkipPush = _il.DefineLabel();
                    EmitStartBitsCheck(rBits, lblSkipPush);
                    if (_usesKeep) EmitPushBt3(_keepPos!, _pos, btId);
                    else EmitPushBt2(_pos, btId);
                    _il.MarkLabel(lblSkipPush);
                }
                else
                {
                    if (_usesKeep) EmitPushBt3(_keepPos!, _pos, btId);
                    else EmitPushBt2(_pos, btId);
                }

                if (!EmitNode(b, insideBacktrackable: true, follow)) return false;
                _il.Emit(OpCodes.Br, lblDone);

                _il.MarkLabel(lblNextBranch);
            }

            _il.MarkLabel(lblDone);
            return true;
        }

        private bool EmitCompiledLiteralAlt(CompiledLiteralAlt litAlt)
        {
            int altIdx = AddLiteralAlt(litAlt);
            var lblDone = _il.DefineLabel();
            var lblTryIdx = _il.DefineLabel();
            var origPosLoc = _il.DeclareLocal(typeof(int));
            var startIdxLoc = _il.DeclareLocal(typeof(int));
            var nextIdxLoc = _il.DeclareLocal(typeof(int));

            // Initial entry: origPos = pos, startIdx = 0
            _il.Emit(OpCodes.Ldloc, _pos);
            _il.Emit(OpCodes.Stloc, origPosLoc);
            _il.Emit(OpCodes.Ldc_I4_0);
            _il.Emit(OpCodes.Stloc, startIdxLoc);

            if (litAlt.AnyOverlap)
            {
                int btId = RegisterBtHandler(() =>
                {
                    // Pop startIdx, origPos (and keepPos if UsesKeep)
                    EmitPopBtToLocal(startIdxLoc);
                    EmitPopBtToLocal(origPosLoc);
                    if (_usesKeep) EmitPopBtToLocal(_keepPos!);
                    _il.Emit(OpCodes.Ldloc, origPosLoc);
                    _il.Emit(OpCodes.Stloc, _pos);
                    _il.Emit(OpCodes.Br, lblTryIdx);
                });

                _il.MarkLabel(lblTryIdx);

                // If startIdx == int.MaxValue -> empty branch!
                if (litAlt.CanMatchEmpty)
                {
                    var lblNotEmpty = _il.DefineLabel();
                    _il.Emit(OpCodes.Ldloc, startIdxLoc);
                    _il.Emit(OpCodes.Ldc_I4, int.MaxValue);
                    _il.Emit(OpCodes.Bne_Un_S, lblNotEmpty);
                    _il.Emit(OpCodes.Br, lblDone);
                    _il.MarkLabel(lblNotEmpty);
                }

                // matchedLen = res.LiteralAlts[altIdx].MatchNext(pText, textLen, pos, startIdx, out nextIdx)
                _il.Emit(OpCodes.Ldarg_S, (byte)ArgRes);
                _il.Emit(OpCodes.Ldfld, s_resLiteralAlts);
                _il.Emit(OpCodes.Ldc_I4, altIdx);
                _il.Emit(OpCodes.Ldelem_Ref);
                _il.Emit(OpCodes.Ldarg_0);
                _il.Emit(OpCodes.Ldarg_1);
                _il.Emit(OpCodes.Ldloc, _pos);
                _il.Emit(OpCodes.Ldloc, startIdxLoc);
                _il.Emit(OpCodes.Ldloca, nextIdxLoc);
                _il.Emit(OpCodes.Call, s_matchLiteralAlt);
                _il.Emit(OpCodes.Stloc, _tmpInt); // matchedLen

                var lblNotFallback1 = _il.DefineLabel();
                _il.Emit(OpCodes.Ldloc, _tmpInt);
                _il.Emit(OpCodes.Ldc_I4, -2);
                _il.Emit(OpCodes.Bne_Un_S, lblNotFallback1);
                _il.Emit(OpCodes.Br, _lblFallbackVm);
                _il.MarkLabel(lblNotFallback1);

                var lblMatchedEntry = _il.DefineLabel();
                _il.Emit(OpCodes.Ldloc, _tmpInt);
                _il.Emit(OpCodes.Ldc_I4_0);
                _il.Emit(OpCodes.Bge_S, lblMatchedEntry);

                // No match in bucket: if CanMatchEmpty -> succeed with 0 length, else backtrack!
                if (litAlt.CanMatchEmpty)
                    _il.Emit(OpCodes.Br, lblDone);
                else
                    _il.Emit(OpCodes.Br, _lblBacktrack);

                _il.MarkLabel(lblMatchedEntry);
                // If nextIdx >= 0 -> push backtrack frame!
                // Else if CanMatchEmpty -> push empty fallback (startIdx = int.MaxValue)!
                var lblSkipPush = _il.DefineLabel();
                _il.Emit(OpCodes.Ldloc, nextIdxLoc);
                _il.Emit(OpCodes.Ldc_I4_0);
                if (litAlt.CanMatchEmpty)
                {
                    var lblPush = _il.DefineLabel();
                    _il.Emit(OpCodes.Bge_S, lblPush);
                    _il.Emit(OpCodes.Ldc_I4, int.MaxValue);
                    _il.Emit(OpCodes.Stloc, nextIdxLoc);
                    _il.MarkLabel(lblPush);
                }
                else
                {
                    _il.Emit(OpCodes.Blt_S, lblSkipPush);
                }

                if (_usesKeep) EmitPushBt4(_keepPos!, origPosLoc, nextIdxLoc, btId);
                else EmitPushBt3(origPosLoc, nextIdxLoc, btId);

                _il.MarkLabel(lblSkipPush);
                // pos += matchedLen
                _il.Emit(OpCodes.Ldloc, _pos);
                _il.Emit(OpCodes.Ldloc, _tmpInt);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Stloc, _pos);
            }
            else
            {
                // ZERO-BACKTRACK disjoint keyword table!
                _il.Emit(OpCodes.Ldarg_S, (byte)ArgRes);
                _il.Emit(OpCodes.Ldfld, s_resLiteralAlts);
                _il.Emit(OpCodes.Ldc_I4, altIdx);
                _il.Emit(OpCodes.Ldelem_Ref);
                _il.Emit(OpCodes.Ldarg_0);
                _il.Emit(OpCodes.Ldarg_1);
                _il.Emit(OpCodes.Ldloc, _pos);
                _il.Emit(OpCodes.Ldc_I4_0);
                _il.Emit(OpCodes.Ldloca, nextIdxLoc);
                _il.Emit(OpCodes.Call, s_matchLiteralAlt);
                _il.Emit(OpCodes.Stloc, _tmpInt);

                var lblNotFallback2 = _il.DefineLabel();
                _il.Emit(OpCodes.Ldloc, _tmpInt);
                _il.Emit(OpCodes.Ldc_I4, -2);
                _il.Emit(OpCodes.Bne_Un_S, lblNotFallback2);
                _il.Emit(OpCodes.Br, _lblFallbackVm);
                _il.MarkLabel(lblNotFallback2);

                _il.Emit(OpCodes.Ldloc, _tmpInt);
                _il.Emit(OpCodes.Ldc_I4_0);
                _il.Emit(OpCodes.Blt, _lblBacktrack);

                _il.Emit(OpCodes.Ldloc, _pos);
                _il.Emit(OpCodes.Ldloc, _tmpInt);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Stloc, _pos);
            }

            _il.MarkLabel(lblDone);
            return true;
        }

        private void EmitStartBitsCheck(StartBits sb, Label onFail)
        {
            if (sb.IsAny) return;

            int pop = Polyfill.PopCount(sb.Low) + Polyfill.PopCount(sb.High);
            if (pop == 0 && !sb.NonAscii)
            {
                if (!sb.End)
                {
                    _il.Emit(OpCodes.Br, onFail);
                }
                else
                {
                    // Can only match at end of input (pos >= textLen)
                    _il.Emit(OpCodes.Ldloc, _pos);
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Blt, onFail);
                }
                return;
            }

            // Single ASCII char fast check (e.g. '(', ')', '>', '.', 'r'): 2 x64 instructions, zero table lookup!
            if (pop == 1 && !sb.NonAscii && !sb.End)
            {
                int singleCh = sb.Low != 0 ? Polyfill.TrailingZeroCount(sb.Low) : 64 + Polyfill.TrailingZeroCount(sb.High);
                _il.Emit(OpCodes.Ldloc, _pos);
                _il.Emit(OpCodes.Ldarg_1);
                _il.Emit(OpCodes.Bge, onFail);
                EmitLoadCharAtPos(0);
                _il.Emit(OpCodes.Ldc_I4, singleCh);
                _il.Emit(OpCodes.Bne_Un, onFail);
                return;
            }

            // Inline 128-byte ASCII table check (zero method calls!)
            var tbl = new byte[128];
            for (int c = 0; c < 64; c++) tbl[c] = (byte)((sb.Low >> c) & 1UL);
            for (int c = 0; c < 64; c++) tbl[c + 64] = (byte)((sb.High >> c) & 1UL);
            int tblIdx = AddAsciiTableBytes(tbl);

            var lblOk = _il.DefineLabel();
            _il.Emit(OpCodes.Ldloc, _pos);
            _il.Emit(OpCodes.Ldarg_1);
            _il.Emit(OpCodes.Bge, sb.End ? lblOk : onFail);

            EmitLoadCharAtPos(0);
            _il.Emit(OpCodes.Stloc, _tmpChar);
            _il.Emit(OpCodes.Ldloc, _tmpChar);
            _il.Emit(OpCodes.Ldc_I4, 128);
            _il.Emit(OpCodes.Bge_Un, sb.NonAscii ? lblOk : onFail);

            _il.Emit(OpCodes.Ldarg_S, (byte)ArgRes);
            _il.Emit(OpCodes.Ldfld, s_resAsciiTables);
            _il.Emit(OpCodes.Ldc_I4, tblIdx);
            _il.Emit(OpCodes.Ldelem_Ref);
            _il.Emit(OpCodes.Ldloc, _tmpChar);
            _il.Emit(OpCodes.Ldelem_U1);
            _il.Emit(OpCodes.Brfalse, onFail);

            _il.MarkLabel(lblOk);
        }

        private bool EmitQuantifier(QuantifierNode q, bool insideBacktrackable, int stopChar, StartBits follow)
        {
            if (q.Max == 0)
            {
                if (_usesCalls && ContainsCalledGroup(q.Body, _calledGroups))
                {
                    var lblSkipZero = _il.DefineLabel();
                    _il.Emit(OpCodes.Br, lblSkipZero);
                    if (!EmitNode(q.Body, insideBacktrackable: true, StartBits.Any)) return false;
                    _il.MarkLabel(lblSkipZero);
                }
                return true;
            }
            if (q.Min == 1 && q.Max == 1) return EmitNode(q.Body, insideBacktrackable, follow);

            // 1. Disjoint-alt loop: (?:[^"\\]|\\.)* (zero backtracking!)
            if (!ContainsCalledGroup(q.Body, _calledGroups) && TryMatchDisjointAltLoop(q, out var cc0, out var b1First, out var b1Second, out int capIdx))
            {
                return EmitDisjointAltLoop(cc0!, b1First!, b1Second!, q.Min, capIdx);
            }

            // 2. Simple char-class / dot / 1-char atom loops (SIMD / inline ASCII accelerated!)
            if (IsSimpleLoopBody(q.Body))
            {
                CharClassNode cc = q.Body is CharClassNode ccn ? ccn : AtomToCharClass((AtomNode)q.Body);
                return EmitSimpleCharLoop(cc, q.Min, q.Max, q.QuantifierType, follow, stopChar);
            }

            // 3. Optional ? (0..1)
            if (q.Min == 0 && q.Max == 1)
            {
                return EmitOptional(q.Body, q.QuantifierType, follow);
            }

            // 4. Small fixed unrolled repetition {n} (never unroll when body contains a called group!)
            if (q.Min == q.Max && q.Min <= 8 && !ContainsCalledGroup(q.Body, _calledGroups))
            {
                var bodyBits = OnigAnalyzer.ComputeFollowBits(q.Body);
                for (int i = 0; i < q.Min; i++)
                {
                    var itemFollow = i == q.Min - 1 ? follow : OnigAnalyzer.Then(bodyBits, follow);
                    if (!EmitNode(q.Body, insideBacktrackable: true, itemFollow)) return false;
                }
                return true;
            }

            // 5. General complex loop (supports captures & recursive calls!)
            return EmitGeneralLoop(q, follow);
        }

        private static CharClassNode AtomToCharClass(AtomNode a)
        {
            char c = a.Text[0];
            if (!a.IgnoreCase)
                return new CharClassNode([new CodePointRange(c, c)]);
            var members = OnigUnicode.CaseClass(c);
            var ranges = new List<CodePointRange>(members.Length);
            for (int i = 0; i < members.Length; i++) ranges.Add(new CodePointRange(members[i], members[i]));
            return new CharClassNode(CodePointRangeOps.Normalize(ranges));
        }

        private bool EmitSimpleCharLoop(
            CharClassNode cc,
            int min,
            int max,
            QuantifierType qtype,
            StartBits followBits,
            int stopChar)
        {
            var compiled = cc.GetCompiled();

            // Helper to count matching BMP run from `pos` up to `limit`:
            // Emits inline native x64 ASCII loop for positive char classes (zero call overhead for short identifiers/spaces/digits!),
            // cleanly delegating to CountRunBmp/CountRunNegatedSafe only when non-ASCII chars are encountered!
            void EmitCountRun(LocalBuilder limitLoc, LocalBuilder outCountLoc)
            {
                if (cc.IsDotAll)
                {
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldloc, _pos);
                    _il.Emit(OpCodes.Ldloc, limitLoc);
                    _il.Emit(OpCodes.Call, s_countRunDotAllSafe);
                    _il.Emit(OpCodes.Stloc, outCountLoc);

                    var lblNoSurr = _il.DefineLabel();
                    _il.Emit(OpCodes.Ldloc, outCountLoc);
                    _il.Emit(OpCodes.Ldc_I4_0);
                    _il.Emit(OpCodes.Bge_S, lblNoSurr);
                    _il.Emit(OpCodes.Br, _lblFallbackVm);
                    _il.MarkLabel(lblNoSurr);
                }
                else if (cc.IsDotNonNewline)
                {
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldloc, _pos);
                    _il.Emit(OpCodes.Ldloc, limitLoc);
                    _il.Emit(OpCodes.Call, s_countRunDotNlSafe);
                    _il.Emit(OpCodes.Stloc, outCountLoc);

                    var lblNoSurr = _il.DefineLabel();
                    _il.Emit(OpCodes.Ldloc, outCountLoc);
                    _il.Emit(OpCodes.Ldc_I4_0);
                    _il.Emit(OpCodes.Bge_S, lblNoSurr);
                    _il.Emit(OpCodes.Br, _lblFallbackVm);
                    _il.MarkLabel(lblNoSurr);
                }
                else if (!cc.Negated && compiled.CanStepBmpFast && cc.Ranges.Length == 1)
                {
                    // Single BMP range [lo..hi] (e.g. [a-z], [0-9]): pure inline native x64 loop!
                    int lo = cc.Ranges[0].Start;
                    int hi = cc.Ranges[0].End;
                    var lblTop = _il.DefineLabel();
                    var lblDone = _il.DefineLabel();
                    _il.Emit(OpCodes.Ldc_I4_0);
                    _il.Emit(OpCodes.Stloc, outCountLoc);

                    _il.MarkLabel(lblTop);
                    _il.Emit(OpCodes.Ldloc, outCountLoc);
                    _il.Emit(OpCodes.Ldloc, limitLoc);
                    _il.Emit(OpCodes.Bge_S, lblDone);

                    // ch = pText[pos + outCount]
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldloc, _pos);
                    _il.Emit(OpCodes.Ldloc, outCountLoc);
                    _il.Emit(OpCodes.Add);
                    _il.Emit(OpCodes.Conv_I);
                    _il.Emit(OpCodes.Ldc_I4_1);
                    _il.Emit(OpCodes.Shl);
                    _il.Emit(OpCodes.Add);
                    _il.Emit(OpCodes.Ldind_U2);
                    if (lo == hi)
                    {
                        _il.Emit(OpCodes.Ldc_I4, lo);
                        _il.Emit(OpCodes.Bne_Un_S, lblDone);
                    }
                    else
                    {
                        if (lo > 0) { _il.Emit(OpCodes.Ldc_I4, lo); _il.Emit(OpCodes.Sub); }
                        _il.Emit(OpCodes.Ldc_I4, hi - lo);
                        _il.Emit(OpCodes.Bgt_Un_S, lblDone);
                    }

                    _il.Emit(OpCodes.Ldloc, outCountLoc);
                    _il.Emit(OpCodes.Ldc_I4_1);
                    _il.Emit(OpCodes.Add);
                    _il.Emit(OpCodes.Stloc, outCountLoc);
                    _il.Emit(OpCodes.Br_S, lblTop);

                    _il.MarkLabel(lblDone);
                }
                else if (!cc.Negated)
                {
                    // Positive class (\s, \w, [_[:alnum:]], [a-zA-Z_], etc.): inline 128-byte ASCII table loop!
                    int tblIdx = AddAsciiTableBytes(compiled.AsciiTable);
                    var tblLoc = _il.DeclareLocal(typeof(byte[]));
                    _il.Emit(OpCodes.Ldarg_S, (byte)ArgRes);
                    _il.Emit(OpCodes.Ldfld, s_resAsciiTables);
                    _il.Emit(OpCodes.Ldc_I4, tblIdx);
                    _il.Emit(OpCodes.Ldelem_Ref);
                    _il.Emit(OpCodes.Stloc, tblLoc);

                    var lblTop = _il.DefineLabel();
                    var lblNonAscii = _il.DefineLabel();
                    var lblDone = _il.DefineLabel();

                    _il.Emit(OpCodes.Ldc_I4_0);
                    _il.Emit(OpCodes.Stloc, outCountLoc);

                    _il.MarkLabel(lblTop);
                    _il.Emit(OpCodes.Ldloc, outCountLoc);
                    _il.Emit(OpCodes.Ldloc, limitLoc);
                    _il.Emit(OpCodes.Bge, lblDone);

                    // ch = pText[pos + outCount]
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldloc, _pos);
                    _il.Emit(OpCodes.Ldloc, outCountLoc);
                    _il.Emit(OpCodes.Add);
                    _il.Emit(OpCodes.Conv_I);
                    _il.Emit(OpCodes.Ldc_I4_1);
                    _il.Emit(OpCodes.Shl);
                    _il.Emit(OpCodes.Add);
                    _il.Emit(OpCodes.Ldind_U2);
                    _il.Emit(OpCodes.Stloc, _tmpChar);

                    _il.Emit(OpCodes.Ldloc, _tmpChar);
                    _il.Emit(OpCodes.Ldc_I4, 128);
                    _il.Emit(OpCodes.Bge_Un, cc.IsAsciiOnly ? lblDone : lblNonAscii);

                    _il.Emit(OpCodes.Ldloc, tblLoc);
                    _il.Emit(OpCodes.Ldloc, _tmpChar);
                    _il.Emit(OpCodes.Ldelem_U1);
                    _il.Emit(OpCodes.Brfalse, lblDone);

                    _il.Emit(OpCodes.Ldloc, outCountLoc);
                    _il.Emit(OpCodes.Ldc_I4_1);
                    _il.Emit(OpCodes.Add);
                    _il.Emit(OpCodes.Stloc, outCountLoc);
                    _il.Emit(OpCodes.Br, lblTop);

                    if (!cc.IsAsciiOnly)
                    {
                        _il.MarkLabel(lblNonAscii);
                        int ccIdx = AddCharClass(compiled);
                        _il.Emit(OpCodes.Ldarg_S, (byte)ArgRes);
                        _il.Emit(OpCodes.Ldfld, s_resCharClasses);
                        _il.Emit(OpCodes.Ldc_I4, ccIdx);
                        _il.Emit(OpCodes.Ldelem_Ref);
                        _il.Emit(OpCodes.Ldarg_0);
                        _il.Emit(OpCodes.Ldloc, _pos);
                        _il.Emit(OpCodes.Ldloc, outCountLoc);
                        _il.Emit(OpCodes.Add);
                        _il.Emit(OpCodes.Ldloc, limitLoc);
                        _il.Emit(OpCodes.Ldloc, outCountLoc);
                        _il.Emit(OpCodes.Sub);
                        _il.Emit(OpCodes.Call, compiled.CanStepBmpFast ? s_countRunBmp : s_countRunNegatedSafe);
                        _il.Emit(OpCodes.Stloc, _tmpInt);

                        if (!compiled.CanStepBmpFast)
                        {
                            var lblNoSurr = _il.DefineLabel();
                            _il.Emit(OpCodes.Ldloc, _tmpInt);
                            _il.Emit(OpCodes.Ldc_I4_0);
                            _il.Emit(OpCodes.Bge_S, lblNoSurr);
                            _il.Emit(OpCodes.Br, _lblFallbackVm);
                            _il.MarkLabel(lblNoSurr);
                        }

                        _il.Emit(OpCodes.Ldloc, outCountLoc);
                        _il.Emit(OpCodes.Ldloc, _tmpInt);
                        _il.Emit(OpCodes.Add);
                        _il.Emit(OpCodes.Stloc, outCountLoc);
                    }

                    _il.MarkLabel(lblDone);
                }
                else
                {
                    int ccIdx = AddCharClass(compiled);
                    _il.Emit(OpCodes.Ldarg_S, (byte)ArgRes);
                    _il.Emit(OpCodes.Ldfld, s_resCharClasses);
                    _il.Emit(OpCodes.Ldc_I4, ccIdx);
                    _il.Emit(OpCodes.Ldelem_Ref);
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldloc, _pos);
                    _il.Emit(OpCodes.Ldloc, limitLoc);
                    _il.Emit(OpCodes.Call, compiled.CanStepBmpFast ? s_countRunBmp : s_countRunNegatedSafe);
                    _il.Emit(OpCodes.Stloc, outCountLoc);

                    if (!compiled.CanStepBmpFast)
                    {
                        var lblNoSurr = _il.DefineLabel();
                        _il.Emit(OpCodes.Ldloc, outCountLoc);
                        _il.Emit(OpCodes.Ldc_I4_0);
                        _il.Emit(OpCodes.Bge_S, lblNoSurr);
                        _il.Emit(OpCodes.Br, _lblFallbackVm);
                        _il.MarkLabel(lblNoSurr);
                    }
                }
            }

            // Compute maxLen = max == int.MaxValue ? textLen - pos : Math.Min(max, textLen - pos)
            void EmitComputeLimit(LocalBuilder limitLoc)
            {
                _il.Emit(OpCodes.Ldarg_1); // textLen
                _il.Emit(OpCodes.Ldloc, _pos);
                _il.Emit(OpCodes.Sub);
                if (max != int.MaxValue)
                {
                    _il.Emit(OpCodes.Stloc, limitLoc);
                    var lblKeep = _il.DefineLabel();
                    _il.Emit(OpCodes.Ldloc, limitLoc);
                    _il.Emit(OpCodes.Ldc_I4, max);
                    _il.Emit(OpCodes.Ble_S, lblKeep);
                    _il.Emit(OpCodes.Ldc_I4, max);
                    _il.Emit(OpCodes.Stloc, limitLoc);
                    _il.MarkLabel(lblKeep);
                }
                else
                {
                    _il.Emit(OpCodes.Stloc, limitLoc);
                }
            }

            var limitLoc = _il.DeclareLocal(typeof(int));
            var countLoc = _il.DeclareLocal(typeof(int));

            if (qtype == QuantifierType.Possessive)
            {
                // ---- ATOMIC / POSSESSIVE SIMD LOOP (ZERO BACKTRACKING!) ----
                EmitComputeLimit(limitLoc);
                if (min > 0)
                {
                    _il.Emit(OpCodes.Ldloc, limitLoc);
                    _il.Emit(OpCodes.Ldc_I4, min);
                    _il.Emit(OpCodes.Blt, _lblBacktrack);
                }
                EmitCountRun(limitLoc, countLoc);
                if (min > 0)
                {
                    _il.Emit(OpCodes.Ldloc, countLoc);
                    _il.Emit(OpCodes.Ldc_I4, min);
                    _il.Emit(OpCodes.Blt, _lblBacktrack);
                }
                _il.Emit(OpCodes.Ldloc, _pos);
                _il.Emit(OpCodes.Ldloc, countLoc);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Stloc, _pos);
                return true;
            }

            if (qtype == QuantifierType.Greedy)
            {
                // ---- GREEDY SIMD LOOP (with UntilChar or FollowBits pruning!) ----
                EmitComputeLimit(limitLoc);
                if (min > 0)
                {
                    _il.Emit(OpCodes.Ldloc, limitLoc);
                    _il.Emit(OpCodes.Ldc_I4, min);
                    _il.Emit(OpCodes.Blt, _lblBacktrack);
                }
                EmitCountRun(limitLoc, countLoc);
                if (min > 0)
                {
                    _il.Emit(OpCodes.Ldloc, countLoc);
                    _il.Emit(OpCodes.Ldc_I4, min);
                    _il.Emit(OpCodes.Blt, _lblBacktrack);
                }

                var minPosLoc = _il.DeclareLocal(typeof(int));
                var maxPosLoc = _il.DeclareLocal(typeof(int));
                var lblAfterLoop = _il.DefineLabel();

                // minPos = pos + min; maxPos = pos + count;
                _il.Emit(OpCodes.Ldloc, _pos);
                if (min > 0) { _il.Emit(OpCodes.Ldc_I4, min); _il.Emit(OpCodes.Add); }
                _il.Emit(OpCodes.Stloc, minPosLoc);

                _il.Emit(OpCodes.Ldloc, _pos);
                _il.Emit(OpCodes.Ldloc, countLoc);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Stloc, maxPosLoc);

                if (stopChar >= 0)
                {
                    // Greedy UntilChar: find LAST occurrence of stopChar in [minPos .. Math.Min(maxPos, textLen - 1)]!
                    // (Because continuation MUST start with stopChar!)
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldloc, minPosLoc);
                    _il.Emit(OpCodes.Ldloc, maxPosLoc);
                    _il.Emit(OpCodes.Ldc_I4, stopChar);
                    _il.Emit(OpCodes.Call, s_findCharReverseInRange);
                    _il.Emit(OpCodes.Stloc, _pos);
                    _il.Emit(OpCodes.Ldloc, _pos);
                    _il.Emit(OpCodes.Ldc_I4_0);
                    _il.Emit(OpCodes.Blt, _lblBacktrack);

                    // Push backtrack only if pos > minPos
                    var lblNoPush = _il.DefineLabel();
                    _il.Emit(OpCodes.Ldloc, _pos);
                    _il.Emit(OpCodes.Ldloc, minPosLoc);
                    _il.Emit(OpCodes.Ble_S, lblNoPush);

                    int btId = 0;
                    btId = RegisterBtHandler(() =>
                    {
                        var curMax = _il.DeclareLocal(typeof(int));
                        var curMin = _il.DeclareLocal(typeof(int));
                        EmitPopBtToLocal(curMax);
                        EmitPopBtToLocal(curMin);
                        if (_usesKeep) EmitPopBtToLocal(_keepPos!);

                        // Find previous stopChar in [curMin .. curMax - 1]
                        _il.Emit(OpCodes.Ldarg_0);
                        _il.Emit(OpCodes.Ldarg_1);
                        _il.Emit(OpCodes.Ldloc, curMin);
                        _il.Emit(OpCodes.Ldloc, curMax);
                        _il.Emit(OpCodes.Ldc_I4_1);
                        _il.Emit(OpCodes.Sub);
                        _il.Emit(OpCodes.Ldc_I4, stopChar);
                        _il.Emit(OpCodes.Call, s_findCharReverseInRange);
                        _il.Emit(OpCodes.Stloc, _pos);
                        _il.Emit(OpCodes.Ldloc, _pos);
                        _il.Emit(OpCodes.Ldc_I4_0);
                        _il.Emit(OpCodes.Blt, _lblBacktrack);

                        var lblNoRepush = _il.DefineLabel();
                        _il.Emit(OpCodes.Ldloc, _pos);
                        _il.Emit(OpCodes.Ldloc, curMin);
                        _il.Emit(OpCodes.Ble_S, lblNoRepush);
                        if (_usesKeep) EmitPushBt4(_keepPos!, curMin, _pos, btId);
                        else EmitPushBt3(curMin, _pos, btId);
                        _il.MarkLabel(lblNoRepush);
                        _il.Emit(OpCodes.Br, lblAfterLoop);
                    });

                    if (_usesKeep) EmitPushBt4(_keepPos!, minPosLoc, _pos, btId);
                    else EmitPushBt3(minPosLoc, _pos, btId);
                    _il.MarkLabel(lblNoPush);
                    _il.MarkLabel(lblAfterLoop);
                    return true;
                }

                // General Greedy Run with optional FollowBits pruning!
                _il.Emit(OpCodes.Ldloc, maxPosLoc);
                _il.Emit(OpCodes.Stloc, _pos);

                int followIdx = !followBits.IsAny ? AddStartBits(followBits) : -1;

                var lblSkipPush = _il.DefineLabel();
                _il.Emit(OpCodes.Ldloc, _pos);
                _il.Emit(OpCodes.Ldloc, minPosLoc);
                _il.Emit(OpCodes.Ble_S, lblSkipPush);

                int btRunId = 0;
                btRunId = RegisterBtHandler(() =>
                {
                    var curPos = _il.DeclareLocal(typeof(int));
                    var curMin = _il.DeclareLocal(typeof(int));
                    EmitPopBtToLocal(curPos);
                    EmitPopBtToLocal(curMin);
                    if (_usesKeep) EmitPopBtToLocal(_keepPos!);

                    var lblStepLoop = _il.DefineLabel();
                    _il.MarkLabel(lblStepLoop);
                    // curPos--
                    _il.Emit(OpCodes.Ldloc, curPos);
                    _il.Emit(OpCodes.Ldc_I4_1);
                    _il.Emit(OpCodes.Sub);
                    _il.Emit(OpCodes.Dup);
                    _il.Emit(OpCodes.Stloc, curPos);
                    _il.Emit(OpCodes.Ldloc, curMin);
                    _il.Emit(OpCodes.Blt, _lblBacktrack);

                    if (followIdx >= 0)
                    {
                        _il.Emit(OpCodes.Ldarg_S, (byte)ArgRes);
                        _il.Emit(OpCodes.Ldfld, s_resStartBitsArr);
                        _il.Emit(OpCodes.Ldc_I4, followIdx);
                        _il.Emit(OpCodes.Ldelema, typeof(StartBits));
                        _il.Emit(OpCodes.Ldarg_0);
                        _il.Emit(OpCodes.Ldarg_1);
                        _il.Emit(OpCodes.Ldloc, curPos);
                        _il.Emit(OpCodes.Call, s_canStartWith);
                        _il.Emit(OpCodes.Brfalse_S, lblStepLoop);
                    }

                    _il.Emit(OpCodes.Ldloc, curPos);
                    _il.Emit(OpCodes.Stloc, _pos);

                    var lblNoRepush = _il.DefineLabel();
                    _il.Emit(OpCodes.Ldloc, curPos);
                    _il.Emit(OpCodes.Ldloc, curMin);
                    _il.Emit(OpCodes.Ble_S, lblNoRepush);
                    if (_usesKeep) EmitPushBt4(_keepPos!, curMin, curPos, btRunId);
                    else EmitPushBt3(curMin, curPos, btRunId);
                    _il.MarkLabel(lblNoRepush);
                    _il.Emit(OpCodes.Br, lblAfterLoop);
                });

                if (_usesKeep) EmitPushBt4(_keepPos!, minPosLoc, _pos, btRunId);
                else EmitPushBt3(minPosLoc, _pos, btRunId);

                _il.MarkLabel(lblSkipPush);
                _il.MarkLabel(lblAfterLoop);
                return true;
            }
            else
            {
                // ---- LAZY (NON-GREEDY) SIMD LOOP (with UntilChar jump!) ----
                EmitComputeLimit(limitLoc);
                if (min > 0)
                {
                    _il.Emit(OpCodes.Ldloc, limitLoc);
                    _il.Emit(OpCodes.Ldc_I4, min);
                    _il.Emit(OpCodes.Blt, _lblBacktrack);
                }
                EmitCountRun(limitLoc, countLoc);
                if (min > 0)
                {
                    _il.Emit(OpCodes.Ldloc, countLoc);
                    _il.Emit(OpCodes.Ldc_I4, min);
                    _il.Emit(OpCodes.Blt, _lblBacktrack);
                }

                var maxPosLoc = _il.DeclareLocal(typeof(int));
                var lblAfterLazy = _il.DefineLabel();

                // maxPos = pos + count; pos = pos + min;
                _il.Emit(OpCodes.Ldloc, _pos);
                _il.Emit(OpCodes.Ldloc, countLoc);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Stloc, maxPosLoc);
                if (min > 0) EmitAdvancePos(min);

                if (stopChar >= 0)
                {
                    // Jump directly to FIRST stopChar in [pos .. maxPos]!
                    _il.Emit(OpCodes.Ldarg_0);
                    _il.Emit(OpCodes.Ldarg_1);
                    _il.Emit(OpCodes.Ldloc, _pos);
                    _il.Emit(OpCodes.Ldloc, maxPosLoc);
                    _il.Emit(OpCodes.Ldc_I4, stopChar);
                    _il.Emit(OpCodes.Call, s_findCharInRange);
                    _il.Emit(OpCodes.Stloc, _pos);
                    _il.Emit(OpCodes.Ldloc, _pos);
                    _il.Emit(OpCodes.Ldc_I4_0);
                    _il.Emit(OpCodes.Blt, _lblBacktrack);

                    var lblNoPush = _il.DefineLabel();
                    _il.Emit(OpCodes.Ldloc, _pos);
                    _il.Emit(OpCodes.Ldloc, maxPosLoc);
                    _il.Emit(OpCodes.Bge_S, lblNoPush);

                    int btId = 0;
                    btId = RegisterBtHandler(() =>
                    {
                        var curPos = _il.DeclareLocal(typeof(int));
                        var curMax = _il.DeclareLocal(typeof(int));
                        EmitPopBtToLocal(curPos);
                        EmitPopBtToLocal(curMax);
                        if (_usesKeep) EmitPopBtToLocal(_keepPos!);

                        _il.Emit(OpCodes.Ldarg_0);
                        _il.Emit(OpCodes.Ldarg_1);
                        _il.Emit(OpCodes.Ldloc, curPos);
                        _il.Emit(OpCodes.Ldc_I4_1);
                        _il.Emit(OpCodes.Add);
                        _il.Emit(OpCodes.Ldloc, curMax);
                        _il.Emit(OpCodes.Ldc_I4, stopChar);
                        _il.Emit(OpCodes.Call, s_findCharInRange);
                        _il.Emit(OpCodes.Stloc, _pos);
                        _il.Emit(OpCodes.Ldloc, _pos);
                        _il.Emit(OpCodes.Ldc_I4_0);
                        _il.Emit(OpCodes.Blt, _lblBacktrack);

                        var lblNoRepush = _il.DefineLabel();
                        _il.Emit(OpCodes.Ldloc, _pos);
                        _il.Emit(OpCodes.Ldloc, curMax);
                        _il.Emit(OpCodes.Bge_S, lblNoRepush);
                        if (_usesKeep) EmitPushBt4(_keepPos!, curMax, _pos, btId);
                        else EmitPushBt3(curMax, _pos, btId);
                        _il.MarkLabel(lblNoRepush);
                        _il.Emit(OpCodes.Br, lblAfterLazy);
                    });

                    if (_usesKeep) EmitPushBt4(_keepPos!, maxPosLoc, _pos, btId);
                    else EmitPushBt3(maxPosLoc, _pos, btId);
                    _il.MarkLabel(lblNoPush);
                    _il.MarkLabel(lblAfterLazy);
                    return true;
                }

                // General Lazy Run: push backtrack if pos < maxPos
                var lblSkipLazy = _il.DefineLabel();
                _il.Emit(OpCodes.Ldloc, _pos);
                _il.Emit(OpCodes.Ldloc, maxPosLoc);
                _il.Emit(OpCodes.Bge_S, lblSkipLazy);

                int btLazyId = 0;
                btLazyId = RegisterBtHandler(() =>
                {
                    var curPos = _il.DeclareLocal(typeof(int));
                    var curMax = _il.DeclareLocal(typeof(int));
                    EmitPopBtToLocal(curPos);
                    EmitPopBtToLocal(curMax);
                    if (_usesKeep) EmitPopBtToLocal(_keepPos!);

                    _il.Emit(OpCodes.Ldloc, curPos);
                    _il.Emit(OpCodes.Ldc_I4_1);
                    _il.Emit(OpCodes.Add);
                    _il.Emit(OpCodes.Stloc, _pos);

                    var lblNoRepush = _il.DefineLabel();
                    _il.Emit(OpCodes.Ldloc, _pos);
                    _il.Emit(OpCodes.Ldloc, curMax);
                    _il.Emit(OpCodes.Bge_S, lblNoRepush);
                    if (_usesKeep) EmitPushBt4(_keepPos!, curMax, _pos, btLazyId);
                    else EmitPushBt3(curMax, _pos, btLazyId);
                    _il.MarkLabel(lblNoRepush);
                    _il.Emit(OpCodes.Br, lblAfterLazy);
                });

                if (_usesKeep) EmitPushBt4(_keepPos!, maxPosLoc, _pos, btLazyId);
                else EmitPushBt3(maxPosLoc, _pos, btLazyId);
                _il.MarkLabel(lblSkipLazy);
                _il.MarkLabel(lblAfterLazy);
                return true;
            }
        }

        private bool EmitDisjointAltLoop(CharClassNode cc0, CharClassNode b1First, CharClassNode b1Second, int min, int capIdx)
        {
            // Fast tight native loop for `(?:[^"\\]|\\.)*` with ZERO backtracking!
            var c0Comp = cc0.GetCompiled();
            var f1Comp = b1First.GetCompiled();
            var s2Comp = b1Second.GetCompiled();

            var countLoc = _il.DeclareLocal(typeof(int));
            var lastStartLoc = capIdx > 0 ? _il.DeclareLocal(typeof(int)) : null;
            var lblLoop = _il.DefineLabel();
            var lblTryB1 = _il.DefineLabel();
            var lblDone = _il.DefineLabel();

            _il.Emit(OpCodes.Ldc_I4_0);
            _il.Emit(OpCodes.Stloc, countLoc);
            if (lastStartLoc is not null)
            {
                _il.Emit(OpCodes.Ldc_I4_M1);
                _il.Emit(OpCodes.Stloc, lastStartLoc);
            }

            _il.MarkLabel(lblLoop);
            _il.Emit(OpCodes.Ldloc, _pos);
            _il.Emit(OpCodes.Ldarg_1);
            _il.Emit(OpCodes.Bge, lblDone);

            EmitLoadCharAtPos(0);
            _il.Emit(OpCodes.Stloc, _tmpChar);
            if (!c0Comp.CanStepBmpFast || !f1Comp.CanStepBmpFast)
                EmitSurrogateGuard(_tmpChar);

            // Try branch 0 (e.g. [^"\\]): if matches, advance 1 (and if no cap, fast-skip inner run!)
            EmitCharClassTestOnLocal(_tmpChar, cc0, c0Comp, lblTryB1);
            if (lastStartLoc is not null)
            {
                _il.Emit(OpCodes.Ldloc, _pos);
                _il.Emit(OpCodes.Stloc, lastStartLoc);
            }
            EmitAdvancePos(1);
            _il.Emit(OpCodes.Ldloc, countLoc);
            _il.Emit(OpCodes.Ldc_I4_1);
            _il.Emit(OpCodes.Add);
            _il.Emit(OpCodes.Stloc, countLoc);
            _il.Emit(OpCodes.Br, lblLoop);

            // Try branch 1 (e.g. \\.): check b1First at pos, and b1Second at pos + 1
            _il.MarkLabel(lblTryB1);
            EmitCharClassTestOnLocal(_tmpChar, b1First, f1Comp, lblDone);
            _il.Emit(OpCodes.Ldloc, _pos);
            _il.Emit(OpCodes.Ldc_I4_1);
            _il.Emit(OpCodes.Add);
            _il.Emit(OpCodes.Ldarg_1);
            _il.Emit(OpCodes.Bge, lblDone);

            EmitLoadCharAtPos(1);
            _il.Emit(OpCodes.Stloc, _tmpChar);
            if (!s2Comp.CanStepBmpFast)
                EmitSurrogateGuard(_tmpChar);
            EmitCharClassTestOnLocal(_tmpChar, b1Second, s2Comp, lblDone);

            if (lastStartLoc is not null)
            {
                _il.Emit(OpCodes.Ldloc, _pos);
                _il.Emit(OpCodes.Stloc, lastStartLoc);
            }
            EmitAdvancePos(2);
            _il.Emit(OpCodes.Ldloc, countLoc);
            _il.Emit(OpCodes.Ldc_I4_1);
            _il.Emit(OpCodes.Add);
            _il.Emit(OpCodes.Stloc, countLoc);
            _il.Emit(OpCodes.Br, lblLoop);

            _il.MarkLabel(lblDone);
            if (min > 0)
            {
                _il.Emit(OpCodes.Ldloc, countLoc);
                _il.Emit(OpCodes.Ldc_I4, min);
                _il.Emit(OpCodes.Blt, _lblBacktrack);
            }
            if (lastStartLoc is not null)
            {
                var lblNoCap = _il.DefineLabel();
                _il.Emit(OpCodes.Ldloc, lastStartLoc);
                _il.Emit(OpCodes.Ldc_I4_0);
                _il.Emit(OpCodes.Blt_S, lblNoCap);
                EmitStoreCapLocalGuarded(capIdx * 2, lastStartLoc);
                EmitStoreCapLocalGuarded(capIdx * 2 + 1, _pos);
                _il.MarkLabel(lblNoCap);
            }
            return true;
        }

        private bool EmitOptional(OnigNode body, QuantifierType qtype, StartBits follow)
        {
            var lblDone = _il.DefineLabel();
            if (qtype == QuantifierType.Possessive)
            {
                var savedPos = _il.DeclareLocal(typeof(int));
                var savedBtSp = _il.DeclareLocal(typeof(int));
                var savedKeep = _usesKeep ? _il.DeclareLocal(typeof(int)) : null;

                _il.Emit(OpCodes.Ldloc, _pos);
                _il.Emit(OpCodes.Stloc, savedPos);
                if (_usesKeep) { _il.Emit(OpCodes.Ldloc, _keepPos!); _il.Emit(OpCodes.Stloc, savedKeep!); }

                if (_needsBacktrack)
                {
                    _il.Emit(OpCodes.Ldloc, _btSp!);
                    _il.Emit(OpCodes.Stloc, savedBtSp);

                    int btId = 0;
                    btId = RegisterBtHandler(() =>
                    {
                        EmitPopBtToLocal(_pos);
                        if (_usesKeep) EmitPopBtToLocal(_keepPos!);
                        _il.Emit(OpCodes.Br, lblDone);
                    });

                    if (_usesKeep) EmitPushBt3(_keepPos!, _pos, btId);
                    else EmitPushBt2(_pos, btId);

                    if (!EmitNode(body, insideBacktrackable: true, follow)) return false;

                    // Commit atomic optional: restore btSp to before optional!
                    _il.Emit(OpCodes.Ldloc, savedBtSp);
                    _il.Emit(OpCodes.Stloc, _btSp!);
                    _il.MarkLabel(lblDone);
                    return true;
                }
                else
                {
                    return false;
                }
            }

            if (qtype == QuantifierType.Greedy)
            {
                var bBits = OnigAnalyzer.ComputeBits(body);
                if (!bBits.IsAny)
                    EmitStartBitsCheck(bBits, lblDone);

                int btId = RegisterBtHandler(() =>
                {
                    EmitPopBtToLocal(_pos);
                    if (_usesKeep) EmitPopBtToLocal(_keepPos!);
                    _il.Emit(OpCodes.Br, lblDone);
                });

                // Only push skip choice if current char CAN start follow!
                if (!follow.IsAny)
                {
                    var lblSkipPush = _il.DefineLabel();
                    EmitStartBitsCheck(follow, lblSkipPush);
                    if (_usesKeep) EmitPushBt3(_keepPos!, _pos, btId);
                    else EmitPushBt2(_pos, btId);
                    _il.MarkLabel(lblSkipPush);
                }
                else
                {
                    if (_usesKeep) EmitPushBt3(_keepPos!, _pos, btId);
                    else EmitPushBt2(_pos, btId);
                }

                if (!EmitNode(body, insideBacktrackable: true, follow)) return false;
                _il.MarkLabel(lblDone);
                return true;
            }
            else
            {
                // Lazy optional: try skipping first, on backtrack try body
                var lblBody = _il.DefineLabel();
                int btId = RegisterBtHandler(() =>
                {
                    EmitPopBtToLocal(_pos);
                    if (_usesKeep) EmitPopBtToLocal(_keepPos!);
                    _il.Emit(OpCodes.Br, lblBody);
                });

                if (_usesKeep) EmitPushBt3(_keepPos!, _pos, btId);
                else EmitPushBt2(_pos, btId);
                _il.Emit(OpCodes.Br, lblDone);

                _il.MarkLabel(lblBody);
                if (!EmitNode(body, insideBacktrackable: true, follow)) return false;
                _il.MarkLabel(lblDone);
                return true;
            }
        }

        private bool EmitGeneralLoop(QuantifierNode q, StartBits follow)
        {
            var bodyBits = OnigAnalyzer.ComputeBits(q.Body);
            var bodyFollow = bodyBits.Union(follow) with { Empty = follow.Empty, End = follow.End };
            bool greedy = q.QuantifierType != QuantifierType.NonGreedy;
            bool possessive = q.QuantifierType == QuantifierType.Possessive;
            bool bodyCanEmpty = _usesCalls
                ? ComputeCallAwareMinLength(q.Body, _analyzed.OptimizedRoot, _captureNodes) == 0
                : q.Body.CanMatchEmpty;

            var lblLoopHead = _il.DefineLabel();
            var lblRunBody = _il.DefineLabel();
            var lblExit = _il.DefineLabel();

            // Fast zero-counter path for greedy non-nullable `*` (min == 0, max == ∞, !bodyCanEmpty, !possessive):
            // 100% re-entrant across recursion with ZERO loopBank slots and follow-bit exit pruning!
            if (greedy && !possessive && q.Min == 0 && q.Max == int.MaxValue && !bodyCanEmpty)
            {
                int btExitStar = RegisterBtHandler(() =>
                {
                    EmitPopBtToLocal(_pos);
                    if (_usesKeep) EmitPopBtToLocal(_keepPos!);
                    _il.Emit(OpCodes.Br, lblExit);
                });

                _il.MarkLabel(lblLoopHead);
                if (!bodyBits.IsAny)
                    EmitStartBitsCheck(bodyBits, lblExit);

                // Only push exit backtrack frame if current char CAN start follow!
                if (!follow.IsAny)
                    EmitStartBitsCheck(follow, lblRunBody);

                if (_usesKeep) EmitPushBt3(_keepPos!, _pos, btExitStar);
                else EmitPushBt2(_pos, btExitStar);

                _il.MarkLabel(lblRunBody);
                if (!EmitNode(q.Body, insideBacktrackable: true, bodyFollow)) return false;
                _il.Emit(OpCodes.Br, lblLoopHead);

                _il.MarkLabel(lblExit);
                return true;
            }

            // Re-entrant loopBank path when _usesCalls == true (supports arbitrary recursion depth up to MaxCallDepth!)
            if (_usesCalls)
            {
                var (iterSlot, startSlot) = _loopSlots[q];
                var bankIdxLoc = _il.DeclareLocal(typeof(int));
                var oldValLoc = _il.DeclareLocal(typeof(int));

                // Push initial undo for iterSlot and initialize loopBank[idx] = 0
                if (iterSlot >= 0)
                {
                    EmitComputeLoopBankIndex(iterSlot, bankIdxLoc);
                    _il.Emit(OpCodes.Ldloc, _btLocal!);
                    _il.Emit(OpCodes.Ldloc, bankIdxLoc);
                    _il.Emit(OpCodes.Ldelem_I4);
                    _il.Emit(OpCodes.Stloc, oldValLoc);
                    EmitPushBt3(bankIdxLoc, oldValLoc, _btUndoLoopSlotId);

                    _il.Emit(OpCodes.Ldloc, _btLocal!);
                    _il.Emit(OpCodes.Ldloc, bankIdxLoc);
                    _il.Emit(OpCodes.Ldc_I4_0);
                    _il.Emit(OpCodes.Stelem_I4);
                }

                int btExitId = -1;
                int btBodyId = -1;
                if (greedy)
                {
                    btExitId = RegisterBtHandler(() =>
                    {
                        EmitPopBtToLocal(_pos);
                        if (_usesKeep) EmitPopBtToLocal(_keepPos!);
                        _il.Emit(OpCodes.Br, lblExit);
                    });
                }
                else
                {
                    btBodyId = RegisterBtHandler(() =>
                    {
                        EmitPopBtToLocal(_pos);
                        if (_usesKeep) EmitPopBtToLocal(_keepPos!);
                        _il.Emit(OpCodes.Br, lblRunBody);
                    });
                }

                _il.MarkLabel(lblLoopHead);

                if (iterSlot >= 0)
                {
                    EmitComputeLoopBankIndex(iterSlot, bankIdxLoc);
                    _il.Emit(OpCodes.Ldloc, _btLocal!);
                    _il.Emit(OpCodes.Ldloc, bankIdxLoc);
                    _il.Emit(OpCodes.Ldelem_I4);
                    _il.Emit(OpCodes.Stloc, _tmpInt); // _tmpInt = curIter

                    if (q.Max != int.MaxValue)
                    {
                        _il.Emit(OpCodes.Ldloc, _tmpInt);
                        _il.Emit(OpCodes.Ldc_I4, q.Max);
                        _il.Emit(OpCodes.Bge, lblExit);
                    }

                    if (q.Min > 0)
                    {
                        _il.Emit(OpCodes.Ldloc, _tmpInt);
                        _il.Emit(OpCodes.Ldc_I4, q.Min);
                        _il.Emit(OpCodes.Blt, lblRunBody);
                    }
                }

                if (greedy)
                {
                    if (!bodyBits.IsAny)
                        EmitStartBitsCheck(bodyBits, lblExit);

                    if (!follow.IsAny)
                        EmitStartBitsCheck(follow, lblRunBody);

                    if (_usesKeep) EmitPushBt3(_keepPos!, _pos, btExitId);
                    else EmitPushBt2(_pos, btExitId);
                    _il.Emit(OpCodes.Br, lblRunBody);
                }
                else
                {
                    if (_usesKeep) EmitPushBt3(_keepPos!, _pos, btBodyId);
                    else EmitPushBt2(_pos, btBodyId);
                    _il.Emit(OpCodes.Br, lblExit);
                }

                _il.MarkLabel(lblRunBody);
                if (startSlot >= 0)
                {
                    EmitComputeLoopBankIndex(startSlot, bankIdxLoc);
                    _il.Emit(OpCodes.Ldloc, _btLocal!);
                    _il.Emit(OpCodes.Ldloc, bankIdxLoc);
                    _il.Emit(OpCodes.Ldelem_I4);
                    _il.Emit(OpCodes.Stloc, oldValLoc);
                    EmitPushBt3(bankIdxLoc, oldValLoc, _btUndoLoopSlotId);

                    _il.Emit(OpCodes.Ldloc, _btLocal!);
                    _il.Emit(OpCodes.Ldloc, bankIdxLoc);
                    _il.Emit(OpCodes.Ldloc, _pos);
                    _il.Emit(OpCodes.Stelem_I4);
                }

                if (!EmitNode(q.Body, insideBacktrackable: true, bodyFollow)) return false;

                if (iterSlot >= 0)
                {
                    // For `+` (min == 1, max == ∞, !bodyCanEmpty): saturate iter at 1 so iterations 2..N do ZERO undo pushes!
                    bool saturateAtMin = q.Max == int.MaxValue && q.Min == 1 && !bodyCanEmpty;
                    EmitComputeLoopBankIndex(iterSlot, bankIdxLoc);
                    _il.Emit(OpCodes.Ldloc, _btLocal!);
                    _il.Emit(OpCodes.Ldloc, bankIdxLoc);
                    _il.Emit(OpCodes.Ldelem_I4);
                    _il.Emit(OpCodes.Stloc, oldValLoc);

                    var lblSkipInc = _il.DefineLabel();
                    if (saturateAtMin)
                    {
                        _il.Emit(OpCodes.Ldloc, oldValLoc);
                        _il.Emit(OpCodes.Brtrue, lblSkipInc);
                    }

                    EmitPushBt3(bankIdxLoc, oldValLoc, _btUndoLoopSlotId);
                    _il.Emit(OpCodes.Ldloc, _btLocal!);
                    _il.Emit(OpCodes.Ldloc, bankIdxLoc);
                    _il.Emit(OpCodes.Ldloc, oldValLoc);
                    _il.Emit(OpCodes.Ldc_I4_1);
                    _il.Emit(OpCodes.Add);
                    _il.Emit(OpCodes.Stelem_I4);
                    _il.MarkLabel(lblSkipInc);
                }

                if (startSlot >= 0)
                {
                    // Nullable zero-width progress check
                    var lblProgress = _il.DefineLabel();
                    EmitComputeLoopBankIndex(startSlot, bankIdxLoc);
                    _il.Emit(OpCodes.Ldloc, _pos);
                    _il.Emit(OpCodes.Ldloc, _btLocal!);
                    _il.Emit(OpCodes.Ldloc, bankIdxLoc);
                    _il.Emit(OpCodes.Ldelem_I4);
                    _il.Emit(OpCodes.Bne_Un, lblProgress);
                    if (q.Min > 0 && iterSlot >= 0)
                    {
                        EmitComputeLoopBankIndex(iterSlot, bankIdxLoc);
                        _il.Emit(OpCodes.Ldloc, _btLocal!);
                        _il.Emit(OpCodes.Ldloc, bankIdxLoc);
                        _il.Emit(OpCodes.Ldelem_I4);
                        _il.Emit(OpCodes.Ldc_I4, q.Min);
                        _il.Emit(OpCodes.Blt, lblProgress);
                    }
                    _il.Emit(OpCodes.Br, lblExit);
                    _il.MarkLabel(lblProgress);
                }

                _il.Emit(OpCodes.Br, lblLoopHead);
                _il.MarkLabel(lblExit);
                return true;
            }

            // Standard non-call complex loop (uses fast CPU-register locals!)
            var iterLoc = _il.DeclareLocal(typeof(int));
            var iterStartPos = _il.DeclareLocal(typeof(int));

            var savedBtSp = possessive ? _il.DeclareLocal(typeof(int)) : null;
            if (possessive)
            {
                _il.Emit(OpCodes.Ldloc, _btSp!);
                _il.Emit(OpCodes.Stloc, savedBtSp!);
            }

            _il.Emit(OpCodes.Ldc_I4_0);
            _il.Emit(OpCodes.Stloc, iterLoc);

            int btExitStd = -1;
            int btBodyStd = -1;
            if (greedy)
            {
                btExitStd = RegisterBtHandler(() =>
                {
                    EmitPopBtToLocal(_pos);
                    if (_usesKeep) EmitPopBtToLocal(_keepPos!);
                    _il.Emit(OpCodes.Br, lblExit);
                });
            }
            else
            {
                btBodyStd = RegisterBtHandler(() =>
                {
                    EmitPopBtToLocal(iterLoc);
                    EmitPopBtToLocal(_pos);
                    if (_usesKeep) EmitPopBtToLocal(_keepPos!);
                    _il.Emit(OpCodes.Br, lblRunBody);
                });
            }

            // Register iter-restore undo when body can backtrack and bounds matter
            int btUndoIterStd = -1;
            bool needIterUndo = greedy && !possessive && (q.Min > 0 || q.Max != int.MaxValue);
            if (needIterUndo)
            {
                btUndoIterStd = RegisterBtHandler(() =>
                {
                    EmitPopBtToLocal(iterLoc);
                    _il.Emit(OpCodes.Br, _lblBacktrack);
                });
            }

            _il.MarkLabel(lblLoopHead);
            if (q.Max != int.MaxValue)
            {
                _il.Emit(OpCodes.Ldloc, iterLoc);
                _il.Emit(OpCodes.Ldc_I4, q.Max);
                _il.Emit(OpCodes.Bge, lblExit);
            }

            if (q.Min > 0)
            {
                _il.Emit(OpCodes.Ldloc, iterLoc);
                _il.Emit(OpCodes.Ldc_I4, q.Min);
                _il.Emit(OpCodes.Blt, lblRunBody);
            }

            if (greedy)
            {
                if (!bodyBits.IsAny)
                    EmitStartBitsCheck(bodyBits, lblExit);

                if (!possessive && !follow.IsAny)
                    EmitStartBitsCheck(follow, lblRunBody);

                if (_usesKeep) EmitPushBt3(_keepPos!, _pos, btExitStd);
                else EmitPushBt2(_pos, btExitStd);
                _il.Emit(OpCodes.Br, lblRunBody);
            }
            else
            {
                if (_usesKeep) EmitPushBt4(_keepPos!, _pos, iterLoc, btBodyStd);
                else EmitPushBt3(_pos, iterLoc, btBodyStd);
                _il.Emit(OpCodes.Br, lblExit);
            }

            _il.MarkLabel(lblRunBody);
            if (q.Body.CanMatchEmpty)
            {
                _il.Emit(OpCodes.Ldloc, _pos);
                _il.Emit(OpCodes.Stloc, iterStartPos);
            }

            if (!EmitNode(q.Body, insideBacktrackable: true, bodyFollow)) return false;

            if (needIterUndo)
            {
                bool sat = q.Max == int.MaxValue && q.Min == 1 && !q.Body.CanMatchEmpty;
                var lblSkipStdInc = _il.DefineLabel();
                if (sat)
                {
                    _il.Emit(OpCodes.Ldloc, iterLoc);
                    _il.Emit(OpCodes.Brtrue, lblSkipStdInc);
                }
                EmitPushBt2(iterLoc, btUndoIterStd);
                _il.Emit(OpCodes.Ldloc, iterLoc);
                _il.Emit(OpCodes.Ldc_I4_1);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Stloc, iterLoc);
                _il.MarkLabel(lblSkipStdInc);
            }
            else
            {
                _il.Emit(OpCodes.Ldloc, iterLoc);
                _il.Emit(OpCodes.Ldc_I4_1);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Stloc, iterLoc);
            }

            if (q.Body.CanMatchEmpty)
            {
                var lblProgress = _il.DefineLabel();
                _il.Emit(OpCodes.Ldloc, _pos);
                _il.Emit(OpCodes.Ldloc, iterStartPos);
                _il.Emit(OpCodes.Bne_Un, lblProgress);
                if (q.Min > 0)
                {
                    _il.Emit(OpCodes.Ldloc, iterLoc);
                    _il.Emit(OpCodes.Ldc_I4, q.Min);
                    _il.Emit(OpCodes.Blt, lblProgress);
                }
                _il.Emit(OpCodes.Br, lblExit);
                _il.MarkLabel(lblProgress);
            }

            if (possessive)
            {
                _il.Emit(OpCodes.Ldloc, savedBtSp!);
                _il.Emit(OpCodes.Stloc, _btSp!);
            }

            _il.Emit(OpCodes.Br, lblLoopHead);

            _il.MarkLabel(lblExit);
            if (possessive)
            {
                _il.Emit(OpCodes.Ldloc, savedBtSp!);
                _il.Emit(OpCodes.Stloc, _btSp!);
            }
            return true;
        }

        private bool EmitCapture(CaptureNode cap, bool insideBacktrackable, StartBits follow)
        {
            int idx = cap.Index;

            if (_usesCalls)
            {
                bool isCalled = _calledGroups.Contains(idx);
                if (isCalled)
                    _il.MarkLabel(_calleeEntryLabels[idx]);

                // Save old openStarts[idx] on btLocal undo stack, then openStarts[idx] = pos
                _il.Emit(OpCodes.Ldloc, _btLocal!);
                _il.Emit(OpCodes.Ldc_I4, idx);
                _il.Emit(OpCodes.Ldelem_I4);
                _il.Emit(OpCodes.Stloc, _tmpInt);
                _il.Emit(OpCodes.Ldc_I4, idx);
                _il.Emit(OpCodes.Stloc, _tmpInt2);
                EmitPushBt3(_tmpInt2, _tmpInt, _btUndoOpenId);

                _il.Emit(OpCodes.Ldloc, _btLocal!);
                _il.Emit(OpCodes.Ldc_I4, idx);
                _il.Emit(OpCodes.Ldloc, _pos);
                _il.Emit(OpCodes.Stelem_I4);

                // Inside a called group, caller's follow set is unknown -> pass StartBits.Any!
                if (!EmitNode(cap.Body, insideBacktrackable: true, isCalled ? StartBits.Any : follow))
                    return false;

                // Close capture AFTER body: read CURRENT pCaps[2*idx..2*idx+1] for exact recursive capture undo!
                var lblNullCapsC = _il.DefineLabel();
                var lblAfterSaveC = _il.DefineLabel();
                _il.Emit(OpCodes.Ldarg_S, (byte)ArgPCaps);
                _il.Emit(OpCodes.Ldc_I4_0);
                _il.Emit(OpCodes.Conv_U);
                _il.Emit(OpCodes.Beq_S, lblNullCapsC);

                EmitLoadCapToLocal(idx * 2, _tmpInt);
                EmitLoadCapToLocal(idx * 2 + 1, _tmpInt2);
                _il.Emit(OpCodes.Br_S, lblAfterSaveC);

                _il.MarkLabel(lblNullCapsC);
                _il.Emit(OpCodes.Ldc_I4_M1);
                _il.Emit(OpCodes.Stloc, _tmpInt);
                _il.Emit(OpCodes.Ldc_I4_M1);
                _il.Emit(OpCodes.Stloc, _tmpInt2);
                _il.MarkLabel(lblAfterSaveC);

                int btUndoCapC = RegisterBtHandler(() =>
                {
                    var uEnd = _il.DeclareLocal(typeof(int));
                    var uStart = _il.DeclareLocal(typeof(int));
                    EmitPopBtToLocal(uEnd);
                    EmitPopBtToLocal(uStart);
                    EmitStoreCapLocalGuarded(idx * 2, uStart);
                    EmitStoreCapLocalGuarded(idx * 2 + 1, uEnd);
                    _il.Emit(OpCodes.Br, _lblBacktrack);
                });

                EmitPushBt3(_tmpInt, _tmpInt2, btUndoCapC);

                // Store cap[2*idx] = openStarts[idx] (_btLocal[idx]), cap[2*idx + 1] = pos
                _il.Emit(OpCodes.Ldloc, _btLocal!);
                _il.Emit(OpCodes.Ldc_I4, idx);
                _il.Emit(OpCodes.Ldelem_I4);
                _il.Emit(OpCodes.Stloc, _tmpInt);
                EmitStoreCapLocalGuarded(idx * 2, _tmpInt);
                EmitStoreCapLocalGuarded(idx * 2 + 1, _pos);

                if (isCalled)
                    EmitRetIfCalled(idx);

                return true;
            }

            var startLoc = _il.DeclareLocal(typeof(int));
            _il.Emit(OpCodes.Ldloc, _pos);
            _il.Emit(OpCodes.Stloc, startLoc);

            if (_needsBacktrack && insideBacktrackable)
            {
                if (!EmitNode(cap.Body, insideBacktrackable: true, follow)) return false;

                // Read current cap values AFTER body (exact LIFO undo even inside non-nullable loops!)
                var lblNullCaps = _il.DefineLabel();
                var lblAfterSave = _il.DefineLabel();
                _il.Emit(OpCodes.Ldarg_S, (byte)ArgPCaps);
                _il.Emit(OpCodes.Ldc_I4_0);
                _il.Emit(OpCodes.Conv_U);
                _il.Emit(OpCodes.Beq_S, lblNullCaps);

                EmitLoadCapToLocal(idx * 2, _tmpInt);
                EmitLoadCapToLocal(idx * 2 + 1, _tmpInt2);
                _il.Emit(OpCodes.Br_S, lblAfterSave);

                _il.MarkLabel(lblNullCaps);
                _il.Emit(OpCodes.Ldc_I4_M1);
                _il.Emit(OpCodes.Stloc, _tmpInt);
                _il.Emit(OpCodes.Ldc_I4_M1);
                _il.Emit(OpCodes.Stloc, _tmpInt2);
                _il.MarkLabel(lblAfterSave);

                int btUndoId = RegisterBtHandler(() =>
                {
                    var uEnd = _il.DeclareLocal(typeof(int));
                    var uStart = _il.DeclareLocal(typeof(int));
                    EmitPopBtToLocal(uEnd);
                    EmitPopBtToLocal(uStart);
                    EmitStoreCapLocalGuarded(idx * 2, uStart);
                    EmitStoreCapLocalGuarded(idx * 2 + 1, uEnd);
                    _il.Emit(OpCodes.Br, _lblBacktrack);
                });

                EmitPushBt3(_tmpInt, _tmpInt2, btUndoId);
                EmitStoreCapLocalGuarded(idx * 2, startLoc);
                EmitStoreCapLocalGuarded(idx * 2 + 1, _pos);
                return true;
            }
            else
            {
                if (!EmitNode(cap.Body, insideBacktrackable, follow)) return false;
                EmitStoreCapLocalGuarded(idx * 2, startLoc);
                EmitStoreCapLocalGuarded(idx * 2 + 1, _pos);
                return true;
            }
        }

        private bool EmitCall(CallNode call)
        {
            int targetGroup = call.TargetGroup;
            if (!_calleeEntryLabels.TryGetValue(targetGroup, out var entryLbl))
                return false;
            var (retId, afterLbl) = _callSiteMap[call];
            int[] saves = _callSaves[targetGroup];

            // Oniguruma MaxCallDepth guard (matches BytecodeInterpreter: depth >= MaxCallDepth - 1 -> backtrack)
            _il.Emit(OpCodes.Ldloc, _callDepth!);
            _il.Emit(OpCodes.Ldc_I4, BytecodeProgram.MaxCallDepth - 1);
            _il.Emit(OpCodes.Bge, _lblBacktrack);

            // Compute frameIdx = _callFramesBase + _callDepth * _frameStride (into _tmpInt)
            EmitComputeCallFrameIndex(_callDepth!, _tmpInt);

            // callFrames[frameIdx + 0] = targetGroup
            _il.Emit(OpCodes.Ldloc, _btLocal!);
            _il.Emit(OpCodes.Ldloc, _tmpInt);
            _il.Emit(OpCodes.Ldc_I4, targetGroup);
            _il.Emit(OpCodes.Stelem_I4);

            // callFrames[frameIdx + 1] = retId
            _il.Emit(OpCodes.Ldloc, _btLocal!);
            _il.Emit(OpCodes.Ldloc, _tmpInt);
            _il.Emit(OpCodes.Ldc_I4_1);
            _il.Emit(OpCodes.Add);
            _il.Emit(OpCodes.Ldc_I4, retId);
            _il.Emit(OpCodes.Stelem_I4);

            // Save openStarts[saves[k]] into callFrames[frameIdx + 2 + k]
            for (int k = 0; k < saves.Length; k++)
            {
                _il.Emit(OpCodes.Ldloc, _btLocal!);
                _il.Emit(OpCodes.Ldloc, _tmpInt);
                _il.Emit(OpCodes.Ldc_I4, 2 + k);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Ldloc, _btLocal!);
                _il.Emit(OpCodes.Ldc_I4, saves[k]);
                _il.Emit(OpCodes.Ldelem_I4);
                _il.Emit(OpCodes.Stelem_I4);
            }

            // _callDepth++
            _il.Emit(OpCodes.Ldloc, _callDepth!);
            _il.Emit(OpCodes.Ldc_I4_1);
            _il.Emit(OpCodes.Add);
            _il.Emit(OpCodes.Stloc, _callDepth!);

            // Push call-entry undo handler so failure inside callee decrements _callDepth!
            EmitPushBt1(_btUndoCallEntryId);

            // Jump to callee entry!
            _il.Emit(OpCodes.Br, entryLbl);

            // Callee returns here via RetIfCalled!
            _il.MarkLabel(afterLbl);
            return true;
        }

        private void EmitRetIfCalled(int groupId)
        {
            var retLabels = _returnLabelsByGroup[groupId];
            if (retLabels.Count == 0) return;

            int[] saves = _callSaves[groupId];
            int btUndoRetId = _btUndoCallRetIds[groupId];
            var lblFallthrough = _il.DefineLabel();

            // Check: _callDepth > 0 && callFrames[(_callDepth - 1) * _frameStride] == groupId
            _il.Emit(OpCodes.Ldloc, _callDepth!);
            _il.Emit(OpCodes.Ldc_I4_0);
            _il.Emit(OpCodes.Ble, lblFallthrough);

            // _tmpInt = _callFramesBase + (_callDepth - 1) * _frameStride
            _il.Emit(OpCodes.Ldloc, _callDepth!);
            _il.Emit(OpCodes.Ldc_I4_1);
            _il.Emit(OpCodes.Sub);
            _il.Emit(OpCodes.Stloc, _tmpInt2);
            EmitComputeCallFrameIndex(_tmpInt2, _tmpInt);

            _il.Emit(OpCodes.Ldloc, _btLocal!);
            _il.Emit(OpCodes.Ldloc, _tmpInt);
            _il.Emit(OpCodes.Ldelem_I4);
            _il.Emit(OpCodes.Ldc_I4, groupId);
            _il.Emit(OpCodes.Bne_Un, lblFallthrough);

            // It's an active call to groupId! Decrement _callDepth (= _tmpInt2)
            _il.Emit(OpCodes.Ldloc, _tmpInt2);
            _il.Emit(OpCodes.Stloc, _callDepth!);

            // Ensure bt capacity for [retId, (saved_k, cur_k)*, btUndoRetId] BEFORE pushing!
            int pushWords = 2 + saves.Length * 2;
            EmitEnsureBtCapacity(pushWords);

            // Load retId into _tmpInt2
            _il.Emit(OpCodes.Ldloc, _btLocal!);
            _il.Emit(OpCodes.Ldloc, _tmpInt);
            _il.Emit(OpCodes.Ldc_I4_1);
            _il.Emit(OpCodes.Add);
            _il.Emit(OpCodes.Ldelem_I4);
            _il.Emit(OpCodes.Stloc, _tmpInt2);

            // Push retId at btSp + 0
            _il.Emit(OpCodes.Ldloc, _btLocal!);
            _il.Emit(OpCodes.Ldloc, _btSp!);
            _il.Emit(OpCodes.Ldloc, _tmpInt2);
            _il.Emit(OpCodes.Stelem_I4);

            // For each k: push savedOpen, push curOpen, and restore openStarts[saves[k]] = savedOpen!
            for (int k = 0; k < saves.Length; k++)
            {
                int slotOff = 1 + k * 2;
                // savedOpen -> btLocal[btSp + slotOff]
                _il.Emit(OpCodes.Ldloc, _btLocal!);
                _il.Emit(OpCodes.Ldloc, _btSp!);
                _il.Emit(OpCodes.Ldc_I4, slotOff);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Ldloc, _btLocal!);
                _il.Emit(OpCodes.Ldloc, _tmpInt);
                _il.Emit(OpCodes.Ldc_I4, 2 + k);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Ldelem_I4);
                _il.Emit(OpCodes.Stelem_I4);

                // curOpen -> btLocal[btSp + slotOff + 1]
                _il.Emit(OpCodes.Ldloc, _btLocal!);
                _il.Emit(OpCodes.Ldloc, _btSp!);
                _il.Emit(OpCodes.Ldc_I4, slotOff + 1);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Ldloc, _btLocal!);
                _il.Emit(OpCodes.Ldc_I4, saves[k]);
                _il.Emit(OpCodes.Ldelem_I4);
                _il.Emit(OpCodes.Stelem_I4);

                // Restore openStarts[saves[k]] = savedOpen
                _il.Emit(OpCodes.Ldloc, _btLocal!);
                _il.Emit(OpCodes.Ldc_I4, saves[k]);
                _il.Emit(OpCodes.Ldloc, _btLocal!);
                _il.Emit(OpCodes.Ldloc, _tmpInt);
                _il.Emit(OpCodes.Ldc_I4, 2 + k);
                _il.Emit(OpCodes.Add);
                _il.Emit(OpCodes.Ldelem_I4);
                _il.Emit(OpCodes.Stelem_I4);
            }

            // Push btUndoRetId at btSp + pushWords - 1
            _il.Emit(OpCodes.Ldloc, _btLocal!);
            _il.Emit(OpCodes.Ldloc, _btSp!);
            _il.Emit(OpCodes.Ldc_I4, pushWords - 1);
            _il.Emit(OpCodes.Add);
            _il.Emit(OpCodes.Ldc_I4, btUndoRetId);
            _il.Emit(OpCodes.Stelem_I4);

            // btSp += pushWords
            _il.Emit(OpCodes.Ldloc, _btSp!);
            _il.Emit(OpCodes.Ldc_I4, pushWords);
            _il.Emit(OpCodes.Add);
            _il.Emit(OpCodes.Stloc, _btSp!);

            // Dispatch back to caller!
            if (retLabels.Count == 1)
            {
                _il.Emit(OpCodes.Br, retLabels[0]);
            }
            else
            {
                _il.Emit(OpCodes.Ldloc, _tmpInt2);
                _il.Emit(OpCodes.Switch, retLabels.ToArray());
            }

            _il.MarkLabel(lblFallthrough);
        }

        private bool EmitAtomic(AtomicNode at)
        {
            var savedBtSp = _il.DeclareLocal(typeof(int));
            _il.Emit(OpCodes.Ldloc, _btSp!);
            _il.Emit(OpCodes.Stloc, savedBtSp);

            if (!EmitNode(at.Body, insideBacktrackable: true, StartBits.Any)) return false;

            // Commit atomic group: discard all inner backtrack choices!
            _il.Emit(OpCodes.Ldloc, savedBtSp);
            _il.Emit(OpCodes.Stloc, _btSp!);
            return true;
        }

        private bool EmitLookaround(LookaroundNode la)
        {
            if (TryExtractSimpleLookaround(la, out var kind, out var payload, out int edgesMask))
            {
                switch (kind)
                {
                    case SimpleLookKind.Set:
                        {
                            var cc = (CharClassNode)payload!;
                            var compiledCc = cc.GetCompiled();
                            int tblIdx = AddAsciiTableBytes(compiledCc.AsciiTable);
                            int ccIdx = AddCharClass(compiledCc);

                            var lblSetDone = _il.DefineLabel();
                            var lblSlow = _il.DefineLabel();
                            var lblPass = la.IsPositive ? lblSetDone : _lblBacktrack;
                            var lblFail = la.IsPositive ? _lblBacktrack : lblSetDone;

                            if (la.IsLookbehind)
                            {
                                var lblNotAtStart = _il.DefineLabel();
                                _il.Emit(OpCodes.Ldloc, _pos);
                                _il.Emit(OpCodes.Brtrue_S, lblNotAtStart);
                                _il.Emit(OpCodes.Br, (edgesMask & 1) != 0 ? lblPass : lblFail);
                                _il.MarkLabel(lblNotAtStart);

                                EmitLoadCharAtPos(-1);
                                _il.Emit(OpCodes.Stloc, _tmpChar);

                                if ((edgesMask & 2) != 0)
                                {
                                    var lblNotNl = _il.DefineLabel();
                                    _il.Emit(OpCodes.Ldloc, _tmpChar);
                                    _il.Emit(OpCodes.Ldc_I4, (int)'\n');
                                    _il.Emit(OpCodes.Bne_Un_S, lblNotNl);
                                    _il.Emit(OpCodes.Ldloc, _pos);
                                    _il.Emit(OpCodes.Ldarg_1);
                                    _il.Emit(OpCodes.Blt, lblPass);
                                    _il.MarkLabel(lblNotNl);
                                }
                            }
                            else
                            {
                                var lblNotAtEnd = _il.DefineLabel();
                                _il.Emit(OpCodes.Ldloc, _pos);
                                _il.Emit(OpCodes.Ldarg_1);
                                _il.Emit(OpCodes.Blt_S, lblNotAtEnd);
                                _il.Emit(OpCodes.Br, (edgesMask & 1) != 0 ? lblPass : lblFail);
                                _il.MarkLabel(lblNotAtEnd);

                                EmitLoadCharAtPos(0);
                                _il.Emit(OpCodes.Stloc, _tmpChar);

                                if ((edgesMask & 2) != 0)
                                {
                                    _il.Emit(OpCodes.Ldloc, _tmpChar);
                                    _il.Emit(OpCodes.Ldc_I4, (int)'\n');
                                    _il.Emit(OpCodes.Beq, lblPass);
                                }
                            }

                            _il.Emit(OpCodes.Ldloc, _tmpChar);
                            _il.Emit(OpCodes.Ldc_I4, 128);
                            _il.Emit(OpCodes.Bge_Un_S, lblSlow);

                            _il.Emit(OpCodes.Ldarg_S, (byte)ArgRes);
                            _il.Emit(OpCodes.Ldfld, s_resAsciiTables);
                            _il.Emit(OpCodes.Ldc_I4, tblIdx);
                            _il.Emit(OpCodes.Ldelem_Ref);
                            _il.Emit(OpCodes.Ldloc, _tmpChar);
                            _il.Emit(OpCodes.Ldelem_U1);
                            _il.Emit(la.IsPositive ? OpCodes.Brfalse : OpCodes.Brtrue, _lblBacktrack);
                            _il.Emit(OpCodes.Br, lblSetDone);

                            _il.MarkLabel(lblSlow);
                            _il.Emit(OpCodes.Ldarg_0);
                            _il.Emit(OpCodes.Ldarg_1);
                            _il.Emit(OpCodes.Ldloc, _pos);
                            _il.Emit(la.IsLookbehind ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
                            _il.Emit(OpCodes.Ldarg_S, (byte)ArgRes);
                            _il.Emit(OpCodes.Ldfld, s_resCharClasses);
                            _il.Emit(OpCodes.Ldc_I4, ccIdx);
                            _il.Emit(OpCodes.Ldelem_Ref);
                            _il.Emit(OpCodes.Ldc_I4, edgesMask);
                            _il.Emit(OpCodes.Call, s_evalAssertSet);
                            _il.Emit(OpCodes.Stloc, _tmpInt);
                            _il.Emit(OpCodes.Ldloc, _tmpInt);
                            _il.Emit(OpCodes.Ldc_I4_0);
                            _il.Emit(OpCodes.Blt, _lblFallbackVm);
                            _il.Emit(OpCodes.Ldloc, _tmpInt);
                            if (la.IsPositive)
                                _il.Emit(OpCodes.Brfalse, _lblBacktrack);
                            else
                                _il.Emit(OpCodes.Brtrue, _lblBacktrack);

                            _il.MarkLabel(lblSetDone);
                            return true;
                        }

                    case SimpleLookKind.Literal:
                        {
                            string lit = (string)payload!;
                            int litLen = lit.Length;
                            if (la.IsLookbehind)
                            {
                                var lblCheckOk = _il.DefineLabel();
                                var lblFailLook = la.IsPositive ? _lblBacktrack : lblCheckOk;

                                _il.Emit(OpCodes.Ldloc, _pos);
                                _il.Emit(OpCodes.Ldc_I4, litLen);
                                _il.Emit(OpCodes.Blt, lblFailLook);

                                if (litLen == 1)
                                {
                                    EmitLoadCharAtPos(-1);
                                    _il.Emit(OpCodes.Ldc_I4, (int)lit[0]);
                                    _il.Emit(la.IsPositive ? OpCodes.Bne_Un : OpCodes.Beq, _lblBacktrack);
                                }
                                else
                                {
                                    int litIdx = AddLiteral(lit);
                                    _il.Emit(OpCodes.Ldarg_0);
                                    _il.Emit(OpCodes.Ldloc, _pos);
                                    _il.Emit(OpCodes.Ldc_I4, litLen);
                                    _il.Emit(OpCodes.Sub);
                                    _il.Emit(OpCodes.Ldarg_S, (byte)ArgRes);
                                    _il.Emit(OpCodes.Ldfld, s_resLiterals);
                                    _il.Emit(OpCodes.Ldc_I4, litIdx);
                                    _il.Emit(OpCodes.Ldelem_Ref);
                                    _il.Emit(OpCodes.Call, s_matchLiteral);
                                    _il.Emit(la.IsPositive ? OpCodes.Brfalse : OpCodes.Brtrue, _lblBacktrack);
                                }
                                _il.MarkLabel(lblCheckOk);
                                return true;
                            }
                            else
                            {
                                var lblCheckOk = _il.DefineLabel();
                                var lblFailLook = la.IsPositive ? _lblBacktrack : lblCheckOk;

                                _il.Emit(OpCodes.Ldloc, _pos);
                                _il.Emit(OpCodes.Ldc_I4, litLen);
                                _il.Emit(OpCodes.Add);
                                _il.Emit(OpCodes.Ldarg_1);
                                _il.Emit(OpCodes.Bgt, lblFailLook);

                                if (litLen == 1)
                                {
                                    EmitLoadCharAtPos(0);
                                    _il.Emit(OpCodes.Ldc_I4, (int)lit[0]);
                                    _il.Emit(la.IsPositive ? OpCodes.Bne_Un : OpCodes.Beq, _lblBacktrack);
                                }
                                else
                                {
                                    int litIdx = AddLiteral(lit);
                                    _il.Emit(OpCodes.Ldarg_0);
                                    _il.Emit(OpCodes.Ldloc, _pos);
                                    _il.Emit(OpCodes.Ldarg_S, (byte)ArgRes);
                                    _il.Emit(OpCodes.Ldfld, s_resLiterals);
                                    _il.Emit(OpCodes.Ldc_I4, litIdx);
                                    _il.Emit(OpCodes.Ldelem_Ref);
                                    _il.Emit(OpCodes.Call, s_matchLiteral);
                                    _il.Emit(la.IsPositive ? OpCodes.Brfalse : OpCodes.Brtrue, _lblBacktrack);
                                }
                                _il.MarkLabel(lblCheckOk);
                                return true;
                            }
                        }

                    case SimpleLookKind.LiteralTable:
                        {
                            var tbl = (OnigLiteralTable)payload!;
                            int tblIdx = AddLiteralTable(tbl);
                            _il.Emit(OpCodes.Ldarg_S, (byte)ArgRes);
                            _il.Emit(OpCodes.Ldfld, s_resLiteralTables);
                            _il.Emit(OpCodes.Ldc_I4, tblIdx);
                            _il.Emit(OpCodes.Ldelem_Ref);
                            _il.Emit(OpCodes.Ldarg_0);
                            _il.Emit(OpCodes.Ldarg_1);
                            _il.Emit(OpCodes.Ldloc, _pos);
                            _il.Emit(la.IsLookbehind ? OpCodes.Ldc_I4_1 : OpCodes.Ldc_I4_0);
                            _il.Emit(OpCodes.Call, s_evalAssertLiteralTable);
                            _il.Emit(la.IsPositive ? OpCodes.Brfalse : OpCodes.Brtrue, _lblBacktrack);
                            return true;
                        }
                }
            }

            if (la.IsLookbehind) return false;

            // General lookahead (zero captures inside guaranteed by EligibilityChecker!)
            var savedPos = _il.DeclareLocal(typeof(int));
            var savedBtSp = _il.DeclareLocal(typeof(int));
            var savedKeep = _usesKeep ? _il.DeclareLocal(typeof(int)) : null;
            var lblDone = _il.DefineLabel();

            _il.Emit(OpCodes.Ldloc, _pos);
            _il.Emit(OpCodes.Stloc, savedPos);
            _il.Emit(OpCodes.Ldloc, _btSp!);
            _il.Emit(OpCodes.Stloc, savedBtSp);
            if (_usesKeep) { _il.Emit(OpCodes.Ldloc, _keepPos!); _il.Emit(OpCodes.Stloc, savedKeep!); }

            if (la.IsPositive)
            {
                // Push barrier that restores btSp & propagates failure outward
                int btFailId = RegisterBtHandler(() =>
                {
                    // Body failed completely -> restore keepPos if modified and continue outer backtracking!
                    if (_usesKeep) EmitPopBtToLocal(_keepPos!);
                    _il.Emit(OpCodes.Br, _lblBacktrack);
                });
                if (_usesKeep) EmitPushBt2(_keepPos!, btFailId);
                else EmitPushBt1(btFailId);

                if (!EmitNode(la.Body, insideBacktrackable: true, StartBits.Any)) return false;

                // Positive lookahead matched! Restore pos and btSp (atomic!), keeping any \K set inside!
                _il.Emit(OpCodes.Ldloc, savedPos);
                _il.Emit(OpCodes.Stloc, _pos);
                _il.Emit(OpCodes.Ldloc, savedBtSp);
                _il.Emit(OpCodes.Stloc, _btSp!);
                return true;
            }
            else
            {
                // Negative lookahead: push barrier that SUCCEEDS (restores pos & jumps to lblDone) when body fails!
                int btNegOkId = RegisterBtHandler(() =>
                {
                    EmitPopBtToLocal(_pos);
                    if (_usesKeep) EmitPopBtToLocal(_keepPos!);
                    _il.Emit(OpCodes.Br, lblDone);
                });
                if (_usesKeep) EmitPushBt3(_keepPos!, _pos, btNegOkId);
                else EmitPushBt2(_pos, btNegOkId);

                if (!EmitNode(la.Body, insideBacktrackable: true, StartBits.Any)) return false;

                // Body matched -> Negative lookahead FAILS! Restore btSp to BEFORE barrier and backtrack!
                _il.Emit(OpCodes.Ldloc, savedBtSp);
                _il.Emit(OpCodes.Stloc, _btSp!);
                _il.Emit(OpCodes.Br, _lblBacktrack);

                _il.MarkLabel(lblDone);
                return true;
            }
        }

        private bool EmitBackReference(BackReferenceNode br)
        {
            int g = br.CaptureIndices[0];
            _il.Emit(OpCodes.Ldarg_0);
            _il.Emit(OpCodes.Ldarg_1);
            _il.Emit(OpCodes.Ldloc, _pos);
            _il.Emit(OpCodes.Ldarg_S, (byte)ArgPCaps);
            _il.Emit(OpCodes.Ldc_I4, g);
            _il.Emit(OpCodes.Call, s_matchBackRef);
            _il.Emit(OpCodes.Stloc, _tmpInt);
            _il.Emit(OpCodes.Ldloc, _tmpInt);
            _il.Emit(OpCodes.Ldc_I4_0);
            _il.Emit(OpCodes.Blt, _lblBacktrack);
            _il.Emit(OpCodes.Ldloc, _pos);
            _il.Emit(OpCodes.Ldloc, _tmpInt);
            _il.Emit(OpCodes.Add);
            _il.Emit(OpCodes.Stloc, _pos);
            return true;
        }

        // ---- Low-level IL Helpers ----

        private void EmitLoadPtrAtPos(int delta)
        {
            _il.Emit(OpCodes.Ldarg_0); // char* pText
            _il.Emit(OpCodes.Ldloc, _pos);
            if (delta != 0)
            {
                _il.Emit(OpCodes.Ldc_I4, delta);
                _il.Emit(OpCodes.Add);
            }
            _il.Emit(OpCodes.Conv_I);
            _il.Emit(OpCodes.Ldc_I4_1);
            _il.Emit(OpCodes.Shl);
            _il.Emit(OpCodes.Add);
        }

        private void EmitLoadCharAtPos(int delta)
        {
            EmitLoadPtrAtPos(delta);
            _il.Emit(OpCodes.Ldind_U2);
        }

        private void EmitAdvancePos(int delta)
        {
            if (delta == 0) return;
            _il.Emit(OpCodes.Ldloc, _pos);
            _il.Emit(OpCodes.Ldc_I4, delta);
            _il.Emit(OpCodes.Add);
            _il.Emit(OpCodes.Stloc, _pos);
        }

        private void EmitStoreCapConst(int slot, int value)
        {
            _il.Emit(OpCodes.Ldarg_S, (byte)ArgPCaps);
            if (slot != 0)
            {
                _il.Emit(OpCodes.Ldc_I4, slot * 4);
                _il.Emit(OpCodes.Conv_I);
                _il.Emit(OpCodes.Add);
            }
            _il.Emit(OpCodes.Ldc_I4, value);
            _il.Emit(OpCodes.Stind_I4);
        }

        private void EmitStoreCapLocal(int slot, LocalBuilder valueLoc)
        {
            _il.Emit(OpCodes.Ldarg_S, (byte)ArgPCaps);
            if (slot != 0)
            {
                _il.Emit(OpCodes.Ldc_I4, slot * 4);
                _il.Emit(OpCodes.Conv_I);
                _il.Emit(OpCodes.Add);
            }
            _il.Emit(OpCodes.Ldloc, valueLoc);
            _il.Emit(OpCodes.Stind_I4);
        }

        private void EmitStoreCapLocalGuarded(int slot, LocalBuilder valueLoc)
        {
            var lblSkip = _il.DefineLabel();
            _il.Emit(OpCodes.Ldarg_S, (byte)ArgPCaps);
            _il.Emit(OpCodes.Ldc_I4_0);
            _il.Emit(OpCodes.Conv_U);
            _il.Emit(OpCodes.Beq_S, lblSkip);
            EmitStoreCapLocal(slot, valueLoc);
            _il.MarkLabel(lblSkip);
        }

        private void EmitLoadCapToLocal(int slot, LocalBuilder destLoc)
        {
            _il.Emit(OpCodes.Ldarg_S, (byte)ArgPCaps);
            if (slot != 0)
            {
                _il.Emit(OpCodes.Ldc_I4, slot * 4);
                _il.Emit(OpCodes.Conv_I);
                _il.Emit(OpCodes.Add);
            }
            _il.Emit(OpCodes.Ldind_I4);
            _il.Emit(OpCodes.Stloc, destLoc);
        }

        private void EmitEnsureBtCapacity(int extra)
        {
            var lblOk = _il.DefineLabel();
            _il.Emit(OpCodes.Ldloc, _btSp!);
            _il.Emit(OpCodes.Ldc_I4, extra);
            _il.Emit(OpCodes.Add);
            _il.Emit(OpCodes.Ldloc, _btLocal!);
            _il.Emit(OpCodes.Ldlen);
            _il.Emit(OpCodes.Conv_I4);
            _il.Emit(OpCodes.Ble_S, lblOk);

            _il.Emit(OpCodes.Ldarg_S, (byte)ArgBtArr);
            _il.Emit(OpCodes.Ldloc, _btSp!);
            _il.Emit(OpCodes.Ldc_I4, extra);
            _il.Emit(OpCodes.Add);
            _il.Emit(OpCodes.Call, s_growBtStack);
            _il.Emit(OpCodes.Stloc, _btLocal!);
            _il.MarkLabel(lblOk);
        }

        private void EmitPushBt1(int btId)
        {
            EmitEnsureBtCapacity(1);
            _il.Emit(OpCodes.Ldloc, _btLocal!);
            _il.Emit(OpCodes.Ldloc, _btSp!);
            _il.Emit(OpCodes.Ldc_I4, btId);
            _il.Emit(OpCodes.Stelem_I4);
            _il.Emit(OpCodes.Ldloc, _btSp!);
            _il.Emit(OpCodes.Ldc_I4_1);
            _il.Emit(OpCodes.Add);
            _il.Emit(OpCodes.Stloc, _btSp!);
        }

        private void EmitPushBt2(LocalBuilder a, int btId)
        {
            EmitEnsureBtCapacity(2);
            _il.Emit(OpCodes.Ldloc, _btLocal!);
            _il.Emit(OpCodes.Ldloc, _btSp!);
            _il.Emit(OpCodes.Ldloc, a);
            _il.Emit(OpCodes.Stelem_I4);

            _il.Emit(OpCodes.Ldloc, _btLocal!);
            _il.Emit(OpCodes.Ldloc, _btSp!);
            _il.Emit(OpCodes.Ldc_I4_1);
            _il.Emit(OpCodes.Add);
            _il.Emit(OpCodes.Ldc_I4, btId);
            _il.Emit(OpCodes.Stelem_I4);

            _il.Emit(OpCodes.Ldloc, _btSp!);
            _il.Emit(OpCodes.Ldc_I4_2);
            _il.Emit(OpCodes.Add);
            _il.Emit(OpCodes.Stloc, _btSp!);
        }

        private void EmitPushBt3(LocalBuilder a, LocalBuilder b, int btId)
        {
            EmitEnsureBtCapacity(3);
            _il.Emit(OpCodes.Ldloc, _btLocal!);
            _il.Emit(OpCodes.Ldloc, _btSp!);
            _il.Emit(OpCodes.Ldloc, a);
            _il.Emit(OpCodes.Stelem_I4);

            _il.Emit(OpCodes.Ldloc, _btLocal!);
            _il.Emit(OpCodes.Ldloc, _btSp!);
            _il.Emit(OpCodes.Ldc_I4_1);
            _il.Emit(OpCodes.Add);
            _il.Emit(OpCodes.Ldloc, b);
            _il.Emit(OpCodes.Stelem_I4);

            _il.Emit(OpCodes.Ldloc, _btLocal!);
            _il.Emit(OpCodes.Ldloc, _btSp!);
            _il.Emit(OpCodes.Ldc_I4_2);
            _il.Emit(OpCodes.Add);
            _il.Emit(OpCodes.Ldc_I4, btId);
            _il.Emit(OpCodes.Stelem_I4);

            _il.Emit(OpCodes.Ldloc, _btSp!);
            _il.Emit(OpCodes.Ldc_I4_3);
            _il.Emit(OpCodes.Add);
            _il.Emit(OpCodes.Stloc, _btSp!);
        }

        private void EmitPushBt4(LocalBuilder a, LocalBuilder b, LocalBuilder c, int btId)
        {
            EmitEnsureBtCapacity(4);
            _il.Emit(OpCodes.Ldloc, _btLocal!);
            _il.Emit(OpCodes.Ldloc, _btSp!);
            _il.Emit(OpCodes.Ldloc, a);
            _il.Emit(OpCodes.Stelem_I4);

            _il.Emit(OpCodes.Ldloc, _btLocal!);
            _il.Emit(OpCodes.Ldloc, _btSp!);
            _il.Emit(OpCodes.Ldc_I4_1);
            _il.Emit(OpCodes.Add);
            _il.Emit(OpCodes.Ldloc, b);
            _il.Emit(OpCodes.Stelem_I4);

            _il.Emit(OpCodes.Ldloc, _btLocal!);
            _il.Emit(OpCodes.Ldloc, _btSp!);
            _il.Emit(OpCodes.Ldc_I4_2);
            _il.Emit(OpCodes.Add);
            _il.Emit(OpCodes.Ldloc, c);
            _il.Emit(OpCodes.Stelem_I4);

            _il.Emit(OpCodes.Ldloc, _btLocal!);
            _il.Emit(OpCodes.Ldloc, _btSp!);
            _il.Emit(OpCodes.Ldc_I4_3);
            _il.Emit(OpCodes.Add);
            _il.Emit(OpCodes.Ldc_I4, btId);
            _il.Emit(OpCodes.Stelem_I4);

            _il.Emit(OpCodes.Ldloc, _btSp!);
            _il.Emit(OpCodes.Ldc_I4_4);
            _il.Emit(OpCodes.Add);
            _il.Emit(OpCodes.Stloc, _btSp!);
        }

        private void EmitPopBtToStack()
        {
            _il.Emit(OpCodes.Ldloc, _btSp!);
            _il.Emit(OpCodes.Ldc_I4_1);
            _il.Emit(OpCodes.Sub);
            _il.Emit(OpCodes.Dup);
            _il.Emit(OpCodes.Stloc, _btSp!);
            _il.Emit(OpCodes.Stloc, _tmpInt2);
            _il.Emit(OpCodes.Ldloc, _btLocal!);
            _il.Emit(OpCodes.Ldloc, _tmpInt2);
            _il.Emit(OpCodes.Ldelem_I4);
        }

        private void EmitPopBtToLocal(LocalBuilder dest)
        {
            EmitPopBtToStack();
            _il.Emit(OpCodes.Stloc, dest);
        }
    }

    /// <summary>
    /// Fast static helpers called from emitted Tier-1 IL (all work identically on netstandard2.0/net481, net10.0, net11.0).
    /// </summary>
    internal static class IlHelpers
    {
        public static readonly byte[] AsciiWordTable = BuildAsciiWordTable();

        private static byte[] BuildAsciiWordTable()
        {
            var t = new byte[128];
            for (int i = 0; i < 128; i++)
                t[i] = OnigUnicode.IsAsciiWordChar((char)i) ? (byte)1 : (byte)0;
            return t;
        }

        [MethodImpl(Polyfill.AggressiveOptimization)]
        public static int FindLastRequired(Prefilter pf, char* pText, int textLen) =>
            pf.FindLastRequired(new ReadOnlySpan<char>(pText, textLen));

        [MethodImpl(Polyfill.AggressiveOptimization)]
        public static int FindNextCandidate(Prefilter pf, char* pText, int textLen, int pos, int maxStart, int startAt, out int failAdvanceTo) =>
            pf.FindNextCandidate(new ReadOnlySpan<char>(pText, textLen), pos, maxStart, startAt, out failAdvanceTo);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool IsInsideSurrogatePair(char* pText, int startAt, int pos)
        {
            int k = 1;
            while (pos - 1 - k >= startAt && char.IsHighSurrogate(pText[pos - 1 - k])) k++;
            return (k & 1) != 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool MatchLiteral(char* pText, int pos, string lit)
        {
            int len = lit.Length;
            fixed (char* pLit = lit)
            {
                char* p = pText + pos;
                int i = 0;
                while (i + 4 <= len)
                {
                    if (*(ulong*)(p + i) != *(ulong*)(pLit + i)) return false;
                    i += 4;
                }
                while (i < len)
                {
                    if (p[i] != pLit[i]) return false;
                    i++;
                }
                return true;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool MatchAsciiIc(char* pText, int pos, SimdScanners.AsciiIgnoreCaseLiteral lit) =>
            SimdScanners.EqualsAsciiIgnoreCaseAt(ref *pText, pos, lit);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool MatchUnicodeIc(char* pText, int pos, SimdScanners.UnicodeIgnoreCaseLiteral lit) =>
            SimdScanners.EqualsUnicodeIgnoreCaseBmpAt(ref *pText, pos, lit);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool MatchesCharClass(SimdScanners.CompiledCharClass cc, char c) =>
            cc.MatchesBmp(c);

        [MethodImpl(Polyfill.AggressiveOptimization)]
        public static int CountRunBmp(SimdScanners.CompiledCharClass cc, char* pText, int pos, int maxLen) =>
            cc.CountMatchingPrefixBmp(new ReadOnlySpan<char>(pText + pos, maxLen));

        /// <summary>
        /// Counts BMP-safe negated/non-fast-step run; returns negative value if a high surrogate was reached!
        /// </summary>
        [MethodImpl(Polyfill.AggressiveOptimization)]
        public static int CountRunNegatedSafe(SimdScanners.CompiledCharClass cc, char* pText, int pos, int maxLen)
        {
            var span = new ReadOnlySpan<char>(pText + pos, maxLen);
            int n = cc.CountNegatedBmpSafePrefix(span, out bool stoppedAtHighSurr);
            return stoppedAtHighSurr ? -(n + 1) : n;
        }

        [MethodImpl(Polyfill.AggressiveOptimization)]
        public static int CountRunDotNlSafe(char* pText, int pos, int maxLen)
        {
            var span = new ReadOnlySpan<char>(pText + pos, maxLen);
            int nl = span.IndexOf('\n');
            int end = nl < 0 ? maxLen : nl;
            int surr = FindFirstHighSurrogate(pText + pos, end);
            return surr >= 0 ? -(surr + 1) : end;
        }

        [MethodImpl(Polyfill.AggressiveOptimization)]
        public static int CountRunDotAllSafe(char* pText, int pos, int maxLen)
        {
            int surr = FindFirstHighSurrogate(pText + pos, maxLen);
            return surr >= 0 ? -(surr + 1) : maxLen;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int FindFirstHighSurrogate(char* p, int len)
        {
            int i = 0;
            while (i + 4 <= len)
            {
                ulong w = *(ulong*)(p + i);
                if ((w & 0xFF80_FF80_FF80_FF80UL) != 0)
                {
                    if ((uint)(p[i] - 0xD800) <= 0x3FF) return i;
                    if ((uint)(p[i + 1] - 0xD800) <= 0x3FF) return i + 1;
                    if ((uint)(p[i + 2] - 0xD800) <= 0x3FF) return i + 2;
                    if ((uint)(p[i + 3] - 0xD800) <= 0x3FF) return i + 3;
                }
                i += 4;
            }
            while (i < len)
            {
                if ((uint)(p[i] - 0xD800) <= 0x3FF) return i;
                i++;
            }
            return -1;
        }

        [MethodImpl(Polyfill.AggressiveOptimization)]
        public static int FindCharInRange(char* pText, int textLen, int minPos, int maxPos, int stopChar)
        {
            int searchEnd = Math.Min(maxPos, textLen - 1);
            if (minPos > searchEnd) return -1;
            int idx = new ReadOnlySpan<char>(pText + minPos, searchEnd - minPos + 1).IndexOf((char)stopChar);
            return idx < 0 ? -1 : minPos + idx;
        }

        [MethodImpl(Polyfill.AggressiveOptimization)]
        public static int FindCharReverseInRange(char* pText, int textLen, int minPos, int maxPos, int stopChar)
        {
            int searchEnd = Math.Min(maxPos, textLen - 1);
            if (minPos > searchEnd) return -1;
            int idx = new ReadOnlySpan<char>(pText + minPos, searchEnd - minPos + 1).LastIndexOf((char)stopChar);
            return idx < 0 ? -1 : minPos + idx;
        }

        /// <summary>
        /// Evaluates AssertSet lookaround; returns 1 = match, 0 = fail, -1 = surrogate fallback!
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int EvalAssertSet(
            char* pText,
            int textLen,
            int pos,
            bool behind,
            SimdScanners.CompiledCharClass cc,
            int edgesMask)
        {
            if (behind)
            {
                if (pos == 0) return (edgesMask & 1) != 0 ? 1 : 0;
                char prev = pText[pos - 1];
                if (prev == '\n' && (edgesMask & 2) != 0 && pos < textLen) return 1;
                if ((uint)(prev - 0xD800) <= 0x7FF) return -1; // surrogate -> let VM decode UTF-16LE!
                return cc.MatchesBmp(prev) ? 1 : 0;
            }
            else
            {
                if (pos >= textLen) return (edgesMask & 1) != 0 ? 1 : 0;
                char next = pText[pos];
                if (next == '\n' && (edgesMask & 2) != 0) return 1;
                if ((uint)(next - 0xD800) <= 0x3FF) return -1; // high surrogate -> let VM decode!
                return cc.MatchesBmp(next) ? 1 : 0;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool EvalAssertLiteralTable(OnigLiteralTable tbl, char* pText, int textLen, int pos, bool behind)
        {
            var span = new ReadOnlySpan<char>(pText, textLen);
            return tbl.Matches(span, span, pos, behind);
        }

        /// <summary>
        /// Evaluates \b / \B (Unicode or ASCII); returns 1 = match, 0 = fail, -1 = surrogate fallback!
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int IsWordBoundary(char* pText, int textLen, int pos, bool asciiOnly, bool wantBoundary)
        {
            bool left = false;
            if (pos > 0)
            {
                char prev = pText[pos - 1];
                if (prev < 128)
                {
                    left = OnigUnicode.IsAsciiWordChar(prev);
                }
                else if (asciiOnly)
                {
                    left = false;
                }
                else
                {
                    if ((uint)(prev - 0xD800) <= 0x7FF) return -1;
                    left = OnigUnicode.IsStandaloneWordCodePoint(prev);
                }
            }

            bool right = false;
            if (pos < textLen)
            {
                char next = pText[pos];
                if (next < 128)
                {
                    right = OnigUnicode.IsAsciiWordChar(next);
                }
                else if (asciiOnly)
                {
                    right = false;
                }
                else
                {
                    if ((uint)(next - 0xD800) <= 0x3FF) return -1;
                    right = OnigUnicode.IsStandaloneWordCodePoint(next);
                }
            }

            return (left != right) == wantBoundary ? 1 : 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static int MatchBackRef(char* pText, int textLen, int pos, int* pCaps, int group)
        {
            if (pCaps == null) return -1;
            int gEnd = pCaps[group * 2 + 1];
            if (gEnd < 0) return -1;
            int gStart = pCaps[group * 2];
            int len = gEnd - gStart;
            if (pos + len > textLen) return -1;
            if (len == 0) return 0;
            var a = new ReadOnlySpan<char>(pText + gStart, len);
            var b = new ReadOnlySpan<char>(pText + pos, len);
            return a.SequenceEqual(b) ? len : -1;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool CanStartWith(in StartBits sb, char* pText, int textLen, int pos)
        {
            if (pos >= textLen) return sb.End;
            return sb.CanStartWith(pText[pos]);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public static int[] GrowBtStack(ref int[]? btArr, int needed)
        {
            int curLen = btArr?.Length ?? 0;
            int newLen = Math.Max(needed, Math.Max(128, curLen * 2));
            if (btArr is null)
                btArr = new int[newLen];
            else
                Array.Resize(ref btArr, newLen);
            return btArr;
        }
    }
}
