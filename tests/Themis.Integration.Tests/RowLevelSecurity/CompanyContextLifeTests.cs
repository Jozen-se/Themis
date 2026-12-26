using Npgsql;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Organisation;
using Themis.Kernel.Persistence.UnitOfWork;

namespace Themis.Integration.Tests.RowLevelSecurity;

/// <summary>
/// The life of the company context in the unit of work (milestone 2 step 13a, P13a-1, P13a-8, D-79): installation before
/// narrowing, the company after, never set twice, no savepoint before narrowing, and nothing left on a pooled connection
/// after a commit or after a failed transaction. The pool holds one connection, so every unit of work here runs on the same
/// server process, which each test proves by its process id.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class CompanyContextLifeTests : IAsyncLifetime
{
    private const string Setting = "SELECT coalesce(current_setting('themis.company', true), '')";
    private static readonly Guid CompanyA = Milestone1OrganisationFixture.CompanyId;
    private static readonly Guid CompanyB = Guid.Parse("00000000-0000-4000-8000-00000000b0b0");

    private readonly PostgresFixture _db;
    private NpgsqlDataSource _dataSource = null!;

    public CompanyContextLifeTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _db.TruncateAsync(Ct);
        _dataSource = NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(_db.ConnectionStringFor("themis_app")) { MaxPoolSize = 1 }.ConnectionString);
    }

    public async ValueTask DisposeAsync() => await _dataSource.DisposeAsync();

    [Fact]
    public async Task P13a_1_D_79_the_context_is_installation_before_narrowing_the_company_after_and_cannot_be_set_twice()
    {
        await using NpgsqlUnitOfWork unitOfWork = await NpgsqlUnitOfWork.BeginAsync(_dataSource, Ct, installationContext: true);
        Assert.Equal(new CompanyContext(CompanyContextState.Installation, null), unitOfWork.Context);
        Assert.Equal("installation", await SettingAsync(unitOfWork));

        await unitOfWork.NarrowAsync(RequestScope.ForCompany(CompanyA), Ct);

        Assert.Equal(new CompanyContext(CompanyContextState.Narrowed, CompanyA), unitOfWork.Context);
        Assert.Equal(CompanyA.ToString(), await SettingAsync(unitOfWork));
        await Assert.ThrowsAsync<InvalidOperationException>(() => unitOfWork.NarrowAsync(RequestScope.ForCompany(CompanyB), Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => unitOfWork.NarrowAsync(RequestScope.Installation, Ct));
        Assert.Equal(CompanyA.ToString(), await SettingAsync(unitOfWork));
    }

    [Fact]
    public async Task P13a_3_D_79_an_installation_scope_keeps_the_installation_context_and_is_then_narrowed_for_good()
    {
        await using NpgsqlUnitOfWork unitOfWork = await NpgsqlUnitOfWork.BeginAsync(_dataSource, Ct, installationContext: true);

        await unitOfWork.NarrowAsync(RequestScope.Installation, Ct);

        Assert.Equal(new CompanyContext(CompanyContextState.Narrowed, null), unitOfWork.Context);
        Assert.Equal("installation", await SettingAsync(unitOfWork));
        await Assert.ThrowsAsync<InvalidOperationException>(() => unitOfWork.NarrowAsync(RequestScope.ForCompany(CompanyA), Ct));
    }

    [Fact]
    public async Task P13a_1_D_79_a_unit_of_work_opened_without_a_context_has_none_and_cannot_gain_one()
    {
        await using NpgsqlUnitOfWork unitOfWork = await NpgsqlUnitOfWork.BeginAsync(_dataSource, Ct);

        Assert.Null(unitOfWork.Context);
        Assert.Equal(string.Empty, await SettingAsync(unitOfWork));
        await Assert.ThrowsAsync<InvalidOperationException>(() => unitOfWork.NarrowAsync(RequestScope.ForCompany(CompanyA), Ct));
        Assert.Equal(0L, await unitOfWork.ScalarAsync(DatabaseRole.Kernel, "SELECT count(*) FROM kernel.site", null, Ct));
    }

    [Fact]
    public async Task P13a_1_D_79_no_savepoint_is_taken_before_narrowing_so_a_rollback_cannot_widen_the_context_again()
    {
        await using NpgsqlUnitOfWork unitOfWork = await NpgsqlUnitOfWork.BeginAsync(_dataSource, Ct, installationContext: true);

        await Assert.ThrowsAsync<InvalidOperationException>(() => unitOfWork.SavepointAsync("early", Ct));

        await unitOfWork.NarrowAsync(RequestScope.ForCompany(CompanyA), Ct);
        await unitOfWork.SavepointAsync("business", Ct);
        await unitOfWork.RollbackToSavepointAsync("business", Ct);
        Assert.Equal(CompanyA.ToString(), await SettingAsync(unitOfWork));
    }

    [Fact]
    public async Task P13a_8_D_79_a_read_only_unit_of_work_is_narrowed_like_any_other()
    {
        await using NpgsqlUnitOfWork unitOfWork = await NpgsqlUnitOfWork.BeginAsync(_dataSource, Ct, readOnly: true, installationContext: true);

        await unitOfWork.NarrowAsync(RequestScope.ForCompany(CompanyA), Ct);

        Assert.Equal(CompanyA.ToString(), await SettingAsync(unitOfWork));
        Assert.True((long)(await unitOfWork.ScalarAsync(DatabaseRole.Kernel, "SELECT count(*) FROM kernel.number_series", null, Ct))! > 0);
    }

    [Fact]
    public async Task P13a_8_D_79_company_A_then_company_B_then_a_failed_transaction_on_one_pooled_connection_leave_nothing_behind()
    {
        int process;
        await using (NpgsqlUnitOfWork first = await NpgsqlUnitOfWork.BeginAsync(_dataSource, Ct, installationContext: true))
        {
            await first.NarrowAsync(RequestScope.ForCompany(CompanyA), Ct);
            process = await ProcessAsync(first);
            Assert.Equal(CompanyA.ToString(), await SettingAsync(first));
            await first.CommitAsync(Ct);
        }

        await using (NpgsqlUnitOfWork second = await NpgsqlUnitOfWork.BeginAsync(_dataSource, Ct, installationContext: true))
        {
            Assert.Equal(process, await ProcessAsync(second));
            Assert.Equal("installation", await SettingAsync(second));
            await second.NarrowAsync(RequestScope.ForCompany(CompanyB), Ct);
            Assert.Equal(CompanyB.ToString(), await SettingAsync(second));
            Assert.Equal(0L, await second.ScalarAsync(DatabaseRole.Kernel, "SELECT count(*) FROM kernel.fiscal_period", null, Ct));
            await second.CommitAsync(Ct);
        }

        await using (NpgsqlUnitOfWork failing = await NpgsqlUnitOfWork.BeginAsync(_dataSource, Ct, installationContext: true))
        {
            await failing.NarrowAsync(RequestScope.ForCompany(CompanyA), Ct);
            Assert.Equal(process, await ProcessAsync(failing));
            await Assert.ThrowsAsync<PostgresException>(() => failing.ExecuteAsync(DatabaseRole.Kernel, "SELECT 1 / 0", null, Ct));
        }

        await using NpgsqlUnitOfWork after = await NpgsqlUnitOfWork.BeginAsync(_dataSource, Ct);
        Assert.Equal(process, await ProcessAsync(after));
        Assert.Equal(string.Empty, await SettingAsync(after));
        Assert.Equal(0L, await after.ScalarAsync(DatabaseRole.Kernel, "SELECT count(*) FROM kernel.fiscal_period", null, Ct));
    }

    [Fact]
    public async Task P13a_1_D_79_the_setting_survives_SET_LOCAL_ROLE_both_ways_and_a_savepoint_rollback_undoes_only_what_came_after_it()
    {
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_db.ConnectionStringFor("themis_app"), Ct);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(Ct);
        await ScalarAsync(connection, TestCompanyContext.CompanySql(CompanyA));
        await ScalarAsync(connection, "SET LOCAL ROLE themis_kernel");
        Assert.Equal(CompanyA.ToString(), await ScalarAsync(connection, Setting));
        await ScalarAsync(connection, "RESET ROLE");
        Assert.Equal(CompanyA.ToString(), await ScalarAsync(connection, Setting));

        await transaction.SaveAsync("after_narrowing", Ct);
        await ScalarAsync(connection, TestCompanyContext.CompanySql(CompanyB));
        await transaction.RollbackAsync("after_narrowing", Ct);

        Assert.Equal(CompanyA.ToString(), await ScalarAsync(connection, Setting));
        await transaction.RollbackAsync(Ct);
        Assert.Equal(string.Empty, await ScalarAsync(connection, Setting));
    }

    private static async Task<string> SettingAsync(NpgsqlUnitOfWork unitOfWork) =>
        (string)(await unitOfWork.ScalarAsync(DatabaseRole.Kernel, Setting, null, Ct))!;

    private static async Task<int> ProcessAsync(NpgsqlUnitOfWork unitOfWork) =>
        (int)(await unitOfWork.ScalarAsync(DatabaseRole.Kernel, "SELECT pg_backend_pid()", null, Ct))!;

    private static async Task<object?> ScalarAsync(NpgsqlConnection connection, string sql)
    {
        await using NpgsqlCommand command = new(sql, connection);
        return await command.ExecuteScalarAsync(Ct);
    }
}
