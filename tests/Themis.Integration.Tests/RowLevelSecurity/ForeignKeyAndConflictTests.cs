using Npgsql;
using Themis.Integration.Tests.Organisation;
using Themis.Integration.Tests.Pipeline;
using Themis.Integration.Tests.Posting;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Organisation;

namespace Themis.Integration.Tests.RowLevelSecurity;

/// <summary>
/// Two known limits of row-level security (milestone 2 step 13a, D-79; docs/development.md, Row-level security on company
/// scope): foreign key checks bypass the policies, so a single-column foreign key to a row the context hides is accepted
/// while a composite foreign key with company_id refuses it; and a unique key is checked against hidden rows too, so 23505
/// can show that a hidden row exists, ON CONFLICT DO NOTHING against it does nothing and ON CONFLICT DO UPDATE against it is
/// refused with 42501. As themis_kernel in the context of company A, against rows of SE01.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class ForeignKeyAndConflictTests : IAsyncLifetime
{
    private static readonly Guid Se01 = Milestone1OrganisationFixture.CompanyId;

    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;
    private Guid _companyA;
    private Guid _item;

    public ForeignKeyAndConflictTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _db.TruncateAsync(Ct);
        _host = await PipelineTestHost.StartAsync(_db);
        StatusChangeTestData changes = new(_db, _host, Ct);
        (_item, _) = await changes.StockedItemAsync("RLS-FK");
        _companyA = await AccountTestData.CreateCompanyAsync(_host, "RLSA", "556000-0013", chart: null, Ct);
        Guid siteA = Guid.NewGuid();
        Guid warehouseA = Guid.NewGuid();

        // Company A's site, warehouse and item row, planted as the table owner as copies of SE01's; A has no cost state yet.
        await _db.ExecuteAsMigratorAsync(
            $"INSERT INTO kernel.site SELECT (jsonb_populate_record(NULL::kernel.site, to_jsonb(s) || jsonb_build_object('id', '{siteA}', 'company_id', '{_companyA}'))).* FROM kernel.site s WHERE s.id = '{Milestone1OrganisationFixture.SiteId}'; " +
            $"INSERT INTO kernel.warehouse SELECT (jsonb_populate_record(NULL::kernel.warehouse, to_jsonb(w) || jsonb_build_object('id', '{warehouseA}', 'site_id', '{siteA}', 'company_id', '{_companyA}'))).* FROM kernel.warehouse w WHERE w.id = '{Milestone1OrganisationFixture.WarehouseId}'; " +
            $"INSERT INTO kernel.item_company SELECT (jsonb_populate_record(NULL::kernel.item_company, to_jsonb(r) || jsonb_build_object('id', gen_random_uuid(), 'company_id', '{_companyA}', 'default_warehouse_id', NULL))).* FROM kernel.item_company r WHERE r.item_id = '{_item}' AND r.company_id = '{Se01}'",
            Ct);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        await _db.TruncateAsync(CancellationToken.None);
    }

    [Fact]
    public async Task D_79_a_single_column_foreign_key_to_a_hidden_row_is_accepted_and_a_composite_one_with_company_id_is_refused()
    {
        string entry = (string)(await _host.ScalarAsync($"SELECT id::text FROM kernel.inventory_entry WHERE company_id = '{Se01}' LIMIT 1", Ct))!;
        await using NpgsqlConnection connection = await KernelInCompanyAAsync();
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(Ct);
        await ExecuteAsync(connection, TestCompanyContext.CompanySql(_companyA) + "; SET LOCAL ROLE themis_kernel");

        // SE01's inventory entry is hidden from A, yet item_cost_state.last_inventory_entry_id (single column) accepts it.
        Assert.Equal(0L, await ScalarAsync(connection, $"SELECT count(*) FROM kernel.inventory_entry WHERE id = '{entry}'"));
        Assert.Equal(1, await ExecuteAsync(connection, CostStateInsert(Guid.NewGuid(), $"'{entry}'::uuid")));

        // warehouse (site_id, company_id) refuses SE01's site for a warehouse of A.
        PostgresException refused = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection,
            "INSERT INTO kernel.warehouse (id, site_id, company_id, code, name, is_default, status, created_at, created_by, updated_at, updated_by) " +
            $"VALUES (gen_random_uuid(), '{Milestone1OrganisationFixture.SiteId}', '{_companyA}', 'RLS-FK', 'Foreign key probe', false, 'Active', now(), '{WellKnownUsers.System.Value}', now(), '{WellKnownUsers.System.Value}')"));
        Assert.Equal((PostgresErrorCodes.ForeignKeyViolation, "fk_warehouse_site_company"), (refused.SqlState, refused.ConstraintName));
        await transaction.RollbackAsync(Ct);
    }

    [Fact]
    public async Task D_79_a_unique_key_sees_a_hidden_row_ON_CONFLICT_DO_NOTHING_does_nothing_and_ON_CONFLICT_DO_UPDATE_is_refused()
    {
        Guid hidden = (Guid)(await _host.ScalarAsync($"SELECT id FROM kernel.item_cost_state WHERE company_id = '{Se01}' AND item_id = '{_item}'", Ct))!;
        await using NpgsqlConnection connection = await KernelInCompanyAAsync();
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(Ct);
        await ExecuteAsync(connection, TestCompanyContext.CompanySql(_companyA) + "; SET LOCAL ROLE themis_kernel");
        Assert.Equal(0L, await ScalarAsync(connection, $"SELECT count(*) FROM kernel.item_cost_state WHERE id = '{hidden}'"));

        // A row of A with the id of SE01's hidden cost state: the primary key sees the hidden row.
        await ExecuteAsync(connection, "SAVEPOINT probe");
        PostgresException duplicate = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection, CostStateInsert(hidden, "NULL::uuid")));
        Assert.Equal((PostgresErrorCodes.UniqueViolation, "pk_item_cost_state"), (duplicate.SqlState, duplicate.ConstraintName));
        await ExecuteAsync(connection, "ROLLBACK TO SAVEPOINT probe");

        Assert.Equal(0, await ExecuteAsync(connection, CostStateInsert(hidden, "NULL::uuid") + " ON CONFLICT (id) DO NOTHING"));

        PostgresException update = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection,
            CostStateInsert(hidden, "NULL::uuid") + " ON CONFLICT (id) DO UPDATE SET quantity_base = kernel.item_cost_state.quantity_base"));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, update.SqlState);
        Assert.StartsWith("new row violates row-level security policy", update.MessageText, StringComparison.Ordinal);
        await transaction.RollbackAsync(Ct);
    }

    /// <summary>A cost state of A for the item, quantity and value 0, with the id and last inventory entry given.</summary>
    private string CostStateInsert(Guid id, string lastEntry) =>
        "INSERT INTO kernel.item_cost_state (id, company_id, item_id, quantity_base, inventory_value, average_cost, last_inventory_entry_id, created_at, created_by, updated_at, updated_by) " +
        $"VALUES ('{id}', '{_companyA}', '{_item}', 0, 0, NULL, {lastEntry}, now(), '{WellKnownUsers.System.Value}', now(), '{WellKnownUsers.System.Value}')";

    private Task<NpgsqlConnection> KernelInCompanyAAsync() => PostgresFixture.OpenAsync(_db.ConnectionStringFor("themis_app"), Ct);

    private static async Task<object?> ScalarAsync(NpgsqlConnection connection, string sql)
    {
        await using NpgsqlCommand command = new(sql, connection);
        return await command.ExecuteScalarAsync(Ct);
    }

    private static async Task<int> ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using NpgsqlCommand command = new(sql, connection);
        return await command.ExecuteNonQueryAsync(Ct);
    }
}
