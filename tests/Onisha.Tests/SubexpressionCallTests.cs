using System.Text.Json.Nodes;
using Xunit;

namespace Onisha.Tests;

/// <summary>
/// Ports GregsEx's OnigurumaCallKernelTests and Framework.Tests/OnigurumaTests:
/// validates every C# TextMate grammar subexpression-call rule (\g&lt;name&gt;) and 30 focused recursive call shapes
/// across Interpreted, AutoTierUp, and OnigScanner!
/// </summary>
[Collection("GlobalCacheAndDynamicCode")]
public class SubexpressionCallTests
{
    private static readonly Lazy<JsonNode> Fixture = new(() => CorpusTests.Read("csharp-subexp-calls.json"));

    private static IEnumerable<(string Rule, string Pattern)> GrammarPatterns()
        => Fixture.Value["patterns"]!.AsArray().Select(p => (p!["rule"]!.GetValue<string>(), p["pattern"]!.GetValue<string>()));

    private static string[] Subjects() => Fixture.Value["subjects"]!.AsArray().Select(s => s!.GetValue<string>()).ToArray();

    [Fact]
    public void EveryCSharpSubexpressionCallRuleParsesAndMatchesConsistently()
    {
        var subjects = Subjects();
        var patterns = GrammarPatterns().ToList();
        Assert.NotEmpty(patterns);

        var interpList = new List<OnigRegex>(patterns.Count);
        var autoList = new List<OnigRegex>(patterns.Count);

        foreach (var (rule, source) in patterns)
        {
            Assert.Contains("\\g<", source);
            var interp = new OnigRegex(source, OnigPatternOptions.CaptureGroup, OnigOptions.Interpreted);
            var auto = new OnigRegex(source, OnigPatternOptions.CaptureGroup, OnigOptions.TextMate);
            interpList.Add(interp);
            autoList.Add(auto);

            var wsA = interp.CreateWorkspace();
            var wsB = auto.CreateWorkspace();
            var ga = new OnigCapture[interp.GroupCount];
            var gb = new OnigCapture[auto.GroupCount];

            foreach (var subject in subjects)
            {
                for (int start = 0; start <= subject.Length; start++)
                {
                    var sa = wsA.FindCaptures(subject.AsSpan(), start, ga, out int ca);
                    var sb = wsB.FindCaptures(subject.AsSpan(), start, gb, out int cb);
                    Assert.Equal(sa, sb);
                    Assert.Equal(ca, cb);
                    if (sa == OnigSearchStatus.Match)
                        Assert.Equal(ga, gb);
                }
            }
        }

        // Whole scanner agreement over all C# call rules
        var scannerA = new OnigScanner(interpList);
        var scannerB = new OnigScanner(autoList);
        foreach (var subject in subjects)
        {
            for (int at = 0; at <= subject.Length; at++)
            {
                bool ma = scannerA.FindNextMatch(subject, at, out int ia);
                bool mb = scannerB.FindNextMatch(subject, at, out int ib);
                Assert.Equal(ma, mb);
                Assert.Equal(ia, ib);
                Assert.Equal(scannerA.Captures.ToArray(), scannerB.Captures.ToArray());
            }
        }
    }

    public static TheoryData<string, string> FocusedShapes => new()
    {
        { @"(?<t>\((?:[^()]|\g<t>)*\))", "x((a)(b))y ((()) (a(b)c)" },
        { @"(?<t>\((?:[^()]|\g<t>)*\))", new string('(', 60) },
        { @"(?<t>\((?:[^()]|\g<t>)*\))", new string('(', 30) + new string(')', 30) },
        { @"(?<t>a\g<t>?b)", "aaabbb aabbb ab" },
        { @"(?<x>a)\g<x>(b)", "aab" },
        { @"\g<x>(?<x>ab)", "abab" },
        { @"(?<t>a|b\g<t>)", "bbba" },
        { @"(?<p>(?<q>a)|b\g<p>)", "bba" },
        { @"(?<p>(?<q>a)|b\g<p>)c", "bbac" },
        { @"(?<n>\d+)\.\g<n>\d", "12.345" },
        { @"a\g<0>?b", "aaabbb" },
        { @"(a)\g<0>?b", "aaabbb" },
        { @"(?<t>x(?=\g<t>)|y)", "xxy" },
        { @"(?<t>x(?!\g<t>)|y)", "xxy" },
        { @"(?<t>\[(?:[^\[\]]|\g<t>)*\])(?<=\])", "[[x]]" },
        { @"(?<=\g<t>)(?<t>ab)", "abab" },
        { @"(?<t>a(?>\g<t>?)b)", "aabb" },
        { @"(?<t>a\g<t>?+b)", "aabb" },
        { @"(?<t>[a-z]+)(?:\s*,\s*\g<t>)*", "ab , cd,ef" },
        { @"(?<t>a){2}\g<t>", "aaa" },
        { @"(?<t>a){0}\g<t>", "a" },
        { @"(?<t>a(?<u>b)|c\g<t>)\g<u>", "cabb" },
        { @"(?<t>x\g<t>*y)", "xxyxyy" },
        { @"(?<t>(?:a|b)\g<t>?c)", "abcc" },
        { @"(?i)(?<t>A\g<t>?b)", "aAbB" },
        { @"(?<t>\[\g<t>?\])", new string('[', 25) + new string(']', 25) },
        { @"(?<t>\[\g<t>?\])", new string('[', 20) + new string(']', 20) },
        { @"(?<t>a(?:\g<t>|a)*b)", new string('a', 12) + "b" },
        { @"(?<t>a(?:\g<t>|a)*b)", new string('a', 14) },
        { @"(?<i>[_[:alpha:]][_[:alnum:]]*)\s*<(?<args>\s*\g<i>(?:\s*,\s*\g<i>)*\s*)>", "List< int , string > Dictionary<a,>" },
    };

    [Theory]
    [MemberData(nameof(FocusedShapes))]
    public void FocusedRecursiveCallShapesAgreeWithScanner(string pattern, string subject)
    {
        var regex = new OnigRegex(pattern, OnigPatternOptions.CaptureGroup, OnigOptions.TextMate);
        var ws = regex.CreateWorkspace();
        var scanner = new OnigScanner([regex, new OnigRegex("$x^", OnigPatternOptions.CaptureGroup)]);
        var groups = new OnigCapture[regex.GroupCount];

        for (int start = 0; start <= subject.Length; start++)
        {
            var status = ws.FindCaptures(subject.AsSpan(), start, groups, out _);
            bool found = scanner.FindNextMatch(subject, start, out int idx);
            Assert.Equal(status == OnigSearchStatus.Match, found && idx == 0);
            if (found)
                Assert.Equal(groups, scanner.Captures.ToArray());
        }
    }

    [Theory]
    [InlineData(@"(?<word>a)\g<word>", "aa")]
    [InlineData(@"(?<word>a)\g<word>\g<word>", "aaa")]
    [InlineData(@"(?<word>a(?:\g<word>)?b)", "aaabbb")]
    [InlineData(@"(?<a>x)1(?<b>y\g<a>)2(?<c>y\g<b>)3(?<d>y\g<c>)4(?<e>y\g<d>)5(?<f>y\g<e>)6\g<f>~", "x1yx2yyx3yyyx4yyyyx5yyyyyx6yyyyyx~")]
    public void SubexpressionCallsCompileAndMatchOnAllTargetFrameworks(string source, string input)
    {
        var regex = new OnigRegex(source, OnigPatternOptions.CaptureGroup, OnigOptions.TextMate);
        var status = regex.CreateWorkspace().Find(input.AsSpan(), 0, out var match);
        Assert.Equal(OnigSearchStatus.Match, status);
        Assert.Equal(new OnigMatchSpan(0, input.Length), match);
    }

    [Fact]
    public void ExponentialCallHitsWorkLimitCleanly()
    {
        var regex = new OnigRegex(@"(?<t>a(?:\g<t>|a)*b)", OnigPatternOptions.CaptureGroup, OnigOptions.TextMate);
        var status = regex.CreateWorkspace().Find(new string('a', 40).AsSpan(), 0, out _);
        Assert.Equal(OnigSearchStatus.LimitExceeded, status);
    }

    [Fact]
    public void AllCSharpCallRulesAndRegressionShapesCompileToTier1Il()
    {
        if (!OnigRegex.IsDynamicCodeSupported) return;

        var uncachedCompiled = OnigOptions.Compiled with { UseCache = false };
        foreach (var (rule, source) in GrammarPatterns())
        {
            var compiled = new OnigRegex(source, OnigPatternOptions.CaptureGroup, uncachedCompiled);
            Assert.True(compiled.IsTier1Compiled, $"Expected Tier-1 IL compilation for C# call rule: {rule}");
        }

        string[] tier1Patterns =
        [
            @"(?<tuple>\((?:[^()]|\g<tuple>)+\))",
            @"a\g<0>?b",
            @"(?<tok>[a-z]+(?:_[a-z]+)?)\s*:\s*\g<tok>\s*=",
            @"[\t ]*+(alias)[\t ]*+((?:((?<!\w)-\w+)\b[\t ]*+)*)[\t ]*+((?<!\w)[-0-9A-Z_a-z]+(?!\w))(?:(\[)((?:(?:\$?(?<!\w)[-0-9A-Z_a-z]+(?!\w)|@)|\*)|(-?\d+))(]))?(?:(?:(=)|(\+=))|(-=))",
            @"(^\s+)?(//).*$",
            @"(@?[_[:alpha:]][_[:alnum:]]*)(?=\s*(?:(?:\?\s*)?\.|->)\s*@?[_[:alpha:]][_[:alnum:]]*)",
            @"(?i)\b(offset|status|file|first|stuff|class|select|insert|update|delete|flush|filter|style|static|struct|string|switch|sizeof|stackalloc|sealed)\b",
        ];

        foreach (var p in tier1Patterns)
        {
            var r = new OnigRegex(p, OnigPatternOptions.CaptureGroup, uncachedCompiled);
            Assert.True(r.IsTier1Compiled, $"Expected Tier-1 IL compilation for pattern: {p}");
        }
    }

    [Fact]
    public void RegressionShapesAgreeAcrossTier1AndTier0IncludingMultiFoldAndSurrogates()
    {
        (string Pattern, string[] Inputs)[] checks =
        [
            (@"(?<tok>[a-z]+(?:_[a-z]+)?)\s*:\s*\g<tok>\s*=",
             ["foo_bar : foo_bar = 1", "foo_bar : foo = 2", "a : b_c = 3", "a_b : a_b = x : y_z = 9"]),
            (@"a\g<0>?b",
             ["ab", "aabb", "aaabbb", "x aaaaabbbbb y", "a\U0001F600b aaabbb"]),
            (@"(?i)\b(offset|status|file|first|stuff|class|select|insert|update|delete|flush|filter|style|static|struct|string|switch|sizeof|stackalloc|sealed)\b",
             ["OFFSET Status FILE", "o\uFB00set \uFB01le \uFB06atus cla\u00DF", "foo_offset x\uFB00y \u017Ftatic"]),
        ];

        foreach (var (pattern, inputs) in checks)
        {
            var t1 = new OnigRegex(pattern, OnigPatternOptions.CaptureGroup, OnigOptions.Compiled);
            var t0 = new OnigRegex(pattern, OnigPatternOptions.CaptureGroup, OnigOptions.Interpreted);
            var ws1 = t1.CreateWorkspace();
            var ws0 = t0.CreateWorkspace();
            var c1 = new OnigCapture[t1.GroupCount];
            var c0 = new OnigCapture[t0.GroupCount];

            foreach (var input in inputs)
            {
                for (int start = 0; start <= input.Length; start++)
                {
                    var s1 = ws1.FindCaptures(input.AsSpan(), start, c1, out int n1);
                    var s0 = ws0.FindCaptures(input.AsSpan(), start, c0, out int n0);
                    Assert.Equal(s0, s1);
                    Assert.Equal(n0, n1);
                    if (s0 == OnigSearchStatus.Match)
                        Assert.Equal(c0, c1);
                }
            }
        }
    }
}
