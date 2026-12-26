#if !NETSTANDARD2_0
using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using MicroJit.Ir;
using MicroJit.Runtime;
#endif
using Onisha.Analysis;
using Onisha.Ast;
using Onisha.Bytecode;
using Onisha.Simd;

namespace Onisha.Compiler;

#if !NETSTANDARD2_0
/// <summary>
/// Immutable, atomically ref-counted bundle owning a native MicroJit <see cref="CompiledModule"/>
/// (x86-64 AVX2/SSE2 or ARM64 NEON machine code + unmanaged constant data) for a single compiled Onisha pattern.
/// Automatically releases native executable code and constant data via deterministic ref-counting on cache eviction,
/// Gen2 GC idle reclamation, Tier-2 IL promotion, or GC finalization for uncached instances.
/// </summary>
public sealed class CompiledMicroJitArtifact : IDisposable
{
    public const int ModeSearchOnce = 0;
    public const int ModeMatchAt = 1;
    public const int ModeCountMatches = 2;
    public const int FlagWriteCaps = 4;

    public const long ResultNoMatch = -1L;
    public const long ResultBacktrackLimitExceeded = -2L;
    public const long ResultFallbackToVm = -3L;
    public const long ResultStackOverflow = -4L;

    public readonly CompiledModule Module;
    public readonly CompiledFunction ExecFn;
    public readonly int GroupCount;
    public readonly int CaptureCount;
    public readonly int LoopCount;
    public readonly int SnapshotCount;
    public readonly bool NeedsBacktrack;
    public readonly bool NeedsCapsForExecution;
    public readonly bool UsesKeep;
    public readonly bool AllCapturesUnconditional;
    public readonly int MachineCodeBytes;
    public readonly int WindowsStackProbeBytes;

    // Owner refcount (owning core(s) + cache slot) for deterministic disposal while CompiledModule itself
    // ref-counts active in-flight executions safely.
    private int _ownerRefs = 1;
    // Last Gen2 GC epoch during which this artifact was used (checked without atomics on the hot path).
    private int _lastUsedEpoch;

    public CompiledMicroJitArtifact(
        CompiledModule module,
        CompiledFunction execFn,
        int groupCount,
        int loopCount,
        int snapshotCount,
        bool needsBacktrack,
        bool needsCapsForExecution,
        bool usesKeep,
        bool allCapturesUnconditional,
        int windowsStackProbeBytes = 0)
    {
        Module = module;
        ExecFn = execFn;
        GroupCount = groupCount;
        CaptureCount = groupCount - 1;
        LoopCount = loopCount;
        SnapshotCount = snapshotCount;
        NeedsBacktrack = needsBacktrack;
        NeedsCapsForExecution = needsCapsForExecution;
        UsesKeep = usesKeep;
        AllCapturesUnconditional = allCapturesUnconditional;
        MachineCodeBytes = module.MachineCodeBytes;
        WindowsStackProbeBytes = windowsStackProbeBytes;
        _lastUsedEpoch = Volatile.Read(ref OnigCache.s_gcEpoch);
    }

    public bool IsDisposed => Module.IsDisposed;

    internal int LastUsedEpoch => Volatile.Read(ref _lastUsedEpoch);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void Touch()
    {
        int epoch = Volatile.Read(ref OnigCache.s_gcEpoch);
        if (_lastUsedEpoch != epoch)
            _lastUsedEpoch = epoch;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool NeedsScratchBufferForMatch(bool captureNeeded) =>
        NeedsBacktrack || LoopCount > 0 || SnapshotCount > 0 || (CaptureCount > 0 && (captureNeeded || NeedsCapsForExecution));

    public bool NeedsScratchBufferForCount =>
        NeedsBacktrack || LoopCount > 0 || SnapshotCount > 0 || (CaptureCount > 0 && NeedsCapsForExecution);

    /// <summary>Minimum scratch ints required for captures + open regs + loops + keep + headroom.</summary>
    public int BaseScratchInts(bool captureNeeded)
    {
        bool withCaps = CaptureCount > 0 && (captureNeeded || NeedsCapsForExecution);
        int ints = withCaps ? GroupCount * 2 : 0;
        if (NeedsBacktrack)
        {
            if (withCaps) ints += GroupCount; // open capture starts
            if (UsesKeep) ints += 1;
        }
        ints += LoopCount * 2 + SnapshotCount;
        return ints;
    }

    internal bool TryAddOwner()
    {
        while (true)
        {
            int cur = Volatile.Read(ref _ownerRefs);
            if (cur <= 0) return false;
            if (Interlocked.CompareExchange(ref _ownerRefs, cur + 1, cur) == cur)
                return true;
        }
    }

    internal void ReleaseOwner()
    {
        if (Interlocked.Decrement(ref _ownerRefs) == 0)
        {
            Module.Dispose();
            GC.SuppressFinalize(this);
            OnigCache.TryReclaimIdleArenaIfEmpty();
        }
    }

    public void Dispose() => ReleaseOwner();

    ~CompiledMicroJitArtifact()
    {
        Module.Dispose();
        OnigCache.TryReclaimIdleArenaIfEmpty();
    }
}

/// <summary>
/// Compiles an Onisha <see cref="BytecodeProgram"/> directly into verified MicroJit IR and native
/// x86-64 (AVX2/SSE2) or ARM64 (NEON) machine code without <c>Reflection.Emit</c> (100% NativeAOT-compatible).
/// Preserves exact Oniguruma 6.9.10 UTF-16LE semantics by bailing cleanly (<see cref="CompiledMicroJitArtifact.ResultFallbackToVm"/>)
/// to the Tier-0 Bytecode VM if surrogate pairs or large non-ASCII Unicode classes/folds are encountered at runtime.
/// </summary>
public static class MicroJitCompiler
{
    private const int BtFrameBytes = 16;   // 4 ints per choice/barrier frame: [kindOrTarget, field1, field2, savedUndoTop]
    private const int UndoEntryBytes = 8;  // 2 ints per register undo entry: [regByteOff, oldVal]

    private const int BtKindBarrierAtomic = -1;
    private const int BtKindBarrierLook = -2;
    private const int BtKindBarrierNotLook = -3;
    private const int BtKindBarrierCond = -4;

    private const int MaxBytecodeLength = 4096;
    private const int MaxGroupCount = 65; // group 0 + up to 64 subcaptures
    private const int MaxLoopCount = 32;
    private const int MaxSnapshotCount = 64;
    private const int MaxLiteralTableEntries = 16;

    public static bool IsSupported => JitCompiler.IsNativeJitSupported;

    /// <summary>
    /// Attempts to compile <paramref name="program"/> into a native MicroJit artifact.
    /// Returns <see langword="null"/> if native MicroJit is unavailable on this host or if the program
    /// uses an opcode, prefilter, or feature not supported by this backend.
    /// </summary>
    public static CompiledMicroJitArtifact? TryCompile(BytecodeProgram program, CodeArena? codeArena = null)
    {
        if (!IsSupported)
            return null;

        if (program.UsesCalls)
            return null;

        if (program.Code.Length > MaxBytecodeLength
            || program.GroupCount > MaxGroupCount
            || program.LoopCount > MaxLoopCount
            || program.SnapshotCount > MaxSnapshotCount)
        {
            return null;
        }

        if (!IsPrefilterSupported(program.Prefilter))
            return null;

        // Pre-scan & validate every opcode, collect jump targets, and determine backtrack/capture requirements.
        int[] code = program.Code;
        var opOffsets = new List<int>(code.Length / 2 + 4);
        var ipToIndex = new Dictionary<int, int>(code.Length / 2 + 4);
        var jumpTargetIps = new HashSet<int>();
        bool needsBacktrack = false;
        List<int>? conditionalBtIndices = null;
        bool needsCapsForExecution = false;
        bool hasBackwardJump = false;

        int scanIp = 0;
        while (scanIp < code.Length)
        {
            int curOpIp = scanIp;
            int curOpIdx = opOffsets.Count;
            ipToIndex[curOpIp] = curOpIdx;
            opOffsets.Add(curOpIp);
            var op = (OpCode)code[scanIp++];

            switch (op)
            {
                case OpCode.Success:
                case OpCode.Fail:
                case OpCode.MatchAnyNL:
                case OpCode.MatchAny:
                case OpCode.Keep:
                    break;

                case OpCode.Jump:
                {
                    int target = code[scanIp++];
                    jumpTargetIps.Add(target);
                    if (target <= curOpIp) hasBackwardJump = true;
                    break;
                }

                case OpCode.JumpBack:
                {
                    int target = code[scanIp++];
                    jumpTargetIps.Add(target);
                    hasBackwardJump = true;
                    break;
                }

                case OpCode.Split:
                {
                    needsBacktrack = true;
                    int first = code[scanIp++];
                    int second = code[scanIp++];
                    jumpTargetIps.Add(first);
                    jumpTargetIps.Add(second);
                    break;
                }

                case OpCode.SplitLazy:
                {
                    needsBacktrack = true;
                    int body = code[scanIp++];
                    int exit = code[scanIp++];
                    jumpTargetIps.Add(body);
                    jumpTargetIps.Add(exit);
                    break;
                }

                case OpCode.Alt:
                {
                    int first = code[scanIp++];
                    int second = code[scanIp++];
                    int firstBitsIdx = code[scanIp++];
                    int secondBitsIdx = code[scanIp++];
                    if (firstBitsIdx < 0 || secondBitsIdx < 0
                        || !AreStartBitsAsciiAndEndDisjoint(program.Bits[firstBitsIdx], program.Bits[secondBitsIdx]))
                    {
                        (conditionalBtIndices ??= new List<int>(4)).Add(curOpIdx);
                    }
                    jumpTargetIps.Add(first);
                    jumpTargetIps.Add(second);
                    break;
                }

                case OpCode.AltSwitch:
                {
                    int swIdx = code[scanIp++];
                    int[] tbl = program.AltSwitches[swIdx];
                    int distinctCount = 0;
                    var seen = new HashSet<int>();
                    for (int k = 0; k < tbl.Length; k++)
                    {
                        int t = tbl[k];
                        if (t >= 0)
                        {
                            jumpTargetIps.Add(t);
                            if (seen.Add(t)) distinctCount++;
                        }
                    }
                    if (distinctCount > 254)
                        return null;
                    break;
                }

                case OpCode.MatchChar:
                case OpCode.MatchLiteral:
                case OpCode.MatchLiteralAsciiIC:
                case OpCode.MatchCharClassBmp:
                case OpCode.MatchCharClass:
                case OpCode.SaveOpen:
                case OpCode.SaveClose:
                    scanIp += 1;
                    break;

                case OpCode.MatchCharIC2:
                    scanIp += 2;
                    break;

                case OpCode.MatchLiteralUnicodeIC:
                {
                    string lit = program.Literals[code[scanIp++]];
                    if (!IsAllAscii(lit))
                        return null;
                    break;
                }

                case OpCode.AtomicLoopBmp:
                    scanIp += 3;
                    break;

                case OpCode.GreedyLoopBmp:
                case OpCode.GreedyLoopUntilChar:
                case OpCode.LazyLoopUntilChar:
                    needsBacktrack = true;
                    scanIp += 4;
                    break;

                case OpCode.LazyLoopBmp:
                    needsBacktrack = true;
                    scanIp += 3;
                    break;

                case OpCode.AtomicLoopGeneral:
                {
                    int kind = code[scanIp];
                    int arg = code[scanIp + 1];
                    if (kind == LoopItemKind.Char && arg > 0xFFFF)
                        return null;
                    scanIp += 4;
                    break;
                }

                case OpCode.GreedyLoopGeneral:
                {
                    int kind = code[scanIp];
                    int arg = code[scanIp + 1];
                    if (kind == LoopItemKind.Char && arg > 0xFFFF)
                        return null;
                    needsBacktrack = true;
                    scanIp += 5;
                    break;
                }

                case OpCode.LazyLoopGeneral:
                {
                    int kind = code[scanIp];
                    int arg = code[scanIp + 1];
                    if (kind == LoopItemKind.Char && arg > 0xFFFF)
                        return null;
                    needsBacktrack = true;
                    scanIp += 4;
                    break;
                }

                case OpCode.DisjointAltLoop:
                    scanIp += 5;
                    break;

                case OpCode.Assert:
                {
                    var ak = (OnigAssertionKind)code[scanIp++];
                    if (ak is OnigAssertionKind.TextSegmentBoundary or OnigAssertionKind.NotTextSegmentBoundary)
                        return null;
                    break;
                }

                case OpCode.AssertSet:
                    scanIp += 4;
                    break;

                case OpCode.AssertLiteral:
                    scanIp += 3;
                    break;

                case OpCode.AssertLiteralTable:
                {
                    var tbl = program.LiteralTables[code[scanIp + 2]];
                    if (tbl.AllEntries.Length > MaxLiteralTableEntries)
                        return null;
                    scanIp += 3;
                    break;
                }

                case OpCode.LoopInit:
                    (conditionalBtIndices ??= new List<int>(4)).Add(curOpIdx);
                    scanIp += 1;
                    break;

                case OpCode.LoopHead:
                {
                    (conditionalBtIndices ??= new List<int>(4)).Add(curOpIdx);
                    int exitIp = code[scanIp + 4];
                    jumpTargetIps.Add(exitIp);
                    scanIp += 6;
                    break;
                }

                case OpCode.LoopEnter:
                {
                    (conditionalBtIndices ??= new List<int>(4)).Add(curOpIdx);
                    int groupsIdx = code[scanIp + 2];
                    if (groupsIdx >= 0) needsCapsForExecution = true;
                    scanIp += 3;
                    break;
                }

                case OpCode.LoopTail:
                {
                    (conditionalBtIndices ??= new List<int>(4)).Add(curOpIdx);
                    int headIp = code[scanIp + 1];
                    int exitIp = code[scanIp + 2];
                    int groupsIdx = code[scanIp + 4];
                    if (groupsIdx >= 0) needsCapsForExecution = true;
                    jumpTargetIps.Add(headIp);
                    jumpTargetIps.Add(exitIp);
                    hasBackwardJump = true;
                    scanIp += 5;
                    break;
                }

                case OpCode.AtomicStart:
                {
                    needsBacktrack = true;
                    int id = code[scanIp++];
                    if ((uint)id >= 32768) return null;
                    break;
                }

                case OpCode.AtomicEnd:
                case OpCode.CondEnd:
                    needsBacktrack = true;
                    scanIp += 1;
                    break;

                case OpCode.LookStart:
                {
                    needsBacktrack = true;
                    int id = code[scanIp + 1];
                    int contIp = code[scanIp + 2];
                    if ((uint)id >= 32768) return null;
                    jumpTargetIps.Add(contIp);
                    scanIp += 3;
                    break;
                }

                case OpCode.LookEnd:
                    needsBacktrack = true;
                    scanIp += 2;
                    break;

                case OpCode.CondStart:
                {
                    needsBacktrack = true;
                    int id = code[scanIp];
                    int elseIp = code[scanIp + 1];
                    if ((uint)id >= 32768) return null;
                    jumpTargetIps.Add(elseIp);
                    scanIp += 2;
                    break;
                }

                case OpCode.CondRef:
                {
                    needsCapsForExecution = true;
                    int elseIp = code[scanIp];
                    int cnt = code[scanIp + 1];
                    jumpTargetIps.Add(elseIp);
                    scanIp += 2 + cnt;
                    break;
                }

                case OpCode.MatchBackRef:
                {
                    bool ic = code[scanIp] != 0;
                    if (ic) return null;
                    needsCapsForExecution = true;
                    int cnt = code[scanIp + 1];
                    scanIp += 2 + cnt;
                    break;
                }

                default:
                    // BehindStart/BehindEnd, Call/RetIfCalled, MatchAbsent -> handled by Tier-2 IL / Tier-0 VM
                    return null;
            }
        }

        // Verify all jump targets map to valid instruction offsets
        foreach (int targetIp in jumpTargetIps)
        {
            if (!ipToIndex.ContainsKey(targetIp))
                return null;
        }

        // Detect deterministic quoted-string / disjoint-alt quantifier loops (e.g. "([^"\\]|\\.)*")
        // so they compile to single-pass AVX2 SkipCharBitmapU16 loops without forcing backtracking!
        var fusedQuotedLoops = DetectFusedQuotedLoops(program, code, opOffsets, ipToIndex);
        var fusedLiteralTries = DetectFusedLiteralTries(program, code, opOffsets, ipToIndex, fusedQuotedLoops);

        if (!needsBacktrack && conditionalBtIndices is not null)
        {
            foreach (int btIdx in conditionalBtIndices)
            {
                bool insideFused = false;
                if (fusedQuotedLoops is not null)
                {
                    foreach (var fq in fusedQuotedLoops.Values)
                    {
                        if (btIdx >= fq.HeadIdx && btIdx <= fq.EndIdx)
                        {
                            insideFused = true;
                            break;
                        }
                    }
                }
                if (!insideFused && fusedLiteralTries is not null)
                {
                    foreach (var ft in fusedLiteralTries.Values)
                    {
                        if (btIdx >= ft.HeadIdx && btIdx <= ft.EndIdx)
                        {
                            insideFused = true;
                            break;
                        }
                    }
                }
                if (!insideFused)
                {
                    needsBacktrack = true;
                    break;
                }
            }
        }

        int fusedLoopInitCount = 0;
        if (fusedQuotedLoops is not null)
        {
            foreach (var fq in fusedQuotedLoops.Values)
                if (fq.IsLoopInitForm) fusedLoopInitCount++;
        }

        int groupCount = program.GroupCount;
        int captureCount = groupCount - 1;
        int capRegsBytes = captureCount > 0 ? groupCount * 8 : 0;
        int openRegsBytes = (needsBacktrack && captureCount > 0) ? groupCount * 4 : 0;
        int loopCount = fusedLoopInitCount >= program.LoopCount ? 0 : program.LoopCount;
        int snapshotCount = loopCount == 0 ? 0 : program.SnapshotCount;
        int loopRegsBytes = (loopCount * 2 + snapshotCount) * 4;
        bool usesKeep = program.UsesKeep;
        int keepRegBytes = (needsBacktrack && usesKeep) ? 4 : 0;

        var mb = new IrModuleBuilder();

        // Constant data helpers (deduplicated per index)
        var litDataIds = new DataId?[program.Literals.Length];
        DataId GetLiteralData(int litIdx)
        {
            if (litDataIds[litIdx].HasValue) return litDataIds[litIdx]!.Value;
            var id = mb.AddConstData(Encoding.Unicode.GetBytes(program.Literals[litIdx]));
            litDataIds[litIdx] = id;
            return id;
        }

        var ccBitmapIds = new DataId?[program.CharClasses.Length];
        var ccNegBitmapIds = new DataId?[program.CharClasses.Length];
        var ccTableIds = new DataId?[program.CharClasses.Length];
        var bitsTableIds = new DataId?[program.Bits.Length];

        DataId AddBitmap16(ulong lo, ulong hi)
        {
            Span<byte> bmp = stackalloc byte[16];
            BinaryPrimitives.WriteUInt64LittleEndian(bmp[..8], lo);
            BinaryPrimitives.WriteUInt64LittleEndian(bmp[8..], hi);
            return mb.AddConstData(bmp);
        }

        DataId GetCcBitmap(SimdScanners.CompiledCharClass cc, int idx)
        {
            if (idx >= 0 && ccBitmapIds[idx].HasValue) return ccBitmapIds[idx]!.Value;
            var id = AddBitmap16(cc.AsciiLo, cc.AsciiHi);
            if (idx >= 0) ccBitmapIds[idx] = id;
            return id;
        }

        DataId GetCcNegBitmap(SimdScanners.CompiledCharClass cc, int idx)
        {
            if (idx >= 0 && ccNegBitmapIds[idx].HasValue) return ccNegBitmapIds[idx]!.Value;
            var id = AddBitmap16(~cc.AsciiLo, ~cc.AsciiHi);
            if (idx >= 0) ccNegBitmapIds[idx] = id;
            return id;
        }

        DataId GetCcTable(SimdScanners.CompiledCharClass cc, int idx)
        {
            if (idx >= 0 && ccTableIds[idx].HasValue) return ccTableIds[idx]!.Value;
            var id = mb.AddConstData(cc.GetAsciiTable());
            if (idx >= 0) ccTableIds[idx] = id;
            return id;
        }

        DataId GetStartBitsTable(int bitsIdx)
        {
            if (bitsTableIds[bitsIdx].HasValue) return bitsTableIds[bitsIdx]!.Value;
            var sb = program.Bits[bitsIdx];
            Span<byte> tbl = stackalloc byte[128];
            for (int c = 0; c < 64; c++) tbl[c] = (byte)((sb.Low >> c) & 1UL);
            for (int c = 0; c < 64; c++) tbl[64 + c] = (byte)((sb.High >> c) & 1UL);
            var id = mb.AddConstData(tbl);
            bitsTableIds[bitsIdx] = id;
            return id;
        }

        // Prefilter constant data
        var pre = program.Prefilter;
        DataId? prefilterLitId = null;
        if (!string.IsNullOrEmpty(pre.Literal) && pre.Literal.Length > 8)
            prefilterLitId = mb.AddConstData(Encoding.Unicode.GetBytes(pre.Literal));

        DataId? prefilterCcBmpId = null;
        if (pre.Kind == PrefilterKind.LeadingCharClass && pre.CharClass is { } pcc)
        {
            if (pcc.IsAsciiOnly && pcc.FastKind != SimdScanners.CharClassFastKind.SingleChar && pcc.FastKind != SimdScanners.CharClassFastKind.SingleRange)
                prefilterCcBmpId = GetCcBitmap(pcc, -1);
            else if (pcc.AllNonAscii)
                prefilterCcBmpId = GetCcNegBitmap(pcc, -1); // SkipCharBitmapU16(~S) stops at S or >= 128!
        }
        else if (pre.Kind == PrefilterKind.LeadingMultiLiteral)
        {
            prefilterCcBmpId = AddBitmap16(pre.StartBits.Low, pre.StartBits.High);
        }
        else if (pre.Kind == PrefilterKind.LeadingLiteralIgnoreCase && pre.IgnoreCaseLiteral is { PureAscii: { Length: > 0 } icPre } uicPre)
        {
            int anchorOff = uicPre.AnchorAOff;
            if (icPre.Mask[anchorOff] != 0)
            {
                int loC = icPre.Lowered[anchorOff];
                int hiC = loC & ~0x20;
                ulong lo = 0, hi = 0;
                if (loC < 64) lo |= 1UL << loC; else hi |= 1UL << (loC - 64);
                if (hiC < 64) lo |= 1UL << hiC; else hi |= 1UL << (hiC - 64);
                prefilterCcBmpId = AddBitmap16(lo, hi);
            }
        }
        else if (pre.Kind == PrefilterKind.PrecededCharSet && pre.PrecededClass is { } precCc)
        {
            if (precCc.FastKind != SimdScanners.CharClassFastKind.SingleChar && precCc.FastKind != SimdScanners.CharClassFastKind.SingleRange)
                prefilterCcBmpId = GetCcBitmap(precCc, -1);
        }
        else if (pre.Kind == PrefilterKind.InnerLiteralWithPrefixClass && pre.InnerClass is { IsAsciiOnly: true } innerCc)
        {
            if (innerCc.FastKind != SimdScanners.CharClassFastKind.SingleChar && innerCc.FastKind != SimdScanners.CharClassFastKind.SingleRange)
                prefilterCcBmpId = GetCcBitmap(innerCc, -1);
        }

        DataId? precededTableId = null;
        if (pre.HasPrecededBy)
        {
            Span<byte> tbl = stackalloc byte[128];
            for (int c = 0; c < 64; c++) tbl[c] = (byte)((pre.PrecededLo >> c) & 1UL);
            for (int c = 0; c < 64; c++) tbl[64 + c] = (byte)((pre.PrecededHi >> c) & 1UL);
            precededTableId = mb.AddConstData(tbl);
        }

        DataId? preStartBitsTableId = null;
        if ((pre.Kind == PrefilterKind.PrecededCharSet || pre.Kind == PrefilterKind.InnerLiteralWithPrefixClass) && !pre.StartBits.IsAny && !pre.StartBits.Empty)
        {
            Span<byte> tbl = stackalloc byte[128];
            for (int c = 0; c < 64; c++) tbl[c] = (byte)((pre.StartBits.Low >> c) & 1UL);
            for (int c = 0; c < 64; c++) tbl[64 + c] = (byte)((pre.StartBits.High >> c) & 1UL);
            preStartBitsTableId = mb.AddConstData(tbl);
        }

        DataId? prefixLoopTableId = pre.PrefixLoopClass is not null ? GetCcTable(pre.PrefixLoopClass, -1) : null;
        DataId? prefixLoopTable2Id = pre.PrefixLoopClass2 is not null ? GetCcTable(pre.PrefixLoopClass2, -1) : null;

        // If opcode 0 is \b (WordBoundary) and StartBits contains ONLY ASCII word chars ([0-9A-Za-z_]),
        // mid-word prefilter candidates can skip the entire remaining ASCII word inside the prefilter loop!
        const ulong AsciiWordLo = 0x03FF_0000_0000_0000UL;
        const ulong AsciiWordHi = 0x07FF_FFFE_87FF_FFFEUL;
        DataId? leadingWordSkipBmpId = null;
        if ((pre.Kind == PrefilterKind.LeadingMultiLiteral || pre.Kind == PrefilterKind.LeadingCharClass)
            && code.Length >= 2
            && (OpCode)code[0] == OpCode.Assert
            && (OnigAssertionKind)code[1] == OnigAssertionKind.WordBoundary
            && !pre.StartBits.Empty && !pre.StartBits.NonAscii && !pre.StartBits.End
            && (pre.StartBits.Low & ~AsciiWordLo) == 0
            && (pre.StartBits.High & ~AsciiWordHi) == 0)
        {
            leadingWordSkipBmpId = AddBitmap16(AsciiWordLo, AsciiWordHi);
        }

        // Unified native entry point:
        //   arg0: scanFrom (I32)
        //   arg1: startAt (I32, origin for \G and surrogate-pair check)
        //   arg2: modeFlags (I32: bits 0..1 = mode [0=SearchOnce, 1=MatchAt, 2=CountMatches], bit 2 = writeCaps)
        //   arg3: backtrackBudget (I32: 0 = unlimited, >0 = step limit before ResultBacktrackLimitExceeded)
        var fn = mb.DefineFunction("exec_onig", IrType.I64, IrType.I32, IrType.I32, IrType.I32, IrType.I32);
        var bufText = new BufferId(0);
        var bufScratch = new BufferId(1);

        var argScanFrom = fn.ArgI32(0);
        var argStartAt = fn.ArgI32(1);
        var argModeFlags = fn.ArgI32(2);
        var argBudget = fn.ArgI32(3);

        var modeVal = fn.And(argModeFlags, fn.ConstI32(3));
        var writeCapsVal = fn.And(argModeFlags, fn.ConstI32(CompiledMicroJitArtifact.FlagWriteCaps));

        // Hot locals (pinned in hardware registers by MicroJit 0.3.0 loop-weighted register allocator!)
        var locPos = fn.DeclareLocalI32();
        var locSearchPos = fn.DeclareLocalI32();
        var locCand = fn.DeclareLocalI32();
        var locFailAdv = fn.DeclareLocalI32();
        var locCount = fn.DeclareLocalI32();
        LocalI32 locStartAt = default;
        if (program.UsesSearchStart)
        {
            locStartAt = fn.DeclareLocalI32();
            fn.StoreLocal(locStartAt, argStartAt);
        }
        ValI32 CurrentStartAt() => program.UsesSearchStart ? fn.LoadLocal(locStartAt) : argStartAt;

        LocalI32 locBtTop = default;
        LocalI32 locBtBase = default;
        LocalI32 locUndoTop = default;
        LocalI32 locBufEnd = default;
        LocalI32 locBudget = default;
        LocalI32 locBtAux = default;
        LocalI32 locOpenBase = default;
        LocalI32 locLoopBase = default;
        LocalI32 locKeepOff = default;
        LocalI32 locKeepPos = default; // deterministic-only \K local

        bool usesScratch = needsBacktrack || loopCount > 0 || snapshotCount > 0 || captureCount > 0;
        if (needsBacktrack)
        {
            locBtTop = fn.DeclareLocalI32();
            locBtBase = fn.DeclareLocalI32();
            locUndoTop = fn.DeclareLocalI32();
            locBufEnd = fn.DeclareLocalI32();
            locBudget = fn.DeclareLocalI32();
            locBtAux = fn.DeclareLocalI32();
            if (captureCount > 0) locOpenBase = fn.DeclareLocalI32();
            if (usesKeep) locKeepOff = fn.DeclareLocalI32();
        }
        else if (usesKeep)
        {
            locKeepPos = fn.DeclareLocalI32();
        }
        if (loopCount > 0 || snapshotCount > 0)
        {
            locLoopBase = fn.DeclareLocalI32();
        }

        var textLen = fn.ShrU(fn.BufLen(bufText), fn.ConstI32(1));
        int minLen = program.MinMatchLength;

        var lblOuterLoop = fn.DefineLabel();
        var lblBodyEntry = fn.DefineLabel();
        var lblOuterDone = fn.DefineLabel();
        var lblMatchFailed = fn.DefineLabel();
        var lblBacktrackDispatch = fn.DefineLabel();
        var lblMatchSucceeded = fn.DefineLabel();
        var lblReturnBacktrackExceeded = fn.DefineLabel();
        var lblReturnFallbackToVm = fn.DefineLabel();
        var lblReturnStackOverflow = fn.DefineLabel();

        var ipLabels = new Dictionary<int, IrLabel>(jumpTargetIps.Count);
        foreach (int targetIp in jumpTargetIps)
        {
            int targetIdx = ipToIndex[targetIp];
            if (fusedQuotedLoops is not null)
            {
                bool insideFused = false;
                foreach (var fq in fusedQuotedLoops.Values)
                {
                    if (targetIdx > fq.HeadIdx && targetIdx <= fq.EndIdx)
                    {
                        insideFused = true;
                        break;
                    }
                }
                if (insideFused) continue;
            }
            if (fusedLiteralTries is not null)
            {
                bool insideFused = false;
                foreach (var ft in fusedLiteralTries.Values)
                {
                    if (targetIdx > ft.HeadIdx && targetIdx <= ft.EndIdx)
                    {
                        insideFused = true;
                        break;
                    }
                }
                if (insideFused) continue;
            }
            if (!ipLabels.ContainsKey(targetIdx))
                ipLabels[targetIdx] = fn.DefineLabel();
        }

        var btTargets = new List<IrLabel>();
        int RegisterBtTarget(IrLabel lbl)
        {
            int existing = btTargets.IndexOf(lbl);
            if (existing >= 0) return existing;
            int id = btTargets.Count;
            btTargets.Add(lbl);
            return id;
        }

        // Guard invalid scanFrom or insufficient remaining text
        fn.BranchIfTrue(fn.LtS(argScanFrom, fn.ConstI32(0)), lblOuterDone);
        fn.BranchIfTrue(fn.GtS(fn.Add(argScanFrom, fn.ConstI32(minLen)), textLen), lblOuterDone);

        fn.StoreLocal(locSearchPos, argScanFrom);
        fn.StoreLocal(locCount, fn.ConstI32(0));

        // Compute dynamic scratch layout once at entry
        if (usesScratch && (needsBacktrack || loopCount > 0 || snapshotCount > 0))
        {
            ValI32 capRegionBytes;
            if (captureCount == 0)
            {
                capRegionBytes = fn.ConstI32(0);
            }
            else if (needsCapsForExecution)
            {
                capRegionBytes = fn.ConstI32(capRegsBytes);
            }
            else
            {
                capRegionBytes = fn.Select(fn.Ne(writeCapsVal, fn.ConstI32(0)), fn.ConstI32(capRegsBytes), fn.ConstI32(0));
            }

            ValI32 cursor = capRegionBytes;
            if (needsBacktrack && captureCount > 0)
            {
                fn.StoreLocal(locOpenBase, cursor);
                if (needsCapsForExecution)
                    cursor = fn.Add(cursor, fn.ConstI32(openRegsBytes));
                else
                    cursor = fn.Add(cursor, fn.Select(fn.Ne(writeCapsVal, fn.ConstI32(0)), fn.ConstI32(openRegsBytes), fn.ConstI32(0)));
            }
            if (needsBacktrack && usesKeep)
            {
                fn.StoreLocal(locKeepOff, cursor);
                cursor = fn.Add(cursor, fn.ConstI32(keepRegBytes));
            }
            if (loopCount > 0 || snapshotCount > 0)
            {
                fn.StoreLocal(locLoopBase, cursor);
                cursor = fn.Add(cursor, fn.ConstI32(loopRegsBytes));
            }
            if (needsBacktrack)
            {
                fn.StoreLocal(locBtBase, cursor);
                var bufEnd = fn.And(fn.BufLen(bufScratch), fn.ConstI32(~7)); // 8-byte aligned top for undo trail
                fn.StoreLocal(locBufEnd, bufEnd);
                fn.BranchIfTrue(fn.GtS(cursor, bufEnd), lblReturnStackOverflow);
                fn.StoreLocal(locBudget, argBudget);
            }
        }

        // Helper: push 16-byte choice/barrier frame on upward stack
        void EmitPushBt(ValI32 kindOrTarget, ValI32 field1, ValI32 field2)
        {
            var top = fn.LoadLocal(locBtTop);
            var nextTop = fn.Add(top, fn.ConstI32(BtFrameBytes));
            fn.BranchIfTrue(fn.GtS(nextTop, fn.LoadLocal(locUndoTop)), lblReturnStackOverflow);
            var win = fn.CheckBufWindow(bufScratch, top, BtFrameBytes, writable: true);
            fn.WindowStoreI32(win, 0, kindOrTarget);
            fn.WindowStoreI32(win, 4, field1);
            fn.WindowStoreI32(win, 8, field2);
            fn.WindowStoreI32(win, 12, fn.LoadLocal(locUndoTop));
            fn.StoreLocal(locBtTop, nextTop);
        }

        // Helper: undoable 32-bit register store into bufScratch (grows undo trail downward from locUndoTop)
        void EmitSetReg(ValI32 byteOff, ValI32 newVal)
        {
            if (needsBacktrack)
            {
                var oldVal = fn.BufLoadI32(bufScratch, byteOff);
                fn.If(fn.Ne(oldVal, newVal), () =>
                {
                    fn.If(fn.GtS(fn.LoadLocal(locBtTop), fn.LoadLocal(locBtBase)), () =>
                    {
                        var nextUndo = fn.Sub(fn.LoadLocal(locUndoTop), fn.ConstI32(UndoEntryBytes));
                        fn.BranchIfTrue(fn.LtS(nextUndo, fn.LoadLocal(locBtTop)), lblReturnStackOverflow);
                        var uWin = fn.CheckBufWindow(bufScratch, nextUndo, UndoEntryBytes, writable: true);
                        fn.WindowStoreI32(uWin, 0, byteOff);
                        fn.WindowStoreI32(uWin, 4, oldVal);
                        fn.StoreLocal(locUndoTop, nextUndo);
                    });
                    fn.BufStoreI32(bufScratch, byteOff, newVal);
                });
            }
            else
            {
                fn.BufStoreI32(bufScratch, byteOff, newVal);
            }
        }

        // Helper: restore register undo trail up to targetUndoTop
        void EmitRestoreUndoTo(ValI32 targetUndoTop)
        {
            var lblLoop = fn.DefineLabel();
            var lblDone = fn.DefineLabel();
            fn.MarkLabel(lblLoop);
            var cur = fn.LoadLocal(locUndoTop);
            fn.BranchIfTrue(fn.GeS(cur, targetUndoTop), lblDone);
            var uWin = fn.CheckBufWindow(bufScratch, cur, UndoEntryBytes);
            var off = fn.WindowLoadI32(uWin, 0);
            var val = fn.WindowLoadI32(uWin, 4);
            fn.BufStoreI32(bufScratch, off, val);
            fn.StoreLocal(locUndoTop, fn.Add(cur, fn.ConstI32(UndoEntryBytes)));
            fn.Jump(lblLoop);
            fn.MarkLabel(lblDone);
        }

        void EmitSaveOpen(int group, ValI32 posVal)
        {
            if (captureCount == 0 || group == 0) return;
            void Body()
            {
                if (needsBacktrack)
                    EmitSetReg(fn.Add(fn.LoadLocal(locOpenBase), fn.ConstI32(group * 4)), posVal);
                else
                    fn.BufStoreI32(bufScratch, fn.ConstI32(group * 8), posVal);
            }
            if (needsCapsForExecution) Body();
            else fn.If(fn.Ne(writeCapsVal, fn.ConstI32(0)), Body);
        }

        void EmitSaveClose(int group, ValI32 posVal)
        {
            if (captureCount == 0 || group == 0) return;
            void Body()
            {
                if (needsBacktrack)
                {
                    var openPos = fn.BufLoadI32(bufScratch, fn.Add(fn.LoadLocal(locOpenBase), fn.ConstI32(group * 4)));
                    EmitSetReg(fn.ConstI32(group * 8), openPos);
                    EmitSetReg(fn.ConstI32(group * 8 + 4), posVal);
                }
                else
                {
                    fn.BufStoreI32(bufScratch, fn.ConstI32(group * 8 + 4), posVal);
                }
            }
            if (needsCapsForExecution) Body();
            else fn.If(fn.Ne(writeCapsVal, fn.ConstI32(0)), Body);
        }

        // Shared scratch locals for assertions / loops / give-back
        LocalI32? sharedPrevW = null;
        LocalI32? sharedNextW = null;
        LocalI32? sharedTmpA = null;
        LocalI32? sharedTmpB = null;

        // ModeMatchAt fast entry (single-position anchored attempt for OnigScanner.Walk!)
        fn.If(fn.Eq(modeVal, fn.ConstI32(CompiledMicroJitArtifact.ModeMatchAt)), () =>
        {
            fn.StoreLocal(locCand, argScanFrom);
            fn.StoreLocal(locFailAdv, fn.Add(textLen, fn.ConstI32(1)));
            fn.Jump(lblBodyEntry);
        });

        // --- Outer Search Loop ---
        fn.MarkLabel(lblOuterLoop);
        fn.BranchIfTrue(fn.GtS(fn.Add(fn.LoadLocal(locSearchPos), fn.ConstI32(minLen)), textLen), lblOuterDone);

        EmitPrefilter(fn, pre, bufText, textLen, minLen, CurrentStartAt(),
            locSearchPos, locCand, locFailAdv, lblOuterDone, lblReturnFallbackToVm,
            prefilterLitId, prefilterCcBmpId, precededTableId, preStartBitsTableId,
            prefixLoopTableId, prefixLoopTable2Id, leadingWordSkipBmpId);

        // Surrogate-pair start guard: never start mid-pair (cand > startAt && lowSurr(text[cand]) && highSurr(text[cand-1]))!
        // Elided completely when pattern StartBits cannot start with non-ASCII (text[cand] < 128).
        if (pre.StartBits.NonAscii || pre.StartBits.Empty)
        {
            var cnd = fn.LoadLocal(locCand);
            fn.If(fn.GtS(cnd, CurrentStartAt()), () =>
            {
                fn.If(fn.LtS(cnd, textLen), () =>
                {
                    var chAt = fn.BufLoadU16(bufText, fn.Shl(cnd, fn.ConstI32(1)));
                    fn.If(fn.LtU(fn.Sub(chAt, fn.ConstI32(0xDC00)), fn.ConstI32(0x400)), () =>
                    {
                        var chPrev = fn.BufLoadU16(bufText, fn.Shl(fn.Sub(cnd, fn.ConstI32(1)), fn.ConstI32(1)));
                        fn.If(fn.LtU(fn.Sub(chPrev, fn.ConstI32(0xD800)), fn.ConstI32(0x400)), () =>
                        {
                            fn.StoreLocal(locSearchPos, fn.Add(cnd, fn.ConstI32(1)));
                            fn.Jump(lblOuterLoop);
                        });
                    });
                });
            });
        }

        // --- Candidate Match Entry ---
        fn.MarkLabel(lblBodyEntry);
        fn.StoreLocal(locPos, fn.LoadLocal(locCand));
        if (needsBacktrack)
        {
            fn.StoreLocal(locBtTop, fn.LoadLocal(locBtBase));
            fn.StoreLocal(locUndoTop, fn.LoadLocal(locBufEnd));
            if (usesKeep)
                fn.BufStoreI32(bufScratch, fn.LoadLocal(locKeepOff), fn.ConstI32(-1));
            fn.If(fn.Eq(modeVal, fn.ConstI32(CompiledMicroJitArtifact.ModeCountMatches)), () =>
                fn.StoreLocal(locBudget, argBudget));
        }
        else if (usesKeep)
        {
            fn.StoreLocal(locKeepPos, fn.ConstI32(-1));
        }

        // Reset subcapture registers [2 .. 2*GroupCount-1] to -1 unless all captures are written unconditionally
        if (captureCount > 0 && (!program.AllCapturesUnconditional || needsBacktrack))
        {
            void EmitResetCaps()
            {
                int subCapCount = captureCount * 2;
                if (subCapCount <= 16)
                {
                    var win = fn.CheckBufWindow(bufScratch, fn.ConstI32(8), subCapCount * 4, writable: true);
                    for (int r = 0; r < subCapCount; r++)
                        fn.WindowStoreI32(win, r * 4, fn.ConstI32(-1));
                }
                else
                {
                    sharedTmpA ??= fn.DeclareLocalI32();
                    fn.StoreLocal(sharedTmpA.Value, fn.ConstI32(8));
                    var lblCapClr = fn.DefineLabel();
                    var lblCapClrDone = fn.DefineLabel();
                    fn.MarkLabel(lblCapClr);
                    var off = fn.LoadLocal(sharedTmpA.Value);
                    fn.BranchIfTrue(fn.GeS(off, fn.ConstI32(capRegsBytes)), lblCapClrDone);
                    fn.BufStoreI32(bufScratch, off, fn.ConstI32(-1));
                    fn.StoreLocal(sharedTmpA.Value, fn.Add(off, fn.ConstI32(4)));
                    fn.Jump(lblCapClr);
                    fn.MarkLabel(lblCapClrDone);
                }
            }

            if (needsCapsForExecution) EmitResetCaps();
            else fn.If(fn.Ne(writeCapsVal, fn.ConstI32(0)), EmitResetCaps);
        }

        var failLabel = needsBacktrack ? lblBacktrackDispatch : lblMatchFailed;

        // --- Emit Lowered Bytecode Body ---
        for (int idx = 0; idx < opOffsets.Count; idx++)
        {
            if (ipLabels.TryGetValue(idx, out var curLbl))
                fn.MarkLabel(curLbl);

            // Emit fused deterministic AVX2 quoted-string / disjoint-alt quantifier loop (both LoopInit and Alt forms!)
            if (fusedQuotedLoops is not null && fusedQuotedLoops.TryGetValue(idx, out var fq))
            {
                var cc0 = program.CharClasses[fq.Cc0Idx];
                var cc0BmpId = GetCcBitmap(cc0, fq.Cc0Idx);
                LocalI32? locLoopStart = fq.Min > 0 ? fn.DeclareLocalI32() : null;
                if (locLoopStart.HasValue) fn.StoreLocal(locLoopStart.Value, fn.LoadLocal(locPos));

                var lblLoop = fn.DefineLabel();
                var lblTryEsc = fn.DefineLabel();
                var lblDone = fn.DefineLabel();

                fn.MarkLabel(lblLoop);
                var curP = fn.LoadLocal(locPos);
                var skipped = fn.SkipCharBitmapU16(bufText, curP, cc0BmpId);
                if (fq.CapIndex > 0)
                {
                    void StoreRunCap()
                    {
                        fn.If(fn.GtS(skipped, curP), () =>
                        {
                            if (needsBacktrack)
                            {
                                EmitSetReg(fn.ConstI32(fq.CapIndex * 8), fn.Sub(skipped, fn.ConstI32(1)));
                                EmitSetReg(fn.ConstI32(fq.CapIndex * 8 + 4), skipped);
                            }
                            else
                            {
                                fn.BufStoreI32(bufScratch, fn.ConstI32(fq.CapIndex * 8), fn.Sub(skipped, fn.ConstI32(1)));
                                fn.BufStoreI32(bufScratch, fn.ConstI32(fq.CapIndex * 8 + 4), skipped);
                            }
                        });
                    }
                    if (needsCapsForExecution) StoreRunCap();
                    else fn.If(fn.Ne(writeCapsVal, fn.ConstI32(0)), StoreRunCap);
                }
                fn.StoreLocal(locPos, skipped);
                fn.BranchIfTrue(fn.GeS(skipped, textLen), lblDone);

                var stopC = fn.BufLoadU16(bufText, fn.Shl(skipped, fn.ConstI32(1)));
                if (!cc0.IsAsciiOnly)
                {
                    fn.BranchIfTrue(fn.LtS(stopC, fn.ConstI32(128)), lblTryEsc);
                    fn.BranchIfTrue(fn.LtU(fn.Sub(stopC, fn.ConstI32(0xD800)), fn.ConstI32(0x400)), lblReturnFallbackToVm);
                    if (!cc0.AllNonAscii)
                        EmitCharClassBranchIfNoMatch(fn, cc0, fq.Cc0Idx, stopC, lblDone, lblReturnFallbackToVm, GetCcTable);
                    var nextS = fn.Add(skipped, fn.ConstI32(1));
                    if (fq.CapIndex > 0)
                    {
                        void StoreNonAsciiCap()
                        {
                            if (needsBacktrack)
                            {
                                EmitSetReg(fn.ConstI32(fq.CapIndex * 8), skipped);
                                EmitSetReg(fn.ConstI32(fq.CapIndex * 8 + 4), nextS);
                            }
                            else
                            {
                                fn.BufStoreI32(bufScratch, fn.ConstI32(fq.CapIndex * 8), skipped);
                                fn.BufStoreI32(bufScratch, fn.ConstI32(fq.CapIndex * 8 + 4), nextS);
                            }
                        }
                        if (needsCapsForExecution) StoreNonAsciiCap();
                        else fn.If(fn.Ne(writeCapsVal, fn.ConstI32(0)), StoreNonAsciiCap);
                    }
                    fn.StoreLocal(locPos, nextS);
                    fn.CheckFuel(1);
                    fn.Jump(lblLoop);
                }

                fn.MarkLabel(lblTryEsc);
                fn.BranchIfTrue(fn.Ne(stopC, fn.ConstI32(fq.EscChar)), lblDone);
                var pNext1 = fn.Add(skipped, fn.ConstI32(1));
                fn.BranchIfTrue(fn.GeS(pNext1, textLen), lblDone);
                var c2 = fn.BufLoadU16(bufText, fn.Shl(pNext1, fn.ConstI32(1)));
                if (fq.SecondOp == OpCode.MatchAnyNL)
                {
                    fn.BranchIfTrue(fn.Eq(c2, fn.ConstI32('\n')), lblDone);
                    fn.BranchIfTrue(fn.LtU(fn.Sub(c2, fn.ConstI32(0xD800)), fn.ConstI32(0x400)), lblReturnFallbackToVm);
                }
                else if (fq.SecondOp == OpCode.MatchAny)
                {
                    fn.BranchIfTrue(fn.LtU(fn.Sub(c2, fn.ConstI32(0xD800)), fn.ConstI32(0x400)), lblReturnFallbackToVm);
                }
                else
                {
                    EmitCharClassBranchIfNoMatch(fn, program.CharClasses[fq.SecondCcIdx], fq.SecondCcIdx, c2, lblDone, lblReturnFallbackToVm, GetCcTable);
                }
                var pNext2 = fn.Add(skipped, fn.ConstI32(2));
                if (fq.CapIndex > 0)
                {
                    void StoreEscCap()
                    {
                        if (needsBacktrack)
                        {
                            EmitSetReg(fn.ConstI32(fq.CapIndex * 8), skipped);
                            EmitSetReg(fn.ConstI32(fq.CapIndex * 8 + 4), pNext2);
                        }
                        else
                        {
                            fn.BufStoreI32(bufScratch, fn.ConstI32(fq.CapIndex * 8), skipped);
                            fn.BufStoreI32(bufScratch, fn.ConstI32(fq.CapIndex * 8 + 4), pNext2);
                        }
                    }
                    if (needsCapsForExecution) StoreEscCap();
                    else fn.If(fn.Ne(writeCapsVal, fn.ConstI32(0)), StoreEscCap);
                }
                fn.StoreLocal(locPos, pNext2);
                fn.CheckFuel(1);
                fn.Jump(lblLoop);

                fn.MarkLabel(lblDone);
                if (locLoopStart.HasValue)
                    fn.BranchIfTrue(fn.Eq(fn.LoadLocal(locPos), fn.LoadLocal(locLoopStart.Value)), failLabel);
                idx = fq.EndIdx;
                continue;
            }

            // Emit fused deterministic prefix-free literal trie (eliminates backtracking & scratch on keyword alternations!)
            if (fusedLiteralTries is not null && fusedLiteralTries.TryGetValue(idx, out var ft))
            {
                bool hasJoinLbl = ipLabels.TryGetValue(ft.JoinIdx, out var joinLbl);
                var doneLbl = hasJoinLbl ? joinLbl : fn.DefineLabel();
                EmitFusedLiteralTrie(mb, fn, bufText, textLen, locPos, ft, failLabel, doneLbl);
                if (!hasJoinLbl)
                    fn.MarkLabel(doneLbl);
                idx = ft.EndIdx;
                continue;
            }

            // Fuse straight-line fixed-width runs into ONE hoisted CheckBufWindow + unrolled checks!
            int fusedEndIdx = TryEmitFusedFixedRun(
                fn, program, code, opOffsets, jumpTargetIps, idx,
                bufText, bufScratch, textLen, locPos, failLabel, lblReturnFallbackToVm,
                writeCapsVal, needsBacktrack, needsCapsForExecution,
                GetCcTable, EmitSaveOpen, EmitSaveClose);
            if (fusedEndIdx >= idx)
            {
                idx = fusedEndIdx;
                continue;
            }

            int ip = opOffsets[idx];
            var op = (OpCode)code[ip++];

            switch (op)
            {
                case OpCode.Success:
                    fn.Jump(lblMatchSucceeded);
                    break;

                case OpCode.Fail:
                    fn.Jump(failLabel);
                    break;

                case OpCode.Jump:
                {
                    int targetIp = code[ip];
                    if (hasBackwardJump && targetIp <= opOffsets[idx])
                        fn.CheckFuel(1);
                    fn.Jump(ipLabels[ipToIndex[targetIp]]);
                    break;
                }

                case OpCode.JumpBack:
                {
                    int targetIp = code[ip];
                    fn.CheckFuel(1);
                    fn.Jump(ipLabels[ipToIndex[targetIp]]);
                    break;
                }

                case OpCode.Split:
                {
                    int firstIp = code[ip];
                    int secondIp = code[ip + 1];
                    int secondBt = RegisterBtTarget(ipLabels[ipToIndex[secondIp]]);
                    EmitPushBt(fn.ConstI32(secondBt), fn.LoadLocal(locPos), fn.ConstI32(0));
                    fn.Jump(ipLabels[ipToIndex[firstIp]]);
                    break;
                }

                case OpCode.SplitLazy:
                {
                    int bodyIp = code[ip];
                    int exitIp = code[ip + 1];
                    int bodyBt = RegisterBtTarget(ipLabels[ipToIndex[bodyIp]]);
                    EmitPushBt(fn.ConstI32(bodyBt), fn.LoadLocal(locPos), fn.ConstI32(0));
                    fn.Jump(ipLabels[ipToIndex[exitIp]]);
                    break;
                }

                case OpCode.Alt:
                {
                    int firstIp = code[ip];
                    int secondIp = code[ip + 1];
                    int firstBitsIdx = code[ip + 2];
                    int secondBitsIdx = code[ip + 3];
                    var firstLbl = ipLabels[ipToIndex[firstIp]];
                    var secondLbl = ipLabels[ipToIndex[secondIp]];

                    if (firstBitsIdx < 0 && secondBitsIdx < 0)
                    {
                        int secondBt = RegisterBtTarget(secondLbl);
                        EmitPushBt(fn.ConstI32(secondBt), fn.LoadLocal(locPos), fn.ConstI32(0));
                        fn.Jump(firstLbl);
                        break;
                    }

                    var b1 = firstBitsIdx >= 0 ? program.Bits[firstBitsIdx] : StartBits.Any;
                    var b2 = secondBitsIdx >= 0 ? program.Bits[secondBitsIdx] : StartBits.Any;
                    bool asciiDisjoint = firstBitsIdx >= 0 && secondBitsIdx >= 0
                        && (b1.Low & b2.Low) == 0 && (b1.High & b2.High) == 0;

                    var p = fn.LoadLocal(locPos);
                    var lblAtEnd = fn.DefineLabel();
                    var lblNonAscii = fn.DefineLabel();
                    var lblAscii = fn.DefineLabel();

                    fn.BranchIfTrue(fn.GeS(p, textLen), lblAtEnd);
                    var ch = fn.BufLoadU16(bufText, fn.Shl(p, fn.ConstI32(1)));
                    fn.BranchIfTrue(fn.GeS(ch, fn.ConstI32(128)), lblNonAscii);

                    fn.MarkLabel(lblAscii);
                    var m1 = EmitAsciiStartBitsExpr(fn, b1, firstBitsIdx, ch, GetStartBitsTable);
                    var m2 = EmitAsciiStartBitsExpr(fn, b2, secondBitsIdx, ch, GetStartBitsTable);
                    if (asciiDisjoint)
                    {
                        fn.BranchIfTrue(m1, firstLbl);
                        fn.BranchIfTrue(m2, secondLbl);
                        fn.Jump(failLabel);
                    }
                    else
                    {
                        var lblTrySecondOnly = fn.DefineLabel();
                        fn.BranchIfFalse(m1, lblTrySecondOnly);
                        if (b2.IsAny)
                        {
                            int secondBt = RegisterBtTarget(secondLbl);
                            EmitPushBt(fn.ConstI32(secondBt), p, fn.ConstI32(0));
                        }
                        else
                        {
                            fn.If(m2, () =>
                            {
                                int secondBt = RegisterBtTarget(secondLbl);
                                EmitPushBt(fn.ConstI32(secondBt), p, fn.ConstI32(0));
                            });
                        }
                        fn.Jump(firstLbl);

                        fn.MarkLabel(lblTrySecondOnly);
                        fn.BranchIfTrue(m2, secondLbl);
                        fn.Jump(failLabel);
                    }

                    fn.MarkLabel(lblNonAscii);
                    if (b1.NonAscii && b2.NonAscii)
                    {
                        if (needsBacktrack)
                        {
                            int secondBt = RegisterBtTarget(secondLbl);
                            EmitPushBt(fn.ConstI32(secondBt), p, fn.ConstI32(0));
                            fn.Jump(firstLbl);
                        }
                        else
                        {
                            fn.Jump(lblReturnFallbackToVm);
                        }
                    }
                    else if (b1.NonAscii)
                    {
                        fn.Jump(firstLbl);
                    }
                    else if (b2.NonAscii)
                    {
                        fn.Jump(secondLbl);
                    }
                    else
                    {
                        fn.Jump(failLabel);
                    }

                    fn.MarkLabel(lblAtEnd);
                    if (b1.End && b2.End)
                    {
                        int secondBt = RegisterBtTarget(secondLbl);
                        EmitPushBt(fn.ConstI32(secondBt), p, fn.ConstI32(0));
                        fn.Jump(firstLbl);
                    }
                    else if (b1.End)
                    {
                        fn.Jump(firstLbl);
                    }
                    else if (b2.End)
                    {
                        fn.Jump(secondLbl);
                    }
                    else
                    {
                        fn.Jump(failLabel);
                    }
                    break;
                }

                case OpCode.AltSwitch:
                {
                    int swIdx = code[ip];
                    int[] tbl = program.AltSwitches[swIdx];
                    var targetToCase = new Dictionary<int, int>();
                    var caseLabels = new List<IrLabel>();
                    Span<byte> mapBytes = stackalloc byte[BytecodeCompiler.AltSwitchKeys];
                    for (int k = 0; k < BytecodeCompiler.AltSwitchKeys; k++)
                    {
                        int t = tbl[k];
                        if (t < 0)
                        {
                            mapBytes[k] = 255;
                        }
                        else
                        {
                            if (!targetToCase.TryGetValue(t, out int cid))
                            {
                                cid = caseLabels.Count;
                                targetToCase[t] = cid;
                                caseLabels.Add(ipLabels[ipToIndex[t]]);
                            }
                            mapBytes[k] = (byte)cid;
                        }
                    }
                    var swDataId = mb.AddConstData(mapBytes);
                    var p = fn.LoadLocal(locPos);
                    var lblAtEnd = fn.DefineLabel();
                    var lblDoSwitch = fn.DefineLabel();
                    sharedTmpA ??= fn.DeclareLocalI32();

                    fn.BranchIfTrue(fn.GeS(p, textLen), lblAtEnd);
                    var ch = fn.BufLoadU16(bufText, fn.Shl(p, fn.ConstI32(1)));
                    var key = fn.Select(fn.LtS(ch, fn.ConstI32(128)), ch, fn.ConstI32(BytecodeCompiler.AltSwitchNonAscii));
                    fn.StoreLocal(sharedTmpA.Value, key);
                    fn.Jump(lblDoSwitch);

                    fn.MarkLabel(lblAtEnd);
                    fn.StoreLocal(sharedTmpA.Value, fn.ConstI32(BytecodeCompiler.AltSwitchEnd));

                    fn.MarkLabel(lblDoSwitch);
                    var caseId = fn.DataLoadU8(swDataId, fn.LoadLocal(sharedTmpA.Value));
                    fn.Switch(caseId, failLabel, caseLabels.ToArray());
                    break;
                }

                case OpCode.MatchChar:
                {
                    int ch = code[ip];
                    var p = fn.LoadLocal(locPos);
                    fn.BranchIfTrue(fn.GeS(p, textLen), failLabel);
                    var c = fn.BufLoadU16(bufText, fn.Shl(p, fn.ConstI32(1)));
                    fn.BranchIfTrue(fn.Ne(c, fn.ConstI32(ch)), failLabel);
                    fn.StoreLocal(locPos, fn.Add(p, fn.ConstI32(1)));
                    break;
                }

                case OpCode.MatchCharIC2:
                {
                    int c0 = code[ip];
                    int c1 = code[ip + 1];
                    var p = fn.LoadLocal(locPos);
                    fn.BranchIfTrue(fn.GeS(p, textLen), failLabel);
                    var c = fn.BufLoadU16(bufText, fn.Shl(p, fn.ConstI32(1)));
                    EmitMatchCharIC2Check(fn, c, c0, c1, failLabel);
                    fn.StoreLocal(locPos, fn.Add(p, fn.ConstI32(1)));
                    break;
                }

                case OpCode.MatchLiteral:
                {
                    int litIdx = code[ip];
                    string lit = program.Literals[litIdx];
                    var p = fn.LoadLocal(locPos);
                    if (lit.Length == 1)
                    {
                        fn.BranchIfTrue(fn.GeS(p, textLen), failLabel);
                        var c = fn.BufLoadU16(bufText, fn.Shl(p, fn.ConstI32(1)));
                        fn.BranchIfTrue(fn.Ne(c, fn.ConstI32(lit[0])), failLabel);
                    }
                    else if (lit.Length is > 1 and <= 8)
                    {
                        fn.BranchIfTrue(fn.GtS(fn.Add(p, fn.ConstI32(lit.Length)), textLen), failLabel);
                        var win = fn.CheckBufWindow(bufText, fn.Shl(p, fn.ConstI32(1)), lit.Length * 2);
                        EmitWindowLiteralCheck(fn, win, 0, lit, failLabel);
                    }
                    else if (lit.Length > 8)
                    {
                        var ok = fn.MatchBytes(bufText, fn.Shl(p, fn.ConstI32(1)), GetLiteralData(litIdx), fn.ConstI32(0), fn.ConstI32(lit.Length * 2));
                        fn.BranchIfFalse(ok, failLabel);
                    }
                    fn.StoreLocal(locPos, fn.Add(p, fn.ConstI32(lit.Length)));
                    break;
                }

                case OpCode.MatchLiteralAsciiIC:
                {
                    var ic = program.AsciiIcLiterals[code[ip]];
                    var p = fn.LoadLocal(locPos);
                    if (ic.Length > 0)
                    {
                        fn.BranchIfTrue(fn.GtS(fn.Add(p, fn.ConstI32(ic.Length)), textLen), failLabel);
                        var win = fn.CheckBufWindow(bufText, fn.Shl(p, fn.ConstI32(1)), ic.Length * 2);
                        EmitWindowAsciiIcCheck(fn, win, 0, ic, failLabel);
                        fn.StoreLocal(locPos, fn.Add(p, fn.ConstI32(ic.Length)));
                    }
                    break;
                }

                case OpCode.MatchLiteralUnicodeIC:
                {
                    string lit = program.Literals[code[ip]];
                    var ic = new SimdScanners.AsciiIgnoreCaseLiteral(lit);
                    var p = fn.LoadLocal(locPos);
                    if (ic.Length > 0)
                    {
                        fn.BranchIfTrue(fn.GtS(fn.Add(p, fn.ConstI32(ic.Length)), textLen), failLabel);
                        var win = fn.CheckBufWindow(bufText, fn.Shl(p, fn.ConstI32(1)), ic.Length * 2);
                        EmitWindowAsciiIcWithNonAsciiFallbackCheck(fn, win, 0, ic, failLabel, lblReturnFallbackToVm);
                        fn.StoreLocal(locPos, fn.Add(p, fn.ConstI32(ic.Length)));
                    }
                    break;
                }

                case OpCode.MatchCharClassBmp:
                case OpCode.MatchCharClass:
                {
                    int ccIdx = code[ip];
                    var cc = program.CharClasses[ccIdx];
                    var p = fn.LoadLocal(locPos);
                    fn.BranchIfTrue(fn.GeS(p, textLen), failLabel);
                    var c = fn.BufLoadU16(bufText, fn.Shl(p, fn.ConstI32(1)));
                    EmitCharClassBranchIfNoMatch(fn, cc, ccIdx, c, failLabel, lblReturnFallbackToVm, GetCcTable);
                    fn.StoreLocal(locPos, fn.Add(p, fn.ConstI32(1)));
                    break;
                }

                case OpCode.MatchAnyNL:
                {
                    var p = fn.LoadLocal(locPos);
                    fn.BranchIfTrue(fn.GeS(p, textLen), failLabel);
                    var c = fn.BufLoadU16(bufText, fn.Shl(p, fn.ConstI32(1)));
                    fn.BranchIfTrue(fn.Eq(c, fn.ConstI32('\n')), failLabel);
                    fn.BranchIfTrue(fn.LtU(fn.Sub(c, fn.ConstI32(0xD800)), fn.ConstI32(0x400)), lblReturnFallbackToVm);
                    fn.StoreLocal(locPos, fn.Add(p, fn.ConstI32(1)));
                    break;
                }

                case OpCode.MatchAny:
                {
                    var p = fn.LoadLocal(locPos);
                    fn.BranchIfTrue(fn.GeS(p, textLen), failLabel);
                    var c = fn.BufLoadU16(bufText, fn.Shl(p, fn.ConstI32(1)));
                    fn.BranchIfTrue(fn.LtU(fn.Sub(c, fn.ConstI32(0xD800)), fn.ConstI32(0x400)), lblReturnFallbackToVm);
                    fn.StoreLocal(locPos, fn.Add(p, fn.ConstI32(1)));
                    break;
                }

                case OpCode.AtomicLoopBmp:
                {
                    int ccIdx = code[ip];
                    int min = code[ip + 1];
                    int max = code[ip + 2];
                    EmitSkipCharClassRun(fn, program.CharClasses[ccIdx], ccIdx, bufText, textLen, locPos, min, max,
                        failLabel, lblReturnFallbackToVm, GetCcBitmap, GetCcTable);
                    break;
                }

                case OpCode.GreedyLoopBmp:
                {
                    int ccIdx = code[ip];
                    int min = code[ip + 1];
                    int max = code[ip + 2];
                    int followIdx = code[ip + 3];
                    var cc = program.CharClasses[ccIdx];

                    var locStart = fn.DeclareLocalI32();
                    fn.StoreLocal(locStart, fn.LoadLocal(locPos));

                    EmitSkipCharClassRun(fn, cc, ccIdx, bufText, textLen, locPos, min, max,
                        lblBacktrackDispatch, lblReturnFallbackToVm, GetCcBitmap, GetCcTable);

                    var minEnd = fn.Add(fn.LoadLocal(locStart), fn.ConstI32(min));
                    var lblAfter = fn.DefineLabel();
                    var lblResume = fn.DefineLabel();
                    int resumeBtIdx = RegisterBtTarget(lblResume);

                    if (followIdx >= 0)
                    {
                        var curP = fn.LoadLocal(locPos);
                        fn.If(fn.GtS(curP, minEnd), () =>
                        {
                            EmitGiveBackToFollow(fn, program.Bits[followIdx], followIdx, bufText, textLen, locPos, minEnd, lblBacktrackDispatch, GetStartBitsTable);
                            var afterGb = fn.LoadLocal(locPos);
                            fn.If(fn.GtS(afterGb, minEnd), () =>
                                EmitPushBt(fn.ConstI32(resumeBtIdx), fn.Sub(afterGb, fn.ConstI32(1)), minEnd));
                        });
                    }
                    else
                    {
                        var curP = fn.LoadLocal(locPos);
                        fn.If(fn.GtS(curP, minEnd), () =>
                            EmitPushBt(fn.ConstI32(resumeBtIdx), fn.Sub(curP, fn.ConstI32(1)), minEnd));
                    }
                    fn.Jump(lblAfter);

                    fn.MarkLabel(lblResume);
                    var floorP = fn.LoadLocal(locBtAux);
                    if (followIdx >= 0)
                    {
                        EmitGiveBackToFollow(fn, program.Bits[followIdx], followIdx, bufText, textLen, locPos, floorP, lblBacktrackDispatch, GetStartBitsTable);
                    }
                    var tryP = fn.LoadLocal(locPos);
                    fn.If(fn.GtS(tryP, floorP), () =>
                        EmitPushBt(fn.ConstI32(resumeBtIdx), fn.Sub(tryP, fn.ConstI32(1)), floorP));
                    fn.MarkLabel(lblAfter);
                    break;
                }

                case OpCode.LazyLoopBmp:
                {
                    int ccIdx = code[ip];
                    int min = code[ip + 1];
                    int max = code[ip + 2];
                    var cc = program.CharClasses[ccIdx];

                    if (min > 0)
                    {
                        EmitSkipCharClassRun(fn, cc, ccIdx, bufText, textLen, locPos, min, min,
                            lblBacktrackDispatch, lblReturnFallbackToVm, GetCcBitmap, GetCcTable);
                    }

                    if (min < max)
                    {
                        var lblAfter = fn.DefineLabel();
                        var lblResume = fn.DefineLabel();
                        int resumeBtIdx = RegisterBtTarget(lblResume);

                        var p0 = fn.LoadLocal(locPos);
                        fn.If(fn.LtS(p0, textLen), () =>
                            EmitPushBt(fn.ConstI32(resumeBtIdx), p0, fn.ConstI32(min)));
                        fn.Jump(lblAfter);

                        fn.MarkLabel(lblResume);
                        var p = fn.LoadLocal(locPos);
                        fn.BranchIfTrue(fn.GeS(p, textLen), lblBacktrackDispatch);
                        var c = fn.BufLoadU16(bufText, fn.Shl(p, fn.ConstI32(1)));
                        EmitCharClassBranchIfNoMatch(fn, cc, ccIdx, c, lblBacktrackDispatch, lblReturnFallbackToVm, GetCcTable);
                        var nextP = fn.Add(p, fn.ConstI32(1));
                        var nextCnt = fn.Add(fn.LoadLocal(locBtAux), fn.ConstI32(1));
                        fn.StoreLocal(locPos, nextP);
                        if (max == int.MaxValue)
                        {
                            fn.If(fn.LtS(nextP, textLen), () =>
                                EmitPushBt(fn.ConstI32(resumeBtIdx), nextP, nextCnt));
                        }
                        else
                        {
                            fn.If(fn.LtS(nextCnt, fn.ConstI32(max)), () =>
                                fn.If(fn.LtS(nextP, textLen), () =>
                                    EmitPushBt(fn.ConstI32(resumeBtIdx), nextP, nextCnt)));
                        }
                        fn.MarkLabel(lblAfter);
                    }
                    break;
                }

                case OpCode.GreedyLoopUntilChar:
                {
                    int ccIdx = code[ip];
                    int min = code[ip + 1];
                    int max = code[ip + 2];
                    int stopCh = code[ip + 3];
                    var cc = program.CharClasses[ccIdx];

                    var locStart = fn.DeclareLocalI32();
                    fn.StoreLocal(locStart, fn.LoadLocal(locPos));

                    EmitSkipCharClassRun(fn, cc, ccIdx, bufText, textLen, locPos, min, max,
                        lblBacktrackDispatch, lblReturnFallbackToVm, GetCcBitmap, GetCcTable);

                    var maxEnd = fn.LoadLocal(locPos);
                    var minPos = fn.Add(fn.LoadLocal(locStart), fn.ConstI32(min));
                    var lblAfter = fn.DefineLabel();
                    var lblScanBack = fn.DefineLabel();
                    var lblHit = fn.DefineLabel();
                    var lblResume = fn.DefineLabel();
                    int resumeBtIdx = RegisterBtTarget(lblResume);

                    // Only scan backward for stopCh if pos > minPos (matches BytecodeInterpreter!)
                    fn.BranchIfTrue(fn.LeS(maxEnd, minPos), lblAfter);

                    var locScan = fn.DeclareLocalI32();
                    var locMin = fn.DeclareLocalI32();
                    fn.StoreLocal(locMin, minPos);
                    fn.StoreLocal(locScan, fn.Select(fn.LtS(maxEnd, textLen), maxEnd, fn.Sub(textLen, fn.ConstI32(1))));

                    fn.MarkLabel(lblScanBack);
                    var curS = fn.LoadLocal(locScan);
                    var curMin = fn.LoadLocal(locMin);
                    fn.BranchIfTrue(fn.LtS(curS, curMin), lblBacktrackDispatch);
                    var sc = fn.BufLoadU16(bufText, fn.Shl(curS, fn.ConstI32(1)));
                    fn.BranchIfTrue(fn.Eq(sc, fn.ConstI32(stopCh)), lblHit);
                    fn.StoreLocal(locScan, fn.Sub(curS, fn.ConstI32(1)));
                    fn.Jump(lblScanBack);

                    fn.MarkLabel(lblHit);
                    fn.StoreLocal(locPos, curS);
                    fn.If(fn.GtS(curS, curMin), () =>
                        EmitPushBt(fn.ConstI32(resumeBtIdx), fn.Sub(curS, fn.ConstI32(1)), curMin));
                    fn.Jump(lblAfter);

                    fn.MarkLabel(lblResume);
                    fn.StoreLocal(locScan, fn.LoadLocal(locPos));
                    fn.StoreLocal(locMin, fn.LoadLocal(locBtAux));
                    fn.Jump(lblScanBack);

                    fn.MarkLabel(lblAfter);
                    break;
                }

                case OpCode.LazyLoopUntilChar:
                {
                    int ccIdx = code[ip];
                    int min = code[ip + 1];
                    int max = code[ip + 2];
                    int stopCh = code[ip + 3];
                    var cc = program.CharClasses[ccIdx];

                    if (min > 0)
                    {
                        EmitSkipCharClassRun(fn, cc, ccIdx, bufText, textLen, locPos, min, min,
                            lblBacktrackDispatch, lblReturnFallbackToVm, GetCcBitmap, GetCcTable);
                    }

                    var locMaxPos = fn.DeclareLocalI32();
                    var p0 = fn.LoadLocal(locPos);
                    if (max == int.MaxValue)
                    {
                        fn.StoreLocal(locMaxPos, textLen);
                    }
                    else
                    {
                        var capP = fn.Add(p0, fn.ConstI32(max - min));
                        fn.StoreLocal(locMaxPos, fn.Select(fn.LtS(capP, textLen), capP, textLen));
                    }

                    var lblAfter = fn.DefineLabel();
                    var lblNotAtStop = fn.DefineLabel();
                    var lblRecompute = fn.DefineLabel();
                    var lblResume = fn.DefineLabel();
                    int recomputeBtIdx = RegisterBtTarget(lblRecompute);
                    int resumeBtIdx = RegisterBtTarget(lblResume);

                    // Fast path: already at stopCh!
                    fn.BranchIfTrue(fn.GeS(p0, textLen), lblNotAtStop);
                    var c0 = fn.BufLoadU16(bufText, fn.Shl(p0, fn.ConstI32(1)));
                    fn.BranchIfTrue(fn.Ne(c0, fn.ConstI32(stopCh)), lblNotAtStop);
                    if (cc.MatchesBmp((char)stopCh))
                    {
                        var mp = fn.LoadLocal(locMaxPos);
                        fn.If(fn.LtS(p0, mp), () =>
                            EmitPushBt(fn.ConstI32(recomputeBtIdx), fn.Add(p0, fn.ConstI32(1)), mp));
                    }
                    fn.Jump(lblAfter);

                    // Slow path / recompute path: compute cc run up to maxPos, then FindCharU16(stopCh)
                    fn.MarkLabel(lblNotAtStop);
                    var locScanFrom = fn.DeclareLocalI32();
                    fn.StoreLocal(locScanFrom, p0);
                    var lblDoRun = fn.DefineLabel();
                    fn.Jump(lblDoRun);

                    fn.MarkLabel(lblRecompute);
                    fn.StoreLocal(locScanFrom, fn.LoadLocal(locPos));
                    fn.StoreLocal(locMaxPos, fn.LoadLocal(locBtAux));

                    fn.MarkLabel(lblDoRun);
                    var sf = fn.LoadLocal(locScanFrom);
                    var mp2 = fn.LoadLocal(locMaxPos);
                    fn.StoreLocal(locPos, sf);
                    EmitSkipCharClassRunBounded(fn, cc, ccIdx, bufText, mp2, locPos,
                        lblReturnFallbackToVm, GetCcBitmap, GetCcTable);
                    var locRunEnd = fn.DeclareLocalI32();
                    fn.StoreLocal(locRunEnd, fn.LoadLocal(locPos));

                    var lblFindStop = fn.DefineLabel();
                    fn.MarkLabel(lblFindStop);
                    var hit = fn.FindCharU16(bufText, fn.LoadLocal(locScanFrom), fn.ConstI32(stopCh));
                    var curRunEnd = fn.LoadLocal(locRunEnd);
                    fn.BranchIfTrue(fn.LtS(hit, fn.ConstI32(0)), lblBacktrackDispatch);
                    fn.BranchIfTrue(fn.GtS(hit, curRunEnd), lblBacktrackDispatch);
                    fn.StoreLocal(locPos, hit);
                    fn.If(fn.LtS(hit, curRunEnd), () =>
                        EmitPushBt(fn.ConstI32(resumeBtIdx), fn.Add(hit, fn.ConstI32(1)), curRunEnd));
                    fn.Jump(lblAfter);

                    fn.MarkLabel(lblResume);
                    fn.StoreLocal(locScanFrom, fn.LoadLocal(locPos));
                    fn.StoreLocal(locRunEnd, fn.LoadLocal(locBtAux));
                    fn.Jump(lblFindStop);

                    fn.MarkLabel(lblAfter);
                    break;
                }

                case OpCode.AtomicLoopGeneral:
                {
                    int kind = code[ip];
                    int arg = code[ip + 1];
                    int min = code[ip + 2];
                    int max = code[ip + 3];
                    EmitSkipGeneralRun(fn, program, kind, arg, min, max, bufText, textLen, locPos,
                        failLabel, lblReturnFallbackToVm, GetCcBitmap, GetCcTable);
                    break;
                }

                case OpCode.GreedyLoopGeneral:
                {
                    int kind = code[ip];
                    int arg = code[ip + 1];
                    int min = code[ip + 2];
                    int max = code[ip + 3];
                    int followIdx = code[ip + 4];

                    var locStart = fn.DeclareLocalI32();
                    fn.StoreLocal(locStart, fn.LoadLocal(locPos));

                    EmitSkipGeneralRun(fn, program, kind, arg, min, max, bufText, textLen, locPos,
                        lblBacktrackDispatch, lblReturnFallbackToVm, GetCcBitmap, GetCcTable);

                    var minEnd = fn.Add(fn.LoadLocal(locStart), fn.ConstI32(min));
                    var lblAfter = fn.DefineLabel();
                    var lblResume = fn.DefineLabel();
                    int resumeBtIdx = RegisterBtTarget(lblResume);

                    if (followIdx >= 0)
                    {
                        var curP = fn.LoadLocal(locPos);
                        fn.If(fn.GtS(curP, minEnd), () =>
                        {
                            EmitGiveBackToFollow(fn, program.Bits[followIdx], followIdx, bufText, textLen, locPos, minEnd, lblBacktrackDispatch, GetStartBitsTable);
                            var afterGb = fn.LoadLocal(locPos);
                            fn.If(fn.GtS(afterGb, minEnd), () =>
                                EmitPushBt(fn.ConstI32(resumeBtIdx), fn.Sub(afterGb, fn.ConstI32(1)), minEnd));
                        });
                    }
                    else
                    {
                        var curP = fn.LoadLocal(locPos);
                        fn.If(fn.GtS(curP, minEnd), () =>
                            EmitPushBt(fn.ConstI32(resumeBtIdx), fn.Sub(curP, fn.ConstI32(1)), minEnd));
                    }
                    fn.Jump(lblAfter);

                    fn.MarkLabel(lblResume);
                    var floorP = fn.LoadLocal(locBtAux);
                    if (followIdx >= 0)
                    {
                        EmitGiveBackToFollow(fn, program.Bits[followIdx], followIdx, bufText, textLen, locPos, floorP, lblBacktrackDispatch, GetStartBitsTable);
                    }
                    var tryP = fn.LoadLocal(locPos);
                    fn.If(fn.GtS(tryP, floorP), () =>
                        EmitPushBt(fn.ConstI32(resumeBtIdx), fn.Sub(tryP, fn.ConstI32(1)), floorP));
                    fn.MarkLabel(lblAfter);
                    break;
                }

                case OpCode.LazyLoopGeneral:
                {
                    int kind = code[ip];
                    int arg = code[ip + 1];
                    int min = code[ip + 2];
                    int max = code[ip + 3];

                    if (min > 0)
                    {
                        EmitSkipGeneralRun(fn, program, kind, arg, min, min, bufText, textLen, locPos,
                            lblBacktrackDispatch, lblReturnFallbackToVm, GetCcBitmap, GetCcTable);
                    }

                    if (min < max)
                    {
                        var lblAfter = fn.DefineLabel();
                        var lblResume = fn.DefineLabel();
                        int resumeBtIdx = RegisterBtTarget(lblResume);

                        var p0 = fn.LoadLocal(locPos);
                        fn.If(fn.LtS(p0, textLen), () =>
                            EmitPushBt(fn.ConstI32(resumeBtIdx), p0, fn.ConstI32(min)));
                        fn.Jump(lblAfter);

                        fn.MarkLabel(lblResume);
                        var p = fn.LoadLocal(locPos);
                        fn.BranchIfTrue(fn.GeS(p, textLen), lblBacktrackDispatch);
                        var c = fn.BufLoadU16(bufText, fn.Shl(p, fn.ConstI32(1)));
                        EmitMatchGeneralItem(fn, program, kind, arg, c, lblBacktrackDispatch, lblReturnFallbackToVm, GetCcTable);
                        var nextP = fn.Add(p, fn.ConstI32(1));
                        var nextCnt = fn.Add(fn.LoadLocal(locBtAux), fn.ConstI32(1));
                        fn.StoreLocal(locPos, nextP);
                        if (max == int.MaxValue)
                        {
                            fn.If(fn.LtS(nextP, textLen), () =>
                                EmitPushBt(fn.ConstI32(resumeBtIdx), nextP, nextCnt));
                        }
                        else
                        {
                            fn.If(fn.LtS(nextCnt, fn.ConstI32(max)), () =>
                                fn.If(fn.LtS(nextP, textLen), () =>
                                    EmitPushBt(fn.ConstI32(resumeBtIdx), nextP, nextCnt)));
                        }
                        fn.MarkLabel(lblAfter);
                    }
                    break;
                }

                case OpCode.DisjointAltLoop:
                {
                    int cc0Idx = code[ip];
                    int b1FirstIdx = code[ip + 1];
                    int b1SecondIdx = code[ip + 2];
                    int min = code[ip + 3];
                    int capIndex = code[ip + 4];
                    var cc0 = program.CharClasses[cc0Idx];
                    var b1First = program.CharClasses[b1FirstIdx];
                    var b1Second = program.CharClasses[b1SecondIdx];

                    var cc0BmpId = GetCcBitmap(cc0, cc0Idx);

                    LocalI32? locLoopStart = min > 0 ? fn.DeclareLocalI32() : null;
                    if (locLoopStart.HasValue) fn.StoreLocal(locLoopStart.Value, fn.LoadLocal(locPos));

                    var lblAltLoop = fn.DefineLabel();
                    var lblAltDone = fn.DefineLabel();
                    var lblTryEscape = fn.DefineLabel();

                    fn.MarkLabel(lblAltLoop);
                    var p = fn.LoadLocal(locPos);
                    var skipped = fn.SkipCharBitmapU16(bufText, p, cc0BmpId);
                    if (capIndex > 0)
                    {
                        void StoreRunCap()
                        {
                            fn.If(fn.GtS(skipped, p), () =>
                            {
                                EmitSetReg(fn.ConstI32(capIndex * 8), fn.Sub(skipped, fn.ConstI32(1)));
                                EmitSetReg(fn.ConstI32(capIndex * 8 + 4), skipped);
                            });
                        }
                        if (needsCapsForExecution) StoreRunCap();
                        else fn.If(fn.Ne(writeCapsVal, fn.ConstI32(0)), StoreRunCap);
                    }
                    fn.StoreLocal(locPos, skipped);
                    fn.BranchIfTrue(fn.GeS(skipped, textLen), lblAltDone);

                    if (!cc0.IsAsciiOnly)
                    {
                        var stopC = fn.BufLoadU16(bufText, fn.Shl(skipped, fn.ConstI32(1)));
                        fn.BranchIfTrue(fn.LtS(stopC, fn.ConstI32(128)), lblTryEscape);
                        EmitCharClassBranchIfNoMatch(fn, cc0, cc0Idx, stopC, lblTryEscape, lblReturnFallbackToVm, GetCcTable);
                        var nextS = fn.Add(skipped, fn.ConstI32(1));
                        if (capIndex > 0)
                        {
                            void StoreNonAsciiCap()
                            {
                                EmitSetReg(fn.ConstI32(capIndex * 8), skipped);
                                EmitSetReg(fn.ConstI32(capIndex * 8 + 4), nextS);
                            }
                            if (needsCapsForExecution) StoreNonAsciiCap();
                            else fn.If(fn.Ne(writeCapsVal, fn.ConstI32(0)), StoreNonAsciiCap);
                        }
                        fn.StoreLocal(locPos, nextS);
                        fn.Jump(lblAltLoop);
                    }

                    fn.MarkLabel(lblTryEscape);
                    var p2 = fn.LoadLocal(locPos);
                    fn.BranchIfTrue(fn.GeS(fn.Add(p2, fn.ConstI32(1)), textLen), lblAltDone);
                    var escWin = fn.CheckBufWindow(bufText, fn.Shl(p2, fn.ConstI32(1)), 4);
                    var c1 = fn.WindowLoadU16(escWin, 0);
                    EmitCharClassBranchIfNoMatch(fn, b1First, b1FirstIdx, c1, lblAltDone, lblReturnFallbackToVm, GetCcTable);
                    var c2 = fn.WindowLoadU16(escWin, 2);
                    EmitCharClassBranchIfNoMatch(fn, b1Second, b1SecondIdx, c2, lblAltDone, lblReturnFallbackToVm, GetCcTable);
                    var p2Next = fn.Add(p2, fn.ConstI32(2));
                    if (capIndex > 0)
                    {
                        void StoreEscCap()
                        {
                            EmitSetReg(fn.ConstI32(capIndex * 8), p2);
                            EmitSetReg(fn.ConstI32(capIndex * 8 + 4), p2Next);
                        }
                        if (needsCapsForExecution) StoreEscCap();
                        else fn.If(fn.Ne(writeCapsVal, fn.ConstI32(0)), StoreEscCap);
                    }
                    fn.StoreLocal(locPos, p2Next);
                    fn.Jump(lblAltLoop);

                    fn.MarkLabel(lblAltDone);
                    if (locLoopStart.HasValue)
                        fn.BranchIfTrue(fn.Eq(fn.LoadLocal(locPos), fn.LoadLocal(locLoopStart.Value)), failLabel);
                    break;
                }

                case OpCode.Assert:
                {
                    var ak = (OnigAssertionKind)code[ip];
                    var p = fn.LoadLocal(locPos);
                    switch (ak)
                    {
                        case OnigAssertionKind.BufferStart:
                            fn.BranchIfTrue(fn.Ne(p, fn.ConstI32(0)), failLabel);
                            break;

                        case OnigAssertionKind.BufferEnd:
                            fn.BranchIfTrue(fn.Ne(p, textLen), failLabel);
                            break;

                        case OnigAssertionKind.SearchStart:
                            fn.BranchIfTrue(fn.Ne(p, CurrentStartAt()), failLabel);
                            break;

                        case OnigAssertionKind.LineStart:
                            // Oniguruma: pos == 0 || (pos < textLen && text[pos - 1] == '\n')
                            fn.If(fn.Ne(p, fn.ConstI32(0)), () =>
                            {
                                fn.BranchIfTrue(fn.GeS(p, textLen), failLabel);
                                var prevC = fn.BufLoadU16(bufText, fn.Shl(fn.Sub(p, fn.ConstI32(1)), fn.ConstI32(1)));
                                fn.BranchIfTrue(fn.Ne(prevC, fn.ConstI32('\n')), failLabel);
                            });
                            break;

                        case OnigAssertionKind.LineEnd:
                            // Oniguruma: pos == textLen || text[pos] == '\n'
                            fn.If(fn.LtS(p, textLen), () =>
                            {
                                var curC = fn.BufLoadU16(bufText, fn.Shl(p, fn.ConstI32(1)));
                                fn.BranchIfTrue(fn.Ne(curC, fn.ConstI32('\n')), failLabel);
                            });
                            break;

                        case OnigAssertionKind.SemiEnd:
                            // Oniguruma \Z: pos == textLen || (pos == textLen - 1 && text[pos] == '\n')
                            fn.If(fn.Ne(p, textLen), () =>
                            {
                                fn.BranchIfTrue(fn.Ne(p, fn.Sub(textLen, fn.ConstI32(1))), failLabel);
                                var curC = fn.BufLoadU16(bufText, fn.Shl(p, fn.ConstI32(1)));
                                fn.BranchIfTrue(fn.Ne(curC, fn.ConstI32('\n')), failLabel);
                            });
                            break;

                        case OnigAssertionKind.WordBoundary:
                        case OnigAssertionKind.NonWordBoundary:
                        case OnigAssertionKind.AsciiWordBoundary:
                        case OnigAssertionKind.AsciiNonWordBoundary:
                        {
                            bool unicodeWord = ak is OnigAssertionKind.WordBoundary or OnigAssertionKind.NonWordBoundary;
                            bool isBoundary = ak is OnigAssertionKind.WordBoundary or OnigAssertionKind.AsciiWordBoundary;
                            sharedPrevW ??= fn.DeclareLocalI32();
                            sharedNextW ??= fn.DeclareLocalI32();
                            var prevW = sharedPrevW.Value;
                            var nextW = sharedNextW.Value;
                            fn.StoreLocal(prevW, fn.ConstI32(0));
                            fn.StoreLocal(nextW, fn.ConstI32(0));

                            fn.If(fn.GtS(p, fn.ConstI32(0)), () =>
                            {
                                var pc = fn.BufLoadU16(bufText, fn.Shl(fn.Sub(p, fn.ConstI32(1)), fn.ConstI32(1)));
                                if (unicodeWord)
                                    fn.BranchIfTrue(fn.GeS(pc, fn.ConstI32(128)), lblReturnFallbackToVm);
                                EmitSetAsciiWordFlag(fn, pc, prevW);
                            });
                            fn.If(fn.LtS(p, textLen), () =>
                            {
                                var nc = fn.BufLoadU16(bufText, fn.Shl(p, fn.ConstI32(1)));
                                if (unicodeWord)
                                    fn.BranchIfTrue(fn.GeS(nc, fn.ConstI32(128)), lblReturnFallbackToVm);
                                EmitSetAsciiWordFlag(fn, nc, nextW);
                            });

                            if (isBoundary)
                                fn.BranchIfTrue(fn.Eq(fn.LoadLocal(prevW), fn.LoadLocal(nextW)), failLabel);
                            else
                                fn.BranchIfTrue(fn.Ne(fn.LoadLocal(prevW), fn.LoadLocal(nextW)), failLabel);
                            break;
                        }
                    }
                    break;
                }

                case OpCode.AssertSet:
                {
                    bool neg = code[ip] != 0;
                    bool behind = code[ip + 1] != 0;
                    int ccIdx = code[ip + 2];
                    int edges = code[ip + 3];
                    var cc = program.CharClasses[ccIdx];
                    var p = fn.LoadLocal(locPos);

                    var lblMatched = fn.DefineLabel();
                    var lblUnmatched = fn.DefineLabel();
                    var lblDone = fn.DefineLabel();

                    if (behind)
                    {
                        var lblHasPrev = fn.DefineLabel();
                        fn.BranchIfTrue(fn.GtS(p, fn.ConstI32(0)), lblHasPrev);
                        fn.Jump((edges & 1) != 0 ? lblMatched : lblUnmatched);

                        fn.MarkLabel(lblHasPrev);
                        var prevC = fn.BufLoadU16(bufText, fn.Shl(fn.Sub(p, fn.ConstI32(1)), fn.ConstI32(1)));
                        // Any surrogate behind needs CodePointBefore decoding in VM!
                        fn.BranchIfTrue(fn.LtU(fn.Sub(prevC, fn.ConstI32(0xD800)), fn.ConstI32(0x800)), lblReturnFallbackToVm);
                        if ((edges & 2) != 0)
                        {
                            fn.If(fn.Eq(prevC, fn.ConstI32('\n')), () =>
                                fn.BranchIfTrue(fn.LtS(p, textLen), lblMatched));
                        }
                        EmitCharClassBranchIfNoMatch(fn, cc, ccIdx, prevC, lblUnmatched, lblReturnFallbackToVm, GetCcTable);
                        fn.Jump(lblMatched);
                    }
                    else
                    {
                        var lblHasCur = fn.DefineLabel();
                        fn.BranchIfTrue(fn.LtS(p, textLen), lblHasCur);
                        fn.Jump((edges & 1) != 0 ? lblMatched : lblUnmatched);

                        fn.MarkLabel(lblHasCur);
                        var curC = fn.BufLoadU16(bufText, fn.Shl(p, fn.ConstI32(1)));
                        fn.BranchIfTrue(fn.LtU(fn.Sub(curC, fn.ConstI32(0xD800)), fn.ConstI32(0x400)), lblReturnFallbackToVm);
                        EmitCharClassBranchIfNoMatch(fn, cc, ccIdx, curC, lblUnmatched, lblReturnFallbackToVm, GetCcTable);
                        fn.Jump(lblMatched);
                    }

                    fn.MarkLabel(lblMatched);
                    if (neg) fn.Jump(failLabel);
                    else fn.Jump(lblDone);

                    fn.MarkLabel(lblUnmatched);
                    if (!neg) fn.Jump(failLabel);

                    fn.MarkLabel(lblDone);
                    break;
                }

                case OpCode.AssertLiteral:
                {
                    bool neg = code[ip] != 0;
                    bool behind = code[ip + 1] != 0;
                    int litIdx = code[ip + 2];
                    string lit = program.Literals[litIdx];
                    var p = fn.LoadLocal(locPos);

                    if (!neg)
                    {
                        if (lit.Length > 0)
                        {
                            if (behind)
                            {
                                fn.BranchIfTrue(fn.LtS(p, fn.ConstI32(lit.Length)), failLabel);
                                var startP = fn.Sub(p, fn.ConstI32(lit.Length));
                                EmitLiteralCheckAt(fn, bufText, startP, lit, litIdx, failLabel, GetLiteralData);
                            }
                            else
                            {
                                fn.BranchIfTrue(fn.GtS(fn.Add(p, fn.ConstI32(lit.Length)), textLen), failLabel);
                                EmitLiteralCheckAt(fn, bufText, p, lit, litIdx, failLabel, GetLiteralData);
                            }
                        }
                    }
                    else
                    {
                        if (lit.Length == 0)
                        {
                            fn.Jump(failLabel);
                        }
                        else if (behind)
                        {
                            fn.If(fn.GeS(p, fn.ConstI32(lit.Length)), () =>
                            {
                                var startP = fn.Sub(p, fn.ConstI32(lit.Length));
                                var lblNotEq = fn.DefineLabel();
                                EmitLiteralCheckAt(fn, bufText, startP, lit, litIdx, lblNotEq, GetLiteralData);
                                fn.Jump(failLabel);
                                fn.MarkLabel(lblNotEq);
                            });
                        }
                        else
                        {
                            fn.If(fn.LeS(fn.Add(p, fn.ConstI32(lit.Length)), textLen), () =>
                            {
                                var lblNotEq = fn.DefineLabel();
                                EmitLiteralCheckAt(fn, bufText, p, lit, litIdx, lblNotEq, GetLiteralData);
                                fn.Jump(failLabel);
                                fn.MarkLabel(lblNotEq);
                            });
                        }
                    }
                    break;
                }

                case OpCode.AssertLiteralTable:
                {
                    bool neg = code[ip] != 0;
                    bool behind = code[ip + 1] != 0;
                    var tbl = program.LiteralTables[code[ip + 2]];
                    var p = fn.LoadLocal(locPos);

                    var lblAnyHit = fn.DefineLabel();
                    var lblDone = fn.DefineLabel();

                    for (int ei = 0; ei < tbl.AllEntries.Length; ei++)
                    {
                        var (lit, anchors) = tbl.AllEntries[ei];
                        var lblNext = fn.DefineLabel();

                        if (lit.Length == 0)
                        {
                            EmitCheckLiteralTableAnchors(fn, bufText, textLen, p, p, anchors, lblNext);
                            fn.Jump(lblAnyHit);
                            fn.MarkLabel(lblNext);
                            continue;
                        }

                        if (behind)
                        {
                            fn.BranchIfTrue(fn.LtS(p, fn.ConstI32(lit.Length)), lblNext);
                            var startP = fn.Sub(p, fn.ConstI32(lit.Length));
                            EmitInlineLiteralCheck(fn, mb, bufText, startP, lit, lblNext);
                            EmitCheckLiteralTableAnchors(fn, bufText, textLen, startP, p, anchors, lblNext);
                            fn.Jump(lblAnyHit);
                        }
                        else
                        {
                            fn.BranchIfTrue(fn.GtS(fn.Add(p, fn.ConstI32(lit.Length)), textLen), lblNext);
                            EmitInlineLiteralCheck(fn, mb, bufText, p, lit, lblNext);
                            EmitCheckLiteralTableAnchors(fn, bufText, textLen, p, fn.Add(p, fn.ConstI32(lit.Length)), anchors, lblNext);
                            fn.Jump(lblAnyHit);
                        }
                        fn.MarkLabel(lblNext);
                    }

                    // None of the entries matched
                    if (!neg) fn.Jump(failLabel);
                    else fn.Jump(lblDone);

                    fn.MarkLabel(lblAnyHit);
                    if (neg) fn.Jump(failLabel);

                    fn.MarkLabel(lblDone);
                    break;
                }

                case OpCode.SaveOpen:
                    EmitSaveOpen(code[ip], fn.LoadLocal(locPos));
                    break;

                case OpCode.SaveClose:
                    EmitSaveClose(code[ip], fn.LoadLocal(locPos));
                    break;

                case OpCode.Keep:
                    if (needsBacktrack)
                        EmitSetReg(fn.LoadLocal(locKeepOff), fn.LoadLocal(locPos));
                    else
                        fn.StoreLocal(locKeepPos, fn.LoadLocal(locPos));
                    break;

                case OpCode.LoopInit:
                {
                    int r = code[ip];
                    EmitSetReg(fn.Add(fn.LoadLocal(locLoopBase), fn.ConstI32(r * 8)), fn.ConstI32(0));
                    break;
                }

                case OpCode.LoopHead:
                {
                    int r = code[ip];
                    int min = code[ip + 1];
                    int max = code[ip + 2];
                    int lazy = code[ip + 3];
                    int exitIp = code[ip + 4];
                    int bitsIdx = code[ip + 5];
                    var exitLbl = ipLabels[ipToIndex[exitIp]];
                    var enterLbl = fn.DefineLabel();

                    var cnt = fn.BufLoadI32(bufScratch, fn.Add(fn.LoadLocal(locLoopBase), fn.ConstI32(r * 8)));

                    if (bitsIdx >= 0)
                    {
                        sharedTmpA ??= fn.DeclareLocalI32();
                        EmitCheckStartBits(fn, program.Bits[bitsIdx], bitsIdx, bufText, textLen, fn.LoadLocal(locPos), sharedTmpA.Value, GetStartBitsTable);
                        var lblBodyOk = fn.DefineLabel();
                        fn.BranchIfTrue(fn.Ne(fn.LoadLocal(sharedTmpA.Value), fn.ConstI32(0)), lblBodyOk);
                        fn.BranchIfTrue(fn.LtS(cnt, fn.ConstI32(min)), failLabel);
                        fn.Jump(exitLbl);
                        fn.MarkLabel(lblBodyOk);
                    }

                    fn.BranchIfTrue(fn.LtS(cnt, fn.ConstI32(min)), enterLbl);
                    if (max < int.MaxValue)
                        fn.BranchIfTrue(fn.GeS(cnt, fn.ConstI32(max)), exitLbl);

                    if (lazy != 0)
                    {
                        int enterBt = RegisterBtTarget(enterLbl);
                        EmitPushBt(fn.ConstI32(enterBt), fn.LoadLocal(locPos), fn.ConstI32(0));
                        fn.Jump(exitLbl);
                    }
                    else
                    {
                        int exitBt = RegisterBtTarget(exitLbl);
                        EmitPushBt(fn.ConstI32(exitBt), fn.LoadLocal(locPos), fn.ConstI32(0));
                    }
                    fn.MarkLabel(enterLbl);
                    break;
                }

                case OpCode.LoopEnter:
                {
                    int r = code[ip];
                    int snapshotOff = code[ip + 1];
                    int groupsIdx = code[ip + 2];
                    EmitSetReg(fn.Add(fn.LoadLocal(locLoopBase), fn.ConstI32(r * 8 + 4)), fn.LoadLocal(locPos));

                    if (groupsIdx >= 0)
                    {
                        int[] loopGroups = program.LoopGroups[groupsIdx];
                        int snapBaseByte = (loopCount * 2 + snapshotOff) * 4;
                        for (int gi = 0; gi < loopGroups.Length; gi++)
                        {
                            int g = loopGroups[gi];
                            var gEnd = fn.BufLoadI32(bufScratch, fn.ConstI32(g * 8 + 4));
                            var gStart = fn.Select(fn.LtS(gEnd, fn.ConstI32(0)), fn.ConstI32(-1), fn.BufLoadI32(bufScratch, fn.ConstI32(g * 8)));
                            var sOff = fn.Add(fn.LoadLocal(locLoopBase), fn.ConstI32(snapBaseByte + gi * 8));
                            EmitSetReg(sOff, gStart);
                            EmitSetReg(fn.Add(sOff, fn.ConstI32(4)), gEnd);
                        }
                    }
                    break;
                }

                case OpCode.LoopTail:
                {
                    int r = code[ip];
                    int headIp = code[ip + 1];
                    int exitIp = code[ip + 2];
                    int snapshotOff = code[ip + 3];
                    int groupsIdx = code[ip + 4];
                    var headLbl = ipLabels[ipToIndex[headIp]];
                    var exitLbl = ipLabels[ipToIndex[exitIp]];

                    fn.CheckFuel(1);
                    var cntOff = fn.Add(fn.LoadLocal(locLoopBase), fn.ConstI32(r * 8));
                    var curCnt = fn.BufLoadI32(bufScratch, cntOff);
                    EmitSetReg(cntOff, fn.Add(curCnt, fn.ConstI32(1)));
                    var enterPos = fn.BufLoadI32(bufScratch, fn.Add(cntOff, fn.ConstI32(4)));

                    // If progress was made (pos != enterPos), loop back to head
                    fn.BranchIfTrue(fn.Ne(fn.LoadLocal(locPos), enterPos), headLbl);

                    // Empty iteration: only keep looping if a referenced capture changed (Oniguruma EMPTY_CHECK_END_MEMST)
                    if (groupsIdx >= 0)
                    {
                        int[] loopGroups = program.LoopGroups[groupsIdx];
                        int snapBaseByte = (loopCount * 2 + snapshotOff) * 4;
                        for (int gi = 0; gi < loopGroups.Length; gi++)
                        {
                            int g = loopGroups[gi];
                            var gEnd = fn.BufLoadI32(bufScratch, fn.ConstI32(g * 8 + 4));
                            var lblNextG = fn.DefineLabel();
                            fn.BranchIfTrue(fn.LtS(gEnd, fn.ConstI32(0)), lblNextG);
                            var gStart = fn.BufLoadI32(bufScratch, fn.ConstI32(g * 8));
                            var sOff = fn.Add(fn.LoadLocal(locLoopBase), fn.ConstI32(snapBaseByte + gi * 8));
                            var oldStart = fn.BufLoadI32(bufScratch, sOff);
                            var oldEnd = fn.BufLoadI32(bufScratch, fn.Add(sOff, fn.ConstI32(4)));
                            fn.BranchIfTrue(fn.LtS(oldEnd, fn.ConstI32(0)), headLbl);
                            // Changed iff (oldStart != gStart || oldEnd != gEnd) && !(oldStart == oldEnd && gStart == gEnd)
                            var diff = fn.Or(fn.Ne(oldStart, gStart), fn.Ne(oldEnd, gEnd));
                            var bothEmpty = fn.And(fn.Eq(oldStart, oldEnd), fn.Eq(gStart, gEnd));
                            fn.BranchIfTrue(fn.And(diff, fn.Eq(bothEmpty, fn.ConstI32(0))), headLbl);
                            fn.MarkLabel(lblNextG);
                        }
                    }
                    fn.Jump(exitLbl);
                    break;
                }

                case OpCode.AtomicStart:
                {
                    int barrierId = code[ip];
                    EmitPushBt(fn.ConstI32(BtKindBarrierAtomic), fn.ConstI32(barrierId), fn.LoadLocal(locPos));
                    break;
                }

                case OpCode.AtomicEnd:
                case OpCode.CondEnd:
                {
                    int barrierId = code[ip];
                    int expectedKind = op == OpCode.AtomicEnd ? BtKindBarrierAtomic : BtKindBarrierCond;
                    var lblFindBar = fn.DefineLabel();
                    var lblBarFound = fn.DefineLabel();
                    fn.MarkLabel(lblFindBar);
                    var nextTop = fn.Sub(fn.LoadLocal(locBtTop), fn.ConstI32(BtFrameBytes));
                    fn.StoreLocal(locBtTop, nextTop);
                    var bWin = fn.CheckBufWindow(bufScratch, nextTop, BtFrameBytes);
                    var bKind = fn.WindowLoadI32(bWin, 0);
                    var bField1 = fn.WindowLoadI32(bWin, 4);
                    var bId = expectedKind == BtKindBarrierCond ? fn.ShrU(bField1, fn.ConstI32(16)) : bField1;
                    fn.BranchIfTrue(fn.And(fn.Eq(bKind, fn.ConstI32(expectedKind)), fn.Eq(bId, fn.ConstI32(barrierId))), lblBarFound);
                    fn.Jump(lblFindBar);
                    fn.MarkLabel(lblBarFound);
                    break;
                }

                case OpCode.LookStart:
                {
                    bool neg = code[ip] != 0;
                    int barrierId = code[ip + 1];
                    int contIp = code[ip + 2];
                    int contBt = RegisterBtTarget(ipLabels[ipToIndex[contIp]]);
                    int packedBar = (barrierId << 16) | contBt;
                    EmitPushBt(fn.ConstI32(neg ? BtKindBarrierNotLook : BtKindBarrierLook), fn.ConstI32(packedBar), fn.LoadLocal(locPos));
                    break;
                }

                case OpCode.LookEnd:
                {
                    bool neg = code[ip] != 0;
                    int barrierId = code[ip + 1];
                    int expectedKind = neg ? BtKindBarrierNotLook : BtKindBarrierLook;

                    var lblFindBar = fn.DefineLabel();
                    var lblBarFound = fn.DefineLabel();
                    sharedTmpA ??= fn.DeclareLocalI32();
                    sharedTmpB ??= fn.DeclareLocalI32();

                    fn.MarkLabel(lblFindBar);
                    var nextTop = fn.Sub(fn.LoadLocal(locBtTop), fn.ConstI32(BtFrameBytes));
                    fn.StoreLocal(locBtTop, nextTop);
                    var bWin = fn.CheckBufWindow(bufScratch, nextTop, BtFrameBytes);
                    var bKind = fn.WindowLoadI32(bWin, 0);
                    var bId = fn.ShrU(fn.WindowLoadI32(bWin, 4), fn.ConstI32(16));
                    fn.StoreLocal(sharedTmpA.Value, fn.WindowLoadI32(bWin, 8));  // saved pos
                    fn.StoreLocal(sharedTmpB.Value, fn.WindowLoadI32(bWin, 12)); // savedUndoTop
                    fn.BranchIfTrue(fn.And(fn.Eq(bKind, fn.ConstI32(expectedKind)), fn.Eq(bId, fn.ConstI32(barrierId))), lblBarFound);
                    fn.Jump(lblFindBar);

                    fn.MarkLabel(lblBarFound);
                    if (neg)
                    {
                        EmitRestoreUndoTo(fn.LoadLocal(sharedTmpB.Value));
                        fn.Jump(lblBacktrackDispatch);
                    }
                    else
                    {
                        fn.StoreLocal(locPos, fn.LoadLocal(sharedTmpA.Value));
                    }
                    break;
                }

                case OpCode.CondStart:
                {
                    int barrierId = code[ip];
                    int elseIp = code[ip + 1];
                    int elseBt = RegisterBtTarget(ipLabels[ipToIndex[elseIp]]);
                    int packedBar = (barrierId << 16) | elseBt;
                    EmitPushBt(fn.ConstI32(BtKindBarrierCond), fn.ConstI32(packedBar), fn.LoadLocal(locPos));
                    break;
                }

                case OpCode.CondRef:
                {
                    int elseIp = code[ip];
                    int cnt = code[ip + 1];
                    var lblYes = fn.DefineLabel();
                    for (int ci = 0; ci < cnt; ci++)
                    {
                        int g = code[ip + 2 + ci];
                        var gEnd = fn.BufLoadI32(bufScratch, fn.ConstI32(g * 8 + 4));
                        fn.BranchIfTrue(fn.GeS(gEnd, fn.ConstI32(0)), lblYes);
                    }
                    fn.Jump(ipLabels[ipToIndex[elseIp]]);
                    fn.MarkLabel(lblYes);
                    break;
                }

                case OpCode.MatchBackRef:
                {
                    int cnt = code[ip + 1];
                    var lblBrMatched = fn.DefineLabel();
                    sharedTmpA ??= fn.DeclareLocalI32();
                    sharedTmpB ??= fn.DeclareLocalI32();
                    var locK = sharedTmpA.Value;
                    var locCapStart = sharedTmpB.Value;

                    for (int ci = 0; ci < cnt; ci++)
                    {
                        int g = code[ip + 2 + ci];
                        var lblTryNext = fn.DefineLabel();
                        var gEnd = fn.BufLoadI32(bufScratch, fn.ConstI32(g * 8 + 4));
                        fn.BranchIfTrue(fn.LtS(gEnd, fn.ConstI32(0)), lblTryNext);
                        var gStart = fn.BufLoadI32(bufScratch, fn.ConstI32(g * 8));
                        var capLen = fn.Sub(gEnd, gStart);
                        var p = fn.LoadLocal(locPos);
                        fn.BranchIfTrue(fn.GtS(fn.Add(p, capLen), textLen), lblTryNext);

                        fn.StoreLocal(locCapStart, gStart);
                        fn.StoreLocal(locK, fn.ConstI32(0));
                        var lblLoop = fn.DefineLabel();
                        var lblLoopEnd = fn.DefineLabel();
                        fn.MarkLabel(lblLoop);
                        var k = fn.LoadLocal(locK);
                        fn.BranchIfTrue(fn.GeS(k, capLen), lblLoopEnd);
                        var cCap = fn.BufLoadU16(bufText, fn.Shl(fn.Add(fn.LoadLocal(locCapStart), k), fn.ConstI32(1)));
                        var cCur = fn.BufLoadU16(bufText, fn.Shl(fn.Add(p, k), fn.ConstI32(1)));
                        fn.BranchIfTrue(fn.Ne(cCap, cCur), lblTryNext);
                        fn.StoreLocal(locK, fn.Add(k, fn.ConstI32(1)));
                        fn.Jump(lblLoop);

                        fn.MarkLabel(lblLoopEnd);
                        fn.StoreLocal(locPos, fn.Add(p, capLen));
                        fn.Jump(lblBrMatched);

                        fn.MarkLabel(lblTryNext);
                    }
                    fn.Jump(failLabel);
                    fn.MarkLabel(lblBrMatched);
                    break;
                }
            }
        }

        // --- Backtrack Dispatcher ---
        fn.MarkLabel(lblBacktrackDispatch);
        if (needsBacktrack && btTargets.Count > 0)
        {
            var top = fn.LoadLocal(locBtTop);
            fn.BranchIfTrue(fn.LeS(top, fn.LoadLocal(locBtBase)), lblMatchFailed);
            var newTop = fn.Sub(top, fn.ConstI32(BtFrameBytes));
            fn.StoreLocal(locBtTop, newTop);

            var btWin = fn.CheckBufWindow(bufScratch, newTop, BtFrameBytes);
            var kindOrTarget = fn.WindowLoadI32(btWin, 0);
            var field1 = fn.WindowLoadI32(btWin, 4);
            var field2 = fn.WindowLoadI32(btWin, 8);
            var savedUndoTop = fn.WindowLoadI32(btWin, 12);

            // Unwind any register writes recorded since this frame was pushed
            EmitRestoreUndoTo(savedUndoTop);

            // Atomic / Positive Lookahead barriers are simply skipped when backtracking past them
            fn.BranchIfTrue(fn.Eq(kindOrTarget, fn.ConstI32(BtKindBarrierAtomic)), lblBacktrackDispatch);
            fn.BranchIfTrue(fn.Eq(kindOrTarget, fn.ConstI32(BtKindBarrierLook)), lblBacktrackDispatch);

            // Enforce backtrack budget (when argBudget > 0) for automatic O(n) ReDoS linear fallback
            fn.If(fn.GtS(argBudget, fn.ConstI32(0)), () =>
            {
                var rem = fn.Sub(fn.LoadLocal(locBudget), fn.ConstI32(1));
                fn.StoreLocal(locBudget, rem);
                fn.BranchIfTrue(fn.LtS(rem, fn.ConstI32(0)), lblReturnBacktrackExceeded);
            });

            fn.CheckFuel(1);

            // Negative Lookahead / Conditional barriers succeed via backtracking to their continuation label!
            var lblDispatchNormal = fn.DefineLabel();
            fn.BranchIfTrue(fn.GeS(kindOrTarget, fn.ConstI32(0)), lblDispatchNormal);
            // Must be BtKindBarrierNotLook or BtKindBarrierCond: field1 = (id << 16) | contBtIdx, field2 = savedPos
            fn.StoreLocal(locPos, field2);
            var contTarget = fn.And(field1, fn.ConstI32(0xFFFF));
            fn.Switch(contTarget, lblMatchFailed, btTargets.ToArray());

            fn.MarkLabel(lblDispatchNormal);
            fn.StoreLocal(locPos, field1);
            fn.StoreLocal(locBtAux, field2);
            fn.Switch(kindOrTarget, lblMatchFailed, btTargets.ToArray());
        }
        else
        {
            fn.Jump(lblMatchFailed);
        }

        // --- Candidate Match Failed ---
        fn.MarkLabel(lblMatchFailed);
        fn.BranchIfTrue(fn.Eq(modeVal, fn.ConstI32(CompiledMicroJitArtifact.ModeMatchAt)), lblOuterDone);
        if (leadingWordSkipBmpId.HasValue)
        {
            var nextCand = fn.Add(fn.LoadLocal(locCand), fn.ConstI32(1));
            var skipEnd = fn.SkipCharBitmapU16(bufText, nextCand, leadingWordSkipBmpId.Value);
            var adv = fn.LoadLocal(locFailAdv);
            fn.StoreLocal(locSearchPos, fn.Select(fn.GtS(adv, skipEnd), adv, skipEnd));
        }
        else
        {
            var nextCand = fn.Add(fn.LoadLocal(locCand), fn.ConstI32(1));
            var adv = fn.LoadLocal(locFailAdv);
            fn.StoreLocal(locSearchPos, fn.Select(fn.GtS(adv, fn.LoadLocal(locCand)), adv, nextCand));
        }
        fn.Jump(lblOuterLoop);

        // --- Candidate Match Succeeded ---
        fn.MarkLabel(lblMatchSucceeded);
        var endP = fn.LoadLocal(locPos);
        var candP = fn.LoadLocal(locCand);
        ValI32 matchStartP;
        if (usesKeep)
        {
            var kp = needsBacktrack ? fn.BufLoadI32(bufScratch, fn.LoadLocal(locKeepOff)) : fn.LoadLocal(locKeepPos);
            var minKeepEnd = fn.Select(fn.LtS(kp, endP), kp, endP);
            matchStartP = fn.Select(fn.GeS(kp, fn.ConstI32(0)), minKeepEnd, candP);
        }
        else
        {
            matchStartP = candP;
        }

        // Single-match modes (SearchOnce / MatchAt): return packed ((long)matchStart << 32) | (uint)endPos
        var lblCountModeHit = fn.DefineLabel();
        fn.BranchIfTrue(fn.Eq(modeVal, fn.ConstI32(CompiledMicroJitArtifact.ModeCountMatches)), lblCountModeHit);
        var packed = fn.Or(fn.Shl(fn.ToI64Unsigned(matchStartP), fn.ConstI64(32)), fn.ToI64Unsigned(endP));
        fn.Return(packed);

        // Whole-corpus native CountMatches mode: increment count, advance searchPos (matching SpecializedMatcher / CountMatchesFast!)
        fn.MarkLabel(lblCountModeHit);
        fn.StoreLocal(locCount, fn.Add(fn.LoadLocal(locCount), fn.ConstI32(1)));
        var lblAdvanceNormal = fn.DefineLabel();
        fn.BranchIfTrue(fn.GtS(endP, candP), lblAdvanceNormal);
        // Zero-length match at endP: advance 2 UTF-16 code units if high surrogate with room, else 1
        var lblStep1 = fn.DefineLabel();
        fn.BranchIfTrue(fn.GeS(fn.Add(endP, fn.ConstI32(1)), textLen), lblStep1);
        var chCur = fn.BufLoadU16(bufText, fn.Shl(endP, fn.ConstI32(1)));
        fn.BranchIfTrue(fn.GeU(fn.Sub(chCur, fn.ConstI32(0xD800)), fn.ConstI32(0x400)), lblStep1);
        var step2 = fn.Add(endP, fn.ConstI32(2));
        fn.StoreLocal(locSearchPos, step2);
        if (program.UsesSearchStart) fn.StoreLocal(locStartAt, step2);
        fn.Jump(lblOuterLoop);
        fn.MarkLabel(lblStep1);
        var step1 = fn.Add(endP, fn.ConstI32(1));
        fn.StoreLocal(locSearchPos, step1);
        if (program.UsesSearchStart) fn.StoreLocal(locStartAt, step1);
        fn.Jump(lblOuterLoop);

        fn.MarkLabel(lblAdvanceNormal);
        fn.StoreLocal(locSearchPos, endP);
        if (program.UsesSearchStart) fn.StoreLocal(locStartAt, endP);
        fn.Jump(lblOuterLoop);

        // --- Outer Done ---
        fn.MarkLabel(lblOuterDone);
        fn.If(fn.Eq(modeVal, fn.ConstI32(CompiledMicroJitArtifact.ModeCountMatches)), () =>
            fn.Return(fn.ToI64(fn.LoadLocal(locCount))));
        fn.Return(fn.ConstI64(CompiledMicroJitArtifact.ResultNoMatch));

        // --- Error / Fallback Returns ---
        fn.MarkLabel(lblReturnBacktrackExceeded);
        fn.Return(fn.ConstI64(CompiledMicroJitArtifact.ResultBacktrackLimitExceeded));

        fn.MarkLabel(lblReturnFallbackToVm);
        fn.Return(fn.ConstI64(CompiledMicroJitArtifact.ResultFallbackToVm));

        fn.MarkLabel(lblReturnStackOverflow);
        fn.Return(fn.ConstI64(CompiledMicroJitArtifact.ResultStackOverflow));

        IrModule irModule = mb.Build(verify: true);
        int windowsStackProbeBytes = 0;
        if (OperatingSystem.IsWindows())
        {
            int estFrameBytes = ComputeEstimatedStackFrameBytes(irModule.Functions[0]);
            if (estFrameBytes > 65_536)
                return null;
            if (estFrameBytes > 3072)
                windowsStackProbeBytes = ((estFrameBytes + 6144 + 4095) / 4096) * 4096;
        }

        CompiledModule compiled = codeArena is not null
            ? JitCompiler.Compile(
                irModule,
                helpers: null,
                new CompilationOptions
                {
                    Backend = JitBackendKind.NativeJit,
                    RetainIr = false,
                    CodeArena = codeArena,
                })
            : OnigCache.CompileNativeModule(irModule);

        return new CompiledMicroJitArtifact(
            compiled,
            compiled.GetFunction("exec_onig"),
            groupCount,
            loopCount,
            snapshotCount,
            needsBacktrack,
            needsCapsForExecution,
            usesKeep,
            program.AllCapturesUnconditional,
            windowsStackProbeBytes);
    }

    private static int ComputeEstimatedStackFrameBytes(IrFunction fn)
    {
        int nonConstVals = 0;
        var instrs = fn.Instructions;
        for (int i = 0; i < instrs.Length; i++)
        {
            var ins = instrs[i];
            if (ins.Dest >= 0 && ins.Op is not (IrOp.Arg or IrOp.ConstI32 or IrOp.ConstI64 or IrOp.ConstF32 or IrOp.ConstF64))
                nonConstVals++;
        }
        int slots = fn.Locals.Length + nonConstVals + fn.Signature.Parameters.Length + 16;
        return slots * 8 + 128;
    }

    private static bool IsAllAscii(string s)
    {
        for (int i = 0; i < s.Length; i++)
            if (s[i] >= 128) return false;
        return true;
    }

    private static bool IsPrefilterSupported(Prefilter p) => p.Kind switch
    {
        PrefilterKind.None => true,
        PrefilterKind.BufferStart => true,
        PrefilterKind.SearchStart => true,
        PrefilterKind.LineStart => true,
        PrefilterKind.LeadingLiteral => !string.IsNullOrEmpty(p.Literal),
        PrefilterKind.LeadingLiteralIgnoreCase => p.IgnoreCaseLiteral?.PureAscii is { Length: > 0 },
        PrefilterKind.LeadingMultiLiteral => !p.StartBits.Empty && !p.StartBits.NonAscii,
        PrefilterKind.LookbehindLiteral => p.IgnoreCaseLiteral is null && !string.IsNullOrEmpty(p.Literal),
        PrefilterKind.PrecededCharSet => p.PrecededClass is { IsAsciiOnly: true },
        PrefilterKind.LeadingCharClass => p.CharClass is not null && (p.CharClass.IsAsciiOnly || p.CharClass.AllNonAscii),
        PrefilterKind.FixedDistanceLiteral => p.IgnoreCaseLiteral is null && !string.IsNullOrEmpty(p.Literal),
        PrefilterKind.InnerLiteralWithPrefixClass => p.IgnoreCaseLiteral is null
            && ((!string.IsNullOrEmpty(p.Literal) && p.InnerClass is null) || p.InnerClass is { IsAsciiOnly: true })
            && p.PrefixLoopClass is not null,
        PrefilterKind.BoundedInnerLiteral => p.IgnoreCaseLiteral is null && !string.IsNullOrEmpty(p.Literal),
        _ => false,
    };

    private static void EmitPrefilter(
        IrFunctionBuilder fn,
        Prefilter pre,
        BufferId bufText,
        ValI32 textLen,
        int minLen,
        ValI32 argStartAt,
        LocalI32 locSearchPos,
        LocalI32 locCand,
        LocalI32 locFailAdv,
        IrLabel lblDone,
        IrLabel lblFallbackToVm,
        DataId? prefilterLitId,
        DataId? prefilterCcBmpId,
        DataId? precededTableId,
        DataId? preStartBitsTableId,
        DataId? prefixLoopTableId,
        DataId? prefixLoopTable2Id,
        DataId? leadingWordSkipBmpId)
    {
        void EmitVerifyPrecededOrRetry(ValI32 cand, IrLabel lblRetry, LocalI32 retryLoc, ValI32 retryVal)
        {
            if (!pre.HasPrecededBy) return;
            var lblOk = fn.DefineLabel();
            var lblCheckPrev = fn.DefineLabel();
            fn.BranchIfTrue(fn.GtS(cand, fn.ConstI32(0)), lblCheckPrev);
            if (pre.PrecededAtStart)
            {
                fn.Jump(lblOk);
            }
            else
            {
                fn.StoreLocal(retryLoc, retryVal);
                fn.Jump(lblRetry);
            }
            fn.MarkLabel(lblCheckPrev);
            var prevC = fn.BufLoadU16(bufText, fn.Shl(fn.Sub(cand, fn.ConstI32(1)), fn.ConstI32(1)));
            var lblFailPrec = fn.DefineLabel();
            fn.BranchIfTrue(fn.GeS(prevC, fn.ConstI32(128)), lblFailPrec);
            fn.BranchIfTrue(fn.Ne(fn.DataLoadU8(precededTableId!.Value, prevC), fn.ConstI32(0)), lblOk);
            fn.MarkLabel(lblFailPrec);
            fn.StoreLocal(retryLoc, retryVal);
            fn.Jump(lblRetry);
            fn.MarkLabel(lblOk);
        }

        void EmitVerifyWordBoundaryOrSkip(ValI32 cand, IrLabel lblRetry, LocalI32 retryLoc)
        {
            if (!leadingWordSkipBmpId.HasValue) return;
            fn.If(fn.GtS(cand, fn.ConstI32(0)), () =>
            {
                var prevC = fn.BufLoadU16(bufText, fn.Shl(fn.Sub(cand, fn.ConstI32(1)), fn.ConstI32(1)));
                var isDigit = fn.LeU(fn.Sub(prevC, fn.ConstI32('0')), fn.ConstI32(9));
                var isAlpha = fn.LeU(fn.Sub(fn.Or(prevC, fn.ConstI32(0x20)), fn.ConstI32('a')), fn.ConstI32(25));
                var isUnder = fn.Eq(prevC, fn.ConstI32('_'));
                fn.If(fn.Or(fn.Or(isDigit, isAlpha), isUnder), () =>
                {
                    var skipEnd = fn.SkipCharBitmapU16(bufText, fn.Add(cand, fn.ConstI32(1)), leadingWordSkipBmpId.Value);
                    fn.StoreLocal(retryLoc, skipEnd);
                    fn.Jump(lblRetry);
                });
            });
        }

        switch (pre.Kind)
        {
            case PrefilterKind.None:
                fn.StoreLocal(locCand, fn.LoadLocal(locSearchPos));
                fn.StoreLocal(locFailAdv, fn.Add(fn.LoadLocal(locSearchPos), fn.ConstI32(1)));
                break;

            case PrefilterKind.BufferStart:
                fn.BranchIfTrue(fn.Ne(fn.LoadLocal(locSearchPos), fn.ConstI32(0)), lblDone);
                fn.StoreLocal(locCand, fn.ConstI32(0));
                fn.StoreLocal(locFailAdv, fn.Add(textLen, fn.ConstI32(1)));
                break;

            case PrefilterKind.SearchStart:
                fn.BranchIfTrue(fn.Ne(fn.LoadLocal(locSearchPos), argStartAt), lblDone);
                fn.StoreLocal(locCand, argStartAt);
                fn.StoreLocal(locFailAdv, fn.Add(textLen, fn.ConstI32(1)));
                break;

            case PrefilterKind.LineStart:
            {
                // Oniguruma ^: matches at 0, or at pos < textLen where text[pos - 1] == '\n'
                var sp = fn.LoadLocal(locSearchPos);
                var lblGot = fn.DefineLabel();
                fn.If(fn.Eq(sp, fn.ConstI32(0)), () =>
                {
                    fn.StoreLocal(locCand, fn.ConstI32(0));
                    fn.StoreLocal(locFailAdv, fn.ConstI32(1));
                    fn.Jump(lblGot);
                });
                fn.If(fn.LtS(sp, textLen), () =>
                {
                    var prevC = fn.BufLoadU16(bufText, fn.Shl(fn.Sub(sp, fn.ConstI32(1)), fn.ConstI32(1)));
                    fn.If(fn.Eq(prevC, fn.ConstI32('\n')), () =>
                    {
                        fn.StoreLocal(locCand, sp);
                        fn.StoreLocal(locFailAdv, fn.Add(sp, fn.ConstI32(1)));
                        fn.Jump(lblGot);
                    });
                });
                var nl = fn.FindCharU16(bufText, sp, fn.ConstI32('\n'));
                fn.BranchIfTrue(fn.LtS(nl, fn.ConstI32(0)), lblDone);
                var next = fn.Add(nl, fn.ConstI32(1));
                fn.BranchIfTrue(fn.GeS(next, textLen), lblDone);
                fn.BranchIfTrue(fn.GtS(fn.Add(next, fn.ConstI32(minLen)), textLen), lblDone);
                fn.StoreLocal(locCand, next);
                fn.StoreLocal(locFailAdv, fn.Add(next, fn.ConstI32(1)));
                fn.MarkLabel(lblGot);
                break;
            }

            case PrefilterKind.LeadingLiteral:
            {
                string lit = pre.Literal!;
                bool needLoop = pre.HasPrecededBy || lit.Length > 1;
                var lblFind = fn.DefineLabel();
                var locScan = needLoop ? fn.DeclareLocalI32() : locSearchPos;
                if (needLoop) fn.StoreLocal(locScan, fn.LoadLocal(locSearchPos));
                fn.MarkLabel(lblFind);
                var found = fn.FindCharU16(bufText, fn.LoadLocal(locScan), fn.ConstI32(lit[0]));
                fn.BranchIfTrue(fn.LtS(found, fn.ConstI32(0)), lblDone);
                fn.BranchIfTrue(fn.GtS(fn.Add(found, fn.ConstI32(Math.Max(minLen, lit.Length))), textLen), lblDone);
                if (lit.Length == 2)
                {
                    var c1 = fn.BufLoadU16(bufText, fn.Shl(fn.Add(found, fn.ConstI32(1)), fn.ConstI32(1)));
                    fn.If(fn.Ne(c1, fn.ConstI32(lit[1])), () =>
                    {
                        fn.StoreLocal(locScan, fn.Add(found, fn.ConstI32(1)));
                        fn.Jump(lblFind);
                    });
                }
                else if (lit.Length > 2)
                {
                    int checkLen = Math.Min(lit.Length - 1, 8);
                    var lblOk = fn.DefineLabel();
                    var lblMiss = fn.DefineLabel();
                    var win = fn.CheckBufWindow(bufText, fn.Shl(fn.Add(found, fn.ConstI32(1)), fn.ConstI32(1)), checkLen * 2);
                    EmitWindowLiteralCheck(fn, win, 0, lit.Substring(1, checkLen), lblMiss);
                    fn.Jump(lblOk);
                    fn.MarkLabel(lblMiss);
                    fn.StoreLocal(locScan, fn.Add(found, fn.ConstI32(1)));
                    fn.Jump(lblFind);
                    fn.MarkLabel(lblOk);
                }
                if (pre.HasPrecededBy)
                    EmitVerifyPrecededOrRetry(found, lblFind, locScan, fn.Add(found, fn.ConstI32(1)));
                fn.StoreLocal(locCand, found);
                fn.StoreLocal(locFailAdv, fn.Add(found, fn.ConstI32(1)));
                break;
            }

            case PrefilterKind.LeadingLiteralIgnoreCase:
            {
                var uic = pre.IgnoreCaseLiteral!;
                var ic = uic.PureAscii!;
                int anchorOff = uic.AnchorAOff;
                bool check2 = ic.Lowered.Length >= 2;
                bool needLoop = pre.HasPrecededBy || check2;
                var lblFind = fn.DefineLabel();
                var locScan = needLoop ? fn.DeclareLocalI32() : locSearchPos;
                if (needLoop) fn.StoreLocal(locScan, fn.LoadLocal(locSearchPos));
                fn.MarkLabel(lblFind);
                var scanStart = anchorOff == 0 ? fn.LoadLocal(locScan) : fn.Add(fn.LoadLocal(locScan), fn.ConstI32(anchorOff));
                ValI32 found = ic.Mask[anchorOff] != 0
                    ? fn.FindCharBitmapU16(bufText, scanStart, prefilterCcBmpId!.Value)
                    : fn.FindCharU16(bufText, scanStart, fn.ConstI32(ic.Lowered[anchorOff]));
                fn.BranchIfTrue(fn.LtS(found, fn.ConstI32(0)), lblDone);
                var cand = anchorOff == 0 ? found : fn.Sub(found, fn.ConstI32(anchorOff));
                fn.BranchIfTrue(fn.GtS(fn.Add(cand, fn.ConstI32(Math.Max(minLen, ic.Lowered.Length))), textLen), lblDone);
                if (check2)
                {
                    int off2 = anchorOff == 0 ? 1 : 0;
                    var pos2 = off2 == 0 ? cand : fn.Add(cand, fn.ConstI32(off2));
                    var c2 = fn.BufLoadU16(bufText, fn.Shl(pos2, fn.ConstI32(1)));
                    var folded = ic.Mask[off2] != 0 ? fn.Or(c2, fn.ConstI32(ic.Mask[off2])) : c2;
                    fn.If(fn.Ne(folded, fn.ConstI32(ic.Lowered[off2])), () =>
                    {
                        fn.StoreLocal(locScan, fn.Add(cand, fn.ConstI32(1)));
                        fn.Jump(lblFind);
                    });
                }
                if (pre.HasPrecededBy)
                    EmitVerifyPrecededOrRetry(cand, lblFind, locScan, fn.Add(cand, fn.ConstI32(1)));
                fn.StoreLocal(locCand, cand);
                fn.StoreLocal(locFailAdv, fn.Add(cand, fn.ConstI32(1)));
                break;
            }

            case PrefilterKind.LeadingMultiLiteral:
            {
                bool needLoop = pre.HasPrecededBy || leadingWordSkipBmpId.HasValue;
                var lblFind = fn.DefineLabel();
                var locScan = needLoop ? fn.DeclareLocalI32() : locSearchPos;
                if (needLoop) fn.StoreLocal(locScan, fn.LoadLocal(locSearchPos));
                fn.MarkLabel(lblFind);
                var found = fn.FindCharBitmapU16(bufText, fn.LoadLocal(locScan), prefilterCcBmpId!.Value);
                fn.BranchIfTrue(fn.LtS(found, fn.ConstI32(0)), lblDone);
                fn.BranchIfTrue(fn.GtS(fn.Add(found, fn.ConstI32(minLen)), textLen), lblDone);
                if (leadingWordSkipBmpId.HasValue)
                    EmitVerifyWordBoundaryOrSkip(found, lblFind, locScan);
                else if (pre.HasPrecededBy)
                    EmitVerifyPrecededOrRetry(found, lblFind, locScan, fn.Add(found, fn.ConstI32(1)));
                fn.StoreLocal(locCand, found);
                fn.StoreLocal(locFailAdv, fn.Add(found, fn.ConstI32(1)));
                break;
            }

            case PrefilterKind.LookbehindLiteral:
            {
                string lit = pre.Literal!;
                int litLen = lit.Length;
                var sp = fn.LoadLocal(locSearchPos);
                var scanFrom = fn.DeclareLocalI32();
                fn.StoreLocal(scanFrom, fn.Select(fn.GeS(sp, fn.ConstI32(litLen)), fn.Sub(sp, fn.ConstI32(litLen)), fn.ConstI32(0)));

                var lblFindLb = fn.DefineLabel();
                fn.MarkLabel(lblFindLb);
                var found = fn.FindCharU16(bufText, fn.LoadLocal(scanFrom), fn.ConstI32(lit[0]));
                fn.BranchIfTrue(fn.LtS(found, fn.ConstI32(0)), lblDone);
                var cand = fn.Add(found, fn.ConstI32(litLen));
                fn.BranchIfTrue(fn.GtS(fn.Add(cand, fn.ConstI32(minLen)), textLen), lblDone);
                if (litLen > 1)
                {
                    var lblOk = fn.DefineLabel();
                    var lblMismatch = fn.DefineLabel();
                    if (litLen <= 8)
                    {
                        var win = fn.CheckBufWindow(bufText, fn.Shl(found, fn.ConstI32(1)), litLen * 2);
                        EmitWindowLiteralCheck(fn, win, 0, lit, lblMismatch);
                        fn.Jump(lblOk);
                    }
                    else
                    {
                        var ok = fn.MatchBytes(bufText, fn.Shl(found, fn.ConstI32(1)), prefilterLitId!.Value, fn.ConstI32(0), fn.ConstI32(litLen * 2));
                        fn.BranchIfTrue(ok, lblOk);
                    }
                    fn.MarkLabel(lblMismatch);
                    fn.StoreLocal(scanFrom, fn.Add(found, fn.ConstI32(1)));
                    fn.Jump(lblFindLb);
                    fn.MarkLabel(lblOk);
                }
                fn.StoreLocal(locCand, cand);
                fn.StoreLocal(locFailAdv, fn.Add(cand, fn.ConstI32(1)));
                break;
            }

            case PrefilterKind.PrecededCharSet:
            {
                var pc = pre.PrecededClass!;
                var locP = fn.DeclareLocalI32();
                fn.StoreLocal(locP, fn.LoadLocal(locSearchPos));
                var lblLoop = fn.DefineLabel();
                var lblGot = fn.DefineLabel();

                fn.MarkLabel(lblLoop);
                var p = fn.LoadLocal(locP);
                fn.BranchIfTrue(fn.GtS(fn.Add(p, fn.ConstI32(minLen)), textLen), lblDone);

                // Check if MatchesPrecededAt(p) holds
                var lblPrecOk = fn.DefineLabel();
                var lblFindPrec = fn.DefineLabel();
                var lblNotZero = fn.DefineLabel();
                fn.BranchIfTrue(fn.GtS(p, fn.ConstI32(0)), lblNotZero);
                fn.Jump(pre.PrecededAtStart ? lblPrecOk : lblFindPrec);

                fn.MarkLabel(lblNotZero);
                var prevC = fn.BufLoadU16(bufText, fn.Shl(fn.Sub(p, fn.ConstI32(1)), fn.ConstI32(1)));
                fn.BranchIfTrue(fn.GeS(prevC, fn.ConstI32(128)), lblFindPrec);
                fn.BranchIfTrue(fn.Ne(fn.DataLoadU8(precededTableId!.Value, prevC), fn.ConstI32(0)), lblPrecOk);

                fn.MarkLabel(lblFindPrec);
                var fromP = fn.Select(fn.GtS(p, fn.ConstI32(0)), fn.Sub(p, fn.ConstI32(1)), fn.ConstI32(0));
                var foundPrec = EmitFindAsciiCharClass(fn, pc, bufText, fromP, prefilterCcBmpId);
                fn.BranchIfTrue(fn.LtS(foundPrec, fn.ConstI32(0)), lblDone);
                var candP = fn.Add(foundPrec, fn.ConstI32(1));
                fn.BranchIfTrue(fn.GtS(fn.Add(candP, fn.ConstI32(minLen)), textLen), lblDone);
                fn.StoreLocal(locP, candP);

                fn.MarkLabel(lblPrecOk);
                var curP = fn.LoadLocal(locP);
                if (preStartBitsTableId.HasValue)
                {
                    var lblStartOk = fn.DefineLabel();
                    var lblAtEnd = fn.DefineLabel();
                    fn.BranchIfTrue(fn.GeS(curP, textLen), lblAtEnd);
                    var curC = fn.BufLoadU16(bufText, fn.Shl(curP, fn.ConstI32(1)));
                    var lblNonAscii = fn.DefineLabel();
                    fn.BranchIfTrue(fn.GeS(curC, fn.ConstI32(128)), lblNonAscii);
                    fn.BranchIfTrue(fn.Ne(fn.DataLoadU8(preStartBitsTableId.Value, curC), fn.ConstI32(0)), lblStartOk);
                    fn.StoreLocal(locP, fn.Add(curP, fn.ConstI32(1)));
                    fn.Jump(lblLoop);
                    fn.MarkLabel(lblNonAscii);
                    if (pre.StartBits.NonAscii) fn.Jump(lblStartOk);
                    else { fn.StoreLocal(locP, fn.Add(curP, fn.ConstI32(1))); fn.Jump(lblLoop); }
                    fn.MarkLabel(lblAtEnd);
                    if (pre.StartBits.End) fn.Jump(lblStartOk);
                    else fn.Jump(lblDone);
                    fn.MarkLabel(lblStartOk);
                }
                fn.StoreLocal(locCand, curP);
                fn.StoreLocal(locFailAdv, fn.Add(curP, fn.ConstI32(1)));
                fn.MarkLabel(lblGot);
                break;
            }

            case PrefilterKind.LeadingCharClass:
            {
                var cc = pre.CharClass!;
                bool needLoop = pre.HasPrecededBy || leadingWordSkipBmpId.HasValue;
                var lblFind = fn.DefineLabel();
                var locScan = needLoop ? fn.DeclareLocalI32() : locSearchPos;
                if (needLoop) fn.StoreLocal(locScan, fn.LoadLocal(locSearchPos));
                fn.MarkLabel(lblFind);
                var sp = fn.LoadLocal(locScan);
                ValI32 found;
                if (cc.IsAsciiOnly)
                {
                    found = EmitFindAsciiCharClass(fn, cc, bufText, sp, prefilterCcBmpId);
                    var lblNoChar = fn.DefineLabel();
                    var lblGot = fn.DefineLabel();
                    fn.BranchIfTrue(fn.LtS(found, fn.ConstI32(0)), lblNoChar);
                    fn.BranchIfTrue(fn.GtS(fn.Add(found, fn.ConstI32(minLen)), textLen), lblDone);
                    if (leadingWordSkipBmpId.HasValue)
                        EmitVerifyWordBoundaryOrSkip(found, lblFind, locScan);
                    else if (pre.HasPrecededBy)
                        EmitVerifyPrecededOrRetry(found, lblFind, locScan, fn.Add(found, fn.ConstI32(1)));
                    fn.StoreLocal(locCand, found);
                    fn.StoreLocal(locFailAdv, fn.Add(found, fn.ConstI32(1)));
                    fn.Jump(lblGot);

                    fn.MarkLabel(lblNoChar);
                    if (pre.StartBits.End && minLen == 0)
                    {
                        fn.StoreLocal(locCand, textLen);
                        fn.StoreLocal(locFailAdv, fn.Add(textLen, fn.ConstI32(1)));
                    }
                    else
                    {
                        fn.Jump(lblDone);
                    }
                    fn.MarkLabel(lblGot);
                }
                else
                {
                    // cc.AllNonAscii == true: SkipCharBitmapU16(~S) skips every excluded ASCII char
                    // and stops at the exact first char in S OR >= 128 (or textLen if none)!
                    found = fn.SkipCharBitmapU16(bufText, sp, prefilterCcBmpId!.Value);
                    var lblAtEnd = fn.DefineLabel();
                    var lblGot = fn.DefineLabel();
                    fn.BranchIfTrue(fn.GeS(found, textLen), lblAtEnd);
                    fn.BranchIfTrue(fn.GtS(fn.Add(found, fn.ConstI32(minLen)), textLen), lblDone);
                    if (leadingWordSkipBmpId.HasValue)
                        EmitVerifyWordBoundaryOrSkip(found, lblFind, locScan);
                    else if (pre.HasPrecededBy)
                        EmitVerifyPrecededOrRetry(found, lblFind, locScan, fn.Add(found, fn.ConstI32(1)));
                    fn.StoreLocal(locCand, found);
                    fn.StoreLocal(locFailAdv, fn.Add(found, fn.ConstI32(1)));
                    fn.Jump(lblGot);

                    fn.MarkLabel(lblAtEnd);
                    if (pre.StartBits.End && minLen == 0)
                    {
                        fn.StoreLocal(locCand, textLen);
                        fn.StoreLocal(locFailAdv, fn.Add(textLen, fn.ConstI32(1)));
                    }
                    else
                    {
                        fn.Jump(lblDone);
                    }
                    fn.MarkLabel(lblGot);
                }
                break;
            }

            case PrefilterKind.FixedDistanceLiteral:
            {
                string lit = pre.Literal!;
                int dist = pre.FixedOffset;
                var scanStart = fn.Add(fn.LoadLocal(locSearchPos), fn.ConstI32(dist));
                var found = fn.FindCharU16(bufText, scanStart, fn.ConstI32(lit[0]));
                fn.BranchIfTrue(fn.LtS(found, fn.ConstI32(0)), lblDone);
                var cand = fn.Sub(found, fn.ConstI32(dist));
                fn.BranchIfTrue(fn.GtS(fn.Add(cand, fn.ConstI32(minLen)), textLen), lblDone);
                fn.StoreLocal(locCand, cand);
                fn.StoreLocal(locFailAdv, fn.Add(cand, fn.ConstI32(1)));
                break;
            }

            case PrefilterKind.InnerLiteralWithPrefixClass:
            {
                var pClass = pre.PrefixLoopClass!;
                var pClass2 = pre.PrefixLoopClass2;
                int pMin = pre.PrefixLoopMin, pMax = pre.PrefixLoopMax;
                int pMin2 = pre.PrefixLoopMin2, pMax2 = pre.PrefixLoopMax2;
                var innerCc = pre.InnerClass;
                string? lit = pre.Literal;
                var tblId = prefixLoopTableId!.Value;

                var locInnerScan = fn.DeclareLocalI32();
                fn.StoreLocal(locInnerScan, fn.Add(fn.LoadLocal(locSearchPos), fn.ConstI32(pMin + pMin2)));

                var lblFindInner = fn.DefineLabel();
                fn.MarkLabel(lblFindInner);

                ValI32 hit;
                if (innerCc is not null)
                {
                    hit = EmitFindAsciiCharClass(fn, innerCc, bufText, fn.LoadLocal(locInnerScan), prefilterCcBmpId);
                    fn.BranchIfTrue(fn.LtS(hit, fn.ConstI32(0)), lblDone);
                }
                else
                {
                    hit = fn.FindCharU16(bufText, fn.LoadLocal(locInnerScan), fn.ConstI32(lit![0]));
                    fn.BranchIfTrue(fn.LtS(hit, fn.ConstI32(0)), lblDone);

                    if (lit.Length > 1)
                    {
                        var lblLitMatched = fn.DefineLabel();
                        var lblLitMismatch = fn.DefineLabel();
                        if (lit.Length <= 8)
                        {
                            fn.BranchIfTrue(fn.GtS(fn.Add(hit, fn.ConstI32(lit.Length)), textLen), lblDone);
                            var litWin = fn.CheckBufWindow(bufText, fn.Shl(hit, fn.ConstI32(1)), lit.Length * 2);
                            EmitWindowLiteralCheck(fn, litWin, 0, lit, lblLitMismatch);
                            fn.Jump(lblLitMatched);
                        }
                        else
                        {
                            var litOk = fn.MatchBytes(bufText, fn.Shl(hit, fn.ConstI32(1)), prefilterLitId!.Value, fn.ConstI32(0), fn.ConstI32(lit.Length * 2));
                            fn.BranchIfTrue(litOk, lblLitMatched);
                        }
                        fn.MarkLabel(lblLitMismatch);
                        fn.StoreLocal(locInnerScan, fn.Add(hit, fn.ConstI32(1)));
                        fn.Jump(lblFindInner);
                        fn.MarkLabel(lblLitMatched);
                    }
                }

                var locBack = fn.DeclareLocalI32();
                var locMinBackPos = fn.DeclareLocalI32();
                var sp = fn.LoadLocal(locSearchPos);

                void EmitWalkBackOverClass(SimdScanners.CompiledCharClass walkCc, DataId walkTblId, LocalI32 curLoc, LocalI32 floorLoc)
                {
                    var lblWalk = fn.DefineLabel();
                    var lblWalkDone = fn.DefineLabel();
                    fn.MarkLabel(lblWalk);
                    var curB = fn.LoadLocal(curLoc);
                    fn.BranchIfTrue(fn.LeS(curB, fn.LoadLocal(floorLoc)), lblWalkDone);
                    var prevC = fn.BufLoadU16(bufText, fn.Shl(fn.Sub(curB, fn.ConstI32(1)), fn.ConstI32(1)));
                    if (walkCc.IsAsciiOnly)
                    {
                        fn.BranchIfTrue(fn.GeS(prevC, fn.ConstI32(128)), lblWalkDone);
                    }
                    else
                    {
                        fn.BranchIfTrue(fn.GeS(prevC, fn.ConstI32(128)), lblFallbackToVm);
                    }
                    fn.BranchIfFalse(fn.DataLoadU8(walkTblId, prevC), lblWalkDone);
                    fn.StoreLocal(curLoc, fn.Sub(curB, fn.ConstI32(1)));
                    fn.Jump(lblWalk);
                    fn.MarkLabel(lblWalkDone);
                }

                ValI32 anchorPos;
                if (pClass2 is not null)
                {
                    var locMid = fn.DeclareLocalI32();
                    fn.StoreLocal(locMid, hit);
                    var spPlusPMin = fn.Add(sp, fn.ConstI32(pMin));
                    if (pMax2 < int.MaxValue)
                    {
                        var minMid2 = fn.Sub(hit, fn.ConstI32(pMax2));
                        fn.StoreLocal(locMinBackPos, fn.Select(fn.GtS(minMid2, spPlusPMin), minMid2, spPlusPMin));
                    }
                    else
                    {
                        fn.StoreLocal(locMinBackPos, spPlusPMin);
                    }
                    EmitWalkBackOverClass(pClass2, prefixLoopTable2Id!.Value, locMid, locMinBackPos);
                    var midVal = fn.LoadLocal(locMid);
                    fn.If(fn.LtS(fn.Sub(hit, midVal), fn.ConstI32(pMin2)), () =>
                    {
                        fn.StoreLocal(locInnerScan, fn.Add(hit, fn.ConstI32(1)));
                        fn.Jump(lblFindInner);
                    });

                    fn.StoreLocal(locBack, midVal);
                    if (pMax < int.MaxValue)
                    {
                        var minS1 = fn.Sub(midVal, fn.ConstI32(pMax));
                        fn.StoreLocal(locMinBackPos, fn.Select(fn.GtS(minS1, sp), minS1, sp));
                    }
                    else
                    {
                        fn.StoreLocal(locMinBackPos, sp);
                    }
                    EmitWalkBackOverClass(pClass, tblId, locBack, locMinBackPos);
                    anchorPos = midVal;
                }
                else
                {
                    fn.StoreLocal(locBack, hit);
                    if (pMax < int.MaxValue)
                    {
                        var minS1 = fn.Sub(hit, fn.ConstI32(pMax));
                        fn.StoreLocal(locMinBackPos, fn.Select(fn.GtS(minS1, sp), minS1, sp));
                    }
                    else
                    {
                        fn.StoreLocal(locMinBackPos, sp);
                    }
                    EmitWalkBackOverClass(pClass, tblId, locBack, locMinBackPos);
                    anchorPos = hit;
                }

                fn.If(fn.LtS(fn.Sub(anchorPos, fn.LoadLocal(locBack)), fn.ConstI32(pMin)), () =>
                {
                    fn.StoreLocal(locInnerScan, fn.Add(hit, fn.ConstI32(1)));
                    fn.Jump(lblFindInner);
                });

                if (pClass2 is null && pre.PrefixRequiresLineStart)
                {
                    var curB = fn.LoadLocal(locBack);
                    fn.If(fn.LtS(curB, hit), () =>
                    {
                        fn.If(fn.GtS(curB, fn.ConstI32(0)), () =>
                        {
                            var prevC = fn.BufLoadU16(bufText, fn.Shl(fn.Sub(curB, fn.ConstI32(1)), fn.ConstI32(1)));
                            fn.If(fn.Ne(prevC, fn.ConstI32('\n')), () => fn.StoreLocal(locBack, hit));
                        });
                    });
                }
                else if (preStartBitsTableId.HasValue)
                {
                    var lblTrim = fn.DefineLabel();
                    var lblTrimDone = fn.DefineLabel();
                    fn.MarkLabel(lblTrim);
                    var curB = fn.LoadLocal(locBack);
                    fn.BranchIfTrue(fn.GeS(curB, anchorPos), lblTrimDone);
                    var cB = fn.BufLoadU16(bufText, fn.Shl(curB, fn.ConstI32(1)));
                    if (pre.StartBits.NonAscii)
                        fn.BranchIfTrue(fn.GeS(cB, fn.ConstI32(128)), lblTrimDone);
                    else
                        fn.BranchIfTrue(fn.GeS(cB, fn.ConstI32(128)), lblFallbackToVm);
                    fn.BranchIfTrue(fn.Ne(fn.DataLoadU8(preStartBitsTableId.Value, cB), fn.ConstI32(0)), lblTrimDone);
                    fn.StoreLocal(locBack, fn.Add(curB, fn.ConstI32(1)));
                    fn.Jump(lblTrim);
                    fn.MarkLabel(lblTrimDone);
                }

                if (pMin > 0)
                {
                    fn.If(fn.LtS(fn.Sub(anchorPos, fn.LoadLocal(locBack)), fn.ConstI32(pMin)), () =>
                    {
                        fn.StoreLocal(locInnerScan, fn.Add(hit, fn.ConstI32(1)));
                        fn.Jump(lblFindInner);
                    });
                }

                var finalCand = fn.LoadLocal(locBack);
                fn.BranchIfTrue(fn.GtS(fn.Add(finalCand, fn.ConstI32(minLen)), textLen), lblDone);
                fn.StoreLocal(locCand, finalCand);
                if (pre.SkipPastInnerLiteralOnFail)
                    fn.StoreLocal(locFailAdv, fn.Add(hit, fn.ConstI32(1)));
                else
                    fn.StoreLocal(locFailAdv, fn.Add(finalCand, fn.ConstI32(1)));
                break;
            }

            case PrefilterKind.BoundedInnerLiteral:
            {
                string lit = pre.Literal!;
                int minBack = pre.MinBack;
                int maxBack = pre.MaxBack;
                var sp = fn.LoadLocal(locSearchPos);
                var locInnerScan = fn.DeclareLocalI32();
                fn.StoreLocal(locInnerScan, fn.Add(sp, fn.ConstI32(minBack)));

                var lblFindBounded = fn.DefineLabel();
                fn.MarkLabel(lblFindBounded);
                var hit = fn.FindCharU16(bufText, fn.LoadLocal(locInnerScan), fn.ConstI32(lit[0]));
                fn.BranchIfTrue(fn.LtS(hit, fn.ConstI32(0)), lblDone);

                if (lit.Length > 1)
                {
                    var lblOk = fn.DefineLabel();
                    var lblMismatch = fn.DefineLabel();
                    if (lit.Length <= 8)
                    {
                        fn.BranchIfTrue(fn.GtS(fn.Add(hit, fn.ConstI32(lit.Length)), textLen), lblDone);
                        var win = fn.CheckBufWindow(bufText, fn.Shl(hit, fn.ConstI32(1)), lit.Length * 2);
                        EmitWindowLiteralCheck(fn, win, 0, lit, lblMismatch);
                        fn.Jump(lblOk);
                    }
                    else
                    {
                        var ok = fn.MatchBytes(bufText, fn.Shl(hit, fn.ConstI32(1)), prefilterLitId!.Value, fn.ConstI32(0), fn.ConstI32(lit.Length * 2));
                        fn.BranchIfTrue(ok, lblOk);
                    }
                    fn.MarkLabel(lblMismatch);
                    fn.StoreLocal(locInnerScan, fn.Add(hit, fn.ConstI32(1)));
                    fn.Jump(lblFindBounded);
                    fn.MarkLabel(lblOk);
                }

                var cand = fn.Sub(hit, fn.ConstI32(maxBack));
                var cFinal = fn.Select(fn.GtS(cand, sp), cand, sp);
                fn.BranchIfTrue(fn.GtS(fn.Add(cFinal, fn.ConstI32(minLen)), textLen), lblDone);
                fn.StoreLocal(locCand, cFinal);
                fn.StoreLocal(locFailAdv, fn.Add(cFinal, fn.ConstI32(1)));
                break;
            }
        }
    }

    private static ValI32 EmitFindAsciiCharClass(
        IrFunctionBuilder fn,
        SimdScanners.CompiledCharClass cc,
        BufferId bufText,
        ValI32 startPos,
        DataId? bitmapDataId)
    {
        if (cc.FastKind == SimdScanners.CharClassFastKind.SingleChar)
            return fn.FindCharU16(bufText, startPos, fn.ConstI32(cc.C0));
        if (cc.FastKind == SimdScanners.CharClassFastKind.SingleRange)
            return fn.FindCharRangeU16(bufText, startPos, fn.ConstI32(cc.C0), fn.ConstI32(cc.C1));
        return fn.FindCharBitmapU16(bufText, startPos, bitmapDataId!.Value);
    }

    private readonly struct FusedQuotedLoop
    {
        public readonly int HeadIdx;
        public readonly int EndIdx;
        public readonly int Cc0Idx;
        public readonly int EscChar;
        public readonly OpCode SecondOp;
        public readonly int SecondCcIdx;
        public readonly int CapIndex;
        public readonly int Min;
        public readonly bool IsLoopInitForm;

        public FusedQuotedLoop(int headIdx, int endIdx, int cc0Idx, int escChar, OpCode secondOp, int secondCcIdx, int capIndex, int min, bool isLoopInitForm)
        {
            HeadIdx = headIdx;
            EndIdx = endIdx;
            Cc0Idx = cc0Idx;
            EscChar = escChar;
            SecondOp = secondOp;
            SecondCcIdx = secondCcIdx;
            CapIndex = capIndex;
            Min = min;
            IsLoopInitForm = isLoopInitForm;
        }
    }

    private readonly struct FusedLiteralTrie
    {
        public readonly int HeadIdx;
        public readonly int EndIdx;
        public readonly int JoinIdx;
        public readonly string[] Literals;
        public readonly bool AsciiIgnoreCase;

        public FusedLiteralTrie(int headIdx, int endIdx, int joinIdx, string[] literals, bool asciiIgnoreCase)
        {
            HeadIdx = headIdx;
            EndIdx = endIdx;
            JoinIdx = joinIdx;
            Literals = literals;
            AsciiIgnoreCase = asciiIgnoreCase;
        }
    }

    private static bool IsAsciiLetterChar(int ch) => (uint)((ch | 0x20) - 'a') < 26u;

    private static bool HasAsciiLetterStr(string s)
    {
        for (int i = 0; i < s.Length; i++)
            if (IsAsciiLetterChar(s[i])) return true;
        return false;
    }

    private static bool HasExternalJumpInto(
        BytecodeProgram program,
        int[] code,
        List<int> opOffsets,
        Dictionary<int, int> ipToIndex,
        int headIdx,
        int endIdx)
    {
        bool HitsInterior(int targetIp) =>
            ipToIndex.TryGetValue(targetIp, out int tIdx) && tIdx > headIdx && tIdx <= endIdx;

        for (int j = 0; j < opOffsets.Count; j++)
        {
            if (j >= headIdx && j <= endIdx) continue;
            int ip = opOffsets[j];
            var op = (OpCode)code[ip];
            switch (op)
            {
                case OpCode.Jump:
                case OpCode.JumpBack:
                    if (HitsInterior(code[ip + 1])) return true;
                    break;
                case OpCode.Split:
                case OpCode.SplitLazy:
                case OpCode.Alt:
                    if (HitsInterior(code[ip + 1]) || HitsInterior(code[ip + 2])) return true;
                    break;
                case OpCode.AltSwitch:
                {
                    int[] tbl = program.AltSwitches[code[ip + 1]];
                    for (int k = 0; k < tbl.Length; k++)
                        if (tbl[k] >= 0 && HitsInterior(tbl[k])) return true;
                    break;
                }
                case OpCode.LoopHead:
                    if (HitsInterior(code[ip + 5])) return true;
                    break;
                case OpCode.LoopTail:
                    if (HitsInterior(code[ip + 2]) || HitsInterior(code[ip + 3])) return true;
                    break;
                case OpCode.LookStart:
                    if (HitsInterior(code[ip + 3])) return true;
                    break;
                case OpCode.CondStart:
                    if (HitsInterior(code[ip + 2])) return true;
                    break;
                case OpCode.CondRef:
                    if (HitsInterior(code[ip + 1])) return true;
                    break;
            }
        }
        return false;
    }

    private static bool CollectBytecodeLiteralTrie(
        BytecodeProgram program,
        int[] code,
        List<int> opOffsets,
        Dictionary<int, int> ipToIndex,
        int curIdx,
        int joinIdx,
        string prefix,
        List<string> output,
        ref bool? icMode,
        int maxLiterals,
        int depth)
    {
        if (depth > 32 || output.Count >= maxLiterals) return false;

        while (curIdx < joinIdx)
        {
            int ip = opOffsets[curIdx];
            var op = (OpCode)code[ip];
            switch (op)
            {
                case OpCode.AltSwitch:
                {
                    int[] tbl = program.AltSwitches[code[ip + 1]];
                    for (int k = 0; k < tbl.Length; k++)
                    {
                        if (tbl[k] >= 0)
                        {
                            if (!ipToIndex.TryGetValue(tbl[k], out int tIdx) || tIdx <= curIdx || tIdx > joinIdx)
                                return false;
                        }
                    }
                    curIdx++;
                    break;
                }

                case OpCode.Alt:
                {
                    int b1 = code[ip + 1];
                    int b2 = code[ip + 2];
                    if (b1 <= ip || b2 <= ip) return false;
                    if (!ipToIndex.TryGetValue(b1, out int idx1) || !ipToIndex.TryGetValue(b2, out int idx2)) return false;
                    if (idx1 > joinIdx || idx2 > joinIdx) return false;
                    if (!CollectBytecodeLiteralTrie(program, code, opOffsets, ipToIndex, idx1, joinIdx, prefix, output, ref icMode, maxLiterals, depth + 1))
                        return false;
                    return CollectBytecodeLiteralTrie(program, code, opOffsets, ipToIndex, idx2, joinIdx, prefix, output, ref icMode, maxLiterals, depth + 1);
                }

                case OpCode.Jump:
                {
                    int tgt = code[ip + 1];
                    if (tgt <= ip || !ipToIndex.TryGetValue(tgt, out int tgtIdx) || tgtIdx > joinIdx) return false;
                    curIdx = tgtIdx;
                    break;
                }

                case OpCode.MatchChar:
                {
                    int ch = code[ip + 1];
                    if ((uint)ch >= 128u) return false;
                    if (IsAsciiLetterChar(ch))
                    {
                        if (icMode == true) return false;
                        icMode = false;
                    }
                    prefix = prefix.Length == 0 ? ((char)ch).ToString() : prefix + (char)ch;
                    if (prefix.Length > 32) return false;
                    curIdx++;
                    break;
                }

                case OpCode.MatchCharIC2:
                {
                    int c0 = code[ip + 1];
                    int c1 = code[ip + 2];
                    if ((uint)c0 >= 128u || (uint)c1 >= 128u || !IsAsciiLetterChar(c0) || (c0 ^ 0x20) != c1)
                        return false;
                    if (icMode == false) return false;
                    icMode = true;
                    char low = (char)(c0 | 0x20);
                    prefix = prefix.Length == 0 ? low.ToString() : prefix + low;
                    if (prefix.Length > 32) return false;
                    curIdx++;
                    break;
                }

                case OpCode.MatchLiteral:
                {
                    string lit = program.Literals[code[ip + 1]];
                    if (!IsAllAscii(lit)) return false;
                    if (HasAsciiLetterStr(lit))
                    {
                        if (icMode == true) return false;
                        icMode = false;
                    }
                    prefix = prefix.Length == 0 ? lit : prefix + lit;
                    if (prefix.Length > 32) return false;
                    curIdx++;
                    break;
                }

                case OpCode.MatchLiteralAsciiIC:
                {
                    var ic = program.AsciiIcLiterals[code[ip + 1]];
                    if (ic.Length == 0) return false;
                    if (icMode == false) return false;
                    icMode = true;
                    string s = new string(ic.Lowered);
                    prefix = prefix.Length == 0 ? s : prefix + s;
                    if (prefix.Length > 32) return false;
                    curIdx++;
                    break;
                }

                case OpCode.AtomicLoopGeneral:
                case OpCode.GreedyLoopGeneral:
                {
                    int kind = code[ip + 1];
                    int arg = code[ip + 2];
                    int min = code[ip + 3];
                    int max = code[ip + 4];
                    if (kind != LoopItemKind.Char || (uint)arg >= 128u || min != 0 || max != 1)
                        return false;
                    if (IsAsciiLetterChar(arg))
                    {
                        if (icMode == true) return false;
                        icMode = false;
                    }
                    string withChar = prefix.Length == 0 ? ((char)arg).ToString() : prefix + (char)arg;
                    if (withChar.Length > 32) return false;
                    if (!CollectBytecodeLiteralTrie(program, code, opOffsets, ipToIndex, curIdx + 1, joinIdx, withChar, output, ref icMode, maxLiterals, depth + 1))
                        return false;
                    return CollectBytecodeLiteralTrie(program, code, opOffsets, ipToIndex, curIdx + 1, joinIdx, prefix, output, ref icMode, maxLiterals, depth + 1);
                }

                case OpCode.AtomicLoopBmp:
                case OpCode.GreedyLoopBmp:
                {
                    var cc = program.CharClasses[code[ip + 1]];
                    int min = code[ip + 2];
                    int max = code[ip + 3];
                    if (min != 0 || max != 1 || cc.FastKind != SimdScanners.CharClassFastKind.SingleChar || (uint)cc.C0 >= 128u)
                        return false;
                    int ch = cc.C0;
                    if (IsAsciiLetterChar(ch))
                    {
                        if (icMode == true) return false;
                        icMode = false;
                    }
                    string withChar = prefix.Length == 0 ? ((char)ch).ToString() : prefix + (char)ch;
                    if (withChar.Length > 32) return false;
                    if (!CollectBytecodeLiteralTrie(program, code, opOffsets, ipToIndex, curIdx + 1, joinIdx, withChar, output, ref icMode, maxLiterals, depth + 1))
                        return false;
                    return CollectBytecodeLiteralTrie(program, code, opOffsets, ipToIndex, curIdx + 1, joinIdx, prefix, output, ref icMode, maxLiterals, depth + 1);
                }

                default:
                    return false;
            }
        }

        if (curIdx != joinIdx || prefix.Length == 0 || prefix.Length > 32)
            return false;

        output.Add(prefix);
        return true;
    }

    private static Dictionary<int, FusedLiteralTrie>? DetectFusedLiteralTries(
        BytecodeProgram program,
        int[] code,
        List<int> opOffsets,
        Dictionary<int, int> ipToIndex,
        Dictionary<int, FusedQuotedLoop>? fusedQuotedLoops)
    {
        Dictionary<int, FusedLiteralTrie>? result = null;
        int opCount = opOffsets.Count;

        for (int headIdx = 0; headIdx + 2 < opCount; headIdx++)
        {
            if (fusedQuotedLoops is not null)
            {
                bool inQuoted = false;
                foreach (var fq in fusedQuotedLoops.Values)
                {
                    if (headIdx >= fq.HeadIdx && headIdx <= fq.EndIdx) { inQuoted = true; break; }
                }
                if (inQuoted) continue;
            }

            int headIp = opOffsets[headIdx];
            var headOp = (OpCode)code[headIp];
            int firstAltIdx;
            if (headOp == OpCode.AltSwitch)
            {
                firstAltIdx = headIdx + 1;
                if (firstAltIdx >= opCount || (OpCode)code[opOffsets[firstAltIdx]] != OpCode.Alt)
                    continue;
            }
            else if (headOp == OpCode.Alt)
            {
                firstAltIdx = headIdx;
            }
            else
            {
                continue;
            }

            int firstAltIp = opOffsets[firstAltIdx];
            int firstBranchIp = code[firstAltIp + 1];
            int secondBranchIp = code[firstAltIp + 2];
            if (firstBranchIp != opOffsets[firstAltIdx + 1]) continue;
            if (!ipToIndex.TryGetValue(secondBranchIp, out int secondIdx) || secondIdx <= firstAltIdx + 1) continue;

            // BytecodeCompiler.EmitAlternative emits `Jump afterAlt` immediately before secondBranchIp.
            int prevIp = opOffsets[secondIdx - 1];
            if ((OpCode)code[prevIp] != OpCode.Jump) continue;
            int joinIp = code[prevIp + 1];
            if (!ipToIndex.TryGetValue(joinIp, out int joinIdx) || joinIdx <= secondIdx) continue;
            int endIdx = joinIdx - 1;

            // Ensure no overlap with any fused quoted loop inside [headIdx..endIdx]
            if (fusedQuotedLoops is not null)
            {
                bool overlapsQuoted = false;
                foreach (var fq in fusedQuotedLoops.Values)
                {
                    if (fq.HeadIdx <= endIdx && fq.EndIdx >= headIdx) { overlapsQuoted = true; break; }
                }
                if (overlapsQuoted) continue;
            }

            // Validate top-level AltSwitch targets all land in (headIdx..endIdx]
            if (headOp == OpCode.AltSwitch)
            {
                int[] tbl = program.AltSwitches[code[headIp + 1]];
                bool swValid = true;
                for (int k = 0; k < tbl.Length; k++)
                {
                    if (tbl[k] >= 0 && (!ipToIndex.TryGetValue(tbl[k], out int tIdx) || tIdx <= headIdx || tIdx > endIdx))
                    {
                        swValid = false;
                        break;
                    }
                }
                if (!swValid) continue;
            }

            var rawLiterals = new List<string>(16);
            bool? icMode = null;
            if (!CollectBytecodeLiteralTrie(program, code, opOffsets, ipToIndex, firstAltIdx, joinIdx, "", rawLiterals, ref icMode, maxLiterals: 128, depth: 0))
                continue;

            bool asciiIc = icMode == true;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var unique = new List<string>(rawLiterals.Count);
            for (int i = 0; i < rawLiterals.Count; i++)
            {
                string s = asciiIc ? rawLiterals[i].ToLowerInvariant() : rawLiterals[i];
                if (seen.Add(s)) unique.Add(s);
            }
            if (unique.Count < 2) continue;

            // Strictly prefix-free check: in sorted order, any prefix pair must be adjacent.
            // Guarantees zero backtracking and exact Oniguruma left-to-right semantics!
            var sorted = unique.ToArray();
            Array.Sort(sorted, StringComparer.Ordinal);
            bool prefixFree = true;
            for (int i = 0; i + 1 < sorted.Length; i++)
            {
                if (sorted[i + 1].StartsWith(sorted[i], StringComparison.Ordinal))
                {
                    prefixFree = false;
                    break;
                }
            }
            if (!prefixFree) continue;

            if (HasExternalJumpInto(program, code, opOffsets, ipToIndex, headIdx, endIdx))
                continue;

            result ??= new Dictionary<int, FusedLiteralTrie>(2);
            result[headIdx] = new FusedLiteralTrie(headIdx, endIdx, joinIdx, sorted, asciiIc);
            headIdx = endIdx;
        }

        return result;
    }

    private static void EmitTrieLitCompare(
        IrFunctionBuilder fn,
        BufferId bufText,
        ValI32 textLen,
        ValI32 posAt,
        string lit,
        bool asciiIc,
        IrLabel failLbl)
    {
        if (lit.Length == 0) return;

        fn.BranchIfTrue(fn.GtS(fn.Add(posAt, fn.ConstI32(lit.Length)), textLen), failLbl);

        if (lit.Length == 1)
        {
            var c = fn.BufLoadU16(bufText, fn.Shl(posAt, fn.ConstI32(1)));
            char ch = lit[0];
            if (asciiIc && IsAsciiLetterChar(ch))
                fn.BranchIfTrue(fn.Ne(fn.Or(c, fn.ConstI32(0x20)), fn.ConstI32(ch | 0x20)), failLbl);
            else
                fn.BranchIfTrue(fn.Ne(c, fn.ConstI32(ch)), failLbl);
            return;
        }

        int offset = 0;
        while (offset < lit.Length)
        {
            int chunkLen = Math.Min(8, lit.Length - offset);
            var chunkPos = offset == 0 ? posAt : fn.Add(posAt, fn.ConstI32(offset));
            var win = fn.CheckBufWindow(bufText, fn.Shl(chunkPos, fn.ConstI32(1)), chunkLen * 2);
            if (!asciiIc)
            {
                string sub = offset == 0 && chunkLen == lit.Length ? lit : lit.Substring(offset, chunkLen);
                EmitWindowLiteralCheck(fn, win, 0, sub, failLbl);
            }
            else
            {
                int p = 0;
                while (p + 4 <= chunkLen)
                {
                    long mask64 = 0, low64 = 0;
                    for (int k = 0; k < 4; k++)
                    {
                        char ch = lit[offset + p + k];
                        long m = IsAsciiLetterChar(ch) ? 0x20L : 0L;
                        long lo = ch | m;
                        mask64 |= m << (k * 16);
                        low64 |= lo << (k * 16);
                    }
                    var v64 = fn.WindowLoadI64(win, p * 2);
                    var folded = mask64 != 0 ? fn.Or(v64, fn.ConstI64(mask64)) : v64;
                    fn.BranchIfTrue(fn.Ne(folded, fn.ConstI64(low64)), failLbl);
                    p += 4;
                }
                while (p + 2 <= chunkLen)
                {
                    int mask32 = 0, low32 = 0;
                    for (int k = 0; k < 2; k++)
                    {
                        char ch = lit[offset + p + k];
                        int m = IsAsciiLetterChar(ch) ? 0x20 : 0;
                        int lo = ch | m;
                        mask32 |= m << (k * 16);
                        low32 |= lo << (k * 16);
                    }
                    var v32 = fn.WindowLoadI32(win, p * 2);
                    var folded = mask32 != 0 ? fn.Or(v32, fn.ConstI32(mask32)) : v32;
                    fn.BranchIfTrue(fn.Ne(folded, fn.ConstI32(low32)), failLbl);
                    p += 2;
                }
                if (p < chunkLen)
                {
                    char ch = lit[offset + p];
                    var v16 = fn.WindowLoadU16(win, p * 2);
                    if (IsAsciiLetterChar(ch))
                        fn.BranchIfTrue(fn.Ne(fn.Or(v16, fn.ConstI32(0x20)), fn.ConstI32(ch | 0x20)), failLbl);
                    else
                        fn.BranchIfTrue(fn.Ne(v16, fn.ConstI32(ch)), failLbl);
                }
            }
            offset += chunkLen;
        }
    }

    private static void EmitFusedLiteralTrie(
        IrModuleBuilder mb,
        IrFunctionBuilder fn,
        BufferId bufText,
        ValI32 textLen,
        LocalI32 locPos,
        FusedLiteralTrie trie,
        IrLabel failLbl,
        IrLabel doneLbl)
    {
        var locBase = fn.DeclareLocalI32();
        fn.StoreLocal(locBase, fn.LoadLocal(locPos));

        void EmitNode(List<string> group, int depth)
        {
            if (group.Count == 1)
            {
                string s = group[0];
                int rem = s.Length - depth;
                if (rem > 0)
                {
                    var p = depth == 0 ? fn.LoadLocal(locBase) : fn.Add(fn.LoadLocal(locBase), fn.ConstI32(depth));
                    EmitTrieLitCompare(fn, bufText, textLen, p, s.Substring(depth), trie.AsciiIgnoreCase, failLbl);
                }
                fn.StoreLocal(locPos, fn.Add(fn.LoadLocal(locBase), fn.ConstI32(s.Length)));
                fn.Jump(doneLbl);
                return;
            }

            // Factor longest common prefix shared by all strings in this bucket
            int lcp = 0;
            string first = group[0];
            while (depth + lcp < first.Length)
            {
                char expected = first[depth + lcp];
                bool allMatch = true;
                for (int i = 1; i < group.Count; i++)
                {
                    if (depth + lcp >= group[i].Length || group[i][depth + lcp] != expected)
                    {
                        allMatch = false;
                        break;
                    }
                }
                if (!allMatch) break;
                lcp++;
            }

            if (lcp > 0)
            {
                var p = depth == 0 ? fn.LoadLocal(locBase) : fn.Add(fn.LoadLocal(locBase), fn.ConstI32(depth));
                EmitTrieLitCompare(fn, bufText, textLen, p, first.Substring(depth, lcp), trie.AsciiIgnoreCase, failLbl);
                EmitNode(group, depth + lcp);
                return;
            }

            // Partition sorted group by character at `depth`
            var buckets = new List<(int Key, List<string> Items)>(8);
            bool allLetters = true;
            for (int i = 0; i < group.Count; i++)
            {
                int key = group[i][depth];
                if (!IsAsciiLetterChar(key)) allLetters = false;
                if (buckets.Count > 0 && buckets[^1].Key == key)
                    buckets[^1].Items.Add(group[i]);
                else
                    buckets.Add((key, new List<string>(4) { group[i] }));
            }

            var posVal = depth == 0 ? fn.LoadLocal(locBase) : fn.Add(fn.LoadLocal(locBase), fn.ConstI32(depth));
            fn.BranchIfTrue(fn.GeS(posVal, textLen), failLbl);
            var ch = fn.BufLoadU16(bufText, fn.Shl(posVal, fn.ConstI32(1)));
            if (trie.AsciiIgnoreCase)
            {
                if (allLetters)
                    ch = fn.Or(ch, fn.ConstI32(0x20));
                else
                    ch = fn.Select(fn.LtU(fn.Sub(ch, fn.ConstI32('A')), fn.ConstI32(26)), fn.Or(ch, fn.ConstI32(0x20)), ch);
            }

            var bucketLabels = new IrLabel[buckets.Count];
            for (int b = 0; b < buckets.Count; b++)
                bucketLabels[b] = fn.DefineLabel();

            if (buckets.Count <= 4)
            {
                for (int b = 0; b < buckets.Count; b++)
                    fn.BranchIfTrue(fn.Eq(ch, fn.ConstI32(buckets[b].Key)), bucketLabels[b]);
                fn.Jump(failLbl);
            }
            else
            {
                int minKey = buckets[0].Key;
                int maxKey = buckets[^1].Key;
                int span = maxKey - minKey + 1;
                Span<byte> map = stackalloc byte[span];
                map.Fill(255);
                for (int b = 0; b < buckets.Count; b++)
                    map[buckets[b].Key - minKey] = (byte)b;
                var tblId = mb.AddConstData(map);

                var idxVal = minKey == 0 ? ch : fn.Sub(ch, fn.ConstI32(minKey));
                fn.BranchIfTrue(fn.GeU(idxVal, fn.ConstI32(span)), failLbl);
                var caseId = fn.DataLoadU8(tblId, idxVal);
                fn.Switch(caseId, failLbl, bucketLabels);
            }

            for (int b = 0; b < buckets.Count; b++)
            {
                fn.MarkLabel(bucketLabels[b]);
                EmitNode(buckets[b].Items, depth + 1);
            }
        }

        EmitNode(new List<string>(trie.Literals), 0);
    }

    private static Dictionary<int, FusedQuotedLoop>? DetectFusedQuotedLoops(
        BytecodeProgram program,
        int[] code,
        List<int> opOffsets,
        Dictionary<int, int> ipToIndex)
    {
        Dictionary<int, FusedQuotedLoop>? result = null;
        int opCount = opOffsets.Count;

        for (int headIdx = 0; headIdx + 4 < opCount; headIdx++)
        {
            int headIp = opOffsets[headIdx];
            var headOp = (OpCode)code[headIp];

            int bodyStartIdx;
            int endIdx;
            int exitIdx;
            int min = 0;
            bool isLoopInitForm = false;

            if (headOp == OpCode.LoopInit)
            {
                if (headIdx + 6 >= opCount) continue;
                int loopReg = code[headIp + 1];
                int lhIp = opOffsets[headIdx + 1];
                if ((OpCode)code[lhIp] != OpCode.LoopHead) continue;
                if (code[lhIp + 1] != loopReg) continue;
                min = code[lhIp + 2];
                int max = code[lhIp + 3];
                int lazy = code[lhIp + 4];
                int exitIp = code[lhIp + 5];
                if (min < 0 || min > 1 || max != int.MaxValue || lazy != 0) continue;

                int leIp = opOffsets[headIdx + 2];
                if ((OpCode)code[leIp] != OpCode.LoopEnter || code[leIp + 1] != loopReg || code[leIp + 3] >= 0) continue;

                if (!ipToIndex.TryGetValue(exitIp, out exitIdx) || exitIdx <= headIdx + 5) continue;
                endIdx = exitIdx - 1;
                int tailIp = opOffsets[endIdx];
                if ((OpCode)code[tailIp] != OpCode.LoopTail
                    || code[tailIp + 1] != loopReg
                    || code[tailIp + 2] != lhIp
                    || code[tailIp + 5] >= 0)
                    continue;

                bodyStartIdx = headIdx + 3;
                isLoopInitForm = true;
            }
            else if (headOp == OpCode.Alt)
            {
                int bodyIp = code[headIp + 1];
                int exitIp = code[headIp + 2];
                if (bodyIp != opOffsets[headIdx + 1]) continue;
                if (!ipToIndex.TryGetValue(exitIp, out exitIdx) || exitIdx <= headIdx + 3) continue;

                endIdx = exitIdx - 1;
                int jumpBackIp = opOffsets[endIdx];
                if ((OpCode)code[jumpBackIp] != OpCode.JumpBack || code[jumpBackIp + 1] != headIp) continue;
                bodyStartIdx = headIdx + 1;
            }
            else
            {
                continue;
            }

            // Optional SaveOpen(cap) ... SaveClose(cap)
            int cur = bodyStartIdx;
            int afterAltIdx = endIdx;
            int capIndex = 0;
            if ((OpCode)code[opOffsets[cur]] == OpCode.SaveOpen)
            {
                capIndex = code[opOffsets[cur] + 1];
                if (afterAltIdx - 1 <= cur) continue;
                int closeIp = opOffsets[afterAltIdx - 1];
                if ((OpCode)code[closeIp] != OpCode.SaveClose || code[closeIp + 1] != capIndex) continue;
                cur++;
                afterAltIdx--;
            }

            // Inner Alt(b0Ip, b1Ip, _, _)
            int innerIp = opOffsets[cur];
            if ((OpCode)code[innerIp] != OpCode.Alt) continue;
            int b0Ip = code[innerIp + 1];
            int b1Ip = code[innerIp + 2];
            if (!ipToIndex.TryGetValue(b0Ip, out int b0Idx) || b0Idx != cur + 1) continue;
            if (!ipToIndex.TryGetValue(b1Ip, out int b1Idx) || b1Idx <= b0Idx || b1Idx >= afterAltIdx) continue;

            int afterAltIp = opOffsets[afterAltIdx];
            // Branch 0 must end with Jump(afterAltIp)
            int b0JumpIdx = b1Idx - 1;
            int b0JumpIp = opOffsets[b0JumpIdx];
            if ((OpCode)code[b0JumpIp] != OpCode.Jump || code[b0JumpIp + 1] != afterAltIp) continue;

            int b0Len = b0JumpIdx - b0Idx;
            int b1Len = afterAltIdx - b1Idx;

            int cc0Idx = -1;
            int escChar = -1;
            OpCode secondOp = default;
            int secondCcIdx = -1;

            bool TryMatchSingleClass(int opIdx, out int ccIdx)
            {
                ccIdx = -1;
                int oip = opOffsets[opIdx];
                var o = (OpCode)code[oip];
                if (o is OpCode.MatchCharClass or OpCode.MatchCharClassBmp)
                {
                    ccIdx = code[oip + 1];
                    return true;
                }
                return false;
            }

            bool TryMatchEscapePair(int firstOpIdx, out int esc, out OpCode secOp, out int secCc)
            {
                esc = -1;
                secOp = default;
                secCc = -1;
                int ip1 = opOffsets[firstOpIdx];
                var o1 = (OpCode)code[ip1];
                if (o1 == OpCode.MatchChar)
                {
                    int c = code[ip1 + 1];
                    if (c >= 128) return false;
                    esc = c;
                }
                else if (o1 == OpCode.MatchCharClassBmp)
                {
                    var cc1 = program.CharClasses[code[ip1 + 1]];
                    if (cc1.FastKind != SimdScanners.CharClassFastKind.SingleChar || cc1.C0 >= 128) return false;
                    esc = cc1.C0;
                }
                else
                {
                    return false;
                }

                int ip2 = opOffsets[firstOpIdx + 1];
                var o2 = (OpCode)code[ip2];
                if (o2 is OpCode.MatchAny or OpCode.MatchAnyNL)
                {
                    secOp = o2;
                    return true;
                }
                if (o2 is OpCode.MatchCharClass or OpCode.MatchCharClassBmp)
                {
                    secOp = o2;
                    secCc = code[ip2 + 1];
                    return true;
                }
                return false;
            }

            bool matchedBranches = false;
            if (b0Len == 1 && b1Len == 2 && TryMatchSingleClass(b0Idx, out cc0Idx) && TryMatchEscapePair(b1Idx, out escChar, out secondOp, out secondCcIdx))
                matchedBranches = true;
            else if (b0Len == 2 && b1Len == 1 && TryMatchEscapePair(b0Idx, out escChar, out secondOp, out secondCcIdx) && TryMatchSingleClass(b1Idx, out cc0Idx))
                matchedBranches = true;

            if (!matchedBranches) continue;

            var cc0 = program.CharClasses[cc0Idx];
            if (cc0.MatchesBmp((char)escChar)) continue;

            // Exit instruction must require a character strictly disjoint from both cc0 and escChar
            // so the loop is 100% possessive/deterministic and never needs to backtrack!
            int exitIpAt = opOffsets[exitIdx];
            var exitOp = (OpCode)code[exitIpAt];
            bool exitDisjoint = false;
            if (exitOp == OpCode.MatchChar)
            {
                int closeC = code[exitIpAt + 1];
                exitDisjoint = closeC < 128 && closeC != escChar && !cc0.MatchesBmp((char)closeC);
            }
            else if (exitOp == OpCode.MatchLiteral)
            {
                string lit = program.Literals[code[exitIpAt + 1]];
                exitDisjoint = lit.Length > 0 && lit[0] < 128 && lit[0] != escChar && !cc0.MatchesBmp(lit[0]);
            }
            else if (exitOp == OpCode.MatchCharClassBmp)
            {
                var closeCc = program.CharClasses[code[exitIpAt + 1]];
                exitDisjoint = closeCc.IsAsciiOnly
                    && (closeCc.AsciiLo & cc0.AsciiLo) == 0
                    && (closeCc.AsciiHi & cc0.AsciiHi) == 0
                    && !closeCc.MatchesBmp((char)escChar);
            }
            if (!exitDisjoint) continue;

            // Verify no jump outside [headIdx .. endIdx] targets any interior instruction (headIdx .. endIdx]
            int endIp = opOffsets[endIdx];
            bool hasExternalInteriorJump = false;
            for (int i = 0; i < opCount && !hasExternalInteriorJump; i++)
            {
                if (i >= headIdx && i <= endIdx) continue;
                int oip = opOffsets[i];
                var o = (OpCode)code[oip];
                bool TargetInInterior(int tIp) => tIp > headIp && tIp <= endIp;
                switch (o)
                {
                    case OpCode.Jump:
                    case OpCode.JumpBack:
                        hasExternalInteriorJump = TargetInInterior(code[oip + 1]);
                        break;
                    case OpCode.Split:
                    case OpCode.SplitLazy:
                    case OpCode.Alt:
                        hasExternalInteriorJump = TargetInInterior(code[oip + 1]) || TargetInInterior(code[oip + 2]);
                        break;
                    case OpCode.AltSwitch:
                    {
                        int[] tbl = program.AltSwitches[code[oip + 1]];
                        for (int k = 0; k < tbl.Length; k++)
                        {
                            if (TargetInInterior(tbl[k])) { hasExternalInteriorJump = true; break; }
                        }
                        break;
                    }
                    case OpCode.LoopHead:
                        hasExternalInteriorJump = TargetInInterior(code[oip + 5]);
                        break;
                    case OpCode.LoopTail:
                        hasExternalInteriorJump = TargetInInterior(code[oip + 2]) || TargetInInterior(code[oip + 3]);
                        break;
                    case OpCode.LookStart:
                        hasExternalInteriorJump = TargetInInterior(code[oip + 3]);
                        break;
                    case OpCode.CondStart:
                        hasExternalInteriorJump = TargetInInterior(code[oip + 2]);
                        break;
                    case OpCode.CondRef:
                        hasExternalInteriorJump = TargetInInterior(code[oip + 1]);
                        break;
                }
            }
            if (hasExternalInteriorJump) continue;

            (result ??= new Dictionary<int, FusedQuotedLoop>(2))[headIdx] =
                new FusedQuotedLoop(headIdx, endIdx, cc0Idx, escChar, secondOp, secondCcIdx, capIndex, min, isLoopInitForm);
            headIdx = endIdx;
        }

        return result;
    }

    private static bool AreStartBitsAsciiAndEndDisjoint(StartBits a, StartBits b) =>
        (a.Low & b.Low) == 0 && (a.High & b.High) == 0 && !(a.End && b.End);

    /// <summary>
    /// Emits a compact register-only boolean (I32 0/1) testing whether ASCII char <paramref name="ch"/> (0..127)
    /// is in <paramref name="bits"/>. Avoids allocating 128-byte lookup tables whenever a 1-3 instruction
    /// comparison, range check, or 64-bit bitmask shift suffices!
    /// </summary>
    private static ValI32 EmitAsciiStartBitsExpr(
        IrFunctionBuilder fn,
        StartBits bits,
        int bitsIdx,
        ValI32 ch,
        Func<int, DataId> getBitsTable)
    {
        if (bits.IsAny || (bits.Low == ulong.MaxValue && bits.High == ulong.MaxValue))
            return fn.ConstI32(1);

        ulong lo = bits.Low;
        ulong hi = bits.High;
        int popLo = BitOperations.PopCount(lo);
        int popHi = BitOperations.PopCount(hi);
        int total = popLo + popHi;

        if (total == 0)
            return fn.ConstI32(0);

        if (total == 1)
        {
            int c0 = popLo == 1 ? BitOperations.TrailingZeroCount(lo) : 64 + BitOperations.TrailingZeroCount(hi);
            return fn.Eq(ch, fn.ConstI32(c0));
        }

        if (total == 2)
        {
            int c0, c1;
            if (popLo == 2)
            {
                c0 = BitOperations.TrailingZeroCount(lo);
                c1 = BitOperations.TrailingZeroCount(lo & (lo - 1));
            }
            else if (popHi == 2)
            {
                c0 = 64 + BitOperations.TrailingZeroCount(hi);
                c1 = 64 + BitOperations.TrailingZeroCount(hi & (hi - 1));
            }
            else
            {
                c0 = BitOperations.TrailingZeroCount(lo);
                c1 = 64 + BitOperations.TrailingZeroCount(hi);
            }
            if ((c0 ^ c1) == 0x20 && ((c0 | 0x20) is >= 'a' and <= 'z'))
                return fn.Eq(fn.Or(ch, fn.ConstI32(0x20)), fn.ConstI32(c0 | 0x20));
            if (c1 == c0 + 1)
                return fn.LeU(fn.Sub(ch, fn.ConstI32(c0)), fn.ConstI32(1));
            return fn.Or(fn.Eq(ch, fn.ConstI32(c0)), fn.Eq(ch, fn.ConstI32(c1)));
        }

        int firstBit = popLo > 0 ? BitOperations.TrailingZeroCount(lo) : 64 + BitOperations.TrailingZeroCount(hi);
        int lastBit = popHi > 0 ? 127 - BitOperations.LeadingZeroCount(hi) : 63 - BitOperations.LeadingZeroCount(lo);
        if (lastBit - firstBit + 1 == total)
            return fn.LeU(fn.Sub(ch, fn.ConstI32(firstBit)), fn.ConstI32(lastBit - firstBit));

        if (total == 127)
        {
            ulong nlo = ~lo, nhi = ~hi;
            int excl = nlo != 0 ? BitOperations.TrailingZeroCount(nlo) : 64 + BitOperations.TrailingZeroCount(nhi);
            return fn.Ne(ch, fn.ConstI32(excl));
        }

        if (hi == 0)
        {
            var inHalf = fn.LtS(ch, fn.ConstI32(64));
            var shift = fn.ToI64Unsigned(fn.And(ch, fn.ConstI32(63)));
            var bit = fn.Ne(fn.And(fn.ShrU(fn.ConstI64(unchecked((long)lo)), shift), fn.ConstI64(1)), fn.ConstI64(0));
            return fn.And(inHalf, bit);
        }

        if (lo == 0)
        {
            var inHalf = fn.GeS(ch, fn.ConstI32(64));
            var shift = fn.ToI64Unsigned(fn.And(ch, fn.ConstI32(63)));
            var bit = fn.Ne(fn.And(fn.ShrU(fn.ConstI64(unchecked((long)hi)), shift), fn.ConstI64(1)), fn.ConstI64(0));
            return fn.And(inHalf, bit);
        }

        return fn.Ne(fn.DataLoadU8(getBitsTable(bitsIdx), ch), fn.ConstI32(0));
    }

    private static void EmitCheckStartBits(
        IrFunctionBuilder fn,
        StartBits bits,
        int bitsIdx,
        BufferId bufText,
        ValI32 textLen,
        ValI32 pos,
        LocalI32 dstBool,
        Func<int, DataId> getBitsTable)
    {
        if (bits.IsAny)
        {
            fn.StoreLocal(dstBool, fn.ConstI32(1));
            return;
        }

        var lblAtEnd = fn.DefineLabel();
        var lblNonAscii = fn.DefineLabel();
        var lblDone = fn.DefineLabel();

        fn.BranchIfTrue(fn.GeS(pos, textLen), lblAtEnd);
        var ch = fn.BufLoadU16(bufText, fn.Shl(pos, fn.ConstI32(1)));
        fn.BranchIfTrue(fn.GeS(ch, fn.ConstI32(128)), lblNonAscii);
        fn.StoreLocal(dstBool, EmitAsciiStartBitsExpr(fn, bits, bitsIdx, ch, getBitsTable));
        fn.Jump(lblDone);

        fn.MarkLabel(lblNonAscii);
        fn.StoreLocal(dstBool, fn.ConstI32(bits.NonAscii ? 1 : 0));
        fn.Jump(lblDone);

        fn.MarkLabel(lblAtEnd);
        fn.StoreLocal(dstBool, fn.ConstI32(bits.End ? 1 : 0));

        fn.MarkLabel(lblDone);
    }

    private static void EmitGiveBackToFollow(
        IrFunctionBuilder fn,
        StartBits bits,
        int bitsIdx,
        BufferId bufText,
        ValI32 textLen,
        LocalI32 locPos,
        ValI32 floorPos,
        IrLabel failLbl,
        Func<int, DataId> getBitsTable)
    {
        if (bits.IsAny) return;
        var lblLoop = fn.DefineLabel();
        var lblOk = fn.DefineLabel();
        var lblStep = fn.DefineLabel();

        fn.MarkLabel(lblLoop);
        var p = fn.LoadLocal(locPos);
        fn.BranchIfTrue(fn.LtS(p, floorPos), failLbl);

        var lblHasChar = fn.DefineLabel();
        fn.BranchIfTrue(fn.LtS(p, textLen), lblHasChar);
        if (bits.End) fn.Jump(lblOk);
        else fn.Jump(lblStep);

        fn.MarkLabel(lblHasChar);
        var ch = fn.BufLoadU16(bufText, fn.Shl(p, fn.ConstI32(1)));
        var lblIsNonAscii = fn.DefineLabel();
        fn.BranchIfTrue(fn.GeS(ch, fn.ConstI32(128)), lblIsNonAscii);
        fn.BranchIfTrue(EmitAsciiStartBitsExpr(fn, bits, bitsIdx, ch, getBitsTable), lblOk);
        fn.Jump(lblStep);

        fn.MarkLabel(lblIsNonAscii);
        if (bits.NonAscii) fn.Jump(lblOk);

        fn.MarkLabel(lblStep);
        fn.StoreLocal(locPos, fn.Sub(p, fn.ConstI32(1)));
        fn.Jump(lblLoop);

        fn.MarkLabel(lblOk);
    }

    /// <summary>
    /// Fuses straight-line fixed-width runs (MatchChar, MatchCharIC2, MatchLiteral, MatchLiteralAsciiIC,
    /// MatchCharClassBmp, MatchCharClass, fixed-count AtomicLoopBmp, plus SaveOpen/SaveClose) into ONE
    /// hoisted CheckBufWindow followed by zero-bounds-check WindowLoadU16/I32/I64 checks.
    /// Capture stores are emitted only after all character checks succeed!
    /// </summary>
    private static int TryEmitFusedFixedRun(
        IrFunctionBuilder fn,
        BytecodeProgram program,
        int[] code,
        List<int> opOffsets,
        HashSet<int> jumpTargetIps,
        int startIdx,
        BufferId bufText,
        BufferId bufScratch,
        ValI32 textLen,
        LocalI32 locPos,
        IrLabel failLbl,
        IrLabel fallbackLbl,
        ValI32 writeCapsVal,
        bool needsBacktrack,
        bool needsCapsForExecution,
        Func<SimdScanners.CompiledCharClass, int, DataId> getCcTable,
        Action<int, ValI32> emitSaveOpen,
        Action<int, ValI32> emitSaveClose)
    {
        int totalChars = 0;
        int matchOpCount = 0;
        int lastMatchIdx = -1;

        for (int k = startIdx; k < opOffsets.Count; k++)
        {
            int ip = opOffsets[k];
            if (k > startIdx && jumpTargetIps.Contains(ip))
                break;

            var op = (OpCode)code[ip];
            int stepChars;
            switch (op)
            {
                case OpCode.SaveOpen:
                case OpCode.SaveClose:
                    continue;

                case OpCode.MatchChar:
                case OpCode.MatchCharIC2:
                case OpCode.MatchCharClassBmp:
                case OpCode.MatchCharClass:
                    stepChars = 1;
                    break;

                case OpCode.MatchLiteral:
                {
                    int litLen = program.Literals[code[ip + 1]].Length;
                    if (litLen is < 1 or > 8) goto doneScan;
                    stepChars = litLen;
                    break;
                }

                case OpCode.MatchLiteralAsciiIC:
                {
                    int litLen = program.AsciiIcLiterals[code[ip + 1]].Length;
                    if (litLen is < 1 or > 8) goto doneScan;
                    stepChars = litLen;
                    break;
                }

                case OpCode.AtomicLoopBmp:
                {
                    int min = code[ip + 2];
                    int max = code[ip + 3];
                    if (min != max || min is < 1 or > 8) goto doneScan;
                    stepChars = min;
                    break;
                }

                default:
                    goto doneScan;
            }

            if (totalChars + stepChars > 32)
                break;

            totalChars += stepChars;
            matchOpCount++;
            lastMatchIdx = k;
        }
        doneScan:

        if (totalChars < 2 || matchOpCount == 0)
            return -1;

        int finalIdx = lastMatchIdx;
        while (finalIdx + 1 < opOffsets.Count)
        {
            int nextIp = opOffsets[finalIdx + 1];
            if (jumpTargetIps.Contains(nextIp)) break;
            var nextOp = (OpCode)code[nextIp];
            if (nextOp != OpCode.SaveOpen && nextOp != OpCode.SaveClose) break;
            finalIdx++;
        }

        List<(bool IsClose, int Group, int CharOff)>? deferredCaps = null;
        int offAcc = 0;
        for (int k = startIdx; k <= finalIdx; k++)
        {
            int ip = opOffsets[k];
            var op = (OpCode)code[ip];
            switch (op)
            {
                case OpCode.SaveOpen:
                    deferredCaps ??= new List<(bool, int, int)>(6);
                    deferredCaps.Add((false, code[ip + 1], offAcc));
                    break;
                case OpCode.SaveClose:
                    deferredCaps ??= new List<(bool, int, int)>(6);
                    deferredCaps.Add((true, code[ip + 1], offAcc));
                    break;
                case OpCode.MatchChar:
                case OpCode.MatchCharIC2:
                case OpCode.MatchCharClassBmp:
                case OpCode.MatchCharClass:
                    offAcc += 1;
                    break;
                case OpCode.MatchLiteral:
                    offAcc += program.Literals[code[ip + 1]].Length;
                    break;
                case OpCode.MatchLiteralAsciiIC:
                    offAcc += program.AsciiIcLiterals[code[ip + 1]].Length;
                    break;
                case OpCode.AtomicLoopBmp:
                    offAcc += code[ip + 2];
                    break;
            }
        }

        var p = fn.LoadLocal(locPos);
        fn.BranchIfTrue(fn.GtS(fn.Add(p, fn.ConstI32(totalChars)), textLen), failLbl);
        var win = fn.CheckBufWindow(bufText, fn.Shl(p, fn.ConstI32(1)), totalChars * 2);

        int charOff = 0;
        for (int k = startIdx; k <= finalIdx; k++)
        {
            int ip = opOffsets[k];
            var op = (OpCode)code[ip++];
            switch (op)
            {
                case OpCode.SaveOpen:
                case OpCode.SaveClose:
                    break;

                case OpCode.MatchChar:
                {
                    int ch = code[ip];
                    var c = fn.WindowLoadU16(win, charOff * 2);
                    fn.BranchIfTrue(fn.Ne(c, fn.ConstI32(ch)), failLbl);
                    charOff += 1;
                    break;
                }

                case OpCode.MatchCharIC2:
                {
                    int c0 = code[ip];
                    int c1 = code[ip + 1];
                    var c = fn.WindowLoadU16(win, charOff * 2);
                    EmitMatchCharIC2Check(fn, c, c0, c1, failLbl);
                    charOff += 1;
                    break;
                }

                case OpCode.MatchLiteral:
                {
                    string lit = program.Literals[code[ip]];
                    EmitWindowLiteralCheck(fn, win, charOff * 2, lit, failLbl);
                    charOff += lit.Length;
                    break;
                }

                case OpCode.MatchLiteralAsciiIC:
                {
                    var ic = program.AsciiIcLiterals[code[ip]];
                    EmitWindowAsciiIcCheck(fn, win, charOff * 2, ic, failLbl);
                    charOff += ic.Length;
                    break;
                }

                case OpCode.MatchCharClassBmp:
                case OpCode.MatchCharClass:
                {
                    int ccIdx = code[ip];
                    var cc = program.CharClasses[ccIdx];
                    var c = fn.WindowLoadU16(win, charOff * 2);
                    EmitCharClassBranchIfNoMatch(fn, cc, ccIdx, c, failLbl, fallbackLbl, getCcTable);
                    charOff += 1;
                    break;
                }

                case OpCode.AtomicLoopBmp:
                {
                    int ccIdx = code[ip];
                    int count = code[ip + 1];
                    var cc = program.CharClasses[ccIdx];
                    for (int m = 0; m < count; m++)
                    {
                        var c = fn.WindowLoadU16(win, (charOff + m) * 2);
                        EmitCharClassBranchIfNoMatch(fn, cc, ccIdx, c, failLbl, fallbackLbl, getCcTable);
                    }
                    charOff += count;
                    break;
                }
            }
        }

        // All fixed-run characters matched! Commit deferred captures in one hoisted window when deterministic.
        if (deferredCaps is { Count: > 0 } && program.GroupCount > 1)
        {
            if (!needsBacktrack)
            {
                void EmitBatchedCaps()
                {
                    int capBytes = program.GroupCount * 8;
                    var capWin = fn.CheckBufWindow(bufScratch, fn.ConstI32(0), capBytes, writable: true);
                    foreach (var (isClose, group, cOff) in deferredCaps)
                    {
                        if (group == 0) continue;
                        var val = cOff == 0 ? p : fn.Add(p, fn.ConstI32(cOff));
                        fn.WindowStoreI32(capWin, group * 8 + (isClose ? 4 : 0), val);
                    }
                }
                if (needsCapsForExecution) EmitBatchedCaps();
                else fn.If(fn.Ne(writeCapsVal, fn.ConstI32(0)), EmitBatchedCaps);
            }
            else
            {
                foreach (var (isClose, group, cOff) in deferredCaps)
                {
                    var val = cOff == 0 ? p : fn.Add(p, fn.ConstI32(cOff));
                    if (isClose) emitSaveClose(group, val);
                    else emitSaveOpen(group, val);
                }
            }
        }

        fn.StoreLocal(locPos, fn.Add(p, fn.ConstI32(totalChars)));
        return finalIdx;
    }

    private static void EmitMatchCharIC2Check(IrFunctionBuilder fn, ValI32 c, int c0, int c1, IrLabel failLbl)
    {
        int a = Math.Min(c0, c1);
        int b = Math.Max(c0, c1);
        int diff = a ^ b;
        if (diff != 0 && (diff & (diff - 1)) == 0 && (a & diff) == 0)
        {
            fn.BranchIfTrue(fn.Ne(fn.Or(c, fn.ConstI32(diff)), fn.ConstI32(b)), failLbl);
            return;
        }
        var lblOk = fn.DefineLabel();
        fn.BranchIfTrue(fn.Eq(c, fn.ConstI32(c0)), lblOk);
        fn.BranchIfTrue(fn.Ne(c, fn.ConstI32(c1)), failLbl);
        fn.MarkLabel(lblOk);
    }

    private static void EmitLiteralCheckAt(
        IrFunctionBuilder fn,
        BufferId bufText,
        ValI32 startPos,
        string lit,
        int litIdx,
        IrLabel failLbl,
        Func<int, DataId> getLiteralData)
    {
        if (lit.Length == 1)
        {
            var c = fn.BufLoadU16(bufText, fn.Shl(startPos, fn.ConstI32(1)));
            fn.BranchIfTrue(fn.Ne(c, fn.ConstI32(lit[0])), failLbl);
        }
        else if (lit.Length <= 8)
        {
            var win = fn.CheckBufWindow(bufText, fn.Shl(startPos, fn.ConstI32(1)), lit.Length * 2);
            EmitWindowLiteralCheck(fn, win, 0, lit, failLbl);
        }
        else
        {
            var ok = fn.MatchBytes(bufText, fn.Shl(startPos, fn.ConstI32(1)), getLiteralData(litIdx), fn.ConstI32(0), fn.ConstI32(lit.Length * 2));
            fn.BranchIfFalse(ok, failLbl);
        }
    }

    private static void EmitInlineLiteralCheck(
        IrFunctionBuilder fn,
        IrModuleBuilder mb,
        BufferId bufText,
        ValI32 startPos,
        string lit,
        IrLabel failLbl)
    {
        if (lit.Length == 1)
        {
            var c = fn.BufLoadU16(bufText, fn.Shl(startPos, fn.ConstI32(1)));
            fn.BranchIfTrue(fn.Ne(c, fn.ConstI32(lit[0])), failLbl);
        }
        else if (lit.Length <= 8)
        {
            var win = fn.CheckBufWindow(bufText, fn.Shl(startPos, fn.ConstI32(1)), lit.Length * 2);
            EmitWindowLiteralCheck(fn, win, 0, lit, failLbl);
        }
        else
        {
            var dataId = mb.AddConstData(Encoding.Unicode.GetBytes(lit));
            var ok = fn.MatchBytes(bufText, fn.Shl(startPos, fn.ConstI32(1)), dataId, fn.ConstI32(0), fn.ConstI32(lit.Length * 2));
            fn.BranchIfFalse(ok, failLbl);
        }
    }

    private static void EmitCheckLiteralTableAnchors(
        IrFunctionBuilder fn,
        BufferId bufText,
        ValI32 textLen,
        ValI32 start,
        ValI32 end,
        byte anchors,
        IrLabel failLbl)
    {
        if ((anchors & OnigLiteralTable.LineStartBefore) != 0)
        {
            fn.If(fn.Ne(start, fn.ConstI32(0)), () =>
            {
                fn.BranchIfTrue(fn.GeS(start, textLen), failLbl);
                var prevC = fn.BufLoadU16(bufText, fn.Shl(fn.Sub(start, fn.ConstI32(1)), fn.ConstI32(1)));
                fn.BranchIfTrue(fn.Ne(prevC, fn.ConstI32('\n')), failLbl);
            });
        }
        if ((anchors & OnigLiteralTable.LineEndAfter) != 0)
        {
            fn.If(fn.LtS(end, textLen), () =>
            {
                var curC = fn.BufLoadU16(bufText, fn.Shl(end, fn.ConstI32(1)));
                fn.BranchIfTrue(fn.Ne(curC, fn.ConstI32('\n')), failLbl);
            });
        }
    }

    private static void EmitWindowLiteralCheck(
        IrFunctionBuilder fn,
        ValWindow win,
        int baseByteOffset,
        string lit,
        IrLabel failLbl)
    {
        int pos = 0;
        while (pos + 4 <= lit.Length)
        {
            long packed = (long)lit[pos]
                | ((long)lit[pos + 1] << 16)
                | ((long)lit[pos + 2] << 32)
                | ((long)lit[pos + 3] << 48);
            var v64 = fn.WindowLoadI64(win, baseByteOffset + pos * 2);
            fn.BranchIfTrue(fn.Ne(v64, fn.ConstI64(packed)), failLbl);
            pos += 4;
        }
        while (pos + 2 <= lit.Length)
        {
            int packed = lit[pos] | (lit[pos + 1] << 16);
            var v32 = fn.WindowLoadI32(win, baseByteOffset + pos * 2);
            fn.BranchIfTrue(fn.Ne(v32, fn.ConstI32(packed)), failLbl);
            pos += 2;
        }
        if (pos < lit.Length)
        {
            var v16 = fn.WindowLoadU16(win, baseByteOffset + pos * 2);
            fn.BranchIfTrue(fn.Ne(v16, fn.ConstI32(lit[pos])), failLbl);
        }
    }

    private static void EmitWindowAsciiIcCheck(
        IrFunctionBuilder fn,
        ValWindow win,
        int baseByteOffset,
        SimdScanners.AsciiIgnoreCaseLiteral ic,
        IrLabel failLbl)
    {
        int pos = 0;
        while (pos + 2 <= ic.Length)
        {
            int packedMask = ic.Mask[pos] | (ic.Mask[pos + 1] << 16);
            int packedLow = ic.Lowered[pos] | (ic.Lowered[pos + 1] << 16);
            var v32 = fn.WindowLoadI32(win, baseByteOffset + pos * 2);
            var folded = packedMask != 0 ? fn.Or(v32, fn.ConstI32(packedMask)) : v32;
            fn.BranchIfTrue(fn.Ne(folded, fn.ConstI32(packedLow)), failLbl);
            pos += 2;
        }
        if (pos < ic.Length)
        {
            var v16 = fn.WindowLoadU16(win, baseByteOffset + pos * 2);
            var folded = ic.Mask[pos] != 0 ? fn.Or(v16, fn.ConstI32(ic.Mask[pos])) : v16;
            fn.BranchIfTrue(fn.Ne(folded, fn.ConstI32(ic.Lowered[pos])), failLbl);
        }
    }

    private static void EmitWindowAsciiIcWithNonAsciiFallbackCheck(
        IrFunctionBuilder fn,
        ValWindow win,
        int baseByteOffset,
        SimdScanners.AsciiIgnoreCaseLiteral ic,
        IrLabel failLbl,
        IrLabel fallbackLbl)
    {
        int pos = 0;
        while (pos + 2 <= ic.Length)
        {
            int packedMask = ic.Mask[pos] | (ic.Mask[pos + 1] << 16);
            int packedLow = ic.Lowered[pos] | (ic.Lowered[pos + 1] << 16);
            var v32 = fn.WindowLoadI32(win, baseByteOffset + pos * 2);
            // Any char >= 128 in either lane triggers VM fallback for Unicode case folds ('ſ'/'K')
            fn.BranchIfTrue(fn.Ne(fn.And(v32, fn.ConstI32(unchecked((int)0xFF80FF80))), fn.ConstI32(0)), fallbackLbl);
            var folded = packedMask != 0 ? fn.Or(v32, fn.ConstI32(packedMask)) : v32;
            fn.BranchIfTrue(fn.Ne(folded, fn.ConstI32(packedLow)), failLbl);
            pos += 2;
        }
        if (pos < ic.Length)
        {
            var v16 = fn.WindowLoadU16(win, baseByteOffset + pos * 2);
            fn.BranchIfTrue(fn.GeS(v16, fn.ConstI32(128)), fallbackLbl);
            var folded = ic.Mask[pos] != 0 ? fn.Or(v16, fn.ConstI32(ic.Mask[pos])) : v16;
            fn.BranchIfTrue(fn.Ne(folded, fn.ConstI32(ic.Lowered[pos])), failLbl);
        }
    }

    private static void EmitSetAsciiWordFlag(IrFunctionBuilder fn, ValI32 ch, LocalI32 dstFlag)
    {
        var isAlpha = fn.LtU(fn.Sub(fn.Or(ch, fn.ConstI32(32)), fn.ConstI32('a')), fn.ConstI32(26));
        var isDigit = fn.LtU(fn.Sub(ch, fn.ConstI32('0')), fn.ConstI32(10));
        var isUnder = fn.Eq(ch, fn.ConstI32('_'));
        fn.StoreLocal(dstFlag, fn.Or(fn.Or(isAlpha, isDigit), isUnder));
    }

    private static void EmitCharClassBranchIfNoMatch(
        IrFunctionBuilder fn,
        SimdScanners.CompiledCharClass cc,
        int ccIdx,
        ValI32 ch,
        IrLabel failLbl,
        IrLabel fallbackLbl,
        Func<SimdScanners.CompiledCharClass, int, DataId> getCcTable)
    {
        if (cc.FastKind == SimdScanners.CharClassFastKind.Any)
        {
            fn.BranchIfTrue(fn.LtU(fn.Sub(ch, fn.ConstI32(0xD800)), fn.ConstI32(0x400)), fallbackLbl);
            return;
        }

        if (cc.FastKind == SimdScanners.CharClassFastKind.SingleChar)
        {
            fn.BranchIfTrue(fn.Ne(ch, fn.ConstI32(cc.C0)), failLbl);
            return;
        }

        if (cc.FastKind == SimdScanners.CharClassFastKind.TwoChars)
        {
            EmitMatchCharIC2Check(fn, ch, cc.C0, cc.C1, failLbl);
            return;
        }

        if (cc.FastKind == SimdScanners.CharClassFastKind.SingleRange)
        {
            fn.BranchIfTrue(fn.GtU(fn.Sub(ch, fn.ConstI32(cc.C0)), fn.ConstI32(cc.C1 - cc.C0)), failLbl);
            return;
        }

        if (cc.FastKind == SimdScanners.CharClassFastKind.NegatedSingleChar)
        {
            fn.BranchIfTrue(fn.Eq(ch, fn.ConstI32(cc.C0)), failLbl);
            fn.BranchIfTrue(fn.LtU(fn.Sub(ch, fn.ConstI32(0xD800)), fn.ConstI32(0x400)), fallbackLbl);
            return;
        }

        if (cc.FastKind == SimdScanners.CharClassFastKind.NegatedTwoChars)
        {
            fn.BranchIfTrue(fn.Eq(ch, fn.ConstI32(cc.C0)), failLbl);
            fn.BranchIfTrue(fn.Eq(ch, fn.ConstI32(cc.C1)), failLbl);
            fn.BranchIfTrue(fn.LtU(fn.Sub(ch, fn.ConstI32(0xD800)), fn.ConstI32(0x400)), fallbackLbl);
            return;
        }

        if (cc.FastKind == SimdScanners.CharClassFastKind.NegatedThreeChars)
        {
            fn.BranchIfTrue(fn.Eq(ch, fn.ConstI32(cc.C0)), failLbl);
            fn.BranchIfTrue(fn.Eq(ch, fn.ConstI32(cc.C1)), failLbl);
            fn.BranchIfTrue(fn.Eq(ch, fn.ConstI32(cc.C2)), failLbl);
            fn.BranchIfTrue(fn.LtU(fn.Sub(ch, fn.ConstI32(0xD800)), fn.ConstI32(0x400)), fallbackLbl);
            return;
        }

        if (cc.FastKind == SimdScanners.CharClassFastKind.NegatedSingleRange)
        {
            fn.BranchIfTrue(fn.LtU(fn.Sub(ch, fn.ConstI32(cc.C0)), fn.ConstI32(cc.C1 - cc.C0 + 1)), failLbl);
            fn.BranchIfTrue(fn.LtU(fn.Sub(ch, fn.ConstI32(0xD800)), fn.ConstI32(0x400)), fallbackLbl);
            return;
        }

        if (cc.IsAsciiOnly)
        {
            fn.BranchIfTrue(fn.GeS(ch, fn.ConstI32(128)), failLbl);
            var tbl = getCcTable(cc, ccIdx);
            fn.BranchIfFalse(fn.DataLoadU8(tbl, ch), failLbl);
            return;
        }

        // General Unicode / Negated class: fast 128-byte ASCII lookup table; non-ASCII checks AllNonAscii / small ranges or falls back to VM!
        var lblNonAscii = fn.DefineLabel();
        var lblOk = fn.DefineLabel();
        fn.BranchIfTrue(fn.GeS(ch, fn.ConstI32(128)), lblNonAscii);
        var tbl2 = getCcTable(cc, ccIdx);
        fn.BranchIfFalse(fn.DataLoadU8(tbl2, ch), failLbl);
        fn.Jump(lblOk);

        fn.MarkLabel(lblNonAscii);
        if (!cc.CanStepBmpFast)
            fn.BranchIfTrue(fn.LtU(fn.Sub(ch, fn.ConstI32(0xD800)), fn.ConstI32(0x400)), fallbackLbl);

        if (cc.AllNonAscii)
        {
            fn.Jump(lblOk);
        }
        else if (cc.Ranges.Length <= 16)
        {
            foreach (var r in cc.Ranges)
            {
                if (r.End < 128) continue;
                int start = Math.Max(r.Start, 128);
                int end = Math.Min(r.End, 0xFFFF);
                if (start > end) continue;
                if (start == end)
                    fn.BranchIfTrue(fn.Eq(ch, fn.ConstI32(start)), lblOk);
                else
                    fn.BranchIfTrue(fn.LtU(fn.Sub(ch, fn.ConstI32(start)), fn.ConstI32(end - start + 1)), lblOk);
            }
            fn.Jump(failLbl);
        }
        else
        {
            // Large Unicode class (e.g., \w, [:alpha:], [:alnum:], \s) hit an actual non-ASCII character -> VM handles exact Unicode tables!
            fn.Jump(fallbackLbl);
        }

        fn.MarkLabel(lblOk);
    }

    private static void EmitMatchGeneralItem(
        IrFunctionBuilder fn,
        BytecodeProgram program,
        int kind,
        int arg,
        ValI32 ch,
        IrLabel failLbl,
        IrLabel fallbackLbl,
        Func<SimdScanners.CompiledCharClass, int, DataId> getCcTable)
    {
        switch (kind)
        {
            case LoopItemKind.Char:
                fn.BranchIfTrue(fn.Ne(ch, fn.ConstI32(arg)), failLbl);
                break;
            case LoopItemKind.CharClassBmp:
            case LoopItemKind.CharClass:
                EmitCharClassBranchIfNoMatch(fn, program.CharClasses[arg], arg, ch, failLbl, fallbackLbl, getCcTable);
                break;
            case LoopItemKind.AnyNL:
                fn.BranchIfTrue(fn.Eq(ch, fn.ConstI32('\n')), failLbl);
                fn.BranchIfTrue(fn.LtU(fn.Sub(ch, fn.ConstI32(0xD800)), fn.ConstI32(0x400)), fallbackLbl);
                break;
            default: // LoopItemKind.Any
                fn.BranchIfTrue(fn.LtU(fn.Sub(ch, fn.ConstI32(0xD800)), fn.ConstI32(0x400)), fallbackLbl);
                break;
        }
    }

    private static void EmitSkipGeneralRun(
        IrFunctionBuilder fn,
        BytecodeProgram program,
        int kind,
        int arg,
        int min,
        int max,
        BufferId bufText,
        ValI32 textLen,
        LocalI32 locPos,
        IrLabel failLbl,
        IrLabel fallbackLbl,
        Func<SimdScanners.CompiledCharClass, int, DataId> getCcBitmap,
        Func<SimdScanners.CompiledCharClass, int, DataId> getCcTable)
    {
        if (kind is LoopItemKind.CharClassBmp or LoopItemKind.CharClass)
        {
            EmitSkipCharClassRun(fn, program.CharClasses[arg], arg, bufText, textLen, locPos, min, max,
                failLbl, fallbackLbl, getCcBitmap, getCcTable);
            return;
        }

        var startP = fn.LoadLocal(locPos);
        if (kind == LoopItemKind.AnyNL)
        {
            if (min > 0)
                fn.BranchIfTrue(fn.GtS(fn.Add(startP, fn.ConstI32(min)), textLen), failLbl);
            var nl = fn.FindCharU16(bufText, startP, fn.ConstI32('\n'));
            var stop = fn.Select(fn.LtS(nl, fn.ConstI32(0)), textLen, nl);
            ValI32 endP;
            if (max < int.MaxValue)
            {
                var maxEnd = fn.Add(startP, fn.ConstI32(max));
                endP = fn.Select(fn.LtS(maxEnd, stop), maxEnd, stop);
            }
            else
            {
                endP = stop;
            }
            // Check for high surrogates inside [startP, endP)
            var hi = fn.FindCharRangeU16(bufText, startP, fn.ConstI32(0xD800), fn.ConstI32(0xDBFF));
            fn.If(fn.GeS(hi, fn.ConstI32(0)), () =>
                fn.BranchIfTrue(fn.LtS(hi, endP), fallbackLbl));
            if (min > 0)
                fn.BranchIfTrue(fn.LtS(fn.Sub(endP, startP), fn.ConstI32(min)), failLbl);
            fn.StoreLocal(locPos, endP);
            return;
        }

        if (kind == LoopItemKind.Any)
        {
            if (min > 0)
                fn.BranchIfTrue(fn.GtS(fn.Add(startP, fn.ConstI32(min)), textLen), failLbl);
            ValI32 endP;
            if (max < int.MaxValue)
            {
                var maxEnd = fn.Add(startP, fn.ConstI32(max));
                endP = fn.Select(fn.LtS(maxEnd, textLen), maxEnd, textLen);
            }
            else
            {
                endP = textLen;
            }
            var hi = fn.FindCharRangeU16(bufText, startP, fn.ConstI32(0xD800), fn.ConstI32(0xDBFF));
            fn.If(fn.GeS(hi, fn.ConstI32(0)), () =>
                fn.BranchIfTrue(fn.LtS(hi, endP), fallbackLbl));
            fn.StoreLocal(locPos, endP);
            return;
        }

        // LoopItemKind.Char (BMP single char)
        var locStart = fn.DeclareLocalI32();
        fn.StoreLocal(locStart, startP);
        if (min > 0)
            fn.BranchIfTrue(fn.GtS(fn.Add(startP, fn.ConstI32(min)), textLen), failLbl);

        var endP2 = fn.SkipCharRangeU16(bufText, startP, fn.ConstI32(arg), fn.ConstI32(arg));
        if (max < int.MaxValue)
        {
            var maxEnd = fn.Add(fn.LoadLocal(locStart), fn.ConstI32(max));
            endP2 = fn.Select(fn.LtS(endP2, maxEnd), endP2, maxEnd);
        }
        if (min > 0)
            fn.BranchIfTrue(fn.LtS(fn.Sub(endP2, fn.LoadLocal(locStart)), fn.ConstI32(min)), failLbl);
        fn.StoreLocal(locPos, endP2);
    }

    private static void EmitSkipCharClassRunBounded(
        IrFunctionBuilder fn,
        SimdScanners.CompiledCharClass cc,
        int ccIdx,
        BufferId bufText,
        ValI32 limitPos,
        LocalI32 locPos,
        IrLabel fallbackLbl,
        Func<SimdScanners.CompiledCharClass, int, DataId> getCcBitmap,
        Func<SimdScanners.CompiledCharClass, int, DataId> getCcTable)
    {
        var startP = fn.LoadLocal(locPos);
        if (cc.FastKind == SimdScanners.CharClassFastKind.SingleRange)
        {
            var endP = fn.SkipCharRangeU16(bufText, startP, fn.ConstI32(cc.C0), fn.ConstI32(cc.C1));
            fn.StoreLocal(locPos, fn.Select(fn.LtS(endP, limitPos), endP, limitPos));
            return;
        }
        if (cc.IsAsciiOnly)
        {
            var endP = fn.SkipCharBitmapU16(bufText, startP, getCcBitmap(cc, ccIdx));
            fn.StoreLocal(locPos, fn.Select(fn.LtS(endP, limitPos), endP, limitPos));
            return;
        }

        var bmpId = getCcBitmap(cc, ccIdx);
        var lblLoop = fn.DefineLabel();
        var lblDone = fn.DefineLabel();
        fn.MarkLabel(lblLoop);
        var cur = fn.LoadLocal(locPos);
        var skipped = fn.SkipCharBitmapU16(bufText, cur, bmpId);
        var clamped = fn.Select(fn.LtS(skipped, limitPos), skipped, limitPos);
        fn.StoreLocal(locPos, clamped);
        fn.BranchIfTrue(fn.GeS(clamped, limitPos), lblDone);
        var stopC = fn.BufLoadU16(bufText, fn.Shl(clamped, fn.ConstI32(1)));
        fn.BranchIfTrue(fn.LtS(stopC, fn.ConstI32(128)), lblDone);
        EmitCharClassBranchIfNoMatch(fn, cc, ccIdx, stopC, lblDone, fallbackLbl, getCcTable);
        fn.StoreLocal(locPos, fn.Add(clamped, fn.ConstI32(1)));
        fn.Jump(lblLoop);
        fn.MarkLabel(lblDone);
    }

    private static void EmitSkipCharClassRun(
        IrFunctionBuilder fn,
        SimdScanners.CompiledCharClass cc,
        int ccIdx,
        BufferId bufText,
        ValI32 textLen,
        LocalI32 locPos,
        int min,
        int max,
        IrLabel failLbl,
        IrLabel fallbackLbl,
        Func<SimdScanners.CompiledCharClass, int, DataId> getCcBitmap,
        Func<SimdScanners.CompiledCharClass, int, DataId> getCcTable)
    {
        if (min == max && min is > 0 and <= 8 && cc.FastKind == SimdScanners.CharClassFastKind.SingleRange)
        {
            var p = fn.LoadLocal(locPos);
            fn.BranchIfTrue(fn.GtS(fn.Add(p, fn.ConstI32(min)), textLen), failLbl);
            var win = fn.CheckBufWindow(bufText, fn.Shl(p, fn.ConstI32(1)), min * 2);
            int lo = cc.C0;
            int width = cc.C1 - lo;
            for (int k = 0; k < min; k++)
            {
                var c = fn.WindowLoadU16(win, k * 2);
                fn.BranchIfTrue(fn.GtU(fn.Sub(c, fn.ConstI32(lo)), fn.ConstI32(width)), failLbl);
            }
            fn.StoreLocal(locPos, fn.Add(p, fn.ConstI32(min)));
            return;
        }

        var startP = fn.LoadLocal(locPos);
        var locStart = fn.DeclareLocalI32();
        fn.StoreLocal(locStart, startP);

        if (min > 0)
            fn.BranchIfTrue(fn.GtS(fn.Add(startP, fn.ConstI32(min)), textLen), failLbl);

        if (max == int.MaxValue && cc.FastKind == SimdScanners.CharClassFastKind.Any)
        {
            var hi = fn.FindCharRangeU16(bufText, startP, fn.ConstI32(0xD800), fn.ConstI32(0xDBFF));
            fn.BranchIfTrue(fn.GeS(hi, fn.ConstI32(0)), fallbackLbl);
            fn.StoreLocal(locPos, textLen);
            return;
        }

        if (max == int.MaxValue && cc.FastKind == SimdScanners.CharClassFastKind.SingleRange)
        {
            var endP = fn.SkipCharRangeU16(bufText, startP, fn.ConstI32(cc.C0), fn.ConstI32(cc.C1));
            if (min > 0)
                fn.BranchIfTrue(fn.LtS(fn.Sub(endP, fn.LoadLocal(locStart)), fn.ConstI32(min)), failLbl);
            fn.StoreLocal(locPos, endP);
            return;
        }

        if (max == int.MaxValue && cc.IsAsciiOnly)
        {
            if (min == 0 && cc.AsciiHi == 0)
            {
                // Zero-cost fast exit for optional low-ASCII classes such as \s* when the next char doesn't match.
                var lblZeroDone = fn.DefineLabel();
                fn.BranchIfTrue(fn.GeS(startP, textLen), lblZeroDone);
                var c0 = fn.BufLoadU16(bufText, fn.Shl(startP, fn.ConstI32(1)));
                fn.BranchIfTrue(fn.GeU(c0, fn.ConstI32(64)), lblZeroDone);
                var bit0 = fn.And(fn.ShrU(fn.ConstI64(unchecked((long)cc.AsciiLo)), fn.ToI64Unsigned(c0)), fn.ConstI64(1));
                fn.BranchIfTrue(fn.Eq(bit0, fn.ConstI64(0)), lblZeroDone);
                var endAfter = fn.SkipCharBitmapU16(bufText, fn.Add(startP, fn.ConstI32(1)), getCcBitmap(cc, ccIdx));
                fn.StoreLocal(locPos, endAfter);
                fn.MarkLabel(lblZeroDone);
                return;
            }

            var bmpId = getCcBitmap(cc, ccIdx);
            var endP = fn.SkipCharBitmapU16(bufText, startP, bmpId);
            if (min > 0)
                fn.BranchIfTrue(fn.LtS(fn.Sub(endP, fn.LoadLocal(locStart)), fn.ConstI32(min)), failLbl);
            fn.StoreLocal(locPos, endP);
            return;
        }

        // Unbounded non-ASCII / negated / Unicode class (e.g. [^\s]*, [^>]*, \w+, [_[:alnum:]]*, \s*):
        // Accelerate ASCII runs via AVX2 SkipCharBitmapU16; only inspect non-ASCII chars if actually hit!
        if (max == int.MaxValue && !cc.IsAsciiOnly && cc.FastKind != SimdScanners.CharClassFastKind.SingleChar)
        {
            var bmpId = getCcBitmap(cc, ccIdx);
            var lblNegLoop = fn.DefineLabel();
            var lblNegDone = fn.DefineLabel();
            fn.MarkLabel(lblNegLoop);
            var curN = fn.LoadLocal(locPos);
            var skipped = fn.SkipCharBitmapU16(bufText, curN, bmpId);
            fn.StoreLocal(locPos, skipped);
            fn.BranchIfTrue(fn.GeS(skipped, textLen), lblNegDone);
            var stopC = fn.BufLoadU16(bufText, fn.Shl(skipped, fn.ConstI32(1)));
            fn.BranchIfTrue(fn.LtS(stopC, fn.ConstI32(128)), lblNegDone);
            EmitCharClassBranchIfNoMatch(fn, cc, ccIdx, stopC, lblNegDone, fallbackLbl, getCcTable);
            fn.StoreLocal(locPos, fn.Add(skipped, fn.ConstI32(1)));
            fn.Jump(lblNegLoop);

            fn.MarkLabel(lblNegDone);
            if (min > 0)
                fn.BranchIfTrue(fn.LtS(fn.Sub(fn.LoadLocal(locPos), fn.LoadLocal(locStart)), fn.ConstI32(min)), failLbl);
            return;
        }

        // General bounded loop (max < int.MaxValue)
        var locLimit = fn.DeclareLocalI32();
        if (max < int.MaxValue)
        {
            var maxEnd = fn.Add(startP, fn.ConstI32(max));
            fn.StoreLocal(locLimit, fn.Select(fn.LtS(maxEnd, textLen), maxEnd, textLen));
        }
        else
        {
            fn.StoreLocal(locLimit, textLen);
        }

        var lblLoop = fn.DefineLabel();
        var lblDone = fn.DefineLabel();
        fn.MarkLabel(lblLoop);
        var cur = fn.LoadLocal(locPos);
        fn.BranchIfTrue(fn.GeS(cur, fn.LoadLocal(locLimit)), lblDone);
        var ch = fn.BufLoadU16(bufText, fn.Shl(cur, fn.ConstI32(1)));
        EmitCharClassBranchIfNoMatch(fn, cc, ccIdx, ch, lblDone, fallbackLbl, getCcTable);
        fn.StoreLocal(locPos, fn.Add(cur, fn.ConstI32(1)));
        fn.Jump(lblLoop);

        fn.MarkLabel(lblDone);
        if (min > 0)
            fn.BranchIfTrue(fn.LtS(fn.Sub(fn.LoadLocal(locPos), fn.LoadLocal(locStart)), fn.ConstI32(min)), failLbl);
    }
}
#else
public sealed class CompiledMicroJitArtifact : IDisposable
{
    public bool IsDisposed => true;
    public int MachineCodeBytes => 0;
    internal int LastUsedEpoch => 0;
    internal void Touch() { }
    internal bool TryAddOwner() => false;
    internal void ReleaseOwner() { }
    public void Dispose() { }
}

public static class MicroJitCompiler
{
    public static bool IsSupported => false;
    public static CompiledMicroJitArtifact? TryCompile(BytecodeProgram program) => null;
}
#endif
