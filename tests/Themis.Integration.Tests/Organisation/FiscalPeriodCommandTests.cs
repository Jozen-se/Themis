using CsCheck;
using Npgsql;
using Themis.Integration.Tests.Invariants;
using Themis.Integration.Tests.Pipeline;
using Themis.Integration.Tests.Posting;
using Themis.Integration.Tests.RowLevelSecurity;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Organisation;
using Themis.Kernel.Posting;

namespace Themis.Integration.Tests.Organisation;

/// <summary>
/// The fiscal period commands end to end (milestone 2 step 6 brief, Build item 5 and Tests; P6-1, P6-9, P6-10, P6-11, P6-13):
/// SOFT_CLOSE with its R-PP-05 guard and no order guard, REOPEN with its reason, CLOSE with the earlier-periods guard, the bounded
/// I-06 guard and the I-07 step, the final Closed state (R-PER-01), the lock order of class 1 and class 1b through the period
/// seam (R-LED-08), and the pipeline conventions (R-SEC-01, R-API-01, R-API-02, R-AUD-01). The fixture's SE01 has fiscal year 2026
/// with period 1 Closed and periods 2 to 12 Open. Races with postings are in their own class.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class FiscalPeriodCommandTests : IAsyncLifetime
{
    private const string Periods = "/v1/kernel/fiscal-periods";
    private const string Adjustments = "/v1/kernel/inventory-adjustments";
    private const string LockNotAvailable = "55P03";

    private static readonly Guid Se01 = Milestone1OrganisationFixture.CompanyId;
    private static readonly Guid Warehouse = Milestone1OrganisationFixture.WarehouseId;
    private static readonly Guid Inventory = Milestone1GeneralLedgerFixture.InventoryAccountId;
    private static readonly Guid Adjustment = Milestone1GeneralLedgerFixture.AdjustmentAccountId;
    private static readonly string SystemUser = WellKnownUsers.System.Value.ToString();
    private static readonly string Audit = $"now(), '{SystemUser}', now(), '{SystemUser}'";

    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;
    private OrganisationTestUsers _users = null!;
    private int _sequence;

    public FiscalPeriodCommandTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static Guid Period(int number) => Milestone1OrganisationFixture.PeriodId(number);

    public async ValueTask InitializeAsync()
    {
        await _db.TruncateAsync(Ct);
        _host = await PipelineTestHost.StartAsync(_db);
        _users = new OrganisationTestUsers(_db);
    }

    public async ValueTask DisposeAsync()
    {
        await _db.TruncateAsync(CancellationToken.None);
        await _users.DisposeAsync();
        await _host.DisposeAsync();
    }

    // ---- SOFT_CLOSE (R-PP-05, P6-10) ------------------------------------------------------------------------------------

    [Fact]
    public async Task R_PP_05_D_71_P6_3_SOFT_CLOSE_is_rejected_on_a_posting_profile_gap_listing_it_and_accepted_once_the_profile_is_complete()
    {
        // TRADE_GOODS is active for a Stocked item, so its INVENTORY rule is counted; without it the profile has a gap.
        await CreateStockedItemAsync();
        CommandReply rejected;
        await using (await IncompleteProfileSeam.WithoutRulesAsync(_db, Ct, Milestone1GeneralLedgerFixture.InventoryRuleId))
        {
            rejected = await SoftCloseAsync(Period(2), "sc-gap", "\"1\"");
        }

        Assert.True(rejected.Status == 422, rejected.Body);
        Assert.Equal(("R-PP-05", "posting_profile_incomplete"), (rejected.RuleId, rejected.Code));
        Assert.Contains("role INVENTORY", rejected.Body, StringComparison.Ordinal);
        Assert.Contains("TRADE_GOODS", rejected.Body, StringComparison.Ordinal);
        Assert.Equal(("Open", 1L), await StatusAsync(Period(2)));
        Assert.Equal(0L, await EventCountAsync("FISCAL_PERIOD_SOFT_CLOSED"));

        // The fixture's rules are back: the same command on the same version is accepted.
        CommandReply accepted = await SoftCloseAsync(Period(2), "sc-complete", "\"1\"");
        Assert.True(accepted.Status == 200, accepted.Body);
        Assert.Equal(("SoftClosed", 2L), await StatusAsync(Period(2)));
    }

    [Fact]
    public async Task P6_10_R_LED_04_SOFT_CLOSE_of_a_later_period_while_an_earlier_one_is_Open_is_accepted_and_a_posting_there_then_needs_POST_SOFT_CLOSED()
    {
        Guid item = await CreateStockedItemAsync();

        // No order guard (P6-10): period 6 is soft-closed while periods 2 to 5 are Open.
        CommandReply reply = await SoftCloseAsync(Period(6), "sc-later", "\"1\"");

        Assert.True(reply.Status == 200, reply.Body);
        Assert.Equal("\"2\"", reply.ETag);
        Assert.Equal((Period(6), "SoftClosed", 2L, 6), (reply.Json!["id"]!.GetValue<Guid>(), reply.Json["status"]!.GetValue<string>(), reply.Json["version"]!.GetValue<long>(), reply.Json["periodNumber"]!.GetValue<int>()));
        Assert.Equal(("Open", 1L), await StatusAsync(Period(2)));

        // R-LED-04: the clerk holds no FISCAL_PERIOD.POST_SOFT_CLOSED, so a posting dated in the SoftClosed period is refused.
        CommandReply posting = await PostAdjustmentAsync("sc-later-post", item, "2026-06-15");
        Assert.True(posting.Status == 422, posting.Body);
        Assert.Equal(("R-LED-04", "fiscal_period_soft_closed"), (posting.RuleId, posting.Code));
    }

    // ---- CLOSE (P6-9) ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task R_DOC_01_P6_9_CLOSE_is_rejected_while_an_earlier_period_of_the_same_year_is_not_Closed()
    {
        Assert.Equal(200, (await SoftCloseAsync(Period(3), "close-order-sc", "\"1\"")).Status);

        CommandReply reply = await CloseAsync(Period(3), "close-order", "\"2\"");

        Assert.True(reply.Status == 422, reply.Body);
        Assert.Equal(("R-DOC-01", "fiscal_period_earlier_not_closed"), (reply.RuleId, reply.Code));
        Assert.Contains("period 2 starting 2026-02-01 in Open", reply.Body, StringComparison.Ordinal);
        Assert.Equal(Period(2).ToString(), reply.Json!["errors"]![0]!["details"]!["periodIds"]!.GetValue<string>());
        Assert.Equal(("SoftClosed", 2L), await StatusAsync(Period(3)));
        Assert.Equal(0L, await EventCountAsync("FISCAL_PERIOD_CLOSED"));
    }

    [Fact]
    public async Task R_DOC_01_P6_9_CLOSE_is_rejected_while_a_period_of_an_earlier_year_is_not_Closed_and_accepted_once_it_is()
    {
        // An earlier year, planted as test data: period 1 Closed, period 2 (December 2025) SoftClosed.
        Guid year = Guid.NewGuid();
        Guid closed = Guid.NewGuid();
        Guid december = Guid.NewGuid();
        await ExecuteAsMigratorAsync(
            $"INSERT INTO kernel.fiscal_year (id, company_id, code, start_date, end_date, status, created_at, created_by, updated_at, updated_by) VALUES ('{year}', '{Se01}', 'T2025', '2025-01-01', '2025-12-31', 'Open', {Audit}); " +
            $"INSERT INTO kernel.fiscal_period (id, fiscal_year_id, company_id, period_number, start_date, end_date, status, created_at, created_by, updated_at, updated_by) VALUES ('{closed}', '{year}', '{Se01}', 1, '2025-01-01', '2025-11-30', 'Closed', {Audit}); " +
            $"INSERT INTO kernel.fiscal_period (id, fiscal_year_id, company_id, period_number, start_date, end_date, status, created_at, created_by, updated_at, updated_by) VALUES ('{december}', '{year}', '{Se01}', 2, '2025-12-01', '2025-12-31', 'SoftClosed', {Audit})");
        Assert.Equal(200, (await SoftCloseAsync(Period(2), "close-year-sc", "\"1\"")).Status);

        CommandReply rejected = await CloseAsync(Period(2), "close-year-1", "\"2\"");

        Assert.True(rejected.Status == 422, rejected.Body);
        Assert.Equal(("R-DOC-01", "fiscal_period_earlier_not_closed"), (rejected.RuleId, rejected.Code));
        Assert.Contains("period 2 starting 2025-12-01 in SoftClosed", rejected.Body, StringComparison.Ordinal);
        Assert.Equal(december.ToString(), rejected.Json!["errors"]![0]!["details"]!["periodIds"]!.GetValue<string>());

        CommandReply decemberClosed = await CloseAsync(december, "close-year-dec", "\"1\"");
        CommandReply accepted = await CloseAsync(Period(2), "close-year-2", "\"2\"");

        Assert.True(decemberClosed.Status == 200, decemberClosed.Body);
        Assert.True(accepted.Status == 200, accepted.Body);
        Assert.Equal(("Closed", 3L), await StatusAsync(Period(2)));
    }

    [Fact]
    public async Task I_06_R_DOC_01_P6_9_CLOSE_is_rejected_on_an_I_06_difference_up_to_the_period_end_planted_as_the_kernel_role_naming_the_first_failing_date()
    {
        Guid item = await CreateStockedItemAsync();
        CommandReply posted = await PostAdjustmentAsync("i06-post", item, "2026-02-05");
        Assert.True(posted.Status == 200, posted.Body);
        Guid document = posted.Json!["id"]!.GetValue<Guid>();

        // Two INVENTORY lines without an entry cost behind them: 7.00 on 10 February and 1.00 on 20 February; the first failing date is the 10th.
        await PlantInventoryLineAsync(document, "2026-02-20", "1.00");
        await PlantInventoryLineAsync(document, "2026-02-10", "7.00");
        Assert.Equal(200, (await SoftCloseAsync(Period(2), "i06-sc", "\"1\"")).Status);

        CommandReply reply = await CloseAsync(Period(2), "i06-close", "\"2\"");

        Assert.True(reply.Status == 422, reply.Body);
        Assert.Equal(("R-DOC-01", "reconciliation_failed"), (reply.RuleId, reply.Code));
        Assert.Contains("I-06 fails first at posting date 2026-02-10", reply.Body, StringComparison.Ordinal);
        Assert.Equal(("I-06", "2026-02-10", "7.0000"), (Detail(reply, "invariant"), Detail(reply, "date"), Detail(reply, "difference")));
        Assert.Equal(("SoftClosed", 2L), await StatusAsync(Period(2)));
        Assert.Equal(0L, await EventCountAsync("FISCAL_PERIOD_CLOSED"));
    }

    [Fact]
    public async Task I_06_I_07_R_PER_01_R_AUD_01_P6_9_CLOSE_of_a_SoftClosed_period_with_every_earlier_period_Closed_and_a_reconciled_ledger_up_to_its_end_is_accepted_and_final()
    {
        Guid item = await CreateStockedItemAsync();
        CommandReply posted = await PostAdjustmentAsync("close-ok-post", item, "2026-02-05");
        Assert.True(posted.Status == 200, posted.Body);
        // A difference after the period's end is outside the bounded check: I-06 holds at every posting date up to 2026-02-28.
        await PlantInventoryLineAsync(posted.Json!["id"]!.GetValue<Guid>(), "2026-03-02", "3.00");
        Assert.Equal(200, (await SoftCloseAsync(Period(2), "close-ok-sc", "\"1\"")).Status);

        // I-07 checks nothing until receivables exist (P6-9), so the earlier-periods guard and I-06 decide.
        CommandReply reply = await CloseAsync(Period(2), "close-ok", "\"2\"");

        Assert.True(reply.Status == 200, reply.Body);
        Assert.Equal("\"3\"", reply.ETag);
        Assert.Equal(("Closed", 3L), (reply.Json!["status"]!.GetValue<string>(), reply.Json["version"]!.GetValue<long>()));
        Assert.Equal(("Closed", 3L), await StatusAsync(Period(2)));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.audit_event WHERE command_name = 'FISCAL_PERIOD.CLOSE' AND entity_type = 'FiscalPeriod'", Ct));
        Assert.Equal(("SoftClosed", "Closed"), await StatusChangeAsync("FISCAL_PERIOD.CLOSE"));
        Assert.Equal(("FISCAL_PERIOD_CLOSED", "FISCAL_PERIOD", Period(2), (Guid?)Se01, "FISCAL_PERIOD.CLOSE"), await OrganisationBodies.EnvelopeAsync(_host, "FISCAL_PERIOD_CLOSED", Ct));
        Assert.Equal("Closed", await _host.ScalarAsync("SELECT payload->>'status' FROM kernel.outbox_event WHERE event_type = 'FISCAL_PERIOD_CLOSED'", Ct));

        // Final (R-PER-01): a posting dated in it is refused, and so is reopening it.
        CommandReply posting = await PostAdjustmentAsync("close-ok-after", item, "2026-02-25");
        CommandReply reopen = await ReopenAsync(Period(2), "close-ok-reopen", "\"3\"", "Late invoice");
        Assert.Equal(("R-LED-04", "fiscal_period_not_open"), (posting.RuleId, posting.Code));
        Assert.Equal(("R-DOC-01", "transition_not_allowed"), (reopen.RuleId, reopen.Code));
    }

    [Fact]
    public async Task I_06_P6_9_the_bounded_I_06_guard_agrees_with_db_invariants_I_06_sql_at_every_end_date_on_generated_ledger_data()
    {
        // Real postings through the pipeline in several months, as the property runs make them, then random planted INVENTORY lines and
        // entry costs (each a possible I-06 difference) inside a rolled-back transaction, one savepoint per sample.
        Guid item = await CreateStockedItemAsync();
        foreach ((string date, int n) in new[] { ("2026-02-05", 1), ("2026-05-15", 2), ("2026-09-30", 3) })
        {
            CommandReply posted = await PostAdjustmentAsync($"agree-post-{n}", item, date);
            Assert.True(posted.Status == 200, posted.Body);
        }

        Guid document = (Guid)(await _host.ScalarAsync("SELECT id FROM kernel.document WHERE status = 'Posted' ORDER BY posting_date LIMIT 1", Ct))!;
        Guid line = (Guid)(await _host.ScalarAsync("SELECT id FROM kernel.document_line WHERE document_id = @id", Ct, ("id", document)))!;
        Guid entry = (Guid)(await _host.ScalarAsync("SELECT id FROM kernel.journal_entry WHERE source_document_id = @id", Ct, ("id", document)))!;
        string[] ends = [.. Enumerable.Range(1, 12).Select(month => new DateOnly(2026, month, 1).AddMonths(1).AddDays(-1).ToString("yyyy-MM-dd")), "2026-06-14", "2025-12-31"];

        Gen<(int Month, int Day, bool Ledger, int Cents)> plant = Gen.Select(Gen.Int[1, 12], Gen.Int[1, 28], Gen.Bool, Gen.Int[-900, 900].Where(cents => cents != 0));
        int samples = 0;
        int withDifference = 0;
        int agreeingEmpty = 0;

        // The test server's superuser with the cleanup seam's replica mode (docs/development/test-seams.md), only so that ledger rows of a
        // second company can be planted without its master data: the company bound of the guard is then exercised, not a no-op. Everything
        // is rolled back.
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_host.SuperuserConnectionString, Ct);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(Ct);
        await ExecuteAsync(connection, "SET LOCAL session_replication_role = replica");
        int otherCompanyRows = 0;
        await Check.SampleAsync(plant.List[0, 6], async planted =>
        {
            await ExecuteAsync(connection, "SAVEPOINT sample");
            // Another company's I-06 difference on a date the sample picks from its own plants (or 2026-06-14): never part of SE01's result.
            string otherDate = planted.Count > 0 ? new DateOnly(2026, planted[0].Month, planted[0].Day).ToString("yyyy-MM-dd") : "2026-06-14";
            await PlantOtherCompanyDifferenceAsync(connection, otherDate, "5.00");
            foreach ((int month, int day, bool ledger, int cents) in planted)
            {
                string date = new DateOnly(2026, month, day).ToString("yyyy-MM-dd");
                string amount = (cents / 100m).ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (ledger)
                {
                    Guid planted1 = Guid.NewGuid();
                    await ExecuteAsync(connection, JournalEntrySql(planted1, document, date, Period(month)));
                    await ExecuteAsync(connection, JournalLineSql(planted1, 1, Inventory, "INVENTORY", amount));
                    await ExecuteAsync(connection, JournalLineSql(planted1, 2, Adjustment, "INVENTORY_ADJUSTMENT", (-(cents / 100m)).ToString(System.Globalization.CultureInfo.InvariantCulture)));
                }
                else
                {
                    string quantity = cents > 0 ? "1" : "-1";
                    await ExecuteAsync(connection,
                        "INSERT INTO kernel.inventory_entry (id, company_id, item_id, warehouse_id, stock_status, movement_type, quantity_base, cost_amount, unit_cost, posting_date, document_date, source_line_id, journal_entry_id, command_id, recorded_at, recorded_by) " +
                        $"VALUES (gen_random_uuid(), '{Se01}', '{item}', '{Warehouse}', 'Available', 'AdjustmentIn', {quantity}, {amount}, 0, '{date}', '{date}', '{line}', '{entry}', gen_random_uuid(), now(), '{SystemUser}')");
                }
            }

            List<I06Row> all = await I06RowsAsync(connection, InvariantQueries.Sql("I-06"), null, null);
            otherCompanyRows += all.Count(row => row.CompanyId == OtherCompany);
            foreach (string end in ends)
            {
                DateOnly limit = DateOnly.Parse(end, System.Globalization.CultureInfo.InvariantCulture);
                // P6-9: per company, the bounded guard returns exactly the rows of I-06.sql for that company up to the end date.
                foreach (Guid company in new[] { Se01, OtherCompany })
                {
                    List<I06Row> expected = [.. all.Where(row => row.CompanyId == company && row.PostingDate <= limit)];
                    List<I06Row> bounded = await I06RowsAsync(connection, FiscalPeriodReconciliation.BoundedI06Sql, company, limit);
                    Assert.Equal(expected, bounded);
                    agreeingEmpty += company == Se01 && expected.Count == 0 ? 1 : 0;
                }
            }

            samples++;
            withDifference += all.Count > 0 ? 1 : 0;
            await ExecuteAsync(connection, "ROLLBACK TO SAVEPOINT sample");
        }, iter: 60, threads: 1);
        await transaction.RollbackAsync(Ct);

        // Not vacuous: samples with differences and end dates with none were both compared.
        Assert.True(samples >= 60, $"Only {samples} samples ran.");
        Assert.True(withDifference > 0, "No sample planted an I-06 difference.");
        Assert.True(agreeingEmpty > 0, "No end date without a difference was compared.");
        Assert.True(otherCompanyRows > 0, "No other company's I-06 difference was planted, so the company bound was not exercised.");
    }

    [Fact]
    public async Task I_06_R_DOC_01_P6_9_CLOSE_is_bounded_by_company_another_companys_I_06_difference_does_not_stop_it()
    {
        Guid item = await CreateStockedItemAsync();
        CommandReply posted = await PostAdjustmentAsync("i06-other-post", item, "2026-02-05");
        Assert.True(posted.Status == 200, posted.Body);
        Assert.Equal(200, (await SoftCloseAsync(Period(2), "i06-other-sc", "\"1\"")).Status);

        // Another company's ledger fails I-06 in February; SE01's reconciles. Planted committed through the cleanup seam and removed after.
        await _db.CleanupAsync(OtherCompanyDifferenceSql("2026-02-10", "9.00"), Ct);
        try
        {
            CommandReply reply = await CloseAsync(Period(2), "i06-other-close", "\"2\"");

            Assert.True(reply.Status == 200, reply.Body);
            Assert.Equal(("Closed", 3L), await StatusAsync(Period(2)));
        }
        finally
        {
            await _db.CleanupAsync($"DELETE FROM kernel.journal_line WHERE company_id = '{OtherCompany}'; DELETE FROM kernel.journal_entry WHERE company_id = '{OtherCompany}';", Ct);
        }
    }

    // ---- R-PER-01 and wrong states (R-DOC-01) -----------------------------------------------------------------------

    [Fact]
    public async Task R_PER_01_R_DOC_01_a_Closed_period_accepts_no_SOFT_CLOSE_REOPEN_or_CLOSE_and_stays_as_it_was()
    {
        CommandReply softClose = await SoftCloseAsync(Period(1), "per-sc", "\"1\"");
        CommandReply reopen = await ReopenAsync(Period(1), "per-reopen", "\"1\"", "Correction");
        CommandReply close = await CloseAsync(Period(1), "per-close", "\"1\"");

        foreach (CommandReply reply in new[] { softClose, reopen, close })
        {
            Assert.True(reply.Status == 422, reply.Body);
            Assert.Equal(("R-DOC-01", "transition_not_allowed"), (reply.RuleId, reply.Code));
            Assert.Contains("a Closed period is final (R-PER-01)", reply.Body, StringComparison.Ordinal);
        }

        // The versioned update of class 1 rolled back with each rejection.
        Assert.Equal(("Closed", 1L), await StatusAsync(Period(1)));
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE aggregate_type = 'FISCAL_PERIOD'", Ct));
    }

    [Fact]
    public async Task R_DOC_01_R_PER_01_REOPEN_and_CLOSE_of_an_Open_period_and_SOFT_CLOSE_of_a_SoftClosed_one_are_422_transition_not_allowed()
    {
        CommandReply reopenOpen = await ReopenAsync(Period(4), "state-reopen", "\"1\"", "Not closed yet");
        CommandReply closeOpen = await CloseAsync(Period(4), "state-close", "\"1\"");
        Assert.Equal(200, (await SoftCloseAsync(Period(4), "state-sc", "\"1\"")).Status);
        CommandReply softCloseAgain = await SoftCloseAsync(Period(4), "state-sc-again", "\"2\"");

        foreach (CommandReply reply in new[] { reopenOpen, closeOpen, softCloseAgain })
        {
            Assert.True(reply.Status == 422, reply.Body);
            Assert.Equal(("R-DOC-01", "transition_not_allowed"), (reply.RuleId, reply.Code));
        }

        Assert.Equal(("SoftClosed", 2L), await StatusAsync(Period(4)));
    }

    // ---- REOPEN (P6-10) -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task P6_10_P6_12_R_SEC_01_R_SEC_02_R_AUD_01_REOPEN_needs_FISCAL_PERIOD_REOPEN_and_a_reason_kept_in_the_audit_changes_and_the_FISCAL_PERIOD_REOPENED_event()
    {
        Assert.Equal(200, (await SoftCloseAsync(Period(5), "reopen-sc", "\"1\"")).Status);

        CommandReply clerk = await ReopenAsync(Period(5), "reopen-clerk", "\"2\"", "Late invoice", TestUsers.ClerkSubject);
        CommandReply reply = await ReopenAsync(Period(5), "reopen", "\"2\"", "  Late supplier invoice  ");

        Assert.True(clerk.Status == 403, clerk.Body);
        Assert.Equal(("R-SEC-01", "permission_missing"), (clerk.RuleId, clerk.Code));
        Assert.True(reply.Status == 200, reply.Body);
        Assert.Equal("\"3\"", reply.ETag);
        Assert.Equal(("Open", 3L), await StatusAsync(Period(5)));

        const string audit = "FROM kernel.audit_event WHERE command_name = 'FISCAL_PERIOD.REOPEN' AND entity_type = 'FiscalPeriod'";
        Assert.Equal(1L, await _host.ScalarAsync($"SELECT count(*) {audit}", Ct));
        Assert.Equal("Late supplier invoice", await _host.ScalarAsync($"SELECT changes->'reason'->>'after' {audit}", Ct));
        Assert.Equal(("SoftClosed", "Open"), await StatusChangeAsync("FISCAL_PERIOD.REOPEN"));
        Assert.Equal(("FISCAL_PERIOD_REOPENED", "FISCAL_PERIOD", Period(5), (Guid?)Se01, "FISCAL_PERIOD.REOPEN"), await OrganisationBodies.EnvelopeAsync(_host, "FISCAL_PERIOD_REOPENED", Ct));
        Assert.Equal("Late supplier invoice", await _host.ScalarAsync("SELECT payload->>'reason' FROM kernel.outbox_event WHERE event_type = 'FISCAL_PERIOD_REOPENED'", Ct));
        Assert.Equal("Open", await _host.ScalarAsync("SELECT payload->>'status' FROM kernel.outbox_event WHERE event_type = 'FISCAL_PERIOD_REOPENED'", Ct));

        // R-SEC-02 (P6-12): FISCAL_PERIOD.REOPEN is a real, Sensitive permission, and since milestone 2 step 11 (P11-2) so is the other side of its pair, MANUAL_JOURNAL.POST.
        Assert.Equal("Sensitive", await _host.ScalarAsync("SELECT risk_level FROM kernel.permission WHERE code = 'FISCAL_PERIOD.REOPEN'", Ct));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.sod_conflict WHERE permission_a = 'FISCAL_PERIOD.REOPEN' AND permission_b = 'MANUAL_JOURNAL.POST'", Ct));
        Assert.Equal("Sensitive", await _host.ScalarAsync("SELECT risk_level FROM kernel.permission WHERE code = 'MANUAL_JOURNAL.POST'", Ct));
    }

    [Fact]
    public async Task P6_10_R_API_03_REOPEN_with_no_reason_an_empty_reason_or_one_over_500_characters_is_400_before_the_transaction_and_500_characters_are_accepted()
    {
        Assert.Equal(200, (await SoftCloseAsync(Period(7), "reason-sc", "\"1\"")).Status);

        CommandReply missing = await _host.PostAsync(Route(Period(7), "reopen"), new { }, "reason-missing", ifMatch: "\"2\"", cancellationToken: Ct);
        CommandReply blank = await ReopenAsync(Period(7), "reason-blank", "\"2\"", "   ");
        CommandReply tooLong = await ReopenAsync(Period(7), "reason-long", "\"2\"", new string('x', 501));

        foreach ((CommandReply reply, string code) in new[] { (missing, "reason_required"), (blank, "reason_required"), (tooLong, "reason_too_long") })
        {
            Assert.True(reply.Status == 400, reply.Body);
            Assert.Equal(code, reply.Code);
            Assert.Null(reply.RuleId);
            Assert.Equal("reason", reply.Json!["errors"]![0]!["details"]!["field"]!.GetValue<string>());
        }

        // RR-51: the shape checks run before the transaction and are never stored as a key's result.
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.idempotency_record WHERE key IN ('reason-missing', 'reason-blank', 'reason-long')", Ct));
        Assert.Equal(("SoftClosed", 2L), await StatusAsync(Period(7)));

        CommandReply longest = await ReopenAsync(Period(7), "reason-500", "\"2\"", new string('y', 500));
        Assert.True(longest.Status == 200, longest.Body);
    }

    // ---- lock order (R-LED-08, P6-1, P6-13) -------------------------------------------------------------------------

    [Fact]
    public async Task R_LED_08_P6_1_P6_13_a_period_command_takes_class_1_by_a_versioned_update_a_foreign_key_check_passes_then_the_company_row_FOR_UPDATE_in_class_1b()
    {
        Dictionary<string, string> between = new(StringComparer.Ordinal);
        Dictionary<string, string> after = new(StringComparer.Ordinal);
        _host.FiscalPeriodSeam.BetweenLocks = async (verb, period, ct) => await ProbeAsync(between, verb, period, ct);
        _host.FiscalPeriodSeam.AfterLocks = async (verb, period, ct) => await ProbeAsync(after, verb, period, ct);

        Assert.Equal(200, (await SoftCloseAsync(Period(8), "lock-sc", "\"1\"")).Status);
        Assert.Equal(200, (await ReopenAsync(Period(8), "lock-reopen", "\"2\"", "Lock order")).Status);
        Assert.Equal(200, (await SoftCloseAsync(Period(2), "lock-sc-2", "\"1\"")).Status);
        Assert.Equal(200, (await CloseAsync(Period(2), "lock-close", "\"2\"")).Status);

        foreach (string verb in new[] { "SOFT_CLOSE", "REOPEN", "CLOSE" })
        {
            // Between the locks: the period row is held (its versioned update), a foreign key check's KEY SHARE passes it, and the
            // company row is still free.
            Assert.Equal("period FOR SHARE: 55P03; period FOR KEY SHARE: ok; company FOR SHARE: ok", between[verb]);
            // After both locks: the company row is held FOR UPDATE, so a posting's FOR SHARE waits; KEY SHARE on the period still passes.
            Assert.Equal("period FOR SHARE: 55P03; period FOR KEY SHARE: ok; company FOR SHARE: 55P03", after[verb]);
        }
    }

    // ---- pipeline conventions (R-SEC-01, R-API-01, R-API-02, R-AUD-01) ----------------------------------------------

    [Fact]
    public async Task R_SEC_01_each_period_command_is_403_without_its_permission_and_out_of_scope_for_an_administrator_of_another_company_only()
    {
        CommandReply company = await _host.PostAsync(OrganisationBodies.Companies, OrganisationBodies.Company("FPSEC", organisationNumber: TestPersonalData.OrganisationNumber("559911-0011"), vatNumber: TestPersonalData.VatNumber("SE559911001101")), "sec-company", cancellationToken: Ct);
        Assert.True(company.Status == 200, company.Body);
        string otherAdministrator = await _users.AddAdministratorAsync(company.Json!["id"]!.GetValue<Guid>(), site: null, Ct);

        (string Verb, object? Body)[] commands = [("soft-close", null), ("reopen", new { reason = "x" }), ("close", null)];
        int key = 0;
        foreach ((string verb, object? body) in commands)
        {
            CommandReply clerk = await _host.PostAsync(Route(Period(9), verb), body, $"sec-clerk-{key}", ifMatch: "\"1\"", subject: TestUsers.ClerkSubject, cancellationToken: Ct);
            CommandReply other = await _host.PostAsync(Route(Period(9), verb), body, $"sec-other-{key++}", ifMatch: "\"1\"", subject: otherAdministrator, cancellationToken: Ct);
            Assert.True(clerk.Status == 403 && clerk.Code == "permission_missing" && clerk.RuleId == "R-SEC-01", $"{verb}: {clerk.Body}");
            Assert.True(other.Status == 403 && other.Code == "out_of_scope", $"{verb}: {other.Body}");
        }

        Assert.Equal(("Open", 1L), await StatusAsync(Period(9)));
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.idempotency_record WHERE key LIKE 'sec-clerk-%' OR key LIKE 'sec-other-%'", Ct));
    }

    [Fact]
    public async Task R_API_02_R_LED_08_a_stale_If_Match_is_412_on_every_period_command_and_a_missing_period_is_404_fiscal_period_not_found()
    {
        Assert.Equal(200, (await SoftCloseAsync(Period(10), "api-sc", "\"1\"")).Status);

        CommandReply staleSoftClose = await SoftCloseAsync(Period(11), "api-stale-sc", "\"7\"");
        CommandReply staleReopen = await ReopenAsync(Period(10), "api-stale-reopen", "\"1\"", "Stale");
        CommandReply staleClose = await CloseAsync(Period(10), "api-stale-close", "\"1\"");
        Guid unknown = Guid.NewGuid();
        CommandReply missingSoftClose = await SoftCloseAsync(unknown, "api-missing-sc", "\"1\"");
        CommandReply missingReopen = await ReopenAsync(unknown, "api-missing-reopen", "\"1\"", "Missing");
        CommandReply missingClose = await CloseAsync(unknown, "api-missing-close", "\"1\"");

        foreach (CommandReply reply in new[] { staleSoftClose, staleReopen, staleClose })
        {
            Assert.True(reply.Status == 412, reply.Body);
            Assert.Equal(("R-API-02", "version_stale"), (reply.RuleId, reply.Code));
        }

        foreach (CommandReply reply in new[] { missingSoftClose, missingReopen, missingClose })
        {
            Assert.True(reply.Status == 404, reply.Body);
            Assert.Equal("fiscal_period_not_found", reply.Code);
        }

        Assert.Equal(("Open", 1L), await StatusAsync(Period(11)));
        Assert.Equal(("SoftClosed", 2L), await StatusAsync(Period(10)));
    }

    [Fact]
    public async Task R_API_01_a_repeated_idempotency_key_replays_the_SOFT_CLOSE_answer_without_a_second_change_or_event()
    {
        CommandReply first = await SoftCloseAsync(Period(12), "api-replay", "\"1\"");
        CommandReply second = await SoftCloseAsync(Period(12), "api-replay", "\"1\"");

        Assert.True(first.Status == 200, first.Body);
        Assert.False(first.Replayed);
        Assert.Equal(200, second.Status);
        Assert.True(second.Replayed);
        Assert.Equal(first.Body, second.Body);
        Assert.Equal(("SoftClosed", 2L), await StatusAsync(Period(12)));
        Assert.Equal(1L, await EventCountAsync("FISCAL_PERIOD_SOFT_CLOSED"));
    }

    [Fact]
    public async Task R_AUD_01_D_44_P6_11_SOFT_CLOSE_writes_one_audit_event_with_the_status_change_and_one_FISCAL_PERIOD_SOFT_CLOSED_event_in_its_company()
    {
        CommandReply reply = await SoftCloseAsync(Period(3), "aud-sc", "\"1\"");

        Assert.True(reply.Status == 200, reply.Body);
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.audit_event WHERE command_name = 'FISCAL_PERIOD.SOFT_CLOSE' AND entity_type = 'FiscalPeriod' AND entity_id = @id", Ct, ("id", Period(3))));
        Assert.Equal(("Open", "SoftClosed"), await StatusChangeAsync("FISCAL_PERIOD.SOFT_CLOSE"));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE aggregate_type = 'FISCAL_PERIOD'", Ct));
        Assert.Equal(("FISCAL_PERIOD_SOFT_CLOSED", "FISCAL_PERIOD", Period(3), (Guid?)Se01, "FISCAL_PERIOD.SOFT_CLOSE"), await OrganisationBodies.EnvelopeAsync(_host, "FISCAL_PERIOD_SOFT_CLOSED", Ct));
        Assert.Equal(("SoftClosed", "2026-03-01", "2026-03-31"), (
            (string?)await _host.ScalarAsync("SELECT payload->>'status' FROM kernel.outbox_event WHERE event_type = 'FISCAL_PERIOD_SOFT_CLOSED'", Ct),
            (string?)await _host.ScalarAsync("SELECT payload->>'startDate' FROM kernel.outbox_event WHERE event_type = 'FISCAL_PERIOD_SOFT_CLOSED'", Ct),
            (string?)await _host.ScalarAsync("SELECT payload->>'endDate' FROM kernel.outbox_event WHERE event_type = 'FISCAL_PERIOD_SOFT_CLOSED'", Ct)));
    }

    // ---- helpers ----------------------------------------------------------------------------------------------------------

    private sealed record I06Row(Guid CompanyId, DateOnly PostingDate, decimal LedgerBalance, decimal InventoryCost, decimal Difference);

    private static string Route(Guid id, string verb) => $"{Periods}/{id}/{verb}";

    private Task<CommandReply> SoftCloseAsync(Guid id, string key, string ifMatch, string? subject = null) =>
        _host.PostAsync(Route(id, "soft-close"), null, key, ifMatch: ifMatch, subject: subject, cancellationToken: Ct);

    private Task<CommandReply> ReopenAsync(Guid id, string key, string ifMatch, string reason, string? subject = null) =>
        _host.PostAsync(Route(id, "reopen"), new { reason }, key, ifMatch: ifMatch, subject: subject, cancellationToken: Ct);

    private Task<CommandReply> CloseAsync(Guid id, string key, string ifMatch, string? subject = null) =>
        _host.PostAsync(Route(id, "close"), null, key, ifMatch: ifMatch, subject: subject, cancellationToken: Ct);

    private async Task<(string Status, long Version)> StatusAsync(Guid id) =>
        ((string)(await _host.ScalarAsync("SELECT status FROM kernel.fiscal_period WHERE id = @id", Ct, ("id", id)))!,
            (long)(await _host.ScalarAsync("SELECT version FROM kernel.fiscal_period WHERE id = @id", Ct, ("id", id)))!);

    private async Task<(string? Before, string? After)> StatusChangeAsync(string command) =>
        ((string?)await _host.ScalarAsync("SELECT changes->'status'->>'before' FROM kernel.audit_event WHERE command_name = @command AND entity_type = 'FiscalPeriod'", Ct, ("command", command)),
            (string?)await _host.ScalarAsync("SELECT changes->'status'->>'after' FROM kernel.audit_event WHERE command_name = @command AND entity_type = 'FiscalPeriod'", Ct, ("command", command)));

    private async Task<long> EventCountAsync(string eventType) =>
        (long)(await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE event_type = @type", Ct, ("type", eventType)))!;

    private static string Detail(CommandReply reply, string name) => reply.Json!["errors"]![0]!["details"]![name]!.GetValue<string>();

    private async Task<Guid> CreateStockedItemAsync()
    {
        string number = $"FP-ITEM-{++_sequence}";
        CommandReply reply = await _host.PostAsync("/v1/kernel/items", new { companyId = Se01, itemNumber = number, description = $"Item {number}", itemType = "Stocked", baseUnit = "H87", lotTracking = "None", itemPostingGroup = "TRADE_GOODS", taxClass = "Standard", costingMethod = "MovingAverage", salesAllowed = true, purchaseAllowed = true }, "item-" + number, subject: TestUsers.ClerkSubject, cancellationToken: Ct);
        Assert.True(reply.Status == 200, reply.Body);
        return reply.Json!["id"]!.GetValue<Guid>();
    }

    private async Task<CommandReply> PostAdjustmentAsync(string key, Guid item, string date)
    {
        object[] lines = [new { lineNumber = 1, itemId = item, quantity = "10", warehouseId = (Guid?)null, stockStatus = "Available", enteredUnitCost = "2.00" }];
        CommandReply draft = await _host.PostAsync(Adjustments, new { companyId = Se01, documentDate = date, reasonCode = "CountDifference", warehouseId = Warehouse, postingDate = date, lines }, key + "-create", subject: TestUsers.ClerkSubject, cancellationToken: Ct);
        Assert.True(draft.Status == 200, draft.Body);
        Guid id = draft.Json!["id"]!.GetValue<Guid>();
        return await _host.PostAsync($"{Adjustments}/{id}/post", null, key, ifMatch: "\"1\"", subject: TestUsers.ClerkSubject, cancellationToken: Ct);
    }

    /// <summary>
    /// An I-06 difference planted by a direct insert as the kernel role (step 6 brief, Tests): a balanced journal entry of the posted
    /// document with an INVENTORY line of <paramref name="amount"/> and no inventory entry cost behind it, committed.
    /// </summary>
    private async Task PlantInventoryLineAsync(Guid document, string date, string amount)
    {
        Guid entry = Guid.NewGuid();
        int month = int.Parse(date.AsSpan(5, 2), System.Globalization.CultureInfo.InvariantCulture);
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_host.SuperuserConnectionString, Ct);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(Ct);
        await ExecuteAsync(connection, TestCompanyContext.InstallationSql);
        await ExecuteAsync(connection, "SET LOCAL ROLE themis_kernel");
        await ExecuteAsync(connection, JournalEntrySql(entry, document, date, Period(month)));
        await ExecuteAsync(connection, JournalLineSql(entry, 1, Inventory, "INVENTORY", amount));
        await ExecuteAsync(connection, JournalLineSql(entry, 2, Adjustment, "INVENTORY_ADJUSTMENT", "-" + amount));
        await transaction.CommitAsync(Ct);
    }

    /// <summary>A company id with no rows of its own: its planted ledger rows exist only with foreign key triggers off (replica mode).</summary>
    private static readonly Guid OtherCompany = Guid.Parse("00000000-0000-7000-8000-00000000e606");

    /// <summary>A balanced journal entry of <see cref="OtherCompany"/> with an INVENTORY line of <paramref name="amount"/> and no entry cost behind it.</summary>
    private static string OtherCompanyDifferenceSql(string date, string amount)
    {
        Guid entry = Guid.NewGuid();
        return
            "INSERT INTO kernel.journal_entry (id, company_id, entry_number, fiscal_period_id, posting_date, document_date, source_document_id, command_id, description, recorded_at, recorded_by) " +
            $"VALUES ('{entry}', '{OtherCompany}', 'OTHER-{entry.ToString("N")[..12]}', gen_random_uuid(), '{date}', '{date}', gen_random_uuid(), gen_random_uuid(), 'Planted entry of another company', now(), '{SystemUser}'); " +
            "INSERT INTO kernel.journal_line (id, journal_entry_id, company_id, line_number, account_id, account_role, amount, txn_currency, txn_amount) " +
            $"VALUES (gen_random_uuid(), '{entry}', '{OtherCompany}', 1, '{Inventory}', 'INVENTORY', {amount}, 'SEK', {amount}), " +
            $"(gen_random_uuid(), '{entry}', '{OtherCompany}', 2, '{Adjustment}', 'INVENTORY_ADJUSTMENT', -{amount}, 'SEK', -{amount});";
    }

    private static Task PlantOtherCompanyDifferenceAsync(NpgsqlConnection connection, string date, string amount) =>
        ExecuteAsync(connection, OtherCompanyDifferenceSql(date, amount));

    private static string JournalEntrySql(Guid id, Guid document, string date, Guid period) =>
        "INSERT INTO kernel.journal_entry (id, company_id, entry_number, fiscal_period_id, posting_date, document_date, source_document_id, command_id, description, recorded_at, recorded_by) " +
        $"VALUES ('{id}', '{Se01}', 'PLANT-{id.ToString("N")[..12]}', '{period}', '{date}', '{date}', '{document}', gen_random_uuid(), 'Planted entry', now(), '{SystemUser}')";

    private static string JournalLineSql(Guid entry, int lineNumber, Guid account, string role, string amount) =>
        "INSERT INTO kernel.journal_line (id, journal_entry_id, company_id, line_number, account_id, account_role, amount, txn_currency, txn_amount) " +
        $"VALUES (gen_random_uuid(), '{entry}', '{Se01}', {lineNumber}, '{account}', '{role}', {amount}, 'SEK', {amount})";

    private async Task ExecuteAsMigratorAsync(string sql)
    {
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_db.ConnectionStringFor("themis_migrator"), Ct);
        await ExecuteAsync(connection, sql);
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using NpgsqlCommand command = new(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }

    /// <summary>Runs I-06.sql (no parameters) or its bounded form (a company and the end date) and reads the violating rows.</summary>
    private static async Task<List<I06Row>> I06RowsAsync(NpgsqlConnection connection, string sql, Guid? company, DateOnly? end)
    {
        await using NpgsqlCommand command = new(sql, connection);
        if (end is { } limit)
        {
            command.Parameters.AddWithValue("company", company!.Value);
            command.Parameters.AddWithValue("end", limit);
        }

        List<I06Row> rows = [];
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            rows.Add(new I06Row(reader.GetGuid(0), reader.GetFieldValue<DateOnly>(1), reader.GetDecimal(2), reader.GetDecimal(3), reader.GetDecimal(4)));
        }

        return rows;
    }

    /// <summary>
    /// From a second connection while the command waits at the seam: whether the period row admits FOR SHARE (no: class 1 holds it)
    /// and FOR KEY SHARE (yes: a posting's foreign key check passes), and whether the company row admits FOR SHARE (a posting's
    /// class 1b), each with NOWAIT so the probe never waits.
    /// </summary>
    private async Task ProbeAsync(Dictionary<string, string> results, string verb, Guid period, CancellationToken cancellationToken)
    {
        string periodShare = await TryLockAsync($"SELECT 1 FROM kernel.fiscal_period WHERE id = '{period}' FOR SHARE NOWAIT", cancellationToken);
        string periodKeyShare = await TryLockAsync($"SELECT 1 FROM kernel.fiscal_period WHERE id = '{period}' FOR KEY SHARE NOWAIT", cancellationToken);
        string companyShare = await TryLockAsync($"SELECT 1 FROM kernel.company WHERE id = '{Se01}' FOR SHARE NOWAIT", cancellationToken);
        results[verb] = $"period FOR SHARE: {periodShare}; period FOR KEY SHARE: {periodKeyShare}; company FOR SHARE: {companyShare}";
    }

    private async Task<string> TryLockAsync(string sql, CancellationToken cancellationToken)
    {
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_host.SuperuserConnectionString, cancellationToken);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
        try
        {
            await using NpgsqlCommand command = new(sql, connection, transaction);
            await command.ExecuteNonQueryAsync(cancellationToken);
            return "ok";
        }
        catch (PostgresException exception) when (exception.SqlState == LockNotAvailable)
        {
            return exception.SqlState;
        }
    }
}
