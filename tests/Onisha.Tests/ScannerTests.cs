using Xunit;

namespace Onisha.Tests;

/// <summary>
/// Ports GregsEx's ScannerTests: earliest-start selection, tie breaking, caching on strings &amp; versioned spans,
/// give-up retries, \G / \K, warm zero-allocation, and exhaustive corpus selection agreement (sizes 3, 9, 64, 65, 130).
/// </summary>
[Collection("GlobalCacheAndDynamicCode")]
public class ScannerTests
{
    private static OnigScanner Scanner(params string[] patterns)
        => new(patterns, OnigPatternOptions.CaptureGroup, OnigOptions.TextMate);

    private static OnigScanner Scanner(long maxWork, params string[] patterns)
        => new(patterns, OnigPatternOptions.CaptureGroup, new OnigOptions
        {
            ExecutionMode = OnigExecutionMode.Interpreted,
            MaxWork = maxWork,
            UseCache = false,
        });

    [Fact]
    public void EarliestMatchWinsAndFirstPatternOnTie()
    {
        var scanner = Scanner("b", "a", "(a)");
        Assert.True(scanner.FindNextMatch("xab".AsSpan(), 0, out int index));
        Assert.Equal(1, index);
        Assert.Equal(1, scanner.Captures.Length);
        Assert.Equal(new OnigCapture(true, 1, 1), scanner.Captures[0]);

        Assert.True(scanner.FindNextMatch("xab".AsSpan(), 2, out index));
        Assert.Equal(0, index);
        Assert.False(scanner.FindNextMatch("xyz".AsSpan(), 0, out index));
        Assert.Equal(-1, index);
        Assert.True(scanner.Captures.IsEmpty);
    }

    [Fact]
    public void MatchAtOffsetStopsScan()
    {
        var scanner = Scanner(50, "a", "(x+x+)+(?=a)b");
        const string line = "axxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxa";
        Assert.True(scanner.FindNextMatch(line.AsSpan(), 0, out int index));
        Assert.Equal(0, index);
        Assert.Equal(0, scanner.LimitExceededCount);

        Assert.True(scanner.FindNextMatch(line.AsSpan(), 1, out index));
        Assert.Equal(0, index);
        Assert.Equal(line.Length - 1, scanner.Captures[0].Index);
        Assert.Equal(1, scanner.LimitExceededCount);
    }

    [Fact]
    public void GiveUpIsNotReusedAsMissAtLaterOffset()
    {
        var scanner = Scanner(50, "(x+x+)+(?=a)b|y");
        var line = new string('x', 40) + "ay";
        Assert.False(scanner.FindNextMatch(line, 0, out _));
        Assert.Equal(1, scanner.LimitExceededCount);

        Assert.True(scanner.FindNextMatch(line, 41, out int index));
        Assert.Equal(0, index);
        Assert.Equal(41, scanner.Captures[0].Index);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GiveUpIsSearchedAgainBoundedNumberOfTimes(bool versioned)
    {
        var scanner = Scanner(50, "(x+x+)+(?=a)b|y");
        var line = new string('x', 40) + "ay";
        var buffer = line.ToCharArray();
        for (int offset = 0; offset <= OnigScanner.GiveUpRetries + 2; offset++)
        {
            Assert.False(versioned ? scanner.FindNextMatch(buffer.AsSpan(), 1, offset, out _) : scanner.FindNextMatch(line, offset, out _));
        }
        Assert.False(versioned ? scanner.FindNextMatch(buffer.AsSpan(), 1, 41, out _) : scanner.FindNextMatch(line, 41, out _));
        Assert.Equal(OnigScanner.GiveUpRetries + 4, scanner.LimitExceededCount);

        line = new string(line.ToCharArray());
        Assert.False(versioned ? scanner.FindNextMatch(buffer.AsSpan(), 2, 0, out _) : scanner.FindNextMatch(line, 0, out _));
        Assert.True(versioned ? scanner.FindNextMatch(buffer.AsSpan(), 2, 41, out int index) : scanner.FindNextMatch(line, 41, out index));
        Assert.Equal(0, index);
        Assert.Equal(41, scanner.Captures[0].Index);
    }

    [Fact]
    public void CapturesAreThoseOfSelectedPattern()
    {
        var scanner = Scanner("(x)(y)?", "(a)");
        Assert.True(scanner.FindNextMatch("ax", 1, out int index));
        Assert.Equal(0, index);
        Assert.Equal(3, scanner.Captures.Length);
        Assert.False(scanner.Captures[2].Participated);
    }

    [Fact]
    public void StringInputReusesLastResultWhileArraysDoNot()
    {
        var scanner = Scanner("c", "b");
        const string line = "abcabc";
        Assert.True(scanner.FindNextMatch(line, 0, out int index));
        Assert.Equal(1, index);
        Assert.True(scanner.FindNextMatch(line, 2, out index));
        Assert.Equal(0, index);
        Assert.Equal(2, scanner.Captures[0].Index);
        Assert.True(scanner.FindNextMatch(line, 3, out index));
        Assert.Equal(1, index);
        Assert.Equal(4, scanner.Captures[0].Index);

        var buffer = "abc".ToCharArray();
        Assert.True(scanner.FindNextMatch(buffer.AsMemory(), 0, out index));
        Assert.Equal(1, index);
        buffer[1] = 'z';
        Assert.True(scanner.FindNextMatch(buffer.AsMemory(), 0, out index));
        Assert.Equal(0, index);
    }

    [Fact]
    public void VersionedSpanKeepsResultsWhileVersionAndLengthStay()
    {
        var scanner = Scanner("c", ".*z");
        var buffer = "abcabc.".ToCharArray();
        Assert.True(scanner.FindNextMatch(buffer.AsSpan(0, 6), 7, 0, out int index));
        Assert.Equal(0, index);
        buffer[5] = 'z';
        Assert.False(scanner.FindNextMatch(buffer.AsSpan(0, 6), 7, 3, out _));

        Assert.True(scanner.FindNextMatch(buffer.AsSpan(0, 6), 8, 3, out index));
        Assert.Equal(1, index);
        Assert.Equal(3, scanner.Captures[0].Index);

        buffer[5] = 'c';
        Assert.True(scanner.FindNextMatch(buffer.AsSpan(), 9, 0, out _));
        buffer[5] = 'z';
        Assert.True(scanner.FindNextMatch(buffer.AsSpan(0, 6), 9, 3, out index));
        Assert.Equal(1, index);

        buffer[5] = 'c';
        Assert.True(scanner.FindNextMatch(buffer.AsSpan(0, 6), 0, 0, out _));
        buffer[5] = 'z';
        Assert.True(scanner.FindNextMatch(buffer.AsSpan(0, 6), 0, 3, out index));
        Assert.Equal(1, index);

        buffer[5] = 'c';
        Assert.True(scanner.FindNextMatch(buffer.AsSpan(0, 6), (1L << 32) | 10, 0, out _));
        buffer[5] = 'z';
        Assert.True(scanner.FindNextMatch(buffer.AsSpan(0, 6), 10, 3, out index));
        Assert.Equal(1, index);
    }

    [Fact]
    public void SearchStartPatternsAreNotReused()
    {
        var scanner = Scanner("\\Gb");
        const string line = "abc";
        Assert.False(scanner.FindNextMatch(line, 0, out _));
        Assert.True(scanner.FindNextMatch(line, 1, out int index));
        Assert.Equal(0, index);
    }

    [Theory]
    [InlineData("a", "(x+x+)+(?=a)b")]
    [InlineData("(x+x+)+(?=a)b", "a")]
    public void NoPatternIsTriedPastWinningStart(string first, string second)
    {
        var scanner = Scanner(50, first, second);
        var line = "xa" + new string('x', 40) + "a";
        foreach (var memory in new[] { line.AsMemory(), line.ToCharArray().AsMemory() })
        {
            Assert.True(scanner.FindNextMatch(memory, 0, out int index));
            Assert.Equal("a", index == 0 ? first : second);
            Assert.Equal(1, scanner.Captures[0].Index);
        }
        Assert.Equal(0, scanner.LimitExceededCount);
    }

    [Theory]
    [InlineData("    const result = await fetchItems(request.id, { limit: 20 }); // load\n")]
    [InlineData("😀 let a = \"b\"; 😀.x(1) // c\n")]
    [InlineData("\n\n  x\ty\n\n")]
    public void SelectionAgreesWithSearchingEveryPatternToEnd(string line)
        => AssertSelectionAgrees(["\\b(const|let|var)\\b", "//.*$", "\"", "(?<=\\.)\\w+", "\\w+(?=\\()", "^\\s+", "[{}()\\[\\];,.]", "\\d+", "\\G\\s"], line);

    [Theory]
    [InlineData("call(a, b); x = (1 + 2);")]
    [InlineData("no parens at all here")]
    [InlineData("trailing (")]
    [InlineData("((((;")]
    [InlineData("a; b; c(d); e")]
    public void SelectionAgreesWhenPatternsRequireSameText(string line)
        => AssertSelectionAgrees(["\\w+(?=\\()", "\\(([^()]*)\\)", "[a-z]+\\s*\\(", ";.*\\(", "\\w+\\s*;", "\\d+", "[=;,]", "\\b[a-z]\\b(?=.*;)"], line);

    [Theory]
    [InlineData(3)]
    [InlineData(9)]
    [InlineData(64)]
    [InlineData(65)]
    [InlineData(130)]
    public void SelectionAgreesOverGrammarPatterns(int size)
    {
        var cases = CorpusTests.Read("grammar-cases.json.gz").AsArray();
        var patterns = new List<OnigRegex>();
        var lines = new List<string> { "😀 let a = \"b\"; 😀.x(1) // c\n", "a\uD83Db = \uDE00 c\uD83D" };
        foreach (var source in cases.Select(c => c!["pattern"]!.GetValue<string>()).Distinct())
        {
            if (OnigRegex.TryCreate(source, OnigPatternOptions.CaptureGroup, OnigOptions.TextMate, out var regex, out _))
                patterns.Add(regex!);
        }

        lines.AddRange(cases.SelectMany(c => c!["subjects"]!.AsArray()).Select(s => CorpusTests.Subject(s!)));
        lines = lines.Distinct().ToList();
        Assert.True(patterns.Count > 1000 && lines.Count > 30);

        var random = new Random(size);
        int skip = size * 7 % 5;
        for (int first = skip * size; first + size <= patterns.Count; first += 5 * size)
        {
            var set = patterns.GetRange(first, size);
            var workspaces = set.Select(p => p.CreateWorkspace()).ToArray();
            var ascending = new OnigScanner(set);
            var walking = new OnigScanner(set);
            var descending = new OnigScanner(set);
            var shuffled = new OnigScanner(set);
            var uncached = new OnigScanner(set);
            var versioned = new OnigScanner(set);
            var shared = new char[lines.Max(l => l.Length)];
            long version = 0;

            foreach (var line in lines)
            {
                var expected = new (int Index, OnigCapture[] Captures)[line.Length + 1];
                for (int at = 0; at <= line.Length; at++)
                {
                    var best = new OnigMatchSpan(int.MaxValue, 0);
                    expected[at].Index = -1;
                    for (int i = 0; i < workspaces.Length; i++)
                    {
                        if (workspaces[i].Find(line.AsSpan(), at, out var match) == OnigSearchStatus.Match && match.Index < best.Index)
                        {
                            expected[at].Index = i;
                            best = match;
                        }
                    }

                    if (expected[at].Index >= 0)
                    {
                        expected[at].Captures = new OnigCapture[set[expected[at].Index].GroupCount];
                        Assert.Equal(OnigSearchStatus.Match, workspaces[expected[at].Index].FindCaptures(line.AsSpan(), at, expected[at].Captures, out _));
                    }
                }

                void Check(string order, OnigScanner sc, ReadOnlyMemory<char> memory, int at)
                {
                    sc.FindNextMatch(memory, at, out int index);
                    Assert.True(expected[at].Index == index, $"{order} from {at} of {line}: pattern {index}, expected {expected[at].Index}, of {first}..{first + size}");
                    if (index >= 0) Assert.Equal(expected[at].Captures, sc.Captures.ToArray());
                }

                void CheckVersioned(int at)
                {
                    versioned.FindNextMatch(shared.AsSpan(0, line.Length), version, at, out int index);
                    Assert.True(expected[at].Index == index, $"versioned from {at} of {line}: pattern {index}, expected {expected[at].Index}, of {first}..{first + size}");
                    if (index >= 0) Assert.Equal(expected[at].Captures, versioned.Captures.ToArray());
                }

                var buffer = line.ToCharArray();
                var order = Enumerable.Range(0, line.Length + 1).OrderBy(_ => random.Next()).ToArray();
                for (int at = 0; at <= line.Length; at++)
                {
                    Check("ascending", ascending, line.AsMemory(), at);
                    Check("descending", descending, line.AsMemory(), line.Length - at);
                    Check("shuffled", shuffled, line.AsMemory(), order[at]);
                    Check("uncached", uncached, buffer, at);
                }

                line.AsSpan().CopyTo(shared);
                version++;
                for (int at = 0; at <= line.Length;)
                {
                    CheckVersioned(at);
                    Check("walking", walking, line.AsMemory(), at);
                    if (expected[at].Index < 0) break;
                    var w = expected[at].Captures[0];
                    at = w.Index + Math.Max(1, w.Length);
                }
            }
        }
    }

#if !NETFRAMEWORK
    [Fact]
    public void WarmScannerDoesNotAllocate()
    {
        var scanner = Scanner("\\b(const|let|var)\\b", "//.*$", "\"", "(?<=\\.)\\w+", "\\w+(?=\\()", "^\\s+", "[{}()\\[\\];,.]", "\\d+");
        const string line = "    const result = await fetchItems(request.id, { limit: 20 }); // load\n";
        for (int iter = 0; iter < 50; iter++)
        {
            int p = 0;
            while (p <= line.Length && scanner.FindNextMatch(line, p, out _))
                p = scanner.Captures[0].Index + Math.Max(1, scanner.Captures[0].Length);
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        int total = 0;
        for (int iter = 0; iter < 50; iter++)
        {
            int p = 0;
            while (p <= line.Length && scanner.FindNextMatch(line, p, out _))
            {
                total++;
                p = scanner.Captures[0].Index + Math.Max(1, scanner.Captures[0].Length);
            }
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(total > 0);
        Assert.Equal(0, allocated);
    }
#endif

    private static void AssertSelectionAgrees(string[] sources, string line)
    {
        var patterns = sources.Select(s => new OnigRegex(s, OnigPatternOptions.CaptureGroup, OnigOptions.TextMate)).ToArray();
        var workspaces = patterns.Select(p => p.CreateWorkspace()).ToArray();
        var scanner = new OnigScanner(patterns);

        for (int at = 0; at <= line.Length; at++)
        {
            int expectedIdx = -1;
            int bestStart = int.MaxValue;
            OnigCapture[]? expectedCaps = null;
            for (int i = 0; i < workspaces.Length; i++)
            {
                var caps = new OnigCapture[patterns[i].GroupCount];
                if (workspaces[i].FindCaptures(line.AsSpan(), at, caps, out _) == OnigSearchStatus.Match && caps[0].Index < bestStart)
                {
                    bestStart = caps[0].Index;
                    expectedIdx = i;
                    expectedCaps = caps;
                }
            }

            bool matched = scanner.FindNextMatch(line, at, out int actualIdx);
            Assert.Equal(expectedIdx >= 0, matched);
            Assert.Equal(expectedIdx, actualIdx);
            if (matched) Assert.Equal(expectedCaps, scanner.Captures.ToArray());
        }
    }
}
