using System.Text.RegularExpressions;

namespace Themis.Architecture.Tests;

/// <summary>
/// Keeps code and the design snapshots in step (RR-08, accepted 2026-10-09): every rule, principle, decision,
/// invariant or posting event ID cited in code, tests or database scripts must exist in a snapshot under
/// docs/design, and every snapshot must carry the revision of the live document it was taken from.
/// </summary>
[Trait("Category", "Architecture")]
public sealed partial class DesignReferenceTests
{
    private static readonly string[] SourceRoots = ["src", "tests", "db", "eng"];
    private static readonly string[] SourceExtensions = [".cs", ".sql", ".txt", ".csproj", ".props", ".py"];

    // The area part of a rule ID is letters with at most one digit among them after the first letter, such as R-LED or
    // R-O2C (RR-149), so an R-O2C citation is checked like any other.
    [GeneratedRegex(@"\b(?:R-[A-Z](?=[A-Z0-9]{1,3}-)[A-Z]*\d?[A-Z]*-\d{2}|[PDIE]-\d{2})\b")]
    private static partial Regex DesignId();

    [GeneratedRegex(@"^> \*\*Snapshot\*\* of the live document .+, revision \d+, taken \d{4}-\d{2}-\d{2}\.$", RegexOptions.Multiline)]
    private static partial Regex SnapshotHeader();

    [Fact]
    public void Every_design_id_cited_in_code_exists_in_a_snapshot()
    {
        string root = RepositoryRoot();
        HashSet<string> documented = Directory.GetFiles(Path.Combine(root, "docs", "design"), "*.md")
            .SelectMany(path => DesignId().Matches(File.ReadAllText(path)).Select(match => match.Value))
            .ToHashSet(StringComparer.Ordinal);

        List<string> unknown = [];
        foreach (string file in SourceFiles(root))
        {
            foreach (Match match in DesignId().Matches(File.ReadAllText(file)))
            {
                if (!documented.Contains(match.Value))
                {
                    unknown.Add($"{match.Value} in {Path.GetRelativePath(root, file)}");
                }
            }
        }

        Assert.True(documented.Count > 100, "The snapshots under docs/design look empty.");
        Assert.True(unknown.Count == 0, $"IDs cited in code but absent from docs/design:{Environment.NewLine}{string.Join(Environment.NewLine, unknown.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal))}");
    }

    [Theory]
    [InlineData("R-LED-01", true)]
    [InlineData("R-API-03", true)]
    [InlineData("R-O2C-04", true)]
    [InlineData("R-MD-06", true)]
    [InlineData("D-68", true)]
    [InlineData("R-O22C-01", false)]
    [InlineData("R-2OC-01", false)]
    [InlineData("R-ABCDE-01", false)]
    public void RR_08_the_design_id_pattern_takes_rule_ids_with_a_digit_in_the_area_part(string id, bool matched)
    {
        // RR-149: before, R-[A-Z]{2,4} skipped R-O2C citations, so a cited O2C rule missing from the snapshots passed (RR-08).
        Assert.Equal(matched, DesignId().Match(id) is { Success: true } match && match.Value == id);
    }

    [Fact]
    public void Every_snapshot_carries_the_revision_of_its_live_document()
    {
        string root = RepositoryRoot();
        string[] snapshots = Directory.GetFiles(Path.Combine(root, "docs", "design"), "*.md");

        // The three sources of truth and the reference-only remediation register (CLAUDE.md, Live planning documents).
        Assert.Equal(4, snapshots.Length);
        foreach (string snapshot in snapshots)
        {
            Assert.True(SnapshotHeader().IsMatch(File.ReadAllText(snapshot)), $"{Path.GetFileName(snapshot)} has no revision-stamped snapshot header.");
        }
    }

    private static IEnumerable<string> SourceFiles(string root) =>
        SourceRoots.Select(folder => Path.Combine(root, folder)).Where(Directory.Exists)
            .SelectMany(folder => Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories))
            .Where(path => SourceExtensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase))
            .Where(path => !path.Split(Path.DirectorySeparatorChar).Any(segment => segment is "bin" or "obj"));

    private static string RepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Themis.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Themis.sln not found above the test output directory.");
    }
}
