using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Themis.FixtureModule.Contracts;
using Themis.Integration.Tests.MasterData;
using Themis.Integration.Tests.Organisation;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Identity;
using Themis.Kernel.Organisation;
using Themis.Kernel.Posting;
using static Themis.Integration.Tests.Posting.ReversalTestData;

namespace Themis.Integration.Tests.Posting;

/// <summary>
/// INVENTORY_ADJUSTMENT.REVERSE end to end through the pipeline (milestone 2 step 9; SC-02, D-56, D-74): the opposite entries at
/// the copied or the computed cost, their links and accounts, every guard with its rule and code, idempotency and versions, the
/// order of the lines, the posting profile rules after a reversal, and every invariant query after each command. The races are in
/// <see cref="ReversalRaceTests"/>.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class InventoryAdjustmentReversalTests : IAsyncLifetime
{
    private const string February = "2026-02-10";
    private static readonly Guid Se01 = Milestone1OrganisationFixture.CompanyId;
    private static readonly Guid Inventory1460 = Milestone1GeneralLedgerFixture.InventoryAccountId;
    private static readonly Guid TestAdj = Milestone1GeneralLedgerFixture.AdjustmentAccountId;

    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;
    private ReversalTestData _data = null!;
    private SoftClosedPosters _posters = null!;

    public InventoryAdjustmentReversalTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private PostingFailureSwitch Failures => _host.Services.GetRequiredService<PostingFailureSwitch>();

    public async ValueTask InitializeAsync()
    {
        await _db.TruncateAsync(Ct);
        _host = await PipelineTestHost.StartAsync(_db);
        _data = new ReversalTestData(_db, _host, Ct);
        _posters = await SoftClosedPosters.CreateAsync(_db, Ct);
    }

    public async ValueTask DisposeAsync()
    {
        Failures.Failure = FixtureFailure.None;
        await _host.DisposeAsync();
        await _db.TruncateAsync(CancellationToken.None);
        await _posters.DisposeAsync();
    }

    // ---- SC-02 -----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task SC_02_D_56_D_74_R_LED_01_R_PP_03_REVERSE_of_an_inbound_and_an_outbound_line_writes_the_opposite_entries_on_the_original_accounts_and_leaves_the_original_as_it_was()
    {
        Guid bolt = await _data.ItemAsync("SC02-BOLT");
        Guid nut = await _data.ItemAsync("SC02-NUT");
        await _data.PostedAsync("sc02-stock", Line(1, bolt, "10", "2.00"), Line(2, nut, "10", "1.25"));
        Guid id = await _data.PostedAsync("sc02", Line(1, bolt, "10", "3.00"), Line(2, nut, "-4"));
        JsonNode posted = (await _host.GetAsync(Read(id), cancellationToken: Ct)).Json!;
        IReadOnlyList<StoredEntry> originals = await _data.EntriesAsync(id);
        IReadOnlyList<StoredJournal> originalJournal = await _data.JournalAsync(id, reversing: false);
        long nextJournal = await _data.NextJournalNumberAsync();
        const string adjustmentCounter = "SELECT next_number FROM kernel.number_series WHERE document_type = 'INVENTORY_ADJUSTMENT' AND company_id = @company";
        object? nextAdjustment = await _host.ScalarAsync(adjustmentCounter, Ct, ("company", Se01));

        CommandReply reply = await _data.ReverseAsync(id, "sc02", reason: "  Counted the wrong bin  ");

        Assert.True(reply.Status == 200, reply.Body);
        Assert.Equal("\"3\"", reply.ETag);

        // The view: the status, the four new fields (the reason trimmed) and the version; every other field, the document number, the original posting and the lines, as before (P9-5, P9-6).
        JsonNode view = reply.Json!;
        Assert.Equal(("Reversed", Reason, July, 3L), (Text(view, "status"), Text(view, "reason"), Text(view, "reversalPostingDate"), view["version"]!.GetValue<long>()));
        Assert.Equal(Milestone1IdentityFixture.ClerkId, view["reversedBy"]!.GetValue<Guid>());
        Assert.NotNull(view["reversedAt"]);
        foreach (string changed in new[] { "status", "reason", "reversalPostingDate", "reversedBy", "reversedAt", "version" })
        {
            view[changed] = null;
            posted[changed] = null;
        }

        Assert.Equal(posted.ToJsonString(), view.ToJsonString());
        Assert.NotNull(Text(view, "documentNumber"));
        Assert.Equal(nextAdjustment, await _host.ScalarAsync(adjustmentCounter, Ct, ("company", Se01)));

        // The entries: the nut comes back at its original amount, the bolt goes out at the moving average of 2.50, not at its 3.00 (P9-6).
        IReadOnlyList<StoredEntry> entries = await _data.EntriesAsync(id);
        Assert.Equal(originals, entries.Take(2));
        Guid journal = (Guid)(await _host.ScalarAsync("SELECT id FROM kernel.journal_entry WHERE source_document_id = @id AND reversal_of_entry_id IS NOT NULL", Ct, ("id", id)))!;
        StoredEntry boltOut = entries[2];
        StoredEntry nutIn = entries[3];
        Assert.Equal(4, entries.Count);
        Assert.Equal((1, bolt, "AdjustmentOut", -10m, -25.00m, 2.5m), (boltOut.LineNumber, boltOut.Item, boltOut.MovementType, boltOut.Quantity, boltOut.Cost, boltOut.UnitCost));
        Assert.Equal((2, nut, "AdjustmentIn", 4m, 5.00m, 1.25m), (nutIn.LineNumber, nutIn.Item, nutIn.MovementType, nutIn.Quantity, nutIn.Cost, nutIn.UnitCost));
        Assert.Equal((originals[0].Id, originals[1].Id), (boltOut.ReversalOf, nutIn.ReversalOf));
        Assert.All([boltOut, nutIn], entry => Assert.Equal((July, LifecycleTestData.June, journal), (entry.PostingDate, entry.DocumentDate, entry.JournalEntryId)));

        // The one reversing journal entry: linked, dated and described; the accounts and rules of the original lines with the opposite sign, the debit first, in the order the lines were worked (P9-3).
        Assert.Equal(1L, await _host.ScalarAsync(
            "SELECT count(*) FROM kernel.journal_entry r JOIN kernel.journal_entry o ON o.id = r.reversal_of_entry_id WHERE r.id = @id AND o.source_document_id = r.source_document_id AND o.reversal_of_entry_id IS NULL AND r.posting_date = '2026-07-15' AND r.document_date = '2026-06-15' AND r.fiscal_period_id = @period AND r.description = @description",
            Ct, ("id", journal), ("period", Milestone1OrganisationFixture.PeriodId(7)), ("description", $"Reversal of inventory adjustment {Text(view, "documentNumber")}")));
        IReadOnlyList<StoredJournal> reversing = await _data.JournalAsync(id, reversing: true);
        Assert.Equal(
            [(1, 2, Inventory1460, "INVENTORY", 5.00m), (2, 2, TestAdj, "INVENTORY_ADJUSTMENT", -5.00m), (3, 1, TestAdj, "INVENTORY_ADJUSTMENT", 25.00m), (4, 1, Inventory1460, "INVENTORY", -25.00m)],
            reversing.Select(line => (line.LineNumber, line.DocumentLine, line.AccountId, line.Role, line.Amount)));
        Assert.All(reversing, line => Assert.Equal(line.Amount, line.TxnAmount));
        Assert.All(reversing, line => Assert.Equal(originalJournal.Single(o => o.DocumentLine == line.DocumentLine && o.Role == line.Role).RuleId, line.RuleId));
        Assert.Equal(originalJournal, await _data.JournalAsync(id, reversing: false));
        Assert.Equal(nextJournal + 1, await _data.NextJournalNumberAsync());

        // The caches: the difference of 5.00 between the bolt's own cost and the average stays in stock value (D-56).
        Assert.Equal((10m, 25.00m, 2.5m), await _data.CostStateAsync(bolt));
        Assert.Equal((10m, 12.50m, 1.25m), await _data.CostStateAsync(nut));

        // P9-8, D-51: one audit event, the document row's, with the reason; none for the lines or the ledger rows. D-44: one event with the header changes and no lines.
        const string audit = "FROM kernel.audit_event WHERE command_name = 'INVENTORY_ADJUSTMENT.REVERSE'";
        Assert.Equal(1L, await _host.ScalarAsync($"SELECT count(*) {audit}", Ct));
        Assert.Equal(id, await _host.ScalarAsync($"SELECT entity_id {audit} AND entity_type = 'Document'", Ct));
        Assert.Equal($"Posted|Reversed|{Reason}|{July}", await _host.ScalarAsync($"SELECT concat_ws('|', changes->'status'->>'before', changes->'status'->>'after', changes->'reason'->>'after', changes->'reversalPostingDate'->>'after') {audit}", Ct));
        Assert.Equal("reason,reversalPostingDate,reversedAt,reversedBy,status,version", await _host.ScalarAsync($"SELECT string_agg(field, ',' ORDER BY field COLLATE \"C\") FROM (SELECT jsonb_object_keys(changes) AS field {audit}) fields", Ct));
        const string outbox = "FROM kernel.outbox_event WHERE event_type = 'INVENTORY_ADJUSTMENT_REVERSED'";
        Assert.Equal(1L, await _host.ScalarAsync($"SELECT count(*) {outbox} AND aggregate_id = @id", Ct, ("id", id)));
        Assert.Equal($"Reversed|3|0|{Reason}", await _host.ScalarAsync($"SELECT concat_ws('|', payload->>'status', payload->>'version', jsonb_array_length(payload->'lines'), payload->'changes'->'reason'->>'after') {outbox}", Ct));
        // D-51: the audit event, both kinds of ledger row and the outbox row carry the command's id.
        Assert.Equal(1L, await _host.ScalarAsync($"SELECT count(DISTINCT command_id) FROM (SELECT command_id {audit} UNION ALL SELECT command_id FROM kernel.journal_entry WHERE reversal_of_entry_id IS NOT NULL UNION ALL SELECT command_id FROM kernel.inventory_entry WHERE reversal_of_entry_id IS NOT NULL) ids", Ct));

        CommandReply read = await _host.GetAsync(Read(id), cancellationToken: Ct);
        Assert.Equal(("Reversed", "\"3\""), (Text(read.Json!, "status"), read.ETag));
        await _data.AssertInvariantsAsync();
    }

    // ---- P9-4: the guards ------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("Draft", 1)]
    [InlineData("Discarded", 2)]
    [InlineData("Reversed", 3)]
    public async Task R_DOC_01_D_74_a_Draft_a_Discarded_and_a_Reversed_adjustment_are_refused_with_transition_not_allowed(string status, long version)
    {
        Guid item = await _data.ItemAsync("ST-" + status.ToUpperInvariant());
        Guid id = await _data.DraftAsync("st", [Line(1, item, "10", "1.00")]);
        if (status == "Discarded")
        {
            Assert.Equal(200, (await _host.PostAsync($"{LifecycleTestData.Adjustments}/{id}/discard", null, "st-discard", ifMatch: "\"1\"", cancellationToken: Ct)).Status);
        }
        else if (status == "Reversed")
        {
            Assert.Equal(200, (await _data.MasterData.PostAsync(id, "st-post")).Status);
            await _data.ReversedAsync(id, "st-first");
        }

        long entries = await _host.CountAsync("kernel.inventory_entry", Ct);

        CommandReply reply = await _data.ReverseAsync(id, "st", version: version);

        Assert.True(reply.Status == 422, reply.Body);
        Assert.Equal(("R-DOC-01", "transition_not_allowed"), (reply.RuleId, reply.Code));
        Assert.Equal($"{status}|{version}", await _host.ScalarAsync("SELECT status || '|' || version FROM kernel.document WHERE id = @id", Ct, ("id", id)));
        Assert.Equal(entries, await _host.CountAsync("kernel.inventory_entry", Ct));
        await _data.AssertInvariantsAsync();
    }

    [Fact]
    public async Task R_API_02_a_stale_If_Match_is_412_and_writes_nothing_an_unknown_id_is_404_and_R_API_01_a_replay_returns_the_same_view_and_reverses_once()
    {
        Guid item = await _data.ItemAsync("API");
        Guid id = await _data.PostedAsync("api", Line(1, item, "10", "1.00"));

        CommandReply stale = await _data.ReverseAsync(id, "api-stale", version: 1);
        CommandReply unknown = await _data.ReverseAsync(Guid.NewGuid(), "api-unknown");
        Assert.Equal((412, "version_stale"), (stale.Status, stale.Code));
        Assert.Equal((404, "inventory_adjustment_not_found"), (unknown.Status, unknown.Code));
        await _data.AssertNotReversedAsync(id);

        CommandReply first = await _data.ReversedAsync(id, "api");
        CommandReply replay = await _data.ReverseAsync(id, "api");

        Assert.Equal(200, replay.Status);
        Assert.True(replay.Replayed);
        Assert.False(first.Replayed);
        Assert.Equal((first.Body, first.ETag), (replay.Body, replay.ETag));
        Assert.Equal(2, (await _data.EntriesAsync(id)).Count);
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE event_type = 'INVENTORY_ADJUSTMENT_REVERSED'", Ct));
        await _data.AssertInvariantsAsync();
    }

    [Fact]
    public async Task P9_4_the_reason_holds_1_to_500_characters_after_trimming_and_R_LED_04_the_posting_date_is_given_and_not_before_the_original()
    {
        Guid item = await _data.ItemAsync("SHAPE");
        Guid id = await _data.PostedAsync("shape", Line(1, item, "10", "1.00"));

        CommandReply none = await _data.ReverseAsync(id, "shape-none", reason: null);
        CommandReply blank = await _data.ReverseAsync(id, "shape-blank", reason: "   ");
        CommandReply tooLong = await _data.ReverseAsync(id, "shape-long", reason: new string('r', 501));
        CommandReply noDate = await _data.ReverseAsync(id, "shape-date", postingDate: null);
        CommandReply before = await _data.ReverseAsync(id, "shape-before", postingDate: "2026-06-14");

        Assert.All([none, blank], reply => Assert.Equal((400, "reason_required"), (reply.Status, reply.Code)));
        Assert.Equal((400, "reason_too_long"), (tooLong.Status, tooLong.Code));
        Assert.Equal("reason", tooLong.Json!["errors"]![0]!["details"]!["field"]!.GetValue<string>());
        await _data.AssertRefusedAsync(noDate, id, "R-LED-04", "posting_date_required");
        await _data.AssertRefusedAsync(before, id, "R-LED-04", "reversal_date_before_original");

        // The original's own date is allowed, and 500 characters with blanks around them.
        CommandReply sameDay = await _data.ReverseAsync(id, "shape-ok", postingDate: LifecycleTestData.June, reason: " " + new string('r', 500) + " ");
        Assert.True(sameDay.Status == 200, sameDay.Body);
        Assert.Equal(500, Text(sameDay.Json!, "reason")!.Length);
        await _data.AssertInvariantsAsync();
    }

    [Fact]
    public async Task R_SEC_01_P9_9_a_user_without_INVENTORY_ADJUSTMENT_REVERSE_is_refused_with_403()
    {
        Guid item = await _data.ItemAsync("SEC");
        Guid id = await _data.PostedAsync("sec", Line(1, item, "10", "1.00"));

        CommandReply reply = await _data.ReverseAsync(id, "sec", subject: TestUsers.PreparerSubject);

        Assert.Equal((403, "R-SEC-01"), (reply.Status, reply.RuleId));
        await _data.AssertNotReversedAsync(id);
    }

    [Fact]
    public async Task R_LED_04_P6_1_the_period_of_the_reversal_date_must_exist_and_be_Open_whatever_the_period_of_the_original()
    {
        Guid item = await _data.ItemAsync("PERIOD");
        Guid id = await _data.PostedOnAsync("period", February, Line(1, item, "10", "1.00"));
        await _data.ClosePeriodAsync(2);

        await _data.AssertRefusedAsync(await _data.ReverseAsync(id, "period-closed", postingDate: "2026-02-20"), id, "R-LED-04", "fiscal_period_not_open");
        await _data.AssertRefusedAsync(await _data.ReverseAsync(id, "period-none", postingDate: "2027-01-10"), id, "R-LED-04", "fiscal_period_not_found");

        // The correction of a Closed period goes into an Open one (D-56), and I-06 holds at both dates.
        await _data.ReversedAsync(id, "period-open", "2026-03-05");
        await _data.AssertInvariantsAsync();
    }

    [Fact]
    public async Task R_LED_04_P6_8_P9_9_a_SoftClosed_period_takes_a_reversal_only_with_POST_SOFT_CLOSED_in_the_documents_own_company()
    {
        Guid other = await _data.MasterData.SecondCompanyAsync();
        string elsewhere = await _posters.AddPosterAsync(other, Ct);
        string permitted = await _posters.AddPosterAsync(Se01, Ct);
        Guid item = await _data.ItemAsync("SOFT");
        Guid id = await _data.PostedOnAsync("soft", February, Line(1, item, "10", "1.00"));
        Assert.Equal(200, (await _data.PeriodAsync(2, "soft-close", 1)).Status);

        await _data.AssertRefusedAsync(await _data.ReverseAsync(id, "soft-clerk", postingDate: "2026-02-20"), id, "R-LED-04", "fiscal_period_soft_closed");
        await _data.AssertRefusedAsync(await _data.ReverseAsync(id, "soft-elsewhere", postingDate: "2026-02-20", subject: elsewhere), id, "R-LED-04", "fiscal_period_soft_closed");
        CommandReply reply = await _data.ReverseAsync(id, "soft-permitted", postingDate: "2026-02-20", subject: permitted);

        Assert.True(reply.Status == 200, reply.Body);
        await _data.AssertInvariantsAsync();
    }

    [Theory]
    [InlineData("item_company", "Blocked", null)]
    [InlineData("warehouse", "Blocked", null)]
    [InlineData("account", "Blocked", null)]
    [InlineData("company", "Inactive", "company_not_active")]
    [InlineData("item_company", "Inactive", "item_not_active")]
    [InlineData("warehouse", "Inactive", "warehouse_not_active")]
    [InlineData("account", "Inactive", "account_inactive")]
    public async Task D_56_P9_4_a_Blocked_item_warehouse_or_account_takes_a_reversal_and_an_Inactive_one_or_an_Inactive_company_refuses_it(string table, string status, string? code)
    {
        Guid warehouse = await _data.MasterData.WarehouseAsync("W2");
        (Guid item, Guid row) = await _data.MasterData.ItemAsync("STATUS");
        Guid plain = await _data.ItemAsync("STATUS-PLAIN");
        Guid id = await _data.PostedAsync("status", Line(1, plain, "5", "1.00"), Line(2, item, "10", "1.00", warehouse));
        Guid target = table switch { "item_company" => row, "warehouse" => warehouse, "account" => TestAdj, _ => Se01 };
        // The commands refuse to deactivate master data with stock or an account a rule names, so the status is set as test data (docs/development/test-seams.md).
        await _db.ExecuteAsMigratorAsync($"UPDATE kernel.{table} SET status = '{status}' WHERE id = '{target}'", Ct);

        CommandReply reply = await _data.ReverseAsync(id, "status");

        switch (code)
        {
            case null:
                Assert.True(reply.Status == 200, reply.Body);
                await _data.AssertInvariantsAsync();
                break;
            case "account_inactive":
                // R-PP-03: the message names the role, the account, the line and the original rule.
                await _data.AssertRefusedAsync(reply, id, "R-PP-03", code, line: 1);
                Assert.Contains("INVENTORY_ADJUSTMENT", reply.Body, StringComparison.Ordinal);
                Assert.Contains(TestAdj.ToString(), reply.Body, StringComparison.Ordinal);
                Assert.Contains((await _data.JournalAsync(id, reversing: false)).First(line => line.AccountId == TestAdj).RuleId.ToString(), reply.Body, StringComparison.Ordinal);
                break;
            default:
                await _data.AssertRefusedAsync(reply, id, "R-DOC-01", code, line: table == "company" ? null : 2);
                break;
        }
    }

    [Fact]
    public async Task R_INV_03_R_INV_04_stock_already_used_or_reserved_refuses_the_reversal_naming_the_line_and_nothing_is_written()
    {
        Guid item = await _data.ItemAsync("USED");
        Guid id = await _data.PostedAsync("used", Line(1, item, "10", "1.00"));
        await _db.ExecuteAsMigratorAsync($"UPDATE kernel.stock_balance SET reserved_base = 1 WHERE item_id = '{item}'", Ct);
        await _data.AssertRefusedAsync(await _data.ReverseAsync(id, "used-reserved"), id, "R-INV-03", "stock_insufficient", line: 1);

        await _db.ExecuteAsMigratorAsync($"UPDATE kernel.stock_balance SET reserved_base = 0 WHERE item_id = '{item}'", Ct);
        Guid use = await _data.PostedAsync("used-out", Line(1, item, "-1"));
        await _data.AssertRefusedAsync(await _data.ReverseAsync(id, "used-out"), id, "R-INV-03", "stock_insufficient", line: 1);

        // Reversing the later document first makes the earlier one reversible.
        await _data.ReversedAsync(use, "used-back");
        await _data.ReversedAsync(id, "used-ok");
        Assert.Equal((0m, 0m), ((await _data.CostStateAsync(item)).Quantity, (await _data.CostStateAsync(item)).Value));
        await _data.AssertInvariantsAsync();
    }

    [Fact]
    public async Task R_DOC_08_P9_5_a_reversal_in_a_fiscal_year_without_a_JOURNAL_ENTRY_series_is_refused_and_D_52_one_without_a_cost_needs_none()
    {
        await AccountTestData.InsertFiscalYearAsync(_db, Se01, 2027, closedPeriods: 0, Ct);
        Guid item = await _data.ItemAsync("SERIES");
        Guid free = await _data.ItemAsync("SERIES-FREE");
        Guid costed = await _data.PostedAsync("series", Line(1, item, "10", "1.00"));
        Guid zero = await _data.PostedAsync("series-free", Line(1, free, "10", "0"));

        await _data.AssertRefusedAsync(await _data.ReverseAsync(costed, "series", postingDate: "2027-01-15"), costed, "R-DOC-08", "number_series_missing");
        await _data.ReversedAsync(zero, "series-free", "2027-01-15");

        Assert.Null((await _data.EntriesAsync(zero))[1].JournalEntryId);
        Assert.Empty(await _data.JournalAsync(zero, reversing: true));
        await _data.AssertInvariantsAsync();
    }

    [Fact]
    public async Task R_DOC_01_RR_83_P9_13_a_22003_from_the_reversals_writes_and_an_arithmetic_overflow_of_a_posting_are_422_amount_out_of_range()
    {
        Guid item = await _data.ItemAsync("RANGE");
        await _data.PostedAsync("range-in", Line(1, item, "1", "9000000000000000"));
        Guid use = await _data.PostedAsync("range-out", Line(1, item, "-1"));
        await _data.PostedAsync("range-again", Line(1, item, "1", "9000000000000000"));

        // The value would become 1.8 x 10^16, beyond the cost state's numeric(20,4): the database's 22003.
        await _data.AssertRefusedAsync(await _data.ReverseAsync(use, "range"), use, "R-DOC-01", "amount_out_of_range");

        // 9 x 10^13 pieces at the stock's 9 x 10^15 each leaves the decimal range itself, before any statement is written (a 500 until P9-13).
        Guid other = await _data.ItemAsync("RANGE-POST");
        await _data.PostedAsync("range-one", Line(1, other, "1", "9000000000000000"));
        Guid draft = await _data.DraftAsync("range-post", [Line(1, other, "90000000000000")]);
        CommandReply posted = await _data.MasterData.PostAsync(draft, "range-post");
        Assert.Equal(422, posted.Status);
        Assert.Equal(("R-DOC-01", "amount_out_of_range"), (posted.RuleId, posted.Code));
        await _data.MasterData.AssertNothingPostedAsync(draft);
        await _data.AssertInvariantsAsync();
    }

    [Fact]
    public async Task P9_13_R_INV_05_a_large_item_posts_and_reverses_where_only_the_product_on_the_way_leaves_the_decimal_range()
    {
        // 4 x 10^13 of 9 x 10^13 pieces worth 9 x 10^15: the product of 3.6 x 10^29 does not fit a decimal, the cost of 4 x 10^15 does.
        Guid item = await _data.ItemAsync("LARGE");
        Guid stock = await _data.PostedAsync("large-in", Line(1, item, "90000000000000", "100"));
        Guid use = await _data.PostedAsync("large-out", Line(1, item, "-40000000000000"));
        Assert.Equal(-4_000_000_000_000_000m, Assert.Single(await _data.EntriesAsync(use)).Cost);

        await _data.ReversedAsync(use, "large-out");
        await _data.PostedAsync("large-more", Line(1, item, "10000000", "100"));
        await _data.ReversedAsync(stock, "large-in");

        Assert.Equal((10_000_000m, 1_000_000_000m, 100m), await _data.CostStateAsync(item));
        await _data.AssertInvariantsAsync();
    }

    // ---- P9-2 ------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task R_PP_03_P9_2_a_costed_reversal_line_whose_original_wrote_no_journal_lines_refuses_the_whole_reversal_naming_the_line()
    {
        Guid item = await _data.ItemAsync("PP03");
        Guid other = await _data.ItemAsync("PP03-OTHER");
        // The same document brings in 10 for nothing and 10 at 2.00: taking the free 10 out again costs 10.00.
        Guid same = await _data.PostedAsync("pp03-same", Line(1, other, "1", "1.00"), Line(2, item, "10", "0"), Line(3, item, "10", "2.00"));
        await _data.AssertRefusedAsync(await _data.ReverseAsync(same, "pp03-same"), same, "R-PP-03", "reversal_without_original_accounts", line: 2);

        // The same between two documents.
        Guid late = await _data.ItemAsync("PP03-LATE");
        Guid free = await _data.PostedAsync("pp03-free", Line(1, late, "10", "0"));
        Guid costed = await _data.PostedAsync("pp03-costed", Line(1, late, "10", "2.00"));
        await _data.AssertRefusedAsync(await _data.ReverseAsync(free, "pp03-free"), free, "R-PP-03", "reversal_without_original_accounts", line: 1);
        Assert.Equal("Posted", await _data.MasterData.StatusAsync("document", costed));
    }

    // ---- P9-6, R-INV-07: the amounts --------------------------------------------------------------------------------

    [Fact]
    public async Task P9_6_D_56_an_outbound_original_comes_back_at_its_exact_amount_where_unit_cost_times_quantity_rounds_to_another()
    {
        Guid item = await _data.ItemAsync("EXACT");
        await _data.PostedAsync("exact-in", Line(1, item, "300000000", "0.01"), Line(2, item, "600000000", "0"));
        Guid id = await _data.PostedAsync("exact-out", Line(1, item, "-300000000"));
        StoredEntry original = Assert.Single(await _data.EntriesAsync(id));
        Assert.Equal((-1_000_000.00m, 0.0033333333m), (original.Cost, original.UnitCost));
        Assert.NotEqual(1_000_000.00m, decimal.Round(original.UnitCost * 300_000_000m, 2, MidpointRounding.AwayFromZero));

        await _data.ReversedAsync(id, "exact");

        Assert.Equal(1_000_000.00m, (await _data.EntriesAsync(id))[1].Cost);
        Assert.Equal((900_000_000m, 3_000_000.00m, 0.0033333333m), await _data.CostStateAsync(item));
        await _data.AssertInvariantsAsync();
    }

    /// <summary>
    /// Stock received at no cost, or at one that rounds to 0.00, leaves at cost 0. Negating that stored 0 gives a decimal negative zero,
    /// which the costing refused as a negative amount, so the reversal answered 500 until milestone 2 step 10.
    /// </summary>
    [Theory]
    [InlineData("0")]
    [InlineData("0.001")]
    public async Task P9_6_I_08_an_outbound_original_with_cost_0_comes_back_at_cost_0_without_journal_lines(string enteredUnitCost)
    {
        Guid item = await _data.ItemAsync("FREE");
        await _data.PostedAsync("free-in", Line(1, item, "10", enteredUnitCost));
        Guid id = await _data.PostedAsync("free-out", Line(1, item, "-1"));
        Assert.Equal(0m, Assert.Single(await _data.EntriesAsync(id)).Cost);
        long nextNumber = await _data.NextJournalNumberAsync();
        decimal value = (await _data.CostStateAsync(item)).Value;

        await _data.ReversedAsync(id, "free");

        IReadOnlyList<StoredEntry> entries = await _data.EntriesAsync(id);
        Assert.Equal(2, entries.Count);
        Assert.Equal(("AdjustmentIn", 1m, 0m, 0m, (Guid?)null, (Guid?)entries[0].Id), (entries[1].MovementType, entries[1].Quantity, entries[1].Cost, entries[1].UnitCost, entries[1].JournalEntryId, entries[1].ReversalOf));
        Assert.Empty(await _data.JournalAsync(id, reversing: true));
        Assert.Equal(nextNumber, await _data.NextJournalNumberAsync());
        Assert.Equal((10m, value), ((await _data.CostStateAsync(item)).Quantity, (await _data.CostStateAsync(item)).Value));
        await _data.AssertInvariantsAsync();
    }

    [Fact]
    public async Task R_INV_07_a_reversal_that_empties_the_item_takes_its_full_value_and_one_that_empties_only_one_of_two_warehouses_takes_its_share()
    {
        Guid second = await _data.MasterData.WarehouseAsync("W2");
        Guid item = await _data.ItemAsync("EMPTY");
        Guid first = await _data.PostedAsync("empty-main", Line(1, item, "3", "1.00"));
        Guid other = await _data.PostedAsync("empty-second", Line(1, item, "3", "1.01", second));

        // 3 of 6 at a value of 6.03: 3.015, rounded to 3.02, though the original cost 3.00 and the main warehouse is empty after it.
        await _data.ReversedAsync(first, "empty-main");
        Assert.Equal((0m, 3m), (await _data.OnHandAsync(item), await _data.OnHandAsync(item, second)));
        Assert.Equal((3m, 3.01m), ((await _data.CostStateAsync(item)).Quantity, (await _data.CostStateAsync(item)).Value));
        await _data.AssertInvariantsAsync();

        // The rest leaves with the whole remaining value, 3.01 against an original of 3.03.
        await _data.ReversedAsync(other, "empty-second");
        Assert.Equal(-3.01m, (await _data.EntriesAsync(other))[1].Cost);
        Assert.Equal((0m, 0m), ((await _data.CostStateAsync(item)).Quantity, (await _data.CostStateAsync(item)).Value));
        await _data.AssertInvariantsAsync();
    }

    [Fact]
    public async Task I_08_D_52_a_reversal_writes_journal_lines_only_for_its_costed_lines_and_no_journal_entry_when_none_has_a_cost_though_the_original_had_one()
    {
        Guid thin = await _data.ItemAsync("THIN");
        Guid solid = await _data.ItemAsync("SOLID");
        // One piece at 0.01 diluted by 9 free ones: taking it out again costs 0.001, rounded to 0.
        Guid alone = await _data.PostedAsync("thin", Line(1, thin, "1", "0.01"));
        await _data.PostedAsync("thin-free", Line(1, thin, "9", "0"));
        long next = await _data.NextJournalNumberAsync();
        await _data.ReversedAsync(alone, "thin");
        Assert.Single(await _data.JournalAsync(alone, reversing: false), line => line.Role == "INVENTORY");
        Assert.Empty(await _data.JournalAsync(alone, reversing: true));
        Assert.Equal((0m, (Guid?)null), ((await _data.EntriesAsync(alone))[1].Cost, (await _data.EntriesAsync(alone))[1].JournalEntryId));
        Assert.Equal(next, await _data.NextJournalNumberAsync());
        await _data.AssertInvariantsAsync();

        // The same line beside a costed one: one journal entry with the two lines of the costed one.
        Guid both = await _data.PostedAsync("both", Line(1, thin, "1", "0.02"), Line(2, solid, "2", "5.00"));
        await _data.PostedAsync("both-free", Line(1, thin, "90", "0"));
        await _data.ReversedAsync(both, "both");
        Assert.Equal([(2, 10.00m), (2, -10.00m)], (await _data.JournalAsync(both, reversing: true)).Select(line => (line.DocumentLine, line.Amount)));
        IReadOnlyList<StoredEntry> entries = await _data.EntriesAsync(both);
        Assert.Null(entries[2].JournalEntryId);
        Assert.NotNull(entries[3].JournalEntryId);
        await _data.AssertInvariantsAsync();
    }

    // ---- P9-3 ------------------------------------------------------------------------------------------------------

    [Fact]
    public async Task R_INV_09_P9_3_a_document_that_added_and_then_removed_and_one_that_removed_and_then_added_the_same_stock_both_reverse_the_second_also_after_stock_was_used()
    {
        Guid added = await _data.ItemAsync("ADD-REMOVE");
        Guid addRemove = await _data.PostedAsync("add-remove", Line(1, added, "10", "2.00"), Line(2, added, "-10"));
        await _data.ReversedAsync(addRemove, "add-remove");
        Assert.Equal((0m, 0m), ((await _data.CostStateAsync(added)).Quantity, (await _data.CostStateAsync(added)).Value));

        Guid swapped = await _data.ItemAsync("REMOVE-ADD");
        await _data.PostedAsync("remove-stock", Line(1, swapped, "5", "2.00"));
        Guid removeAdd = await _data.PostedAsync("remove-add", Line(1, swapped, "-5"), Line(2, swapped, "5", "3.00"));
        await _data.PostedAsync("remove-use", Line(1, swapped, "-3"));

        // 2 on hand worth 6.00: the 5 come back at 10.00, then 5 of 7 go out at 16.00 x 5 / 7 = 11.43.
        await _data.ReversedAsync(removeAdd, "remove-add");

        Assert.Equal([10.00m, -11.43m], (await _data.EntriesAsync(removeAdd)).Skip(2).Select(entry => entry.Cost));
        Assert.Equal((2m, 4.57m, 2.285m), await _data.CostStateAsync(swapped));
        await _data.AssertInvariantsAsync();
    }

    // ---- P9-10 -----------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("END")]
    [InlineData("UPDATE")]
    [InlineData("CREATE")]
    public async Task R_MD_02_D_74_P9_10_a_reversal_dated_after_a_rule_change_does_not_stop_it_and_a_later_reversal_reuses_the_ended_rule(string change)
    {
        (Guid account, _) = await AccountTestData.CreateAccountAsync(_host, "4991", cancellationToken: Ct);
        (Guid successor, _) = await AccountTestData.CreateAccountAsync(_host, "4992", cancellationToken: Ct);
        string group = await _data.MasterData.GroupAsync("p910");
        (_, Guid general) = await _data.MasterData.StockedRulesAsync(Se01, group, "p910");
        Guid rule = change == "CREATE" ? general : await _data.RuleAsync(account, "2026-01-01", group, "CountDifference", "p910-own");
        Guid item = await _data.ItemAsync("P910", group);
        Guid first = await _data.PostedAsync("p910-a", Line(1, item, "10", "1.00"));
        Guid second = await _data.PostedAsync("p910-b", Line(1, item, "10", "1.00"));
        await _data.ReversedAsync(first, "p910-a", "2026-09-10");
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.journal_line l JOIN kernel.journal_entry e ON e.id = l.journal_entry_id WHERE l.posting_rule_id = @id AND e.posting_date = '2026-09-10'", Ct, ("id", rule)));

        Task<CommandReply> ChangeAsync(string date, string key) => change switch
        {
            "END" => _data.EndRuleAsync(rule, date, key),
            "UPDATE" => _host.PostAsync($"/v1/kernel/posting-profile-rules/{rule}/update", new { accountId = successor, effectiveFrom = date }, key, ifMatch: "\"1\"", cancellationToken: Ct),
            _ => _data.CreateRuleAsync(successor, date, group, "CountDifference", key),
        };

        // The original of 15 June still counts; the reversal of 10 September does not.
        CommandReply tooEarly = await ChangeAsync("2026-06-01", "p910-early");
        CommandReply changed = await ChangeAsync("2026-07-01", "p910-change");

        Assert.Equal((422, "R-MD-02", "posting_rule_used_after_date"), (tooEarly.Status, tooEarly.RuleId, tooEarly.Code));
        Assert.True(changed.Status == 200, changed.Body);

        // R-PP-03: a reversal after the change still posts to the original's account and rule, never to what the date resolves now.
        await _data.ReversedAsync(second, "p910-b", "2026-09-11");
        IReadOnlyList<StoredJournal> original = await _data.JournalAsync(second, reversing: false);
        Assert.Equal(rule, original.Single(line => line.Role == "INVENTORY_ADJUSTMENT").RuleId);
        Assert.Equal(original.Select(line => (line.AccountId, line.RuleId)).Order(), (await _data.JournalAsync(second, reversing: true)).Select(line => (line.AccountId, line.RuleId)).Order());
        await _data.AssertInvariantsAsync();
    }

    // ---- I-06, I-09, R-LED-05 --------------------------------------------------------------------------------------

    [Fact]
    public async Task I_06_R_LED_08_CLOSE_of_the_originals_period_passes_when_its_reversal_lies_in_a_later_period()
    {
        Guid item = await _data.ItemAsync("CLOSE");
        await _data.PostedOnAsync("close-stock", February, Line(1, item, "10", "4.00"));
        Guid id = await _data.PostedOnAsync("close", February, Line(1, item, "10", "2.00"));
        await _data.ReversedAsync(id, "close", "2026-03-15");

        // CLOSE compares the INVENTORY balance with the entries' cost at the end of the period (I-06): 60.00 in February, 30.00 in March.
        await _data.ClosePeriodAsync(2);
        await _data.ClosePeriodAsync(3);
        Assert.Equal((10m, 30.00m, 3m), await _data.CostStateAsync(item));
        await _data.AssertInvariantsAsync();
    }

    [Fact]
    public async Task I_09_R_DOC_07_P9_5_a_reversal_in_another_fiscal_year_takes_its_number_from_that_years_series_and_both_stay_gapless()
    {
        CommandReply year = await _host.PostAsync("/v1/kernel/fiscal-years", new { companyId = Se01, code = "2027" }, "i09-2027", cancellationToken: Ct);
        Assert.True(year.Status == 200, year.Body);
        Guid item = await _data.ItemAsync("YEARS");
        Guid id = await _data.PostedOnAsync("years", "2026-12-20", Line(1, item, "10", "1.00"));
        await _data.ReversedAsync(id, "years", "2027-01-10");
        await _data.PostedOnAsync("years-after", "2026-12-21", Line(1, item, "10", "1.00"));

        Assert.Equal("JE2026-000001,JE2026-000002,JE2027-000001", await _host.ScalarAsync("SELECT string_agg(entry_number, ',' ORDER BY entry_number) FROM kernel.journal_entry", Ct));
        Assert.Equal("JE2027-000001", await _host.ScalarAsync("SELECT entry_number FROM kernel.journal_entry WHERE reversal_of_entry_id IS NOT NULL", Ct));
        await _data.AssertInvariantsAsync();
    }

    [Fact]
    public async Task R_LED_05_a_failure_after_the_reversals_ledger_writes_leaves_nothing_behind_and_the_retry_reverses_with_the_number_it_gave_back()
    {
        Guid item = await _data.ItemAsync("ROLLBACK");
        Guid id = await _data.PostedAsync("rollback", Line(1, item, "10", "1.00"));
        long next = await _data.NextJournalNumberAsync();

        Failures.Failure = FixtureFailure.ThrowAfterWrite;
        CommandReply failed;
        try
        {
            failed = await _data.ReverseAsync(id, "rollback");
        }
        finally
        {
            Failures.Failure = FixtureFailure.None;
        }

        Assert.Equal(500, failed.Status);
        await _data.AssertNotReversedAsync(id);
        Assert.Equal((10m, 10.00m, 1m), await _data.CostStateAsync(item));
        Assert.Equal(next, await _data.NextJournalNumberAsync());
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.idempotency_record WHERE key = 'reverse-rollback'", Ct));

        CommandReply retry = await _data.ReversedAsync(id, "rollback");
        Assert.False(retry.Replayed);
        Assert.Equal(next + 1, await _data.NextJournalNumberAsync());
        await _data.AssertInvariantsAsync();
    }

    private static string Read(Guid id) => $"/v1/kernel/companies/{Se01}/inventory-adjustments/{id}";

    private static string? Text(JsonNode node, string field) => node[field]?.GetValue<string>();
}
