using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Themis.Architecture.Tests;

/// <summary>
/// Repository-level fixes of the code review of 2026-10-18 that live outside the compiled code: the zero-test guard in
/// the workflows (RR-41) and its category map (RR-84), the category every test class needs to run on CI (D-59), the run path in the compose comment (RR-49) and the GitHub
/// Actions pinned by commit (RR-50).
/// </summary>
[Trait("Category", "Architecture")]
public sealed partial class RepositoryHygieneTests
{
    [GeneratedRegex(@"--results-directory ""?(TestResults/[A-Za-z-]+)/\$project""?")]
    private static partial Regex ResultsDirectory();

    [GeneratedRegex(@"--results-directory")]
    private static partial Regex AnyResultsDirectory();

    [GeneratedRegex(@"require-tests\.sh (\w+) (\S+)")]
    private static partial Regex GuardStep();

    [GeneratedRegex(@"^\s+(\w+)\) echo ""([^""]+)"" ;;\s*$", RegexOptions.Multiline)]
    private static partial Regex MapLine();

    [GeneratedRegex(@"Trait\(""Category"", ""(\w+)""\)")]
    private static partial Regex CategoryTrait();

    [GeneratedRegex(@"--filter-trait ""Category=(\w+)""")]
    private static partial Regex SelectedCategory();

    /// <summary>An attribute that makes a method a test, anywhere in an attribute list: a name that ends in Fact or Theory, qualified or not.</summary>
    [GeneratedRegex(@"(?<=[\[,.:]\s*)\w*(?:Fact|Theory)(?:Attribute)?(?=\s*[\](,])")]
    private static partial Regex TestAttribute();

    /// <summary>A type declaration, nested ones too, with the attribute lists before it.</summary>
    [GeneratedRegex(@"(?<attributes>(?:\[(?:[^\[\]]|(?<open>\[)|(?<-open>\]))*(?(open)(?!))\]\s*)*)(?:\b(?:public|internal|private|protected|file|sealed|abstract|static|partial|unsafe|new|readonly|ref)\s+)*\b(?:class|struct|interface|record(?:\s+(?:class|struct))?)\s+(?!where\b)(?<name>\w+)")]
    private static partial Regex TypeDeclaration();

    [GeneratedRegex(@"^[ \t]*\#[ \t]*if\b", RegexOptions.Multiline)]
    private static partial Regex ConditionalCompilation();

    [GeneratedRegex(@"""tests\\(?:[^""\\]+\\)*([^""\\]+\.Tests)\.csproj""")]
    private static partial Regex SolutionTestProject();

    [GeneratedRegex(@"^\s*uses:\s*(\S+)@([0-9a-f]+)\s*#\s*v\d+\.\d+\.\d+\s*$", RegexOptions.Multiline)]
    private static partial Regex PinnedAction();

    [GeneratedRegex(@"^\s*uses:", RegexOptions.Multiline)]
    private static partial Regex AnyAction();

    [GeneratedRegex(@"dotnet run --project ([^\s`]+)")]
    private static partial Regex RunProject();

    [Fact]
    public void RR_41_RR_84_every_test_step_of_a_workflow_writes_per_project_results_that_the_zero_test_guard_checks_for_its_category()
    {
        string root = RepositoryRoot();
        Assert.True(File.Exists(Path.Combine(root, ".github", "scripts", "require-tests.sh")), "The zero-test guard script is missing.");
        int steps = 0;
        foreach (string workflow in Directory.GetFiles(Path.Combine(root, ".github", "workflows"), "*.yml"))
        {
            string text = File.ReadAllText(workflow);
            Dictionary<string, string> guarded = GuardStep().Matches(text).ToDictionary(match => match.Groups[2].Value, match => match.Groups[1].Value, StringComparer.Ordinal);
            MatchCollection results = ResultsDirectory().Matches(text);
            // Every --results-directory is a per-project one: TestResults/<category>/$project (RR-84).
            Assert.Equal(AnyResultsDirectory().Count(text), results.Count);
            foreach (Match result in results)
            {
                steps++;
                string directory = result.Groups[1].Value;
                Assert.True(guarded.TryGetValue(directory, out string? category), $"{Path.GetFileName(workflow)} writes test results under {directory} without a require-tests.sh step on that root (RR-41).");
                Assert.Contains($"require-tests.sh --projects {category})", text, StringComparison.Ordinal);
                Assert.Contains($"--filter-trait \"Category={category}\"", text, StringComparison.Ordinal);
            }
        }

        Assert.True(steps >= 5, $"Only {steps} test steps found in the workflows; the scan looks broken.");
    }

    [Fact]
    public void RR_84_every_test_project_of_the_solution_and_every_category_in_use_is_in_the_guard_map()
    {
        string root = RepositoryRoot();
        Dictionary<string, string[]> map = GuardMap(root);
        Assert.Equal(["Architecture", "Integration", "Invariant", "Replay", "Unit"], map.Keys.Order(StringComparer.Ordinal));

        string[] projects = [.. SolutionTestProject().Matches(File.ReadAllText(Path.Combine(root, "Themis.sln"))).Select(match => match.Groups[1].Value).Order(StringComparer.Ordinal)];
        Assert.Equal(["Themis.Architecture.Tests", "Themis.Integration.Tests", "Themis.Invariants.Tests", "Themis.Kernel.Tests"], projects);

        List<string> missing = [];
        foreach (string project in projects)
        {
            string[] categories = [.. Directory.EnumerateFiles(Path.Combine(root, "tests", project), "*.cs", SearchOption.AllDirectories)
                .Where(path => !path.Split(Path.DirectorySeparatorChar).Any(segment => segment is "bin" or "obj"))
                .SelectMany(path => CategoryTrait().Matches(File.ReadAllText(path)).Select(match => match.Groups[1].Value))
                .Distinct(StringComparer.Ordinal)];
            if (categories.Length == 0)
            {
                missing.Add($"{project} uses no Category value");
            }

            foreach (string category in categories)
            {
                if (!map.TryGetValue(category, out string[]? mapped) || !mapped.Contains(project, StringComparer.Ordinal))
                {
                    missing.Add($"{category} in {project}");
                }
            }
        }

        Assert.True(missing.Count == 0, $"Pairs that would run nowhere; add them to the map of require-tests.sh (RR-84): {string.Join(", ", missing)}");
    }

    [Fact]
    public void D_59_RR_84_every_test_class_carries_a_category_that_ci_yml_selects_in_its_project()
    {
        // CI selects tests by category, so a class without one is left out of every run and nothing else reports it. The categories are read
        // from ci.yml itself, not from a list here: a category that ci.yml stops selecting fails this test too. The nightly long run does
        // not count, because it does not run on a pull request. Not seen: a test project outside tests/, and a step of ci.yml that a condition switches off.
        string root = RepositoryRoot();
        string[] selected = SelectedCategories(File.ReadAllText(Path.Combine(root, ".github", "workflows", "ci.yml")));
        Dictionary<string, string[]> map = GuardMap(root);

        List<string> problems = [];
        foreach (string path in Directory.EnumerateFiles(Path.Combine(root, "tests"), "*.csproj", SearchOption.AllDirectories))
        {
            string project = Path.GetFileNameWithoutExtension(path);
            string[] run = [.. selected.Where(category => map.TryGetValue(category, out string[]? projects) && projects.Contains(project, StringComparer.Ordinal))];
            string folder = Path.GetDirectoryName(path)!;
            TestClass[] classes = [.. Directory.EnumerateFiles(folder, "*.cs", SearchOption.AllDirectories)
                .Where(file => !Path.GetRelativePath(folder, file).Split(Path.DirectorySeparatorChar).Any(segment => segment is "bin" or "obj"))
                .SelectMany(file => TestClasses(File.ReadAllText(file)).Select(type => type with { Name = $"{type.Name} ({Path.GetFileName(file)})" }))];
            Assert.True(classes.Length > 0 || !project.EndsWith(".Tests", StringComparison.Ordinal), $"No test class found in {project}; the scan reads nothing (RR-84).");
            problems.AddRange(NotRun(classes, run).Select(name => $"{project}: {name}"));
        }

        Assert.True(problems.Count == 0, $"Test classes that no job of ci.yml runs; give each [Trait(\"Category\", ...)] with a category that ci.yml selects for its project (D-59, RR-84): {string.Join(", ", problems)}");
    }

    [Theory]
    [InlineData("public sealed class A\n{\n    [Fact]\n    public void X() { }\n}\n", "A")]
    [InlineData("[Trait(\"Category\", \"Slow\")]\npublic sealed class A\n{\n    [Fact]\n    public void X() { }\n}\n", "A")]
    [InlineData("// [Trait(\"Category\", \"Unit\")]\npublic sealed class A\n{\n    [Theory]\n    public void X() { }\n}\n", "A")]
    [InlineData("public sealed class A\n{\n    [Fact]\n    [Trait(\"Category\", \"Unit\")]\n    public void X() { }\n}\n", "A")]
    [InlineData("public sealed class A\n{\n    [KeycloakFact]\n    public void X() { }\n}\n", "A")]
    [InlineData("[Trait(\"Category\", \"Unit\")]\npublic sealed class A\n{\n    [Fact]\n    public void X() { }\n}\n\npublic sealed class B\n{\n    [Fact]\n    public void Y() { }\n}\n", "B")]
    [InlineData("[Trait(\"Category\", \"Unit\")]\npublic sealed class A\n{\n    public sealed class Nested\n    {\n        [Fact]\n        public void X() { }\n    }\n}\n", "Nested")]
    [InlineData("[Trait(\"Category\", \"Unit\")]\n[Collection(\"c\")]\npublic sealed partial class A\n{\n    private sealed class Helper\n    {\n    }\n\n    [Fact]\n    public void X() { }\n}\n", "")]
    [InlineData("internal sealed class Helper\n{\n    // [Fact]\n    public void X() { }\n}\n", "")]
    [InlineData("[Trait(\"Category\", \"Unit\")]\npublic sealed class A\n{\n}\n\npublic sealed class B\n{\n    [Xunit.Fact]\n    public void X() { }\n}\n", "B")]
    [InlineData("[Trait(\"Category\", \"Unit\")]\npublic sealed class A\n{\n}\n\npublic sealed class B\n{\n    [method: Fact]\n    public void X() { }\n}\n", "B")]
    [InlineData("[Trait(\"Category\", \"Unit\")]\npublic sealed class A\n{\n}\n\npublic sealed class B\n{\n    [FactAttribute]\n    public void X() { }\n}\n", "B")]
    [InlineData("[Trait(\"Category\", \"Unit\")]\npublic sealed class A\n{\n}\n\npublic sealed class B\n{\n    [InlineData(typeof(List<int>)), Theory]\n    public void X() { }\n}\n", "B")]
    [InlineData("[Trait(\"Category\", \"Unit\")]\npublic sealed class A\n{\n}\n\npublic sealed class B { [Fact] public void X() { } }\n", "B")]
    [InlineData("[Trait(\"Category\", \"Unit\")]\npublic sealed class A\n{\n}\n\npublic sealed record B(int Value)\n{\n    [Fact]\n    public void X() { }\n}\n", "B")]
    [InlineData("public sealed class B\n{\n    private const string Text = \"\"\"\n[Trait(\"Category\", \"Unit\")]\npublic sealed class A\n{\n\"\"\";\n\n    [Fact]\n    public void X() { }\n}\n", "B")]
    [InlineData("[Trait(\"Note\", \"\"\"Trait(\"Category\", \"Unit\")\"\"\")]\npublic sealed class B\n{\n    [Fact]\n    public void X() { }\n}\n", "B")]
    [InlineData("[Trait(\"Category\", \"Unit\")]\npublic sealed class A\n{\n#if !DEBUG\n    [Fact]\n    public void X() { }\n#endif\n}\n", "a file with #if, which this check cannot judge")]
    [InlineData("[Trait(\"Category\", \"Unit\")]\n[Collection(nameof(A)), Trait(\"Note\", \"]{\")]\npublic sealed class A(int value) : Base<int[]>\n{\n    [Theory, InlineData(new[] { 1 })]\n    public void X() { }\n}\n", "")]
    public void D_59_RR_84_the_category_check_names_a_planted_class_without_a_selected_category_and_no_other(string source, string expected) =>
        Assert.Equal(expected, string.Join(", ", NotRun(TestClasses(source), ["Unit"])));

    [Fact]
    public void D_59_RR_84_the_category_check_reads_a_category_only_from_a_line_that_starts_dotnet_test_with_that_filter_alone()
    {
        const string workflow = "        run: |\n          dotnet test --filter-trait \"Category=Unit\" || status=1\n          # dotnet test --filter-trait \"Category=Replay\"\n          echo dotnet test --filter-trait \"Category=Replay\"\n          dotnet test --filter-trait \"Category=Replay\" --filter-not-class \"*A\"\n";

        Assert.Equal(["Unit"], SelectedCategories(workflow));
        Assert.Equal(["A"], NotRun(TestClasses("[Trait(\"Category\", \"Replay\")]\npublic sealed class A\n{\n    [Fact]\n    public void X() { }\n}\n"), SelectedCategories(workflow)));
    }

    [Fact]
    public void RR_84_the_guard_fails_a_pair_that_executed_no_test_and_passes_when_every_pair_did()
    {
        string root = RepositoryRoot();
        string results = Path.Combine(Path.GetTempPath(), "themis-guard-" + Guid.NewGuid().ToString("N"));
        try
        {
            WriteTrx(Path.Combine(results, "Themis.Integration.Tests"), executed: 3);
            WriteTrx(Path.Combine(results, "Themis.Invariants.Tests"), executed: 0);
            Assert.Equal(1, RunGuard(root, "Invariant", results));

            WriteTrx(Path.Combine(results, "Themis.Invariants.Tests"), executed: 2);
            Assert.Equal(0, RunGuard(root, "Invariant", results));

            Directory.Delete(Path.Combine(results, "Themis.Invariants.Tests"), recursive: true);
            Assert.Equal(1, RunGuard(root, "Invariant", results));
            Assert.Equal(1, RunGuard(root, "NoSuchCategory", results));
        }
        finally
        {
            if (Directory.Exists(results))
            {
                Directory.Delete(results, recursive: true);
            }
        }
    }

    /// <summary>The categories a workflow selects: from lines that start with dotnet test and hold one filter option, because a second one can leave a class out.</summary>
    private static string[] SelectedCategories(string workflow) =>
        [.. workflow.Split('\n').Where(line => line.TrimStart().StartsWith("dotnet test ", StringComparison.Ordinal) && line.Split("--filter").Length == 2)
            .SelectMany(line => SelectedCategory().Matches(line)).Select(match => match.Groups[1].Value).Distinct(StringComparer.Ordinal)];

    /// <summary>
    /// The types of a C# source that hold a test, each with the categories of its own attributes. A test belongs to the innermost type whose
    /// braces hold it; the text of strings and comments counts for nothing. A file with #if is reported as it stands, because its tests depend
    /// on the build. Not seen: a test attribute whose name does not end in Fact or Theory (or FactAttribute, TheoryAttribute), an alias included.
    /// </summary>
    private static TestClass[] TestClasses(string text)
    {
        if (ConditionalCompilation().IsMatch(text))
        {
            return [new TestClass("a file with #if, which this check cannot judge", [])];
        }

        string source = AcceptanceMap.ActiveSource(text);
        string code = AcceptanceMap.WithoutLiterals(source);
        (Match Type, int End)[] types = [.. TypeDeclaration().Matches(code).Select(type => (type, BodyEnd(code, type.Index + type.Length)))];
        return [.. TestAttribute().Matches(code)
            .Select(test => types.LastOrDefault(type => type.Type.Index < test.Index && test.Index < type.End).Type
                ?? throw new InvalidOperationException($"No type found around the test attribute at character {test.Index} of: {source[..Math.Min(200, source.Length)]}"))
            .DistinctBy(type => type.Index)
            .Select(type => new TestClass(type.Groups["name"].Value, Categories(source, code, type.Groups["attributes"])))];
    }

    /// <summary>Where the braces that open after a type's name close; the start itself for a type without a body.</summary>
    private static int BodyEnd(string code, int start)
    {
        int depth = 0;
        for (int i = start; i < code.Length; i++)
        {
            depth += code[i] switch { '{' => 1, '}' => -1, _ => 0 };
            if (depth == 0 && (code[i] is '}' or ';'))
            {
                return code[i] == '}' ? i : start;
            }
        }

        return code.Length;
    }

    /// <summary>The Category values of an attribute block; one that stands inside a string is not in the code without literals.</summary>
    private static string[] Categories(string source, string code, Group attributes) =>
        [.. CategoryTrait().Matches(source[attributes.Index..(attributes.Index + attributes.Length)])
            .Where(trait => string.CompareOrdinal(code, attributes.Index + trait.Index, "Trait(", 0, 6) == 0).Select(trait => trait.Groups[1].Value)];

    /// <summary>The names of the classes that carry none of the categories.</summary>
    private static IEnumerable<string> NotRun(IEnumerable<TestClass> classes, string[] categories) =>
        classes.Where(type => !type.Categories.Intersect(categories, StringComparer.Ordinal).Any()).Select(type => type.Name);

    private sealed record TestClass(string Name, string[] Categories);

    /// <summary>The category map of require-tests.sh: each "Category) echo "projects" ;;" line.</summary>
    private static Dictionary<string, string[]> GuardMap(string root) =>
        MapLine().Matches(File.ReadAllText(Path.Combine(root, ".github", "scripts", "require-tests.sh")))
            .ToDictionary(match => match.Groups[1].Value, match => match.Groups[2].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);

    private static void WriteTrx(string directory, int executed)
    {
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "results.trx"), $"<TestRun><ResultSummary><Counters total=\"{executed}\" executed=\"{executed}\" passed=\"{executed}\" /></ResultSummary></TestRun>");
    }

    private static int RunGuard(string root, string category, string results)
    {
        ProcessStartInfo start = new("bash") { RedirectStandardOutput = true, RedirectStandardError = true, WorkingDirectory = root };
        start.ArgumentList.Add(Path.Combine(root, ".github", "scripts", "require-tests.sh"));
        start.ArgumentList.Add(category);
        start.ArgumentList.Add(results);
        using Process process = Process.Start(start)!;
        process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode;
    }

    [Fact]
    public void RR_49_every_run_path_in_the_compose_file_names_a_project_that_exists()
    {
        string root = RepositoryRoot();
        MatchCollection runs = RunProject().Matches(File.ReadAllText(Path.Combine(root, "compose.yaml")));
        Assert.NotEmpty(runs);
        foreach (Match run in runs)
        {
            string project = Path.Combine(root, run.Groups[1].Value.Replace('/', Path.DirectorySeparatorChar));
            Assert.True(Directory.Exists(project) && Directory.GetFiles(project, "*.csproj").Length == 1, $"compose.yaml names {run.Groups[1].Value}, which holds no project (RR-49).");
        }
    }

    [Fact]
    public void RR_50_every_GitHub_Action_is_pinned_by_a_full_commit_SHA_with_its_version_in_a_comment()
    {
        string root = RepositoryRoot();
        foreach (string workflow in Directory.GetFiles(Path.Combine(root, ".github", "workflows"), "*.yml"))
        {
            string text = File.ReadAllText(workflow);
            int uses = AnyAction().Count(text);
            MatchCollection pinned = PinnedAction().Matches(text);
            Assert.True(uses > 0 && uses == pinned.Count, $"{Path.GetFileName(workflow)} has {uses} uses: lines and {pinned.Count} pinned by a commit SHA with a version comment (RR-50).");
            foreach (Match pin in pinned)
            {
                Assert.True(pin.Groups[2].Value.Length == 40, $"{Path.GetFileName(workflow)} pins {pin.Groups[1].Value} with a short hash (RR-50).");
            }
        }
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
