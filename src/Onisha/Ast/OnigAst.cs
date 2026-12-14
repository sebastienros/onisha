using Onisha.Simd;
using Onisha.Unicode;

namespace Onisha.Ast;

public enum OnigNodeKind : byte
{
    Empty,
    Atom,
    CharClass,
    Sequence,
    Alternative,
    Quantifier,
    Capture,
    Atomic,
    Assertion,
    Lookaround,
    BackReference,
    Call,
    CondRef,
    CondExpr,
    Absent,
    Keep,
}

public enum QuantifierType : byte
{
    Greedy = 0,
    NonGreedy = 1,
    Possessive = 2,
}

public enum OnigAssertionKind : byte
{
    LineStart,              // ^
    LineEnd,                // $
    BufferStart,            // \A
    BufferEnd,              // \z
    SemiEnd,                // \Z
    SearchStart,            // \G
    WordBoundary,           // \b (Unicode)
    NonWordBoundary,        // \B (Unicode)
    AsciiWordBoundary,      // \b (?W)
    AsciiNonWordBoundary,   // \B (?W)
    TextSegmentBoundary,    // \y
    NotTextSegmentBoundary, // \Y
}

/// <summary>
/// 130-bit start/follow character filter: 128 ASCII bits + NonAscii + Empty + End (just like GregsEx OnigStartBits,
/// used for follow-set auto-atomicity, give-back pruning, AltSwitch jump tables, and OnigScanner walks!).
/// </summary>
public readonly record struct StartBits(ulong Low, ulong High, bool NonAscii, bool Empty, bool End = false)
{
    public static StartBits None => default;
    public static StartBits EmptyOnly => new(0, 0, false, true, false);
    public static StartBits Any => new(ulong.MaxValue, ulong.MaxValue, true, true, true);

    public bool IsAny => Empty || (Low == ulong.MaxValue && High == ulong.MaxValue && NonAscii && End);

    public StartBits Union(StartBits other)
        => new(Low | other.Low, High | other.High, NonAscii || other.NonAscii, Empty || other.Empty, End || other.End);

    public StartBits Intersect(StartBits other)
        => new(Low & other.Low, High & other.High, NonAscii && other.NonAscii, Empty && other.Empty, End && other.End);

    public bool CanStartWith(int unit)
        => Empty || (unit < 0 ? End : unit < 64 ? ((Low & (1UL << unit)) != 0) : unit < 128 ? ((High & (1UL << (unit - 64))) != 0) : NonAscii);

    public bool DisjointUnits(StartBits other)
        => (Low & other.Low) == 0 && (High & other.High) == 0 && !(NonAscii && other.NonAscii);

    public static StartBits FromCodePoint(int cp)
        => cp < 64 ? new(1UL << cp, 0, false, false)
         : cp < 128 ? new(0, 1UL << (cp - 64), false, false)
         : new(0, 0, true, false);
}

public abstract class OnigNode
{
    public abstract OnigNodeKind Kind { get; }
    public int Offset { get; init; }
    public int SourceLength { get; init; }

    // Computed during analysis
    public int MinLength { get; set; }
    public int MaxLength { get; set; } = int.MaxValue;
    public bool CanMatchEmpty => MinLength == 0;
    public bool IsFixedLength => MinLength == MaxLength;

    internal StartBits? BitsCache;
    internal StartBits? FollowCache;
}

public sealed class EmptyNode : OnigNode
{
    public static readonly EmptyNode Instance = new();
    private EmptyNode() { MinLength = 0; MaxLength = 0; }
    public override OnigNodeKind Kind => OnigNodeKind.Empty;
}

/// <summary>
/// Contiguous literal string of UTF-16 code units.
/// When IgnoreCase is true, every code point in Text uses Oniguruma simple case folding
/// (multi-code-point folds are already expanded by the parser before Atom coalescing!).
/// </summary>
public sealed class AtomNode : OnigNode
{
    public string Text { get; }
    public bool IgnoreCase { get; }
    public bool IsAsciiOnly { get; }
    public bool HasSurrogate { get; }
    /// <summary>Single code point value if this atom is a single code point, else -1.</summary>
    public int SingleCodePoint { get; }

    public AtomNode(string text, bool ignoreCase, int offset = 0, int sourceLength = 0)
    {
        Text = text;
        IgnoreCase = ignoreCase;
        Offset = offset;
        SourceLength = sourceLength;
        MinLength = text.Length;
        MaxLength = text.Length;

        bool ascii = true;
        bool surr = false;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c > 0x7F)
            {
                ascii = false;
                if (char.IsSurrogate(c)) surr = true;
            }
        }
        IsAsciiOnly = ascii;
        HasSurrogate = surr;

        if (text.Length == 1)
            SingleCodePoint = text[0];
        else if (text.Length == 2 && char.IsSurrogatePair(text[0], text[1]))
            SingleCodePoint = char.ConvertToUtf32(text[0], text[1]);
        else
            SingleCodePoint = -1;
    }

    public override OnigNodeKind Kind => OnigNodeKind.Atom;
}

/// <summary>
/// Canonicalized Oniguruma character class with sorted disjoint inclusive code point ranges (0..0x10FFFF).
/// Ranges are already case-closed and already negated if originally negated.
/// </summary>
public sealed class CharClassNode : OnigNode
{
    public CodePointRange[] Ranges { get; }
    /// <summary>True when built by negation ([^..], \W, \S, \D, \H, \P{..}): accepts trailing lone high surrogate as 1 unit.</summary>
    public bool Negated { get; }
    /// <summary>True for standalone \w or \W (needed for Oniguruma's tune_next/NativePossessive semantics).</summary>
    public bool WordType { get; }
    /// <summary>True for '.' / '\N' (dot non-newline) or '\O' / '(?m).' (dot-all).</summary>
    public bool IsAnyChar { get; }
    public bool IsDotAll { get; }
    public bool IsDotNonNewline { get; }
    public bool IsAsciiOnly { get; }
    public bool HasNonAscii { get; }
    public bool HasAstral { get; }
    public bool HasBmp { get; }
    public bool MatchesSurrogates { get; }
    public ulong AsciiBitmapLo { get; }
    public ulong AsciiBitmapHi { get; }
    public CodePointRange[]? ComplementRanges { get; }

    public CharClassNode(
        CodePointRange[] positiveRanges,
        bool negated = false,
        bool wordType = false,
        bool isAnyChar = false,
        int offset = 0,
        int sourceLength = 0)
    {
        Ranges = positiveRanges;
        Negated = negated;
        WordType = wordType;
        IsAnyChar = isAnyChar;
        Offset = offset;
        SourceLength = sourceLength;

        IsAsciiOnly = CodePointRangeOps.IsAsciiOnly(positiveRanges);
        HasNonAscii = !IsAsciiOnly;
        HasAstral = CodePointRangeOps.HasAstral(positiveRanges);
        HasBmp = positiveRanges.Length > 0 && positiveRanges[0].Start <= 0xFFFF;
        MatchesSurrogates = CodePointRangeOps.Overlaps(positiveRanges, 0xD800, 0xDFFF);

        CodePointRangeOps.BuildAsciiBitmap(positiveRanges, out ulong lo, out ulong hi);
        AsciiBitmapLo = lo;
        AsciiBitmapHi = hi;

        IsDotAll = positiveRanges.Length == 1 && positiveRanges[0].Start == 0 && positiveRanges[0].End == CodePointRangeOps.MaxUnicode;
        IsDotNonNewline = !IsDotAll && positiveRanges.Length == 2
            && positiveRanges[0].Start == 0 && positiveRanges[0].End == '\n' - 1
            && positiveRanges[1].Start == '\n' + 1 && positiveRanges[1].End == CodePointRangeOps.MaxUnicode;

        if (!IsDotAll && positiveRanges.Length > 0 && positiveRanges[positiveRanges.Length - 1].End == CodePointRangeOps.MaxUnicode)
        {
            var comp = CodePointRangeOps.Complement(positiveRanges, CodePointRangeOps.MaxUnicode);
            if (comp.Length <= 16 && CodePointRangeOps.TotalCount(comp) <= 128)
                ComplementRanges = comp;
        }

        if (positiveRanges.Length == 0)
        {
            MinLength = 0;
            MaxLength = 0;
        }
        else if (HasAstral && !HasBmp)
        {
            MinLength = 2;
            MaxLength = 2;
        }
        else if (HasAstral)
        {
            MinLength = 1;
            MaxLength = 2;
        }
        else
        {
            MinLength = 1;
            MaxLength = 1;
        }
    }

    public bool IsEmpty => Ranges.Length == 0;

    private SimdScanners.CompiledCharClass? _compiled;
    public SimdScanners.CompiledCharClass GetCompiled() =>
        _compiled ??= SimdScanners.CompiledCharClass.GetOrCreate(Ranges, Negated, ComplementRanges);

    public override OnigNodeKind Kind => OnigNodeKind.CharClass;
}

public sealed class SequenceNode : OnigNode
{
    public OnigNode[] Items { get; set; }
    public SequenceNode(OnigNode[] items, int offset = 0, int sourceLength = 0)
    {
        Items = items;
        Offset = offset;
        SourceLength = sourceLength;
    }
    public override OnigNodeKind Kind => OnigNodeKind.Sequence;
}

public sealed class AlternativeNode : OnigNode
{
    public OnigNode[] Branches { get; set; }
    public AlternativeNode(OnigNode[] branches, int offset = 0, int sourceLength = 0)
    {
        Branches = branches;
        Offset = offset;
        SourceLength = sourceLength;
    }
    public override OnigNodeKind Kind => OnigNodeKind.Alternative;
}

public sealed class QuantifierNode : OnigNode
{
    public OnigNode Body { get; set; }
    public int Min { get; set; }
    public int Max { get; set; } // int.MaxValue = unbounded
    public QuantifierType QuantifierType { get; set; }
    public int CaptureStart { get; set; }
    public int CaptureEnd { get; set; }

    public QuantifierNode(OnigNode body, int min, int max, QuantifierType type, int offset = 0, int sourceLength = 0)
    {
        Body = body;
        Min = min;
        Max = max;
        QuantifierType = type;
        Offset = offset;
        SourceLength = sourceLength;
    }
    public override OnigNodeKind Kind => OnigNodeKind.Quantifier;
}

public sealed class CaptureNode : OnigNode
{
    public OnigNode Body { get; set; }
    public int Index { get; set; } // 1-based capture index
    public string? Name { get; }

    public CaptureNode(OnigNode body, int index, string? name = null, int offset = 0, int sourceLength = 0)
    {
        Body = body;
        Index = index;
        Name = name;
        Offset = offset;
        SourceLength = sourceLength;
    }
    public override OnigNodeKind Kind => OnigNodeKind.Capture;
}

public sealed class AtomicNode : OnigNode
{
    public OnigNode Body { get; set; }
    public AtomicNode(OnigNode body, int offset = 0, int sourceLength = 0)
    {
        Body = body;
        Offset = offset;
        SourceLength = sourceLength;
    }
    public override OnigNodeKind Kind => OnigNodeKind.Atomic;
}

public sealed class AssertionNode : OnigNode
{
    public OnigAssertionKind AssertionKind { get; }
    public AssertionNode(OnigAssertionKind kind, int offset = 0, int sourceLength = 0)
    {
        AssertionKind = kind;
        Offset = offset;
        SourceLength = sourceLength;
        MinLength = 0;
        MaxLength = 0;
    }
    public override OnigNodeKind Kind => OnigNodeKind.Assertion;
}

public sealed class LookaroundNode : OnigNode
{
    public OnigNode Body { get; set; }
    public bool IsPositive { get; }
    public bool IsLookbehind { get; }
    public int CaptureStart { get; set; }
    public int CaptureEnd { get; set; }

    public LookaroundNode(OnigNode body, bool isPositive, bool isLookbehind, int offset = 0, int sourceLength = 0)
    {
        Body = body;
        IsPositive = isPositive;
        IsLookbehind = isLookbehind;
        Offset = offset;
        SourceLength = sourceLength;
        MinLength = 0;
        MaxLength = 0;
    }
    public override OnigNodeKind Kind => OnigNodeKind.Lookaround;
}

public sealed class BackReferenceNode : OnigNode
{
    /// <summary>1-based capture group indices (last-defined first in Oniguruma when named group has duplicates).</summary>
    public int[] CaptureIndices { get; set; }
    public string? Name { get; }
    public bool IgnoreCase { get; }

    public BackReferenceNode(int[] indices, string? name, bool ignoreCase, int offset = 0, int sourceLength = 0)
    {
        CaptureIndices = indices;
        Name = name;
        IgnoreCase = ignoreCase;
        Offset = offset;
        SourceLength = sourceLength;
        MinLength = 0;
        MaxLength = int.MaxValue;
    }
    public override OnigNodeKind Kind => OnigNodeKind.BackReference;
}

public sealed class CallNode : OnigNode
{
    /// <summary>Target group number (0 = whole pattern, >= 1 = capture group).</summary>
    public int TargetGroup { get; set; }
    public string? Name { get; }
    public OnigNode? Callee { get; set; }

    public CallNode(int targetGroup, string? name, int offset = 0, int sourceLength = 0)
    {
        TargetGroup = targetGroup;
        Name = name;
        Offset = offset;
        SourceLength = sourceLength;
        MinLength = 0;
        MaxLength = int.MaxValue;
    }
    public override OnigNodeKind Kind => OnigNodeKind.Call;
}

public sealed class CondRefNode : OnigNode
{
    public int[] CaptureIndices { get; set; }
    public string? Name { get; }
    public OnigNode YesBranch { get; set; }
    public OnigNode? NoBranch { get; set; }

    public CondRefNode(int[] indices, string? name, OnigNode yes, OnigNode? no, int offset = 0, int sourceLength = 0)
    {
        CaptureIndices = indices;
        Name = name;
        YesBranch = yes;
        NoBranch = no;
        Offset = offset;
        SourceLength = sourceLength;
    }
    public override OnigNodeKind Kind => OnigNodeKind.CondRef;
}

public sealed class CondExprNode : OnigNode
{
    public OnigNode Condition { get; set; }
    public OnigNode YesBranch { get; set; }
    public OnigNode? NoBranch { get; set; }

    public CondExprNode(OnigNode condition, OnigNode yes, OnigNode? no, int offset = 0, int sourceLength = 0)
    {
        Condition = condition;
        YesBranch = yes;
        NoBranch = no;
        Offset = offset;
        SourceLength = sourceLength;
    }
    public override OnigNodeKind Kind => OnigNodeKind.CondExpr;
}

public sealed class AbsentNode : OnigNode
{
    public string Literal { get; }
    public AbsentNode(string literal, int offset = 0, int sourceLength = 0)
    {
        Literal = literal;
        Offset = offset;
        SourceLength = sourceLength;
        MinLength = 0;
        MaxLength = int.MaxValue;
    }
    public override OnigNodeKind Kind => OnigNodeKind.Absent;
}

public sealed class KeepNode : OnigNode
{
    public KeepNode(int offset = 0, int sourceLength = 0)
    {
        Offset = offset;
        SourceLength = sourceLength;
        MinLength = 0;
        MaxLength = 0;
    }
    public override OnigNodeKind Kind => OnigNodeKind.Keep;
}

public sealed class ParsedOnigPattern
{
    public required OnigNode Root { get; init; }
    public required OnigPatternOptions PatternOptions { get; init; }
    /// <summary>Total groups including group 0 (so GroupCount == CaptureCount + 1).</summary>
    public required int GroupCount { get; init; }
    public int CaptureCount => GroupCount - 1;
    public required string?[] GroupNames { get; init; }
    public Dictionary<string, int[]>? NamedCaptures { get; init; }
    public required int TreeDepth { get; init; }
    public required HashSet<int> CalledGroups { get; init; }
    public required List<BackReferenceNode> BackReferences { get; init; }
    public required List<CondRefNode> CondRefs { get; init; }
}
