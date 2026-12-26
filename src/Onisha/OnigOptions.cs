namespace Onisha;

/// <summary>
/// Oniguruma pattern compile flags (matching Oniguruma 6.9.10 ONIG_OPTION_*).
/// </summary>
[Flags]
public enum OnigPatternOptions
{
    None = 0,
    /// <summary>ONIG_OPTION_IGNORECASE: case-insensitive matching (with multi-code-point folds).</summary>
    IgnoreCase = 1 << 0,
    /// <summary>ONIG_OPTION_MULTILINE: '.' matches newline ('\n').</summary>
    Multiline = 1 << 1,
    /// <summary>ONIG_OPTION_EXTEND: ignore unescaped whitespace and '#' comments in pattern.</summary>
    Extended = 1 << 2,
    /// <summary>ONIG_OPTION_CAPTURE_GROUP: unnamed groups still capture even when named groups exist (TextMate default).</summary>
    CaptureGroup = 1 << 3,
    /// <summary>ONIG_OPTION_DONT_CAPTURE_GROUP: only named groups capture; unnamed groups are non-capturing.</summary>
    DontCaptureGroup = 1 << 4,
}

public enum OnigExecutionMode : byte
{
    /// <summary>
    /// 3-tier automatic tier-up: starts with zero-compile SIMD fast paths or Tier-0 bytecode VM,
    /// promotes to Tier-1 MicroJit native baseline JIT after <see cref="OnigOptions.TierUpThreshold"/> executions
    /// (works on NativeAOT), and promotes hot patterns to Tier-2 DynamicMethod IL JIT after
    /// <see cref="OnigOptions.IlTierUpThreshold"/> executions when dynamic IL is supported and enabled.
    /// </summary>
    AutoTierUp = 0,

    /// <summary>
    /// Tier-0 bytecode VM and zero-compile specialized SIMD fast paths only (no IL emission, no MicroJit emission, no Lazy DFA promotion).
    /// </summary>
    Interpreted = 1,

    /// <summary>
    /// Eagerly compiles to DynamicMethod IL on construction (still uses specialized fast paths when strictly faster,
    /// and falls back gracefully to MicroJit or Tier-0 Bytecode VM if IL is disabled or unsupported).
    /// </summary>
    Compiled = 2,

    /// <summary>
    /// Uses non-backtracking linear-time Lazy DFA / PikeVM when eligible, falling back to AutoTierUp otherwise.
    /// </summary>
    Linear = 3,

    /// <summary>
    /// Compiles eagerly to native x86-64 / ARM64 machine code using MicroJit (NativeAOT-compatible, zero Reflection.Emit;
    /// still uses specialized fast paths when strictly faster, and falls back cleanly to Tier-0 Bytecode VM if unsupported).
    /// </summary>
    MicroJit = 4,
}

public enum OnigDiagnosticCode
{
    None = 0,
    InvalidSyntax = 1,
    InvalidPatternEncoding = 2,
    UnsupportedFeature = 3,
    PatternLimitExceeded = 4,
    NestingLimitExceeded = 5,
    CaptureLimitExceeded = 6,
    ProgramLimitExceeded = 7,
    ClassLimitExceeded = 8,
}

public readonly record struct OnigDiagnostic(OnigDiagnosticCode Code, int Offset, int Length, string Message);

public enum OnigSearchStatus : byte
{
    NoMatch = 0,
    Match = 1,
    LimitExceeded = 2,
    TimedOut = 3,
    Cancelled = 4,
    DestinationTooSmall = 5,
}

internal enum MatchStatus : byte
{
    NoMatch = 0,
    Matched = 1,
    BacktrackLimitExceeded = 2,
    TimedOut = 3,
    Cancelled = 4,
    WorkLimitExceeded = 5,
}

/// <summary>
/// Compilation &amp; execution options for <see cref="OnigRegex"/> (mirroring Regine's RegExpOptions).
/// </summary>
public readonly struct OnigOptions
{
    public const int DefaultTierUpThreshold = 2;
    public const int DefaultIlTierUpThreshold = 32;
    public const int DefaultBacktrackBudget = 4_096;
    public const int DefaultMaxIlExpandedNodes = 768;
    public const int DefaultMaxPatternLength = 65_536;
    public const int DefaultMaxNestingDepth = 256;
    public const int DefaultMaxCaptureGroups = 4096;
    public const long DefaultMaxWork = 10_000_000;

    public static readonly TimeSpan InfiniteMatchTimeout = Timeout.InfiniteTimeSpan;

    private readonly bool _initialized;

    public OnigOptions()
    {
        _initialized = true;
        ExecutionMode = OnigExecutionMode.AutoTierUp;
        TierUpThreshold = DefaultTierUpThreshold;
        IlTierUpThreshold = DefaultIlTierUpThreshold;
        BacktrackBudget = DefaultBacktrackBudget;
        MaxWork = DefaultMaxWork;
        UseCache = true;
        DisableIlCompilation = false;
        DisableMicroJitCompilation = false;
        MatchTimeout = InfiniteMatchTimeout;
        MaxIlExpandedNodes = DefaultMaxIlExpandedNodes;
        MaxPatternLength = DefaultMaxPatternLength;
        MaxNestingDepth = DefaultMaxNestingDepth;
        MaxCaptureGroups = DefaultMaxCaptureGroups;
    }

    internal OnigOptions NormalizeAndValidate()
    {
        var opts = _initialized ? this : Default;
        if (opts.MatchTimeout != InfiniteMatchTimeout && opts.MatchTimeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(MatchTimeout), opts.MatchTimeout, "MatchTimeout must be greater than TimeSpan.Zero or Timeout.InfiniteTimeSpan.");
        if (opts.TierUpThreshold < 0)
            throw new ArgumentOutOfRangeException(nameof(TierUpThreshold), opts.TierUpThreshold, "TierUpThreshold cannot be negative.");
        if (opts.IlTierUpThreshold < 0)
            throw new ArgumentOutOfRangeException(nameof(IlTierUpThreshold), opts.IlTierUpThreshold, "IlTierUpThreshold cannot be negative.");
        if (opts.BacktrackBudget < 0)
            throw new ArgumentOutOfRangeException(nameof(BacktrackBudget), opts.BacktrackBudget, "BacktrackBudget cannot be negative.");
        if (opts.MaxWork < 0)
            throw new ArgumentOutOfRangeException(nameof(MaxWork), opts.MaxWork, "MaxWork cannot be negative.");
        if (opts.MaxIlExpandedNodes < 0)
            throw new ArgumentOutOfRangeException(nameof(MaxIlExpandedNodes), opts.MaxIlExpandedNodes, "MaxIlExpandedNodes cannot be negative.");
        if (opts.MaxPatternLength < 0)
            throw new ArgumentOutOfRangeException(nameof(MaxPatternLength), opts.MaxPatternLength, "MaxPatternLength cannot be negative.");
        if (opts.MaxNestingDepth <= 0)
            throw new ArgumentOutOfRangeException(nameof(MaxNestingDepth), opts.MaxNestingDepth, "MaxNestingDepth must be positive.");
        if (opts.MaxCaptureGroups <= 0)
            throw new ArgumentOutOfRangeException(nameof(MaxCaptureGroups), opts.MaxCaptureGroups, "MaxCaptureGroups must be positive.");
        return opts;
    }

    public static OnigOptions Default => new();

    /// <summary>TextMate grammar preset with raised compile limits (4 Mi pattern units, 4096 nesting, 32767 groups).</summary>
    public static OnigOptions TextMate => new()
    {
        ExecutionMode = OnigExecutionMode.AutoTierUp,
        TierUpThreshold = DefaultTierUpThreshold,
        IlTierUpThreshold = DefaultIlTierUpThreshold,
        BacktrackBudget = DefaultBacktrackBudget,
        MaxWork = DefaultMaxWork,
        UseCache = true,
        DisableIlCompilation = false,
        DisableMicroJitCompilation = false,
        MaxIlExpandedNodes = DefaultMaxIlExpandedNodes,
        MaxPatternLength = 1 << 22,
        MaxNestingDepth = 4096,
        MaxCaptureGroups = 32767,
    };

    /// <summary>Eagerly compiles directly to DynamicMethod IL on construction.</summary>
    public static OnigOptions Compiled => new()
    {
        ExecutionMode = OnigExecutionMode.Compiled,
        TierUpThreshold = 0,
        IlTierUpThreshold = 0,
        BacktrackBudget = DefaultBacktrackBudget,
        MaxWork = DefaultMaxWork,
        UseCache = true,
        DisableIlCompilation = false,
        DisableMicroJitCompilation = false,
        MaxIlExpandedNodes = DefaultMaxIlExpandedNodes,
        MaxPatternLength = 1 << 22,
        MaxNestingDepth = 4096,
        MaxCaptureGroups = 32767,
    };

    /// <summary>
    /// Eagerly compiles directly to native x86-64 / ARM64 machine code using MicroJit (NativeAOT-compatible,
    /// zero Reflection.Emit). Falls back cleanly to Tier-0 Bytecode VM if unsupported or pattern-ineligible.
    /// </summary>
    public static OnigOptions MicroJit => new()
    {
        ExecutionMode = OnigExecutionMode.MicroJit,
        TierUpThreshold = 0,
        IlTierUpThreshold = int.MaxValue,
        BacktrackBudget = DefaultBacktrackBudget,
        MaxWork = DefaultMaxWork,
        UseCache = true,
        DisableIlCompilation = true,
        DisableMicroJitCompilation = false,
        MaxIlExpandedNodes = DefaultMaxIlExpandedNodes,
        MaxPatternLength = 1 << 22,
        MaxNestingDepth = 4096,
        MaxCaptureGroups = 32767,
    };

    /// <summary>Tier-0 bytecode VM and zero-compile SIMD fast paths only (no IL emission, no MicroJit emission, no Lazy DFA promotion).</summary>
    public static OnigOptions Interpreted => new()
    {
        ExecutionMode = OnigExecutionMode.Interpreted,
        TierUpThreshold = int.MaxValue,
        IlTierUpThreshold = int.MaxValue,
        BacktrackBudget = DefaultBacktrackBudget,
        MaxWork = DefaultMaxWork,
        UseCache = true,
        DisableIlCompilation = true,
        DisableMicroJitCompilation = true,
        MaxIlExpandedNodes = DefaultMaxIlExpandedNodes,
        MaxPatternLength = 1 << 22,
        MaxNestingDepth = 4096,
        MaxCaptureGroups = 32767,
    };

    /// <summary>
    /// Disables DynamicMethod IL while keeping SIMD fast paths, Bytecode VM, automatic Tier-1 MicroJit native tier-up
    /// (NativeAOT-compatible), Lazy DFA IsMatch promotion, and ReDoS linear fallback.
    /// </summary>
    public static OnigOptions NoIl => new()
    {
        ExecutionMode = OnigExecutionMode.AutoTierUp,
        TierUpThreshold = DefaultTierUpThreshold,
        IlTierUpThreshold = int.MaxValue,
        BacktrackBudget = DefaultBacktrackBudget,
        MaxWork = DefaultMaxWork,
        UseCache = true,
        DisableIlCompilation = true,
        DisableMicroJitCompilation = false,
        MaxIlExpandedNodes = DefaultMaxIlExpandedNodes,
        MaxPatternLength = 1 << 22,
        MaxNestingDepth = 4096,
        MaxCaptureGroups = 32767,
    };

    /// <summary>Forces non-backtracking linear-time Lazy DFA / PikeVM when eligible.</summary>
    public static OnigOptions Linear => new()
    {
        ExecutionMode = OnigExecutionMode.Linear,
        TierUpThreshold = int.MaxValue,
        IlTierUpThreshold = int.MaxValue,
        BacktrackBudget = 0,
        MaxWork = DefaultMaxWork,
        UseCache = true,
        DisableIlCompilation = true,
        DisableMicroJitCompilation = true,
        MaxIlExpandedNodes = DefaultMaxIlExpandedNodes,
        MaxPatternLength = 1 << 22,
        MaxNestingDepth = 4096,
        MaxCaptureGroups = 32767,
    };

    /// <summary>Hardened preset for untrusted patterns (no dynamic IL or MicroJit executable code emission, 1s timeout, 10k pattern cap, linear ReDoS fallback).</summary>
    public static OnigOptions Untrusted => new()
    {
        ExecutionMode = OnigExecutionMode.AutoTierUp,
        TierUpThreshold = DefaultTierUpThreshold,
        IlTierUpThreshold = int.MaxValue,
        BacktrackBudget = DefaultBacktrackBudget,
        MaxWork = DefaultMaxWork,
        UseCache = true,
        DisableIlCompilation = true,
        DisableMicroJitCompilation = true,
        MatchTimeout = TimeSpan.FromSeconds(1),
        MaxIlExpandedNodes = 128,
        MaxPatternLength = 10_000,
        MaxNestingDepth = 128,
        MaxCaptureGroups = 1024,
    };

    public OnigExecutionMode ExecutionMode { get; init; }
    /// <summary>
    /// Executions before automatic Tier-1 promotion (MicroJit native baseline JIT, or directly to DynamicMethod IL / Lazy DFA
    /// when MicroJit is unavailable, ineligible, or disabled) in <see cref="OnigExecutionMode.AutoTierUp"/>.
    /// </summary>
    public int TierUpThreshold { get; init; }
    /// <summary>
    /// Executions before automatic Tier-2 DynamicMethod IL promotion when Tier-1 MicroJit is active in
    /// <see cref="OnigExecutionMode.AutoTierUp"/> (default 32). Ignored when IL is disabled or unsupported.
    /// </summary>
    public int IlTierUpThreshold { get; init; }
    /// <summary>Backtrack budget before promoting linear-eligible patterns to the O(n) Linear Engine (0 = unlimited).</summary>
    public int BacktrackBudget { get; init; }
    /// <summary>Hard search work ceiling (0 = unlimited, default 10,000,000 matching Oniguruma retry limit).</summary>
    public long MaxWork { get; init; }
    public bool UseCache { get; init; }
    public bool DisableIlCompilation { get; init; }
    /// <summary>
    /// When true, disables MicroJit native executable code generation for this expression.
    /// Useful for hardened / untrusted-pattern or strict W^X sandbox environments.
    /// </summary>
    public bool DisableMicroJitCompilation { get; init; }
    public TimeSpan MatchTimeout { get; init; }
    public int MaxIlExpandedNodes { get; init; }
    public int MaxPatternLength { get; init; }
    public int MaxNestingDepth { get; init; }
    public int MaxCaptureGroups { get; init; }
}

public readonly struct OnigMatchOptions
{
    public long? MaxWork { get; init; }
    public TimeSpan? Timeout { get; init; }
    public CancellationToken CancellationToken { get; init; }
}
