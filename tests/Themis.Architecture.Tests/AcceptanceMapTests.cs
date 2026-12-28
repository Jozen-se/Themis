namespace Themis.Architecture.Tests;

/// <summary>
/// The acceptance map check (milestone 2 step 14, P14-12; D-80, RR-127): docs/acceptance-map.md equals the map rendered from the design
/// snapshots and the test sources, and every rule, invariant and built scenario has a test with its ID in the name or a reason in
/// ids-without-a-test.txt. THEMIS_ACCEPTANCE_MAP_RECORD=1 rewrites the file. A naming bar, not proof of the rule.
/// </summary>
[Trait("Category", "Architecture")]
public sealed class AcceptanceMapTests
{
    private const string RecordVariable = "THEMIS_ACCEPTANCE_MAP_RECORD";

    // Made-up IDs in two parts, so that the check on cited IDs (RR-08) does not read them.
    private const string Rule = "R-" + "ZZ-01";
    private const string OtherRule = "R-" + "ZZ-02";
    private const string Invariant = "I-" + "98";
    private const string Scenario = "SC-" + "98";
    private const string Design = $"| {Rule} | Text |\n| {Invariant} | Text | {Rule} |\n| {Scenario} | Text | Step 1 (built) | {Rule} |\n| SC-97 | Text | Phase 9 | {Rule} |\n";
    private const string Tests = "public sealed class SampleTests\n{\n    [Fact]\n    public void R_ZZ_01_I_98_x()\n    {\n    }\n\n    [Theory]\n    [InlineData(\"]\", new[] { 1 })]\n    public async Task SC_98_y(string a)\n    {\n    }\n}\n";

    private static readonly Lazy<AcceptanceMap> Committed = new(() => new AcceptanceMap(
        [.. new[] { "themis-foundation-design.md", "themis-phase-0-specification.md" }.Select(name => File.ReadAllText(Path.Combine(RepositoryRoot(), "docs", "design", name)))],
        TestFiles().Select(File.ReadAllText),
        File.ReadAllLines(Path.Combine(RepositoryRoot(), AcceptanceMap.ReasonFile)),
        File.ReadAllLines(Path.Combine(RepositoryRoot(), AcceptanceMap.NoteFile))));

    [Fact]
    public void D_80_P14_12_every_rule_invariant_and_built_scenario_has_a_test_with_its_id_in_the_name_or_a_reason_in_the_list()
    {
        IReadOnlyList<string> problems = Committed.Value.Problems;

        Assert.True(problems.Count == 0, $"The IDs of the design snapshots and the test names differ from {AcceptanceMap.ReasonFile} or {AcceptanceMap.NoteFile} (P14-12):{Environment.NewLine}{string.Join(Environment.NewLine, problems)}");
    }

    [Fact]
    public void D_80_P14_12_the_committed_docs_acceptance_map_md_equals_the_map_rendered_from_the_snapshots_and_the_tests()
    {
        string path = Path.Combine(RepositoryRoot(), "docs", "acceptance-map.md");
        string rendered = Committed.Value.Render();
        if (Environment.GetEnvironmentVariable(RecordVariable) == "1")
        {
            File.WriteAllText(path, rendered);
        }

        Assert.True(File.Exists(path), $"docs/acceptance-map.md is missing; write it with {RecordVariable}=1 (P14-12).");
        Assert.True(string.Equals(File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal), rendered, StringComparison.Ordinal),
            $"docs/acceptance-map.md is stale: regenerate it with {RecordVariable}=1 dotnet test --project tests/Themis.Architecture.Tests --filter-class Themis.Architecture.Tests.AcceptanceMapTests and commit it (P14-12).");
    }

    [Fact]
    public void D_80_P14_12_the_map_lists_each_id_with_its_tests_and_leaves_out_a_scenario_that_is_not_built()
    {
        AcceptanceMap map = new([Design], [Tests], [], []);

        Assert.Empty(map.Problems);
        string text = map.Render();
        Assert.Contains($"### {Rule}\n\n- `SampleTests.R_ZZ_01_I_98_x`\n", text, StringComparison.Ordinal);
        Assert.Contains($"### {Invariant}\n\n- `SampleTests.R_ZZ_01_I_98_x`\n", text, StringComparison.Ordinal);
        Assert.Contains($"### {Scenario}\n\n- `SampleTests.SC_98_y`\n", text, StringComparison.Ordinal);
        Assert.DoesNotContain("SC-97", text, StringComparison.Ordinal);
        Assert.Contains("| Rules | 1 | 1 | 0 |", text, StringComparison.Ordinal);
    }

    [Fact]
    public void D_80_P14_12_the_check_fails_on_an_id_without_a_test_a_listed_id_with_a_test_an_unknown_id_a_missing_reason_and_an_id_no_row_defines()
    {
        string design = $"{Design}| {OtherRule} | Text |\n";

        Assert.Equal([$"{OtherRule} has no test with its ID in the name and no reason in the list."], Problems(design));
        Assert.Empty(Problems(design, "# a comment", string.Empty, $"{OtherRule} | Phase 9"));
        Assert.Contains("No test: Phase 9", new AcceptanceMap([design], [Tests], [$"{OtherRule} | Phase 9"], []).Render(), StringComparison.Ordinal);
        Assert.Equal([$"{OtherRule} is listed without a text."], Problems(design, $"{OtherRule} |"));
        Assert.Equal([$"{OtherRule} is listed without a text."], Problems(design, OtherRule));
        Assert.Equal([$"{OtherRule} is listed twice."], Problems(design, $"{OtherRule} | Phase 9", $"{OtherRule} | Phase 8"));
        Assert.Equal([$"{Rule} has a test; remove it from the list."], Problems(Design, $"{Rule} | Phase 9"));
        Assert.Equal([$"{OtherRule} is listed, but the design snapshots define no such rule, invariant or built scenario."], Problems(Design, $"{OtherRule} | Phase 9"));
        Assert.Equal([$"{OtherRule} is mentioned in the design snapshots, but no table row defines it."], Problems($"{Design}As {OtherRule} says.\n"));
    }

    [Fact]
    public void D_80_P14_12_a_note_on_a_partly_tested_id_stands_above_its_tests_and_needs_a_test()
    {
        AcceptanceMap map = new([Design], [Tests], [], [$"{Rule} | Phase 0 part only: this."]);

        Assert.Empty(map.Problems);
        Assert.Contains($"### {Rule}\n\nPhase 0 part only: this.\n\n- `SampleTests.R_ZZ_01_I_98_x`\n", map.Render(), StringComparison.Ordinal);
        Assert.Equal([$"{OtherRule} has a note, but no test."], new AcceptanceMap([$"{Design}| {OtherRule} | Text |\n"], [Tests], [$"{OtherRule} | Phase 9"], [$"{OtherRule} | Phase 0 part only: this."]).Problems);
    }

    [Theory]
    [InlineData("R_ZZ_01", true)]
    [InlineData("A_test_of_R_ZZ_01", true)]
    [InlineData("R_ZZ_011_x", false)]
    [InlineData("RR_ZZ_01_x", false)]
    [InlineData("XR_ZZ_01_x", false)]
    [InlineData("r_zz_01_x", false)]
    public void D_80_P14_12_a_test_carries_an_id_only_as_whole_words_of_its_name(string method, bool carries)
    {
        AcceptanceMap map = new([$"| {Rule} | Text |\n"], [Tests.Replace("R_ZZ_01_I_98_x", method, StringComparison.Ordinal)], [], []);

        Assert.Equal(carries, map.Problems.Count == 0);
    }

    [Fact]
    public void D_80_P14_12_a_comment_and_a_method_that_is_no_test_do_not_count()
    {
        const string source = "public sealed class SampleTests\n{\n    // [Fact]\n    // public void R_ZZ_01_a()\n    /// <summary>R_ZZ_01</summary>\n    public void R_ZZ_01_b()\n    {\n    }\n\n    [Fact]\n    public void Another()\n    {\n    }\n}\n";

        Assert.Equal([new AcceptanceMap.TestName("SampleTests", "Another")], AcceptanceMap.TestNames(source));
        Assert.Single(new AcceptanceMap([$"| {Rule} | Text |\n"], [source], [], []).Problems);
    }

    [Theory]
    [InlineData("/*\n    [Fact]\n    public void R_ZZ_01_a()\n    {\n    }\n*/")]
    [InlineData("#if false\n    [Fact]\n    public void R_ZZ_01_a()\n    {\n    }\n#endif")]
    [InlineData("    [Fact(Skip = \"later\")]\n    public void R_ZZ_01_a()\n    {\n    }")]
    public void D_80_P14_12_a_test_that_is_commented_out_compiled_out_or_skipped_does_not_count(string inactive)
    {
        string source = $"public sealed class SampleTests\n{{\n{inactive}\n\n    [Fact]\n    public void Another()\n    {{\n    }}\n}}\n";

        Assert.Equal([new AcceptanceMap.TestName("SampleTests", "Another")], AcceptanceMap.TestNames(source));
    }

    [Theory]
    [InlineData("    [Trait(\"a\", \"b\"), Fact]\n    public void R_ZZ_01_a()")]
    [InlineData("    [Fact]\n    public static void R_ZZ_01_a()")]
    [InlineData("    [Theory]\n    [InlineData(\"/*\")]\n    [InlineData(\"//\")]\n    public void R_ZZ_01_a()")]
    public void D_80_P14_12_a_test_counts_beside_another_attribute_as_a_static_method_and_with_a_comment_sign_in_its_data(string test) =>
        Assert.Equal([new AcceptanceMap.TestName("SampleTests", "R_ZZ_01_a")], AcceptanceMap.TestNames($"public sealed class SampleTests\n{{\n{test}\n    {{\n    }}\n}}\n"));

    private static IReadOnlyList<string> Problems(string design, params string[] reasons) => new AcceptanceMap([design], [Tests], reasons, []).Problems;

    /// <summary>Every C# file under tests/ outside the build output.</summary>
    private static IEnumerable<string> TestFiles()
    {
        string root = Path.Combine(RepositoryRoot(), "tests");
        return Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Where(path => !Path.GetRelativePath(root, path).Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj"))
            .Order(StringComparer.Ordinal);
    }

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
