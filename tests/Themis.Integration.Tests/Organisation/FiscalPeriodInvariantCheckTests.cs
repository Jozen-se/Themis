using Microsoft.Extensions.DependencyInjection;
using Themis.Integration.Tests.Invariants;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Organisation;

namespace Themis.Integration.Tests.Organisation;

/// <summary>
/// The guard of FISCAL_PERIOD.CLOSE on the latest invariant check run (milestone 2 step 14, release 14-1; R-DOC-01, D-80, P14-7), every
/// branch, and the range of its setting fiscal_period.invariant_check_max_age_hours. The runs are planted; the program that writes them
/// has its own tests, and one test here closes on what it wrote.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class FiscalPeriodInvariantCheckTests : IAsyncLifetime
{
    private const string Setting = "fiscal_period.invariant_check_max_age_hours";

    private static readonly Guid Se01 = Milestone1OrganisationFixture.CompanyId;

    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;
    private int _keys;

    public FiscalPeriodInvariantCheckTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static DateTimeOffset Now => TimeProvider.System.GetUtcNow();

    public async ValueTask InitializeAsync()
    {
        await _db.TruncateAsync(Ct);
        _host = await PipelineTestHost.StartAsync(_db);
    }

    public async ValueTask DisposeAsync()
    {
        await _db.TruncateAsync(CancellationToken.None);
        await _host.DisposeAsync();
    }

    [Fact]
    public async Task R_DOC_01_D_80_P14_7_CLOSE_is_refused_with_invariant_check_failed_on_a_finding_of_the_company_and_a_newer_clean_run_clears_it()
    {
        Guid run = await PlantAsync(Now.AddHours(-1), ("I-04", Se01), ("I-01", Se01), ("I-03", Guid.NewGuid()));
        // SOFT_CLOSE does not ask for the check.
        await SoftCloseAsync(2);

        CommandReply refused = await CloseAsync(2);

        AssertRefused(refused, "invariant_check_failed");
        Assert.Equal((run.ToString(), "I-01,I-04"), (Detail(refused, "runId"), Detail(refused, "invariants")));
        Assert.Equal(("SoftClosed", 2L), await StatusAsync(2));
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE event_type = 'FISCAL_PERIOD_CLOSED'", Ct));

        await PlantAsync(Now);
        await AssertClosedAsync(2);
    }

    [Fact]
    public async Task R_DOC_01_D_80_P14_7_CLOSE_is_refused_with_invariant_check_failed_on_a_finding_without_a_company()
    {
        await SoftCloseAsync(2);
        await PlantAsync(Now, ("I-18", null));

        CommandReply refused = await CloseAsync(2);

        AssertRefused(refused, "invariant_check_failed");
        Assert.Equal("I-18", Detail(refused, "invariants"));
    }

    [Fact]
    public async Task R_DOC_01_D_80_D_91_CLOSE_is_refused_with_invariant_check_failed_on_a_finding_of_I_20()
    {
        await SoftCloseAsync(2);
        await PlantAsync(Now, ("I-20", Se01));

        CommandReply refused = await CloseAsync(2);

        AssertRefused(refused, "invariant_check_failed");
        Assert.Equal("I-20", Detail(refused, "invariants"));
    }

    [Fact]
    public async Task R_DOC_01_D_80_P14_7_CLOSE_is_accepted_with_no_run_at_all()
    {
        await SoftCloseAsync(2);
        await AssertClosedAsync(2);
    }

    [Fact]
    public async Task R_DOC_01_D_80_P14_7_CLOSE_is_accepted_when_the_latest_run_has_findings_of_another_company_only()
    {
        await SoftCloseAsync(2);
        await PlantAsync(Now, ("I-01", Guid.NewGuid()));
        await AssertClosedAsync(2);
    }

    [Fact]
    public async Task R_DOC_01_D_80_P14_7_the_latest_run_is_the_one_that_finished_last_not_the_one_stored_last()
    {
        await SoftCloseAsync(2);
        await PlantAsync(Now, ("I-01", Se01));
        await PlantAsync(Now.AddHours(-2));
        AssertRefused(await CloseAsync(2), "invariant_check_failed");
    }

    [Fact]
    public async Task R_DOC_01_D_80_P14_7_CLOSE_is_refused_with_invariant_check_stale_on_a_run_older_than_the_setting_36_hours_by_default_and_never_at_0()
    {
        await SoftCloseAsync(2);
        Guid run = await PlantAsync(Now.AddHours(-37));

        CommandReply byDefault = await CloseAsync(2);
        AssertRefused(byDefault, "invariant_check_stale");
        Assert.Equal((run.ToString(), "36"), (Detail(byDefault, "runId"), Detail(byDefault, "maxAgeHours")));

        Assert.Equal(200, (await SetAsync("10", 0)).Status);
        Assert.Equal("10", Detail(await CloseAsync(2), "maxAgeHours"));

        // 0 switches the age rule off, not the finding rule.
        Assert.Equal(200, (await SetAsync("0", 1)).Status);
        await PlantAsync(Now.AddHours(-36), ("I-01", Se01));
        AssertRefused(await CloseAsync(2), "invariant_check_failed");
        await PlantAsync(Now.AddHours(-35));
        await _db.ExecuteAsMigratorAsync("UPDATE kernel.invariant_run SET started_at = started_at - interval '2 years', finished_at = finished_at - interval '2 years'", Ct);
        await AssertClosedAsync(2);
    }

    [Fact]
    public async Task R_DOC_01_D_80_P14_7_an_old_run_with_a_finding_gives_invariant_check_failed_only_beside_the_refusals_of_the_guards_before_it()
    {
        await SoftCloseAsync(3);
        await PlantAsync(Now.AddHours(-100), ("I-01", Se01));

        CommandReply refused = await CloseAsync(3);

        // Period 2 is still Open, so the guard on earlier periods refuses too; both are reported in one answer.
        Assert.True(refused.Status == 422, refused.Body);
        string[] codes = [.. refused.Json!["errors"]!.AsArray().Select(error => error!["code"]!.GetValue<string>())];
        Assert.Equal(2, codes.Length);
        Assert.Equal("invariant_check_failed", codes[1]);
        Assert.NotEqual("invariant_check_stale", codes[0]);
    }

    [Fact]
    public async Task R_DOC_01_D_80_P14_7_the_age_is_measured_against_the_commands_clock_exactly_at_the_limit_is_accepted_and_a_millisecond_more_refused()
    {
        DateTimeOffset now = Now;
        now = new DateTimeOffset(now.Ticks - (now.Ticks % TimeSpan.TicksPerSecond), TimeSpan.Zero);
        await using PipelineTestHost host = await PipelineTestHost.StartAsync(_db, configure: services => services.AddSingleton<TimeProvider>(new StoppedClock(now)));
        await SoftCloseAsync(2);
        await SoftCloseAsync(3);

        await PlantAsync(now.AddHours(-36).AddMilliseconds(-1));
        AssertRefused(await CloseAsync(2, host), "invariant_check_stale");
        await PlantAsync(now.AddHours(-36));
        await AssertClosedAsync(2, host);
    }

    [Fact]
    public async Task R_DOC_01_D_80_P14_7_a_setting_of_1_hour_is_a_limit_and_not_the_age_rule_switched_off()
    {
        await SoftCloseAsync(2);
        Assert.Equal(200, (await SetAsync("1", 0)).Status);
        await PlantAsync(Now.AddHours(-2));

        CommandReply refused = await CloseAsync(2);
        AssertRefused(refused, "invariant_check_stale");
        Assert.Equal("1", Detail(refused, "maxAgeHours"));

        await PlantAsync(Now);
        await AssertClosedAsync(2);
    }

    // ---- F2-5 (second retest): a run dated in the future -----------------------------------------------------------------

    [Fact]
    public async Task R_DOC_01_D_80_a_clean_run_dated_five_years_ahead_does_not_hide_a_later_run_with_a_finding()
    {
        await SoftCloseAsync(2);
        await PlantAsync(Now.AddYears(5));
        Guid run = await PlantAsync(Now, ("I-01", Se01));

        CommandReply refused = await CloseAsync(2);
        AssertRefused(refused, "invariant_check_failed");
        Assert.Equal((run.ToString(), "I-01"), (Detail(refused, "runId"), Detail(refused, "invariants")));

        // A finding in a disregarded run does not stand in the way of a clean one that counts.
        await PlantAsync(Now.AddYears(6), ("I-04", Se01));
        await PlantAsync(Now.AddSeconds(1));
        await AssertClosedAsync(2);
    }

    [Fact]
    public async Task R_DOC_01_D_80_a_run_dated_five_years_ahead_does_not_stand_in_for_one_that_is_too_old()
    {
        await SoftCloseAsync(2);
        Guid run = await PlantAsync(Now.AddHours(-37));
        await PlantAsync(Now.AddYears(5));

        CommandReply refused = await CloseAsync(2);

        AssertRefused(refused, "invariant_check_stale");
        Assert.Equal((run.ToString(), "36"), (Detail(refused, "runId"), Detail(refused, "maxAgeHours")));
    }

    [Fact]
    public async Task R_DOC_01_D_80_a_run_dated_four_minutes_ahead_counts()
    {
        await SoftCloseAsync(2);
        await PlantAsync(Now);
        Guid ahead = await PlantAsync(Now.AddMinutes(4), ("I-01", Se01));

        CommandReply refused = await CloseAsync(2);
        AssertRefused(refused, "invariant_check_failed");
        Assert.Equal(ahead.ToString(), Detail(refused, "runId"));

        await PlantAsync(Now.AddMinutes(4).AddSeconds(1));
        await AssertClosedAsync(2);
    }

    [Fact]
    public async Task R_DOC_01_D_80_with_only_runs_dated_in_the_future_CLOSE_is_refused_with_invariant_check_stale_also_with_the_setting_at_0_until_the_check_has_run_again()
    {
        await SoftCloseAsync(2);
        await PlantAsync(Now.AddYears(4));
        Guid latest = await PlantAsync(Now.AddYears(5), ("I-01", Se01));

        await AssertAllDisregardedAsync();
        Assert.Equal(200, (await SetAsync("0", 0)).Status);
        await AssertAllDisregardedAsync();

        await PlantAsync(Now);
        await AssertClosedAsync(2);

        async Task AssertAllDisregardedAsync()
        {
            CommandReply refused = await CloseAsync(2);
            AssertRefused(refused, "invariant_check_stale");
            Assert.Equal(latest.ToString(), Detail(refused, "runId"));
            Assert.Equal(["finishedAt", "runId"], refused.Json!["errors"]![0]!["details"]!.AsObject().Select(member => member.Key).Order(StringComparer.Ordinal));
            Assert.Equal(("SoftClosed", 2L), await StatusAsync(2));
        }
    }

    [Fact]
    public async Task R_DOC_01_D_80_a_run_exactly_five_minutes_ahead_of_the_commands_clock_counts_and_a_millisecond_more_does_not()
    {
        DateTimeOffset now = Now;
        now = new DateTimeOffset(now.Ticks - (now.Ticks % TimeSpan.TicksPerSecond), TimeSpan.Zero);
        await using PipelineTestHost host = await PipelineTestHost.StartAsync(_db, configure: services => services.AddSingleton<TimeProvider>(new StoppedClock(now)));
        await SoftCloseAsync(2);

        await PlantAsync(now.AddMinutes(5).AddMilliseconds(1));
        AssertRefused(await CloseAsync(2, host), "invariant_check_stale");
        await PlantAsync(now.AddMinutes(5));
        await AssertClosedAsync(2, host);
    }

    [Fact]
    public async Task D_80_RR_88_CLOSE_is_refused_on_what_the_program_found_and_accepted_once_a_later_run_finds_nothing()
    {
        await SoftCloseAsync(2);
        await InvariantCheckData.PlantGapsAsync(_db, Se01, Ct);
        Assert.Equal(Themis.InvariantCheck.Program.Findings, (await InvariantCheckData.RunAsync(_db.ConnectionStringFor("themis_invariant"), Ct)).ExitCode);
        CommandReply refused = await CloseAsync(2);
        AssertRefused(refused, "invariant_check_failed");
        Assert.Equal("I-09", Detail(refused, "invariants"));

        await _db.CleanupAsync($"UPDATE kernel.number_series SET next_number = 1 WHERE company_id = '{Se01}' AND document_type = 'JOURNAL_ENTRY'", Ct);
        // The correction alone does not clear it; the next run does.
        AssertRefused(await CloseAsync(2), "invariant_check_failed");
        Assert.Equal(Themis.InvariantCheck.Program.Clean, (await InvariantCheckData.RunAsync(_db.ConnectionStringFor("themis_invariant"), Ct)).ExitCode);
        await AssertClosedAsync(2);
    }

    [Fact]
    public async Task R_SET_01_D_80_P14_7_the_setting_takes_0_and_8760_hours_and_refuses_minus_1_and_8761_and_a_company_level()
    {
        Assert.Equal(200, (await SetAsync("0", 0)).Status);
        Assert.Equal(200, (await SetAsync("8760", 1)).Status);
        foreach (string outside in new[] { "-1", "8761", "1.5" })
        {
            CommandReply refused = await SetAsync(outside, 2);
            Assert.True(refused.Status == 400, refused.Body);
            Assert.Equal("setting_value_invalid", refused.Code);
        }

        CommandReply company = await _host.PostAsync("/v1/kernel/settings/set", new { key = Setting, level = "Company", companyId = Se01, value = "24" }, NextKey(), ifMatch: "\"0\"", cancellationToken: Ct);
        Assert.Equal("setting_level_not_allowed", company.Code);
        Assert.Equal("8760", await _host.ScalarAsync($"SELECT value FROM kernel.setting_value WHERE definition_key = '{Setting}' ORDER BY version DESC LIMIT 1", Ct));
    }

    // ---- helpers ------------------------------------------------------------------------------------------------------

    /// <summary>A clock that stands still at one instant.</summary>
    private sealed class StoppedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private string NextKey() => $"invariant-close-{++_keys}";

    private Task<Guid> PlantAsync(DateTimeOffset finishedAt, params (string, Guid?)[] findings) => InvariantRunData.PlantAsync(_db, finishedAt, Ct, findings);

    private static string Route(int period, string verb) => $"/v1/kernel/fiscal-periods/{Milestone1OrganisationFixture.PeriodId(period)}/{verb}";

    private async Task SoftCloseAsync(int period)
    {
        CommandReply reply = await _host.PostAsync(Route(period, "soft-close"), null, NextKey(), ifMatch: "\"1\"", cancellationToken: Ct);
        Assert.True(reply.Status == 200, reply.Body);
    }

    private Task<CommandReply> CloseAsync(int period, PipelineTestHost? host = null) => (host ?? _host).PostAsync(Route(period, "close"), null, NextKey(), ifMatch: "\"2\"", cancellationToken: Ct);

    private async Task AssertClosedAsync(int period, PipelineTestHost? host = null)
    {
        CommandReply reply = await CloseAsync(period, host);
        Assert.True(reply.Status == 200, reply.Body);
        Assert.Equal(("Closed", 3L), await StatusAsync(period));
    }

    private static void AssertRefused(CommandReply reply, string code)
    {
        Assert.True(reply.Status == 422, reply.Body);
        Assert.Equal(("R-DOC-01", code), (reply.RuleId, reply.Code));
        Assert.Single(reply.Json!["errors"]!.AsArray());
    }

    private static string Detail(CommandReply reply, string name) => reply.Json!["errors"]![0]!["details"]![name]!.GetValue<string>();

    private Task<CommandReply> SetAsync(string value, int version) =>
        _host.PostAsync("/v1/kernel/settings/set", new { key = Setting, level = "Installation", value }, NextKey(), ifMatch: $"\"{version}\"", cancellationToken: Ct);

    private async Task<(string, long)> StatusAsync(int period) =>
        ((string)(await _host.ScalarAsync($"SELECT status FROM kernel.fiscal_period WHERE id = '{Milestone1OrganisationFixture.PeriodId(period)}'", Ct))!,
            (long)(await _host.ScalarAsync($"SELECT version FROM kernel.fiscal_period WHERE id = '{Milestone1OrganisationFixture.PeriodId(period)}'", Ct))!);
}
