using System.IO.Compression;
using System.Text.Json.Nodes;

namespace Onisha.Benchmarks;

internal static class BenchmarkData
{
    public static readonly (string Name, string Pattern)[] TextMateShapes =
    [
        ("tm-element-access", @"(?:(?:(\?)\s*)?(\.)\s*|(->)\s*)?(?:(@?[_[:alpha:]][_[:alnum:]]*)\s*)?(?:(\?)\s*)?(?=\[)"),
        ("tm-lookahead-bracket", @"(?=\[)"),
        ("tm-member-ident", @"(@?[_[:alpha:]][_[:alnum:]]*)(?=\s*(?:(?:\?\s*)?\.|->)\s*@?[_[:alpha:]][_[:alnum:]]*)"),
        ("tm-comment", @"(^\s+)?(//).*$"),
        ("tm-keywords", @"\b(bool|s?byte|u?short|n?u?int|u?long|float|double|decimal|char|string|object|void|dynamic)\b"),
        ("tm-identifier", @"@?[_[:alpha:]][_[:alnum:]]*"),
        ("keyword-lookbehind", @"(?<=\s|^)(?:var|int|string|void)(?=\s)"),
        ("ident-not-prefixed", @"\b(?!_)[a-z]+(?=\()"),
        ("sticky-token", @"\G\s*([a-zA-Z_]+|\d+|[^\sa-zA-Z_\d])"),
        ("shell-alias", @"[\t ]*+(alias)[\t ]*+((?:((?<!\w)-\w+)\b[\t ]*+)*)[\t ]*+((?<!\w)[-0-9A-Z_a-z]+(?!\w))(?:(\[)((?:(?:\$?(?<!\w)[-0-9A-Z_a-z]+(?!\w)|@)|\*)|(-?\d+))(]))?(?:(?:(=)|(\+=))|(-=))"),
    ];

    public static readonly Dictionary<string, string> GrammarFirstLines = new()
    {
        ["shellscript"] = "#!/bin/bash",
        ["typescript"] = "// Using 'typeof' to infer types",
        ["csharp"] = "using KCTest.Infrastructure.Database;",
        ["html"] = "<!DOCTYPE html>",
    };

    public static string FindRepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null && !File.Exists(Path.Combine(dir, "Onisha.slnx")))
            dir = Path.GetDirectoryName(dir);
        return dir ?? throw new InvalidOperationException("Run benchmarks from inside the Onisha repository.");
    }

    public static string[] LoadCSharpLines()
    {
        var root = FindRepoRoot();
        var srcDir = Path.Combine(root, "src", "Onisha");
        var lines = new List<string>(8000);
        foreach (var file in Directory.EnumerateFiles(srcDir, "*.cs", SearchOption.AllDirectories).OrderBy(f => f, StringComparer.Ordinal))
        {
            if (file.EndsWith(".g.cs", StringComparison.OrdinalIgnoreCase)) continue;
            foreach (var line in File.ReadLines(file))
                lines.Add(line + "\n");
        }
        return lines.ToArray();
    }

    public static (List<string> Patterns, string[] Lines) LoadGrammarCorpus(string firstLine)
    {
        var path = Path.Combine(FindRepoRoot(), "tests", "corpora", "oniguruma", "grammar-cases.json.gz");
        using var file = File.OpenRead(path);
        using var gz = new GZipStream(file, CompressionMode.Decompress);
        var cases = JsonNode.Parse(gz)!.AsArray();
        var patterns = new List<string>();
        var lines = new List<string>();
        foreach (var c in cases)
        {
            var subjects = c!["subjects"]!.AsArray();
            if (subjects.Count == 0 || subjects[0] is not JsonValue first || first.GetValue<string>() != firstLine)
                continue;

            patterns.Add(c["pattern"]!.GetValue<string>());
            if (lines.Count == 0)
                lines.AddRange(subjects.Select(s => s is JsonValue v ? v.GetValue<string>() : ""));
        }
        return (patterns, lines.ToArray());
    }

    public static (List<(string Rule, string Pattern)> Patterns, string[] Lines) LoadCSharpCallCorpus()
    {
        var path = Path.Combine(FindRepoRoot(), "tests", "corpora", "oniguruma", "csharp-subexp-calls.json");
        var fixture = JsonNode.Parse(File.ReadAllText(path))!;
        var patterns = fixture["patterns"]!.AsArray()
            .Select(p => (p!["rule"]!.GetValue<string>(), p["pattern"]!.GetValue<string>()))
            .ToList();
        var lines = fixture["subjects"]!.AsArray().Select(s => s!.GetValue<string>()).ToArray();
        return (patterns, lines);
    }

    private static readonly string[] Syllables = ["sel", "ect", "ins", "ert", "up", "da", "te", "fi", "le", "st", "at", "us", "off", "set", "ra", "no"];

    public static (string Pattern, string Line) BuildKeywordAlternation(int wordCount, bool ignoreCase)
    {
        var words = new SortedSet<string>(StringComparer.Ordinal);
        for (int i = 0; words.Count < wordCount; i++)
            words.Add(Syllables[i % 16] + Syllables[(i / 16) % 16] + Syllables[(i / 256) % 16]);

        string pattern = (ignoreCase ? @"(?i)" : "") + @"\b(" + string.Join("|", words) + @")\b";
        var list = words.ToArray();
        var parts = new List<string>(80);
        for (int i = 0; i < 40; i++)
        {
            parts.Add(list[(i * 7919) % list.Length]);
            parts.Add("ident_" + i + " = (" + i + ");");
        }
        return (pattern, string.Join(" ", parts));
    }

    public static string BuildIgnoreCaseParsePattern(int wordCount)
    {
        var words = new List<string>(wordCount);
        for (int i = 0; i < wordCount; i++)
            words.Add(Syllables[i % 16] + Syllables[(i / 16) % 16] + Syllables[(i / 256) % 16] + "_" + (i % 7));
        return @"\b(?i)(" + string.Join("|", words) + @")\b";
    }

    /// <summary>
    /// Focused regression benchmark suite guarding Tier-1 IL recursive subexpression calls (\g&lt;name&gt;, \g&lt;0&gt;),
    /// backtracking across call returns, non-nullable capture loops, upfront required-literal fast-fail,
    /// 2-stage reverse-reachable lookahead anchors, and ASCII ignore-case multi-fold keyword tables.
    /// </summary>
    public static (string Name, string Pattern, string[] Lines)[] LoadRegressionCases()
    {
        var (_, callSubjects) = LoadCSharpCallCorpus();
        var csharpLines = LoadCSharpLines();

        string[] nestedG0Lines =
        [
            "xx aaabbb yy aaaaaabbbbbb zz ab cc aaaaabbbbb dd",
            "no match here at all, just identifiers and numbers 12345",
            "aabb aab aaaaabbbbbbb ((nested)) aaaaaaaabbbbbbbb done",
            "prefix aabbb suffix aaaabbbb end",
        ];

        string[] backtrackReturnLines =
        [
            "foo_bar : foo_bar = 1; alpha : beta_gamma = 2; no_eq : here;",
            "user_id : user_id = 42; first_name : last = 0; x : y_z = 9;",
            "plain_text without colons or equals anywhere on this line",
            "a_b : a_b = c_d : c_d = e : f_g = 3; lone_token : lone_token;",
        ];

        string[] shellAliasLines = csharpLines
            .Take(2000)
            .Concat([
                "alias ll='ls -la'\n",
                "    alias -g -x my_cmd[0]='echo hi'\n",
                "  alias foo_bar='baz'\n",
                "alias not_assigned_here\n",
            ])
            .ToArray();

        string[] icMultiFoldLines = csharpLines.Take(1500).ToArray();

        return
        [
            ("recursive-balanced-parens", @"(?<tuple>\((?:[^()]|\g<tuple>)+\))", callSubjects),
            ("recursive-generic-type-args", @"(?<ident>@?[_[:alpha:]][_[:alnum:]]*)(?<type_args>\s*<(?:[^<>]|\g<type_args>)+>\s*)", callSubjects),
            ("recursive-whole-pattern-g0", @"a\g<0>?b", nestedG0Lines),
            ("call-backtrack-across-return", @"(?<tok>[a-z]+(?:_[a-z]+)?)\s*:\s*\g<tok>\s*=", backtrackReturnLines),
            ("capture-in-nonnullable-loop", @"[\t ]*+(alias)[\t ]*+((?:((?<!\w)-\w+)\b[\t ]*+)*)[\t ]*+((?<!\w)[-0-9A-Z_a-z]+(?!\w))(?:(\[)((?:(?:\$?(?<!\w)[-0-9A-Z_a-z]+(?!\w)|@)|\*)|(-?\d+))(]))?(?:(?:(=)|(\+=))|(-=))", shellAliasLines),
            ("short-line-required-literal-miss", @"(^\s+)?(//).*$", csharpLines),
            ("two-stage-lookahead-anchor", @"(@?[_[:alpha:]][_[:alnum:]]*)(?=\s*(?:(?:\?\s*)?\.|->)\s*@?[_[:alpha:]][_[:alnum:]]*)", csharpLines),
            ("ic-multifold-keywords", @"(?i)\b(offset|status|file|first|stuff|class|select|insert|update|delete|flush|filter|style|static|struct|string|switch|sizeof|stackalloc|sealed)\b", icMultiFoldLines),
        ];
    }
}
