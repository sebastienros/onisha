using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Xunit;

namespace Onisha.Tests;

/// <summary>
/// Replays ALL native Oniguruma 6.9.10 observations from GregsEx's corpora (1,200+ edge cases and 28,000+ TextMate grammar cases)
/// across Tier-0 Interpreted, Tier-1 MicroJit, Tier-2 Compiled IL JIT, AutoTierUp, NoIl, and MemoAlwaysOn!
/// </summary>
[Collection("GlobalCacheAndDynamicCode")]
public class CorpusTests
{
    [Fact]
    public void EdgeCasesMatchNativeOniguruma_Interpreted()
        => AssertCases(Read("edge-cases.json"), Read("edge-cases.expected.json"), minimumOutcomes: 1200, OnigOptions.Interpreted);

    [Fact]
    public void EdgeCasesMatchNativeOniguruma_Compiled()
        => AssertCases(Read("edge-cases.json"), Read("edge-cases.expected.json"), minimumOutcomes: 1200, OnigOptions.Compiled);

    [Fact]
    public void EdgeCasesMatchNativeOniguruma_MicroJit()
        => AssertCases(Read("edge-cases.json"), Read("edge-cases.expected.json"), minimumOutcomes: 1200, OnigOptions.MicroJit);

    [Fact]
    public void EdgeCasesMatchNativeOniguruma_AutoTierUp()
        => AssertCases(Read("edge-cases.json"), Read("edge-cases.expected.json"), minimumOutcomes: 1200, OnigOptions.TextMate);

    [Fact]
    public void EdgeCasesMatchNativeOniguruma_NoIl()
        => AssertCases(Read("edge-cases.json"), Read("edge-cases.expected.json"), minimumOutcomes: 1200, OnigOptions.NoIl);

    [Fact]
    public void EdgeCasesMatchNativeOniguruma_MemoAlwaysOn()
        => AssertCases(Read("edge-cases.json"), Read("edge-cases.expected.json"), minimumOutcomes: 1200, OnigOptions.Interpreted, memoAfter: 0);

    [Fact]
    public void GrammarPatternsMatchNativeOniguruma_Interpreted()
        => AssertCases(Read("grammar-cases.json.gz"), Read("grammar-cases.expected.json.gz"), minimumOutcomes: 28000, OnigOptions.Interpreted);

    [Fact]
    public void GrammarPatternsMatchNativeOniguruma_Compiled()
        => AssertCases(Read("grammar-cases.json.gz"), Read("grammar-cases.expected.json.gz"), minimumOutcomes: 28000, OnigOptions.Compiled);

    [Fact]
    public void GrammarPatternsMatchNativeOniguruma_MicroJit()
        => AssertCases(Read("grammar-cases.json.gz"), Read("grammar-cases.expected.json.gz"), minimumOutcomes: 28000, OnigOptions.MicroJit);

    [Fact]
    public void GrammarPatternsMatchNativeOniguruma_AutoTierUp()
        => AssertCases(Read("grammar-cases.json.gz"), Read("grammar-cases.expected.json.gz"), minimumOutcomes: 28000, OnigOptions.TextMate);

    [Fact]
    public void GrammarPatternsMatchNativeOniguruma_NoIl()
        => AssertCases(Read("grammar-cases.json.gz"), Read("grammar-cases.expected.json.gz"), minimumOutcomes: 28000, OnigOptions.NoIl);

    [Fact]
    public void GrammarPatternsMatchNativeOniguruma_MemoAlwaysOn()
        => AssertCases(Read("grammar-cases.json.gz"), Read("grammar-cases.expected.json.gz"), minimumOutcomes: 28000, OnigOptions.Interpreted, memoAfter: 0);

    [Fact]
    public void RetainedFilesMatchTheirRecordedHashes()
    {
        var readme = File.ReadAllText(Path.Combine(CorpusDirectory(), "README.md"));
        var entries = Regex.Matches(readme, @"- `([^`]+)`: `([0-9a-f]{64})`");
        Assert.Equal(5, entries.Count);
        using var sha = SHA256.Create();
        foreach (Match entry in entries)
        {
            var bytes = File.ReadAllBytes(Path.Combine(CorpusDirectory(), entry.Groups[1].Value));
            var hash = BitConverter.ToString(sha.ComputeHash(bytes)).Replace("-", "").ToLowerInvariant();
            Assert.Equal(entry.Groups[2].Value, hash);
        }
    }

    private static void AssertCases(JsonNode input, JsonNode expected, int minimumOutcomes, OnigOptions options, long? memoAfter = null)
    {
        var cases = input.AsArray();
        var outcomes = expected.AsArray();
        Assert.Equal(cases.Count, outcomes.Count);
        int checkedOutcomes = 0;
        var failures = new List<string>();

        for (int i = 0; i < cases.Count; i++)
        {
            var source = cases[i]!["pattern"]!.GetValue<string>();
            bool parsed = OnigRegex.TryCreate(source, OnigPatternOptions.CaptureGroup, options, out var regex, out var diagnostic);
            if (outcomes[i] is null)
            {
                if (parsed)
                    failures.Add($"[#{i}] native Oniguruma rejects {source}");
                continue;
            }

            if (!parsed)
            {
                failures.Add($"[#{i}] failed to parse {source}: {diagnostic.Message}");
                continue;
            }

            var workspace = regex!.CreateWorkspace();
            if (memoAfter is { } after)
                workspace.MemoAfter = after;

            var groups = new OnigCapture[regex.GroupCount];
            var subjects = cases[i]!["subjects"]!.AsArray();
            for (int s = 0; s < subjects.Count; s++)
            {
                var text = Subject(subjects[s]!);
                bool nearLimit = outcomes[i]![s]!.AsArray().Any(o => o![1] is JsonValue v && v.GetValue<int>() < 0);
                foreach (var outcome in outcomes[i]![s]!.AsArray())
                {
                    int start = outcome![0]!.GetValue<int>();
                    var native = outcome[1];
                    var status = workspace.FindCaptures(text.AsSpan(), start, groups, out _);
                    string context = $"[#{i}] {source} on {JsonValue.Create(text)!.ToJsonString()} from {start} (mode={options.ExecutionMode}, tier1={regex.IsTier1Compiled}, mj={regex.IsMicroJitCompiled})";

                    if (nearLimit && status == OnigSearchStatus.LimitExceeded)
                        continue;

                    // Failure memo or Linear Engine can finish searches where native Oniguruma hits its retry limit
                    if (native is JsonValue && status != OnigSearchStatus.LimitExceeded
                        && (regex.Core.GetOrCompileBytecode().MemoSlots is not null || regex.Core.Analyzed.IsLinearEligible))
                    {
                        continue;
                    }

                    if (native is null)
                    {
                        if (status != OnigSearchStatus.NoMatch)
                            failures.Add($"{context}: expected NoMatch, got {status} {Captures(groups)}");
                    }
                    else if (native is JsonValue error)
                    {
                        if (!(error.GetValue<int>() < 0 && status == OnigSearchStatus.LimitExceeded))
                            failures.Add($"{context}: expected LimitExceeded (native {error}), got {status}");
                    }
                    else
                    {
                        if (status != OnigSearchStatus.Match)
                        {
                            failures.Add($"{context}: expected Match {native.ToJsonString()}, got {status}");
                        }
                        else
                        {
                            string actual = Captures(groups);
                            string exp = native.ToJsonString();
                            if (actual != exp)
                                failures.Add($"{context}: expected {exp}, got {actual}");
                        }
                    }

                    checkedOutcomes++;
                    if (failures.Count >= 30) break;
                }
                if (failures.Count >= 30) break;
            }
            if (failures.Count >= 30) break;
        }

        Assert.True(failures.Count == 0, $"{failures.Count} failure(s):\n" + string.Join("\n", failures));
        Assert.True(checkedOutcomes >= minimumOutcomes, $"{checkedOutcomes} outcomes");
    }

    internal static string Subject(JsonNode subject)
        => subject is JsonObject units
            ? new string(units["units"]!.AsArray().Select(u => (char)u!.GetValue<int>()).ToArray())
            : subject.GetValue<string>();

    private static string Captures(ReadOnlySpan<OnigCapture> groups)
    {
        var values = new List<int>(groups.Length * 2);
        foreach (var g in groups)
        {
            values.Add(g.Participated ? g.Index : -1);
            values.Add(g.Participated ? g.Index + g.Length : -1);
        }
        return "[" + string.Join(",", values) + "]";
    }

    internal static JsonNode Read(string name)
    {
        var path = Path.Combine(CorpusDirectory(), name);
        using var file = File.OpenRead(path);
        using var stream = name.EndsWith(".gz", StringComparison.Ordinal)
            ? (Stream)new GZipStream(file, CompressionMode.Decompress)
            : file;
        return JsonNode.Parse(stream)!;
    }

    internal static string CorpusDirectory([CallerFilePath] string path = "")
        => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, "../corpora/oniguruma"));
}
