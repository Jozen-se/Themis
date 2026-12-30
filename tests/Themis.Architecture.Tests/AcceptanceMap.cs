using System.Text;
using System.Text.RegularExpressions;

namespace Themis.Architecture.Tests;

/// <summary>
/// The acceptance map (milestone 2 step 14, P14-12; D-80, RR-127): the rules, invariants and built scenarios of the design snapshots,
/// each with the tests whose names carry its ID. <see cref="AcceptanceMapTests"/> compares the rendered text with docs/acceptance-map.md.
/// It is a naming bar: a test with the ID in its name exists. It does not prove that the test proves the rule.
/// </summary>
internal sealed partial class AcceptanceMap
{
    /// <summary>The IDs no test name carries, one a line as "ID | reason"; a line that starts with # is a comment.</summary>
    public const string ReasonFile = "tests/Themis.Architecture.Tests/ids-without-a-test.txt";

    /// <summary>The IDs whose tests do not cover the whole rule, one a line as "ID | note"; the note stands beside the ID in the map.</summary>
    public const string NoteFile = "tests/Themis.Architecture.Tests/partly-tested-ids.txt";

    private static readonly (string Heading, string Prefix)[] Sections = [("Rules", "R-"), ("Invariants", "I-"), ("Scenarios", "SC-")];

    private readonly SortedDictionary<string, string[]> _tests = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _reasons;
    private readonly Dictionary<string, string> _notes;

    /// <param name="designs">The texts of the documents that define the IDs.</param>
    /// <param name="testSources">The C# sources of the tests.</param>
    /// <param name="reasonLines">The lines of <see cref="ReasonFile"/>.</param>
    /// <param name="noteLines">The lines of <see cref="NoteFile"/>.</param>
    public AcceptanceMap(IReadOnlyCollection<string> designs, IEnumerable<string> testSources, IEnumerable<string> reasonLines, IEnumerable<string> noteLines)
    {
        List<string> problems = [];
        string[] ids = [.. designs.SelectMany(DefinedIds).Distinct(StringComparer.Ordinal)];
        problems.AddRange(designs.SelectMany(design => MentionedId().Matches(design)).Select(match => match.Value).Distinct(StringComparer.Ordinal)
            .Where(id => !ids.Contains(id)).Select(id => $"{id} is mentioned in the design snapshots, but no table row defines it."));

        TestName[] tests = [.. testSources.SelectMany(TestNames)];
        foreach (string id in ids)
        {
            Regex cites = new($"(?:^|_){id.Replace('-', '_')}(?:_|$)", RegexOptions.CultureInvariant);
            _tests[id] = [.. tests.Where(test => cites.IsMatch(test.Method)).Select(test => $"{test.Class}.{test.Method}").Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
        }

        _reasons = Read(reasonLines, problems);
        _notes = Read(noteLines, problems);
        problems.AddRange(_tests.Where(pair => pair.Value.Length == 0 && !_reasons.ContainsKey(pair.Key)).Select(pair => $"{pair.Key} has no test with its ID in the name and no reason in the list."));
        problems.AddRange(_reasons.Keys.Where(id => _tests.TryGetValue(id, out string[]? named) && named.Length > 0).Select(id => $"{id} has a test; remove it from the list."));
        problems.AddRange(_reasons.Keys.Where(id => !_tests.ContainsKey(id)).Select(id => $"{id} is listed, but the design snapshots define no such rule, invariant or built scenario."));
        problems.AddRange(_notes.Keys.Where(id => !_tests.TryGetValue(id, out string[]? named) || named.Length == 0).Select(id => $"{id} has a note, but no test."));
        Problems = problems;
    }

    public IReadOnlyList<string> Problems { get; }

    /// <summary>A table row whose first cell is the ID alone. A scenario counts only when its row says it is built.</summary>
    [GeneratedRegex(@"^\|\s*(?:(?<id>R-[A-Z0-9]+-\d{2}|I-\d{2})\s*\||(?<id>SC-\d{2})\s*\|.*\(built\)).*$", RegexOptions.Multiline)]
    private static partial Regex DefiningRow();

    [GeneratedRegex(@"\b(?<![A-Z]-)(?:R-[A-Z0-9]+|I)-\d{2}\b")]
    private static partial Regex MentionedId();

    [GeneratedRegex(@"^[ \t]*\[(?:\w+(?:\([^)\n]*\))?,\s*)*(?:Fact|Theory)\b", RegexOptions.Multiline)]
    private static partial Regex TestAttribute();

    [GeneratedRegex(@"^[ \t]*public\s+(?:static\s+)?(?:async\s+)?(?:Task|ValueTask|void)\s+(?<name>\w+)\s*\(", RegexOptions.Multiline)]
    private static partial Regex Method();

    [GeneratedRegex(@"^(?:public|internal)\s+(?:sealed\s+|abstract\s+|partial\s+)*class\s+(?<name>\w+)", RegexOptions.Multiline)]
    private static partial Regex TopLevelClass();

    /// <summary>String and character literals, so that a comment sign inside one is left alone, and what never runs: comments and the text from #if to #endif.</summary>
    [GeneratedRegex("""(?<literal>\"{3}[\s\S]*?\"{3}|@\$?"(?:[^"]|"")*"|\$@"(?:[^"]|"")*"|"(?:\\.|[^"\\\n])*"|'(?:\\.|[^'\\\n])+')|/\*[\s\S]*?\*/|//[^\n]*|^[ \t]*\#if\b[\s\S]*?^[ \t]*\#endif""", RegexOptions.Multiline)]
    private static partial Regex LiteralOrInactive();

    [GeneratedRegex(@"\bSkip\s*=")]
    private static partial Regex Skipped();

    private static IEnumerable<string> DefinedIds(string design) => DefiningRow().Matches(design).Select(match => match.Groups["id"].Value);

    /// <summary>The texts of a list file by ID.</summary>
    private static Dictionary<string, string> Read(IEnumerable<string> lines, List<string> problems)
    {
        Dictionary<string, string> texts = new(StringComparer.Ordinal);
        foreach (string line in lines.Select(line => line.Trim()).Where(line => line.Length > 0 && !line.StartsWith('#')))
        {
            string[] parts = line.Split('|', 2, StringSplitOptions.TrimEntries);
            if (parts.Length < 2 || parts[1].Length == 0)
            {
                problems.Add($"{parts[0]} is listed without a text.");
            }

            if (!texts.TryAdd(parts[0], parts[^1]))
            {
                problems.Add($"{parts[0]} is listed twice.");
            }
        }

        return texts;
    }

    /// <summary>The C# source without its comments and without the text from #if to #endif; string literals stay.</summary>
    internal static string ActiveSource(string text) => LiteralOrInactive().Replace(text, match => match.Groups["literal"].Success ? match.Value : string.Empty);

    /// <summary>The source from <see cref="ActiveSource"/> with every string and character literal overwritten by spaces, so that positions stay.</summary>
    internal static string WithoutLiterals(string activeSource) => LiteralOrInactive().Replace(activeSource, match => new string(' ', match.Length));

    /// <summary>The method after each [Fact] or [Theory] that starts a line, whatever its other attributes hold, and the top-level class around it. Text in
    /// comments or between #if and #endif, and a test with Skip in its attributes, do not count.</summary>
    internal static IEnumerable<TestName> TestNames(string text)
    {
        string source = ActiveSource(text);
        foreach (Match attribute in TestAttribute().Matches(source))
        {
            Match method = Method().Match(source, attribute.Index);
            Match? type = TopLevelClass().Matches(source).LastOrDefault(match => match.Index < attribute.Index);
            if (!method.Success || type is null)
            {
                throw new InvalidOperationException($"No test method or class found for the attribute at character {attribute.Index} of: {source[..Math.Min(200, source.Length)]}");
            }

            if (Skipped().IsMatch(source[attribute.Index..method.Index]))
            {
                continue;
            }

            yield return new TestName(type.Groups["name"].Value, method.Groups["name"].Value);
        }
    }

    /// <summary>The text of docs/acceptance-map.md.</summary>
    public string Render()
    {
        StringBuilder text = new();
        text.Append("# Acceptance map\n\n")
            .Append("Every rule and invariant that the snapshots of the Foundation Design and the Phase 0 Specification define, and every scenario of the\n")
            .Append("Specification's catalogue marked as built, with the tests whose names carry its ID (D-80, RR-127).\n\n")
            .Append("**What this shows, and what it does not:** a test with the ID in its name exists. The map does not prove that the test proves the rule,\n")
            .Append("and it does not say that the test passes; CI runs the tests. A test in a comment, between `#if` and `#endif` or with `Skip` on its\n")
            .Append("attribute does not count. Not detected: a test that skips itself while it runs (`Assert.Skip`), and one that a filter leaves out of the run.\n\n")
            .Append("Generated; do not edit it by hand. An ID without a test has its reason in\n")
            .Append('`').Append(ReasonFile).Append("`, and an ID whose tests\n")
            .Append("do not cover all of it has a note in `").Append(NoteFile).Append("`. Regenerate with\n")
            .Append("`THEMIS_ACCEPTANCE_MAP_RECORD=1 dotnet test --project tests/Themis.Architecture.Tests --filter-class Themis.Architecture.Tests.AcceptanceMapTests`.\n\n")
            .Append("| | IDs | With a test | Without a test |\n|---|---|---|---|\n");
        foreach ((string heading, string prefix) in Sections)
        {
            string[][] tests = [.. Section(prefix).Select(pair => pair.Value)];
            text.Append("| ").Append(heading).Append(" | ").Append(tests.Length).Append(" | ").Append(tests.Count(named => named.Length > 0)).Append(" | ").Append(tests.Count(named => named.Length == 0)).Append(" |\n");
        }

        foreach ((string heading, string prefix) in Sections)
        {
            text.Append("\n## ").Append(heading).Append('\n');
            foreach ((string id, string[] tests) in Section(prefix))
            {
                text.Append("\n### ").Append(id).Append("\n\n");
                if (tests.Length == 0)
                {
                    text.Append("No test: ").Append(_reasons.GetValueOrDefault(id, "(no reason given)")).Append('\n');
                }

                if (_notes.TryGetValue(id, out string? note))
                {
                    text.Append(note).Append("\n\n");
                }

                foreach (string test in tests)
                {
                    text.Append("- `").Append(test).Append("`\n");
                }
            }
        }

        return text.ToString();
    }

    private IEnumerable<KeyValuePair<string, string[]>> Section(string prefix) => _tests.Where(pair => pair.Key.StartsWith(prefix, StringComparison.Ordinal));

    /// <summary>A test method and the class it stands in.</summary>
    internal sealed record TestName(string Class, string Method);
}
