using System.Diagnostics;
using Xunit;

namespace Onisha.Tests;

/// <summary>
/// Regine-style tests verifying Tier-0 -> Tier-1 auto tier-up, ExecutionModes, lock-free XxHash64 Bytecode
/// &amp; 4-way IL caches (including eviction &amp; demotion), Linear Lazy DFA/PikeVM ReDoS protection, and AOT fallback.
/// </summary>
[Collection("GlobalCacheAndDynamicCode")]
public class TierAndCacheTests
{
    [Fact]
    public void AutoTierUpPromotesHotPatternToTier1Il()
    {
        var opts = new OnigOptions { ExecutionMode = OnigExecutionMode.AutoTierUp, TierUpThreshold = 3, UseCache = false };
        var regex = new OnigRegex(@"\b(?!_)[a-z]+(?=\()", OnigPatternOptions.CaptureGroup, opts);

        Assert.False(regex.IsTier1Compiled);
        for (int i = 0; i < 3; i++)
        {
            Assert.True(regex.TryFind("foo(1)".AsSpan(), 0, out var m));
            Assert.Equal(new OnigMatchSpan(0, 3), m);
            Assert.False(regex.IsTier1Compiled);
        }

        // 4th execution exceeds TierUpThreshold (3) -> tiers up to Tier-1 DynamicMethod IL!
        Assert.True(regex.TryFind("bar(2)".AsSpan(), 0, out var m4));
        Assert.Equal(new OnigMatchSpan(0, 3), m4);
        Assert.True(regex.IsTier1Compiled);
    }

    [Fact]
    public void ExecutionModesBehaveAsSpecified()
    {
        const string pat = @"(?<=\s|^)(?:var|int|string|void)(?=\s)";

        var compiled = new OnigRegex(pat, OnigPatternOptions.CaptureGroup, new OnigOptions { ExecutionMode = OnigExecutionMode.Compiled, UseCache = false });
        Assert.True(compiled.IsTier1Compiled);
        Assert.True(compiled.IsMatch("  int x"));

        var interpreted = new OnigRegex(pat, OnigPatternOptions.CaptureGroup, new OnigOptions { ExecutionMode = OnigExecutionMode.Interpreted, UseCache = false });
        for (int i = 0; i < 20; i++) Assert.True(interpreted.IsMatch("  string s"));
        Assert.False(interpreted.IsTier1Compiled);

        var noIl = new OnigRegex(pat, OnigPatternOptions.CaptureGroup, new OnigOptions { ExecutionMode = OnigExecutionMode.AutoTierUp, DisableIlCompilation = true, UseCache = false });
        for (int i = 0; i < 20; i++) Assert.True(noIl.IsMatch("  void f"));
        Assert.False(noIl.IsTier1Compiled);
    }

    [Fact]
    public void ReDoSPatternRunsInLinearTime()
    {
        // Classic catastrophic backtracking (a+)+b -> promoted to Linear Engine (Lazy DFA / PikeVM), O(n)!
        string evil = new string('a', 100) + "!";
        foreach (var opts in new[] { OnigOptions.Default, OnigOptions.Linear, OnigOptions.NoIl, OnigOptions.Untrusted })
        {
            var regex = new OnigRegex("(a+)+b", OnigPatternOptions.None, opts);
            var sw = Stopwatch.StartNew();
            Assert.False(regex.IsMatch(evil));
            Assert.True(sw.Elapsed < TimeSpan.FromMilliseconds(200), $"Mode {opts.ExecutionMode} took {sw.Elapsed}");
            Assert.True(regex.TryFind((new string('a', 50) + "b").AsSpan(), 0, out var m));
            Assert.Equal(new OnigMatchSpan(0, 51), m);
        }
    }

    [Fact]
    public void BytecodeAndIlCachesBoundCapacityAndDemoteCleanly()
    {
        int origMax = OnigCache.MaxSize;
        int origIlMax = OnigCache.IlMaxSize;
        try
        {
            OnigCache.Clear();
            OnigCache.MaxSize = 64;
            OnigCache.IlMaxSize = 8;

            var regexes = new List<OnigRegex>();
            for (int i = 0; i < 32; i++)
            {
                // Distinct patterns eligible for Tier-1 IL (not SpecializedMatcher)
                var r = new OnigRegex($@"\b(?!_)kw{i}_[a-z]+(?=\()", OnigPatternOptions.CaptureGroup, OnigOptions.Compiled);
                Assert.True(r.IsMatch($"kw{i}_abc()"));
                regexes.Add(r);
            }

            Assert.True(OnigCache.IlCount <= 8);
            int stillCompiled = regexes.Count(r => r.IsTier1Compiled);
            Assert.True(stillCompiled <= 8, $"Expected at most 8 live Tier-1 compiled cores, got {stillCompiled}");

            // Evicted cores still execute accurately on Tier-0 Bytecode VM!
            for (int i = 0; i < regexes.Count; i++)
            {
                Assert.True(regexes[i].TryFind($"xx kw{i}_xyz()".AsSpan(), 0, out var m));
                Assert.Equal(3, m.Index);
            }

            // Re-creating a cached pattern hits the cache and shares the exact same CompiledOnigCore
            var a = new OnigRegex(@"\b(?!_)shared_hit[a-z]+(?=\()", OnigPatternOptions.CaptureGroup, OnigOptions.Compiled);
            var b = new OnigRegex(@"\b(?!_)shared_hit[a-z]+(?=\()", OnigPatternOptions.CaptureGroup, OnigOptions.Compiled);
            Assert.Same(a.Core, b.Core);
        }
        finally
        {
            OnigCache.MaxSize = origMax;
            OnigCache.IlMaxSize = origIlMax;
            OnigCache.Clear();
        }
    }

    [Fact]
    public void MatchTimeoutThrowsOnDirectApi()
    {
        var opts = new OnigOptions
        {
            ExecutionMode = OnigExecutionMode.Interpreted,
            MaxWork = 0,
            MatchTimeout = TimeSpan.FromMilliseconds(15),
            UseCache = false,
        };
        var regex = new OnigRegex(@"^(a+)+\1$", OnigPatternOptions.None, opts);
        string input = new string('a', 35) + "b";
        Assert.Throws<OnigMatchTimeoutException>(() => regex.IsMatch(input));
        Assert.Throws<OnigMatchTimeoutException>(() => regex.Match(input));
    }

    [Fact]
    public void NativeAotSimulationFallsBackCleanlyToBytecodeAndLazyDfa()
    {
        try
        {
            CompiledOnigCore.DisableDynamicCodeForTesting = true;
            var opts = new OnigOptions { ExecutionMode = OnigExecutionMode.AutoTierUp, TierUpThreshold = 1, UseCache = false };
            var regex = new OnigRegex(@"(?:foo|bar)[0-9]+baz", OnigPatternOptions.None, opts);
            for (int i = 0; i < 5; i++)
                Assert.True(regex.IsMatch("xx bar123baz yy"));
            Assert.False(regex.IsTier1Compiled);
            Assert.True(regex.TryFind("xx foo42baz yy".AsSpan(), 0, out var m));
            Assert.Equal(new OnigMatchSpan(3, 8), m);
        }
        finally
        {
            CompiledOnigCore.DisableDynamicCodeForTesting = false;
        }
    }
}
