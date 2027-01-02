using Themis.Integration.Tests.MasterData;
using Themis.Integration.Tests.Organisation;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Posting;

namespace Themis.Integration.Tests.Documents;

/// <summary>
/// The two account roles of the goods receipt before an installation has mapped them (milestone 3 step 6, release 6-1; S6-14, D-71, D-91), on a host where a
/// module's type posts a Receipt: no command is refused for lack of them, and Themis.Migrator names what is still to be mapped.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class GoodsReceiptRolesTests : PurchaseDocumentTestBase, IClassFixture<ModuleDocumentsDatabase>
{
    private const string Mapped = "Posting profile: every item group in use has rules for the goods receipt roles.";

    private readonly ModuleDocumentsDatabase _database;
    private LifecycleTestData _lifecycle = null!;

    public GoodsReceiptRolesTests(ModuleDocumentsDatabase db)
        : base(db)
    {
        _database = db;
    }

    private protected override Task SetupAsync()
    {
        _lifecycle = new LifecycleTestData(Host, Ct);
        return Task.CompletedTask;
    }

    [Fact]
    public async Task S6_14_D_71_R_PP_05_no_command_that_checks_the_posting_profile_asks_for_the_two_roles_of_the_goods_receipt_yet()
    {
        string group = await _lifecycle.GroupAsync("gr-roles");
        await _lifecycle.StockedRulesAsync(LifecycleTestData.Se01, group, "gr-roles");
        Guid account = Created(await Host.PostAsync(AccountTestData.Accounts, AccountTestData.Create("2498", "Liability", isControl: true, name: "Accrual without a full period"), "gr-roles-account", cancellationToken: Ct));
        Guid accrual = await _lifecycle.RuleAsync(LifecycleTestData.Se01, AccountRoles.GoodsReceivedNotInvoiced, account, group, "gr-roles-accrual");

        // ITEM.CREATE and ITEM.UPDATE to Stocked; ITEM_COMPANY.REACTIVATE.
        (Guid item, Guid row) = await _lifecycle.ItemOfTypeAsync("GR-ROLES", "Stocked", group);
        (Guid service, _) = await _lifecycle.ItemOfTypeAsync("GR-ROLES-SERVICE", "Service", group);
        Accepted(await _lifecycle.UpdateItemAsync(service, 1, "gr-roles-type"));
        Accepted(await _lifecycle.ItemCompanyAsync(row, "deactivate", 1, "gr-roles-deactivate"));
        Accepted(await _lifecycle.ItemCompanyAsync(row, "reactivate", 2, "gr-roles-reactivate"));
        // POSTING_PROFILE_RULE.END of the accrual rule itself, with two Active Stocked items in its group.
        Accepted(await Host.PostAsync($"/v1/kernel/posting-profile-rules/{accrual}/end", new { validTo = "2026-03-01" }, "gr-roles-end", "\"1\"", cancellationToken: Ct));
        // FISCAL_YEAR.CREATE, and FISCAL_PERIOD.SOFT_CLOSE of a period of it.
        Accepted(await Host.PostAsync(FiscalYearTestData.Years, new { companyId = LifecycleTestData.Se01, code = "2027" }, "gr-roles-year", cancellationToken: Ct));
        Guid period = (Guid)(await Host.ScalarAsync("SELECT p.id FROM kernel.fiscal_period p JOIN kernel.fiscal_year y ON y.id = p.fiscal_year_id WHERE p.company_id = @company AND y.code = '2027' ORDER BY p.start_date LIMIT 1", Ct, ("company", LifecycleTestData.Se01)))!;
        Accepted(await Host.PostAsync($"/v1/kernel/fiscal-periods/{period}/soft-close", null, "gr-roles-soft-close", "\"1\"", cancellationToken: Ct));

        Assert.Equal(1L, await Host.ScalarAsync("SELECT count(*) FROM kernel.item_company WHERE item_id = @item AND status = 'Active'", Ct, ("item", item)));
    }

    [Fact]
    public async Task S6_14_D_91_the_migrator_names_each_group_in_use_without_a_rule_for_the_two_roles_and_ends_with_exit_code_0()
    {
        string[] before = await MigrateAsync();
        Assert.Contains(before, line => line.StartsWith("Posting profile: ", StringComparison.Ordinal) && line.EndsWith("gap(s) for the goods receipt roles, which postings of goods receipts will need (D-71). Nothing is stopped.", StringComparison.Ordinal));
        string[] gaps = Of(before, "TRADE_GOODS");
        Assert.Equal(2, gaps.Length);
        Assert.Contains(gaps, line => line.Contains(AccountRoles.GoodsReceivedNotInvoiced, StringComparison.Ordinal));
        Assert.Contains(gaps, line => line.Contains(AccountRoles.ReceiptReversalDifference, StringComparison.Ordinal));
        Assert.All(gaps, line => Assert.Contains("SE01", line, StringComparison.Ordinal));

        // A group no Active Stocked item uses is not named.
        string unused = await _lifecycle.GroupAsync("gr-unused");
        Assert.Empty(Of(await MigrateAsync(), unused));

        foreach ((string role, string number, string type, bool control) in new[] { (AccountRoles.GoodsReceivedNotInvoiced, "2497", "Liability", true), (AccountRoles.ReceiptReversalDifference, "4997", "Expense", false) })
        {
            Guid account = Created(await Host.PostAsync(AccountTestData.Accounts, AccountTestData.Create(number, type, isControl: control, name: "Goods receipt role"), "gr-account-" + number, cancellationToken: Ct));
            await _lifecycle.RuleAsync(LifecycleTestData.Se01, role, account, "TRADE_GOODS", "gr-rule-" + number);
        }

        string[] after = await MigrateAsync();
        Assert.Empty(Of(after, "TRADE_GOODS"));
        // The group of the other test of this class may still be there.
        Assert.Equal(!after.Any(line => line.Contains("gap(s)", StringComparison.Ordinal)), after.Contains(Mapped));
    }

    private static string[] Of(string[] lines, string group) => [.. lines.Where(line => line.StartsWith("Posting profile: ", StringComparison.Ordinal) && line.Contains(group, StringComparison.Ordinal))];

    /// <summary>A run of the migrator on the class's database: its exit code is 0, and what it writes to the output comes back; the classes of this collection run one at a time.</summary>
    private async Task<string[]> MigrateAsync()
    {
        string migrator = _database.ConnectionStringFor("themis_migrator");
        TextWriter original = Console.Out;
        await using StringWriter captured = new();
        try
        {
            Console.SetOut(captured);
            Assert.Equal(0, await Themis.Migrator.Program.RunAsync(["--connection", migrator], PostgresFixture.MigratorEnvironment));
        }
        finally
        {
            Console.SetOut(original);
        }

        return captured.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
    }

    private static void Accepted(CommandReply reply) => Assert.True(reply.Status == 200, reply.Body);

    private static Guid Created(CommandReply reply)
    {
        Accepted(reply);
        return reply.Json!["id"]!.GetValue<Guid>();
    }
}
