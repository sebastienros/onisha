using GregsEx;
using GregsEx.SourceGeneration;

namespace Onisha.Benchmarks;

/// <summary>
/// AOT source-generated GregsEx kernels ([GeneratedPattern]) for the 10 TextMate C# benchmark shapes,
/// allowing direct comparison of Onisha's runtime Tier-1 IL JIT &amp; SIMD fast paths against GregsEx's fastest codegen tier!
/// </summary>
internal static partial class GeneratedGregsExShapes
{
    [GeneratedPattern(@"(?:(?:(\?)\s*)?(\.)\s*|(->)\s*)?(?:(@?[_[:alpha:]][_[:alnum:]]*)\s*)?(?:(\?)\s*)?(?=\[)", OnigurumaOptions.CaptureGroup)]
    private static partial OnigurumaPattern ElementAccess();
    [GeneratedPattern(@"(?=\[)", OnigurumaOptions.CaptureGroup)]
    private static partial OnigurumaPattern LookaheadBracket();
    [GeneratedPattern(@"(@?[_[:alpha:]][_[:alnum:]]*)(?=\s*(?:(?:\?\s*)?\.|->)\s*@?[_[:alpha:]][_[:alnum:]]*)", OnigurumaOptions.CaptureGroup)]
    private static partial OnigurumaPattern MemberIdent();
    [GeneratedPattern(@"(^\s+)?(//).*$", OnigurumaOptions.CaptureGroup)]
    private static partial OnigurumaPattern Comment();
    [GeneratedPattern(@"\b(bool|s?byte|u?short|n?u?int|u?long|float|double|decimal|char|string|object|void|dynamic)\b", OnigurumaOptions.CaptureGroup)]
    private static partial OnigurumaPattern Keywords();
    [GeneratedPattern(@"@?[_[:alpha:]][_[:alnum:]]*", OnigurumaOptions.CaptureGroup)]
    private static partial OnigurumaPattern Identifier();
    [GeneratedPattern(@"(?<=\s|^)(?:var|int|string|void)(?=\s)", OnigurumaOptions.CaptureGroup)]
    private static partial OnigurumaPattern KeywordLookbehind();
    [GeneratedPattern(@"\b(?!_)[a-z]+(?=\()", OnigurumaOptions.CaptureGroup)]
    private static partial OnigurumaPattern IdentNotPrefixed();
    [GeneratedPattern(@"\G\s*([a-zA-Z_]+|\d+|[^\sa-zA-Z_\d])", OnigurumaOptions.CaptureGroup)]
    private static partial OnigurumaPattern StickyToken();
    [GeneratedPattern(@"[\t ]*+(alias)[\t ]*+((?:((?<!\w)-\w+)\b[\t ]*+)*)[\t ]*+((?<!\w)[-0-9A-Z_a-z]+(?!\w))(?:(\[)((?:(?:\$?(?<!\w)[-0-9A-Z_a-z]+(?!\w)|@)|\*)|(-?\d+))(]))?(?:(?:(=)|(\+=))|(-=))", OnigurumaOptions.CaptureGroup)]
    private static partial OnigurumaPattern ShellAlias();

    internal static readonly Dictionary<string, Func<OnigurumaPattern>> Map = new()
    {
        ["tm-element-access"] = ElementAccess,
        ["tm-lookahead-bracket"] = LookaheadBracket,
        ["tm-member-ident"] = MemberIdent,
        ["tm-comment"] = Comment,
        ["tm-keywords"] = Keywords,
        ["tm-identifier"] = Identifier,
        ["keyword-lookbehind"] = KeywordLookbehind,
        ["ident-not-prefixed"] = IdentNotPrefixed,
        ["sticky-token"] = StickyToken,
        ["shell-alias"] = ShellAlias,
    };
}
