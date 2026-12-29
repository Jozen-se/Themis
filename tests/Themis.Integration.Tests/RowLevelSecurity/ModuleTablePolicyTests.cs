using Npgsql;
using Themis.FixtureModule.Contracts;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Organisation;
using Themis.Kernel.Persistence.UnitOfWork;

namespace Themis.Integration.Tests.RowLevelSecurity;

/// <summary>
/// The row-level security form on a module's table (D-79; milestone 3 step 1, P31-3), on the fixture module's guarded_counter:
/// as the module's role, through the unit of work, no row is read or written across companies and none without a context.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class ModuleTablePolicyTests : IAsyncLifetime
{
    private const string Table = FixtureContracts.SchemaName + "." + FixtureSchema.GuardedTable;
    private static readonly DatabaseRole Fixture = DatabaseRole.From(FixtureContracts.RoleName);
    private static readonly Guid Own = Milestone1OrganisationFixture.CompanyId;
    private static readonly Guid Other = Guid.Parse("00000000-0000-7000-8000-0000000f3101");

    private readonly PostgresFixture _db;

    public ModuleTablePolicyTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _db.TruncateAsync(Ct);
        await _db.ExecuteAsMigratorAsync($"INSERT INTO {Table} (id, company_id, value) VALUES (gen_random_uuid(), '{Own}', 1), (gen_random_uuid(), '{Other}', 2)", Ct);
    }

    public async ValueTask DisposeAsync() => await _db.TruncateAsync(CancellationToken.None);

    [Fact]
    public async Task D_79_P31_3_in_the_context_of_one_company_a_module_reads_and_writes_that_company_only()
    {
        await using NpgsqlDataSource dataSource = NpgsqlDataSource.Create(_db.ConnectionStringFor("themis_app"));
        await using NpgsqlUnitOfWork unitOfWork = await NpgsqlUnitOfWork.BeginAsync(dataSource, Ct, installationContext: true);
        // Both rows are there, so what follows is the policies' doing.
        Assert.Equal(2L, await unitOfWork.ScalarAsync(Fixture, $"SELECT count(*) FROM {Table}", null, Ct));
        await unitOfWork.NarrowAsync(RequestScope.ForCompany(Own), Ct);

        Assert.Equal([Own], await unitOfWork.QueryAsync(Fixture, $"SELECT company_id FROM {Table}", null, reader => reader.GetGuid(0), Ct));
        Assert.Equal(0, await unitOfWork.ExecuteAsync(Fixture, $"UPDATE {Table} SET value = 9 WHERE company_id = '{Other}'", null, Ct));
        Assert.Equal(0, await unitOfWork.ExecuteAsync(Fixture, $"DELETE FROM {Table} WHERE company_id = '{Other}'", null, Ct));
        await AssertRefusedAsync(unitOfWork, $"INSERT INTO {Table} (id, company_id, value) VALUES (gen_random_uuid(), '{Other}', 3)");
        await AssertRefusedAsync(unitOfWork, $"UPDATE {Table} SET company_id = '{Other}'");

        // Its own company's rows it may write.
        Assert.Equal(1, await unitOfWork.ExecuteAsync(Fixture, $"INSERT INTO {Table} (id, company_id, value) VALUES (gen_random_uuid(), '{Own}', 3)", null, Ct));
        Assert.Equal(2, await unitOfWork.ExecuteAsync(Fixture, $"UPDATE {Table} SET value = value + 1", null, Ct));
        Assert.Equal(2, await unitOfWork.ExecuteAsync(Fixture, $"DELETE FROM {Table}", null, Ct));
        await unitOfWork.CommitAsync(Ct);

        await using NpgsqlConnection superuser = await PostgresFixture.OpenAsync(_db.SuperuserConnectionString, Ct);
        await using NpgsqlCommand left = new($"SELECT string_agg(company_id || ' ' || value, ',') FROM {Table}", superuser);
        Assert.Equal($"{Other} 2", await left.ExecuteScalarAsync(Ct));
    }

    [Fact]
    public async Task D_79_P31_3_with_no_context_a_module_reads_no_row_and_writes_none()
    {
        await using NpgsqlDataSource dataSource = NpgsqlDataSource.Create(_db.ConnectionStringFor("themis_app"));
        await using NpgsqlUnitOfWork unitOfWork = await NpgsqlUnitOfWork.BeginAsync(dataSource, Ct);

        Assert.Equal(0L, await unitOfWork.ScalarAsync(Fixture, $"SELECT count(*) FROM {Table}", null, Ct));
        Assert.Equal(0, await unitOfWork.ExecuteAsync(Fixture, $"UPDATE {Table} SET value = 9", null, Ct));
        Assert.Equal(0, await unitOfWork.ExecuteAsync(Fixture, $"DELETE FROM {Table}", null, Ct));
        await AssertRefusedAsync(unitOfWork, $"INSERT INTO {Table} (id, company_id, value) VALUES (gen_random_uuid(), '{Own}', 3)");
        await unitOfWork.RollbackAsync(Ct);
    }

    private static async Task AssertRefusedAsync(NpgsqlUnitOfWork unitOfWork, string sql)
    {
        await unitOfWork.SavepointAsync("refused", Ct);
        PostgresException refused = await Assert.ThrowsAsync<PostgresException>(() => unitOfWork.ExecuteAsync(Fixture, sql, null, Ct));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, refused.SqlState);
        Assert.StartsWith("new row violates row-level security policy for table", refused.MessageText, StringComparison.Ordinal);
        await unitOfWork.RollbackToSavepointAsync("refused", Ct);
    }
}
