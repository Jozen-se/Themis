using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Themis.FixtureModule.Contracts;
using Themis.Integration.Tests.Organisation;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Organisation;
using Themis.Kernel.Persistence.UnitOfWork;
using Themis.Kernel.Pipeline.Dispatch;
using Themis.Kernel.Pipeline.Http;
using Themis.Kernel.Posting;
using Themis.Kernel.Primitives;
using static Themis.Integration.Tests.MasterData.LifecycleTestData;
using static Themis.Integration.Tests.Posting.ManualJournalTestData;

namespace Themis.Integration.Tests.Posting;

/// <summary>
/// MANUAL_JOURNAL end to end (milestone 2 step 11; P11-3 to P11-9, P11-12, D-75): a draft on accounts made by ACCOUNT.CREATE posts one
/// journal entry with a line per Open line and no account role, takes a gapless document number of its fiscal year with the entry's own
/// (R-DOC-07, R-DOC-08), and its reversal writes the opposite lines and takes no document number (D-74). Every refusal is checked with
/// its rule, code and status and leaves the document, the series, the audit and the outbox as they were.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class ManualJournalTests : IAsyncLifetime
{
    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;
    private ManualJournalTestData _data = null!;
    private SoftClosedPosters _posters = null!;

    public ManualJournalTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private PostingFailureSwitch Failures => _host.PostingFailures;

    public async ValueTask InitializeAsync()
    {
        await _db.TruncateAsync(Ct);
        _host = await PipelineTestHost.StartAsync(_db);
        _data = new ManualJournalTestData(_db, _host, Ct);
        _posters = await SoftClosedPosters.CreateAsync(_db, Ct);
    }

    public async ValueTask DisposeAsync()
    {
        Failures.Failure = FixtureFailure.None;
        await _host.DisposeAsync();
        await _db.TruncateAsync(CancellationToken.None);
        await _posters.DisposeAsync();
    }

    // ---- end to end ------------------------------------------------------------------------------------------------

    [Fact]
    public async Task SC_09_R_MON_03_R_LED_02_R_LED_05_R_LED_07_R_ACC_01_D_15_D_75_POST_writes_one_journal_entry_with_a_line_per_Open_line_and_takes_both_numbers()
    {
        Guid freight = await _data.AccountAsync("5710");
        Guid post = await _data.AccountAsync("6250");
        Guid accrued = await _data.AccountAsync("2990", "Liability");
        CommandReply created = await _data.CreateAsync("e2e", [Line(10, accrued, "-150.75"), Line(20, freight, "100.50", "Carrier"), Line(30, post, "50.25")]);
        Guid id = Id(created);
        Assert.Equal(("MANUAL_JOURNAL", "Draft", (string?)null, "SEK", Text), (Field(created.Json!, "documentType"), Field(created.Json!, "status"), Field(created.Json!, "documentNumber"), Field(created.Json!, "currency"), Field(created.Json!, "description")));

        CommandReply posted = await _data.PostAsync(id, "e2e");

        Assert.True(posted.Status == 200, posted.Body);
        Assert.Equal(("Posted", "MJ2026-000001", "\"2\""), (Field(posted.Json!, "status"), Field(posted.Json!, "documentNumber"), posted.ETag));
        ManualJournalLedgerEntry entry = Assert.Single(await _data.EntriesAsync(id));
        Assert.Equal(("JE2026-000001", June, "2026-06-14", Text, (Guid?)null), (entry.Number, entry.PostingDate, entry.DocumentDate, entry.Description, entry.ReversalOf));
        // D-15: the signed amount as given, debit positive; no role, rule, item or warehouse, and the base currency on both amounts (P11-6).
        Assert.Equal(
            [
                new ManualJournalLedgerLine(1, accrued, null, null, -150.75m, "SEK", -150.75m, null, null, 10),
                new ManualJournalLedgerLine(2, freight, null, null, 100.50m, "SEK", 100.50m, null, null, 20),
                new ManualJournalLedgerLine(3, post, null, null, 50.25m, "SEK", 50.25m, null, null, 30),
            ],
            await _data.LinesAsync(entry.Id));

        // R-AUD-01 and D-44: the document row alone changed, so one audit event and one JOURNAL_POSTED; the lines stay as they were.
        Assert.Equal("Document=1", await _data.AuditCountsAsync("POST"));
        Assert.Equal(("JOURNAL_POSTED", "MANUAL_JOURNAL", id, (Guid?)Se01, "MANUAL_JOURNAL.POST"), await OrganisationBodies.EnvelopeAsync(_host, "JOURNAL_POSTED", Ct));
        CommandReply read = await _host.GetAsync(Read(id), subject: TestUsers.PreparerSubject, cancellationToken: Ct);
        Assert.Equal((200, "\"2\""), (read.Status, read.ETag));
        // The reply of POST carries the time as the clock gave it, the row to the microsecond, as for the other documents.
        Assert.Equal(posted.Json!["postedAt"]!.GetValue<DateTimeOffset>(), read.Json!["postedAt"]!.GetValue<DateTimeOffset>(), TimeSpan.FromMicroseconds(1));
        read.Json["postedAt"] = posted.Json["postedAt"]!.DeepClone();
        Assert.Equal(posted.Json.ToJsonString(), read.Json.ToJsonString());
        Assert.Equal(["Carrier", Text], [Field(read.Json!["lines"]![1]!, "description"), Field(read.Json!["lines"]![0]!, "description")]);

        // R-DOC-07: the next journal takes the next number of both series.
        Guid next = await _data.PostedAsync("e2e-next", Pair(freight, accrued));
        Assert.Equal("MJ2026-000002", await _host.ScalarAsync("SELECT document_number FROM kernel.document WHERE id = @id", Ct, ("id", next)));
        Assert.Equal((3L, 3L), await _data.NextNumbersAsync());
        await _data.AssertInvariantsAsync();
    }

    [Fact]
    public async Task R_LED_01_R_LED_07_D_56_D_74_D_75_REVERSE_writes_the_opposite_lines_linked_to_the_original_and_takes_no_document_number()
    {
        (Guid debit, Guid credit) = await _data.AccountsAsync();
        Guid id = await _data.PostedAsync("rev", Pair(debit, credit, "80.40"));

        CommandReply reversed = await _data.ReverseAsync(id, "rev", reason: "  Booked twice  ");

        Assert.True(reversed.Status == 200, reversed.Body);
        Assert.Equal(("Reversed", "MJ2026-000001", Reason, ReversalTestData.July, June), (Field(reversed.Json!, "status"), Field(reversed.Json!, "documentNumber"), Field(reversed.Json!, "reason"), Field(reversed.Json!, "reversalPostingDate"), Field(reversed.Json!, "postingDate")));
        IReadOnlyList<ManualJournalLedgerEntry> entries = await _data.EntriesAsync(id);
        Assert.Equal(2, entries.Count);
        Assert.Equal(("JE2026-000002", ReversalTestData.July, "2026-06-14", "Reversal of manual journal MJ2026-000001", (Guid?)entries[0].Id), (entries[1].Number, entries[1].PostingDate, entries[1].DocumentDate, entries[1].Description, entries[1].ReversalOf));
        Assert.Equal((await _data.LinesAsync(entries[0].Id)).Select(line => line with { Amount = -line.Amount, TxnAmount = -line.TxnAmount }), await _data.LinesAsync(entries[1].Id));
        Assert.Equal((2L, 3L), await _data.NextNumbersAsync());

        Assert.Equal("Document=1", await _data.AuditCountsAsync("REVERSE"));
        Assert.Equal(Reason, await _host.ScalarAsync("SELECT changes->'reason'->>'after' FROM kernel.audit_event WHERE command_name = 'MANUAL_JOURNAL.REVERSE'", Ct));
        Assert.Equal(("MANUAL_JOURNAL_REVERSED", "MANUAL_JOURNAL", id, (Guid?)Se01, "MANUAL_JOURNAL.REVERSE"), await OrganisationBodies.EnvelopeAsync(_host, "MANUAL_JOURNAL_REVERSED", Ct));

        // D-56: once and as a whole.
        CommandReply again = await _data.ReverseAsync(id, "rev-again", version: 3);
        Assert.Equal((422, "R-DOC-01", "transition_not_allowed"), (again.Status, again.RuleId, again.Code));
        await _data.AssertInvariantsAsync();
    }

    [Fact]
    public async Task P11_9_R_DOC_08_a_reversal_in_a_later_fiscal_year_takes_that_years_entry_number_and_needs_no_document_series_there()
    {
        (Guid debit, Guid credit) = await _data.AccountsAsync();
        Guid id = await _data.PostedAsync("later", Pair(debit, credit));
        CommandReply year = await _host.PostAsync(FiscalYearTestData.Years, new { companyId = Se01, code = "2027" }, "mj-later-2027", cancellationToken: Ct);
        Assert.True(year.Status == 200, year.Body);
        await _db.CleanupAsync($"DELETE FROM kernel.number_series WHERE document_type = 'MANUAL_JOURNAL' AND fiscal_year_id = '{year.Json!["id"]!.GetValue<Guid>()}'", Ct);

        CommandReply reversed = await _data.ReverseAsync(id, "later", "2027-02-10");

        Assert.True(reversed.Status == 200, reversed.Body);
        Assert.Equal("MJ2026-000001", Field(reversed.Json!, "documentNumber"));
        Assert.Equal(["JE2026-000001", "JE2027-000001"], (await _data.EntriesAsync(id)).Select(entry => entry.Number));
        await _data.AssertInvariantsAsync();
    }

    [Fact]
    public async Task R_LED_05_R_DOC_07_I_09_a_failure_after_the_ledger_writes_returns_both_numbers_and_leaves_no_trace_of_POST_or_REVERSE()
    {
        (Guid debit, Guid credit) = await _data.AccountsAsync();
        Guid id = await _data.DraftAsync("fail", Pair(debit, credit));
        Failures.Failure = FixtureFailure.ThrowAfterWrite;

        Assert.Equal(500, (await _data.PostAsync(id, "fail")).Status);
        await _data.AssertUntouchedAsync(id);
        Assert.Equal((1L, 1L), await _data.NextNumbersAsync());

        Failures.Failure = FixtureFailure.None;
        Assert.Equal("MJ2026-000001", Field((await _data.PostAsync(id, "fail-ok")).Json!, "documentNumber"));
        Failures.Failure = FixtureFailure.ThrowAfterWrite;
        Assert.Equal(500, (await _data.ReverseAsync(id, "fail")).Status);
        await _data.AssertUntouchedAsync(id);
        Assert.Equal((2L, 2L), await _data.NextNumbersAsync());
        await _data.AssertInvariantsAsync();
    }

    // ---- P11-4: the draft ------------------------------------------------------------------------------------------

    [Fact]
    public async Task P11_4_D_15_D_75_R_DOC_02_CREATE_and_UPDATE_keep_an_unbalanced_draft_as_a_whole_and_DISCARD_ends_it_with_their_audit_and_events()
    {
        (Guid debit, Guid credit) = await _data.AccountsAsync();
        CommandReply created = await _data.CreateAsync("draft", [Line(1, debit, "100"), Line(2, credit, "-40.1234", "  Own text  ")], postingDate: null, description: "  June  ");
        Guid id = Id(created);

        // An unbalanced draft without a posting date and with more decimals than the currency is allowed; POST decides (P11-4).
        Assert.Equal(("June", (string?)null), (Field(created.Json!, "description"), Field(created.Json!, "postingDate")));
        Assert.Equal([("100", "June"), ("-40.1234", "Own text")], created.Json!["lines"]!.AsArray().Select(line => (Field(line!, "amount")!, Field(line!, "description")!)));
        Assert.Equal("Document=1,DocumentLine=2,ManualJournal=1", await _data.AuditCountsAsync("CREATE"));
        Assert.Equal("June", await _host.ScalarAsync("SELECT changes->'description'->>'after' FROM kernel.audit_event WHERE entity_type = 'ManualJournal' AND entity_id = @id", Ct, ("id", id)));

        // UPDATE carries the whole draft: line 1 changes, line 2 is left out and Cancelled, line 3 is new and takes the new header text.
        CommandReply updated = await _data.UpdateAsync(id, "whole", new { documentDate = "2026-06-15", description = "July", postingDate = June, externalReference = "V-77", lines = new[] { Line(1, credit, "-60"), Line(3, debit, "60") } }, subject: TestUsers.PreparerSubject);
        Assert.True(updated.Status == 200, updated.Body);
        Assert.Equal(("July", June, "V-77"), (Field(updated.Json!, "description"), Field(updated.Json!, "postingDate"), Field(updated.Json!, "externalReference")));
        Assert.Equal([(1, credit, "-60"), (3, debit, "60")], updated.Json!["lines"]!.AsArray().Select(line => (line!["lineNumber"]!.GetValue<int>(), line["accountId"]!.GetValue<Guid>(), Field(line, "amount")!)));
        Assert.Equal("July|2", await _host.ScalarAsync("SELECT description || '|' || version FROM kernel.manual_journal WHERE id = @id", Ct, ("id", id)));
        Assert.Equal("Cancelled", await _host.ScalarAsync("SELECT line_status FROM kernel.document_line WHERE document_id = @id AND line_number = 2", Ct, ("id", id)));
        Assert.Equal("Document=1,DocumentLine=3,ManualJournal=1", await _data.AuditCountsAsync("UPDATE"));

        CommandReply stale = await _data.DiscardAsync(id, "stale");
        CommandReply discarded = await _data.DiscardAsync(id, "now", 2);
        CommandReply late = await _data.UpdateAsync(id, "late", new { documentDate = "2026-06-15", description = "Late" }, 3);
        CommandReply again = await _data.DiscardAsync(id, "again", 3);
        Assert.Equal((412, "version_stale"), (stale.Status, stale.Code));
        Assert.Equal((200, "Discarded"), (discarded.Status, Field(discarded.Json!, "status")));
        Assert.Equal((422, "R-DOC-02", "document_not_draft"), (late.Status, late.RuleId, late.Code));
        Assert.Equal((422, "R-DOC-01", "transition_not_allowed"), (again.Status, again.RuleId, again.Code));
        Assert.Equal("MANUAL_JOURNAL_CREATED,MANUAL_JOURNAL_DISCARDED,MANUAL_JOURNAL_UPDATED", await _host.ScalarAsync("SELECT string_agg(event_type, ',' ORDER BY event_type) FROM kernel.outbox_event WHERE aggregate_id = @id", Ct, ("id", id)));
    }

    [Fact]
    public async Task P11_4_P11_5_a_cancelled_line_posts_nothing_and_its_number_given_again_reopens_it()
    {
        (Guid debit, Guid credit) = await _data.AccountsAsync();
        Guid id = await _data.DraftAsync("cancel", Line(1, debit, "100"), Line(2, credit, "-100"), Line(3, debit, "7"));
        Assert.Equal(200, (await _data.UpdateAsync(id, "cancel", new { documentDate = June, description = Text, postingDate = June, lines = new[] { Line(3, debit, "7") } })).Status);
        CommandReply reopened = await _data.UpdateAsync(id, "reopen", new { documentDate = June, description = Text, postingDate = June, lines = new[] { Line(1, credit, "-9"), Line(2, debit, "9") } }, 2);
        Assert.True(reopened.Status == 200, reopened.Body);

        Assert.Equal(200, (await _data.PostAsync(id, "cancel", 3)).Status);

        Assert.Equal([(credit, -9m), (debit, 9m)], (await _data.LinesAsync(Assert.Single(await _data.EntriesAsync(id)).Id)).Select(line => (line.Account, line.Amount)));
        await _data.AssertInvariantsAsync();
    }

    [Theory]
    [InlineData("no-account", "account_required")]
    [InlineData("no-amount", "line_amount_required")]
    [InlineData("zero", "line_amount_zero")]
    [InlineData("decimals", "line_amount_precision")]
    [InlineData("range", "value_out_of_range")]
    [InlineData("number", "line_number_not_positive")]
    [InlineData("duplicate", "line_number_duplicate")]
    [InlineData("line-text", "description_too_long")]
    [InlineData("unknown", "account_unknown")]
    public async Task P11_4_D_15_a_line_without_an_account_or_a_real_amount_is_400_on_CREATE_and_UPDATE_and_nothing_is_stored(string which, string code)
    {
        Guid account = Milestone1GeneralLedgerFixture.AdjustmentAccountId;
        Guid draft = await _data.DraftAsync("shape");
        object[] lines = which switch
        {
            "no-account" => [Line(1, null, "5")],
            "no-amount" => [Line(1, account, null)],
            "zero" => [Line(1, account, "0.00")],
            "decimals" => [Line(1, account, "1.00001")],
            "range" => [Line(1, account, "10000000000000000")],
            "number" => [Line(0, account, "5")],
            "duplicate" => [Line(1, account, "5"), Line(1, account, "-5")],
            "line-text" => [Line(1, account, "5", new string('x', 201))],
            _ => [Line(1, Guid.NewGuid(), "5")],
        };

        CommandReply create = await _data.CreateAsync("shape-" + which, lines);
        CommandReply update = await _data.UpdateAsync(draft, "shape", new { documentDate = June, description = Text, lines });

        Assert.All([create, update], reply => Assert.Equal((400, code, (string?)null), (reply.Status, reply.Code, reply.RuleId)));
        Assert.Equal(1L, await _host.CountAsync("kernel.manual_journal", Ct));
        Assert.Equal(0L, await _host.CountAsync("kernel.document_line", Ct));
    }

    [Fact]
    public async Task P11_4_R_DOC_01_the_draft_needs_a_description_an_Active_company_and_accounts_of_its_chart()
    {
        CommandReply none = await _data.CreateAsync("no-text", [], description: "   ");
        CommandReply longText = await _data.CreateAsync("long-text", [], description: new string('x', 201));
        CommandReply noCompany = await _data.CreateAsync("no-company", [], company: Guid.Empty);
        Assert.Equal([(400, "description_required"), (400, "description_too_long"), (400, "company_required")], new[] { none, longText, noCompany }.Select(reply => (reply.Status, reply.Code!)));

        (Guid foreign, CommandReply _) = await ForeignAccountAsync();
        CommandReply other = await _data.CreateAsync("chart", [Line(1, foreign, "5")]);
        Guid draft = await _data.DraftAsync("chart-draft");
        CommandReply update = await _data.UpdateAsync(draft, "chart", new { documentDate = June, description = Text, lines = new[] { Line(1, foreign, "5") } });
        Assert.All([other, update], reply => Assert.Equal((422, "R-DOC-01", "account_other_chart"), (reply.Status, reply.RuleId, reply.Code)));

        await _db.ExecuteAsMigratorAsync($"UPDATE kernel.company SET status = 'Inactive' WHERE id = '{Se01}'", Ct);
        CommandReply inactive = await _data.CreateAsync("inactive", []);
        Assert.Equal((422, "R-DOC-01", "company_not_active"), (inactive.Status, inactive.RuleId, inactive.Code));
        Assert.Equal(1L, await _host.CountAsync("kernel.manual_journal", Ct));
    }

    // ---- P11-5: the guards of POST ---------------------------------------------------------------------------------

    [Fact]
    public async Task P11_5_R_LED_02_R_LED_04_R_MON_02_POST_refuses_a_journal_without_a_date_or_two_lines_unbalanced_or_finer_than_the_currency()
    {
        (Guid debit, Guid credit) = await _data.AccountsAsync();
        Guid undated = Id(await _data.CreateAsync("undated", Pair(debit, credit), postingDate: null));
        Guid empty = await _data.DraftAsync("empty");
        Guid single = await _data.DraftAsync("single", Line(1, debit, "5"));
        Guid unbalanced = await _data.DraftAsync("unbalanced", Line(1, debit, "100"), Line(2, credit, "-99.99"));
        Guid fine = await _data.DraftAsync("fine", Line(1, debit, "1"), Line(2, credit, "-0.995"), Line(3, credit, "-0.005"));

        await _data.AssertRefusedAsync(await _data.PostAsync(undated, "undated"), undated, "R-LED-04", "posting_date_required");
        await _data.AssertRefusedAsync(await _data.PostAsync(empty, "empty"), empty, "R-DOC-01", "no_open_lines");
        await _data.AssertRefusedAsync(await _data.PostAsync(single, "single"), single, "R-LED-02", "journal_too_few_lines");
        CommandReply sum = await _data.PostAsync(unbalanced, "unbalanced");
        await _data.AssertRefusedAsync(sum, unbalanced, "R-LED-02", "journal_not_balanced");
        Assert.Contains("sum to 0.01", sum.Body, StringComparison.Ordinal);
        await _data.AssertRefusedAsync(await _data.PostAsync(fine, "fine"), fine, "R-MON-02", "amount_precision_exceeded", line: 2);
        Assert.Equal((1L, 1L), await _data.NextNumbersAsync());
    }

    [Fact]
    public async Task P11_5_R_MON_02_in_a_currency_without_decimals_POST_refuses_a_fraction_and_posts_whole_amounts()
    {
        // Every seeded currency has two decimals. XTS is the ISO 4217 code for tests; the row is this test's own, so no shared one changes (RR-149).
        string system = WellKnownUsers.System.Value.ToString();
        await _db.ExecuteAsMigratorAsync($"INSERT INTO kernel.currency (id, code, name, minor_units, created_at, created_by, updated_at, updated_by) VALUES (gen_random_uuid(), 'XTS', 'Test currency', 0, now(), '{system}', now(), '{system}')", Ct);
        try
        {
            Guid company = await _data.CompanyWithoutRulesAsync("XTS");
            (Guid debit, Guid credit) = await _data.AccountsAsync();
            Guid fraction = Id(await _data.CreateAsync("no-decimals", Pair(debit, credit, "100.5"), company: company));
            Guid whole = Id(await _data.CreateAsync("no-decimals-whole", Pair(debit, credit, "100"), company: company));

            await _data.AssertRefusedAsync(await _data.PostAsync(fraction, "no-decimals"), fraction, "R-MON-02", "amount_precision_exceeded", line: 1);
            CommandReply posted = await _data.PostAsync(whole, "no-decimals-whole");

            Assert.True(posted.Status == 200, posted.Body);
            Assert.Equal((2L, 2L), (await _data.NextNumberAsync("MANUAL_JOURNAL", "2026", company), await _data.NextNumberAsync("JOURNAL_ENTRY", "2026", company)));
        }
        finally
        {
            // The company that uses the currency goes first.
            await _db.TruncateAsync(CancellationToken.None);
            await _db.ExecuteAsMigratorAsync("DELETE FROM kernel.currency WHERE code = 'XTS'", CancellationToken.None);
        }
    }

    [Fact]
    public async Task P11_5_P11_7_D_65_POST_decides_on_the_chart_the_company_has_at_posting_and_not_at_the_draft()
    {
        Guid company = await _data.CompanyWithoutRulesAsync();
        (Guid debit, Guid credit) = await _data.AccountsAsync();
        Guid id = Id(await _data.CreateAsync("company-chart", Pair(debit, credit), company: company));
        CommandReply changed = await _data.SetChartAsync(company, await _data.OtherChartAsync(), "away");
        Assert.True(changed.Status == 200, changed.Body);

        await _data.AssertRefusedAsync(await _data.PostAsync(id, "company-chart"), id, "R-DOC-01", "account_other_chart", line: 1);

        CommandReply back = await _data.SetChartAsync(company, Milestone1OrganisationFixture.ChartOfAccountsId, "back", 2);
        Assert.True(back.Status == 200, back.Body);
        CommandReply posted = await _data.PostAsync(id, "company-chart-back");
        Assert.True(posted.Status == 200, posted.Body);
        await _data.AssertInvariantsAsync();
    }

    /// <summary>The caller's mistake that no command can make: the request kind does not fit the document type, so the service throws before any lock (P11-6).</summary>
    [Theory]
    [InlineData(DocumentTypes.ManualJournal, false)]
    [InlineData(DocumentTypes.InventoryAdjustment, true)]
    [InlineData(DocumentTypes.StockStatusChange, true)]
    public async Task P11_6_R_LED_05_the_posting_service_throws_on_stock_movements_for_a_manual_journal_and_on_journal_lines_for_a_stock_document(string documentType, bool journalLines)
    {
        await using AsyncServiceScope scope = _host.Services.CreateAsyncScope();
        await using NpgsqlDataSource dataSource = NpgsqlDataSource.Create(_db.ConnectionStringFor("themis_app"));
        await using NpgsqlUnitOfWork unitOfWork = await NpgsqlUnitOfWork.BeginAsync(dataSource, Ct);
        Result<Principal> principal = await scope.ServiceProvider.GetRequiredService<IAccessControl>().ResolvePrincipalAsync(unitOfWork, new AuthenticatedSubject(TestUsers.ClerkSubject), Ct);
        Assert.True(IdempotencyKey.TryFrom("mj-kind", out IdempotencyKey key));
        CommandContext context = new(CommandId.New(), CorrelationIds.Fresh(), principal.Value, key, TimeProvider.System.GetUtcNow(), unitOfWork);
        BusinessDate june = BusinessDate.Parse(June);
        PostingRequest request = journalLines
            ? new JournalPosting(Guid.NewGuid(), Se01, CurrencyCode.From("SEK"), june, june, MayPostSoftClosed: false, documentType, Text, [])
            : new NewPosting(Guid.NewGuid(), Se01, CurrencyCode.From("SEK"), june, june, MayPostSoftClosed: false, documentType, Text, []);

        ArgumentException thrown = await Assert.ThrowsAsync<ArgumentException>(() => scope.ServiceProvider.GetRequiredService<IPostingService>().PostAsync(request, context, Ct));

        Assert.Contains($"A {documentType} document is not posted by a {request.GetType().Name}", thrown.Message, StringComparison.Ordinal);
        await unitOfWork.RollbackAsync(Ct);
        Assert.Equal((1L, 1L), await _data.NextNumbersAsync());
    }

    [Theory]
    [InlineData("control", "R-ACC-01", "control_account_not_allowed")]
    [InlineData("Blocked", "R-DOC-01", "account_not_active")]
    [InlineData("Inactive", "R-DOC-01", "account_not_active")]
    [InlineData("chart", "R-DOC-01", "account_other_chart")]
    public async Task P11_5_R_ACC_01_R_DOC_01_D_75_POST_decides_on_every_account_and_names_the_line(string what, string ruleId, string code)
    {
        (Guid debit, Guid credit) = await _data.AccountsAsync();
        Guid id = await _data.DraftAsync("account", Pair(debit, what == "control" ? Milestone1GeneralLedgerFixture.InventoryAccountId : credit));
        switch (what)
        {
            case "control":
                break;
            case "chart":
                // Past the commands, which refuse such a line on the draft already: the line names an account of another chart.
                (_, CommandReply foreign) = await ForeignAccountAsync();
                await _db.ExecuteAsMigratorAsync($"UPDATE kernel.document_line SET account_id = '{foreign.Json!["id"]!.GetValue<Guid>()}' WHERE document_id = '{id}' AND line_number = 2", Ct);
                break;
            default:
                await AccountTestData.SetStatusAsync(_db, credit, Enum.Parse<MasterDataStatus>(what), Ct);
                break;
        }

        await _data.AssertRefusedAsync(await _data.PostAsync(id, "account"), id, ruleId, code, line: 2);
        Assert.Equal((1L, 1L), await _data.NextNumbersAsync());
    }

    [Fact]
    public async Task P11_5_D_65_R_DOC_01_POST_refuses_an_Inactive_company_and_a_currency_that_is_no_longer_the_base_currency()
    {
        (Guid debit, Guid credit) = await _data.AccountsAsync();
        Guid id = await _data.DraftAsync("company", Pair(debit, credit));
        await _db.ExecuteAsMigratorAsync($"UPDATE kernel.document SET currency = 'EUR' WHERE id = '{id}'", Ct);
        await _data.AssertRefusedAsync(await _data.PostAsync(id, "currency"), id, "R-DOC-01", "document_currency_not_base_currency");
        await _db.ExecuteAsMigratorAsync($"UPDATE kernel.company SET status = 'Inactive' WHERE id = '{Se01}'", Ct);
        await _data.AssertRefusedAsync(await _data.PostAsync(id, "company"), id, "R-DOC-01", "company_not_active");
    }

    [Fact]
    public async Task R_LED_04_P6_8_P11_2_the_period_decides_and_a_SoftClosed_one_takes_a_journal_and_its_reversal_only_with_POST_SOFT_CLOSED_in_its_own_company()
    {
        Guid other = await _data.MasterData.SecondCompanyAsync();
        string elsewhere = await _posters.AddPosterAsync(other, Ct);
        string permitted = await _posters.AddPosterAsync(Se01, Ct);
        await _data.GrantPosterAsync(elsewhere);
        await _data.GrantPosterAsync(permitted);
        (Guid debit, Guid credit) = await _data.AccountsAsync();
        Guid closed = Id(await _data.CreateAsync("p-closed", Pair(debit, credit), "2026-01-15"));
        Guid none = Id(await _data.CreateAsync("p-none", Pair(debit, credit), "2027-03-01"));
        Guid soft = Id(await _data.CreateAsync("p-soft", Pair(debit, credit), "2026-02-20"));
        Assert.Equal(200, (await _data.Adjustments.PeriodAsync(2, "soft-close", 1)).Status);

        await _data.AssertRefusedAsync(await _data.PostAsync(closed, "p-closed"), closed, "R-LED-04", "fiscal_period_not_open");
        await _data.AssertRefusedAsync(await _data.PostAsync(none, "p-none"), none, "R-LED-04", "fiscal_period_not_found");
        await _data.AssertRefusedAsync(await _data.PostAsync(soft, "p-soft"), soft, "R-LED-04", "fiscal_period_soft_closed");
        await _data.AssertRefusedAsync(await _data.PostAsync(soft, "p-else", subject: elsewhere), soft, "R-LED-04", "fiscal_period_soft_closed");
        CommandReply posted = await _data.PostAsync(soft, "p-ok", subject: permitted);
        Assert.True(posted.Status == 200, posted.Body);

        await _data.AssertRefusedAsync(await _data.ReverseAsync(soft, "p-soft", "2026-02-21"), soft, "R-LED-04", "fiscal_period_soft_closed");
        await _data.AssertRefusedAsync(await _data.ReverseAsync(soft, "p-else", "2026-02-21", subject: elsewhere), soft, "R-LED-04", "fiscal_period_soft_closed");
        await _data.AssertRefusedAsync(await _data.ReverseAsync(soft, "p-none", "2027-03-01"), soft, "R-LED-04", "fiscal_period_not_found");
        CommandReply reversed = await _data.ReverseAsync(soft, "p-ok", "2026-02-21", subject: permitted);
        Assert.True(reversed.Status == 200, reversed.Body);
        await _data.AssertInvariantsAsync();
    }

    [Fact]
    public async Task P11_3_R_DOC_08_a_posting_date_in_a_year_without_a_manual_journal_series_is_refused_naming_the_type_and_NUMBER_SERIES_CREATE_opens_the_year()
    {
        Guid other = await _data.MasterData.SecondCompanyAsync();
        await _data.GrantClerkAsync(other);
        (Guid debit, Guid credit) = await _data.AccountsAsync();
        Guid id = Id(await _data.CreateAsync("series", Pair(debit, credit), company: other));

        CommandReply missing = await _data.PostAsync(id, "series-none");
        await _data.AssertRefusedAsync(missing, id, "R-DOC-08", "number_series_missing");
        Assert.Contains("MANUAL_JOURNAL", missing.Body, StringComparison.Ordinal);
        CommandReply series = await _data.CreateSeriesAsync(other, await _data.FiscalYearAsync(other, "2026"), "se02", "SE02MJ{fiscal_year}-");
        Assert.True(series.Status == 200, series.Body);
        CommandReply posted = await _data.PostAsync(id, "series");

        Assert.True(posted.Status == 200, posted.Body);
        Assert.Equal("SE02MJ2026-000001", Field(posted.Json!, "documentNumber"));
        Assert.Equal((1L, 1L), await _data.NextNumbersAsync());
        await _data.AssertInvariantsAsync();
    }

    // ---- P11-9: the guards of REVERSE ------------------------------------------------------------------------------

    [Fact]
    public async Task P11_9_R_LED_04_D_74_REVERSE_needs_a_reason_and_a_date_not_before_the_original_in_a_Posted_document()
    {
        (Guid debit, Guid credit) = await _data.AccountsAsync();
        Guid draft = await _data.DraftAsync("rv-draft", Pair(debit, credit));
        Guid id = await _data.PostedAsync("rv", Pair(debit, credit));

        CommandReply none = await _data.ReverseAsync(id, "rv-none", reason: "  ");
        CommandReply longer = await _data.ReverseAsync(id, "rv-long", reason: new string('x', 501));
        Assert.Equal([(400, "reason_required"), (400, "reason_too_long")], new[] { none, longer }.Select(reply => (reply.Status, reply.Code!)));
        await _data.AssertRefusedAsync(await _data.ReverseAsync(id, "rv-undated", postingDate: null), id, "R-LED-04", "posting_date_required");
        await _data.AssertRefusedAsync(await _data.ReverseAsync(id, "rv-before", "2026-06-14"), id, "R-LED-04", "reversal_date_before_original");
        await _data.AssertRefusedAsync(await _data.ReverseAsync(draft, "rv-draft", version: 1), draft, "R-DOC-01", "transition_not_allowed");
        // The original date itself is allowed.
        Assert.Equal(200, (await _data.ReverseAsync(id, "rv-same", June)).Status);
        await _data.AssertInvariantsAsync();
    }

    [Fact]
    public async Task P11_9_R_PP_03_D_56_a_Blocked_account_takes_the_reversal_an_Inactive_account_or_company_refuses_it()
    {
        (Guid debit, Guid credit) = await _data.AccountsAsync();
        Guid id = await _data.PostedAsync("rv-acc", Pair(debit, credit));

        await AccountTestData.SetStatusAsync(_db, credit, MasterDataStatus.Inactive, Ct);
        await _data.AssertRefusedAsync(await _data.ReverseAsync(id, "rv-inactive"), id, "R-PP-03", "account_inactive", line: 2);
        await _db.ExecuteAsMigratorAsync($"UPDATE kernel.company SET status = 'Inactive' WHERE id = '{Se01}'", Ct);
        await _data.AssertRefusedAsync(await _data.ReverseAsync(id, "rv-company"), id, "R-DOC-01", "company_not_active");
        await _db.ExecuteAsMigratorAsync($"UPDATE kernel.company SET status = 'Active' WHERE id = '{Se01}'", Ct);
        await AccountTestData.SetStatusAsync(_db, credit, MasterDataStatus.Active, Ct);
        Assert.Equal(200, (await _data.AccountCommandAsync(credit, "block")).Status);

        CommandReply reversed = await _data.ReverseAsync(id, "rv-blocked");
        Assert.True(reversed.Status == 200, reversed.Body);
        await _data.AssertInvariantsAsync();
    }

    // ---- the pipeline ----------------------------------------------------------------------------------------------

    [Fact]
    public async Task R_API_02_a_stale_If_Match_writes_nothing_R_API_01_a_replay_returns_the_first_result_and_an_unknown_id_or_an_adjustments_id_is_404()
    {
        (Guid debit, Guid credit) = await _data.AccountsAsync();
        Guid id = await _data.DraftAsync("api", Pair(debit, credit));
        Guid item = await _data.Adjustments.ItemAsync("MJ-API");
        Guid adjustment = await _data.Adjustments.DraftAsync("mj-api-adj", [ReversalTestData.Line(1, item, "1", "1.00")]);

        CommandReply stalePost = await _data.PostAsync(id, "api-stale", 7);
        CommandReply staleUpdate = await _data.UpdateAsync(id, "api-stale", new { documentDate = June, description = "Changed" }, 7);
        Assert.All([stalePost, staleUpdate], reply => Assert.Equal((412, "version_stale"), (reply.Status, reply.Code)));
        await _data.AssertUntouchedAsync(id);
        foreach (Guid missing in new[] { Guid.NewGuid(), adjustment })
        {
            CommandReply[] replies =
            [
                await _data.PostAsync(missing, "api-" + missing), await _data.ReverseAsync(missing, "api-" + missing), await _data.DiscardAsync(missing, "api-" + missing),
                await _data.UpdateAsync(missing, "api-" + missing, new { documentDate = June, description = Text }), await _host.GetAsync(Read(missing), cancellationToken: Ct),
            ];
            Assert.All(replies, reply => Assert.Equal((404, "manual_journal_not_found"), (reply.Status, reply.Code)));
        }

        // The adjustment's commands do not see a manual journal either.
        CommandReply crossed = await _data.MasterData.PostAsync(id, "mj-api-crossed");
        Assert.Equal((404, "inventory_adjustment_not_found"), (crossed.Status, crossed.Code));

        CommandReply posted = await _data.PostAsync(id, "api");
        CommandReply postReplay = await _data.PostAsync(id, "api");
        CommandReply staleReverse = await _data.ReverseAsync(id, "api-stale", version: 1);
        Assert.Equal((412, "version_stale"), (staleReverse.Status, staleReverse.Code));
        await _data.AssertUntouchedAsync(id);
        CommandReply reversed = await _data.ReverseAsync(id, "api");
        CommandReply reverseReplay = await _data.ReverseAsync(id, "api");

        Assert.True(posted.Status == 200 && reversed.Status == 200, posted.Body + reversed.Body);
        Assert.True(postReplay.Replayed && reverseReplay.Replayed);
        Assert.Equal((posted.Body, reversed.Body), (postReplay.Body, reverseReplay.Body));
        Assert.Equal(2, (await _data.EntriesAsync(id)).Count);
        Assert.Equal((2L, 3L), await _data.NextNumbersAsync());
        await _data.AssertInvariantsAsync();
    }

    [Fact]
    public async Task R_SEC_01_P11_2_the_preparer_drafts_and_reads_but_neither_posts_nor_reverses_and_another_company_is_out_of_scope()
    {
        (Guid debit, Guid credit) = await _data.AccountsAsync();
        Guid id = Id(await _data.CreateAsync("sec", Pair(debit, credit), subject: TestUsers.PreparerSubject));
        Assert.Equal(200, (await _host.GetAsync(Read(id), subject: TestUsers.PreparerSubject, cancellationToken: Ct)).Status);

        CommandReply post = await _data.PostAsync(id, "sec", subject: TestUsers.PreparerSubject);
        Assert.Equal((403, "R-SEC-01"), (post.Status, post.RuleId));
        await _data.AssertUntouchedAsync(id);
        Assert.Equal(200, (await _data.PostAsync(id, "sec-clerk")).Status);
        CommandReply reverse = await _data.ReverseAsync(id, "sec", subject: TestUsers.PreparerSubject);
        Assert.Equal((403, "R-SEC-01"), (reverse.Status, reverse.RuleId));
        await _data.AssertUntouchedAsync(id);

        Guid other = await _data.MasterData.SecondCompanyAsync();
        CommandReply create = await _data.CreateAsync("sec-other", [], company: other);
        CommandReply read = await _host.GetAsync(Read(id, other), subject: TestUsers.ClerkSubject, cancellationToken: Ct);
        Assert.All([create, read], reply => Assert.Equal((403, "R-SEC-01", "out_of_scope"), (reply.Status, reply.RuleId, reply.Code)));
    }

    // ---- P11-12: ACCOUNT.DEACTIVATE --------------------------------------------------------------------------------

    [Fact]
    public async Task P11_12_R_DOC_01_D_75_ACCOUNT_DEACTIVATE_is_refused_while_a_Draft_has_an_Open_line_on_the_account_and_ACCOUNT_BLOCK_is_not()
    {
        (Guid debit, Guid credit) = await _data.AccountsAsync();
        Guid id = await _data.DraftAsync("deact", Pair(debit, credit));

        CommandReply refused = await _data.AccountCommandAsync(debit, "deactivate");
        Assert.Equal((422, "R-DOC-01", "open_documents"), (refused.Status, refused.RuleId, refused.Code));
        // R-SEC-01 (RR-52): the company is named, never the draft.
        Assert.Contains("in company SE01", refused.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(id.ToString(), refused.Body, StringComparison.Ordinal);
        Assert.Equal("Active|1", await AccountAsync(debit));

        CommandReply blocked = await _data.AccountCommandAsync(debit, "block");
        Assert.True(blocked.Status == 200, blocked.Body);
        CommandReply stillRefused = await _data.AccountCommandAsync(debit, "deactivate", 2);
        Assert.Equal("open_documents", stillRefused.Code);

        // A line that is no longer Open does not hold the account, nor does a Discarded draft.
        Assert.Equal(200, (await _data.UpdateAsync(id, "deact", new { documentDate = June, description = Text, lines = new[] { Line(2, credit, "-100") } })).Status);
        CommandReply cancelled = await _host.PostAsync(AccountTestData.Lifecycle(debit, "deactivate"), null, "mj-deact-cancelled", ifMatch: "\"2\"", cancellationToken: Ct);
        Assert.True(cancelled.Status == 200, cancelled.Body);
        Assert.Equal(200, (await _data.DiscardAsync(id, "deact", 2)).Status);
        CommandReply discarded = await _data.AccountCommandAsync(credit, "deactivate");
        Assert.True(discarded.Status == 200, discarded.Body);
    }

    [Fact]
    public async Task P11_12_R_DOC_01_D_75_ACCOUNT_DEACTIVATE_is_refused_by_a_Draft_of_another_company_than_SE01_and_names_that_company()
    {
        Guid other = await _data.MasterData.SecondCompanyAsync();
        await _data.GrantClerkAsync(other);
        (Guid debit, Guid credit) = await _data.AccountsAsync();
        Guid id = Id(await _data.CreateAsync("deact-other", Pair(debit, credit), company: other));

        CommandReply refused = await _data.AccountCommandAsync(debit, "deactivate");

        Assert.Equal((422, "R-DOC-01", "open_documents"), (refused.Status, refused.RuleId, refused.Code));
        Assert.Contains("in company SE02", refused.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("SE01", refused.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(id.ToString(), refused.Body, StringComparison.Ordinal);
        Assert.Equal("Active|1", await AccountAsync(debit));
    }

    [Fact]
    public async Task P11_12_D_69_an_account_with_a_posted_journal_is_held_by_its_balance_until_the_reversal_brings_it_back_to_zero()
    {
        (Guid debit, Guid credit) = await _data.AccountsAsync();
        Guid id = await _data.PostedAsync("balance", Pair(debit, credit));

        CommandReply refused = await _data.AccountCommandAsync(debit, "deactivate");
        Assert.Equal((422, "R-DOC-01", "account_balance_not_zero"), (refused.Status, refused.RuleId, refused.Code));
        Assert.Equal(200, (await _data.ReverseAsync(id, "balance")).Status);
        CommandReply deactivated = await _host.PostAsync(AccountTestData.Lifecycle(debit, "deactivate"), null, "mj-balance-zero", ifMatch: "\"1\"", cancellationToken: Ct);

        Assert.True(deactivated.Status == 200, deactivated.Body);
        await _data.AssertInvariantsAsync();
    }

    [Fact]
    public async Task R_DOC_01_D_69_ACCOUNT_DEACTIVATE_checks_the_balance_of_each_company_so_opposite_balances_in_two_companies_do_not_cancel()
    {
        Guid other = await _data.MasterData.SecondCompanyAsync();
        await _data.GrantClerkAsync(other);
        Assert.Equal(200, (await _data.CreateSeriesAsync(other, await _data.FiscalYearAsync(other, "2026"), "se02", "SE02MJ{fiscal_year}-")).Status);
        (Guid debit, Guid credit) = await _data.AccountsAsync();
        await _data.PostedAsync("both-se01", Pair(debit, credit));
        Guid opposite = Id(await _data.CreateAsync("both-se02", Pair(credit, debit), company: other));
        Assert.Equal(200, (await _data.PostAsync(opposite, "both-se02")).Status);
        Assert.Equal(0m, await _host.ScalarAsync("SELECT sum(amount) FROM kernel.journal_line WHERE account_id = @id", Ct, ("id", debit)));

        CommandReply refused = await _data.AccountCommandAsync(debit, "deactivate");

        Assert.Equal((422, "R-DOC-01", "account_balance_not_zero"), (refused.Status, refused.RuleId, refused.Code));
        Assert.Contains("SE01", refused.Body, StringComparison.Ordinal);
        Assert.Contains("SE02", refused.Body, StringComparison.Ordinal);
        Assert.Equal("Active|1", await AccountAsync(debit));
    }

    // ---- P11-1: the database ---------------------------------------------------------------------------------------

    [Theory]
    [InlineData("account_id = NULL", "ck_document_line_account_line")]
    [InlineData("amount = NULL", "ck_document_line_account_line")]
    [InlineData("amount = 0", "ck_document_line_amount")]
    public async Task P11_1_D_75_the_database_refuses_a_journal_line_without_its_account_or_a_real_amount(string change, string constraint)
    {
        (Guid debit, Guid credit) = await _data.AccountsAsync();
        Guid id = await _data.DraftAsync("db", Pair(debit, credit));

        Npgsql.PostgresException refused = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => _db.ExecuteAsMigratorAsync($"UPDATE kernel.document_line SET {change} WHERE document_id = '{id}' AND line_number = 1", Ct));

        Assert.Equal(("23514", constraint), (refused.SqlState, refused.ConstraintName));
    }

    [Theory]
    [InlineData("item_id", "gen_random_uuid()")]
    [InlineData("quantity", "1")]
    [InlineData("unit_code", "'H87'")]
    [InlineData("quantity_base", "1")]
    [InlineData("warehouse_id", "gen_random_uuid()")]
    [InlineData("lot_id", "gen_random_uuid()")]
    [InlineData("stock_status", "'Available'")]
    [InlineData("to_stock_status", "'Blocked'")]
    [InlineData("entered_unit_cost", "0")]
    [InlineData("unit_cost", "0")]
    [InlineData("cost_amount", "0")]
    public async Task H1_5_D_75_D_80_the_database_refuses_each_item_field_on_an_account_line(string column, string value)
    {
        (Guid debit, Guid credit) = await _data.AccountsAsync();
        Guid id = await _data.DraftAsync("db-item-field", Pair(debit, credit));

        Npgsql.PostgresException refused = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => _db.ExecuteAsMigratorAsync($"UPDATE kernel.document_line SET {column} = {value} WHERE document_id = '{id}' AND line_number = 1", Ct));

        Assert.Equal(("23514", "ck_document_line_account_line_item_fields"), (refused.SqlState, refused.ConstraintName));
    }

    private async Task<string> AccountAsync(Guid account) => (string)(await _host.ScalarAsync("SELECT status || '|' || version FROM kernel.account WHERE id = @id", Ct, ("id", account)))!;

    /// <summary>An account of a chart SE01 does not use.</summary>
    private async Task<(Guid Id, CommandReply Reply)> ForeignAccountAsync()
    {
        Guid chart = await _data.OtherChartAsync();
        return await AccountTestData.CreateAccountAsync(_host, "5710", chart: chart, cancellationToken: Ct);
    }
}
