using System.Text.RegularExpressions;

namespace Themis.Architecture.Tests;

/// <summary>
/// The merge controls of D-59 (merge controls task, release A) as the workflows state them: the self-tests of the review
/// verdict and the state of main (MC-1, MC-2) hold no write permission, the two workflows that set them run main's copy only, and the replay of known failures and the larger random run
/// (MC-3) are wired into ci.yml. The scripts' own behaviour is proved by .github/scripts/test_merge_controls.py.
/// </summary>
[Trait("Category", "Architecture")]
public sealed class MergeControlsHygieneTests
{
    [Fact]
    public void MC_1_MC_2_the_self_tests_run_on_pull_requests_with_a_read_only_token()
    {
        string text = Workflow("merge-controls-selftest.yml");
        Assert.Contains("\non:\n  pull_request:\n\npermissions:\n  contents: read\n\n", text, StringComparison.Ordinal);
        Assert.Contains("\n        run: python3 -m unittest discover --start-directory .github/scripts --pattern 'test_*.py' --verbose\n", text, StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(RepositoryRoot(), ".github", "scripts", "test_merge_controls.py")), "test_merge_controls.py is missing (MC-1).");
        foreach (string forbidden in new[] { ": write", "secrets.", "github.token", "continue-on-error", "\n    if:", "\n        if:" })
        {
            Assert.DoesNotContain(forbidden, text, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("review-verdict.yml", "\non:\n  workflow_run:\n    workflows: [OpenAPI]\n    types: [requested]\n  issue_comment:\n    types: [created]\n  workflow_dispatch:\n\npermissions:\n")]
    [InlineData("main-is-green.yml", "\non:\n  workflow_run:\n    workflows: [OpenAPI, CI, Invariants long run]\n    types: [requested, completed]\n  workflow_dispatch:\n\npermissions:\n")]
    public void D_59_a_merge_control_runs_from_main_and_never_checks_out_a_pull_request(string file, string events)
    {
        string text = Workflow(file);
        Assert.Contains(events, text, StringComparison.Ordinal);
        int jobs = Count(text, "\n    runs-on: ");
        Assert.Equal(jobs, Count(text, "\n    if: >-\n      github.ref == 'refs/heads/main' &&\n"));
        // Each job checks out main by its full ref, once, and nothing else; the token stays out of the checkout.
        Assert.Equal(jobs, Count(text, "\n        uses: "));
        Assert.Equal(jobs, Count(text, "\n        uses: actions/checkout@"));
        Assert.Equal(jobs, Count(text, "\n        with:\n          ref: refs/heads/main\n          persist-credentials: false\n"));
        Assert.Equal(jobs, Count(text, "ref: refs/heads/main\n"));
        foreach (string forbidden in new[] { "secrets.", "head_sha", "head.sha", "head.ref", "git fetch", "gh pr checkout", "continue-on-error" })
        {
            Assert.DoesNotContain(forbidden, text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void D_59_the_merge_controls_hold_only_the_permissions_the_brief_names()
    {
        Assert.Equal(["contents: read", "pull-requests: read", "statuses: write"], Permissions("review-verdict.yml"));
        // Every permissions key opens a block, so an inline form (write-all) cannot escape the two lists.
        foreach (string file in new[] { "review-verdict.yml", "main-is-green.yml" })
        {
            string[] keys = [.. Workflow(file).Split('\n').Where(line => line.TrimStart().StartsWith("permissions", StringComparison.Ordinal))];
            Assert.All(keys, key => Assert.Equal("permissions:", key.Trim()));
        }

        // contents: read to check out main's script (planner, 2026-12-23); each job holds only its own part.
        Assert.Equal(["actions: read", "contents: read", "issues: write", "pull-requests: read", "statuses: write"], Permissions("main-is-green.yml"));
    }

    [Fact]
    public void D_59_only_the_reviewers_account_and_runs_of_main_pass_the_conditions_of_the_merge_controls()
    {
        Assert.Contains("(github.event_name != 'issue_comment' ||\n      (github.event.issue.pull_request && github.event.comment.user.login == 'SebastianHanssonPriv'))\n", Workflow("review-verdict.yml"), StringComparison.Ordinal);
        string green = Workflow("main-is-green.yml");
        Assert.Contains("(github.event.workflow_run.name == 'CI' && github.event.workflow_run.head_branch == 'main' && github.event.workflow_run.event != 'pull_request'))\n", green, StringComparison.Ordinal);
        // The alert: a completed run on main only, or a failing pull request run would report main as failing.
        Assert.Contains("github.event_name == 'workflow_run' && github.event.action == 'completed' && github.event.workflow_run.name != 'OpenAPI' &&\n      github.event.workflow_run.head_branch == 'main' && github.event.workflow_run.event != 'pull_request'\n", green, StringComparison.Ordinal);
    }

    [Fact]
    public void D_59_the_workflows_that_start_the_merge_controls_keep_their_names_and_events()
    {
        // A renamed workflow would no longer start the controls, and a required status that nobody sets blocks every merge.
        string openApi = Workflow("openapi.yml");
        Assert.Contains("\nname: OpenAPI\n", openApi, StringComparison.Ordinal);
        Assert.Contains("\non:\n  pull_request:\n    types: [opened, synchronize, reopened, labeled, unlabeled]\n\n", openApi, StringComparison.Ordinal);
        Assert.Contains("\nname: CI\n", Workflow("ci.yml"), StringComparison.Ordinal);
        Assert.Contains("\nname: Invariants long run\n", Workflow("invariants-long-run.yml"), StringComparison.Ordinal);
    }

    [Fact]
    public void MC_3_ci_replays_the_known_failures_in_Build_and_test_and_runs_the_random_sequences_in_a_job_of_their_own_on_every_pull_request()
    {
        const string replay = "--filter-trait \"Category=Replay\"";
        const string random = "--filter-trait \"Category=Invariant\"";
        string ci = Workflow("ci.yml");
        string build = Job(ci, "Build and test");
        string sequences = Job(ci, "Random sequences");
        Assert.Equal((1, 1), (Count(ci, replay), Count(ci, random)));
        Assert.Contains(replay, build, StringComparison.Ordinal);
        Assert.Contains(random, sequences, StringComparison.Ordinal);

        // On every pull request: no path or branch filter on the trigger, no condition on either job, none on the random run, and on the
        // replay only the one that keeps it running after another test stage failed.
        Assert.Contains("\n  pull_request:\n  workflow_dispatch:\n", ci, StringComparison.Ordinal);
        Assert.All([build, sequences], job => Assert.DoesNotContain("\n    if:", job, StringComparison.Ordinal));
        Assert.Equal(["if: ${{ !cancelled() && steps.build.outcome == 'success' }}"], Conditions(build, replay));
        Assert.Empty(Conditions(sequences, random));
        Assert.NotEmpty(Directory.GetFiles(Path.Combine(RepositoryRoot(), "tests", "Themis.Integration.Tests", "Invariants", "known-failures"), "*.json"));
    }

    [Fact]
    public void MC_3_a_pull_request_that_changes_posting_documents_or_primitives_runs_2000_random_sequences_and_so_does_one_that_changes_persistence_pipeline_or_the_invariant_queries_and_their_runner_RT_21()
    {
        string root = RepositoryRoot();
        string ci = Workflow("ci.yml");
        string[] paths =
        [
            "src/Kernel/Themis.Kernel.Posting", "src/Kernel/Themis.Kernel.Documents", "src/Kernel/Themis.Kernel.Primitives",
            "src/Kernel/Themis.Kernel.Persistence", "src/Kernel/Themis.Kernel.Pipeline",
            "db/invariants", "tests/Themis.Integration.Tests/Invariants/InvariantQueries.cs",
        ];
        Assert.All(paths, path => Assert.True(Path.Exists(Path.Combine(root, path)), $"{path} does not exist; the paths of ci.yml's sequences step are out of date (MC-3)."));
        Assert.Contains($"if [ \"${{GITHUB_EVENT_NAME}}\" = \"pull_request\" ] && ! git diff --quiet HEAD^1 HEAD -- {string.Join(' ', paths)}; then\n            count=2000\n", ci, StringComparison.Ordinal);
        // The comparison needs the merge commit's parents, and the count reaches the step that runs the random sequences.
        Assert.Contains("          fetch-depth: 2\n", ci, StringComparison.Ordinal);
        int random = ci.IndexOf("- name: Invariant tests (property-based, I-xx)", StringComparison.Ordinal);
        int run = ci.IndexOf("--filter-trait \"Category=Invariant\"", StringComparison.Ordinal);
        Assert.Contains("          THEMIS_PROPERTY_SEQUENCES: ${{ steps.sequences.outputs.count }}\n", ci[random..run], StringComparison.Ordinal);
    }

    /// <summary>The distinct permissions a workflow grants, workflow and job level together.</summary>
    private static string[] Permissions(string file)
    {
        string[] lines = Workflow(file).Split('\n');
        return [.. lines.Select((line, index) => (line, index)).Where(entry => entry.line.Trim() == "permissions:")
            .SelectMany(entry => lines[(entry.index + 1)..].TakeWhile(line => Indent(line) > Indent(entry.line)))
            .Select(line => line.Trim()).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)];
    }

    /// <summary>One job of a workflow, by its name: from its key to the next job's.</summary>
    private static string Job(string workflow, string name) =>
        Assert.Single(Regex.Split(workflow[workflow.IndexOf("\njobs:\n", StringComparison.Ordinal)..], @"\n(?=  [a-z][a-z0-9-]*:\n)"), job => job.Contains($"\n    name: {name}\n", StringComparison.Ordinal));

    /// <summary>The conditions of the one step of a job that holds a text.</summary>
    private static string[] Conditions(string job, string text) =>
        [.. Assert.Single(job.Split("\n      - "), step => step.Contains(text, StringComparison.Ordinal)).Split('\n').Select(line => line.Trim()).Where(line => line.StartsWith("if:", StringComparison.Ordinal))];

    private static int Indent(string line) => line.Length - line.TrimStart().Length;

    private static int Count(string text, string part) => text.Split(part).Length - 1;

    private static string Workflow(string name) =>
        File.ReadAllText(Path.Combine(RepositoryRoot(), ".github", "workflows", name)).Replace("\r\n", "\n", StringComparison.Ordinal);

    private static string RepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Themis.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Themis.sln not found above the test assembly.");
    }
}
