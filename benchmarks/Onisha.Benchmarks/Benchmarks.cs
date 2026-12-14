using BenchmarkDotNet.Attributes;
using GregsEx;
using NativeOnigScanner = Onigwrap.OnigScanner;
using NativeORegex = Onigwrap.ORegex;

namespace Onisha.Benchmarks;

[MemoryDiagnoser]
public class TextMateShapesBenchmarks
{
    [Params(
        "tm-element-access",
        "tm-lookahead-bracket",
        "tm-member-ident",
        "tm-comment",
        "tm-keywords",
        "tm-identifier",
        "keyword-lookbehind",
        "ident-not-prefixed",
        "sticky-token",
        "shell-alias")]
    public string Shape { get; set; } = "tm-identifier";

    private string[] _lines = null!;
    private bool _sticky;

    private NativeORegex _nativeOnig = null!;

    private OnigWorkspace _onigAuto = null!;
    private OnigCapture[] _onigCaps = null!;

    private OnigWorkspace _onigInterp = null!;
    private OnigCapture[] _onigInterpCaps = null!;

    private OnigurumaWorkspace _gregsAuto = null!;
    private RegexCapture[] _gregsCaps = null!;

    private OnigurumaWorkspace _gregsCodegen = null!;
    private RegexCapture[] _gregsCodegenCaps = null!;

    [GlobalSetup]
    public void Setup()
    {
        _lines = BenchmarkData.LoadCSharpLines();
        string pattern = BenchmarkData.TextMateShapes.First(s => s.Name == Shape).Pattern;
        _sticky = Shape == "sticky-token";

        _nativeOnig = new NativeORegex(pattern, ignoreCase: false, multiline: false);

        var oa = new OnigRegex(pattern, OnigPatternOptions.CaptureGroup, OnigOptions.Compiled);
        _onigAuto = oa.CreateWorkspace();
        _onigCaps = new OnigCapture[oa.GroupCount];

        var oi = new OnigRegex(pattern, OnigPatternOptions.CaptureGroup, OnigOptions.Interpreted);
        _onigInterp = oi.CreateWorkspace();
        _onigInterpCaps = new OnigCapture[oi.GroupCount];

        var ga = OnigurumaPattern.Parse(pattern, RegexProfiles.OnigurumaTextMate, OnigurumaCompileOptions.TextMate);
        _gregsAuto = ga.CreateWorkspace();
        _gregsCaps = new RegexCapture[ga.GroupCount];

        var gc = GeneratedGregsExShapes.Map[Shape]();
        _gregsCodegen = gc.CreateWorkspace();
        _gregsCodegenCaps = new RegexCapture[gc.GroupCount];

        long c0 = Onigwrap_Native();
        long c1 = Onisha_Compiled();
        long c2 = Onisha_Interpreted();
        long c3 = GregsEx_Auto();
        long c4 = GregsEx_Codegen();
        if (c0 != c3 || c1 != c3 || c2 != c3 || c4 != c3)
            throw new InvalidOperationException($"Checksum mismatch on {Shape}: Onigwrap={c0}, OnishaCompiled={c1}, OnishaInterp={c2}, GregsExAuto={c3}, GregsExCodegen={c4}");
    }

    [Benchmark(Baseline = true)]
    public long Onigwrap_Native()
    {
        long sum = 0;
        foreach (var line in _lines)
        {
            if (line.Length == 0) continue;
            int p = 0;
            while (p <= line.Length)
            {
                var res = _nativeOnig.SafeSearch(line.AsSpan(), p);
                if (res is null) break;
                int idx = res.LocationAt(0);
                int len = res.LengthAt(0);
                sum += 1 + idx + len;
                p = idx + Math.Max(1, len);
                if (_sticky && len == 0) break;
            }
        }
        return sum;
    }

    [Benchmark]
    public long GregsEx_Auto() => RunGregsEx(_gregsAuto, _gregsCaps);

    [Benchmark]
    public long GregsEx_Codegen() => RunGregsEx(_gregsCodegen, _gregsCodegenCaps);

    [Benchmark]
    public long Onisha_Compiled() => RunOnisha(_onigAuto, _onigCaps);

    [Benchmark]
    public long Onisha_Interpreted() => RunOnisha(_onigInterp, _onigInterpCaps);

    private long RunOnisha(OnigWorkspace ws, OnigCapture[] caps)
    {
        long sum = 0;
        foreach (var line in _lines)
        {
            int p = 0;
            while (p <= line.Length && ws.FindCaptures(line.AsSpan(), p, caps, out _) == OnigSearchStatus.Match)
            {
                var r = caps[0];
                sum += 1 + r.Index + r.Length;
                p = r.Index + Math.Max(1, r.Length);
                if (_sticky && r.Length == 0) break;
            }
        }
        return sum;
    }

    private long RunGregsEx(OnigurumaWorkspace ws, RegexCapture[] caps)
    {
        long sum = 0;
        foreach (var line in _lines)
        {
            int p = 0;
            while (p <= line.Length && ws.FindCaptures(line.AsSpan(), p, caps, out var r) == RegexSearchStatus.Match)
            {
                sum += 1 + r.Index + r.Length;
                p = r.Index + Math.Max(1, r.Length);
                if (_sticky && r.Length == 0) break;
            }
        }
        return sum;
    }
}

[MemoryDiagnoser]
public class ScannerBenchmarks
{
    [Params("shellscript", "typescript", "csharp", "html")]
    public string Grammar { get; set; } = "shellscript";

    private NativeOnigScanner _nativeScanner = null!;
    private OnigScanner _onigScanner = null!;
    private OnigurumaScanner _gregsScanner = null!;
    private string[] _lines = null!;
    private char[][] _arrays = null!;
    private string[] _long = null!;
    private int _turnN, _turnO, _turnG;

    [GlobalSetup]
    public void Setup()
    {
        var (sources, lines) = BenchmarkData.LoadGrammarCorpus(BenchmarkData.GrammarFirstLines[Grammar]);
        var validSources = new List<string>();
        var onigPatterns = new List<OnigRegex>();
        var gregsPatterns = new List<OnigurumaPattern>();
        foreach (var src in sources)
        {
            if (OnigurumaPattern.TryParse(src, RegexProfiles.OnigurumaTextMate, out var gp, out _, OnigurumaCompileOptions.TextMate))
            {
                var probe = new NativeORegex(src, ignoreCase: false, multiline: false);
                if (!probe.Valid) continue;
                validSources.Add(src);
                gregsPatterns.Add(gp!);
                onigPatterns.Add(new OnigRegex(src, OnigPatternOptions.CaptureGroup, OnigOptions.TextMate));
            }
        }

        _nativeScanner = new NativeOnigScanner(validSources.ToArray());
        _onigScanner = new OnigScanner(onigPatterns);
        _gregsScanner = new OnigurumaScanner(gregsPatterns);
        _lines = lines.Select(l => l + "\n").ToArray();
        _arrays = _lines.Select(l => l.ToCharArray()).ToArray();
        string joined = string.Concat(Enumerable.Repeat(string.Join(" ", lines), 16)) + "\n";
        _long = [joined, new string(joined.ToCharArray())];

        long oS = Onisha_Strings(), gS = GregsEx_Strings();
        long oA = Onisha_Arrays(), gA = GregsEx_Arrays();
        long oL = Onisha_LongLine(), gL = GregsEx_LongLine();
        _ = Onigwrap_Strings();
        _ = Onigwrap_Arrays();
        _ = Onigwrap_LongLine();
        if (oS != gS || oA != gA || oL != gL)
            throw new InvalidOperationException($"Scanner checksum mismatch ({Grammar}): Strings {oS} vs {gS}, Arrays {oA} vs {gA}, Long {oL} vs {gL}");
    }

    [Benchmark(Baseline = true)]
    public long Onigwrap_Strings()
    {
        long sum = 0;
        foreach (var l in _lines) sum += WalkNative(l.AsMemory());
        return sum;
    }

    [Benchmark]
    public long GregsEx_Strings()
    {
        long sum = 0;
        foreach (var l in _lines) sum += WalkGregsEx(l.AsMemory());
        return sum;
    }

    [Benchmark]
    public long Onisha_Strings()
    {
        long sum = 0;
        foreach (var l in _lines) sum += WalkOnisha(l.AsMemory());
        return sum;
    }

    [Benchmark]
    public long Onigwrap_Arrays()
    {
        long sum = 0;
        foreach (var a in _arrays) sum += WalkNative(a);
        return sum;
    }

    [Benchmark]
    public long GregsEx_Arrays()
    {
        long sum = 0;
        foreach (var a in _arrays) sum += WalkGregsEx(a);
        return sum;
    }

    [Benchmark]
    public long Onisha_Arrays()
    {
        long sum = 0;
        foreach (var a in _arrays) sum += WalkOnisha(a);
        return sum;
    }

    [Benchmark]
    public long Onigwrap_LongLine() => WalkNative(_long[_turnN ^= 1].AsMemory());

    [Benchmark]
    public long GregsEx_LongLine() => WalkGregsEx(_long[_turnG ^= 1].AsMemory());

    [Benchmark]
    public long Onisha_LongLine() => WalkOnisha(_long[_turnO ^= 1].AsMemory());

    private long WalkNative(ReadOnlyMemory<char> line)
    {
        long sum = 0;
        int p = 0;
        while (p <= line.Length)
        {
            var m = _nativeScanner.FindNextMatchSync(line, p);
            if (m is null) break;
            var c0 = m.GetCaptureIndices()[0];
            sum += 1 + m.GetIndex() + c0.Start + c0.Length;
            p = c0.Start + Math.Max(1, c0.Length);
        }
        return sum;
    }

    private long WalkOnisha(ReadOnlyMemory<char> line)
    {
        long sum = 0;
        int p = 0;
        while (p <= line.Length && _onigScanner.FindNextMatch(line, p, out int idx))
        {
            var w = _onigScanner.Captures[0];
            sum += 1 + idx + w.Index + w.Length;
            p = w.Index + Math.Max(1, w.Length);
        }
        return sum;
    }

    private long WalkGregsEx(ReadOnlyMemory<char> line)
    {
        long sum = 0;
        int p = 0;
        while (p <= line.Length && _gregsScanner.FindNextMatch(line, p, out int idx))
        {
            var w = _gregsScanner.Captures[0];
            sum += 1 + idx + w.Index + w.Length;
            p = w.Index + Math.Max(1, w.Length);
        }
        return sum;
    }
}

[MemoryDiagnoser]
public class KeywordAlternationBenchmarks
{
    [Params(50, 400)]
    public int Words { get; set; }

    [Params(false, true)]
    public bool IgnoreCase { get; set; }

    private string _line = null!;
    private NativeORegex _native = null!;
    private OnigWorkspace _onig = null!;
    private OnigurumaWorkspace _gregs = null!;

    [GlobalSetup]
    public void Setup()
    {
        var (pattern, line) = BenchmarkData.BuildKeywordAlternation(Words, IgnoreCase);
        _line = line;
        _native = new NativeORegex(pattern, ignoreCase: false, multiline: false);
        _onig = new OnigRegex(pattern, OnigPatternOptions.CaptureGroup, OnigOptions.Compiled).CreateWorkspace();
        _gregs = OnigurumaPattern.Parse(pattern, RegexProfiles.OnigurumaTextMate, OnigurumaCompileOptions.TextMate).CreateWorkspace();

        int cN = Onigwrap_SearchLine();
        int cG = GregsEx_SearchLine();
        int cO = Onisha_SearchLine();
        if (cO != cG || cN != cG)
            throw new InvalidOperationException($"Keyword mismatch: Words={Words}, IC={IgnoreCase} (Onigwrap={cN}, GregsEx={cG}, Onisha={cO})");
    }

    [Benchmark(Baseline = true)]
    public int Onigwrap_SearchLine()
    {
        int count = 0, pos = 0;
        while (pos <= _line.Length)
        {
            var res = _native.SafeSearch(_line.AsSpan(), pos);
            if (res is null) break;
            count++;
            pos = res.LocationAt(0) + Math.Max(res.LengthAt(0), 1);
        }
        return count;
    }

    [Benchmark]
    public int GregsEx_SearchLine()
    {
        int count = 0, pos = 0;
        while (pos <= _line.Length && _gregs.Find(_line.AsSpan(), pos, out var m) == RegexSearchStatus.Match)
        {
            count++;
            pos = m.Index + Math.Max(m.Length, 1);
        }
        return count;
    }

    [Benchmark]
    public int Onisha_SearchLine()
    {
        int count = 0, pos = 0;
        while (pos <= _line.Length && _onig.Find(_line.AsSpan(), pos, out var m) == OnigSearchStatus.Match)
        {
            count++;
            pos = m.Index + Math.Max(m.Length, 1);
        }
        return count;
    }
}

[MemoryDiagnoser]
public class IgnoreCaseParseBenchmarks
{
    [Params(200, 800)]
    public int Words { get; set; }

    private string _pattern = null!;
    private static readonly OnigOptions UncachedTextMate = OnigOptions.TextMate with { UseCache = false };

    [GlobalSetup]
    public void Setup() => _pattern = BenchmarkData.BuildIgnoreCaseParsePattern(Words);

    [Benchmark(Baseline = true)]
    public NativeORegex Onigwrap_Parse()
        => new(_pattern, ignoreCase: false, multiline: false);

    [Benchmark]
    public OnigurumaPattern GregsEx_Parse()
        => OnigurumaPattern.Parse(_pattern, RegexProfiles.OnigurumaTextMate, OnigurumaCompileOptions.TextMate);

    [Benchmark]
    public OnigRegex Onisha_ParseUncached()
        => new(_pattern, OnigPatternOptions.CaptureGroup, UncachedTextMate);

    [Benchmark]
    public OnigRegex Onisha_ParseCached()
        => new(_pattern, OnigPatternOptions.CaptureGroup, OnigOptions.TextMate);
}

[MemoryDiagnoser]
public class BacktrackingBenchmarks
{
    private const string QuoteRule = @"(q|Q)(x|exec|w|words|ww|quotewords|v|val|q|single|qq|double|s|scalar|a|array|h|hash|f|function|c|closure|b|blackslash|regexp|substr|trans|codes|p|path)*\s*:?(x|exec|w|words|ww|quotewords|v|val|q|single|qq|double|s|scalar|a|array|h|hash|f|function|c|closure|b|blackslash|regexp|substr|trans|codes|p|path)*\s*\(\(";
    private const string FuzzLine = "wwqqwwwwwwwwwwwwwwwwwwwwquotewordswwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwthrows_okwwwwwwwwgetloginwwheredocwwwwwwww/>wwwwwwwwww{ww[[wwww((wwwwww wwww]wwKEEPwwxxwwww/wwwwwwygawwwwwwwwq4uncy70vwwwwww[wwrr9b4yndwwwwww*/wwwwwwwwwwsupersedewwwwwwwwwwwwwwww'wwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwww\twwww6n9d2gwwwwasecwwwwxxwwww>wwasinhwwwwwwwwwwwwßwwwwww\"wwwwwwwwwwwwwwwwww\"wwww6mww>wwwwwwwwforkwwwwvwwww'wwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwGraphemewwRangewwwwwwis_deeplywwwwwwwwwwwwwwwwwwwwwwwwrewinddirwwwwww[wwwwwwwwwwwwwwwwww\"wwwwwwwwwwwwww]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]";

    private NativeORegex _nativeQuote = null!, _nativeReduced = null!, _nativeRedos = null!;
    private OnigWorkspace _onigQuote = null!, _onigReduced = null!, _onigRedos = null!;
    private OnigurumaWorkspace _gregsQuote = null!, _gregsReduced = null!, _gregsRedos = null!;
    private OnigScanner _onigGiveUp = null!;
    private OnigurumaScanner _gregsGiveUp = null!;
    private string _reducedInput = null!, _redosInput = null!, _giveUpLine = null!;

    [GlobalSetup]
    public void Setup()
    {
        _nativeQuote = new NativeORegex(QuoteRule, ignoreCase: false, multiline: false);
        _onigQuote = new OnigRegex(QuoteRule, OnigPatternOptions.CaptureGroup, OnigOptions.TextMate).CreateWorkspace();
        _gregsQuote = OnigurumaPattern.Parse(QuoteRule, RegexProfiles.OnigurumaTextMate).CreateWorkspace();

        _nativeReduced = new NativeORegex(@"q(w|ww)*(w|ww)*\(\(", ignoreCase: false, multiline: false);
        _onigReduced = new OnigRegex(@"q(w|ww)*(w|ww)*\(\(", OnigPatternOptions.CaptureGroup, OnigOptions.TextMate).CreateWorkspace();
        _gregsReduced = OnigurumaPattern.Parse(@"q(w|ww)*(w|ww)*\(\(", RegexProfiles.OnigurumaTextMate).CreateWorkspace();
        _reducedInput = "q" + new string('w', 22) + "x((";

        _nativeRedos = new NativeORegex(@"(a+)+b", ignoreCase: false, multiline: false);
        _onigRedos = new OnigRegex(@"(a+)+b", OnigPatternOptions.None, OnigOptions.TextMate).CreateWorkspace();
        _gregsRedos = OnigurumaPattern.Parse(@"(a+)+b", RegexProfiles.Oniguruma).CreateWorkspace();
        _redosInput = new string('a', 30) + "!";

        var oLim = new OnigOptions { ExecutionMode = OnigExecutionMode.Interpreted, MaxWork = 100_000, UseCache = false };
        var gLim = new OnigurumaCompileOptions(defaultMatchLimits: new RegexMatchLimits(maxWork: 100_000));
        _onigGiveUp = new OnigScanner([new OnigRegex(@"(x+x+)+(?=a)b|y", OnigPatternOptions.CaptureGroup, oLim)]);
        _gregsGiveUp = new OnigurumaScanner([OnigurumaPattern.Parse(@"(x+x+)+(?=a)b|y", RegexProfiles.OnigurumaTextMate, gLim)]);
        _giveUpLine = new string('x', 64) + "ay";
    }

    [Benchmark] public bool Onigwrap_Perl6QuoteRule() => _nativeQuote.SafeSearch(FuzzLine.AsSpan(), 0) is not null;
    [Benchmark] public RegexSearchStatus GregsEx_Perl6QuoteRule() => _gregsQuote.Find(FuzzLine.AsSpan(), 0, out _);
    [Benchmark] public OnigSearchStatus Onisha_Perl6QuoteRule() => _onigQuote.Find(FuzzLine.AsSpan(), 0, out _);
    [Benchmark] public bool Onigwrap_ReducedAmbiguousStars() => _nativeReduced.SafeSearch(_reducedInput.AsSpan(), 0) is not null;
    [Benchmark] public RegexSearchStatus GregsEx_ReducedAmbiguousStars() => _gregsReduced.Find(_reducedInput.AsSpan(), 0, out _);
    [Benchmark] public OnigSearchStatus Onisha_ReducedAmbiguousStars() => _onigReduced.Find(_reducedInput.AsSpan(), 0, out _);
    [Benchmark] public bool Onigwrap_ReDoS_30() => _nativeRedos.SafeSearch(_redosInput.AsSpan(), 0) is not null;
    [Benchmark] public RegexSearchStatus GregsEx_ReDoS_30() => _gregsRedos.Find(_redosInput.AsSpan(), 0, out _);
    [Benchmark] public OnigSearchStatus Onisha_ReDoS_30() => _onigRedos.Find(_redosInput.AsSpan(), 0, out _);

    [Benchmark]
    public int GregsEx_ScannerGiveUpAcrossOffsets()
    {
        var line = new string(_giveUpLine.ToCharArray());
        int misses = 0;
        for (int offset = 0; offset < 64; offset++)
            misses += _gregsGiveUp.FindNextMatch(line, offset, out _) ? 0 : 1;
        return misses;
    }

    [Benchmark]
    public int Onisha_ScannerGiveUpAcrossOffsets()
    {
        var line = new string(_giveUpLine.ToCharArray());
        int misses = 0;
        for (int offset = 0; offset < 64; offset++)
            misses += _onigGiveUp.FindNextMatch(line, offset, out _) ? 0 : 1;
        return misses;
    }
}

[MemoryDiagnoser]
public class RegressionBenchmarks
{
    [Params(
        "recursive-balanced-parens",
        "recursive-generic-type-args",
        "recursive-whole-pattern-g0",
        "call-backtrack-across-return",
        "capture-in-nonnullable-loop",
        "short-line-required-literal-miss",
        "two-stage-lookahead-anchor",
        "ic-multifold-keywords")]
    public string Case { get; set; } = "recursive-balanced-parens";

    private string[] _lines = null!;
    private NativeORegex _native = null!;
    private OnigWorkspace _onigT1 = null!;
    private OnigCapture[] _onigT1Caps = null!;
    private OnigWorkspace _onigT0 = null!;
    private OnigCapture[] _onigT0Caps = null!;
    private OnigurumaWorkspace _gregsAuto = null!;
    private RegexCapture[] _gregsCaps = null!;

    [GlobalSetup]
    public void Setup()
    {
        var entry = BenchmarkData.LoadRegressionCases().First(c => c.Name == Case);
        _lines = entry.Lines;

        _native = new NativeORegex(entry.Pattern, ignoreCase: false, multiline: false);

        var t1 = new OnigRegex(entry.Pattern, OnigPatternOptions.CaptureGroup, OnigOptions.Compiled);
        _onigT1 = t1.CreateWorkspace();
        _onigT1Caps = new OnigCapture[t1.GroupCount];

        var t0 = new OnigRegex(entry.Pattern, OnigPatternOptions.CaptureGroup, OnigOptions.Interpreted);
        _onigT0 = t0.CreateWorkspace();
        _onigT0Caps = new OnigCapture[t0.GroupCount];

        var ga = OnigurumaPattern.Parse(entry.Pattern, RegexProfiles.OnigurumaTextMate, OnigurumaCompileOptions.TextMate);
        _gregsAuto = ga.CreateWorkspace();
        _gregsCaps = new RegexCapture[ga.GroupCount];
    }

    [Benchmark(Baseline = true)]
    public long Onigwrap_Native()
    {
        long sum = 0;
        for (int i = 0; i < _lines.Length; i++)
        {
            var line = _lines[i];
            if (line.Length == 0) continue;
            int p = 0;
            while (p <= line.Length)
            {
                var res = _native.SafeSearch(line.AsSpan(), p);
                if (res is null) break;
                int idx = res.LocationAt(0);
                int len = res.LengthAt(0);
                sum += 1 + idx + len;
                p = idx + Math.Max(1, len);
            }
        }
        return sum;
    }

    [Benchmark]
    public long GregsEx_Auto()
    {
        long sum = 0;
        for (int i = 0; i < _lines.Length; i++)
        {
            var line = _lines[i];
            int p = 0;
            while (p <= line.Length && _gregsAuto.FindCaptures(line.AsSpan(), p, _gregsCaps, out var r) == RegexSearchStatus.Match)
            {
                sum += 1 + r.Index + r.Length;
                p = r.Index + Math.Max(1, r.Length);
            }
        }
        return sum;
    }

    [Benchmark]
    public long Onisha_Tier1()
    {
        long sum = 0;
        for (int i = 0; i < _lines.Length; i++)
        {
            var line = _lines[i];
            int p = 0;
            while (p <= line.Length && _onigT1.FindCaptures(line.AsSpan(), p, _onigT1Caps, out _) == OnigSearchStatus.Match)
            {
                var r = _onigT1Caps[0];
                sum += 1 + r.Index + r.Length;
                p = r.Index + Math.Max(1, r.Length);
            }
        }
        return sum;
    }

    [Benchmark]
    public long Onisha_Tier0()
    {
        long sum = 0;
        for (int i = 0; i < _lines.Length; i++)
        {
            var line = _lines[i];
            int p = 0;
            while (p <= line.Length && _onigT0.FindCaptures(line.AsSpan(), p, _onigT0Caps, out _) == OnigSearchStatus.Match)
            {
                var r = _onigT0Caps[0];
                sum += 1 + r.Index + r.Length;
                p = r.Index + Math.Max(1, r.Length);
            }
        }
        return sum;
    }
}

/// <summary>
/// Direct head-to-head BenchmarkDotNet comparison between native C Oniguruma (Onigwrap, the wrapper used by
/// TextMateSharp 1.x/2.x) and managed Onisha across representative TextMate &amp; Oniguruma workloads.
/// </summary>
[MemoryDiagnoser]
public class OnigurumaNativeBenchmarks
{
    private string[] _csharpLines = null!;
    private string[] _callLines = null!;
    private string _kwLine = null!;
    private string[] _csharpGrammarLines = null!;

    private NativeORegex _nativeIdent = null!, _nativeMember = null!, _nativeKeywords = null!, _nativeCall = null!;
    private OnigWorkspace _onishaIdent = null!, _onishaMember = null!, _onishaKeywords = null!, _onishaCall = null!;
    private OnigCapture[] _capsIdent = null!, _capsMember = null!, _capsCall = null!;

    private NativeOnigScanner _nativeCSharpScanner = null!;
    private OnigScanner _onishaCSharpScanner = null!;

    [GlobalSetup]
    public void Setup()
    {
        _csharpLines = BenchmarkData.LoadCSharpLines();

        string identPat = BenchmarkData.TextMateShapes.First(s => s.Name == "tm-identifier").Pattern;
        _nativeIdent = new NativeORegex(identPat, ignoreCase: false, multiline: false);
        var oIdent = new OnigRegex(identPat, OnigPatternOptions.CaptureGroup, OnigOptions.Compiled);
        _onishaIdent = oIdent.CreateWorkspace();
        _capsIdent = new OnigCapture[oIdent.GroupCount];

        string memberPat = BenchmarkData.TextMateShapes.First(s => s.Name == "tm-member-ident").Pattern;
        _nativeMember = new NativeORegex(memberPat, ignoreCase: false, multiline: false);
        var oMember = new OnigRegex(memberPat, OnigPatternOptions.CaptureGroup, OnigOptions.Compiled);
        _onishaMember = oMember.CreateWorkspace();
        _capsMember = new OnigCapture[oMember.GroupCount];

        var (kwPat, kwLine) = BenchmarkData.BuildKeywordAlternation(400, ignoreCase: false);
        _kwLine = kwLine;
        _nativeKeywords = new NativeORegex(kwPat, ignoreCase: false, multiline: false);
        _onishaKeywords = new OnigRegex(kwPat, OnigPatternOptions.CaptureGroup, OnigOptions.Compiled).CreateWorkspace();

        var (callPatterns, callLines) = BenchmarkData.LoadCSharpCallCorpus();
        _callLines = callLines;
        string callPat = callPatterns.First(p => p.Rule.Contains("method-declaration")).Pattern;
        _nativeCall = new NativeORegex(callPat, ignoreCase: false, multiline: false);
        var oCall = new OnigRegex(callPat, OnigPatternOptions.CaptureGroup, OnigOptions.Compiled);
        _onishaCall = oCall.CreateWorkspace();
        _capsCall = new OnigCapture[oCall.GroupCount];

        var (sources, rawLines) = BenchmarkData.LoadGrammarCorpus(BenchmarkData.GrammarFirstLines["csharp"]);
        var validSources = new List<string>();
        var onigPatterns = new List<OnigRegex>();
        foreach (var src in sources)
        {
            if (OnigurumaPattern.TryParse(src, RegexProfiles.OnigurumaTextMate, out _, out _, OnigurumaCompileOptions.TextMate))
            {
                if (!new NativeORegex(src, ignoreCase: false, multiline: false).Valid) continue;
                validSources.Add(src);
                onigPatterns.Add(new OnigRegex(src, OnigPatternOptions.CaptureGroup, OnigOptions.TextMate));
            }
        }
        _nativeCSharpScanner = new NativeOnigScanner(validSources.ToArray());
        _onishaCSharpScanner = new OnigScanner(onigPatterns);
        _csharpGrammarLines = rawLines.Select(l => l + "\n").ToArray();

        // Warmup & verify identical results
        if (Onigwrap_Identifier() != Onisha_Identifier()) throw new InvalidOperationException("Identifier mismatch");
        if (Onigwrap_MemberIdent() != Onisha_MemberIdent()) throw new InvalidOperationException("MemberIdent mismatch");
        if (Onigwrap_Keywords400() != Onisha_Keywords400()) throw new InvalidOperationException("Keywords mismatch");
        if (Onigwrap_RecursiveCallRule() != Onisha_RecursiveCallRule()) throw new InvalidOperationException("Call mismatch");
        _ = Onigwrap_CSharpScanner();
        _ = Onisha_CSharpScanner();
    }

    [Benchmark] public long Onigwrap_Identifier() => SearchLinesNative(_nativeIdent, _csharpLines);
    [Benchmark] public long Onisha_Identifier() => SearchLinesOnisha(_onishaIdent, _capsIdent, _csharpLines);

    [Benchmark] public long Onigwrap_MemberIdent() => SearchLinesNative(_nativeMember, _csharpLines);
    [Benchmark] public long Onisha_MemberIdent() => SearchLinesOnisha(_onishaMember, _capsMember, _csharpLines);

    [Benchmark]
    public int Onigwrap_Keywords400()
    {
        int count = 0, p = 0;
        while (p <= _kwLine.Length)
        {
            var r = _nativeKeywords.SafeSearch(_kwLine.AsSpan(), p);
            if (r is null) break;
            count++;
            p = r.LocationAt(0) + Math.Max(1, r.LengthAt(0));
        }
        return count;
    }

    [Benchmark]
    public int Onisha_Keywords400()
    {
        int count = 0, p = 0;
        while (p <= _kwLine.Length && _onishaKeywords.Find(_kwLine.AsSpan(), p, out var m) == OnigSearchStatus.Match)
        {
            count++;
            p = m.Index + Math.Max(1, m.Length);
        }
        return count;
    }

    [Benchmark] public long Onigwrap_RecursiveCallRule() => SearchLinesNative(_nativeCall, _callLines);
    [Benchmark] public long Onisha_RecursiveCallRule() => SearchLinesOnisha(_onishaCall, _capsCall, _callLines);

    [Benchmark]
    public long Onigwrap_CSharpScanner()
    {
        long sum = 0;
        foreach (var line in _csharpGrammarLines)
        {
            int p = 0;
            while (p <= line.Length)
            {
                var m = _nativeCSharpScanner.FindNextMatchSync(line, p);
                if (m is null) break;
                var c0 = m.GetCaptureIndices()[0];
                sum += 1 + m.GetIndex() + c0.Start + c0.Length;
                p = c0.Start + Math.Max(1, c0.Length);
            }
        }
        return sum;
    }

    [Benchmark]
    public long Onisha_CSharpScanner()
    {
        long sum = 0;
        foreach (var line in _csharpGrammarLines)
        {
            int p = 0;
            while (p <= line.Length && _onishaCSharpScanner.FindNextMatch(line, p, out int idx))
            {
                var w = _onishaCSharpScanner.Captures[0];
                sum += 1 + idx + w.Index + w.Length;
                p = w.Index + Math.Max(1, w.Length);
            }
        }
        return sum;
    }

    private static long SearchLinesNative(NativeORegex regex, string[] lines)
    {
        long sum = 0;
        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (line.Length == 0) continue;
            int p = 0;
            while (p <= line.Length)
            {
                var res = regex.SafeSearch(line.AsSpan(), p);
                if (res is null) break;
                int idx = res.LocationAt(0);
                int len = res.LengthAt(0);
                sum += 1 + idx + len;
                p = idx + Math.Max(1, len);
            }
        }
        return sum;
    }

    private static long SearchLinesOnisha(OnigWorkspace ws, OnigCapture[] caps, string[] lines)
    {
        long sum = 0;
        for (int i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            int p = 0;
            while (p <= line.Length && ws.FindCaptures(line.AsSpan(), p, caps, out _) == OnigSearchStatus.Match)
            {
                var r = caps[0];
                sum += 1 + r.Index + r.Length;
                p = r.Index + Math.Max(1, r.Length);
            }
        }
        return sum;
    }
}
