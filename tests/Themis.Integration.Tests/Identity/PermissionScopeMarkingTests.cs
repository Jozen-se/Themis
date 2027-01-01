using System.Reflection;
using System.Runtime.CompilerServices;
using Npgsql;
using Themis.Integration.Tests.Documents;
using Themis.Integration.Tests.Organisation;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Identity;
using Themis.Kernel.Contracts.MasterData;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Contracts.Settings;
using Themis.Kernel.Identity;
using Themis.Kernel.MasterData;
using Themis.Kernel.Organisation;
using Themis.Kernel.Persistence.UnitOfWork;
using Themis.Kernel.Posting;
using Themis.Kernel.Primitives;
using Themis.Modules.Purchasing.Contracts;

namespace Themis.Integration.Tests.Identity;

/// <summary>
/// D-70, RR-52 and, since milestone 2 step 5, RR-150 and P5-14: every command and query type declares the scope kinds it can
/// act in with [ScopeKinds]; a permission is marked installation-scope in the catalogue exactly when one of its request types
/// declares installation scope, so the cross-company segregation-of-duties check sees every permission a company-wide
/// assignment in any company can use installation-wide. The declarations are held to the pipeline's own scope: each request
/// type has an explicit entry in <see cref="Registry"/> with samples on the fixture's records, read the way the pipeline reads
/// them (the request's scope resolver, else its own IScopedRequest), and the kinds the samples give are exactly the declared
/// kinds. A new request type without an entry fails the test, so no type is matched by its name.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class PermissionScopeMarkingTests : IAsyncLifetime
{
    private static readonly Guid Company = Milestone1OrganisationFixture.CompanyId;
    private static readonly Guid Site = Milestone1OrganisationFixture.SiteId;
    private static readonly Guid Warehouse = Milestone1OrganisationFixture.WarehouseId;
    private static readonly Guid Chart = Milestone1OrganisationFixture.ChartOfAccountsId;
    private static readonly Guid Account = Milestone1GeneralLedgerFixture.AdjustmentAccountId;
    private static readonly Guid Party = Milestone1OrganisationFixture.CompanyPartyId;
    private static readonly Guid Group = Milestone1MasterDataFixture.TradeGoodsId;
    private static readonly Guid Rule = Milestone1GeneralLedgerFixture.InventoryRuleId;

    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;

    public PermissionScopeMarkingTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _db.TruncateAsync(Ct);
        _host = await PipelineTestHost.StartAsync(_db);
    }

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public void D_70_RR_52_RR_150_a_permission_is_marked_installation_scope_exactly_when_one_of_its_request_types_declares_installation_scope_and_P6_8_P8_14_a_handler_checked_one_at_least_as_wide_as_each_of_its_checkers()
    {
        List<Type> requests = [.. ProductionRequestTypes()];
        Assert.True(requests.Count >= 40, $"Only {requests.Count} request types found.");

        Dictionary<string, bool> declared = new(StringComparer.Ordinal);
        foreach (Type type in requests)
        {
            // Milestone 2 step 13 (D-78): an operator command has no permission to mark; its declared scope is still held to the registry below.
            if (type.GetCustomAttribute<OperatorCommandAttribute>(inherit: false) is not null)
            {
                Assert.False(InstalledPermissions.Catalogue.Contains(Permission(type)), $"{type.Name} is an operator command; {Permission(type)} may not be a permission (D-78).");
                continue;
            }

            ScopeKindsAttribute? kinds = type.GetCustomAttribute<ScopeKindsAttribute>(inherit: false);
            Assert.True(kinds is not null, $"{type.Name} declares no [ScopeKinds] (RR-150, P5-14).");
            string permission = Permission(type);
            bool installation = kinds.Kinds.Contains(ScopeKind.Installation);
            declared[permission] = declared.TryGetValue(permission, out bool earlier) ? earlier || installation : installation;
        }

        foreach (PermissionDefinition permission in InstalledPermissions.Catalogue.Definition.Permissions)
        {
            // Milestone 2 step 6 (P6-8): a handler-checked permission has no request type; it takes the scope of the commands whose
            // handlers check it (FISCAL_PERIOD.POST_SOFT_CLOSED, checked by INVENTORY_ADJUSTMENT.POST in the document's company). Since
            // milestone 2 step 8b (P8-14) several commands may check one permission (PARTY.OVERRIDE_DUPLICATE, by PARTY.CREATE and
            // PARTY.UPDATE); each of them is held to the rule. Since milestone 2 step 8c (P8-14, amending P6-8) the permission may be
            // installation scope while a checker is company scope (PARTY.OVERRIDE_DUPLICATE, checked by COMPANY.UPDATE), and is then
            // checked at installation scope; a company-scope permission still never has an installation-scope checker.
            if (PermissionCatalog.HandlerChecked.TryGetValue(permission.Code, out IReadOnlyList<string>? checkers))
            {
                Assert.NotEmpty(checkers);
                foreach (string checkedBy in checkers)
                {
                    Assert.True(declared.TryGetValue(checkedBy, out bool checkerInstallation), $"{checkedBy}, which checks {permission.Code}, has no request type.");
                    Assert.True(checkerInstallation == permission.InstallationScope || permission.InstallationScope,
                        $"{permission.Code} is marked installation-scope {permission.InstallationScope}, but {checkedBy}, whose handler checks it, is installation scope (D-70, P6-8, P8-14).");
                }

                continue;
            }

            // Milestone 2 step 8a (P8-14): a permission awaiting its commands has no request type yet; AUDIT.READ_PERSONAL_DATA is
            // checked by the D-73 resolver in installation scope, and its read command comes with step 13.
            if (PermissionCatalog.AwaitingCommands.ContainsKey(permission.Code))
            {
                Assert.False(declared.ContainsKey(permission.Code), $"{permission.Code} awaits its commands but has a request type; remove it from AwaitingCommands.");
                continue;
            }

            Assert.True(declared.TryGetValue(permission.Code, out bool installation), $"{permission.Code} has no request type.");
            Assert.True(installation == permission.InstallationScope,
                $"{permission.Code} is marked installation-scope {permission.InstallationScope}, but its request types declare installation scope: {installation} (D-70, RR-52).");
        }
    }

    [Fact]
    public async Task RR_150_P5_14_every_request_types_declared_scope_kinds_are_exactly_the_kinds_its_resolver_or_own_scope_gives_on_the_registry_samples()
    {
        Drafts drafts = new(await DraftAsync(), await StatusChangeDraftAsync(), await ManualJournalDraftAsync(), (Guid)(await _host.ScalarAsync("SELECT min(id::text)::uuid FROM kernel.role_assignment", Ct))!, await AttachmentTestData.PlantAsync(_db, null, Ct), await AttachmentTestData.PlantAsync(_db, Company, Ct), await PurchaseOrderAsync());
        List<Type> requests = [.. ProductionRequestTypes()];
        Assert.Empty(requests.Where(type => !Registry.ContainsKey(type)).Select(type => type.Name));
        Assert.Empty(Registry.Keys.Where(type => !requests.Contains(type)).Select(type => type.Name));

        await using NpgsqlDataSource dataSource = NpgsqlDataSource.Create(_db.ConnectionStringFor("themis_app"));
        foreach (Type type in requests)
        {
            HashSet<ScopeKind> seen = [];
            foreach (object sample in Registry[type](drafts))
            {
                Assert.IsType(type, sample);
                await using NpgsqlUnitOfWork unitOfWork = await NpgsqlUnitOfWork.BeginAsync(dataSource, Ct, installationContext: true);
                seen.Add((await ScopeAsync(type, sample, unitOfWork)).Kind);
            }

            IReadOnlyList<ScopeKind> declared = type.GetCustomAttribute<ScopeKindsAttribute>(inherit: false)!.Kinds;
            Assert.True(seen.SetEquals(declared), $"{type.Name} declares {string.Join(", ", declared)}, but its samples give {string.Join(", ", seen)} (RR-150, P5-14).");
        }
    }

    /// <summary>
    /// The explicit registry (P5-14): for every request type, samples whose ids name the fixture's records, with every scope kind
    /// the type can act in. A sample is built without a constructor and only the properties that decide the scope are set.
    /// </summary>
    private static readonly Dictionary<Type, Func<Drafts, IEnumerable<object>>> Registry = new()
    {
        [typeof(CreateChartOfAccounts)] = _ => [Sample<CreateChartOfAccounts>()],
        [typeof(UpdateChartOfAccounts)] = _ => [Sample<UpdateChartOfAccounts>(("Id", Chart))],
        [typeof(GetChartOfAccounts)] = _ => [Sample<GetChartOfAccounts>(("Id", Chart))],
        [typeof(ListChartsOfAccounts)] = _ => [Sample<ListChartsOfAccounts>()],
        [typeof(CreateCompany)] = _ => [Sample<CreateCompany>()],
        [typeof(UpdateCompany)] = _ => [Sample<UpdateCompany>(("Id", Company))],
        [typeof(GetCompany)] = _ => [Sample<GetCompany>(("Id", Company))],
        [typeof(CreateSite)] = _ => [Sample<CreateSite>(("CompanyId", Company))],
        [typeof(UpdateSite)] = _ => [Sample<UpdateSite>(("Id", Site))],
        [typeof(GetSite)] = _ => [Sample<GetSite>(("CompanyId", Company), ("Id", Site))],
        [typeof(ListSites)] = _ => [Sample<ListSites>(("CompanyId", Company))],
        [typeof(CreateWarehouse)] = _ => [Sample<CreateWarehouse>(("CompanyId", Company), ("SiteId", Site)), Sample<CreateWarehouse>(("CompanyId", Company), ("SiteId", Guid.NewGuid()))],
        [typeof(UpdateWarehouse)] = _ => [Sample<UpdateWarehouse>(("Id", Warehouse))],
        [typeof(GetWarehouse)] = _ => [Sample<GetWarehouse>(("CompanyId", Company), ("Id", Warehouse))],
        [typeof(ListWarehouses)] = _ => [Sample<ListWarehouses>(("CompanyId", Company)), Sample<ListWarehouses>(("CompanyId", Company), ("SiteId", (Guid?)Site))],
        [typeof(CreateAccount)] = _ => [Sample<CreateAccount>(("ChartId", Chart))],
        [typeof(UpdateAccount)] = _ => [Sample<UpdateAccount>(("Id", Account))],
        [typeof(BlockAccount)] = _ => [Sample<BlockAccount>(("Id", Account))],
        [typeof(UnblockAccount)] = _ => [Sample<UnblockAccount>(("Id", Account))],
        [typeof(DeactivateAccount)] = _ => [Sample<DeactivateAccount>(("Id", Account))],
        [typeof(ReactivateAccount)] = _ => [Sample<ReactivateAccount>(("Id", Account))],
        [typeof(GetAccount)] = _ => [Sample<GetAccount>(("Id", Account))],
        [typeof(ListAccounts)] = _ => [Sample<ListAccounts>(("ChartId", Chart))],
        // Milestone 2 step 8b (P8-12): the party commands and reads, installation scope; the fixture company's own party is the record.
        [typeof(CreateParty)] = _ => [Sample<CreateParty>()],
        [typeof(UpdateParty)] = _ => [Sample<UpdateParty>(("Id", Party))],
        [typeof(BlockParty)] = _ => [Sample<BlockParty>(("Id", Party))],
        [typeof(UnblockParty)] = _ => [Sample<UnblockParty>(("Id", Party))],
        [typeof(DeactivateParty)] = _ => [Sample<DeactivateParty>(("Id", Party))],
        [typeof(ReactivateParty)] = _ => [Sample<ReactivateParty>(("Id", Party))],
        [typeof(AnonymiseParty)] = _ => [Sample<AnonymiseParty>(("Id", Party))],
        [typeof(GetParty)] = _ => [Sample<GetParty>(("Id", Party))],
        [typeof(ListParties)] = _ => [Sample<ListParties>()],
        // Milestone 3 step 3 (D-88): the address and contact commands and reads, installation scope whether or not the record exists.
        [typeof(CreateAddress)] = _ => [Sample<CreateAddress>(("PartyId", Party))],
        [typeof(UpdateAddress)] = _ => [Sample<UpdateAddress>(("Id", Party))],
        [typeof(AnonymiseAddress)] = _ => [Sample<AnonymiseAddress>(("Id", Party))],
        [typeof(GetAddress)] = _ => [Sample<GetAddress>(("Id", Party))],
        [typeof(ListAddresses)] = _ => [Sample<ListAddresses>(("PartyId", Party))],
        [typeof(CreateContact)] = _ => [Sample<CreateContact>(("PartyId", Party))],
        [typeof(UpdateContact)] = _ => [Sample<UpdateContact>(("Id", Party))],
        [typeof(DeactivateContact)] = _ => [Sample<DeactivateContact>(("Id", Party))],
        [typeof(ReactivateContact)] = _ => [Sample<ReactivateContact>(("Id", Party))],
        [typeof(AnonymiseContact)] = _ => [Sample<AnonymiseContact>(("Id", Party))],
        [typeof(GetContact)] = _ => [Sample<GetContact>(("Id", Party))],
        [typeof(ListContacts)] = _ => [Sample<ListContacts>(("PartyId", Party))],
        // Release 3-2: a party role command is in the scope of the role's company, read from the row.
        [typeof(CreatePartyRole)] = _ => [Sample<CreatePartyRole>(("CompanyId", Company), ("PartyId", Party))],
        [typeof(UpdatePartyRole)] = _ => [Sample<UpdatePartyRole>(("Id", SamplePartyRole))],
        [typeof(BlockPartyRole)] = _ => [Sample<BlockPartyRole>(("Id", SamplePartyRole))],
        [typeof(UnblockPartyRole)] = _ => [Sample<UnblockPartyRole>(("Id", SamplePartyRole))],
        [typeof(DeactivatePartyRole)] = _ => [Sample<DeactivatePartyRole>(("Id", SamplePartyRole))],
        [typeof(ReactivatePartyRole)] = _ => [Sample<ReactivatePartyRole>(("Id", SamplePartyRole))],
        [typeof(GetPartyRole)] = _ => [Sample<GetPartyRole>(("CompanyId", Company), ("Id", SamplePartyRole))],
        [typeof(ListPartyRoles)] = _ => [Sample<ListPartyRoles>(("CompanyId", Company))],
        // Milestone 3 step 5 (D-90): every command on an existing purchase order takes its scope from the order.
        [typeof(CreatePurchaseOrder)] = _ => [Sample<CreatePurchaseOrder>(("CompanyId", Company))],
        [typeof(UpdatePurchaseOrder)] = drafts => [Sample<UpdatePurchaseOrder>(("Id", drafts.PurchaseOrder))],
        [typeof(ReleasePurchaseOrder)] = drafts => [Sample<ReleasePurchaseOrder>(("Id", drafts.PurchaseOrder))],
        [typeof(ReopenPurchaseOrder)] = drafts => [Sample<ReopenPurchaseOrder>(("Id", drafts.PurchaseOrder))],
        [typeof(CancelPurchaseOrder)] = drafts => [Sample<CancelPurchaseOrder>(("Id", drafts.PurchaseOrder))],
        [typeof(GetPurchaseOrder)] = drafts => [Sample<GetPurchaseOrder>(("CompanyId", Company), ("Id", drafts.PurchaseOrder))],
        [typeof(ListPurchaseOrders)] = _ => [Sample<ListPurchaseOrders>(("CompanyId", Company))],
        [typeof(CreateItem)] = _ => [Sample<CreateItem>(("CompanyId", Company))],
        [typeof(GetItem)] = _ => [Sample<GetItem>(("CompanyId", Company))],
        [typeof(GetItemByNumber)] = _ => [Sample<GetItemByNumber>(("CompanyId", Company))],
        [typeof(CreateItemPostingGroup)] = _ => [Sample<CreateItemPostingGroup>()],
        [typeof(UpdateItemPostingGroup)] = _ => [Sample<UpdateItemPostingGroup>(("Id", Group))],
        [typeof(GetItemPostingGroup)] = _ => [Sample<GetItemPostingGroup>(("Id", Group))],
        [typeof(ListItemPostingGroups)] = _ => [Sample<ListItemPostingGroups>()],
        [typeof(CreatePostingProfileRule)] = _ => [Sample<CreatePostingProfileRule>(("CompanyId", Company))],
        [typeof(UpdatePostingProfileRule)] = _ => [Sample<UpdatePostingProfileRule>(("Id", Rule))],
        [typeof(EndPostingProfileRule)] = _ => [Sample<EndPostingProfileRule>(("Id", Rule))],
        [typeof(GetPostingProfileRule)] = _ => [Sample<GetPostingProfileRule>(("Id", Rule))],
        [typeof(ListPostingProfileRules)] = _ => [Sample<ListPostingProfileRules>(("CompanyId", Company))],
        // Milestone 2 step 6 (P6-6): the number series commands and reads.
        [typeof(CreateNumberSeries)] = _ => [Sample<CreateNumberSeries>(("CompanyId", Company))],
        [typeof(UpdateNumberSeries)] = _ => [Sample<UpdateNumberSeries>(("Id", Themis.Kernel.Documents.Milestone1NumberSeriesFixture.InventoryAdjustmentSeriesId))],
        [typeof(GetNumberSeries)] = _ => [Sample<GetNumberSeries>(("Id", Themis.Kernel.Documents.Milestone1NumberSeriesFixture.JournalEntrySeriesId))],
        [typeof(ListNumberSeries)] = _ => [Sample<ListNumberSeries>(("CompanyId", Company))],
        [typeof(UpdateInstallationNumberSeries)] = _ => [Sample<UpdateInstallationNumberSeries>()],
        [typeof(GetInstallationNumberSeries)] = _ => [Sample<GetInstallationNumberSeries>()],
        [typeof(ListInstallationNumberSeries)] = _ => [Sample<ListInstallationNumberSeries>()],
        // Milestone 2 step 6: FISCAL_YEAR.CREATE and FISCAL_YEAR.READ, company scope (the year's company for GET by id).
        [typeof(CreateFiscalYear)] = _ => [Sample<CreateFiscalYear>(("CompanyId", Company))],
        [typeof(GetFiscalYear)] = _ => [Sample<GetFiscalYear>(("Id", Milestone1OrganisationFixture.FiscalYearId))],
        [typeof(ListFiscalYears)] = _ => [Sample<ListFiscalYears>(("CompanyId", Company))],
        [typeof(ValidatePostingProfile)] = _ => [Sample<ValidatePostingProfile>(("CompanyId", Company))],
        // Milestone 2 step 6: the fiscal period commands, company scope (the period's company, resolved after load).
        [typeof(SoftCloseFiscalPeriod)] = _ => [Sample<SoftCloseFiscalPeriod>(("Id", Milestone1OrganisationFixture.PeriodId(2)))],
        [typeof(ReopenFiscalPeriod)] = _ => [Sample<ReopenFiscalPeriod>(("Id", Milestone1OrganisationFixture.PeriodId(2)))],
        [typeof(CloseFiscalPeriod)] = _ => [Sample<CloseFiscalPeriod>(("Id", Milestone1OrganisationFixture.PeriodId(2)))],
        [typeof(CreateInventoryAdjustment)] = _ => [Sample<CreateInventoryAdjustment>(("CompanyId", Company))],
        [typeof(UpdateInventoryAdjustment)] = drafts => [Sample<UpdateInventoryAdjustment>(("Id", drafts.Adjustment))],
        [typeof(DiscardInventoryAdjustment)] = drafts => [Sample<DiscardInventoryAdjustment>(("Id", drafts.Adjustment))],
        [typeof(PostInventoryAdjustment)] = drafts => [Sample<PostInventoryAdjustment>(("Id", drafts.Adjustment))],
        // Milestone 2 step 9 (P9-9): REVERSE, company scope from the document.
        [typeof(ReverseInventoryAdjustment)] = drafts => [Sample<ReverseInventoryAdjustment>(("Id", drafts.Adjustment))],
        [typeof(GetInventoryAdjustment)] = drafts => [Sample<GetInventoryAdjustment>(("CompanyId", Company), ("Id", drafts.Adjustment))],
        // Milestone 2 step 10 (P10-2): the stock status change commands and read, company scope as the adjustment's.
        [typeof(CreateStockStatusChange)] = _ => [Sample<CreateStockStatusChange>(("CompanyId", Company))],
        [typeof(UpdateStockStatusChange)] = drafts => [Sample<UpdateStockStatusChange>(("Id", drafts.StatusChange))],
        [typeof(DiscardStockStatusChange)] = drafts => [Sample<DiscardStockStatusChange>(("Id", drafts.StatusChange))],
        [typeof(PostStockStatusChange)] = drafts => [Sample<PostStockStatusChange>(("Id", drafts.StatusChange))],
        [typeof(ReverseStockStatusChange)] = drafts => [Sample<ReverseStockStatusChange>(("Id", drafts.StatusChange))],
        [typeof(GetStockStatusChange)] = drafts => [Sample<GetStockStatusChange>(("CompanyId", Company), ("Id", drafts.StatusChange))],
        // Milestone 2 step 11 (P11-2): the manual journal commands and read, company scope as the other documents'.
        [typeof(CreateManualJournal)] = _ => [Sample<CreateManualJournal>(("CompanyId", Company))],
        [typeof(UpdateManualJournal)] = drafts => [Sample<UpdateManualJournal>(("Id", drafts.ManualJournal))],
        [typeof(DiscardManualJournal)] = drafts => [Sample<DiscardManualJournal>(("Id", drafts.ManualJournal))],
        [typeof(PostManualJournal)] = drafts => [Sample<PostManualJournal>(("Id", drafts.ManualJournal))],
        [typeof(ReverseManualJournal)] = drafts => [Sample<ReverseManualJournal>(("Id", drafts.ManualJournal))],
        [typeof(GetManualJournal)] = drafts => [Sample<GetManualJournal>(("CompanyId", Company), ("Id", drafts.ManualJournal))],
        // Milestone 2 step 7a: the warehouse lifecycle commands take the warehouse's site, the company commands the company, and the
        // ITEM_COMPANY commands and read the row's company (an id that names no row gives 404 in the resolver, so the read's own scope is sampled).
        [typeof(BlockWarehouse)] = _ => [Sample<BlockWarehouse>(("Id", Warehouse))],
        [typeof(UnblockWarehouse)] = _ => [Sample<UnblockWarehouse>(("Id", Warehouse))],
        [typeof(DeactivateWarehouse)] = _ => [Sample<DeactivateWarehouse>(("Id", Warehouse))],
        [typeof(ReactivateWarehouse)] = _ => [Sample<ReactivateWarehouse>(("Id", Warehouse))],
        [typeof(DeactivateCompany)] = _ => [Sample<DeactivateCompany>(("Id", Company))],
        [typeof(ReactivateCompany)] = _ => [Sample<ReactivateCompany>(("Id", Company))],
        [typeof(BlockItemCompany)] = _ => [Sample<BlockItemCompany>(("Id", SampleItemCompanyRow))],
        [typeof(UnblockItemCompany)] = _ => [Sample<UnblockItemCompany>(("Id", SampleItemCompanyRow))],
        [typeof(DeactivateItemCompany)] = _ => [Sample<DeactivateItemCompany>(("Id", SampleItemCompanyRow))],
        [typeof(ReactivateItemCompany)] = _ => [Sample<ReactivateItemCompany>(("Id", SampleItemCompanyRow))],
        [typeof(GetItemCompany)] = _ => [Sample<GetItemCompany>(("CompanyId", Company), ("Id", SampleItemCompanyRow))],
        // Milestone 2 step 7b: ITEM.UPDATE is installation scope; ITEM_COMPANY.CREATE takes the company in its body, UPDATE the row's company.
        [typeof(UpdateItem)] = _ => [Sample<UpdateItem>()],
        // Milestone 3 step 2 (P32-7): the payment terms and exchange rate commands and reads.
        [typeof(CreatePaymentTerms)] = _ => [Sample<CreatePaymentTerms>()],
        [typeof(UpdatePaymentTerms)] = _ => [Sample<UpdatePaymentTerms>()],
        [typeof(GetPaymentTerms)] = _ => [Sample<GetPaymentTerms>()],
        [typeof(ListPaymentTerms)] = _ => [Sample<ListPaymentTerms>()],
        [typeof(CreateExchangeRate)] = _ => [Sample<CreateExchangeRate>()],
        [typeof(UpdateExchangeRate)] = _ => [Sample<UpdateExchangeRate>()],
        [typeof(GetExchangeRate)] = _ => [Sample<GetExchangeRate>()],
        [typeof(ListExchangeRates)] = _ => [Sample<ListExchangeRates>()],
        // Milestone 3 step 2, release 2-2 (P32-16): the item unit commands and reads.
        [typeof(CreateItemUnit)] = _ => [Sample<CreateItemUnit>()],
        [typeof(UpdateItemUnit)] = _ => [Sample<UpdateItemUnit>()],
        [typeof(GetItemUnit)] = _ => [Sample<GetItemUnit>()],
        [typeof(ListItemUnits)] = _ => [Sample<ListItemUnits>()],
        // Milestone 2 step 12 (P12-2): the lot commands and reads, installation scope as the item.
        [typeof(CreateLot)] = _ => [Sample<CreateLot>()],
        [typeof(UpdateLot)] = _ => [Sample<UpdateLot>()],
        [typeof(BlockLot)] = _ => [Sample<BlockLot>()],
        [typeof(ReleaseLot)] = _ => [Sample<ReleaseLot>()],
        [typeof(CreateAttachment)] = _ => [Sample<CreateAttachment>()],
        // Milestone 3 step 4 (D-79, D-89): the reads by id take the company of the row; no command gives an attachment one yet, so that row is planted.
        [typeof(GetAttachment)] = drafts => [new GetAttachment(drafts.Attachment), new GetAttachment(drafts.CompanyAttachment)],
        [typeof(ListAttachments)] = _ => [Sample<ListAttachments>()],
        [typeof(GetAttachmentContent)] = drafts => [new GetAttachmentContent(drafts.Attachment), new GetAttachmentContent(drafts.CompanyAttachment)],
        [typeof(GetLot)] = _ => [Sample<GetLot>()],
        [typeof(ListLots)] = _ => [Sample<ListLots>()],
        [typeof(CreateItemCompany)] = _ => [Sample<CreateItemCompany>(("CompanyId", Company))],
        [typeof(UpdateItemCompany)] = _ => [Sample<UpdateItemCompany>(("Id", SampleItemCompanyRow))],
        // Milestone 2 step 13 (P13-2, P13-3, P13-5 to P13-7): the operator, user, role and role assignment requests, installation scope.
        [typeof(BootstrapInstallation)] = _ => [Sample<BootstrapInstallation>()],
        [typeof(SuspendInstallation)] = _ => [Sample<SuspendInstallation>()],
        [typeof(ResumeInstallation)] = _ => [Sample<ResumeInstallation>()],
        [typeof(RecoverAccessAdministrator)] = _ => [Sample<RecoverAccessAdministrator>()],
        [typeof(CreateUser)] = _ => [Sample<CreateUser>()],
        [typeof(UpdateUser)] = _ => [Sample<UpdateUser>(("Id", Milestone1IdentityFixture.ClerkId))],
        [typeof(DisableUser)] = _ => [Sample<DisableUser>(("Id", Milestone1IdentityFixture.ClerkId))],
        [typeof(EnableUser)] = _ => [Sample<EnableUser>(("Id", Milestone1IdentityFixture.ClerkId))],
        [typeof(AnonymiseUser)] = _ => [Sample<AnonymiseUser>(("Id", Milestone1IdentityFixture.ClerkId))],
        [typeof(GetUser)] = _ => [Sample<GetUser>(("Id", Milestone1IdentityFixture.ClerkId))],
        [typeof(ListUsers)] = _ => [Sample<ListUsers>()],
        [typeof(CreateRole)] = _ => [Sample<CreateRole>()],
        [typeof(UpdateRole)] = _ => [Sample<UpdateRole>(("Id", Milestone1IdentityFixture.PosterRoleId))],
        [typeof(SetRolePermissions)] = _ => [Sample<SetRolePermissions>(("Id", Milestone1IdentityFixture.PosterRoleId))],
        [typeof(GetRole)] = _ => [Sample<GetRole>(("Id", Milestone1IdentityFixture.PosterRoleId))],
        [typeof(ListRoles)] = _ => [Sample<ListRoles>()],
        [typeof(AssignRole)] = _ => [Sample<AssignRole>(("CompanyId", Company)), Sample<AssignRole>(("CompanyId", Company), ("SiteId", (Guid?)Site))],
        [typeof(EndRoleAssignment)] = drafts => [Sample<EndRoleAssignment>(("Id", drafts.RoleAssignment))],
        [typeof(GetRoleAssignment)] = drafts => [Sample<GetRoleAssignment>(("Id", drafts.RoleAssignment))],
        [typeof(ListRoleAssignments)] = _ => [Sample<ListRoleAssignments>(("CompanyId", (Guid?)Company))],
        [typeof(CreateSodConflict)] = _ => [Sample<CreateSodConflict>()],
        [typeof(ListSodConflicts)] = _ => [Sample<ListSodConflicts>()],
        [typeof(SetMasterDataDomainOwner)] = _ => [Sample<SetMasterDataDomainOwner>(("Code", "ITEM"))],
        [typeof(GetMasterDataDomain)] = _ => [Sample<GetMasterDataDomain>(("Code", "ITEM"))],
        [typeof(ListMasterDataDomains)] = _ => [Sample<ListMasterDataDomains>()],
        [typeof(ListAuditEvents)] = _ => [Sample<ListAuditEvents>()],
        // Milestone 2 step 14 (P14-8): the latest invariant check run, installation scope or one company's.
        [typeof(GetLatestInvariantRun)] = _ => [Sample<GetLatestInvariantRun>(), Sample<GetLatestInvariantRun>(("CompanyId", (Guid?)Company))],
        [typeof(SetSetting)] = _ => SettingSamples<SetSetting>(),
        [typeof(ClearSetting)] = _ => SettingSamples<ClearSetting>(),
        [typeof(GetSetting)] = _ =>
        [
            Sample<GetSetting>(("Key", "company.rounding_mode")),
            Sample<GetSetting>(("Key", "company.rounding_mode"), ("CompanyId", (Guid?)Company)),
            Sample<GetSetting>(("Key", "company.rounding_mode"), ("CompanyId", (Guid?)Company), ("SiteId", (Guid?)Site)),
        ],
    };

    /// <summary>A settings write at the installation, company, site and warehouse level.</summary>
    private static IEnumerable<object> SettingSamples<T>()
    {
        yield return Sample<T>(("Key", "company.rounding_mode"), ("Level", SettingLevel.Installation));
        yield return Sample<T>(("Key", "company.rounding_mode"), ("Level", SettingLevel.Company), ("CompanyId", (Guid?)Company));
        yield return Sample<T>(("Key", "company.rounding_mode"), ("Level", SettingLevel.Site), ("CompanyId", (Guid?)Company), ("SiteId", (Guid?)Site));
        yield return Sample<T>(("Key", "company.rounding_mode"), ("Level", SettingLevel.Warehouse), ("CompanyId", (Guid?)Company), ("WarehouseId", (Guid?)Warehouse));
    }

    private static object Sample<T>(params (string Name, object? Value)[] values)
    {
        object sample = RuntimeHelpers.GetUninitializedObject(typeof(T));
        foreach ((string name, object? value) in values)
        {
            PropertyInfo property = typeof(T).GetProperty(name, BindingFlags.Public | BindingFlags.Instance) ?? throw new InvalidOperationException($"{typeof(T).Name} has no property {name}.");
            property.SetValue(sample, value);
        }

        return sample;
    }

    private static string Permission(Type type) =>
        type.GetCustomAttribute<CommandAttribute>(inherit: false)?.PermissionCode ?? type.GetCustomAttribute<QueryAttribute>(inherit: false)!.PermissionCode;

    /// <summary>The scope the pipeline would use: the request's scope resolver when one is registered, else its own declaration.</summary>
    private async Task<RequestScope> ScopeAsync(Type type, object sample, IUnitOfWork unitOfWork)
    {
        Type resolverType = typeof(IScopeResolver<>).MakeGenericType(type);
        if (_host.Services.GetService(resolverType) is { } resolver)
        {
            MethodInfo resolve = resolverType.GetMethod(nameof(IScopeResolver<object>.ResolveAsync))!;
            Task task = (Task)resolve.Invoke(resolver, [sample, unitOfWork, Ct])!;
            await task;
            Result<RequestScope> result = (Result<RequestScope>)task.GetType().GetProperty("Result")!.GetValue(task)!;
            Assert.True(result.IsSuccess, $"{type.Name}: {result.Primary?.Message}");
            return result.Value;
        }

        Assert.True(sample is IScopedRequest, $"{type.Name} has neither a scope resolver nor a declared scope.");
        return ((IScopedRequest)sample).Scope;
    }

    private static IEnumerable<Type> ProductionRequestTypes()
    {
        // Every kernel capability next to the test assembly is loaded, whichever test class ran first.
        foreach (string path in Directory.GetFiles(AppContext.BaseDirectory, "Themis.Kernel.*.dll"))
        {
            Assembly.Load(AssemblyName.GetAssemblyName(path));
        }

        return AppDomain.CurrentDomain.GetAssemblies()
            .Where(assembly => assembly.GetName().Name is { } name && name.StartsWith("Themis.", StringComparison.Ordinal) && !name.Contains("Tests", StringComparison.Ordinal) && !name.Contains("FixtureModule", StringComparison.Ordinal))
            .SelectMany(assembly => assembly.GetTypes())
            .Where(type => type.GetCustomAttribute<CommandAttribute>(inherit: false) is not null || type.GetCustomAttribute<QueryAttribute>(inherit: false) is not null)
            .Distinct();
    }

    /// <summary>The ItemCompany row the step 7a samples name, created by <see cref="DraftAsync"/> before the samples are read.</summary>
    private static Guid SampleItemCompanyRow { get; set; }

    /// <summary>The party role the milestone 3 step 3 samples name, created by <see cref="DraftAsync"/> as well.</summary>
    private static Guid SamplePartyRole { get; set; }

    /// <summary>One draft of each document type, whose ids the samples of its commands name.</summary>
    private sealed record Drafts(Guid Adjustment, Guid StatusChange, Guid ManualJournal, Guid RoleAssignment, Guid Attachment, Guid CompanyAttachment, Guid PurchaseOrder);

    private async Task<Guid> PurchaseOrderAsync()
    {
        // No user of the shared database holds a purchase order permission, and the scope is read from the document alone, so the row is a draft of another type made one.
        Guid id = Guid.NewGuid();
        await _host.ScalarAsync(
            "INSERT INTO kernel.document SELECT (jsonb_populate_record(d, jsonb_build_object('id', @id, 'document_type', 'PURCHASE_ORDER', 'document_number', 'PO-SCOPE', 'party_role_id', @role))).* " +
            "FROM kernel.document d WHERE d.document_type = 'INVENTORY_ADJUSTMENT' LIMIT 1", Ct, ("id", id), ("role", SamplePartyRole));
        return id;
    }

    private async Task<Guid> StatusChangeDraftAsync()
    {
        CommandReply reply = await _host.PostAsync("/v1/kernel/stock-status-changes", new { companyId = Company, documentDate = "2026-06-15" }, "scope-status-change", cancellationToken: Ct);
        Assert.True(reply.Status == 200, reply.Body);
        return reply.Json!["id"]!.GetValue<Guid>();
    }

    private async Task<Guid> ManualJournalDraftAsync()
    {
        CommandReply reply = await _host.PostAsync("/v1/kernel/manual-journals", new { companyId = Company, documentDate = "2026-06-15", description = "Scope sample" }, "scope-manual-journal", cancellationToken: Ct);
        Assert.True(reply.Status == 200, reply.Body);
        return reply.Json!["id"]!.GetValue<Guid>();
    }

    private async Task<Guid> DraftAsync()
    {
        CommandReply item = await _host.PostAsync("/v1/kernel/items", new { companyId = Milestone1OrganisationFixture.CompanyId, itemNumber = "SCOPE-ITEM", description = "Scope sample", itemType = "Stocked", baseUnit = "H87", lotTracking = "None", itemPostingGroup = "TRADE_GOODS", taxClass = "Standard", costingMethod = "MovingAverage", salesAllowed = true, purchaseAllowed = true }, "scope-item", subject: TestUsers.ClerkSubject, cancellationToken: Ct);
        Assert.True(item.Status == 200, item.Body);
        SampleItemCompanyRow = item.Json!["company"]!["id"]!.GetValue<Guid>();
        SamplePartyRole = (await PartyRoleBodies.SupplierAsync(_host, "Scope Supplier", Ct)).Role;

        CommandReply draft = await _host.PostAsync("/v1/kernel/inventory-adjustments", new { companyId = Milestone1OrganisationFixture.CompanyId, documentDate = "2026-06-15", reasonCode = "CountDifference", lines = Array.Empty<object>() }, "scope-draft", subject: TestUsers.ClerkSubject, cancellationToken: Ct);
        Assert.True(draft.Status == 200, draft.Body);
        return draft.Json!["id"]!.GetValue<Guid>();
    }
}
