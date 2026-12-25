using System.Diagnostics;
using Onisha.Bytecode;
using Onisha.Unicode;
using Xunit;

namespace Onisha.Tests;

/// <summary>
/// Ports GregsEx's ApiTests, MultiFoldTests, AltSwitchTests, LeadingRunTests, MemoTests, and PrecededTests.
/// </summary>
[Collection("GlobalCacheAndDynamicCode")]
public class ApiAndSemanticsTests
{
    private static OnigRegex Pattern(string source, OnigPatternOptions patOpts = OnigPatternOptions.CaptureGroup, OnigOptions? opts = null)
        => new(source, patOpts, opts ?? OnigOptions.TextMate);

    private static (OnigSearchStatus Status, OnigCapture[] Groups) Find(
        string source, string input, int startAt = 0, OnigPatternOptions patOpts = OnigPatternOptions.CaptureGroup)
    {
        var regex = Pattern(source, patOpts);
        var groups = new OnigCapture[regex.GroupCount];
        var status = regex.CreateWorkspace().FindCaptures(input.AsSpan(), startAt, groups, out _);
        return (status, groups);
    }

    // ---- ApiTests ----

    [Fact]
    public void InvalidPatternOptionsThrow()
    {
        Assert.Throws<ArgumentException>(() => new OnigRegex("a", OnigPatternOptions.CaptureGroup | OnigPatternOptions.DontCaptureGroup));
        Assert.Throws<ArgumentOutOfRangeException>(() => new OnigRegex("a", (OnigPatternOptions)64));
    }

    [Theory]
    [InlineData("(a", OnigDiagnosticCode.InvalidSyntax, 0)]
    [InlineData("a)", OnigDiagnosticCode.InvalidSyntax, 1)]
    [InlineData("*a", OnigDiagnosticCode.InvalidSyntax, 0)]
    [InlineData("[z-a]", OnigDiagnosticCode.InvalidSyntax, 1)]
    [InlineData("\\k<missing>", OnigDiagnosticCode.InvalidSyntax, 0)]
    [InlineData("\\p{Nope}", OnigDiagnosticCode.InvalidSyntax, 0)]
    [InlineData("(?<n>a|\\g<n>b)", OnigDiagnosticCode.InvalidSyntax, 0)]
    [InlineData("(?{code})", OnigDiagnosticCode.UnsupportedFeature, 0)]
    [InlineData("(?~|a|b)", OnigDiagnosticCode.UnsupportedFeature, 0)]
    public void DiagnosticsLocateTheProblem(string source, OnigDiagnosticCode code, int offset)
    {
        Assert.False(OnigRegex.TryCreate(source, OnigPatternOptions.CaptureGroup, OnigOptions.TextMate, out var regex, out var diagnostic));
        Assert.Null(regex);
        Assert.Equal(code, diagnostic.Code);
        Assert.Equal(offset, diagnostic.Offset);
        Assert.Throws<OnigSyntaxException>(() => new OnigRegex(source, OnigPatternOptions.CaptureGroup));
    }

    [Theory]
    [InlineData("[^\\x{00}-\\x{7F}]", " ", false)]
    [InlineData("[a[^\\x{00}-\\x{7F}]]", " ", false)]
    [InlineData("[a[^\\x{00}-\\x{7F}]]", "é", true)]
    [InlineData("[a[^\\x{00}-b]]", "b", false)]
    [InlineData("[a[^\\x{00}-b]]", "c", true)]
    [InlineData("[a[^\\x{00}]]", "\0", false)]
    [InlineData("[a[^\\x{00}]]", "x", true)]
    [InlineData("[[-\\w][^\\x{00}-\\x{7F}]]", " ", false)]
    [InlineData("[[-\\w][^\\x{00}-\\x{7F}]]", "-", true)]
    [InlineData("[a-z&&[^\\x{00}-c]]", "c", false)]
    [InlineData("[a-z&&[^\\x{00}-c]]", "d", true)]
    public void NestedNegatedClassHoldingNulIsItsComplement(string source, string input, bool expected)
    {
        foreach (var opts in new[] { OnigOptions.Interpreted, OnigOptions.Compiled, OnigOptions.TextMate })
        {
            Assert.Equal(expected, Pattern(source, OnigPatternOptions.CaptureGroup, opts).IsMatch(input));
        }
    }

    [Fact]
    public void LimitsAreDiagnosed()
    {
        var opts = new OnigOptions { MaxPatternLength = 16, MaxNestingDepth = 2, MaxCaptureGroups = 2, UseCache = false };
        Assert.False(OnigRegex.TryCreate("abcdefghijklmnopq", OnigPatternOptions.None, opts, out _, out var d));
        Assert.Equal(OnigDiagnosticCode.PatternLimitExceeded, d.Code);
        Assert.False(OnigRegex.TryCreate("(?:(?:a))", OnigPatternOptions.None, opts, out _, out d));
        Assert.Equal(OnigDiagnosticCode.NestingLimitExceeded, d.Code);
        Assert.False(OnigRegex.TryCreate("()()", OnigPatternOptions.None, opts, out _, out d));
        Assert.Equal(OnigDiagnosticCode.CaptureLimitExceeded, d.Code);
    }

    [Fact]
    public void CapturesReportParticipation()
    {
        var (status, groups) = Find("(a)|(b)", "xb");
        Assert.Equal(OnigSearchStatus.Match, status);
        Assert.Equal(new OnigCapture(true, 1, 1), groups[0]);
        Assert.False(groups[1].Participated);
        Assert.Equal(new OnigCapture(true, 1, 1), groups[2]);
    }

    [Fact]
    public void NamedGroupsAndCaptureOptions()
    {
        var plain = Pattern("(a)(?<n>b)(c)", OnigPatternOptions.None);
        Assert.Equal(2, plain.GroupCount);
        Assert.Equal("n", plain.GetGroupName(1));
        Assert.Equal([1], plain.GetGroupNumbers("n").ToArray());
        Assert.False(OnigRegex.TryCreate("(a)(?<n>b)\\1", OnigPatternOptions.None, out _, out _));

        var textMate = Pattern("(a)(?<n>b)(c)", OnigPatternOptions.CaptureGroup);
        Assert.Equal(4, textMate.GroupCount);
        Assert.Equal([2], textMate.GetGroupNumbers("n").ToArray());

        var none = Pattern("(a)(b)", OnigPatternOptions.DontCaptureGroup);
        Assert.Equal(1, none.GroupCount);
    }

    [Fact]
    public void StartOffsetDoesNotHideLookBehindOrMoveBufferAnchors()
    {
        Assert.Equal(OnigSearchStatus.Match, Find("(?<=a)b", "ab", 1).Status);
        Assert.Equal(OnigSearchStatus.NoMatch, Find("\\Ab", "ab", 1).Status);
        var (status, groups) = Find("\\Gb", "abb", 1);
        Assert.Equal(OnigSearchStatus.Match, status);
        Assert.Equal(1, groups[0].Index);
        Assert.Equal(OnigSearchStatus.NoMatch, Find("\\Gb", "acb", 1).Status);
    }

    [Fact]
    public void LookBehindBodiesStopAtTheirPosition()
    {
        var (status, groups) = Find("(?<=(?:^while)[\\t ]*+)", "while x");
        Assert.Equal(OnigSearchStatus.Match, status);
        Assert.Equal(new OnigCapture(true, 5, 0), groups[0]);
    }

    [Fact]
    public void LineAnchorsFollowOniguruma()
    {
        Assert.Equal(new OnigCapture(true, 1, 0), Find("$", "a\nb").Groups[0]);
        Assert.Equal(new OnigCapture(true, 2, 0), Find("^b", "a\nb").Groups[0] with { Length = 0 });
        Assert.Equal(OnigSearchStatus.NoMatch, Find("\\n^", "a\n").Status);
        Assert.Equal(new OnigCapture(true, 1, 0), Find("\\Z", "a\n").Groups[0]);
    }

    [Fact]
    public void UnicodeClassesUseOnigurumaData()
    {
        Assert.Equal(new OnigCapture(true, 0, 5), Find("\\w+", "héllo world").Groups[0]);
        Assert.Equal(new OnigCapture(true, 4, 3), Find("\\p{Greek}+", "abc αβγ").Groups[0]);
        Assert.Equal(new OnigCapture(true, 0, 3), Find("\\h+", "0aFg").Groups[0]);
        Assert.Equal(new OnigCapture(true, 0, 7), Find("(?i)straße", "STRASSE").Groups[0]);
        Assert.Equal(new OnigCapture(true, 0, 2), Find("\\X", "e\u0301x").Groups[0]);
    }

    [Fact]
    public void BacktrackingWorkIsBounded()
    {
        var opts = new OnigOptions { ExecutionMode = OnigExecutionMode.Interpreted, MaxWork = 10_000, UseCache = false };
        var regex = Pattern("(a+)+\\1b", OnigPatternOptions.None, opts);
        var workspace = regex.CreateWorkspace();
        Assert.Equal(OnigSearchStatus.LimitExceeded, workspace.Find((new string('a', 30) + "c").AsSpan(), 0, out _));
        Assert.True(workspace.LastWork > 10_000);
    }

    [Fact]
    public void ShortDestinationsAndOffsetsAreRejected()
    {
        var regex = Pattern("(a)(b)");
        var workspace = regex.CreateWorkspace();
        Assert.Equal(OnigSearchStatus.DestinationTooSmall, workspace.FindCaptures("ab".AsSpan(), 0, new OnigCapture[2], out int count));
        Assert.Equal(0, count);
        Assert.Throws<ArgumentOutOfRangeException>(() => workspace.Find("ab".AsSpan(), 3, out _));
    }

#if !NETFRAMEWORK
    [Fact]
    public void WarmSearchesDoNotAllocate()
    {
        foreach (var modeOpts in new[] { OnigOptions.Interpreted, OnigOptions.Compiled, OnigOptions.TextMate })
        {
            var regex = Pattern("(?<![_$[:alnum:]])(?:(?<=\\.\\.\\.)|(?<!\\.))(export|declare)\\s+([_$[:alpha:]][_$[:alnum:]]*)(?=\\s*[(<])", OnigPatternOptions.CaptureGroup, modeOpts);
            var workspace = regex.CreateWorkspace();
            var groups = new OnigCapture[regex.GroupCount];
            const string input = "  export function foo(a, b) { return a + b; }  export declare bar<T>()";
            for (int i = 0; i < 100; i++)
                workspace.FindCaptures(input.AsSpan(), i % 20, groups, out _);

            int matches = 0;
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 100; i++)
                matches += workspace.FindCaptures(input.AsSpan(), i % 20, groups, out _) == OnigSearchStatus.Match ? 1 : 0;
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.Equal(100, matches);
            Assert.Equal(0, allocated);
        }
    }
#endif

    [Fact]
    public void StackedQuantifiersCompileInLinearTime()
    {
        var stars = Pattern("a" + new string('*', 60_000), OnigPatternOptions.None, OnigOptions.TextMate);
        Assert.True(stars.IsMatch("aaa"));

        var ranges = string.Concat(Enumerable.Repeat("{1,2}", 1_000));
        Assert.False(OnigRegex.TryCreate("a" + ranges, OnigPatternOptions.None, OnigOptions.Default, out _, out var d));
        Assert.Equal(OnigDiagnosticCode.NestingLimitExceeded, d.Code);

        var deep = new OnigOptions { MaxNestingDepth = 4096, UseCache = false };
        var nested = Pattern("a" + string.Concat(Enumerable.Repeat("{1,2}", 200)), OnigPatternOptions.None, deep);
        Assert.True(nested.IsMatch("a"));

        var unlimited = new OnigOptions { MaxPatternLength = 1 << 20, MaxNestingDepth = 1_000_000, MaxCaptureGroups = 1_000_000, UseCache = false };
        var deeper = Pattern("a" + string.Concat(Enumerable.Repeat("{1,2}", 4_000)), OnigPatternOptions.None, unlimited);
        Assert.True(deeper.IsMatch("a"));
    }

    [Fact]
    public void TextMatePresetHandlesLargeAlternations()
    {
        var platforms = "\\b(?:" + string.Join("|", Enumerable.Range(0, 30_000).Select(i => "platform" + i)) + ")\\b";
        Assert.True(platforms.Length > OnigOptions.DefaultMaxPatternLength);
        Assert.False(OnigRegex.TryCreate(platforms, OnigPatternOptions.CaptureGroup, OnigOptions.Default, out _, out var d));
        Assert.Equal(OnigDiagnosticCode.PatternLimitExceeded, d.Code);

        var regex = Pattern(platforms, OnigPatternOptions.CaptureGroup, OnigOptions.TextMate);
        Assert.Equal(OnigSearchStatus.Match, regex.CreateWorkspace().Find("on platform29999 only".AsSpan(), 0, out var span));
        Assert.Equal(new OnigMatchSpan(3, 13), span);
    }

    [Fact]
    public void MultiCodePointFoldsExpandLinearly()
    {
        var regex = Pattern("(?i)" + new string('s', 50));
        Assert.True(regex.IsMatch(string.Concat(Enumerable.Repeat("\u00DF", 25))));
        Assert.True(regex.IsMatch(new string('S', 50)));
    }

    [Fact]
    public void CancellationAndTimeoutsStopSearches()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var workspace = Pattern("a").CreateWorkspace();
        var cancelOpts = new OnigMatchOptions { CancellationToken = cts.Token };
        Assert.Equal(OnigSearchStatus.Cancelled, workspace.Find("a".AsSpan(), 0, out _, cancelOpts));
        Assert.Equal(OnigSearchStatus.Cancelled, workspace.Find("".AsSpan(), 0, out _, cancelOpts));
        Assert.Equal(OnigSearchStatus.Match, workspace.Find("a".AsSpan(), 0, out _));

        var slowOpts = new OnigOptions { ExecutionMode = OnigExecutionMode.Interpreted, MaxWork = 0, UseCache = false };
        var slow = Pattern(@"^(a+)+\1$", OnigPatternOptions.None, slowOpts).CreateWorkspace();
        var input = new string('a', 35) + "b";
        var sw = Stopwatch.StartNew();
        Assert.Equal(OnigSearchStatus.TimedOut, slow.Find(input.AsSpan(), 0, out _, new OnigMatchOptions { Timeout = TimeSpan.FromMilliseconds(20) }));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), sw.Elapsed.ToString());
        Assert.Equal(OnigSearchStatus.Match, slow.Find("aa".AsSpan(), 0, out _, new OnigMatchOptions { Timeout = TimeSpan.FromMilliseconds(200) }));
    }

    // ---- MultiFoldTests ----

    [Fact]
    public void MultiFoldLookupsAgreeWithTable()
    {
        var table = OnigUnicode.MultiFolds.ToArray();
        var points = new SortedSet<int>(Enumerable.Range(0, 0x10000)) { 0x10FFFF };
        foreach (var (fold, members) in table)
            foreach (var cp in fold.Concat(members))
                for (int plane = 1; plane <= 16; plane++)
                    points.Add(cp | (plane << 16));

        foreach (int cp in points)
        {
            var starting = table.Where(e => e.Fold[0] == cp).Select(Spell).ToArray();
            Assert.Equal(starting, OnigUnicode.MultiFoldsStartingWith(cp).ToArray().Select(Spell));

            var holding = table.Where(e => Array.IndexOf(e.Members, cp) >= 0).Select(Spell).FirstOrDefault();
            var found = OnigUnicode.MultiFoldOf(cp);
            Assert.Equal(holding, found is { } entry ? Spell(entry) : null);
        }

        static string Spell((int[] Fold, int[] Members) entry)
            => string.Join(",", entry.Fold) + ":" + string.Join(",", entry.Members);
    }

    [Theory]
    [InlineData("(?i)\\ASS\\z", "ß", true)]
    [InlineData("(?i)\\AFFI\\z", "ﬃ", true)]
    [InlineData("(?i)\\AStRaSSe\\z", "straße", true)]
    [InlineData("(?i)\\Aﬃ\\z", "FFI", true)]
    [InlineData("(?i)\\Aǰ\\z", "J\u030C", true)]
    [InlineData("(?i)\\Aselect\\z", "SeLeCt", true)]
    [InlineData("(?i)\\A\U0001FB00\\z", "ff", false)]
    [InlineData("(?i)\\A\U0001FB00\\z", "\U0001FB00", true)]
    public void IgnoreCaseRunsMatchThroughMultiCodePointFolds(string pattern, string input, bool matches)
    {
        foreach (var opts in new[] { OnigOptions.Interpreted, OnigOptions.Compiled, OnigOptions.TextMate })
            Assert.Equal(matches, Pattern(pattern, OnigPatternOptions.CaptureGroup, opts).IsMatch(input));
    }

    // ---- AltSwitchTests ----

    private static readonly string[] Nine = ["a1", "b1", "c1", "d1", "e1", "f1", "g1", "h1", "#x"];

    public static TheoryData<string, string[], string> AltSwitchCases => new()
    {
        { "({0})", ["select", "insert", "update", "delete", "from", "where", "set", "sets", "union", "order", "#x"], "x update sets; from where SELECT ordering #x" },
        { "({0})", ["(?i:\\bstrasse\\b)", "(?i:affine)", "(?i:offset)", "(?i:class)", "(?i:file)", "(?i:boss)", "(?i:list)", "(?i:fist)", "#x"], "Straße AFFINE oﬃce BOSS fiſt LIST Class #x" },
        { "({0})", ["alpha", "beta", "gamma", "delta", "zeta", "é+", "ω", "^z", "#x", "[\\s\\S]q", "$", "(?:)"], "zeta beta\néé ω gamma #x" },
        { "({0})", ["(a)b", "(c)d", "(e)f", "(g)h", "(i)j", "(k)(?:l|m|n|o|p|q|r|s|t|u)", "(u)v\\1", "(w)x", "#x"], "ab cd kq ku uvu uvx wx gh #x" },
        { "({0})", ["(?<=k)a", "(?<=z)b", "c(?=d)", "e+?f", "g++h", "i*j", "(?=m)mn", "o{2,3}", "#x"], "kazbcdeeefgggghiijmnooo#x" },
        { "({0})", ["\\Ga", "\\Gb", "c", "d", "\\Ge", "f", "g", "h", "#x"], "abcdefgh ab#x" },
        { "-({0})", [.. Nine, "(?=z+y)z"], "-. -zzy -a1 -#x -zq -!" },
        { "({0})", [.. Nine, "\U0001F600", "é"], "x\U0001F600y é #x \uD83D" },
        { "(?<=(x)(?:{0}))q", ["a", "b", "c", "d", "e", "f", "g", "h", "#x", "$", "yy"], "xqr xaq x#xq xq xyyq" },
        { "(?<k>(?:{0}))-\\g<k>", [.. Nine, "z+"], "a1-b1 #x-#x c1-zzz h1-q" },
        { "(?<p>\\((?:{0})*\\))", ["a", "b", "c", "d", "e", "f", "g", "h", "#x", "\\g<p>"], "(a(b)(#x(c)))((h)" },
        { "(?>{0})1", [.. Nine, "a"], "a1 a11 #x1 h11" },
        { "(z)?(?(1)(?:{0})|y)", [.. Nine, "q"], "za1 y zq z#x zz" },
        { "({0})", ["a\\Kb", "b", "c", "d", "e", "f", "g", "h", "#x", "x\\Ky"], "ab xy #x h" },
        { "(?:({0})){2,3}", [.. Nine, "q"], "a1b1 qqq #xa1c1d1 h1" },
        { "(?:({0}))+?;", [.. Nine, "q"], "a1b1; qq; #x;" },
        { "^(?:({0}))*;", ["a", "b", "c", "d", "e", "f", "g", "h", "#x", "aa"], new string('a', 40) + "!;" },
    };

    [Theory]
    [MemberData(nameof(AltSwitchCases))]
    public void LongAlternationMatchesAsNestedTwoAtATime(string template, string[] branches, string input)
    {
        static string Nest(string[] b, int at) => at == b.Length - 1 ? b[at] : b[at] + "|(?:" + Nest(b, at + 1) + ")";
        string flat = template.Replace("{0}", string.Join("|", branches));
        string nested = template.Replace("{0}", Nest(branches, 0));

        foreach (var opts in new[] { OnigOptions.Interpreted, OnigOptions.Compiled })
        {
            var a = Pattern(flat, OnigPatternOptions.CaptureGroup, opts).CreateWorkspace();
            var b = Pattern(nested, OnigPatternOptions.CaptureGroup, opts).CreateWorkspace();
            var ga = new OnigCapture[16];
            var gb = new OnigCapture[16];
            for (int start = 0; start <= input.Length; start++)
            {
                var sa = a.FindCaptures(input.AsSpan(), start, ga, out int ca);
                var sb = b.FindCaptures(input.AsSpan(), start, gb, out int cb);
                Assert.Equal(sb, sa);
                Assert.Equal(cb, ca);
                Assert.Equal(gb.AsSpan(0, cb).ToArray(), ga.AsSpan(0, ca).ToArray());
            }
        }
    }

    // ---- LeadingRunTests ----

    private static string Units(string tokens) => tokens.Replace("P", "😀").Replace("H", "\uD83D").Replace("L", "\uDE00");

    [Theory]
    [InlineData(@"(?<tuple>\s*\((?:[^\(\)]|\g<tuple>)+\))\s*(?!=>|==)(?==)", " |\t|(|)|=")]
    [InlineData(@"(?<t> *\((?: |x|\g<t>)*\))y", " |(|)|x|y")]
    [InlineData(@"(?<t>a*b\g<t>?)c", "a|b|c|L")]
    [InlineData(@"(?<t>\w*(?:\.\g<t>)?)\(", "a|b|.|(")]
    [InlineData(@"(\w* +x*+(?:)*+)(?!\b\g<1>)", "a|b| ")]
    [InlineData(@"(?<t>[\x{1F600}a]*)b\g<t>c", "a|b|c|P")]
    [InlineData(@"a*(?:b\g<0>c|d)", "a|b|c|d")]
    [InlineData(@"(?<t>a{2,}b\g<t>?)c", "a|b|c")]
    [InlineData(@"(?<t>a*+b\g<t>?)c", "a|b|c")]
    [InlineData(@"a*d", "a|d|L|P")]
    public void LeadingRunAgreesWithEveryStart(string source, string pieces)
    {
        var parts = pieces.Split('|').Select(Units).ToArray();
        var regex = Pattern(source);
        var program = regex.Core.GetOrCompileBytecode();
        var workspace = regex.CreateWorkspace();
        var vm = new BytecodeVmState();
        var raw = new int[2 * regex.GroupCount];
        var groups = new OnigCapture[regex.GroupCount];
        var random = new Random(source.Length);

        for (int trial = 0; trial < 200; trial++)
        {
            var subject = string.Concat(Enumerable.Range(0, random.Next(1, 12)).Select(_ => parts[random.Next(parts.Length)]));
            for (int startAt = 0; startAt <= subject.Length; startAt++)
            {
                OnigCapture[]? expected = null;
                for (int pos = startAt; pos <= subject.Length && expected is null; pos++)
                {
                    if (pos > startAt && pos < subject.Length && char.IsHighSurrogate(subject[pos - 1]) && char.IsLowSurrogate(subject[pos]))
                        continue;

                    if (BytecodeInterpreter.MatchAt(program, subject.AsSpan(), pos, startAt, raw, vm, 0, 0, OnigOptions.DefaultMaxWork, 0, TestContext.Current.CancellationToken) == MatchStatus.Matched)
                    {
                        expected = new OnigCapture[regex.GroupCount];
                        OnigRegex.FillCaptures(raw, expected, regex.GroupCount);
                    }
                }

                var status = workspace.FindCaptures(subject.AsSpan(), startAt, groups, out _);
                Assert.Equal(expected is not null, status == OnigSearchStatus.Match);
                if (expected is not null) Assert.Equal(expected, groups);

                var scanner = new OnigScanner([regex, Pattern("$x^")]);
                Assert.Equal(expected is not null, scanner.FindNextMatch(subject, startAt, out int idx) && idx == 0);
                if (expected is not null) Assert.Equal(expected, scanner.Captures.ToArray());
            }
        }
    }

    // ---- MemoTests ----

    private const string Perl6Words = "x|exec|w|words|ww|quotewords|v|val|q|single|qq|double|s|scalar|a|array|h|hash|f|function|c|closure|b|blackslash|regexp|substr|trans|codes|p|path";

    [Fact]
    public void AmbiguousStarsAndPerl6QuoteRuleStayPolynomial()
    {
        var workspace = Pattern(@"q(w|ww)*\s*:?(w|ww)*\s*\(\(", OnigPatternOptions.CaptureGroup, OnigOptions.Interpreted).CreateWorkspace();
        foreach (int n in new[] { 26, 60, 200 })
        {
            Assert.Equal(OnigSearchStatus.NoMatch, workspace.Find(("q" + new string('w', n) + "x((").AsSpan(), 0, out _));
            Assert.True(workspace.LastWork < 200 * n, $"n = {n}: {workspace.LastWork}");
        }

        Assert.Equal(OnigSearchStatus.Match, workspace.Find(("q" + new string('w', 200) + "((").AsSpan(), 0, out var match));
        Assert.Equal(new OnigMatchSpan(0, 203), match);

        var line = "wwqq" + new string('w', 20) + "quotewords" + new string('w', 60) + "{ww[[wwww((wwwwww wwww]ww" + new string('w', 300) + new string(']', 300);
        var perl6 = Pattern($@"(q|Q)({Perl6Words})*\s*:?({Perl6Words})*\s*\(\(", OnigPatternOptions.CaptureGroup, OnigOptions.Interpreted).CreateWorkspace();
        Assert.Equal(OnigSearchStatus.NoMatch, perl6.Find(line.AsSpan(), 0, out _));
        Assert.True(perl6.LastWork < 1_000_000, $"Perl6 work: {perl6.LastWork}");
    }

    // ---- PrecededTests ----

    [Theory]
    [InlineData(@"(?<=\bconst\b)\s*\w+", "const a; xconst b; const")]
    [InlineData(@"(?<=^\bfield\b)\s+(\w+)", "field a\nfield b field c")]
    [InlineData(@"(?<=[(=,]|=>|^return)\s*x", "return x (x =>x ax ,x\nreturn x")]
    [InlineData(@"(?<=a|bc?)x", "ax bx bcx cx")]
    [InlineData(@"(?<=ab|c*)x", "abx x ccx")]
    [InlineData(@"(?i)(?<=ff)x", "ffx FFx ﬀx fx")]
    [InlineData(@"(?<=(?:ab)+)x", "abx ababx bx")]
    [InlineData(@"(?<=^|,)x", "x,x ,x\nx éx")]
    [InlineData(@"(?<=a|b)x", "éx ax 😀x bx")]
    [InlineData(@"(?<=q(?:a|b))x", "qax qbx qx x")]
    [InlineData(@"(?<=q(?:a|b?))x", "qax qbx qx x")]
    [InlineData(@"(?<=const )foo", "const foo xconst foo constfoo foo const  foo")]
    public void PrecededByFindAgreesWithAttemptAtEveryStart(string source, string subject)
    {
        foreach (var opts in new[] { OnigOptions.Interpreted, OnigOptions.Compiled, OnigOptions.TextMate })
        {
            var workspace = Pattern(source, OnigPatternOptions.CaptureGroup, opts).CreateWorkspace();
            var reference = Pattern(@"\G(?:" + source + ")", OnigPatternOptions.CaptureGroup, OnigOptions.Interpreted).CreateWorkspace();
            for (int startAt = 0; startAt <= subject.Length; startAt++)
            {
                OnigMatchSpan? expected = null;
                for (int pos = startAt; pos <= subject.Length && expected is null; pos++)
                {
                    if (reference.Find(subject.AsSpan(), pos, out var at) == OnigSearchStatus.Match && at.Index == pos)
                        expected = at;
                }

                var status = workspace.Find(subject.AsSpan(), startAt, out var match);
                Assert.Equal(expected is not null, status == OnigSearchStatus.Match);
                if (expected is { } e) Assert.Equal(e, match);

                var scanner = new OnigScanner([Pattern(source, OnigPatternOptions.CaptureGroup, opts), Pattern("$x^")]);
                Assert.Equal(expected is not null, scanner.FindNextMatch(subject, startAt, out int idx) && idx == 0);
                if (expected is { } s)
                {
                    Assert.Equal(s.Index, scanner.Captures[0].Index);
                    Assert.Equal(s.Length, scanner.Captures[0].Length);
                }
            }
        }
    }
}
