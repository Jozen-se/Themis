using Npgsql;
using Themis.Integration.Tests.Pipeline;

namespace Themis.Integration.Tests.MasterData;

/// <summary>
/// PAYMENT_TERMS.CREATE, UPDATE and the reads end to end (milestone 3 step 2, P32-2, D-86): the code is unique in the installation
/// (R-MD-05, 422 also under a race, RR-45) and fixed from creation, net days are 0 to 365, UPDATE works on the current version
/// (R-API-02), and the table refuses what the command refuses.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class PaymentTermsCommandTests : IAsyncLifetime
{
    private const string Terms = "/v1/kernel/payment-terms";

    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;

    public PaymentTermsCommandTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _db.TruncateAsync(Ct);
        _host = await PipelineTestHost.StartAsync(_db);
    }

    public async ValueTask DisposeAsync()
    {
        _host.ItemCreateSeam.AfterDuplicateCheck = null;
        await _db.TruncateAsync(CancellationToken.None);
        await _host.DisposeAsync();
    }

    private Task<CommandReply> CreateAsync(string code, string key, string name = "Terms", int netDays = 30, string basis = "DocumentDate") =>
        _host.PostAsync(Terms, new { code, name, netDays, basis }, key, cancellationToken: Ct);

    private static string[] Codes(CommandReply reply) => [.. reply.Json!["errors"]!.AsArray().Select(error => error!["code"]!.GetValue<string>())];

    [Fact]
    public async Task P32_2_D_86_R_AUD_01_CREATE_stores_the_terms_with_one_audit_event_and_one_outbox_event_without_a_company_and_the_reads_return_them()
    {
        CommandReply created = await CreateAsync("NET30", "pt-create", "  30 days net  ");
        CommandReply second = await CreateAsync("EOM365", "pt-create-2", "Month end", 365, "EndOfMonth");
        CommandReply third = await CreateAsync("CASH", "pt-create-3", "Cash", 0);

        Assert.All([created, second, third], reply => Assert.True(reply.Status == 200, reply.Body));
        Guid id = created.Json!["id"]!.GetValue<Guid>();
        Assert.Equal("\"1\"", created.ETag);
        Assert.Equal(("NET30", "30 days net", 30, "DocumentDate"), (created.Json["code"]!.GetValue<string>(), created.Json["name"]!.GetValue<string>(), created.Json["netDays"]!.GetValue<int>(), created.Json["basis"]!.GetValue<string>()));

        CommandReply byId = await _host.GetAsync($"{Terms}/{id}", cancellationToken: Ct);
        CommandReply list = await _host.GetAsync(Terms, cancellationToken: Ct);
        CommandReply missing = await _host.GetAsync($"{Terms}/{Guid.NewGuid()}", cancellationToken: Ct);

        Assert.Equal((200, created.Body), (byId.Status, byId.Body));
        Assert.Equal(["CASH", "EOM365", "NET30"], list.Json!.AsArray().Select(row => row!["code"]!.GetValue<string>()));
        Assert.Equal((404, "payment_terms_not_found"), (missing.Status, missing.Code));
        Assert.Equal("NET30|30 days net|30|DocumentDate|1", await _host.ScalarAsync(
            "SELECT concat_ws('|', changes->'code'->>'after', changes->'name'->>'after', changes->'netDays'->>'after', changes->'basis'->>'after', changes->'version'->>'after') FROM kernel.audit_event WHERE command_name = 'PAYMENT_TERMS.CREATE' AND entity_type = 'PaymentTerms' AND entity_id = @id", Ct, ("id", id)));
        Assert.Equal("PAYMENT_TERMS|NET30|true", await _host.ScalarAsync(
            "SELECT concat_ws('|', aggregate_type, payload->>'code', (company_id IS NULL)::text) FROM kernel.outbox_event WHERE event_type = 'PAYMENT_TERMS_CREATED' AND aggregate_id = @id", Ct, ("id", id)));
        Assert.Equal(3L, await _host.CountAsync("kernel.outbox_event", Ct));
    }

    [Fact]
    public async Task P32_2_net_days_outside_0_to_365_a_name_over_200_characters_and_an_unknown_basis_are_400_on_CREATE_and_UPDATE()
    {
        Guid id = (await CreateAsync("NET30", "pt-shape")).Json!["id"]!.GetValue<Guid>();

        foreach (int netDays in new[] { -1, 366 })
        {
            CommandReply create = await CreateAsync("OTHER", $"pt-days-{netDays}", netDays: netDays);
            CommandReply update = await _host.PostAsync($"{Terms}/{id}/update", new { name = "N", netDays, basis = "DocumentDate" }, $"pt-days-update-{netDays}", ifMatch: "\"1\"", cancellationToken: Ct);
            Assert.All([create, update], reply => Assert.Equal((400, "net_days_out_of_range"), (reply.Status, reply.Code)));
        }

        CommandReply longName = await CreateAsync("OTHER", "pt-long", new string('N', 201));
        CommandReply longUpdate = await _host.PostAsync($"{Terms}/{id}/update", new { name = new string('N', 201), netDays = 1, basis = "DocumentDate" }, "pt-long-update", ifMatch: "\"1\"", cancellationToken: Ct);
        CommandReply basis = await CreateAsync("OTHER", "pt-basis", basis: "InvoiceDate");

        Assert.All([longName, longUpdate], reply => Assert.Equal((400, "name_too_long"), (reply.Status, reply.Code)));
        Assert.Equal(400, basis.Status);
        Assert.Equal(1L, await _host.CountAsync("kernel.payment_terms", Ct));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT version FROM kernel.payment_terms", Ct));
    }

    [Fact]
    public async Task R_MD_05_RR_45_P32_2_a_duplicate_code_is_422_and_so_is_the_loser_of_two_creates_racing_past_the_check()
    {
        Assert.Equal(200, (await CreateAsync("DUP", "pt-dup-1")).Status);
        CommandReply duplicate = await CreateAsync("DUP", "pt-dup-2");
        Assert.Equal((422, "R-MD-05", "payment_terms_duplicate"), (duplicate.Status, duplicate.RuleId, duplicate.Code));

        TaskCompletionSource paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int holds = 0;
        _host.ItemCreateSeam.AfterDuplicateCheck = async (value, cancellationToken) =>
        {
            if (value.Value == "RACE" && Interlocked.Exchange(ref holds, 1) == 0)
            {
                paused.TrySetResult();
                await release.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
            }
        };

        Task<CommandReply> loser = CreateAsync("RACE", "pt-race-loser", "Loser");
        await paused.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        CommandReply winner = await CreateAsync("RACE", "pt-race-winner", "Winner");
        release.SetResult();
        CommandReply lost = await loser;

        Assert.True(winner.Status == 200, winner.Body);
        Assert.Equal((422, "R-MD-05", "payment_terms_duplicate"), (lost.Status, lost.RuleId, lost.Code));
        Assert.Contains(_host.Logs.Lines, line => line.Message.Contains("ak_payment_terms_code", StringComparison.Ordinal) && line.Message.Contains("23505", StringComparison.Ordinal));
        Assert.Equal("Winner", await _host.ScalarAsync("SELECT string_agg(name, ',') FROM kernel.payment_terms WHERE code = 'RACE'", Ct));
    }

    [Fact]
    public async Task P32_2_R_API_02_R_AUD_01_UPDATE_changes_name_days_and_basis_on_the_current_version_and_refuses_a_code()
    {
        Guid id = (await CreateAsync("NET30", "pt-update-create", "Before")).Json!["id"]!.GetValue<Guid>();
        string path = $"{Terms}/{id}/update";
        object change = new { name = "After", netDays = 45, basis = "EndOfMonth" };

        CommandReply withCode = await _host.PostAsync(path, new { name = "After", netDays = 45, basis = "EndOfMonth", code = "NET30" }, "pt-update-code", ifMatch: "\"1\"", cancellationToken: Ct);
        CommandReply noVersion = await _host.PostAsync(path, change, "pt-update-none", cancellationToken: Ct);
        CommandReply changed = await _host.PostAsync(path, change, "pt-update", ifMatch: "\"1\"", cancellationToken: Ct);
        CommandReply stale = await _host.PostAsync(path, change, "pt-update-stale", ifMatch: "\"1\"", cancellationToken: Ct);
        CommandReply unknown = await _host.PostAsync($"{Terms}/{Guid.NewGuid()}/update", change, "pt-update-unknown", ifMatch: "\"1\"", cancellationToken: Ct);

        Assert.Equal(400, withCode.Status);
        Assert.Equal(["payment_terms_code_fixed"], Codes(withCode));
        Assert.Equal(428, noVersion.Status);
        Assert.True(changed.Status == 200, changed.Body);
        Assert.Equal("\"2\"", changed.ETag);
        Assert.Equal((412, "version_stale"), (stale.Status, stale.Code));
        Assert.Equal((404, "payment_terms_not_found"), (unknown.Status, unknown.Code));
        Assert.Equal("NET30|After|45|EndOfMonth|2", await _host.ScalarAsync("SELECT concat_ws('|', code, name, net_days, basis, version) FROM kernel.payment_terms", Ct));
        Assert.Equal("""{"name": {"after": "After", "before": "Before"}, "basis": {"after": "EndOfMonth", "before": "DocumentDate"}, "netDays": {"after": "45", "before": "30"}, "version": {"after": "2", "before": "1"}}""",
            await _host.ScalarAsync("SELECT changes::text FROM kernel.audit_event WHERE command_name = 'PAYMENT_TERMS.UPDATE'", Ct));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE event_type = 'PAYMENT_TERMS_UPDATED' AND company_id IS NULL", Ct));
    }

    [Fact]
    public async Task R_SEC_01_P32_7_a_user_without_the_permissions_is_refused_and_nothing_is_stored()
    {
        CommandReply create = await _host.PostAsync(Terms, new { code = "NO", name = "No", netDays = 1, basis = "DocumentDate" }, "pt-denied", subject: TestUsers.ClerkSubject, cancellationToken: Ct);
        CommandReply read = await _host.GetAsync(Terms, subject: TestUsers.ClerkSubject, cancellationToken: Ct);

        Assert.All([create, read], reply => Assert.Equal((403, "R-SEC-01"), (reply.Status, reply.RuleId)));
        Assert.Equal(0L, await _host.CountAsync("kernel.payment_terms", Ct));
    }

    [Theory]
    [InlineData("net_days = 366", "ck_payment_terms_net_days")]
    [InlineData("net_days = -1", "ck_payment_terms_net_days")]
    [InlineData("basis = 'InvoiceDate'", "ck_payment_terms_basis")]
    public async Task P32_6_the_table_refuses_net_days_and_a_basis_outside_their_values(string change, string constraint)
    {
        await CreateAsync("NET30", "pt-table");

        PostgresException error = await Assert.ThrowsAsync<PostgresException>(() => _db.ExecuteAsMigratorAsync($"UPDATE kernel.payment_terms SET {change}", Ct));

        Assert.Equal(("23514", constraint), (error.SqlState, error.ConstraintName));
    }
}
