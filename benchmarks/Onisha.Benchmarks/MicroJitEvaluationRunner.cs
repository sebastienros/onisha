using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
#if !NETFRAMEWORK
using MicroJit.Runtime;
#endif

namespace Onisha.Benchmarks;

/// <summary>
/// Comprehensive performance &amp; memory evaluation comparing Onisha's MicroJit native mode
/// against Interpreted, NoIl (AOT Tier-0 + MicroJit), Compiled (Tier-2 DynamicMethod IL), Linear, and .NET RegexOptions.Compiled.
/// Run with: <c>dotnet run -c Release --project benchmarks/Onisha.Benchmarks -- --microjit</c>
/// </summary>
public static class MicroJitEvaluationRunner
{
    private readonly struct EvalCase
    {
        public readonly string Name;
        public readonly string Pattern;
        public readonly OnigPatternOptions PatOpts;
        public readonly string ShortInput;

        public EvalCase(string name, string pattern, OnigPatternOptions patOpts, string shortInput)
        {
            Name = name;
            Pattern = pattern;
            PatOpts = patOpts;
            ShortInput = shortInput;
        }
    }

    private static readonly EvalCase[] Cases =
    [
        new("IsoDate", @"(\d{4})-(\d{2})-(\d{2})", OnigPatternOptions.CaptureGroup, "Date: 2026-12-13"),
        new("Email", @"[a-zA-Z0-9._%+-]+@[a-zA-Z0-9.-]+\.[a-zA-Z]{2,}", OnigPatternOptions.CaptureGroup, "alice.smith@example.com"),
        new("Url", @"https?://[^\s/$.?#].[^\s]*", OnigPatternOptions.CaptureGroup, "https://api.example.com/v2/orders"),
        new("IPv4", @"\b(?:(?:25[0-5]|2[0-4]\d|[01]?\d\d?)\.){3}(?:25[0-5]|2[0-4]\d|[01]?\d\d?)\b", OnigPatternOptions.CaptureGroup, "192.168.10.42"),
        new("JsonString", "\"([^\"\\\\]|\\\\.)*\"", OnigPatternOptions.CaptureGroup, "\"ORD-994821-XYZ\""),
        new("HtmlTagBackref", @"<([a-zA-Z][a-zA-Z0-9]*)\b[^>]*>(.*?)</\1>", OnigPatternOptions.CaptureGroup | OnigPatternOptions.Multiline, "<span>Hello World</span>"),
        new("AsciiIC", @"info\s+\[([a-z-]+)\]", OnigPatternOptions.CaptureGroup | OnigPatternOptions.IgnoreCase, "2026-12-13 INFO  [auth-svc]"),
        new("LineStartDate", @"^2026-\d{2}-\d{2}", OnigPatternOptions.CaptureGroup, "foo\n2026-12-13 bar"),
        new("TmFuncCall", @"\b(?!_)[a-zA-Z_][a-zA-Z0-9_]*(?=\s*\()", OnigPatternOptions.CaptureGroup, "RenderToken(count)"),
        new("TmKeywords", @"\b(bool|s?byte|u?short|n?u?int|u?long|float|double|decimal|char|string|object|void|dynamic)\b", OnigPatternOptions.CaptureGroup, "public static string Name"),
    ];

    private static string BuildCorpus()
    {
        var sb = new StringBuilder(48_000);
        string[] lines =
        [
            "2026-12-13 10:15:42 INFO  [auth-svc] User alice.smith+prod@example-corp.co.uk logged in from 192.168.10.42 in 12ms",
            "2026-12-13 10:15:43 WARN  [gateway] Slow request GET https://api.example.com/v2/orders?limit=50&sort=desc status=200",
            "2026-12-13 10:15:44 INFO  [billing] Charged $149.95 to order \"ORD-994821-XYZ\" for customer bob_jones@acme.org",
            "2026-12-13 10:15:45 DEBUG [parser] Payload: <div class=\"card\"><span>Hello World</span></div> latency=4ms",
            "2026-12-13 10:15:46 ERROR [worker] Retry failed for host 10.240.88.199 ref=https://status.internal.net/inc/404",
            "public static string RenderToken(int count, double latency) => FormatValue(count, latency);",
            "The quick brown fox jumps over the lazy dog while Inspector Lestrade reviews case notes in London.",
            "Configuration: max_connections = 256, timeout_ms = 5000, retry_policy = exponential, region = us-west-2.",
        ];
        for (int rep = 0; rep < 54; rep++)
        {
            foreach (var line in lines)
            {
                sb.Append(line);
                sb.Append('\n');
            }
        }
        sb.Append("2026-12-31 23:59:59 INFO [final] Sherlock Holmes solved the mystery at final.boss@bakerstreet.uk for $999.00!\n");
        return sb.ToString();
    }

    public static void Run()
    {
        string corpus = BuildCorpus();
        Console.WriteLine($"Onisha MicroJit Evaluation | .NET {Environment.Version} | {RuntimeInformation.OSArchitecture} | Corpus = {corpus.Length:N0} chars");
        Console.WriteLine($"IsDynamicCodeSupported={OnigRegex.IsDynamicCodeSupported} | IsMicroJitSupported={OnigRegex.IsMicroJitSupported}");
        Console.WriteLine();

        RunHotGlobalCountBenchmarks(corpus);
        Console.WriteLine();
        RunHotNoMatchSearchBenchmarks();
        Console.WriteLine();
        RunTextMateLineBenchmarks();
        Console.WriteLine();
        RunShortStringBenchmarks();
        Console.WriteLine();
        RunColdCompileBenchmarks();
        Console.WriteLine();
        RunMemoryVerification();
    }

    private static double MeasureMedianUs(Action action, int warmupIters, int batchIters, int rounds = 7)
    {
        for (int i = 0; i < warmupIters; i++) action();
        var samples = new double[rounds];
        for (int r = 0; r < rounds; r++)
        {
            var sw = Stopwatch.StartNew();
            for (int i = 0; i < batchIters; i++) action();
            sw.Stop();
            samples[r] = (sw.Elapsed.TotalMilliseconds * 1000.0) / batchIters;
        }
        Array.Sort(samples);
        return samples[rounds / 2];
    }

    private static double MeasureMedianNs(Action action, int warmupIters, int batchIters, int rounds = 7)
        => MeasureMedianUs(action, warmupIters, batchIters, rounds) * 1000.0;

    private static void RunHotGlobalCountBenchmarks(string corpus)
    {
        Console.WriteLine("=== 1. Hot Global Count (~45 KB Corpus, median us/call) ===");
        Console.WriteLine($"{"Workload",-16} | {"Matches",7} | {"Interp",9} | {"NoIl(AOT)",9} | {"MicroJit",9} | {"Tier2 IL",9} | {".NET Comp",9} | {"MJ/Interp",9} | {"MJ/IL",7}");
        Console.WriteLine(new string('-', 104));

        int sink = 0;
        foreach (var c in Cases)
        {
            var reInterp = new OnigRegex(c.Pattern, c.PatOpts, OnigOptions.Interpreted with { UseCache = false });
            var reNoIl = new OnigRegex(c.Pattern, c.PatOpts, OnigOptions.NoIl with { UseCache = false });
            var reMj = new OnigRegex(c.Pattern, c.PatOpts, OnigOptions.MicroJit with { UseCache = false });
            var reIl = new OnigRegex(c.Pattern, c.PatOpts, OnigOptions.Compiled with { UseCache = false });

            var netOpts = RegexOptions.Compiled
                | ((c.PatOpts & OnigPatternOptions.IgnoreCase) != 0 ? RegexOptions.IgnoreCase : 0)
                | ((c.PatOpts & OnigPatternOptions.Multiline) != 0 ? RegexOptions.Singleline : 0)
                | (c.Name == "LineStartDate" ? RegexOptions.Multiline : 0);
            var netRx = new Regex(c.Pattern, netOpts);

            int cnt = reMj.Count(corpus.AsSpan());
            if (cnt != reInterp.Count(corpus.AsSpan()) || cnt != reIl.Count(corpus.AsSpan()))
                throw new InvalidOperationException($"Count mismatch on {c.Name}: Interp={reInterp.Count(corpus.AsSpan())}, IL={reIl.Count(corpus.AsSpan())}, MJ={cnt}");

            for (int i = 0; i < 6; i++) _ = reNoIl.Count(corpus.AsSpan());

            int batch = c.Name is "IPv4" or "HtmlTagBackref" or "TmFuncCall" or "TmKeywords" ? 30 : 100;
            double usInterp = MeasureMedianUs(() => sink ^= reInterp.Count(corpus.AsSpan()), 8, batch);
            double usNoIl = MeasureMedianUs(() => sink ^= reNoIl.Count(corpus.AsSpan()), 8, batch);
            double usMj = MeasureMedianUs(() => sink ^= reMj.Count(corpus.AsSpan()), 8, batch);
            double usIl = MeasureMedianUs(() => sink ^= reIl.Count(corpus.AsSpan()), 8, batch);
#if NETFRAMEWORK
            double usNet = MeasureMedianUs(() => sink ^= netRx.Matches(corpus).Count, 8, batch);
#else
            double usNet = MeasureMedianUs(() => sink ^= netRx.Count(corpus.AsSpan()), 8, batch);
#endif

            Console.WriteLine($"{c.Name,-16} | {cnt,7} | {usInterp,7:F1}us | {usNoIl,7:F1}us | {usMj,7:F1}us | {usIl,7:F1}us | {usNet,7:F1}us | {usInterp / usMj,8:F2}x | {usIl / usMj,6:F2}x");
        }
        GC.KeepAlive(sink);
    }

    private static void RunHotNoMatchSearchBenchmarks()
    {
        Console.WriteLine("=== 2. Hot Single-Match Full-Scan (45 KB No-Match Haystack, median us/call) ===");
        Console.WriteLine($"{"Workload",-16} | {"MJ?",4} | {"Interp",9} | {"NoIl(AOT)",9} | {"MicroJit",9} | {"Tier2 IL",9} | {"Linear",9} | {"MJ/Interp",9} | {"MJ/IL",7}");
        Console.WriteLine(new string('-', 104));

        string noMatchCorpus = new string('x', 45_000);
        int sink = 0;

        foreach (var c in Cases)
        {
            var reInterp = new OnigRegex(c.Pattern, c.PatOpts, OnigOptions.Interpreted with { UseCache = false });
            var reNoIl = new OnigRegex(c.Pattern, c.PatOpts, OnigOptions.NoIl with { UseCache = false });
            var reMj = new OnigRegex(c.Pattern, c.PatOpts, OnigOptions.MicroJit with { UseCache = false });
            var reIl = new OnigRegex(c.Pattern, c.PatOpts, OnigOptions.Compiled with { UseCache = false });
            var reLin = new OnigRegex(c.Pattern, c.PatOpts, OnigOptions.Linear with { UseCache = false });

            for (int i = 0; i < 6; i++)
            {
                _ = reNoIl.IsMatch(noMatchCorpus.AsSpan());
                _ = reLin.IsMatch(noMatchCorpus.AsSpan());
            }

            double usInterp = MeasureMedianUs(() => sink ^= reInterp.IsMatch(noMatchCorpus.AsSpan()) ? 1 : 0, 10, 150);
            double usNoIl = MeasureMedianUs(() => sink ^= reNoIl.IsMatch(noMatchCorpus.AsSpan()) ? 1 : 0, 10, 150);
            double usMj = MeasureMedianUs(() => sink ^= reMj.IsMatch(noMatchCorpus.AsSpan()) ? 1 : 0, 10, 150);
            double usIl = MeasureMedianUs(() => sink ^= reIl.IsMatch(noMatchCorpus.AsSpan()) ? 1 : 0, 10, 150);
            double usLin = MeasureMedianUs(() => sink ^= reLin.IsMatch(noMatchCorpus.AsSpan()) ? 1 : 0, 10, 150);

            Console.WriteLine($"{c.Name,-16} | {(reMj.IsMicroJitCompiled ? "yes" : "no"),4} | {usInterp,7:F2}us | {usNoIl,7:F2}us | {usMj,7:F2}us | {usIl,7:F2}us | {usLin,7:F2}us | {usInterp / usMj,8:F2}x | {usIl / usMj,6:F2}x");
        }
        GC.KeepAlive(sink);
    }

    private static void RunTextMateLineBenchmarks()
    {
        Console.WriteLine("=== 3. Real TextMate Shapes over C# Source Lines (1,000 lines, workspace FindCaptures, median us/pass) ===");
        Console.WriteLine($"{"Shape",-22} | {"MJ?",4} | {"Interp",9} | {"NoIl(AOT)",9} | {"MicroJit",9} | {"Tier2 IL",9} | {"MJ/Interp",9} | {"MJ/IL",7}");
        Console.WriteLine(new string('-', 98));

        string[] lines = BenchmarkData.LoadCSharpLines().Take(1000).ToArray();
        int sink = 0;

        foreach (var (name, pattern) in BenchmarkData.TextMateShapes)
        {
            var reInterp = new OnigRegex(pattern, OnigPatternOptions.CaptureGroup, OnigOptions.Interpreted with { UseCache = false });
            var reNoIl = new OnigRegex(pattern, OnigPatternOptions.CaptureGroup, OnigOptions.NoIl with { UseCache = false });
            var reMj = new OnigRegex(pattern, OnigPatternOptions.CaptureGroup, OnigOptions.MicroJit with { UseCache = false });
            var reIl = new OnigRegex(pattern, OnigPatternOptions.CaptureGroup, OnigOptions.Compiled with { UseCache = false });

            var wsInterp = reInterp.CreateWorkspace();
            var wsNoIl = reNoIl.CreateWorkspace();
            var wsMj = reMj.CreateWorkspace();
            var wsIl = reIl.CreateWorkspace();
            var caps = new OnigCapture[reInterp.GroupCount];

            int RunPass(OnigWorkspace ws)
            {
                int hits = 0;
                for (int i = 0; i < lines.Length; i++)
                {
                    if (ws.FindCaptures(lines[i].AsSpan(), 0, caps, out _) == OnigSearchStatus.Match)
                        hits++;
                }
                return hits;
            }

            int hI = RunPass(wsInterp);
            int hM = RunPass(wsMj);
            int hIl = RunPass(wsIl);
            if (hI != hM || hI != hIl)
                throw new InvalidOperationException($"TextMate mismatch on {name}: Interp={hI}, MJ={hM}, IL={hIl}");
            _ = RunPass(wsNoIl);

            double usInterp = MeasureMedianUs(() => sink ^= RunPass(wsInterp), 4, 20);
            double usNoIl = MeasureMedianUs(() => sink ^= RunPass(wsNoIl), 4, 20);
            double usMj = MeasureMedianUs(() => sink ^= RunPass(wsMj), 4, 20);
            double usIl = MeasureMedianUs(() => sink ^= RunPass(wsIl), 4, 20);

            Console.WriteLine($"{name,-22} | {(reMj.IsMicroJitCompiled ? "yes" : "no"),4} | {usInterp,7:F1}us | {usNoIl,7:F1}us | {usMj,7:F1}us | {usIl,7:F1}us | {usInterp / usMj,8:F2}x | {usIl / usMj,6:F2}x");
        }

        // Real OnigScanner grammar benchmark (TypeScript grammar lines)
        var (tsPats, tsLines) = BenchmarkData.LoadGrammarCorpus(BenchmarkData.GrammarFirstLines["typescript"]);
        string[] scannerPats = tsPats.Take(32).ToArray();
        var scInterp = new OnigScanner(scannerPats, OnigPatternOptions.CaptureGroup, OnigOptions.Interpreted with { UseCache = false });
        var scNoIl = new OnigScanner(scannerPats, OnigPatternOptions.CaptureGroup, OnigOptions.NoIl with { UseCache = false });
        var scMj = new OnigScanner(scannerPats, OnigPatternOptions.CaptureGroup, OnigOptions.MicroJit with { UseCache = false });
        var scIl = new OnigScanner(scannerPats, OnigPatternOptions.CaptureGroup, OnigOptions.Compiled with { UseCache = false });

        int TokenizeAll(OnigScanner sc)
        {
            int tokens = 0;
            for (int l = 0; l < tsLines.Length; l++)
            {
                string line = tsLines[l];
                int pos = 0;
                while (pos < line.Length && sc.FindNextMatch(line, pos, out _))
                {
                    tokens++;
                    var c0 = sc.Captures[0];
                    pos = c0.Length == 0 ? c0.Index + 1 : c0.Index + c0.Length;
                }
            }
            return tokens;
        }

        int tokI = TokenizeAll(scInterp);
        int tokM = TokenizeAll(scMj);
        int tokIl = TokenizeAll(scIl);
        if (tokI != tokM || tokI != tokIl)
            throw new InvalidOperationException($"Scanner mismatch: Interp={tokI}, MJ={tokM}, IL={tokIl}");
        _ = TokenizeAll(scNoIl);

        double scUsInterp = MeasureMedianUs(() => sink ^= TokenizeAll(scInterp), 4, 20);
        double scUsNoIl = MeasureMedianUs(() => sink ^= TokenizeAll(scNoIl), 4, 20);
        double scUsMj = MeasureMedianUs(() => sink ^= TokenizeAll(scMj), 4, 20);
        double scUsIl = MeasureMedianUs(() => sink ^= TokenizeAll(scIl), 4, 20);
        Console.WriteLine($"{"OnigScanner(ts32)",-22} | {"mix",4} | {scUsInterp,7:F1}us | {scUsNoIl,7:F1}us | {scUsMj,7:F1}us | {scUsIl,7:F1}us | {scUsInterp / scUsMj,8:F2}x | {scUsIl / scUsMj,6:F2}x");
        GC.KeepAlive(sink);
    }

    private static void RunShortStringBenchmarks()
    {
        Console.WriteLine("=== 4. Short-String Validation (~15-40 chars, median ns/call) ===");
        Console.WriteLine($"{"Workload",-20} | {"Op",-8} | {"Interp",9} | {"NoIl(AOT)",9} | {"MicroJit",9} | {"Tier2 IL",9} | {"MJ/Interp",9} | {"MJ/IL",7}");
        Console.WriteLine(new string('-', 98));

        int sink = 0;
        foreach (var c in Cases)
        {
            var reInterp = new OnigRegex(c.Pattern, c.PatOpts, OnigOptions.Interpreted with { UseCache = false });
            var reNoIl = new OnigRegex(c.Pattern, c.PatOpts, OnigOptions.NoIl with { UseCache = false });
            var reMj = new OnigRegex(c.Pattern, c.PatOpts, OnigOptions.MicroJit with { UseCache = false });
            var reIl = new OnigRegex(c.Pattern, c.PatOpts, OnigOptions.Compiled with { UseCache = false });

            for (int i = 0; i < 8; i++) _ = reNoIl.IsMatch(c.ShortInput.AsSpan());

            double nsInterp = MeasureMedianNs(() => sink ^= reInterp.IsMatch(c.ShortInput.AsSpan()) ? 1 : 0, 500, 20_000);
            double nsNoIl = MeasureMedianNs(() => sink ^= reNoIl.IsMatch(c.ShortInput.AsSpan()) ? 1 : 0, 500, 20_000);
            double nsMj = MeasureMedianNs(() => sink ^= reMj.IsMatch(c.ShortInput.AsSpan()) ? 1 : 0, 500, 20_000);
            double nsIl = MeasureMedianNs(() => sink ^= reIl.IsMatch(c.ShortInput.AsSpan()) ? 1 : 0, 500, 20_000);

            Console.WriteLine($"{c.Name,-20} | {"IsMatch",-8} | {nsInterp,7:F1}ns | {nsNoIl,7:F1}ns | {nsMj,7:F1}ns | {nsIl,7:F1}ns | {nsInterp / nsMj,8:F2}x | {nsIl / nsMj,6:F2}x");
        }
        GC.KeepAlive(sink);
    }

    private static void RunColdCompileBenchmarks()
    {
        Console.WriteLine("=== 5. Cold Compile + First Match Latency (UseCache = false, median us/pattern) ===");
        Console.WriteLine($"{"Workload",-16} | {"Interp",10} | {"MicroJit",10} | {"Tier2 IL",10} | {"IL/MJ Speedup",13} | {"MJ Overhead vs Interp",21}");
        Console.WriteLine(new string('-', 95));

        int sink = 0;
        foreach (var c in Cases)
        {
            double usInterp = MeasureMedianUs(() =>
            {
                var r = new OnigRegex(c.Pattern, c.PatOpts, OnigOptions.Interpreted with { UseCache = false });
                sink ^= r.IsMatch(c.ShortInput.AsSpan()) ? 1 : 0;
            }, 10, 40);

            double usMj = MeasureMedianUs(() =>
            {
                var r = new OnigRegex(c.Pattern, c.PatOpts, OnigOptions.MicroJit with { UseCache = false });
                sink ^= r.IsMatch(c.ShortInput.AsSpan()) ? 1 : 0;
            }, 10, 40);

            double usIl = MeasureMedianUs(() =>
            {
                var r = new OnigRegex(c.Pattern, c.PatOpts, OnigOptions.Compiled with { UseCache = false });
                sink ^= r.IsMatch(c.ShortInput.AsSpan()) ? 1 : 0;
            }, 5, 20);

            Console.WriteLine($"{c.Name,-16} | {usInterp,8:F1}us | {usMj,8:F1}us | {usIl,8:F1}us | {usIl / usMj,12:F1}x | {usMj - usInterp,+19:F1}us");
        }
        GC.KeepAlive(sink);
    }

    private static string[] BuildDistinctPatterns(int n)
    {
        var patterns = new string[n];
        for (int i = 0; i < n; i++)
        {
            patterns[i] = (i % 5) switch
            {
                0 => $@"p{i}_(\d{{4}})-(\d{{2}})-(\d{{2}})",
                1 => $@"p{i}_[a-zA-Z0-9._%+-]+@[a-zA-Z0-9.-]+\.[a-zA-Z]{{2,}}",
                2 => $@"p{i}_https?://[^\s/$.?#].[^\s]*",
                3 => $@"p{i}_""([^""\\]|\\.)*""",
                _ => $@"\b(?!_)p{i}_[a-zA-Z][a-zA-Z0-9_]*(?=\s*\()",
            };
        }
        return patterns;
    }

    private static readonly char[] s_spaceSep = [' '];
#if !NETFRAMEWORK
    private static readonly char[] s_newlineSep = ['\n'];
#endif

    private static long ReadProcessVmRssBytes()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux) && File.Exists("/proc/self/status"))
        {
            foreach (string line in File.ReadLines("/proc/self/status"))
            {
                if (line.StartsWith("VmRSS:", StringComparison.Ordinal))
                {
                    string[] parts = line.Split(s_spaceSep, StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 2 && long.TryParse(parts[1], out long kb))
                        return kb * 1024L;
                }
            }
        }
        return Process.GetCurrentProcess().WorkingSet64;
    }

    private static void ForceFullGc()
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
    }

#if !NETFRAMEWORK
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (bool Compiled, long CodeBytes, long DataBytes) MeasureSinglePatternMicroJit(EvalCase c)
    {
        var before = JitCompiler.GetMemoryStats();
        var re = new OnigRegex(c.Pattern, c.PatOpts, OnigOptions.MicroJit with { UseCache = false });
        _ = re.IsMatch(c.ShortInput.AsSpan());
        var after = JitCompiler.GetMemoryStats();
        bool compiled = re.IsMicroJitCompiled;
        GC.KeepAlive(re);
        return (compiled, after.LiveMachineCodeBytes - before.LiveMachineCodeBytes, after.UnmanagedDataBytes - before.UnmanagedDataBytes);
    }
#endif

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void AllocateAndMeasureInChild(
        string[] patterns,
        OnigOptions opts,
        int warmCalls,
        out long managedDelta,
        out long rssDelta,
        out long codeBytes,
        out long dataBytes,
        out long arenaMappedBytes,
        out int liveModules,
        out int arenaSlabs)
    {
        OnigCache.Clear();
        ForceFullGc();
        long m0 = GC.GetTotalMemory(forceFullCollection: true);
        long rss0 = ReadProcessVmRssBytes();
#if !NETFRAMEWORK
        var j0 = JitCompiler.GetMemoryStats();
#endif

        var arr = new OnigRegex[patterns.Length];
        for (int i = 0; i < patterns.Length; i++)
        {
            arr[i] = new OnigRegex(patterns[i], OnigPatternOptions.CaptureGroup, opts);
            for (int w = 0; w < warmCalls; w++)
                _ = arr[i].IsMatch($"p{i}_2026-12-13 p{i}_a@b.co p{i}_https://a.b p{i}_\"hi\" p{i}_fn()".AsSpan());
        }

        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        long m1 = GC.GetTotalMemory(forceFullCollection: false);
        long rss1 = ReadProcessVmRssBytes();
#if !NETFRAMEWORK
        var j1 = JitCompiler.GetMemoryStats();
        var a1 = OnigCache.GetMicroJitArenaStats();
        codeBytes = j1.LiveMachineCodeBytes - j0.LiveMachineCodeBytes;
        dataBytes = j1.UnmanagedDataBytes - j0.UnmanagedDataBytes;
        arenaMappedBytes = a1.MappedBytes;
        liveModules = j1.LiveModules - j0.LiveModules;
        arenaSlabs = a1.ActiveSlabCount;
#else
        codeBytes = dataBytes = arenaMappedBytes = 0;
        liveModules = arenaSlabs = 0;
#endif
        managedDelta = Math.Max(0, m1 - m0);
        rssDelta = Math.Max(0, rss1 - rss0);
        GC.KeepAlive(arr);
    }

    public static void RunMemoryChild(string modeName, int count)
    {
        bool cachedAutoReclaim = modeName.Equals("MicroJitCached", StringComparison.OrdinalIgnoreCase);
        OnigOptions opts = modeName switch
        {
            "Interpreted" => OnigOptions.Interpreted with { UseCache = false },
            "NoIl" => OnigOptions.NoIl with { UseCache = false },
            "MicroJit" => OnigOptions.MicroJit with { UseCache = false },
            "MicroJitCached" => OnigOptions.MicroJit with { UseCache = true },
            "Tier2IL" => OnigOptions.Compiled with { UseCache = false },
            _ => throw new ArgumentException($"Unknown mode: {modeName}"),
        };
        int warmCalls = modeName == "NoIl" ? 6 : 1;

        var primePats = BuildDistinctPatterns(5);
        AllocateAndMeasureInChild(primePats, opts with { UseCache = false }, warmCalls, out _, out _, out _, out _, out _, out _, out _);
        OnigCache.Clear();
        ForceFullGc();

        var pats = BuildDistinctPatterns(count);
        AllocateAndMeasureInChild(pats, opts, warmCalls,
            out long managedDelta, out long rssDelta, out long codeBytes, out long dataBytes,
            out long arenaMappedBytes, out int liveModules, out int arenaSlabs);

        // Verify automatic GC reclamation WITHOUT calling OnigCache.Clear()!
        // Uncached drops in 1 GC; Cached idle auto-reclaims across 2 Gen2 GC cycles!
        ForceFullGc();
        if (cachedAutoReclaim)
            ForceFullGc();

#if !NETFRAMEWORK
        var postGc = JitCompiler.GetMemoryStats();
        var postArena = OnigCache.GetMicroJitArenaStats();
        Console.WriteLine($"RESULT|{managedDelta}|{rssDelta}|{codeBytes}|{dataBytes}|{arenaMappedBytes}|{liveModules}|{arenaSlabs}|{postGc.LiveModules}|{postGc.LiveMachineCodeBytes}|{postGc.UnmanagedDataBytes}|{postArena.ActiveSlabCount}|{postArena.MappedBytes}");
#else
        Console.WriteLine($"RESULT|{managedDelta}|{rssDelta}|0|0|0|0|0|0|0|0|0|0");
#endif
    }

    private static void RunMemoryVerification()
    {
        Console.WriteLine("=== 6. Memory Usage & Automatic Reclamation Verification ===");
        OnigCache.Clear();

#if !NETFRAMEWORK
        Console.WriteLine();
        Console.WriteLine("--- 6a. Per-Pattern MicroJit Native Code & Constant Data Footprint ---");
        Console.WriteLine($"{"Workload",-16} | {"Compiled?",9} | {"Code Bytes",10} | {"Const Data B",12} | {"Total Native B",14}");
        Console.WriteLine(new string('-', 72));
        foreach (var c in Cases)
        {
            ForceFullGc();
            var (compiled, codeB, dataB) = MeasureSinglePatternMicroJit(c);
            Console.WriteLine($"{c.Name,-16} | {compiled,9} | {codeB,10:N0} | {dataB,12:N0} | {codeB + dataB,14:N0}");
        }

        ForceFullGc();
        var after6a = JitCompiler.GetMemoryStats();
        var arena6a = OnigCache.GetMicroJitArenaStats();
        Console.WriteLine($"After 6a GC: LiveModules={after6a.LiveModules}, LiveCode={after6a.LiveMachineCodeBytes} B, UnmanagedData={after6a.UnmanagedDataBytes} B, OnishaArenaSlabs={arena6a.ActiveSlabCount}, OnishaArenaMapped={arena6a.MappedBytes} B");

        Console.WriteLine();
        Console.WriteLine("--- 6b. Isolated-Process Memory & Auto-Reclamation for N = 200 Distinct Expressions ---");
        Console.WriteLine($"{"Mode",-16} | {"Managed/expr",13} | {"MJ Code/expr",13} | {"MJ Data/expr",13} | {"Arena Mapped",12} | {"VmRSS Delta",12} | {"Post-GC Mods",12} | {"Post-GC Arena",13}");
        Console.WriteLine(new string('-', 122));

        const int N = 200;
        string dllPath = typeof(MicroJitEvaluationRunner).Assembly.Location;
        foreach (string mode in new[] { "Interpreted", "NoIl", "MicroJit", "MicroJitCached", "Tier2IL" })
        {
            var psi = new ProcessStartInfo("dotnet", $"\"{dllPath}\" --microjit-mem {mode} {N}")
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
            };
            using var proc = Process.Start(psi)!;
            string output = proc.StandardOutput.ReadToEnd();
            string err = proc.StandardError.ReadToEnd();
            proc.WaitForExit();
            if (proc.ExitCode != 0)
                throw new InvalidOperationException($"Memory child failed for {mode}: {err}");

            string? resLine = output.Split(s_newlineSep, StringSplitOptions.RemoveEmptyEntries)
                .FirstOrDefault(l => l.StartsWith("RESULT|", StringComparison.Ordinal));
            if (resLine is null)
                throw new InvalidOperationException($"Missing RESULT line for {mode}: {output}");

            string[] p = resLine.Trim().Split('|');
            long managedDelta = long.Parse(p[1]);
            long rssDelta = long.Parse(p[2]);
            long codeBytes = long.Parse(p[3]);
            long dataBytes = long.Parse(p[4]);
            long arenaMapped = long.Parse(p[5]);
            int postGcMods = int.Parse(p[8]);
            int postGcArenaSlabs = int.Parse(p[11]);
            long postGcArenaBytes = long.Parse(p[12]);

            Console.WriteLine($"{mode,-16} | {managedDelta / (double)N,11:N0} B | {codeBytes / (double)N,11:N0} B | {dataBytes / (double)N,11:N0} B | {arenaMapped / 1024.0,9:F1} KB | {rssDelta / 1024.0,9:F1} KB | {postGcMods,12} | {postGcArenaSlabs} slabs ({postGcArenaBytes} B)");
        }
#endif
    }
}
