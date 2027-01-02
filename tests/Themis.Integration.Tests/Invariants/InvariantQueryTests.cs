using System.Globalization;
using System.Text.RegularExpressions;
using Npgsql;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Organisation;

namespace Themis.Integration.Tests.Invariants;

/// <summary>
/// The invariant queries of db/invariants are complete and detect what they claim (step 11 brief): every invariant
/// of the Specification has a query, is held by the privilege tests (I-11, I-14) or is listed with its phase; every
/// query is empty on the seeded database; where a constraint makes a violation impossible the constraint is shown to
/// reject the row (I-02, the entry part of I-08, the zero-value part of I-04, duplicates of I-09, since RR-47 the
/// negative-stock part of I-03 and the negative-value part of I-15), and for every other
/// part the table owner plants a violating row inside a rolled-back transaction and the query must report it. The
/// constraints are never dropped.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed partial class InvariantQueryTests : IAsyncLifetime
{
    private const string CheckViolation = "23514";
    private const string UniqueViolation = "23505";
    private const string June = "2026-06-15";

    private static readonly Guid Company = Milestone1OrganisationFixture.CompanyId;
    private static readonly Guid Warehouse = Milestone1OrganisationFixture.WarehouseId;
    private static readonly Guid JunePeriod = Milestone1OrganisationFixture.PeriodId(6);
    private static readonly Guid Inventory = Themis.Kernel.Posting.Milestone1GeneralLedgerFixture.InventoryAccountId;
    private static readonly Guid Adjustment = Themis.Kernel.Posting.Milestone1GeneralLedgerFixture.AdjustmentAccountId;
    private static readonly string SystemUser = WellKnownUsers.System.Value.ToString();
    private static readonly string Audit = $"now(), '{SystemUser}', now(), '{SystemUser}'";

    private readonly PostgresFixture _db;

    public InvariantQueryTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [GeneratedRegex(@"^\| (I-\d{2}) \|", RegexOptions.Multiline)]
    private static partial Regex InvariantRow();

    public async ValueTask InitializeAsync() => await _db.TruncateAsync(Ct);

    public async ValueTask DisposeAsync() => await _db.TruncateAsync(CancellationToken.None);

    // ---- completeness ---------------------------------------------------------------------------------------------

    [Fact]
    public void Every_invariant_of_the_specification_has_a_query_or_is_held_by_the_privilege_tests_or_is_listed_with_the_phase_that_makes_it_checkable()
    {
        string specification = File.ReadAllText(Path.Combine(RepositoryRoot(), "docs", "design", "themis-phase-0-specification.md"));
        HashSet<string> specified = InvariantRow().Matches(specification).Select(match => match.Groups[1].Value).ToHashSet(StringComparer.Ordinal);
        HashSet<string> accounted = InvariantQueries.Covered
            .Concat(InvariantQueries.HeldByPrivilegeTests)
            .Concat(InvariantQueries.NotYetApplicable.Select(entry => entry.Id))
            .ToHashSet(StringComparer.Ordinal);

        Assert.True(specified.Count >= 15, "The Specification snapshot lists fewer invariants than expected.");
        Assert.Equal(specified.Order(StringComparer.Ordinal), accounted.Order(StringComparer.Ordinal));
        Assert.Equal(InvariantQueries.Covered.Count + InvariantQueries.HeldByPrivilegeTests.Count + InvariantQueries.NotYetApplicable.Count, accounted.Count);
        Assert.All(InvariantQueries.Covered, id => Assert.True(File.Exists(InvariantQueries.PathOf(id)), $"{id}.sql is missing from db/invariants."));
        Assert.All(InvariantQueries.NotYetApplicable, entry => Assert.False(File.Exists(InvariantQueries.PathOf(entry.Id)), $"{entry.Id} has a query and should leave the not-yet-applicable list."));
        Assert.All(InvariantQueries.NotYetApplicable, entry => Assert.StartsWith("Phase ", entry.Phase, StringComparison.Ordinal));
        Assert.Equal(InvariantQueries.Covered.Order(StringComparer.Ordinal), Directory.GetFiles(InvariantQueries.Directory, "I-*.sql").Select(Path.GetFileNameWithoutExtension).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Every_query_returns_no_rows_on_the_migrated_and_seeded_database()
    {
        Assert.Empty(await InvariantQueries.ViolationsAsync(_db.SuperuserConnectionString, Ct));
    }

    // ---- the constraints that make a violation impossible --------------------------------------------------------

    [Fact]
    public async Task I_02_the_database_refuses_a_journal_line_with_amount_0_a_sign_mismatch_and_an_inventory_entry_with_quantity_0()
    {
        await InTransactionAsync(async (connection, scaffold) =>
        {
            Guid entry = await JournalEntryAsync(connection, scaffold, "JE2026-000001");
            await AssertRejectedAsync(connection, CheckViolation, "ck_journal_line_amount", JournalLineSql(entry, 1, Inventory, "INVENTORY", "0", "0"));
            await AssertRejectedAsync(connection, CheckViolation, "ck_journal_line_txn_sign", JournalLineSql(entry, 1, Inventory, "INVENTORY", "5", "-5"));
            await AssertRejectedAsync(connection, CheckViolation, "ck_inventory_entry_quantity", InventoryEntrySql(scaffold, "0", "0", June, entry));
        });
    }

    [Fact]
    public async Task I_08_R_INV_06_the_database_refuses_an_inventory_entry_with_a_cost_and_no_journal_entry()
    {
        await InTransactionAsync(async (connection, scaffold) =>
            await AssertRejectedAsync(connection, CheckViolation, "ck_inventory_entry_journal_entry", InventoryEntrySql(scaffold, "5", "10.00", June, journalEntry: null)));
    }

    [Fact]
    public async Task I_04_the_database_refuses_an_item_cost_state_with_a_value_at_quantity_0_or_a_negative_value()
    {
        await InTransactionAsync(async (connection, scaffold) =>
        {
            await AssertRejectedAsync(connection, CheckViolation, "ck_item_cost_state_value", CostStateSql(scaffold, "0", "10.00"));
            await AssertRejectedAsync(connection, CheckViolation, "ck_item_cost_state_value", CostStateSql(scaffold, "5", "-1.00"));
        });
    }

    [Fact]
    public async Task I_09_the_database_refuses_a_duplicate_journal_entry_number_in_a_company()
    {
        await InTransactionAsync(async (connection, scaffold) =>
        {
            await JournalEntryAsync(connection, scaffold, "JE2026-000001");
            await AssertRejectedAsync(connection, UniqueViolation, "ux_journal_entry_company_number", JournalEntrySql(Guid.NewGuid(), scaffold, "JE2026-000001", June));
        });
    }

    // ---- planted violations the queries must report -------------------------------------------------------------

    [Fact]
    public async Task I_01_a_planted_journal_entry_whose_lines_do_not_sum_to_0_is_reported()
    {
        await InTransactionAsync(async (connection, scaffold) =>
        {
            Guid entry = await JournalEntryAsync(connection, scaffold, "JE2026-000001");
            await ExecuteAsync(connection, JournalLineSql(entry, 1, Inventory, "INVENTORY", "10.00", "10.00"));
            await ExecuteAsync(connection, JournalLineSql(entry, 2, Adjustment, "INVENTORY_ADJUSTMENT", "-9.99", "-9.99"));

            IReadOnlyList<string> rows = await InvariantQueries.RowsAsync(connection, "I-01", Ct);
            string row = Assert.Single(rows);
            Assert.Contains($"journal_entry_id={entry}", row, StringComparison.Ordinal);
            Assert.Contains("balance=0.0100", row, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task I_03_R_INV_01_the_database_refuses_a_negative_balance_and_a_planted_balance_that_differs_from_its_entries_or_entries_without_a_balance_row_are_reported()
    {
        await InTransactionAsync(async (connection, scaffold) =>
        {
            // A balance below 0 is refused by the backstop of RR-47 (ck_stock_balance_on_hand); every warehouse refuses negative stock in v1 (D-09).
            await AssertRejectedAsync(connection, CheckViolation, "ck_stock_balance_on_hand", StockBalanceSql(scaffold, Warehouse, "Blocked", "-1"));

            // (a) a balance of 5 with no entries behind it.
            await ExecuteAsync(connection, StockBalanceSql(scaffold, Warehouse, "Available", "5"));
            // (b) an entry in a second key with no balance row at all.
            Guid entry = await JournalEntryAsync(connection, scaffold, "JE2026-000001");
            await ExecuteAsync(connection, InventoryEntrySql(scaffold, "3", "0", June, entry, warehouse: scaffold.OtherWarehouse));

            IReadOnlyList<string> rows = await InvariantQueries.RowsAsync(connection, "I-03", Ct);
            Assert.Equal(2, rows.Count);
            Assert.Contains(rows, row => row.Contains("stock_status=Available", StringComparison.Ordinal) && row.Contains("violation=on hand differs from the entries", StringComparison.Ordinal));
            Assert.Contains(rows, row => row.Contains($"warehouse_id={scaffold.OtherWarehouse}", StringComparison.Ordinal) && row.Contains("violation=entries without a stock balance row", StringComparison.Ordinal));
        });
    }

    [Fact]
    public async Task I_04_a_planted_cost_state_that_differs_from_its_entries_and_entries_without_a_cost_state_row_are_reported()
    {
        await InTransactionAsync(async (connection, scaffold) =>
        {
            Guid entry = await JournalEntryAsync(connection, scaffold, "JE2026-000001");
            await ExecuteAsync(connection, InventoryEntrySql(scaffold, "4", "8.00", June, entry));
            // Quantity right, value wrong.
            await ExecuteAsync(connection, CostStateSql(scaffold, "4", "8.01"));
            IReadOnlyList<string> valueRows = await InvariantQueries.RowsAsync(connection, "I-04", Ct);
            Assert.Contains("violation=value differs from the entries", Assert.Single(valueRows), StringComparison.Ordinal);

            // Quantity wrong.
            await ExecuteAsync(connection, $"UPDATE kernel.item_cost_state SET quantity_base = 5, inventory_value = 8.00 WHERE item_id = '{scaffold.Item}'");
            IReadOnlyList<string> quantityRows = await InvariantQueries.RowsAsync(connection, "I-04", Ct);
            Assert.Contains("violation=quantity differs from the entries", Assert.Single(quantityRows), StringComparison.Ordinal);

            // No cost state row for an item with entries.
            await ExecuteAsync(connection, $"DELETE FROM kernel.item_cost_state WHERE item_id = '{scaffold.Item}'");
            IReadOnlyList<string> missingRows = await InvariantQueries.RowsAsync(connection, "I-04", Ct);
            string missing = Assert.Single(missingRows);
            Assert.Contains($"item_id={scaffold.Item}", missing, StringComparison.Ordinal);
            Assert.Contains("violation=entries without an item cost state row", missing, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task I_06_a_planted_INVENTORY_line_without_an_entry_cost_and_an_entry_cost_without_a_ledger_line_are_reported_at_their_dates()
    {
        await InTransactionAsync(async (connection, scaffold) =>
        {
            // May: an entry cost of 7.00 with no INVENTORY line; June: an INVENTORY line of 7.00 balances the cumulative totals again, so only May is off.
            Guid may = await JournalEntryAsync(connection, scaffold, "JE2026-000001", "2026-05-10");
            await ExecuteAsync(connection, InventoryEntrySql(scaffold, "7", "7.00", "2026-05-10", may));
            Guid june = await JournalEntryAsync(connection, scaffold, "JE2026-000002", June);
            await ExecuteAsync(connection, JournalLineSql(june, 1, Inventory, "INVENTORY", "7.00", "7.00"));
            await ExecuteAsync(connection, JournalLineSql(june, 2, Adjustment, "INVENTORY_ADJUSTMENT", "-7.00", "-7.00"));

            IReadOnlyList<string> rows = await InvariantQueries.RowsAsync(connection, "I-06", Ct);
            string row = Assert.Single(rows);
            Assert.Contains("posting_date=05/10/2026", row, StringComparison.Ordinal);
            Assert.Contains("ledger_balance=0", row, StringComparison.Ordinal);
            Assert.Contains("inventory_cost=7.0000", row, StringComparison.Ordinal);

            // July: an INVENTORY line of 1.00 with no entry behind it is off from July on.
            Guid july = await JournalEntryAsync(connection, scaffold, "JE2026-000003", "2026-07-01");
            await ExecuteAsync(connection, JournalLineSql(july, 1, Inventory, "INVENTORY", "1.00", "1.00"));
            await ExecuteAsync(connection, JournalLineSql(july, 2, Adjustment, "INVENTORY_ADJUSTMENT", "-1.00", "-1.00"));
            IReadOnlyList<string> later = await InvariantQueries.RowsAsync(connection, "I-06", Ct);
            Assert.Equal(2, later.Count);
            Assert.Contains(later, r => r.Contains("posting_date=07/01/2026", StringComparison.Ordinal) && r.Contains("difference=1.0000", StringComparison.Ordinal));
        });
    }

    [Fact]
    public async Task I_08_a_planted_posted_document_with_a_costed_entry_and_no_journal_entry_and_one_with_a_journal_entry_and_no_cost_are_reported()
    {
        await InTransactionAsync(async (connection, scaffold) =>
        {
            // The costed entry links to a journal entry of another document, so the scaffold document has a cost and no entry of its own.
            Scaffold other = await ScaffoldAsync(connection, "OTHER");
            Guid othersEntry = await JournalEntryAsync(connection, other, "JE2026-000001");
            await ExecuteAsync(connection, InventoryEntrySql(scaffold, "2", "4.00", June, othersEntry));
            // The other document has a journal entry and no costed entry.
            IReadOnlyList<string> rows = await InvariantQueries.RowsAsync(connection, "I-08", Ct);
            Assert.Equal(2, rows.Count);
            Assert.Contains(rows, row => row.Contains($"entity_id={scaffold.Document}", StringComparison.Ordinal) && row.Contains("violation=posted document with a costed entry and no journal entry", StringComparison.Ordinal));
            Assert.Contains(rows, row => row.Contains($"entity_id={other.Document}", StringComparison.Ordinal) && row.Contains("violation=posted document without a costed entry and a journal entry", StringComparison.Ordinal));

            // A Draft is never reported, whatever it carries.
            await ExecuteAsync(connection, $"UPDATE kernel.document SET status = 'Draft' WHERE id IN ('{scaffold.Document}', '{other.Document}')");
            Assert.Empty(await InvariantQueries.RowsAsync(connection, "I-08", Ct));
        });
    }

    [Fact]
    public async Task I_08_D_74_a_planted_Reversed_document_with_a_reversing_cost_and_no_reversing_journal_entry_and_the_other_way_round_and_a_Posted_one_with_a_reversing_entry_are_reported()
    {
        await InTransactionAsync(async (connection, scaffold) =>
        {
            // Ledger rows never change (D-60), so each case plants its own rows and goes back to the savepoint.
            Guid original = await JournalEntryAsync(connection, scaffold, "JE2026-000001");
            Guid entry = await InventoryEntryAsync(connection, scaffold, "2", "4.00", original);
            await ExecuteAsync(connection, "SAVEPOINT planted");

            // The reversal at a cost, complete: reported while the document is still Posted, and not once it is Reversed.
            Guid reversing = await JournalEntryAsync(connection, scaffold, "JE2026-000002", reversalOf: original);
            await InventoryEntryAsync(connection, scaffold, "-2", "-4.00", reversing, reversalOf: entry);
            Assert.Contains($"entity_id={scaffold.Document}; table_name=kernel.document; violation=posted document with a reversing entry", await SingleRowAsync(), StringComparison.Ordinal);
            await ReversedAsync(connection, scaffold);
            Assert.Empty(await InvariantQueries.RowsAsync(connection, "I-08", Ct));
            await ExecuteAsync(connection, "ROLLBACK TO SAVEPOINT planted");

            // A reversal without a cost needs no journal entry (D-74), and one that has it is reported.
            await InventoryEntryAsync(connection, scaffold, "-2", "0", original, reversalOf: entry);
            await ReversedAsync(connection, scaffold);
            Assert.Empty(await InvariantQueries.RowsAsync(connection, "I-08", Ct));
            await JournalEntryAsync(connection, scaffold, "JE2026-000002", reversalOf: original);
            Assert.Contains("violation=reversed document without a costed reversing entry and a reversing journal entry", await SingleRowAsync(), StringComparison.Ordinal);
            await ExecuteAsync(connection, "ROLLBACK TO SAVEPOINT planted");

            // A costed reversing entry that names the original journal entry: the reversing one is missing.
            await InventoryEntryAsync(connection, scaffold, "-2", "-4.00", original, reversalOf: entry);
            await ReversedAsync(connection, scaffold);
            Assert.Contains("violation=reversed document with a costed reversing entry and no reversing journal entry", await SingleRowAsync(), StringComparison.Ordinal);

            async Task<string> SingleRowAsync() => Assert.Single(await InvariantQueries.RowsAsync(connection, "I-08", Ct));
        });
    }

    [Fact]
    public async Task I_08_D_74_the_original_rule_counts_only_original_entries_so_a_Reversed_document_without_its_original_journal_entry_is_reported()
    {
        await InTransactionAsync(async (connection, scaffold) =>
        {
            Scaffold other = await ScaffoldAsync(connection, "OTHER");
            Guid othersEntry = await JournalEntryAsync(connection, other, "JE2026-000001");
            Guid entry = await InventoryEntryAsync(connection, scaffold, "2", "4.00", othersEntry);
            Guid reversing = await JournalEntryAsync(connection, scaffold, "JE2026-000002", reversalOf: othersEntry);
            await InventoryEntryAsync(connection, scaffold, "-2", "-4.00", reversing, reversalOf: entry);
            await ReversedAsync(connection, scaffold);

            IReadOnlyList<string> rows = await InvariantQueries.RowsAsync(connection, "I-08", Ct);
            Assert.Contains("violation=posted document with a costed entry and no journal entry", Assert.Single(rows, row => row.Contains($"entity_id={scaffold.Document}", StringComparison.Ordinal)), StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task I_08_D_74_a_planted_Reversed_document_with_two_reversing_journal_entries_is_reported()
    {
        await InTransactionAsync(async (connection, scaffold) =>
        {
            Guid original = await JournalEntryAsync(connection, scaffold, "JE2026-000001");
            Guid entry = await InventoryEntryAsync(connection, scaffold, "2", "4.00", original);
            Guid reversing = await JournalEntryAsync(connection, scaffold, "JE2026-000002", reversalOf: original);
            await InventoryEntryAsync(connection, scaffold, "-2", "-4.00", reversing, reversalOf: entry);
            // The unique index refuses a second reversal of the same entry, so the extra one names the first reversal.
            await JournalEntryAsync(connection, scaffold, "JE2026-000003", reversalOf: reversing);
            await ReversedAsync(connection, scaffold);

            string row = Assert.Single(await InvariantQueries.RowsAsync(connection, "I-08", Ct));
            Assert.Contains("violation=reversed document with more than one reversing journal entry", row, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task R_LED_01_D_74_P9_7_the_database_refuses_a_second_reversing_entry_of_the_same_inventory_or_journal_entry_and_P9_1_a_status_that_does_not_match_the_reversal_fields()
    {
        await InTransactionAsync(async (connection, scaffold) =>
        {
            Guid original = await JournalEntryAsync(connection, scaffold, "JE2026-000001");
            Guid entry = await InventoryEntryAsync(connection, scaffold, "2", "4.00", original);
            Guid reversing = await JournalEntryAsync(connection, scaffold, "JE2026-000002", reversalOf: original);
            await InventoryEntryAsync(connection, scaffold, "-2", "-4.00", reversing, reversalOf: entry);

            await AssertRejectedAsync(connection, UniqueViolation, "ux_journal_entry_reversal_of", JournalEntrySql(Guid.NewGuid(), scaffold, "JE2026-000003", June, original));
            await AssertRejectedAsync(connection, UniqueViolation, "ux_inventory_entry_reversal_of", InventoryEntrySql(scaffold, "-2", "-4.00", June, reversing, reversalOf: entry));
            // Entries that reverse nothing are not limited: the indexes are partial.
            await InventoryEntryAsync(connection, scaffold, "1", "0", original);

            const string setReversed = "UPDATE kernel.document SET status = 'Reversed'";
            string where = $" WHERE id = '{scaffold.Document}'";
            await AssertRejectedAsync(connection, CheckViolation, "ck_document_reversal", setReversed + where);
            await AssertRejectedAsync(connection, CheckViolation, "ck_document_reversal", $"{setReversed}, reversed_at = now(), reversed_by = '{SystemUser}'{where}");
            await AssertRejectedAsync(connection, CheckViolation, "ck_document_reversal", $"{setReversed}, reversed_at = now(), reversal_posting_date = '{June}'{where}");
            await AssertRejectedAsync(connection, CheckViolation, "ck_document_reversal", $"UPDATE kernel.document SET reversal_posting_date = '{June}'{where}");
            await ReversedAsync(connection, scaffold);
        });
    }

    [Fact]
    public async Task I_09_a_planted_gap_a_number_beyond_the_series_counter_and_a_gapless_series_of_an_uncovered_type_are_reported()
    {
        await InTransactionAsync(async (connection, scaffold) =>
        {
            Guid series = Guid.Parse("00000000-0000-7000-8000-000000000802");
            await JournalEntryAsync(connection, scaffold, "JE2026-000001");
            await JournalEntryAsync(connection, scaffold, "JE2026-000003");
            await ExecuteAsync(connection, $"UPDATE kernel.number_series SET next_number = 4 WHERE id = '{series}'");
            IReadOnlyList<string> gap = await InvariantQueries.RowsAsync(connection, "I-09", Ct);
            string gapRow = Assert.Single(gap);
            Assert.Contains("number=2; violation=number missing (gap)", gapRow, StringComparison.Ordinal);

            await ExecuteAsync(connection, $"UPDATE kernel.number_series SET next_number = 3 WHERE id = '{series}'");
            IReadOnlyList<string> beyond = await InvariantQueries.RowsAsync(connection, "I-09", Ct);
            Assert.Equal(2, beyond.Count);
            Assert.Contains(beyond, row => row.Contains("number=3; violation=number at or above next_number", StringComparison.Ordinal));

            // A journal entry of another fiscal year is matched to its own series, never to this one: without a 2027 series it is simply not counted.
            await ExecuteAsync(connection, $"UPDATE kernel.number_series SET next_number = 4 WHERE id = '{series}'");
            await ExecuteAsync(connection, "INSERT INTO kernel.number_series (id, company_id, document_type, scope, fiscal_year_id, prefix, prefix_template, padding, next_number, gapless, type_requires_gapless, created_at, created_by, updated_at, updated_by) " +
                $"VALUES (gen_random_uuid(), '{Company}', 'INVENTORY_ADJUSTMENT', 'PerFiscalYear', '{Milestone1OrganisationFixture.FiscalYearId}', 'IAG-', 'IAG{{fiscal_year}}-', 6, 1, true, false, {Audit})");
            IReadOnlyList<string> uncovered = await InvariantQueries.RowsAsync(connection, "I-09", Ct);
            Assert.Equal(2, uncovered.Count);
            Assert.Contains(uncovered, row => row.Contains("document_type=INVENTORY_ADJUSTMENT", StringComparison.Ordinal) && row.Contains("violation=gapless series of a document type this query does not cover", StringComparison.Ordinal));
        });
    }

    [Fact]
    public async Task RR_77_I_09_a_planted_number_whose_part_after_the_prefix_is_not_1_to_18_digits_is_reported_with_its_entry()
    {
        await InTransactionAsync(async (connection, scaffold) =>
        {
            Guid letters = await JournalEntryAsync(connection, scaffold, "JE2026-00A001");
            IReadOnlyList<string> unparsable = await InvariantQueries.RowsAsync(connection, "I-09", Ct);
            string row = Assert.Single(unparsable);
            Assert.Contains("violation=number after the series prefix is not 1 to 18 digits", row, StringComparison.Ordinal);
            Assert.Contains($"journal_entry_id={letters}; entry_number=JE2026-00A001", row, StringComparison.Ordinal);

            // Nineteen digits would overflow the cast to bigint: reported, not an error.
            Guid long19 = await JournalEntryAsync(connection, scaffold, "JE2026-1234567890123456789");
            IReadOnlyList<string> tooLong = await InvariantQueries.RowsAsync(connection, "I-09", Ct);
            Assert.Equal(2, tooLong.Count);
            Assert.Contains(tooLong, line => line.Contains($"journal_entry_id={long19}; entry_number=JE2026-1234567890123456789", StringComparison.Ordinal));
        });
    }

    [Fact]
    public async Task RR_77_I_09_a_planted_journal_entry_number_outside_every_gapless_series_of_its_company_is_reported()
    {
        await InTransactionAsync(async (connection, scaffold) =>
        {
            Guid outside = await JournalEntryAsync(connection, scaffold, "XX-000001");
            IReadOnlyList<string> rows = await InvariantQueries.RowsAsync(connection, "I-09", Ct);
            string row = Assert.Single(rows);
            Assert.Contains("violation=journal entry number matches no gapless series of its company", row, StringComparison.Ordinal);
            Assert.Contains($"journal_entry_id={outside}; entry_number=XX-000001", row, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task RR_77_I_09_a_planted_entry_with_the_prefix_of_a_series_of_another_fiscal_year_is_reported()
    {
        await InTransactionAsync(async (connection, scaffold) =>
        {
            // A fiscal year 2027 without a series of its own; the entry carries the prefix of the 2026 series (JE2026-, per fiscal year).
            Guid year = Guid.NewGuid();
            Guid period = Guid.NewGuid();
            Guid entry = Guid.NewGuid();
            await ExecuteAsync(connection, $"INSERT INTO kernel.fiscal_year (id, company_id, code, start_date, end_date, status, created_at, created_by, updated_at, updated_by) VALUES ('{year}', '{Company}', 'P2027', '2027-01-01', '2027-12-31', 'Open', {Audit})");
            await ExecuteAsync(connection, $"INSERT INTO kernel.fiscal_period (id, fiscal_year_id, company_id, period_number, start_date, end_date, status, created_at, created_by, updated_at, updated_by) VALUES ('{period}', '{year}', '{Company}', 1, '2027-01-01', '2027-01-31', 'Open', {Audit})");
            await ExecuteAsync(connection, $"INSERT INTO kernel.journal_entry (id, company_id, entry_number, fiscal_period_id, posting_date, document_date, source_document_id, command_id, description, recorded_at, recorded_by) VALUES ('{entry}', '{Company}', 'JE2026-000005', '{period}', '2027-01-15', '2027-01-15', '{scaffold.Document}', gen_random_uuid(), 'Planted entry', now(), '{SystemUser}')");

            IReadOnlyList<string> rows = await InvariantQueries.RowsAsync(connection, "I-09", Ct);
            string row = Assert.Single(rows);
            Assert.Contains("violation=journal entry number matches no gapless series of its company and fiscal year", row, StringComparison.Ordinal);
            Assert.Contains($"journal_entry_id={entry}; entry_number=JE2026-000005", row, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task I_15_a_planted_item_with_stock_and_no_reported_row_and_a_company_total_without_a_ledger_balance_are_reported()
    {
        await InTransactionAsync(async (connection, scaffold) =>
        {
            // The cost state says 2 worth 10.00 and there is no balance row: the view reports nothing for the item; the company total of 0 still matches the empty ledger.
            await ExecuteAsync(connection, CostStateSql(scaffold, "2", "10.00"));
            IReadOnlyList<string> noRow = await InvariantQueries.RowsAsync(connection, "I-15", Ct);
            Assert.Contains("violation=item with stock and no reported row", Assert.Single(noRow), StringComparison.Ordinal);

            // A balance of 2 behind it: the view reports 10.00, the item ties, the company total of 10.00 has no INVENTORY balance behind it.
            await ExecuteAsync(connection, StockBalanceSql(scaffold, Warehouse, "Available", "2"));
            IReadOnlyList<string> noLedger = await InvariantQueries.RowsAsync(connection, "I-15", Ct);
            Assert.Contains("violation=reported company total differs from the INVENTORY balance", Assert.Single(noLedger), StringComparison.Ordinal);

            // Three parts cannot be planted. A negative reported value needs a negative balance or cost state value, which the database
            // refuses (ck_stock_balance_on_hand of RR-47, ck_item_cost_state_value). The reported values always sum to the item cost
            // state value, since the remainder of the truncated shares goes to one warehouse (a cost state quantity of 4 behind a
            // balance of 2 still reports the full 10.00), and a warehouse with no stock on hand never has a row (HAVING on hand <> 0;
            // ReportingModel, D-54). StockByWarehouseViewTests prove them on real postings; the query keeps the checks so that a
            // changed view or a relaxed constraint cannot pass unnoticed. The test below shows the negative part on a changed view.
            await AssertRejectedAsync(connection, CheckViolation, "ck_stock_balance_on_hand", $"UPDATE kernel.stock_balance SET on_hand_base = -2 WHERE item_id = '{scaffold.Item}'");
            await ExecuteAsync(connection, $"UPDATE kernel.item_cost_state SET quantity_base = 4 WHERE item_id = '{scaffold.Item}'");
            IReadOnlyList<string> structural = await InvariantQueries.RowsAsync(connection, "I-15", Ct);
            Assert.DoesNotContain(structural, row => row.Contains("violation=reported values do not sum", StringComparison.Ordinal));
            Assert.DoesNotContain(structural, row => row.Contains("violation=negative reported warehouse value", StringComparison.Ordinal));
            Assert.DoesNotContain(structural, row => row.Contains("violation=reported row for a warehouse without stock", StringComparison.Ordinal));
        });
    }

    [Fact]
    public async Task I_15_a_view_that_reports_an_item_without_a_cost_state_is_reported()
    {
        await InTransactionAsync(async (connection, scaffold) =>
        {
            // RT-14: the view joins the cost state, so no row can show this part of the query; a changed view can, and that is what the part
            // is for. In this transaction only, which is rolled back, the view reports the balances as they are.
            await ExecuteAsync(connection, StockBalanceSql(scaffold, Warehouse, "Available", "2"));
            Assert.Empty(await InvariantQueries.RowsAsync(connection, "I-15", Ct));
            await ExecuteAsync(connection, "ALTER VIEW reporting.stock_by_warehouse RENAME TO stock_by_warehouse_as_migrated");
            await ExecuteAsync(connection,
                """
                CREATE VIEW reporting.stock_by_warehouse AS
                SELECT company_id, item_id, warehouse_id, sum(on_hand_base) AS on_hand_total, 0::numeric AS stock_value
                FROM kernel.stock_balance
                GROUP BY company_id, item_id, warehouse_id
                """);
            string row = Assert.Single(await InvariantQueries.RowsAsync(connection, "I-15", Ct));
            Assert.Contains("violation=reported rows for an item without a cost state", row, StringComparison.Ordinal);
            Assert.Contains($"item_id={scaffold.Item}", row, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task I_15_D_54_a_view_that_reports_a_negative_warehouse_value_is_reported_although_the_values_sum_to_the_cost_state()
    {
        await InTransactionAsync(async (connection, scaffold) =>
        {
            // Two warehouses with 1 each, a cost state of 10.00 and an INVENTORY balance of 10.00: every sum ties.
            Guid entry = await JournalEntryAsync(connection, scaffold, "JE2026-000001");
            await ExecuteAsync(connection, JournalLineSql(entry, 1, Inventory, "INVENTORY", "10.00", "10.00"));
            await ExecuteAsync(connection, CostStateSql(scaffold, "2", "10.00"));
            await ExecuteAsync(connection, StockBalanceSql(scaffold, Warehouse, "Available", "1"));
            await ExecuteAsync(connection, StockBalanceSql(scaffold, scaffold.OtherWarehouse, "Available", "1"));
            Assert.Empty(await InvariantQueries.RowsAsync(connection, "I-15", Ct));

            // In this transaction only, as above: the view reports 15.00 and -5.00, so the sums still tie and only the sign is wrong.
            await ExecuteAsync(connection, "ALTER VIEW reporting.stock_by_warehouse RENAME TO stock_by_warehouse_as_migrated");
            await ExecuteAsync(connection,
                $"""
                CREATE VIEW reporting.stock_by_warehouse AS
                SELECT company_id, item_id, warehouse_id, sum(on_hand_base) AS on_hand_total, CASE WHEN warehouse_id = '{Warehouse}' THEN 15.00 ELSE -5.00 END AS stock_value
                FROM kernel.stock_balance
                GROUP BY company_id, item_id, warehouse_id
                """);
            string row = Assert.Single(await InvariantQueries.RowsAsync(connection, "I-15", Ct));
            Assert.Contains("violation=negative reported warehouse value", row, StringComparison.Ordinal);
            Assert.Contains($"item_id={scaffold.Item}", row, StringComparison.Ordinal);
        });
    }

    // ---- scaffolding: the parents a planted row needs, written as the table owner ------------------------------

    // ---- I-16 (MC-5, merge controls task) -------------------------------------------------------------------------

    [Fact]
    public async Task I_16_a_reversal_of_the_same_document_with_the_opposite_quantity_is_no_violation_whatever_its_cost() =>
        await InTransactionAsync(async (connection, scaffold) =>
        {
            Guid original = await JournalEntryAsync(connection, scaffold, "I16-1");
            Guid reversing = await JournalEntryAsync(connection, scaffold, "I16-2", reversalOf: original);
            Guid line = await InventoryEntryAsync(connection, scaffold, "3", "30.00", original);
            // P9-6: an inbound line is reversed at the moving average, so another cost is right.
            await InventoryEntryAsync(connection, scaffold, "-3", "-27.50", reversing, line);
            await ReversedAsync(connection, scaffold);
            Assert.Empty(await InvariantQueries.RowsAsync(connection, "I-16", Ct));
        });

    [Fact]
    public async Task I_16_reports_every_broken_part_of_a_planted_reversing_journal_entry() =>
        await InTransactionAsync(async (connection, scaffold) =>
        {
            Guid original = await JournalEntryAsync(connection, scaffold, "I16-1");
            await ExecuteAsync(connection, "SAVEPOINT part");

            await JournalEntryAsync(connection, scaffold, "I16-2", reversalOf: original);
            await AssertPartAsync(connection, "reversing journal entry of a document that is not Reversed");

            Scaffold other = await ScaffoldAsync(connection, "OTHER");
            await ReversedAsync(connection, other);
            await JournalEntryAsync(connection, other, "I16-2", reversalOf: original);
            await AssertPartAsync(connection, "reversing journal entry of an entry of another document");

            await ReversedAsync(connection, scaffold);
            Guid reversing = await JournalEntryAsync(connection, scaffold, "I16-2", reversalOf: original);
            await JournalEntryAsync(connection, scaffold, "I16-3", reversalOf: reversing);
            await AssertPartAsync(connection, "reversing journal entry of a reversing entry");

            // A document, and so an entry of it, has one company (fk_journal_entry_source_document_company): another company is always another document too.
            await InOtherCompanyAsync(connection, scaffold, original);
            await AssertPartAsync(connection, "reversing journal entry of an entry of another company", "reversing journal entry of an entry of another document");
        });

    [Fact]
    public async Task I_16_reports_every_broken_part_of_a_planted_reversing_inventory_entry() =>
        await InTransactionAsync(async (connection, scaffold) =>
        {
            Guid entry = await JournalEntryAsync(connection, scaffold, "I16-1");
            Guid original = await InventoryEntryAsync(connection, scaffold, "3", "30.00", entry);
            await ExecuteAsync(connection, "SAVEPOINT part");

            await InventoryEntryAsync(connection, scaffold, "-3", "-30.00", entry, original);
            await AssertPartAsync(connection, "reversing inventory entry of a document that is not Reversed");

            await ReversedAsync(connection, scaffold);
            await InventoryEntryAsync(connection, scaffold, "-2", "-20.00", entry, original);
            await AssertPartAsync(connection, "reversing inventory entry without the opposite quantity");

            await ReversedAsync(connection, scaffold);
            await ExecuteAsync(connection, InventoryEntrySql(scaffold, "-3", "-30.00", June, entry, warehouse: scaffold.OtherWarehouse, reversalOf: original));
            await AssertPartAsync(connection, "reversing inventory entry of an entry of another warehouse");

            await ReversedAsync(connection, scaffold);
            await ExecuteAsync(connection, InventoryEntrySql(scaffold, "-3", "-30.00", June, entry, stockStatus: "Blocked", reversalOf: original));
            await AssertPartAsync(connection, "reversing inventory entry of an entry of another stock status");

            // D-76 (step 12): the original has no lot, so a reversing entry with one is of another lot; and the other way round.
            await ReversedAsync(connection, scaffold);
            Guid lot = await LotAsync(connection, scaffold.Item, "I16-LOT");
            await ExecuteAsync(connection, InventoryEntrySql(scaffold, "-3", "-30.00", June, entry, reversalOf: original, lot: lot));
            await AssertPartAsync(connection, "reversing inventory entry of an entry of another lot");

            await ReversedAsync(connection, scaffold);
            lot = await LotAsync(connection, scaffold.Item, "I16-LOT");
            Guid ofLot = Guid.NewGuid();
            await ExecuteAsync(connection, InventoryEntrySql(scaffold, "3", "30.00", June, entry, id: ofLot, lot: lot));
            await InventoryEntryAsync(connection, scaffold, "-3", "-30.00", entry, ofLot);
            await AssertPartAsync(connection, "reversing inventory entry of an entry of another lot");

            await ReversedAsync(connection, scaffold);
            Scaffold otherItem = await ScaffoldAsync(connection, "ITEM");
            await InventoryEntryAsync(connection, scaffold with { Item = otherItem.Item }, "-3", "-30.00", entry, original);
            await AssertPartAsync(connection, "reversing inventory entry of an entry of another item");

            await ReversedAsync(connection, scaffold);
            Guid secondLine = Guid.NewGuid();
            await ExecuteAsync(connection, $"INSERT INTO kernel.document_line (id, company_id, document_id, line_number, line_type, item_id, description, quantity, unit_code, quantity_base, warehouse_id, stock_status, line_status, created_at, created_by, updated_at, updated_by) SELECT '{secondLine}', company_id, document_id, 2, line_type, item_id, description, quantity, unit_code, quantity_base, warehouse_id, stock_status, line_status, {Audit} FROM kernel.document_line WHERE id = '{scaffold.Line}'");
            await InventoryEntryAsync(connection, scaffold with { Line = secondLine }, "-3", "-30.00", entry, original);
            await AssertPartAsync(connection, "reversing inventory entry of an entry of another document line");

            Scaffold otherDocument = await ScaffoldAsync(connection, "DOC");
            await ReversedAsync(connection, otherDocument);
            await InventoryEntryAsync(connection, scaffold with { Line = otherDocument.Line }, "-3", "-30.00", entry, original);
            await AssertPartAsync(connection, "reversing inventory entry of an entry of another document", "reversing inventory entry of an entry of another document line");

            await ReversedAsync(connection, scaffold);
            Guid reversing = await InventoryEntryAsync(connection, scaffold, "-3", "-30.00", entry, original);
            await InventoryEntryAsync(connection, scaffold, "3", "30.00", entry, reversing);
            await AssertPartAsync(connection, "reversing inventory entry of a reversing entry");

            // The foreign keys give another company its own warehouse, document and line, so all four parts are reported.
            (Scaffold other, Guid otherEntry) = await InOtherCompanyAsync(connection, scaffold, reversalOf: null);
            await ExecuteAsync(connection, ForOtherCompany(InventoryEntrySql(other, "-3", "-30.00", June, otherEntry, reversalOf: original)));
            await AssertPartAsync(connection, "reversing inventory entry of an entry of another company", "reversing inventory entry of an entry of another document",
                "reversing inventory entry of an entry of another document line", "reversing inventory entry of an entry of another warehouse");
        });

    // ---- manual journals (milestone 2 step 11, P11-10) --------------------------------------------------------------

    [Fact]
    public async Task I_08_D_75_P11_10_a_planted_manual_journal_without_its_one_original_or_its_one_reversing_journal_entry_is_reported()
    {
        await InTransactionAsync(async (connection, _) =>
        {
            Scaffold journal = await ManualJournalAsync(connection, "MJ2026-000001", reversed: false);
            Assert.Equal(["posted document of a type that posts to the general ledger only and no journal entry"], await DocumentViolationsAsync(connection, "I-08", journal));

            Guid original = await JournalEntryAsync(connection, journal, "JE2026-000001");
            Assert.Empty(await DocumentViolationsAsync(connection, "I-08", journal));
            await ReversedAsync(connection, journal);
            Assert.Equal(["reversed document of a type that posts to the general ledger only and no reversing journal entry"], await DocumentViolationsAsync(connection, "I-08", journal));

            await JournalEntryAsync(connection, journal, "JE2026-000002", reversalOf: original);
            Assert.Empty(await DocumentViolationsAsync(connection, "I-08", journal));
            await JournalEntryAsync(connection, journal, "JE2026-000003");
            Assert.Equal(["posted document with more than one journal entry"], await DocumentViolationsAsync(connection, "I-08", journal));
        });
    }

    [Fact]
    public async Task I_09_D_75_P11_10_a_planted_gap_a_number_beyond_the_counter_and_a_number_of_no_series_of_the_manual_journals_are_reported()
    {
        await InTransactionAsync(async (connection, _) =>
        {
            Guid series = Themis.Kernel.Documents.Milestone1NumberSeriesFixture.ManualJournalSeriesId;
            await ManualJournalAsync(connection, "MJ2026-000001", reversed: false);
            // A reversal keeps the number, so a Reversed document counts as the Posted one it was (D-74).
            await ManualJournalAsync(connection, "MJ2026-000003", reversed: true);
            await ExecuteAsync(connection, $"UPDATE kernel.number_series SET next_number = 4 WHERE id = '{series}'");
            string gap = Assert.Single(await InvariantQueries.RowsAsync(connection, "I-09", Ct));
            Assert.Contains("document_type=MANUAL_JOURNAL", gap, StringComparison.Ordinal);
            Assert.Contains("number=2; violation=number missing (gap)", gap, StringComparison.Ordinal);

            await ManualJournalAsync(connection, "MJ2026-000002", reversed: false);
            Assert.Empty(await InvariantQueries.RowsAsync(connection, "I-09", Ct));
            await ExecuteAsync(connection, $"UPDATE kernel.number_series SET next_number = 3 WHERE id = '{series}'");
            Assert.Contains("number=3; violation=number at or above next_number", Assert.Single(await InvariantQueries.RowsAsync(connection, "I-09", Ct)), StringComparison.Ordinal);

            await ExecuteAsync(connection, $"UPDATE kernel.number_series SET next_number = 4 WHERE id = '{series}'");
            Scaffold letters = await ManualJournalAsync(connection, "MJ2026-00A004", reversed: false);
            Scaffold outside = await ManualJournalAsync(connection, "XX-000001", reversed: false);
            IReadOnlyList<string> rows = await InvariantQueries.RowsAsync(connection, "I-09", Ct);
            Assert.Equal(2, rows.Count);
            Assert.Contains(rows, row => row.Contains("violation=number after the series prefix is not 1 to 18 digits", StringComparison.Ordinal) && row.Contains($"document_id={letters.Document}; document_number=MJ2026-00A004", StringComparison.Ordinal));
            Assert.Contains(rows, row => row.Contains("violation=document number matches no gapless series of its type, company and fiscal year", StringComparison.Ordinal) && row.Contains($"document_id={outside.Document}; document_number=XX-000001", StringComparison.Ordinal));
        });
    }

    [Fact]
    public async Task I_09_D_75_P11_10_a_planted_duplicate_and_a_number_of_another_fiscal_years_series_of_the_manual_journals_are_reported()
    {
        await InTransactionAsync(async (connection, _) =>
        {
            Guid series = Themis.Kernel.Documents.Milestone1NumberSeriesFixture.ManualJournalSeriesId;
            await ManualJournalAsync(connection, "MJ2026-000001", reversed: false);
            await ExecuteAsync(connection, $"UPDATE kernel.number_series SET next_number = 2 WHERE id = '{series}'");
            // The index refuses the same text; the same number with another padding passes it, so the query must report that one.
            Scaffold padded = await ManualJournalAsync(connection, "MJ2026-1", reversed: false);
            await AssertRejectedAsync(connection, UniqueViolation, "ux_document_company_type_number", $"UPDATE kernel.document SET document_number = 'MJ2026-000001' WHERE id = '{padded.Document}'");
            Assert.Contains("document_type=MANUAL_JOURNAL; prefix=MJ2026-; number=1; violation=number taken more than once (duplicate)", Assert.Single(await InvariantQueries.RowsAsync(connection, "I-09", Ct)), StringComparison.Ordinal);
            await ExecuteAsync(connection, $"DELETE FROM kernel.document WHERE id = '{padded.Document}'");
            Assert.Empty(await InvariantQueries.RowsAsync(connection, "I-09", Ct));

            // A series of fiscal year 2027 hands out MJ2027-; a journal posted in June 2026 must not carry its number.
            Guid year = Guid.NewGuid();
            await ExecuteAsync(connection, $"INSERT INTO kernel.fiscal_year (id, company_id, code, start_date, end_date, status, created_at, created_by, updated_at, updated_by) VALUES ('{year}', '{Company}', '2027', '2027-01-01', '2027-12-31', 'Open', {Audit})");
            await ExecuteAsync(connection, $"INSERT INTO kernel.number_series (id, company_id, document_type, scope, fiscal_year_id, prefix, prefix_template, next_number, padding, gapless, type_requires_gapless, created_at, created_by, updated_at, updated_by) SELECT gen_random_uuid(), company_id, document_type, scope, '{year}', 'MJ2027-', prefix_template, 1, padding, gapless, type_requires_gapless, {Audit} FROM kernel.number_series WHERE id = '{series}'");
            Assert.Empty(await InvariantQueries.RowsAsync(connection, "I-09", Ct));
            Scaffold other = await ManualJournalAsync(connection, "MJ2027-000001", reversed: false);
            string row = Assert.Single(await InvariantQueries.RowsAsync(connection, "I-09", Ct));
            Assert.Contains("violation=document number matches no gapless series of its type, company and fiscal year", row, StringComparison.Ordinal);
            Assert.Contains($"document_id={other.Document}; document_number=MJ2027-000001", row, StringComparison.Ordinal);
        });
    }

    [Fact]
    public async Task I_17_R_ACC_01_D_75_a_planted_journal_line_without_an_account_role_on_a_control_account_is_reported_and_one_with_a_role_or_on_another_account_is_not()
    {
        await InTransactionAsync(async (connection, _) =>
        {
            Scaffold journal = await ManualJournalAsync(connection, "MJ2026-000001", reversed: false);
            Guid entry = await JournalEntryAsync(connection, journal, "JE2026-000001");
            string RolelessLineSql(int number, Guid account, string amount) => JournalLineSql(entry, number, account, "-", amount, amount).Replace("'-'", "NULL", StringComparison.Ordinal);
            await ExecuteAsync(connection, JournalLineSql(entry, 1, Inventory, "INVENTORY", "10.00", "10.00"));
            await ExecuteAsync(connection, RolelessLineSql(2, Adjustment, "-20.00"));
            Assert.Empty(await InvariantQueries.RowsAsync(connection, "I-17", Ct));

            await ExecuteAsync(connection, RolelessLineSql(3, Inventory, "10.00"));

            string row = Assert.Single(await InvariantQueries.RowsAsync(connection, "I-17", Ct));
            Assert.Contains($"journal_entry_id={entry}", row, StringComparison.Ordinal);
            Assert.Contains($"account_id={Inventory}; violation=line without an account role on a control account", row, StringComparison.Ordinal);
        });
    }

    // ---- lots (milestone 2 step 12, P12-12) -------------------------------------------------------------------------

    [Fact]
    public async Task I_18_D_76_a_planted_entry_and_balance_of_a_lot_tracked_item_without_a_lot_are_reported_and_those_with_one_are_not() =>
        await InTransactionAsync(async (connection, scaffold) =>
        {
            await ExecuteAsync(connection, $"UPDATE kernel.item SET lot_tracking = 'Required' WHERE id = '{scaffold.Item}'");
            Guid lot = await LotAsync(connection, scaffold.Item, "I18-LOT");
            Guid journal = await JournalEntryAsync(connection, scaffold, "I18-1");
            await ExecuteAsync(connection, InventoryEntrySql(scaffold, "3", "30.00", June, journal, lot: lot));
            await ExecuteAsync(connection, StockBalanceSql(scaffold, Warehouse, "Available", "3", lot));
            Assert.Empty(await InvariantQueries.RowsAsync(connection, "I-18", Ct));

            Guid entry = await InventoryEntryAsync(connection, scaffold, "2", "20.00", journal);
            string row = Assert.Single(await InvariantQueries.RowsAsync(connection, "I-18", Ct));
            Assert.Contains($"entity_id={entry}; table_name=kernel.inventory_entry; violation=row of a lot-tracked item without a lot", row, StringComparison.Ordinal);

            await ExecuteAsync(connection, StockBalanceSql(scaffold, Warehouse, "Available", "2"));
            IReadOnlyList<string> rows = await InvariantQueries.RowsAsync(connection, "I-18", Ct);
            Assert.Equal(2, rows.Count);
            Assert.Contains("table_name=kernel.stock_balance; violation=row of a lot-tracked item without a lot", rows[1], StringComparison.Ordinal);
        });

    [Fact]
    public async Task I_18_D_76_a_planted_entry_and_balance_with_a_lot_of_an_item_that_is_not_lot_tracked_are_reported_and_those_without_one_are_not() =>
        await InTransactionAsync(async (connection, scaffold) =>
        {
            // The commands create no lot for such an item (item_not_lot_tracked); it is planted as the table owner.
            Guid lot = await LotAsync(connection, scaffold.Item, "I18-LOT");
            Guid journal = await JournalEntryAsync(connection, scaffold, "I18-1");
            await InventoryEntryAsync(connection, scaffold, "3", "30.00", journal);
            await ExecuteAsync(connection, StockBalanceSql(scaffold, Warehouse, "Available", "3"));
            Assert.Empty(await InvariantQueries.RowsAsync(connection, "I-18", Ct));

            await ExecuteAsync(connection, InventoryEntrySql(scaffold, "2", "20.00", June, journal, lot: lot));
            string row = Assert.Single(await InvariantQueries.RowsAsync(connection, "I-18", Ct));
            Assert.Contains("table_name=kernel.inventory_entry; violation=row with a lot of an item that is not lot-tracked", row, StringComparison.Ordinal);

            await ExecuteAsync(connection, StockBalanceSql(scaffold, Warehouse, "Available", "2", lot));
            IReadOnlyList<string> rows = await InvariantQueries.RowsAsync(connection, "I-18", Ct);
            Assert.Equal(2, rows.Count);
            Assert.Contains("table_name=kernel.stock_balance; violation=row with a lot of an item that is not lot-tracked", rows[1], StringComparison.Ordinal);
        });

    [Fact]
    public async Task D_76_the_foreign_keys_refuse_a_line_an_entry_and_a_balance_with_a_lot_of_another_item_and_a_line_with_a_lot_and_no_item() =>
        await InTransactionAsync(async (connection, scaffold) =>
        {
            Scaffold other = await ScaffoldAsync(connection, "LOTITEM");
            Guid lot = await LotAsync(connection, other.Item, "OTHER-LOT");
            Guid journal = await JournalEntryAsync(connection, scaffold, "D76-1");
            await AssertRejectedAsync(connection, "23503", "fk_document_line_lot_item", $"UPDATE kernel.document_line SET lot_id = '{lot}' WHERE id = '{scaffold.Line}'");
            await AssertRejectedAsync(connection, "23503", "fk_inventory_entry_lot_item", InventoryEntrySql(scaffold, "1", "1.00", June, journal, lot: lot));
            await AssertRejectedAsync(connection, "23503", "fk_stock_balance_lot_item", StockBalanceSql(scaffold, Warehouse, "Available", "1", lot));
            // MATCH SIMPLE lets a lot without an item pass the foreign key, so a check refuses it.
            await AssertRejectedAsync(connection, CheckViolation, "ck_document_line_lot_item", $"UPDATE kernel.document_line SET lot_id = '{lot}', item_id = NULL, line_type = 'Text' WHERE id = '{scaffold.Line}'");
            await AssertRejectedAsync(connection, UniqueViolation, "ux_lot_item_lot_number", LotSql(Guid.NewGuid(), other.Item, "OTHER-LOT"));
            await AssertRejectedAsync(connection, CheckViolation, "ck_lot_status", $"UPDATE kernel.lot SET status = 'Quarantined' WHERE id = '{lot}'");
        });

    // ---- entries against their document line (hardening release H-1, H1-6) ------------------------------------------------

    [Fact]
    public async Task I_19_R_INV_01_D_76_a_planted_entry_of_another_item_warehouse_or_lot_than_its_line_or_of_a_Cancelled_line_is_reported_reversing_or_not() =>
        await InTransactionAsync(async (connection, scaffold) =>
        {
            Scaffold other = await ScaffoldAsync(connection, "I19ITEM");
            Guid lot = await LotAsync(connection, scaffold.Item, "I19-LOT");
            Guid otherLot = await LotAsync(connection, scaffold.Item, "I19-OTHER");
            Guid journal = await JournalEntryAsync(connection, scaffold, "I19-1");
            Guid original = await InventoryEntryAsync(connection, scaffold, "3", "30.00", journal);
            Assert.Empty(await InvariantQueries.RowsAsync(connection, "I-19", Ct));
            await ExecuteAsync(connection, "SAVEPOINT part");

            await PlantedAsync(scaffold with { Item = other.Item }, "entry of another item than its document line");
            await PlantedAsync(scaffold, "entry of another warehouse than its document line", warehouse: scaffold.OtherWarehouse);
            await PlantedAsync(scaffold, "entry of another lot than its document line", lot: lot);
            // A reversing entry is held to its line too.
            await PlantedAsync(scaffold, "entry of another warehouse than its document line", warehouse: scaffold.OtherWarehouse, reversalOf: original);

            // The line names a lot: the entry of that lot is right, one of another lot and one without a lot are not.
            Scaffold lotLine = scaffold with { Document = Guid.NewGuid(), Line = Guid.NewGuid() };
            await ExecuteAsync(connection, DocumentSql(lotLine, "I19-LOTLINE"));
            await ExecuteAsync(connection, $"UPDATE kernel.document_line SET lot_id = '{lot}' WHERE id = '{lotLine.Line}'");
            await ExecuteAsync(connection, InventoryEntrySql(lotLine, "1", "0", June, journal, lot: lot));
            Assert.Empty(await InvariantQueries.RowsAsync(connection, "I-19", Ct));
            await ExecuteAsync(connection, "SAVEPOINT part");
            await PlantedAsync(lotLine, "entry of another lot than its document line", lot: otherLot);
            await PlantedAsync(lotLine, "entry of another lot than its document line");

            await ExecuteAsync(connection, $"UPDATE kernel.document_line SET line_status = 'Cancelled' WHERE id = '{scaffold.Line}'");
            await AssertReportedAsync(connection, "I-19", $"entity_id={original}; table_name=kernel.inventory_entry; violation=entry of a Cancelled document line");

            async Task PlantedAsync(Scaffold line, string violation, Guid? warehouse = null, Guid? lot = null, Guid? reversalOf = null)
            {
                Guid entry = Guid.NewGuid();
                await ExecuteAsync(connection, InventoryEntrySql(line, "-3", "0", June, journal, warehouse: warehouse, id: entry, reversalOf: reversalOf, lot: lot));
                await AssertReportedAsync(connection, "I-19", $"entity_id={entry}; table_name=kernel.inventory_entry; violation={violation}");
            }
        });

    [Fact]
    public async Task I_19_R_INV_08_a_planted_to_status_on_a_line_of_another_document_type_is_reported_whatever_the_documents_status() =>
        await InTransactionAsync(async (connection, scaffold) =>
        {
            await ExecuteAsync(connection, $"UPDATE kernel.document_line SET to_stock_status = 'Blocked' WHERE id = '{scaffold.Line}'");
            string expected = $"entity_id={scaffold.Line}; table_name=kernel.document_line; violation=line with a to-status of a document that is not a stock status change";
            Assert.Contains(expected, Assert.Single(await InvariantQueries.RowsAsync(connection, "I-19", Ct)), StringComparison.Ordinal);

            await ExecuteAsync(connection, $"UPDATE kernel.document SET status = 'Draft' WHERE id = '{scaffold.Document}'");
            Assert.Contains(expected, Assert.Single(await InvariantQueries.RowsAsync(connection, "I-19", Ct)), StringComparison.Ordinal);

            await ExecuteAsync(connection, $"UPDATE kernel.document SET document_type = 'STOCK_STATUS_CHANGE' WHERE id = '{scaffold.Document}'");
            Assert.Empty(await InvariantQueries.RowsAsync(connection, "I-19", Ct));
        });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task I_19_R_INV_08_every_broken_part_of_the_entries_of_a_planted_Posted_or_Reversed_status_change_line_is_reported(bool reversed) =>
        await InTransactionAsync(async (connection, scaffold) =>
        {
            const string Count = "status change line without exactly two original entries";
            const string Out = "status change line without one entry of its quantity out of its stock status";
            const string In = "status change line without one entry of its quantity into its to-status";
            Guid journal = await JournalEntryAsync(connection, scaffold, "I19-1");
            // Two units from Available to Blocked; a Draft needs no entries, and neither does a Cancelled line.
            await ExecuteAsync(connection, $"UPDATE kernel.document_line SET quantity = 2, quantity_base = 2, to_stock_status = 'Blocked' WHERE id = '{scaffold.Line}'");
            await ExecuteAsync(connection, $"UPDATE kernel.document SET document_type = 'STOCK_STATUS_CHANGE', status = 'Draft' WHERE id = '{scaffold.Document}'");
            Assert.Empty(await InvariantQueries.RowsAsync(connection, "I-19", Ct));
            await ExecuteAsync(connection, $"UPDATE kernel.document SET status = 'Posted' WHERE id = '{scaffold.Document}'");
            if (reversed)
            {
                await ReversedAsync(connection, scaffold);
            }

            await ExecuteAsync(connection, $"UPDATE kernel.document_line SET line_status = 'Cancelled' WHERE id = '{scaffold.Line}'");
            Assert.Empty(await InvariantQueries.RowsAsync(connection, "I-19", Ct));
            await ExecuteAsync(connection, $"UPDATE kernel.document_line SET line_status = 'Open' WHERE id = '{scaffold.Line}'");
            await ExecuteAsync(connection, "SAVEPOINT part");

            await EntriesAsync([], Count, Out, In);
            await EntriesAsync([("-2", "Available")], Count, In);
            await EntriesAsync([("2", "Blocked")], Count, Out);
            await EntriesAsync([("-2", "Available"), ("2", "Blocked"), ("1", "Blocked")], Count);
            await EntriesAsync([("-2", "Available"), ("2", "Blocked"), ("2", "Blocked")], Count, In);
            // Two entries: a wrong status, a wrong quantity and the wrong direction, each on one side, then the move the other way round.
            await EntriesAsync([("-2", "Blocked"), ("2", "Blocked")], Out);
            await EntriesAsync([("-2", "Available"), ("2", "Available")], In);
            await EntriesAsync([("-1", "Available"), ("2", "Blocked")], Out);
            await EntriesAsync([("-2", "Available"), ("1", "Blocked")], In);
            await EntriesAsync([("2", "Available"), ("2", "Blocked")], Out);
            await EntriesAsync([("-2", "Available"), ("-2", "Blocked")], In);
            await EntriesAsync([("2", "Available"), ("-2", "Blocked")], Out, In);

            // The right two are no violation, and entries that reverse them are not counted.
            Guid entryOut = Guid.NewGuid();
            Guid entryIn = Guid.NewGuid();
            await ExecuteAsync(connection, InventoryEntrySql(scaffold, "-2", "0", June, journal, id: entryOut));
            await ExecuteAsync(connection, InventoryEntrySql(scaffold, "2", "0", June, journal, "Blocked", id: entryIn));
            Assert.Empty(await InvariantQueries.RowsAsync(connection, "I-19", Ct));
            await ExecuteAsync(connection, InventoryEntrySql(scaffold, "2", "0", June, journal, reversalOf: entryOut));
            await ExecuteAsync(connection, InventoryEntrySql(scaffold, "-2", "0", June, journal, "Blocked", reversalOf: entryIn));
            Assert.Empty(await InvariantQueries.RowsAsync(connection, "I-19", Ct));

            async Task EntriesAsync((string Quantity, string Status)[] entries, params string[] violations)
            {
                foreach ((string quantity, string status) in entries)
                {
                    await ExecuteAsync(connection, InventoryEntrySql(scaffold, quantity, "0", June, journal, status));
                }

                await AssertReportedAsync(connection, "I-19", [.. violations.Select(violation => $"entity_id={scaffold.Line}; table_name=kernel.document_line; violation={violation}")]);
            }
        });

    [Fact]
    public async Task I_20_R_INV_06_R_ACC_01_D_91_a_planted_receipt_whose_accrual_differs_from_its_cost_or_its_line_net_amount_is_reported_by_line_and_by_company() =>
        await InTransactionAsync(async (connection, scaffold) =>
        {
            await ReceiptAsync(connection, scaffold, net: "1000");
            Guid entry = await JournalEntryAsync(connection, scaffold, "I20-1");
            await ExecuteAsync(connection, ReceiptEntrySql(scaffold, "1000", June, entry));

            // The receipt as the posting service writes it.
            await ExecuteAsync(connection, "SAVEPOINT part");
            await ExecuteAsync(connection, AccrualSql(entry, 1, "-1000", "-1000", scaffold.Line));
            await AssertReceiptRowsAsync(connection);

            // Company currency and transaction currency, each alone; the company's sum is in company currency only.
            await ExecuteAsync(connection, AccrualSql(entry, 1, "-999", "-1000", scaffold.Line));
            await AssertReceiptRowsAsync(connection, "company 2026-06-15 -999 -1000", "line 2026-06-15 -999 -1000 -1000 -1000");
            await ExecuteAsync(connection, AccrualSql(entry, 1, "-1000", "-999", scaffold.Line));
            await AssertReceiptRowsAsync(connection, "line 2026-06-15 -1000 -1000 -999 -1000");

            // No accrual at all, and one that names no line: the company's sum holds then, and both lines of the comparison are off.
            await AssertReceiptRowsAsync(connection, "company 2026-06-15 0 -1000", "line 2026-06-15 0 -1000 0 -1000");
            await ExecuteAsync(connection, AccrualSql(entry, 1, "-1000", "-1000", null));
            await AssertReceiptRowsAsync(connection, "line 2026-06-15 0 -1000 0 -1000", "no line 2026-06-15 -1000 0 -1000 0");

            // An accrual on another date than the entry's.
            Guid july = await JournalEntryAsync(connection, scaffold, "I20-2", "2026-07-01");
            await ExecuteAsync(connection, AccrualSql(july, 1, "-1000", "-1000", scaffold.Line));
            await AssertReceiptRowsAsync(connection,
                "company 2026-06-15 0 -1000", "company 2026-07-01 -1000 0", "line 2026-06-15 0 -1000 0 -1000", "line 2026-07-01 -1000 0 -1000 0");

            // A document of a type that does not declare Receipt has no accrual, so the same line of it is reported.
            await ExecuteAsync(connection, AccrualSql(entry, 1, "-1000", "-1000", scaffold.Line));
            await ExecuteAsync(connection, "UPDATE kernel.document_type SET movement_types = '{}' WHERE code = 'PLANTED_RECEIPT'");
            await AssertReceiptRowsAsync(connection, "company 2026-06-15 -1000 0", "line 2026-06-15 -1000 0 -1000 0");
        });

    [Fact]
    public async Task I_20_D_81_a_planted_receipt_line_that_costs_0_needs_no_accrual_and_one_with_an_accrual_is_reported() =>
        await InTransactionAsync(async (connection, scaffold) =>
        {
            await ReceiptAsync(connection, scaffold, net: "0");
            await ExecuteAsync(connection, ReceiptEntrySql(scaffold, "0", June, null));
            await ExecuteAsync(connection, "SAVEPOINT part");
            await AssertReceiptRowsAsync(connection);

            Guid entry = await JournalEntryAsync(connection, scaffold, "I20-1");
            await ExecuteAsync(connection, AccrualSql(entry, 1, "-1", "-1", scaffold.Line));
            await AssertReceiptRowsAsync(connection, "company 2026-06-15 -1 0", "line 2026-06-15 -1 0 -1 0");
        });

    [Theory]
    [InlineData("-1000", null)]
    [InlineData("-900", "-100")]
    [InlineData("-1100", "100")]
    public async Task I_20_D_81_a_planted_reversal_clears_the_accrual_at_the_receipts_amount_and_books_the_rest_as_the_difference_or_is_reported(string reversedCost, string? difference) =>
        await InTransactionAsync(async (connection, scaffold) =>
        {
            // Real reversals run against this query in ModuleDocumentReversalTests and ReceiptPropertyTests; here are the faults no command writes.
            const string july = "2026-07-01";
            await ReceiptAsync(connection, scaffold, net: "1000");
            Guid entry = await JournalEntryAsync(connection, scaffold, "I20-1");
            Guid original = Guid.NewGuid();
            await ExecuteAsync(connection, ReceiptEntrySql(scaffold, "1000", June, entry, original));
            await ExecuteAsync(connection, AccrualSql(entry, 1, "-1000", "-1000", scaffold.Line));
            Guid reversing = await JournalEntryAsync(connection, scaffold, "I20-2", july, entry);
            await ExecuteAsync(connection, ReceiptEntrySql(scaffold, reversedCost, july, reversing, reversalOf: original));
            if (difference is not null)
            {
                await ExecuteAsync(connection, AccrualSql(reversing, 2, difference, difference, scaffold.Line, "RECEIPT_REVERSAL_DIFFERENCE"));
            }

            await ExecuteAsync(connection, "SAVEPOINT part");
            await ExecuteAsync(connection, AccrualSql(reversing, 1, "1000", "1000", scaffold.Line));
            await AssertReceiptRowsAsync(connection);

            // The accrual cleared at another amount than the receipt's, in each currency.
            string opposite = reversedCost[1..];
            await ExecuteAsync(connection, AccrualSql(reversing, 1, "1001", "1000", scaffold.Line));
            await AssertReceiptRowsAsync(connection, $"company 2026-07-01 {int.Parse(opposite, CultureInfo.InvariantCulture) + 1} {opposite}", "line 2026-07-01 1001 1000 1000 1000");
            await ExecuteAsync(connection, AccrualSql(reversing, 1, "1000", "1001", scaffold.Line));
            await AssertReceiptRowsAsync(connection, "line 2026-07-01 1000 1000 1001 1000");

            // A difference the cost of the reversal does not explain is the company's sum, never the line's.
            await ExecuteAsync(connection, AccrualSql(reversing, 1, "1000", "1000", scaffold.Line));
            await ExecuteAsync(connection, AccrualSql(reversing, 3, "5", "5", scaffold.Line, "RECEIPT_REVERSAL_DIFFERENCE"));
            await AssertReceiptRowsAsync(connection, $"company 2026-07-01 {int.Parse(opposite, CultureInfo.InvariantCulture) + 5} {opposite}");
        });

    /// <summary>The extension of I-08 (D-91): the cost of the receipt decides whether its reversal has a journal entry, because the accrual is undone also when the stock gives no value.</summary>
    [Fact]
    public async Task I_08_D_91_a_planted_reversed_receipt_has_its_reversing_journal_entry_when_the_receipt_had_a_cost_whatever_the_reversal_took_or_is_reported() =>
        await InTransactionAsync(async (connection, scaffold) =>
        {
            await ReceiptAsync(connection, scaffold, net: "1000");
            Guid entry = await JournalEntryAsync(connection, scaffold, "I08-1");
            Guid original = Guid.NewGuid();
            await ExecuteAsync(connection, ReceiptEntrySql(scaffold, "1000", June, entry, original));
            await ReversedAsync(connection, scaffold);
            await ExecuteAsync(connection, "SAVEPOINT part");

            // The reversal took no value: with the journal entry it is right, and without it the accrual stays.
            await ExecuteAsync(connection, ReceiptEntrySql(scaffold, "0", June, null, reversalOf: original));
            await AssertReportedAsync(connection, "I-08", $"entity_id={scaffold.Document}; table_name=kernel.document; violation=reversed receipt with a cost and no reversing journal entry");
            await ExecuteAsync(connection, ReceiptEntrySql(scaffold, "0", June, null, reversalOf: original));
            await JournalEntryAsync(connection, scaffold, "I08-2", reversalOf: entry);
            Assert.Empty(await InvariantQueries.RowsAsync(connection, "I-08", Ct));
        });

    [Fact]
    public async Task I_08_D_91_a_planted_reversed_receipt_that_cost_0_has_no_reversing_journal_entry_or_is_reported() =>
        await InTransactionAsync(async (connection, scaffold) =>
        {
            await ReceiptAsync(connection, scaffold, net: "0");
            Guid original = Guid.NewGuid();
            await ExecuteAsync(connection, ReceiptEntrySql(scaffold, "0", June, null, original));
            await ExecuteAsync(connection, ReceiptEntrySql(scaffold, "0", June, null, reversalOf: original));
            await ReversedAsync(connection, scaffold);
            Assert.Empty(await InvariantQueries.RowsAsync(connection, "I-08", Ct));
            await ExecuteAsync(connection, "SAVEPOINT part");

            // The reversing entry names an entry of another document, since this one has none.
            Scaffold other = await ScaffoldAsync(connection, "OTHER");
            await ExecuteAsync(connection, $"UPDATE kernel.document SET status = 'Draft' WHERE id = '{other.Document}'");
            await JournalEntryAsync(connection, scaffold, "I08-2", reversalOf: await JournalEntryAsync(connection, other, "I08-1"));
            await AssertReportedAsync(connection, "I-08", $"entity_id={scaffold.Document}; table_name=kernel.document; violation=reversed receipt without a cost and a reversing journal entry");
        });

    [Fact]
    public async Task I_19_D_91_a_planted_Posted_receipt_line_without_exactly_one_Receipt_entry_of_its_quantity_and_status_is_reported() =>
        await InTransactionAsync(async (connection, scaffold) =>
        {
            const string violation = "receipt line without exactly one original Receipt entry of its quantity in its stock status";
            string expected = $"entity_id={scaffold.Line}; table_name=kernel.document_line; violation={violation}";
            await ReceiptAsync(connection, scaffold, net: "1000");
            await ExecuteAsync(connection, $"UPDATE kernel.document_line SET quantity = 100, quantity_base = 100 WHERE id = '{scaffold.Line}'");
            Guid journal = await JournalEntryAsync(connection, scaffold, "I19-1");
            string right = ReceiptEntrySql(scaffold, "1000", June, journal);
            await ExecuteAsync(connection, "SAVEPOINT part");

            // No entry: what I-08, I-16 and I-20 do not see when the accrual is missing too.
            await AssertReportedAsync(connection, "I-19", expected);
            foreach (string wrong in new[]
                     {
                         right + "; " + ReceiptEntrySql(scaffold, "1000", June, journal),
                         right.Replace("'Receipt'", "'AdjustmentIn'", StringComparison.Ordinal),
                         right + "; " + InventoryEntrySql(scaffold, "5", "0", June, null),
                         right.Replace("'Available'", "'Blocked'", StringComparison.Ordinal),
                         ReceiptEntrySql(scaffold, "1000", June, journal).Replace(" 100, ", " 99, ", StringComparison.Ordinal),
                     })
            {
                await ExecuteAsync(connection, wrong);
                await AssertReportedAsync(connection, "I-19", expected);
            }

            // The right one is no violation; a Draft, a Cancelled line and a type that does not declare Receipt need none.
            await ExecuteAsync(connection, right);
            Assert.Empty(await InvariantQueries.RowsAsync(connection, "I-19", Ct));
            foreach (string exempt in new[]
                     {
                         $"UPDATE kernel.document SET status = 'Draft' WHERE id = '{scaffold.Document}'",
                         $"UPDATE kernel.document_line SET line_status = 'Cancelled' WHERE id = '{scaffold.Line}'",
                         "UPDATE kernel.document_type SET movement_types = '{}' WHERE code = 'PLANTED_RECEIPT'",
                     })
            {
                await ExecuteAsync(connection, "ROLLBACK TO SAVEPOINT part");
                await ExecuteAsync(connection, exempt);
                Assert.Empty(await InvariantQueries.RowsAsync(connection, "I-19", Ct));
            }
        });

    [Fact]
    public async Task I_19_D_91_a_planted_Reversed_receipt_line_without_exactly_one_reversing_entry_is_reported() =>
        await InTransactionAsync(async (connection, scaffold) =>
        {
            string expected = $"entity_id={scaffold.Line}; table_name=kernel.document_line; violation=line of a reversed receipt without exactly one reversing entry";
            await ReceiptAsync(connection, scaffold, net: "1000");
            await ExecuteAsync(connection, $"UPDATE kernel.document_line SET quantity = 100, quantity_base = 100 WHERE id = '{scaffold.Line}'");
            Guid journal = await JournalEntryAsync(connection, scaffold, "I19-1");
            Guid original = Guid.NewGuid();
            await ExecuteAsync(connection, ReceiptEntrySql(scaffold, "1000", June, journal, original));
            await ReversedAsync(connection, scaffold);
            Guid reversing = await JournalEntryAsync(connection, scaffold, "I19-2", reversalOf: journal);
            await ExecuteAsync(connection, "SAVEPOINT part");

            await AssertReportedAsync(connection, "I-19", expected);
            await ExecuteAsync(connection, ReceiptEntrySql(scaffold, "-1000", June, reversing, reversalOf: original));
            Assert.Empty(await InvariantQueries.RowsAsync(connection, "I-19", Ct));

            // The unique index allows one reversing entry per entry, so a second one names an entry of another document.
            Scaffold other = await ScaffoldAsync(connection, "OTHER");
            Guid others = await InventoryEntryAsync(connection, other, "1", "0", journal);
            await ExecuteAsync(connection, ReceiptEntrySql(scaffold, "-1000", June, reversing, reversalOf: others));
            await AssertReportedAsync(connection, "I-19", expected);
        });

    /// <summary>Makes the scaffold's document one of a planted type that declares Receipt, with the net amount on its line; no product type does before release 6-4.</summary>
    private static Task ReceiptAsync(NpgsqlConnection connection, Scaffold scaffold, string net) => ExecuteAsync(connection,
        $"INSERT INTO kernel.document_type (id, code, number_assigned, gapless, posts_inventory, posts_general_ledger, movement_types, created_at, created_by, updated_at, updated_by) VALUES (gen_random_uuid(), 'PLANTED_RECEIPT', 'OnPost', false, true, true, '{{Receipt}}', {Audit}); " +
        $"INSERT INTO kernel.document_type_status (id, document_type, status, created_at, created_by, updated_at, updated_by) VALUES (gen_random_uuid(), 'PLANTED_RECEIPT', 'Posted', {Audit}), (gen_random_uuid(), 'PLANTED_RECEIPT', 'Reversed', {Audit}), (gen_random_uuid(), 'PLANTED_RECEIPT', 'Draft', {Audit}); " +
        $"UPDATE kernel.document SET document_type = 'PLANTED_RECEIPT' WHERE id = '{scaffold.Document}'; UPDATE kernel.document_line SET line_net_amount = {net} WHERE id = '{scaffold.Line}'");

    private static string ReceiptEntrySql(Scaffold scaffold, string cost, string postingDate, Guid? journalEntry, Guid? id = null, Guid? reversalOf = null) =>
        InventoryEntrySql(scaffold, reversalOf is null ? "100" : "-100", cost, postingDate, journalEntry, id: id, reversalOf: reversalOf).Replace("'AdjustmentIn'", "'Receipt'", StringComparison.Ordinal);

    private static string AccrualSql(Guid entry, int lineNumber, string amount, string txnAmount, Guid? line, string role = "GOODS_RECEIVED_NOT_INVOICED") =>
        "INSERT INTO kernel.journal_line (id, journal_entry_id, company_id, line_number, account_id, account_role, amount, txn_currency, txn_amount, source_line_id) " +
        $"VALUES (gen_random_uuid(), '{entry}', '{Company}', {lineNumber}, '{Adjustment}', '{role}', {amount}, 'SEK', {txnAmount}, {(line is null ? "NULL" : $"'{line}'")})";

    /// <summary>I-20 returns exactly these rows: the part, the date, the amount found and expected and, for a line, both in transaction currency; then the plant is undone up to the savepoint.</summary>
    private static async Task AssertReceiptRowsAsync(NpgsqlConnection connection, params string[] expected)
    {
        List<string> rows = [];
        await using (NpgsqlCommand command = new(
            "SELECT concat_ws(' ', CASE WHEN part = 'line' AND source_line_id IS NULL THEN 'no line' ELSE part END, to_char(posting_date, 'YYYY-MM-DD'), trim_scale(amount), trim_scale(expected), trim_scale(txn_amount), trim_scale(expected_txn)) " +
            $"FROM ({InvariantQueries.Sql("I-20").TrimEnd().TrimEnd(';')}) q", connection))
        await using (NpgsqlDataReader reader = await command.ExecuteReaderAsync(Ct))
        {
            while (await reader.ReadAsync(Ct))
            {
                rows.Add(reader.GetString(0));
            }
        }

        Assert.Equal(expected.Order(StringComparer.Ordinal), rows.Order(StringComparer.Ordinal));
        await ExecuteAsync(connection, "ROLLBACK TO SAVEPOINT part");
    }

    /// <summary>The query reports exactly these rows, each by the end of its text; then the plant is undone up to the savepoint, because a ledger row cannot be changed.</summary>
    private static async Task AssertReportedAsync(NpgsqlConnection connection, string invariant, params string[] expected)
    {
        IReadOnlyList<string> rows = await InvariantQueries.RowsAsync(connection, invariant, Ct);
        Assert.Equal(expected.Order(StringComparer.Ordinal), rows.Select(row => row[row.IndexOf("entity_id=", StringComparison.Ordinal)..]).Order(StringComparer.Ordinal));
        await ExecuteAsync(connection, "ROLLBACK TO SAVEPOINT part");
    }

    private static string LotSql(Guid id, Guid item, string number) =>
        $"INSERT INTO kernel.lot (id, item_id, lot_number, status, created_at, created_by, updated_at, updated_by) VALUES ('{id}', '{item}', '{number}', 'Released', {Audit})";

    private static async Task<Guid> LotAsync(NpgsqlConnection connection, Guid item, string number)
    {
        Guid id = Guid.NewGuid();
        await ExecuteAsync(connection, LotSql(id, item, number));
        return id;
    }

    /// <summary>A Posted or Reversed manual journal of June with its number, planted as the table owner; the scaffold carries its document only.</summary>
    private static async Task<Scaffold> ManualJournalAsync(NpgsqlConnection connection, string number, bool reversed)
    {
        Scaffold journal = new(Guid.Empty, Guid.NewGuid(), Guid.Empty, Guid.Empty);
        await ExecuteAsync(connection, $"INSERT INTO kernel.document (id, company_id, document_type, status, document_number, draft_reference, document_date, posting_date, currency, posted_at, posted_by, created_at, created_by, updated_at, updated_by) VALUES ('{journal.Document}', '{Company}', 'MANUAL_JOURNAL', 'Posted', '{number}', '{journal.Document}', '{June}', '{June}', 'SEK', now(), '{SystemUser}', {Audit})");
        if (reversed)
        {
            await ReversedAsync(connection, journal);
        }

        return journal;
    }

    /// <summary>What the query reports about the scaffold's document.</summary>
    private static async Task<IReadOnlyList<string>> DocumentViolationsAsync(NpgsqlConnection connection, string invariant, Scaffold scaffold) =>
        [.. (await InvariantQueries.RowsAsync(connection, invariant, Ct))
            .Where(row => row.Contains($"entity_id={scaffold.Document}", StringComparison.Ordinal))
            .Select(row => row[(row.IndexOf("violation=", StringComparison.Ordinal) + "violation=".Length)..])];

    /// <summary>A second company, planted inside the transaction only.</summary>
    private static readonly PropertyCompany OtherCompany = PropertyCompany.All[2];

    /// <summary>Plants the other company with the scaffold's item, a Reversed document with one line, and a journal entry of that document.</summary>
    private static async Task<(Scaffold Other, Guid JournalEntry)> InOtherCompanyAsync(NpgsqlConnection connection, Scaffold scaffold, Guid? reversalOf)
    {
        Scaffold other = scaffold with { Document = Guid.NewGuid(), Line = Guid.NewGuid() };
        Guid entry = Guid.NewGuid();
        await ExecuteAsync(connection, OtherCompany.CopySql());
        await ExecuteAsync(connection, ForOtherCompany(ItemCompanySql(other)));
        await ExecuteAsync(connection, ForOtherCompany(DocumentSql(other, "OTHER-COMPANY")));
        await ReversedAsync(connection, other);
        await ExecuteAsync(connection, ForOtherCompany(JournalEntrySql(entry, other, "I16-2", June, reversalOf)));
        return (other, entry);
    }

    /// <summary>A planting statement with SE01, its warehouse and its June period exchanged for the other company's.</summary>
    private static string ForOtherCompany(string sql) =>
        sql.Replace(Company.ToString(), OtherCompany.Id.ToString(), StringComparison.Ordinal)
            .Replace(Warehouse.ToString(), OtherCompany.Warehouse(0).ToString(), StringComparison.Ordinal)
            .Replace(JunePeriod.ToString(), OtherCompany.Period(6).ToString(), StringComparison.Ordinal);

    /// <summary>I-16 reports exactly these broken parts, one row each; then the plant is undone up to the savepoint, because a ledger row cannot be changed.</summary>
    private static async Task AssertPartAsync(NpgsqlConnection connection, params string[] violations)
    {
        IReadOnlyList<string> rows = await InvariantQueries.RowsAsync(connection, "I-16", Ct);
        Assert.Equal(violations.Order(StringComparer.Ordinal), rows.Select(row => row[(row.IndexOf("violation=", StringComparison.Ordinal) + "violation=".Length)..]).Order(StringComparer.Ordinal));
        await ExecuteAsync(connection, "ROLLBACK TO SAVEPOINT part");
    }

    private sealed record Scaffold(Guid Item, Guid Document, Guid Line, Guid OtherWarehouse);

    private async Task InTransactionAsync(Func<NpgsqlConnection, Scaffold, Task> body)
    {
        await using NpgsqlConnection connection = await Migrator();
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(Ct);
        Scaffold scaffold = await ScaffoldAsync(connection, "PLANT");
        await body(connection, scaffold);
        await transaction.RollbackAsync(Ct);
    }

    private static async Task<Scaffold> ScaffoldAsync(NpgsqlConnection connection, string prefix)
    {
        Scaffold scaffold = new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        string number = $"{prefix}-{scaffold.Item.ToString("N")[..8].ToUpperInvariant()}";
        await ExecuteAsync(connection, $"INSERT INTO kernel.item (id, item_number, description, item_type, base_unit, lot_tracking, created_at, created_by, updated_at, updated_by) VALUES ('{scaffold.Item}', '{number}', 'Planted item', 'Stocked', 'H87', 'None', {Audit})");
        await ExecuteAsync(connection, ItemCompanySql(scaffold));
        await ExecuteAsync(connection, $"INSERT INTO kernel.warehouse (id, site_id, company_id, code, name, is_default, status, created_at, created_by, updated_at, updated_by) VALUES ('{scaffold.OtherWarehouse}', '{Milestone1OrganisationFixture.SiteId}', '{Company}', '{number}', 'Planted warehouse', false, 'Active', {Audit})");
        await ExecuteAsync(connection, DocumentSql(scaffold, number));
        return scaffold;
    }

    private static string ItemCompanySql(Scaffold scaffold) =>
        $"INSERT INTO kernel.item_company (id, item_id, company_id, status, item_posting_group, tax_class, costing_method, sales_allowed, purchase_allowed, created_at, created_by, updated_at, updated_by) VALUES (gen_random_uuid(), '{scaffold.Item}', '{Company}', 'Active', 'TRADE_GOODS', 'Standard', 'MovingAverage', true, true, {Audit})";

    /// <summary>A Posted adjustment with one line of the scaffold's item.</summary>
    private static string DocumentSql(Scaffold scaffold, string number) =>
        $"INSERT INTO kernel.document (id, company_id, document_type, status, document_number, draft_reference, document_date, posting_date, currency, warehouse_id, posted_at, posted_by, created_at, created_by, updated_at, updated_by) VALUES ('{scaffold.Document}', '{Company}', 'INVENTORY_ADJUSTMENT', 'Posted', '{number}', '{scaffold.Document}', '{June}', '{June}', 'SEK', '{Warehouse}', now(), '{SystemUser}', {Audit}); " +
        $"INSERT INTO kernel.document_line (id, company_id, document_id, line_number, line_type, item_id, description, quantity, unit_code, quantity_base, warehouse_id, stock_status, line_status, created_at, created_by, updated_at, updated_by) VALUES ('{scaffold.Line}', '{Company}', '{scaffold.Document}', 1, 'Item', '{scaffold.Item}', 'Planted line', 1, 'H87', 1, '{Warehouse}', 'Available', 'Open', {Audit})";

    private static string JournalEntrySql(Guid id, Scaffold scaffold, string number, string postingDate, Guid? reversalOf = null) =>
        $"INSERT INTO kernel.journal_entry (id, company_id, entry_number, fiscal_period_id, posting_date, document_date, source_document_id, command_id, description, recorded_at, recorded_by, reversal_of_entry_id) " +
        $"VALUES ('{id}', '{Company}', '{number}', '{PeriodOf(postingDate)}', '{postingDate}', '{postingDate}', '{scaffold.Document}', gen_random_uuid(), 'Planted entry', now(), '{SystemUser}', {(reversalOf is null ? "NULL" : $"'{reversalOf}'")})";

    private static async Task<Guid> JournalEntryAsync(NpgsqlConnection connection, Scaffold scaffold, string number, string postingDate = June, Guid? reversalOf = null)
    {
        Guid id = Guid.NewGuid();
        await ExecuteAsync(connection, JournalEntrySql(id, scaffold, number, postingDate, reversalOf));
        return id;
    }

    private static async Task<Guid> InventoryEntryAsync(NpgsqlConnection connection, Scaffold scaffold, string quantity, string cost, Guid journalEntry, Guid? reversalOf = null)
    {
        Guid id = Guid.NewGuid();
        await ExecuteAsync(connection, InventoryEntrySql(scaffold, quantity, cost, June, journalEntry, id: id, reversalOf: reversalOf));
        return id;
    }

    private static Task ReversedAsync(NpgsqlConnection connection, Scaffold scaffold) =>
        ExecuteAsync(connection, $"UPDATE kernel.document SET status = 'Reversed', reversed_at = now(), reversed_by = '{SystemUser}', reversal_posting_date = '{June}' WHERE id = '{scaffold.Document}'");

    private static string JournalLineSql(Guid entry, int lineNumber, Guid account, string role, string amount, string txnAmount) =>
        $"INSERT INTO kernel.journal_line (id, journal_entry_id, company_id, line_number, account_id, account_role, amount, txn_currency, txn_amount) " +
        $"VALUES (gen_random_uuid(), '{entry}', '{Company}', {lineNumber}, '{account}', '{role}', {amount}, 'SEK', {txnAmount})";

    private static string InventoryEntrySql(Scaffold scaffold, string quantity, string cost, string postingDate, Guid? journalEntry, string stockStatus = "Available", Guid? warehouse = null, Guid? id = null, Guid? reversalOf = null, Guid? lot = null) =>
        $"INSERT INTO kernel.inventory_entry (id, company_id, item_id, warehouse_id, lot_id, stock_status, movement_type, quantity_base, cost_amount, unit_cost, posting_date, document_date, source_line_id, journal_entry_id, command_id, recorded_at, recorded_by, reversal_of_entry_id) " +
        $"VALUES ('{id ?? Guid.NewGuid()}', '{Company}', '{scaffold.Item}', '{warehouse ?? Warehouse}', {(lot is null ? "NULL" : $"'{lot}'")}, '{stockStatus}', 'AdjustmentIn', {quantity}, {cost}, 0, '{postingDate}', '{postingDate}', '{scaffold.Line}', {(journalEntry is null ? "NULL" : $"'{journalEntry}'")}, gen_random_uuid(), now(), '{SystemUser}', {(reversalOf is null ? "NULL" : $"'{reversalOf}'")})";

    private static string StockBalanceSql(Scaffold scaffold, Guid warehouse, string stockStatus, string onHand, Guid? lot = null) =>
        $"INSERT INTO kernel.stock_balance (id, company_id, item_id, warehouse_id, lot_id, stock_status, on_hand_base, reserved_base, created_at, created_by, updated_at, updated_by) " +
        $"VALUES (gen_random_uuid(), '{Company}', '{scaffold.Item}', '{warehouse}', {(lot is null ? "NULL" : $"'{lot}'")}, '{stockStatus}', {onHand}, 0, {Audit})";

    private static string CostStateSql(Scaffold scaffold, string quantity, string value) =>
        $"INSERT INTO kernel.item_cost_state (id, company_id, item_id, quantity_base, inventory_value, average_cost, created_at, created_by, updated_at, updated_by) " +
        $"VALUES (gen_random_uuid(), '{Company}', '{scaffold.Item}', {quantity}, {value}, NULL, {Audit})";

    private static Guid PeriodOf(string postingDate) => Milestone1OrganisationFixture.PeriodId(int.Parse(postingDate.AsSpan(5, 2), CultureInfo.InvariantCulture));

    private async Task<NpgsqlConnection> Migrator() => await PostgresFixture.OpenAsync(_db.ConnectionStringFor("themis_migrator"), Ct);

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using NpgsqlCommand command = new(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }

    /// <summary>Runs the statement in a savepoint and expects the named constraint to refuse it; the transaction stays usable.</summary>
    private static async Task AssertRejectedAsync(NpgsqlConnection connection, string sqlState, string constraint, string sql)
    {
        await ExecuteAsync(connection, "SAVEPOINT probe");
        PostgresException error = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection, sql));
        Assert.Equal((sqlState, constraint), (error.SqlState, error.ConstraintName));
        await ExecuteAsync(connection, "ROLLBACK TO SAVEPOINT probe");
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
