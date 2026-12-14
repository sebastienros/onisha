using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Onisha.Analysis;
using Onisha.Bytecode;
using Onisha.Compiler;
using Onisha.FastPaths;
using Onisha.Linear;
using Onisha.Parser;

namespace Onisha;

/// <summary>
/// Immutable, thread-safe compiled Oniguruma core (shared across <see cref="OnigRegex"/> instances &amp; cached by <see cref="OnigCache"/>).
/// Orchestrates all 4 execution engines (copied from Regine):
///   1. Zero-Compile Specialized SIMD Fast Paths (Literal, MultiLiteral AVX2 Teddy, CharClassRun, Identifier, LookaheadLiteral)
///   2. Tier-0 Oniguruma Bytecode VM (instant cold first run + 100% full Oniguruma 6.9.10 feature coverage)
///   3. Tier-1 DynamicMethod IL JIT (automatic tick-based tier-up on repeated runs, works on net481, net10.0, net11.0!)
///   4. Non-Backtracking Linear-Time Engine (Minterm Lazy DFA + PikeVM ReDoS fallback!)
/// </summary>
internal sealed class CompiledOnigCore
{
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
    public readonly bool DisableIlCompilation;
    public readonly int MaxIlExpandedNodes;
    public readonly bool IsCached;

    // Fast-fail upfront prefilters (avoid RunIl/fixed/VM entry on non-matching lines!)
    private readonly string? _fastRequiredLiteral;
    private readonly bool _fastRequiredIsLeadingExact;
    private readonly Simd.SimdScanners.CompiledCharClass? _fastRequiredUnits;

    // Tier-1 JIT state
    private volatile CompiledIlArtifact? _jitArtifact;
    private int _ticks;
    private int _tierUpState; // 0 = not started, 1 = compiling/done, 2 = ineligible/evicted

    // Optional test override to exercise !IsDynamicCodeSupported (NativeAOT) path on JIT runtimes
    internal static bool DisableDynamicCodeForTesting;

    // Linear engine (lazily populated on ReDoS fallback, ambiguous nested quantifiers, AOT/NoIl IsMatch, or Linear mode)
    private volatile LinearEngine? _linearEngine;
    private volatile bool _preferLinear;
    private volatile bool _useLinearForIsMatch;
    private bool _linearAttempted;

    // Reusable per-thread Tier-1 backtrack stack (zero alloc on warm calls!)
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
        DisableIlCompilation = options.DisableIlCompilation;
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
                TryTierUpToIl();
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

    internal CompiledIlArtifact? JitArtifact => _jitArtifact;

    internal void EvictIl(CompiledIlArtifact expected)
    {
        if (ReferenceEquals(Interlocked.CompareExchange(ref _jitArtifact, null, expected), expected))
        {
            Interlocked.Exchange(ref _tierUpState, 2);
            if (_bytecode is not { IsDeterministic: true }
                && Analyzed.IsLinearEligible && GetOrBuildLinearEngine() is { SupportsLazyDfa: true })
            {
                _useLinearForIsMatch = true;
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal void TryTierUpToIl()
    {
        if (Interlocked.CompareExchange(ref _tierUpState, 1, 0) != 0)
            return;

        if (!DisableIlCompilation && MaxIlExpandedNodes > 0
            && (!IsCached || OnigCache.IlMaxSize > 0)
            && Polyfill.IsDynamicCodeSupported && !DisableDynamicCodeForTesting)
        {
            CompiledIlArtifact? compiled = IsCached
                ? OnigCache.TryGetCachedIl(Source, PatternOptions, MaxIlExpandedNodes, this)
                : null;

            bool fromIlCache = compiled is not null;
            compiled ??= IlCompiler.TryCompile(Analyzed, MaxIlExpandedNodes);

            if (compiled is not null)
            {
                _jitArtifact = compiled;
                if (IsCached && !fromIlCache)
                {
                    OnigCache.StoreCachedIl(Source, PatternOptions, MaxIlExpandedNodes, compiled, this);
                }
                return;
            }
        }

        _tierUpState = 2;
        if (_bytecode is not { IsDeterministic: true }
            && Analyzed.IsLinearEligible && GetOrBuildLinearEngine() is { SupportsLazyDfa: true })
        {
            _useLinearForIsMatch = true;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal CompiledIlArtifact? GetOrTickIl()
    {
        var jit = _jitArtifact;
        if (jit is not null) return jit;

        if (Mode == OnigExecutionMode.AutoTierUp && _tierUpState == 0)
        {
            if (Interlocked.Increment(ref _ticks) > TierUpThreshold)
            {
                TryTierUpToIl();
                return _jitArtifact;
            }
        }
        return null;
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
        bool allowTier1 = true)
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

        // Upfront inline fast-fail on required literal / tiny ASCII required-units class (skips RunIl/fixed/VM on non-matching lines!)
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

        // Engine 4 (Linear Mode or promoted ReDoS-safe pattern): Lazy DFA / PikeVM
        if (_preferLinear && _linearEngine is not null && !cancellation.CanBeCanceled)
        {
            var linStatus = _linearEngine.TryMatch(text, startAt, scanFrom, anchoredAtScanFrom, captureRegisters, deadlineTicks, cancellation);
            if (linStatus != LinearStatus.FallbackToVm)
                return MapLinearStatus(linStatus);
        }

        // Engine 3: Tier-1 DynamicMethod IL JIT (when not constrained by custom tight MaxWork or cancellation)
        if (allowTier1 && !cancellation.CanBeCanceled)
        {
            var jit = GetOrTickIl();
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
            var jit = GetOrTickIl();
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
        }

        Span<int> smallCaps = GroupCount <= 16 ? stackalloc int[GroupCount * 2] : new int[GroupCount * 2];
        return Execute(text, startAt, startAt, anchoredAtScanFrom: false, smallCaps, vmState, ref ilBtStack, maxWork, deadlineTicks, cancellation, allowTier1: false);
    }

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
/// High-performance Oniguruma 6.9.10 regular expression engine powered by Regine's 4-engine tiered architecture:
/// SIMD fast paths, Tier-0 Bytecode VM, Tier-1 DynamicMethod IL JIT with tick-based auto tier-up,
/// lock-free XxHash64 Bytecode + 4-way IL caches, and Linear Lazy DFA / PikeVM ReDoS fallback.
/// Thread-safe and immutable once created.
/// </summary>
public sealed class OnigRegex
{
    private readonly CompiledOnigCore _core;
    private readonly TimeSpan _matchTimeout;
    private readonly OnigOptions _options;

    internal CompiledOnigCore Core => _core;

    public static bool IsDynamicCodeSupported => Polyfill.IsDynamicCodeSupported && !CompiledOnigCore.DisableDynamicCodeForTesting;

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
            maxWork, deadline, options.CancellationToken, allowTier1: !customBudget);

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

        if (_core.Specialized is { } spec && _matchTimeout == Timeout.InfiniteTimeSpan)
            return spec.CountMatches(input, startAt);

        long deadline = CompiledOnigCore.ComputeDeadline(_matchTimeout);
        Span<int> regs = _core.GroupCount <= 16 ? stackalloc int[_core.GroupCount * 2] : new int[_core.GroupCount * 2];
        int[]? bt = null;
        int count = 0;
        int pos = startAt;
        int len = input.Length;
        while (pos <= len)
        {
            var st = _core.Execute(input, pos, pos, anchoredAtScanFrom: false, regs, vmState: null, ref bt, _core.DefaultMaxWork, deadline, default);
            if (st == MatchStatus.TimedOut) throw new OnigMatchTimeoutException(Source, _matchTimeout);
            if (st != MatchStatus.Matched) break;
            count++;
            int s = regs[0];
            int e = regs[1];
            if (e <= pos)
                pos = pos < len && char.IsHighSurrogate(input[pos]) && pos + 1 < len ? pos + 2 : pos + 1;
            else
                pos = e;
        }
        return count;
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
