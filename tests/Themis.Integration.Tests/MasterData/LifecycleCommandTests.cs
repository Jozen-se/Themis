using Themis.Integration.Tests.Organisation;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Posting;
using static Themis.Integration.Tests.MasterData.LifecycleTestData;

namespace Themis.Integration.Tests.MasterData;

/// <summary>
/// The guards and effects of milestone 2 step 7a: the ITEM_COMPANY, WAREHOUSE and COMPANY lifecycle commands (P7-4 to P7-10),
/// the posting's guards on its read after the company row lock (P7-1), the draft commands' plain checks (P7-6, P7-7) and
/// ITEM.CREATE's default warehouse (P7-4).
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class LifecycleCommandTests : IAsyncLifetime
{
    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;
    private LifecycleTestData _data = null!;

    public LifecycleCommandTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _db.TruncateAsync(Ct);
        _host = await PipelineTestHost.StartAsync(_db);
        _data = new LifecycleTestData(_host, Ct);
    }

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task D_43_D_44_D_69_P7_9_ITEM_COMPANY_moves_through_the_lifecycle_with_one_audit_event_and_one_event_per_change_and_the_reason_in_both()
    {
        (_, Guid row) = await _data.ItemAsync("LIFE-1");

        CommandReply blocked = await _data.ItemCompanyAsync(row, "block", 1, "life-block", "  Quality hold  ");
        CommandReply unblocked = await _data.ItemCompanyAsync(row, "unblock", 2, "life-unblock");
        CommandReply deactivated = await _data.ItemCompanyAsync(row, "deactivate", 3, "life-deactivate");
        CommandReply reactivated = await _data.ItemCompanyAsync(row, "reactivate", 4, "life-reactivate");

        Assert.Equal(["Blocked", "Active", "Inactive", "Active"], new[] { blocked, unblocked, deactivated, reactivated }.Select(reply => reply.Json?["status"]?.GetValue<string>()));
        Assert.Equal("\"5\"", reactivated.ETag);
        foreach (string name in new[] { "ITEM_COMPANY_BLOCKED", "ITEM_COMPANY_UNBLOCKED", "ITEM_COMPANY_DEACTIVATED", "ITEM_COMPANY_REACTIVATED" })
        {
            Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE event_type = @name AND aggregate_id = @id AND company_id = @company", Ct, ("name", name), ("id", row), ("company", Se01)));
        }

        Assert.Equal(4L, await _host.ScalarAsync("SELECT count(*) FROM kernel.audit_event WHERE entity_type = 'ItemCompany' AND entity_id = @id AND command_name LIKE 'ITEM_COMPANY.%'", Ct, ("id", row)));
        // D-69 (P7-8): the reason, trimmed, in the audit changes and in the BLOCKED payload.
        Assert.Equal("Quality hold", await _host.ScalarAsync("SELECT changes -> 'reason' ->> 'after' FROM kernel.audit_event WHERE entity_id = @id AND command_name = 'ITEM_COMPANY.BLOCK'", Ct, ("id", row)));
        Assert.Equal("Quality hold", await _host.ScalarAsync("SELECT payload ->> 'reason' FROM kernel.outbox_event WHERE event_type = 'ITEM_COMPANY_BLOCKED' AND aggregate_id = @id", Ct, ("id", row)));
    }

    [Fact]
    public async Task P7_8_R_API_03_every_BLOCK_refuses_a_missing_or_too_long_reason_with_400_and_stores_nothing()
    {
        (_, Guid row) = await _data.ItemAsync("LIFE-REASON");
        Guid warehouse = await _data.WarehouseAsync("W2");
        string tooLong = new('x', 501);

        CommandReply[] replies =
        [
            await _data.ItemCompanyAsync(row, "block", 1, "reason-1", null),
            await _data.ItemCompanyAsync(row, "block", 1, "reason-2", tooLong),
            await _data.WarehouseCommandAsync(warehouse, "block", 1, "reason-3", "  "),
            await _data.WarehouseCommandAsync(warehouse, "block", 1, "reason-4", tooLong),
        ];

        Assert.Equal([(400, "reason_required"), (400, "reason_too_long"), (400, "reason_required"), (400, "reason_too_long")], replies.Select(reply => (reply.Status, reply.Code)));
        Assert.Equal("Active", await _data.StatusAsync("item_company", row));
        Assert.Equal("Active", await _data.StatusAsync("warehouse", warehouse));
        CommandReply fits = await _data.WarehouseCommandAsync(warehouse, "block", 1, "reason-5", new string('x', 500));
        Assert.True(fits.Status == 200, fits.Body);
        Assert.Equal(new string('x', 500), await _host.ScalarAsync("SELECT payload ->> 'reason' FROM kernel.outbox_event WHERE event_type = 'WAREHOUSE_BLOCKED'", Ct));
    }

    [Fact]
    public async Task R_DOC_01_transition_not_allowed_for_every_from_state_outside_the_lifecycle_table()
    {
        (_, Guid row) = await _data.ItemAsync("LIFE-TNA");
        Guid warehouse = await _data.WarehouseAsync("W2");

        // Active: UNBLOCK and REACTIVATE are not listed; a company is Active and has no REACTIVATE from there.
        List<CommandReply> replies =
        [
            await _data.ItemCompanyAsync(row, "unblock", 1, "tna-1"),
            await _data.ItemCompanyAsync(row, "reactivate", 1, "tna-2"),
            await _data.WarehouseCommandAsync(warehouse, "unblock", 1, "tna-3"),
            await _data.WarehouseCommandAsync(warehouse, "reactivate", 1, "tna-4"),
            await _data.CompanyCommandAsync(Se01, "reactivate", 1, "tna-5"),
        ];

        // Blocked: BLOCK again and REACTIVATE are not listed.
        Assert.Equal(200, (await _data.ItemCompanyAsync(row, "block", 1, "tna-block", "Hold")).Status);
        Assert.Equal(200, (await _data.WarehouseCommandAsync(warehouse, "block", 1, "tna-wblock", "Hold")).Status);
        replies.Add(await _data.ItemCompanyAsync(row, "block", 2, "tna-6", "Again"));
        replies.Add(await _data.ItemCompanyAsync(row, "reactivate", 2, "tna-7"));
        replies.Add(await _data.WarehouseCommandAsync(warehouse, "block", 2, "tna-8", "Again"));
        replies.Add(await _data.WarehouseCommandAsync(warehouse, "reactivate", 2, "tna-9"));

        // Inactive: BLOCK, UNBLOCK and DEACTIVATE are not listed.
        Assert.Equal(200, (await _data.ItemCompanyAsync(row, "deactivate", 2, "tna-deactivate")).Status);
        Assert.Equal(200, (await _data.WarehouseCommandAsync(warehouse, "deactivate", 2, "tna-wdeactivate")).Status);
        Assert.Equal(200, (await _data.CompanyCommandAsync(Se01, "deactivate", 1, "tna-cdeactivate")).Status);
        replies.Add(await _data.ItemCompanyAsync(row, "block", 3, "tna-10", "Hold"));
        replies.Add(await _data.ItemCompanyAsync(row, "unblock", 3, "tna-11"));
        replies.Add(await _data.ItemCompanyAsync(row, "deactivate", 3, "tna-12"));
        replies.Add(await _data.WarehouseCommandAsync(warehouse, "block", 3, "tna-13", "Hold"));
        replies.Add(await _data.WarehouseCommandAsync(warehouse, "unblock", 3, "tna-14"));
        replies.Add(await _data.WarehouseCommandAsync(warehouse, "deactivate", 3, "tna-15"));
        replies.Add(await _data.CompanyCommandAsync(Se01, "deactivate", 2, "tna-16"));

        Assert.All(replies, reply => Assert.Equal((422, "R-DOC-01", "transition_not_allowed"), (reply.Status, reply.RuleId, reply.Code)));
    }

    [Fact]
    public async Task R_API_02_P7_4_ITEM_COMPANY_READ_returns_the_row_with_its_own_version_as_the_ETag_and_If_Match_with_the_item_version_is_refused()
    {
        (Guid item, Guid row) = await _data.ItemAsync("LIFE-READ");
        Assert.Equal(200, (await _data.ItemCompanyAsync(row, "block", 1, "read-block", "Hold")).Status);
        Assert.Equal(200, (await _data.ItemCompanyAsync(row, "unblock", 2, "read-unblock")).Status);

        CommandReply read = await _host.GetAsync(ItemCompanyRead(Se01, row), subject: TestUsers.OrganisationAdministratorSubject, cancellationToken: Ct);
        CommandReply otherCompany = await _host.GetAsync(ItemCompanyRead(Guid.NewGuid(), row), subject: TestUsers.OrganisationAdministratorSubject, cancellationToken: Ct);
        long itemVersion = await _data.VersionAsync("item", item);
        CommandReply withItemVersion = await _data.ItemCompanyAsync(row, "block", itemVersion, "read-stale", "Hold");

        Assert.Equal(200, read.Status);
        Assert.Equal("\"3\"", read.ETag);
        Assert.Equal(item, read.Json!["itemId"]!.GetValue<Guid>());
        Assert.Equal("Active", read.Json!["status"]!.GetValue<string>());
        Assert.NotEqual(200, otherCompany.Status);
        Assert.Equal(1L, itemVersion);
        Assert.Equal(412, withItemVersion.Status);
    }

    [Fact]
    public async Task RR_145_R_PP_05_ITEM_COMPANY_UNBLOCK_and_REACTIVATE_are_refused_when_the_group_has_no_rule()
    {
        (_, Guid blocked) = await _data.ItemAsync("LIFE-PP-B");
        (_, Guid inactive) = await _data.ItemAsync("LIFE-PP-I");
        Assert.Equal(200, (await _data.ItemCompanyAsync(blocked, "block", 1, "pp-block", "Hold")).Status);
        Assert.Equal(200, (await _data.ItemCompanyAsync(inactive, "deactivate", 1, "pp-deactivate")).Status);
        // Test data: with both rows out of use, TRADE_GOODS is active nowhere, so its INVENTORY rules go through the cleanup seam
        // (the shared cleanup writes SE01's rules back by id).
        await _db.CleanupAsync($"DELETE FROM kernel.posting_profile_rule WHERE company_id = '{Se01}' AND account_role = 'INVENTORY'", Ct);

        CommandReply unblock = await _data.ItemCompanyAsync(blocked, "unblock", 2, "pp-unblock");
        CommandReply reactivate = await _data.ItemCompanyAsync(inactive, "reactivate", 2, "pp-reactivate");

        Assert.All([unblock, reactivate], reply => Assert.Equal((422, PostingProfileIncomplete.RuleId, PostingProfileIncomplete.Code), (reply.Status, reply.RuleId, reply.Code)));
        Assert.Contains("role INVENTORY", unblock.Body, StringComparison.Ordinal);
        Assert.Equal("Blocked", await _data.StatusAsync("item_company", blocked));
        Assert.Equal("Inactive", await _data.StatusAsync("item_company", inactive));
    }

    [Fact]
    public async Task R_PP_05_P7_7_a_posting_profile_change_on_an_Inactive_company_still_runs_the_D_71_check()
    {
        await _data.ItemAsync("LIFE-PP-INACTIVE");
        Assert.Equal(200, (await _data.CompanyCommandAsync(Se01, "deactivate", 1, "ppi-deactivate")).Status);
        Guid rule = (Guid)(await _host.ScalarAsync("SELECT id FROM kernel.posting_profile_rule WHERE company_id = @company AND account_role = 'INVENTORY' ORDER BY valid_from LIMIT 1", Ct, ("company", Se01)))!;
        long ruleCount = (long)(await _host.ScalarAsync("SELECT count(*) FROM kernel.posting_profile_rule WHERE company_id = @company AND account_role = 'INVENTORY'", Ct, ("company", Se01)))!;
        Assert.Equal(1L, ruleCount);

        CommandReply ended = await _host.PostAsync($"/v1/kernel/posting-profile-rules/{rule}/end", new { validTo = "2026-07-01" }, "ppi-end", ifMatch: "\"1\"", cancellationToken: Ct);

        Assert.Equal(422, ended.Status);
        Assert.Equal((PostingProfileIncomplete.RuleId, PostingProfileIncomplete.Code), (ended.RuleId, ended.Code));
    }

    [Fact]
    public async Task R_DOC_01_P7_1_a_line_whose_unit_is_no_longer_the_items_base_unit_is_refused_with_line_unit_not_base_unit()
    {
        (Guid item, _) = await _data.ItemAsync("LIFE-UNIT");
        Guid draft = await _data.DraftAsync(item, DefaultWarehouse, "unit");
        // Test data: in 7a no command changes a base unit, so the item gets another one directly (KGM is seeded).
        await _db.ExecuteAsMigratorAsync($"UPDATE kernel.item SET base_unit = 'KGM' WHERE id = '{item}'", Ct);

        CommandReply posted = await _data.PostAsync(draft, "unit-post");

        Assert.Equal(422, posted.Status);
        Assert.Equal((PostingGuardCodes.RuleId, PostingGuardCodes.LineUnitNotBaseUnit), (posted.RuleId, posted.Code));
        await _data.AssertNothingPostedAsync(draft);
    }

    [Fact]
    public async Task R_DOC_01_P7_5_D_43_ITEM_COMPANY_DEACTIVATE_is_refused_while_stock_is_on_hand_or_reserved_or_a_Draft_has_a_line_on_the_item()
    {
        (Guid item, Guid row) = await _data.ItemAsync("LIFE-GUARD");
        await _data.StockAsync(item, DefaultWarehouse, "guard-stock");
        await _data.DraftAsync(item, DefaultWarehouse, "guard-draft");

        CommandReply both = await _data.ItemCompanyAsync(row, "deactivate", 1, "guard-1");

        Assert.Equal(422, both.Status);
        Assert.Equal(["stock_on_hand", "open_documents"], both.Json!["errors"]!.AsArray().Select(error => error!["code"]!.GetValue<string>()));
        Assert.Equal("Active", await _data.StatusAsync("item_company", row));

        // Reserved stock alone counts too, in any status (test data: the reservation column of the cache).
        (Guid reservedItem, Guid reservedRow) = await _data.ItemAsync("LIFE-RESERVED");
        await _data.StockAsync(reservedItem, DefaultWarehouse, "guard-reserved");
        await _db.ExecuteAsMigratorAsync($"UPDATE kernel.stock_balance SET on_hand_base = 0, reserved_base = 2 WHERE item_id = '{reservedItem}'", Ct);
        CommandReply reserved = await _data.ItemCompanyAsync(reservedRow, "deactivate", 1, "guard-2");
        Assert.Equal((422, "R-DOC-01", "stock_on_hand"), (reserved.Status, reserved.RuleId, reserved.Code));
    }

    [Fact]
    public async Task R_DOC_01_P7_5_the_open_documents_guard_names_at_most_10_drafts_and_counts_every_Draft_of_any_type_for_a_company()
    {
        (Guid item, _) = await _data.ItemAsync("LIFE-ELEVEN");
        for (int index = 1; index <= 11; index++)
        {
            await _data.DraftAsync(item, DefaultWarehouse, $"eleven-{index}");
        }

        CommandReply refused = await _data.CompanyCommandAsync(Se01, "deactivate", 1, "eleven-deactivate");

        Assert.Equal((422, "R-DOC-01", "open_documents"), (refused.Status, refused.RuleId, refused.Code));
        Assert.Equal("11", refused.Json!["errors"]![0]!["details"]!["count"]!.GetValue<string>());
        Assert.Contains(" and 1 more", refused.Body, StringComparison.Ordinal);
        Assert.Equal(10, refused.Json!["errors"]![0]!["message"]!.GetValue<string>().Split("INVENTORY_ADJUSTMENT ").Length - 1);
        Assert.Equal("Active", await _data.StatusAsync("company", Se01));
    }

    [Fact]
    public async Task R_DOC_01_P7_5_P7_6_WAREHOUSE_DEACTIVATE_is_refused_for_stock_and_for_a_Draft_naming_it_on_its_header_or_a_line_and_BLOCK_or_DEACTIVATE_of_a_sites_default_is_refused()
    {
        Guid stocked = await _data.WarehouseAsync("W2");
        Guid onHeader = await _data.WarehouseAsync("W3");
        Guid onLine = await _data.WarehouseAsync("W4");
        (Guid item, _) = await _data.ItemAsync("LIFE-WH");
        await _data.StockAsync(item, stocked, "wh-stock");
        CommandReply header = await _host.PostAsync(Adjustments, new { companyId = Se01, documentDate = June, reasonCode = "CountDifference", warehouseId = onHeader, lines = Array.Empty<object>() }, "draft-wh-header", subject: TestUsers.ClerkSubject, cancellationToken: Ct);
        Assert.True(header.Status == 200, header.Body);
        // The warehouse on a line only, under another header warehouse, so the line branch of the guard decides alone.
        CommandReply line = await _host.PostAsync(Adjustments, new { companyId = Se01, documentDate = June, reasonCode = "CountDifference", warehouseId = DefaultWarehouse, lines = new[] { new { lineNumber = 1, itemId = item, quantity = "1", warehouseId = onLine, stockStatus = "Available", enteredUnitCost = "1.00" } } }, "draft-wh-line", subject: TestUsers.ClerkSubject, cancellationToken: Ct);
        Assert.True(line.Status == 200, line.Body);
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.document WHERE warehouse_id = @id", Ct, ("id", onLine)));

        CommandReply[] refused =
        [
            await _data.WarehouseCommandAsync(stocked, "deactivate", 1, "wh-1"),
            await _data.WarehouseCommandAsync(onHeader, "deactivate", 1, "wh-2"),
            await _data.WarehouseCommandAsync(onLine, "deactivate", 1, "wh-3"),
            await _data.WarehouseCommandAsync(DefaultWarehouse, "deactivate", 1, "wh-4"),
            await _data.WarehouseCommandAsync(DefaultWarehouse, "block", 1, "wh-5", "Stocktake"),
        ];

        Assert.Equal(["stock_on_hand", "open_documents", "open_documents", "warehouse_is_default", "warehouse_is_default"], refused.Select(reply => reply.Code));
        Assert.All(refused, reply => Assert.Equal((422, "R-DOC-01"), (reply.Status, reply.RuleId)));
        Assert.Equal(1L, await _data.VersionAsync("warehouse", DefaultWarehouse));
    }

    [Fact]
    public async Task R_DOC_01_P7_6_a_draft_header_or_line_naming_a_Blocked_item_or_warehouse_is_refused_and_ITEM_CREATE_refuses_a_default_warehouse_that_is_not_Active()
    {
        Guid warehouse = await _data.WarehouseAsync("W2");
        (Guid item, Guid row) = await _data.ItemAsync("LIFE-DRAFT");
        Guid draft = await _data.DraftAsync(item, DefaultWarehouse, "draft-ok");
        Assert.Equal(200, (await _data.WarehouseCommandAsync(warehouse, "block", 1, "draft-wblock", "Stocktake")).Status);

        CommandReply headerWarehouse = await _data.CreateDraftAsync(item, warehouse, "draft-blocked-warehouse");
        CommandReply lineWarehouse = await _host.PostAsync(Adjustments, new { companyId = Se01, documentDate = June, warehouseId = DefaultWarehouse, lines = new[] { new { lineNumber = 1, itemId = item, quantity = "1", warehouseId = warehouse, stockStatus = "Available" } } }, "draft-blocked-line-warehouse", subject: TestUsers.ClerkSubject, cancellationToken: Ct);
        CommandReply itemDefault = await _data.CreateItemAsync("LIFE-DEFAULT", defaultWarehouse: warehouse);
        Assert.Equal(200, (await _data.ItemCompanyAsync(row, "block", 1, "draft-iblock", "Hold")).Status);
        CommandReply blockedItem = await _data.CreateDraftAsync(item, DefaultWarehouse, "draft-blocked-item");
        CommandReply update = await _host.PostAsync($"{Adjustments}/{draft}/update", new { documentDate = June, warehouseId = DefaultWarehouse, lines = new[] { new { lineNumber = 1, itemId = item, quantity = "2", stockStatus = "Available" } } }, "draft-update-blocked", ifMatch: "\"1\"", subject: TestUsers.ClerkSubject, cancellationToken: Ct);

        Assert.Equal(("R-DOC-01", "warehouse_not_active"), (headerWarehouse.RuleId, headerWarehouse.Code));
        Assert.Equal(("R-DOC-01", "warehouse_not_active"), (lineWarehouse.RuleId, lineWarehouse.Code));
        Assert.Equal(("R-DOC-01", "warehouse_not_active"), (itemDefault.RuleId, itemDefault.Code));
        Assert.Equal(("R-DOC-01", "item_not_active"), (blockedItem.RuleId, blockedItem.Code));
        Assert.Equal(("R-DOC-01", "item_not_active"), (update.RuleId, update.Code));
        Assert.All([headerWarehouse, lineWarehouse, itemDefault, blockedItem, update], reply => Assert.Equal(422, reply.Status));
    }

    [Fact]
    public async Task R_DOC_01_R_MD_03_P7_7_an_Inactive_company_refuses_a_draft_and_after_REACTIVATE_posts_again_with_its_rules_years_and_series_unchanged()
    {
        (Guid item, _) = await _data.ItemAsync("LIFE-COMPANY");
        string before = await ConfigurationAsync();

        CommandReply deactivated = await _data.CompanyCommandAsync(Se01, "deactivate", 1, "company-deactivate");
        CommandReply refused = await _data.CreateDraftAsync(item, DefaultWarehouse, "company-inactive");
        CommandReply reactivated = await _data.CompanyCommandAsync(Se01, "reactivate", 2, "company-reactivate");

        Assert.True(deactivated.Status == 200, deactivated.Body);
        Assert.Equal("Inactive", deactivated.Json!["status"]!.GetValue<string>());
        Assert.Equal((422, PostingGuardCodes.RuleId, PostingGuardCodes.CompanyNotActive), (refused.Status, refused.RuleId, refused.Code));
        Assert.True(reactivated.Status == 200, reactivated.Body);
        Assert.Equal("\"3\"", reactivated.ETag);
        Assert.Equal(before, await ConfigurationAsync());
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE event_type = 'COMPANY_DEACTIVATED' AND aggregate_id = @id", Ct, ("id", Se01)));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE event_type = 'COMPANY_REACTIVATED' AND aggregate_id = @id", Ct, ("id", Se01)));
        await _data.StockAsync(item, DefaultWarehouse, "company-after");
    }

    [Fact]
    public async Task P7_9_WAREHOUSE_lifecycle_writes_one_audit_event_and_one_event_per_change_with_the_site_scope()
    {
        Guid warehouse = await _data.WarehouseAsync("W2");

        CommandReply[] replies =
        [
            await _data.WarehouseCommandAsync(warehouse, "block", 1, "wl-1", "Stocktake"),
            await _data.WarehouseCommandAsync(warehouse, "unblock", 2, "wl-2"),
            await _data.WarehouseCommandAsync(warehouse, "deactivate", 3, "wl-3"),
            await _data.WarehouseCommandAsync(warehouse, "reactivate", 4, "wl-4"),
        ];

        Assert.All(replies, reply => Assert.True(reply.Status == 200, reply.Body));
        foreach (string name in new[] { "WAREHOUSE_BLOCKED", "WAREHOUSE_UNBLOCKED", "WAREHOUSE_DEACTIVATED", "WAREHOUSE_REACTIVATED" })
        {
            Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE event_type = @name AND aggregate_id = @id AND company_id = @company", Ct, ("name", name), ("id", warehouse), ("company", Se01)));
        }

        Assert.Equal(4L, await _host.ScalarAsync("SELECT count(*) FROM kernel.audit_event WHERE entity_type = 'Warehouse' AND entity_id = @id AND command_name LIKE 'WAREHOUSE.%' AND command_name <> 'WAREHOUSE.CREATE'", Ct, ("id", warehouse)));
        // R-SEC-01: the preparer holds none of the lifecycle permissions.
        CommandReply preparer = await _host.PostAsync(WarehouseCommand(warehouse, "block"), new { reason = "Stocktake" }, "wl-preparer", ifMatch: "\"5\"", subject: TestUsers.PreparerSubject, cancellationToken: Ct);
        Assert.Equal(403, preparer.Status);
    }

    [Fact]
    public async Task R_DOC_01_P7_14_WAREHOUSE_UPDATE_and_COMPANY_UPDATE_refuse_an_Inactive_row_with_transition_not_allowed_and_accept_it_again_after_REACTIVATE()
    {
        Guid warehouse = await _data.WarehouseAsync("W2");
        Assert.Equal(200, (await _data.WarehouseCommandAsync(warehouse, "deactivate", 1, "upd-wdeactivate")).Status);
        Assert.Equal(200, (await _data.CompanyCommandAsync(Se01, "deactivate", 1, "upd-cdeactivate")).Status);

        CommandReply warehouseUpdate = await _host.PostAsync(OrganisationBodies.WarehouseUpdate(warehouse), new { name = "Renamed", isDefault = false }, "upd-warehouse", ifMatch: "\"2\"", cancellationToken: Ct);
        CommandReply companyUpdate = await _host.PostAsync(OrganisationBodies.CompanyUpdate(Se01), OrganisationBodies.Se01Update(legalName: TestPersonalData.Name("Renamed while Inactive AB")), "upd-company", ifMatch: "\"2\"", cancellationToken: Ct);

        Assert.All([warehouseUpdate, companyUpdate], reply => Assert.Equal((422, "R-DOC-01", "transition_not_allowed"), (reply.Status, reply.RuleId, reply.Code)));
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE event_type IN ('WAREHOUSE_UPDATED', 'COMPANY_UPDATED')", Ct));

        Assert.Equal(200, (await _data.WarehouseCommandAsync(warehouse, "reactivate", 2, "upd-wreactivate")).Status);
        Assert.Equal(200, (await _data.CompanyCommandAsync(Se01, "reactivate", 2, "upd-creactivate")).Status);
        CommandReply renamed = await _host.PostAsync(OrganisationBodies.WarehouseUpdate(warehouse), new { name = "Renamed", isDefault = false }, "upd-warehouse-2", ifMatch: "\"3\"", cancellationToken: Ct);
        CommandReply company = await _host.PostAsync(OrganisationBodies.CompanyUpdate(Se01), OrganisationBodies.Se01Update(legalName: TestPersonalData.Name("Renamed when Active AB")), "upd-company-2", ifMatch: "\"3\"", cancellationToken: Ct);
        Assert.True(renamed.Status == 200, renamed.Body);
        Assert.True(company.Status == 200, company.Body);
    }

    /// <summary>SE01's posting profile rules, fiscal years and periods, and number series, as text.</summary>
    private async Task<string> ConfigurationAsync() =>
        (string)(await _host.ScalarAsync(
            """
            SELECT concat(
              (SELECT string_agg(concat_ws('|', id, valid_from, valid_to, version), ',' ORDER BY id) FROM kernel.posting_profile_rule WHERE company_id = @company),
              '#', (SELECT string_agg(concat_ws('|', id, status, version), ',' ORDER BY id) FROM kernel.fiscal_year WHERE company_id = @company),
              '#', (SELECT string_agg(concat_ws('|', id, status, version), ',' ORDER BY id) FROM kernel.fiscal_period WHERE company_id = @company),
              '#', (SELECT string_agg(concat_ws('|', id, next_number, version), ',' ORDER BY id) FROM kernel.number_series WHERE company_id = @company))
            """,
            Ct, ("company", Se01)))!;
}
