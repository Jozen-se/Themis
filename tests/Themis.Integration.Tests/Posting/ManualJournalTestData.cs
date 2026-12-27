using System.Globalization;
using System.Text.Json.Nodes;
using Npgsql;
using Themis.Integration.Tests.MasterData;
using Themis.Integration.Tests.Organisation;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Identity;

namespace Themis.Integration.Tests.Posting;

/// <summary>A journal line of a manual journal as stored, with the number of the document line behind it.</summary>
internal sealed record ManualJournalLedgerLine(int LineNumber, Guid Account, string? Role, Guid? Rule, decimal Amount, string Currency, decimal TxnAmount, Guid? Item, Guid? Warehouse, int DocumentLine);

/// <summary>A journal entry of a manual journal as stored.</summary>
internal sealed record ManualJournalLedgerEntry(Guid Id, string Number, string PostingDate, string DocumentDate, string Description, Guid? ReversalOf);

/// <summary>
/// What the MANUAL_JOURNAL tests share (milestone 2 step 11; D-75): accounts made by ACCOUNT.CREATE, journals created, posted and
/// reversed as a client does it, and what the general ledger holds for a document afterwards.
/// </summary>
internal sealed class ManualJournalTestData
{
    public const string Journals = "/v1/kernel/manual-journals";
    public const string NumberSeries = "/v1/kernel/number-series";
    public const string Text = "Accrued freight June";
    public const string Reason = "Booked twice";

    private readonly PostgresFixture _db;
    private readonly PipelineTestHost _host;
    private readonly CancellationToken _ct;

    public ManualJournalTestData(PostgresFixture db, PipelineTestHost host, CancellationToken cancellationToken)
    {
        _db = db;
        _host = host;
        _ct = cancellationToken;
        Adjustments = new ReversalTestData(db, host, cancellationToken);
    }

    public ReversalTestData Adjustments { get; }

    public LifecycleTestData MasterData => Adjustments.MasterData;

    public static string Read(Guid id, Guid? company = null) => $"/v1/kernel/companies/{company ?? LifecycleTestData.Se01}/manual-journals/{id}";

    public static object Line(int number, Guid? account, string? amount, string? description = null) => new { lineNumber = number, accountId = account, amount, description };

    /// <summary>A balanced pair: <paramref name="amount"/> to the first account and its opposite to the second.</summary>
    public static object[] Pair(Guid debit, Guid credit, string amount = "100") => [Line(1, debit, amount), Line(2, credit, "-" + amount)];

    /// <summary>An account of the fixture chart, or of another one, that is not a control account.</summary>
    public async Task<Guid> AccountAsync(string number, string type = "Expense", Guid? chart = null) =>
        (await AccountTestData.CreateAccountAsync(_host, number, type, chart: chart, cancellationToken: _ct)).Id;

    public async Task<(Guid Debit, Guid Credit)> AccountsAsync() => (await AccountAsync("5710"), await AccountAsync("2990", "Liability"));

    public Task<CommandReply> CreateAsync(string key, object[] lines, string? postingDate = LifecycleTestData.June, Guid? company = null, string? description = Text, string? subject = null) =>
        _host.PostAsync(Journals, new { companyId = company ?? LifecycleTestData.Se01, documentDate = "2026-06-14", description, postingDate, lines }, "mj-draft-" + key, subject: subject ?? TestUsers.ClerkSubject, cancellationToken: _ct);

    public async Task<Guid> DraftAsync(string key, params object[] lines) => Id(await CreateAsync(key, lines));

    public static Guid Id(CommandReply reply)
    {
        Assert.True(reply.Status == 200, reply.Body);
        return reply.Json!["id"]!.GetValue<Guid>();
    }

    public Task<CommandReply> UpdateAsync(Guid id, string key, object body, long version = 1, string? subject = null) =>
        _host.PostAsync($"{Journals}/{id}/update", body, "mj-update-" + key, ifMatch: IfMatch(version), subject: subject ?? TestUsers.ClerkSubject, cancellationToken: _ct);

    public Task<CommandReply> DiscardAsync(Guid id, string key, long version = 1) =>
        _host.PostAsync($"{Journals}/{id}/discard", null, "mj-discard-" + key, ifMatch: IfMatch(version), subject: TestUsers.ClerkSubject, cancellationToken: _ct);

    public Task<CommandReply> PostAsync(Guid id, string key, long version = 1, string? subject = null) =>
        _host.PostAsync($"{Journals}/{id}/post", null, "mj-post-" + key, ifMatch: IfMatch(version), subject: subject ?? TestUsers.ClerkSubject, cancellationToken: _ct);

    /// <summary>A posted manual journal, at version 2.</summary>
    public async Task<Guid> PostedAsync(string key, params object[] lines)
    {
        Guid id = await DraftAsync(key, lines);
        CommandReply reply = await PostAsync(id, key);
        Assert.True(reply.Status == 200, reply.Body);
        return id;
    }

    public Task<CommandReply> ReverseAsync(Guid id, string key, string? postingDate = ReversalTestData.July, string? reason = Reason, long version = 2, string? subject = null) =>
        _host.PostAsync($"{Journals}/{id}/reverse", new { postingDate, reason }, "mj-reverse-" + key, ifMatch: IfMatch(version), subject: subject ?? TestUsers.ClerkSubject, cancellationToken: _ct);

    /// <summary>ACCOUNT.BLOCK, UNBLOCK, DEACTIVATE or REACTIVATE as the organisation administrator.</summary>
    public Task<CommandReply> AccountCommandAsync(Guid account, string verb, long version = 1) =>
        _host.PostAsync(AccountTestData.Lifecycle(account, verb), verb == "block" ? new { reason = "Closing the account" } : null, $"mj-account-{verb}-{account}-{version}", ifMatch: IfMatch(version), cancellationToken: _ct);

    /// <summary>ACCOUNT.UPDATE that makes the account a control account.</summary>
    public Task<CommandReply> MakeControlAsync(Guid account) =>
        _host.PostAsync(AccountTestData.Update(account), new { name = "Test account", accountType = "Expense", isControl = true }, "mj-control-" + account, ifMatch: "\"1\"", cancellationToken: _ct);

    /// <summary>The user with the subject also holds the fixture's JOURNAL_POSTER role in the company.</summary>
    public Task GrantPosterAsync(string subject, Guid? company = null) => GrantAsync(subject, Milestone1IdentityFixture.JournalPosterRoleId, company ?? LifecycleTestData.Se01);

    /// <summary>The clerk's two journal roles in another company, as the fixture gives them in SE01, with four-eyes posting off there as well.</summary>
    public async Task GrantClerkAsync(Guid company)
    {
        await GrantAsync(TestUsers.ClerkSubject, Milestone1IdentityFixture.JournalPreparerRoleId, company);
        await GrantAsync(TestUsers.ClerkSubject, Milestone1IdentityFixture.JournalPosterRoleId, company);
        await _host.ScalarAsync(FourEyesTestSettings.OffSql(company), _ct);
    }

    /// <summary>
    /// A company whose chart of accounts COMPANY.UPDATE may still change (R-MD-06): no posting profile rule and no posting. It is on the
    /// fixture chart, with its fiscal year 2026, its MANUAL_JOURNAL series and the clerk's journal roles.
    /// </summary>
    public async Task<Guid> CompanyWithoutRulesAsync(string baseCurrency = "EUR")
    {
        Guid company = await AccountTestData.CreateCompanyAsync(_host, "SE02", "556000-0002", chart: null, _ct, baseCurrency);
        CommandReply year = await _host.PostAsync(FiscalYearTestData.Years, new { companyId = company, code = "2026", startDate = "2026-01-01", months = 12, journalEntryPrefixTemplate = "SE02JE{fiscal_year}-", journalEntryPadding = 6 }, "mj-se02-year", cancellationToken: _ct);
        Assert.True(year.Status == 200, year.Body);
        CommandReply series = await CreateSeriesAsync(company, await FiscalYearAsync(company, "2026"), "se02", "SE02MJ{fiscal_year}-");
        Assert.True(series.Status == 200, series.Body);
        await GrantClerkAsync(company);
        return company;
    }

    /// <summary>COMPANY.UPDATE of <see cref="CompanyWithoutRulesAsync"/>'s company that changes nothing but its chart of accounts.</summary>
    public Task<CommandReply> SetChartAsync(Guid company, Guid chart, string key, long version = 1) =>
        _host.PostAsync(OrganisationBodies.CompanyUpdate(company), OrganisationBodies.Se01Update(TestPersonalData.Name("Company SE02"), TestPersonalData.OrganisationNumber("556000-0002"), vatNumber: null, baseCurrency: "EUR", chartOfAccountsId: chart), "mj-chart-" + key, ifMatch: IfMatch(version), cancellationToken: _ct);

    /// <summary>A chart of accounts that no company uses.</summary>
    public async Task<Guid> OtherChartAsync()
    {
        CommandReply chart = await _host.PostAsync(OrganisationBodies.Charts, new { code = "MJ2", name = "Another chart" }, "mj-chart", cancellationToken: _ct);
        Assert.True(chart.Status == 200, chart.Body);
        return chart.Json!["id"]!.GetValue<Guid>();
    }

    public Task<CommandReply> CreateSeriesAsync(Guid company, Guid fiscalYear, string key, string template = "MJ{fiscal_year}-") =>
        _host.PostAsync(NumberSeries, new { companyId = company, documentType = "MANUAL_JOURNAL", seriesScope = "PerFiscalYear", fiscalYearId = fiscalYear, prefixTemplate = template, padding = 6, startNumber = 1 }, "mj-series-" + key, cancellationToken: _ct);

    public async Task<Guid> FiscalYearAsync(Guid company, string code) =>
        (Guid)(await _host.ScalarAsync("SELECT id FROM kernel.fiscal_year WHERE company_id = @company AND code = @code", _ct, ("company", company), ("code", code)))!;

    /// <summary>A rejection by its rule and code, naming the line when one is given, with the document as it was and nothing written for the command.</summary>
    public async Task AssertRefusedAsync(CommandReply reply, Guid id, string ruleId, string code, int? line = null)
    {
        Assert.True(reply.Status == 422, reply.Body);
        Assert.Equal((ruleId, code), (reply.RuleId, reply.Code));
        if (line is { } number)
        {
            Assert.Equal(number.ToString(CultureInfo.InvariantCulture), reply.Json!["errors"]![0]!["details"]!["lineNumber"]!.GetValue<string>());
        }

        await AssertUntouchedAsync(id);
    }

    /// <summary>The document is a Draft at version 1 without an entry, or Posted at version 2 without a reversal, and nothing was written for the refused command.</summary>
    public async Task AssertUntouchedAsync(Guid id)
    {
        string state = (string)(await _host.ScalarAsync("SELECT concat_ws('|', status, version, document_number IS NOT NULL, reason, reversed_at) FROM kernel.document WHERE id = @id", _ct, ("id", id)))!;
        IReadOnlyList<ManualJournalLedgerEntry> entries = await EntriesAsync(id);
        Assert.True(state is "Draft|1|f" or "Posted|2|t", state);
        bool draft = state.StartsWith("Draft", StringComparison.Ordinal);
        Assert.Equal(draft ? 0 : 1, entries.Count);
        Assert.Equal(0L, await _host.ScalarAsync($"SELECT count(*) FROM kernel.audit_event WHERE entity_id = @id AND command_name = 'MANUAL_JOURNAL.{(draft ? "POST" : "REVERSE")}'", _ct, ("id", id)));
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE aggregate_id = @id AND event_type = @type", _ct, ("id", id), ("type", draft ? "JOURNAL_POSTED" : "MANUAL_JOURNAL_REVERSED")));
    }

    public Task AssertInvariantsAsync() => Adjustments.AssertInvariantsAsync();

    /// <summary>The next numbers of SE01's MANUAL_JOURNAL and JOURNAL_ENTRY series of fiscal year 2026.</summary>
    public async Task<(long Document, long Entry)> NextNumbersAsync() => (await NextNumberAsync("MANUAL_JOURNAL", "2026"), await NextNumberAsync("JOURNAL_ENTRY", "2026"));

    public async Task<long> NextNumberAsync(string documentType, string year, Guid? company = null) =>
        (long)(await _host.ScalarAsync("SELECT s.next_number FROM kernel.number_series s JOIN kernel.fiscal_year y ON y.id = s.fiscal_year_id WHERE s.company_id = @company AND s.document_type = @type AND y.code = @year", _ct, ("company", company ?? LifecycleTestData.Se01), ("type", documentType), ("year", year)))!;

    /// <summary>The document's journal entries, the original first.</summary>
    public Task<IReadOnlyList<ManualJournalLedgerEntry>> EntriesAsync(Guid document) => QueryAsync(
        "SELECT id, entry_number, posting_date::text, document_date::text, description, reversal_of_entry_id FROM kernel.journal_entry WHERE source_document_id = @id ORDER BY reversal_of_entry_id IS NOT NULL",
        document,
        reader => new ManualJournalLedgerEntry(reader.GetGuid(0), reader.GetString(1), reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetGuid(5)));

    /// <summary>The lines of a journal entry in line order.</summary>
    public Task<IReadOnlyList<ManualJournalLedgerLine>> LinesAsync(Guid entry) => QueryAsync(
        """
        SELECT j.line_number, j.account_id, j.account_role, j.posting_rule_id, j.amount, j.txn_currency, j.txn_amount, j.item_id, j.warehouse_id, l.line_number
        FROM kernel.journal_line j JOIN kernel.document_line l ON l.id = j.source_line_id
        WHERE j.journal_entry_id = @id ORDER BY j.line_number
        """,
        entry,
        reader => new ManualJournalLedgerLine(reader.GetInt32(0), reader.GetGuid(1), reader.IsDBNull(2) ? null : reader.GetString(2), reader.IsDBNull(3) ? null : reader.GetGuid(3), reader.GetDecimal(4), reader.GetString(5), reader.GetDecimal(6), reader.IsDBNull(7) ? null : reader.GetGuid(7), reader.IsDBNull(8) ? null : reader.GetGuid(8), reader.GetInt32(9)));

    /// <summary>How many audit events a command wrote per entity type, as "Document=1,DocumentLine=2".</summary>
    public async Task<string?> AuditCountsAsync(string verb) =>
        (string?)await _host.ScalarAsync($"SELECT string_agg(entity_type || '=' || n, ',' ORDER BY entity_type) FROM (SELECT entity_type, count(*) AS n FROM kernel.audit_event WHERE command_name = 'MANUAL_JOURNAL.{verb}' GROUP BY entity_type) rows", _ct);

    public static string? Field(JsonNode node, string field) => node[field]?.GetValue<string>();

    private static string IfMatch(long version) => $"\"{version.ToString(CultureInfo.InvariantCulture)}\"";

    private Task GrantAsync(string subject, Guid role, Guid company)
    {
        string system = WellKnownUsers.System.Value.ToString();
        return _db.ExecuteAsMigratorAsync(
            "INSERT INTO kernel.role_assignment (id, user_id, role_id, company_id, site_id, valid_from, valid_to, assigned_by, created_at, created_by, updated_at, updated_by) " +
            $"SELECT gen_random_uuid(), id, '{role}', '{company}', NULL, '2026-01-01', NULL, '{system}', now(), '{system}', now(), '{system}' FROM kernel.user_account WHERE external_subject = '{subject}'", _ct);
    }

    private async Task<IReadOnlyList<T>> QueryAsync<T>(string sql, Guid id, Func<NpgsqlDataReader, T> read)
    {
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_db.SuperuserConnectionString, _ct);
        await using NpgsqlCommand command = new(sql, connection);
        command.Parameters.AddWithValue("id", id);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(_ct);
        List<T> rows = [];
        while (await reader.ReadAsync(_ct))
        {
            rows.Add(read(reader));
        }

        return rows;
    }
}
