using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;
using Scalar.AspNetCore;
using Themis.Host.Documents;
using Themis.Host.Messaging;
using Themis.Host.Observability;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Identity;
using Themis.Kernel.Contracts.MasterData;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Settings;
using Themis.Kernel.Documents;
using Themis.Kernel.Identity;
using Themis.Kernel.MasterData;
using Themis.Kernel.Messaging;
using Themis.Kernel.Organisation;
using Themis.Kernel.Persistence;
using Themis.Kernel.Pipeline;
using Themis.Kernel.Pipeline.Http;
using Themis.Kernel.Posting;
using Themis.Kernel.Settings;
using Themis.Modules.Purchasing.Contracts;
using Themis.Modules.Purchasing.Infrastructure;

namespace Themis.Host;

/// <summary>
/// Composition root. Wires the kernel and the modules into one deployable; holds no business logic and never
/// applies migrations (brief, Repository layout).
/// </summary>
public sealed class Program
{
    private Program()
    {
    }

    public static void Main(string[] args)
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder(args);

        builder.AddThemisTelemetry();
        builder.Services.AddSingleton(TimeProvider.System);

        string? connectionString = builder.Configuration.GetConnectionString(HealthCheckExtensions.ConnectionStringName);
        bool databaseConfigured = !string.IsNullOrWhiteSpace(connectionString);
        if (databaseConfigured)
        {
            builder.Services.AddKernelPersistence(connectionString!);
            builder.Services.AddSingleton<DocumentTypeRegistryCheck>();
            builder.Services.AddSingleton<DocumentTypeReadinessCheck>();
        }

        builder.Services.AddThemisHealthChecks(databaseConfigured);
        builder.Services.AddKernelPipeline();
        // D-12: bearer tokens from the configured OpenID Connect provider; the test issuer only in Development and Test.
        builder.Services.AddKernelIdentity(builder.Configuration, builder.Environment.EnvironmentName);
        builder.Services.AddKernelOrganisation();
        // Milestone 2 step 2 (D-58): the settings catalogue, reader and commands; the pipeline reads the idempotency retention from it.
        builder.Services.AddKernelSettings();
        builder.Services.AddKernelMasterData();
        builder.Services.AddKernelPosting();
        builder.Services.AddKernelDocuments();
        // C-17 (P31-5): the document types of each module; Themis.Migrator writes the same lists to the registry.
        builder.Services.AddSingleton(new ModuleDocumentTypes(PurchasingDocumentTypes.All));
        // S5-17, S5-7 (D-90): the permissions and the classified fields of each module, from the same lists as Themis.Migrator, and the module itself.
        builder.Services.AddSingleton(PurchasingPermissions.All);
        foreach (ModuleClassifiedFields fields in PurchasingClassifiedFields.All)
        {
            builder.Services.AddSingleton(fields);
        }

        builder.Services.AddPurchasing();
        // C-17 (P31-6): the catalogue is built, and compared with the registry, when the host starts.
        builder.Services.AddHostedService<DocumentTypeStartupCheck>();
        // Step 9 (D-53): the relay's options are validated at every start; the loop itself needs the database.
        builder.Services.AddKernelMessaging(builder.Configuration);
        if (databaseConfigured)
        {
            builder.Services.AddHostedService<OutboxRelayHostedService>();
            // Milestone 2 step 2 (RR-42, D-58): the purge of expired idempotency records, outside the command pipeline.
            builder.Services.AddHostedService<IdempotencyPurgeHostedService>();
        }

        builder.Services.AddKernelOpenApi();
        // P14-8: a missing value in a finding's sample is null, which the generator does not see on a dictionary's values.
        builder.Services.Configure<OpenApiOptions>("v1", options => options.AddSchemaTransformer((schema, context, _) =>
        {
            if (context.JsonTypeInfo.Type == typeof(InvariantFindingView))
            {
                ((OpenApiSchema)((OpenApiSchema)((OpenApiSchema)schema.Properties!["sample"]).Items!).AdditionalProperties!).Type = JsonSchemaType.String | JsonSchemaType.Null;
            }

            return Task.CompletedTask;
        }));
        builder.Services.AddKernelProblemDetails();

        WebApplication app = builder.Build();

        // S5-17: a permission list that breaks a rule stops the host here, not at the first request that needs it.
        _ = app.Services.GetRequiredService<PermissionCatalogue>();

        // RR-72: the correlation id surrounds the exception handler, so a 500 and its log line carry it; RR-71: then
        // authentication and the fallback authorization policy, so an anonymous request gets 401 before any work.
        app.UseKernelRequestPipeline();

        app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false }).AllowAnonymous();
        app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = check => check.Tags.Contains("ready") }).AllowAnonymous();
        app.MapQuery<GetCompany, CompanyInfo>(OrganisationRoutes.Company);
        // Milestone 2 step 3: the organisation commands and reads (D-64, D-65).
        app.MapCommandRoutes(OrganisationRoutes.Commands);
        app.MapQuery<GetChartOfAccounts, ChartOfAccountsView>(OrganisationRoutes.ChartOfAccounts);
        app.MapQuery<ListChartsOfAccounts, IReadOnlyList<ChartOfAccountsView>>(OrganisationRoutes.ChartsOfAccounts);
        app.MapCommandRoutes(AccountRoutes.Commands);
        app.MapQuery<GetAccount, AccountView>(AccountRoutes.Account);
        app.MapQuery<ListAccounts, IReadOnlyList<AccountView>>(AccountRoutes.ChartAccounts);
        app.MapQuery<GetSite, SiteInfo>(OrganisationRoutes.Site);
        app.MapQuery<ListSites, IReadOnlyList<SiteInfo>>(OrganisationRoutes.CompanySites);
        app.MapQuery<GetWarehouse, WarehouseView>(OrganisationRoutes.Warehouse);
        app.MapQuery<ListWarehouses, IReadOnlyList<WarehouseView>>(OrganisationRoutes.CompanyWarehouses);
        // Milestone 2 step 8b (P8-12): the party commands and PARTY.READ.
        app.MapCommandRoutes(PartyRoutes.Commands);
        app.MapQuery<GetParty, PartyView>(PartyRoutes.Party);
        app.MapQuery<ListParties, IReadOnlyList<PartyView>>(PartyRoutes.Parties);
        // Milestone 3 step 3 (D-88): the address and contact commands and their reads.
        app.MapCommandRoutes(AddressRoutes.Commands);
        app.MapQuery<GetAddress, AddressView>(AddressRoutes.Address);
        app.MapQuery<ListAddresses, IReadOnlyList<AddressView>>(AddressRoutes.Addresses);
        app.MapCommandRoutes(ContactRoutes.Commands);
        app.MapQuery<GetContact, ContactView>(ContactRoutes.Contact);
        app.MapQuery<ListContacts, IReadOnlyList<ContactView>>(ContactRoutes.Contacts);
        app.MapCommandRoutes(MasterDataRoutes.Commands);
        app.MapQuery<GetItem, ItemView>(MasterDataRoutes.Item);
        app.MapQuery<GetItemByNumber, ItemView>(MasterDataRoutes.ItemByNumber);
        // Milestone 2 step 7a: the ITEM_COMPANY lifecycle commands and ITEM_COMPANY.READ (P7-4).
        app.MapCommandRoutes(ItemCompanyRoutes.Commands);
        app.MapQuery<GetItemCompany, ItemCompanyRow>(ItemCompanyRoutes.ItemCompany);
        // Milestone 2 step 5 (D-71): the item posting group and posting profile rule commands and reads.
        app.MapCommandRoutes(ItemPostingGroupRoutes.Commands);
        app.MapQuery<GetItemPostingGroup, ItemPostingGroupView>(ItemPostingGroupRoutes.Group);
        app.MapQuery<ListItemPostingGroups, IReadOnlyList<ItemPostingGroupView>>(ItemPostingGroupRoutes.Groups);
        app.MapCommandRoutes(PostingProfileRuleRoutes.Commands);
        app.MapQuery<GetPostingProfileRule, PostingProfileRuleView>(PostingProfileRuleRoutes.Rule);
        app.MapQuery<ListPostingProfileRules, IReadOnlyList<PostingProfileRuleView>>(PostingProfileRuleRoutes.CompanyRules);
        // Milestone 2 step 6: number series, fiscal years and periods, and VALIDATE_POSTING_PROFILE.
        app.MapCommandRoutes(NumberSeriesRoutes.Commands);
        app.MapQuery<GetNumberSeries, NumberSeriesView>(NumberSeriesRoutes.SeriesItem);
        app.MapQuery<ListNumberSeries, IReadOnlyList<NumberSeriesView>>(NumberSeriesRoutes.CompanySeries);
        app.MapQuery<GetInstallationNumberSeries, NumberSeriesView>(NumberSeriesRoutes.InstallationSeriesItem);
        app.MapQuery<ListInstallationNumberSeries, IReadOnlyList<NumberSeriesView>>(NumberSeriesRoutes.InstallationSeries);
        app.MapCommandRoutes(FiscalYearRoutes.Commands);
        app.MapQuery<GetFiscalYear, FiscalYearView>(FiscalYearRoutes.Year);
        app.MapQuery<ListFiscalYears, IReadOnlyList<FiscalYearView>>(FiscalYearRoutes.CompanyYears);
        app.MapQuery<ValidatePostingProfile, PostingProfileValidation>(PostingProfileValidationRoutes.Validation);
        app.MapCommandRoutes(DocumentRoutes.Commands);
        app.MapQuery<GetInventoryAdjustment, InventoryAdjustmentView>(DocumentRoutes.InventoryAdjustment);
        app.MapQuery<GetStockStatusChange, StockStatusChangeView>(DocumentRoutes.StockStatusChange);
        app.MapQuery<GetManualJournal, ManualJournalView>(DocumentRoutes.ManualJournal);
        // After the document routes: the OpenAPI component of a primitive takes the shape of its first use, and the first date of a lot
        // is an optional one, which would make every BusinessDate in the published document nullable (RR-10).
        app.MapCommandRoutes(LotRoutes.Commands);
        app.MapQuery<GetLot, LotView>(LotRoutes.Lot);
        app.MapQuery<ListLots, IReadOnlyList<LotView>>(LotRoutes.Lots);
        app.MapCommandRoutes(ItemUnitRoutes.Commands);
        app.MapQuery<GetItemUnit, ItemUnitView>(ItemUnitRoutes.ItemUnit);
        app.MapQuery<ListItemUnits, IReadOnlyList<ItemUnitView>>(ItemUnitRoutes.ItemUnits);
        app.MapCommandRoutes(PaymentTermsRoutes.Commands);
        app.MapQuery<GetPaymentTerms, PaymentTermsView>(PaymentTermsRoutes.One);
        app.MapQuery<ListPaymentTerms, IReadOnlyList<PaymentTermsView>>(PaymentTermsRoutes.All);
        app.MapCommandRoutes(ExchangeRateRoutes.Commands);
        app.MapQuery<GetExchangeRate, ExchangeRateView>(ExchangeRateRoutes.One);
        app.MapQuery<ListExchangeRates, ExchangeRatePage>(ExchangeRateRoutes.All);
        // After the posting profile routes, for the same reason (RR-146): the first party posting group of a role is a required one.
        app.MapCommandRoutes(PartyRoleRoutes.Commands);
        app.MapQuery<GetPartyRole, PartyRoleView>(PartyRoleRoutes.PartyRole);
        app.MapQuery<ListPartyRoles, IReadOnlyList<PartyRoleView>>(PartyRoleRoutes.CompanyPartyRoles);
        // Milestone 3 step 4 (D-89): attachments, the files behind a lot's certificate.
        app.MapCommandRoutes(AttachmentRoutes.Commands);
        app.MapQuery<ListAttachments, IReadOnlyList<AttachmentView>>(AttachmentRoutes.Attachments);
        app.MapQuery<GetAttachment, AttachmentView>(AttachmentRoutes.Attachment);
        app.MapQuery<GetAttachmentContent, FileContent>(AttachmentRoutes.Content);
        // Milestone 2 step 13 (D-78): the user, role and role assignment commands and reads, after the document routes for the same reason: the
        // end of an assignment is an optional date. The operator commands have no route.
        app.MapCommandRoutes(UserRoutes.Commands);
        app.MapQuery<GetUser, UserView>(UserRoutes.User);
        app.MapQuery<ListUsers, UserPage>(UserRoutes.Users);
        app.MapCommandRoutes(RoleRoutes.Commands);
        app.MapQuery<GetRole, RoleView>(RoleRoutes.Role);
        app.MapQuery<ListRoles, IReadOnlyList<RoleSummary>>(RoleRoutes.Roles);
        app.MapCommandRoutes(RoleAssignmentRoutes.Commands);
        app.MapQuery<GetRoleAssignment, RoleAssignmentView>(RoleAssignmentRoutes.RoleAssignment);
        app.MapQuery<ListRoleAssignments, RoleAssignmentPage>(RoleAssignmentRoutes.RoleAssignments);
        // Release 13-2: conflict pairs, master data domains and the audit trail query.
        app.MapCommandRoutes(SodConflictRoutes.Commands);
        app.MapQuery<ListSodConflicts, IReadOnlyList<SodConflictView>>(SodConflictRoutes.SodConflicts);
        app.MapCommandRoutes(MasterDataDomainRoutes.Commands);
        app.MapQuery<GetMasterDataDomain, MasterDataDomainView>(MasterDataDomainRoutes.Domain);
        app.MapQuery<ListMasterDataDomains, IReadOnlyList<MasterDataDomainView>>(MasterDataDomainRoutes.Domains);
        app.MapQuery<ListAuditEvents, AuditEventPage>(AuditRoutes.AuditEvents);
        app.MapQuery<GetLatestInvariantRun, InvariantRunView>(InvariantRunRoutes.Latest)
            .WithDescription("The latest run of the invariant check with its findings, or with companyId those of that company and those without a company. INVARIANT_RUN.READ is installation-wide, as SETTING.SET is: a holder in any company can read the findings of every company (R-SEC-01, RR-52).");
        app.MapCommandRoutes(SettingRoutes.Commands);
        app.MapQuery<GetSetting, SettingReadView>(SettingRoutes.Setting);
        // Milestone 3 step 5 (D-90): the Purchasing module, after every kernel route, so that no published operation or schema of the kernel moves.
        app.MapCommandRoutes(PurchaseOrderRoutes.Commands);
        app.MapQuery<GetPurchaseOrder, PurchaseOrderView>(PurchaseOrderRoutes.PurchaseOrder);
        app.MapQuery<ListPurchaseOrders, PurchaseOrderPage>(PurchaseOrderRoutes.CompanyPurchaseOrders);

        if (app.Environment.IsDevelopment())
        {
            app.MapOpenApi().AllowAnonymous();
            app.MapScalarApiReference().AllowAnonymous();
        }

        app.Run();
    }
}
