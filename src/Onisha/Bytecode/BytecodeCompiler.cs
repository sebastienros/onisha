using System.Text;
using Onisha.Analysis;
using Onisha.Ast;
using Onisha.Simd;
using Onisha.Unicode;

namespace Onisha.Bytecode;

/// <summary>
/// Compiles an <see cref="AnalyzedOnigPattern"/> into a compact <see cref="BytecodeProgram"/>
/// combining Regine's SIMD superinstructions &amp; deterministic fast path with Oniguruma's
/// AltSwitch tables, follow-set give-back pruning, lookaround literal tables, failure memo slots,
/// and subexpression call fixpoint analysis.
/// </summary>
public sealed class BytecodeCompiler
{
    public const int AltSwitchMinSkip = 8;
    public const int AltSwitchKeys = 130;
    public const int AltSwitchNonAscii = 128;
    public const int AltSwitchEnd = 129;
    private const int MaxFollowPasses = 4;
    private const int ShallowTreeDepth = 400;

    private readonly List<int> _code = new(128);
    private readonly List<string> _literals = new(8);
    private readonly List<SimdScanners.AsciiIgnoreCaseLiteral> _asciiIcLiterals = new(4);
    private readonly List<SimdScanners.CompiledCharClass> _charClasses = new(8);
    private readonly Dictionary<(SimdScanners.CompiledCharClass, bool), int> _ccIndex = new();
    private readonly List<StartBits> _bits = new(8);
    private readonly List<OnigLiteralTable> _literalTables = new(2);
    private readonly List<int[]> _altSwitches = new(2);

    private readonly HashSet<int> _called;
    private readonly Dictionary<int, CaptureNode> _captureNodes = new();
    private readonly int[] _groupPc;
    private readonly List<(int At, int Group)> _callFixups = new();
    private readonly List<int> _stateLoops = new();
    private readonly List<int[]> _loopGroups = new();
    private readonly List<BackReferenceNode> _backrefs;
    private StartBits[]? _groupFollow;
    private StartBits[]? _observedFollow;

    private int _loops;
    private int _ids;
    private int _snapshots;
    private int _unrollBudget = 128;
    private bool _usesKeep;
    private bool _isDeterministic = true;
    private ulong _uncondCapMask;

    private BytecodeCompiler(int groupCount, HashSet<int> called, List<BackReferenceNode> backrefs)
    {
        _groupPc = new int[groupCount];
        _called = called;
        _backrefs = backrefs;
    }

    public static BytecodeProgram Compile(AnalyzedOnigPattern analyzed)
    {
        if (analyzed.Parsed.TreeDepth <= ShallowTreeDepth)
            return CompileCore(analyzed);

        long stack = (1L << 20) + (long)analyzed.Parsed.TreeDepth * 16384;
        if (stack > (64L << 20)) stack = 64L << 20;

        BytecodeProgram? prog = null;
        Exception? error = null;
        var thread = new Thread(() =>
        {
            try { prog = CompileCore(analyzed); }
            catch (Exception ex) { error = ex; }
        }, (int)stack);
        thread.Start();
        thread.Join();
        if (error is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
        return prog!;
    }

    private static BytecodeProgram CompileCore(AnalyzedOnigPattern analyzed)
    {
        var root = analyzed.OptimizedRoot;
        int groupCount = analyzed.Parsed.GroupCount;
        var called = analyzed.Parsed.CalledGroups;
        var backrefs = analyzed.Parsed.BackReferences;

        var compiler = EmitPass(root, groupCount, called, backrefs, groupFollow: null);

        if (called.Count > 0)
        {
            var assumed = new StartBits[groupCount];
            for (int pass = 0; pass < MaxFollowPasses; pass++)
            {
                var next = EmitPass(root, groupCount, called, backrefs, assumed);
                var observed = next._observedFollow!;
                bool same = true;
                for (int g = 0; g < assumed.Length; g++)
                {
                    if (observed[g] != assumed[g]) same = false;
                    assumed[g] = assumed[g].Union(observed[g]);
                }
                if (same)
                {
                    compiler = next;
                    break;
                }
            }
        }

        var callSaves = new int[groupCount][];
        int callSaveMax = 0;
        for (int g = 0; g < groupCount; g++)
        {
            callSaves[g] = called.Contains(g) && compiler._captureNodes.TryGetValue(g, out var cn) ? GroupsIn(cn) : [];
            if (callSaves[g].Length > callSaveMax) callSaveMax = callSaves[g].Length;
        }
        foreach (var (at, group) in compiler._callFixups)
            compiler._code[at] = group == 0 ? 0 : compiler._groupPc[group];

        // LeadingRunPc: leading unbounded non-lazy single-item loop at start (safe when no backrefs/condrefs)
        int leadingRunPc = -1;
        if (backrefs.Count == 0 && analyzed.Parsed.CondRefs.Count == 0)
        {
            int pc = 0;
            while (pc < compiler._code.Count && (OpCode)compiler._code[pc] == OpCode.SaveOpen) pc += 2;
            if (pc < compiler._code.Count)
            {
                var op = (OpCode)compiler._code[pc];
                if ((op is OpCode.AtomicLoopBmp or OpCode.GreedyLoopBmp && compiler._code[pc + 3] == int.MaxValue)
                    || (op is OpCode.AtomicLoopGeneral or OpCode.GreedyLoopGeneral && compiler._code[pc + 4] == int.MaxValue))
                {
                    leadingRunPc = pc;
                }
            }
        }

        int memoCount = 0;
        short[]? memoSlots = called.Contains(0) ? null : ComputeMemoSlots(compiler._code, called, compiler._stateLoops, out memoCount);

        bool isDet = compiler._isDeterministic && compiler._loops == 0 && called.Count == 0;
        bool allCapsUncond = isDet && (groupCount - 1) <= 31;
        if (allCapsUncond && groupCount > 1)
        {
            for (int g = 1; g < groupCount; g++)
            {
                if ((compiler._uncondCapMask & (1UL << g)) == 0) { allCapsUncond = false; break; }
            }
        }

        var bitsBack = new SimdScanners.CompiledCharClass?[compiler._bits.Count];
        for (int i = 0; i < compiler._bits.Count; i++)
            bitsBack[i] = BuildBackClass(compiler._bits[i]);

        return new BytecodeProgram
        {
            Code = compiler._code.ToArray(),
            Literals = compiler._literals.ToArray(),
            AsciiIcLiterals = compiler._asciiIcLiterals.ToArray(),
            CharClasses = compiler._charClasses.ToArray(),
            Bits = compiler._bits.ToArray(),
            BitsBackClasses = bitsBack,
            LiteralTables = compiler._literalTables.ToArray(),
            AltSwitches = compiler._altSwitches.ToArray(),
            GroupCount = groupCount,
            LoopCount = compiler._loops,
            SnapshotCount = compiler._snapshots,
            LoopGroups = compiler._loopGroups.ToArray(),
            UsesCalls = called.Count > 0,
            CallSaves = callSaves,
            CallSaveMax = callSaveMax,
            MinMatchLength = analyzed.MinLength,
            UsesKeep = compiler._usesKeep,
            UsesSearchStart = analyzed.HasSearchStart,
            LeadingRunPc = leadingRunPc,
            Prefilter = analyzed.Prefilter,
            MemoSlots = memoSlots,
            MemoSlotCount = memoCount,
            IsDeterministic = isDet,
            AllCapturesUnconditional = allCapsUncond,
        };
    }

    private static BytecodeCompiler EmitPass(
        OnigNode root, int groupCount, HashSet<int> called, List<BackReferenceNode> backrefs, StartBits[]? groupFollow)
    {
        var c = new BytecodeCompiler(groupCount, called, backrefs)
        {
            _groupFollow = groupFollow,
            _observedFollow = called.Count > 0 ? new StartBits[groupCount] : null,
        };
        CollectCaptures(root, c._captureNodes);
        c.Emit(root, StartBits.Any, nextNode: null);
        c.AddOp(OpCode.Success);
        return c;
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

    private static int[] GroupsIn(OnigNode node)
    {
        var list = new List<int>(4);
        Collect(node);
        return list.ToArray();
        void Collect(OnigNode n)
        {
            if (n is CaptureNode c) list.Add(c.Index);
            switch (n)
            {
                case SequenceNode s: for (int i = 0; i < s.Items.Length; i++) Collect(s.Items[i]); break;
                case AlternativeNode a: for (int i = 0; i < a.Branches.Length; i++) Collect(a.Branches[i]); break;
                case QuantifierNode q: Collect(q.Body); break;
                case CaptureNode cap: Collect(cap.Body); break;
                case AtomicNode at: Collect(at.Body); break;
                case LookaroundNode la: Collect(la.Body); break;
                case CondRefNode cr: Collect(cr.YesBranch); if (cr.NoBranch is not null) Collect(cr.NoBranch); break;
                case CondExprNode ce: Collect(ce.Condition); Collect(ce.YesBranch); if (ce.NoBranch is not null) Collect(ce.NoBranch); break;
            }
        }
    }

    private static bool ContainsNode(OnigNode haystack, OnigNode target)
    {
        if (ReferenceEquals(haystack, target)) return true;
        return haystack switch
        {
            SequenceNode s => s.Items.Any(i => ContainsNode(i, target)),
            AlternativeNode a => a.Branches.Any(b => ContainsNode(b, target)),
            QuantifierNode q => ContainsNode(q.Body, target),
            CaptureNode c => ContainsNode(c.Body, target),
            AtomicNode at => ContainsNode(at.Body, target),
            LookaroundNode la => ContainsNode(la.Body, target),
            CondRefNode cr => ContainsNode(cr.YesBranch, target) || (cr.NoBranch is not null && ContainsNode(cr.NoBranch, target)),
            CondExprNode ce => ContainsNode(ce.Condition, target) || ContainsNode(ce.YesBranch, target) || (ce.NoBranch is not null && ContainsNode(ce.NoBranch, target)),
            _ => false,
        };
    }

    private int Here => _code.Count;

    private void TrackOp(OpCode op)
    {
        if (!_isDeterministic) return;
        _isDeterministic = op switch
        {
            OpCode.Success or OpCode.MatchChar or OpCode.MatchCharIC2 or OpCode.MatchLiteral or OpCode.MatchLiteralAsciiIC
            or OpCode.MatchCharClassBmp or OpCode.MatchCharClass or OpCode.MatchAnyNL or OpCode.MatchAny
            or OpCode.AtomicLoopBmp or OpCode.AtomicLoopGeneral or OpCode.DisjointAltLoop
            or OpCode.Assert or OpCode.AssertSet or OpCode.AssertLiteral or OpCode.AssertLiteralTable
            or OpCode.SaveOpen or OpCode.SaveClose or OpCode.Keep => true,
            _ => false,
        };
    }

    private void Add(int v) => _code.Add(v);
    private void AddOp(OpCode op) { TrackOp(op); _code.Add((int)op); }
    private void AddOp(OpCode op, int a)
    {
        TrackOp(op);
        if (op == OpCode.SaveClose && _isDeterministic && (uint)a < 64) _uncondCapMask |= 1UL << a;
        _code.Add((int)op); _code.Add(a);
    }
    private void AddOp(OpCode op, int a, int b) { TrackOp(op); _code.Add((int)op); _code.Add(a); _code.Add(b); }
    private void AddOp(OpCode op, int a, int b, int c) { TrackOp(op); _code.Add((int)op); _code.Add(a); _code.Add(b); _code.Add(c); }
    private void AddOp(OpCode op, int a, int b, int c, int d) { TrackOp(op); _code.Add((int)op); _code.Add(a); _code.Add(b); _code.Add(c); _code.Add(d); }
    private void AddOp(OpCode op, int a, int b, int c, int d, int e) { TrackOp(op); _code.Add((int)op); _code.Add(a); _code.Add(b); _code.Add(c); _code.Add(d); _code.Add(e); }

    private int AddLiteral(string lit) { int idx = _literals.Count; _literals.Add(lit); return idx; }
    private int AddAsciiIcLiteral(string lit) { int idx = _asciiIcLiterals.Count; _asciiIcLiterals.Add(new SimdScanners.AsciiIgnoreCaseLiteral(lit)); return idx; }

    private int AddCharClass(SimdScanners.CompiledCharClass cc)
    {
        var key = (cc, cc.Negated);
        if (!_ccIndex.TryGetValue(key, out int idx))
        {
            idx = _charClasses.Count;
            _charClasses.Add(cc);
            _ccIndex[key] = idx;
        }
        return idx;
    }

    private int AddBits(StartBits bits)
    {
        if (bits.IsAny) return -1;
        int idx = _bits.Count;
        _bits.Add(bits);
        return idx;
    }

    private void Observe(int group, StartBits follow) => _observedFollow![group] = _observedFollow[group].Union(follow);

    private void Emit(OnigNode node, StartBits follow, OnigNode? nextNode)
    {
        switch (node)
        {
            case EmptyNode:
                return;

            case AtomNode a:
                EmitAtom(a);
                return;

            case CharClassNode cc:
                EmitCharClass(cc);
                return;

            case AssertionNode a:
                AddOp(OpCode.Assert, (int)a.AssertionKind);
                return;

            case KeepNode:
                _usesKeep = true;
                AddOp(OpCode.Keep);
                return;

            case SequenceNode seq:
                EmitSequence(seq.Items, follow, nextNode);
                return;

            case AlternativeNode alt:
                EmitAlternation(alt.Branches, follow, nextNode);
                return;

            case QuantifierNode q:
                EmitQuantifier(q, follow, nextNode);
                return;

            case CaptureNode cap:
                _groupPc[cap.Index] = Here;
                AddOp(OpCode.SaveOpen, cap.Index);
                if (_called.Contains(cap.Index))
                {
                    Observe(cap.Index, follow);
                    Emit(cap.Body, _groupFollow is not null ? _groupFollow[cap.Index] : StartBits.Any, nextNode: null);
                }
                else
                {
                    Emit(cap.Body, follow, nextNode);
                }
                AddOp(OpCode.SaveClose, cap.Index);
                if (_called.Contains(cap.Index))
                    AddOp(OpCode.RetIfCalled, cap.Index);
                return;

            case AtomicNode at:
                {
                    int id = _ids++;
                    AddOp(OpCode.AtomicStart, id);
                    Emit(at.Body, StartBits.Any, nextNode: null);
                    AddOp(OpCode.AtomicEnd, id);
                    return;
                }

            case LookaroundNode la:
                EmitLookaround(la, follow);
                return;

            case BackReferenceNode br:
                AddOp(OpCode.MatchBackRef, br.IgnoreCase ? 1 : 0, br.CaptureIndices.Length);
                for (int i = 0; i < br.CaptureIndices.Length; i++) Add(br.CaptureIndices[i]);
                return;

            case CallNode call:
                Observe(call.TargetGroup, follow);
                AddOp(OpCode.Call);
                _callFixups.Add((Here, call.TargetGroup));
                Add(0);
                Add(call.TargetGroup);
                return;

            case CondRefNode cr:
                {
                    AddOp(OpCode.CondRef);
                    int elseAt = Here; Add(0);
                    Add(cr.CaptureIndices.Length);
                    for (int i = 0; i < cr.CaptureIndices.Length; i++) Add(cr.CaptureIndices[i]);
                    Emit(cr.YesBranch, follow, nextNode);
                    AddOp(OpCode.Jump);
                    int endAt = Here; Add(0);
                    _code[elseAt] = Here;
                    if (cr.NoBranch is not null) Emit(cr.NoBranch, follow, nextNode);
                    _code[endAt] = Here;
                    return;
                }

            case CondExprNode ce:
                {
                    int id = _ids++;
                    AddOp(OpCode.CondStart, id);
                    int elseAt = Here; Add(0);
                    Emit(ce.Condition, StartBits.Any, nextNode: null);
                    AddOp(OpCode.CondEnd, id);
                    Emit(ce.YesBranch, follow, nextNode);
                    AddOp(OpCode.Jump);
                    int endAt = Here; Add(0);
                    _code[elseAt] = Here;
                    if (ce.NoBranch is not null) Emit(ce.NoBranch, follow, nextNode);
                    _code[endAt] = Here;
                    return;
                }

            case AbsentNode abs:
                AddOp(OpCode.MatchAbsent, AddLiteral(abs.Literal));
                return;
        }
    }

    private void EmitAtom(AtomNode atom)
    {
        if (atom.Text.Length == 0) return;

        if (!atom.IgnoreCase)
        {
            if (atom.Text.Length == 1 && !atom.HasSurrogate)
                AddOp(OpCode.MatchChar, atom.Text[0]);
            else
                AddOp(OpCode.MatchLiteral, AddLiteral(atom.Text));
            return;
        }

        // Single BMP char with 2 case variants -> MatchCharIC2!
        if (atom.Text.Length == 1 && !atom.HasSurrogate)
        {
            var eq = OnigUnicode.CaseClass(atom.Text[0]);
            if (eq.Length == 1) { AddOp(OpCode.MatchChar, eq[0]); return; }
            if (eq.Length == 2 && eq[0] <= 0xFFFF && eq[1] <= 0xFFFF && !char.IsSurrogate((char)eq[0]) && !char.IsSurrogate((char)eq[1]))
            {
                AddOp(OpCode.MatchCharIC2, eq[0], eq[1]);
                return;
            }
            var list = new List<CodePointRange>(eq.Length);
            for (int i = 0; i < eq.Length; i++) list.Add(new CodePointRange(eq[i], eq[i]));
            var cc = SimdScanners.CompiledCharClass.GetOrCreate(CodePointRangeOps.Normalize(list), negated: false);
            AddOp(cc.CanStepBmpFast ? OpCode.MatchCharClassBmp : OpCode.MatchCharClass, AddCharClass(cc));
            return;
        }

        if (!atom.HasSurrogate && SimdScanners.CanUseAsciiIgnoreCase(atom.Text))
        {
            AddOp(OpCode.MatchLiteralAsciiIC, AddAsciiIcLiteral(atom.Text));
            return;
        }

        AddOp(OpCode.MatchLiteralUnicodeIC, AddLiteral(atom.Text));
    }

    private void EmitCharClass(CharClassNode cc)
    {
        if (cc.IsEmpty) { AddOp(OpCode.Fail); return; }
        if (cc.IsAnyChar)
        {
            AddOp(cc.IsDotAll ? OpCode.MatchAny : OpCode.MatchAnyNL);
            return;
        }
        var comp = cc.GetCompiled();
        if (comp.CanStepBmpFast)
        {
            if (comp.FastKind == SimdScanners.CharClassFastKind.SingleChar)
                AddOp(OpCode.MatchChar, comp.C0);
            else if (comp.FastKind == SimdScanners.CharClassFastKind.TwoChars)
                AddOp(OpCode.MatchCharIC2, comp.C0, comp.C1);
            else
                AddOp(OpCode.MatchCharClassBmp, AddCharClass(comp));
        }
        else
        {
            AddOp(OpCode.MatchCharClass, AddCharClass(comp));
        }
    }

    private void EmitSequence(OnigNode[] items, StartBits follow, OnigNode? nextNode)
    {
        var after = new StartBits[items.Length];
        var cur = follow;
        for (int i = items.Length - 1; i >= 0; i--)
        {
            after[i] = cur;
            cur = OnigAnalyzer.Then(OnigAnalyzer.ComputeFollowBits(items[i]), cur);
        }

        for (int i = 0; i < items.Length; i++)
        {
            OnigNode? next = i + 1 < items.Length ? items[i + 1] : nextNode;
            Emit(items[i], after[i], next);
        }
    }

    private void EmitAlternation(OnigNode[] branches, StartBits follow, OnigNode? nextNode)
    {
        if (branches.Length == 0) return;
        if (branches.Length == 1) { Emit(branches[0], follow, nextNode); return; }

        var first = new StartBits[branches.Length];
        var rest = new StartBits[branches.Length];
        for (int i = 0; i < branches.Length; i++)
            first[i] = OnigAnalyzer.ComputeFollowBits(branches[i]);
        rest[branches.Length - 1] = first[branches.Length - 1];
        for (int i = branches.Length - 2; i >= 0; i--)
            rest[i] = first[i].Union(rest[i + 1]);

        int[]? branchFor = BuildAltSwitchBranches(first, rest);
        int switchIdx = -1;
        if (branchFor is not null)
        {
            switchIdx = _altSwitches.Count;
            _altSwitches.Add([]);
            AddOp(OpCode.AltSwitch, switchIdx);
        }

        var entries = new int[branches.Length];
        var endJumps = new int[branches.Length - 1];
        for (int i = 0; i < branches.Length - 1; i++)
        {
            int at = Here;
            entries[i] = at;
            AddOp(OpCode.Alt, at + 5, 0, AddBits(first[i]), AddBits(rest[i + 1]));
            Emit(branches[i], follow, nextNode);
            AddOp(OpCode.Jump);
            endJumps[i] = Here;
            Add(0);
            _code[at + 2] = Here;
        }
        entries[branches.Length - 1] = Here;
        Emit(branches[branches.Length - 1], follow, nextNode);

        int afterAlt = Here;
        for (int i = 0; i < endJumps.Length; i++)
            _code[endJumps[i]] = afterAlt;

        if (branchFor is not null)
        {
            for (int key = 0; key < AltSwitchKeys; key++)
                if (branchFor[key] >= 0) branchFor[key] = entries[branchFor[key]];
            _altSwitches[switchIdx] = branchFor;
        }
    }

    private static int[]? BuildAltSwitchBranches(StartBits[] first, StartBits[] rest)
    {
        if (first.Length <= AltSwitchMinSkip) return null;
        var branchFor = new int[AltSwitchKeys];
        int maxSkips = 0;
        for (int key = 0; key < AltSwitchKeys; key++)
        {
            int c = key < 128 ? key : key == AltSwitchNonAscii ? 128 : -1;
            branchFor[key] = -1;
            for (int i = 0; ; i++)
            {
                if (i == first.Length - 1 || Admits(first[i], c))
                {
                    branchFor[key] = i;
                    break;
                }
                if (!Admits(rest[i + 1], c)) break;
            }
            if (branchFor[key] > maxSkips) maxSkips = branchFor[key];
        }
        return maxSkips >= AltSwitchMinSkip ? branchFor : null;

        static bool Admits(StartBits b, int c) => b.IsAny || b.CanStartWith(c);
    }

    private bool ContainsCalled(OnigNode node)
    {
        if (_called.Count == 0) return false;
        if (node is CaptureNode c && _called.Contains(c.Index)) return true;
        return node switch
        {
            SequenceNode s => s.Items.Any(ContainsCalled),
            AlternativeNode a => a.Branches.Any(ContainsCalled),
            QuantifierNode q => ContainsCalled(q.Body),
            CaptureNode cap => ContainsCalled(cap.Body),
            AtomicNode at => ContainsCalled(at.Body),
            LookaroundNode la => ContainsCalled(la.Body),
            CondRefNode cr => ContainsCalled(cr.YesBranch) || (cr.NoBranch is not null && ContainsCalled(cr.NoBranch)),
            CondExprNode ce => ContainsCalled(ce.Condition) || ContainsCalled(ce.YesBranch) || (ce.NoBranch is not null && ContainsCalled(ce.NoBranch)),
            _ => false,
        };
    }

    private void EmitQuantifier(QuantifierNode q, StartBits follow, OnigNode? nextNode)
    {
        var child = q.Body;
        int min = q.Min, max = q.Max;

        if (max == 0)
        {
            if (ContainsCalled(child))
            {
                AddOp(OpCode.Jump);
                int over = Here; Add(0);
                Emit(child, StartBits.Any, nextNode: null);
                _code[over] = Here;
            }
            return;
        }
        if (min == 1 && max == 1) { Emit(child, follow, nextNode); return; }

        // 0. DisjointAltLoop superinstruction (e.g. JSON string `([^"\\]|\\.)*`)
        if (TryMatchDisjointAltLoop(q, nextNode, out var dCc0, out var dB1First, out var dB1Second, out int dCapIndex))
        {
            AddOp(OpCode.DisjointAltLoop, AddCharClass(dCc0!), AddCharClass(dB1First!), AddCharClass(dB1Second!), min, dCapIndex);
            return;
        }

        // 1. Single-character / CharClass SIMD Run superinstructions!
        if (TryExtractLoopItem(child, out int itemKind, out int itemArg, out var bmpCc))
        {
            var mode = q.QuantifierType;
            if (mode == QuantifierType.Greedy && !follow.Empty && OnigAnalyzer.ComputeFollowBits(child).DisjointUnits(follow))
                mode = QuantifierType.Possessive;

            if (bmpCc is not null)
            {
                int ccIdx = AddCharClass(bmpCc);
                if (mode == QuantifierType.Possessive)
                {
                    AddOp(OpCode.AtomicLoopBmp, ccIdx, min, max);
                    return;
                }
                if (mode == QuantifierType.Greedy)
                {
                    if (max == int.MaxValue && TryGetRequiredNextChar(nextNode, out char stopCh))
                    {
                        AddOp(OpCode.GreedyLoopUntilChar, ccIdx, min, max, stopCh);
                        return;
                    }
                    AddOp(OpCode.GreedyLoopBmp, ccIdx, min, max, AddBits(follow));
                    return;
                }
                if (TryGetRequiredNextChar(nextNode, out char lazyStop))
                {
                    AddOp(OpCode.LazyLoopUntilChar, ccIdx, min, max, lazyStop);
                    return;
                }
                AddOp(OpCode.LazyLoopBmp, ccIdx, min, max);
                return;
            }

            if (mode == QuantifierType.Possessive)
            {
                AddOp(OpCode.AtomicLoopGeneral, itemKind, itemArg, min, max);
                return;
            }
            if (mode == QuantifierType.Greedy)
            {
                AddOp(OpCode.GreedyLoopGeneral, itemKind, itemArg, min, max, AddBits(follow));
                return;
            }
            AddOp(OpCode.LazyLoopGeneral, itemKind, itemArg, min, max);
            return;
        }

        // 2. General body loop
        var bodyFollow = OnigAnalyzer.ComputeBits(child).Union(follow) with { Empty = follow.Empty, End = follow.End };
        if (q.QuantifierType == QuantifierType.Possessive)
        {
            int id = _ids++;
            AddOp(OpCode.AtomicStart, id);
            EmitGeneralLoop(child, min, max, lazy: false, StartBits.Any);
            AddOp(OpCode.AtomicEnd, id);
            return;
        }

        EmitGeneralLoop(child, min, max, q.QuantifierType == QuantifierType.NonGreedy, bodyFollow);
    }

    private void EmitGeneralLoop(OnigNode child, int min, int max, bool lazy, StartBits follow)
    {
        var childBits = OnigAnalyzer.ComputeBits(child);
        bool nullable = child.MinLength == 0;

        // Unroll simple small non-nullable loops within cumulative unroll budget
        if (!nullable && min <= 2 && (max == int.MaxValue || max == min + 1 || (min == 0 && max == 1))
            && IsSimpleBody(child, 32, out int cost) && cost * Math.Max(1, min) <= _unrollBudget)
        {
            _unrollBudget -= cost * Math.Max(1, min);
            for (int i = 0; i < min; i++)
                Emit(child, follow, nextNode: null);

            if (max == int.MaxValue)
            {
                int head = Here;
                if (lazy)
                    AddOp(OpCode.SplitLazy, head + 3, 0);
                else
                    AddOp(OpCode.Alt, head + 5, 0, AddBits(childBits), -1);
                Emit(child, follow, nextNode: null);
                AddOp(OpCode.JumpBack, head);
                _code[head + 2] = Here;
                return;
            }

            if (max == min) return;

            int at = Here;
            if (lazy)
                AddOp(OpCode.SplitLazy, at + 3, 0);
            else
                AddOp(OpCode.Alt, at + 5, 0, AddBits(childBits), -1);
            Emit(child, follow, nextNode: null);
            _code[at + 2] = Here;
            return;
        }

        int r = _loops++;
        if (min > 1 || (max != int.MaxValue && !(min == 0 && max == 1)) || nullable)
            _stateLoops.Add(Here);

        // Oniguruma EMPTY_CHECK_END_MEMST: only captures referenced by a backreference outside the body keep empty iterations alive!
        int[] groups = nullable
            ? GroupsIn(child).Where(g => _backrefs.Any(b => Array.IndexOf(b.CaptureIndices, g) >= 0 && !ContainsNode(child, b))).ToArray()
            : [];
        int groupsIndex = -1;
        int snapshot = 0;
        if (groups.Length > 0)
        {
            groupsIndex = _loopGroups.Count;
            _loopGroups.Add(groups);
            snapshot = _snapshots;
            _snapshots += 2 * groups.Length;
        }

        AddOp(OpCode.LoopInit, r);
        int loopHead = Here;
        AddOp(OpCode.LoopHead, r, min, max, lazy ? 1 : 0);
        int exitAt = Here; Add(0);
        Add(AddBits(childBits));
        AddOp(OpCode.LoopEnter, r, snapshot, groupsIndex);
        Emit(child, follow, nextNode: null);
        AddOp(OpCode.LoopTail, r, loopHead);
        int tailExit = Here; Add(0);
        Add(snapshot); Add(groupsIndex);
        _code[exitAt] = Here;
        _code[tailExit] = Here;
    }

    private bool TryExtractLoopItem(OnigNode node, out int itemKind, out int itemArg, out SimdScanners.CompiledCharClass? bmpCc)
    {
        itemKind = -1; itemArg = 0; bmpCc = null;
        switch (node)
        {
            case CharClassNode cc:
                if (cc.IsEmpty) return false;
                if (cc.IsAnyChar)
                {
                    itemKind = cc.IsDotAll ? LoopItemKind.Any : LoopItemKind.AnyNL;
                    return true;
                }
                var comp = cc.GetCompiled();
                if (comp.CanStepBmpFast)
                {
                    itemKind = LoopItemKind.CharClassBmp;
                    itemArg = AddCharClass(comp);
                    bmpCc = comp;
                    return true;
                }
                itemKind = LoopItemKind.CharClass;
                itemArg = AddCharClass(comp);
                return true;

            case AtomNode a when a.SingleCodePoint >= 0:
                int cp = a.SingleCodePoint;
                if (!a.IgnoreCase)
                {
                    if (cp <= 0xFFFF && !char.IsSurrogate((char)cp))
                    {
                        bmpCc = SimdScanners.CompiledCharClass.GetOrCreate([new(cp, cp)], negated: false);
                        itemKind = LoopItemKind.CharClassBmp;
                        itemArg = AddCharClass(bmpCc);
                        return true;
                    }
                    itemKind = LoopItemKind.Char;
                    itemArg = cp;
                    return true;
                }
                else
                {
                    var eq = OnigUnicode.CaseClass(cp);
                    var list = new List<CodePointRange>(eq.Length);
                    for (int i = 0; i < eq.Length; i++) list.Add(new CodePointRange(eq[i], eq[i]));
                    var compIc = SimdScanners.CompiledCharClass.GetOrCreate(CodePointRangeOps.Normalize(list), negated: false);
                    if (compIc.CanStepBmpFast)
                    {
                        bmpCc = compIc;
                        itemKind = LoopItemKind.CharClassBmp;
                        itemArg = AddCharClass(compIc);
                        return true;
                    }
                    itemKind = LoopItemKind.CharClass;
                    itemArg = AddCharClass(compIc);
                    return true;
                }

            default:
                return false;
        }
    }

    private static bool TryGetRequiredNextChar(OnigNode? nextNode, out char ch)
    {
        ch = '\0';
        while (nextNode is CaptureNode c) nextNode = c.Body;
        if (nextNode is SequenceNode s && s.Items.Length > 0)
            return TryGetRequiredNextChar(s.Items[0], out ch);
        if (nextNode is AtomNode a && !a.IgnoreCase && !a.HasSurrogate && a.Text.Length > 0)
        {
            ch = a.Text[0];
            return true;
        }
        return false;
    }

    private static bool TryMatchDisjointAltLoop(
        QuantifierNode q,
        OnigNode? nextNode,
        out SimdScanners.CompiledCharClass? cc0,
        out SimdScanners.CompiledCharClass? b1First,
        out SimdScanners.CompiledCharClass? b1Second,
        out int capIndex)
    {
        cc0 = null; b1First = null; b1Second = null; capIndex = 0;
        if (q.Max != int.MaxValue || q.QuantifierType == QuantifierType.NonGreedy || q.Min > 1) return false;

        var body = q.Body;
        if (body is CaptureNode cap) { capIndex = cap.Index; body = cap.Body; }
        else if (q.CaptureStart > 0) return false;

        if (body is not AlternativeNode alt || alt.Branches.Length != 2) return false;
        cc0 = ExtractFastBmpClass(alt.Branches[0]);
        if (cc0 is null) return false;

        if (alt.Branches[1] is not SequenceNode b1Seq || b1Seq.Items.Length != 2) return false;
        b1First = ExtractFastBmpClass(b1Seq.Items[0]);
        b1Second = ExtractFastBmpClass(b1Seq.Items[1]);
        if (b1First is null || b1Second is null) return false;

        if (!CodePointRangeOps.AreDisjoint(cc0.Ranges, b1First.Ranges)) return false;

        if (nextNode is not null)
        {
            var nextCc = ExtractFastBmpClass(nextNode is SequenceNode ns && ns.Items.Length > 0 ? ns.Items[0] : nextNode);
            if (nextCc is null) return false;
            if (!CodePointRangeOps.AreDisjoint(cc0.Ranges, nextCc.Ranges)
                || !CodePointRangeOps.AreDisjoint(b1First.Ranges, nextCc.Ranges))
                return false;
        }
        return true;
    }

    private static SimdScanners.CompiledCharClass? ExtractFastBmpClass(OnigNode node)
    {
        if (node is CharClassNode cc && !cc.IsEmpty && cc.GetCompiled().CanStepBmpFast)
            return cc.GetCompiled();
        if (node is AtomNode a && a.Text.Length == 1 && !a.HasSurrogate)
        {
            if (!a.IgnoreCase)
                return SimdScanners.CompiledCharClass.GetOrCreate([new(a.Text[0], a.Text[0])], negated: false);
            var eq = OnigUnicode.CaseClass(a.Text[0]);
            var list = new List<CodePointRange>(eq.Length);
            for (int i = 0; i < eq.Length; i++) list.Add(new CodePointRange(eq[i], eq[i]));
            var comp = SimdScanners.CompiledCharClass.GetOrCreate(CodePointRangeOps.Normalize(list), negated: false);
            return comp.CanStepBmpFast ? comp : null;
        }
        return null;
    }

    // ---- Lookarounds (with GregsEx's exact Oniguruma lookbehind division, AssertSet, and AssertLiteralTable!) ----

    private void EmitLookaround(LookaroundNode la, StartBits follow)
    {
        int negative = la.IsPositive ? 0 : 1;
        bool behind = la.IsLookbehind;
        var body = la.Body;

        if (body is AlternativeNode alt0 && !ContainsCaptureOrSideEffect(body) && WithoutSpelledFolds(alt0.Branches, behind) is { } kept)
        {
            OnigNode reduced = kept.Count == 1 ? kept[0] : new AlternativeNode(kept.ToArray(), body.Offset, body.SourceLength);
            EmitLookaround(new LookaroundNode(reduced, la.IsPositive, behind, la.Offset, la.SourceLength), follow);
            return;
        }

        OnigNode[] branches = body is AlternativeNode alt ? alt.Branches : [body];
        if (branches.Length > 1 && TryUnitsAndEdges(branches, behind, out var unitRanges, out int edges))
        {
            var cc = SimdScanners.CompiledCharClass.GetOrCreate(unitRanges, negated: false);
            AddOp(OpCode.AssertSet, negative, behind ? 1 : 0, AddCharClass(cc), edges);
            return;
        }

        if (!ContainsCaptureOrSideEffect(body))
        {
            var entries = new List<(string, byte)>();
            var others = new List<OnigNode>();
            for (int i = 0; i < branches.Length; i++)
            {
                if (TryLiteralEntry(branches[i], out var entry)) entries.Add(entry);
                else others.Add(branches[i]);
            }

            if (entries.Count >= 2 || (entries.Count == 1 && entries[0].Item2 != 0))
            {
                int tableIdx = _literalTables.Count;
                _literalTables.Add(new OnigLiteralTable(entries, behind));
                if (others.Count == 0)
                {
                    AddOp(OpCode.AssertLiteralTable, negative, behind ? 1 : 0, tableIdx);
                    return;
                }
                if (negative != 0)
                {
                    AddOp(OpCode.AssertLiteralTable, 1, behind ? 1 : 0, tableIdx);
                    for (int i = 0; i < others.Count; i++)
                        EmitLookaround(new LookaroundNode(others[i], isPositive: false, behind, la.Offset, la.SourceLength), follow);
                    return;
                }
                int at = Here;
                AddOp(OpCode.Alt, at + 5, 0, -1, -1);
                AddOp(OpCode.AssertLiteralTable, 0, behind ? 1 : 0, tableIdx);
                AddOp(OpCode.Jump);
                int jmp = Here; Add(0);
                _code[at + 2] = Here;
                var restLooks = new OnigNode[others.Count];
                for (int i = 0; i < others.Count; i++)
                    restLooks[i] = new LookaroundNode(others[i], isPositive: true, behind, la.Offset, la.SourceLength);
                Emit(restLooks.Length == 1 ? restLooks[0] : new AlternativeNode(restLooks, la.Offset, la.SourceLength), follow, nextNode: null);
                _code[jmp] = Here;
                return;
            }
        }

        // Negative lookaround over alternation: (?!A|B) -> (?!A)(?!B)
        // Positive lookbehind over unequal-length alternatives: (?<=ab|b) -> (?<=ab)|(?<=b) (Oniguruma exact!)
        if (body is AlternativeNode alt2 && (negative != 0 || (behind && !SameFixedLength(alt2.Branches))))
        {
            var split = new OnigNode[alt2.Branches.Length];
            for (int i = 0; i < alt2.Branches.Length; i++)
                split[i] = new LookaroundNode(alt2.Branches[i], la.IsPositive, behind, la.Offset, la.SourceLength);
            Emit(negative != 0 ? new SequenceNode(split, la.Offset, la.SourceLength) : new AlternativeNode(split, la.Offset, la.SourceLength), follow, nextNode: null);
            return;
        }

        // Single char / class lookaround -> inline AssertSet!
        if (TryExtractSingleItemRanges(body, out var singleRanges))
        {
            var cc = SimdScanners.CompiledCharClass.GetOrCreate(singleRanges, negated: false);
            AddOp(OpCode.AssertSet, negative, behind ? 1 : 0, AddCharClass(cc), 0);
            return;
        }

        // Plain case-sensitive literal lookaround -> inline AssertLiteral!
        if (body is AtomNode litAtom && !litAtom.IgnoreCase && litAtom.Text.Length > 0)
        {
            AddOp(OpCode.AssertLiteral, negative, behind ? 1 : 0, AddLiteral(litAtom.Text));
            return;
        }

        // General lookaround / variable-length lookbehind
        int id = _ids++;
        if (behind)
        {
            int minLen = body.MinLength;
            int maxLen = body.MaxLength == int.MaxValue ? -1 : body.MaxLength;
            AddOp(OpCode.BehindStart, negative, id);
            int cont = Here; Add(0);
            Add(minLen); Add(maxLen);
            Emit(body, StartBits.Any, nextNode: null);
            AddOp(OpCode.BehindEnd, negative, id);
            _code[cont] = Here;
        }
        else
        {
            AddOp(OpCode.LookStart, negative, id);
            int cont = Here; Add(0);
            Emit(body, StartBits.Any, nextNode: null);
            AddOp(OpCode.LookEnd, negative, id);
            _code[cont] = Here;
        }
    }

    private static List<OnigNode>? WithoutSpelledFolds(OnigNode[] branches, bool behind)
    {
        CodePointRange[]? set = null;
        for (int i = 0; i < branches.Length; i++)
        {
            if (branches[i] is CharClassNode { Negated: false } cc) { set = cc.Ranges; break; }
        }
        if (set is null) return null;

        List<OnigNode>? kept = null;
        for (int i = 0; i < branches.Length; i++)
        {
            var b = branches[i];
            AtomNode? edge = null;
            if (b is AtomNode a && a.Text.Length >= 2)
            {
                char ch = behind ? a.Text[a.Text.Length - 1] : a.Text[0];
                edge = new AtomNode(ch.ToString(), a.IgnoreCase);
            }
            else if (b is SequenceNode s && s.Items.Length > 0)
            {
                var endItem = behind ? s.Items[s.Items.Length - 1] : s.Items[0];
                if (endItem is AtomNode ea && ea.Text.Length > 0)
                {
                    char ch = behind ? ea.Text[ea.Text.Length - 1] : ea.Text[0];
                    edge = new AtomNode(ch.ToString(), ea.IgnoreCase);
                }
            }

            bool redundant = false;
            if (edge is not null && edge.SingleCodePoint >= 0)
            {
                int[] variants = edge.IgnoreCase ? OnigUnicode.CaseClass(edge.SingleCodePoint) : [edge.SingleCodePoint];
                redundant = true;
                for (int k = 0; k < variants.Length; k++)
                    if (!CodePointRangeOps.Contains(set, variants[k])) { redundant = false; break; }
            }

            if (redundant)
            {
                if (kept is null)
                {
                    kept = new List<OnigNode>(branches.Length);
                    for (int p = 0; p < i; p++) kept.Add(branches[p]);
                }
            }
            else kept?.Add(b);
        }
        return kept;
    }

    private static bool TryUnitsAndEdges(OnigNode[] branches, bool behind, out CodePointRange[] ranges, out int edges)
    {
        ranges = []; edges = 0;
        var list = new List<CodePointRange>(8);
        for (int i = 0; i < branches.Length; i++)
        {
            switch (branches[i])
            {
                case AtomNode a when a.SingleCodePoint >= 0:
                    if (a.IgnoreCase)
                    {
                        var eq = OnigUnicode.CaseClass(a.SingleCodePoint);
                        for (int k = 0; k < eq.Length; k++) list.Add(new CodePointRange(eq[k], eq[k]));
                    }
                    else list.Add(new CodePointRange(a.SingleCodePoint, a.SingleCodePoint));
                    break;
                case CharClassNode cc:
                    list.AddRange(cc.Ranges);
                    break;
                case AssertionNode a when behind && a.AssertionKind == OnigAssertionKind.BufferStart:
                    edges |= 1; break;
                case AssertionNode a when behind && a.AssertionKind == OnigAssertionKind.LineStart:
                    edges |= 3; break;
                case AssertionNode a when !behind && a.AssertionKind == OnigAssertionKind.BufferEnd:
                    edges |= 1; break;
                case AssertionNode a when !behind && a.AssertionKind == OnigAssertionKind.LineEnd:
                    edges |= 1; list.Add(new CodePointRange('\n', '\n')); break;
                default:
                    return false;
            }
        }
        ranges = CodePointRangeOps.Normalize(list);
        return true;
    }

    private static bool TryLiteralEntry(OnigNode branch, out (string Text, byte Anchors) entry)
    {
        entry = default;
        OnigNode[] items = branch is SequenceNode s ? s.Items : [branch];
        byte anchors = 0;
        int from = 0, to = items.Length;
        if (to > 0 && items[0] is AssertionNode { AssertionKind: OnigAssertionKind.LineStart })
        {
            anchors |= OnigLiteralTable.LineStartBefore;
            from = 1;
        }
        if (to > from && items[to - 1] is AssertionNode { AssertionKind: OnigAssertionKind.LineEnd })
        {
            anchors |= OnigLiteralTable.LineEndAfter;
            to--;
        }
        var sb = new StringBuilder();
        for (int i = from; i < to; i++)
        {
            if (items[i] is AtomNode a && !a.IgnoreCase) sb.Append(a.Text);
            else return false;
        }
        entry = (sb.ToString(), anchors);
        return true;
    }

    private static bool TryExtractSingleItemRanges(OnigNode node, out CodePointRange[] ranges)
    {
        ranges = [];
        if (node is CharClassNode cc && !cc.IsAnyChar) { ranges = cc.Ranges; return true; }
        if (node is AtomNode a && a.SingleCodePoint >= 0)
        {
            if (!a.IgnoreCase) { ranges = [new CodePointRange(a.SingleCodePoint, a.SingleCodePoint)]; return true; }
            var eq = OnigUnicode.CaseClass(a.SingleCodePoint);
            var list = new List<CodePointRange>(eq.Length);
            for (int i = 0; i < eq.Length; i++) list.Add(new CodePointRange(eq[i], eq[i]));
            ranges = CodePointRangeOps.Normalize(list);
            return true;
        }
        return false;
    }

    private static bool ContainsCaptureOrSideEffect(OnigNode node) => node switch
    {
        CaptureNode or CallNode or BackReferenceNode or KeepNode => true,
        SequenceNode s => s.Items.Any(ContainsCaptureOrSideEffect),
        AlternativeNode a => a.Branches.Any(ContainsCaptureOrSideEffect),
        QuantifierNode q => ContainsCaptureOrSideEffect(q.Body),
        AtomicNode at => ContainsCaptureOrSideEffect(at.Body),
        LookaroundNode la => ContainsCaptureOrSideEffect(la.Body),
        CondRefNode cr => ContainsCaptureOrSideEffect(cr.YesBranch) || (cr.NoBranch is not null && ContainsCaptureOrSideEffect(cr.NoBranch)),
        CondExprNode ce => ContainsCaptureOrSideEffect(ce.Condition) || ContainsCaptureOrSideEffect(ce.YesBranch) || (ce.NoBranch is not null && ContainsCaptureOrSideEffect(ce.NoBranch)),
        _ => false,
    };

    private static bool SameFixedLength(OnigNode[] branches)
    {
        int min = branches[0].MinLength, max = branches[0].MaxLength;
        if (min != max) return false;
        for (int i = 1; i < branches.Length; i++)
            if (branches[i].MinLength != min || branches[i].MaxLength != max) return false;
        return true;
    }

    private static bool IsSimpleBody(OnigNode node, int budget, out int count)
    {
        count = 0;
        return Visit(node, budget, ref count);
        static bool Visit(OnigNode n, int limit, ref int c)
        {
            if (++c > limit || n is QuantifierNode or AlternativeNode) return false;
            switch (n)
            {
                case SequenceNode s:
                    for (int i = 0; i < s.Items.Length; i++)
                        if (!Visit(s.Items[i], limit, ref c)) return false;
                    return true;
                case CaptureNode cap: return Visit(cap.Body, limit, ref c);
                case AtomicNode at: return Visit(at.Body, limit, ref c);
                case LookaroundNode la: return Visit(la.Body, limit, ref c);
                default: return true;
            }
        }
    }

    // ---- Failure Memo Slots (exact GregsEx soundness rules!) ----

    private static short[]? ComputeMemoSlots(List<int> code, HashSet<int> called, List<int> stateLoops, out int slotCount)
    {
        slotCount = 0;
        var inside = new bool[code.Count];
        int depth = 0;
        for (int pc = 0; pc < code.Count;)
        {
            var op = (OpCode)code[pc];
            if (op == OpCode.SaveOpen && called.Contains(code[pc + 1])) depth++;
            inside[pc] = depth > 0;
            if (op is OpCode.AtomicStart or OpCode.LookStart or OpCode.BehindStart) depth++;
            else if (op is OpCode.RetIfCalled or OpCode.AtomicEnd or OpCode.LookEnd or OpCode.BehindEnd) depth--;

            int width = OpWidth(op);
            if (width == 0 || depth < 0) return null;
            pc += width;
        }
        if (depth != 0) return null;

        for (int i = 0; i < stateLoops.Count; i++)
            if (!inside[stateLoops[i]]) return null;

        var slots = new int[code.Count];
        for (int i = 0; i < slots.Length; i++) slots[i] = -1;
        int count = 0;
        for (int pc = 0; pc < code.Count;)
        {
            var op = (OpCode)code[pc];
            switch (op)
            {
                case OpCode.Split: Mark(code[pc + 2]); break;
                case OpCode.SplitLazy: Mark(code[pc + 1]); break;
                case OpCode.Alt: Mark(pc + 5); Mark(code[pc + 2]); break;
                case OpCode.GreedyLoopBmp: Mark(pc + 5); break;
                case OpCode.LazyLoopBmp: Mark(pc + 4); break;
                case OpCode.GreedyLoopUntilChar: Mark(pc + 5); break;
                case OpCode.LazyLoopUntilChar: Mark(pc + 5); break;
                case OpCode.GreedyLoopGeneral: Mark(pc + 6); break;
                case OpCode.LazyLoopGeneral: Mark(pc + 5); break;
                case OpCode.LoopHead: Mark(pc + 7); Mark(code[pc + 5]); break;
            }
            pc += OpWidth(op);
        }

        if (count == 0 || count > short.MaxValue) return null;
        slotCount = count;
        var narrow = new short[slots.Length];
        for (int i = 0; i < slots.Length; i++) narrow[i] = (short)slots[i];
        return narrow;

        void Mark(int target)
        {
            if ((uint)target < (uint)inside.Length && !inside[target] && slots[target] < 0)
                slots[target] = count++;
        }
    }

    private static int OpWidth(OpCode op) => op switch
    {
        OpCode.Success or OpCode.Fail or OpCode.MatchAnyNL or OpCode.MatchAny or OpCode.Keep => 1,
        OpCode.Jump or OpCode.JumpBack or OpCode.AltSwitch or OpCode.MatchChar or OpCode.MatchLiteral
            or OpCode.MatchLiteralAsciiIC or OpCode.MatchLiteralUnicodeIC or OpCode.MatchCharClassBmp
            or OpCode.MatchCharClass or OpCode.Assert or OpCode.SaveOpen or OpCode.SaveClose
            or OpCode.RetIfCalled or OpCode.LoopInit or OpCode.AtomicStart or OpCode.AtomicEnd => 2,
        OpCode.Split or OpCode.SplitLazy or OpCode.MatchCharIC2 or OpCode.Call or OpCode.LookEnd or OpCode.BehindEnd => 3,
        OpCode.AtomicLoopBmp or OpCode.LazyLoopBmp or OpCode.AssertLiteral or OpCode.AssertLiteralTable
            or OpCode.LoopEnter or OpCode.LookStart => 4,
        OpCode.Alt or OpCode.GreedyLoopBmp or OpCode.GreedyLoopUntilChar or OpCode.LazyLoopUntilChar
            or OpCode.AtomicLoopGeneral or OpCode.LazyLoopGeneral or OpCode.AssertSet => 5,
        OpCode.GreedyLoopGeneral or OpCode.DisjointAltLoop or OpCode.LoopTail or OpCode.BehindStart => 6,
        OpCode.LoopHead => 7,
        _ => 0, // BackRef, CondRef, CondStart, CondEnd, Absent disable memo
    };

    private static SimdScanners.CompiledCharClass? BuildBackClass(StartBits bits)
    {
        if (bits.Empty) return null;
        var ranges = new List<CodePointRange>(16);
        int runStart = -1;
        for (int c = 0; c < 128; c++)
        {
            bool set = bits.CanStartWith(c);
            if (set && runStart < 0) runStart = c;
            else if (!set && runStart >= 0) { ranges.Add(new CodePointRange(runStart, c - 1)); runStart = -1; }
        }
        if (bits.NonAscii)
        {
            if (runStart >= 0) ranges.Add(new CodePointRange(runStart, CodePointRangeOps.MaxUnicode));
            else ranges.Add(new CodePointRange(128, CodePointRangeOps.MaxUnicode));
        }
        else if (runStart >= 0) ranges.Add(new CodePointRange(runStart, 127));
        return SimdScanners.CompiledCharClass.GetOrCreate(ranges.ToArray(), negated: bits.NonAscii);
    }
}
