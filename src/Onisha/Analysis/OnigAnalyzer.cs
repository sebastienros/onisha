using System.Text;
using Onisha.Ast;
using Onisha.Unicode;

namespace Onisha.Analysis;

public enum OnigStartAnchor : byte
{
    None = 0,
    BufferStart, // \A
    SearchStart, // \G
    LineStart,   // ^
}

public sealed class AnalyzedOnigPattern
{
    public required ParsedOnigPattern Parsed { get; init; }
    public required OnigNode OptimizedRoot { get; init; }
    public required int MinLength { get; init; }
    public required int MaxLength { get; init; }
    public required OnigStartAnchor StartAnchor { get; init; }
    public required StartBits StartBits { get; init; }
    public required string? LeadingLiteralPrefix { get; init; }
    public required string? RequiredLiteral { get; init; }
    public required StartBits? RequiredUnits { get; init; }
    public required ulong PrecededLo { get; init; }
    public required ulong PrecededHi { get; init; }
    public required bool HasPrecededBy { get; init; }
    public required bool PrecededAtStart { get; init; }
    public required bool HasCaptures { get; init; }
    public required bool HasBackreferences { get; init; }
    public required bool HasLookaround { get; init; }
    public required bool HasLookbehind { get; init; }
    public required bool HasCalls { get; init; }
    public required bool HasConditionals { get; init; }
    public required bool HasAbsent { get; init; }
    public required bool HasKeep { get; init; }
    public required bool HasSearchStart { get; init; }
    public required bool HasAtomic { get; init; }
    public required bool HasExplicitPossessive { get; init; }
    public required bool HasGraphemeBoundary { get; init; }
    public required bool HasAstral { get; init; }
    public required bool IsLinearEligible { get; init; }
    public required bool HasAmbiguousNestedQuantifier { get; init; }
    public required Prefilter Prefilter { get; init; }
}

/// <summary>
/// Optimizes and statically analyzes a parsed Oniguruma AST (copying Regine's optimization passes
/// while preserving 100% Oniguruma 6.9.10 semantics including subexpression calls, \K, \G, and UTF-16LE).
/// </summary>
public static class OnigAnalyzer
{
    private const int ShallowTreeDepth = 400;

    public static AnalyzedOnigPattern Analyze(ParsedOnigPattern parsed)
    {
        if (parsed.TreeDepth <= ShallowTreeDepth)
            return AnalyzeCore(parsed);

        long stack = (1L << 20) + (long)parsed.TreeDepth * 16384;
        if (stack > (64L << 20)) stack = 64L << 20;

        AnalyzedOnigPattern? result = null;
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { result = AnalyzeCore(parsed); }
            catch (Exception ex) { error = ex; }
        }, (int)stack);
        thread.Start();
        thread.Join();
        if (error is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
        return result!;
    }

    private static AnalyzedOnigPattern AnalyzeCore(ParsedOnigPattern parsed)
    {
        var calledGroups = parsed.CalledGroups;
        OnigNode root = OptimizeNode(parsed.Root, calledGroups);

        // Re-bind Callee references after optimization (in case CaptureNode bodies were replaced)
        var capMap = new Dictionary<int, CaptureNode>();
        CollectCaptures(root, capMap);
        if (calledGroups.Count > 0)
            RebindCalls(root, root, capMap);

        var flags = new MetaFlags();
        ComputeMetadata(root, ref flags);

        // Apply Regine-style auto-atomicity (possessive promotion); conservatively use StartBits.Any
        // when entering any called group body so callers' follow sets remain 100% sound!
        ApplyAutoAtomicity(root, StartBits.Any, atEndOfMatch: !calledGroups.Contains(0), calledGroups);

        // Clear any stale bit caches before final computation
        ClearBitCaches(root);
        var startBits = ComputeFollowBits(root);
        var startAnchor = ComputeStartAnchor(root);

        var prefixSb = new StringBuilder();
        ExtractPlainPrefix(root, prefixSb);
        string? leadingPrefix = prefixSb.Length >= 2 ? prefixSb.ToString() : null;

        string? requiredLit = null;
        ExtractRequiredLiteral(root, ref requiredLit);
        StartBits? requiredUnits = null;
        if (requiredLit is null)
        {
            var ru = ExtractRequiredUnits(root);
            if (ru is { } u && StartBitsCost(u) <= 24)
                requiredUnits = u;
        }

        ExtractPrecededBy(root, out ulong precLo, out ulong precHi, out bool hasPrec, out bool precAtStart);

        // Linear engine eligibility: BMP-safe, no backrefs/lookarounds/calls/conditionals/absent/\K/\G/atomic/possessive/grapheme
        bool isLinearEligible = !flags.HasBackrefs && !flags.HasLookaround && !flags.HasCalls
            && !flags.HasConditionals && !flags.HasAbsent && !flags.HasKeep
            && !flags.HasSearchStart && !flags.HasAtomic && !flags.HasExplicitPossessive
            && !flags.HasGraphemeBoundary && !flags.HasAstral && !flags.HasSurrogateAtom
            && !flags.HasNullableCaptureLoop;

        bool hasAmbiguous = isLinearEligible && DetectAmbiguousNestedQuantifier(root, insideUnboundedLoop: false);

        var prefilter = PrefilterAnalyzer.Extract(
            root, startAnchor, startBits, leadingPrefix, requiredLit, requiredUnits,
            precLo, precHi, hasPrec, precAtStart, flags.HasBackrefs, flags.HasLookbehind, flags.HasCalls, flags.HasKeep);

        return new AnalyzedOnigPattern
        {
            Parsed = parsed,
            OptimizedRoot = root,
            MinLength = root.MinLength,
            MaxLength = root.MaxLength,
            StartAnchor = startAnchor,
            StartBits = startBits,
            LeadingLiteralPrefix = leadingPrefix,
            RequiredLiteral = requiredLit,
            RequiredUnits = requiredUnits,
            PrecededLo = precLo,
            PrecededHi = precHi,
            HasPrecededBy = hasPrec,
            PrecededAtStart = precAtStart,
            HasCaptures = parsed.CaptureCount > 0,
            HasBackreferences = flags.HasBackrefs,
            HasLookaround = flags.HasLookaround,
            HasLookbehind = flags.HasLookbehind,
            HasCalls = flags.HasCalls,
            HasConditionals = flags.HasConditionals,
            HasAbsent = flags.HasAbsent,
            HasKeep = flags.HasKeep,
            HasSearchStart = flags.HasSearchStart,
            HasAtomic = flags.HasAtomic,
            HasExplicitPossessive = flags.HasExplicitPossessive,
            HasGraphemeBoundary = flags.HasGraphemeBoundary,
            HasAstral = flags.HasAstral,
            IsLinearEligible = isLinearEligible,
            HasAmbiguousNestedQuantifier = hasAmbiguous,
            Prefilter = prefilter,
        };
    }

    private struct MetaFlags
    {
        public bool HasBackrefs;
        public bool HasLookaround;
        public bool HasLookbehind;
        public bool HasCalls;
        public bool HasConditionals;
        public bool HasAbsent;
        public bool HasKeep;
        public bool HasSearchStart;
        public bool HasAtomic;
        public bool HasExplicitPossessive;
        public bool HasGraphemeBoundary;
        public bool HasAstral;
        public bool HasSurrogateAtom;
        public bool HasNullableCaptureLoop;
    }

    private static void CollectCaptures(OnigNode node, Dictionary<int, CaptureNode> map)
    {
        if (node is CaptureNode c) map[c.Index] = c;
        switch (node)
        {
            case SequenceNode s:
                for (int i = 0; i < s.Items.Length; i++) CollectCaptures(s.Items[i], map);
                break;
            case AlternativeNode a:
                for (int i = 0; i < a.Branches.Length; i++) CollectCaptures(a.Branches[i], map);
                break;
            case QuantifierNode q: CollectCaptures(q.Body, map); break;
            case CaptureNode cap: CollectCaptures(cap.Body, map); break;
            case AtomicNode at: CollectCaptures(at.Body, map); break;
            case LookaroundNode la: CollectCaptures(la.Body, map); break;
            case CondRefNode cr:
                CollectCaptures(cr.YesBranch, map);
                if (cr.NoBranch is not null) CollectCaptures(cr.NoBranch, map);
                break;
            case CondExprNode ce:
                CollectCaptures(ce.Condition, map);
                CollectCaptures(ce.YesBranch, map);
                if (ce.NoBranch is not null) CollectCaptures(ce.NoBranch, map);
                break;
        }
    }

    private static void RebindCalls(OnigNode node, OnigNode root, Dictionary<int, CaptureNode> map)
    {
        if (node is CallNode call)
            call.Callee = call.TargetGroup == 0 ? root : (map.TryGetValue(call.TargetGroup, out var cn) ? cn : null);
        switch (node)
        {
            case SequenceNode s:
                for (int i = 0; i < s.Items.Length; i++) RebindCalls(s.Items[i], root, map);
                break;
            case AlternativeNode a:
                for (int i = 0; i < a.Branches.Length; i++) RebindCalls(a.Branches[i], root, map);
                break;
            case QuantifierNode q: RebindCalls(q.Body, root, map); break;
            case CaptureNode c: RebindCalls(c.Body, root, map); break;
            case AtomicNode at: RebindCalls(at.Body, root, map); break;
            case LookaroundNode la: RebindCalls(la.Body, root, map); break;
            case CondRefNode cr:
                RebindCalls(cr.YesBranch, root, map);
                if (cr.NoBranch is not null) RebindCalls(cr.NoBranch, root, map);
                break;
            case CondExprNode ce:
                RebindCalls(ce.Condition, root, map);
                RebindCalls(ce.YesBranch, root, map);
                if (ce.NoBranch is not null) RebindCalls(ce.NoBranch, root, map);
                break;
        }
    }

    private static bool ContainsCalledGroup(OnigNode node, HashSet<int> called)
    {
        if (called.Count == 0) return false;
        if (node is CaptureNode c && called.Contains(c.Index)) return true;
        return node switch
        {
            SequenceNode s => s.Items.Any(i => ContainsCalledGroup(i, called)),
            AlternativeNode a => a.Branches.Any(b => ContainsCalledGroup(b, called)),
            QuantifierNode q => ContainsCalledGroup(q.Body, called),
            CaptureNode cap => ContainsCalledGroup(cap.Body, called),
            AtomicNode at => ContainsCalledGroup(at.Body, called),
            LookaroundNode la => ContainsCalledGroup(la.Body, called),
            CondRefNode cr => ContainsCalledGroup(cr.YesBranch, called) || (cr.NoBranch is not null && ContainsCalledGroup(cr.NoBranch, called)),
            CondExprNode ce => ContainsCalledGroup(ce.Condition, called) || ContainsCalledGroup(ce.YesBranch, called) || (ce.NoBranch is not null && ContainsCalledGroup(ce.NoBranch, called)),
            _ => false,
        };
    }

    // ---- Pass 1: Tree Simplification, Coalescing & Prefix Factoring ----

    private static OnigNode OptimizeNode(OnigNode node, HashSet<int> called)
    {
        switch (node)
        {
            case EmptyNode or AssertionNode or BackReferenceNode or CallNode or AbsentNode or KeepNode:
                return node;

            case AtomNode a:
                // Normalize ignoreCase=false if NO char in the atom has case variants (enables coalescing & exact SIMD!)
                if (a.IgnoreCase && !HasAnyCaseVariant(a.Text))
                    return new AtomNode(a.Text, ignoreCase: false, a.Offset, a.SourceLength);
                return a;

            case CharClassNode cc:
                // Single BMP non-surrogate non-negated char class -> 1-char AtomNode
                if (!cc.Negated && !cc.HasAstral && !cc.MatchesSurrogates && cc.Ranges.Length == 1 && cc.Ranges[0].Start == cc.Ranges[0].End)
                    return new AtomNode(((char)cc.Ranges[0].Start).ToString(), ignoreCase: false, cc.Offset, cc.SourceLength);
                return cc;

            case CaptureNode c:
                c.Body = OptimizeNode(c.Body, called);
                return c;

            case AtomicNode at:
                at.Body = OptimizeNode(at.Body, called);
                return at;

            case LookaroundNode la:
                la.Body = OptimizeNode(la.Body, called);
                return la;

            case CondRefNode cr:
                cr.YesBranch = OptimizeNode(cr.YesBranch, called);
                if (cr.NoBranch is not null) cr.NoBranch = OptimizeNode(cr.NoBranch, called);
                return cr;

            case CondExprNode ce:
                ce.Condition = OptimizeNode(ce.Condition, called);
                ce.YesBranch = OptimizeNode(ce.YesBranch, called);
                if (ce.NoBranch is not null) ce.NoBranch = OptimizeNode(ce.NoBranch, called);
                return ce;

            case QuantifierNode q:
                q.Body = OptimizeNode(q.Body, called);
                if (q.Min == 1 && q.Max == 1) return q.Body;
                if (q.Max == 0 && !ContainsCalledGroup(q.Body, called)) return EmptyNode.Instance;
                if (q.Body is EmptyNode) return EmptyNode.Instance;
                return q;

            case SequenceNode s:
                return OptimizeSequence(s, called);

            case AlternativeNode alt:
                return OptimizeAlternative(alt, called);

            default:
                return node;
        }
    }

    private static bool HasAnyCaseVariant(string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            int cp = text[i];
            if (char.IsHighSurrogate((char)cp) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                cp = char.ConvertToUtf32((char)cp, text[++i]);
            if (OnigUnicode.CaseClass(cp).Length > 1) return true;
        }
        return false;
    }

    private static OnigNode OptimizeSequence(SequenceNode seq, HashSet<int> called)
    {
        var flat = new List<OnigNode>(seq.Items.Length);
        for (int i = 0; i < seq.Items.Length; i++)
        {
            var opt = OptimizeNode(seq.Items[i], called);
            AppendFlattened(flat, opt);
        }

        if (flat.Count == 0) return EmptyNode.Instance;
        if (flat.Count == 1) return flat[0];

        // Coalesce adjacent compatible AtomNodes (same IgnoreCase, no surrogates splitting)
        var merged = new List<OnigNode>(flat.Count);
        for (int i = 0; i < flat.Count; i++)
        {
            var cur = flat[i];
            if (cur is AtomNode a2 && merged.Count > 0 && merged[merged.Count - 1] is AtomNode a1
                && a1.IgnoreCase == a2.IgnoreCase && !a1.HasSurrogate && !a2.HasSurrogate)
            {
                // Merge consecutive atoms using a StringBuilder when there are 3+ in a row!
                if (i + 1 < flat.Count && flat[i + 1] is AtomNode a3 && a3.IgnoreCase == a1.IgnoreCase && !a3.HasSurrogate)
                {
                    var sb = new StringBuilder(a1.Text.Length + a2.Text.Length + 16);
                    sb.Append(a1.Text);
                    sb.Append(a2.Text);
                    while (i + 1 < flat.Count && flat[i + 1] is AtomNode an && an.IgnoreCase == a1.IgnoreCase && !an.HasSurrogate)
                    {
                        sb.Append(an.Text);
                        i++;
                    }
                    merged[merged.Count - 1] = new AtomNode(sb.ToString(), a1.IgnoreCase, a1.Offset, a1.SourceLength);
                }
                else
                {
                    merged[merged.Count - 1] = new AtomNode(a1.Text + a2.Text, a1.IgnoreCase, a1.Offset, a1.SourceLength);
                }
            }
            else
            {
                merged.Add(cur);
            }
        }

        if (merged.Count == 1) return merged[0];
        return new SequenceNode(merged.ToArray(), seq.Offset, seq.SourceLength);
    }

    private static void AppendFlattened(List<OnigNode> list, OnigNode node)
    {
        if (node is EmptyNode) return;
        if (node is SequenceNode s)
        {
            for (int i = 0; i < s.Items.Length; i++) AppendFlattened(list, s.Items[i]);
        }
        else
        {
            list.Add(node);
        }
    }

    private static OnigNode OptimizeAlternative(AlternativeNode alt, HashSet<int> called)
    {
        var branches = new List<OnigNode>(alt.Branches.Length);
        bool seenEmpty = false;
        for (int i = 0; i < alt.Branches.Length; i++)
        {
            var opt = OptimizeNode(alt.Branches[i], called);
            if (opt is AlternativeNode nested)
            {
                for (int j = 0; j < nested.Branches.Length; j++)
                {
                    var b = nested.Branches[j];
                    if (b is EmptyNode)
                    {
                        if (seenEmpty) continue;
                        seenEmpty = true;
                    }
                    branches.Add(b);
                }
            }
            else
            {
                if (opt is EmptyNode)
                {
                    if (seenEmpty) continue;
                    seenEmpty = true;
                }
                branches.Add(opt);
            }
        }

        if (branches.Count == 0) return EmptyNode.Instance;
        if (branches.Count == 1) return branches[0];

        // Collapse contiguous single-BMP-non-surrogate char/class branches into a single CharClassNode
        var collapsed = new List<OnigNode>(branches.Count);
        int idx = 0;
        while (idx < branches.Count)
        {
            if (TryGetSingleBmpNonNegatedRanges(branches[idx], out _))
            {
                int runEnd = idx + 1;
                while (runEnd < branches.Count && TryGetSingleBmpNonNegatedRanges(branches[runEnd], out _))
                    runEnd++;

                if (runEnd - idx >= 2)
                {
                    var combined = new List<CodePointRange>(runEnd - idx);
                    for (int k = idx; k < runEnd; k++)
                    {
                        TryGetSingleBmpNonNegatedRanges(branches[k], out var rs);
                        combined.AddRange(rs);
                    }
                    collapsed.Add(new CharClassNode(CodePointRangeOps.Normalize(combined), negated: false, offset: alt.Offset, sourceLength: alt.SourceLength));
                    idx = runEnd;
                    continue;
                }
            }
            collapsed.Add(branches[idx]);
            idx++;
        }

        if (collapsed.Count == 1) return collapsed[0];

        // Factor common literal prefix across ALL branches (preserving multi-literal Teddy for >= 3-char literals!)
        if (TryFactorCommonPrefix(collapsed, called, alt.Offset, alt.SourceLength, out OnigNode? factored))
            return factored!;

        return new AlternativeNode(collapsed.ToArray(), alt.Offset, alt.SourceLength);
    }

    private static bool TryGetSingleBmpNonNegatedRanges(OnigNode node, out CodePointRange[] ranges)
    {
        if (node is CharClassNode cc && !cc.Negated && !cc.HasAstral && !cc.MatchesSurrogates && !cc.IsAnyChar)
        {
            ranges = cc.Ranges;
            return true;
        }
        if (node is AtomNode a && a.Text.Length == 1 && !a.HasSurrogate)
        {
            int cp = a.Text[0];
            if (!a.IgnoreCase)
            {
                ranges = [new CodePointRange(cp, cp)];
                return true;
            }
            var eq = OnigUnicode.CaseClass(cp);
            bool allBmp = true;
            for (int i = 0; i < eq.Length; i++)
                if (eq[i] > 0xFFFF || (eq[i] >= 0xD800 && eq[i] <= 0xDFFF)) { allBmp = false; break; }
            if (allBmp)
            {
                var list = new List<CodePointRange>(eq.Length);
                for (int i = 0; i < eq.Length; i++) list.Add(new CodePointRange(eq[i], eq[i]));
                ranges = CodePointRangeOps.Normalize(list);
                return true;
            }
        }
        ranges = [];
        return false;
    }

    private static bool TryFactorCommonPrefix(List<OnigNode> branches, HashSet<int> called, int offset, int length, out OnigNode? result)
    {
        result = null;
        if (branches.Count < 2) return false;

        AtomNode? firstAtom = GetLeadingAtom(branches[0]);
        if (firstAtom is null || firstAtom.Text.Length == 0 || firstAtom.HasSurrogate) return false;

        int commonLen = firstAtom.Text.Length;
        for (int i = 1; i < branches.Count; i++)
        {
            AtomNode? atom = GetLeadingAtom(branches[i]);
            if (atom is null || atom.IgnoreCase != firstAtom.IgnoreCase || atom.HasSurrogate) return false;
            int max = Math.Min(commonLen, atom.Text.Length);
            int j = 0;
            while (j < max && firstAtom.Text[j] == atom.Text[j]) j++;
            commonLen = j;
            if (commonLen == 0) return false;
        }

        // Preserve pure multi-literal alternations (len >= 3) when shared prefix is only 1 char so 3-byte AVX2 Teddy shines!
        if (commonLen == 1 && branches.Count <= 64)
        {
            bool allPlainGe3 = true;
            for (int i = 0; i < branches.Count; i++)
                if (branches[i] is not AtomNode a || a.Text.Length < 3) { allPlainGe3 = false; break; }
            if (allPlainGe3) return false;
        }

        string prefix = firstAtom.Text.Substring(0, commonLen);
        var newBranches = new OnigNode[branches.Count];
        for (int i = 0; i < branches.Count; i++)
            newBranches[i] = StripLeadingAtomChars(branches[i], commonLen);

        var prefixNode = new AtomNode(prefix, firstAtom.IgnoreCase, offset, commonLen);
        var tailAlt = OptimizeNode(new AlternativeNode(newBranches, offset, length), called);
        result = OptimizeNode(new SequenceNode([prefixNode, tailAlt], offset, length), called);
        return true;
    }

    private static AtomNode? GetLeadingAtom(OnigNode node) => node switch
    {
        AtomNode a => a,
        SequenceNode s when s.Items.Length > 0 => s.Items[0] as AtomNode,
        _ => null,
    };

    private static OnigNode StripLeadingAtomChars(OnigNode node, int count)
    {
        if (node is AtomNode a)
            return count == a.Text.Length ? EmptyNode.Instance : new AtomNode(a.Text.Substring(count), a.IgnoreCase, a.Offset, a.SourceLength);
        if (node is SequenceNode s && s.Items[0] is AtomNode first)
        {
            if (count == first.Text.Length)
                return s.Items.Length == 2 ? s.Items[1] : new SequenceNode(s.Items.AsSpan(1).ToArray(), s.Offset, s.SourceLength);
            var copy = (OnigNode[])s.Items.Clone();
            copy[0] = new AtomNode(first.Text.Substring(count), first.IgnoreCase, first.Offset, first.SourceLength);
            return new SequenceNode(copy, s.Offset, s.SourceLength);
        }
        return node;
    }

    // ---- Pass 2: Metadata & Length Bounds ----

    private static (int capMin, int capMax) ComputeMetadata(OnigNode node, ref MetaFlags flags)
    {
        switch (node)
        {
            case EmptyNode:
                node.MinLength = 0; node.MaxLength = 0;
                return (0, 0);

            case KeepNode:
                flags.HasKeep = true;
                node.MinLength = 0; node.MaxLength = 0;
                return (0, 0);

            case AssertionNode a:
                if (a.AssertionKind == OnigAssertionKind.SearchStart) flags.HasSearchStart = true;
                if (a.AssertionKind is OnigAssertionKind.TextSegmentBoundary or OnigAssertionKind.NotTextSegmentBoundary)
                    flags.HasGraphemeBoundary = true;
                node.MinLength = 0; node.MaxLength = 0;
                return (0, 0);

            case AtomNode a:
                if (a.HasSurrogate) { flags.HasSurrogateAtom = true; flags.HasAstral = true; }
                node.MinLength = a.Text.Length;
                node.MaxLength = a.Text.Length;
                return (0, 0);

            case CharClassNode cc:
                if (cc.HasAstral) flags.HasAstral = true;
                if (cc.Ranges.Length == 0) { node.MinLength = 0; node.MaxLength = 0; }
                else
                {
                    bool hasBmp = cc.Ranges[0].Start <= 0xFFFF;
                    node.MinLength = hasBmp ? 1 : 2;
                    node.MaxLength = cc.HasAstral ? 2 : 1;
                }
                return (0, 0);

            case BackReferenceNode:
                flags.HasBackrefs = true;
                node.MinLength = 0; node.MaxLength = int.MaxValue;
                return (0, 0);

            case CallNode:
                flags.HasCalls = true;
                node.MinLength = 0; node.MaxLength = int.MaxValue;
                return (0, 0);

            case AbsentNode:
                flags.HasAbsent = true;
                node.MinLength = 0; node.MaxLength = int.MaxValue;
                return (0, 0);

            case CaptureNode c:
                {
                    var (cMin, cMax) = ComputeMetadata(c.Body, ref flags);
                    node.MinLength = c.Body.MinLength;
                    node.MaxLength = c.Body.MaxLength;
                    int lo = cMin == 0 ? c.Index : Math.Min(c.Index, cMin);
                    int hi = cMax == 0 ? c.Index : Math.Max(c.Index, cMax);
                    return (lo, hi);
                }

            case AtomicNode at:
                {
                    flags.HasAtomic = true;
                    var r = ComputeMetadata(at.Body, ref flags);
                    node.MinLength = at.Body.MinLength;
                    node.MaxLength = at.Body.MaxLength;
                    return r;
                }

            case LookaroundNode la:
                {
                    flags.HasLookaround = true;
                    if (la.IsLookbehind) flags.HasLookbehind = true;
                    var (cMin, cMax) = ComputeMetadata(la.Body, ref flags);
                    la.CaptureStart = cMin;
                    la.CaptureEnd = cMax;
                    node.MinLength = 0; node.MaxLength = 0;
                    return (cMin, cMax);
                }

            case CondRefNode cr:
                {
                    flags.HasConditionals = true;
                    var (lo, hi) = ComputeMetadata(cr.YesBranch, ref flags);
                    int yMin = cr.YesBranch.MinLength, yMax = cr.YesBranch.MaxLength;
                    int nMin = 0, nMax = 0;
                    if (cr.NoBranch is not null)
                    {
                        var (nLo, nHi) = ComputeMetadata(cr.NoBranch, ref flags);
                        MergeCapRange(ref lo, ref hi, nLo, nHi);
                        nMin = cr.NoBranch.MinLength; nMax = cr.NoBranch.MaxLength;
                    }
                    node.MinLength = Math.Min(yMin, nMin);
                    node.MaxLength = yMax == int.MaxValue || nMax == int.MaxValue ? int.MaxValue : Math.Max(yMax, nMax);
                    return (lo, hi);
                }

            case CondExprNode ce:
                {
                    flags.HasConditionals = true;
                    var (lo, hi) = ComputeMetadata(ce.Condition, ref flags);
                    var (yLo, yHi) = ComputeMetadata(ce.YesBranch, ref flags);
                    MergeCapRange(ref lo, ref hi, yLo, yHi);
                    if (ce.NoBranch is not null)
                    {
                        var (nLo, nHi) = ComputeMetadata(ce.NoBranch, ref flags);
                        MergeCapRange(ref lo, ref hi, nLo, nHi);
                    }
                    node.MinLength = 0; node.MaxLength = int.MaxValue;
                    return (lo, hi);
                }

            case QuantifierNode q:
                {
                    if (q.QuantifierType == QuantifierType.Possessive) flags.HasExplicitPossessive = true;
                    var (cMin, cMax) = ComputeMetadata(q.Body, ref flags);
                    q.CaptureStart = cMin;
                    q.CaptureEnd = cMax;
                    if (cMin > 0 && q.Body.MinLength == 0 && q.Max > 1)
                        flags.HasNullableCaptureLoop = true;
                    long minL = (long)q.Min * q.Body.MinLength;
                    node.MinLength = (int)Math.Min(minL, int.MaxValue / 2);
                    if (q.Max == int.MaxValue || q.Body.MaxLength == int.MaxValue)
                        node.MaxLength = q.Body.MaxLength == 0 ? 0 : int.MaxValue;
                    else
                        node.MaxLength = (int)Math.Min((long)q.Max * q.Body.MaxLength, int.MaxValue / 2);
                    return (cMin, cMax);
                }

            case SequenceNode s:
                {
                    long minL = 0, maxL = 0;
                    int lo = 0, hi = 0;
                    for (int i = 0; i < s.Items.Length; i++)
                    {
                        var (cMin, cMax) = ComputeMetadata(s.Items[i], ref flags);
                        MergeCapRange(ref lo, ref hi, cMin, cMax);
                        minL += s.Items[i].MinLength;
                        if (maxL == int.MaxValue || s.Items[i].MaxLength == int.MaxValue) maxL = int.MaxValue;
                        else maxL += s.Items[i].MaxLength;
                    }
                    node.MinLength = (int)Math.Min(minL, int.MaxValue / 2);
                    node.MaxLength = maxL >= int.MaxValue / 2 ? int.MaxValue : (int)maxL;
                    return (lo, hi);
                }

            case AlternativeNode alt:
                {
                    int minL = int.MaxValue, maxL = 0, lo = 0, hi = 0;
                    for (int i = 0; i < alt.Branches.Length; i++)
                    {
                        var (cMin, cMax) = ComputeMetadata(alt.Branches[i], ref flags);
                        MergeCapRange(ref lo, ref hi, cMin, cMax);
                        if (alt.Branches[i].MinLength < minL) minL = alt.Branches[i].MinLength;
                        if (alt.Branches[i].MaxLength > maxL) maxL = alt.Branches[i].MaxLength;
                    }
                    node.MinLength = minL == int.MaxValue ? 0 : minL;
                    node.MaxLength = maxL;
                    return (lo, hi);
                }

            default:
                return (0, 0);
        }
    }

    private static void MergeCapRange(ref int lo, ref int hi, int cMin, int cMax)
    {
        if (cMin == 0) return;
        lo = lo == 0 ? cMin : Math.Min(lo, cMin);
        hi = hi == 0 ? cMax : Math.Max(hi, cMax);
    }

    // ---- Pass 3: Auto-Atomicity (Possessive Promotion) ----

    private static void ApplyAutoAtomicity(OnigNode node, StartBits follow, bool atEndOfMatch, HashSet<int> calledGroups)
    {
        switch (node)
        {
            case CaptureNode c:
                if (calledGroups.Contains(c.Index))
                    ApplyAutoAtomicity(c.Body, StartBits.Any, atEndOfMatch: false, calledGroups);
                else
                    ApplyAutoAtomicity(c.Body, follow, atEndOfMatch, calledGroups);
                break;
            case AtomicNode at:
                ApplyAutoAtomicity(at.Body, StartBits.Any, atEndOfMatch: true, calledGroups);
                break;
            case LookaroundNode la when !la.IsLookbehind:
                ApplyAutoAtomicity(la.Body, StartBits.Any, atEndOfMatch: true, calledGroups);
                break;
            case AlternativeNode alt:
                for (int i = 0; i < alt.Branches.Length; i++)
                    ApplyAutoAtomicity(alt.Branches[i], follow, atEndOfMatch, calledGroups);
                break;
            case SequenceNode seq:
                {
                    StartBits curFollow = follow;
                    bool curEnd = atEndOfMatch;
                    for (int i = seq.Items.Length - 1; i >= 0; i--)
                    {
                        ApplyAutoAtomicity(seq.Items[i], curFollow, curEnd, calledGroups);
                        var itemBits = ComputeFollowBits(seq.Items[i]);
                        curFollow = Then(itemBits, curFollow);
                        if (seq.Items[i] is not EmptyNode) curEnd = false;
                    }
                    break;
                }
            case QuantifierNode q:
                {
                    if (q.QuantifierType == QuantifierType.Greedy && q.CaptureStart == 0
                        && (q.Body is CharClassNode || q.Body is AtomNode { SingleCodePoint: >= 0 }))
                    {
                        var bodyBits = ComputeFollowBits(q.Body);
                        if (atEndOfMatch || (!follow.Empty && bodyBits.DisjointUnits(follow)))
                        {
                            q.QuantifierType = QuantifierType.Possessive;
                        }
                    }
                    var loopFollow = ComputeBits(q.Body).Union(follow) with { Empty = follow.Empty, End = follow.End };
                    ApplyAutoAtomicity(q.Body, loopFollow, atEndOfMatch: false, calledGroups);
                    break;
                }
        }
    }

    // ---- Static ReDoS Detection ----

    private static bool DetectAmbiguousNestedQuantifier(OnigNode node, bool insideUnboundedLoop)
    {
        switch (node)
        {
            case QuantifierNode q:
                bool isUnbounded = q.Max == int.MaxValue || (q.Max - q.Min) >= 4;
                if (isUnbounded && q.QuantifierType != QuantifierType.Possessive)
                {
                    if (insideUnboundedLoop) return true;
                    if (HasAmbiguousMultiBranchAlternative(q.Body)) return true;
                    return DetectAmbiguousNestedQuantifier(q.Body, insideUnboundedLoop: true);
                }
                return DetectAmbiguousNestedQuantifier(q.Body, insideUnboundedLoop);
            case CaptureNode c:
                return DetectAmbiguousNestedQuantifier(c.Body, insideUnboundedLoop);
            case SequenceNode s:
                for (int i = 0; i < s.Items.Length; i++)
                    if (DetectAmbiguousNestedQuantifier(s.Items[i], insideUnboundedLoop)) return true;
                return false;
            case AlternativeNode alt:
                for (int i = 0; i < alt.Branches.Length; i++)
                    if (DetectAmbiguousNestedQuantifier(alt.Branches[i], insideUnboundedLoop)) return true;
                return false;
            default:
                return false;
        }
    }

    private static bool HasAmbiguousMultiBranchAlternative(OnigNode node)
    {
        switch (node)
        {
            case AlternativeNode alt:
                if (alt.Branches.Length < 2) return false;
                if (AreAllBranchesPairwiseDisjoint(alt.Branches)) return false;
                return true;
            case CaptureNode c:
                return HasAmbiguousMultiBranchAlternative(c.Body);
            case SequenceNode s:
                for (int i = 0; i < s.Items.Length; i++)
                    if (HasAmbiguousMultiBranchAlternative(s.Items[i])) return true;
                return false;
            default:
                return false;
        }
    }

    private static bool AreAllBranchesPairwiseDisjoint(OnigNode[] branches)
    {
        var sets = new StartBits[branches.Length];
        for (int i = 0; i < branches.Length; i++)
        {
            if (branches[i].MinLength == 0) return false;
            var b = ComputeBits(branches[i]);
            if (b.Empty) return false;
            sets[i] = b;
        }
        for (int i = 0; i < sets.Length; i++)
            for (int j = i + 1; j < sets.Length; j++)
                if (!sets[i].DisjointUnits(sets[j])) return false;
        return true;
    }

    // ---- StartBits / FollowBits (matching GregsEx's OnigCompiler.Bits / FollowBits) ----

    public static void ClearBitCaches(OnigNode node)
    {
        node.BitsCache = null;
        node.FollowCache = null;
        switch (node)
        {
            case SequenceNode s:
                for (int i = 0; i < s.Items.Length; i++) ClearBitCaches(s.Items[i]);
                break;
            case AlternativeNode a:
                for (int i = 0; i < a.Branches.Length; i++) ClearBitCaches(a.Branches[i]);
                break;
            case QuantifierNode q: ClearBitCaches(q.Body); break;
            case CaptureNode c: ClearBitCaches(c.Body); break;
            case AtomicNode at: ClearBitCaches(at.Body); break;
            case LookaroundNode la: ClearBitCaches(la.Body); break;
            case CondRefNode cr:
                ClearBitCaches(cr.YesBranch);
                if (cr.NoBranch is not null) ClearBitCaches(cr.NoBranch);
                break;
            case CondExprNode ce:
                ClearBitCaches(ce.Condition);
                ClearBitCaches(ce.YesBranch);
                if (ce.NoBranch is not null) ClearBitCaches(ce.NoBranch);
                break;
        }
    }

    public static StartBits ComputeBits(OnigNode node) => ComputeBitsCore(node, anchors: false);
    public static StartBits ComputeFollowBits(OnigNode node) => ComputeBitsCore(node, anchors: true);

    public static StartBits Then(StartBits first, StartBits next)
        => first.Empty ? first.Union(next) with { Empty = next.Empty, End = first.End || next.End } : first;

    private static StartBits ComputeBitsCore(OnigNode node, bool anchors)
    {
        ref var cache = ref (anchors ? ref node.FollowCache : ref node.BitsCache);
        if (cache is { } cached) return cached;

        // Break recursion cycles conservatively
        cache = StartBits.Any;
        StartBits computed = ComputeBitsUncached(node, anchors);
        cache = computed;
        return computed;
    }

    private static StartBits ComputeBitsUncached(OnigNode node, bool anchors)
    {
        switch (node)
        {
            case AtomNode a:
                {
                    if (a.Text.Length == 0) return StartBits.EmptyOnly;
                    int cp = char.IsHighSurrogate(a.Text[0]) && a.Text.Length > 1 ? char.ConvertToUtf32(a.Text[0], a.Text[1]) : a.Text[0];
                    if (a.IgnoreCase)
                    {
                        var bits = StartBits.None;
                        var eq = OnigUnicode.CaseClass(cp);
                        for (int i = 0; i < eq.Length; i++) bits = bits.Union(StartBits.FromCodePoint(eq[i]));
                        return bits;
                    }
                    return StartBits.FromCodePoint(cp);
                }

            case CharClassNode cc:
                return new StartBits(cc.AsciiBitmapLo, cc.AsciiBitmapHi, cc.HasNonAscii, Empty: false);

            case AssertionNode a when anchors:
                return a.AssertionKind switch
                {
                    OnigAssertionKind.LineEnd or OnigAssertionKind.SemiEnd => new StartBits(1UL << '\n', 0, false, false, End: true),
                    OnigAssertionKind.BufferEnd => new StartBits(0, 0, false, false, End: true),
                    _ => StartBits.EmptyOnly,
                };

            case LookaroundNode { IsPositive: true, IsLookbehind: false } la:
                {
                    var b = ComputeBitsCore(la.Body, anchors);
                    return b.Empty ? StartBits.EmptyOnly : b;
                }

            case AssertionNode or KeepNode or LookaroundNode or EmptyNode:
                return StartBits.EmptyOnly;

            case SequenceNode seq:
                return SequenceBits(seq.Items, 0, anchors);

            case AlternativeNode alt:
                {
                    var result = StartBits.None;
                    for (int i = 0; i < alt.Branches.Length; i++)
                        result = result.Union(ComputeBitsCore(alt.Branches[i], anchors));
                    return result;
                }

            case QuantifierNode q:
                {
                    if (q.Max == 0) return StartBits.EmptyOnly;
                    var b = ComputeBitsCore(q.Body, anchors);
                    return q.Min == 0 ? b with { Empty = true } : b;
                }

            case CaptureNode c: return ComputeBitsCore(c.Body, anchors);
            case AtomicNode at: return ComputeBitsCore(at.Body, anchors);
            case CallNode call when call.Callee is { } callee: return ComputeBitsCore(callee, anchors);
            default: return StartBits.Any;
        }
    }

    private static StartBits SequenceBits(OnigNode[] items, int from, bool anchors)
    {
        var result = StartBits.EmptyOnly;
        for (int i = from; i < items.Length; i++)
        {
            var child = items[i];
            if (child is LookaroundNode { IsPositive: true, IsLookbehind: false } la)
            {
                var look = ComputeBitsCore(la.Body, anchors);
                var rest = SequenceBits(items, i + 1, anchors);
                var here = look.Empty ? rest : rest.Empty ? look : look.Intersect(rest);
                return Then(result, here);
            }
            result = Then(result, ComputeBitsCore(child, anchors));
            if (!result.Empty) return result;
        }
        return result;
    }

    // ---- StartAnchor, PlainPrefix, RequiredLiteral, RequiredUnits, PrecededBy ----

    private static OnigStartAnchor ComputeStartAnchor(OnigNode node)
    {
        switch (node)
        {
            case AssertionNode a:
                return a.AssertionKind switch
                {
                    OnigAssertionKind.BufferStart => OnigStartAnchor.BufferStart,
                    OnigAssertionKind.SearchStart => OnigStartAnchor.SearchStart,
                    OnigAssertionKind.LineStart => OnigStartAnchor.LineStart,
                    _ => OnigStartAnchor.None,
                };
            case SequenceNode s when s.Items.Length > 0:
                return ComputeStartAnchor(s.Items[0]);
            case CaptureNode c: return ComputeStartAnchor(c.Body);
            case AtomicNode at: return ComputeStartAnchor(at.Body);
            case AlternativeNode alt when alt.Branches.Length > 0:
                {
                    var first = ComputeStartAnchor(alt.Branches[0]);
                    if (first == OnigStartAnchor.None) return OnigStartAnchor.None;
                    for (int i = 1; i < alt.Branches.Length; i++)
                        if (ComputeStartAnchor(alt.Branches[i]) != first) return OnigStartAnchor.None;
                    return first;
                }
            default:
                return OnigStartAnchor.None;
        }
    }

    private static bool ExtractPlainPrefix(OnigNode node, StringBuilder sb)
    {
        switch (node)
        {
            case AtomNode a when !a.IgnoreCase:
                sb.Append(a.Text);
                return true;
            case AssertionNode or LookaroundNode or EmptyNode:
                return true;
            case SequenceNode s:
                for (int i = 0; i < s.Items.Length; i++)
                    if (!ExtractPlainPrefix(s.Items[i], sb)) return false;
                return true;
            case CaptureNode c: return ExtractPlainPrefix(c.Body, sb);
            case AtomicNode at: return ExtractPlainPrefix(at.Body, sb);
            case QuantifierNode { Min: >= 1 } q:
                ExtractPlainPrefix(q.Body, sb);
                return false;
            default:
                return false;
        }
    }

    private static void ExtractRequiredLiteral(OnigNode node, ref string? best)
    {
        switch (node)
        {
            case AtomNode a when !a.IgnoreCase && a.Text.Length > 0:
                KeepBetterLiteral(a.Text, ref best);
                return;
            case SequenceNode s:
                {
                    var run = new StringBuilder();
                    for (int i = 0; i < s.Items.Length; i++)
                    {
                        var child = s.Items[i];
                        if (child is AtomNode a && !a.IgnoreCase)
                        {
                            run.Append(a.Text);
                            continue;
                        }
                        if (child is AssertionNode || (child is LookaroundNode la && (!la.IsPositive || la.IsLookbehind)))
                            continue;
                        if (run.Length > 0) { KeepBetterLiteral(run.ToString(), ref best); run.Clear(); }
                        ExtractRequiredLiteral(child, ref best);
                    }
                    if (run.Length > 0) KeepBetterLiteral(run.ToString(), ref best);
                    return;
                }
            case CaptureNode c: ExtractRequiredLiteral(c.Body, ref best); return;
            case AtomicNode at: ExtractRequiredLiteral(at.Body, ref best); return;
            case LookaroundNode { IsPositive: true, IsLookbehind: false } la: ExtractRequiredLiteral(la.Body, ref best); return;
            case QuantifierNode { Min: >= 1 } q: ExtractRequiredLiteral(q.Body, ref best); return;
        }
    }

    private static void KeepBetterLiteral(string candidate, ref string? best)
    {
        if (candidate.Length == 0) return;
        if (best is null || candidate.Length > best.Length) best = candidate;
    }

    public static int StartBitsCost(StartBits bits) =>
        Polyfill.PopCount(bits.Low) + Polyfill.PopCount(bits.High) + (bits.NonAscii ? 64 : 0);

    private static StartBits? ExtractRequiredUnits(OnigNode node)
    {
        switch (node)
        {
            case AtomNode a when a.Text.Length > 0:
                {
                    StartBits? best = null;
                    int bestCost = int.MaxValue;
                    for (int i = 0; i < a.Text.Length; i++)
                    {
                        int cp = char.IsHighSurrogate(a.Text[i]) && i + 1 < a.Text.Length ? char.ConvertToUtf32(a.Text[i], a.Text[++i]) : a.Text[i];
                        var b = StartBits.None;
                        if (a.IgnoreCase)
                        {
                            var eq = OnigUnicode.CaseClass(cp);
                            for (int k = 0; k < eq.Length; k++) b = b.Union(StartBits.FromCodePoint(eq[k]));
                        }
                        else b = StartBits.FromCodePoint(cp);
                        int cost = StartBitsCost(b);
                        if (cost < bestCost) { bestCost = cost; best = b; }
                    }
                    return best;
                }
            case CharClassNode cc when !cc.IsEmpty && !cc.IsDotAll:
                return new StartBits(cc.AsciiBitmapLo, cc.AsciiBitmapHi, cc.HasNonAscii, false);
            case SequenceNode s:
                {
                    StartBits? best = null;
                    int bestCost = int.MaxValue;
                    for (int i = 0; i < s.Items.Length; i++)
                    {
                        if (ExtractRequiredUnits(s.Items[i]) is { } u)
                        {
                            int cost = StartBitsCost(u);
                            if (cost < bestCost) { bestCost = cost; best = u; }
                        }
                    }
                    return best;
                }
            case AlternativeNode alt when alt.Branches.Length > 0:
                {
                    var union = StartBits.None;
                    for (int i = 0; i < alt.Branches.Length; i++)
                    {
                        if (ExtractRequiredUnits(alt.Branches[i]) is not { } u) return null;
                        union = union.Union(u);
                    }
                    return union;
                }
            case CaptureNode c: return ExtractRequiredUnits(c.Body);
            case AtomicNode at: return ExtractRequiredUnits(at.Body);
            case LookaroundNode { IsPositive: true, IsLookbehind: false } la: return ExtractRequiredUnits(la.Body);
            case QuantifierNode { Min: >= 1 } q: return ExtractRequiredUnits(q.Body);
            default: return null;
        }
    }

    private static void ExtractPrecededBy(OnigNode root, out ulong lo, out ulong hi, out bool hasPreceded, out bool atStart)
    {
        lo = 0; hi = 0; hasPreceded = false; atStart = false;
        OnigNode first = root;
        while (true)
        {
            if (first is SequenceNode s && s.Items.Length > 0) first = s.Items[0];
            else if (first is CaptureNode c) first = c.Body;
            else if (first is AtomicNode at) first = at.Body;
            else break;
        }

        if (first is not LookaroundNode { IsPositive: true, IsLookbehind: true } lb) return;

        OnigNode[] branches = lb.Body is AlternativeNode alt ? alt.Branches : [lb.Body];
        ulong resLo = 0, resHi = 0;
        bool resAtStart = false;

        for (int i = 0; i < branches.Length; i++)
        {
            var b = branches[i];
            if (b is AssertionNode a && a.AssertionKind is OnigAssertionKind.LineStart or OnigAssertionKind.BufferStart)
            {
                resAtStart = true;
                if (a.AssertionKind == OnigAssertionKind.LineStart) resLo |= 1UL << '\n';
                continue;
            }
            if (LastUnits(b) is not { NonAscii: false } last) return;
            resLo |= last.Low;
            resHi |= last.High;
        }

        if (Polyfill.PopCount(resLo) + Polyfill.PopCount(resHi) > 16) return;
        lo = resLo; hi = resHi; hasPreceded = true; atStart = resAtStart;
    }

    private static StartBits? LastUnits(OnigNode node)
    {
        switch (node)
        {
            case AtomNode a when !a.IgnoreCase && a.Text.Length > 0:
                {
                    char last = a.Text[a.Text.Length - 1];
                    return last < 128 ? StartBits.FromCodePoint(last) : new StartBits(0, 0, true, false);
                }
            case CharClassNode cc:
                return new StartBits(cc.AsciiBitmapLo, cc.AsciiBitmapHi, cc.HasNonAscii, false);
            case SequenceNode s:
                for (int i = s.Items.Length - 1; i >= 0; i--)
                    if (s.Items[i] is not AssertionNode) return LastUnits(s.Items[i]);
                return null;
            case AlternativeNode alt:
                {
                    var result = StartBits.None;
                    for (int i = 0; i < alt.Branches.Length; i++)
                    {
                        if (LastUnits(alt.Branches[i]) is not { } u) return null;
                        result = result.Union(u);
                    }
                    return result;
                }
            case CaptureNode c: return LastUnits(c.Body);
            case AtomicNode at: return LastUnits(at.Body);
            case QuantifierNode { Min: >= 1 } q: return LastUnits(q.Body);
            default: return null;
        }
    }
}
