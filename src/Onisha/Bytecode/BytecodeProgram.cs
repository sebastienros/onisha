using System.Buffers;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Onisha.Analysis;
using Onisha.Ast;
using Onisha.Simd;

namespace Onisha.Bytecode;

public enum OpCode : int
{
    Success = 0,
    Fail = 1,
    Jump = 2,                    // [targetIp]
    JumpBack = 3,                // [targetIp] (charges work)
    Split = 4,                   // [firstIp, secondIp]
    SplitLazy = 5,               // [bodyIp, exitIp]
    Alt = 6,                     // [firstIp, secondIp, firstBitsIdx, secondBitsIdx]
    AltSwitch = 7,               // [switchTableIdx]

    // Character / Literal matching
    MatchChar = 10,              // [bmpChar]
    MatchCharIC2 = 11,           // [c0, c1]
    MatchLiteral = 12,           // [litIdx]
    MatchLiteralAsciiIC = 13,    // [asciiIcIdx]
    MatchLiteralUnicodeIC = 14,  // [litIdx]
    MatchCharClassBmp = 15,      // [ccIdx] (CanStepBmpFast == true -> 1 unit!)
    MatchCharClass = 16,         // [ccIdx] (general Oniguruma UTF-16LE!)
    MatchAnyNL = 17,             // '.' (non-'\n', 1 or 2 units)
    MatchAny = 18,               // '\O' / '(?m).' (1 or 2 units)

    // SIMD-Accelerated Loop Super-Instructions (Forward!)
    AtomicLoopBmp = 30,          // [ccIdx, min, max]
    GreedyLoopBmp = 31,          // [ccIdx, min, max, followBitsIdx]
    LazyLoopBmp = 32,            // [ccIdx, min, max]
    GreedyLoopUntilChar = 33,    // [ccIdx, min, max, stopChar]
    LazyLoopUntilChar = 34,      // [ccIdx, min, max, stopChar]
    AtomicLoopGeneral = 35,      // [itemKind, arg, min, max]
    GreedyLoopGeneral = 36,      // [itemKind, arg, min, max, followBitsIdx]
    LazyLoopGeneral = 37,        // [itemKind, arg, min, max]
    DisjointAltLoop = 38,        // [cc0Idx, b1FirstIdx, b1SecondIdx, min, capIndex]

    // Assertions & Inline Lookarounds
    Assert = 40,                 // [OnigAssertionKind]
    AssertSet = 41,              // [negative, behind, ccIdx, edgesMask]
    AssertLiteral = 42,          // [negative, behind, litIdx]
    AssertLiteralTable = 43,     // [negative, behind, tableIdx]

    // Captures, Keep & Subexpression Calls
    SaveOpen = 50,               // [group]
    SaveClose = 51,              // [group]
    Keep = 52,                   // \K
    Call = 53,                   // [targetIp, group]
    RetIfCalled = 54,            // [group]

    // General Counted/Nullable Loops
    LoopInit = 55,               // [loopReg]
    LoopHead = 56,               // [loopReg, min, max, lazy, exitIp, bodyBitsIdx]
    LoopEnter = 57,              // [loopReg, snapshotOff, loopGroupsIdx]
    LoopTail = 58,               // [loopReg, headIp, exitIp, snapshotOff, loopGroupsIdx]

    // Barriers: Atomic Groups, General Lookahead, Variable-Length Lookbehind, Conditionals
    AtomicStart = 60,            // [barrierId]
    AtomicEnd = 61,              // [barrierId]
    LookStart = 62,              // [negative, barrierId, contIp]
    LookEnd = 63,                // [negative, barrierId]
    BehindStart = 64,            // [negative, barrierId, contIp, minLen, maxLen]
    BehindEnd = 65,              // [negative, barrierId]

    // Backreferences, Conditionals, Absent
    MatchBackRef = 70,           // [ignoreCase, count, g0, g1, ...]
    CondRef = 71,                // [elseIp, count, g0, g1, ...]
    CondStart = 72,              // [barrierId, elseIp]
    CondEnd = 73,                // [barrierId]
    MatchAbsent = 74,            // [litIdx]
}

public static class LoopItemKind
{
    public const int Char = 0;
    public const int CharClassBmp = 1;
    public const int CharClass = 2;
    public const int AnyNL = 3;
    public const int Any = 4;
}

/// <summary>
/// Bucketed multi-literal lookahead / lookbehind table (just like GregsEx's OnigLiteralTable,
/// making TextMate keyword lookarounds like `(?!(?:if|else|for|while|...))` O(1)!).
/// </summary>
public sealed class OnigLiteralTable
{
    public const byte LineStartBefore = 1;
    public const byte LineEndAfter = 2;

    private readonly (string Text, byte Anchors)[][] _buckets;
    private readonly (string Text, byte Anchors)[] _emptyEntries;
    private readonly (string Text, byte Anchors)[] _nonAsciiEntries;
    internal readonly (string Text, byte Anchors)[] AllEntries;

    public OnigLiteralTable(List<(string Text, byte Anchors)> entries, bool behind)
    {
        AllEntries = entries.ToArray();
        var buckets = new List<(string, byte)>[128];
        var empty = new List<(string, byte)>();
        var nonAscii = new List<(string, byte)>();

        for (int i = 0; i < entries.Count; i++)
        {
            var e = entries[i];
            if (e.Text.Length == 0)
            {
                empty.Add(e);
                continue;
            }
            char edge = behind ? e.Text[e.Text.Length - 1] : e.Text[0];
            if (edge < 128)
            {
                buckets[edge] ??= new List<(string, byte)>(2);
                buckets[edge].Add(e);
            }
            else
            {
                nonAscii.Add(e);
            }
        }

        _buckets = new (string, byte)[128][];
        for (int i = 0; i < 128; i++)
            _buckets[i] = buckets[i]?.ToArray() ?? [];
        _emptyEntries = empty.ToArray();
        _nonAsciiEntries = nonAscii.ToArray();
    }

    [MethodImpl(Polyfill.AggressiveOptimization)]
    public bool Matches(ReadOnlySpan<char> input, ReadOnlySpan<char> text, int pos, bool behind)
    {
        for (int i = 0; i < _emptyEntries.Length; i++)
        {
            if (CheckAnchors(input, pos, pos, _emptyEntries[i].Anchors)) return true;
        }

        if (behind)
        {
            if (pos == 0) return false;
            char prev = input[pos - 1];
            var list = prev < 128 ? _buckets[prev] : _nonAsciiEntries;
            for (int i = 0; i < list.Length; i++)
            {
                var (lit, anchors) = list[i];
                int start = pos - lit.Length;
                if (start >= 0 && input.Slice(start, lit.Length).SequenceEqual(lit.AsSpan())
                    && CheckAnchors(input, start, pos, anchors))
                    return true;
            }
            return false;
        }
        else
        {
            if (pos >= text.Length) return false;
            char next = text[pos];
            var list = next < 128 ? _buckets[next] : _nonAsciiEntries;
            for (int i = 0; i < list.Length; i++)
            {
                var (lit, anchors) = list[i];
                if (pos + lit.Length <= text.Length && text.Slice(pos, lit.Length).SequenceEqual(lit.AsSpan())
                    && CheckAnchors(input, pos, pos + lit.Length, anchors))
                    return true;
            }
            return false;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool CheckAnchors(ReadOnlySpan<char> input, int start, int end, byte anchors)
    {
        if (anchors == 0) return true;
        if ((anchors & LineStartBefore) != 0 && !(start == 0 || (start < input.Length && input[start - 1] == '\n')))
            return false;
        if ((anchors & LineEndAfter) != 0 && !(end == input.Length || input[end] == '\n'))
            return false;
        return true;
    }
}

/// <summary>
/// Immutable compiled Oniguruma bytecode program (shared across threads, zero mutable state!).
/// </summary>
public sealed class BytecodeProgram
{
    public const int MaxCallDepth = 20;

    public required int[] Code { get; init; }
    public required string[] Literals { get; init; }
    public required SimdScanners.AsciiIgnoreCaseLiteral[] AsciiIcLiterals { get; init; }
    public required SimdScanners.CompiledCharClass[] CharClasses { get; init; }
    public required StartBits[] Bits { get; init; }
    public required SimdScanners.CompiledCharClass?[] BitsBackClasses { get; init; }
    public required OnigLiteralTable[] LiteralTables { get; init; }
    public required int[][] AltSwitches { get; init; }
    public required int GroupCount { get; init; }
    public required int LoopCount { get; init; }
    public required int SnapshotCount { get; init; }
    public required int[][] LoopGroups { get; init; }
    public required bool UsesCalls { get; init; }
    public required int[][] CallSaves { get; init; }
    public required int CallSaveMax { get; init; }
    public required int MinMatchLength { get; init; }
    public required bool UsesKeep { get; init; }
    public required bool UsesSearchStart { get; init; }
    public required int LeadingRunPc { get; init; }
    public required Prefilter Prefilter { get; init; }
    public required short[]? MemoSlots { get; init; }
    public required int MemoSlotCount { get; init; }
    public required bool IsDeterministic { get; init; }
    public required bool AllCapturesUnconditional { get; init; }

    // Register layout (just like GregsEx OnigProgram):
    //   0 .. 2*GroupCount-1 : capture start/end pairs
    //   OpenBase .. OpenBase+GroupCount-1 : open capture starts (for recursive calls)
    //   KeepRegister : \K position
    //   DepthRegister : subexpression call depth
    //   BankRegister : current loop bank offset
    //   LimitRegister : current right-range end (for look-behinds)
    //   FrameBase .. FrameBase + MaxCallDepth * FrameSize : call frames
    //   FirstBank .. FirstBank + MaxCallDepth * LoopBankSize : per-call-depth loop counters + capture snapshots
    public int OpenBase => 2 * GroupCount;
    public int KeepRegister => 3 * GroupCount;
    public int DepthRegister => 3 * GroupCount + 1;
    public int BankRegister => 3 * GroupCount + 2;
    public int LimitRegister => 3 * GroupCount + 3;
    public int FrameBase => 3 * GroupCount + 4;
    public int FrameSize => 2 + CallSaveMax;
    public int CallAreaSize => UsesCalls ? MaxCallDepth * FrameSize : 0;
    public int FirstBank => FrameBase + CallAreaSize;
    public int LoopBankSize => 2 * LoopCount + SnapshotCount;
    public int RegisterCount => FirstBank + (UsesCalls ? MaxCallDepth : 1) * LoopBankSize;
}
