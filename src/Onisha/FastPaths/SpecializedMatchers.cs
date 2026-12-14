using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Onisha.Analysis;
using Onisha.Ast;
using Onisha.Simd;
using Onisha.Unicode;

namespace Onisha.FastPaths;

/// <summary>
/// Engine 1: Zero-compile specialized SIMD fast paths (copied &amp; extended from Regine).
/// Runs with zero compilation overhead and full AVX2 / SearchValues / Teddy speed!
/// Also supports a single top-level capture wrapping the entire match (e.g. `(foo|bar)` or `(\w+)`),
/// writing both group 0 and group 1!
/// </summary>
public abstract class SpecializedMatcher
{
    public bool WrapsSingleCapture { get; protected set; }

    public abstract bool TryFindMatch(ReadOnlySpan<char> text, int startAt, int scanFrom, out int matchStart, out int matchEnd);

    public virtual bool IsMatchFast(ReadOnlySpan<char> text, int startAt) =>
        TryFindMatch(text, startAt, startAt, out _, out _);

    public virtual int CountMatches(ReadOnlySpan<char> text, int startAt)
    {
        int count = 0;
        int pos = startAt;
        int len = text.Length;
        while (pos <= len && TryFindMatch(text, pos, pos, out int s, out int e))
        {
            count++;
            if (e == s) pos = AdvanceChar(text, e);
            else pos = e;
        }
        return count;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    protected static int AdvanceChar(ReadOnlySpan<char> text, int pos)
    {
        if (pos >= text.Length) return pos + 1;
        return char.IsHighSurrogate(text[pos]) && pos + 1 < text.Length ? pos + 2 : pos + 1;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool IsInsideSurrogatePairFrom(ReadOnlySpan<char> text, int startAt, int pos) =>
        pos > startAt && pos < text.Length && char.IsLowSurrogate(text[pos]) && char.IsHighSurrogate(text[pos - 1]);

    public static SpecializedMatcher? TryCreate(AnalyzedOnigPattern analyzed)
    {
        if (analyzed.HasBackreferences || analyzed.HasCalls || analyzed.HasConditionals || analyzed.HasAbsent || analyzed.HasKeep)
            return null;

        OnigNode root = analyzed.OptimizedRoot;
        bool wrapsSingleCap = false;

        if (analyzed.HasCaptures)
        {
            // Allow a single capture group wrapping the ENTIRE pattern (e.g. `(foo|bar)`, `([a-z]+)`),
            // where group 1 == group 0!
            if (analyzed.Parsed.CaptureCount == 1 && root is CaptureNode { Index: 1 } topCap)
            {
                root = topCap.Body;
                wrapsSingleCap = true;
            }
            else
            {
                return null;
            }
        }

        // Special ultra-fast path: pure positive literal lookahead e.g. `(?=\[)` (TextMate `tm-lookahead-bracket`)!
        if (root is LookaroundNode { IsPositive: true, IsLookbehind: false, CaptureStart: 0 } la
            && la.Body is AtomNode laAtom && !laAtom.IgnoreCase && !laAtom.HasSurrogate && laAtom.Text.Length > 0)
        {
            return new LookaheadLiteralFastMatcher(laAtom.Text) { WrapsSingleCapture = wrapsSingleCap };
        }

        if (analyzed.HasLookaround)
            return null;

        if (root is EmptyNode)
            return new EmptyFastMatcher { WrapsSingleCapture = wrapsSingleCap };

        // 1. Pure literal (with optional \A / \G / ^ / $ / \z / \Z anchors!)
        if (TryMatchAnchoredLiteral(root, out var litAtom, out var startA, out var endA) && !litAtom!.HasSurrogate)
        {
            if (!litAtom.IgnoreCase)
                return new LiteralFastMatcher(litAtom.Text, startA, endA) { WrapsSingleCapture = wrapsSingleCap };
            if (SimdScanners.CanUseAsciiIgnoreCase(litAtom.Text))
                return new AsciiIgnoreCaseLiteralFastMatcher(litAtom.Text, startA, endA) { WrapsSingleCapture = wrapsSingleCap };
            if (SimdScanners.CanUseUnicodeIgnoreCaseFast(litAtom.Text))
                return new UnicodeIgnoreCaseLiteralFastMatcher(litAtom.Text, startA, endA) { WrapsSingleCapture = wrapsSingleCap };
        }

        // 2. Pure alternation of 2..64 BMP literals -> AVX2 Slim Teddy!
        if (root is AlternativeNode alt && alt.Branches.Length is >= 2 and <= 64)
        {
            bool allPlain = true;
            bool ic = false;
            var lits = new string[alt.Branches.Length];
            for (int i = 0; i < alt.Branches.Length; i++)
            {
                if (alt.Branches[i] is AtomNode a && a.Text.Length > 0 && !a.HasSurrogate)
                {
                    if (i == 0) ic = a.IgnoreCase;
                    else if (a.IgnoreCase != ic) { allPlain = false; break; }
                    if (ic && !SimdScanners.CanUseUnicodeIgnoreCaseFast(a.Text)) { allPlain = false; break; }
                    lits[i] = a.Text;
                }
                else { allPlain = false; break; }
            }
            if (allPlain)
                return new MultiLiteralFastMatcher(lits, ic) { WrapsSingleCapture = wrapsSingleCap };
        }

        // 3. Single CharClassNode (BMP fast-step only to guarantee zero surrogate ambiguity)
        if (root is CharClassNode singleCc && !singleCc.IsEmpty && singleCc.GetCompiled().CanStepBmpFast)
            return new CharClassRunFastMatcher(singleCc.GetCompiled(), 1, 1, QuantifierType.Possessive, OnigStartAnchor.None, EndAnchorKind.None, false, false)
            { WrapsSingleCapture = wrapsSingleCap };

        // 4. Quantified BMP fast-step CharClass: \d+, \w+, [a-z]+, \b\w+\b, ^[a-z]+$, etc.
        if (TryMatchCharClassRun(root, out var runCc, out int rMin, out int rMax, out var rType, out var rStart, out var rEnd, out bool rWordBound, out bool rAsciiWordBound))
            return new CharClassRunFastMatcher(runCc!.GetCompiled(), rMin, rMax, rType, rStart, rEnd, rWordBound, rAsciiWordBound)
            { WrapsSingleCapture = wrapsSingleCap };

        // 5. TextMate identifier shape: `c? [firstClass] [restClass]*` (e.g. `@?[_[:alpha:]][_[:alnum:]]*`!)
        if (TryMatchIdentifierRun(root, out char optLead, out bool hasOptLead, out var firstCc, out var restCc))
            return new IdentifierFastMatcher(optLead, hasOptLead, firstCc!.GetCompiled(), restCc!.GetCompiled())
            { WrapsSingleCapture = wrapsSingleCap };

        return null;
    }

    public enum EndAnchorKind : byte { None = 0, BufferEnd, LineEnd, SemiEnd }

    private static bool TryMatchAnchoredLiteral(OnigNode root, out AtomNode? atom, out OnigStartAnchor startA, out EndAnchorKind endA)
    {
        atom = null; startA = OnigStartAnchor.None; endA = EndAnchorKind.None;
        if (root is AtomNode direct) { atom = direct; return true; }
        if (root is SequenceNode seq && seq.Items.Length is >= 2 and <= 3)
        {
            int idx = 0;
            if (seq.Items[idx] is AssertionNode sa)
            {
                if (sa.AssertionKind == OnigAssertionKind.BufferStart) { startA = OnigStartAnchor.BufferStart; idx++; }
                else if (sa.AssertionKind == OnigAssertionKind.SearchStart) { startA = OnigStartAnchor.SearchStart; idx++; }
                else if (sa.AssertionKind == OnigAssertionKind.LineStart) { startA = OnigStartAnchor.LineStart; idx++; }
                else return false;
            }
            if (idx >= seq.Items.Length || seq.Items[idx] is not AtomNode mid) return false;
            atom = mid; idx++;
            if (idx < seq.Items.Length)
            {
                if (seq.Items[idx] is AssertionNode ea)
                {
                    if (ea.AssertionKind == OnigAssertionKind.BufferEnd) { endA = EndAnchorKind.BufferEnd; idx++; }
                    else if (ea.AssertionKind == OnigAssertionKind.LineEnd) { endA = EndAnchorKind.LineEnd; idx++; }
                    else if (ea.AssertionKind == OnigAssertionKind.SemiEnd) { endA = EndAnchorKind.SemiEnd; idx++; }
                    else return false;
                }
                else return false;
            }
            return idx == seq.Items.Length;
        }
        return false;
    }

    private static bool TryMatchCharClassRun(
        OnigNode root,
        out CharClassNode? cc,
        out int min,
        out int max,
        out QuantifierType qType,
        out OnigStartAnchor startA,
        out EndAnchorKind endA,
        out bool wordBounded,
        out bool asciiWordBounded)
    {
        cc = null; min = 0; max = 0; qType = QuantifierType.Greedy;
        startA = OnigStartAnchor.None; endA = EndAnchorKind.None;
        wordBounded = false; asciiWordBounded = false;

        if (root is QuantifierNode q && q.Min >= 1 && q.Body is CharClassNode qcc && !qcc.IsEmpty && qcc.GetCompiled().CanStepBmpFast)
        {
            cc = qcc; min = q.Min; max = q.Max; qType = q.QuantifierType;
            return true;
        }

        if (root is SequenceNode seq && seq.Items.Length is >= 2 and <= 3)
        {
            // Check \b\w+\b (ASCII word)
            if (seq.Items.Length == 3
                && seq.Items[0] is AssertionNode a0 && a0.AssertionKind is OnigAssertionKind.AsciiWordBoundary or OnigAssertionKind.WordBoundary
                && seq.Items[1] is QuantifierNode qMid && qMid.Min >= 1 && qMid.Max == int.MaxValue && qMid.QuantifierType != QuantifierType.NonGreedy
                && qMid.Body is CharClassNode wcc && wcc.GetCompiled().CanStepBmpFast
                && seq.Items[2] is AssertionNode a2 && a2.AssertionKind == a0.AssertionKind)
            {
                if (a0.AssertionKind == OnigAssertionKind.AsciiWordBoundary && CodePointRangeOps.SequenceEqual(wcc.Ranges, OnigUnicode.AsciiWordRanges))
                {
                    cc = wcc; min = qMid.Min; max = qMid.Max; qType = QuantifierType.Possessive;
                    wordBounded = true; asciiWordBounded = true;
                    return true;
                }
            }

            int idx = 0;
            if (seq.Items[idx] is AssertionNode sa)
            {
                if (sa.AssertionKind == OnigAssertionKind.BufferStart) { startA = OnigStartAnchor.BufferStart; idx++; }
                else if (sa.AssertionKind == OnigAssertionKind.SearchStart) { startA = OnigStartAnchor.SearchStart; idx++; }
                else return false;
            }
            if (idx >= seq.Items.Length || seq.Items[idx] is not QuantifierNode q2 || q2.Min < 1
                || q2.Body is not CharClassNode cc2 || cc2.IsEmpty || !cc2.GetCompiled().CanStepBmpFast)
                return false;
            idx++;
            if (idx < seq.Items.Length)
            {
                if (seq.Items[idx] is AssertionNode ea && ea.AssertionKind == OnigAssertionKind.BufferEnd)
                {
                    endA = EndAnchorKind.BufferEnd; idx++;
                }
                else return false;
            }
            if (idx != seq.Items.Length) return false;
            cc = cc2; min = q2.Min; max = q2.Max; qType = q2.QuantifierType;
            return true;
        }

        return false;
    }

    private static bool TryMatchIdentifierRun(OnigNode root, out char optLead, out bool hasOptLead, out CharClassNode? firstCc, out CharClassNode? restCc)
    {
        optLead = '\0'; hasOptLead = false; firstCc = null; restCc = null;
        if (root is not SequenceNode seq || seq.Items.Length is < 2 or > 3) return false;

        int idx = 0;
        if (seq.Items.Length == 3)
        {
            if (seq.Items[0] is QuantifierNode { Min: 0, Max: 1, QuantifierType: not QuantifierType.NonGreedy } optQ
                && optQ.Body is AtomNode { IgnoreCase: false, Text.Length: 1, HasSurrogate: false } optA)
            {
                optLead = optA.Text[0];
                hasOptLead = true;
                idx = 1;
            }
            else return false;
        }

        if (seq.Items[idx] is not CharClassNode fc || fc.IsEmpty || fc.Negated) return false;
        if (seq.Items[idx + 1] is not QuantifierNode { Min: 0, Max: int.MaxValue, QuantifierType: not QuantifierType.NonGreedy } rq
            || rq.Body is not CharClassNode rc || rc.IsEmpty || rc.Negated)
            return false;

        firstCc = fc;
        restCc = rc;
        return true;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    protected static bool CheckEndAnchor(ReadOnlySpan<char> text, int endPos, EndAnchorKind endA) => endA switch
    {
        EndAnchorKind.None => true,
        EndAnchorKind.BufferEnd => endPos == text.Length,
        EndAnchorKind.LineEnd => endPos == text.Length || text[endPos] == '\n',
        EndAnchorKind.SemiEnd => endPos == text.Length || (endPos == text.Length - 1 && text[endPos] == '\n'),
        _ => false,
    };
}

public sealed class EmptyFastMatcher : SpecializedMatcher
{
    public override bool TryFindMatch(ReadOnlySpan<char> text, int startAt, int scanFrom, out int matchStart, out int matchEnd)
    {
        if ((uint)scanFrom <= (uint)text.Length)
        {
            matchStart = scanFrom;
            matchEnd = scanFrom;
            return true;
        }
        matchStart = matchEnd = -1;
        return false;
    }
}

public sealed class LookaheadLiteralFastMatcher : SpecializedMatcher
{
    private readonly string _literal;
    public LookaheadLiteralFastMatcher(string literal) => _literal = literal;

    public override bool TryFindMatch(ReadOnlySpan<char> text, int startAt, int scanFrom, out int matchStart, out int matchEnd)
    {
        int nLen = _literal.Length;
        int tLen = text.Length;
        int cur = scanFrom;
        while (cur + nLen <= tLen)
        {
            var slice = text.Slice(cur);
            int idx = nLen == 1 ? slice.IndexOf(_literal[0]) : SimdScanners.IndexOfLiteralFast(slice, _literal);
            if (idx < 0) break;
            int cand = cur + idx;
            if (IsInsideSurrogatePairFrom(text, startAt, cand))
            {
                cur = cand + 1;
                continue;
            }
            matchStart = cand;
            matchEnd = cand;
            return true;
        }
        matchStart = matchEnd = -1;
        return false;
    }
}

public sealed class LiteralFastMatcher : SpecializedMatcher
{
    private readonly string _literal;
    private readonly OnigStartAnchor _startA;
    private readonly EndAnchorKind _endA;

    public LiteralFastMatcher(string literal, OnigStartAnchor startA, EndAnchorKind endA)
    {
        _literal = literal;
        _startA = startA;
        _endA = endA;
    }

    public override bool TryFindMatch(ReadOnlySpan<char> text, int startAt, int scanFrom, out int matchStart, out int matchEnd)
    {
        int nLen = _literal.Length;
        int tLen = text.Length;
        if (scanFrom + nLen > tLen) { matchStart = matchEnd = -1; return false; }

        if (_startA is OnigStartAnchor.BufferStart or OnigStartAnchor.SearchStart)
        {
            int pos = _startA == OnigStartAnchor.BufferStart ? 0 : startAt;
            if (pos < scanFrom || pos + nLen > tLen || !CheckEndAnchor(text, pos + nLen, _endA))
            {
                matchStart = matchEnd = -1; return false;
            }
            ref char hRef = ref MemoryMarshal.GetReference(text);
            if (SimdScanners.EqualsLiteralAt(ref hRef, pos, _literal))
            {
                matchStart = pos; matchEnd = pos + nLen; return true;
            }
            matchStart = matchEnd = -1; return false;
        }

        if (_endA == EndAnchorKind.BufferEnd && _startA == OnigStartAnchor.None)
        {
            int pos = tLen - nLen;
            if (pos < scanFrom || IsInsideSurrogatePairFrom(text, startAt, pos))
            {
                matchStart = matchEnd = -1; return false;
            }
            ref char hRef = ref MemoryMarshal.GetReference(text);
            if (SimdScanners.EqualsLiteralAt(ref hRef, pos, _literal))
            {
                matchStart = pos; matchEnd = tLen; return true;
            }
            matchStart = matchEnd = -1; return false;
        }

        int cur = scanFrom;
        while (cur + nLen <= tLen)
        {
            var slice = text.Slice(cur);
            int idx = nLen == 1 ? slice.IndexOf(_literal[0]) : SimdScanners.IndexOfLiteralFast(slice, _literal);
            if (idx < 0) break;
            int cand = cur + idx;
            if (IsInsideSurrogatePairFrom(text, startAt, cand)) { cur = cand + 1; continue; }
            bool okStart = _startA != OnigStartAnchor.LineStart || cand == 0 || (cand < tLen && text[cand - 1] == '\n');
            if (okStart && CheckEndAnchor(text, cand + nLen, _endA))
            {
                matchStart = cand; matchEnd = cand + nLen; return true;
            }
            cur = cand + 1;
        }
        matchStart = matchEnd = -1; return false;
    }
}

public sealed class AsciiIgnoreCaseLiteralFastMatcher : SpecializedMatcher
{
    private readonly SimdScanners.AsciiIgnoreCaseLiteral _lit;
    private readonly OnigStartAnchor _startA;
    private readonly EndAnchorKind _endA;

    public AsciiIgnoreCaseLiteralFastMatcher(string literal, OnigStartAnchor startA, EndAnchorKind endA)
    {
        _lit = new SimdScanners.AsciiIgnoreCaseLiteral(literal);
        _startA = startA;
        _endA = endA;
    }

    public override bool TryFindMatch(ReadOnlySpan<char> text, int startAt, int scanFrom, out int matchStart, out int matchEnd)
    {
        int nLen = _lit.Length;
        int tLen = text.Length;
        if (scanFrom + nLen > tLen) { matchStart = matchEnd = -1; return false; }

        if (_startA is OnigStartAnchor.BufferStart or OnigStartAnchor.SearchStart)
        {
            int pos = _startA == OnigStartAnchor.BufferStart ? 0 : startAt;
            if (pos < scanFrom || pos + nLen > tLen || !CheckEndAnchor(text, pos + nLen, _endA))
            {
                matchStart = matchEnd = -1; return false;
            }
            ref char hRef = ref MemoryMarshal.GetReference(text);
            if (SimdScanners.EqualsAsciiIgnoreCaseAt(ref hRef, pos, _lit))
            {
                matchStart = pos; matchEnd = pos + nLen; return true;
            }
            matchStart = matchEnd = -1; return false;
        }

        int cur = scanFrom;
        while (cur + nLen <= tLen)
        {
            int idx = SimdScanners.IndexOfIgnoreCaseAscii(text.Slice(cur), _lit);
            if (idx < 0) break;
            int cand = cur + idx;
            if (IsInsideSurrogatePairFrom(text, startAt, cand)) { cur = cand + 1; continue; }
            bool okStart = _startA != OnigStartAnchor.LineStart || cand == 0 || (cand < tLen && text[cand - 1] == '\n');
            if (okStart && CheckEndAnchor(text, cand + nLen, _endA))
            {
                matchStart = cand; matchEnd = cand + nLen; return true;
            }
            cur = cand + 1;
        }
        matchStart = matchEnd = -1; return false;
    }
}

public sealed class UnicodeIgnoreCaseLiteralFastMatcher : SpecializedMatcher
{
    private readonly SimdScanners.UnicodeIgnoreCaseLiteral _lit;
    private readonly OnigStartAnchor _startA;
    private readonly EndAnchorKind _endA;

    public UnicodeIgnoreCaseLiteralFastMatcher(string literal, OnigStartAnchor startA, EndAnchorKind endA)
    {
        _lit = new SimdScanners.UnicodeIgnoreCaseLiteral(literal);
        _startA = startA;
        _endA = endA;
    }

    public override bool TryFindMatch(ReadOnlySpan<char> text, int startAt, int scanFrom, out int matchStart, out int matchEnd)
    {
        int nLen = _lit.Length;
        int tLen = text.Length;
        if (scanFrom + nLen > tLen) { matchStart = matchEnd = -1; return false; }

        if (_startA is OnigStartAnchor.BufferStart or OnigStartAnchor.SearchStart)
        {
            int pos = _startA == OnigStartAnchor.BufferStart ? 0 : startAt;
            if (pos < scanFrom || pos + nLen > tLen || !CheckEndAnchor(text, pos + nLen, _endA))
            {
                matchStart = matchEnd = -1; return false;
            }
            ref char hRef = ref MemoryMarshal.GetReference(text);
            if (SimdScanners.EqualsUnicodeIgnoreCaseBmpAt(ref hRef, pos, _lit))
            {
                matchStart = pos; matchEnd = pos + nLen; return true;
            }
            matchStart = matchEnd = -1; return false;
        }

        int cur = scanFrom;
        while (cur + nLen <= tLen)
        {
            int idx = SimdScanners.IndexOfIgnoreCaseUnicode(text.Slice(cur), _lit);
            if (idx < 0) break;
            int cand = cur + idx;
            if (IsInsideSurrogatePairFrom(text, startAt, cand)) { cur = cand + 1; continue; }
            bool okStart = _startA != OnigStartAnchor.LineStart || cand == 0 || (cand < tLen && text[cand - 1] == '\n');
            if (okStart && CheckEndAnchor(text, cand + nLen, _endA))
            {
                matchStart = cand; matchEnd = cand + nLen; return true;
            }
            cur = cand + 1;
        }
        matchStart = matchEnd = -1; return false;
    }
}

public sealed class MultiLiteralFastMatcher : SpecializedMatcher
{
    private readonly TeddyScanner _teddy;
    public MultiLiteralFastMatcher(string[] literals, bool ignoreCase) => _teddy = new TeddyScanner(literals, ignoreCase);

    public override bool TryFindMatch(ReadOnlySpan<char> text, int startAt, int scanFrom, out int matchStart, out int matchEnd)
    {
        int tLen = text.Length;
        int cur = scanFrom;
        while (cur < tLen)
        {
            int idx = _teddy.IndexOfAny(text.Slice(cur), out int len);
            if (idx < 0) break;
            int cand = cur + idx;
            if (IsInsideSurrogatePairFrom(text, startAt, cand)) { cur = cand + 1; continue; }
            matchStart = cand;
            matchEnd = cand + len;
            return true;
        }
        matchStart = matchEnd = -1;
        return false;
    }
}

public sealed class CharClassRunFastMatcher : SpecializedMatcher
{
    private readonly SimdScanners.CompiledCharClass _cc;
    private readonly int _min;
    private readonly int _max;
    private readonly QuantifierType _qType;
    private readonly OnigStartAnchor _startA;
    private readonly EndAnchorKind _endA;
    private readonly bool _wordBounded;
    private readonly bool _asciiWordBounded;

    public CharClassRunFastMatcher(
        SimdScanners.CompiledCharClass cc, int min, int max, QuantifierType qType,
        OnigStartAnchor startA, EndAnchorKind endA, bool wordBounded, bool asciiWordBounded)
    {
        _cc = cc; _min = min; _max = max; _qType = qType;
        _startA = startA; _endA = endA; _wordBounded = wordBounded; _asciiWordBounded = asciiWordBounded;
    }

    public override bool TryFindMatch(ReadOnlySpan<char> text, int startAt, int scanFrom, out int matchStart, out int matchEnd)
    {
        int tLen = text.Length;
        if (scanFrom + _min > tLen) { matchStart = matchEnd = -1; return false; }

        if (_startA is OnigStartAnchor.BufferStart or OnigStartAnchor.SearchStart)
        {
            int pos = _startA == OnigStartAnchor.BufferStart ? 0 : startAt;
            if (pos < scanFrom) { matchStart = matchEnd = -1; return false; }
            int run = _cc.CountMatchingPrefixBmp(text.Slice(pos));
            if (run < _min) { matchStart = matchEnd = -1; return false; }
            int take = _qType == QuantifierType.NonGreedy ? _min : Math.Min(run, _max);
            if (_endA == EndAnchorKind.BufferEnd && (pos + run != tLen || run > _max))
            {
                matchStart = matchEnd = -1; return false;
            }
            matchStart = pos;
            matchEnd = pos + (_endA == EndAnchorKind.BufferEnd ? run : take);
            return true;
        }

        int cur = scanFrom;
        while (cur + _min <= tLen)
        {
            int idx = _cc.IndexOfMatch(text.Slice(cur));
            if (idx < 0) break;
            int cand = cur + idx;
            if (IsInsideSurrogatePairFrom(text, startAt, cand)) { cur = cand + 1; continue; }

            int run = _cc.CountMatchingPrefixBmp(text.Slice(cand));
            if (_wordBounded && cand > 0 && (_asciiWordBounded ? OnigUnicode.IsAsciiWordChar(text[cand - 1]) : OnigUnicode.IsStandaloneWordCodePoint(text[cand - 1])))
            {
                cur = cand + run;
                continue;
            }
            if (run >= _min)
            {
                int take = _qType == QuantifierType.NonGreedy ? _min : Math.Min(run, _max);
                if (_endA == EndAnchorKind.BufferEnd)
                {
                    if (cand + run == tLen && run <= _max)
                    {
                        matchStart = cand; matchEnd = tLen; return true;
                    }
                    cur = cand + run;
                    continue;
                }
                matchStart = cand;
                matchEnd = cand + take;
                return true;
            }
            cur = cand + Math.Max(1, run);
        }
        matchStart = matchEnd = -1;
        return false;
    }
}

/// <summary>
/// Fast zero-compile inline ASCII-table matcher for TextMate identifier patterns like `@?[_[:alpha:]][_[:alnum:]]*`!
/// Handles both pure ASCII and full Unicode (including astral UTF-16LE code points) at peak native speed!
/// </summary>
public sealed class IdentifierFastMatcher : SpecializedMatcher
{
    private readonly char _optLead;
    private readonly bool _hasOptLead;
    private readonly SimdScanners.CompiledCharClass _firstCc;
    private readonly SimdScanners.CompiledCharClass _restCc;
    private readonly byte[] _scanAscii;
    private readonly byte[] _firstAscii;
    private readonly byte[] _restAscii;

    public IdentifierFastMatcher(char optLead, bool hasOptLead, SimdScanners.CompiledCharClass firstCc, SimdScanners.CompiledCharClass restCc)
    {
        _optLead = optLead;
        _hasOptLead = hasOptLead;
        _firstCc = firstCc;
        _restCc = restCc;
        _firstAscii = firstCc.AsciiTable;
        _restAscii = restCc.AsciiTable;
        var scan = (byte[])_firstAscii.Clone();
        if (hasOptLead && optLead < 128) scan[optLead] = 1;
        _scanAscii = scan;
    }

    [MethodImpl(Polyfill.AggressiveOptimization)]
    public override bool TryFindMatch(ReadOnlySpan<char> text, int startAt, int scanFrom, out int matchStart, out int matchEnd)
    {
        int tLen = text.Length;
        int cur = scanFrom;
        ref char r = ref MemoryMarshal.GetReference(text);
        ref byte scanTbl = ref Polyfill.GetArrayDataReference(_scanAscii);
        ref byte firstTbl = ref Polyfill.GetArrayDataReference(_firstAscii);
        ref byte restTbl = ref Polyfill.GetArrayDataReference(_restAscii);
        bool hasOpt = _hasOptLead;
        char optLead = _optLead;

        while (cur < tLen)
        {
            char c = Unsafe.Add(ref r, cur);
            if (c < 128)
            {
                if (Unsafe.Add(ref scanTbl, c) == 0)
                {
                    cur++;
                    continue;
                }

                int p = cur;
                if (hasOpt && c == optLead)
                {
                    if (p + 1 < tLen)
                    {
                        char c1 = Unsafe.Add(ref r, p + 1);
                        int w1 = c1 < 128 ? Unsafe.Add(ref firstTbl, c1) : _firstCc.MatchWidthAt(ref r, tLen, p + 1);
                        if (w1 > 0)
                        {
                            p += 1 + w1;
                            goto ScanRest;
                        }
                    }
                    if (Unsafe.Add(ref firstTbl, c) == 0)
                    {
                        cur++;
                        continue;
                    }
                }

                p++;
            ScanRest:
                while (p < tLen)
                {
                    char ch = Unsafe.Add(ref r, p);
                    if (ch < 128)
                    {
                        if (Unsafe.Add(ref restTbl, ch) == 0) break;
                        p++;
                    }
                    else
                    {
                        int rw = _restCc.MatchWidthAt(ref r, tLen, p);
                        if (rw <= 0) break;
                        p += rw;
                    }
                }
                matchStart = cur;
                matchEnd = p;
                return true;
            }
            else
            {
                if (IsInsideSurrogatePairFrom(text, startAt, cur)) { cur++; continue; }
                int w = _firstCc.MatchWidthAt(ref r, tLen, cur);
                if (w > 0)
                {
                    int p = cur + w;
                    while (p < tLen)
                    {
                        char ch = Unsafe.Add(ref r, p);
                        if (ch < 128)
                        {
                            if (Unsafe.Add(ref restTbl, ch) == 0) break;
                            p++;
                        }
                        else
                        {
                            int rw = _restCc.MatchWidthAt(ref r, tLen, p);
                            if (rw <= 0) break;
                            p += rw;
                        }
                    }
                    matchStart = cur;
                    matchEnd = p;
                    return true;
                }
                cur += char.IsHighSurrogate(c) && cur + 1 < tLen ? 2 : 1;
            }
        }
        matchStart = matchEnd = -1;
        return false;
    }
}
