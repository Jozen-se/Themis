using Npgsql;
using Themis.Integration.Tests.Organisation;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Organisation;
using Themis.Kernel.Posting;

namespace Themis.Integration.Tests.MasterData;

/// <summary>
/// What the milestone 2 step 7a tests share (P7-1 to P7-13): items in SE01 with their ItemCompany row, warehouses of the
/// fixture site, drafts and postings of inventory adjustments, and the lifecycle commands of ITEM_COMPANY, WAREHOUSE and
/// COMPANY. Every helper goes through the commands, as a client does.
/// </summary>
internal sealed class LifecycleTestData
{
    public const string June = "2026-06-15";
    public const string Adjustments = "/v1/kernel/inventory-adjustments";

    public static readonly Guid Se01 = Milestone1OrganisationFixture.CompanyId;
    public static readonly Guid Site = Milestone1OrganisationFixture.SiteId;
    public static readonly Guid DefaultWarehouse = Milestone1OrganisationFixture.WarehouseId;

    private readonly PipelineTestHost _host;
    private readonly CancellationToken _ct;

    public LifecycleTestData(PipelineTestHost host, CancellationToken cancellationToken)
    {
        _host = host;
        _ct = cancellationToken;
    }

    public static string ItemCompanyCommand(Guid id, string verb) => $"/v1/kernel/item-companies/{id}/{verb}";

    public static string ItemCompanyRead(Guid company, Guid id) => $"/v1/kernel/companies/{company}/item-companies/{id}";

    public static string WarehouseCommand(Guid id, string verb) => $"/v1/kernel/warehouses/{id}/{verb}";

    public static string CompanyCommand(Guid id, string verb) => $"/v1/kernel/companies/{id}/{verb}";

    /// <summary>A Stocked item in SE01 through ITEM.CREATE; returns the item and its ItemCompany row.</summary>
    public async Task<(Guid Item, Guid Row)> ItemAsync(string number, string group = "TRADE_GOODS", Guid? defaultWarehouse = null)
    {
        CommandReply reply = await CreateItemAsync(number, group, defaultWarehouse);
        Assert.True(reply.Status == 200, reply.Body);
        return (reply.Json!["id"]!.GetValue<Guid>(), reply.Json!["company"]!["id"]!.GetValue<Guid>());
    }

    public Task<CommandReply> CreateItemAsync(string number, string group = "TRADE_GOODS", Guid? defaultWarehouse = null, string itemType = "Stocked") =>
        _host.PostAsync("/v1/kernel/items", new { companyId = Se01, itemNumber = number, description = "Lifecycle test item", itemType, baseUnit = "H87", lotTracking = "None", itemPostingGroup = group, taxClass = "Standard", costingMethod = "MovingAverage", salesAllowed = true, purchaseAllowed = true, defaultWarehouseId = defaultWarehouse },
            "item-" + number, subject: TestUsers.ClerkSubject, cancellationToken: _ct);

    /// <summary>An item of the type in SE01 through ITEM.CREATE (milestone 2 step 7b); returns the item and its ItemCompany row.</summary>
    public async Task<(Guid Item, Guid Row)> ItemOfTypeAsync(string number, string itemType, string group = "TRADE_GOODS")
    {
        CommandReply reply = await CreateItemAsync(number, group, itemType: itemType);
        Assert.True(reply.Status == 200, reply.Body);
        return (reply.Json!["id"]!.GetValue<Guid>(), reply.Json!["company"]!["id"]!.GetValue<Guid>());
    }

    public static string ItemUpdate(Guid item) => $"/v1/kernel/items/{item}/update";

    /// <summary>ITEM.UPDATE (milestone 2 step 7b) with the item's attributes as ItemAsync creates them unless named.</summary>
    public Task<CommandReply> UpdateItemAsync(Guid item, long version, string key, string itemType = "Stocked", string baseUnit = "H87", string lotTracking = "None", string description = "Lifecycle test item", string? itemNumber = null, string? salesMultiple = null) =>
        _host.PostAsync(ItemUpdate(item), new { description, itemType, baseUnit, lotTracking, itemNumber, salesMultiple }, key, ifMatch: $"\"{version}\"", cancellationToken: _ct);

    /// <summary>ITEM_COMPANY.CREATE (milestone 2 step 7b) of the item in the company.</summary>
    public Task<CommandReply> CreateItemCompanyAsync(Guid item, Guid company, string key, string group = "TRADE_GOODS", Guid? defaultWarehouse = null, string? defaultSalesUnit = null, string? defaultPurchaseUnit = null, string? reorderPoint = null, string? reorderQuantity = null, string? safetyStock = null, int? leadTimeDays = null, Guid? preferredSupplier = null) =>
        _host.PostAsync("/v1/kernel/item-companies", new { companyId = company, itemId = item, itemPostingGroup = group, taxClass = "Standard", costingMethod = "MovingAverage", salesAllowed = true, purchaseAllowed = true, defaultWarehouseId = defaultWarehouse, defaultSalesUnit, defaultPurchaseUnit, reorderPoint, reorderQuantity, safetyStock, leadTimeDays, preferredSupplierRoleId = preferredSupplier }, key, cancellationToken: _ct);

    /// <summary>ITEM_COMPANY.UPDATE (milestone 2 step 7b) of the row.</summary>
    public Task<CommandReply> UpdateItemCompanyAsync(Guid row, long version, string key, string group = "TRADE_GOODS", string taxClass = "Standard", Guid? defaultWarehouse = null, string? defaultPurchaseUnit = null, string? reorderPoint = null, string? reorderQuantity = null, string? safetyStock = null, int? leadTimeDays = null, string? defaultSalesUnit = null, Guid? preferredSupplier = null) =>
        _host.PostAsync(ItemCompanyCommand(row, "update"), new { itemPostingGroup = group, taxClass, salesAllowed = true, purchaseAllowed = true, defaultWarehouseId = defaultWarehouse, defaultSalesUnit, defaultPurchaseUnit, reorderPoint, reorderQuantity, safetyStock, leadTimeDays, preferredSupplierRoleId = preferredSupplier }, key, ifMatch: $"\"{version}\"", cancellationToken: _ct);

    /// <summary>ITEM_UNIT.CREATE (milestone 3 step 2) of a unit of the item; for Purchase only unless the purposes are named.</summary>
    public Task<CommandReply> CreateItemUnitAsync(Guid item, string unitCode, string key, string factor = "100", params string[] purposes) =>
        _host.PostAsync("/v1/kernel/item-units", new { itemId = item, unitCode, factorToBase = factor, purposes = purposes.Length == 0 ? ["Purchase"] : purposes }, key, cancellationToken: _ct);

    /// <summary>An item unit through ITEM_UNIT.CREATE; returns its id.</summary>
    public async Task<Guid> ItemUnitAsync(Guid item, string unitCode, string key, string factor = "100", params string[] purposes)
    {
        CommandReply reply = await CreateItemUnitAsync(item, unitCode, key, factor, purposes);
        Assert.True(reply.Status == 200, reply.Body);
        return reply.Json!["id"]!.GetValue<Guid>();
    }

    /// <summary>ITEM_UNIT.UPDATE (milestone 3 step 2): the whole new factor and purposes.</summary>
    public Task<CommandReply> UpdateItemUnitAsync(Guid unit, long version, string key, string factor = "100", params string[] purposes) =>
        _host.PostAsync($"/v1/kernel/item-units/{unit}/update", new { factorToBase = factor, purposes = purposes.Length == 0 ? ["Purchase"] : purposes }, key, ifMatch: $"\"{version}\"", cancellationToken: _ct);

    /// <summary>A new item posting group with no rules (milestone 2 step 7b).</summary>
    public async Task<string> GroupAsync(string key)
    {
        string group = $"G{key}_{Guid.NewGuid():N}"[..12].ToUpperInvariant().Replace('-', '_');
        CommandReply created = await _host.PostAsync("/v1/kernel/item-posting-groups", new { code = group, name = "Group " + group }, "group-" + key, cancellationToken: _ct);
        Assert.True(created.Status == 200, created.Body);
        return group;
    }

    /// <summary>A posting profile rule through POSTING_PROFILE_RULE.CREATE, keyed by the group only (an adjustment rule then maps any reason).</summary>
    public async Task<Guid> RuleAsync(Guid company, string role, Guid account, string group, string key)
    {
        CommandReply reply = await _host.PostAsync("/v1/kernel/posting-profile-rules", new { companyId = company, accountRole = role, accountId = account, validFrom = "2026-01-01", itemPostingGroup = group }, "rule-" + key, cancellationToken: _ct);
        Assert.True(reply.Status == 200, reply.Body);
        return reply.Json!["id"]!.GetValue<Guid>();
    }

    /// <summary>The INVENTORY and INVENTORY_ADJUSTMENT rules a Stocked item's group needs in the company (D-71, P5-17); returns the INVENTORY rule.</summary>
    public async Task<(Guid Inventory, Guid Adjustment)> StockedRulesAsync(Guid company, string group, string key) =>
        (await RuleAsync(company, Themis.Kernel.Contracts.Posting.AccountRoles.Inventory, Milestone1GeneralLedgerFixture.InventoryAccountId, group, key + "-inv"),
         await RuleAsync(company, Themis.Kernel.Contracts.Posting.AccountRoles.InventoryAdjustment, Milestone1GeneralLedgerFixture.AdjustmentAccountId, group, key + "-adj"));

    /// <summary>
    /// A second company, SE02, on the fixture chart through COMPANY.CREATE (milestone 2 step 7b), with its first fiscal year 2026 through
    /// FISCAL_YEAR.CREATE (all periods Open, so the D-71 check has a horizon there, and its JOURNAL_ENTRY series), and the INVENTORY and
    /// INVENTORY_ADJUSTMENT rules for TRADE_GOODS.
    /// </summary>
    public async Task<Guid> SecondCompanyAsync()
    {
        Guid company = await AccountTestData.CreateCompanyAsync(_host, "SE02", "556000-0002", Milestone1OrganisationFixture.ChartOfAccountsId, _ct);
        CommandReply year = await _host.PostAsync("/v1/kernel/fiscal-years", new { companyId = company, code = "2026", startDate = "2026-01-01", months = 12, journalEntryPrefixTemplate = "SE02JE{fiscal_year}-", journalEntryPadding = 6 }, "se02-year", cancellationToken: _ct);
        Assert.True(year.Status == 200, year.Body);
        await StockedRulesAsync(company, "TRADE_GOODS", "se02-trade");
        return company;
    }

    /// <summary>
    /// What a posting needs in the second company (milestone 2 step 7b): an INVENTORY_ADJUSTMENT number series, a site with a default
    /// warehouse, and the clerk's preparer and poster roles there (the fixture's own roles, assigned as the migrator, as the fixture
    /// administrator's assignment is), who prepares and posts there alone, so four-eyes posting is off. Returns the warehouse.
    /// </summary>
    public async Task<Guid> PostingSetupAsync(Guid company)
    {
        CommandReply series = await _host.PostAsync("/v1/kernel/number-series", new { companyId = company, documentType = "INVENTORY_ADJUSTMENT", prefix = "SE02IA-", padding = 6, seriesScope = "Continuous", startNumber = 1 }, "se02-series", cancellationToken: _ct);
        Assert.True(series.Status == 200, series.Body);
        CommandReply site = await _host.PostAsync(OrganisationBodies.Sites, new { companyId = company, code = "SE02S", name = "Second site" }, "se02-site", cancellationToken: _ct);
        Assert.True(site.Status == 200, site.Body);
        CommandReply warehouse = await _host.PostAsync(OrganisationBodies.Warehouses, new { companyId = company, siteId = site.Json!["id"]!.GetValue<Guid>(), code = "SE02W", name = "Second warehouse", isDefault = true }, "se02-warehouse", cancellationToken: _ct);
        Assert.True(warehouse.Status == 200, warehouse.Body);
        string system = Themis.Kernel.Contracts.Security.WellKnownUsers.System.Value.ToString();
        foreach (Guid role in new[] { Themis.Kernel.Identity.Milestone1IdentityFixture.PreparerRoleId, Themis.Kernel.Identity.Milestone1IdentityFixture.PosterRoleId })
        {
            await _host.ScalarAsync(
                "INSERT INTO kernel.role_assignment (id, user_id, role_id, company_id, site_id, valid_from, valid_to, assigned_by, created_at, created_by, updated_at, updated_by) " +
                $"VALUES ('{Guid.NewGuid()}', '{Themis.Kernel.Identity.Milestone1IdentityFixture.ClerkId}', '{role}', '{company}', NULL, '2026-01-01', NULL, '{system}', now(), '{system}', now(), '{system}')", _ct);
        }

        await _host.ScalarAsync(FourEyesTestSettings.OffSql(company), _ct);
        return warehouse.Json!["id"]!.GetValue<Guid>();
    }

    /// <summary>A posted-ready draft in another company (milestone 2 step 7b): one line of 10 at 1.00.</summary>
    public async Task<Guid> DraftInAsync(Guid company, Guid item, Guid warehouse, string key)
    {
        CommandReply reply = await _host.PostAsync(Adjustments, new { companyId = company, documentDate = June, reasonCode = "CountDifference", warehouseId = warehouse, postingDate = June, lines = new[] { new { lineNumber = 1, itemId = item, quantity = "10", warehouseId = warehouse, stockStatus = "Available", enteredUnitCost = "1.00" } } },
            "draft-" + key, subject: TestUsers.ClerkSubject, cancellationToken: _ct);
        Assert.True(reply.Status == 200, reply.Body);
        return reply.Json!["id"]!.GetValue<Guid>();
    }

    /// <summary>A warehouse of the fixture site through WAREHOUSE.CREATE, not the default.</summary>
    public async Task<Guid> WarehouseAsync(string code)
    {
        CommandReply reply = await _host.PostAsync(OrganisationBodies.Warehouses, new { companyId = Se01, siteId = Site, code, name = "Warehouse " + code, isDefault = false }, "warehouse-" + code, cancellationToken: _ct);
        Assert.True(reply.Status == 200, reply.Body);
        return reply.Json!["id"]!.GetValue<Guid>();
    }

    public Task<CommandReply> CreateDraftAsync(Guid item, Guid warehouse, string key, string quantity = "10", string? cost = "1.00") =>
        _host.PostAsync(Adjustments, new { companyId = Se01, documentDate = June, reasonCode = "CountDifference", warehouseId = warehouse, postingDate = June, lines = new[] { new { lineNumber = 1, itemId = item, quantity, warehouseId = warehouse, stockStatus = "Available", enteredUnitCost = cost } } },
            "draft-" + key, subject: TestUsers.ClerkSubject, cancellationToken: _ct);

    public async Task<Guid> DraftAsync(Guid item, Guid warehouse, string key, string quantity = "10", string? cost = "1.00")
    {
        CommandReply reply = await CreateDraftAsync(item, warehouse, key, quantity, cost);
        Assert.True(reply.Status == 200, reply.Body);
        return reply.Json!["id"]!.GetValue<Guid>();
    }

    public Task<CommandReply> PostAsync(Guid draft, string key) =>
        _host.PostAsync($"{Adjustments}/{draft}/post", null, key, ifMatch: "\"1\"", subject: TestUsers.ClerkSubject, cancellationToken: _ct);

    /// <summary>Stock on hand: a draft of 10 at 1.00 posted.</summary>
    public async Task StockAsync(Guid item, Guid warehouse, string key)
    {
        CommandReply posted = await PostAsync(await DraftAsync(item, warehouse, key), key + "-post");
        Assert.True(posted.Status == 200, posted.Body);
    }

    public Task<CommandReply> ItemCompanyAsync(Guid row, string verb, long version, string key, string? reason = null) =>
        _host.PostAsync(ItemCompanyCommand(row, verb), verb == "block" ? new { reason } : null, key, ifMatch: $"\"{version}\"", cancellationToken: _ct);

    public Task<CommandReply> WarehouseCommandAsync(Guid warehouse, string verb, long version, string key, string? reason = null) =>
        _host.PostAsync(WarehouseCommand(warehouse, verb), verb == "block" ? new { reason } : null, key, ifMatch: $"\"{version}\"", cancellationToken: _ct);

    public Task<CommandReply> CompanyCommandAsync(Guid company, string verb, long version, string key) =>
        _host.PostAsync(CompanyCommand(company, verb), null, key, ifMatch: $"\"{version}\"", cancellationToken: _ct);

    public async Task<string> StatusAsync(string table, Guid id) =>
        (string)(await _host.ScalarAsync($"SELECT status FROM kernel.{table} WHERE id = @id", _ct, ("id", id)))!;

    public async Task<long> VersionAsync(string table, Guid id) =>
        (long)(await _host.ScalarAsync($"SELECT version FROM kernel.{table} WHERE id = @id", _ct, ("id", id)))!;

    public async Task AssertNothingPostedAsync(Guid draft)
    {
        Assert.Equal("Draft", await _host.ScalarAsync("SELECT status FROM kernel.document WHERE id = @id", _ct, ("id", draft)));
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.inventory_entry e JOIN kernel.document_line l ON l.id = e.source_line_id WHERE l.document_id = @id", _ct, ("id", draft)));
    }

    /// <summary>A pause point for a seam: the command signals <see cref="Paused"/> and waits for <see cref="Release"/>.</summary>
    internal sealed class Gate
    {
        private readonly TaskCompletionSource _paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Paused => _paused.Task;

        public async Task HoldAsync(CancellationToken cancellationToken)
        {
            _paused.TrySetResult();
            await _release.Task.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken);
        }

        public void Release() => _release.TrySetResult();
    }

    /// <summary>A raw update of a row held open in its own transaction as the migrator, as the account status seam holds a status change.</summary>
    public static async Task<HeldStatus> HoldAsync(PostgresFixture db, string sql, CancellationToken cancellationToken)
    {
        NpgsqlConnection connection = await PostgresFixture.OpenAsync(db.ConnectionStringFor("themis_migrator"), cancellationToken);
        NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using NpgsqlCommand command = new(sql, connection, transaction);
        await command.ExecuteNonQueryAsync(cancellationToken);
        return new HeldStatus(connection, transaction);
    }
}
