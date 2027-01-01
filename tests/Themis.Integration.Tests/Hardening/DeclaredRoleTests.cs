using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Themis.FixtureModule.Contracts;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Organisation;
using Themis.Kernel.Persistence.UnitOfWork;
using Themis.Kernel.Primitives;
using Themis.Modules.Purchasing.Infrastructure;

namespace Themis.Integration.Tests.Hardening;

/// <summary>
/// A command or query switches only to the database roles its assembly declares (RR-33, R-DB-01, I-14; milestone 3 step 1, P31-4).
/// The role asked for here is themis_purchasing, which themis_app may assume, so PostgreSQL itself would allow the switch.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class DeclaredRoleTests : IAsyncLifetime
{
    private const string Counters = "/v1/fixture/counters";
    private const string Undeclared = "themis_purchasing";
    private static readonly Guid Company = Milestone1OrganisationFixture.CompanyId;
    private static readonly DatabaseRole Purchasing = DatabaseRole.From(Undeclared);
    private static readonly DatabaseRole Fixture = DatabaseRole.From(FixtureContracts.RoleName);

    private readonly PostgresFixture _db;

    public DeclaredRoleTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await _db.TruncateAsync(Ct);

    public async ValueTask DisposeAsync() => await _db.TruncateAsync(CancellationToken.None);

    [Theory]
    [InlineData(FixtureFailure.UndeclaredRoleAfterWrite)]
    [InlineData(FixtureFailure.UndeclaredRoleCaughtAfterWrite)]
    public async Task RR_33_R_DB_01_I_14_a_command_that_asks_for_a_role_outside_its_list_answers_500_leaves_no_row_and_is_not_retried_also_when_its_handler_hides_the_refusal(FixtureFailure failure)
    {
        await using PipelineTestHost host = await PipelineTestHost.StartAsync(_db);
        long retries = host.Retries;

        CommandReply reply = await host.PostAsync(Counters, new { companyId = Company, initialValue = 5, sample = "1", failure = failure.ToString() }, "rr33-command", cancellationToken: Ct);

        AssertRefused(host, reply, $"Command {FixtureContracts.CreatePermission}");
        Assert.Equal(retries, host.Retries);
        Assert.Equal(0L, await host.CountAsync("fixture.counter", Ct));
        Assert.Equal(0L, await host.CountAsync("kernel.idempotency_record", Ct));
        Assert.Equal(0L, await host.CountAsync("kernel.outbox_event", Ct));
        // Without the injection the same command succeeds under the same list.
        Assert.Equal(200, (await host.PostAsync(Counters, new { companyId = Company, initialValue = 5, sample = "1" }, "rr33-command", cancellationToken: Ct)).Status);
    }

    [Fact]
    public async Task RR_33_R_DB_01_a_scope_resolver_that_hides_a_refused_role_does_not_get_its_command_through()
    {
        await using PipelineTestHost host = await PipelineTestHost.StartAsync(_db, configure: services =>
        {
            services.AddScoped<IScopeResolver<RoleProbe>, HidingScopeResolver>();
        });

        CommandReply reply = await host.PostAsync(RoleProbeRoutes.Probe, new { companyId = Company }, "rr33-scope", cancellationToken: Ct);

        AssertRefused(host, reply, $"Command {FixtureContracts.TouchPermission}");
        Assert.Equal(0L, await host.CountAsync("kernel.idempotency_record", Ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RR_33_R_DB_01_a_query_that_asks_for_a_role_outside_its_list_answers_500_also_when_its_handler_hides_the_refusal(bool hide)
    {
        await using PipelineTestHost host = await PipelineTestHost.StartAsync(_db, configure: services =>
            services.AddScoped<IQueryHandler<WriteAttemptQuery, long>>(_ => new UndeclaredRoleQueryHandler(hide)));

        CommandReply reply = await host.GetAsync($"{WriteAttemptQueryRoutes.Query}?companyId={Company}", cancellationToken: Ct);

        AssertRefused(host, reply, $"Query {FixtureContracts.ReadPermission}");
    }

    [Fact]
    public async Task RR_33_R_DB_01_a_restricted_unit_of_work_refuses_another_role_on_every_way_in_before_it_sends_anything_and_never_commits_after_that()
    {
        await using NpgsqlDataSource dataSource = NpgsqlDataSource.Create(_db.ConnectionStringFor("themis_app"));
        await using NpgsqlUnitOfWork unitOfWork = await NpgsqlUnitOfWork.BeginAsync(dataSource, Ct);
        unitOfWork.RestrictRoles("Command TEST.PROBE", [DatabaseRole.Kernel, Fixture]);
        await unitOfWork.EnsureRoleAsync(Fixture, Ct);
        unitOfWork.ThrowIfRoleRefused();

        // The SQL is no SQL: a statement that reached PostgreSQL would answer 42601 and abort the transaction.
        await Assert.ThrowsAsync<DatabaseRoleRefusedException>(() => unitOfWork.EnsureRoleAsync(Purchasing, Ct));
        await Assert.ThrowsAsync<DatabaseRoleRefusedException>(() => unitOfWork.ForRoleAsync(Purchasing, Ct));
        await Assert.ThrowsAsync<DatabaseRoleRefusedException>(() => unitOfWork.ExecuteAsync(Purchasing, "no sql", null, Ct));
        await Assert.ThrowsAsync<DatabaseRoleRefusedException>(() => unitOfWork.ScalarAsync(Purchasing, "no sql", null, Ct));
        await Assert.ThrowsAsync<DatabaseRoleRefusedException>(() => unitOfWork.QueryAsync(Purchasing, "no sql", null, reader => reader.GetInt32(0), Ct));
        Assert.Throws<DatabaseRoleRefusedException>(() => unitOfWork.EnsureRole(Purchasing));
        await Assert.ThrowsAsync<DatabaseRoleRefusedException>(() => PurchasingDbContext.OnUnitOfWorkAsync(unitOfWork, Ct));

        Assert.Equal(FixtureContracts.RoleName, await unitOfWork.ScalarAsync(Fixture, "SELECT current_user", null, Ct));
        Assert.Throws<DatabaseRoleRefusedException>(unitOfWork.ThrowIfRoleRefused);
        await Assert.ThrowsAsync<DatabaseRoleRefusedException>(() => unitOfWork.CommitAsync(Ct));
        // Once only: the list is never replaced.
        Assert.Throws<InvalidOperationException>(() => unitOfWork.RestrictRoles("Command TEST.PROBE", [Purchasing]));
    }

    [Fact]
    public async Task D_26_R_DB_01_the_data_context_of_Purchasing_runs_as_themis_purchasing_also_after_the_role_was_reset_and_I_14_that_role_reads_and_writes_nothing_in_the_kernel()
    {
        await using NpgsqlDataSource dataSource = NpgsqlDataSource.Create(_db.ConnectionStringFor("themis_app"));
        await using NpgsqlUnitOfWork unitOfWork = await NpgsqlUnitOfWork.BeginAsync(dataSource, Ct);
        await using (PurchasingDbContext context = await PurchasingDbContext.OnUnitOfWorkAsync(unitOfWork, Ct))
        {
            // As a kernel service leaves the connection: the interceptor switches again before the next statement.
            await unitOfWork.ResetRoleAsync(Ct);
            Assert.Equal([Undeclared], await CurrentUserAsync(context));
            // Its own two tables, and the kernel tables their foreign keys name, which the role below is refused.
            Assert.Equal(["kernel.address", "kernel.document", "kernel.document_line", "kernel.payment_terms", "purchasing.purchase_order", "purchasing.purchase_order_line"],
                context.Model.GetEntityTypes().Select(Microsoft.EntityFrameworkCore.RelationalEntityTypeExtensions.GetSchemaQualifiedTableName).Order(StringComparer.Ordinal));
        }

        foreach (string statement in new[] { "SELECT 1 FROM kernel.document", "SELECT 1 FROM kernel.document_line", "SELECT 1 FROM kernel.payment_terms", "SELECT 1 FROM kernel.address", "SELECT 1 FROM kernel.personal_data_value", "DELETE FROM purchasing.purchase_order", "DELETE FROM purchasing.purchase_order_line", "INSERT INTO kernel.audit_event (id) VALUES (gen_random_uuid())", "CREATE TABLE purchasing.probe (id uuid)" })
        {
            await unitOfWork.SavepointAsync("probe", Ct);
            PostgresException refused = await Assert.ThrowsAsync<PostgresException>(() => unitOfWork.ExecuteAsync(Purchasing, statement, null, Ct));
            Assert.Equal((statement, PostgresErrorCodes.InsufficientPrivilege), (statement, refused.SqlState));
            await unitOfWork.RollbackToSavepointAsync("probe", Ct);
        }
    }

    private static Task<List<string>> CurrentUserAsync(PurchasingDbContext context) =>
        Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ToListAsync(
            Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions.SqlQueryRaw<string>(context.Database, "SELECT current_user::text AS \"Value\""), Ct);

    /// <summary>500 in the shape of any other, without the role or the request in the body; the log names both.</summary>
    private static void AssertRefused(PipelineTestHost host, CommandReply reply, string request)
    {
        Assert.Equal(500, reply.Status);
        Assert.Equal(500, reply.Json!["status"]!.GetValue<int>());
        Assert.DoesNotContain("themis_", reply.Body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("role", reply.Body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(request.Split(' ')[1], reply.Body, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(host.Logs.Lines, line => line.Level == LogLevel.Error
            && line.Message.Contains($"{request} asked for the database role {Undeclared}", StringComparison.Ordinal));
    }

    private static async Task HideAsync(IUnitOfWork unitOfWork, CancellationToken cancellationToken)
    {
        try
        {
            await unitOfWork.EnsureRoleAsync(Purchasing, cancellationToken);
        }
        catch (DatabaseRoleRefusedException)
        {
            // The point of the test: module code hides the refusal.
        }
    }

    private sealed class HidingScopeResolver : IScopeResolver<RoleProbe>
    {
        public async Task<Result<RequestScope>> ResolveAsync(RoleProbe request, IUnitOfWork unitOfWork, CancellationToken cancellationToken)
        {
            await HideAsync(unitOfWork, cancellationToken);
            return Error.NotFound("hidden", "An answer that would hide the refusal.");
        }
    }

    private sealed class UndeclaredRoleQueryHandler(bool hide) : IQueryHandler<WriteAttemptQuery, long>
    {
        public async Task<Result<long>> HandleAsync(WriteAttemptQuery query, IQueryContext context, CancellationToken cancellationToken)
        {
            if (!hide)
            {
                await context.UnitOfWork.EnsureRoleAsync(Purchasing, cancellationToken);
            }

            await HideAsync(context.UnitOfWork, cancellationToken);
            return 1L;
        }
    }
}
