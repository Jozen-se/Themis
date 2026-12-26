using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Themis.Integration.Tests.MasterData;
using Themis.Integration.Tests.Organisation;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Persistence.UnitOfWork;
using Themis.Kernel.Pipeline.Dispatch;
using Themis.Kernel.Pipeline.Http;
using Themis.Kernel.Posting;
using Themis.Kernel.Primitives;
using static Themis.Integration.Tests.Posting.ReversalTestData;

namespace Themis.Integration.Tests.Posting;

/// <summary>
/// Accounts within one posting (milestone 2 step 9, P9-14; R-PP-01): every line gets the account and rule of its own keys, and
/// each role with its keys is resolved once, however many lines share them.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class AccountResolutionPerPostingTests : IAsyncLifetime
{
    private static readonly Guid TestAdj = Milestone1GeneralLedgerFixture.AdjustmentAccountId;

    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;
    private ReversalTestData _data = null!;

    public AccountResolutionPerPostingTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _db.TruncateAsync(Ct);
        _host = await PipelineTestHost.StartAsync(_db);
        _data = new ReversalTestData(_db, _host, Ct);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        await _db.TruncateAsync(CancellationToken.None);
    }

    [Fact]
    public async Task P9_14_R_PP_01_POST_with_lines_in_two_item_posting_groups_posts_every_line_to_the_account_and_rule_of_its_own_group()
    {
        (Guid otherAccount, _) = await AccountTestData.CreateAccountAsync(_host, "4993", cancellationToken: Ct);
        (Guid plain, Guid plainInventory, Guid plainAdjustment) = await ItemInNewGroupAsync("p914a", TestAdj);
        (Guid other, Guid otherInventory, Guid otherAdjustment) = await ItemInNewGroupAsync("p914b", otherAccount);

        // The groups alternate, and one line is outbound, so a resolution reused for the wrong line shows on either side.
        Guid id = await _data.PostedAsync("p914", Line(1, plain, "10", "2.00"), Line(2, other, "10", "3.00"), Line(3, plain, "5", "2.00"), Line(4, other, "-4"));

        Assert.Equal(
            [
                (1, AccountRoles.Inventory, Inventory, plainInventory, 20m),
                (1, AccountRoles.InventoryAdjustment, TestAdj, plainAdjustment, -20m),
                (2, AccountRoles.Inventory, Inventory, otherInventory, 30m),
                (2, AccountRoles.InventoryAdjustment, otherAccount, otherAdjustment, -30m),
                (3, AccountRoles.Inventory, Inventory, plainInventory, 10m),
                (3, AccountRoles.InventoryAdjustment, TestAdj, plainAdjustment, -10m),
                (4, AccountRoles.InventoryAdjustment, otherAccount, otherAdjustment, 12m),
                (4, AccountRoles.Inventory, Inventory, otherInventory, -12m),
            ],
            (await _data.JournalAsync(id, reversing: false)).Select(line => (line.DocumentLine, line.Role, line.AccountId, line.RuleId, line.Amount)));
        await _data.AssertInvariantsAsync();
    }

    [Fact]
    public async Task P9_14_lines_that_share_a_role_and_its_keys_resolve_it_once_and_another_group_or_reason_code_resolves_again()
    {
        (Guid otherAccount, _) = await AccountTestData.CreateAccountAsync(_host, "4994", cancellationToken: Ct);
        string group = await _data.MasterData.GroupAsync("p914c");
        (Guid inventory, Guid anyReason) = await _data.MasterData.StockedRulesAsync(LifecycleTestData.Se01, group, "p914c");
        Guid scrap = await _data.RuleAsync(otherAccount, "2026-01-01", group, nameof(ReasonCode.Scrap), "p914c-scrap");
        Guid item = await _data.ItemAsync("ITEM-P914C", group);
        (Guid other, Guid otherInventory, Guid otherAdjustment) = await ItemInNewGroupAsync("p914d", TestAdj);
        Guid document = await _data.DraftAsync("p914c", [Line(1, item, "1", "1.00"), Line(2, item, "2", "1.00"), Line(3, item, "3", "1.00"), Line(4, other, "4", "1.00"), Line(5, item, "5", "1.00")]);
        JsonArray lines = (await _host.GetAsync($"/v1/kernel/companies/{LifecycleTestData.Se01}/inventory-adjustments/{document}", cancellationToken: Ct)).Json!["lines"]!.AsArray();

        // The posting service itself, with a resolver that records its calls; the transaction rolls back. A document has one reason
        // code, so only a posting request can bring two of them into one posting.
        await using AsyncServiceScope scope = _host.Services.CreateAsyncScope();
        IServiceProvider services = scope.ServiceProvider;
        await using NpgsqlDataSource dataSource = NpgsqlDataSource.Create(_db.ConnectionStringFor("themis_app"));
        await using NpgsqlUnitOfWork unitOfWork = await NpgsqlUnitOfWork.BeginAsync(dataSource, Ct, installationContext: true);
        Result<Principal> clerk = await services.GetRequiredService<IAccessControl>().ResolvePrincipalAsync(unitOfWork, new AuthenticatedSubject(TestUsers.ClerkSubject), Ct);
        Assert.True(IdempotencyKey.TryFrom("p914-count", out IdempotencyKey key));
        CommandContext context = new(CommandId.New(), CorrelationIds.Fresh(), clerk.Value, key, TimeProvider.System.GetUtcNow(), unitOfWork);
        RecordingResolver resolver = new(services.GetRequiredService<IAccountResolver>());
        InventoryPostingService posting = ActivatorUtilities.CreateInstance<InventoryPostingService>(services, resolver);
        BusinessDate june = new(DateOnly.Parse(LifecycleTestData.June, System.Globalization.CultureInfo.InvariantCulture));
        PostingMovement Movement(int number, Guid itemId, ReasonCode reason) => new(
            lines.Single(line => line!["lineNumber"]!.GetValue<int>() == number)!["id"]!.GetValue<Guid>(), number, itemId, LifecycleTestData.DefaultWarehouse, StockStatus.Available, UnitCode.From("H87"), number,
            MovementType.AdjustmentIn, 1.00m, new PostingRole(AccountRoles.Inventory), new PostingRole(AccountRoles.InventoryAdjustment, reason));

        Result<PostingOutcome> outcome = await posting.PostAsync(
            new NewPosting(document, LifecycleTestData.Se01, CurrencyCode.From("SEK"), june, june, MayPostSoftClosed: false, DocumentTypes.InventoryAdjustment, "Inventory adjustment",
                [Movement(1, item, ReasonCode.CountDifference), Movement(2, item, ReasonCode.CountDifference), Movement(3, item, ReasonCode.Scrap), Movement(4, other, ReasonCode.CountDifference), Movement(5, item, ReasonCode.Scrap)]),
            context,
            Ct);

        Assert.True(outcome.IsSuccess, string.Join("; ", outcome.IsFailure ? outcome.Errors.Select(error => error.Message) : []));
        Code first = Code.From(group);
        Assert.Equal(5, resolver.Calls.Count);
        Assert.Equal(
            [
                (AccountRoles.Inventory, new PostingKeys(first)),
                (AccountRoles.InventoryAdjustment, new PostingKeys(first, ReasonCode: ReasonCode.CountDifference)),
                (AccountRoles.InventoryAdjustment, new PostingKeys(first, ReasonCode: ReasonCode.Scrap)),
            ],
            resolver.Calls.Where(call => call.Keys.ItemPostingGroup == first));

        await unitOfWork.EnsureRoleAsync(DatabaseRole.Kernel, Ct);
        IReadOnlyList<(decimal Amount, Guid Rule)> journal = await unitOfWork.QueryAsync(
            DatabaseRole.Kernel,
            "SELECT amount, posting_rule_id FROM kernel.journal_line WHERE journal_entry_id = @id ORDER BY line_number",
            new Dictionary<string, object?> { ["id"] = outcome.Value.JournalEntryId },
            reader => (reader.GetDecimal(0), reader.GetGuid(1)),
            Ct);
        Assert.Equal(
            [(1m, inventory), (-1m, anyReason), (2m, inventory), (-2m, anyReason), (3m, inventory), (-3m, scrap), (4m, otherInventory), (-4m, otherAdjustment), (5m, inventory), (-5m, scrap)],
            journal);
        await unitOfWork.RollbackAsync(Ct);
    }

    private static Guid Inventory => Milestone1GeneralLedgerFixture.InventoryAccountId;

    private async Task<(Guid Item, Guid InventoryRule, Guid AdjustmentRule)> ItemInNewGroupAsync(string key, Guid adjustmentAccount)
    {
        string group = await _data.MasterData.GroupAsync(key);
        Guid inventory = await _data.MasterData.RuleAsync(LifecycleTestData.Se01, AccountRoles.Inventory, Inventory, group, key + "-inv");
        Guid adjustment = await _data.MasterData.RuleAsync(LifecycleTestData.Se01, AccountRoles.InventoryAdjustment, adjustmentAccount, group, key + "-adj");
        return (await _data.ItemAsync("ITEM-" + key.ToUpperInvariant(), group), inventory, adjustment);
    }

    private sealed class RecordingResolver(IAccountResolver inner) : IAccountResolver
    {
        public List<(string Role, PostingKeys Keys)> Calls { get; } = [];

        public Task<Result<AccountResolution>> ResolveAsync(IUnitOfWork unitOfWork, Guid companyId, string accountRole, BusinessDate postingDate, PostingKeys keys, CancellationToken cancellationToken)
        {
            Calls.Add((accountRole, keys));
            return inner.ResolveAsync(unitOfWork, companyId, accountRole, postingDate, keys, cancellationToken);
        }
    }
}
