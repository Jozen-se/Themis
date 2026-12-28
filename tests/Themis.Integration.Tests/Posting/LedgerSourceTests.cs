using Themis.Integration.Tests.MasterData;
using Themis.Integration.Tests.Organisation;
using Themis.Integration.Tests.Pipeline;

namespace Themis.Integration.Tests.Posting;

/// <summary>
/// What a posted document keeps (milestone 2 step 14, release 14-2; D-80, RR-127): every ledger row names the document line and the
/// command behind it (R-LED-03), no
/// UPDATE changes a posted document (R-DOC-02), and a posted line keeps its cost whatever happens afterwards (R-DOC-05, as far as Phase 0 goes: price,
/// tax and exchange rate come with later phases).
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class LedgerSourceTests : IAsyncLifetime
{
    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;
    private ReversalTestData _adjustments = null!;

    public LedgerSourceTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _db.TruncateAsync(Ct);
        _host = await PipelineTestHost.StartAsync(_db);
        _adjustments = new ReversalTestData(_db, _host, Ct);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        await _db.TruncateAsync(CancellationToken.None);
    }

    [Fact]
    public async Task R_LED_03_every_ledger_row_of_every_document_type_and_of_its_reversal_names_its_source_line_and_the_command_that_wrote_it()
    {
        StatusChangeTestData changes = new(_db, _host, Ct);
        ManualJournalTestData journals = new(_db, _host, Ct);
        Guid item = await _adjustments.ItemAsync("R-LED-03");
        Guid adjustment = await _adjustments.PostedAsync("source", ReversalTestData.Line(1, item, "10", "2.00"), ReversalTestData.Line(2, item, "-4"));
        Guid change = await changes.PostedAsync("source", StatusChangeTestData.Move(1, item, "3"));
        (Guid debit, Guid credit) = await journals.AccountsAsync();
        Guid journal = await journals.PostedAsync("source", ManualJournalTestData.Pair(debit, credit));
        await changes.ReversedAsync(change, "source");
        await _adjustments.ReversedAsync(adjustment, "source");
        CommandReply reversed = await journals.ReverseAsync(journal, "source");
        Assert.True(reversed.Status == 200, reversed.Body);

        // Each row against the audit event of the POST or REVERSE of the document its line belongs to.
        const string rows = """
            FROM (SELECT source_line_id, command_id, reversal_of_entry_id IS NOT NULL AS reversing FROM kernel.inventory_entry
                  UNION ALL
                  SELECT l.source_line_id, e.command_id, e.reversal_of_entry_id IS NOT NULL FROM kernel.journal_line l JOIN kernel.journal_entry e ON e.id = l.journal_entry_id) r
            LEFT JOIN kernel.document_line s ON s.id = r.source_line_id
            LEFT JOIN kernel.document d ON d.id = s.document_id
            LEFT JOIN kernel.audit_event a ON a.command_id = r.command_id AND a.entity_id = d.id AND a.command_name = d.document_type || CASE WHEN r.reversing THEN '.REVERSE' ELSE '.POST' END
            """;
        Assert.Equal(0L, await _host.ScalarAsync($"SELECT count(*) {rows} WHERE a.id IS NULL", Ct));
        // Two stock and four journal rows, two stock rows, two journal rows; each once more for the reversal.
        Assert.Equal("INVENTORY_ADJUSTMENT=12,MANUAL_JOURNAL=4,STOCK_STATUS_CHANGE=4", await _host.ScalarAsync($"SELECT string_agg(document_type || '=' || n, ',' ORDER BY document_type) FROM (SELECT d.document_type, count(*) AS n {rows} GROUP BY d.document_type) t", Ct));
        // The entry itself names the same document as its lines.
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.journal_line l JOIN kernel.journal_entry e ON e.id = l.journal_entry_id JOIN kernel.document_line s ON s.id = l.source_line_id WHERE e.source_document_id IS DISTINCT FROM s.document_id", Ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task R_DOC_02_an_UPDATE_of_a_Posted_or_Reversed_document_of_every_type_is_refused_and_changes_nothing(bool reversed)
    {
        StatusChangeTestData changes = new(_db, _host, Ct);
        ManualJournalTestData journals = new(_db, _host, Ct);
        Guid item = await _adjustments.ItemAsync("R-DOC-02");
        object stock = ReversalTestData.Line(1, item, "10", "2.00");
        object move = StatusChangeTestData.Move(1, item, "3");
        (Guid debit, Guid credit) = await journals.AccountsAsync();
        Guid adjustment = await _adjustments.PostedAsync("edit", stock);
        Guid change = await changes.PostedAsync("edit", move);
        Guid journal = await journals.PostedAsync("edit", ManualJournalTestData.Pair(debit, credit));
        if (reversed)
        {
            await changes.ReversedAsync(change, "edit");
            await _adjustments.ReversedAsync(adjustment, "edit");
            Assert.Equal(200, (await journals.ReverseAsync(journal, "edit")).Status);
        }

        foreach ((string route, Guid id, object body) in new (string, Guid, object)[]
        {
            (LifecycleTestData.Adjustments, adjustment, new { documentDate = LifecycleTestData.June, reasonCode = "CountDifference", warehouseId = LifecycleTestData.DefaultWarehouse, postingDate = LifecycleTestData.June, lines = new[] { ReversalTestData.Line(1, item, "9", "2.00") } }),
            (StatusChangeTestData.Changes, change, new { documentDate = LifecycleTestData.June, reasonCode = "Damaged", postingDate = LifecycleTestData.June, lines = new[] { StatusChangeTestData.Move(1, item, "2") } }),
            (ManualJournalTestData.Journals, journal, new { documentDate = LifecycleTestData.June, description = "Changed", postingDate = LifecycleTestData.June, lines = ManualJournalTestData.Pair(debit, credit, "70") }),
        })
        {
            const string stored = "SELECT to_jsonb(d)::text || (SELECT string_agg(to_jsonb(l)::text, '|' ORDER BY l.line_number) FROM kernel.document_line l WHERE l.document_id = d.id) FROM kernel.document d WHERE d.id = @id";
            object? before = await _host.ScalarAsync(stored, Ct, ("id", id));

            CommandReply reply = await _host.PostAsync($"{route}/{id}/update", body, $"edit-{id}", ifMatch: reversed ? "\"3\"" : "\"2\"", subject: TestUsers.ClerkSubject, cancellationToken: Ct);

            Assert.Equal((422, "R-DOC-02", "document_not_draft"), (reply.Status, reply.RuleId, reply.Code));
            Assert.Equal(before, await _host.ScalarAsync(stored, Ct, ("id", id)));
        }
    }

    [Fact]
    public async Task R_DOC_05_a_posted_line_keeps_the_cost_of_its_posting_after_later_receipts_item_changes_and_posting_rule_changes()
    {
        LifecycleTestData masterData = _adjustments.MasterData;
        string group = await masterData.GroupAsync("DOC05");
        (_, Guid rule) = await masterData.StockedRulesAsync(LifecycleTestData.Se01, group, "doc05");
        (Guid item, Guid row) = await masterData.ItemAsync("R-DOC-05", group);
        Guid document = await _adjustments.PostedAsync("cost", ReversalTestData.Line(1, item, "10", "2.00"), ReversalTestData.Line(2, item, "-4"));
        const string lines = "SELECT string_agg(to_jsonb(l)::text, '|' ORDER BY l.line_number) FROM kernel.document_line l WHERE l.document_id = @id";
        object? posted = await _host.ScalarAsync(lines, Ct, ("id", document));
        Assert.Equal("2|20,2|-8", await _host.ScalarAsync("SELECT string_agg(trim_scale(unit_cost) || '|' || trim_scale(cost_amount), ',' ORDER BY line_number) FROM kernel.document_line WHERE document_id = @id", Ct, ("id", document)));

        await _adjustments.PostedAsync("cost-later", ReversalTestData.Line(1, item, "6", "5.00"));
        Guid account = (await AccountTestData.CreateAccountAsync(_host, "DOC05", cancellationToken: Ct)).Id;
        foreach (CommandReply changed in new[]
        {
            await masterData.UpdateItemAsync(item, 1, "doc05-item", description: "Renamed"),
            await masterData.UpdateItemCompanyAsync(row, 1, "doc05-company", taxClass: "Reduced"),
            await _host.PostAsync($"/v1/kernel/posting-profile-rules/{rule}/update", new { accountId = account, effectiveFrom = "2026-07-01" }, "doc05-rule", ifMatch: "\"1\"", cancellationToken: Ct),
        })
        {
            Assert.True(changed.Status == 200, changed.Body);
        }

        // The average moved; the posted lines did not, and their ledger rows still say the same.
        Assert.Equal(3.5m, (await _adjustments.CostStateAsync(item)).Average);
        Assert.Equal(posted, await _host.ScalarAsync(lines, Ct, ("id", document)));
        Assert.Equal(2L, await _host.ScalarAsync("SELECT count(*) FROM kernel.document_line l JOIN kernel.inventory_entry e ON e.source_line_id = l.id WHERE l.document_id = @id AND e.unit_cost = l.unit_cost AND e.cost_amount = l.cost_amount", Ct, ("id", document)));
        await _adjustments.AssertInvariantsAsync();
    }
}
