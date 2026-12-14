using System.Buffers;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Onisha.Analysis;
using Onisha.Ast;
using Onisha.Simd;
using Onisha.Unicode;

namespace Onisha.Linear;

internal enum LinearStatus : byte
{
    NoMatch = 0,
    Matched = 1,
    TimedOut = 2,
    Cancelled = 3,
    FallbackToVm = 4,
}

/// <summary>
/// Engine 4: Non-backtracking linear-time Thompson NFA PikeVM + Minterm-Compressed Lazy DFA
/// (copied &amp; adapted from Regine for Oniguruma 6.9.10 semantics!).
/// Guarantees strict O(n * states) execution with zero catastrophic backtracking (ReDoS immune)
/// while preserving exact leftmost-first capture semantics and zero-width nullable loop termination.
/// Automatically returns <see cref="LinearStatus.FallbackToVm"/> if the subject contains UTF-16 surrogates.
/// </summary>
public sealed class LinearEngine
{
    private const int MaxNfaStates = 2048;
    private const int MaxDfaStates = 2048;

    private enum NfaOp : byte
    {
        Match = 0,
        Char = 1,
        CharIgnoreCase = 2,
        CharClass = 3,
        Jump = 4,
        Split = 5,
        Save = 6,
        Assert = 7,
        ResetCaps = 8,
    }

    private readonly struct NfaInst
    {
        public readonly NfaOp Op;
        public readonly int Arg1;
        public readonly int Arg2;

        public NfaInst(NfaOp op, int arg1 = 0, int arg2 = 0)
        {
            Op = op;
            Arg1 = arg1;
            Arg2 = arg2;
        }
    }

    private readonly NfaInst[] _nfa;
    private readonly SimdScanners.CompiledCharClass[] _charClasses;
    private readonly int _captureCount;
    private readonly int _minLength;
    private readonly Prefilter _prefilter;
    private readonly bool _isStartAnchored;
    private readonly LazyDfa? _lazyDfa;

    private LinearEngine(
        NfaInst[] nfa,
        SimdScanners.CompiledCharClass[] charClasses,
        int captureCount,
        int minLength,
        Prefilter prefilter,
        bool isStartAnchored,
        LazyDfa? lazyDfa)
    {
        _nfa = nfa;
        _charClasses = charClasses;
        _captureCount = captureCount;
        _minLength = minLength;
        _prefilter = prefilter;
        _isStartAnchored = isStartAnchored;
        _lazyDfa = lazyDfa;
    }

    public bool SupportsLazyDfa => _lazyDfa is not null;

    public static LinearEngine? TryCompile(AnalyzedOnigPattern analyzed)
    {
        if (!analyzed.IsLinearEligible) return null;

        var builder = new NfaBuilder();
        builder.Emit(NfaOp.Save, 0);
        if (!builder.CompileNode(analyzed.OptimizedRoot) || builder.Count >= MaxNfaStates - 2)
            return null;
        builder.Emit(NfaOp.Save, 1);
        builder.Emit(NfaOp.Match);

        var nfa = builder.ToArray();
        var classes = builder.CharClassesToArray();
        bool isStartAnchored = analyzed.StartAnchor == OnigStartAnchor.BufferStart;

        LazyDfa? lazyDfa = LazyDfa.TryCreate(nfa, classes, isStartAnchored, analyzed.MinLength, analyzed.Prefilter);

        return new LinearEngine(
            nfa,
            classes,
            analyzed.Parsed.CaptureCount,
            analyzed.MinLength,
            analyzed.Prefilter,
            isStartAnchored,
            lazyDfa);
    }

    /// <summary>
    /// Ultra-fast boolean match using Minterm-Compressed Lazy DFA when available (pre-multiplied state table!),
    /// falling back to PikeVM if the Lazy DFA overflows its 2048-state cache or has word/line assertions.
    /// </summary>
    [MethodImpl(Polyfill.AggressiveOptimization)]
    internal LinearStatus IsMatch(
        ReadOnlySpan<char> text,
        int startAt,
        int scanFrom,
        bool anchoredAtScanFrom,
        long deadlineTicks = 0,
        CancellationToken cancellation = default)
    {
        if (cancellation.IsCancellationRequested) return LinearStatus.Cancelled;
        if (deadlineTicks != 0 && Stopwatch.GetTimestamp() >= deadlineTicks) return LinearStatus.TimedOut;

        int len = text.Length;
        if ((uint)startAt > (uint)len || (uint)scanFrom > (uint)len) return LinearStatus.NoMatch;
        if (scanFrom > 0 && char.IsHighSurrogate(text[scanFrom - 1])) return LinearStatus.FallbackToVm;
        if (len - scanFrom < _minLength) return LinearStatus.NoMatch;

        int last = len - _minLength;
        if (_prefilter.HasRequired)
        {
            int req = _prefilter.FindLastRequired(text);
            if (req < scanFrom) return LinearStatus.NoMatch;
            if (req < last) last = req;
        }

        if (_lazyDfa is not null && !anchoredAtScanFrom)
        {
            int res = _lazyDfa.IsMatch(text, scanFrom, last, startAt, deadlineTicks, cancellation);
            if (res == 1) return LinearStatus.Matched;
            if (res == 0) return LinearStatus.NoMatch;
            if (res == -2) return LinearStatus.TimedOut;
            if (res == -3) return LinearStatus.Cancelled;
            if (res == -4) return LinearStatus.FallbackToVm;
            // res == -1: DFA state cache full -> fall through to PikeVM
        }

        return ExecutePikeVm(text, startAt, scanFrom, last, anchoredAtScanFrom, default, captureMode: false, deadlineTicks, cancellation);
    }

    /// <summary>
    /// Full match with leftmost-first capture extraction via O(n * states) PikeVM.
    /// </summary>
    [MethodImpl(Polyfill.AggressiveOptimization)]
    internal LinearStatus TryMatch(
        ReadOnlySpan<char> text,
        int startAt,
        int scanFrom,
        bool anchoredAtScanFrom,
        Span<int> captureRegisters,
        long deadlineTicks = 0,
        CancellationToken cancellation = default)
    {
        if (cancellation.IsCancellationRequested) return LinearStatus.Cancelled;
        if (deadlineTicks != 0 && Stopwatch.GetTimestamp() >= deadlineTicks) return LinearStatus.TimedOut;

        int len = text.Length;
        if ((uint)startAt > (uint)len || (uint)scanFrom > (uint)len) return LinearStatus.NoMatch;
        if (scanFrom > 0 && char.IsHighSurrogate(text[scanFrom - 1])) return LinearStatus.FallbackToVm;
        if (len - scanFrom < _minLength) return LinearStatus.NoMatch;

        int last = len - _minLength;
        if (_prefilter.HasRequired)
        {
            int req = _prefilter.FindLastRequired(text);
            if (req < scanFrom) return LinearStatus.NoMatch;
            if (req < last) last = req;
        }

        return ExecutePikeVm(text, startAt, scanFrom, last, anchoredAtScanFrom, captureRegisters, captureMode: true, deadlineTicks, cancellation);
    }

    [SkipLocalsInit]
    [MethodImpl(Polyfill.AggressiveOptimization)]
    private LinearStatus ExecutePikeVm(
        ReadOnlySpan<char> text,
        int startAt,
        int scanFrom,
        int maxStart,
        bool anchoredAtScanFrom,
        Span<int> captureRegisters,
        bool captureMode,
        long deadlineTicks,
        CancellationToken cancellation)
    {
        int len = text.Length;
        int nfaLen = _nfa.Length;
        int slotsPerThread = captureMode ? (_captureCount + 1) * 2 : 0;

        int pos = scanFrom;
        if (!anchoredAtScanFrom && _prefilter.Kind != PrefilterKind.None)
        {
            int cand = _prefilter.FindNextCandidate(text, pos, maxStart, startAt, out _);
            if (cand < 0) return LinearStatus.NoMatch;
            pos = cand;
        }
        else if (_isStartAnchored && pos != 0)
        {
            return LinearStatus.NoMatch;
        }

        if (anchoredAtScanFrom && _isStartAnchored && pos != 0)
            return LinearStatus.NoMatch;

        int[] currStatesArr = ArrayPool<int>.Shared.Rent(nfaLen);
        int[] nextStatesArr = ArrayPool<int>.Shared.Rent(nfaLen);
        int[] visitedGenArr = ArrayPool<int>.Shared.Rent(nfaLen);
        int[]? currCapsArr = captureMode ? ArrayPool<int>.Shared.Rent(nfaLen * slotsPerThread) : null;
        int[]? nextCapsArr = captureMode ? ArrayPool<int>.Shared.Rent(nfaLen * slotsPerThread) : null;
        int[]? bestCapsArr = captureMode ? ArrayPool<int>.Shared.Rent(slotsPerThread) : null;

        try
        {
            Array.Clear(visitedGenArr, 0, nfaLen);
            int currCount = 0;
            int nextCount = 0;
            int gen = 1;
            bool matched = false;
            var epsStack = new Stack<int>(64);
            var capScratch = captureMode ? new int[slotsPerThread] : null;

            bool unanchored = !anchoredAtScanFrom && !_isStartAnchored;

            for (int i = pos; i <= len; i++)
            {
                if (((i - pos) & 1023) == 0)
                {
                    if (cancellation.IsCancellationRequested) return LinearStatus.Cancelled;
                    if (deadlineTicks != 0 && Stopwatch.GetTimestamp() >= deadlineTicks) return LinearStatus.TimedOut;
                }

                // Surrogate guard: Oniguruma UTF-16LE treats high surrogates as 2-unit characters -> defer to VM!
                if (i < len && (uint)(text[i] - 0xD800) <= 0x3FF)
                    return LinearStatus.FallbackToVm;

                // Spawn new start thread if no match found yet and still within valid start range
                if (!matched && (i == pos || (unanchored && i <= maxStart)))
                {
                    if (currCount == 0 && unanchored && i > pos && _prefilter.Kind != PrefilterKind.None)
                    {
                        int cand = _prefilter.FindNextCandidate(text, i, maxStart, startAt, out _);
                        if (cand < 0) return LinearStatus.NoMatch;
                        if (cand > i)
                        {
                            // Check skipped range did not contain high surrogates? No, cand is strictly BMP start;
                            // if prefilter skipped over something, we only care about surrogate at cand itself.
                            i = cand;
                            if (i < len && (uint)(text[i] - 0xD800) <= 0x3FF)
                                return LinearStatus.FallbackToVm;
                        }
                    }

                    if (captureMode)
                        capScratch.AsSpan().Fill(-1);

                    AddEpsilonClosure(
                        0, i, text, startAt,
                        currStatesArr, ref currCount, currCapsArr, capScratch,
                        slotsPerThread, captureMode, visitedGenArr, gen, epsStack);
                }

                if (currCount == 0)
                {
                    if (matched) break;
                    if (!unanchored || i >= maxStart) break;
                    continue;
                }

                bool hasChar = i < len;
                char ch = hasChar ? text[i] : '\0';
                nextCount = 0;
                gen++;

                for (int t = 0; t < currCount; t++)
                {
                    int pc = currStatesArr[t];
                    var inst = _nfa[pc];

                    if (inst.Op == NfaOp.Match)
                    {
                        matched = true;
                        if (captureMode)
                            Array.Copy(currCapsArr!, t * slotsPerThread, bestCapsArr!, 0, slotsPerThread);
                        else
                            return LinearStatus.Matched;
                        break; // Leftmost-first priority: drop lower-priority threads
                    }

                    if (!hasChar) continue;

                    bool charOk = inst.Op switch
                    {
                        NfaOp.Char => ch == inst.Arg1,
                        NfaOp.CharIgnoreCase => ch == inst.Arg1 || OnigUnicode.Fold(ch) == inst.Arg1,
                        NfaOp.CharClass => _charClasses[inst.Arg1].MatchesBmp(ch),
                        _ => false
                    };

                    if (charOk)
                    {
                        if (captureMode)
                            Array.Copy(currCapsArr!, t * slotsPerThread, capScratch!, 0, slotsPerThread);

                        AddEpsilonClosure(
                            pc + 1, i + 1, text, startAt,
                            nextStatesArr, ref nextCount, nextCapsArr, capScratch,
                            slotsPerThread, captureMode, visitedGenArr, gen, epsStack);
                    }
                }

                // Swap curr <-> next
                (currStatesArr, nextStatesArr) = (nextStatesArr, currStatesArr);
                (currCapsArr, nextCapsArr) = (nextCapsArr, currCapsArr);
                currCount = nextCount;
                gen++;
                if (gen > 1_000_000_000)
                {
                    Array.Clear(visitedGenArr, 0, nfaLen);
                    gen = 1;
                }
            }

            if (matched)
            {
                if (captureMode)
                {
                    int copyLen = Math.Min(captureRegisters.Length, slotsPerThread);
                    bestCapsArr.AsSpan(0, copyLen).CopyTo(captureRegisters);
                }
                return LinearStatus.Matched;
            }

            return LinearStatus.NoMatch;
        }
        finally
        {
            ArrayPool<int>.Shared.Return(currStatesArr);
            ArrayPool<int>.Shared.Return(nextStatesArr);
            ArrayPool<int>.Shared.Return(visitedGenArr);
            if (currCapsArr is not null) ArrayPool<int>.Shared.Return(currCapsArr);
            if (nextCapsArr is not null) ArrayPool<int>.Shared.Return(nextCapsArr);
            if (bestCapsArr is not null) ArrayPool<int>.Shared.Return(bestCapsArr);
        }
    }

    private void AddEpsilonClosure(
        int startPc,
        int pos,
        ReadOnlySpan<char> text,
        int startAt,
        int[] outStates,
        ref int outCount,
        int[]? outCaps,
        int[]? caps,
        int slotsPerThread,
        bool captureMode,
        int[] visitedGen,
        int gen,
        Stack<int> workStack)
    {
        if (!captureMode)
        {
            workStack.Clear();
            workStack.Push(startPc);
            while (workStack.Count > 0)
            {
                int pc = workStack.Pop();
                if (visitedGen[pc] == gen) continue;
                visitedGen[pc] = gen;

                var inst = _nfa[pc];
                switch (inst.Op)
                {
                    case NfaOp.Jump:
                        workStack.Push(inst.Arg1);
                        break;
                    case NfaOp.Split:
                        workStack.Push(inst.Arg2);
                        workStack.Push(inst.Arg1);
                        break;
                    case NfaOp.Save:
                    case NfaOp.ResetCaps:
                        workStack.Push(pc + 1);
                        break;
                    case NfaOp.Assert:
                        if (EvalAssertion((OnigAssertionKind)inst.Arg1, text, pos, startAt))
                            workStack.Push(pc + 1);
                        break;
                    default:
                        outStates[outCount++] = pc;
                        break;
                }
            }
            return;
        }

        AddEpsilonClosureCaptures(startPc, pos, text, startAt, outStates, ref outCount, outCaps!, caps!, slotsPerThread, visitedGen, gen);
    }

    private void AddEpsilonClosureCaptures(
        int pc,
        int pos,
        ReadOnlySpan<char> text,
        int startAt,
        int[] outStates,
        ref int outCount,
        int[] outCaps,
        int[] caps,
        int slotsPerThread,
        int[] visitedGen,
        int gen)
    {
        while (true)
        {
            if (visitedGen[pc] == gen) return;
            visitedGen[pc] = gen;

            var inst = _nfa[pc];
            switch (inst.Op)
            {
                case NfaOp.Jump:
                    pc = inst.Arg1;
                    continue;

                case NfaOp.Split:
                    AddEpsilonClosureCaptures(inst.Arg1, pos, text, startAt, outStates, ref outCount, outCaps, caps, slotsPerThread, visitedGen, gen);
                    pc = inst.Arg2;
                    continue;

                case NfaOp.Save:
                    {
                        int slot = inst.Arg1;
                        int prev = caps[slot];
                        caps[slot] = pos;
                        AddEpsilonClosureCaptures(pc + 1, pos, text, startAt, outStates, ref outCount, outCaps, caps, slotsPerThread, visitedGen, gen);
                        caps[slot] = prev;
                        return;
                    }

                case NfaOp.ResetCaps:
                    {
                        int firstSlot = inst.Arg1 * 2;
                        int endSlot = inst.Arg2 * 2;
                        int count = endSlot - firstSlot;
                        int[] saved = ArrayPool<int>.Shared.Rent(count);
                        try
                        {
                            Array.Copy(caps, firstSlot, saved, 0, count);
                            for (int s = firstSlot; s < endSlot; s++) caps[s] = -1;
                            AddEpsilonClosureCaptures(pc + 1, pos, text, startAt, outStates, ref outCount, outCaps, caps, slotsPerThread, visitedGen, gen);
                            Array.Copy(saved, 0, caps, firstSlot, count);
                        }
                        finally
                        {
                            ArrayPool<int>.Shared.Return(saved);
                        }
                        return;
                    }

                case NfaOp.Assert:
                    if (!EvalAssertion((OnigAssertionKind)inst.Arg1, text, pos, startAt)) return;
                    pc++;
                    continue;

                default:
                    Array.Copy(caps, 0, outCaps, outCount * slotsPerThread, slotsPerThread);
                    outStates[outCount++] = pc;
                    return;
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool EvalAssertion(OnigAssertionKind kind, ReadOnlySpan<char> text, int pos, int startAt)
    {
        int len = text.Length;
        switch (kind)
        {
            case OnigAssertionKind.BufferStart:
                return pos == 0;
            case OnigAssertionKind.BufferEnd:
                return pos == len;
            case OnigAssertionKind.SearchStart:
                return pos == startAt;
            case OnigAssertionKind.LineStart:
                // Oniguruma: ^ matches at 0 or after '\n' (NOT at end after trailing '\n')
                return pos == 0 || (pos < len && text[pos - 1] == '\n');
            case OnigAssertionKind.LineEnd:
                // Oniguruma: $ matches at end or before '\n'
                return pos == len || text[pos] == '\n';
            case OnigAssertionKind.SemiEnd:
                // Oniguruma: \Z matches at end or right before final '\n'
                return pos == len || (pos == len - 1 && text[pos] == '\n');
            case OnigAssertionKind.WordBoundary:
                {
                    bool left = pos > 0 && OnigUnicode.IsStandaloneWordCodePoint(text[pos - 1]);
                    bool right = pos < len && OnigUnicode.IsStandaloneWordCodePoint(text[pos]);
                    return left != right;
                }
            case OnigAssertionKind.NonWordBoundary:
                {
                    bool left = pos > 0 && OnigUnicode.IsStandaloneWordCodePoint(text[pos - 1]);
                    bool right = pos < len && OnigUnicode.IsStandaloneWordCodePoint(text[pos]);
                    return left == right;
                }
            case OnigAssertionKind.AsciiWordBoundary:
                {
                    bool left = pos > 0 && OnigUnicode.IsAsciiWordChar(text[pos - 1]);
                    bool right = pos < len && OnigUnicode.IsAsciiWordChar(text[pos]);
                    return left != right;
                }
            case OnigAssertionKind.AsciiNonWordBoundary:
                {
                    bool left = pos > 0 && OnigUnicode.IsAsciiWordChar(text[pos - 1]);
                    bool right = pos < len && OnigUnicode.IsAsciiWordChar(text[pos]);
                    return left == right;
                }
            default:
                return false;
        }
    }

    private sealed class NfaBuilder
    {
        private readonly List<NfaInst> _insts = new(64);
        private readonly List<SimdScanners.CompiledCharClass> _charClasses = new(16);

        public int Count => _insts.Count;
        public NfaInst[] ToArray() => _insts.ToArray();
        public SimdScanners.CompiledCharClass[] CharClassesToArray() => _charClasses.ToArray();

        public int Emit(NfaOp op, int arg1 = 0, int arg2 = 0)
        {
            int pc = _insts.Count;
            _insts.Add(new NfaInst(op, arg1, arg2));
            return pc;
        }

        private void Patch(int pc, NfaOp op, int arg1, int arg2 = 0) =>
            _insts[pc] = new NfaInst(op, arg1, arg2);

        private int AddClass(SimdScanners.CompiledCharClass cc)
        {
            int idx = _charClasses.Count;
            _charClasses.Add(cc);
            return idx;
        }

        public bool CompileNode(OnigNode node)
        {
            if (_insts.Count >= MaxNfaStates - 16) return false;

            switch (node)
            {
                case EmptyNode:
                    return true;

                case AtomNode atom:
                    if (atom.HasSurrogate) return false;
                    for (int i = 0; i < atom.Text.Length; i++)
                    {
                        char c = atom.Text[i];
                        if (atom.IgnoreCase)
                        {
                            int folded = OnigUnicode.Fold(c);
                            if (folded > 0xFFFF) return false;
                            Emit(NfaOp.CharIgnoreCase, folded);
                        }
                        else
                        {
                            Emit(NfaOp.Char, c);
                        }
                    }
                    return _insts.Count < MaxNfaStates;

                case CharClassNode cc:
                    if (cc.IsEmpty)
                    {
                        // Impossible match -> emit impossible char class
                        Emit(NfaOp.CharClass, AddClass(cc.GetCompiled()));
                        return true;
                    }
                    Emit(NfaOp.CharClass, AddClass(cc.GetCompiled()));
                    return true;

                case SequenceNode seq:
                    for (int i = 0; i < seq.Items.Length; i++)
                        if (!CompileNode(seq.Items[i])) return false;
                    return true;

                case AlternativeNode alt:
                    if (alt.Branches.Length == 0) return true;
                    if (alt.Branches.Length == 1) return CompileNode(alt.Branches[0]);

                    var endJumps = new int[alt.Branches.Length - 1];
                    for (int i = 0; i < alt.Branches.Length - 1; i++)
                    {
                        int splitPc = Emit(NfaOp.Split, _insts.Count + 1, 0);
                        if (!CompileNode(alt.Branches[i])) return false;
                        endJumps[i] = Emit(NfaOp.Jump, 0);
                        Patch(splitPc, NfaOp.Split, splitPc + 1, _insts.Count);
                    }
                    if (!CompileNode(alt.Branches[alt.Branches.Length - 1])) return false;
                    int afterAlt = _insts.Count;
                    for (int i = 0; i < endJumps.Length; i++)
                        Patch(endJumps[i], NfaOp.Jump, afterAlt);
                    return _insts.Count < MaxNfaStates;

                case CaptureNode cap:
                    Emit(NfaOp.Save, cap.Index * 2);
                    if (!CompileNode(cap.Body)) return false;
                    Emit(NfaOp.Save, cap.Index * 2 + 1);
                    return true;

                case AssertionNode asrt:
                    if (asrt.AssertionKind is OnigAssertionKind.TextSegmentBoundary or OnigAssertionKind.NotTextSegmentBoundary)
                        return false;
                    Emit(NfaOp.Assert, (int)asrt.AssertionKind);
                    return true;

                case QuantifierNode q:
                    return CompileQuantifier(q);

                default:
                    return false;
            }
        }

        private bool CompileQuantifier(QuantifierNode q)
        {
            // Possessive quantifiers have non-regular semantics (they cannot backtrack), so only Greedy/NonGreedy
            if (q.QuantifierType == QuantifierType.Possessive)
                return false;

            if (q.Min > 64 || (q.Max != int.MaxValue && q.Max > 128))
                return false;

            bool greedy = q.QuantifierType == QuantifierType.Greedy;

            // Emit mandatory repetitions
            for (int i = 0; i < q.Min; i++)
            {
                if (q.CaptureStart > 0)
                    Emit(NfaOp.ResetCaps, q.CaptureStart, q.CaptureEnd);
                if (!CompileNode(q.Body)) return false;
            }

            if (q.Max == int.MaxValue)
            {
                // Unbounded loop
                int loopStart = _insts.Count;
                int splitPc = Emit(NfaOp.Split, 0, 0);
                int bodyStart = _insts.Count;
                if (q.CaptureStart > 0)
                    Emit(NfaOp.ResetCaps, q.CaptureStart, q.CaptureEnd);
                if (!CompileNode(q.Body)) return false;
                Emit(NfaOp.Jump, loopStart);
                int exitPc = _insts.Count;
                if (greedy)
                    Patch(splitPc, NfaOp.Split, bodyStart, exitPc);
                else
                    Patch(splitPc, NfaOp.Split, exitPc, bodyStart);
                return _insts.Count < MaxNfaStates;
            }

            // Bounded optional repetitions (q.Max - q.Min)
            int optCount = q.Max - q.Min;
            for (int i = 0; i < optCount; i++)
            {
                int splitPc = Emit(NfaOp.Split, 0, 0);
                int bodyStart = _insts.Count;
                if (q.CaptureStart > 0)
                    Emit(NfaOp.ResetCaps, q.CaptureStart, q.CaptureEnd);
                if (!CompileNode(q.Body)) return false;
                int exitPc = _insts.Count;
                if (greedy)
                    Patch(splitPc, NfaOp.Split, bodyStart, exitPc);
                else
                    Patch(splitPc, NfaOp.Split, exitPc, bodyStart);
            }
            return _insts.Count < MaxNfaStates;
        }
    }

    /// <summary>
    /// Minterm-Compressed Lazy DFA for O(n) IsMatch (directly from Regine: pre-multiplied state offsets,
    /// ASCII O(1) class lookup, binary-search non-ASCII minterms, automatic surrogate bail-out).
    /// </summary>
    private sealed class LazyDfa
    {
        private const int TransAccept = -1;
        private const int TransDead = -2;

        private readonly NfaInst[] _nfa;
        private readonly SimdScanners.CompiledCharClass[] _charClasses;
        private readonly int _numWords;
        private readonly bool _isStartAnchored;
        private readonly int _minLength;
        private readonly Prefilter _prefilter;

        private readonly byte[] _asciiClasses; // 128 entries
        private readonly char[] _nonAsciiBounds;
        private readonly byte[] _nonAsciiClasses;
        private readonly int _numClasses;

        private readonly object _lock = new();
        private readonly List<ulong[]> _stateSets = new(32);
        private readonly Dictionary<StateSetKey, int> _stateMap = new(32);
        private bool[] _isAccept = new bool[32];
        private bool[] _isAcceptAtEnd = new bool[32];
        private int[] _transitions; // flat [state * _numClasses + cls], value: 0 = uncomputed, >0 = nextStateOff, -1 = accept, -2 = dead

        private readonly int _deadState;
        private readonly int _startAtZeroState;
        private readonly int _startUnanchoredState;

        private LazyDfa(
            NfaInst[] nfa,
            SimdScanners.CompiledCharClass[] charClasses,
            bool isStartAnchored,
            int minLength,
            Prefilter prefilter,
            byte[] asciiClasses,
            char[] nonAsciiBounds,
            byte[] nonAsciiClasses,
            int numClasses)
        {
            _nfa = nfa;
            _charClasses = charClasses;
            _numWords = (nfa.Length + 63) >> 6;
            _isStartAnchored = isStartAnchored;
            _minLength = minLength;
            _prefilter = prefilter;
            _asciiClasses = asciiClasses;
            _nonAsciiBounds = nonAsciiBounds;
            _nonAsciiClasses = nonAsciiClasses;
            _numClasses = numClasses;
            _transitions = new int[32 * numClasses];

            // State 0: dead (empty set) — reserved so stateOff > 0 for all live states!
            _deadState = GetOrCreateState(new ulong[_numWords]);

            // State 1: start at index 0 (BufferStart satisfied)
            var s0 = new ulong[_numWords];
            EpsilonClosure(s0, 0, atStart: true, atEnd: false);
            _startAtZeroState = GetOrCreateState(s0);

            // State 2: start at index > 0 (BufferStart NOT satisfied)
            var sUn = new ulong[_numWords];
            EpsilonClosure(sUn, 0, atStart: false, atEnd: false);
            _startUnanchoredState = GetOrCreateState(sUn);
        }

        public static LazyDfa? TryCreate(
            NfaInst[] nfa,
            SimdScanners.CompiledCharClass[] charClasses,
            bool isStartAnchored,
            int minLength,
            Prefilter prefilter)
        {
            // Only pure DFA assertions (BufferStart / BufferEnd) are supported in Lazy DFA;
            // LineStart, LineEnd, SemiEnd, WordBoundary use PikeVM!
            for (int i = 0; i < nfa.Length; i++)
            {
                if (nfa[i].Op == NfaOp.Assert)
                {
                    var k = (OnigAssertionKind)nfa[i].Arg1;
                    if (k != OnigAssertionKind.BufferStart && k != OnigAssertionKind.BufferEnd)
                        return null;
                }
            }

            // Collect BMP minterm split points
            var splitSet = new SortedSet<int> { 0, 0x10000 };
            for (int i = 0; i < nfa.Length; i++)
            {
                var inst = nfa[i];
                if (inst.Op == NfaOp.Char)
                {
                    int c = inst.Arg1;
                    splitSet.Add(c);
                    splitSet.Add(c + 1);
                }
                else if (inst.Op == NfaOp.CharIgnoreCase)
                {
                    var members = OnigUnicode.CaseClass(inst.Arg1);
                    for (int m = 0; m < members.Length; m++)
                    {
                        int cp = members[m];
                        if (cp <= 0xFFFF)
                        {
                            splitSet.Add(cp);
                            splitSet.Add(cp + 1);
                        }
                    }
                }
                else if (inst.Op == NfaOp.CharClass)
                {
                    var ranges = charClasses[inst.Arg1].Ranges;
                    for (int r = 0; r < ranges.Length; r++)
                    {
                        int s = ranges[r].Start;
                        int e = ranges[r].End;
                        if (s > 0xFFFF) break;
                        if (e > 0xFFFF) e = 0xFFFF;
                        splitSet.Add(s);
                        splitSet.Add(e + 1);
                    }
                }
                if (splitSet.Count > 256) return null;
            }

            var splits = new int[splitSet.Count];
            splitSet.CopyTo(splits);
            int numIntervals = splits.Length - 1;
            if (numIntervals <= 0 || numIntervals > 255) return null;

            // Compress identical signature intervals into equivalence classes
            int numWords = (nfa.Length + 63) >> 6;
            var sigMap = new Dictionary<StateSetKey, byte>(numIntervals);
            var intervalClass = new byte[numIntervals];
            int nextClass = 0;

            for (int iv = 0; iv < numIntervals; iv++)
            {
                char rep = (char)splits[iv];
                var sig = new ulong[numWords];
                for (int pc = 0; pc < nfa.Length; pc++)
                {
                    var inst = nfa[pc];
                    bool ok = inst.Op switch
                    {
                        NfaOp.Char => rep == inst.Arg1,
                        NfaOp.CharIgnoreCase => rep == inst.Arg1 || OnigUnicode.Fold(rep) == inst.Arg1,
                        NfaOp.CharClass => charClasses[inst.Arg1].MatchesBmp(rep),
                        _ => false
                    };
                    if (ok) sig[pc >> 6] |= 1UL << (pc & 63);
                }
                var key = new StateSetKey(sig);
                if (!sigMap.TryGetValue(key, out byte cls))
                {
                    cls = (byte)nextClass++;
                    sigMap[key] = cls;
                }
                intervalClass[iv] = cls;
            }

            if (nextClass == 0 || nextClass > 255) return null;

            var asciiClasses = new byte[128];
            var nonAsciiBoundsList = new List<char>(32);
            var nonAsciiClassesList = new List<byte>(32);

            for (int iv = 0; iv < numIntervals; iv++)
            {
                int lo = splits[iv];
                int hi = splits[iv + 1] - 1;
                byte cls = intervalClass[iv];

                if (lo < 128)
                {
                    int asciiHi = Math.Min(hi, 127);
                    for (int c = lo; c <= asciiHi; c++)
                        asciiClasses[c] = cls;
                }
                if (hi >= 128)
                {
                    int naLo = Math.Max(lo, 128);
                    if (nonAsciiClassesList.Count == 0 || nonAsciiClassesList[nonAsciiClassesList.Count - 1] != cls)
                    {
                        nonAsciiBoundsList.Add((char)naLo);
                        nonAsciiClassesList.Add(cls);
                    }
                }
            }

            if (nonAsciiBoundsList.Count == 0)
            {
                nonAsciiBoundsList.Add((char)128);
                nonAsciiClassesList.Add(0);
            }

            return new LazyDfa(
                nfa, charClasses, isStartAnchored, minLength, prefilter,
                asciiClasses, nonAsciiBoundsList.ToArray(), nonAsciiClassesList.ToArray(), nextClass);
        }

        // Returns: 1 = Matched, 0 = NoMatch, -1 = CacheFull (use PikeVM), -2 = TimedOut, -3 = Cancelled, -4 = Surrogate (use VM)
        [MethodImpl(Polyfill.AggressiveOptimization)]
        public int IsMatch(
            ReadOnlySpan<char> text,
            int scanFrom,
            int maxStart,
            int searchStart,
            long deadlineTicks,
            CancellationToken cancellation)
        {
            int len = text.Length;
            int pos = scanFrom;
            var prefilter = _prefilter;
            bool hasPrefilter = prefilter.Kind != PrefilterKind.None && !_isStartAnchored;

            if (hasPrefilter)
            {
                int cand = prefilter.FindNextCandidate(text, pos, maxStart, searchStart, out _);
                if (cand < 0) return 0;
                pos = cand;
            }
            else if (_isStartAnchored && pos != 0)
            {
                return 0;
            }

            int numClasses = _numClasses;
            int startState = pos == 0 ? _startAtZeroState : _startUnanchoredState;
            if (_isAccept[startState]) return 1;
            if (startState == _deadState) return 0;

            int stateOff = startState * numClasses;
            int startUnanchoredOff = _startUnanchoredState * numClasses;
            int[] trans = _transitions;
            ref int transRef = ref Polyfill.GetArrayDataReference(trans);
            ref byte asciiRef = ref Polyfill.GetArrayDataReference(_asciiClasses);
            ref char textRef = ref MemoryMarshal.GetReference(text);

            if (!hasPrefilter)
            {
                for (int i = pos; i < len; i++)
                {
                    if ((i & 4095) == 0)
                    {
                        if (cancellation.IsCancellationRequested) return -3;
                        if (deadlineTicks != 0 && Stopwatch.GetTimestamp() >= deadlineTicks) return -2;
                    }
                    char ch = Unsafe.Add(ref textRef, i);
                    int cls;
                    if (ch < 128)
                    {
                        cls = Unsafe.Add(ref asciiRef, ch);
                    }
                    else
                    {
                        if ((uint)(ch - 0xD800) <= 0x3FF) return -4;
                        cls = ClassifyNonAscii(ch);
                    }
                    int next = Unsafe.Add(ref transRef, stateOff + cls);
                    if (next > 0)
                    {
                        stateOff = next;
                        continue;
                    }
                    if (next == TransAccept) return 1;
                    if (next == TransDead) return 0;

                    next = ComputeTransitionEncoded(stateOff / numClasses, cls, ch);
                    if (next == int.MinValue) return -1;
                    if (next == TransAccept) return 1;
                    if (next == TransDead) return 0;
                    trans = _transitions;
                    transRef = ref Polyfill.GetArrayDataReference(trans);
                    stateOff = next;
                }
            }
            else
            {
                for (int i = pos; i < len; i++)
                {
                    if ((i & 4095) == 0)
                    {
                        if (cancellation.IsCancellationRequested) return -3;
                        if (deadlineTicks != 0 && Stopwatch.GetTimestamp() >= deadlineTicks) return -2;
                    }
                    char ch = Unsafe.Add(ref textRef, i);
                    int cls;
                    if (ch < 128)
                    {
                        cls = Unsafe.Add(ref asciiRef, ch);
                    }
                    else
                    {
                        if ((uint)(ch - 0xD800) <= 0x3FF) return -4;
                        cls = ClassifyNonAscii(ch);
                    }
                    int next = Unsafe.Add(ref transRef, stateOff + cls);
                    if (next <= 0)
                    {
                        if (next == TransAccept) return 1;
                        if (next == TransDead) return 0;
                        next = ComputeTransitionEncoded(stateOff / numClasses, cls, ch);
                        if (next == int.MinValue) return -1;
                        if (next == TransAccept) return 1;
                        if (next == TransDead) return 0;
                        trans = _transitions;
                        transRef = ref Polyfill.GetArrayDataReference(trans);
                    }
                    stateOff = next;
                    if (stateOff == startUnanchoredOff && i + 1 < len)
                    {
                        int cand = prefilter.FindNextCandidate(text, i + 1, maxStart, searchStart, out _);
                        if (cand < 0) return 0;
                        i = cand - 1;
                    }
                }
            }

            return _isAcceptAtEnd[stateOff / numClasses] ? 1 : 0;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private int ClassifyNonAscii(char c)
        {
            var bounds = _nonAsciiBounds;
            int lo = 0, hi = bounds.Length - 1;
            int idx = 0;
            while (lo <= hi)
            {
                int mid = (int)((uint)(lo + hi) >> 1);
                if (bounds[mid] <= c) { idx = mid; lo = mid + 1; }
                else hi = mid - 1;
            }
            return _nonAsciiClasses[idx];
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private int ComputeTransitionEncoded(int state, int cls, char repChar)
        {
            lock (_lock)
            {
                int offset = state * _numClasses + cls;
                if (offset < _transitions.Length && _transitions[offset] != 0)
                    return _transitions[offset];

                if (_stateSets.Count >= MaxDfaStates)
                    return int.MinValue;

                var curSet = _stateSets[state];
                var nextSet = new ulong[_numWords];
                if (!_isStartAnchored)
                    EpsilonClosure(nextSet, 0, atStart: false, atEnd: false);

                for (int w = 0; w < _numWords; w++)
                {
                    ulong bits = curSet[w];
                    while (bits != 0)
                    {
                        int bit = Polyfill.TrailingZeroCount(bits);
                        bits &= bits - 1;
                        int pc = (w << 6) + bit;
                        var inst = _nfa[pc];
                        bool ok = inst.Op switch
                        {
                            NfaOp.Char => repChar == inst.Arg1,
                            NfaOp.CharIgnoreCase => repChar == inst.Arg1 || OnigUnicode.Fold(repChar) == inst.Arg1,
                            NfaOp.CharClass => _charClasses[inst.Arg1].MatchesBmp(repChar),
                            _ => false
                        };
                        if (ok) EpsilonClosure(nextSet, pc + 1, atStart: false, atEnd: false);
                    }
                }

                int nextState = GetOrCreateState(nextSet);
                int encoded = _isAccept[nextState] ? TransAccept
                    : (nextState == _deadState ? TransDead : nextState * _numClasses);
                EnsureTransitionCapacity(Math.Max(state, nextState) + 1);
                _transitions[state * _numClasses + cls] = encoded;
                return encoded;
            }
        }

        private void EpsilonClosure(ulong[] set, int pc, bool atStart, bool atEnd)
        {
            int w = pc >> 6;
            ulong bit = 1UL << (pc & 63);
            if ((set[w] & bit) != 0) return;
            set[w] |= bit;

            var inst = _nfa[pc];
            switch (inst.Op)
            {
                case NfaOp.Jump:
                    EpsilonClosure(set, inst.Arg1, atStart, atEnd);
                    break;
                case NfaOp.Split:
                    EpsilonClosure(set, inst.Arg1, atStart, atEnd);
                    EpsilonClosure(set, inst.Arg2, atStart, atEnd);
                    break;
                case NfaOp.Save:
                case NfaOp.ResetCaps:
                    EpsilonClosure(set, pc + 1, atStart, atEnd);
                    break;
                case NfaOp.Assert:
                    if ((OnigAssertionKind)inst.Arg1 == OnigAssertionKind.BufferStart && atStart)
                        EpsilonClosure(set, pc + 1, atStart, atEnd);
                    else if ((OnigAssertionKind)inst.Arg1 == OnigAssertionKind.BufferEnd && atEnd)
                        EpsilonClosure(set, pc + 1, atStart, atEnd);
                    break;
            }
        }

        private int GetOrCreateState(ulong[] set)
        {
            var key = new StateSetKey(set);
            if (_stateMap.TryGetValue(key, out int existing))
                return existing;

            int id = _stateSets.Count;
            _stateSets.Add(set);
            bool accept = false;
            for (int w = 0; w < _numWords; w++)
            {
                ulong bits = set[w];
                while (bits != 0)
                {
                    int b = Polyfill.TrailingZeroCount(bits);
                    bits &= bits - 1;
                    if (_nfa[(w << 6) + b].Op == NfaOp.Match) { accept = true; break; }
                }
                if (accept) break;
            }

            bool acceptAtEnd = accept;
            if (!acceptAtEnd)
            {
                var endSet = new ulong[_numWords];
                for (int w = 0; w < _numWords; w++)
                {
                    ulong bits = set[w];
                    while (bits != 0)
                    {
                        int b = Polyfill.TrailingZeroCount(bits);
                        bits &= bits - 1;
                        EpsilonClosure(endSet, (w << 6) + b, atStart: false, atEnd: true);
                    }
                }
                for (int w = 0; w < _numWords; w++)
                {
                    ulong bits = endSet[w];
                    while (bits != 0)
                    {
                        int b = Polyfill.TrailingZeroCount(bits);
                        bits &= bits - 1;
                        if (_nfa[(w << 6) + b].Op == NfaOp.Match) { acceptAtEnd = true; break; }
                    }
                    if (acceptAtEnd) break;
                }
            }

            if (id >= _isAccept.Length)
            {
                int newLen = Math.Max(_isAccept.Length * 2, id + 1);
                var nextAccept = new bool[newLen];
                Array.Copy(_isAccept, nextAccept, _isAccept.Length);
                _isAccept = nextAccept;

                var nextAcceptEnd = new bool[newLen];
                Array.Copy(_isAcceptAtEnd, nextAcceptEnd, _isAcceptAtEnd.Length);
                _isAcceptAtEnd = nextAcceptEnd;
            }
            _isAccept[id] = accept;
            _isAcceptAtEnd[id] = acceptAtEnd;
            _stateMap[key] = id;
            EnsureTransitionCapacity(id + 1);
            return id;
        }

        private void EnsureTransitionCapacity(int stateCount)
        {
            int needed = stateCount * _numClasses;
            if (needed <= _transitions.Length) return;
            int newSize = Math.Max(_transitions.Length * 2, needed);
            var next = new int[newSize];
            Array.Copy(_transitions, next, _transitions.Length);
            _transitions = next;
        }

        private readonly struct StateSetKey : IEquatable<StateSetKey>
        {
            private readonly ulong[] _words;
            private readonly int _hash;

            public StateSetKey(ulong[] words)
            {
                _words = words;
                ulong h = 0x9E3779B97F4A7C15UL;
                for (int i = 0; i < words.Length; i++)
                {
                    h ^= words[i] + 0x9E3779B97F4A7C15UL + (h << 6) + (h >> 2);
                }
                _hash = (int)(h ^ (h >> 32));
            }

            public bool Equals(StateSetKey other)
            {
                if (_words.Length != other._words.Length) return false;
                for (int i = 0; i < _words.Length; i++)
                    if (_words[i] != other._words[i]) return false;
                return true;
            }

            public override bool Equals(object? obj) => obj is StateSetKey k && Equals(k);
            public override int GetHashCode() => _hash;
        }
    }
}
