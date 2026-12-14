using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using Onisha.Ast;
using Onisha.Unicode;

namespace Onisha.Parser;

[Flags]
internal enum OnigInlineOptions
{
    None = 0,
    IgnoreCase = 1,
    DotAll = 2,      // (?m)
    Extended = 4,    // (?x)
    AsciiWord = 8,   // (?W)
    AsciiDigit = 16, // (?D)
    AsciiSpace = 32, // (?S)
    AsciiPosix = 64, // (?P)
}

/// <summary>
/// Recursive-descent parser for ONIG_SYNTAX_ONIGURUMA (Oniguruma 6.9.10 over UTF-16LE),
/// producing an <see cref="OnigNode"/> AST with multi-code-point fold expansion, capture renumbering,
/// left-recursion checks, and Oniguruma's tune_next possessification for called groups.
/// </summary>
public sealed class OnigParser
{
    // Temporary non-capturing wrapper node used only during parsing (to preserve (?:...) for PlainFoldChars & IsZeroWidthAssertion)
    private sealed class GroupNode : OnigNode
    {
        public OnigNode Body;
        public GroupNode(OnigNode body, int offset, int length)
        {
            Body = body;
            Offset = offset;
            SourceLength = length;
        }
        public override OnigNodeKind Kind => (OnigNodeKind)255;
    }

    private readonly string _pattern;
    private readonly int _maxNestingDepth;
    private readonly int _maxCaptureGroups;
    private readonly bool _captureGroup;
    private readonly bool _dontCaptureGroup;
    private int _pos;
    private int _depth;
    private int _treeDepth;
    private int _groupCount;
    private int _behindDepth;
    private readonly Queue<int> _pending = new();
    private readonly List<CaptureNode> _captures = [null!]; // 1-based
    private readonly List<OnigNode> _references = new();
    private bool _hasNamed;

    private OnigParser(string pattern, OnigPatternOptions patternOptions, int maxNestingDepth, int maxCaptureGroups)
    {
        _pattern = pattern;
        _maxNestingDepth = maxNestingDepth;
        _maxCaptureGroups = maxCaptureGroups;
        _captureGroup = (patternOptions & OnigPatternOptions.CaptureGroup) != 0;
        _dontCaptureGroup = (patternOptions & OnigPatternOptions.DontCaptureGroup) != 0;
    }

    public static bool TryParse(
        string pattern,
        OnigPatternOptions patternOptions,
        OnigOptions options,
        out ParsedOnigPattern? parsed,
        out OnigDiagnostic diagnostic)
    {
        try
        {
            parsed = Parse(pattern, patternOptions, options);
            diagnostic = default;
            return true;
        }
        catch (OnigSyntaxException ex)
        {
            parsed = null;
            diagnostic = ex.Diagnostic;
            return false;
        }
    }

    public static ParsedOnigPattern Parse(string pattern, OnigPatternOptions patternOptions, OnigOptions options)
    {
        Polyfill.ThrowIfNull(pattern, nameof(pattern));

        if ((patternOptions & OnigPatternOptions.CaptureGroup) != 0 && (patternOptions & OnigPatternOptions.DontCaptureGroup) != 0)
            throw new ArgumentException("CaptureGroup and DontCaptureGroup cannot both be set.", nameof(patternOptions));

        if (((int)patternOptions & ~0x1F) != 0)
            throw new ArgumentOutOfRangeException(nameof(patternOptions), patternOptions, "Unknown OnigPatternOptions flag.");

        if (options.MaxPatternLength > 0 && pattern.Length > options.MaxPatternLength)
            throw new OnigSyntaxException(OnigDiagnosticCode.PatternLimitExceeded, 0, pattern.Length, "pattern too long");

        OnigInlineOptions inlineOpts = OnigInlineOptions.None;
        if ((patternOptions & OnigPatternOptions.IgnoreCase) != 0) inlineOpts |= OnigInlineOptions.IgnoreCase;
        if ((patternOptions & OnigPatternOptions.Multiline) != 0) inlineOpts |= OnigInlineOptions.DotAll;
        if ((patternOptions & OnigPatternOptions.Extended) != 0) inlineOpts |= OnigInlineOptions.Extended;

        var parser = new OnigParser(pattern, patternOptions, options.MaxNestingDepth, options.MaxCaptureGroups);
        OnigNode root = parser.ParseAlternation(inlineOpts);
        if (parser._pos < pattern.Length)
            throw parser.Error("unmatched close parenthesis", parser._pos, 1);

        parser.Resolve();

        int finalGroupCount = parser._groupCount + 1;
        string?[] groupNames = new string?[finalGroupCount];
        if (parser._dontCaptureGroup || (!parser._captureGroup && parser._hasNamed))
        {
            finalGroupCount = parser.Renumber(ref root, groupNames);
            Array.Resize(ref groupNames, finalGroupCount);
        }
        else
        {
            for (int g = 1; g < finalGroupCount; g++)
                groupNames[g] = parser._captures[g].Name;
        }

        // Build named captures map
        Dictionary<string, int[]>? namedCaptures = null;
        if (parser._hasNamed)
        {
            var lists = new Dictionary<string, List<int>>(StringComparer.Ordinal);
            for (int g = 1; g < finalGroupCount; g++)
            {
                string? name = groupNames[g];
                if (name is not null)
                {
                    if (!lists.TryGetValue(name, out var l))
                        lists[name] = l = new List<int>(1);
                    l.Add(g);
                }
            }
            if (lists.Count > 0)
            {
                namedCaptures = new Dictionary<string, int[]>(lists.Count, StringComparer.Ordinal);
                foreach (var kv in lists)
                    namedCaptures[kv.Key] = kv.Value.ToArray();
            }
        }

        // Collect calls, backrefs, condrefs & capture nodes
        var calledGroups = new HashSet<int>();
        var backrefs = new List<BackReferenceNode>();
        var condRefs = new List<CondRefNode>();
        var captureNodes = new Dictionary<int, CaptureNode>();

        // Apply Oniguruma's NativePossessive (tune_next) BEFORE stripping GroupNode wrappers!
        for (int i = 0; i < parser._references.Count; i++)
        {
            var r = parser._references[i];
            if (r is CallNode call) calledGroups.Add(call.TargetGroup);
            else if (r is BackReferenceNode br) backrefs.Add(br);
            else if (r is CondRefNode cr) condRefs.Add(cr);
        }

        if (calledGroups.Count > 0)
        {
            NativePossessiveIterative(root, calledGroups);
        }

        // Strip temporary GroupNode wrappers iteratively (safe for arbitrary nesting depth!)
        root = StripGroupsIterative(root, captureNodes);

        // Bind Callee nodes & validate no left-most recursion ("never ending recursion")
        if (calledGroups.Count > 0)
        {
            for (int i = 0; i < parser._references.Count; i++)
            {
                if (parser._references[i] is CallNode call)
                {
                    call.Callee = call.TargetGroup == 0
                        ? root
                        : (captureNodes.TryGetValue(call.TargetGroup, out var cn) ? cn : null);
                }
            }
            CheckRecursion(root, calledGroups, captureNodes);
        }

        return new ParsedOnigPattern
        {
            Root = root,
            PatternOptions = patternOptions,
            GroupCount = finalGroupCount,
            GroupNames = groupNames,
            NamedCaptures = namedCaptures,
            TreeDepth = parser._treeDepth,
            CalledGroups = calledGroups,
            BackReferences = backrefs,
            CondRefs = condRefs,
        };
    }

    private OnigSyntaxException Error(string message, int offset, int length = 1)
        => new(OnigDiagnosticCode.InvalidSyntax, offset, length, message);

    private OnigSyntaxException Unsupported(string message, int offset, int length)
        => new(OnigDiagnosticCode.UnsupportedFeature, offset, length, message);

    private bool AtEnd => _pos >= _pattern.Length;
    private char Peek(int ahead = 0) => _pos + ahead < _pattern.Length ? _pattern[_pos + ahead] : '\0';
    private bool HasAhead(int count) => _pos + count <= _pattern.Length;

    private OnigNode ParseAlternation(OnigInlineOptions options)
    {
        int start = _pos;
        if (++_depth > _maxNestingDepth || !Polyfill.TryEnsureSufficientExecutionStack())
            throw new OnigSyntaxException(OnigDiagnosticCode.NestingLimitExceeded, _pos, 1, "nesting too deep");

        int curDepth = 2 * _depth;
        if (curDepth > _treeDepth) _treeDepth = curDepth;

        OnigNode first = ParseSequence(options);
        if (AtEnd || Peek() != '|')
        {
            _depth--;
            return first;
        }

        var branches = new List<OnigNode>(4) { first };
        while (!AtEnd && Peek() == '|')
        {
            _pos++;
            branches.Add(ParseSequence(options));
        }
        _depth--;
        return new AlternativeNode(branches.ToArray(), start, _pos - start);
    }

    private OnigNode ParseSequence(OnigInlineOptions options)
    {
        int start = _pos;
        var items = new List<OnigNode>(8);
        bool hasIgnoreCaseChar = false;

        while (true)
        {
            SkipExtended(options);
            if (_pending.Count == 0 && (AtEnd || Peek() is '|' or ')'))
                break;

            if (_pending.Count == 0 && TryIsolatedOption(ref options))
            {
                items.Add(ParseAlternation(options));
                break;
            }

            int atomStart = _pos;
            OnigNode? atom = ParseAtom(options);
            if (atom is null) continue;

            atom = ParseQuantifiers(atom, atomStart, options);
            if (!hasIgnoreCaseChar)
            {
                if (atom is AtomNode { IgnoreCase: true }
                    || (atom is QuantifierNode { Body: AtomNode { IgnoreCase: true } })
                    || (atom is GroupNode)
                    || (atom is QuantifierNode { Min: 1, Max: 1 }))
                {
                    hasIgnoreCaseChar = true;
                }
            }
            items.Add(atom);
        }

        if (_behindDepth == 0 && hasIgnoreCaseChar && items.Count > 0)
        {
            ExpandMultiFolds(items);
        }

        if (items.Count == 0) return EmptyNode.Instance;
        if (items.Count == 1) return items[0];
        return new SequenceNode(items.ToArray(), start, _pos - start);
    }

    private static void ExpandMultiFolds(List<OnigNode> children)
    {
        // Unwrap plain ignore-case (?:...) and {1} so runs across them fold together
        for (int i = 0; i < children.Count; i++)
        {
            var node = children[i];
            if (node.Kind != OnigNodeKind.Atom && PlainFoldChars(node) is { } chars)
            {
                children.RemoveAt(i);
                children.InsertRange(i, chars);
            }
        }

        for (int i = 0; i < children.Count; i++)
        {
            var child = children[i];
            if (child is QuantifierNode q && q.Body is AtomNode { IgnoreCase: true, SingleCodePoint: >= 0 } qAtom)
            {
                if (OnigUnicode.MultiFoldOf(qAtom.SingleCodePoint) is { } own)
                {
                    q.Body = MemberAlternatives(qAtom, own.Fold, own.Members);
                }
                continue;
            }

            if (child is not AtomNode { IgnoreCase: true, SingleCodePoint: >= 0 })
                continue;

            int end = i;
            while (end < children.Count && children[end] is AtomNode { IgnoreCase: true, SingleCodePoint: >= 0 })
                end++;

            int runLen = end - i;
            // Fast scan: check if ANY char in the run starts a multi-fold or IS a multi-fold member!
            bool anyCandidate = false;
            for (int k = i; k < end; k++)
            {
                int cp = ((AtomNode)children[k]).SingleCodePoint;
                if (OnigUnicode.MultiFoldOf(cp) is not null) { anyCandidate = true; break; }
                int folded = OnigUnicode.Fold(cp);
                if (OnigUnicode.MultiFoldsStartingWith(folded).Length > 0 && k + 1 < end)
                {
                    anyCandidate = true;
                    break;
                }
            }

            if (!anyCandidate)
            {
                i = end - 1;
                continue;
            }

            var segments = new List<OnigNode>(runLen);
            bool changed = false;
            for (int at = 0; at < runLen;)
            {
                var curAtom = (AtomNode)children[i + at];
                var (length, members) = LongestFold(children, i, runLen, at);
                if (length > 0)
                {
                    var plainItems = new OnigNode[length];
                    for (int k = 0; k < length; k++) plainItems[k] = children[i + at + k];
                    var plain = new SequenceNode(plainItems, curAtom.Offset, curAtom.SourceLength);
                    var memberSet = new CharClassNode(CaseClosedSet(members!), offset: curAtom.Offset, sourceLength: curAtom.SourceLength);
                    segments.Add(new AlternativeNode([plain, memberSet], curAtom.Offset, curAtom.SourceLength));
                    at += length;
                    changed = true;
                }
                else if (OnigUnicode.MultiFoldOf(curAtom.SingleCodePoint) is { } own)
                {
                    segments.Add(MemberAlternatives(curAtom, own.Fold, own.Members));
                    at++;
                    changed = true;
                }
                else
                {
                    segments.Add(curAtom);
                    at++;
                }
            }

            if (changed)
            {
                children.RemoveRange(i, runLen);
                children.InsertRange(i, segments);
                i += segments.Count - 1;
            }
            else
            {
                i = end - 1;
            }
        }
    }

    private static List<OnigNode>? PlainFoldChars(OnigNode node)
    {
        switch (node)
        {
            case AtomNode { IgnoreCase: true, SingleCodePoint: >= 0 }:
                return [node];
            case GroupNode g:
                return PlainFoldChars(g.Body);
            case QuantifierNode { Min: 1, Max: 1 } q:
                return PlainFoldChars(q.Body);
            case SequenceNode s:
                {
                    var chars = new List<OnigNode>(s.Items.Length);
                    for (int i = 0; i < s.Items.Length; i++)
                    {
                        if (PlainFoldChars(s.Items[i]) is not { } inner) return null;
                        chars.AddRange(inner);
                    }
                    return chars.Count > 0 ? chars : null;
                }
            default:
                return null;
        }
    }

    private static (int Length, int[]? Members) LongestFold(List<OnigNode> children, int baseIdx, int runLen, int at)
    {
        int bestLen = 0;
        int[]? bestMembers = null;
        int firstFold = OnigUnicode.Fold(((AtomNode)children[baseIdx + at]).SingleCodePoint);
        var candidates = OnigUnicode.MultiFoldsStartingWith(firstFold);
        for (int c = 0; c < candidates.Length; c++)
        {
            var (fold, members) = candidates[c];
            if (fold.Length <= bestLen || at + fold.Length > runLen) continue;
            bool spells = true;
            for (int j = 1; j < fold.Length; j++)
            {
                if (OnigUnicode.Fold(((AtomNode)children[baseIdx + at + j]).SingleCodePoint) != fold[j])
                {
                    spells = false;
                    break;
                }
            }
            if (spells)
            {
                bestLen = fold.Length;
                bestMembers = members;
            }
        }
        return (bestLen, bestMembers);
    }

    private static CodePointRange[] CaseClosedSet(int[] members)
    {
        var list = new List<CodePointRange>(members.Length * 2);
        for (int i = 0; i < members.Length; i++)
        {
            var eq = OnigUnicode.CaseClass(members[i]);
            for (int j = 0; j < eq.Length; j++)
                list.Add(new CodePointRange(eq[j], eq[j]));
        }
        return CodePointRangeOps.Normalize(list);
    }

    private static OnigNode MemberAlternatives(AtomNode head, int[] fold, int[] members)
    {
        var memberSet = new CharClassNode(CaseClosedSet(members), offset: head.Offset, sourceLength: head.SourceLength);
        var spelledItems = new OnigNode[fold.Length];
        for (int i = 0; i < fold.Length; i++)
            spelledItems[i] = new AtomNode(OnigUnicode.ToUtf16(fold[i]), ignoreCase: true, head.Offset, head.SourceLength);
        var spelled = new SequenceNode(spelledItems, head.Offset, head.SourceLength);
        return new AlternativeNode([head, memberSet, spelled], head.Offset, head.SourceLength);
    }

    private void SkipExtended(OnigInlineOptions options)
    {
        if ((options & OnigInlineOptions.Extended) == 0) return;
        while (!AtEnd)
        {
            char c = Peek();
            if (c is ' ' or '\t' or '\n' or '\r' or '\f' or '\v') _pos++;
            else if (c == '#')
            {
                while (!AtEnd && Peek() != '\n') _pos++;
            }
            else break;
        }
    }

    private static bool IsSimpleQuantifier(int min, int max) => (min, max) is (0, 1) or (0, int.MaxValue) or (1, int.MaxValue);

    private OnigNode ParseQuantifiers(OnigNode atom, int atomStart, OnigInlineOptions options)
    {
        int stacked = 0;
        while (true)
        {
            SkipExtended(options);
            if (AtEnd) return atom;

            int min, max;
            char c = Peek();
            bool interval = false;
            int qStart = _pos;
            if (c == '*') { min = 0; max = int.MaxValue; _pos++; }
            else if (c == '+') { min = 1; max = int.MaxValue; _pos++; }
            else if (c == '?') { min = 0; max = 1; _pos++; }
            else if (c == '{' && TryInterval(out min, out max)) { interval = true; }
            else return atom;

            if (IsZeroWidthAssertion(atom))
                throw Error("target of repeat operator is invalid", qStart, _pos - qStart);

            var mode = QuantifierType.Greedy;
            if (interval && min > max && max != int.MaxValue)
            {
                // {n,m} with n > m is possessive between m and n.
                (min, max) = (max, min);
                mode = QuantifierType.Possessive;
            }
            else if (!AtEnd && Peek() == '?' && !(interval && min == max))
            {
                // {n}? is not reluctant in Oniguruma syntax: it is (?:x{n})?
                mode = QuantifierType.NonGreedy;
                _pos++;
            }
            else if (!interval && !AtEnd && Peek() == '+')
            {
                mode = QuantifierType.Possessive;
                _pos++;
            }

            if (atom is QuantifierNode prevQ && stacked > 0
                && mode == QuantifierType.Greedy && prevQ.QuantifierType == QuantifierType.Greedy
                && IsSimpleQuantifier(prevQ.Min, prevQ.Max) && IsSimpleQuantifier(min, max))
            {
                // Oniguruma onig_reduce_nested_quantifier: x** -> x*, (x+)? -> x*, (x?)? -> x?, (x+)+ -> x+
                if (prevQ.Min == 0 && prevQ.Max == 1 && min == 0 && max == 1) { prevQ.Min = 0; prevQ.Max = 1; }
                else if (prevQ.Min == 1 && min == 1) { prevQ.Min = 1; prevQ.Max = int.MaxValue; }
                else { prevQ.Min = 0; prevQ.Max = int.MaxValue; }
                continue;
            }

            if (++stacked > _maxNestingDepth)
                throw new OnigSyntaxException(OnigDiagnosticCode.NestingLimitExceeded, qStart, _pos - qStart, "too many nested quantifiers");

            int d = 2 * _depth + stacked;
            if (d > _treeDepth) _treeDepth = d;

            atom = new QuantifierNode(atom, min, max, mode, atomStart, _pos - atomStart);
        }
    }

    private static bool IsZeroWidthAssertion(OnigNode node) => node switch
    {
        AssertionNode or KeepNode or LookaroundNode => true,
        GroupNode g => IsZeroWidthAssertion(g.Body),
        _ => false,
    };

    private bool TryInterval(out int min, out int max)
    {
        min = max = 0;
        int p = _pos + 1;
        int lowStart = p;
        while (p < _pattern.Length && Polyfill.IsAsciiDigit(_pattern[p])) p++;
        bool hasLow = p > lowStart;
        bool hasHigh = false;
        bool hasComma = false;
        int highStart = 0;
        if (p < _pattern.Length && _pattern[p] == ',')
        {
            hasComma = true;
            p++;
            highStart = p;
            while (p < _pattern.Length && Polyfill.IsAsciiDigit(_pattern[p])) p++;
            hasHigh = p > highStart;
        }
        if (p >= _pattern.Length || _pattern[p] != '}' || (!hasLow && !hasHigh))
            return false;

        min = hasLow ? ParseCount(lowStart, hasComma ? highStart - 1 : p) : 0;
        max = hasComma ? (hasHigh ? ParseCount(highStart, p) : int.MaxValue) : min;
        _pos = p + 1;
        return true;
    }

    private int ParseCount(int start, int end)
    {
        if (!Polyfill.TryParseInt(_pattern.AsSpan(start, end - start), NumberStyles.None, out int value) || value > 100000)
            throw Error("too big number for repeat range", start, end - start);
        return value;
    }

    private OnigNode? ParseAtom(OnigInlineOptions options)
    {
        int start = _pos;
        if (_pending.Count > 0)
            return CharNode(_pending.Dequeue(), start, options);

        char c = _pattern[_pos];
        switch (c)
        {
            case '(':
                return ParseGroup(options);
            case '[':
                {
                    var ranges = ParseClass(options, out bool negated);
                    var node = new CharClassNode(ranges, negated: negated, offset: start, sourceLength: _pos - start);
                    return (options & OnigInlineOptions.IgnoreCase) != 0 && !negated ? WithMultiFolds(node, start) : node;
                }
            case '.':
                _pos++;
                bool dotAll = (options & OnigInlineOptions.DotAll) != 0;
                return new CharClassNode(dotAll ? OnigUnicode.DotAllRanges : OnigUnicode.DotNonNewlineRanges, negated: false, isAnyChar: true, offset: start, sourceLength: 1);
            case '^':
                _pos++;
                return new AssertionNode(OnigAssertionKind.LineStart, start, 1);
            case '$':
                _pos++;
                return new AssertionNode(OnigAssertionKind.LineEnd, start, 1);
            case '*' or '+' or '?':
                throw Error("target of repeat operator is not specified", start);
            case '{':
                {
                    int saved = _pos;
                    if (TryInterval(out _, out _))
                        throw Error("target of repeat operator is not specified", saved, _pos - saved);
                    _pos++;
                    return CharNode('{', start, options);
                }
            case '\\':
                return ParseEscape(options);
            default:
                return CharNode(ReadCodePoint(), start, options);
        }
    }

    private int ReadCodePoint()
    {
        char c = _pattern[_pos++];
        if (char.IsHighSurrogate(c) && _pos < _pattern.Length && char.IsLowSurrogate(_pattern[_pos]))
            return char.ConvertToUtf32(c, _pattern[_pos++]);
        if (char.IsSurrogate(c))
            throw new OnigSyntaxException(OnigDiagnosticCode.InvalidPatternEncoding, _pos - 1, 1, "invalid code point value");
        return c;
    }

    private AtomNode CharNode(int cp, int start, OnigInlineOptions options) =>
        new(OnigUnicode.ToUtf16(cp), (options & OnigInlineOptions.IgnoreCase) != 0, start, _pos - start);

    private OnigNode? ParseGroup(OnigInlineOptions options)
    {
        int start = _pos++;
        if (Peek() != '?')
        {
            var cap = OpenCapture(start, null);
            cap.Body = ParseGroupBody(options, start);
            return cap;
        }

        _pos++;
        char c = Peek();
        switch (c)
        {
            case '#':
                while (!AtEnd && Peek() != ')') _pos++;
                if (AtEnd) throw Error("end pattern in group", start, _pos - start);
                _pos++;
                return null;
            case ':':
                _pos++;
                return new GroupNode(ParseGroupBody(options, start), start, _pos - start);
            case '=' or '!':
                {
                    _pos++;
                    bool isPos = c == '=';
                    return new LookaroundNode(ParseGroupBody(options, start), isPositive: isPos, isLookbehind: false, start, _pos - start);
                }
            case '>':
                _pos++;
                return new AtomicNode(ParseGroupBody(options, start), start, _pos - start);
            case '~':
                return ParseAbsent(options, start);
            case '(':
                return ParseConditional(options, start);
            case '<' when Peek(1) is '=' or '!':
                {
                    bool isPos = Peek(1) == '=';
                    _pos += 2;
                    _behindDepth++;
                    OnigNode body;
                    try
                    {
                        body = ParseGroupBody(options, start);
                    }
                    finally
                    {
                        _behindDepth--;
                    }
                    CheckLookBehind(body, negative: !isPos, start);
                    return new LookaroundNode(body, isPositive: isPos, isLookbehind: true, start, _pos - start);
                }
            case '<' or '\'':
                {
                    _pos++;
                    string name = ReadGroupName(c == '<' ? '>' : '\'');
                    var cap = OpenCapture(start, name);
                    cap.Body = ParseGroupBody(options, start);
                    return cap;
                }
            case '{' or '*':
                throw Unsupported("callouts are not supported", start, 2);
            default:
                {
                    ParseOptionLetters(ref options, start, out bool isolated);
                    if (isolated) throw Error("invalid option", start, _pos - start);
                    return new GroupNode(ParseGroupBody(options, start), start, _pos - start);
                }
        }
    }

    private OnigNode ParseGroupBody(OnigInlineOptions options, int start)
    {
        OnigNode body = ParseAlternation(options);
        if (AtEnd || Peek() != ')')
            throw Error("end pattern with unmatched parenthesis", start, _pos - start);
        _pos++;
        return body;
    }

    private CaptureNode OpenCapture(int start, string? name)
    {
        if (_groupCount + 1 >= _maxCaptureGroups)
            throw new OnigSyntaxException(OnigDiagnosticCode.CaptureLimitExceeded, start, 1, "too many capture groups");

        var node = new CaptureNode(EmptyNode.Instance, ++_groupCount, name, start, 0);
        _captures.Add(node);
        if (name is not null) _hasNamed = true;
        return node;
    }

    private string ReadGroupName(char close)
    {
        int start = _pos;
        while (!AtEnd && Peek() != close && Peek() != ')') _pos++;
        if (AtEnd || Peek() != close || _pos == start)
            throw Error("invalid group name", start, Math.Max(1, _pos - start));

        string name = _pattern.Substring(start, _pos - start);
        int first = char.IsHighSurrogate(name[0]) && name.Length > 1 ? char.ConvertToUtf32(name[0], name[1]) : name[0];
        if (Polyfill.IsAsciiDigit(name[0]) || !CodePointRangeOps.Contains(OnigUnicode.GetPropertyRanges(OnigUnicode.Word), first))
            throw Error("invalid group name", start, name.Length);

        _pos++;
        return name;
    }

    private void CheckLookBehind(OnigNode node, bool negative, int start)
    {
        var stack = new Stack<OnigNode>();
        stack.Push(node);
        while (stack.Count > 0)
        {
            var cur = stack.Pop();
            bool invalid = cur switch
            {
                LookaroundNode la => !la.IsLookbehind || (!la.IsPositive && !negative),
                AssertionNode a => a.AssertionKind is OnigAssertionKind.BufferEnd or OnigAssertionKind.SemiEnd,
                CaptureNode => negative,
                _ => false,
            };
            if (invalid)
                throw Error("invalid pattern in look-behind", start, _pos - start);

            PushChildren(cur, stack);
        }
    }

    private static void PushChildren(OnigNode node, Stack<OnigNode> stack)
    {
        switch (node)
        {
            case GroupNode g: stack.Push(g.Body); break;
            case SequenceNode s:
                for (int i = 0; i < s.Items.Length; i++) stack.Push(s.Items[i]);
                break;
            case AlternativeNode a:
                for (int i = 0; i < a.Branches.Length; i++) stack.Push(a.Branches[i]);
                break;
            case QuantifierNode q: stack.Push(q.Body); break;
            case CaptureNode c: stack.Push(c.Body); break;
            case AtomicNode at: stack.Push(at.Body); break;
            case LookaroundNode la: stack.Push(la.Body); break;
            case CondRefNode cr:
                stack.Push(cr.YesBranch);
                if (cr.NoBranch is not null) stack.Push(cr.NoBranch);
                break;
            case CondExprNode ce:
                stack.Push(ce.Condition);
                stack.Push(ce.YesBranch);
                if (ce.NoBranch is not null) stack.Push(ce.NoBranch);
                break;
        }
    }

    private bool TryIsolatedOption(ref OnigInlineOptions options)
    {
        if (!(Peek() == '(' && Peek(1) == '?' && IsOptionLetter(Peek(2))))
            return false;

        int saved = _pos;
        var copy = options;
        _pos += 2;
        ParseOptionLetters(ref copy, saved, out bool isolated);
        if (!isolated)
        {
            _pos = saved;
            return false;
        }
        options = copy;
        return true;
    }

    private static bool IsOptionLetter(char c) => c is 'i' or 'm' or 'x' or 'W' or 'D' or 'S' or 'P' or 'y' or 'C' or 'I' or 'L' or '-';

    private void ParseOptionLetters(ref OnigInlineOptions options, int start, out bool isolated)
    {
        bool negative = false;
        while (true)
        {
            if (AtEnd) throw Error("end pattern in group", start, _pos - start);
            char c = Peek();
            _pos++;
            OnigInlineOptions flag;
            switch (c)
            {
                case ')': isolated = true; return;
                case ':': isolated = false; return;
                case '-': negative = true; continue;
                case 'i': flag = OnigInlineOptions.IgnoreCase; break;
                case 'm': flag = OnigInlineOptions.DotAll; break;
                case 'x': flag = OnigInlineOptions.Extended; break;
                case 'W': flag = OnigInlineOptions.AsciiWord; break;
                case 'D': flag = OnigInlineOptions.AsciiDigit; break;
                case 'S': flag = OnigInlineOptions.AsciiSpace; break;
                case 'P': flag = OnigInlineOptions.AsciiPosix | OnigInlineOptions.AsciiWord | OnigInlineOptions.AsciiDigit | OnigInlineOptions.AsciiSpace; break;
                case 'y':
                    if (Peek() == '{' && Peek(1) == 'g' && Peek(2) == '}')
                    {
                        _pos += 3;
                        continue;
                    }
                    throw Unsupported("text segment word mode is not supported", start, _pos - start);
                case 'C' or 'I' or 'L':
                    throw Unsupported("whole options are not supported", _pos - 1, 1);
                default:
                    throw Error("undefined group option", _pos - 1, 1);
            }
            options = negative ? options & ~flag : options | flag;
        }
    }

    private OnigNode ParseAbsent(OnigInlineOptions options, int start)
    {
        _pos++;
        if (Peek() == '|')
            throw Unsupported("absent expressions and stoppers are not supported", start, 3);

        OnigNode body = ParseGroupBody(options, start);
        var sb = new StringBuilder();
        if (TryPlainLiteral(body, sb, out bool ic) && sb.Length > 0 && !ic)
            return new AbsentNode(sb.ToString(), start, _pos - start);

        // General absent repeater: (?:(?!body)\O)*
        var look = new LookaroundNode(body, isPositive: false, isLookbehind: false, start, _pos - start);
        var any = new CharClassNode(OnigUnicode.DotAllRanges, negated: false, isAnyChar: true, offset: start, sourceLength: _pos - start);
        var step = new SequenceNode([look, any], start, _pos - start);
        return new QuantifierNode(step, 0, int.MaxValue, QuantifierType.Greedy, start, _pos - start);
    }

    private static bool TryPlainLiteral(OnigNode node, StringBuilder sb, out bool ignoreCase)
    {
        ignoreCase = false;
        switch (node)
        {
            case AtomNode a:
                sb.Append(a.Text);
                ignoreCase = a.IgnoreCase;
                return true;
            case SequenceNode s:
                for (int i = 0; i < s.Items.Length; i++)
                {
                    if (!TryPlainLiteral(s.Items[i], sb, out bool ic)) return false;
                    ignoreCase |= ic;
                }
                return true;
            case GroupNode g:
                return TryPlainLiteral(g.Body, sb, out ignoreCase);
            default:
                return false;
        }
    }

    private OnigNode ParseConditional(OnigInlineOptions options, int start)
    {
        _pos++;
        int condStart = _pos;
        bool isRef = TryConditionReference(out string reference);
        OnigNode? condExpr = null;
        if (!isRef)
        {
            condExpr = ParseAlternation(options);
            if (AtEnd || Peek() != ')')
                throw Error("invalid conditional pattern", start, _pos - start);
            _pos++;
        }

        OnigNode body = ParseAlternation(options);
        if (AtEnd || Peek() != ')')
            throw Error("end pattern with unmatched parenthesis", start, _pos - start);
        _pos++;

        OnigNode yesBranch;
        OnigNode? noBranch = null;
        if (body is AlternativeNode alt)
        {
            if (alt.Branches.Length > 2)
                throw Error("invalid conditional pattern", start, _pos - start);
            yesBranch = alt.Branches[0];
            noBranch = alt.Branches[1];
        }
        else
        {
            yesBranch = body;
        }

        if (isRef)
        {
            var cr = new CondRefNode([], null, yesBranch, noBranch, start, _pos - start);
            BindReference(cr, reference, condStart, isCall: false);
            return cr;
        }

        return new CondExprNode(condExpr!, yesBranch, noBranch, start, _pos - start);
    }

    private bool TryConditionReference(out string reference)
    {
        reference = "";
        int p = _pos;
        if (Peek() is '<' or '\'')
        {
            char close = Peek() == '<' ? '>' : '\'';
            int end = _pattern.IndexOf(close, p + 1);
            if (end < 0 || end + 1 >= _pattern.Length || _pattern[end + 1] != ')')
                return false;
            reference = _pattern.Substring(p + 1, end - p - 1);
            _pos = end + 2;
            return true;
        }

        while (p < _pattern.Length && (Polyfill.IsAsciiDigit(_pattern[p]) || (p == _pos && _pattern[p] is '+' or '-')))
            p++;
        if (p > _pos && p < _pattern.Length && _pattern[p] == ')' && Polyfill.IsAsciiDigit(_pattern[p - 1]))
        {
            reference = _pattern.Substring(_pos, p - _pos);
            _pos = p + 1;
            return true;
        }
        return false;
    }

    private OnigNode ParseEscape(OnigInlineOptions options)
    {
        int start = _pos++;
        if (AtEnd) throw Error("end pattern at escape", start);

        char c = _pattern[_pos++];
        switch (c)
        {
            case 'w' or 'W' or 's' or 'S' or 'd' or 'D' or 'h' or 'H':
                return new CharClassNode(
                    TypeSet(c, options, standalone: true),
                    negated: char.IsUpper(c),
                    wordType: c is 'w' or 'W',
                    offset: start,
                    sourceLength: _pos - start);
            case 'p' or 'P' when Peek() == '{':
                {
                    bool negated = (c == 'P') != (Peek(1) == '^');
                    return new CharClassNode(
                        ParseProperty(c == 'P', start, options, standalone: true),
                        negated: negated,
                        offset: start,
                        sourceLength: _pos - start);
                }
            case 'b':
                return new AssertionNode((options & OnigInlineOptions.AsciiWord) != 0 ? OnigAssertionKind.AsciiWordBoundary : OnigAssertionKind.WordBoundary, start, 2);
            case 'B':
                return new AssertionNode((options & OnigInlineOptions.AsciiWord) != 0 ? OnigAssertionKind.AsciiNonWordBoundary : OnigAssertionKind.NonWordBoundary, start, 2);
            case 'A': return new AssertionNode(OnigAssertionKind.BufferStart, start, 2);
            case 'z': return new AssertionNode(OnigAssertionKind.BufferEnd, start, 2);
            case 'Z': return new AssertionNode(OnigAssertionKind.SemiEnd, start, 2);
            case 'G': return new AssertionNode(OnigAssertionKind.SearchStart, start, 2);
            case 'K': return new KeepNode(start, 2);
            case 'N': return new CharClassNode(OnigUnicode.DotNonNewlineRanges, negated: false, isAnyChar: true, offset: start, sourceLength: 2);
            case 'O': return new CharClassNode(OnigUnicode.DotAllRanges, negated: false, isAnyChar: true, offset: start, sourceLength: 2);
            case 'R': return GeneralNewline(start);
            case 'X': return TextSegment(start);
            case 'y': return new AssertionNode(OnigAssertionKind.TextSegmentBoundary, start, 2);
            case 'Y': return new AssertionNode(OnigAssertionKind.NotTextSegmentBoundary, start, 2);
            case 'k':
                if (Peek() is '<' or '\'')
                {
                    string reference = ReadReference(start);
                    var br = new BackReferenceNode([], null, (options & OnigInlineOptions.IgnoreCase) != 0, start, _pos - start);
                    BindReference(br, reference, start, isCall: false);
                    return br;
                }
                return CharNode('k', start, options);
            case 'g':
                if (Peek() is '<' or '\'')
                {
                    string reference = ReadReference(start);
                    var call = new CallNode(-1, null, start, _pos - start);
                    BindReference(call, reference, start, isCall: true);
                    return call;
                }
                return CharNode('g', start, options);
            case >= '1' and <= '9':
                {
                    _pos--;
                    int numStart = _pos;
                    while (!AtEnd && Polyfill.IsAsciiDigit(Peek())) _pos++;
                    if (Polyfill.TryParseInt(_pattern.AsSpan(numStart, _pos - numStart), NumberStyles.None, out int n)
                        && (n <= _groupCount || n <= 9))
                    {
                        var br = new BackReferenceNode([n], null, (options & OnigInlineOptions.IgnoreCase) != 0, start, _pos - start);
                        _references.Add(br);
                        return br;
                    }
                    _pos = numStart;
                    if (Peek() >= '8')
                    {
                        _pos++;
                        return CharNode(_pattern[_pos - 1], start, options);
                    }
                    return CharNode(AssembleBytes(ReadOctal(3) & 0xFF, start, inClass: false), start, options);
                }
            default:
                _pos = start;
                return CharNode(ReadEscapedChar(start, inClass: false), start, options);
        }
    }

    private static OnigNode GeneralNewline(int start)
    {
        // (?>\r\n|[\n\v\f\r\x85\u2028\u2029])
        var crlf = new AtomNode("\r\n", ignoreCase: false, start, 2);
        var nlSet = new CharClassNode([new(0x0A, 0x0D), new(0x85, 0x85), new(0x2028, 0x2029)], offset: start, sourceLength: 2);
        return new AtomicNode(new AlternativeNode([crlf, nlSet], start, 2), start, 2);
    }

    private static OnigNode TextSegment(int start)
    {
        // (?>\O(?:\Y\O)*)
        var any1 = new CharClassNode(OnigUnicode.DotAllRanges, negated: false, isAnyChar: true, offset: start, sourceLength: 2);
        var notSeg = new AssertionNode(OnigAssertionKind.NotTextSegmentBoundary, start, 2);
        var any2 = new CharClassNode(OnigUnicode.DotAllRanges, negated: false, isAnyChar: true, offset: start, sourceLength: 2);
        var rest = new QuantifierNode(new SequenceNode([notSeg, any2], start, 2), 0, int.MaxValue, QuantifierType.Greedy, start, 2);
        return new AtomicNode(new SequenceNode([any1, rest], start, 2), start, 2);
    }

    private string ReadReference(int start)
    {
        char close = Peek() == '<' ? '>' : '\'';
        _pos++;
        int end = _pattern.IndexOf(close, _pos);
        if (end < 0 || end == _pos)
            throw Error("invalid backref or call", start, _pattern.Length - start);
        string reference = _pattern.Substring(_pos, end - _pos);
        _pos = end + 1;
        return reference;
    }

    private void BindReference(OnigNode node, string reference, int start, bool isCall)
    {
        if (!isCall && reference.Length > 1)
        {
            int levelAt = reference.IndexOfAny(['+', '-'], 1);
            if (levelAt > 0 && levelAt + 1 < reference.Length)
            {
                bool allDigits = true;
                for (int k = levelAt + 1; k < reference.Length; k++)
                    if (!Polyfill.IsAsciiDigit(reference[k])) { allDigits = false; break; }
                if (allDigits)
                    throw Unsupported("backreferences with a recursion level are not supported", start, _pos - start);
            }
        }

        if (reference.Length > 0 && (Polyfill.IsAsciiDigit(reference[0]) || reference[0] is '+' or '-'))
        {
            if (!Polyfill.TryParseInt(reference.AsSpan(), NumberStyles.AllowLeadingSign, out int n))
                throw Error("invalid backref number", start, _pos - start);

            if (reference[0] == '-') n = _groupCount + 1 + n;
            else if (reference[0] == '+') n = _groupCount + n;

            if (n < 0 || (n == 0 && !isCall))
                throw Error("invalid backref number", start, _pos - start);

            switch (node)
            {
                case BackReferenceNode br: br.CaptureIndices = [n]; break;
                case CondRefNode cr: cr.CaptureIndices = [n]; break;
                case CallNode call: call.TargetGroup = n; break;
            }
        }
        else
        {
            // Store unresolved name
            _references.Add(node);
            switch (node)
            {
                case BackReferenceNode br:
                    _unresolvedNames[br] = reference;
                    return;
                case CondRefNode cr:
                    _unresolvedNames[cr] = reference;
                    return;
                case CallNode call:
                    _unresolvedNames[call] = reference;
                    return;
            }
        }

        _references.Add(node);
    }

    private readonly Dictionary<OnigNode, string> _unresolvedNames = new();

    private void Resolve()
    {
        for (int i = 0; i < _references.Count; i++)
        {
            var node = _references[i];
            if (_unresolvedNames.TryGetValue(node, out string? name))
            {
                var groups = new List<int>(2);
                for (int g = 1; g < _captures.Count; g++)
                {
                    if (_captures[g].Name == name)
                        groups.Add(g);
                }
                if (groups.Count == 0)
                    throw Error("undefined name reference", node.Offset, node.SourceLength);
                if (node is CallNode && groups.Count > 1)
                    throw Error("multiplex defined name call", node.Offset, node.SourceLength);

                var arr = groups.ToArray();
                switch (node)
                {
                    case BackReferenceNode br:
                        // Oniguruma checks the last-defined group of a name first!
                        Array.Reverse(arr);
                        br.CaptureIndices = arr;
                        break;
                    case CondRefNode cr:
                        cr.CaptureIndices = arr;
                        break;
                    case CallNode call:
                        call.TargetGroup = arr[arr.Length - 1];
                        break;
                }
            }
            else
            {
                switch (node)
                {
                    case BackReferenceNode br:
                        foreach (int g in br.CaptureIndices)
                            if (g > _groupCount) throw Error("invalid backref number", node.Offset, node.SourceLength);
                        break;
                    case CondRefNode cr:
                        foreach (int g in cr.CaptureIndices)
                            if (g > _groupCount) throw Error("invalid backref number", node.Offset, node.SourceLength);
                        break;
                    case CallNode call:
                        if (call.TargetGroup > _groupCount)
                            throw Error("invalid backref number", node.Offset, node.SourceLength);
                        break;
                }
            }
        }
    }

    private int Renumber(ref OnigNode root, string?[] names)
    {
        int[] map = new int[_groupCount + 1];
        int next = 1;
        var demoted = new HashSet<CaptureNode>();
        for (int g = 1; g <= _groupCount; g++)
        {
            var cn = _captures[g];
            if (cn.Name is null)
            {
                map[g] = -1;
                demoted.Add(cn);
            }
            else
            {
                map[g] = next;
                cn.Index = next;
                names[next] = cn.Name;
                next++;
            }
        }

        for (int i = 0; i < _references.Count; i++)
        {
            var r = _references[i];
            bool wasNamed = _unresolvedNames.ContainsKey(r);
            if (!wasNamed && !(r is CallNode { TargetGroup: 0 }))
            {
                throw new OnigSyntaxException(OnigDiagnosticCode.InvalidSyntax, r.Offset, r.SourceLength,
                    "numbered backref/call is not allowed. (use name)");
            }
            switch (r)
            {
                case BackReferenceNode br:
                    for (int k = 0; k < br.CaptureIndices.Length; k++)
                        br.CaptureIndices[k] = map[br.CaptureIndices[k]];
                    break;
                case CondRefNode cr:
                    for (int k = 0; k < cr.CaptureIndices.Length; k++)
                        cr.CaptureIndices[k] = map[cr.CaptureIndices[k]];
                    break;
                case CallNode call when call.TargetGroup > 0:
                    call.TargetGroup = map[call.TargetGroup];
                    break;
            }
        }

        if (demoted.Count > 0)
        {
            root = DemoteCapturesIterative(root, demoted);
        }
        return next;
    }

    private static OnigNode DemoteCapturesIterative(OnigNode root, HashSet<CaptureNode> demoted)
    {
        // Replace demoted CaptureNode with GroupNode (preserving tree shape for NativePossessive)
        var stack = new Stack<OnigNode>();
        if (root is CaptureNode rc && demoted.Contains(rc))
            root = new GroupNode(rc.Body, rc.Offset, rc.SourceLength);
        stack.Push(root);

        while (stack.Count > 0)
        {
            var cur = stack.Pop();
            switch (cur)
            {
                case GroupNode g:
                    g.Body = ReplaceIfDemoted(g.Body, demoted);
                    stack.Push(g.Body);
                    break;
                case SequenceNode s:
                    for (int i = 0; i < s.Items.Length; i++)
                    {
                        s.Items[i] = ReplaceIfDemoted(s.Items[i], demoted);
                        stack.Push(s.Items[i]);
                    }
                    break;
                case AlternativeNode a:
                    for (int i = 0; i < a.Branches.Length; i++)
                    {
                        a.Branches[i] = ReplaceIfDemoted(a.Branches[i], demoted);
                        stack.Push(a.Branches[i]);
                    }
                    break;
                case QuantifierNode q:
                    q.Body = ReplaceIfDemoted(q.Body, demoted);
                    stack.Push(q.Body);
                    break;
                case CaptureNode c:
                    c.Body = ReplaceIfDemoted(c.Body, demoted);
                    stack.Push(c.Body);
                    break;
                case AtomicNode at:
                    at.Body = ReplaceIfDemoted(at.Body, demoted);
                    stack.Push(at.Body);
                    break;
                case LookaroundNode la:
                    la.Body = ReplaceIfDemoted(la.Body, demoted);
                    stack.Push(la.Body);
                    break;
                case CondRefNode cr:
                    cr.YesBranch = ReplaceIfDemoted(cr.YesBranch, demoted);
                    stack.Push(cr.YesBranch);
                    if (cr.NoBranch is not null)
                    {
                        cr.NoBranch = ReplaceIfDemoted(cr.NoBranch, demoted);
                        stack.Push(cr.NoBranch);
                    }
                    break;
                case CondExprNode ce:
                    ce.Condition = ReplaceIfDemoted(ce.Condition, demoted);
                    stack.Push(ce.Condition);
                    ce.YesBranch = ReplaceIfDemoted(ce.YesBranch, demoted);
                    stack.Push(ce.YesBranch);
                    if (ce.NoBranch is not null)
                    {
                        ce.NoBranch = ReplaceIfDemoted(ce.NoBranch, demoted);
                        stack.Push(ce.NoBranch);
                    }
                    break;
            }
        }
        return root;

        static OnigNode ReplaceIfDemoted(OnigNode n, HashSet<CaptureNode> set)
            => n is CaptureNode cn && set.Contains(cn) ? new GroupNode(cn.Body, cn.Offset, cn.SourceLength) : n;
    }

    private static OnigNode StripGroupsIterative(OnigNode root, Dictionary<int, CaptureNode> captureNodes)
    {
        static OnigNode Unwrap(OnigNode n)
        {
            while (n is GroupNode g) n = g.Body;
            return n;
        }

        root = Unwrap(root);
        var stack = new Stack<OnigNode>();
        stack.Push(root);

        while (stack.Count > 0)
        {
            var cur = stack.Pop();
            switch (cur)
            {
                case SequenceNode s:
                    for (int i = 0; i < s.Items.Length; i++)
                    {
                        s.Items[i] = Unwrap(s.Items[i]);
                        stack.Push(s.Items[i]);
                    }
                    break;
                case AlternativeNode a:
                    for (int i = 0; i < a.Branches.Length; i++)
                    {
                        a.Branches[i] = Unwrap(a.Branches[i]);
                        stack.Push(a.Branches[i]);
                    }
                    break;
                case QuantifierNode q:
                    q.Body = Unwrap(q.Body);
                    stack.Push(q.Body);
                    break;
                case CaptureNode c:
                    captureNodes[c.Index] = c;
                    c.Body = Unwrap(c.Body);
                    stack.Push(c.Body);
                    break;
                case AtomicNode at:
                    at.Body = Unwrap(at.Body);
                    stack.Push(at.Body);
                    break;
                case LookaroundNode la:
                    la.Body = Unwrap(la.Body);
                    stack.Push(la.Body);
                    break;
                case CondRefNode cr:
                    cr.YesBranch = Unwrap(cr.YesBranch);
                    stack.Push(cr.YesBranch);
                    if (cr.NoBranch is not null)
                    {
                        cr.NoBranch = Unwrap(cr.NoBranch);
                        stack.Push(cr.NoBranch);
                    }
                    break;
                case CondExprNode ce:
                    ce.Condition = Unwrap(ce.Condition);
                    stack.Push(ce.Condition);
                    ce.YesBranch = Unwrap(ce.YesBranch);
                    stack.Push(ce.YesBranch);
                    if (ce.NoBranch is not null)
                    {
                        ce.NoBranch = Unwrap(ce.NoBranch);
                        stack.Push(ce.NoBranch);
                    }
                    break;
            }
        }
        return root;
    }

    // ---- Oniguruma's tune_next (NativePossessive for called groups) ----

    private sealed record HeadNode(string? Text, CodePointRange[]? Ranges = null, bool Word = false, bool Negated = false);

    private static void NativePossessiveIterative(OnigNode root, HashSet<int> called)
    {
        var stack = new Stack<OnigNode>();
        stack.Push(root);
        while (stack.Count > 0)
        {
            var cur = stack.Pop();
            if (cur is SequenceNode seq)
            {
                for (int i = 0; i + 1 < seq.Items.Length; i++)
                {
                    if (seq.Items[i] is CaptureNode cap && called.Contains(cap.Index))
                    {
                        OnigNode body = cap.Body;
                        while (body is CaptureNode or GroupNode)
                            body = body is CaptureNode c ? c.Body : ((GroupNode)body).Body;

                        if (body is QuantifierNode { QuantifierType: QuantifierType.Greedy, Max: int.MaxValue, Min: <= 1 } q
                            && StrictHead(q.Body) is { } x
                            && HeadLiteral(seq.Items, i + 1) is { } y
                            && IsExclusive(x, y))
                        {
                            q.QuantifierType = QuantifierType.Possessive;
                        }
                    }
                }
            }
            PushChildren(cur, stack);
        }
    }

    private static bool IsPlainCharAtom(OnigNode node) =>
        node is AtomNode a && (!a.IgnoreCase || (a.SingleCodePoint >= 0 && OnigUnicode.CaseClass(a.SingleCodePoint).Length == 1));

    private static HeadNode? StrictHead(OnigNode body)
    {
        while (body is GroupNode g) body = g.Body;
        if (body is CharClassNode cc)
            return new HeadNode(null, cc.Ranges, cc.WordType, cc.Negated);

        OnigNode[] siblings = body is SequenceNode s ? s.Items : [body];
        if (siblings.Length == 0) return null;
        for (int i = 0; i < siblings.Length; i++)
            if (!IsPlainCharAtom(siblings[i])) return null;
        return HeadLiteral(siblings, 0);
    }

    private static HeadNode? HeadLiteral(OnigNode[] siblings, int from)
    {
        if (from >= siblings.Length) return null;
        var node = siblings[from];
        if (node is AtomNode a)
        {
            if (!IsPlainCharAtom(a) && a.SingleCodePoint >= 0)
            {
                var eq = OnigUnicode.CaseClass(a.SingleCodePoint);
                var list = new List<CodePointRange>(eq.Length);
                for (int k = 0; k < eq.Length; k++) list.Add(new CodePointRange(eq[k], eq[k]));
                return new HeadNode(null, CodePointRangeOps.Normalize(list));
            }
            var sb = new StringBuilder();
            for (int i = from; i < siblings.Length && IsPlainCharAtom(siblings[i]) && ((AtomNode)siblings[i]).IgnoreCase == a.IgnoreCase; i++)
                sb.Append(((AtomNode)siblings[i]).Text);
            return new HeadNode(sb.ToString());
        }

        return node switch
        {
            CharClassNode cc => new HeadNode(null, cc.Ranges, cc.WordType, cc.Negated),
            SequenceNode s => HeadLiteral(s.Items, 0),
            QuantifierNode { Min: > 0 } q => HeadLiteral([q.Body], 0),
            CaptureNode c => HeadLiteral([c.Body], 0),
            GroupNode g => HeadLiteral([g.Body], 0),
            AtomicNode at => HeadLiteral([at.Body], 0),
            LookaroundNode { IsPositive: true, IsLookbehind: false } la => HeadLiteral([la.Body], 0),
            _ => null,
        };
    }

    private static bool IsExclusive(HeadNode x, HeadNode y)
    {
        if (x.Text is null && y.Text is not null) (x, y) = (y, x);
        if (x.Text is { } xs)
        {
            if (y.Text is { } ys)
            {
                int n = Math.Min(xs.Length, ys.Length);
                return !xs.AsSpan(0, n).SequenceEqual(ys.AsSpan(0, n));
            }
            int cp = xs.Length > 1 && char.IsSurrogatePair(xs[0], xs[1]) ? char.ConvertToUtf32(xs[0], xs[1]) : xs[0];
            return !CodePointRangeOps.Contains(y.Ranges!, cp);
        }
        if (x.Word && y.Word)
        {
            return x.Negated != y.Negated && CodePointRangeOps.SequenceEqual(x.Ranges!, CodePointRangeOps.Complement(y.Ranges!));
        }
        return (x.Ranges!.Length == 0 && !x.Negated && !x.Word) || (y.Ranges!.Length == 0 && !y.Negated && !y.Word);
    }

    // ---- Left-Recursion Check ----

    private static void CheckRecursion(OnigNode root, HashSet<int> calledGroups, Dictionary<int, CaptureNode> captureNodes)
    {
        foreach (int g in calledGroups)
        {
            OnigNode target = g == 0 ? root : captureNodes[g];
            if (ReachesAtStart(target, g, [g], root, captureNodes))
                throw new OnigSyntaxException(OnigDiagnosticCode.InvalidSyntax, target.Offset, target.SourceLength, "never ending recursion");
        }
    }

    private static bool ReachesAtStart(OnigNode node, int group, HashSet<int> visiting, OnigNode root, Dictionary<int, CaptureNode> captureNodes)
    {
        switch (node)
        {
            case CallNode call:
                if (call.TargetGroup == group) return true;
                OnigNode callee = call.TargetGroup == 0 ? root : captureNodes[call.TargetGroup];
                return visiting.Add(call.TargetGroup) && ReachesAtStart(callee, group, visiting, root, captureNodes);
            case SequenceNode seq:
                for (int i = 0; i < seq.Items.Length; i++)
                {
                    if (ReachesAtStart(seq.Items[i], group, visiting, root, captureNodes)) return true;
                    if (MinLengthWithCalls(seq.Items[i], [], captureNodes) > 0) return false;
                }
                return false;
            case QuantifierNode { Max: 0 }:
                return false;
            case QuantifierNode q:
                return ReachesAtStart(q.Body, group, visiting, root, captureNodes);
            case AlternativeNode alt:
                for (int i = 0; i < alt.Branches.Length; i++)
                    if (ReachesAtStart(alt.Branches[i], group, visiting, root, captureNodes)) return true;
                return false;
            case CaptureNode c:
                return ReachesAtStart(c.Body, group, visiting, root, captureNodes);
            case AtomicNode at:
                return ReachesAtStart(at.Body, group, visiting, root, captureNodes);
            case LookaroundNode la:
                return ReachesAtStart(la.Body, group, visiting, root, captureNodes);
            case CondRefNode cr:
                return ReachesAtStart(cr.YesBranch, group, visiting, root, captureNodes)
                    || (cr.NoBranch is not null && ReachesAtStart(cr.NoBranch, group, visiting, root, captureNodes));
            case CondExprNode ce:
                return ReachesAtStart(ce.Condition, group, visiting, root, captureNodes)
                    || ReachesAtStart(ce.YesBranch, group, visiting, root, captureNodes)
                    || (ce.NoBranch is not null && ReachesAtStart(ce.NoBranch, group, visiting, root, captureNodes));
            default:
                return false;
        }
    }

    private static int MinLengthWithCalls(OnigNode node, HashSet<int> visiting, Dictionary<int, CaptureNode> captureNodes)
    {
        switch (node)
        {
            case AtomNode a: return a.Text.Length;
            case CharClassNode cc: return cc.MinLength;
            case EmptyNode or AssertionNode or KeepNode or LookaroundNode: return 0;
            case CallNode call:
                return call.TargetGroup != 0 && visiting.Add(call.TargetGroup) && captureNodes.TryGetValue(call.TargetGroup, out var cn)
                    ? MinLengthWithCalls(cn, visiting, captureNodes) : 0;
            case SequenceNode seq:
                int sum = 0;
                for (int i = 0; i < seq.Items.Length; i++)
                    sum = Math.Min(int.MaxValue / 2, sum + MinLengthWithCalls(seq.Items[i], visiting, captureNodes));
                return sum;
            case AlternativeNode alt:
                int min = int.MaxValue;
                for (int i = 0; i < alt.Branches.Length; i++)
                    min = Math.Min(min, MinLengthWithCalls(alt.Branches[i], [.. visiting], captureNodes));
                return min == int.MaxValue ? 0 : min;
            case QuantifierNode q:
                return q.Min == 0 ? 0 : (int)Math.Min(int.MaxValue / 2, (long)q.Min * MinLengthWithCalls(q.Body, visiting, captureNodes));
            case CaptureNode c: return MinLengthWithCalls(c.Body, visiting, captureNodes);
            case AtomicNode at: return MinLengthWithCalls(at.Body, visiting, captureNodes);
            case CondRefNode cr:
                return Math.Min(MinLengthWithCalls(cr.YesBranch, visiting, captureNodes),
                    cr.NoBranch is not null ? MinLengthWithCalls(cr.NoBranch, visiting, captureNodes) : 0);
            default:
                return 0;
        }
    }

    // ---- Character classes, escapes, properties ----

    private CodePointRange[] TypeSet(char c, OnigInlineOptions options, bool standalone = false)
    {
        char lower = char.ToLowerInvariant(c);
        CodePointRange[] set = lower switch
        {
            'w' => ApplyAscii(standalone ? OnigUnicode.StandaloneWordRanges : OnigUnicode.GetPropertyRanges(OnigUnicode.Word), options, OnigInlineOptions.AsciiWord),
            's' => ApplyAscii(OnigUnicode.GetPropertyRanges(OnigUnicode.Space), options, OnigInlineOptions.AsciiSpace),
            'd' => ApplyAscii(OnigUnicode.GetPropertyRanges(OnigUnicode.Digit), options, OnigInlineOptions.AsciiDigit),
            _ => OnigUnicode.GetPropertyRanges(OnigUnicode.XDigit),
        };
        return char.IsUpper(c) ? CodePointRangeOps.Complement(set) : set;
    }

    private static CodePointRange[] ApplyAscii(CodePointRange[] set, OnigInlineOptions options, OnigInlineOptions flag) =>
        (options & flag) != 0 ? CodePointRangeOps.Intersect(set, OnigUnicode.GetPropertyRanges(OnigUnicode.Ascii)) : set;

    private CodePointRange[] ParseProperty(bool negative, int start, OnigInlineOptions options, bool standalone = false)
    {
        if (Peek() != '{') throw Error("invalid character property name", start, _pos - start);
        _pos++;
        if (Peek() == '^') { negative = !negative; _pos++; }
        int nameStart = _pos;
        int end = _pattern.IndexOf('}', _pos);
        if (end < 0) throw Error("invalid character property name", start, _pattern.Length - start);

        var name = _pattern.AsSpan(nameStart, end - nameStart);
        _pos = end + 1;
        if (!OnigUnicode.TryGetProperty(name, out int prop))
            throw Error("invalid character property name", start, _pos - start);

        var set = standalone && prop == OnigUnicode.Word ? OnigUnicode.StandaloneWordRanges : OnigUnicode.GetPropertyRanges(prop);
        if (prop <= OnigUnicode.Ascii)
            set = PosixAscii(set, prop, options);
        return negative ? CodePointRangeOps.Complement(set) : set;
    }

    private static CodePointRange[] PosixAscii(CodePointRange[] set, int prop, OnigInlineOptions options)
    {
        var flag = prop switch
        {
            OnigUnicode.Word => OnigInlineOptions.AsciiWord,
            OnigUnicode.Digit => OnigInlineOptions.AsciiDigit,
            OnigUnicode.Space => OnigInlineOptions.AsciiSpace,
            _ => OnigInlineOptions.AsciiPosix,
        };
        return prop != OnigUnicode.Ascii && prop != OnigUnicode.Newline ? ApplyAscii(set, options, flag) : set;
    }

    private int ReadOctal(int maxDigits)
    {
        int value = 0, digits = 0;
        while (digits < maxDigits && !AtEnd && Peek() is >= '0' and <= '7')
        {
            value = (value << 3) | (Peek() - '0');
            _pos++;
            digits++;
        }
        return value;
    }

    private int ReadEscapedChar(int start, bool inClass)
    {
        _pos++;
        char c = _pattern[_pos++];
        switch (c)
        {
            case 't': return '\t';
            case 'n': return '\n';
            case 'r': return '\r';
            case 'f': return '\f';
            case 'v': return '\v';
            case 'a': return '\a';
            case 'e': return 0x1B;
            case 'b' when inClass: return '\b';
            case '0': return AssembleBytes(ReadOctal(2), start, inClass);
            case >= '1' and <= '7' when inClass:
                _pos--;
                return AssembleBytes(ReadOctal(3), start, inClass);
            case 'x':
                if (Peek() == '{')
                {
                    int end = _pattern.IndexOf('}', _pos);
                    if (end < 0) throw Error("invalid code point value", start, _pattern.Length - start);
                    var values = _pattern.Substring(_pos + 1, end - _pos - 1).Split([' '], StringSplitOptions.RemoveEmptyEntries);
                    if (values.Length == 0) throw Error("invalid code point value", start, end + 1 - start);
                    var codes = new int[values.Length];
                    for (int i = 0; i < values.Length; i++)
                    {
                        if (values[i].Length > 8 || !Polyfill.TryParseInt(values[i].AsSpan(), NumberStyles.AllowHexSpecifier, out codes[i])
                            || (uint)codes[i] > CodePointRangeOps.MaxUnicode)
                            throw Error("invalid code point value", start, end + 1 - start);
                        if (!inClass && codes[i] is >= 0xD800 and <= 0xDFFF)
                            throw Error("invalid code point value", start, end + 1 - start);
                    }
                    _pos = end + 1;
                    for (int i = 1; i < codes.Length; i++) _pending.Enqueue(codes[i]);
                    return codes[0];
                }
                else
                {
                    int value = 0, digits = 0;
                    while (digits < 2 && !AtEnd && Polyfill.IsAsciiHexDigit(Peek()))
                    {
                        value = (value << 4) | HexValue(Peek());
                        _pos++;
                        digits++;
                    }
                    if (digits == 0) throw Error("invalid code point value", start, _pos - start);
                    return AssembleBytes(value, start, inClass);
                }
            case 'u':
                {
                    if (!HasAhead(4)) throw Error("too short digits", start, _pos - start);
                    int value = 0;
                    for (int i = 0; i < 4; i++)
                    {
                        if (!Polyfill.IsAsciiHexDigit(Peek())) throw Error("too short digits", start, _pos - start);
                        value = (value << 4) | HexValue(Peek());
                        _pos++;
                    }
                    if (!inClass && value is >= 0xD800 and <= 0xDFFF)
                        throw Error("invalid code point value", start, _pos - start);
                    return value;
                }
            case 'o' when Peek() == '{':
                {
                    int end = _pattern.IndexOf('}', _pos);
                    if (end < 0) throw Error("invalid code point value", start, _pattern.Length - start);
                    long value = 0;
                    for (int i = _pos + 1; i < end; i++)
                    {
                        if (_pattern[i] is < '0' or > '7') throw Error("invalid code point value", start, end + 1 - start);
                        value = (value << 3) | (uint)(_pattern[i] - '0');
                        if (value > CodePointRangeOps.MaxUnicode) throw Error("invalid code point value", start, end + 1 - start);
                    }
                    _pos = end + 1;
                    return (int)value;
                }
            case 'c': return Control(start);
            case 'C' when Peek() == '-': _pos++; return Control(start);
            case 'M' when Peek() == '-':
                {
                    _pos++;
                    int inner = Peek() == '\\' ? ReadEscapedChar(start, inClass) : ReadCodePoint();
                    return (inner & 0xFF) | 0x80;
                }
            default:
                if (char.IsHighSurrogate(c) && !AtEnd && char.IsLowSurrogate(Peek()))
                    return char.ConvertToUtf32(c, _pattern[_pos++]);
                return c;
        }
    }

    private int AssembleBytes(int first, int start, bool inClass)
    {
        int low = NextByte(start, inClass);
        int unit = first | (low << 8);
        if (unit is < 0xD800 or > 0xDBFF) return unit;
        int second = NextByte(start, inClass) | (NextByte(start, inClass) << 8);
        return 0x10000 + ((unit & 0x3FF) << 10) + (second & 0x3FF);
    }

    private int NextByte(int start, bool inClass)
    {
        if (Peek() == '\\')
        {
            if (Peek(1) == 'x' && Peek(2) != '{' && Polyfill.IsAsciiHexDigit(Peek(2)))
            {
                _pos += 2;
                int value = 0;
                for (int d = 0; d < 2 && !AtEnd && Polyfill.IsAsciiHexDigit(Peek()); d++)
                {
                    value = (value << 4) | HexValue(Peek());
                    _pos++;
                }
                return value;
            }
            if (Peek(1) == '0' || (inClass && Peek(1) is >= '1' and <= '7'))
            {
                _pos++;
                return ReadOctal(3) & 0xFF;
            }
        }
        throw Error("too short multibyte code string", start, Math.Max(1, _pos - start));
    }

    private int Control(int start)
    {
        if (AtEnd) throw Error("end pattern at control", start, _pos - start);
        int inner = Peek() == '\\' ? ReadEscapedChar(start, inClass: false) : ReadCodePoint();
        return inner == '?' ? 0x7F : inner & 0x9F;
    }

    private static int HexValue(char c) => c <= '9' ? c - '0' : (c | 0x20) - 'a' + 10;

    private OnigNode WithMultiFolds(CharClassNode node, int start)
    {
        List<OnigNode>? branches = null;
        var mf = OnigUnicode.MultiFolds;
        for (int i = 0; i < mf.Length; i++)
        {
            var (fold, members) = mf[i];
            bool any = false;
            for (int m = 0; m < members.Length; m++)
            {
                if (CodePointRangeOps.Contains(node.Ranges, members[m])) { any = true; break; }
            }
            if (!any) continue;

            branches ??= [node];
            var spelled = new OnigNode[fold.Length];
            for (int k = 0; k < fold.Length; k++)
                spelled[k] = new AtomNode(OnigUnicode.ToUtf16(fold[k]), ignoreCase: true, start, _pos - start);
            branches.Add(new SequenceNode(spelled, start, _pos - start));
        }
        return branches is null ? node : new AlternativeNode(branches.ToArray(), start, _pos - start);
    }

    private CodePointRange[] ParseClass(OnigInlineOptions options, out bool negated)
    {
        negated = _pattern.Length > _pos + 1 && _pattern[_pos + 1] == '^';
        return ParseClassCore(options, nested: false);
    }

    private CodePointRange[] ParseClassCore(OnigInlineOptions options, bool nested)
    {
        int start = _pos++;
        if (++_depth > _maxNestingDepth || !Polyfill.TryEnsureSufficientExecutionStack())
            throw new OnigSyntaxException(OnigDiagnosticCode.NestingLimitExceeded, start, 1, "nesting too deep");

        try
        {
            bool negate = false;
            if (Peek() == '^') { negate = true; _pos++; }

            CodePointRange[]? intersection = null;
            var builder = new List<CodePointRange>(8);
            bool first = true;
            bool afterClass = false;

            while (true)
            {
                if (AtEnd) throw Error("premature end of char-class", start, _pos - start);
                char c = Peek();
                if (c == ']' && !first) { _pos++; break; }

                if (c == '&' && Peek(1) == '&')
                {
                    _pos += 2;
                    var left = CodePointRangeOps.Normalize(builder);
                    intersection = intersection is null ? left : CodePointRangeOps.Intersect(intersection, left);
                    builder = new List<CodePointRange>(8);
                    first = false;
                    continue;
                }

                first = false;
                if (c == '-' && afterClass && Peek(1) != ']' && !(Peek(1) == '&' && Peek(2) == '&'))
                    throw Error("unmatched range specifier in char-class", _pos, 1);

                afterClass = false;
                if (c == '[')
                {
                    if (Peek(1) == ':' && TryPosixBracket(builder, options))
                    {
                        afterClass = true;
                        continue;
                    }
                    builder.AddRange(ParseClassCore(options, nested: true));
                    afterClass = true;
                    continue;
                }

                int itemStart = _pos;
                if (!TryClassAtom(options, builder, out int low))
                {
                    afterClass = true;
                    continue;
                }

                if (Peek() == '-' && Peek(1) != ']' && !(Peek(1) == '&' && Peek(2) == '&') && HasAhead(2))
                {
                    int saved = _pos;
                    _pos++;
                    if (Peek() == '[')
                    {
                        _pos = saved;
                        builder.Add(new CodePointRange(low, low));
                        continue;
                    }
                    var highBuilder = new List<CodePointRange>(2);
                    if (TryClassAtom(options, highBuilder, out int high))
                    {
                        if (high < low) throw Error("empty range in char class", itemStart, _pos - itemStart);
                        builder.Add(new CodePointRange(low, high));
                        continue;
                    }
                    throw Error("char-class value at end of range", itemStart, _pos - itemStart);
                }

                builder.Add(new CodePointRange(low, low));
            }

            var set = CodePointRangeOps.Normalize(builder);
            if (intersection is not null)
                set = CodePointRangeOps.Intersect(intersection, set);

            if (nested)
                return negate ? CodePointRangeOps.Complement(set) : set;

            if ((options & OnigInlineOptions.IgnoreCase) != 0)
                set = OnigUnicode.CaseClose(set);

            return negate ? CodePointRangeOps.Complement(set) : set;
        }
        finally
        {
            _depth--;
        }
    }

    private bool TryClassAtom(OnigInlineOptions options, List<CodePointRange> builder, out int cp)
    {
        bool read = TryClassAtomCore(options, builder, out cp);
        while (read && _pending.Count > 0)
        {
            builder.Add(new CodePointRange(cp, cp));
            cp = _pending.Dequeue();
        }
        return read;
    }

    private bool TryClassAtomCore(OnigInlineOptions options, List<CodePointRange> builder, out int cp)
    {
        cp = -1;
        int start = _pos;
        if (Peek() != '\\') { cp = ReadCodePoint(); return true; }
        if (!HasAhead(2)) throw Error("end pattern at escape", start, 1);

        char c = Peek(1);
        switch (c)
        {
            case 'w' or 'W' or 's' or 'S' or 'd' or 'D' or 'h' or 'H':
                _pos += 2;
                builder.AddRange(TypeSet(c, options));
                return false;
            case 'p' or 'P' when Peek(2) == '{':
                _pos += 2;
                builder.AddRange(ParseProperty(c == 'P', start, options));
                return false;
            case 'R' or 'X' or 'N' or 'O' or 'k' or 'g' or 'K' or 'G' or 'A' or 'z' or 'Z' or 'y' or 'Y':
                _pos += 2;
                cp = c;
                return true;
            default:
                cp = ReadEscapedChar(start, inClass: true);
                return true;
        }
    }

    private bool TryPosixBracket(List<CodePointRange> builder, OnigInlineOptions options)
    {
        int p = _pos + 2;
        bool negate = false;
        if (p < _pattern.Length && _pattern[p] == '^') { negate = true; p++; }
        int nameStart = p;
        while (p < _pattern.Length && Polyfill.IsAsciiLetter(_pattern[p])) p++;
        if (p + 1 >= _pattern.Length || _pattern[p] != ':' || _pattern[p + 1] != ']' || p == nameStart)
            return false;

        var span = _pattern.AsSpan(nameStart, p - nameStart);
        int prop;
        if (span.SequenceEqual("alnum".AsSpan())) prop = OnigUnicode.Alnum;
        else if (span.SequenceEqual("alpha".AsSpan())) prop = OnigUnicode.Alpha;
        else if (span.SequenceEqual("ascii".AsSpan())) prop = OnigUnicode.Ascii;
        else if (span.SequenceEqual("blank".AsSpan())) prop = OnigUnicode.Blank;
        else if (span.SequenceEqual("cntrl".AsSpan())) prop = OnigUnicode.Cntrl;
        else if (span.SequenceEqual("digit".AsSpan())) prop = OnigUnicode.Digit;
        else if (span.SequenceEqual("graph".AsSpan())) prop = OnigUnicode.Graph;
        else if (span.SequenceEqual("lower".AsSpan())) prop = OnigUnicode.Lower;
        else if (span.SequenceEqual("print".AsSpan())) prop = OnigUnicode.Print;
        else if (span.SequenceEqual("punct".AsSpan())) prop = OnigUnicode.Punct;
        else if (span.SequenceEqual("space".AsSpan())) prop = OnigUnicode.Space;
        else if (span.SequenceEqual("upper".AsSpan())) prop = OnigUnicode.Upper;
        else if (span.SequenceEqual("xdigit".AsSpan())) prop = OnigUnicode.XDigit;
        else if (span.SequenceEqual("word".AsSpan())) prop = OnigUnicode.Word;
        else throw Error("invalid POSIX bracket type", _pos, p + 2 - _pos);

        var set = PosixAscii(OnigUnicode.GetPropertyRanges(prop), prop, options);
        builder.AddRange(negate ? CodePointRangeOps.Complement(set) : set);
        _pos = p + 2;
        return true;
    }
}
