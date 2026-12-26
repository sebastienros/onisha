using System.Buffers;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
#if !NETSTANDARD2_0
using MicroJit.Ir;
using MicroJit.Runtime;
#endif
using Onisha.Analysis;
using Onisha.Bytecode;
using Onisha.Compiler;
using Onisha.FastPaths;
using Onisha.Linear;
using Onisha.Parser;

namespace Onisha;

/// <summary>
/// Immutable, thread-safe compiled Oniguruma core (shared across <see cref="OnigRegex"/> instances &amp; cached by <see cref="OnigCache"/>).
/// Orchestrates all execution engines (copied from Regine):
///   1. Zero-Compile Specialized SIMD Fast Paths (Literal, MultiLiteral AVX2 Teddy, CharClassRun, Identifier, LookaheadLiteral)
///   2. Tier-0 Oniguruma Bytecode VM (instant cold first run + 100% full Oniguruma 6.9.10 feature coverage)
///   3. Tier-1 MicroJit Native x64/ARM64 Backend (100% NativeAOT-compatible, zero Reflection.Emit, automatic Gen2 GC memory reclamation)
///   4. Tier-2 DynamicMethod IL JIT (automatic tick-based tier-up on hot patterns, works on net481, net10.0, net11.0!)
///   5. Non-Backtracking Linear-Time Engine (Minterm Lazy DFA + PikeVM ReDoS fallback!)
/// </summary>
internal sealed class CompiledOnigCore
{
#if !NETSTANDARD2_0
    private static readonly ExecutionOptions s_microJitInfiniteFuel = new() { Fuel = long.MaxValue / 2, MaxRecursionDepth = 64 };
    private static readonly ExecutionOptions s_microJitShortSuppressGc = new() { Fuel = 250_000, MaxRecursionDepth = 64, SuppressGcTransition = true };
    private static readonly ExecutionOptions s_microJitTimeoutChunkFuel = new() { Fuel = 50_000, MaxRecursionDepth = 64, SuppressGcTransition = true };
#endif

    public readonly string Source;
    public readonly OnigPatternOptions PatternOptions;
    public readonly AnalyzedOnigPattern Analyzed;
    public readonly SpecializedMatcher? Specialized;
    private volatile BytecodeProgram? _bytecode;
    public readonly int CaptureCount;
    public readonly int GroupCount; // CaptureCount + 1 (includes group 0)
    public readonly int BacktrackBudget;
    public readonly int IlBacktrackBudget;
    public readonly long DefaultMaxWork;
    public readonly OnigExecutionMode Mode;
    public readonly int TierUpThreshold;
    public readonly int IlTierUpThreshold;
    public readonly bool DisableIlCompilation;
    public readonly bool DisableMicroJitCompilation;
    public readonly int MaxIlExpandedNodes;
    public readonly bool IsCached;

    // Fast-fail upfront prefilters (avoid RunIl/MicroJit/fixed/VM entry on non-matching lines!)
    private readonly string? _fastRequiredLiteral;
    private readonly bool _fastRequiredIsLeadingExact;
    private readonly Simd.SimdScanners.CompiledCharClass? _fastRequiredUnits;

    // Tier-2 Optimizing JIT state (DynamicMethod IL; atomically swapped/evicted via single reference)
    private volatile CompiledIlArtifact? _jitArtifact;
    // Tier-1 Baseline Native JIT state (MicroJit x64/ARM64; atomically swapped/evicted via single reference)
    private volatile CompiledMicroJitArtifact? _microJitArtifact;
    private int _ticks;
    // 0 = Tier-0 initial, 1 = Tier-1 MicroJit compiling, 2 = Tier-1 MicroJit active (eligible for Tier-2 IL),
    // 3 = Tier-2 IL compiling, 4 = terminal (Tier-2 IL active or all applicable tiers exhausted/capacity-evicted)
    private int _tierUpState;

    // Optional test override to exercise !IsDynamicCodeSupported (NativeAOT) path on JIT runtimes
    internal static bool DisableDynamicCodeForTesting;

    // Linear engine (lazily populated on ReDoS fallback, ambiguous nested quantifiers, AOT/NoIl IsMatch, or Linear mode)
    private volatile LinearEngine? _linearEngine;
    private volatile bool _preferLinear;
    private volatile bool _useLinearForIsMatch;
    private bool _linearAttempted;

    // Reusable per-thread Tier-2 IL backtrack stack (zero alloc on warm calls!)
    [ThreadStatic]
    private static int[]? t_ilBtStack;

    private CompiledOnigCore(
        string source,
        OnigPatternOptions patternOptions,
        AnalyzedOnigPattern analyzed,
        SpecializedMatcher? specialized,
        BytecodeProgram? bytecode,
        OnigOptions options,
        bool isCached)
    {
        Source = source;
        PatternOptions = patternOptions;
        Analyzed = analyzed;
        Specialized = specialized;
        _bytecode = bytecode;
        CaptureCount = analyzed.Parsed.CaptureCount;
        GroupCount = CaptureCount + 1;
        BacktrackBudget = options.BacktrackBudget;
        IlBacktrackBudget = analyzed.IsLinearEligible
            ? options.BacktrackBudget
            : (int)Math.Min(Math.Max(options.MaxWork > 0 ? options.MaxWork : 500_000L, 262_144L), 500_000L);
        DefaultMaxWork = options.MaxWork;
        Mode = options.ExecutionMode;
        TierUpThreshold = options.TierUpThreshold;
        IlTierUpThreshold = options.IlTierUpThreshold;
        DisableIlCompilation = options.DisableIlCompilation;
        DisableMicroJitCompilation = options.DisableMicroJitCompilation;
        MaxIlExpandedNodes = options.MaxIlExpandedNodes;
        IsCached = isCached;

        if (specialized is null)
        {
            var pf = analyzed.Prefilter;
            if (pf.RequiredLiteral is { Length: > 0 } reqLit && !analyzed.HasSearchStart)
            {
                _fastRequiredLiteral = reqLit;
                _fastRequiredIsLeadingExact = pf.Kind == PrefilterKind.LeadingLiteral
                    && pf.Literal == reqLit && !pf.HasPrecededBy && pf.IgnoreCaseLiteral is null;
            }
            else if (pf.RequiredUnitsClass is { IsAsciiOnly: true } reqUnits
                && analyzed.RequiredUnits is { } ru && OnigAnalyzer.StartBitsCost(ru) <= 4
                && !analyzed.HasSearchStart)
            {
                _fastRequiredUnits = reqUnits;
            }
        }

        if (specialized is null)
        {
            if (options.ExecutionMode == OnigExecutionMode.Compiled)
            {
                TryCompileEagerIlOrFallback();
            }
            else if (options.ExecutionMode == OnigExecutionMode.MicroJit)
            {
                TryCompileEagerMicroJit();
            }
            else if (options.ExecutionMode == OnigExecutionMode.Linear
                || (options.ExecutionMode == OnigExecutionMode.AutoTierUp && analyzed.HasAmbiguousNestedQuantifier))
            {
                _linearEngine = LinearEngine.TryCompile(analyzed);
                _linearAttempted = true;
                if (_linearEngine is not null)
                    _preferLinear = true;
            }
        }
    }

    public static bool TryCreate(
        string pattern,
        OnigPatternOptions patternOptions,
        OnigOptions options,
        bool isCached,
        out CompiledOnigCore? core,
        out OnigDiagnostic diagnostic)
    {
        options = options.NormalizeAndValidate();

        if (!OnigParser.TryParse(pattern, patternOptions, options, out var parsed, out diagnostic))
        {
            core = null;
            return false;
        }

        var analyzed = OnigAnalyzer.Analyze(parsed!);

        SpecializedMatcher? specialized = null;
        BytecodeProgram? bytecode = null;

        if (options.ExecutionMode != OnigExecutionMode.Linear)
        {
            specialized = SpecializedMatcher.TryCreate(analyzed);
        }

        if (specialized is null)
        {
            bytecode = BytecodeCompiler.Compile(analyzed);
        }

        core = new CompiledOnigCore(pattern, patternOptions, analyzed, specialized, bytecode, options, isCached);
        diagnostic = default;
        return true;
    }

    public BytecodeProgram GetOrCompileBytecode()
    {
        var bc = _bytecode;
        if (bc is not null) return bc;
        bc = BytecodeCompiler.Compile(Analyzed);
        return Interlocked.CompareExchange(ref _bytecode, bc, null) ?? bc;
    }

    public bool IsTier1Compiled => _jitArtifact is not null;
    public bool IsMicroJitCompiled => _microJitArtifact is { IsDisposed: false };
    internal int MicroJitMachineCodeBytes => _microJitArtifact?.MachineCodeBytes ?? 0;

    internal CompiledIlArtifact? JitArtifact => _jitArtifact;
    internal CompiledMicroJitArtifact? ActiveMicroJit => _microJitArtifact;
    internal bool PreferLinear => _preferLinear;

    private bool CanUseIl =>
        !DisableIlCompilation && MaxIlExpandedNodes > 0
        && (!IsCached || OnigCache.IlMaxSize > 0)
        && Polyfill.IsDynamicCodeSupported && !DisableDynamicCodeForTesting;

    private bool CanUseMicroJit =>
        !DisableMicroJitCompilation && MicroJitCompiler.IsSupported
        && (!IsCached || OnigCache.MicroJitMaxSize > 0);

    internal void EvictIl(CompiledIlArtifact expected)
    {
        if (ReferenceEquals(Interlocked.CompareExchange(ref _jitArtifact, null, expected), expected))
        {
            Interlocked.Exchange(ref _tierUpState, 4);
            TryPromoteLazyDfaForIsMatch();
        }
    }

    internal void EvictMicroJit(CompiledMicroJitArtifact expected)
    {
        if (ReferenceEquals(Interlocked.CompareExchange(ref _microJitArtifact, null, expected), expected))
        {
            Interlocked.Exchange(ref _tierUpState, 4);
            expected.ReleaseOwner();
        }
    }

    /// <summary>
    /// Called by <see cref="OnigCache"/> on Gen2 GC when a cached MicroJit artifact sat unused across a full Gen2 cycle.
    /// Releases the native module immediately while resetting tier-up state so the core can transparently re-compile if used again.
    /// </summary>
    internal void DemoteIdleMicroJit(CompiledMicroJitArtifact expected)
    {
        if (ReferenceEquals(Interlocked.CompareExchange(ref _microJitArtifact, null, expected), expected))
        {
            Interlocked.Exchange(ref _ticks, 0);
            if (_jitArtifact is null)
                Interlocked.Exchange(ref _tierUpState, 0);
            expected.ReleaseOwner();
        }
    }

    private bool TryInstallMicroJit()
    {
        if (!CanUseMicroJit)
            return false;

        CompiledMicroJitArtifact? compiled = IsCached
            ? OnigCache.TryGetCachedMicroJit(Source, PatternOptions, this)
            : null;

        bool fromCache = compiled is not null;
        compiled ??= MicroJitCompiler.TryCompile(GetOrCompileBytecode());
        if (compiled is null)
            return false;

        _microJitArtifact = compiled;
        if (IsCached && !fromCache)
            OnigCache.StoreCachedMicroJit(Source, PatternOptions, compiled, this);
        return true;
    }

    private bool TryInstallIl()
    {
        if (!CanUseIl)
            return false;

        CompiledIlArtifact? compiled = IsCached
            ? OnigCache.TryGetCachedIl(Source, PatternOptions, MaxIlExpandedNodes, this)
            : null;

        bool fromIlCache = compiled is not null;
        compiled ??= IlCompiler.TryCompile(Analyzed, MaxIlExpandedNodes);
        if (compiled is null)
            return false;

        _jitArtifact = compiled;
        if (IsCached && !fromIlCache)
            OnigCache.StoreCachedIl(Source, PatternOptions, MaxIlExpandedNodes, compiled, this);
        return true;
    }

    private void TryPromoteLazyDfaForIsMatch()
    {
        if (_bytecode is not { IsDeterministic: true }
            && Analyzed.IsLinearEligible && GetOrBuildLinearEngine() is { SupportsLazyDfa: true })
        {
            _useLinearForIsMatch = true;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void TryCompileEagerMicroJit()
    {
        if (Interlocked.CompareExchange(ref _tierUpState, 1, 0) != 0)
            return;

        TryInstallMicroJit();
        Volatile.Write(ref _tierUpState, 4);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void TryCompileEagerIlOrFallback()
    {
        if (Interlocked.CompareExchange(ref _tierUpState, 3, 0) != 0)
            return;

        if (TryInstallIl())
        {
            Volatile.Write(ref _tierUpState, 4);
            return;
        }

        if (!TryInstallMicroJit())
            TryPromoteLazyDfaForIsMatch();

        Volatile.Write(ref _tierUpState, 4);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void TryTierUpFromTier0()
    {
        if (Interlocked.CompareExchange(ref _tierUpState, 1, 0) != 0)
            return;

        bool canLaterPromoteToIl = CanUseIl;

        // Tier-1: MicroJit baseline native JIT (unless IL is already scheduled at or before TierUpThreshold)
        if ((!canLaterPromoteToIl || IlTierUpThreshold > TierUpThreshold) && TryInstallMicroJit())
        {
            Volatile.Write(ref _tierUpState, canLaterPromoteToIl ? 2 : 4);
            return;
        }

        // MicroJit unavailable, disabled, or pattern ineligible: try Tier-2 IL directly, else Lazy DFA IsMatch
        if (!TryInstallIl())
            TryPromoteLazyDfaForIsMatch();

        Volatile.Write(ref _tierUpState, 4);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void TryTierUpFromMicroJitToIl()
    {
        if (Interlocked.CompareExchange(ref _tierUpState, 3, 2) != 2)
            return;

        if (TryInstallIl())
        {
            // Release Tier-1 MicroJit artifact (from both this core and the MicroJit cache) immediately so we
            // never retain both MicroJit and IL native code for the same expression.
            var oldMj = Interlocked.Exchange(ref _microJitArtifact, null);
            if (oldMj is not null)
            {
                if (IsCached)
                    OnigCache.RemoveCachedMicroJit(Source, PatternOptions, oldMj, this);
                oldMj.ReleaseOwner();
            }
        }

        Volatile.Write(ref _tierUpState, 4);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void TickAutoTierUp()
    {
        int state = Volatile.Read(ref _tierUpState);
        if (state == 4) return;

        if (Mode == OnigExecutionMode.AutoTierUp)
        {
            if (state == 0)
            {
                if (Interlocked.Increment(ref _ticks) > TierUpThreshold)
                    TryTierUpFromTier0();
            }
            else if (state == 2)
            {
                if (Interlocked.Increment(ref _ticks) > IlTierUpThreshold)
                    TryTierUpFromMicroJitToIl();
            }
        }
        else if (Mode == OnigExecutionMode.MicroJit && state == 0)
        {
            // Re-compile seamlessly if an eager MicroJit core was demoted while idle during a Gen2 GC
            TryCompileEagerMicroJit();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private LinearEngine? GetOrBuildLinearEngine()
    {
        if (_linearEngine is not null) return _linearEngine;
        if (_linearAttempted) return null;
        _linearAttempted = true;
        var engine = LinearEngine.TryCompile(Analyzed);
        _linearEngine = engine;
        return engine;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static long ComputeDeadline(TimeSpan timeout)
    {
        if (timeout == Timeout.InfiniteTimeSpan || timeout <= TimeSpan.Zero) return 0;
        long ticks = (long)(timeout.TotalSeconds * Stopwatch.Frequency);
        if (ticks < 1) ticks = 1;
        return Stopwatch.GetTimestamp() + ticks;
    }

    [MethodImpl(Polyfill.AggressiveOptimization)]
    public unsafe MatchStatus Execute(
        ReadOnlySpan<char> text,
        int startAt,
        int scanFrom,
        bool anchoredAtScanFrom,
        Span<int> captureRegisters,
        BytecodeVmState? vmState,
        ref int[]? ilBtStack,
        long maxWork,
        long deadlineTicks,
        CancellationToken cancellation,
        int requiredAt = BytecodeInterpreter.RequiredUnknown,
        bool allowTier1 = true,
        bool needAllCaptures = true)
    {
        if (cancellation.IsCancellationRequested) return MatchStatus.Cancelled;
        if (deadlineTicks != 0 && Stopwatch.GetTimestamp() >= deadlineTicks) return MatchStatus.TimedOut;

        // Engine 1: Zero-compile specialized SIMD fast paths!
        if (Specialized is not null && !anchoredAtScanFrom)
        {
            if (Specialized.TryFindMatch(text, startAt, scanFrom, out int s, out int e))
            {
                if (captureRegisters.Length >= 2)
                {
                    captureRegisters[0] = s;
                    captureRegisters[1] = e;
                    if (Specialized.WrapsSingleCapture && captureRegisters.Length >= 4)
                    {
                        captureRegisters[2] = s;
                        captureRegisters[3] = e;
                    }
                }
                return MatchStatus.Matched;
            }
            return MatchStatus.NoMatch;
        }

        // Upfront inline fast-fail on required literal / tiny ASCII required-units class (skips RunIl/MicroJit/fixed/VM on non-matching lines!)
        if (!anchoredAtScanFrom && requiredAt == BytecodeInterpreter.RequiredUnknown)
        {
            if (text.Length - scanFrom < Analyzed.MinLength)
                return MatchStatus.NoMatch;

            if (_fastRequiredLiteral is { } reqLit)
            {
                var slice = text.Slice(scanFrom);
                int rel = reqLit.Length == 1 ? slice.IndexOf(reqLit[0]) : slice.IndexOf(reqLit.AsSpan());
                if (rel < 0) return MatchStatus.NoMatch;
                if (_fastRequiredIsLeadingExact) scanFrom += rel;
            }
            else if (_fastRequiredUnits is { } reqUnits)
            {
                if (reqUnits.IndexOfMatch(text.Slice(scanFrom)) < 0) return MatchStatus.NoMatch;
            }
        }

        // Engine 5 (Linear Mode or promoted ReDoS-safe pattern): Lazy DFA / PikeVM
        if (_preferLinear && _linearEngine is not null && !cancellation.CanBeCanceled)
        {
            var linStatus = _linearEngine.TryMatch(text, startAt, scanFrom, anchoredAtScanFrom, captureRegisters, deadlineTicks, cancellation);
            if (linStatus != LinearStatus.FallbackToVm)
                return MapLinearStatus(linStatus);
        }

        // Engine 4 (Tier-2 DynamicMethod IL JIT) & Engine 3 (Tier-1 MicroJit Native x64/ARM64 JIT)
        if (allowTier1 && !cancellation.CanBeCanceled)
        {
            var jit = _jitArtifact;
            if (jit is null)
            {
                TickAutoTierUp();
                jit = _jitArtifact;
            }

            if (jit is not null)
            {
                int ilRes = RunIl(jit, text, startAt, scanFrom, anchoredAtScanFrom, captureRegisters, IlBacktrackBudget, ref ilBtStack, deadlineTicks);
                if (ilRes == IlStatus.Matched) return MatchStatus.Matched;
                if (ilRes == IlStatus.NoMatch) return MatchStatus.NoMatch;
                if (ilRes == IlStatus.TimedOut) return MatchStatus.TimedOut;
                if (ilRes == IlStatus.BacktrackLimitExceeded)
                {
                    // ReDoS protection: promote to O(n) Linear Engine if eligible!
                    var linFallback = ExecuteLinearFallback(text, startAt, scanFrom, anchoredAtScanFrom, captureRegisters, deadlineTicks, cancellation);
                    if (linFallback != MatchStatus.BacktrackLimitExceeded)
                        return linFallback;
                }
                // IlStatus.FallbackToVm (surrogate hit) or non-linear BacktrackLimitExceeded -> Tier-0 Bytecode VM!
            }
#if !NETSTANDARD2_0
            else if (_microJitArtifact is { } mj)
            {
                int mjRes = RunMicroJit(mj, text, startAt, scanFrom, anchoredAtScanFrom, captureRegisters, needAllCaptures, IlBacktrackBudget, deadlineTicks);
                if (mjRes == IlStatus.Matched) return MatchStatus.Matched;
                if (mjRes == IlStatus.NoMatch) return MatchStatus.NoMatch;
                if (mjRes == IlStatus.TimedOut) return MatchStatus.TimedOut;
                if (mjRes == IlStatus.BacktrackLimitExceeded)
                {
                    var linFallback = ExecuteLinearFallback(text, startAt, scanFrom, anchoredAtScanFrom, captureRegisters, deadlineTicks, cancellation);
                    if (linFallback != MatchStatus.BacktrackLimitExceeded)
                        return linFallback;
                }
                // IlStatus.FallbackToVm (surrogate / non-ASCII Unicode / evicted module / stack overflow) -> Tier-0 Bytecode VM!
            }
#endif
        }

        // Engine 2: Tier-0 Bytecode VM
        var program = GetOrCompileBytecode();
        int vmBtBudget = Analyzed.IsLinearEligible && Mode != OnigExecutionMode.Interpreted ? BacktrackBudget : 0;
        if (anchoredAtScanFrom)
        {
            var vm = vmState ?? new BytecodeVmState();
            var atStatus = BytecodeInterpreter.MatchAt(
                program, text, scanFrom, startAt, captureRegisters, vm,
                priorWork: 0, priorMemo: 0, maxWork: maxWork, deadlineTicks: deadlineTicks, cancellation: cancellation);
            return atStatus;
        }

        var vmStatus = BytecodeInterpreter.Search(
            program, text, startAt, scanFrom, captureRegisters, vmState,
            backtrackBudget: vmBtBudget, maxWork: maxWork, deadlineTicks: deadlineTicks,
            cancellation: cancellation, requiredAt: requiredAt);

        if (vmStatus == MatchStatus.BacktrackLimitExceeded)
        {
            var linFallback = ExecuteLinearFallback(text, startAt, scanFrom, anchoredAtScanFrom: false, captureRegisters, deadlineTicks, cancellation);
            if (linFallback != MatchStatus.BacktrackLimitExceeded)
                return linFallback;

            // Not linear-eligible: re-run VM without backtrack limit (bounded by maxWork/timeout)
            return BytecodeInterpreter.Search(
                program, text, startAt, scanFrom, captureRegisters, vmState,
                backtrackBudget: 0, maxWork: maxWork, deadlineTicks: deadlineTicks,
                cancellation: cancellation, requiredAt: requiredAt);
        }

        return vmStatus;
    }

    [MethodImpl(Polyfill.AggressiveOptimization)]
    public unsafe MatchStatus IsMatchFast(
        ReadOnlySpan<char> text,
        int startAt,
        BytecodeVmState? vmState,
        ref int[]? ilBtStack,
        long maxWork,
        long deadlineTicks,
        CancellationToken cancellation)
    {
        if (cancellation.IsCancellationRequested) return MatchStatus.Cancelled;
        if (deadlineTicks != 0 && Stopwatch.GetTimestamp() >= deadlineTicks) return MatchStatus.TimedOut;

        if (Specialized is not null)
            return Specialized.IsMatchFast(text, startAt) ? MatchStatus.Matched : MatchStatus.NoMatch;

        int scanFrom = startAt;
        if (text.Length - scanFrom < Analyzed.MinLength)
            return MatchStatus.NoMatch;
        if (_fastRequiredLiteral is { } reqLit)
        {
            var slice = text.Slice(scanFrom);
            int rel = reqLit.Length == 1 ? slice.IndexOf(reqLit[0]) : slice.IndexOf(reqLit.AsSpan());
            if (rel < 0) return MatchStatus.NoMatch;
            if (_fastRequiredIsLeadingExact) scanFrom += rel;
        }
        else if (_fastRequiredUnits is { } reqUnits)
        {
            if (reqUnits.IndexOfMatch(text.Slice(scanFrom)) < 0) return MatchStatus.NoMatch;
        }

        if ((_preferLinear || _useLinearForIsMatch) && _linearEngine is not null)
        {
            var linStatus = _linearEngine.IsMatch(text, startAt, scanFrom, anchoredAtScanFrom: false, deadlineTicks, cancellation);
            if (linStatus != LinearStatus.FallbackToVm)
                return MapLinearStatus(linStatus);
        }

        if (!cancellation.CanBeCanceled && maxWork == DefaultMaxWork)
        {
            var jit = _jitArtifact;
            if (jit is null)
            {
                TickAutoTierUp();
                jit = _jitArtifact;
            }

            if (jit is not null)
            {
                Span<int> capBuf = Analyzed.HasBackreferences ? stackalloc int[GroupCount * 2] : default;
                int ilRes = RunIl(jit, text, startAt, scanFrom, anchoredAtScanFrom: false, capBuf, IlBacktrackBudget, ref ilBtStack, deadlineTicks);
                if (ilRes == IlStatus.Matched) return MatchStatus.Matched;
                if (ilRes == IlStatus.NoMatch) return MatchStatus.NoMatch;
                if (ilRes == IlStatus.TimedOut) return MatchStatus.TimedOut;
                if (ilRes == IlStatus.BacktrackLimitExceeded)
                {
                    var lin = ExecuteLinearIsMatchFallback(text, startAt, deadlineTicks, cancellation);
                    if (lin != MatchStatus.BacktrackLimitExceeded)
                        return lin;
                }
            }
#if !NETSTANDARD2_0
            else if (_microJitArtifact is { } mj)
            {
                int mjRes = RunMicroJit(mj, text, startAt, scanFrom, anchoredAtScanFrom: false, default, writeCaps: false, IlBacktrackBudget, deadlineTicks);
                if (mjRes == IlStatus.Matched) return MatchStatus.Matched;
                if (mjRes == IlStatus.NoMatch) return MatchStatus.NoMatch;
                if (mjRes == IlStatus.TimedOut) return MatchStatus.TimedOut;
                if (mjRes == IlStatus.BacktrackLimitExceeded)
                {
                    var lin = ExecuteLinearIsMatchFallback(text, startAt, deadlineTicks, cancellation);
                    if (lin != MatchStatus.BacktrackLimitExceeded)
                        return lin;
                }
            }
#endif
        }

        Span<int> smallCaps = GroupCount <= 16 ? stackalloc int[GroupCount * 2] : new int[GroupCount * 2];
        return Execute(text, startAt, startAt, anchoredAtScanFrom: false, smallCaps, vmState, ref ilBtStack, maxWork, deadlineTicks, cancellation, allowTier1: false);
    }

    [MethodImpl(Polyfill.AggressiveOptimization)]
    public int CountMatchesFast(
        ReadOnlySpan<char> input,
        int startAt,
        long deadlineTicks,
        TimeSpan matchTimeout)
    {
        if (Specialized is { } spec && deadlineTicks == 0)
            return spec.CountMatches(input, startAt);

        if (_jitArtifact is null)
            TickAutoTierUp();

#if !NETSTANDARD2_0
        // Whole-corpus native MicroJit count loop (single managed->native transition for the entire haystack!)
        if (!_preferLinear && _jitArtifact is null && _microJitArtifact is { } mj && !mj.UsesKeep && deadlineTicks == 0)
        {
            int mjCount = RunMicroJitCount(mj, input, startAt, IlBacktrackBudget);
            if (mjCount >= 0) return mjCount;
        }
#endif

        Span<int> regs = GroupCount <= 16 ? stackalloc int[GroupCount * 2] : new int[GroupCount * 2];
        int[]? bt = null;
        int count = 0;
        int pos = startAt;
        int len = input.Length;
        bool hasKeep = Analyzed.HasKeep;
        while (pos <= len)
        {
            var st = Execute(input, pos, pos, anchoredAtScanFrom: false, regs, vmState: null, ref bt, DefaultMaxWork, deadlineTicks, default, needAllCaptures: false);
            if (st == MatchStatus.TimedOut) throw new OnigMatchTimeoutException(Source, matchTimeout);
            if (st != MatchStatus.Matched) break;
            count++;
            int s = regs[0];
            int e = regs[1];
            if (hasKeep ? e <= pos : e <= s)
            {
                int advFrom = hasKeep ? pos : e;
                pos = advFrom < len && char.IsHighSurrogate(input[advFrom]) && advFrom + 1 < len ? advFrom + 2 : advFrom + 1;
            }
            else
            {
                pos = e;
            }
        }
        return count;
    }

#if !NETSTANDARD2_0
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe void ProbeWindowsStack(int bytes)
    {
        // Walk downward in guaranteed 2 KB (< 4 KB PAGE_GUARD) steps so Windows commits every stack page
        // before entering a MicroJit baseline function whose stack frame exceeds 4 KB.
        byte* page = stackalloc byte[2048];
        Volatile.Write(ref page[0], 0);
        if (bytes > 2048)
            ProbeWindowsStack(bytes - 2048);
    }

    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int RunMicroJit(
        CompiledMicroJitArtifact mj,
        ReadOnlySpan<char> text,
        int startAt,
        int scanFrom,
        bool anchoredAtScanFrom,
        Span<int> captureRegisters,
        bool writeCaps,
        int btBudget,
        long deadlineTicks)
    {
        mj.Touch();
        if (mj.WindowsStackProbeBytes > 0)
            ProbeWindowsStack(mj.WindowsStackProbeBytes);
        bool needCaps = writeCaps && mj.CaptureCount > 0 && captureRegisters.Length >= GroupCount * 2;
        int modeFlags = (anchoredAtScanFrom ? CompiledMicroJitArtifact.ModeMatchAt : CompiledMicroJitArtifact.ModeSearchOnce)
            | (needCaps ? CompiledMicroJitArtifact.FlagWriteCaps : 0);
        var execOpts = deadlineTicks != 0
            ? s_microJitTimeoutChunkFuel
            : (text.Length <= 512 || anchoredAtScanFrom ? s_microJitShortSuppressGc : s_microJitInfiniteFuel);

        try
        {
            long res;
            if (!mj.NeedsScratchBufferForMatch(needCaps))
            {
                res = mj.ExecFn.InvokeWithReadOnlyChars(text, scanFrom, startAt, modeFlags, btBudget, options: execOpts);
            }
            else if (needCaps && !mj.NeedsBacktrack && mj.LoopCount == 0 && mj.SnapshotCount == 0)
            {
                // Deterministic capturing pattern: write captures directly into caller's captureRegisters span!
                res = mj.ExecFn.InvokeWithCharsReadAndWrite(
                    text,
                    MemoryMarshal.Cast<int, char>(captureRegisters),
                    scanFrom, startAt, modeFlags, btBudget, options: execOpts);
            }
            else
            {
                int baseInts = mj.BaseScratchInts(needCaps);
                int minInts = baseInts + (mj.NeedsBacktrack ? 96 : 0);
                if (minInts <= 256)
                {
                    Span<int> scratch = stackalloc int[256];
                    res = mj.ExecFn.InvokeWithCharsReadAndWrite(
                        text,
                        MemoryMarshal.Cast<int, char>(scratch),
                        scanFrom, startAt, modeFlags, btBudget, options: execOpts);

                    if (res >= 0)
                    {
                        if (needCaps)
                            scratch.Slice(2, GroupCount * 2 - 2).CopyTo(captureRegisters.Slice(2, GroupCount * 2 - 2));
                        if (captureRegisters.Length >= 2)
                        {
                            captureRegisters[0] = (int)((ulong)res >> 32);
                            captureRegisters[1] = (int)(uint)res;
                        }
                        return IlStatus.Matched;
                    }
                    if (res == CompiledMicroJitArtifact.ResultStackOverflow)
                        return RunMicroJitPooled(mj, text, startAt, scanFrom, modeFlags, captureRegisters, needCaps, baseInts, btBudget, deadlineTicks, execOpts);
                }
                else
                {
                    return RunMicroJitPooled(mj, text, startAt, scanFrom, modeFlags, captureRegisters, needCaps, baseInts, btBudget, deadlineTicks, execOpts);
                }
            }

            if (res >= 0)
            {
                if (captureRegisters.Length >= 2)
                {
                    captureRegisters[0] = (int)((ulong)res >> 32);
                    captureRegisters[1] = (int)(uint)res;
                }
                return IlStatus.Matched;
            }
            if (res == CompiledMicroJitArtifact.ResultNoMatch)
                return IlStatus.NoMatch;
            if (res == CompiledMicroJitArtifact.ResultBacktrackLimitExceeded)
                return IlStatus.BacktrackLimitExceeded;
        }
        catch (JitTrapException ex) when (ex.Trap == TrapKind.FuelExhausted)
        {
            if (deadlineTicks != 0 && Stopwatch.GetTimestamp() >= deadlineTicks)
                return IlStatus.TimedOut;
        }
        catch (ObjectDisposedException)
        {
            // Concurrent cache eviction / Gen2 idle reclamation race: fall back cleanly to Tier-0 Bytecode VM
        }

        return IlStatus.FallbackToVm;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private int RunMicroJitPooled(
        CompiledMicroJitArtifact mj,
        ReadOnlySpan<char> text,
        int startAt,
        int scanFrom,
        int modeFlags,
        Span<int> captureRegisters,
        bool needCaps,
        int baseInts,
        int btBudget,
        long deadlineTicks,
        ExecutionOptions execOpts)
    {
        int[] rented = ArrayPool<int>.Shared.Rent(Math.Max(16_384, baseInts + 1024));
        try
        {
            long res = mj.ExecFn.InvokeWithCharsReadAndWrite(
                text,
                MemoryMarshal.Cast<int, char>(rented.AsSpan()),
                scanFrom, startAt, modeFlags, btBudget, options: execOpts);

            if (res >= 0)
            {
                if (needCaps)
                    rented.AsSpan(2, GroupCount * 2 - 2).CopyTo(captureRegisters.Slice(2, GroupCount * 2 - 2));
                if (captureRegisters.Length >= 2)
                {
                    captureRegisters[0] = (int)((ulong)res >> 32);
                    captureRegisters[1] = (int)(uint)res;
                }
                return IlStatus.Matched;
            }
            if (res == CompiledMicroJitArtifact.ResultNoMatch)
                return IlStatus.NoMatch;
            if (res == CompiledMicroJitArtifact.ResultBacktrackLimitExceeded)
                return IlStatus.BacktrackLimitExceeded;
        }
        catch (JitTrapException ex) when (ex.Trap == TrapKind.FuelExhausted)
        {
            if (deadlineTicks != 0 && Stopwatch.GetTimestamp() >= deadlineTicks)
                return IlStatus.TimedOut;
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            ArrayPool<int>.Shared.Return(rented);
        }

        return IlStatus.FallbackToVm;
    }

    [SkipLocalsInit]
    [MethodImpl(MethodImplOptions.NoInlining)]
    private int RunMicroJitCount(
        CompiledMicroJitArtifact mj,
        ReadOnlySpan<char> text,
        int startAt,
        int btBudget)
    {
        mj.Touch();
        if (mj.WindowsStackProbeBytes > 0)
            ProbeWindowsStack(mj.WindowsStackProbeBytes);
        var execOpts = text.Length <= 512 ? s_microJitShortSuppressGc : s_microJitInfiniteFuel;
        try
        {
            long res;
            if (!mj.NeedsScratchBufferForCount)
            {
                res = mj.ExecFn.InvokeWithReadOnlyChars(
                    text,
                    startAt,
                    startAt,
                    CompiledMicroJitArtifact.ModeCountMatches,
                    btBudget,
                    options: execOpts);
            }
            else
            {
                int baseInts = mj.BaseScratchInts(captureNeeded: false);
                int minInts = baseInts + (mj.NeedsBacktrack ? 96 : 0);
                if (minInts <= 256)
                {
                    Span<int> scratch = stackalloc int[256];
                    res = mj.ExecFn.InvokeWithCharsReadAndWrite(
                        text,
                        MemoryMarshal.Cast<int, char>(scratch),
                        startAt,
                        startAt,
                        CompiledMicroJitArtifact.ModeCountMatches,
                        btBudget,
                        options: execOpts);

                    if (res == CompiledMicroJitArtifact.ResultStackOverflow)
                    {
                        int[] rented = ArrayPool<int>.Shared.Rent(Math.Max(16_384, baseInts + 1024));
                        try
                        {
                            res = mj.ExecFn.InvokeWithCharsReadAndWrite(
                                text,
                                MemoryMarshal.Cast<int, char>(rented.AsSpan()),
                                startAt,
                                startAt,
                                CompiledMicroJitArtifact.ModeCountMatches,
                                btBudget,
                                options: execOpts);
                        }
                        finally
                        {
                            ArrayPool<int>.Shared.Return(rented);
                        }
                    }
                }
                else
                {
                    int[] rented = ArrayPool<int>.Shared.Rent(Math.Max(16_384, baseInts + 1024));
                    try
                    {
                        res = mj.ExecFn.InvokeWithCharsReadAndWrite(
                            text,
                            MemoryMarshal.Cast<int, char>(rented.AsSpan()),
                            startAt,
                            startAt,
                            CompiledMicroJitArtifact.ModeCountMatches,
                            btBudget,
                            options: execOpts);
                    }
                    finally
                    {
                        ArrayPool<int>.Shared.Return(rented);
                    }
                }
            }

            if (res >= 0)
                return (int)res;
        }
        catch (JitTrapException)
        {
        }
        catch (ObjectDisposedException)
        {
        }

        return -1;
    }
#endif

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal unsafe int RunIl(
        CompiledIlArtifact jit,
        ReadOnlySpan<char> text,
        int startAt,
        int scanFrom,
        bool anchoredAtScanFrom,
        Span<int> captureRegisters,
        int btBudget,
        ref int[]? callerBtStack,
        long deadlineTicks)
    {
        var res = jit.Resources;
        // Hot path (OnigWorkspace, OnigScanner, or non-backtracking patterns): ZERO try/finally EH frame overhead!
        if (!res.NeedsBacktrack || callerBtStack is not null)
        {
            fixed (char* pText = &MemoryMarshal.GetReference(text))
            {
                if (captureRegisters.Length >= GroupCount * 2)
                {
                    fixed (int* pCaps = &MemoryMarshal.GetReference(captureRegisters))
                    {
                        return jit.Delegate(pText, text.Length, startAt, scanFrom, anchoredAtScanFrom, pCaps, res, btBudget, ref callerBtStack, deadlineTicks);
                    }
                }
                return jit.Delegate(pText, text.Length, startAt, scanFrom, anchoredAtScanFrom, null, res, btBudget, ref callerBtStack, deadlineTicks);
            }
        }

        return RunIlWithThreadStaticStack(jit, text, startAt, scanFrom, anchoredAtScanFrom, captureRegisters, btBudget, deadlineTicks);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private unsafe int RunIlWithThreadStaticStack(
        CompiledIlArtifact jit,
        ReadOnlySpan<char> text,
        int startAt,
        int scanFrom,
        bool anchoredAtScanFrom,
        Span<int> captureRegisters,
        int btBudget,
        long deadlineTicks)
    {
        var res = jit.Resources;
        int[]? localBt = t_ilBtStack;
        t_ilBtStack = null;
        try
        {
            fixed (char* pText = &MemoryMarshal.GetReference(text))
            {
                if (captureRegisters.Length >= GroupCount * 2)
                {
                    fixed (int* pCaps = &MemoryMarshal.GetReference(captureRegisters))
                    {
                        return jit.Delegate(pText, text.Length, startAt, scanFrom, anchoredAtScanFrom, pCaps, res, btBudget, ref localBt, deadlineTicks);
                    }
                }
                return jit.Delegate(pText, text.Length, startAt, scanFrom, anchoredAtScanFrom, null, res, btBudget, ref localBt, deadlineTicks);
            }
        }
        finally
        {
            t_ilBtStack = localBt;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private MatchStatus ExecuteLinearFallback(
        ReadOnlySpan<char> text,
        int startAt,
        int scanFrom,
        bool anchoredAtScanFrom,
        Span<int> captureRegisters,
        long deadlineTicks,
        CancellationToken cancellation)
    {
        if (Analyzed.IsLinearEligible)
        {
            var linear = GetOrBuildLinearEngine();
            if (linear is not null)
            {
                _preferLinear = true;
                var st = linear.TryMatch(text, startAt, scanFrom, anchoredAtScanFrom, captureRegisters, deadlineTicks, cancellation);
                if (st != LinearStatus.FallbackToVm)
                    return MapLinearStatus(st);
            }
        }
        return MatchStatus.BacktrackLimitExceeded;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private MatchStatus ExecuteLinearIsMatchFallback(
        ReadOnlySpan<char> text,
        int startAt,
        long deadlineTicks,
        CancellationToken cancellation)
    {
        if (Analyzed.IsLinearEligible)
        {
            var linear = GetOrBuildLinearEngine();
            if (linear is not null)
            {
                _preferLinear = true;
                var st = linear.IsMatch(text, startAt, startAt, anchoredAtScanFrom: false, deadlineTicks, cancellation);
                if (st != LinearStatus.FallbackToVm)
                    return MapLinearStatus(st);
            }
        }
        return MatchStatus.BacktrackLimitExceeded;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static MatchStatus MapLinearStatus(LinearStatus st) => st switch
    {
        LinearStatus.Matched => MatchStatus.Matched,
        LinearStatus.NoMatch => MatchStatus.NoMatch,
        LinearStatus.TimedOut => MatchStatus.TimedOut,
        LinearStatus.Cancelled => MatchStatus.Cancelled,
        _ => MatchStatus.BacktrackLimitExceeded,
    };
}

/// <summary>
/// High-performance Oniguruma 6.9.10 regular expression engine powered by Regine's 5-engine tiered architecture:
/// SIMD fast paths, Tier-0 Bytecode VM, Tier-1 MicroJit Native x64/ARM64 JIT (100% NativeAOT-compatible),
/// Tier-2 DynamicMethod IL JIT with tick-based auto tier-up, lock-free XxHash64 caches with automatic Gen2 GC
/// native memory reclamation, and Linear Lazy DFA / PikeVM ReDoS fallback.
/// Thread-safe and immutable once created.
/// </summary>
public sealed class OnigRegex
{
    private readonly CompiledOnigCore _core;
    private readonly TimeSpan _matchTimeout;
    private readonly OnigOptions _options;

    internal CompiledOnigCore Core => _core;

    public static bool IsDynamicCodeSupported => Polyfill.IsDynamicCodeSupported && !CompiledOnigCore.DisableDynamicCodeForTesting;

    /// <summary>
    /// Returns true if the current OS and CPU support MicroJit native x86-64 / ARM64 machine-code generation.
    /// </summary>
    public static bool IsMicroJitSupported => MicroJitCompiler.IsSupported;

    public OnigRegex(string pattern, OnigPatternOptions patternOptions = OnigPatternOptions.None)
        : this(pattern, patternOptions, OnigOptions.Default)
    {
    }

    public OnigRegex(string pattern, OnigPatternOptions patternOptions, OnigOptions options)
    {
        if (pattern is null) throw new ArgumentNullException(nameof(pattern));
        options = options.NormalizeAndValidate();

        if (!TryCompileCore(pattern, patternOptions, options, out var core, out var diag))
            throw new OnigSyntaxException(diag);

        _core = core!;
        _options = options;
        _matchTimeout = options.MatchTimeout;
    }

    private OnigRegex(CompiledOnigCore core, OnigOptions options)
    {
        _core = core;
        _options = options;
        _matchTimeout = options.MatchTimeout;
    }

    public static bool TryCreate(
        string pattern,
        OnigPatternOptions patternOptions,
        OnigOptions options,
        out OnigRegex? regex,
        out OnigDiagnostic diagnostic)
    {
        if (pattern is null) throw new ArgumentNullException(nameof(pattern));
        options = options.NormalizeAndValidate();

        if (!TryCompileCore(pattern, patternOptions, options, out var core, out diagnostic))
        {
            regex = null;
            return false;
        }

        regex = new OnigRegex(core!, options);
        return true;
    }

    public static bool TryCreate(
        string pattern,
        OnigPatternOptions patternOptions,
        out OnigRegex? regex,
        out OnigDiagnostic diagnostic) =>
        TryCreate(pattern, patternOptions, OnigOptions.Default, out regex, out diagnostic);

    public static OnigRegex Parse(
        string pattern,
        OnigPatternOptions patternOptions = OnigPatternOptions.None,
        OnigOptions? options = null) =>
        new(pattern, patternOptions, options ?? OnigOptions.Default);

    private static bool TryCompileCore(
        string pattern,
        OnigPatternOptions patternOptions,
        OnigOptions options,
        out CompiledOnigCore? core,
        out OnigDiagnostic diagnostic)
    {
        return options.UseCache
            ? OnigCache.TryGetOrCompile(pattern, patternOptions, options, out core, out diagnostic)
            : CompiledOnigCore.TryCreate(pattern, patternOptions, options, isCached: false, out core, out diagnostic);
    }

    public string Source => _core.Source;
    public OnigPatternOptions PatternOptions => _core.PatternOptions;
    public OnigOptions Options => _options;
    public OnigExecutionMode ExecutionMode => _core.Mode;
    public bool IsTier1Compiled => _core.IsTier1Compiled;
    public bool IsMicroJitCompiled => _core.IsMicroJitCompiled;
    public bool DisableIlCompilation => _core.DisableIlCompilation;
    public bool DisableMicroJitCompilation => _core.DisableMicroJitCompilation;
    public bool IsSpecializedFastPath => _core.Specialized is not null;
    public PrefilterKind PrefilterKind => _core.Analyzed.Prefilter.Kind;
    public int GroupCount => _core.GroupCount;
    public int CaptureCount => _core.CaptureCount;

    public string? GetGroupName(int groupIndex)
    {
        var names = _core.Analyzed.Parsed.GroupNames;
        return (uint)groupIndex < (uint)names.Length ? names[groupIndex] : null;
    }

    public ReadOnlySpan<int> GetGroupNumbers(string name)
    {
        if (name is null) throw new ArgumentNullException(nameof(name));
        var map = _core.Analyzed.Parsed.NamedCaptures;
        return map is not null && map.TryGetValue(name, out var arr) ? arr : default;
    }

    public OnigWorkspace CreateWorkspace() => new(this);

    [MethodImpl(Polyfill.AggressiveOptimization)]
    public bool IsMatch(ReadOnlySpan<char> input, int startAt = 0)
    {
        if ((uint)startAt > (uint)input.Length)
            throw new ArgumentOutOfRangeException(nameof(startAt));

        long deadline = CompiledOnigCore.ComputeDeadline(_matchTimeout);
        int[]? bt = null;
        var st = _core.IsMatchFast(input, startAt, vmState: null, ref bt, _core.DefaultMaxWork, deadline, default);
        if (st == MatchStatus.TimedOut) throw new OnigMatchTimeoutException(Source, _matchTimeout);
        return st == MatchStatus.Matched;
    }

    public bool IsMatch(string input, int startAt = 0)
    {
        if (input is null) throw new ArgumentNullException(nameof(input));
        return IsMatch(input.AsSpan(), startAt);
    }

    [MethodImpl(Polyfill.AggressiveOptimization)]
    public bool TryFind(ReadOnlySpan<char> input, int startAt, out OnigMatchSpan match) =>
        Find(input, startAt, out match, default) == OnigSearchStatus.Match;

    [MethodImpl(Polyfill.AggressiveOptimization)]
    public OnigSearchStatus Find(
        ReadOnlySpan<char> input,
        int startAt,
        out OnigMatchSpan match,
        OnigMatchOptions options = default)
    {
        if ((uint)startAt > (uint)input.Length)
            throw new ArgumentOutOfRangeException(nameof(startAt));

        match = default;
        long maxWork = options.MaxWork ?? _core.DefaultMaxWork;
        TimeSpan timeout = options.Timeout ?? _matchTimeout;
        long deadline = CompiledOnigCore.ComputeDeadline(timeout);
        bool customBudget = options.MaxWork.HasValue;

        Span<int> caps = _core.GroupCount <= 16 ? stackalloc int[_core.GroupCount * 2] : new int[_core.GroupCount * 2];
        int[]? bt = null;
        var st = _core.Execute(
            input, startAt, startAt, anchoredAtScanFrom: false, caps, vmState: null, ref bt,
            maxWork, deadline, options.CancellationToken, allowTier1: !customBudget, needAllCaptures: false);

        if (st == MatchStatus.Matched)
        {
            match = new OnigMatchSpan(caps[0], caps[1] - caps[0]);
            return OnigSearchStatus.Match;
        }
        return MapStatus(st);
    }

    [MethodImpl(Polyfill.AggressiveOptimization)]
    public OnigSearchStatus FindCaptures(
        ReadOnlySpan<char> input,
        int startAt,
        Span<OnigCapture> captures,
        out int count,
        OnigMatchOptions options = default)
    {
        if ((uint)startAt > (uint)input.Length)
            throw new ArgumentOutOfRangeException(nameof(startAt));

        count = 0;
        if (captures.Length < _core.GroupCount)
            return OnigSearchStatus.DestinationTooSmall;

        long maxWork = options.MaxWork ?? _core.DefaultMaxWork;
        TimeSpan timeout = options.Timeout ?? _matchTimeout;
        long deadline = CompiledOnigCore.ComputeDeadline(timeout);
        bool customBudget = options.MaxWork.HasValue;

        Span<int> regs = _core.GroupCount <= 16 ? stackalloc int[_core.GroupCount * 2] : new int[_core.GroupCount * 2];
        int[]? bt = null;
        var st = _core.Execute(
            input, startAt, startAt, anchoredAtScanFrom: false, regs, vmState: null, ref bt,
            maxWork, deadline, options.CancellationToken, allowTier1: !customBudget);

        if (st == MatchStatus.Matched)
        {
            FillCaptures(regs, captures, _core.GroupCount);
            count = _core.GroupCount;
            return OnigSearchStatus.Match;
        }
        return MapStatus(st);
    }

    /// <summary>
    /// Raw Regine-style zero-allocation match filling <paramref name="captureRegisters"/> with [start0, end0, start1, end1, ...].
    /// </summary>
    [MethodImpl(Polyfill.AggressiveOptimization)]
    public bool TryMatch(ReadOnlySpan<char> input, int startAt, Span<int> captureRegisters)
    {
        if ((uint)startAt > (uint)input.Length)
            throw new ArgumentOutOfRangeException(nameof(startAt));
        if (captureRegisters.Length < _core.GroupCount * 2)
            throw new ArgumentException($"captureRegisters must have length at least {_core.GroupCount * 2}.", nameof(captureRegisters));

        long deadline = CompiledOnigCore.ComputeDeadline(_matchTimeout);
        int[]? bt = null;
        var st = _core.Execute(input, startAt, startAt, anchoredAtScanFrom: false, captureRegisters, vmState: null, ref bt, _core.DefaultMaxWork, deadline, default);
        if (st == MatchStatus.TimedOut) throw new OnigMatchTimeoutException(Source, _matchTimeout);
        return st == MatchStatus.Matched;
    }

    public OnigMatch? Match(string input, int startAt = 0)
    {
        if (input is null) throw new ArgumentNullException(nameof(input));
        if ((uint)startAt > (uint)input.Length)
            throw new ArgumentOutOfRangeException(nameof(startAt));

        long deadline = CompiledOnigCore.ComputeDeadline(_matchTimeout);
        int[] regs = new int[_core.GroupCount * 2];
        int[]? bt = null;
        var st = _core.Execute(input.AsSpan(), startAt, startAt, anchoredAtScanFrom: false, regs, vmState: null, ref bt, _core.DefaultMaxWork, deadline, default);
        if (st == MatchStatus.TimedOut) throw new OnigMatchTimeoutException(Source, _matchTimeout);
        if (st != MatchStatus.Matched) return null;
        return new OnigMatch(input, regs, _core.Analyzed.Parsed.GroupNames);
    }

    [MethodImpl(Polyfill.AggressiveOptimization)]
    public int Count(ReadOnlySpan<char> input, int startAt = 0)
    {
        if ((uint)startAt > (uint)input.Length)
            throw new ArgumentOutOfRangeException(nameof(startAt));

        long deadline = CompiledOnigCore.ComputeDeadline(_matchTimeout);
        return _core.CountMatchesFast(input, startAt, deadline, _matchTimeout);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static void FillCaptures(ReadOnlySpan<int> regs, Span<OnigCapture> dest, int groupCount)
    {
        for (int g = 0; g < groupCount; g++)
        {
            int s = regs[2 * g];
            int e = regs[2 * g + 1];
            dest[g] = e >= 0 ? new OnigCapture(true, s, e - s) : new OnigCapture(false, -1, 0);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static OnigSearchStatus MapStatus(MatchStatus st) => st switch
    {
        MatchStatus.Matched => OnigSearchStatus.Match,
        MatchStatus.NoMatch => OnigSearchStatus.NoMatch,
        MatchStatus.TimedOut => OnigSearchStatus.TimedOut,
        MatchStatus.Cancelled => OnigSearchStatus.Cancelled,
        MatchStatus.WorkLimitExceeded or MatchStatus.BacktrackLimitExceeded => OnigSearchStatus.LimitExceeded,
        _ => OnigSearchStatus.NoMatch,
    };
}
