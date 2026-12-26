using System.Diagnostics;
using System.Text;
#if !NETFRAMEWORK
using System.Runtime.CompilerServices;
using MicroJit.Runtime;
#endif
using Xunit;

namespace Onisha.Tests;

[Collection("GlobalCacheAndDynamicCode")]
public class MicroJitModeTests
{
    private static string BuildCorpus()
    {
        var sb = new StringBuilder(16_000);
        string[] lines =
        [
            "2026-12-13 10:15:42 INFO  [auth-svc] User alice.smith+prod@example-corp.co.uk logged in from 192.168.10.42 in 12ms",
            "2026-12-13 10:15:43 WARN  [gateway] Slow request GET https://api.example.com/v2/orders?limit=50&sort=desc status=200",
            "2026-12-13 10:15:44 INFO  [billing] Charged $149.95 to order \"ORD-994821-XYZ\" for customer bob_jones@acme.org",
            "2026-12-13 10:15:45 DEBUG [parser] Payload: <div class=\"card\"><span>Hello World</span></div> latency=4ms",
            "2026-12-13 10:15:46 ERROR [worker] Retry failed for host 10.240.88.199 ref=https://status.internal.net/inc/404",
            "public async Task<string> RenderTokenAsync(int count, string name) => name + count.ToString();",
            "The quick brown fox jumps over the lazy dog while Inspector Lestrade reviews case notes in London.",
            "Configuration: max_connections = 256, timeout_ms = 5000, retry_policy = exponential, region = us-west-2.",
        ];
        for (int rep = 0; rep < 12; rep++)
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

    [Fact]
    public void CoreWorkloadsCompileAndMatchIdenticallyAcrossAllModes()
    {
#if !NETFRAMEWORK
        Assert.True(OnigRegex.IsMicroJitSupported);
#endif
        string corpus = BuildCorpus();

        (string Name, string Pattern, OnigPatternOptions PatOpts, bool ExpectMicroJit)[] cases =
        [
            ("IsoDate", @"(\d{4})-(\d{2})-(\d{2})", OnigPatternOptions.CaptureGroup, true),
            ("Email", @"[a-zA-Z0-9._%+-]+@[a-zA-Z0-9.-]+\.[a-zA-Z]{2,}", OnigPatternOptions.CaptureGroup, true),
            ("Url", @"https?://[^\s/$.?#].[^\s]*", OnigPatternOptions.CaptureGroup, true),
            ("IPv4", @"\b(?:(?:25[0-5]|2[0-4]\d|[01]?\d\d?)\.){3}(?:25[0-5]|2[0-4]\d|[01]?\d\d?)\b", OnigPatternOptions.CaptureGroup, true),
            ("JsonString", "\"([^\"\\\\]|\\\\.)*\"", OnigPatternOptions.CaptureGroup, true),
            ("HtmlTagBackref", @"<([a-zA-Z][a-zA-Z0-9]*)\b[^>]*>(.*?)</\1>", OnigPatternOptions.CaptureGroup | OnigPatternOptions.Multiline, true),
            ("AsciiIC", @"info\s+\[([a-z-]+)\]", OnigPatternOptions.CaptureGroup | OnigPatternOptions.IgnoreCase, true),
            ("LazyBounded", @"\[([^\]]+?)\]", OnigPatternOptions.CaptureGroup, true),
            ("TextMateFuncCall", @"\b(?!_)[a-zA-Z_][a-zA-Z0-9_]*(?=\s*\()", OnigPatternOptions.CaptureGroup, true),
            ("TextMateKeywordAlt", @"\b(?:public|private|protected|internal|static|async|class|struct|return|void)\b", OnigPatternOptions.CaptureGroup, true),
            ("AtomicGroup", @"(?>\d+)(?:\.\d+)?ms\b", OnigPatternOptions.CaptureGroup, true),
            ("KeepReset", @"[a-z_]+=\K[a-z0-9-]+", OnigPatternOptions.CaptureGroup, true),
            ("LineStartDate", @"^2026-\d{2}-\d{2}", OnigPatternOptions.CaptureGroup, true),
        ];

        foreach (var (name, pattern, patOpts, expectMicroJit) in cases)
        {
            var reInterp = new OnigRegex(pattern, patOpts, OnigOptions.Interpreted with { UseCache = false });
            var reIl = new OnigRegex(pattern, patOpts, OnigOptions.Compiled with { UseCache = false });
            var reMj = new OnigRegex(pattern, patOpts, OnigOptions.MicroJit with { UseCache = false });

#if !NETFRAMEWORK
            Assert.True(
                reMj.IsMicroJitCompiled == expectMicroJit,
                $"Workload {name}: expected IsMicroJitCompiled={expectMicroJit}, got {reMj.IsMicroJitCompiled}");
#else
            _ = expectMicroJit;
#endif

            // 1. IsMatch parity
            Assert.Equal(reInterp.IsMatch(corpus), reMj.IsMatch(corpus));
            Assert.Equal(reIl.IsMatch(corpus), reMj.IsMatch(corpus));

            // 2. Count parity (exercises whole-corpus native ModeCountMatches!)
            int cInterp = reInterp.Count(corpus);
            int cIl = reIl.Count(corpus);
            int cMj = reMj.Count(corpus);
            Assert.True(cInterp == cMj && cIl == cMj,
                $"Workload {name}: Count mismatch Interp={cInterp}, IL={cIl}, MicroJit={cMj}");

            // 3. Full sequential FindCaptures parity across the entire corpus
            var wsInterp = reInterp.CreateWorkspace();
            var wsMj = reMj.CreateWorkspace();
            var gInterp = new OnigCapture[reInterp.GroupCount];
            var gMj = new OnigCapture[reMj.GroupCount];
            int pos = 0;
            while (pos <= corpus.Length)
            {
                var stI = wsInterp.FindCaptures(corpus.AsSpan(), pos, gInterp, out int nI);
                var stM = wsMj.FindCaptures(corpus.AsSpan(), pos, gMj, out int nM);
                Assert.True(stI == stM && nI == nM, $"Workload {name} at pos={pos}: status Interp={stI} vs MicroJit={stM}");
                if (stI != OnigSearchStatus.Match) break;

                for (int g = 0; g < nI; g++)
                    Assert.Equal(gInterp[g], gMj[g]);

                int next = gInterp[0].Index + gInterp[0].Length;
                pos = next <= pos ? pos + 1 : next;
            }
        }
    }

    [Fact]
    public void BacktrackingCapturesKeepAnchorConditionalAndUnicodeFallbackParity()
    {
        (string Pattern, OnigPatternOptions Opts, string Input, int StartAt)[] edgeCases =
        [
            (@"(a|ab)c", OnigPatternOptions.CaptureGroup, "abc", 0),
            (@"(?:(a)|(b))+", OnigPatternOptions.CaptureGroup, "ab", 0),
            (@"(?:(a)|(b))+", OnigPatternOptions.CaptureGroup, "ba", 0),
            (@"(a*)+", OnigPatternOptions.CaptureGroup, "", 0),
            (@"(a?)*", OnigPatternOptions.CaptureGroup, "", 0),
            (@"(a?)+", OnigPatternOptions.CaptureGroup, "", 0),
            (@"(a?){2,5}", OnigPatternOptions.CaptureGroup, "a", 0),
            (@"^(a??)+?$", OnigPatternOptions.CaptureGroup, "a", 0),
            (@"(.*?)b", OnigPatternOptions.CaptureGroup, "aaabbb", 0),
            (@"(.*)b", OnigPatternOptions.CaptureGroup, "aaabbb", 0),
            (@"a*b", OnigPatternOptions.CaptureGroup, "aaab", 0),
            (@"a*?b", OnigPatternOptions.CaptureGroup, "aaab", 0),
            (@"(\w+)=\1", OnigPatternOptions.CaptureGroup, "foo=foo bar=baz", 0),
            (@"(\w+)=\1", OnigPatternOptions.CaptureGroup, "café=café", 0), // non-ASCII Unicode fallback
            (@"(a)?\1", OnigPatternOptions.CaptureGroup, "b", 0), // Oniguruma unparticipated backref FAILS!
            (@"(?>a+)a", OnigPatternOptions.CaptureGroup, "aaaa", 0), // atomic group no backtrack
            (@"foo\Kbar", OnigPatternOptions.CaptureGroup, "xxfoobar", 0),
            (@"(foo\Kbar|baz)", OnigPatternOptions.CaptureGroup, "foobaz", 0), // \K undone on backtrack!
            (@"\G\w+", OnigPatternOptions.CaptureGroup, "abc def", 4),
            (@"(a)?(?(1)b|c)", OnigPatternOptions.CaptureGroup, "ab", 0),
            (@"(a)?(?(1)b|c)", OnigPatternOptions.CaptureGroup, "c", 0),
            (@"\d+(?=ms)", OnigPatternOptions.CaptureGroup, "12s 34ms 56ms", 0),
            (@"\d+(?!ms)", OnigPatternOptions.CaptureGroup, "12ms 34s", 0),
            (@"^hello$", OnigPatternOptions.CaptureGroup, "nope\nhello\nworld", 0),
            (@"^$", OnigPatternOptions.CaptureGroup, "a\n\nb\n", 0),
            (@"a*", OnigPatternOptions.CaptureGroup, "bab", 0),
            (@"(?<k>\w+)=(?<v>\d+)", OnigPatternOptions.CaptureGroup, "a=1, b=22, c=333", 0),
            (@".", OnigPatternOptions.CaptureGroup, "\uD83D\uDE00x", 0), // surrogate pair fallback
            (@"\b\w+\b", OnigPatternOptions.CaptureGroup, "hello мир world", 0), // Unicode word boundary fallback
        ];

        foreach (var (pattern, patOpts, input, startAt) in edgeCases)
        {
            var reInterp = new OnigRegex(pattern, patOpts, OnigOptions.Interpreted with { UseCache = false });
            var reMj = new OnigRegex(pattern, patOpts, OnigOptions.MicroJit with { UseCache = false });

            var gInterp = new OnigCapture[reInterp.GroupCount];
            var gMj = new OnigCapture[reMj.GroupCount];
            var stInterp = reInterp.FindCaptures(input.AsSpan(), startAt, gInterp, out int nInterp);
            var stMj = reMj.FindCaptures(input.AsSpan(), startAt, gMj, out int nMj);

            Assert.True(stInterp == stMj && nInterp == nMj,
                $"Pattern {pattern} on {input}@{startAt}: Interp={stInterp} vs MicroJit={stMj}");
            if (stInterp == OnigSearchStatus.Match)
            {
                for (int g = 0; g < nInterp; g++)
                    Assert.Equal(gInterp[g], gMj[g]);
            }

            Assert.Equal(reInterp.Count(input.AsSpan(), startAt), reMj.Count(input.AsSpan(), startAt));
        }
    }

    [Fact]
    public void OnigScannerMatchesIdenticallyUnderMicroJit()
    {
        string[] patterns =
        [
            @"\b(?:public|private|protected|internal|static|async|class|return|var|int|string|void)\b",
            @"\b(?!_)[a-zA-Z_][a-zA-Z0-9_]*(?=\s*\()",
            "\"([^\"\\\\]|\\\\.)*\"",
            @"//.*$",
            @"\b\d+(?:\.\d+)?\b",
            @"[{}()\[\];,.=<>+\-*/]",
        ];

        var scannerInterp = new OnigScanner(patterns, OnigPatternOptions.CaptureGroup, OnigOptions.Interpreted with { UseCache = false });
        var scannerMj = new OnigScanner(patterns, OnigPatternOptions.CaptureGroup, OnigOptions.MicroJit with { UseCache = false });

        string[] lines =
        [
            "public static async Task<int> Compute(string label) // comment",
            "    var total = 42 + 3.14; return label.Length;",
            "    string msg = \"hello \\\"world\\\" 123\";",
        ];

        foreach (var line in lines)
        {
            int pos = 0;
            while (pos <= line.Length)
            {
                bool hitI = scannerInterp.FindNextMatch(line, pos, out int idxI);
                bool hitM = scannerMj.FindNextMatch(line, pos, out int idxM);
                Assert.Equal(hitI, hitM);
                Assert.Equal(idxI, idxM);
                if (!hitI) break;
                var spanI = scannerInterp.Captures[0];
                var spanM = scannerMj.Captures[0];
                Assert.Equal(spanI, spanM);
                pos = spanI.Length == 0 ? spanI.Index + 1 : spanI.Index + spanI.Length;
            }
        }
    }

    [Fact]
    public void MicroJitRedosFallsBackToLinearEngine()
    {
        var re = new OnigRegex("(a+)+b", OnigPatternOptions.None, OnigOptions.MicroJit with { UseCache = false });
        string evil = new string('a', 40) + "c";

        var sw = Stopwatch.StartNew();
        bool matched = re.IsMatch(evil);
        sw.Stop();

        Assert.False(matched);
        Assert.True(sw.ElapsedMilliseconds < 1000, $"MicroJit ReDoS fallback took too long: {sw.ElapsedMilliseconds}ms");

        string good = new string('a', 40) + "b";
        Assert.True(re.TryFind(good.AsSpan(), 0, out var m));
        Assert.Equal(new OnigMatchSpan(0, good.Length), m);
    }

    [Fact]
    public void MicroJitEnforcesMatchTimeout()
    {
        // Backreference prevents linear fallback, ensuring timeout triggers cleanly under MicroJit
        var re = new OnigRegex(@"^(a+)+\1b$", OnigPatternOptions.CaptureGroup, OnigOptions.MicroJit with
        {
            UseCache = false,
            BacktrackBudget = 0,
            MaxWork = 0,
            MatchTimeout = TimeSpan.FromMilliseconds(25),
        });
        string evil = new string('a', 28) + "c";
        Assert.Throws<OnigMatchTimeoutException>(() => re.IsMatch(evil));
    }

    [Fact]
    public void MicroJitZeroHeapAllocationsOnHotSpanApis()
    {
        var patterns = new[]
        {
            new OnigRegex(@"(\d{4})-(\d{2})-(\d{2})", OnigPatternOptions.CaptureGroup, OnigOptions.MicroJit with { UseCache = false }),
            new OnigRegex(@"[a-zA-Z0-9._%+-]+@[a-zA-Z0-9.-]+\.[a-zA-Z]{2,}", OnigPatternOptions.CaptureGroup, OnigOptions.MicroJit with { UseCache = false }),
            new OnigRegex("\"([^\"\\\\]|\\\\.)*\"", OnigPatternOptions.CaptureGroup, OnigOptions.MicroJit with { UseCache = false }),
            new OnigRegex(@"\b(?!_)[a-zA-Z_][a-zA-Z0-9_]*(?=\s*\()", OnigPatternOptions.CaptureGroup, OnigOptions.MicroJit with { UseCache = false }),
            new OnigRegex(@"https?://[^\s/$.?#].[^\s]*", OnigPatternOptions.CaptureGroup, OnigOptions.MicroJit with { UseCache = false }),
            new OnigRegex(@"\b(?:(?:25[0-5]|2[0-4]\d|[01]?\d\d?)\.){3}(?:25[0-5]|2[0-4]\d|[01]?\d\d?)\b", OnigPatternOptions.CaptureGroup, OnigOptions.MicroJit with { UseCache = false }),
        };

        var workspaces = patterns.Select(p => p.CreateWorkspace()).ToArray();
        string sample = "2026-12-13 Render(x) paid $149.95 to alice@example.com \"ORD-42\" https://example.com/ok 192.168.1.1";
        ReadOnlySpan<char> span = sample.AsSpan();
        Span<OnigCapture> caps = stackalloc OnigCapture[8];

        for (int i = 0; i < patterns.Length; i++)
        {
#if !NETFRAMEWORK
            Assert.True(patterns[i].IsMicroJitCompiled);
#endif
            for (int w = 0; w < 4; w++)
            {
                _ = patterns[i].IsMatch(span);
                _ = patterns[i].TryFind(span, 0, out _);
                _ = patterns[i].FindCaptures(span, 0, caps, out _);
                _ = patterns[i].Count(span);
                _ = workspaces[i].Find(span, 0, out _);
            }
        }

#if !NETFRAMEWORK
        long before = GC.GetAllocatedBytesForCurrentThread();
        int checksum = 0;
        for (int iter = 0; iter < 500; iter++)
        {
            for (int i = 0; i < patterns.Length; i++)
            {
                if (patterns[i].IsMatch(span)) checksum++;
                if (patterns[i].TryFind(span, 0, out var ms)) checksum += ms.Length;
                if (patterns[i].FindCaptures(span, 0, caps, out int cnt) == OnigSearchStatus.Match) checksum += cnt;
                checksum += patterns[i].Count(span);
                if (workspaces[i].Find(span, 0, out var wms) == OnigSearchStatus.Match) checksum += wms.Length;
            }
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(checksum > 0);
        Assert.Equal(0, allocated);
#endif
    }

    [Fact]
    public void MicroJitCacheEvictionAndClearReclaimNativeModulesAndSlabs()
    {
#if !NETFRAMEWORK
        int origMjMax = OnigCache.MicroJitMaxSize;
        try
        {
            OnigCache.Clear();
            ForceFullGc();

            var baseline = JitCompiler.GetMemoryStats();
            AssertArenaEmpty(baseline);

            var r1 = new OnigRegex(@"mj_cache_(\d{4})-(\d{2})-(\d{2})", OnigPatternOptions.CaptureGroup, OnigOptions.MicroJit);
            Assert.True(r1.IsMicroJitCompiled);
            Assert.Equal(1, OnigCache.MicroJitCount);

            var afterOne = JitCompiler.GetMemoryStats();
            var arenaOne = OnigCache.GetMicroJitArenaStats();
            Assert.Equal(1, afterOne.LiveModules);
            Assert.True(afterOne.LiveMachineCodeBytes > 0);
            Assert.True(arenaOne.ActiveSlabCount >= 1);
            Assert.True(arenaOne.MappedBytes > 0);

            // Cache hit reuses the same compiled core/module without compiling another native module
            var r2 = new OnigRegex(@"mj_cache_(\d{4})-(\d{2})-(\d{2})", OnigPatternOptions.CaptureGroup, OnigOptions.MicroJit);
            Assert.True(r2.IsMicroJitCompiled);
            Assert.Equal(afterOne.TotalModulesCompiled, JitCompiler.GetMemoryStats().TotalModulesCompiled);

            // Bounded capacity eviction disposes excess native modules deterministically
            OnigCache.MicroJitMaxSize = 8;
            var batch = new List<OnigRegex>();
            for (int i = 0; i < 24; i++)
            {
                var r = new OnigRegex($@"mj_cap_{i}_(\d{{4}})-(\d{{2}})", OnigPatternOptions.CaptureGroup, OnigOptions.MicroJit);
                Assert.True(r.IsMatch($"mj_cap_{i}_2026-12"));
                batch.Add(r);
            }
            Assert.True(OnigCache.MicroJitCount <= 8);
            Assert.True(JitCompiler.GetMemoryStats().LiveModules <= 8);

            // Clearing MicroJit cache deterministically disposes ALL cached modules and unmaps Onisha's executable slabs!
            OnigCache.ClearMicroJitCache();
            Assert.Equal(0, OnigCache.MicroJitCount);
            Assert.False(r1.IsMicroJitCompiled);
            Assert.False(r2.IsMicroJitCompiled);

            AssertArenaReclaimedToBaseline(baseline);

            // Demoted instances still work identically via Tier-0 Bytecode VM fallback!
            var m = r1.Match("mj_cache_2026-12-19");
            Assert.NotNull(m);
            Assert.Equal("2026", m[1].Value);
            Assert.Equal("12", m[2].Value);
            Assert.Equal("19", m[3].Value);
        }
        finally
        {
            OnigCache.MicroJitMaxSize = origMjMax;
            OnigCache.Clear();
        }
#endif
    }

    [Fact]
    public void UncachedMicroJitReleasesNativeMemoryAndSlabsOnGc()
    {
#if !NETFRAMEWORK
        OnigCache.Clear();
        ForceFullGc();

        var baseline = JitCompiler.GetMemoryStats();
        AssertArenaEmpty(baseline);

        [MethodImpl(MethodImplOptions.NoInlining)]
        static int CompileAndRunTransient()
        {
            int sum = 0;
            for (int i = 0; i < 16; i++)
            {
                var re = new OnigRegex($@"t{i}_(\d{{4}})-(\d{{2}})", OnigPatternOptions.CaptureGroup, OnigOptions.MicroJit with { UseCache = false });
                if (re.IsMatch($"t{i}_2026-12")) sum++;
            }
            return sum;
        }

        Assert.Equal(16, CompileAndRunTransient());

        ForceFullGc();

        AssertArenaReclaimedToBaseline(baseline);
#endif
    }

    [Fact]
    public void CachedUnusedMicroJitReleasesNativeMemoryAutomaticallyOnGen2Gc()
    {
#if !NETFRAMEWORK
        OnigCache.Clear();
        ForceFullGc();

        var baseline = JitCompiler.GetMemoryStats();
        AssertArenaEmpty(baseline);

        // Create cached MicroJit regexes (default UseCache = true)
        var idle = new OnigRegex(@"idle_auto_(\d{4})-(\d{2})-(\d{2})", OnigPatternOptions.CaptureGroup, OnigOptions.MicroJit);
        var active = new OnigRegex(@"active_auto_(\d{4})-(\d{2})-(\d{2})", OnigPatternOptions.CaptureGroup, OnigOptions.MicroJit);
        Assert.True(idle.IsMicroJitCompiled);
        Assert.True(active.IsMicroJitCompiled);
        Assert.Equal(2, OnigCache.MicroJitCount);
        Assert.Equal(2, JitCompiler.GetMemoryStats().LiveModules);
        Assert.True(OnigCache.GetMicroJitArenaStats().MappedBytes > 0);

        // First Gen2 GC advances epoch by 1; keep using `active` so its LastUsedEpoch refreshes, while `idle` stays untouched
        TriggerSingleGen2Gc();
        Assert.True(active.IsMatch("active_auto_2026-12-25"));

        // Second Gen2 GC sees `idle` was unused across an entire Gen2 cycle -> automatically evicts & disposes `idle`,
        // while `active` remains compiled and hot!
        TriggerSingleGen2Gc();
        Assert.False(idle.IsMicroJitCompiled);
        Assert.True(active.IsMicroJitCompiled);
        Assert.Equal(1, OnigCache.MicroJitCount);
        Assert.Equal(1, JitCompiler.GetMemoryStats().LiveModules);

        // Now stop using `active` too; after two Gen2 GC cycles with zero calls to OnigCache.Clear(),
        // ALL native modules AND Onisha's executable memory slabs are reclaimed automatically to 0!
        TriggerSingleGen2Gc();
        TriggerSingleGen2Gc();
        Assert.False(active.IsMicroJitCompiled);
        Assert.Equal(0, OnigCache.MicroJitCount);

        AssertArenaReclaimedToBaseline(baseline);

        // Reusing a previously reclaimed regex transparently re-compiles and produces exact results!
        var m = idle.Match("idle_auto_2026-12-25");
        Assert.NotNull(m);
        Assert.Equal("2026", m[1].Value);
        Assert.Equal("12", m[2].Value);
        Assert.Equal("25", m[3].Value);
        Assert.True(idle.IsMicroJitCompiled);

        OnigCache.Clear();
#endif
    }

#if !NETFRAMEWORK
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AutoTierUpPromotionToIlReleasesMicroJitNativeModuleDeterministically(bool useCache)
    {
        OnigCache.Clear();
        ForceFullGc();

        var baseline = JitCompiler.GetMemoryStats();
        AssertArenaEmpty(baseline);

        var opts = new OnigOptions
        {
            ExecutionMode = OnigExecutionMode.AutoTierUp,
            TierUpThreshold = 2,
            IlTierUpThreshold = 6,
            UseCache = useCache,
        };
        var re = new OnigRegex($@"promote_{useCache}_(\d{{4}})-(\d{{2}})-(\d{{2}})", OnigPatternOptions.CaptureGroup, opts);

        // Calls 1..2: Tier-0 Bytecode VM
        Assert.True(re.IsMatch($"promote_{useCache}_2026-12-19"));
        Assert.True(re.IsMatch($"promote_{useCache}_2026-12-19"));
        Assert.False(re.IsMicroJitCompiled);
        Assert.False(re.IsTier1Compiled);
        Assert.Equal(0, JitCompiler.GetMemoryStats().LiveModules);

        // Call 3: Tier-1 MicroJit compiled
        Assert.True(re.IsMatch($"promote_{useCache}_2026-12-19"));
        Assert.True(re.IsMicroJitCompiled);
        Assert.False(re.IsTier1Compiled);
        Assert.Equal(1, JitCompiler.GetMemoryStats().LiveModules);
        Assert.True(OnigCache.GetMicroJitArenaStats().MappedBytes > 0);

        // Calls 4..6: Still on Tier-1 MicroJit (exercises short-string guardrail, long-string MicroJit, and Count!)
        Assert.True(re.IsMatch($"promote_{useCache}_2026-12-19"));
        Assert.True(re.IsMatch(new string('x', 80) + $"promote_{useCache}_2026-12-19"));
        Assert.Equal(2, re.Count($"promote_{useCache}_2026-12-19 and promote_{useCache}_2027-01-01"));
        Assert.True(re.IsMicroJitCompiled);
        Assert.False(re.IsTier1Compiled);

        // Call 7 (> IlTierUpThreshold=6): Promotes to Tier-2 IL and IMMEDIATELY disposes Tier-1 MicroJit native memory & slabs!
        Assert.True(re.IsMatch($"promote_{useCache}_2026-12-19"));
        Assert.True(re.IsTier1Compiled);
        Assert.False(re.IsMicroJitCompiled);

        AssertArenaReclaimedToBaseline(baseline);

        OnigCache.Clear();
    }
#endif

    [Fact]
    public void MultiCoreSharedMicroJitCacheEntryReleasesCleanly()
    {
#if !NETFRAMEWORK
        OnigCache.Clear();
        ForceFullGc();
        var baseline = JitCompiler.GetMemoryStats();
        AssertArenaEmpty(baseline);

        const string pat = @"shared_multi_(\d{4})-(\d{2})";
        var mjOnly = new OnigRegex(pat, OnigPatternOptions.CaptureGroup, OnigOptions.MicroJit);
        var autoTier = new OnigRegex(pat, OnigPatternOptions.CaptureGroup, new OnigOptions
        {
            ExecutionMode = OnigExecutionMode.AutoTierUp,
            TierUpThreshold = 1,
            IlTierUpThreshold = 3,
            UseCache = true,
        });

        Assert.True(mjOnly.IsMicroJitCompiled);
        Assert.Equal(1, JitCompiler.GetMemoryStats().LiveModules);
        long compiledBefore = JitCompiler.GetMemoryStats().TotalModulesCompiled;

        // autoTier hits the shared cached MicroJit artifact instead of compiling a duplicate module
        Assert.True(autoTier.IsMatch("shared_multi_2026-12"));
        Assert.True(autoTier.IsMatch("shared_multi_2026-12"));
        Assert.True(autoTier.IsMicroJitCompiled);
        Assert.Equal(compiledBefore, JitCompiler.GetMemoryStats().TotalModulesCompiled);

        // Promoting autoTier to Tier-2 IL detaches autoTier without disposing mjOnly's shared module!
        Assert.True(autoTier.IsMatch("shared_multi_2026-12"));
        Assert.True(autoTier.IsMatch("shared_multi_2026-12"));
        Assert.True(autoTier.IsTier1Compiled);
        Assert.False(autoTier.IsMicroJitCompiled);
        Assert.True(mjOnly.IsMicroJitCompiled);
        Assert.Equal(1, JitCompiler.GetMemoryStats().LiveModules);
        Assert.True(mjOnly.IsMatch("shared_multi_2026-12"));

        // When mjOnly also goes idle across Gen2 GCs, the shared module & Onisha slabs are fully reclaimed!
        ForceFullGc();
        ForceFullGc();
        Assert.False(mjOnly.IsMicroJitCompiled);
        AssertArenaReclaimedToBaseline(baseline);

        OnigCache.Clear();
#endif
    }

#if !NETFRAMEWORK
    private static void AssertArenaEmpty(JitMemoryStats stats)
    {
        Assert.Equal(0, stats.LiveModules);
        Assert.Equal(0, stats.LiveMachineCodeBytes);
        Assert.Equal(0, stats.UnmanagedDataBytes);
        var arena = OnigCache.GetMicroJitArenaStats();
        Assert.Equal(0, arena.ActiveSlabCount);
        Assert.Equal(0, arena.MappedBytes);
        Assert.Equal(0, arena.LiveCodeBytes);
        Assert.Equal(0, arena.LiveBlockCount);
    }

    private static void AssertArenaReclaimedToBaseline(JitMemoryStats baseline)
    {
        var after = JitCompiler.GetMemoryStats();
        AssertArenaEmpty(after);
        // Process-wide slabs may include at most 1 static singleton slab from MicroJit's X64ScanStubs/Arm64ScanStubs
        Assert.True(after.ActiveSlabs <= Math.Max(baseline.ActiveSlabs, 1),
            $"Expected ActiveSlabs <= {Math.Max(baseline.ActiveSlabs, 1)}, got {after.ActiveSlabs}");
        if (baseline.ActiveSlabs > 0)
        {
            Assert.Equal(baseline.ActiveSlabs, after.ActiveSlabs);
            Assert.Equal(baseline.MappedExecutableBytes, after.MappedExecutableBytes);
        }
    }
    private static void TriggerSingleGen2Gc()
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
    }

    private static void ForceFullGc()
    {
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
        GC.WaitForPendingFinalizers();
    }
#endif
}
