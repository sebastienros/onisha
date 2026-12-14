using System.Buffers;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Onisha.Analysis;
using Onisha.Ast;
using Onisha.FastPaths;
using Onisha.Simd;
using Onisha.Unicode;

namespace Onisha.Bytecode;

/// <summary>
/// Reusable scratch storage for Tier-0 Bytecode VM (owned by <see cref="OnigWorkspace"/> or <see cref="OnigScanner"/>
/// for zero-allocation warm searches, or transiently rented from <see cref="ArrayPool{T}"/> for stateless calls).
/// </summary>
internal sealed class BytecodeVmState
{
    public const int FrameWidth = 5;
    public int[] Stack = new int[FrameWidth * 32];
    public int[] Undo = new int[64];
    public int[] Regs = new int[64];
    public ulong[] Memo = [];
    public bool MemoOn;
    public int MemoVersion;
    public long MemoAfter = 128;
    public long LastWork;
    public int LastRequired;
    public int LeadingEnd = -1;
    public int LastAttemptStart;

    public int MemoStarted => MemoOn ? MemoVersion : 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void EnsureRegs(int needed)
    {
        if (Regs.Length < needed)
            Regs = new int[Math.Max(needed, Regs.Length * 2)];
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public void GrowStack(int needed) => Array.Resize(ref Stack, Math.Max(needed, Stack.Length * 2));

    [MethodImpl(MethodImplOptions.NoInlining)]
    public void GrowUndo(int needed) => Array.Resize(ref Undo, Math.Max(needed, Undo.Length * 2));

    public ulong[]? StartMemo(BytecodeProgram program, int textLen)
    {
        long totalBits = (long)program.MemoSlotCount * (textLen + 1);
        if (totalBits > (1L << 25)) return null;
        int words = (int)((totalBits + 63) >> 6);
        if (Memo.Length < words) Memo = new ulong[words];
        else Array.Clear(Memo, 0, words);
        MemoOn = true;
        MemoVersion++;
        return Memo;
    }
}

/// <summary>
/// Engine 2: Tier-0 Oniguruma Bytecode Virtual Machine (100% NativeAOT-safe and netstandard2.0/net481-safe!).
/// Combines Regine's [SkipLocalsInit] zero-stackalloc deterministic fast path &amp; SIMD superinstructions
/// with full Oniguruma 6.9.10 semantics (variable-length lookbehind, \g calls, \K, \G, \X/\y, failure memo).
/// </summary>
[SkipLocalsInit]
public static class BytecodeInterpreter
{
    private const int FrameWidth = BytecodeVmState.FrameWidth;
    private const int Choice = 0;
    private const int RunBackBmp = 1;
    private const int RunBackGeneral = 2;
    private const int LazyRunBmp = 3;
    private const int LazyRunGeneral = 4;
    private const int GreedyUntilCharBack = 5;
    private const int LazyUntilChar = 6;
    private const int BehindNext = 7;
    private const int AbsentBack = 8;
    private const int BarrierAtomic = 10;
    private const int BarrierLook = 11;
    private const int BarrierNotLook = 12;
    private const int BarrierBehind = 13;
    private const int BarrierNotBehind = 14;
    private const int BarrierCond = 15;

    private const long PollStride = 4096;
    private const int MemoBitsPerWorkShift = 11;
    internal const int RequiredUnknown = -2;

    [MethodImpl(Polyfill.AggressiveOptimization)]
    internal static MatchStatus Search(
        BytecodeProgram program,
        ReadOnlySpan<char> input,
        int startAt,
        int scanFrom,
        Span<int> captureRegisters,
        BytecodeVmState? state,
        int backtrackBudget,
        long maxWork,
        long deadlineTicks,
        CancellationToken cancellation,
        int requiredAt = RequiredUnknown)
    {
        if (cancellation.IsCancellationRequested) return MatchStatus.Cancelled;
        if (deadlineTicks != 0 && Stopwatch.GetTimestamp() >= deadlineTicks) return MatchStatus.TimedOut;

        int end = input.Length;
        int minLen = program.MinMatchLength;
        if ((uint)startAt > (uint)end || (uint)scanFrom > (uint)end)
            return MatchStatus.NoMatch;

        int last = end - minLen;
        if (last < scanFrom) return MatchStatus.NoMatch;

        var prefilter = program.Prefilter;
        bool skipRedundantReq = requiredAt == RequiredUnknown
            && prefilter.Kind is PrefilterKind.InnerLiteralWithPrefixClass or PrefilterKind.LeadingLiteral
            && ((prefilter.RequiredLiteral is not null && prefilter.Literal == prefilter.RequiredLiteral && prefilter.IgnoreCaseLiteral is null)
                || (prefilter.InnerClass is not null && prefilter.RequiredLiteral is null));
        if (prefilter.HasRequired && !skipRedundantReq)
        {
            if (requiredAt == RequiredUnknown)
                requiredAt = prefilter.FindLastRequired(input);
            if (state is not null) state.LastRequired = requiredAt;
            if (requiredAt < scanFrom) return MatchStatus.NoMatch;
            if (requiredAt < last) last = requiredAt;
        }
        else if (state is not null)
        {
            state.LastRequired = requiredAt;
        }

        // Fast zero-stackalloc straight-line deterministic path!
        if (program.IsDeterministic && maxWork == 0 && !cancellation.CanBeCanceled)
            return SearchDeterministic(program, input, startAt, scanFrom, last, captureRegisters, deadlineTicks);

        var vm = state ?? RentTransientState();
        vm.LastWork = 0;
        vm.MemoOn = false;
        vm.EnsureRegs(program.RegisterCount);

        long workLimit = maxWork > 0 ? maxWork : long.MaxValue;
        int btBudget = backtrackBudget > 0 ? backtrackBudget : int.MaxValue;
        int pos = scanFrom;
        int candChecks = 0;

        while (pos <= last)
        {
            if ((++candChecks & 255) == 0)
            {
                if (cancellation.IsCancellationRequested) return MatchStatus.Cancelled;
                if (deadlineTicks != 0 && Stopwatch.GetTimestamp() >= deadlineTicks) return MatchStatus.TimedOut;
            }

            int cand = prefilter.FindNextCandidate(input, pos, last, startAt, out int failAdvanceTo);
            if (cand < 0 || cand > last) return MatchStatus.NoMatch;

            if (SpecializedMatcher.IsInsideSurrogatePairFrom(input, startAt, cand))
            {
                pos = cand + 1;
                continue;
            }

            var status = AttemptAt(program, input, cand, startAt, captureRegisters, vm, ref btBudget, workLimit, deadlineTicks, cancellation);
            if (status != MatchStatus.NoMatch)
                return status;

            int next = NextStart(input, cand, vm.LeadingEnd) + 1;
            pos = failAdvanceTo > next ? failAdvanceTo : next;
        }

        return MatchStatus.NoMatch;
    }

    /// <summary>
    /// Single-start attempt for <see cref="OnigScanner"/> position-lead walks: shares work budget &amp; failure memo across attempts!
    /// </summary>
    [MethodImpl(Polyfill.AggressiveOptimization)]
    internal static MatchStatus MatchAt(
        BytecodeProgram program,
        ReadOnlySpan<char> input,
        int pos,
        int searchStart,
        Span<int> captureRegisters,
        BytecodeVmState vm,
        long priorWork,
        int priorMemo,
        long maxWork,
        long deadlineTicks,
        CancellationToken cancellation)
    {
        if (cancellation.IsCancellationRequested) return MatchStatus.Cancelled;
        if (deadlineTicks != 0 && Stopwatch.GetTimestamp() >= deadlineTicks) return MatchStatus.TimedOut;

        if (program.IsDeterministic && priorWork == 0 && !cancellation.CanBeCanceled)
        {
            ref char inputRef = ref MemoryMarshal.GetReference(input);
            int capRegsLen = Math.Min(captureRegisters.Length, program.GroupCount * 2);
            if (!program.AllCapturesUnconditional && capRegsLen > 2)
                captureRegisters.Slice(2, capRegsLen - 2).Fill(-1);
            int leadingEnd = -1;
            int endPos = RunDeterministicAt(program, input, ref inputRef, input.Length, pos, searchStart, captureRegisters, out int keepPos, ref leadingEnd);
            vm.LastWork = 0;
            vm.MemoOn = false;
            vm.LeadingEnd = leadingEnd;
            if (endPos >= 0)
            {
                if (captureRegisters.Length >= 2)
                {
                    captureRegisters[0] = keepPos >= 0 ? Math.Min(keepPos, endPos) : pos;
                    captureRegisters[1] = endPos;
                }
                return MatchStatus.Matched;
            }
            return MatchStatus.NoMatch;
        }

        vm.LastWork = priorWork;
        vm.MemoOn = priorMemo != 0 && priorMemo == vm.MemoVersion;
        vm.EnsureRegs(program.RegisterCount);

        long workLimit = maxWork > 0 ? maxWork : long.MaxValue;
        int btBudget = int.MaxValue;
        return AttemptAt(program, input, pos, searchStart, captureRegisters, vm, ref btBudget, workLimit, deadlineTicks, cancellation);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static int NextStart(ReadOnlySpan<char> input, int pos, int leadingEnd)
    {
        if (leadingEnd > pos) pos = leadingEnd;
        return pos + 1 < input.Length && char.IsHighSurrogate(input[pos]) ? pos + 1 : pos;
    }

    [ThreadStatic]
    private static BytecodeVmState? t_transientState;

    private static BytecodeVmState RentTransientState() => t_transientState ??= new BytecodeVmState();

    // ---- Zero-Stackalloc Deterministic Fast Path (copied from Regine!) ----

    [MethodImpl(Polyfill.AggressiveOptimization)]
    private static MatchStatus SearchDeterministic(
        BytecodeProgram program,
        ReadOnlySpan<char> input,
        int startAt,
        int scanFrom,
        int last,
        Span<int> captureRegisters,
        long deadlineTicks)
    {
        ref char inputRef = ref MemoryMarshal.GetReference(input);
        int inputLen = input.Length;
        int capRegsLen = Math.Min(captureRegisters.Length, program.GroupCount * 2);
        bool needFill = !program.AllCapturesUnconditional && capRegsLen > 2;
        var prefilter = program.Prefilter;
        int pos = scanFrom;
        int candChecks = 0;

        while (pos <= last)
        {
            if (deadlineTicks != 0 && (++candChecks & 255) == 0 && Stopwatch.GetTimestamp() >= deadlineTicks)
                return MatchStatus.TimedOut;

            int cand = prefilter.FindNextCandidate(input, pos, last, startAt, out int failAdvanceTo);
            if (cand < 0 || cand > last) return MatchStatus.NoMatch;

            if (SpecializedMatcher.IsInsideSurrogatePairFrom(input, startAt, cand))
            {
                pos = cand + 1;
                continue;
            }

            if (needFill) captureRegisters.Slice(2, capRegsLen - 2).Fill(-1);
            int leadingEnd = -1;
            int endPos = RunDeterministicAt(program, input, ref inputRef, inputLen, cand, startAt, captureRegisters, out int keepPos, ref leadingEnd);
            if (endPos >= 0)
            {
                if (captureRegisters.Length >= 2)
                {
                    captureRegisters[0] = keepPos >= 0 ? Math.Min(keepPos, endPos) : cand;
                    captureRegisters[1] = endPos;
                }
                return MatchStatus.Matched;
            }

            int next = NextStart(input, cand, leadingEnd) + 1;
            pos = failAdvanceTo > next ? failAdvanceTo : next;
        }
        return MatchStatus.NoMatch;
    }

    [MethodImpl(Polyfill.AggressiveOptimization)]
    private static int RunDeterministicAt(
        BytecodeProgram program,
        ReadOnlySpan<char> input,
        ref char textRef,
        int textLen,
        int pos,
        int searchStart,
        Span<int> capRegs,
        out int keepPos,
        ref int leadingEnd)
    {
        keepPos = -1;
        ref int codeRef = ref Polyfill.GetArrayDataReference(program.Code);
        var literals = program.Literals;
        var asciiIcLits = program.AsciiIcLiterals;
        var charClasses = program.CharClasses;
        var litTables = program.LiteralTables;
        bool writeCaps = capRegs.Length > 2;
        int leadingRunPc = program.LeadingRunPc;
        int ip = 0;

        while (true)
        {
            int curPc = ip;
            switch ((OpCode)Unsafe.Add(ref codeRef, ip++))
            {
                case OpCode.Success:
                    return pos;

                case OpCode.MatchChar:
                    {
                        int ch = Unsafe.Add(ref codeRef, ip++);
                        if (pos < textLen && Unsafe.Add(ref textRef, pos) == ch) { pos++; continue; }
                        return -1;
                    }

                case OpCode.MatchCharIC2:
                    {
                        int c0 = Unsafe.Add(ref codeRef, ip++);
                        int c1 = Unsafe.Add(ref codeRef, ip++);
                        if (pos < textLen)
                        {
                            char c = Unsafe.Add(ref textRef, pos);
                            if (c == c0 || c == c1) { pos++; continue; }
                        }
                        return -1;
                    }

                case OpCode.MatchLiteral:
                    {
                        string lit = literals[Unsafe.Add(ref codeRef, ip++)];
                        int nLen = lit.Length;
                        if (pos + nLen <= textLen && SimdScanners.EqualsLiteralAt(ref textRef, pos, lit)) { pos += nLen; continue; }
                        return -1;
                    }

                case OpCode.MatchLiteralAsciiIC:
                    {
                        var ic = asciiIcLits[Unsafe.Add(ref codeRef, ip++)];
                        int nLen = ic.Length;
                        if (pos + nLen <= textLen && SimdScanners.EqualsAsciiIgnoreCaseAt(ref textRef, pos, ic)) { pos += nLen; continue; }
                        return -1;
                    }

                case OpCode.MatchCharClassBmp:
                    {
                        var cc = charClasses[Unsafe.Add(ref codeRef, ip++)];
                        if (pos < textLen && cc.MatchesBmp(Unsafe.Add(ref textRef, pos))) { pos++; continue; }
                        return -1;
                    }

                case OpCode.MatchCharClass:
                    {
                        var cc = charClasses[Unsafe.Add(ref codeRef, ip++)];
                        int w = cc.MatchWidthAt(ref textRef, textLen, pos);
                        if (w > 0) { pos += w; continue; }
                        return -1;
                    }

                case OpCode.MatchAnyNL:
                    if (pos < textLen && Unsafe.Add(ref textRef, pos) != '\n')
                    {
                        OnigUnicode.CodePointAt(ref textRef, textLen, pos, out int w);
                        if (pos + w <= textLen) { pos += w; continue; }
                    }
                    return -1;

                case OpCode.MatchAny:
                    if (pos < textLen)
                    {
                        OnigUnicode.CodePointAt(ref textRef, textLen, pos, out int w);
                        if (pos + w <= textLen) { pos += w; continue; }
                    }
                    return -1;

                case OpCode.AtomicLoopBmp:
                    {
                        var cc = charClasses[Unsafe.Add(ref codeRef, ip++)];
                        int min = Unsafe.Add(ref codeRef, ip++);
                        int max = Unsafe.Add(ref codeRef, ip++);
                        int avail = textLen - pos;
                        if (avail < min)
                        {
                            if (curPc == leadingRunPc && leadingEnd < 0) leadingEnd = textLen;
                            return -1;
                        }
                        int capLen = max < avail ? max : avail;
                        int run = cc.CountMatchingPrefixBmp(input.Slice(pos, capLen));
                        pos += run;
                        if (curPc == leadingRunPc && leadingEnd < 0) leadingEnd = pos;
                        if (run < min) return -1;
                        continue;
                    }

                case OpCode.AtomicLoopGeneral:
                    {
                        int kind = Unsafe.Add(ref codeRef, ip++);
                        int arg = Unsafe.Add(ref codeRef, ip++);
                        int min = Unsafe.Add(ref codeRef, ip++);
                        int max = Unsafe.Add(ref codeRef, ip++);
                        int count = ConsumeGeneralRun(charClasses, input, ref textRef, textLen, ref pos, kind, arg, min, max, out _);
                        if (curPc == leadingRunPc && leadingEnd < 0) leadingEnd = pos;
                        if (count < min) return -1;
                        continue;
                    }

                case OpCode.DisjointAltLoop:
                    {
                        var cc0 = charClasses[Unsafe.Add(ref codeRef, ip++)];
                        var b1First = charClasses[Unsafe.Add(ref codeRef, ip++)];
                        var b1Second = charClasses[Unsafe.Add(ref codeRef, ip++)];
                        int min = Unsafe.Add(ref codeRef, ip++);
                        int capIndex = Unsafe.Add(ref codeRef, ip++);
                        bool writeLoopCap = writeCaps && capIndex > 0 && capIndex * 2 + 1 < capRegs.Length;
                        int loopStart = pos;
                        while (pos < textLen)
                        {
                            int run = cc0.CountMatchingPrefixBmp(input.Slice(pos));
                            if (run > 0)
                            {
                                pos += run;
                                if (writeLoopCap) { capRegs[capIndex * 2] = pos - 1; capRegs[capIndex * 2 + 1] = pos; }
                            }
                            if (pos + 2 <= textLen && b1First.MatchesBmp(Unsafe.Add(ref textRef, pos)) && b1Second.MatchesBmp(Unsafe.Add(ref textRef, pos + 1)))
                            {
                                if (writeLoopCap) { capRegs[capIndex * 2] = pos; capRegs[capIndex * 2 + 1] = pos + 2; }
                                pos += 2;
                                continue;
                            }
                            break;
                        }
                        if (min > 0 && pos == loopStart) return -1;
                        continue;
                    }

                case OpCode.Assert:
                    if (CheckAnchor(ref textRef, textLen, pos, searchStart, (OnigAssertionKind)Unsafe.Add(ref codeRef, ip++)))
                        continue;
                    return -1;

                case OpCode.AssertSet:
                    {
                        bool neg = Unsafe.Add(ref codeRef, ip++) != 0;
                        bool behind = Unsafe.Add(ref codeRef, ip++) != 0;
                        var cc = charClasses[Unsafe.Add(ref codeRef, ip++)];
                        int edges = Unsafe.Add(ref codeRef, ip++);
                        bool ok = EvalAssertSet(ref textRef, textLen, textLen, pos, behind, cc, edges);
                        if (ok != neg) continue;
                        return -1;
                    }

                case OpCode.AssertLiteral:
                    {
                        bool neg = Unsafe.Add(ref codeRef, ip++) != 0;
                        bool behind = Unsafe.Add(ref codeRef, ip++) != 0;
                        string lit = literals[Unsafe.Add(ref codeRef, ip++)];
                        bool ok = behind
                            ? pos >= lit.Length && SimdScanners.EqualsLiteralAt(ref textRef, pos - lit.Length, lit)
                            : pos + lit.Length <= textLen && SimdScanners.EqualsLiteralAt(ref textRef, pos, lit);
                        if (ok != neg) continue;
                        return -1;
                    }

                case OpCode.AssertLiteralTable:
                    {
                        bool neg = Unsafe.Add(ref codeRef, ip++) != 0;
                        bool behind = Unsafe.Add(ref codeRef, ip++) != 0;
                        var table = litTables[Unsafe.Add(ref codeRef, ip++)];
                        if (table.Matches(input, input, pos, behind) != neg) continue;
                        return -1;
                    }

                case OpCode.SaveOpen:
                    {
                        int g = Unsafe.Add(ref codeRef, ip++);
                        if (writeCaps && g * 2 < capRegs.Length) capRegs[g * 2] = pos;
                        continue;
                    }

                case OpCode.SaveClose:
                    {
                        int g = Unsafe.Add(ref codeRef, ip++);
                        if (writeCaps && g * 2 + 1 < capRegs.Length) capRegs[g * 2 + 1] = pos;
                        continue;
                    }

                case OpCode.Keep:
                    keepPos = pos;
                    continue;

                default:
                    return -1;
            }
        }
    }

    // ---- Full Backtracking VM (100% Oniguruma 6.9.10 Conformant!) ----

    [MethodImpl(Polyfill.AggressiveOptimization)]
    private static MatchStatus AttemptAt(
        BytecodeProgram program,
        ReadOnlySpan<char> input,
        int start,
        int searchStart,
        Span<int> captureRegisters,
        BytecodeVmState vm,
        ref int btBudget,
        long workLimit,
        long deadlineTicks,
        CancellationToken cancellation)
    {
        vm.LastAttemptStart = start;
        vm.LeadingEnd = -1;
        if (++vm.LastWork > workLimit) return MatchStatus.WorkLimitExceeded;

        int[] code = program.Code;
        ref int codeRef = ref Polyfill.GetArrayDataReference(code);
        var literals = program.Literals;
        var asciiIcLits = program.AsciiIcLiterals;
        var charClasses = program.CharClasses;
        var bitsArr = program.Bits;
        var litTables = program.LiteralTables;
        var altSwitches = program.AltSwitches;

        int[] regs = vm.Regs;
        int[] stack = vm.Stack;
        int[] undo = vm.Undo;
        int groups = program.GroupCount;
        int openBase = program.OpenBase;
        int keepReg = program.KeepRegister;
        int depthReg = program.DepthRegister;
        int bankReg = program.BankRegister;
        int limitReg = program.LimitRegister;

        if (groups > 1)
            regs.AsSpan(2, 2 * groups - 2).Fill(-1);
        regs[keepReg] = -1;
        regs[depthReg] = 0;
        regs[bankReg] = program.FirstBank;
        regs[limitReg] = input.Length;

        ReadOnlySpan<char> text = input;
        ref char inputRef = ref MemoryMarshal.GetReference(input);
        int inputLen = input.Length;
        int end = inputLen;

        int pc = 0, pos = start, sp = 0, up = 0;
        long work = 0;
        bool polls = deadlineTicks != 0 || cancellation.CanBeCanceled;
        long nextStop = polls ? Math.Min(workLimit - vm.LastWork, PollStride) : (workLimit - vm.LastWork);

        var slots = program.MemoSlots;
        ulong[]? memo = vm.MemoOn ? vm.Memo : null;
        int stride = inputLen + 1;
        long memoAt = slots is null ? long.MaxValue : Math.Max(vm.MemoAfter, ((long)program.MemoSlotCount * stride) >> MemoBitsPerWorkShift);
        int leadingRunPc = program.LeadingRunPc;

        while (true)
        {
            int curPc = pc;
            switch ((OpCode)Unsafe.Add(ref codeRef, pc))
            {
                case OpCode.MatchChar:
                    if (pos < end && Unsafe.Add(ref inputRef, pos) == Unsafe.Add(ref codeRef, pc + 1))
                    {
                        pos++; pc += 2; continue;
                    }
                    goto Fail;

                case OpCode.MatchCharIC2:
                    if (pos < end)
                    {
                        char c = Unsafe.Add(ref inputRef, pos);
                        if (c == Unsafe.Add(ref codeRef, pc + 1) || c == Unsafe.Add(ref codeRef, pc + 2))
                        {
                            pos++; pc += 3; continue;
                        }
                    }
                    goto Fail;

                case OpCode.MatchLiteral:
                    {
                        string lit = literals[Unsafe.Add(ref codeRef, pc + 1)];
                        int nLen = lit.Length;
                        if (pos + nLen <= end && SimdScanners.EqualsLiteralAt(ref inputRef, pos, lit))
                        {
                            pos += nLen; pc += 2; continue;
                        }
                        goto Fail;
                    }

                case OpCode.MatchLiteralAsciiIC:
                    {
                        var ic = asciiIcLits[Unsafe.Add(ref codeRef, pc + 1)];
                        int nLen = ic.Length;
                        if (pos + nLen <= end && SimdScanners.EqualsAsciiIgnoreCaseAt(ref inputRef, pos, ic))
                        {
                            pos += nLen; pc += 2; continue;
                        }
                        goto Fail;
                    }

                case OpCode.MatchLiteralUnicodeIC:
                    {
                        string lit = literals[Unsafe.Add(ref codeRef, pc + 1)];
                        int nLen = lit.Length;
                        if (pos + nLen <= end && SimdScanners.EqualsUnicodeIgnoreCaseAt(ref inputRef, end, pos, lit))
                        {
                            pos += nLen; pc += 2; continue;
                        }
                        goto Fail;
                    }

                case OpCode.MatchCharClassBmp:
                    if (pos < end)
                    {
                        var cc = charClasses[Unsafe.Add(ref codeRef, pc + 1)];
                        char ch = Unsafe.Add(ref inputRef, pos);
                        if (ch < 128 ? cc.MatchesAscii(ch) : cc.MatchesBmp(ch))
                        {
                            pos++; pc += 2; continue;
                        }
                    }
                    goto Fail;

                case OpCode.MatchCharClass:
                    if (pos < end)
                    {
                        var cc = charClasses[Unsafe.Add(ref codeRef, pc + 1)];
                        char ch = Unsafe.Add(ref inputRef, pos);
                        if (ch < 128)
                        {
                            if (cc.MatchesAscii(ch)) { pos++; pc += 2; continue; }
                            goto Fail;
                        }
                        int w = cc.MatchWidthAt(ref inputRef, end, pos);
                        if (w > 0) { pos += w; pc += 2; continue; }
                    }
                    goto Fail;

                case OpCode.MatchAnyNL:
                    if (pos < end && Unsafe.Add(ref inputRef, pos) != '\n')
                    {
                        OnigUnicode.CodePointAt(ref inputRef, end, pos, out int w);
                        if (pos + w <= end) { pos += w; pc++; continue; }
                    }
                    goto Fail;

                case OpCode.MatchAny:
                    if (pos < end)
                    {
                        OnigUnicode.CodePointAt(ref inputRef, end, pos, out int w);
                        if (pos + w <= end) { pos += w; pc++; continue; }
                    }
                    goto Fail;

                case OpCode.Assert:
                    if (CheckAnchor(ref inputRef, inputLen, pos, searchStart, (OnigAssertionKind)Unsafe.Add(ref codeRef, pc + 1)))
                    {
                        pc += 2; continue;
                    }
                    goto Fail;

                case OpCode.Keep:
                    SetReg(regs, ref undo, vm, keepReg, pos, sp, ref up);
                    pc++;
                    continue;

                case OpCode.Jump:
                    pc = Unsafe.Add(ref codeRef, pc + 1);
                    continue;

                case OpCode.JumpBack:
                    if (++work > nextStop) goto BudgetCheck;
                    pc = Unsafe.Add(ref codeRef, pc + 1);
                    continue;

                case OpCode.Split:
                    PushFrame(ref stack, vm, ref sp, Choice, Unsafe.Add(ref codeRef, pc + 2), pos, 0, up);
                    pc = Unsafe.Add(ref codeRef, pc + 1);
                    continue;

                case OpCode.SplitLazy:
                    PushFrame(ref stack, vm, ref sp, Choice, Unsafe.Add(ref codeRef, pc + 1), pos, 0, up);
                    pc = Unsafe.Add(ref codeRef, pc + 2);
                    continue;

                case OpCode.AltSwitch:
                    {
                        int key = pos < end ? (Unsafe.Add(ref inputRef, pos) < 128 ? Unsafe.Add(ref inputRef, pos) : BytecodeCompiler.AltSwitchNonAscii) : BytecodeCompiler.AltSwitchEnd;
                        int target = altSwitches[Unsafe.Add(ref codeRef, pc + 1)][key];
                        if (target < 0) goto Fail;
                        pc = target;
                        continue;
                    }

                case OpCode.Alt:
                    {
                        int c = pos < end ? Unsafe.Add(ref inputRef, pos) : -1;
                        int a = Unsafe.Add(ref codeRef, pc + 3);
                        int b = Unsafe.Add(ref codeRef, pc + 4);
                        bool okFirst = a < 0 || bitsArr[a].CanStartWith(c);
                        bool okSecond = b < 0 || bitsArr[b].CanStartWith(c);
                        if (okFirst && memo is not null && slots![pc + 5] >= 0 && Seen(memo, slots[pc + 5] * stride + pos))
                            okFirst = false;

                        if (okFirst)
                        {
                            if (okSecond)
                                PushFrame(ref stack, vm, ref sp, Choice, Unsafe.Add(ref codeRef, pc + 2), pos, 0, up);
                            pc = Unsafe.Add(ref codeRef, pc + 1);
                            continue;
                        }
                        if (okSecond)
                        {
                            pc = Unsafe.Add(ref codeRef, pc + 2);
                            continue;
                        }
                        goto Fail;
                    }

                case OpCode.AtomicLoopBmp:
                    {
                        var cc = charClasses[Unsafe.Add(ref codeRef, pc + 1)];
                        int min = Unsafe.Add(ref codeRef, pc + 2);
                        int max = Unsafe.Add(ref codeRef, pc + 3);
                        int avail = end - pos;
                        int capLen = max < avail ? max : avail;
                        int run = capLen > 0 ? cc.CountMatchingPrefixBmp(text.Slice(pos, capLen)) : 0;
                        pos += run;
                        work += run;
                        if (curPc == leadingRunPc && vm.LeadingEnd < 0) vm.LeadingEnd = pos;
                        if (run < min) goto Fail;
                        pc += 4;
                        continue;
                    }

                case OpCode.GreedyLoopBmp:
                    {
                        var cc = charClasses[Unsafe.Add(ref codeRef, pc + 1)];
                        int min = Unsafe.Add(ref codeRef, pc + 2);
                        int max = Unsafe.Add(ref codeRef, pc + 3);
                        int follow = Unsafe.Add(ref codeRef, pc + 4);
                        int avail = end - pos;
                        int capLen = max < avail ? max : avail;
                        int run = capLen > 0 ? cc.CountMatchingPrefixBmp(text.Slice(pos, capLen)) : 0;
                        int minPos = pos + min;
                        pos += run;
                        work += run;
                        if (curPc == leadingRunPc && vm.LeadingEnd < 0) vm.LeadingEnd = pos;
                        if (run < min) goto Fail;

                        pc += 5;
                        if (pos > minPos)
                        {
                            if (follow >= 0)
                            {
                                pos = GiveBackBmp(program, text, ref inputRef, end, pos, minPos, follow);
                                if (pos < minPos) goto Fail;
                            }
                            if (pos > minPos)
                                PushFrame(ref stack, vm, ref sp, RunBackBmp, pc, pos, minPos, up);
                        }
                        if (memo is not null && slots![pc] >= 0 && Seen(memo, slots[pc] * stride + pos))
                            goto Fail;
                        continue;
                    }

                case OpCode.GreedyLoopUntilChar:
                    {
                        var cc = charClasses[Unsafe.Add(ref codeRef, pc + 1)];
                        int min = Unsafe.Add(ref codeRef, pc + 2);
                        int max = Unsafe.Add(ref codeRef, pc + 3);
                        char stopCh = (char)Unsafe.Add(ref codeRef, pc + 4);
                        int avail = end - pos;
                        int capLen = max < avail ? max : avail;
                        int run = capLen > 0 ? cc.CountMatchingPrefixBmp(text.Slice(pos, capLen)) : 0;
                        int minPos = pos + min;
                        pos += run;
                        work += run;
                        if (curPc == leadingRunPc && vm.LeadingEnd < 0) vm.LeadingEnd = pos;
                        if (run < min) goto Fail;

                        pc += 5;
                        if (pos > minPos)
                        {
                            if (!(pos < end && Unsafe.Add(ref inputRef, pos) == stopCh))
                            {
                                int rel = text.Slice(minPos, pos - minPos).LastIndexOf(stopCh);
                                if (rel < 0) goto Fail;
                                pos = minPos + rel;
                            }
                            if (pos > minPos)
                                PushFrame(ref stack, vm, ref sp, GreedyUntilCharBack, pc, pos, minPos, up);
                        }
                        if (memo is not null && slots![pc] >= 0 && Seen(memo, slots[pc] * stride + pos))
                            goto Fail;
                        continue;
                    }

                case OpCode.LazyLoopBmp:
                    {
                        var cc = charClasses[Unsafe.Add(ref codeRef, pc + 1)];
                        int min = Unsafe.Add(ref codeRef, pc + 2);
                        int max = Unsafe.Add(ref codeRef, pc + 3);
                        if (min > 0)
                        {
                            if (pos + min > end) goto Fail;
                            int run = cc.CountMatchingPrefixBmp(text.Slice(pos, min));
                            if (run < min) goto Fail;
                            pos += min;
                            work += min;
                        }
                        if (min < max)
                            PushFrame(ref stack, vm, ref sp, LazyRunBmp, pc, pos, min, up);
                        pc += 4;
                        continue;
                    }

                case OpCode.LazyLoopUntilChar:
                    {
                        var cc = charClasses[Unsafe.Add(ref codeRef, pc + 1)];
                        int min = Unsafe.Add(ref codeRef, pc + 2);
                        int max = Unsafe.Add(ref codeRef, pc + 3);
                        char stopCh = (char)Unsafe.Add(ref codeRef, pc + 4);
                        if (min > 0)
                        {
                            if (pos + min > end) goto Fail;
                            int run = cc.CountMatchingPrefixBmp(text.Slice(pos, min));
                            if (run < min) goto Fail;
                            pos += min;
                            work += min;
                        }
                        int remaining = max == int.MaxValue ? end - pos : Math.Min(end - pos, max - min);
                        int maxPos = pos + remaining;
                        // Scan forward to first occurrence of stopCh within the matching run!
                        if (pos < end && Unsafe.Add(ref inputRef, pos) == stopCh)
                        {
                            if (pos < maxPos && cc.MatchesBmp(stopCh))
                                PushFrame(ref stack, vm, ref sp, LazyUntilChar, pc, pos, maxPos, up);
                            pc += 5;
                            continue;
                        }
                        int runLen = remaining > 0 ? cc.CountMatchingPrefixBmp(text.Slice(pos, remaining)) : 0;
                        int scanEnd = pos + runLen;
                        int rel = text.Slice(pos, Math.Min(end, scanEnd + 1) - pos).IndexOf(stopCh);
                        if (rel < 0) goto Fail;
                        int target = pos + rel;
                        work += rel;
                        pos = target;
                        if (pos < scanEnd)
                            PushFrame(ref stack, vm, ref sp, LazyUntilChar, pc, pos, scanEnd, up);
                        pc += 5;
                        continue;
                    }

                case OpCode.AtomicLoopGeneral:
                    {
                        int kind = Unsafe.Add(ref codeRef, pc + 1);
                        int arg = Unsafe.Add(ref codeRef, pc + 2);
                        int min = Unsafe.Add(ref codeRef, pc + 3);
                        int max = Unsafe.Add(ref codeRef, pc + 4);
                        int count = ConsumeGeneralRun(charClasses, text, ref inputRef, end, ref pos, kind, arg, min, max, out _);
                        work += count;
                        if (curPc == leadingRunPc && vm.LeadingEnd < 0) vm.LeadingEnd = pos;
                        if (count < min) goto Fail;
                        pc += 5;
                        continue;
                    }

                case OpCode.GreedyLoopGeneral:
                    {
                        int kind = Unsafe.Add(ref codeRef, pc + 1);
                        int arg = Unsafe.Add(ref codeRef, pc + 2);
                        int min = Unsafe.Add(ref codeRef, pc + 3);
                        int max = Unsafe.Add(ref codeRef, pc + 4);
                        int follow = Unsafe.Add(ref codeRef, pc + 5);
                        int count = ConsumeGeneralRun(charClasses, text, ref inputRef, end, ref pos, kind, arg, min, max, out int minPos);
                        work += count;
                        if (curPc == leadingRunPc && vm.LeadingEnd < 0) vm.LeadingEnd = pos;
                        if (count < min) goto Fail;

                        pc += 6;
                        if (pos > minPos)
                        {
                            if (follow >= 0)
                            {
                                var fb = bitsArr[follow];
                                while (pos > minPos && !fb.CanStartWith(pos < end ? Unsafe.Add(ref inputRef, pos) : -1))
                                    pos = StepBackCodePoint(ref inputRef, pos, minPos);
                                if (!fb.CanStartWith(pos < end ? Unsafe.Add(ref inputRef, pos) : -1))
                                    goto Fail;
                            }
                            if (pos > minPos)
                                PushFrame(ref stack, vm, ref sp, RunBackGeneral, pc, pos, minPos, up);
                        }
                        if (memo is not null && slots![pc] >= 0 && Seen(memo, slots[pc] * stride + pos))
                            goto Fail;
                        continue;
                    }

                case OpCode.LazyLoopGeneral:
                    {
                        int kind = Unsafe.Add(ref codeRef, pc + 1);
                        int arg = Unsafe.Add(ref codeRef, pc + 2);
                        int min = Unsafe.Add(ref codeRef, pc + 3);
                        int max = Unsafe.Add(ref codeRef, pc + 4);
                        int count = 0;
                        while (count < min)
                        {
                            int w = ItemWidthGeneral(charClasses, ref inputRef, end, pos, kind, arg);
                            if (w == 0) goto Fail;
                            pos += w;
                            count++;
                        }
                        work += count;
                        if (count < max)
                            PushFrame(ref stack, vm, ref sp, LazyRunGeneral, pc, pos, count, up);
                        pc += 5;
                        continue;
                    }

                case OpCode.DisjointAltLoop:
                    {
                        var cc0 = charClasses[Unsafe.Add(ref codeRef, pc + 1)];
                        var b1First = charClasses[Unsafe.Add(ref codeRef, pc + 2)];
                        var b1Second = charClasses[Unsafe.Add(ref codeRef, pc + 3)];
                        int min = Unsafe.Add(ref codeRef, pc + 4);
                        int capIndex = Unsafe.Add(ref codeRef, pc + 5);
                        int loopStart = pos;
                        while (pos < end)
                        {
                            int run = cc0.CountMatchingPrefixBmp(text.Slice(pos));
                            if (run > 0)
                            {
                                pos += run;
                                work += run;
                                if (capIndex > 0)
                                {
                                    SetReg(regs, ref undo, vm, 2 * capIndex, pos - 1, sp, ref up);
                                    SetReg(regs, ref undo, vm, 2 * capIndex + 1, pos, sp, ref up);
                                }
                            }
                            if (pos + 2 <= end && b1First.MatchesBmp(Unsafe.Add(ref inputRef, pos)) && b1Second.MatchesBmp(Unsafe.Add(ref inputRef, pos + 1)))
                            {
                                if (capIndex > 0)
                                {
                                    SetReg(regs, ref undo, vm, 2 * capIndex, pos, sp, ref up);
                                    SetReg(regs, ref undo, vm, 2 * capIndex + 1, pos + 2, sp, ref up);
                                }
                                pos += 2;
                                work += 2;
                                continue;
                            }
                            break;
                        }
                        if (min > 0 && pos == loopStart) goto Fail;
                        pc += 6;
                        continue;
                    }

                case OpCode.SaveOpen:
                    SetReg(regs, ref undo, vm, openBase + Unsafe.Add(ref codeRef, pc + 1), pos, sp, ref up);
                    pc += 2;
                    continue;

                case OpCode.SaveClose:
                    {
                        int g = Unsafe.Add(ref codeRef, pc + 1);
                        SetReg(regs, ref undo, vm, 2 * g, regs[openBase + g], sp, ref up);
                        SetReg(regs, ref undo, vm, 2 * g + 1, pos, sp, ref up);
                        pc += 2;
                        continue;
                    }

                case OpCode.RetIfCalled:
                    {
                        int depth = regs[depthReg];
                        if (depth > 0 && regs[program.FrameBase + program.FrameSize * (depth - 1)] == Unsafe.Add(ref codeRef, pc + 1))
                        {
                            pc = ReturnFromCall(program, regs, ref undo, vm, depth, sp, ref up);
                            continue;
                        }
                        pc += 2;
                        continue;
                    }

                case OpCode.Call:
                    if (++work > nextStop) goto BudgetCheck;
                    {
                        int depth = regs[depthReg];
                        if (depth >= BytecodeProgram.MaxCallDepth - 1) goto Fail;

                        int group = Unsafe.Add(ref codeRef, pc + 2);
                        int frame = program.FrameBase + program.FrameSize * depth;
                        SetReg(regs, ref undo, vm, frame, group, sp, ref up);
                        SetReg(regs, ref undo, vm, frame + 1, pc + 3, sp, ref up);
                        var saves = program.CallSaves[group];
                        for (int i = 0; i < saves.Length; i++)
                            SetReg(regs, ref undo, vm, frame + 2 + i, regs[openBase + saves[i]], sp, ref up);

                        SetReg(regs, ref undo, vm, depthReg, depth + 1, sp, ref up);
                        SetReg(regs, ref undo, vm, bankReg, regs[bankReg] + program.LoopBankSize, sp, ref up);
                        pc = Unsafe.Add(ref codeRef, pc + 1);
                        continue;
                    }

                case OpCode.LoopInit:
                    SetReg(regs, ref undo, vm, regs[bankReg] + 2 * Unsafe.Add(ref codeRef, pc + 1), 0, sp, ref up);
                    pc += 2;
                    continue;

                case OpCode.LoopHead:
                    {
                        int count = regs[regs[bankReg] + 2 * Unsafe.Add(ref codeRef, pc + 1)];
                        int min = Unsafe.Add(ref codeRef, pc + 2);
                        int max = Unsafe.Add(ref codeRef, pc + 3);
                        int lazy = Unsafe.Add(ref codeRef, pc + 4);
                        int exitIp = Unsafe.Add(ref codeRef, pc + 5);
                        int bitsIdx = Unsafe.Add(ref codeRef, pc + 6);
                        int enterIp = pc + 7;

                        if (bitsIdx >= 0 && !bitsArr[bitsIdx].CanStartWith(pos < end ? Unsafe.Add(ref inputRef, pos) : -1))
                        {
                            if (count < min || (memo is not null && slots![exitIp] >= 0 && Seen(memo, slots[exitIp] * stride + pos)))
                                goto Fail;
                            pc = exitIp;
                        }
                        else if (count < min)
                        {
                            pc = enterIp;
                        }
                        else if (count < max)
                        {
                            int first = lazy != 0 ? exitIp : enterIp;
                            int second = lazy != 0 ? enterIp : exitIp;
                            if (memo is not null && slots![first] >= 0 && Seen(memo, slots[first] * stride + pos))
                                pc = second;
                            else
                            {
                                PushFrame(ref stack, vm, ref sp, Choice, second, pos, 0, up);
                                pc = first;
                            }
                        }
                        else
                        {
                            pc = exitIp;
                        }
                        continue;
                    }

                case OpCode.LoopEnter:
                    {
                        int bank = regs[bankReg];
                        SetReg(regs, ref undo, vm, bank + 2 * Unsafe.Add(ref codeRef, pc + 1) + 1, pos, sp, ref up);
                        int groupsIdx = Unsafe.Add(ref codeRef, pc + 3);
                        if (groupsIdx >= 0)
                        {
                            int snapshot = bank + 2 * program.LoopCount + Unsafe.Add(ref codeRef, pc + 2);
                            var loopGroups = program.LoopGroups[groupsIdx];
                            for (int i = 0; i < loopGroups.Length; i++)
                            {
                                int g = loopGroups[i];
                                int gEnd = regs[2 * g + 1];
                                SetReg(regs, ref undo, vm, snapshot + 2 * i, gEnd < 0 ? -1 : regs[2 * g], sp, ref up);
                                SetReg(regs, ref undo, vm, snapshot + 2 * i + 1, gEnd, sp, ref up);
                            }
                        }
                        pc += 4;
                        continue;
                    }

                case OpCode.LoopTail:
                    if (++work > nextStop) goto BudgetCheck;
                    {
                        int bank = regs[bankReg];
                        int r = bank + 2 * Unsafe.Add(ref codeRef, pc + 1);
                        SetReg(regs, ref undo, vm, r, regs[r] + 1, sp, ref up);
                        bool empty = pos == regs[r + 1];
                        int groupsIdx = Unsafe.Add(ref codeRef, pc + 5);
                        if (empty && groupsIdx >= 0)
                        {
                            int snapshot = bank + 2 * program.LoopCount + Unsafe.Add(ref codeRef, pc + 4);
                            var loopGroups = program.LoopGroups[groupsIdx];
                            for (int i = 0; i < loopGroups.Length && empty; i++)
                            {
                                int g = loopGroups[i];
                                int gEnd = regs[2 * g + 1];
                                int gStart = gEnd < 0 ? -1 : regs[2 * g];
                                int oldStart = regs[snapshot + 2 * i];
                                int oldEnd = regs[snapshot + 2 * i + 1];
                                bool changed = gEnd >= 0 && (oldEnd < 0 || ((oldStart != gStart || oldEnd != gEnd) && !(oldStart == oldEnd && gStart == gEnd)));
                                if (changed) empty = false;
                            }
                        }
                        pc = empty ? Unsafe.Add(ref codeRef, pc + 3) : Unsafe.Add(ref codeRef, pc + 2);
                        continue;
                    }

                case OpCode.AtomicStart:
                    PushFrame(ref stack, vm, ref sp, BarrierAtomic, Unsafe.Add(ref codeRef, pc + 1), pos, 0, up);
                    pc += 2;
                    continue;

                case OpCode.AtomicEnd:
                case OpCode.CondEnd:
                    sp = FindBarrier(stack, sp, Unsafe.Add(ref codeRef, pc + 1));
                    pc += 2;
                    continue;

                case OpCode.LookStart:
                    if (++work > nextStop) goto BudgetCheck;
                    PushFrame(ref stack, vm, ref sp, Unsafe.Add(ref codeRef, pc + 1) != 0 ? BarrierNotLook : BarrierLook,
                        Unsafe.Add(ref codeRef, pc + 2), pos, Unsafe.Add(ref codeRef, pc + 3), up);
                    pc += 4;
                    continue;

                case OpCode.LookEnd:
                case OpCode.BehindEnd:
                    {
                        bool isBehind = (OpCode)Unsafe.Add(ref codeRef, pc) == OpCode.BehindEnd;
                        int at = FindBarrier(stack, sp, Unsafe.Add(ref codeRef, pc + 2));
                        if (isBehind && pos != stack[at + 2]) goto Fail;

                        if (Unsafe.Add(ref codeRef, pc + 1) != 0)
                        {
                            RestoreRegs(regs, undo, ref up, stack[at + 4]);
                            sp = at;
                            goto Fail;
                        }

                        if (isBehind)
                        {
                            int outer = undo[stack[at + 4] + 1];
                            sp = at;
                            SetReg(regs, ref undo, vm, limitReg, outer, sp, ref up);
                            text = input.Slice(0, outer);
                            end = outer;
                        }
                        else
                        {
                            sp = at;
                        }

                        pos = stack[at + 2];
                        pc += 3;
                        continue;
                    }

                case OpCode.BehindStart:
                    if (++work > nextStop) goto BudgetCheck;
                    {
                        bool neg = Unsafe.Add(ref codeRef, pc + 1) != 0;
                        int min = Unsafe.Add(ref codeRef, pc + 4);
                        int max = Unsafe.Add(ref codeRef, pc + 5);
                        int high = pos - min;
                        if (high < 0)
                        {
                            if (neg) { pc = Unsafe.Add(ref codeRef, pc + 3); continue; }
                            goto Fail;
                        }
                        int low = max < 0 ? 0 : Math.Max(0, pos - max);
                        PushFrame(ref stack, vm, ref sp, neg ? BarrierNotBehind : BarrierBehind,
                            Unsafe.Add(ref codeRef, pc + 2), pos, Unsafe.Add(ref codeRef, pc + 3), up);
                        SetReg(regs, ref undo, vm, limitReg, pos, sp, ref up);
                        text = input.Slice(0, pos);
                        end = pos;

                        if (IsMidPair(ref inputRef, inputLen, high) && high - 1 >= low) high--;
                        int next = PreviousCandidate(ref inputRef, inputLen, high, low);
                        if (next >= low)
                            PushFrame(ref stack, vm, ref sp, BehindNext, pc + 6, next, low, up);
                        pos = high;
                        pc += 6;
                        continue;
                    }

                case OpCode.AssertSet:
                    {
                        bool neg = Unsafe.Add(ref codeRef, pc + 1) != 0;
                        bool behind = Unsafe.Add(ref codeRef, pc + 2) != 0;
                        var cc = charClasses[Unsafe.Add(ref codeRef, pc + 3)];
                        int edges = Unsafe.Add(ref codeRef, pc + 4);
                        bool ok = EvalAssertSet(ref inputRef, inputLen, end, pos, behind, cc, edges);
                        if (ok != neg) { pc += 5; continue; }
                        goto Fail;
                    }

                case OpCode.AssertLiteral:
                    {
                        bool neg = Unsafe.Add(ref codeRef, pc + 1) != 0;
                        bool behind = Unsafe.Add(ref codeRef, pc + 2) != 0;
                        string lit = literals[Unsafe.Add(ref codeRef, pc + 3)];
                        bool ok = behind
                            ? pos >= lit.Length && SimdScanners.EqualsLiteralAt(ref inputRef, pos - lit.Length, lit)
                            : pos + lit.Length <= end && SimdScanners.EqualsLiteralAt(ref inputRef, pos, lit);
                        if (ok != neg) { pc += 4; continue; }
                        goto Fail;
                    }

                case OpCode.AssertLiteralTable:
                    {
                        bool neg = Unsafe.Add(ref codeRef, pc + 1) != 0;
                        bool behind = Unsafe.Add(ref codeRef, pc + 2) != 0;
                        var table = litTables[Unsafe.Add(ref codeRef, pc + 3)];
                        if (table.Matches(input, text, pos, behind) != neg) { pc += 4; continue; }
                        goto Fail;
                    }

                case OpCode.MatchBackRef:
                    {
                        bool ic = Unsafe.Add(ref codeRef, pc + 1) != 0;
                        int count = Unsafe.Add(ref codeRef, pc + 2);
                        int matched = -1;
                        for (int i = 0; i < count; i++)
                        {
                            int g = Unsafe.Add(ref codeRef, pc + 3 + i);
                            int gEnd = regs[2 * g + 1];
                            if (gEnd < 0) continue;
                            int gStart = regs[2 * g];
                            int mLen = MatchBackrefAt(input, text, ref inputRef, end, gStart, gEnd, pos, ic);
                            if (mLen >= 0) { matched = mLen; break; }
                        }
                        if (matched < 0) goto Fail;
                        pos += matched;
                        pc += 3 + count;
                        continue;
                    }

                case OpCode.CondRef:
                    {
                        int count = Unsafe.Add(ref codeRef, pc + 2);
                        bool any = false;
                        for (int i = 0; i < count; i++)
                            if (regs[2 * Unsafe.Add(ref codeRef, pc + 3 + i) + 1] >= 0) { any = true; break; }
                        pc = any ? pc + 3 + count : Unsafe.Add(ref codeRef, pc + 1);
                        continue;
                    }

                case OpCode.CondStart:
                    PushFrame(ref stack, vm, ref sp, BarrierCond, Unsafe.Add(ref codeRef, pc + 1), pos, Unsafe.Add(ref codeRef, pc + 2), up);
                    pc += 3;
                    continue;

                case OpCode.MatchAbsent:
                    {
                        string lit = literals[Unsafe.Add(ref codeRef, pc + 1)];
                        int q = text.Slice(pos).IndexOf(lit.AsSpan(), StringComparison.Ordinal);
                        int limit = q < 0 ? end : pos + q;
                        if (limit > pos)
                            PushFrame(ref stack, vm, ref sp, AbsentBack, pc + 2, limit, pos, up);
                        pos = limit;
                        pc += 2;
                        continue;
                    }

                case OpCode.Success:
                    {
                        if (program.UsesCalls)
                        {
                            int depth = regs[depthReg];
                            if (depth > 0 && regs[program.FrameBase + program.FrameSize * (depth - 1)] == 0)
                            {
                                pc = ReturnFromCall(program, regs, ref undo, vm, depth, sp, ref up);
                                continue;
                            }
                        }
                        int keep = regs[keepReg];
                        if (captureRegisters.Length >= 2)
                        {
                            captureRegisters[0] = keep >= 0 ? Math.Min(keep, pos) : start;
                            captureRegisters[1] = pos;
                            for (int g = 1; g < groups && 2 * g + 1 < captureRegisters.Length; g++)
                            {
                                int gEnd = regs[2 * g + 1];
                                captureRegisters[2 * g] = gEnd < 0 ? -1 : regs[2 * g];
                                captureRegisters[2 * g + 1] = gEnd;
                            }
                        }
                        vm.LastWork += work;
                        return MatchStatus.Matched;
                    }

                case OpCode.Fail:
                    goto Fail;

                default:
                    goto Fail;
            }

        BudgetCheck:
            vm.LastWork += work;
            if (vm.LastWork > workLimit) return MatchStatus.WorkLimitExceeded;
            if (cancellation.IsCancellationRequested) return MatchStatus.Cancelled;
            if (deadlineTicks != 0 && Stopwatch.GetTimestamp() >= deadlineTicks) return MatchStatus.TimedOut;
            work = -1;
            nextStop = polls ? Math.Min(workLimit - vm.LastWork, PollStride) : (workLimit - vm.LastWork);
            continue;

        Fail:
            while (true)
            {
                if (sp == 0)
                {
                    vm.LastWork += work;
                    return MatchStatus.NoMatch;
                }

                if (--btBudget <= 0)
                {
                    vm.LastWork += work;
                    return MatchStatus.BacktrackLimitExceeded;
                }

                if (++work > nextStop)
                {
                    vm.LastWork += work;
                    if (vm.LastWork > workLimit) return MatchStatus.WorkLimitExceeded;
                    if (cancellation.IsCancellationRequested) return MatchStatus.Cancelled;
                    if (deadlineTicks != 0 && Stopwatch.GetTimestamp() >= deadlineTicks) return MatchStatus.TimedOut;
                    work = 0;
                    nextStop = polls ? Math.Min(workLimit - vm.LastWork, PollStride) : (workLimit - vm.LastWork);
                }

                if (memo is null && vm.LastWork + work > memoAt)
                {
                    memo = vm.StartMemo(program, inputLen);
                    if (memo is null) { slots = null; memoAt = long.MaxValue; }
                }

                sp -= FrameWidth;
                RestoreRegs(regs, undo, ref up, stack[sp + 4]);
                if (regs[limitReg] != end)
                {
                    end = regs[limitReg];
                    text = input.Slice(0, end);
                }

                switch (stack[sp])
                {
                    case Choice:
                        pc = stack[sp + 1];
                        pos = stack[sp + 2];
                        if (memo is not null && slots![pc] >= 0 && Seen(memo, slots[pc] * stride + pos))
                            continue;
                        break;

                    case RunBackBmp:
                        {
                            pc = stack[sp + 1];
                            int p = stack[sp + 2] - 1;
                            int minPos = stack[sp + 3];
                            int follow = Unsafe.Add(ref codeRef, pc - 1);
                            if (follow >= 0)
                            {
                                p = GiveBackBmp(program, text, ref inputRef, end, p, minPos, follow);
                                if (p < minPos) continue;
                            }
                            if (p > minPos) { stack[sp + 2] = p; sp += FrameWidth; }
                            if (memo is not null && slots![pc] >= 0 && Seen(memo, slots[pc] * stride + p))
                                continue;
                            pos = p;
                            break;
                        }

                    case GreedyUntilCharBack:
                        {
                            pc = stack[sp + 1];
                            int p = stack[sp + 2] - 1;
                            int minPos = stack[sp + 3];
                            char stopCh = (char)Unsafe.Add(ref codeRef, pc - 1);
                            if (p < minPos) continue;
                            if (!(p < end && Unsafe.Add(ref inputRef, p) == stopCh))
                            {
                                int rel = text.Slice(minPos, p - minPos).LastIndexOf(stopCh);
                                if (rel < 0) continue;
                                p = minPos + rel;
                            }
                            if (p > minPos) { stack[sp + 2] = p; sp += FrameWidth; }
                            if (memo is not null && slots![pc] >= 0 && Seen(memo, slots[pc] * stride + p))
                                continue;
                            pos = p;
                            break;
                        }

                    case RunBackGeneral:
                    case AbsentBack:
                        {
                            bool isAbsent = stack[sp] == AbsentBack;
                            pc = stack[sp + 1];
                            int minPos = stack[sp + 3];
                            int p = isAbsent ? stack[sp + 2] - 1 : StepBackCodePoint(ref inputRef, stack[sp + 2], minPos);
                            int follow = isAbsent ? -1 : Unsafe.Add(ref codeRef, pc - 1);
                            if (follow >= 0)
                            {
                                var fb = bitsArr[follow];
                                while (p > minPos && !fb.CanStartWith(Unsafe.Add(ref inputRef, p)))
                                    p = StepBackCodePoint(ref inputRef, p, minPos);
                                if (!fb.CanStartWith(Unsafe.Add(ref inputRef, p))) continue;
                            }
                            if (p > minPos) { stack[sp + 2] = p; sp += FrameWidth; }
                            if (memo is not null && slots![pc] >= 0 && Seen(memo, slots[pc] * stride + p))
                                continue;
                            pos = p;
                            break;
                        }

                    case LazyRunBmp:
                        {
                            int runPc = stack[sp + 1];
                            int p = stack[sp + 2];
                            if (p >= end || !charClasses[Unsafe.Add(ref codeRef, runPc + 1)].MatchesBmp(Unsafe.Add(ref inputRef, p)))
                                continue;
                            int count = stack[sp + 3] + 1;
                            int max = Unsafe.Add(ref codeRef, runPc + 3);
                            if (count < max)
                            {
                                stack[sp + 2] = p + 1;
                                stack[sp + 3] = count;
                                sp += FrameWidth;
                            }
                            int nextPc = runPc + 4;
                            if (memo is not null && slots![nextPc] >= 0 && Seen(memo, slots[nextPc] * stride + p + 1))
                                continue;
                            pos = p + 1;
                            pc = nextPc;
                            break;
                        }

                    case LazyUntilChar:
                        {
                            int runPc = stack[sp + 1];
                            int cur = stack[sp + 2] + 1;
                            int scanEnd = stack[sp + 3];
                            if (cur > scanEnd) continue;
                            char stopCh = (char)Unsafe.Add(ref codeRef, runPc + 4);
                            int rel = text.Slice(cur, Math.Min(end, scanEnd + 1) - cur).IndexOf(stopCh);
                            if (rel < 0) continue;
                            int nextPos = cur + rel;
                            if (nextPos < scanEnd)
                            {
                                stack[sp + 2] = nextPos;
                                sp += FrameWidth;
                            }
                            int nextPc = runPc + 5;
                            if (memo is not null && slots![nextPc] >= 0 && Seen(memo, slots[nextPc] * stride + nextPos))
                                continue;
                            pos = nextPos;
                            pc = nextPc;
                            break;
                        }

                    case LazyRunGeneral:
                        {
                            int runPc = stack[sp + 1];
                            int p = stack[sp + 2];
                            int w = ItemWidthGeneral(charClasses, ref inputRef, end, p, Unsafe.Add(ref codeRef, runPc + 1), Unsafe.Add(ref codeRef, runPc + 2));
                            if (w == 0) continue;
                            int count = stack[sp + 3] + 1;
                            int max = Unsafe.Add(ref codeRef, runPc + 4);
                            if (count < max)
                            {
                                stack[sp + 2] = p + w;
                                stack[sp + 3] = count;
                                sp += FrameWidth;
                            }
                            int nextPc = runPc + 5;
                            if (memo is not null && slots![nextPc] >= 0 && Seen(memo, slots[nextPc] * stride + p + w))
                                continue;
                            pos = p + w;
                            pc = nextPc;
                            break;
                        }

                    case BehindNext:
                        {
                            int s = stack[sp + 2];
                            pc = stack[sp + 1];
                            int low = stack[sp + 3];
                            int next = PreviousCandidate(ref inputRef, inputLen, s, low);
                            if (next >= low) { stack[sp + 2] = next; sp += FrameWidth; }
                            pos = s;
                            break;
                        }

                    case BarrierNotLook:
                    case BarrierNotBehind:
                    case BarrierCond:
                        pos = stack[sp + 2];
                        pc = stack[sp + 3];
                        break;

                    default:
                        continue;
                }
                break;
            }
        }
    }

    // ---- Helpers ----

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool Seen(ulong[] memo, int key)
    {
        ref ulong word = ref memo[key >> 6];
        ulong bit = 1UL << (key & 63);
        if ((word & bit) != 0) return true;
        word |= bit;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void PushFrame(ref int[] stack, BytecodeVmState vm, ref int sp, int kind, int a, int b, int c, int up)
    {
        if (sp + FrameWidth > stack.Length)
        {
            vm.GrowStack(sp + FrameWidth);
            stack = vm.Stack;
        }
        stack[sp] = kind;
        stack[sp + 1] = a;
        stack[sp + 2] = b;
        stack[sp + 3] = c;
        stack[sp + 4] = up;
        sp += FrameWidth;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void SetReg(int[] regs, ref int[] undo, BytecodeVmState vm, int index, int value, int sp, ref int up)
    {
        if (sp != 0)
        {
            if (up + 2 > undo.Length)
            {
                vm.GrowUndo(up + 2);
                undo = vm.Undo;
            }
            undo[up] = index;
            undo[up + 1] = regs[index];
            up += 2;
        }
        regs[index] = value;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void RestoreRegs(int[] regs, int[] undo, ref int up, int height)
    {
        while (up > height)
        {
            up -= 2;
            regs[undo[up]] = undo[up + 1];
        }
    }

    private static int FindBarrier(int[] stack, int sp, int id)
    {
        for (int i = sp - FrameWidth; i >= 0; i -= FrameWidth)
            if (stack[i] >= BarrierAtomic && stack[i + 1] == id) return i;
        throw new InvalidOperationException("Barrier frame not found.");
    }

    private static int ReturnFromCall(BytecodeProgram program, int[] regs, ref int[] undo, BytecodeVmState vm, int depth, int sp, ref int up)
    {
        int frame = program.FrameBase + program.FrameSize * (depth - 1);
        int group = regs[frame];
        var saves = program.CallSaves[group];
        int openBase = program.OpenBase;
        for (int i = 0; i < saves.Length; i++)
            SetReg(regs, ref undo, vm, openBase + saves[i], regs[frame + 2 + i], sp, ref up);
        SetReg(regs, ref undo, vm, program.DepthRegister, depth - 1, sp, ref up);
        SetReg(regs, ref undo, vm, program.BankRegister, regs[program.BankRegister] - program.LoopBankSize, sp, ref up);
        return regs[frame + 1];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsMidPair(ref char inputRef, int inputLen, int pos) =>
        pos > 0 && pos < inputLen && char.IsLowSurrogate(Unsafe.Add(ref inputRef, pos)) && char.IsHighSurrogate(Unsafe.Add(ref inputRef, pos - 1));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int PreviousCandidate(ref char inputRef, int inputLen, int s, int low)
    {
        int next = s - 1;
        if (IsMidPair(ref inputRef, inputLen, next) && next - 1 >= low) next--;
        return next;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int StepBackCodePoint(ref char inputRef, int pos, int minPos)
    {
        pos--;
        if (pos > minPos && char.IsLowSurrogate(Unsafe.Add(ref inputRef, pos)) && char.IsHighSurrogate(Unsafe.Add(ref inputRef, pos - 1)))
            pos--;
        return pos;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int GiveBackBmp(BytecodeProgram program, ReadOnlySpan<char> text, ref char inputRef, int end, int pos, int minPos, int follow)
    {
        var bits = program.Bits[follow];
        if (bits.CanStartWith(pos < end ? Unsafe.Add(ref inputRef, pos) : -1))
            return pos;
        for (int p = pos - 1; p >= minPos; p--)
            if (bits.CanStartWith(Unsafe.Add(ref inputRef, p))) return p;
        return minPos - 1;
    }

    [MethodImpl(Polyfill.AggressiveOptimization)]
    private static int ConsumeGeneralRun(
        SimdScanners.CompiledCharClass[] charClasses,
        ReadOnlySpan<char> text,
        ref char textRef,
        int end,
        ref int pos,
        int kind,
        int arg,
        int min,
        int max,
        out int minPos)
    {
        int count = 0;
        minPos = pos;

        // Fast SIMD negated BMP-safe run for `.`, `[^\n]`, `[^"\\]`, `\S`, `\D`, `\W` when no surrogates appear!
        if (kind is LoopItemKind.Any or LoopItemKind.AnyNL || (kind == LoopItemKind.CharClass && charClasses[arg].HasFastNegatedScan))
        {
            while (count < max && pos < end)
            {
                int rem = Math.Min(end - pos, max - count);
                var slice = text.Slice(pos, rem);
                int fastRun;
                bool hitSurrogate;
                if (kind == LoopItemKind.Any)
                {
#if !NETSTANDARD2_0
                    int hi = slice.IndexOfAnyInRange('\uD800', '\uDBFF');
#else
                    int hi = SimdScanners.IndexOfRangeScalar(slice, '\uD800', '\uDBFF');
#endif
                    hitSurrogate = hi >= 0;
                    fastRun = hitSurrogate ? hi : rem;
                }
                else if (kind == LoopItemKind.AnyNL)
                {
                    int nl = slice.IndexOf('\n');
                    int limit = nl >= 0 ? nl : rem;
                    if (limit == 0) break;
#if !NETSTANDARD2_0
                    int hi = slice.Slice(0, limit).IndexOfAnyInRange('\uD800', '\uDBFF');
#else
                    int hi = SimdScanners.IndexOfRangeScalar(slice.Slice(0, limit), '\uD800', '\uDBFF');
#endif
                    hitSurrogate = hi >= 0;
                    fastRun = hitSurrogate ? hi : limit;
                }
                else
                {
                    fastRun = charClasses[arg].CountNegatedBmpSafePrefix(slice, out hitSurrogate);
                }

                if (fastRun > 0)
                {
                    if (count < min && count + fastRun >= min)
                        minPos = pos + (min - count);
                    pos += fastRun;
                    count += fastRun;
                }

                if (!hitSurrogate || count >= max || pos >= end)
                    break;

                int w = ItemWidthGeneral(charClasses, ref textRef, end, pos, kind, arg);
                if (w == 0) break;
                pos += w;
                count++;
                if (count == min) minPos = pos;
            }
            return count;
        }

        if (kind == LoopItemKind.CharClass)
        {
            var cc = charClasses[arg];
            ref byte tbl = ref Polyfill.GetArrayDataReference(cc.AsciiTable);
            while (count < max && pos < end)
            {
                char ch = Unsafe.Add(ref textRef, pos);
                if (ch < 128)
                {
                    if (Unsafe.Add(ref tbl, ch) == 0) break;
                    pos++;
                    count++;
                    if (count == min) minPos = pos;
                }
                else
                {
                    int w = cc.MatchWidthAt(ref textRef, end, pos);
                    if (w <= 0) break;
                    pos += w;
                    count++;
                    if (count == min) minPos = pos;
                }
            }
            return count;
        }

        while (count < max)
        {
            int w = ItemWidthGeneral(charClasses, ref textRef, end, pos, kind, arg);
            if (w == 0) break;
            pos += w;
            count++;
            if (count == min) minPos = pos;
        }
        return count;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ItemWidthGeneral(SimdScanners.CompiledCharClass[] charClasses, ref char textRef, int end, int pos, int kind, int arg)
    {
        if (pos >= end) return 0;
        switch (kind)
        {
            case LoopItemKind.Char:
                if (arg <= 0xFFFF) return Unsafe.Add(ref textRef, pos) == arg ? 1 : 0;
                int cp = OnigUnicode.CodePointAt(ref textRef, end, pos, out int w);
                return cp == arg && pos + w <= end ? w : 0;
            case LoopItemKind.CharClassBmp:
                return charClasses[arg].MatchesBmp(Unsafe.Add(ref textRef, pos)) ? 1 : 0;
            case LoopItemKind.CharClass:
                return charClasses[arg].MatchWidthAt(ref textRef, end, pos);
            case LoopItemKind.AnyNL:
                if (Unsafe.Add(ref textRef, pos) == '\n') return 0;
                OnigUnicode.CodePointAt(ref textRef, end, pos, out int wn);
                return pos + wn <= end ? wn : 0;
            default:
                OnigUnicode.CodePointAt(ref textRef, end, pos, out int wa);
                return pos + wa <= end ? wa : 0;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool EvalAssertSet(ref char inputRef, int inputLen, int end, int pos, bool behind, SimdScanners.CompiledCharClass cc, int edges)
    {
        if (behind)
        {
            return pos > 0
                ? cc.MatchesCodePoint(OnigUnicode.CodePointBefore(ref inputRef, pos)) || ((edges & 2) != 0 && pos < inputLen && Unsafe.Add(ref inputRef, pos - 1) == '\n')
                : (edges & 1) != 0;
        }
        return pos < end
            ? cc.MatchesCodePoint(OnigUnicode.CodePointAt(ref inputRef, end, pos, out _))
            : pos >= inputLen && (edges & 1) != 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool CheckAnchor(ref char inputRef, int inputLen, int pos, int searchStart, OnigAssertionKind kind)
    {
        switch (kind)
        {
            case OnigAssertionKind.LineStart:
                return pos == 0 || (pos < inputLen && Unsafe.Add(ref inputRef, pos - 1) == '\n');
            case OnigAssertionKind.LineEnd:
                return pos == inputLen || Unsafe.Add(ref inputRef, pos) == '\n';
            case OnigAssertionKind.BufferStart:
                return pos == 0;
            case OnigAssertionKind.BufferEnd:
                return pos == inputLen;
            case OnigAssertionKind.SemiEnd:
                return pos == inputLen || (pos == inputLen - 1 && Unsafe.Add(ref inputRef, pos) == '\n');
            case OnigAssertionKind.SearchStart:
                return pos == searchStart;
            case OnigAssertionKind.WordBoundary:
                return IsWordBefore(ref inputRef, pos, ascii: false) != IsWordAt(ref inputRef, inputLen, pos, ascii: false);
            case OnigAssertionKind.NonWordBoundary:
                return IsWordBefore(ref inputRef, pos, ascii: false) == IsWordAt(ref inputRef, inputLen, pos, ascii: false);
            case OnigAssertionKind.AsciiWordBoundary:
                return IsWordBefore(ref inputRef, pos, ascii: true) != IsWordAt(ref inputRef, inputLen, pos, ascii: true);
            case OnigAssertionKind.AsciiNonWordBoundary:
                return IsWordBefore(ref inputRef, pos, ascii: true) == IsWordAt(ref inputRef, inputLen, pos, ascii: true);
            case OnigAssertionKind.TextSegmentBoundary:
                return OnigUnicode.IsGraphemeBreak(ref inputRef, inputLen, pos);
            default:
                return !OnigUnicode.IsGraphemeBreak(ref inputRef, inputLen, pos);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsWordAt(ref char inputRef, int inputLen, int pos, bool ascii)
    {
        if (pos >= inputLen) return false;
        char c = Unsafe.Add(ref inputRef, pos);
        if (c < 128 || ascii) return OnigUnicode.IsAsciiWordChar(c);
        return OnigUnicode.IsStandaloneWordCodePoint(OnigUnicode.CodePointAt(ref inputRef, inputLen, pos, out _));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsWordBefore(ref char inputRef, int pos, bool ascii)
    {
        if (pos <= 0) return false;
        char c = Unsafe.Add(ref inputRef, pos - 1);
        if (c < 128 || ascii) return OnigUnicode.IsAsciiWordChar(c);
        return OnigUnicode.IsStandaloneWordCodePoint(OnigUnicode.CodePointBefore(ref inputRef, pos));
    }

    private static int MatchBackrefAt(
        ReadOnlySpan<char> input, ReadOnlySpan<char> text, ref char inputRef, int end, int gStart, int gEnd, int pos, bool ignoreCase)
    {
        int len = gEnd - gStart;
        if (!ignoreCase)
            return end - pos >= len && text.Slice(pos, len).SequenceEqual(input.Slice(gStart, len)) ? len : -1;

        int i = gStart, j = pos;
        while (i < gEnd)
        {
            if (j >= end) return -1;
            int a = OnigUnicode.CodePointAt(ref inputRef, input.Length, i, out int wa);
            int b = OnigUnicode.CodePointAt(ref inputRef, end, j, out int wb);
            if (a != b && OnigUnicode.Fold(a) != OnigUnicode.Fold(b)) return -1;
            i += wa;
            j += wb;
        }
        return j - pos;
    }
}
