using System.Diagnostics;
using System.Runtime.InteropServices;
using GregsEx;
using NativeOnigScanner = Onigwrap.OnigScanner;
using NativeORegex = Onigwrap.ORegex;

namespace Onisha.Benchmarks;

/// <summary>
/// Calibrated head-to-head comparison runner (inspired by Regine's V8ComparisonRunner):
/// runs every benchmark with full warmup + median-of-5 timed rounds, cross-checks identical checksums
/// across Onisha, native Oniguruma (Onigwrap), and GregsEx, and prints clear Markdown tables on both net11.0 and net481.
/// </summary>
internal static class ComparisonRunner
{
    private const int WarmupMs = 200;
    private const int RoundMs = 250;
    private const int Rounds = 5;

    public static void Run(string[] args)
    {
        string filter = args.Length > 1 ? args[1] : "";
        Console.WriteLine("# Onisha vs Native Oniguruma (Onigwrap) vs GregsEx Head-to-Head Benchmark");
        Console.WriteLine($"Runtime: {RuntimeInformation.FrameworkDescription} ({RuntimeInformation.ProcessArchitecture})");
        Console.WriteLine($"OS: {RuntimeInformation.OSDescription}");
        Console.WriteLine();

        if (Matches(filter, "shapes")) RunTextMateShapes();
        if (Matches(filter, "scanner")) RunScanners();
        if (Matches(filter, "calls")) RunSubexpressionCalls();
        if (Matches(filter, "keywords")) RunKeywordAlternations();
        if (Matches(filter, "parse")) RunIgnoreCaseParse();
        if (Matches(filter, "backtrack")) RunBacktracking();
        if (Matches(filter, "regression")) RunRegressions();
    }

    private static bool Matches(string filter, string section) =>
        string.IsNullOrEmpty(filter) || section.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0;

    private static void RunTextMateShapes()
    {
        Console.WriteLine("## 1. TextMate C# Shapes (Full C# Codebase Line Search)");
        Console.WriteLine("| Shape | Onisha Engine | Onigwrap Native (us) | GregsEx Auto (us) | GregsEx Codegen (us) | Onisha Auto/T1 (us) | Onisha T0 (us) | vs Onigwrap | vs GregsEx Auto | vs GregsEx Codegen |");
        Console.WriteLine("| :--- | :--- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |");

        var lines = BenchmarkData.LoadCSharpLines();
        double geoNative = 1.0, geoAuto = 1.0, geoCodegen = 1.0;
        int n = 0;

        foreach (var (name, pattern) in BenchmarkData.TextMateShapes)
        {
            bool sticky = name == "sticky-token";

            var oa = new OnigRegex(pattern, OnigPatternOptions.CaptureGroup, OnigOptions.Compiled);
            var wsOA = oa.CreateWorkspace();
            var capsOA = new OnigCapture[oa.GroupCount];

            var oi = new OnigRegex(pattern, OnigPatternOptions.CaptureGroup, OnigOptions.Interpreted);
            var wsOI = oi.CreateWorkspace();
            var capsOI = new OnigCapture[oi.GroupCount];

            var nw = new NativeORegex(pattern, ignoreCase: false, multiline: false);
            if (!nw.Valid) throw new InvalidOperationException($"Onigwrap failed to compile {name}");

            var ga = OnigurumaPattern.Parse(pattern, RegexProfiles.OnigurumaTextMate, OnigurumaCompileOptions.TextMate);
            var wsGA = ga.CreateWorkspace();
            var capsGA = new RegexCapture[ga.GroupCount];

            var gc = GeneratedGregsExShapes.Map[name]();
            var wsGC = gc.CreateWorkspace();
            var capsGC = new RegexCapture[gc.GroupCount];

            long RunO(OnigWorkspace ws, OnigCapture[] c)
            {
                long sum = 0;
                for (int i = 0; i < lines.Length; i++)
                {
                    var line = lines[i];
                    int p = 0;
                    while (p <= line.Length && ws.FindCaptures(line.AsSpan(), p, c, out _) == OnigSearchStatus.Match)
                    {
                        var r = c[0];
                        sum += 1 + r.Index + r.Length;
                        p = r.Index + Math.Max(1, r.Length);
                        if (sticky && r.Length == 0) break;
                    }
                }
                return sum;
            }

            long RunN()
            {
                long sum = 0;
                for (int i = 0; i < lines.Length; i++)
                {
                    var line = lines[i];
                    if (line.Length == 0) continue;
                    int p = 0;
                    while (p <= line.Length)
                    {
                        var res = nw.SafeSearch(line.AsSpan(), p);
                        if (res is null) break;
                        int idx = res.LocationAt(0);
                        int len = res.LengthAt(0);
                        sum += 1 + idx + len;
                        p = idx + Math.Max(1, len);
                        if (sticky && len == 0) break;
                    }
                }
                return sum;
            }

            long RunG(OnigurumaWorkspace ws, RegexCapture[] c)
            {
                long sum = 0;
                for (int i = 0; i < lines.Length; i++)
                {
                    var line = lines[i];
                    int p = 0;
                    while (p <= line.Length && ws.FindCaptures(line.AsSpan(), p, c, out var r) == RegexSearchStatus.Match)
                    {
                        sum += 1 + r.Index + r.Length;
                        p = r.Index + Math.Max(1, r.Length);
                        if (sticky && r.Length == 0) break;
                    }
                }
                return sum;
            }

            long cN = RunN();
            long cGA = RunG(wsGA, capsGA);
            long cGC = RunG(wsGC, capsGC);
            long cOA = RunO(wsOA, capsOA);
            long cOI = RunO(wsOI, capsOI);
            if (cOA != cN || cOI != cN || cGA != cN || cGC != cN)
                throw new InvalidOperationException($"Checksum mismatch on {name}: Onigwrap={cN}, OnishaT1={cOA}, OnishaT0={cOI}, GregsExAuto={cGA}, GregsExCodegen={cGC}");

            double usN = MeasureUs(RunN);
            double usGA = MeasureUs(() => RunG(wsGA, capsGA));
            double usGC = MeasureUs(() => RunG(wsGC, capsGC));
            double usOA = MeasureUs(() => RunO(wsOA, capsOA));
            double usOI = MeasureUs(() => RunO(wsOI, capsOI));

            string engineTag = oa.IsSpecializedFastPath ? "SIMD FastPath"
                : oa.IsTier1Compiled ? $"Tier-1 IL ({oa.PrefilterKind})"
                : $"Tier-0 VM ({oa.PrefilterKind})";
            double ratioNative = usN / usOA;
            double ratioAuto = usGA / usOA;
            double ratioCodegen = usGC / usOA;
            geoNative *= ratioNative;
            geoAuto *= ratioAuto;
            geoCodegen *= ratioCodegen;
            n++;

            Console.WriteLine($"| `{name}` | {engineTag} | {usN:F1} | {usGA:F1} | {usGC:F1} | {usOA:F1} | {usOI:F1} | **{ratioNative:F2}x** | **{ratioAuto:F2}x** | **{ratioCodegen:F2}x** |");
        }

        Console.WriteLine($"| **Geomean ({n} shapes)** | | | | | | | **{Math.Pow(geoNative, 1.0 / n):F2}x** | **{Math.Pow(geoAuto, 1.0 / n):F2}x** | **{Math.Pow(geoCodegen, 1.0 / n):F2}x** |");
        Console.WriteLine();
    }

    private static void RunScanners()
    {
        Console.WriteLine("## 2. Multi-Pattern TextMate Scanners (All Grammar Patterns)");
        Console.WriteLine("| Grammar | Workload | Patterns | Onigwrap Native (us) | GregsEx (us) | Onisha Auto (us) | Onisha T0 (us) | vs Onigwrap | vs GregsEx |");
        Console.WriteLine("| :--- | :--- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |");

        double geoNative = 1.0, geoG = 1.0;
        int n = 0;

        foreach (var grammar in new[] { "shellscript", "typescript", "csharp", "html" })
        {
            var (sources, rawLines) = BenchmarkData.LoadGrammarCorpus(BenchmarkData.GrammarFirstLines[grammar]);
            var validSources = new List<string>();
            var onigAutoList = new List<OnigRegex>();
            var onigT0List = new List<OnigRegex>();
            var gregsList = new List<OnigurumaPattern>();

            foreach (var src in sources)
            {
                if (OnigurumaPattern.TryParse(src, RegexProfiles.OnigurumaTextMate, out var gp, out _, OnigurumaCompileOptions.TextMate))
                {
                    var probe = new NativeORegex(src, ignoreCase: false, multiline: false);
                    if (!probe.Valid) continue;
                    validSources.Add(src);
                    gregsList.Add(gp!);
                    onigAutoList.Add(new OnigRegex(src, OnigPatternOptions.CaptureGroup, OnigOptions.TextMate));
                    onigT0List.Add(new OnigRegex(src, OnigPatternOptions.CaptureGroup, OnigOptions.Interpreted));
                }
            }

            var scN = new NativeOnigScanner(validSources.ToArray());
            var scOA = new OnigScanner(onigAutoList);
            var scOI = new OnigScanner(onigT0List);
            var scG = new OnigurumaScanner(gregsList);

            var lines = rawLines.Select(l => l + "\n").ToArray();
            var arrays = lines.Select(l => l.ToCharArray()).ToArray();
            string joined = string.Concat(Enumerable.Repeat(string.Join(" ", rawLines), 16)) + "\n";
            string[] longPair = [joined, new string(joined.ToCharArray())];

            long WalkN(ReadOnlyMemory<char> mem)
            {
                long sum = 0;
                int p = 0;
                while (p <= mem.Length)
                {
                    var m = scN.FindNextMatchSync(mem, p);
                    if (m is null) break;
                    var c0 = m.GetCaptureIndices()[0];
                    sum += 1 + m.GetIndex() + c0.Start + c0.Length;
                    p = c0.Start + Math.Max(1, c0.Length);
                }
                return sum;
            }

            long WalkO(OnigScanner sc, ReadOnlyMemory<char> mem)
            {
                long sum = 0;
                int p = 0;
                while (p <= mem.Length && sc.FindNextMatch(mem, p, out int idx))
                {
                    var w = sc.Captures[0];
                    sum += 1 + idx + w.Index + w.Length;
                    p = w.Index + Math.Max(1, w.Length);
                }
                return sum;
            }

            long WalkG(OnigurumaScanner sc, ReadOnlyMemory<char> mem)
            {
                long sum = 0;
                int p = 0;
                while (p <= mem.Length && sc.FindNextMatch(mem, p, out int idx))
                {
                    var w = sc.Captures[0];
                    sum += 1 + idx + w.Index + w.Length;
                    p = w.Index + Math.Max(1, w.Length);
                }
                return sum;
            }

            void BenchMode(string mode, Func<long> runN, Func<long> runG, Func<long> runOA, Func<long> runOI)
            {
                long cN = runN(), cG = runG(), cOA = runOA(), cOI = runOI();
                if (cOA != cG || cOI != cG)
                    throw new InvalidOperationException($"Scanner checksum mismatch on {grammar}/{mode}: Onisha={cOA}/{cOI} vs GregsEx={cG} (Onigwrap={cN})");

                double usN = MeasureUs(runN);
                double usG = MeasureUs(runG);
                double usOA = MeasureUs(runOA);
                double usOI = MeasureUs(runOI);
                double ratioN = usN / usOA;
                double ratioG = usG / usOA;
                geoNative *= ratioN;
                geoG *= ratioG;
                n++;
                Console.WriteLine($"| `{grammar}` | {mode} | {gregsList.Count} | {usN:F1} | {usG:F1} | {usOA:F1} | {usOI:F1} | **{ratioN:F2}x** | **{ratioG:F2}x** |");
            }

            BenchMode("Strings",
                () => { long s = 0; foreach (var l in lines) s += WalkN(l.AsMemory()); return s; },
                () => { long s = 0; foreach (var l in lines) s += WalkG(scG, l.AsMemory()); return s; },
                () => { long s = 0; foreach (var l in lines) s += WalkO(scOA, l.AsMemory()); return s; },
                () => { long s = 0; foreach (var l in lines) s += WalkO(scOI, l.AsMemory()); return s; });

            BenchMode("Arrays",
                () => { long s = 0; foreach (var a in arrays) s += WalkN(a); return s; },
                () => { long s = 0; foreach (var a in arrays) s += WalkG(scG, a); return s; },
                () => { long s = 0; foreach (var a in arrays) s += WalkO(scOA, a); return s; },
                () => { long s = 0; foreach (var a in arrays) s += WalkO(scOI, a); return s; });

            int tN = 0, tG = 0, tOA = 0, tOI = 0;
            BenchMode("LongLine",
                () => WalkN(longPair[tN ^= 1].AsMemory()),
                () => WalkG(scG, longPair[tG ^= 1].AsMemory()),
                () => WalkO(scOA, longPair[tOA ^= 1].AsMemory()),
                () => WalkO(scOI, longPair[tOI ^= 1].AsMemory()));
        }

        Console.WriteLine($"| **Geomean ({n} scanner cases)** | | | | | | | **{Math.Pow(geoNative, 1.0 / n):F2}x** | **{Math.Pow(geoG, 1.0 / n):F2}x** |");
        Console.WriteLine();
    }

    private static void RunSubexpressionCalls()
    {
        Console.WriteLine("## 3. C# Grammar Subexpression Calls (`\\g<name>`)");
        Console.WriteLine("| Rule | Onisha Engine | Onigwrap Native (us) | GregsEx (us) | Onisha T1 (us) | Onisha T0 (us) | vs Onigwrap | vs GregsEx |");
        Console.WriteLine("| :--- | :--- | ---: | ---: | ---: | ---: | ---: | ---: |");

        var (patterns, lines) = BenchmarkData.LoadCSharpCallCorpus();

        var nativeList = patterns.Select(p => new NativeORegex(p.Pattern, ignoreCase: false, multiline: false)).ToList();
        var onigList = patterns.Select(p => new OnigRegex(p.Pattern, OnigPatternOptions.CaptureGroup, OnigOptions.TextMate)).ToList();
        var onigInterpList = patterns.Select(p => new OnigRegex(p.Pattern, OnigPatternOptions.CaptureGroup, OnigOptions.Interpreted)).ToList();
        var gregsList = patterns.Select(p => OnigurumaPattern.Parse(p.Pattern, RegexProfiles.OnigurumaTextMate, OnigurumaCompileOptions.TextMate)).ToList();

        // Scanner over all call rules
        var scN = new NativeOnigScanner(patterns.Select(p => p.Pattern).ToArray());
        var scO = new OnigScanner(onigList);
        var scOI = new OnigScanner(onigInterpList);
        var scG = new OnigurumaScanner(gregsList);

        long ScanN()
        {
            long sum = 0;
            foreach (var line in lines)
            {
                if (line.Length == 0) continue;
                int p = 0;
                while (p <= line.Length)
                {
                    var m = scN.FindNextMatchSync(line, p);
                    if (m is null) break;
                    var c0 = m.GetCaptureIndices()[0];
                    sum += 1 + m.GetIndex() + c0.Start + c0.Length;
                    p = c0.Start + Math.Max(1, c0.Length);
                }
            }
            return sum;
        }
        long ScanO(OnigScanner sc)
        {
            long sum = 0;
            foreach (var line in lines)
            {
                int p = 0;
                while (p <= line.Length && sc.FindNextMatch(line, p, out int idx))
                {
                    var w = sc.Captures[0];
                    sum += 1 + idx + w.Index + w.Length;
                    p = w.Index + Math.Max(1, w.Length);
                }
            }
            return sum;
        }
        long ScanG(OnigurumaScanner sc)
        {
            long sum = 0;
            foreach (var line in lines)
            {
                int p = 0;
                while (p <= line.Length && sc.FindNextMatch(line, p, out int idx))
                {
                    var w = sc.Captures[0];
                    sum += 1 + idx + w.Index + w.Length;
                    p = w.Index + Math.Max(1, w.Length);
                }
            }
            return sum;
        }

        long chkSN = ScanN(), chkSG = ScanG(scG), chkSO = ScanO(scO), chkSOI = ScanO(scOI);
        if (chkSO != chkSG || chkSOI != chkSG)
            throw new InvalidOperationException($"Call scanner checksum mismatch: GregsEx={chkSG}, OnishaT1={chkSO}, OnishaT0={chkSOI}");
        _ = chkSN;
        double usSN = MeasureUs(ScanN);
        double usSG = MeasureUs(() => ScanG(scG));
        double usSO = MeasureUs(() => ScanO(scO));
        double usSOI = MeasureUs(() => ScanO(scOI));
        int t1Count = onigList.Count(r => r.IsTier1Compiled);
        Console.WriteLine($"| `scanner-all` ({patterns.Count} rules) | Tier-1 IL ({t1Count}/{patterns.Count}) | {usSN:F1} | {usSG:F1} | {usSO:F1} | {usSOI:F1} | **{usSN / usSO:F2}x** | **{usSG / usSO:F2}x** |");

        double geoN = 1.0, geoG = 1.0;
        for (int idx = 0; idx < patterns.Count; idx++)
        {
            string shortName = patterns[idx].Rule.Replace("repository.", "").Replace(".patterns", "");
            var nw = nativeList[idx];
            var wsO = onigList[idx].CreateWorkspace();
            var cO = new OnigCapture[onigList[idx].GroupCount];
            var wsOI = onigInterpList[idx].CreateWorkspace();
            var cOI = new OnigCapture[onigInterpList[idx].GroupCount];
            var wsG = gregsList[idx].CreateWorkspace();
            var cG = new RegexCapture[gregsList[idx].GroupCount];

            long RunN()
            {
                long sum = 0;
                foreach (var line in lines)
                {
                    if (line.Length == 0) continue;
                    int p = 0;
                    while (p <= line.Length)
                    {
                        var res = nw.SafeSearch(line.AsSpan(), p);
                        if (res is null) break;
                        int pos = res.LocationAt(0);
                        int len = res.LengthAt(0);
                        sum += 1 + pos + len;
                        p = pos + Math.Max(1, len);
                    }
                }
                return sum;
            }
            long RunO(OnigWorkspace ws, OnigCapture[] c)
            {
                long sum = 0;
                foreach (var line in lines)
                {
                    int p = 0;
                    while (p <= line.Length && ws.FindCaptures(line.AsSpan(), p, c, out _) == OnigSearchStatus.Match)
                    {
                        var r = c[0];
                        sum += 1 + r.Index + r.Length;
                        p = r.Index + Math.Max(1, r.Length);
                    }
                }
                return sum;
            }
            long RunG(OnigurumaWorkspace ws, RegexCapture[] c)
            {
                long sum = 0;
                foreach (var line in lines)
                {
                    int p = 0;
                    while (p <= line.Length && ws.FindCaptures(line.AsSpan(), p, c, out var r) == RegexSearchStatus.Match)
                    {
                        sum += 1 + r.Index + r.Length;
                        p = r.Index + Math.Max(1, r.Length);
                    }
                }
                return sum;
            }

            long chkN = RunN();
            long chkG = RunG(wsG, cG);
            if (RunO(wsO, cO) != chkG || RunO(wsOI, cOI) != chkG)
                throw new InvalidOperationException($"Call checksum mismatch on {shortName}: GregsEx={chkG}");
            _ = chkN;
            double usN = MeasureUs(RunN);
            double usG = MeasureUs(() => RunG(wsG, cG));
            double usO = MeasureUs(() => RunO(wsO, cO));
            double usOI = MeasureUs(() => RunO(wsOI, cOI));
            string eng = onigList[idx].IsTier1Compiled ? "Tier-1 IL" : "Tier-0 VM";
            geoN *= usN / usO;
            geoG *= usG / usO;
            Console.WriteLine($"| `{shortName}` | {eng} | {usN:F1} | {usG:F1} | {usO:F1} | {usOI:F1} | **{usN / usO:F2}x** | **{usG / usO:F2}x** |");
        }
        Console.WriteLine($"| **Geomean ({patterns.Count} rules)** | | | | | | **{Math.Pow(geoN, 1.0 / patterns.Count):F2}x** | **{Math.Pow(geoG, 1.0 / patterns.Count):F2}x** |");
        Console.WriteLine();
    }

    private static void RunKeywordAlternations()
    {
        Console.WriteLine("## 4. Keyword Alternations (50 & 400 Words, Case-Sensitive & Ignore-Case)");
        Console.WriteLine("| Benchmark | Onigwrap Native (us) | GregsEx (us) | Onisha T1 (us) | Onisha T0 (us) | vs Onigwrap | vs GregsEx |");
        Console.WriteLine("| :--- | ---: | ---: | ---: | ---: | ---: | ---: |");

        foreach (int words in new[] { 50, 400 })
        foreach (bool ic in new[] { false, true })
        {
            var (pattern, line) = BenchmarkData.BuildKeywordAlternation(words, ic);
            var nw = new NativeORegex(pattern, ignoreCase: false, multiline: false);
            var wsO1 = new OnigRegex(pattern, OnigPatternOptions.CaptureGroup, OnigOptions.Compiled).CreateWorkspace();
            var wsO0 = new OnigRegex(pattern, OnigPatternOptions.CaptureGroup, OnigOptions.Interpreted).CreateWorkspace();
            var wsG = OnigurumaPattern.Parse(pattern, RegexProfiles.OnigurumaTextMate, OnigurumaCompileOptions.TextMate).CreateWorkspace();

            int RunN()
            {
                int c = 0, p = 0;
                while (p <= line.Length)
                {
                    var res = nw.SafeSearch(line.AsSpan(), p);
                    if (res is null) break;
                    c++;
                    p = res.LocationAt(0) + Math.Max(res.LengthAt(0), 1);
                }
                return c;
            }
            int RunO(OnigWorkspace ws)
            {
                int c = 0, p = 0;
                while (p <= line.Length && ws.Find(line.AsSpan(), p, out var m) == OnigSearchStatus.Match)
                {
                    c++;
                    p = m.Index + Math.Max(m.Length, 1);
                }
                return c;
            }
            int RunG()
            {
                int c = 0, p = 0;
                while (p <= line.Length && wsG.Find(line.AsSpan(), p, out var m) == RegexSearchStatus.Match)
                {
                    c++;
                    p = m.Index + Math.Max(m.Length, 1);
                }
                return c;
            }

            int chkN = RunN(), chkG = RunG();
            if (RunO(wsO1) != chkG || RunO(wsO0) != chkG || chkN != chkG)
                throw new InvalidOperationException($"Keyword mismatch: {words}/{ic} (Onigwrap={chkN}, GregsEx={chkG})");

            double usN = MeasureUs(() => (long)RunN());
            double usG = MeasureUs(() => (long)RunG());
            double usO1 = MeasureUs(() => (long)RunO(wsO1));
            double usO0 = MeasureUs(() => (long)RunO(wsO0));
            Console.WriteLine($"| `Keywords({words}, IC={ic})` | {usN:F2} | {usG:F2} | {usO1:F2} | {usO0:F2} | **{usN / usO1:F2}x** | **{usG / usO1:F2}x** |");
        }
        Console.WriteLine();
    }

    private static void RunIgnoreCaseParse()
    {
        Console.WriteLine("## 5. Pattern Parsing & Caching (Ignore-Case Keyword Alternations)");
        Console.WriteLine("| Benchmark | Onigwrap Native (us) | GregsEx Parse (us) | Onisha Uncached (us) | Onisha Cached (us) | Uncached vs Onigwrap | Cached vs Onigwrap | Uncached vs GregsEx |");
        Console.WriteLine("| :--- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |");

        var uncachedOpts = OnigOptions.TextMate with { UseCache = false };
        foreach (int words in new[] { 200, 800 })
        {
            string pat = BenchmarkData.BuildIgnoreCaseParsePattern(words);
            // Warm cache
            _ = new OnigRegex(pat, OnigPatternOptions.CaptureGroup, OnigOptions.TextMate);

            double usN = MeasureUs(() => new NativeORegex(pat, ignoreCase: false, multiline: false).Valid ? 1L : 0L);
            double usG = MeasureUs(() => OnigurumaPattern.Parse(pat, RegexProfiles.OnigurumaTextMate, OnigurumaCompileOptions.TextMate).GroupCount);
            double usOU = MeasureUs(() => new OnigRegex(pat, OnigPatternOptions.CaptureGroup, uncachedOpts).GroupCount);
            double usOC = MeasureUs(() => new OnigRegex(pat, OnigPatternOptions.CaptureGroup, OnigOptions.TextMate).GroupCount);

            Console.WriteLine($"| `IgnoreCaseParse({words} words)` | {usN:F1} | {usG:F1} | {usOU:F1} | {usOC:F3} | **{usN / usOU:F2}x** | **{usN / usOC:F0}x** | **{usG / usOU:F2}x** |");
        }
        Console.WriteLine();
    }

    private static void RunBacktracking()
    {
        Console.WriteLine("## 6. Pathological Backtracking & ReDoS Protection");
        Console.WriteLine("| Benchmark | Onigwrap Native (us) | GregsEx (us) | Onisha Auto (us) | vs Onigwrap | vs GregsEx |");
        Console.WriteLine("| :--- | ---: | ---: | ---: | ---: | ---: |");

        const string quoteRule = @"(q|Q)(x|exec|w|words|ww|quotewords|v|val|q|single|qq|double|s|scalar|a|array|h|hash|f|function|c|closure|b|blackslash|regexp|substr|trans|codes|p|path)*\s*:?(x|exec|w|words|ww|quotewords|v|val|q|single|qq|double|s|scalar|a|array|h|hash|f|function|c|closure|b|blackslash|regexp|substr|trans|codes|p|path)*\s*\(\(";
        const string fuzzLine = "wwqqwwwwwwwwwwwwwwwwwwwwquotewordswwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwthrows_okwwwwwwwwgetloginwwheredocwwwwwwww/>wwwwwwwwww{ww[[wwww((wwwwww wwww]wwKEEPwwxxwwww/wwwwwwygawwwwwwwwq4uncy70vwwwwww[wwrr9b4yndwwwwww*/wwwwwwwwwwsupersedewwwwwwwwwwwwwwww'wwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwww\twwww6n9d2gwwwwasecwwwwxxwwww>wwasinhwwwwwwwwwwwwßwwwwww\"wwwwwwwwwwwwwwwwww\"wwww6mww>wwwwwwwwforkwwwwvwwww'wwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwwGraphemewwRangewwwwwwis_deeplywwwwwwwwwwwwwwwwwwwwwwwwrewinddirwwwwww[wwwwwwwwwwwwwwwwww\"wwwwwwwwwwwwww]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]]";

        var nQuote = new NativeORegex(quoteRule, ignoreCase: false, multiline: false);
        var oQuote = new OnigRegex(quoteRule, OnigPatternOptions.CaptureGroup, OnigOptions.TextMate).CreateWorkspace();
        var gQuote = OnigurumaPattern.Parse(quoteRule, RegexProfiles.OnigurumaTextMate).CreateWorkspace();
        double usNQ = MeasureUs(() => nQuote.SafeSearch(fuzzLine.AsSpan(), 0) is null ? 0L : 1L);
        double usGQ = MeasureUs(() => (long)gQuote.Find(fuzzLine.AsSpan(), 0, out _));
        double usOQ = MeasureUs(() => (long)oQuote.Find(fuzzLine.AsSpan(), 0, out _));
        Console.WriteLine($"| `Perl6QuoteRule` | {usNQ:F2} | {usGQ:F2} | {usOQ:F2} | **{usNQ / usOQ:F1}x** | **{usGQ / usOQ:F2}x** |");

        string reducedIn = "q" + new string('w', 22) + "x((";
        var nRed = new NativeORegex(@"q(w|ww)*(w|ww)*\(\(", ignoreCase: false, multiline: false);
        var oRed = new OnigRegex(@"q(w|ww)*(w|ww)*\(\(", OnigPatternOptions.CaptureGroup, OnigOptions.TextMate).CreateWorkspace();
        var gRed = OnigurumaPattern.Parse(@"q(w|ww)*(w|ww)*\(\(", RegexProfiles.OnigurumaTextMate).CreateWorkspace();
        double usNR = MeasureUs(() => nRed.SafeSearch(reducedIn.AsSpan(), 0) is null ? 0L : 1L);
        double usGR = MeasureUs(() => (long)gRed.Find(reducedIn.AsSpan(), 0, out _));
        double usOR = MeasureUs(() => (long)oRed.Find(reducedIn.AsSpan(), 0, out _));
        Console.WriteLine($"| `ReducedAmbiguousStars` | {usNR:F2} | {usGR:F2} | {usOR:F2} | **{usNR / usOR:F1}x** | **{usGR / usOR:F2}x** |");

        string redosIn = new string('a', 30) + "!";
        var nRedos = new NativeORegex(@"(a+)+b", ignoreCase: false, multiline: false);
        var oRedos = new OnigRegex(@"(a+)+b", OnigPatternOptions.None, OnigOptions.TextMate).CreateWorkspace();
        var gRedos = OnigurumaPattern.Parse(@"(a+)+b", RegexProfiles.Oniguruma).CreateWorkspace();
        double usNRedos = MeasureUs(() => nRedos.SafeSearch(redosIn.AsSpan(), 0) is null ? 0L : 1L);
        double usGRedos = MeasureUs(() => (long)gRedos.Find(redosIn.AsSpan(), 0, out _));
        double usORedos = MeasureUs(() => (long)oRedos.Find(redosIn.AsSpan(), 0, out _));
        Console.WriteLine($"| `ReDoS (a+)+b on a^30!` | {usNRedos:F2} | {usGRedos:F2} | {usORedos:F2} | **{usNRedos / usORedos:F1}x** | **{usGRedos / usORedos:F1}x** |");

        var oLim = new OnigOptions { ExecutionMode = OnigExecutionMode.Interpreted, MaxWork = 100_000, UseCache = false };
        var gLim = new OnigurumaCompileOptions(defaultMatchLimits: new RegexMatchLimits(maxWork: 100_000));
        var oGive = new OnigScanner([new OnigRegex(@"(x+x+)+(?=a)b|y", OnigPatternOptions.CaptureGroup, oLim)]);
        var gGive = new OnigurumaScanner([OnigurumaPattern.Parse(@"(x+x+)+(?=a)b|y", RegexProfiles.OnigurumaTextMate, gLim)]);
        string giveLine = new string('x', 64) + "ay";

        double usGGive = MeasureUs(() =>
        {
            var s = new string(giveLine.ToCharArray());
            int m = 0;
            for (int off = 0; off < 64; off++) m += gGive.FindNextMatch(s, off, out _) ? 0 : 1;
            return m;
        });
        double usOGive = MeasureUs(() =>
        {
            var s = new string(giveLine.ToCharArray());
            int m = 0;
            for (int off = 0; off < 64; off++) m += oGive.FindNextMatch(s, off, out _) ? 0 : 1;
            return m;
        });
        Console.WriteLine($"| `ScannerGiveUpAcrossOffsets` | N/A | {usGGive:F1} | {usOGive:F1} | N/A | **{usGGive / usOGive:F2}x** |");
        Console.WriteLine();
    }

    private static void RunRegressions()
    {
        Console.WriteLine("## 7. Regression Benchmarks (Tier-1 IL Calls, Fast-Fail Prefilters & Multi-Fold Tables)");
        Console.WriteLine("| Case | Onisha Engine | Onigwrap Native (us) | GregsEx Auto (us) | Onisha T1 (us) | Onisha T0 (us) | vs Onigwrap | vs GregsEx | T1 vs T0 |");
        Console.WriteLine("| :--- | :--- | ---: | ---: | ---: | ---: | ---: | ---: | ---: |");

        var cases = BenchmarkData.LoadRegressionCases();
        double geoNative = 1.0, geoAuto = 1.0, geoTier = 1.0;

        foreach (var (name, pattern, lines) in cases)
        {
            var nw = new NativeORegex(pattern, ignoreCase: false, multiline: false);
            var oT1 = new OnigRegex(pattern, OnigPatternOptions.CaptureGroup, OnigOptions.Compiled);
            var oT0 = new OnigRegex(pattern, OnigPatternOptions.CaptureGroup, OnigOptions.Interpreted);
            var gAuto = OnigurumaPattern.Parse(pattern, RegexProfiles.OnigurumaTextMate, OnigurumaCompileOptions.TextMate);

            var wsT1 = oT1.CreateWorkspace();
            var cT1 = new OnigCapture[oT1.GroupCount];
            var wsT0 = oT0.CreateWorkspace();
            var cT0 = new OnigCapture[oT0.GroupCount];
            var wsG = gAuto.CreateWorkspace();
            var cG = new RegexCapture[gAuto.GroupCount];

            long RunN()
            {
                long sum = 0;
                for (int i = 0; i < lines.Length; i++)
                {
                    var line = lines[i];
                    if (line.Length == 0) continue;
                    int p = 0;
                    while (p <= line.Length)
                    {
                        var res = nw.SafeSearch(line.AsSpan(), p);
                        if (res is null) break;
                        int idx = res.LocationAt(0);
                        int len = res.LengthAt(0);
                        sum += 1 + idx + len;
                        p = idx + Math.Max(1, len);
                    }
                }
                return sum;
            }
            long RunO(OnigWorkspace ws, OnigCapture[] caps)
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
            long RunG()
            {
                long sum = 0;
                for (int i = 0; i < lines.Length; i++)
                {
                    var line = lines[i];
                    int p = 0;
                    while (p <= line.Length && wsG.FindCaptures(line.AsSpan(), p, cG, out var r) == RegexSearchStatus.Match)
                    {
                        sum += 1 + r.Index + r.Length;
                        p = r.Index + Math.Max(1, r.Length);
                    }
                }
                return sum;
            }

            long chkN = RunN();
            long chkG = RunG();
            long chk1 = RunO(wsT1, cT1);
            long chk0 = RunO(wsT0, cT0);
            if (chk1 != chkG || chk0 != chkG || chkN != chkG)
                throw new InvalidOperationException($"Regression checksum mismatch on {name}: Onigwrap={chkN}, T1={chk1}, T0={chk0}, GregsEx={chkG}");

            double usN = MeasureUs(RunN);
            double usG = MeasureUs(RunG);
            double usT1 = MeasureUs(() => RunO(wsT1, cT1));
            double usT0 = MeasureUs(() => RunO(wsT0, cT0));
            string eng = oT1.IsSpecializedFastPath ? "SIMD FastPath"
                : oT1.IsTier1Compiled ? $"Tier-1 IL ({oT1.PrefilterKind})"
                : $"Tier-0 VM ({oT1.PrefilterKind})";
            double ratioN = usN / usT1;
            double ratioG = usG / usT1;
            double ratioT = usT0 / usT1;
            geoNative *= ratioN;
            geoAuto *= ratioG;
            geoTier *= ratioT;

            Console.WriteLine($"| `{name}` | {eng} | {usN:F1} | {usG:F1} | {usT1:F1} | {usT0:F1} | **{ratioN:F2}x** | **{ratioG:F2}x** | **{ratioT:F2}x** |");
        }

        Console.WriteLine($"| **Geomean ({cases.Length} cases)** | | | | | | **{Math.Pow(geoNative, 1.0 / cases.Length):F2}x** | **{Math.Pow(geoAuto, 1.0 / cases.Length):F2}x** | **{Math.Pow(geoTier, 1.0 / cases.Length):F2}x** |");
        Console.WriteLine();
    }

    private static double MeasureUs(Func<long> action)
    {
        // Warmup (at least 1 run; skip long warmup loops if a single pathological call already exceeds WarmupMs)
        var sw = Stopwatch.StartNew();
        long sink = 0;
        int iters = 0;
        while ((sw.ElapsedMilliseconds < WarmupMs || iters < 3) && (iters == 0 || sw.ElapsedMilliseconds < 1_000))
        {
            sink ^= action();
            iters++;
        }

        // Calibrate batch size for ~RoundMs per round
        double perIterMs = sw.Elapsed.TotalMilliseconds / iters;
        int rounds = perIterMs > 250.0 ? 3 : Rounds;
        int batch = Math.Max(1, (int)Math.Min(1_000_000, RoundMs / Math.Max(perIterMs, 0.0001)));

        double[] samples = new double[rounds];
        for (int r = 0; r < rounds; r++)
        {
            sw.Restart();
            for (int i = 0; i < batch; i++)
                sink ^= action();
            sw.Stop();
            samples[r] = sw.Elapsed.TotalMilliseconds * 1000.0 / batch;
        }
        if (sink == long.MinValue) Console.Write("");
        Array.Sort(samples);
        return samples[rounds / 2];
    }
}
