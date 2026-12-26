using Microsoft.Extensions.DependencyInjection;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Organisation;

namespace Themis.Integration.Tests.Organisation;

/// <summary>
/// The test data of the FISCAL_YEAR.CREATE tests (milestone 2 step 6): companies without a year through COMPANY.CREATE, items,
/// groups and inventory adjustments through the commands, and the fixture calendar changed past the commands as the migrator
/// role (every SE01 period Closed), which <see cref="PostgresFixture.TruncateAsync"/> restores.
/// </summary>
internal static class FiscalYearTestData
{
    public const string Years = "/v1/kernel/fiscal-years";
    public const string Items = "/v1/kernel/items";
    public const string Adjustments = "/v1/kernel/inventory-adjustments";

    public static readonly Guid Se01 = Milestone1OrganisationFixture.CompanyId;
    public static readonly Guid Warehouse = Milestone1OrganisationFixture.WarehouseId;

    /// <summary>A company with no fiscal year, created with COMPANY.CREATE on the fixture chart; the fixture administrator gets a company-wide assignment in it.</summary>
    public static Task<Guid> CreateCompanyAsync(PipelineTestHost host, string code, string organisationNumber, CancellationToken cancellationToken) =>
        AccountTestData.CreateCompanyAsync(host, code, organisationNumber, Milestone1OrganisationFixture.ChartOfAccountsId, cancellationToken);

    /// <summary>The COMPANY.UPDATE body of a company <see cref="CreateCompanyAsync"/> created, with the fiscal year start month.</summary>
    public static object CompanyUpdate(string code, string organisationNumber, int fiscalYearStartMonth) =>
        OrganisationBodies.Se01Update(legalName: TestPersonalData.Name($"Company {code}"), organisationNumber: TestPersonalData.OrganisationNumber(organisationNumber), vatNumber: null, baseCurrency: "EUR", fiscalYearStartMonth: fiscalYearStartMonth);

    /// <summary>A fiscal year 2026 of the company with its twelve Open periods, written as rows by the migrator role, with no series.</summary>
    public static Task InsertYearAsync(PostgresFixture db, Guid company, CancellationToken cancellationToken) =>
        AccountTestData.InsertFiscalYearAsync(db, company, 2026, closedPeriods: 0, cancellationToken);

    /// <summary>Every SE01 period Closed, past the commands: the company then has no period that is not Closed (D-71).</summary>
    public static Task CloseAllSe01PeriodsAsync(PostgresFixture db, CancellationToken cancellationToken) =>
        db.ExecuteAsMigratorAsync($"UPDATE kernel.fiscal_period SET status = 'Closed' WHERE company_id = '{Se01}'", cancellationToken);

    /// <summary>A new item posting group with a unique code; the shared cleanup removes it.</summary>
    public static async Task<string> CreateGroupAsync(PipelineTestHost host, string prefix, CancellationToken cancellationToken)
    {
        string code = $"{prefix}_{Guid.NewGuid():N}"[..(prefix.Length + 9)].ToUpperInvariant();
        CommandReply reply = await host.PostAsync("/v1/kernel/item-posting-groups", new { code, name = "Fiscal year group " + code }, "group-" + code, cancellationToken: cancellationToken);
        Assert.True(reply.Status == 200, reply.Body);
        return code;
    }

    public static Task<CommandReply> PostItemAsync(PipelineTestHost host, string number, string group, string key, CancellationToken cancellationToken) =>
        host.PostAsync(Items, new { companyId = Se01, itemNumber = number, description = "Fiscal year test item", itemType = "Stocked", baseUnit = "H87", lotTracking = "None", itemPostingGroup = group, taxClass = "Standard", costingMethod = "MovingAverage", salesAllowed = true, purchaseAllowed = true }, key, subject: TestUsers.ClerkSubject, cancellationToken: cancellationToken);

    public static async Task<Guid> CreateItemAsync(PipelineTestHost host, string number, string group, CancellationToken cancellationToken)
    {
        CommandReply reply = await PostItemAsync(host, number, group, "item-" + number, cancellationToken);
        Assert.True(reply.Status == 200, reply.Body);
        return reply.Json!["id"]!.GetValue<Guid>();
    }

    /// <summary>A draft inventory adjustment of ten units in on the posting date, CountDifference.</summary>
    public static async Task<Guid> DraftAsync(PipelineTestHost host, Guid item, string postingDate, string key, CancellationToken cancellationToken)
    {
        CommandReply draft = await host.PostAsync(Adjustments, new { companyId = Se01, documentDate = postingDate, reasonCode = "CountDifference", warehouseId = Warehouse, postingDate, lines = new[] { new { lineNumber = 1, itemId = item, quantity = "10", warehouseId = Warehouse, stockStatus = "Available", enteredUnitCost = "1.00" } } }, "draft-" + key, subject: TestUsers.ClerkSubject, cancellationToken: cancellationToken);
        Assert.True(draft.Status == 200, draft.Body);
        return draft.Json!["id"]!.GetValue<Guid>();
    }

    public static Task<CommandReply> PostAdjustmentAsync(PipelineTestHost host, Guid draft, string key, CancellationToken cancellationToken) =>
        host.PostAsync($"{Adjustments}/{draft}/post", null, "post-" + key, ifMatch: "\"1\"", subject: TestUsers.ClerkSubject, cancellationToken: cancellationToken);

    /// <summary>The completeness check with no pending change on SE01, on a fresh unit of work (D-71).</summary>
    public static async Task<IReadOnlyList<PostingProfileGap>> GapsAsync(PipelineTestHost host, CancellationToken cancellationToken)
    {
        IPostingProfileCompleteness completeness = host.Services.GetRequiredService<IPostingProfileCompleteness>();
        await using IKernelUnitOfWork unitOfWork = await host.Services.GetRequiredService<IUnitOfWorkFactory>().BeginAsync(UnitOfWorkContext.Installation, cancellationToken);
        return await completeness.FindGapsAsync(unitOfWork, Se01, change: null, cancellationToken);
    }

    /// <summary>A 422 under the rule with the code among its errors.</summary>
    public static void AssertRejected(CommandReply reply, string ruleId, string code)
    {
        Assert.True(reply.Status == 422, $"Expected 422 {ruleId} {code}, got {reply.Status}: {reply.Body}");
        Assert.Equal(ruleId, reply.RuleId);
        Assert.Contains(reply.Json!["errors"]!.AsArray(), error => error!["code"]!.GetValue<string>() == code);
    }

    /// <summary>A 400 with the code among its errors, naming the field.</summary>
    public static void AssertInvalid(CommandReply reply, string code, string field)
    {
        Assert.True(reply.Status == 400, $"Expected 400 {code}, got {reply.Status}: {reply.Body}");
        Assert.Contains(reply.Json!["errors"]!.AsArray(), error => error!["code"]!.GetValue<string>() == code && error["details"]?["field"]?.GetValue<string>() == field);
    }
}
