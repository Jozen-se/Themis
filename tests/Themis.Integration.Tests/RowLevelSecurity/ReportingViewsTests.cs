using Npgsql;
using Themis.Integration.Tests.Organisation;
using Themis.Integration.Tests.Pipeline;
using Themis.Integration.Tests.Posting;
using Themis.Kernel.Organisation;

namespace Themis.Integration.Tests.RowLevelSecurity;

/// <summary>
/// The two reporting views under row-level security (milestone 2 step 13a, P13a-6, D-79): they run with their owner's rights,
/// so the owner's allow-all policy lets them show every company to themis_reporting, which still cannot read a kernel table.
/// The BI role sees every company (docs/development.md; a known limit of Phase 0).
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class ReportingViewsTests : IAsyncLifetime
{
    private static readonly Guid Se01 = Milestone1OrganisationFixture.CompanyId;

    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;

    public ReportingViewsTests(PostgresFixture db)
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
        await _host.DisposeAsync();
        await _db.TruncateAsync(CancellationToken.None);
    }

    [Fact]
    public async Task P13a_6_D_79_themis_reporting_reads_both_views_with_rows_of_two_companies_and_still_cannot_read_a_kernel_table()
    {
        StatusChangeTestData changes = new(_db, _host, Ct);
        (Guid item, _) = await changes.StockedItemAsync("RLS-RPT");
        Guid companyA = await AccountTestData.CreateCompanyAsync(_host, "RLSA", "556000-0013", chart: null, Ct);
        Guid siteA = Guid.NewGuid();
        Guid warehouseA = Guid.NewGuid();

        // Company A's stock is planted as the table owner, as copies of SE01's rows: a site, a warehouse, the item's company row,
        // its cost state and its balance.
        await _db.ExecuteAsMigratorAsync(
            $"INSERT INTO kernel.site SELECT (jsonb_populate_record(NULL::kernel.site, to_jsonb(s) || jsonb_build_object('id', '{siteA}', 'company_id', '{companyA}'))).* FROM kernel.site s WHERE s.id = '{Milestone1OrganisationFixture.SiteId}'; " +
            $"INSERT INTO kernel.warehouse SELECT (jsonb_populate_record(NULL::kernel.warehouse, to_jsonb(w) || jsonb_build_object('id', '{warehouseA}', 'site_id', '{siteA}', 'company_id', '{companyA}'))).* FROM kernel.warehouse w WHERE w.id = '{Milestone1OrganisationFixture.WarehouseId}'; " +
            $"INSERT INTO kernel.item_company SELECT (jsonb_populate_record(NULL::kernel.item_company, to_jsonb(r) || jsonb_build_object('id', gen_random_uuid(), 'company_id', '{companyA}', 'default_warehouse_id', NULL))).* FROM kernel.item_company r WHERE r.item_id = '{item}' AND r.company_id = '{Se01}'; " +
            $"INSERT INTO kernel.item_cost_state SELECT (jsonb_populate_record(NULL::kernel.item_cost_state, to_jsonb(r) || jsonb_build_object('id', gen_random_uuid(), 'company_id', '{companyA}'))).* FROM kernel.item_cost_state r WHERE r.item_id = '{item}' AND r.company_id = '{Se01}'; " +
            $"INSERT INTO kernel.stock_balance SELECT (jsonb_populate_record(NULL::kernel.stock_balance, to_jsonb(r) || jsonb_build_object('id', gen_random_uuid(), 'company_id', '{companyA}', 'warehouse_id', '{warehouseA}'))).* FROM kernel.stock_balance r WHERE r.item_id = '{item}' AND r.company_id = '{Se01}'",
            Ct);

        // The BI login, with no company context set: the views still show both companies.
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_db.ConnectionStringFor("themis_reporting"), Ct);
        string[] companies = [.. new[] { Se01, companyA }.Select(company => company.ToString()).Order(StringComparer.Ordinal)];
        foreach (string view in new[] { "reporting.stock_by_warehouse", "reporting.stock_by_lot" })
        {
            Assert.Equal(companies, await ListAsync(connection, $"SELECT DISTINCT company_id::text FROM {view} WHERE item_id = '{item}' ORDER BY 1"));
        }

        PostgresException refused = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection, "SELECT count(*) FROM kernel.stock_balance"));
        Assert.Equal((PostgresErrorCodes.InsufficientPrivilege, true), (refused.SqlState, refused.MessageText.StartsWith("permission denied", StringComparison.Ordinal)));
    }

    private static async Task<List<string>> ListAsync(NpgsqlConnection connection, string sql)
    {
        List<string> rows = [];
        await using NpgsqlCommand command = new(sql, connection);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            rows.Add(reader.GetString(0));
        }

        return rows;
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using NpgsqlCommand command = new(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }
}
