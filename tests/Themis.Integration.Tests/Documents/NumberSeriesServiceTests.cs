using Npgsql;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Documents;
using Themis.Kernel.Organisation;
using Themis.Kernel.Persistence.UnitOfWork;
using Themis.Kernel.Primitives;

namespace Themis.Integration.Tests.Documents;

/// <summary>
/// Numbering on a unit of work (step 7 brief, Tests; R-DOC-07, R-LED-08): consecutive numbers from the locked
/// series row, a failed transaction returns its numbers, two concurrent commands taking both series in opposite
/// order complete without deadlock, a number beyond the padding grows, and a missing series is refused. Step 8 is
/// the first caller; these tests prove the service.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class NumberSeriesServiceTests : IAsyncLifetime
{
    private static readonly Guid Company = Milestone1OrganisationFixture.CompanyId;
    private static readonly NumberRequest Adjustment = new(DocumentTypes.InventoryAdjustment);
    private static readonly NumberRequest Journal = new(DocumentTypes.JournalEntry, Milestone1OrganisationFixture.FiscalYearId);
    private static readonly DateTimeOffset Now = new(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);

    private readonly PostgresFixture _db;
    private readonly NumberSeriesService _service = new();
    private NpgsqlDataSource _dataSource = null!;

    public NumberSeriesServiceTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _db.TruncateAsync(Ct);
        _dataSource = NpgsqlDataSource.Create(_db.ConnectionStringFor("themis_app"));
    }

    public async ValueTask DisposeAsync() => await _dataSource.DisposeAsync();

    private Task<Result<IReadOnlyList<NumberTaken>>> TakeAsync(NpgsqlUnitOfWork unitOfWork, params NumberRequest[] requests) =>
        _service.TakeAsync(unitOfWork, Company, requests, Now, WellKnownUsers.System, Ct);

    private static Task<object?> NextNumberAsync(NpgsqlUnitOfWork unitOfWork, Guid series) =>
        unitOfWork.ScalarAsync(DatabaseRole.Kernel, "SELECT next_number FROM kernel.number_series WHERE id = @id", new Dictionary<string, object?> { ["id"] = series }, Ct);

    private async Task<object?> ScalarAsync(string sql)
    {
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_db.SuperuserConnectionString, Ct);
        await using NpgsqlCommand command = new(sql, connection);
        return await command.ExecuteScalarAsync(Ct);
    }

    [Fact]
    public async Task R_DOC_07_numbers_are_consecutive_from_the_locked_series_row_and_a_rolled_back_transaction_returns_them_and_P6_2_the_version_stays()
    {
        await using (NpgsqlUnitOfWork rolledBack = await NpgsqlUnitOfWork.BeginAsync(_dataSource, Ct, installationContext: true))
        {
            Result<IReadOnlyList<NumberTaken>> taken = await TakeAsync(rolledBack, Adjustment, Journal);
            Assert.True(taken.IsSuccess);
            Assert.Equal(["IA-000001", "JE2026-000001"], taken.Value.Select(number => number.Number));
            // The transaction itself has advanced both rows, so what the rollback gives back was really taken (RT-17).
            Assert.Equal((2L, (object?)2L), ((long)(await NextNumberAsync(rolledBack, Milestone1NumberSeriesFixture.InventoryAdjustmentSeriesId))!, await NextNumberAsync(rolledBack, Milestone1NumberSeriesFixture.JournalEntrySeriesId)));
            await rolledBack.RollbackAsync(Ct);
        }

        Assert.Equal(1L, await ScalarAsync($"SELECT next_number FROM kernel.number_series WHERE id = '{Milestone1NumberSeriesFixture.InventoryAdjustmentSeriesId}'"));
        Assert.Equal(1L, await ScalarAsync($"SELECT next_number FROM kernel.number_series WHERE id = '{Milestone1NumberSeriesFixture.JournalEntrySeriesId}'"));

        await using (NpgsqlUnitOfWork first = await NpgsqlUnitOfWork.BeginAsync(_dataSource, Ct, installationContext: true))
        {
            // The same series twice in one call gives consecutive numbers; the row advances once per call.
            Result<IReadOnlyList<NumberTaken>> taken = await TakeAsync(first, Adjustment, Adjustment, Journal);
            Assert.Equal(["IA-000001", "IA-000002", "JE2026-000001"], taken.Value.Select(number => number.Number));
            Assert.Equal([1L, 2L, 1L], taken.Value.Select(number => number.Sequence));
            Assert.Equal(Milestone1NumberSeriesFixture.InventoryAdjustmentSeriesId, taken.Value[0].SeriesId);
            Assert.Equal(Milestone1NumberSeriesFixture.JournalEntrySeriesId, taken.Value[2].SeriesId);
            // The series ran as themis_kernel (themis_app is refused on kernel.number_series); RR-62: the service hands the connection back as themis_app.
            Assert.Null(first.CurrentRole);
            await first.CommitAsync(Ct);
        }

        await using (NpgsqlUnitOfWork second = await NpgsqlUnitOfWork.BeginAsync(_dataSource, Ct, installationContext: true))
        {
            Result<IReadOnlyList<NumberTaken>> taken = await TakeAsync(second, Journal, Adjustment);
            Assert.Equal(["JE2026-000002", "IA-000003"], taken.Value.Select(number => number.Number));
            await second.CommitAsync(Ct);
        }

        Assert.Equal(4L, await ScalarAsync($"SELECT next_number FROM kernel.number_series WHERE id = '{Milestone1NumberSeriesFixture.InventoryAdjustmentSeriesId}'"));
        // P6-2 (milestone 2 step 6): next_number is a counter; taking a number leaves the series version at 1 (it was 3 here before).
        Assert.Equal(1L, await ScalarAsync($"SELECT version FROM kernel.number_series WHERE id = '{Milestone1NumberSeriesFixture.InventoryAdjustmentSeriesId}'"));
        Assert.Equal(WellKnownUsers.System.Value, await ScalarAsync($"SELECT updated_by FROM kernel.number_series WHERE id = '{Milestone1NumberSeriesFixture.JournalEntrySeriesId}'"));
    }

    [Fact]
    public async Task D_64_the_installation_level_PARTY_series_numbers_consecutively_after_the_fixture_party_and_a_company_scoped_request_for_it_or_an_installation_request_for_a_company_type_is_R_DOC_08()
    {
        NumberRequest party = new(DocumentTypes.Party);
        await using (NpgsqlUnitOfWork first = await NpgsqlUnitOfWork.BeginAsync(_dataSource, Ct, installationContext: true))
        {
            // The fixture party took P-000001 (D-64); the series has no company (company_id IS NULL) and is Continuous.
            Result<IReadOnlyList<NumberTaken>> taken = await _service.TakeInstallationAsync(first, [party, party], Now, WellKnownUsers.System, Ct);
            Assert.True(taken.IsSuccess);
            Assert.Equal(["P-000002", "P-000003"], taken.Value.Select(number => number.Number));
            Assert.Null(first.CurrentRole);
            await first.CommitAsync(Ct);
        }

        Assert.Equal(4L, await ScalarAsync("SELECT next_number FROM kernel.number_series WHERE company_id IS NULL AND document_type = 'PARTY'"));

        await using NpgsqlUnitOfWork second = await NpgsqlUnitOfWork.BeginAsync(_dataSource, Ct, installationContext: true);
        // R-DOC-08: the series of a type and scope must exist; a company has no PARTY series and the installation no INVENTORY_ADJUSTMENT series.
        Result<IReadOnlyList<NumberTaken>> companyScoped = await TakeAsync(second, party);
        Assert.True(companyScoped.IsFailure);
        Assert.Equal(("R-DOC-08", NumberSeriesService.SeriesMissing), (companyScoped.Primary!.RuleId, companyScoped.Primary.Code));
        Result<IReadOnlyList<NumberTaken>> installationScoped = await _service.TakeInstallationAsync(second, [Adjustment], Now, WellKnownUsers.System, Ct);
        Assert.True(installationScoped.IsFailure);
        Assert.Equal(("R-DOC-08", NumberSeriesService.SeriesMissing), (installationScoped.Primary!.RuleId, installationScoped.Primary.Code));
        Assert.Contains("installation", installationScoped.Primary.Message, StringComparison.OrdinalIgnoreCase);
        // An installation-level series is never per fiscal year (ck_number_series_installation_continuous): the request shape is refused outright.
        await Assert.ThrowsAsync<ArgumentException>(() => _service.TakeInstallationAsync(second, [Journal], Now, WellKnownUsers.System, Ct));
        await second.RollbackAsync(Ct);
    }

    [Fact]
    public async Task R_LED_08_two_commands_taking_both_series_in_opposite_order_complete_without_deadlock()
    {
        await using NpgsqlUnitOfWork first = await NpgsqlUnitOfWork.BeginAsync(_dataSource, Ct, installationContext: true);
        await using NpgsqlUnitOfWork second = await NpgsqlUnitOfWork.BeginAsync(_dataSource, Ct, installationContext: true);

        Result<IReadOnlyList<NumberTaken>> firstTaken = await TakeAsync(first, Adjustment, Journal);
        // The second command asks in the opposite order; it waits on the row locks instead of deadlocking. That the lower id is locked first is proven below.
        Task<Result<IReadOnlyList<NumberTaken>>> waiting = TakeAsync(second, Journal, Adjustment);
        await Task.Delay(TimeSpan.FromMilliseconds(300), Ct);
        Assert.False(waiting.IsCompleted);

        await first.CommitAsync(Ct);
        Result<IReadOnlyList<NumberTaken>> secondTaken = await waiting.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        await second.CommitAsync(Ct);

        Assert.Equal(["IA-000001", "JE2026-000001"], firstTaken.Value.Select(number => number.Number));
        Assert.Equal(["JE2026-000002", "IA-000002"], secondTaken.Value.Select(number => number.Number));
    }

    [Fact]
    public async Task R_LED_08_whatever_order_the_series_are_asked_in_the_row_with_the_lower_id_is_locked_first()
    {
        Guid[] series = [.. new[] { Milestone1NumberSeriesFixture.InventoryAdjustmentSeriesId, Milestone1NumberSeriesFixture.JournalEntrySeriesId }.OrderBy(id => id.ToString(), StringComparer.Ordinal)];
        foreach (NumberRequest[] order in (NumberRequest[][])[[Adjustment, Journal], [Journal, Adjustment]])
        {
            await using NpgsqlConnection holder = await PostgresFixture.OpenAsync(_db.SuperuserConnectionString, Ct);
            await using NpgsqlTransaction held = await holder.BeginTransactionAsync(Ct);
            await ExecuteAsync(holder, $"SELECT 1 FROM kernel.number_series WHERE id = '{series[0]}' FOR UPDATE");
            await using NpgsqlUnitOfWork unitOfWork = await NpgsqlUnitOfWork.BeginAsync(_dataSource, Ct, installationContext: true);
            Task<Result<IReadOnlyList<NumberTaken>>> waiting = TakeAsync(unitOfWork, order);
            await WaitForLockWaiterAsync();

            // It waits for the lower id and does not hold the higher one yet: NOWAIT would raise 55P03 if it did, and two commands in opposite order could then deadlock.
            await using NpgsqlConnection other = await PostgresFixture.OpenAsync(_db.SuperuserConnectionString, Ct);
            await ExecuteAsync(other, $"SELECT 1 FROM kernel.number_series WHERE id = '{series[1]}' FOR UPDATE NOWAIT");
            Assert.False(waiting.IsCompleted);

            await held.RollbackAsync(Ct);
            Assert.True((await waiting.WaitAsync(TimeSpan.FromSeconds(15), Ct)).IsSuccess);
            await unitOfWork.RollbackAsync(Ct);
        }
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using NpgsqlCommand command = new(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }

    private async Task WaitForLockWaiterAsync()
    {
        for (int attempt = 0; attempt < 600; attempt++)
        {
            if ((long)(await ScalarAsync("SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'"))! > 0)
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(25), Ct);
        }

        Assert.Fail("No backend waited on a lock within 15 seconds.");
    }

    [Fact]
    public async Task Padding_is_a_minimum_width_so_the_number_after_IA_999999_is_IA_1000000()
    {
        await ScalarAsync($"UPDATE kernel.number_series SET next_number = 999999 WHERE id = '{Milestone1NumberSeriesFixture.InventoryAdjustmentSeriesId}'");

        await using NpgsqlUnitOfWork unitOfWork = await NpgsqlUnitOfWork.BeginAsync(_dataSource, Ct, installationContext: true);
        Result<IReadOnlyList<NumberTaken>> taken = await TakeAsync(unitOfWork, Adjustment, Adjustment);
        await unitOfWork.CommitAsync(Ct);

        Assert.Equal(["IA-999999", "IA-1000000"], taken.Value.Select(number => number.Number));
        Assert.Equal(1000001L, await ScalarAsync($"SELECT next_number FROM kernel.number_series WHERE id = '{Milestone1NumberSeriesFixture.InventoryAdjustmentSeriesId}'"));
    }

    [Fact]
    public async Task A_series_the_company_does_not_have_is_refused_and_nothing_is_taken()
    {
        await using NpgsqlUnitOfWork unitOfWork = await NpgsqlUnitOfWork.BeginAsync(_dataSource, Ct, installationContext: true);

        Result<IReadOnlyList<NumberTaken>> otherYear = await TakeAsync(unitOfWork, Adjustment, new NumberRequest(DocumentTypes.JournalEntry, Guid.NewGuid()));
        Result<IReadOnlyList<NumberTaken>> otherCompany = await _service.TakeAsync(unitOfWork, Guid.NewGuid(), [Adjustment], Now, WellKnownUsers.System, Ct);
        Result<IReadOnlyList<NumberTaken>> none = await TakeAsync(unitOfWork);
        // Read inside the transaction: after the rollback the series stands at 1 whatever the refused requests did (RT-17).
        object? nextInTheTransaction = await NextNumberAsync(unitOfWork, Milestone1NumberSeriesFixture.InventoryAdjustmentSeriesId);
        await unitOfWork.RollbackAsync(Ct);

        Assert.Equal(NumberSeriesService.SeriesMissing, otherYear.Primary!.Code);
        Assert.Equal("R-DOC-08", otherYear.Primary.RuleId);
        Assert.Equal(NumberSeriesService.SeriesMissing, otherCompany.Primary!.Code);
        Assert.True(none.IsSuccess);
        Assert.Empty(none.Value);
        Assert.Equal(1L, nextInTheTransaction);
        Assert.Equal(1L, await ScalarAsync($"SELECT next_number FROM kernel.number_series WHERE id = '{Milestone1NumberSeriesFixture.InventoryAdjustmentSeriesId}'"));
    }
}
