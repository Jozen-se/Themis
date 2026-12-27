using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Organisation;
using Themis.Kernel.Primitives;

namespace Themis.Integration.Tests.RowLevelSecurity;

/// <summary>
/// A write that a row-level security policy refuses (milestone 2 step 13a, P13a-7, D-79): PostgreSQL raises 42501 with the
/// row-level security message, the pipeline answers it as any unexpected database error (500), rolls the transaction
/// back and does not retry it; the error's log line carries the company of the context in its scope.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class PolicyFailureTests : IAsyncLifetime
{
    private const string June = "2026-06-15";
    private static readonly Guid Company = Milestone1OrganisationFixture.CompanyId;
    private static readonly Guid Warehouse = Milestone1OrganisationFixture.WarehouseId;
    private static readonly Guid Inventory = Themis.Kernel.Posting.Milestone1GeneralLedgerFixture.InventoryAccountId;

    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;

    public PolicyFailureTests(PostgresFixture db)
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
        _host.PostingFailures.AfterLedgerWrites = null;
        await _db.TruncateAsync(CancellationToken.None);
        await _host.DisposeAsync();
    }

    [Fact]
    public async Task P13a_7_D_79_a_write_a_policy_refuses_answers_500_is_not_retried_stores_nothing_and_its_log_line_carries_the_company_of_the_context()
    {
        CommandReply item = await _host.PostAsync("/v1/kernel/items", new { companyId = Company, itemNumber = "RLS-500", description = "Policy failure", itemType = "Stocked", baseUnit = "H87", lotTracking = "None", itemPostingGroup = "TRADE_GOODS", taxClass = "Standard", costingMethod = "MovingAverage", salesAllowed = true, purchaseAllowed = true }, "rls500-item", cancellationToken: Ct);
        Assert.True(item.Status == 200, item.Body);
        CommandReply created = await _host.PostAsync("/v1/kernel/inventory-adjustments", new { companyId = Company, documentDate = June, reasonCode = "CountDifference", warehouseId = Warehouse, postingDate = June, lines = new[] { new { lineNumber = 1, itemId = item.Json!["id"]!.GetValue<Guid>(), quantity = "10", stockStatus = "Available", enteredUnitCost = "2.00" } } }, "rls500-create", cancellationToken: Ct);
        Assert.True(created.Status == 200, created.Body);
        Guid document = created.Json!["id"]!.GetValue<Guid>();
        Guid otherCompany = Guid.NewGuid();
        long retriesBefore = _host.Retries;

        // The seam writes, as the kernel role on the command's own unit of work, a journal line for another company: the
        // INSERT policy (kernel.company_writable) refuses it before any constraint or foreign key is checked.
        _host.PostingFailures.AfterLedgerWrites = async (unitOfWork, documentId, cancellationToken) =>
        {
            await unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
                $"INSERT INTO kernel.journal_line (id, journal_entry_id, company_id, line_number, account_id, account_role, amount, txn_currency, txn_amount) SELECT gen_random_uuid(), e.id, '{otherCompany}', 3, '{Inventory}', 'INVENTORY', 0.01, 'SEK', 0.01 FROM kernel.journal_entry e WHERE e.source_document_id = @document",
                new Dictionary<string, object?> { ["document"] = documentId }, cancellationToken);
        };
        CommandReply failed = await _host.PostAsync($"/v1/kernel/inventory-adjustments/{document}/post", null, "rls500-post", ifMatch: "\"1\"", correlationId: "rls500-corr", cancellationToken: Ct);
        _host.PostingFailures.AfterLedgerWrites = null;

        Assert.Equal(500, failed.Status);
        Assert.Equal(retriesBefore, _host.Retries);
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.idempotency_record WHERE key = 'rls500-post'", Ct));
        Assert.Equal(0L, await _host.CountAsync("kernel.journal_entry", Ct));
        Assert.Equal(0L, await _host.CountAsync("kernel.inventory_entry", Ct));
        Assert.Equal("Draft", await _host.ScalarAsync("SELECT status FROM kernel.document WHERE id = @id", Ct, ("id", document)));
        // Two error lines, joined by the correlation id: the dispatcher's, inside the CorrelationId, UserId and CompanyContext
        // scopes, and the exception handler middleware's, after those scopes have closed.
        LogLine[] errors = [.. _host.Logs.Lines.Where(line => line.Level == LogLevel.Error
            && line.Message.Contains("42501", StringComparison.Ordinal)
            && line.Message.Contains("row-level security policy for table \"journal_line\"", StringComparison.Ordinal))];
        Assert.Equal(2, errors.Length);
        Assert.All(errors, line => Assert.Equal("rls500-corr", line.Scopes.GetValueOrDefault("CorrelationId")));
        LogLine dispatcher = Assert.Single(errors, line => line.Category.EndsWith("CommandDispatcher", StringComparison.Ordinal));
        Assert.Equal(Company.ToString(), dispatcher.Scopes.GetValueOrDefault("CompanyContext"));
        Assert.True(dispatcher.Scopes.ContainsKey("UserId"));
        Assert.Single(errors, line => line.Category.Contains("ExceptionHandler", StringComparison.Ordinal));
    }

    [Fact]
    public async Task P13a_7_D_79_an_unexpected_error_in_a_query_after_narrowing_is_logged_with_the_company_of_the_context()
    {
        CommandReply created = await _host.PostAsync("/v1/fixture/counters", new { companyId = Company, initialValue = 5, sample = "1" }, "rls500-counter", cancellationToken: Ct);
        Assert.True(created.Status == 200, created.Body);

        CommandReply reply = await _host.GetAsync($"{WriteAttemptQueryRoutes.Query}?companyId={Company}", cancellationToken: Ct);

        Assert.Equal(500, reply.Status);
        LogLine dispatcher = Assert.Single(_host.Logs.Lines, line => line.Level == LogLevel.Error
            && line.Category.EndsWith("QueryDispatcher", StringComparison.Ordinal)
            && line.Message.Contains("25006", StringComparison.Ordinal));
        Assert.Equal(Company.ToString(), dispatcher.Scopes.GetValueOrDefault("CompanyContext"));
    }

    [Fact]
    public async Task P13a_7_D_79_a_command_the_client_cancels_after_narrowing_logs_no_error_line()
    {
        CommandReply item = await _host.PostAsync("/v1/kernel/items", new { companyId = Company, itemNumber = "RLS-CANCEL", description = "Cancelled posting", itemType = "Stocked", baseUnit = "H87", lotTracking = "None", itemPostingGroup = "TRADE_GOODS", taxClass = "Standard", costingMethod = "MovingAverage", salesAllowed = true, purchaseAllowed = true }, "rls-cancel-item", cancellationToken: Ct);
        Assert.True(item.Status == 200, item.Body);
        CommandReply created = await _host.PostAsync("/v1/kernel/inventory-adjustments", new { companyId = Company, documentDate = June, reasonCode = "CountDifference", warehouseId = Warehouse, postingDate = June, lines = new[] { new { lineNumber = 1, itemId = item.Json!["id"]!.GetValue<Guid>(), quantity = "10", stockStatus = "Available", enteredUnitCost = "2.00" } } }, "rls-cancel-create", cancellationToken: Ct);
        Assert.True(created.Status == 200, created.Body);
        Guid document = created.Json!["id"]!.GetValue<Guid>();

        using CancellationTokenSource client = new();
        TaskCompletionSource reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        // The seam runs after narrowing, inside the handler; the client goes away there and the command sees its token cancelled.
        _host.PostingFailures.AfterLedgerWrites = async (_, _, cancellationToken) =>
        {
            reached.SetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        };
        Task<CommandReply> posting = _host.PostAsync($"/v1/kernel/inventory-adjustments/{document}/post", null, "rls-cancel-post", ifMatch: "\"1\"", correlationId: "rls-cancel-command", cancellationToken: client.Token);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        await client.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => posting);
        await WaitForRequestEndAsync(_host, $"/v1/kernel/inventory-adjustments/{document}/post");
        _host.PostingFailures.AfterLedgerWrites = null;

        Assert.DoesNotContain(_host.Logs.Lines, line => line.Level >= LogLevel.Error);
        Assert.Equal(0L, await _host.CountAsync("kernel.journal_entry", Ct));
    }

    [Fact]
    public async Task P13a_7_D_79_a_query_the_client_cancels_after_narrowing_logs_no_error_line()
    {
        await using PipelineTestHost host = await PipelineTestHost.StartAsync(_db, configure: services =>
            services.AddScoped<IQueryHandler<WriteAttemptQuery, long>>(_ => new WaitingQueryHandler(_waiting)));
        using CancellationTokenSource client = new();
        Task<CommandReply> reading = host.GetAsync($"{WriteAttemptQueryRoutes.Query}?companyId={Company}", cancellationToken: client.Token);
        await _waiting.Task.WaitAsync(TimeSpan.FromSeconds(30), Ct);
        await client.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading);
        await WaitForRequestEndAsync(host, WriteAttemptQueryRoutes.Query);

        Assert.DoesNotContain(host.Logs.Lines, line => line.Level >= LogLevel.Error);
    }

    [Fact]
    public async Task RR_159_4_P13a_7_D_79_a_command_cancelled_from_inside_while_its_client_waits_is_logged_as_an_error_answers_500_and_writes_nothing()
    {
        CommandReply item = await _host.PostAsync("/v1/kernel/items", new { companyId = Company, itemNumber = "RLS-INNER", description = "Cancelled inside", itemType = "Stocked", baseUnit = "H87", lotTracking = "None", itemPostingGroup = "TRADE_GOODS", taxClass = "Standard", costingMethod = "MovingAverage", salesAllowed = true, purchaseAllowed = true }, "rls-inner-item", cancellationToken: Ct);
        Assert.True(item.Status == 200, item.Body);
        CommandReply created = await _host.PostAsync("/v1/kernel/inventory-adjustments", new { companyId = Company, documentDate = June, reasonCode = "CountDifference", warehouseId = Warehouse, postingDate = June, lines = new[] { new { lineNumber = 1, itemId = item.Json!["id"]!.GetValue<Guid>(), quantity = "10", stockStatus = "Available", enteredUnitCost = "2.00" } } }, "rls-inner-create", cancellationToken: Ct);
        Assert.True(created.Status == 200, created.Body);
        Guid document = created.Json!["id"]!.GetValue<Guid>();

        // The same exception type as a client that goes away, of a token that is not the request's, such as a timeout inside a library.
        _host.PostingFailures.AfterLedgerWrites = (_, _, _) => throw new OperationCanceledException(InnerCancellation, new CancellationToken(canceled: true));
        CommandReply failed = await _host.PostAsync($"/v1/kernel/inventory-adjustments/{document}/post", null, "rls-inner-post", ifMatch: "\"1\"", correlationId: "rls-inner-command", cancellationToken: Ct);
        _host.PostingFailures.AfterLedgerWrites = null;

        Assert.Equal(500, failed.Status);
        AssertLoggedWithCompany(_host, "CommandDispatcher");
        Assert.Equal(0L, await _host.CountAsync("kernel.journal_entry", Ct));
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.idempotency_record WHERE key = 'rls-inner-post'", Ct));
        Assert.Equal("Draft", await _host.ScalarAsync("SELECT status FROM kernel.document WHERE id = @id", Ct, ("id", document)));
    }

    [Fact]
    public async Task RR_159_4_P13a_7_D_79_a_query_cancelled_from_inside_while_its_client_waits_is_logged_as_an_error_and_answers_500()
    {
        await using PipelineTestHost host = await PipelineTestHost.StartAsync(_db, configure: services =>
            services.AddScoped<IQueryHandler<WriteAttemptQuery, long>>(_ => new CancelledQueryHandler()));

        CommandReply failed = await host.GetAsync($"{WriteAttemptQueryRoutes.Query}?companyId={Company}", cancellationToken: Ct);

        Assert.Equal(500, failed.Status);
        AssertLoggedWithCompany(host, "QueryDispatcher");
    }

    private const string InnerCancellation = "Cancelled inside, not by the client.";

    private static void AssertLoggedWithCompany(PipelineTestHost host, string dispatcher)
    {
        LogLine line = Assert.Single(host.Logs.Lines, line => line.Level == LogLevel.Error
            && line.Category.EndsWith(dispatcher, StringComparison.Ordinal)
            && line.Message.Contains(InnerCancellation, StringComparison.Ordinal));
        Assert.Equal(Company.ToString(), line.Scopes.GetValueOrDefault("CompanyContext"));
    }

    private sealed class CancelledQueryHandler : IQueryHandler<WriteAttemptQuery, long>
    {
        public Task<Result<long>> HandleAsync(WriteAttemptQuery query, IQueryContext context, CancellationToken cancellationToken) =>
            throw new OperationCanceledException(InnerCancellation, new CancellationToken(canceled: true));
    }

    private readonly TaskCompletionSource _waiting = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Waits until the hosting layer logged the end of the request to the path, which comes after the dispatcher's filter ran
    /// and the transaction rolled back.
    /// </summary>
    private static async Task WaitForRequestEndAsync(PipelineTestHost host, string path)
    {
        for (int attempt = 0; attempt < 300; attempt++)
        {
            if (host.Logs.Lines.Any(line => line.Category.StartsWith("Microsoft.AspNetCore.Hosting", StringComparison.Ordinal)
                && line.Message.StartsWith("Request finished", StringComparison.Ordinal)
                && line.Message.Contains(path, StringComparison.Ordinal)))
            {
                return;
            }

            await Task.Delay(100, Ct);
        }

        Assert.Fail($"The request to {path} did not finish.");
    }

    private sealed class WaitingQueryHandler : IQueryHandler<WriteAttemptQuery, long>
    {
        private readonly TaskCompletionSource _reached;

        public WaitingQueryHandler(TaskCompletionSource reached)
        {
            _reached = reached;
        }

        public async Task<Result<long>> HandleAsync(WriteAttemptQuery query, IQueryContext context, CancellationToken cancellationToken)
        {
            _reached.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return 0L;
        }
    }
}
