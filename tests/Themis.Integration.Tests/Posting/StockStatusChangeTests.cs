using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Themis.FixtureModule.Contracts;
using Themis.Integration.Tests.MasterData;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Identity;
using Themis.Kernel.Organisation;
using Themis.Kernel.Persistence.UnitOfWork;
using Themis.Kernel.Pipeline.Dispatch;
using Themis.Kernel.Pipeline.Http;
using Themis.Kernel.Primitives;
using static Themis.Integration.Tests.Posting.StatusChangeTestData;

namespace Themis.Integration.Tests.Posting;

/// <summary>
/// STOCK_STATUS_CHANGE end to end through the pipeline (milestone 2 step 10; R-INV-08, D-75): the draft, the two entries per line at
/// cost 0, the cost state and the general ledger left as they are, the reversal in descending line order, every guard with its
/// rule and code, idempotency and versions, the deactivation checks of P10-13, and every invariant query after the scenarios. The races are
/// in <see cref="StockStatusChangeRaceTests"/>.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class StockStatusChangeTests : IAsyncLifetime
{
    private const string February = "2026-02-10";
    private static readonly Guid Se01 = Milestone1OrganisationFixture.CompanyId;

    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;
    private StatusChangeTestData _data = null!;
    private SoftClosedPosters _posters = null!;

    public StockStatusChangeTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private PostingFailureSwitch Failures => _host.Services.GetRequiredService<PostingFailureSwitch>();

    public async ValueTask InitializeAsync()
    {
        await _db.TruncateAsync(Ct);
        _host = await PipelineTestHost.StartAsync(_db);
        _data = new StatusChangeTestData(_db, _host, Ct);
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
    public async Task R_INV_08_D_75_R_LED_05_POST_moves_stock_between_the_statuses_with_two_entries_at_cost_0_and_leaves_the_cost_state_and_the_general_ledger_as_they_were()
    {
        (Guid bolt, _) = await _data.StockedItemAsync("SC-BOLT");
        (Guid nut, _) = await _data.StockedItemAsync("SC-NUT");
        string boltState = await _data.CostStateRowAsync(bolt);
        string nutState = await _data.CostStateRowAsync(nut);
        long nextJournal = await _data.NextNumberAsync("JOURNAL_ENTRY");
        long nextAdjustment = await _data.NextNumberAsync("INVENTORY_ADJUSTMENT");
        long journalEntries = await _host.CountAsync("kernel.journal_entry", Ct);

        Guid id = await _data.DraftAsync("e2e", Move(1, bolt, "4"), Move(2, nut, "10"));
        CommandReply reply = await _data.PostAsync(id, "e2e");

        Assert.True(reply.Status == 200, reply.Body);
        Assert.Equal("\"2\"", reply.ETag);
        JsonNode view = reply.Json!;
        Assert.Equal(("Posted", "SSC-000001", "STOCK_STATUS_CHANGE", "SEK"), (Text(view, "status"), Text(view, "documentNumber"), Text(view, "documentType"), Text(view, "currency")));
        Assert.Equal(["0", "0"], view["lines"]!.AsArray().Select(line => Text(line!, "unitCost")));
        Assert.Equal(["0", "0"], view["lines"]!.AsArray().Select(line => Text(line!, "costAmount")));

        // P10-7: the two entries of each line, at cost 0, with the posting and the document date and no journal entry.
        IReadOnlyList<StatusEntry> entries = await _data.EntriesAsync(id);
        Assert.Equal(
            [(1, bolt, "Available", "StatusOut", -4m), (1, bolt, "Blocked", "StatusIn", 4m), (2, nut, "Available", "StatusOut", -10m), (2, nut, "Blocked", "StatusIn", 10m)],
            entries.Select(entry => (entry.LineNumber, entry.Item, entry.StockStatus, entry.MovementType, entry.Quantity)));
        Assert.All(entries, entry => Assert.Equal((0m, 0m, LifecycleTestData.June, "2026-06-14", (Guid?)null, (Guid?)null), (entry.Cost, entry.UnitCost, entry.PostingDate, entry.DocumentDate, entry.JournalEntryId, entry.ReversalOf)));
        Assert.Equal((6m, 4m), await _data.OnHandAsync(bolt));
        Assert.Equal((0m, 10m), await _data.OnHandAsync(nut));

        // The cost state row is not written at all, no journal entry exists and only the document's own series moved (D-52).
        Assert.Equal((boltState, nutState), (await _data.CostStateRowAsync(bolt), await _data.CostStateRowAsync(nut)));
        Assert.Equal(journalEntries, await _host.CountAsync("kernel.journal_entry", Ct));
        Assert.Equal((nextJournal, nextAdjustment, 2L), (await _data.NextNumberAsync("JOURNAL_ENTRY"), await _data.NextNumberAsync("INVENTORY_ADJUSTMENT"), await _data.NextNumberAsync("STOCK_STATUS_CHANGE")));

        // R-AUD-01, D-51: the document row and both lines, under the command's id; D-44: STOCK_STATUS_CHANGED once, with a change per line.
        const string audit = "FROM kernel.audit_event WHERE command_name = 'STOCK_STATUS_CHANGE.POST'";
        Assert.Equal("Document=1,DocumentLine=2", await _host.ScalarAsync($"SELECT string_agg(entity_type || '=' || n, ',' ORDER BY entity_type) FROM (SELECT entity_type, count(*) AS n {audit} GROUP BY entity_type) rows", Ct));
        Assert.Equal("costAmount,unitCost,version", await _host.ScalarAsync($"SELECT DISTINCT (SELECT string_agg(k, ',' ORDER BY k COLLATE \"C\") FROM jsonb_object_keys(changes) k) {audit} AND entity_type = 'DocumentLine'", Ct));
        const string outbox = "FROM kernel.outbox_event WHERE event_type = 'STOCK_STATUS_CHANGED'";
        Assert.Equal("STOCK_STATUS_CHANGE|Posted|2|2", await _host.ScalarAsync($"SELECT concat_ws('|', aggregate_type, payload->>'status', payload->>'version', jsonb_array_length(payload->'lines')) {outbox} AND aggregate_id = @id", Ct, ("id", id)));
        Assert.Equal(1L, await _host.ScalarAsync($"SELECT count(DISTINCT command_id) FROM (SELECT command_id {audit} UNION ALL SELECT command_id FROM kernel.inventory_entry WHERE movement_type IN ('StatusOut', 'StatusIn')) ids", Ct));

        CommandReply read = await _host.GetAsync(Read(id), cancellationToken: Ct);
        Assert.Equal((200, "\"2\""), (read.Status, read.ETag));
        // The reply carries the clock's 100 ns ticks and the column microseconds, as for the adjustment.
        view["postedAt"] = null;
        read.Json!["postedAt"] = null;
        Assert.Equal(view.ToJsonString(), read.Json!.ToJsonString());
        await _data.AssertInvariantsAsync();
    }

    [Fact]
    public async Task R_INV_08_D_75_stock_goes_to_Blocked_and_back_in_two_documents_and_in_one_and_its_value_never_moves()
    {
        (Guid item, _) = await _data.StockedItemAsync("SC-BACK");
        string state = await _data.CostStateRowAsync(item);

        await _data.PostedAsync("back-out", Move(1, item, "7"));
        Assert.Equal((3m, 7m), await _data.OnHandAsync(item));
        await _data.PostedAsync("back-in", Back(1, item, "7"));
        Assert.Equal((10m, 0m), await _data.OnHandAsync(item));

        // R-INV-09: line 2 needs what line 1 brings; the document posts in line number order, whatever order the request has.
        Guid both = await _data.PostedAsync("back-both", Back(2, item, "10"), Move(1, item, "10"));

        Assert.Equal((10m, 0m), await _data.OnHandAsync(item));
        Assert.Equal(["StatusOut", "StatusIn", "StatusOut", "StatusIn"], (await _data.EntriesAsync(both)).Select(entry => entry.MovementType));
        Assert.Equal("SSC-000003", await _host.ScalarAsync("SELECT document_number FROM kernel.document WHERE id = @id", Ct, ("id", both)));
        Assert.Equal(state, await _data.CostStateRowAsync(item));
        await _data.AssertInvariantsAsync();
    }

    [Fact]
    public async Task D_74_D_75_R_LED_01_R_INV_08_REVERSE_writes_two_linked_entries_per_line_at_cost_0_takes_no_number_and_leaves_the_lines_and_the_cost_state()
    {
        (Guid bolt, _) = await _data.StockedItemAsync("SCR-BOLT");
        (Guid nut, _) = await _data.StockedItemAsync("SCR-NUT");
        Guid id = await _data.PostedAsync("rev", Move(1, bolt, "4"), Move(2, nut, "10"));
        JsonNode posted = (await _host.GetAsync(Read(id), cancellationToken: Ct)).Json!;
        IReadOnlyList<StatusEntry> originals = await _data.EntriesAsync(id);
        string state = await _data.CostStateRowAsync(bolt);
        (long, long) numbers = (await _data.NextNumberAsync("JOURNAL_ENTRY"), await _data.NextNumberAsync("STOCK_STATUS_CHANGE"));

        CommandReply reply = await _data.ReverseAsync(id, "rev", reason: "  " + Reason + " ");

        Assert.True(reply.Status == 200, reply.Body);
        JsonNode view = reply.Json!;
        Assert.Equal(("Reversed", Reason, ReversalTestData.July, 3L), (Text(view, "status"), Text(view, "reason"), Text(view, "reversalPostingDate"), view["version"]!.GetValue<long>()));
        Assert.Equal(Milestone1IdentityFixture.ClerkId, view["reversedBy"]!.GetValue<Guid>());
        foreach (string changed in new[] { "status", "reason", "reversalPostingDate", "reversedBy", "reversedAt", "version" })
        {
            view[changed] = null;
            posted[changed] = null;
        }

        Assert.Equal(posted.ToJsonString(), view.ToJsonString());

        // P10-8: per line a StatusOut on the original to key that reverses the StatusIn, and a StatusIn on the from key that reverses the StatusOut.
        IReadOnlyList<StatusEntry> entries = await _data.EntriesAsync(id);
        Assert.Equal(originals, entries.Take(4));
        Assert.Equal(
            [
                (1, "Blocked", "StatusOut", -4m, originals[1].Id), (1, "Available", "StatusIn", 4m, originals[0].Id),
                (2, "Blocked", "StatusOut", -10m, originals[3].Id), (2, "Available", "StatusIn", 10m, originals[2].Id),
            ],
            entries.Skip(4).Select(entry => (entry.LineNumber, entry.StockStatus, entry.MovementType, entry.Quantity, entry.ReversalOf!.Value)));
        Assert.All(entries.Skip(4), entry => Assert.Equal((0m, 0m, ReversalTestData.July, "2026-06-14", (Guid?)null), (entry.Cost, entry.UnitCost, entry.PostingDate, entry.DocumentDate, entry.JournalEntryId)));
        Assert.Equal((10m, 0m), await _data.OnHandAsync(bolt));
        Assert.Equal((10m, 0m), await _data.OnHandAsync(nut));
        Assert.Equal(state, await _data.CostStateRowAsync(bolt));
        Assert.Equal(numbers, (await _data.NextNumberAsync("JOURNAL_ENTRY"), await _data.NextNumberAsync("STOCK_STATUS_CHANGE")));

        const string audit = "FROM kernel.audit_event WHERE command_name = 'STOCK_STATUS_CHANGE.REVERSE'";
        Assert.Equal("Document|reason,reversalPostingDate,reversedAt,reversedBy,status,version", await _host.ScalarAsync($"SELECT entity_type || '|' || (SELECT string_agg(k, ',' ORDER BY k COLLATE \"C\") FROM jsonb_object_keys(changes) k) {audit}", Ct));
        Assert.Equal(1L, await _host.ScalarAsync($"SELECT count(*) {audit}", Ct));
        Assert.Equal("Reversed|3|0", await _host.ScalarAsync("SELECT concat_ws('|', payload->>'status', payload->>'version', jsonb_array_length(payload->'lines')) FROM kernel.outbox_event WHERE event_type = 'STOCK_STATUS_CHANGE_REVERSED'", Ct));
        await _data.AssertInvariantsAsync();
    }

    [Fact]
    public async Task P10_8_D_75_a_document_that_moves_out_and_back_reverses_in_descending_line_order_and_is_refused_when_its_stock_left_a_key_in_between()
    {
        (Guid item, _) = await _data.StockedItemAsync("SC-DESC");
        Guid id = await _data.PostedAsync("desc", Move(1, item, "10"), Back(2, item, "10"));

        // Line 2 goes first, back to Blocked, and line 1 then finds the stock there; in ascending order line 1 would find Blocked empty.
        await _data.ReversedAsync(id, "desc");
        Assert.Equal((10m, 0m), await _data.OnHandAsync(item));

        // GD2-6: the net effect is nil, but line 2 takes its 10 from Available, where only 9 are left.
        Guid second = await _data.PostedAsync("desc-2", Move(1, item, "10"), Back(2, item, "10"));
        await _data.Adjustments.PostedAsync("desc-use", ReversalTestData.Line(1, item, "-1"));
        await _data.AssertRefusedAsync(await _data.ReverseAsync(second, "desc-2"), second, "R-INV-03", "stock_insufficient", line: 2);
        await _data.AssertInvariantsAsync();
    }

    // ---- P10-3: the draft ------------------------------------------------------------------------------------------

    [Fact]
    public async Task P10_3_D_75_R_DOC_02_a_draft_is_created_updated_as_a_whole_and_discarded_with_its_audit_and_events()
    {
        (Guid item, _) = await _data.StockedItemAsync("SC-DRAFT");
        CommandReply created = await _data.CreateAsync("draft", [new { lineNumber = 1, itemId = item, quantity = "3", toStockStatus = "Blocked", stockStatus = "Available" }, Move(2, item, "2", "Blocked", "Available")], postingDate: null, reasonCode: null, warehouse: LifecycleTestData.DefaultWarehouse);
        Guid id = Id(created);

        // The from status defaults to Available and the warehouse to the header's; reason code and posting date may wait until POST.
        JsonNode first = created.Json!["lines"]![0]!;
        Assert.Equal(("Available", "Blocked", LifecycleTestData.DefaultWarehouse), (Text(first, "stockStatus"), Text(first, "toStockStatus"), first["warehouseId"]!.GetValue<Guid>()));
        Assert.Equal((null, null, null), (Text(created.Json!, "reasonCode"), Text(created.Json!, "postingDate"), Text(first, "unitCost")));
        Assert.Equal("Document=1,DocumentLine=2,StockStatusChange=1", await AuditCountsAsync("CREATE"));
        Assert.Equal("Blocked", await _host.ScalarAsync("SELECT changes->'toStockStatus'->>'after' FROM kernel.audit_event WHERE entity_id = @id", Ct, ("id", first["id"]!.GetValue<Guid>())));

        // UPDATE carries the whole draft: line 1 changes its to status' counterpart, line 2 is left out and Cancelled, line 3 is new.
        CommandReply updated = await _host.PostAsync($"{Changes}/{id}/update", new { documentDate = "2026-06-15", reasonCode = "Release", postingDate = LifecycleTestData.June, lines = new[] { Back(1, item, "3"), Move(3, item, "1") } }, "sc-update", ifMatch: "\"1\"", subject: TestUsers.PreparerSubject, cancellationToken: Ct);
        Assert.True(updated.Status == 200, updated.Body);
        Assert.Equal([(1, "Blocked", "Available"), (3, "Available", "Blocked")], updated.Json!["lines"]!.AsArray().Select(line => (line!["lineNumber"]!.GetValue<int>(), Text(line, "stockStatus"), Text(line, "toStockStatus"))));
        Assert.Equal("Release|2", await _host.ScalarAsync("SELECT reason_code || '|' || version FROM kernel.stock_status_change WHERE id = @id", Ct, ("id", id)));
        Assert.Equal("Cancelled", await _host.ScalarAsync("SELECT line_status FROM kernel.document_line WHERE document_id = @id AND line_number = 2", Ct, ("id", id)));
        Assert.Equal("Document=1,DocumentLine=3,StockStatusChange=1", await AuditCountsAsync("UPDATE"));

        CommandReply stale = await _host.PostAsync($"{Changes}/{id}/discard", null, "sc-discard-stale", ifMatch: "\"1\"", cancellationToken: Ct);
        CommandReply discarded = await _host.PostAsync($"{Changes}/{id}/discard", null, "sc-discard", ifMatch: "\"2\"", cancellationToken: Ct);
        CommandReply late = await _host.PostAsync($"{Changes}/{id}/update", new { documentDate = "2026-06-15" }, "sc-update-late", ifMatch: "\"3\"", cancellationToken: Ct);
        CommandReply again = await _host.PostAsync($"{Changes}/{id}/discard", null, "sc-discard-again", ifMatch: "\"3\"", cancellationToken: Ct);
        Assert.Equal((412, "version_stale"), (stale.Status, stale.Code));
        Assert.Equal((200, "Discarded"), (discarded.Status, Text(discarded.Json!, "status")));
        Assert.Equal((422, "R-DOC-02", "document_not_draft"), (late.Status, late.RuleId, late.Code));
        Assert.Equal((422, "R-DOC-01", "transition_not_allowed"), (again.Status, again.RuleId, again.Code));
        Assert.Equal("STOCK_STATUS_CHANGE_CREATED,STOCK_STATUS_CHANGE_DISCARDED,STOCK_STATUS_CHANGE_UPDATED", await _host.ScalarAsync("SELECT string_agg(event_type, ',' ORDER BY event_type) FROM kernel.outbox_event WHERE aggregate_id = @id", Ct, ("id", id)));
    }

    [Theory]
    [InlineData("zero", "line_quantity_not_positive")]
    [InlineData("negative", "line_quantity_not_positive")]
    [InlineData("no-to", "to_stock_status_required")]
    [InlineData("same", "to_stock_status_same")]
    [InlineData("range", "value_out_of_range")]
    [InlineData("duplicate", "line_number_duplicate")]
    public async Task P10_3_D_75_a_line_without_a_positive_quantity_or_another_to_status_is_400_on_CREATE_and_UPDATE_and_nothing_is_stored(string which, string code)
    {
        Guid item = await _data.Adjustments.ItemAsync("SC-SHAPE");
        Guid draft = await _data.DraftAsync("shape");
        object[] lines = which switch
        {
            "zero" => [Move(1, item, "0")],
            "negative" => [Move(1, item, "-5")],
            "no-to" => [Move(1, item, "5", to: null)],
            "same" => [Move(1, item, "5", "Blocked", "Blocked")],
            "range" => [Move(1, item, "100000000000000")],
            _ => [Move(1, item, "5"), Move(1, item, "5")],
        };

        CommandReply create = await _data.CreateAsync("shape-" + which, lines);
        CommandReply update = await _host.PostAsync($"{Changes}/{draft}/update", new { documentDate = "2026-06-15", lines }, "sc-shape-update", ifMatch: "\"1\"", cancellationToken: Ct);

        Assert.All([create, update], reply => Assert.Equal((400, code, (string?)null), (reply.Status, reply.Code, reply.RuleId)));
        Assert.Equal(1L, await _host.CountAsync("kernel.stock_status_change", Ct));
        Assert.Equal(0L, await _host.CountAsync("kernel.document_line", Ct));
    }

    [Fact]
    public async Task P10_3_R_DOC_01_R_INV_02_the_drafts_master_data_guards_are_those_of_the_adjustment()
    {
        Guid warehouse = await _data.MasterData.WarehouseAsync("W2");
        (Guid item, Guid row) = await _data.MasterData.ItemAsync("SC-GUARD");
        Assert.Equal(200, (await _data.MasterData.WarehouseCommandAsync(warehouse, "block", 1, "sc-guard-wh", "Stocktake")).Status);

        CommandReply fine = await _data.CreateAsync("g-fine", [Move(1, item, "0.5")]);
        CommandReply unknown = await _data.CreateAsync("g-unknown", [Move(1, Guid.NewGuid(), "1")]);
        CommandReply noWarehouse = await _data.CreateAsync("g-none", [new { lineNumber = 1, itemId = item, quantity = "1", toStockStatus = "Blocked", stockStatus = "Available" }]);
        CommandReply blockedWarehouse = await _data.CreateAsync("g-wh", [Move(1, item, "1", warehouse: warehouse)]);
        Assert.Equal(200, (await _data.MasterData.ItemCompanyAsync(row, "block", 1, "sc-guard-item", "Quality hold")).Status);
        CommandReply blockedItem = await _data.CreateAsync("g-item", [Move(1, item, "1")]);

        Assert.Equal((422, "R-INV-02", "quantity_precision"), (fine.Status, fine.RuleId, fine.Code));
        Assert.Equal((400, "line_item_unknown"), (unknown.Status, unknown.Code));
        Assert.Equal((400, "line_warehouse_required"), (noWarehouse.Status, noWarehouse.Code));
        Assert.Equal((422, "R-DOC-01", "warehouse_not_active"), (blockedWarehouse.Status, blockedWarehouse.RuleId, blockedWarehouse.Code));
        Assert.Equal((422, "R-DOC-01", "item_not_active"), (blockedItem.Status, blockedItem.RuleId, blockedItem.Code));
        Assert.Equal(0L, await _host.CountAsync("kernel.stock_status_change", Ct));
    }

    // ---- P10-4: the guards of POST ---------------------------------------------------------------------------------

    [Fact]
    public async Task P10_4_R_LED_04_R_DOC_01_POST_needs_a_posting_date_an_Open_line_and_a_reason_code()
    {
        (Guid item, _) = await _data.StockedItemAsync("SC-NEEDS");
        Guid noDate = Id(await _data.CreateAsync("n-date", [Move(1, item, "1")], postingDate: null));
        Guid noLines = await _data.DraftAsync("n-lines");
        Guid noReason = Id(await _data.CreateAsync("n-reason", [Move(1, item, "1")], reasonCode: null));

        await _data.AssertRefusedAsync(await _data.PostAsync(noDate, "n-date"), noDate, "R-LED-04", "posting_date_required");
        await _data.AssertRefusedAsync(await _data.PostAsync(noLines, "n-lines"), noLines, "R-DOC-01", "no_open_lines");
        await _data.AssertRefusedAsync(await _data.PostAsync(noReason, "n-reason"), noReason, "R-DOC-01", "reason_code_required");
        await _data.AssertInvariantsAsync();
    }

    [Theory]
    [InlineData("UPDATE kernel.company SET status = 'Inactive' WHERE id = '{company}'", "company_not_active", null)]
    [InlineData("UPDATE kernel.item SET item_type = 'NonStocked' WHERE id = '{item}'", "item_not_stocked", 2)]
    [InlineData("UPDATE kernel.item_company SET status = 'Blocked' WHERE item_id = '{item}'", "item_not_active", 2)]
    [InlineData("UPDATE kernel.item_company SET status = 'Inactive' WHERE item_id = '{item}'", "item_not_active", 2)]
    [InlineData("UPDATE kernel.item SET lot_tracking = 'Required' WHERE id = '{item}'", "lot_required", 2)]
    [InlineData("UPDATE kernel.warehouse SET status = 'Blocked' WHERE id = '{warehouse}'", "warehouse_not_active", 2)]
    [InlineData("UPDATE kernel.item SET base_unit = 'KGM' WHERE id = '{item}'", "line_unit_not_base_unit", 2)]
    [InlineData("UPDATE kernel.document SET currency = 'EUR' WHERE id = '{document}'", "document_currency_not_base_currency", null)]
    public async Task P10_4_P7_1_R_DOC_01_POST_decides_on_the_master_data_after_the_company_row_lock_and_names_the_line(string change, string code, int? line)
    {
        Guid warehouse = await _data.MasterData.WarehouseAsync("W2");
        (Guid plain, _) = await _data.StockedItemAsync("SC-PLAIN");
        (Guid item, _) = await _data.StockedItemAsync("SC-MASTER", warehouse: warehouse);
        Guid id = await _data.DraftAsync("master", Move(1, plain, "1"), Move(2, item, "1", warehouse: warehouse));
        // The commands refuse most of these with stock or a draft there, so the change is test data (docs/development/test-seams.md). It
        // is made after the handler's reads and before the company row lock, so only the service's locked read can see it.
        string sql = change.Replace("{company}", Se01.ToString(), StringComparison.Ordinal).Replace("{item}", item.ToString(), StringComparison.Ordinal).Replace("{warehouse}", warehouse.ToString(), StringComparison.Ordinal).Replace("{document}", id.ToString(), StringComparison.Ordinal);
        bool onDocument = sql.Contains("kernel.document ", StringComparison.Ordinal);
        if (onDocument)
        {
            await _db.ExecuteAsMigratorAsync(sql, Ct);
        }
        else
        {
            _host.PostingLockSeam.BeforeCompanyLock = (_, _, ct) => _db.ExecuteAsMigratorAsync(sql, ct);
        }

        CommandReply reply = await _data.PostAsync(id, "master");

        await _data.AssertRefusedAsync(reply, id, "R-DOC-01", code, line);
        Assert.Equal((1L, 0L), (await _data.NextNumberAsync("STOCK_STATUS_CHANGE"), await _host.ScalarAsync("SELECT count(*) FROM kernel.stock_balance WHERE stock_status = 'Blocked'", Ct)));
    }

    [Fact]
    public async Task R_LED_04_P6_8_P10_2_the_period_decides_and_a_SoftClosed_one_takes_a_status_change_and_its_reversal_only_with_POST_SOFT_CLOSED_in_the_documents_own_company()
    {
        Guid other = await _data.MasterData.SecondCompanyAsync();
        string elsewhere = await _posters.AddPosterAsync(other, Ct);
        string permitted = await _posters.AddPosterAsync(Se01, Ct);
        (Guid item, _) = await _data.MasterData.ItemAsync("SC-PERIOD");
        await _data.Adjustments.PostedOnAsync("sc-period", February, ReversalTestData.Line(1, item, "10", "2.00"));
        Guid closed = Id(await _data.CreateAsync("p-closed", [Move(1, item, "1")], postingDate: "2026-01-15"));
        Guid none = Id(await _data.CreateAsync("p-none", [Move(1, item, "1")], postingDate: "2027-03-01"));
        Guid soft = Id(await _data.CreateAsync("p-soft", [Move(1, item, "1")], postingDate: "2026-02-20"));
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
    public async Task R_DOC_08_P10_1_a_company_without_a_series_is_refused_with_number_series_missing_and_NUMBER_SERIES_CREATE_accepts_the_type()
    {
        Guid other = await _data.MasterData.SecondCompanyAsync();
        Guid warehouse = await _data.MasterData.PostingSetupAsync(other);
        (Guid item, _) = await _data.MasterData.ItemAsync("SC-SERIES");
        Assert.Equal(200, (await _data.MasterData.CreateItemCompanyAsync(item, other, "sc-series-item")).Status);
        Guid stock = await _data.MasterData.DraftInAsync(other, item, warehouse, "sc-series");
        Assert.Equal(200, (await _data.MasterData.PostAsync(stock, "sc-series-stock")).Status);
        Guid id = Id(await _data.CreateAsync("series", [Move(1, item, "4", warehouse: warehouse)], company: other));

        await _data.AssertRefusedAsync(await _data.PostAsync(id, "series-none"), id, "R-DOC-08", "number_series_missing");
        CommandReply series = await _host.PostAsync("/v1/kernel/number-series", new { companyId = other, documentType = "STOCK_STATUS_CHANGE", prefix = "SE02SC-", padding = 4, seriesScope = "Continuous", startNumber = 1 }, "sc-series-create", cancellationToken: Ct);
        Assert.True(series.Status == 200, series.Body);
        CommandReply posted = await _data.PostAsync(id, "series");

        Assert.True(posted.Status == 200, posted.Body);
        Assert.Equal("SE02SC-0001", Text(posted.Json!, "documentNumber"));
        await _data.AssertInvariantsAsync();
    }

    // ---- P10-6: the stock ------------------------------------------------------------------------------------------

    [Fact]
    public async Task I_05_R_INV_03_R_INV_04_P10_6_a_move_needs_its_quantity_on_the_from_key_and_one_out_of_Available_leaves_the_reservations_covered()
    {
        (Guid item, _) = await _data.StockedItemAsync("SC-STOCK");
        Guid tooMuch = await _data.DraftAsync("s-much", Move(1, item, "4"), Move(2, item, "7"));
        Guid noBlocked = await _data.DraftAsync("s-blocked", Back(1, item, "1"));
        await _data.AssertRefusedAsync(await _data.PostAsync(tooMuch, "s-much"), tooMuch, "R-INV-03", "stock_insufficient", line: 2);
        await _data.AssertRefusedAsync(await _data.PostAsync(noBlocked, "s-blocked"), noBlocked, "R-INV-03", "stock_insufficient", line: 1);
        Assert.Equal((10m, 0m), await _data.OnHandAsync(item));

        // No reservation exists in Phase 0, so the test sets the cache column, as the reversal tests do (docs/development/test-seams.md).
        Guid eight = await _data.DraftAsync("s-eight", Move(1, item, "8"));
        await _db.ExecuteAsMigratorAsync($"UPDATE kernel.stock_balance SET reserved_base = 3 WHERE item_id = '{item}' AND stock_status = 'Available'", Ct);
        await _data.AssertRefusedAsync(await _data.PostAsync(eight, "s-eight"), eight, "R-INV-03", "stock_insufficient", line: 1);
        await _data.PostedAsync("s-seven", Move(1, item, "7"));
        Assert.Equal((3m, 7m), await _data.OnHandAsync(item));
        // R-INV-04 guards Available only: every Blocked piece may go back.
        await _data.PostedAsync("s-back", Back(1, item, "7"));
        await _db.ExecuteAsMigratorAsync($"UPDATE kernel.stock_balance SET reserved_base = 0 WHERE item_id = '{item}'", Ct);
        await _data.AssertInvariantsAsync();
    }

    [Fact]
    public async Task P10_8_R_INV_03_R_INV_04_a_reversal_is_refused_when_the_stock_has_left_or_is_reserved_on_the_to_key_and_passes_once_it_is_back()
    {
        (Guid item, _) = await _data.StockedItemAsync("SC-LEFT");
        Guid blocked = await _data.PostedAsync("left", Move(1, item, "10"));
        Guid released = await _data.PostedAsync("left-back", Back(1, item, "1"));
        await _data.AssertRefusedAsync(await _data.ReverseAsync(blocked, "left"), blocked, "R-INV-03", "stock_insufficient", line: 1);

        // The release goes from Available back to Blocked, so a reservation on its one Available piece holds it.
        await _db.ExecuteAsMigratorAsync($"UPDATE kernel.stock_balance SET reserved_base = 1 WHERE item_id = '{item}' AND stock_status = 'Available'", Ct);
        await _data.AssertRefusedAsync(await _data.ReverseAsync(released, "left-reserved"), released, "R-INV-03", "stock_insufficient", line: 1);
        await _db.ExecuteAsMigratorAsync($"UPDATE kernel.stock_balance SET reserved_base = 0 WHERE item_id = '{item}'", Ct);

        await _data.ReversedAsync(released, "left-released");
        await _data.ReversedAsync(blocked, "left-ok");
        Assert.Equal((10m, 0m), await _data.OnHandAsync(item));
        await _data.AssertInvariantsAsync();
    }

    // ---- P10-8: the guards of REVERSE ------------------------------------------------------------------------------

    [Fact]
    public async Task P10_8_R_LED_04_R_DOC_01_REVERSE_checks_the_reason_the_date_and_the_status_and_happens_once()
    {
        (Guid item, _) = await _data.StockedItemAsync("SC-REV");
        Guid draft = await _data.DraftAsync("r-draft", Move(1, item, "1"));
        CommandReply onDraft = await _data.ReverseAsync(draft, "r-draft", version: 1);
        Guid id = await _data.PostedAsync("r", Move(1, item, "1"));

        CommandReply none = await _data.ReverseAsync(id, "r-none", reason: null);
        CommandReply blank = await _data.ReverseAsync(id, "r-blank", reason: "   ");
        CommandReply tooLong = await _data.ReverseAsync(id, "r-long", reason: new string('r', 501));
        await _data.AssertRefusedAsync(onDraft, draft, "R-DOC-01", "transition_not_allowed");
        Assert.All([none, blank], reply => Assert.Equal((400, "reason_required"), (reply.Status, reply.Code)));
        Assert.Equal((400, "reason_too_long"), (tooLong.Status, tooLong.Code));
        await _data.AssertRefusedAsync(await _data.ReverseAsync(id, "r-date", postingDate: null), id, "R-LED-04", "posting_date_required");
        await _data.AssertRefusedAsync(await _data.ReverseAsync(id, "r-before", postingDate: "2026-06-14"), id, "R-LED-04", "reversal_date_before_original");

        CommandReply first = await _data.ReverseAsync(id, "r-ok", postingDate: LifecycleTestData.June, reason: " " + new string('r', 500) + " ");
        CommandReply second = await _data.ReverseAsync(id, "r-again", version: 3);
        Assert.True(first.Status == 200, first.Body);
        Assert.Equal((422, "R-DOC-01", "transition_not_allowed"), (second.Status, second.RuleId, second.Code));
        Assert.Equal(4, (await _data.EntriesAsync(id)).Count);
        await _data.AssertInvariantsAsync();
    }

    [Theory]
    [InlineData("item_company", "Blocked", null)]
    [InlineData("warehouse", "Blocked", null)]
    [InlineData("company", "Inactive", "company_not_active")]
    [InlineData("item_company", "Inactive", "item_not_active")]
    [InlineData("warehouse", "Inactive", "warehouse_not_active")]
    public async Task P10_8_D_56_a_Blocked_item_or_warehouse_takes_the_reversal_and_an_Inactive_one_or_an_Inactive_company_refuses_it(string table, string status, string? code)
    {
        Guid warehouse = await _data.MasterData.WarehouseAsync("W2");
        (Guid plain, _) = await _data.StockedItemAsync("SC-ST-PLAIN");
        (Guid item, Guid row) = await _data.StockedItemAsync("SC-ST", warehouse: warehouse);
        Guid id = await _data.PostedAsync("status", Move(1, plain, "5"), Move(2, item, "5", warehouse: warehouse));
        Guid target = table switch { "item_company" => row, "warehouse" => warehouse, _ => Se01 };
        // As in the adjustment's test: the commands refuse to deactivate master data with stock, so the status is test data.
        await _db.ExecuteAsMigratorAsync($"UPDATE kernel.{table} SET status = '{status}' WHERE id = '{target}'", Ct);

        CommandReply reply = await _data.ReverseAsync(id, "status");

        if (code is null)
        {
            Assert.True(reply.Status == 200, reply.Body);
        }
        else
        {
            await _data.AssertRefusedAsync(reply, id, "R-DOC-01", code, table == "company" ? null : 2);
        }

        await _data.AssertInvariantsAsync();
    }

    // ---- the pipeline ----------------------------------------------------------------------------------------------

    [Fact]
    public async Task R_API_02_a_stale_If_Match_writes_nothing_R_API_01_a_replay_returns_the_first_result_and_an_unknown_id_or_an_adjustments_id_is_404()
    {
        (Guid item, _) = await _data.StockedItemAsync("SC-API");
        Guid id = await _data.DraftAsync("api", Move(1, item, "4"));
        Guid adjustment = await _data.Adjustments.DraftAsync("sc-api-adj", [ReversalTestData.Line(1, item, "1", "1.00")]);

        CommandReply stale = await _data.PostAsync(id, "api-stale", version: 7);
        Assert.Equal((412, "version_stale"), (stale.Status, stale.Code));
        await _data.AssertUntouchedAsync(id);
        foreach (Guid missing in new[] { Guid.NewGuid(), adjustment })
        {
            CommandReply post = await _data.PostAsync(missing, "api-" + missing);
            CommandReply read = await _host.GetAsync(Read(missing), cancellationToken: Ct);
            Assert.All([post, read], reply => Assert.Equal((404, "stock_status_change_not_found"), (reply.Status, reply.Code)));
        }

        // The adjustment's commands do not see a status change either.
        CommandReply crossed = await _data.MasterData.PostAsync(id, "api-crossed");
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
        Assert.Equal(4, (await _data.EntriesAsync(id)).Count);
        await _data.AssertInvariantsAsync();
    }

    [Fact]
    public async Task R_SEC_01_P10_2_the_preparer_drafts_and_reads_but_neither_posts_nor_reverses()
    {
        (Guid item, _) = await _data.StockedItemAsync("SC-SEC");
        Guid id = Id(await _data.CreateAsync("sec", [Move(1, item, "4")], subject: TestUsers.PreparerSubject));
        Assert.Equal(200, (await _host.GetAsync(Read(id), subject: TestUsers.PreparerSubject, cancellationToken: Ct)).Status);

        CommandReply post = await _data.PostAsync(id, "sec", subject: TestUsers.PreparerSubject);
        Assert.Equal((403, "R-SEC-01"), (post.Status, post.RuleId));
        await _data.AssertUntouchedAsync(id);
        Assert.Equal(200, (await _data.PostAsync(id, "sec-clerk")).Status);
        CommandReply reverse = await _data.ReverseAsync(id, "sec", subject: TestUsers.PreparerSubject);
        Assert.Equal((403, "R-SEC-01"), (reverse.Status, reverse.RuleId));
        await _data.AssertUntouchedAsync(id);
    }

    [Fact]
    public async Task R_LED_05_I_09_a_failure_after_the_ledger_writes_leaves_nothing_of_a_status_change()
    {
        (Guid item, _) = await _data.StockedItemAsync("SC-FAIL");
        Guid id = await _data.DraftAsync("fail", Move(1, item, "4"));
        Failures.Failure = FixtureFailure.ThrowAfterWrite;

        CommandReply reply = await _data.PostAsync(id, "fail");

        Assert.Equal(500, reply.Status);
        await _data.AssertUntouchedAsync(id);
        Assert.Equal(((10m, 0m), 1L), (await _data.OnHandAsync(item), await _data.NextNumberAsync("STOCK_STATUS_CHANGE")));
        await _data.AssertInvariantsAsync();
    }

    [Fact]
    public async Task P10_5_the_posting_service_throws_on_a_request_that_mixes_status_moves_with_costed_movements_or_names_no_real_move()
    {
        await using AsyncServiceScope scope = _host.Services.CreateAsyncScope();
        IServiceProvider services = scope.ServiceProvider;
        await using NpgsqlDataSource dataSource = NpgsqlDataSource.Create(_db.ConnectionStringFor("themis_app"));
        await using NpgsqlUnitOfWork unitOfWork = await NpgsqlUnitOfWork.BeginAsync(dataSource, Ct);
        Result<Principal> clerk = await services.GetRequiredService<IAccessControl>().ResolvePrincipalAsync(unitOfWork, new AuthenticatedSubject(TestUsers.ClerkSubject), Ct);
        Assert.True(IdempotencyKey.TryFrom("sc-mixed", out IdempotencyKey key));
        CommandContext context = new(CommandId.New(), CorrelationIds.Fresh(), clerk.Value, key, TimeProvider.System.GetUtcNow(), unitOfWork);
        IPostingService posting = services.GetRequiredService<IPostingService>();
        BusinessDate june = BusinessDate.Parse(LifecycleTestData.June);
        StatusMovement Status(decimal quantity, StockStatus to) => new(Guid.NewGuid(), 1, Guid.NewGuid(), LifecycleTestData.DefaultWarehouse, StockStatus.Available, to, UnitCode.From("H87"), quantity);
        PostingMovement costed = new(Guid.NewGuid(), 2, Guid.NewGuid(), LifecycleTestData.DefaultWarehouse, StockStatus.Available, UnitCode.From("H87"), 1m, MovementType.AdjustmentIn, 1m, new PostingRole(AccountRoles.Inventory), new PostingRole(AccountRoles.InventoryAdjustment, ReasonCode.Other));

        foreach (IReadOnlyList<StockMovement> movements in new IReadOnlyList<StockMovement>[] { [Status(1m, StockStatus.Blocked), costed], [Status(0m, StockStatus.Blocked)], [Status(-1m, StockStatus.Blocked)], [Status(1m, StockStatus.Available)] })
        {
            NewPosting request = new(Guid.NewGuid(), Se01, CurrencyCode.From("SEK"), june, june, MayPostSoftClosed: false, DocumentTypes.StockStatusChange, "Stock status change", movements);
            await Assert.ThrowsAsync<ArgumentException>(() => posting.PostAsync(request, context, Ct));
        }

        await unitOfWork.RollbackAsync(Ct);
    }

    // ---- P10-13 ----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task P10_13_R_DOC_01_ITEM_COMPANY_DEACTIVATE_and_WAREHOUSE_DEACTIVATE_are_refused_while_a_Draft_status_change_names_the_item_or_the_warehouse()
    {
        Guid onHeader = await _data.MasterData.WarehouseAsync("W2");
        Guid onLine = await _data.MasterData.WarehouseAsync("W3");
        (Guid item, Guid row) = await _data.MasterData.ItemAsync("SC-DEACT");
        Guid header = Id(await _data.CreateAsync("d-header", [], warehouse: onHeader));
        Guid line = await _data.DraftAsync("d-line", Move(1, item, "1", warehouse: onLine));

        CommandReply[] refused =
        [
            await _data.MasterData.ItemCompanyAsync(row, "deactivate", 1, "d-item"),
            await _data.MasterData.WarehouseCommandAsync(onHeader, "deactivate", 1, "d-wh-header"),
            await _data.MasterData.WarehouseCommandAsync(onLine, "deactivate", 1, "d-wh-line"),
        ];
        Assert.All(refused, reply => Assert.Equal((422, "R-DOC-01", "open_documents"), (reply.Status, reply.RuleId, reply.Code)));
        Assert.All(refused, reply => Assert.Contains("STOCK_STATUS_CHANGE ", reply.Body, StringComparison.Ordinal));

        // A Cancelled line and a Discarded draft no longer hold them.
        CommandReply cancelled = await _host.PostAsync($"{Changes}/{line}/update", new { documentDate = "2026-06-15", lines = Array.Empty<object>() }, "d-cancel", ifMatch: "\"1\"", cancellationToken: Ct);
        CommandReply discarded = await _host.PostAsync($"{Changes}/{header}/discard", null, "d-discard", ifMatch: "\"1\"", cancellationToken: Ct);
        Assert.Equal((200, 200), (cancelled.Status, discarded.Status));
        CommandReply[] passed =
        [
            await _data.MasterData.ItemCompanyAsync(row, "deactivate", 1, "d-item-2"),
            await _data.MasterData.WarehouseCommandAsync(onHeader, "deactivate", 1, "d-wh-header-2"),
            await _data.MasterData.WarehouseCommandAsync(onLine, "deactivate", 1, "d-wh-line-2"),
        ];
        Assert.All(passed, reply => Assert.True(reply.Status == 200, reply.Body));
    }

    // ---- P10-1 -----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task P10_1_the_database_refuses_another_to_status_the_same_status_and_an_unknown_reason_code()
    {
        (Guid item, _) = await _data.StockedItemAsync("SC-DB");
        Guid id = await _data.DraftAsync("db", Move(1, item, "1"));

        foreach ((string sql, string constraint) in new[]
        {
            ($"UPDATE kernel.document_line SET to_stock_status = 'Lost' WHERE document_id = '{id}'", "ck_document_line_to_stock_status"),
            ($"UPDATE kernel.document_line SET to_stock_status = 'Available' WHERE document_id = '{id}'", "ck_document_line_to_stock_status_differs"),
            ($"UPDATE kernel.stock_status_change SET reason_code = 'Scrap' WHERE id = '{id}'", "ck_stock_status_change_reason_code"),
        })
        {
            PostgresException refused = await Assert.ThrowsAsync<PostgresException>(() => _db.ExecuteAsMigratorAsync(sql, Ct));
            Assert.Equal(constraint, refused.ConstraintName);
        }
    }

    private async Task<object?> AuditCountsAsync(string verb) =>
        await _host.ScalarAsync($"SELECT string_agg(entity_type || '=' || n, ',' ORDER BY entity_type) FROM (SELECT entity_type, count(*) AS n FROM kernel.audit_event WHERE command_name = 'STOCK_STATUS_CHANGE.{verb}' GROUP BY entity_type) rows", Ct);

    private static string? Text(JsonNode node, string field) => node[field]?.GetValue<string>();
}
