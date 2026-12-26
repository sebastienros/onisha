using System.Runtime.CompilerServices;
using Onisha.Bytecode;

namespace Onisha;

/// <summary>
/// Reusable zero-allocation search workspace for an <see cref="OnigRegex"/> (equivalent to GregsEx's
/// <c>OnigurumaWorkspace</c>). Owns a reusable <see cref="BytecodeVmState"/>, Tier-1 IL backtrack stack,
/// and capture buffer so repeated warm searches allocate zero bytes. Not thread-safe.
/// </summary>
public sealed class OnigWorkspace
{
    private readonly OnigRegex _regex;
    private readonly CompiledOnigCore _core;
    private readonly BytecodeVmState _vmState = new();
    private readonly int[] _regs;
    private int[]? _ilBtStack = new int[256];
    private readonly bool _hasDefaultTimeout;

    internal OnigWorkspace(OnigRegex regex)
    {
        _regex = regex;
        _core = regex.Core;
        _regs = new int[_core.GroupCount * 2];
        var t = regex.Options.MatchTimeout;
        _hasDefaultTimeout = t > TimeSpan.Zero && t != Timeout.InfiniteTimeSpan;
    }

    public OnigRegex Regex => _regex;
    public long LastWork => _vmState.LastWork;
    internal BytecodeVmState VmState => _vmState;

    /// <summary>Configures when failure memoization turns on (for testing / diagnostics, default 128).</summary>
    internal long MemoAfter
    {
        get => _vmState.MemoAfter;
        set => _vmState.MemoAfter = value;
    }

    [MethodImpl(Polyfill.AggressiveOptimization)]
    public bool IsMatch(ReadOnlySpan<char> input, int startAt = 0, OnigMatchOptions options = default)
    {
        if ((uint)startAt > (uint)input.Length)
            throw new ArgumentOutOfRangeException(nameof(startAt));

        long maxWork = options.MaxWork ?? _core.DefaultMaxWork;
        long deadline = options.Timeout.HasValue
            ? CompiledOnigCore.ComputeDeadline(options.Timeout.Value)
            : (_hasDefaultTimeout ? CompiledOnigCore.ComputeDeadline(_regex.Options.MatchTimeout) : 0);

        var st = _core.IsMatchFast(input, startAt, _vmState, ref _ilBtStack, maxWork, deadline, options.CancellationToken);
        return st == MatchStatus.Matched;
    }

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
        long deadline = options.Timeout.HasValue
            ? CompiledOnigCore.ComputeDeadline(options.Timeout.Value)
            : (_hasDefaultTimeout ? CompiledOnigCore.ComputeDeadline(_regex.Options.MatchTimeout) : 0);
        bool customBudget = options.MaxWork.HasValue;

        var st = _core.Execute(
            input, startAt, startAt, anchoredAtScanFrom: false, _regs, _vmState, ref _ilBtStack,
            maxWork, deadline, options.CancellationToken, allowTier1: !customBudget, needAllCaptures: false);

        if (st == MatchStatus.Matched)
        {
            match = new OnigMatchSpan(_regs[0], _regs[1] - _regs[0]);
            return OnigSearchStatus.Match;
        }
        return OnigRegex.MapStatus(st);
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
        long deadline = options.Timeout.HasValue
            ? CompiledOnigCore.ComputeDeadline(options.Timeout.Value)
            : (_hasDefaultTimeout ? CompiledOnigCore.ComputeDeadline(_regex.Options.MatchTimeout) : 0);
        bool customBudget = options.MaxWork.HasValue;

        var st = _core.Execute(
            input, startAt, startAt, anchoredAtScanFrom: false, _regs, _vmState, ref _ilBtStack,
            maxWork, deadline, options.CancellationToken, allowTier1: !customBudget);

        if (st == MatchStatus.Matched)
        {
            OnigRegex.FillCaptures(_regs, captures, _core.GroupCount);
            count = _core.GroupCount;
            return OnigSearchStatus.Match;
        }
        return OnigRegex.MapStatus(st);
    }
}
