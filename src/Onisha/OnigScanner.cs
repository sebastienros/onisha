using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Onisha.Analysis;
using Onisha.Bytecode;
using Onisha.Compiler;
using Onisha.FastPaths;

namespace Onisha;

/// <summary>
/// High-performance TextMate multi-pattern scanner implementing Oniguruma <c>ONIG_REGSET_POSITION_LEAD</c> semantics
/// (earliest match start wins, lowest pattern index on tie; no pattern is tried past the winning start).
/// Combines GregsEx's start/preceded bitmask walk, shared required-text slots, per-string &amp; versioned-span caching,
/// bounded give-up retries, and costly-pattern promotion with Onisha's zero-compile SIMD fast paths and Tier-1 IL JIT
/// (which runs both for whole searches AND single-position <c>MatchAt</c> attempts inside the walk!).
/// Allocates zero bytes on warm searches. Not thread-safe.
/// </summary>
public sealed class OnigScanner
{
    private const int NonAsciiUnit = 128, EndUnit = 129, UnitClasses = 130, InputStart = EndUnit;
    private const int Anchored = 1, Prefixed = 4, Whole = 8, Unresolved = 16, GaveUp = 32, Costly = 64;

    internal const int GiveUpRetries = 2;
    private const long BoundedWork = 65_536;

    private readonly OnigRegex[] _patterns;
    private readonly BytecodeVmState _vmState = new();
    private readonly Entry[] _entries;
    private readonly RequiredSlot[] _required;
    private readonly int _words;
    private readonly ulong[] _starts;
    private readonly ulong[] _after;
    private readonly ulong[] _alive;
    private readonly ulong[] _parked;
    private readonly ulong[] _gaveUp;
    private readonly ulong[] _perCall;
    private readonly int[] _eager;

    private string? _text;
    private int _textStart;
    private int _textLength;
    private long _version;
    private long _line;
    private int _position;
    private long _call;

    private readonly OnigCapture[] _captures;
    private int _captureCount;
    private int[]? _ilBtStack = new int[256];
    private bool _allowTier1 = true;
    private long _activeMaxWork;
    private long _activeDeadline;
    private CancellationToken _activeCancellation;

    public OnigScanner(IReadOnlyList<OnigRegex> patterns)
    {
        if (patterns is null) throw new ArgumentNullException(nameof(patterns));
        int n = patterns.Count;
        _patterns = new OnigRegex[n];
        for (int i = 0; i < n; i++)
            _patterns[i] = patterns[i] ?? throw new ArgumentNullException(nameof(patterns));

        _entries = new Entry[n];
        _words = (n + 63) >> 6;
        _starts = new ulong[UnitClasses * _words];
        _after = new ulong[UnitClasses * _words];
        _alive = new ulong[_words];
        _parked = new ulong[_words];
        _gaveUp = new ulong[_words];
        _perCall = new ulong[_words];

        var reqKeys = new Dictionary<(object, int), int>();
        var eager = new List<int>();
        int maxGroups = 1;

        for (int i = 0; i < n; i++)
        {
            var regex = _patterns[i];
            var core = regex.Core;
            var analyzed = core.Analyzed;
            var program = core.GetOrCompileBytecode();
            var prefilter = analyzed.Prefilter;

            ref var e = ref _entries[i];
            e.Core = core;
            e.Program = program;
            e.Captures = new int[2 * core.GroupCount];
            e.Prefix = analyzed.LeadingLiteralPrefix;
            e.MinLength = analyzed.MinLength;
            e.StartAnchor = analyzed.StartAnchor;

            (object, int)? key = prefilter.RequiredLiteral is { } reqLit ? (reqLit, 0)
                : prefilter.RequiredUnitsClass is { } reqUnits ? (reqUnits, 1) : null;
            if (key is { } k)
            {
                if (!reqKeys.TryGetValue(k, out e.RequiredKey))
                {
                    e.RequiredKey = reqKeys.Count;
                    reqKeys.Add(k, e.RequiredKey);
                }
            }
            else
            {
                e.RequiredKey = -1;
            }

            ulong bit = 1UL << (i & 63);
            int word = i >> 6;
            var bits = analyzed.StartBits;
            bool hasPrec = analyzed.HasPrecededBy;
            ulong precLo = analyzed.PrecededLo;
            ulong precHi = analyzed.PrecededHi;
            bool precAtStart = analyzed.PrecededAtStart;

            for (int unit = 0; unit < UnitClasses; unit++)
            {
                int probe = unit < NonAsciiUnit ? unit : unit == NonAsciiUnit ? char.MaxValue : -1;
                if (bits.CanStartWith(probe))
                    _starts[unit * _words + word] |= bit;

                if (!hasPrec
                    || (unit < NonAsciiUnit && (((unit < 64 ? precLo : precHi) & (1UL << (unit & 63))) != 0))
                    || (unit == InputStart && precAtStart))
                {
                    _after[unit * _words + word] |= bit;
                }
            }

            bool whole = n == 1 || analyzed.HasKeep;
            if (whole) eager.Add(i);

            if (analyzed.HasSearchStart)
            {
                e.PerCall = true;
                _perCall[word] |= bit;
            }

            e.Fixed = (analyzed.StartAnchor != OnigStartAnchor.None ? Anchored : 0)
                | (analyzed.LeadingLiteralPrefix is not null ? Prefixed : 0)
                | (whole ? Whole : 0);

            if (core.GroupCount > maxGroups) maxGroups = core.GroupCount;
        }

        _required = new RequiredSlot[reqKeys.Count];
        _eager = eager.ToArray();
        _captures = new OnigCapture[maxGroups];
        _activeMaxWork = n > 0 ? _patterns[0].Core.DefaultMaxWork : OnigOptions.DefaultMaxWork;
    }

    public OnigScanner(IEnumerable<string> patterns, OnigPatternOptions patternOptions = OnigPatternOptions.None, OnigOptions? options = null)
        : this(CompileAll(patterns, patternOptions, options ?? OnigOptions.TextMate))
    {
    }

    private static OnigRegex[] CompileAll(IEnumerable<string> patterns, OnigPatternOptions patternOptions, OnigOptions options)
    {
        if (patterns is null) throw new ArgumentNullException(nameof(patterns));
        var list = new List<OnigRegex>();
        foreach (var p in patterns)
            list.Add(new OnigRegex(p, patternOptions, options));
        return list.ToArray();
    }

    public IReadOnlyList<OnigRegex> Patterns => _patterns;
    public ReadOnlySpan<OnigCapture> Captures => _captures.AsSpan(0, _captureCount);
    public long LimitExceededCount { get; private set; }

    public bool FindNextMatch(ReadOnlyMemory<char> input, int startAt, out int patternIndex) =>
        FindNextMatch(input, startAt, out patternIndex, default) == OnigSearchStatus.Match;

    public bool FindNextMatch(string input, int startAt, out int patternIndex) =>
        FindNextMatch(input, startAt, out patternIndex, default) == OnigSearchStatus.Match;

    public bool FindNextMatch(ReadOnlySpan<char> input, int startAt, out int patternIndex) =>
        Find(input, startAt, null, 0, 0, 0, default, out patternIndex) == OnigSearchStatus.Match;

    public bool FindNextMatch(ReadOnlySpan<char> input, long inputVersion, int startAt, out int patternIndex) =>
        Find(input, startAt, null, 0, input.Length, inputVersion, default, out patternIndex) == OnigSearchStatus.Match;

    public OnigSearchStatus FindNextMatch(ReadOnlyMemory<char> input, int startAt, out int patternIndex, OnigMatchOptions options)
    {
        if (MemoryMarshal.TryGetString(input, out var text, out int start, out int length))
            return Find(input.Span, startAt, text, start, length, 0, options, out patternIndex);
        return Find(input.Span, startAt, null, 0, 0, 0, options, out patternIndex);
    }

    public OnigSearchStatus FindNextMatch(string input, int startAt, out int patternIndex, OnigMatchOptions options)
    {
        if (input is null) throw new ArgumentNullException(nameof(input));
        return Find(input.AsSpan(), startAt, input, 0, input.Length, 0, options, out patternIndex);
    }

    public OnigSearchStatus FindNextMatch(ReadOnlySpan<char> input, int startAt, out int patternIndex, OnigMatchOptions options) =>
        Find(input, startAt, null, 0, 0, 0, options, out patternIndex);

    public OnigSearchStatus FindNextMatch(ReadOnlySpan<char> input, long inputVersion, int startAt, out int patternIndex, OnigMatchOptions options) =>
        Find(input, startAt, null, 0, input.Length, inputVersion, options, out patternIndex);

    [MethodImpl(Polyfill.AggressiveOptimization)]
    private OnigSearchStatus Find(
        ReadOnlySpan<char> input,
        int startAt,
        string? text,
        int textStart,
        int textLength,
        long version,
        in OnigMatchOptions options,
        out int patternIndex)
    {
        if ((uint)startAt > (uint)input.Length)
            throw new ArgumentOutOfRangeException(nameof(startAt));

        patternIndex = -1;
        if (_patterns.Length == 0)
        {
            _captureCount = 0;
            return OnigSearchStatus.NoMatch;
        }

        if (!options.MaxWork.HasValue && !options.Timeout.HasValue && !options.CancellationToken.CanBeCanceled)
        {
            _activeMaxWork = _patterns[0].Core.DefaultMaxWork;
            _activeDeadline = 0;
            _activeCancellation = default;
            _allowTier1 = true;
            return FindCore(input, startAt, text, textStart, textLength, version, ref patternIndex);
        }

        if (options.CancellationToken.IsCancellationRequested)
        {
            _captureCount = 0;
            return OnigSearchStatus.Cancelled;
        }

        long prevWork = _activeMaxWork;
        long prevDeadline = _activeDeadline;
        var prevCt = _activeCancellation;
        bool prevTier1 = _allowTier1;

        _activeMaxWork = options.MaxWork ?? _patterns[0].Core.DefaultMaxWork;
        _activeDeadline = options.Timeout.HasValue ? CompiledOnigCore.ComputeDeadline(options.Timeout.Value) : 0;
        _activeCancellation = options.CancellationToken;
        _allowTier1 = !options.MaxWork.HasValue && !options.CancellationToken.CanBeCanceled;

        try
        {
            return FindCore(input, startAt, text, textStart, textLength, version, ref patternIndex);
        }
        finally
        {
            _activeMaxWork = prevWork;
            _activeDeadline = prevDeadline;
            _activeCancellation = prevCt;
            _allowTier1 = prevTier1;
        }
    }

    [MethodImpl(Polyfill.AggressiveOptimization)]
    private OnigSearchStatus FindCore(
        ReadOnlySpan<char> input,
        int startAt,
        string? text,
        int textStart,
        int textLength,
        long version,
        ref int patternIndex)
    {
        _captureCount = 0;
        if (_entries.Length == 0) return OnigSearchStatus.NoMatch;

        // Start right after a high surrogate is inside a character as earlier searches read it -> invalidate cache
        if (startAt > 0 && char.IsHighSurrogate(input[startAt - 1]))
        {
            _text = null;
            _version = 0;
        }

        Begin(text, textStart, textLength, version, startAt);

        var status = OnigSearchStatus.NoMatch;
        int winner = -1;
        if (_eager.Length != 0 && !SearchEager(input, startAt, out status, out winner))
            return status;

        if (winner < 0)
            status = Walk(input, startAt, int.MaxValue, out winner);

        if (status != OnigSearchStatus.Match)
            return status;

        patternIndex = winner;
        _captureCount = _patterns[winner].GroupCount;
        OnigRegex.FillCaptures(_entries[winner].Captures, _captures, _captureCount);
        return OnigSearchStatus.Match;
    }

    [MethodImpl(Polyfill.AggressiveOptimization)]
    private void Begin(string? text, int textStart, int textLength, long version, int startAt)
    {
        _call++;
        var alive = _alive;
        var parked = _parked;

        if ((text is null && version == 0) || !ReferenceEquals(_text, text) || _textStart != textStart || _textLength != textLength || _version != version)
        {
            _text = text;
            _textStart = textStart;
            _textLength = textLength;
            _version = version;
            _line++;
            _position = startAt;
            alive.AsSpan().Fill(ulong.MaxValue);
            if ((_entries.Length & 63) != 0)
                alive[alive.Length - 1] = (1UL << (_entries.Length & 63)) - 1;
            parked.AsSpan().Clear();
            _gaveUp.AsSpan().Clear();
            return;
        }

        if (startAt < _position)
            GoBack(startAt);

        _position = startAt;
        var entries = _entries;
        for (int w = 0; w < alive.Length; w++)
        {
            ulong again = _perCall[w] | _gaveUp[w];
            ulong p = parked[w] & ~again;
            while (p != 0)
            {
                int bitIdx = Polyfill.TrailingZeroCount(p);
                int i = (w << 6) + bitIdx;
                if (entries[i].MatchStart < startAt)
                    again |= 1UL << bitIdx;
                p &= p - 1;
            }

            parked[w] &= ~again;
            alive[w] |= again;
            _gaveUp[w] = 0;
        }
    }

    private void GoBack(int startAt)
    {
        var entries = _entries;
        for (int i = 0; i < entries.Length; i++)
        {
            ref var e = ref entries[i];
            if (e.Line != _line) continue;

            if (e.From > startAt)
                _parked[i >> 6] &= ~(1UL << (i & 63));

            e.Covered = -1;
            e.GiveUps = 0;
            e.Checks &= ~GaveUp;
        }

        for (int w = 0; w < _alive.Length; w++)
        {
            _alive[w] = ~_parked[w];
            _gaveUp[w] = 0;
        }

        if ((entries.Length & 63) != 0)
            _alive[_alive.Length - 1] &= (1UL << (entries.Length & 63)) - 1;
    }

    [MethodImpl(Polyfill.AggressiveOptimization)]
    private bool SearchEager(ReadOnlySpan<char> input, int startAt, out OnigSearchStatus status, out int winner)
    {
        status = OnigSearchStatus.NoMatch;
        winner = -1;
        var entries = _entries;
        int before = -1;

        for (int ei = 0; ei < _eager.Length; ei++)
        {
            int i = _eager[ei];
            ref var e = ref entries[i];
            ulong bit = 1UL << (i & 63);
            int word = i >> 6;
            if (e.Call != _call)
                Touch(ref e, input.Length);

            if ((_alive[word] & bit) != 0 && Retry(i, ref e))
            {
                status = SearchWhole(i, ref e, input, startAt, Math.Max(startAt, e.Covered + 1));
                if (status is OnigSearchStatus.Cancelled or OnigSearchStatus.TimedOut)
                    return false;
            }

            if (before < 0 && (_parked[word] & bit) != 0 && e.MatchStart < startAt)
                before = i;
        }

        status = OnigSearchStatus.NoMatch;
        if (before < 0) return true;

        status = Walk(input, startAt, before, out winner);
        if (status is OnigSearchStatus.Cancelled or OnigSearchStatus.TimedOut)
            return false;

        if (status != OnigSearchStatus.Match)
        {
            winner = before;
            for (int ei = 0; ei < _eager.Length; ei++)
            {
                int i = _eager[ei];
                if ((_parked[i >> 6] & (1UL << (i & 63))) != 0 && entries[i].MatchStart < entries[winner].MatchStart)
                    winner = i;
            }
            status = OnigSearchStatus.Match;
        }
        return true;
    }

    [MethodImpl(Polyfill.AggressiveOptimization)]
    private OnigSearchStatus Walk(ReadOnlySpan<char> input, int startAt, int stop, out int winner)
    {
        var entries = _entries;
        var starts = _starts;
        var after = _after;
        var alive = _alive;
        var parked = _parked;
        int words = alive.Length;
        int end = input.Length;
        long call = _call;
        bool full = stop == int.MaxValue;
        int lastPos = full ? end : startAt;
        int before = startAt == 0 ? InputStart : (input[startAt - 1] < NonAsciiUnit ? input[startAt - 1] : NonAsciiUnit);

        for (int pos = startAt; pos <= lastPos; pos++)
        {
            int unit = EndUnit;
            bool inside = false;
            if (pos < end)
            {
                unit = input[pos];
                if (unit >= NonAsciiUnit)
                {
                    inside = pos > startAt && char.IsLowSurrogate((char)unit) && char.IsHighSurrogate(input[pos - 1]);
                    unit = NonAsciiUnit;
                }
            }

            int row = unit * words;
            int afterRow = before * words;
            before = unit;
            ulong anyAlive = 0, anyParked = 0;

            for (int w = 0; w < words; w++)
            {
                ulong a = alive[w];
                ulong p = parked[w];
                anyAlive |= a;
                anyParked |= p;
                ulong m = inside ? p : (starts[row + w] & after[afterRow + w] & a) | p;
                while (m != 0)
                {
                    int bitIdx = Polyfill.TrailingZeroCount(m);
                    int i = (w << 6) + bitIdx;
                    ulong bit = 1UL << bitIdx;
                    m ^= bit;

                    if (i >= stop)
                    {
                        winner = -1;
                        return OnigSearchStatus.NoMatch;
                    }

                    ref var e = ref entries[i];
                    if ((p & bit) != 0)
                    {
                        if (e.MatchStart <= pos)
                        {
                            winner = i;
                            return OnigSearchStatus.Match;
                        }
                        continue;
                    }

                    if (e.Call != call)
                        Touch(ref e, end);

                    if (e.Covered >= pos)
                        continue;

                    if (pos > e.Last)
                    {
                        alive[w] &= ~bit;
                        continue;
                    }

                    OnigSearchStatus status;
                    if (e.Checks != 0)
                    {
                        if (e.Checks == Prefixed)
                        {
                            if (!input.Slice(pos).StartsWith(e.Prefix.AsSpan(), StringComparison.Ordinal))
                                continue;
                            goto Attempt;
                        }

                        var check = Check(i, ref e, input, pos, startAt, out status);
                        if (check != CheckResult.Attempt)
                        {
                            if (check == CheckResult.Skip) continue;
                            winner = check == CheckResult.Found ? i : -1;
                            return status;
                        }
                    }

                Attempt:
                    // Fast Path: Tier-2 IL JIT & Tier-1 MicroJit single-position MatchAt (when eligible & no prior memo/work needed!)
                    if (_allowTier1 && e.Work == 0 && e.Memo == 0 && e.Program.LeadingRunPc < 0)
                    {
                        var jit = e.Core.JitArtifact;
                        if (jit is null)
                        {
                            e.Core.TickAutoTierUp();
                            jit = e.Core.JitArtifact;
                        }
                        if (jit is not null)
                        {
                            int ilRes = e.Core.RunIl(
                                jit, input, startAt, pos, anchoredAtScanFrom: true, e.Captures,
                                e.Core.IlBacktrackBudget, ref _ilBtStack, _activeDeadline);
                            if (ilRes == IlStatus.Matched)
                            {
                                Park(i, ref e, startAt);
                                winner = i;
                                return OnigSearchStatus.Match;
                            }
                            if (ilRes == IlStatus.NoMatch)
                            {
                                e.Covered = BytecodeInterpreter.NextStart(input, pos, leadingEnd: -1);
                                continue;
                            }
                            if (ilRes == IlStatus.TimedOut)
                            {
                                winner = -1;
                                return OnigSearchStatus.TimedOut;
                            }
                            // BacktrackLimitExceeded or FallbackToVm -> fall through to Tier-0 VM with full work & memo tracking!
                        }
#if !NETSTANDARD2_0
                        else if (e.Core.ActiveMicroJit is { } mj && !e.Core.ShouldBypassMicroJitForShortDeterministic(input.Length))
                        {
                            int mjRes = e.Core.RunMicroJit(
                                mj, input, startAt, pos, anchoredAtScanFrom: true, e.Captures,
                                writeCaps: true, e.Core.IlBacktrackBudget, _activeDeadline);
                            if (mjRes == IlStatus.Matched)
                            {
                                Park(i, ref e, startAt);
                                winner = i;
                                return OnigSearchStatus.Match;
                            }
                            if (mjRes == IlStatus.NoMatch)
                            {
                                e.Covered = BytecodeInterpreter.NextStart(input, pos, leadingEnd: -1);
                                continue;
                            }
                            if (mjRes == IlStatus.TimedOut)
                            {
                                winner = -1;
                                return OnigSearchStatus.TimedOut;
                            }
                        }
#endif
                    }

                    var vmStatus = BytecodeInterpreter.MatchAt(
                        e.Program, input, pos, startAt, e.Captures, _vmState,
                        e.Work, e.Memo, _activeMaxWork, _activeDeadline, _activeCancellation);

                    if (vmStatus == MatchStatus.Matched)
                    {
                        Park(i, ref e, startAt);
                        winner = i;
                        return OnigSearchStatus.Match;
                    }

                    if (vmStatus != MatchStatus.NoMatch)
                    {
                        if (vmStatus is MatchStatus.Cancelled or MatchStatus.TimedOut)
                        {
                            winner = -1;
                            return OnigRegex.MapStatus(vmStatus);
                        }
                        GiveUp(i, ref e, pos);
                        continue;
                    }

                    long work = _vmState.LastWork;
                    e.LineWork += work - e.Work;
                    e.Work = work;
                    e.Memo = _vmState.MemoStarted;
                    e.Covered = BytecodeInterpreter.NextStart(input, pos, _vmState.LeadingEnd);
                    if (e.LineWork > BoundedWork && _text is not null)
                        e.Checks |= Costly;
                }
            }

            if (anyAlive == 0 && full)
            {
                winner = -1;
                if (anyParked == 0) break;

                for (int w = 0; w < words; w++)
                {
                    for (ulong p = parked[w]; p != 0; p &= p - 1)
                    {
                        int i = (w << 6) + Polyfill.TrailingZeroCount(p);
                        if (winner < 0 || entries[i].MatchStart < entries[winner].MatchStart)
                            winner = i;
                    }
                }
                return OnigSearchStatus.Match;
            }
        }

        if (full)
            alive.AsSpan().Clear();

        winner = -1;
        return OnigSearchStatus.NoMatch;
    }

    private enum CheckResult { Skip, Attempt, Found, Stopped }

    [MethodImpl(MethodImplOptions.NoInlining | Polyfill.AggressiveOptimization)]
    private CheckResult Check(int i, ref Entry e, ReadOnlySpan<char> input, int pos, int startAt, out OnigSearchStatus status)
    {
        status = OnigSearchStatus.NoMatch;
        if ((e.Checks & GaveUp) != 0 && (!Retry(i, ref e) || e.Covered >= pos))
            return CheckResult.Skip;

        if ((e.Checks & Unresolved) != 0 && !Resolve(i, ref e, input, pos))
            return CheckResult.Skip;

        int checks = e.Checks;
        if ((checks & (Whole | Costly)) != 0)
        {
            status = SearchWhole(i, ref e, input, startAt, pos);
            return status switch
            {
                OnigSearchStatus.Match => e.MatchStart <= pos ? CheckResult.Found : CheckResult.Skip,
                OnigSearchStatus.Cancelled or OnigSearchStatus.TimedOut => CheckResult.Stopped,
                _ => CheckResult.Skip,
            };
        }

        if ((checks & Anchored) != 0)
        {
            switch (e.StartAnchor)
            {
                case OnigStartAnchor.BufferStart when pos != 0:
                case OnigStartAnchor.SearchStart when pos != startAt:
                    _alive[i >> 6] &= ~(1UL << (i & 63));
                    return CheckResult.Skip;
                case OnigStartAnchor.LineStart when pos != 0 && !(input[pos - 1] == '\n' && pos < input.Length):
                    {
                        int newline = input.Slice(pos).IndexOf('\n');
                        if (newline < 0)
                            _alive[i >> 6] &= ~(1UL << (i & 63));
                        else
                            e.Covered = pos + newline;
                        return CheckResult.Skip;
                    }
            }
        }

        if ((checks & Prefixed) != 0 && !input.Slice(pos).StartsWith(e.Prefix.AsSpan(), StringComparison.Ordinal))
            return CheckResult.Skip;

        return CheckResult.Attempt;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Touch(ref Entry e, int end)
    {
        e.Call = _call;
        e.Work = 0;
        e.Memo = 0;
        if (e.Line != _line || e.PerCall)
            StartOver(ref e, end);
    }

    [MethodImpl(MethodImplOptions.NoInlining | Polyfill.AggressiveOptimization)]
    private void StartOver(ref Entry e, int end)
    {
        e.Covered = -1;
        e.GiveUps = 0;
        if (e.Line != _line)
        {
            e.Line = _line;
            e.Last = end - e.MinLength;
            e.LineWork = 0;
            e.Checks = e.Fixed | (e.RequiredKey >= 0 ? Unresolved : 0);
        }
        else
        {
            e.Checks &= ~GaveUp;
        }
    }

    [MethodImpl(Polyfill.AggressiveOptimization)]
    private bool Resolve(int i, ref Entry e, ReadOnlySpan<char> input, int pos)
    {
        ref var slot = ref _required[e.RequiredKey];
        if (slot.Line != _line || (slot.At < 0 && pos < slot.From))
        {
            int at = e.Program.Prefilter.FindLastRequired(input.Slice(pos));
            slot.Line = _line;
            slot.From = pos;
            slot.At = at < 0 ? -1 : pos + at;
        }

        if (slot.At < pos)
        {
            _alive[i >> 6] &= ~(1UL << (i & 63));
            return false;
        }

        if (slot.At < e.Last) e.Last = slot.At;
        e.Checks &= ~Unresolved;
        return true;
    }

    [MethodImpl(Polyfill.AggressiveOptimization)]
    private bool Retry(int i, ref Entry e)
    {
        if ((e.Checks & GaveUp) == 0) return true;

        if (e.GiveUps > GiveUpRetries)
        {
            LimitExceededCount++;
            _alive[i >> 6] &= ~(1UL << (i & 63));
            _gaveUp[i >> 6] |= 1UL << (i & 63);
            return false;
        }

        e.Checks &= ~GaveUp;
        return true;
    }

    [MethodImpl(Polyfill.AggressiveOptimization)]
    private OnigSearchStatus SearchWhole(int i, ref Entry e, ReadOnlySpan<char> input, int startAt, int from)
    {
        ulong bit = 1UL << (i & 63);
        int word = i >> 6;
        if ((e.Checks & Unresolved) != 0 && !Resolve(i, ref e, input, from))
            return OnigSearchStatus.NoMatch;

        int reqAt = e.RequiredKey >= 0 ? _required[e.RequiredKey].At : BytecodeInterpreter.RequiredUnknown;

        var st = e.Core.Execute(
            input, startAt, from, anchoredAtScanFrom: false, e.Captures, _vmState, ref _ilBtStack,
            _activeMaxWork, _activeDeadline, _activeCancellation, reqAt, allowTier1: _allowTier1);

        var status = OnigRegex.MapStatus(st);
        switch (status)
        {
            case OnigSearchStatus.Match:
                Park(i, ref e, startAt);
                break;
            case OnigSearchStatus.NoMatch:
                _alive[word] &= ~bit;
                break;
            case OnigSearchStatus.LimitExceeded:
                GiveUp(i, ref e, _vmState.LastAttemptStart);
                break;
        }
        return status;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Park(int i, ref Entry e, int startAt)
    {
        e.MatchStart = e.Captures[0];
        e.From = startAt;
        e.GiveUps = 0;
        _alive[i >> 6] &= ~(1UL << (i & 63));
        _parked[i >> 6] |= 1UL << (i & 63);
    }

    [MethodImpl(Polyfill.AggressiveOptimization)]
    private void GiveUp(int i, ref Entry e, int attempt)
    {
        LimitExceededCount++;
        e.GiveUps++;
        e.Covered = Math.Max(e.Covered, attempt - 1);
        e.Checks |= GaveUp;
        _alive[i >> 6] &= ~(1UL << (i & 63));
        _gaveUp[i >> 6] |= 1UL << (i & 63);
    }

    private struct Entry
    {
        internal CompiledOnigCore Core;
        internal BytecodeProgram Program;
        internal int[] Captures;
        internal string? Prefix;
        internal int MinLength;
        internal OnigStartAnchor StartAnchor;
        internal int RequiredKey;
        internal int Fixed;
        internal int Checks;
        internal bool PerCall;
        internal long Line;
        internal long Call;
        internal int Covered;
        internal int Last;
        internal int MatchStart;
        internal int From;
        internal int GiveUps;
        internal long Work;
        internal int Memo;
        internal long LineWork;
    }

    private struct RequiredSlot
    {
        internal long Line;
        internal int From;
        internal int At;
    }
}
