using Themis.Integration.Tests.Posting;
using Themis.Kernel.Organisation;
using Themis.Kernel.Posting;

namespace Themis.Integration.Tests.Pipeline;

/// <summary>
/// The declared error codes that no other test named (MC-6, merge controls task): each is answered through the pipeline by a command
/// that declares it. CommandCatalogueTests holds the list of the codes that are still without a test.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class DeclaredErrorCodeTests : IAsyncLifetime
{
    private static readonly Guid Company = Milestone1OrganisationFixture.CompanyId;
    private static readonly string Long = new('X', 1000);

    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;

    public DeclaredErrorCodeTests(PostgresFixture db)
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

    /// <summary>A command without the named member, or with it too long or invalid, and every code its answer must carry.</summary>
    private static readonly Dictionary<string, (string Path, object Body, string? IfMatch, string[] Codes)> Invalid = new(StringComparer.Ordinal)
    {
        ["COMPANY.CREATE without its members"] = ("/v1/kernel/companies", new { fiscalYearStartMonth = 1 }, null,
            ["organisation_number_required", "country_code_required", "base_currency_required", "time_zone_required", "chart_of_accounts_required"]),
        ["COMPANY.CREATE with texts too long"] = ("/v1/kernel/companies", new { legalName = TestPersonalData.Name(Long), organisationNumber = TestPersonalData.OrganisationNumber(Long), vatNumber = TestPersonalData.VatNumber(Long), fiscalYearStartMonth = 1 }, null,
            ["legal_name_too_long", "organisation_number_too_long", "vat_number_too_long"]),
        ["PARTY.CREATE without its type"] = ("/v1/kernel/parties", new { name = TestPersonalData.Name("Party"), language = Long }, null, ["party_type_required", "language_too_long"]),
        ["POSTING_PROFILE_RULE.CREATE without its members"] = ("/v1/kernel/posting-profile-rules", new { companyId = Company }, null, ["account_role_required", "account_required"]),
        ["POSTING_PROFILE_RULE.CREATE with an unknown role and an end before its start"] = ("/v1/kernel/posting-profile-rules", new { companyId = Company, accountRole = "NO_SUCH_ROLE", accountId = Guid.NewGuid(), validFrom = "2026-06-01", validTo = "2026-06-01" }, null,
            ["account_role_unknown", "valid_to_not_after_valid_from"]),
        ["POSTING_PROFILE_RULE.UPDATE without its date"] = ($"/v1/kernel/posting-profile-rules/{Guid.NewGuid()}/update", new { }, "\"1\"", ["account_required", "effective_from_required"]),
        ["ACCOUNT.CREATE without its type"] = ("/v1/kernel/accounts", new { name = "Account" }, null, ["account_type_required"]),
        ["CHART_OF_ACCOUNTS.CREATE with a template too long"] = ("/v1/kernel/charts-of-accounts", new { code = "DEC-1", name = "Chart", template = Long }, null, ["template_too_long"]),
        ["NUMBER_SERIES.CREATE without its document type"] = ("/v1/kernel/number-series", new { companyId = Company }, null, ["document_type_required"]),
        ["ITEM_COMPANY.CREATE without its item"] = ("/v1/kernel/item-companies", new { companyId = Company }, null, ["item_required"]),
        ["SETTING.SET with an invalid key and no value"] = ("/v1/kernel/settings/set", new { key = "Not A Key", level = "Installation" }, "\"0\"", ["setting_key_invalid", "setting_value_required"]),
    };

    public static TheoryData<string> InvalidCommands() => [.. Invalid.Keys];

    [Theory]
    [MemberData(nameof(InvalidCommands))]
    public async Task R_API_03_a_command_with_missing_or_invalid_members_answers_400_with_each_declared_code(string command)
    {
        (string path, object body, string? ifMatch, string[] codes) = Invalid[command];

        CommandReply reply = await _host.PostAsync(path, body, "declared", ifMatch: ifMatch, cancellationToken: Ct);

        Assert.Equal(400, reply.Status);
        Assert.All(codes, code => Assert.Contains($"\"{code}\"", reply.Body, StringComparison.Ordinal));
    }

    /// <summary>
    /// The backstop of D-64: no command leaves a company with another organisation number than its party's, so the row is planted. Otherwise
    /// the company's own number, or the party's identity, refuses the link first.
    /// </summary>
    [Fact]
    public async Task R_MD_05_D_64_a_link_to_a_party_that_already_is_a_companys_own_answers_party_already_company_party()
    {
        Guid party = Guid.NewGuid();
        string number = TestPersonalData.OrganisationNumber("555555-6100");
        string other = TestPersonalData.OrganisationNumber("555555-6101");
        string name = TestPersonalData.Name("Planted party");
        await _db.CleanupAsync(
            $"INSERT INTO kernel.party (id, party_number, party_type, name, organisation_number, country_code, language, status, created_at, created_by, updated_at, updated_by) SELECT '{party}', 'DEC-P', party_type, '{name}', '{number}', country_code, language, status, created_at, created_by, updated_at, updated_by FROM kernel.party WHERE id = '{Milestone1OrganisationFixture.CompanyPartyId}'; " +
            $"INSERT INTO kernel.company (id, code, party_id, legal_name, organisation_number, organisation_number_normalised, country_code, base_currency, time_zone, fiscal_year_start_month, chart_of_accounts_id, rounding_mode, tax_rounding_level, status, created_at, created_by, updated_at, updated_by) SELECT gen_random_uuid(), 'DEC-C', '{party}', '{name}', '{other}', '{DuplicateKeys.Normalise(other)}', country_code, base_currency, time_zone, fiscal_year_start_month, chart_of_accounts_id, rounding_mode, tax_rounding_level, status, created_at, created_by, updated_at, updated_by FROM kernel.company WHERE id = '{Company}'", Ct);

        CommandReply reply = await _host.PostAsync("/v1/kernel/companies", new
        {
            code = "DEC-2",
            legalName = name,
            organisationNumber = number,
            countryCode = "SE",
            baseCurrency = "SEK",
            timeZone = "Europe/Stockholm",
            fiscalYearStartMonth = 1,
            chartOfAccountsId = Milestone1OrganisationFixture.ChartOfAccountsId,
            taxRoundingLevel = "Line",
            partyId = party,
            partyVersion = 1,
        }, "party-taken", cancellationToken: Ct);

        Assert.Equal((422, "party_already_company_party"), (reply.Status, reply.Code));
    }

    [Theory]
    [InlineData("block")]
    [InlineData("unblock")]
    [InlineData("deactivate")]
    [InlineData("reactivate")]
    public async Task R_API_03_a_lifecycle_command_on_an_unknown_item_company_row_answers_404(string action)
    {
        CommandReply reply = await _host.PostAsync($"/v1/kernel/item-companies/{Guid.NewGuid()}/{action}", action == "block" ? new { reason = "Test" } : null, "unknown-row", ifMatch: "\"1\"", cancellationToken: Ct);

        Assert.Equal((404, "item_company_not_found"), (reply.Status, reply.Code));
    }

    [Fact]
    public async Task R_INV_05_R_PP_02_a_posting_with_a_cost_on_an_outbound_line_without_a_cost_on_a_blocked_account_or_without_a_rule_answers_its_declared_code()
    {
        CommandReply item = await _host.PostAsync("/v1/kernel/items", new { companyId = Company, itemNumber = "DEC-1", description = "Item", itemType = "Stocked", baseUnit = "H87", lotTracking = "None", itemPostingGroup = "TRADE_GOODS", taxClass = "Standard", costingMethod = "MovingAverage", salesAllowed = true, purchaseAllowed = true }, "item", cancellationToken: Ct);
        Guid id = item.Json!["id"]!.GetValue<Guid>();

        Assert.Equal((422, "entered_unit_cost_required"), await PostAsync(id, "no-cost", "5", null));
        Assert.Equal((422, "entered_unit_cost_on_outbound"), await PostAsync(id, "outbound", "-5", "1.00"));

        await _db.CleanupAsync($"UPDATE kernel.account SET status = 'Blocked' WHERE id = '{Milestone1GeneralLedgerFixture.AdjustmentAccountId}'", Ct);
        try
        {
            Assert.Equal((422, "posting_rule_account_not_active"), await PostAsync(id, "blocked", "5", "1.00"));
        }
        finally
        {
            await _db.CleanupAsync($"UPDATE kernel.account SET status = 'Active' WHERE id = '{Milestone1GeneralLedgerFixture.AdjustmentAccountId}'", CancellationToken.None);
        }

        await using IncompleteProfileSeam seam = await IncompleteProfileSeam.WithoutRulesAsync(_db, Ct, Milestone1GeneralLedgerFixture.ScrapRuleId);
        Assert.Equal((422, "posting_rule_missing"), await PostAsync(id, "no-rule", "5", "1.00", "Scrap"));
    }

    private async Task<(int Status, string? Code)> PostAsync(Guid item, string key, string quantity, string? cost, string reasonCode = "CountDifference")
    {
        CommandReply draft = await _host.PostAsync("/v1/kernel/inventory-adjustments", new
        {
            companyId = Company,
            documentDate = "2026-06-15",
            postingDate = "2026-06-15",
            reasonCode,
            warehouseId = Milestone1OrganisationFixture.WarehouseId,
            lines = new[] { new { lineNumber = 1, itemId = item, quantity, stockStatus = "Available", enteredUnitCost = cost } },
        }, key + "-create", cancellationToken: Ct);
        Assert.True(draft.Status == 200, draft.Body);
        CommandReply posted = await _host.PostAsync($"/v1/kernel/inventory-adjustments/{draft.Json!["id"]!.GetValue<Guid>()}/post", null, key + "-post", ifMatch: draft.ETag, cancellationToken: Ct);
        return (posted.Status, posted.Code);
    }
}
