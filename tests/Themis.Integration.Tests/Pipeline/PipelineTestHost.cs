using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Themis.FixtureModule;
using Themis.FixtureModule.Application;
using Themis.FixtureModule.Contracts;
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
using Themis.Kernel.Documents;
using Themis.Kernel.Identity;
using Themis.Kernel.MasterData;
using Themis.Kernel.Messaging;
using Themis.Kernel.Organisation;
using Themis.Kernel.Persistence;
using Themis.Kernel.Pipeline;
using Themis.Kernel.Pipeline.Http;
using Themis.Kernel.Pipeline.Telemetry;
using Themis.Kernel.Posting;
using Themis.Kernel.Settings;
using Themis.Modules.Purchasing.Contracts;
using Themis.Modules.Purchasing.Infrastructure;

namespace Themis.Integration.Tests.Pipeline;

/// <summary>
/// An in-memory host wired like Themis.Host, with the fixture module and the real identity capability behind the
/// test token issuer of the step 4 brief: persistence as themis_app, the kernel pipeline, bearer authentication
/// with a local signing key, problem details for unhandled exceptions, the correlation id middleware and the
/// fixture module's routes. Requests are signed for the clerk unless a test names another subject. Captures log
/// lines with their scopes (D-25) and the pipeline's retry metric (D-41), per SQLSTATE as well (R-LED-08). Runs
/// against the fixture's database, or against another database on the same server (a clone of a template, step 11).
/// </summary>
internal sealed class PipelineTestHost : IAsyncDisposable
{

    private readonly WebApplication _app;
    private readonly MeterListener _meterListener;

    private PipelineTestHost(WebApplication app, HttpClient client, CapturingLoggerProvider logs, MeterListener meterListener, PostgresFixture db, string superuserConnectionString)
    {
        _app = app;
        Client = client;
        Logs = logs;
        _meterListener = meterListener;
        Database = db;
        SuperuserConnectionString = superuserConnectionString;
    }

    public HttpClient Client { get; }

    public CapturingLoggerProvider Logs { get; }

    public PostgresFixture Database { get; }

    public IServiceProvider Services => _app.Services;

    public long Retries { get; private set; }

    /// <summary>The retries of D-41 per SQLSTATE (40001 serialization failure, 40P01 deadlock); R-LED-08 expects no deadlock at all.</summary>
    public ConcurrentDictionary<string, long> RetriesBySqlState { get; } = new(StringComparer.Ordinal);

    /// <summary>Superuser connection string of the database this host runs against (the fixture's unless a clone was named).</summary>
    public string SuperuserConnectionString { get; }

    /// <summary>Outbox events the relay published through this host (counter themis.outbox.published).</summary>
    public long Published { get; private set; }

    /// <summary>The last recorded age of the oldest unpublished event in seconds; null until a pass ran.</summary>
    public long? OldestPendingAge { get; private set; }

    public TestOutboxRelaySeam RelaySeam => Services.GetRequiredService<TestOutboxRelaySeam>();

    public TestItemCreateSeam ItemCreateSeam => Services.GetRequiredService<TestItemCreateSeam>();

    public PostingFailureSwitch PostingFailures => Services.GetRequiredService<PostingFailureSwitch>();

    public FixtureBarrier Barrier => Services.GetRequiredService<FixtureBarrier>();

    public OutboxRelayPass Relay => Services.GetRequiredService<OutboxRelayPass>();

    /// <summary>Expired idempotency records removed by the purge, from the counter themis.idempotency.purged (milestone 2 step 2).</summary>
    public long Purged { get; private set; }

    public IdempotencyPurgePass Purge => Services.GetRequiredService<IdempotencyPurgePass>();

    public TestSettingDefinitionSeam SettingSeam => Services.GetRequiredService<TestSettingDefinitionSeam>();

    public TestSettingWriteSeam SettingWriteSeam => Services.GetRequiredService<TestSettingWriteSeam>();

    public TestOrganisationCreateSeam OrganisationCreateSeam => Services.GetRequiredService<TestOrganisationCreateSeam>();

    public TestCompanyUpdateSeam CompanyUpdateSeam => Services.GetRequiredService<TestCompanyUpdateSeam>();

    /// <summary>Milestone 2 step 8b: the party seam of the race tests (P8-8).</summary>
    public TestPartySeam PartySeam => Services.GetRequiredService<TestPartySeam>();

    /// <summary>Milestone 3 step 3: the seam of the address, contact, party role and site address race tests (D-88).</summary>
    public TestPartyDetailSeam PartyDetailSeam => Services.GetRequiredService<TestPartyDetailSeam>();

    /// <summary>Milestone 2 step 13: the identity seam (docs/development/test-seams.md).</summary>
    public TestIdentitySeam IdentitySeam => Services.GetRequiredService<TestIdentitySeam>();

    /// <summary>Milestone 2 step 5: the posting profile rule seam of the race tests (RR-150, P5-16, P5-19).</summary>
    public TestPostingProfileRuleSeam PostingProfileRuleSeam => Services.GetRequiredService<TestPostingProfileRuleSeam>();

    public TestPostingLockSeam PostingLockSeam => Services.GetRequiredService<TestPostingLockSeam>();

    /// <summary>Milestone 2 step 7a: the warehouse and company lifecycle seam (docs/development/test-seams.md).</summary>
    public TestOrganisationLifecycleSeam OrganisationLifecycleSeam => Services.GetRequiredService<TestOrganisationLifecycleSeam>();

    /// <summary>Milestone 2 step 7a: the ITEM_COMPANY lifecycle seam (docs/development/test-seams.md).</summary>
    public TestItemCompanyLifecycleSeam ItemCompanyLifecycleSeam => Services.GetRequiredService<TestItemCompanyLifecycleSeam>();

    /// <summary>Milestone 2 step 7b: the ITEM.UPDATE seam (docs/development/test-seams.md).</summary>
    public TestItemUpdateSeam ItemUpdateSeam => Services.GetRequiredService<TestItemUpdateSeam>();

    /// <summary>Milestone 2 step 12: the LOT.CREATE seam (docs/development/test-seams.md).</summary>
    public TestLotCreateSeam LotCreateSeam => Services.GetRequiredService<TestLotCreateSeam>();

    /// <summary>Milestone 3 step 4: the attachment bind seam (docs/development/test-seams.md).</summary>
    public TestAttachmentBindSeam AttachmentBindSeam => Services.GetRequiredService<TestAttachmentBindSeam>();

    /// <summary>Milestone 3 step 2: the ITEM_UNIT.CREATE and UPDATE seam (docs/development/test-seams.md).</summary>
    public TestItemUnitSeam ItemUnitSeam => Services.GetRequiredService<TestItemUnitSeam>();

    public TestNumberSeriesCommandSeam NumberSeriesCommandSeam => Services.GetRequiredService<TestNumberSeriesCommandSeam>();

    public TestFiscalYearSeam FiscalYearSeam => Services.GetRequiredService<TestFiscalYearSeam>();

    public TestFiscalPeriodSeam FiscalPeriodSeam => Services.GetRequiredService<TestFiscalPeriodSeam>();

    /// <summary>Milestone 2 step 6: the VALIDATE_POSTING_PROFILE seam of the P6-3 snapshot test.</summary>
    public TestPostingProfileValidationSeam PostingProfileValidationSeam => Services.GetRequiredService<TestPostingProfileValidationSeam>();

    /// <summary>Starts the host against the fixture's database, or against <paramref name="database"/> on the same server when named.</summary>
    public static async Task<PipelineTestHost> StartAsync(PostgresFixture db, string? database = null, Action<IServiceCollection>? configure = null)
    {
        string applicationConnectionString = WithDatabase(db.ConnectionStringFor("themis_app"), database);
        string superuserConnectionString = WithDatabase(db.SuperuserConnectionString, database);
        CapturingLoggerProvider logs = new();
        WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Logging.AddProvider(logs);
        builder.Logging.SetMinimumLevel(LogLevel.Information);

        builder.Configuration["Identity:Audience"] = TestTokens.Audience;
        builder.Configuration["Identity:TestIssuer:Issuer"] = TestTokens.Issuer;
        builder.Configuration["Identity:TestIssuer:SigningKey"] = TestTokens.SigningKeyBase64;
        // Step 9: the tests call the relay's pass directly and never wait on the timer; the same for the purge (milestone 2 step 2).
        builder.Configuration["Outbox:Relay:Enabled"] = "false";
        builder.Configuration["Idempotency:Purge:Enabled"] = "false";

        builder.Services.AddKernelPersistence(applicationConnectionString);
        builder.Services.AddKernelPipeline();
        builder.Services.AddKernelIdentity(builder.Configuration, builder.Environment.EnvironmentName);
        builder.Services.AddFixtureModule();
        // The test seams, registered before the kernel's registrations, which keep them (Build Brief, Test seams).
        builder.Services.AddSingleton<PostingFailureSwitch>();
        builder.Services.AddSingleton<IPostingHook, TestPostingHook>();
        builder.Services.AddSingleton<TestOutboxRelaySeam>();
        builder.Services.AddSingleton<IOutboxRelaySeam>(provider => provider.GetRequiredService<TestOutboxRelaySeam>());
        builder.Services.AddSingleton<TestItemCreateSeam>();
        builder.Services.AddSingleton<IItemCreateSeam>(provider => provider.GetRequiredService<TestItemCreateSeam>());
        builder.Services.AddSingleton<TestSettingDefinitionSeam>();
        builder.Services.AddSingleton<ISettingDefinitionSeam>(provider => provider.GetRequiredService<TestSettingDefinitionSeam>());
        builder.Services.AddSingleton<TestSettingWriteSeam>();
        builder.Services.AddSingleton<ISettingWriteSeam>(provider => provider.GetRequiredService<TestSettingWriteSeam>());
        // Milestone 2 step 3: the organisation create seam (RR-45) and the company update seam (D-65).
        builder.Services.AddSingleton<TestOrganisationCreateSeam>();
        builder.Services.AddSingleton<IOrganisationCreateSeam>(provider => provider.GetRequiredService<TestOrganisationCreateSeam>());
        builder.Services.AddSingleton<TestPostingProfileRuleSeam>();
        builder.Services.AddSingleton<IPostingProfileRuleSeam>(provider => provider.GetRequiredService<TestPostingProfileRuleSeam>());
        // Milestone 2 step 6: the posting lock, number series, fiscal year and fiscal period seams of the race tests.
        builder.Services.AddSingleton<TestPostingLockSeam>();
        builder.Services.AddSingleton<IPostingLockSeam>(provider => provider.GetRequiredService<TestPostingLockSeam>());
        builder.Services.AddSingleton<TestOrganisationLifecycleSeam>();
        builder.Services.AddSingleton<IOrganisationLifecycleSeam>(provider => provider.GetRequiredService<TestOrganisationLifecycleSeam>());
        builder.Services.AddSingleton<TestItemCompanyLifecycleSeam>();
        builder.Services.AddSingleton<IItemCompanyLifecycleSeam>(provider => provider.GetRequiredService<TestItemCompanyLifecycleSeam>());
        builder.Services.AddSingleton<TestItemUpdateSeam>();
        builder.Services.AddSingleton<IItemUpdateSeam>(provider => provider.GetRequiredService<TestItemUpdateSeam>());
        builder.Services.AddSingleton<TestLotCreateSeam>();
        builder.Services.AddSingleton<ILotCreateSeam>(provider => provider.GetRequiredService<TestLotCreateSeam>());
        builder.Services.AddSingleton<TestAttachmentBindSeam>();
        builder.Services.AddSingleton<IAttachmentBindSeam>(provider => provider.GetRequiredService<TestAttachmentBindSeam>());
        builder.Services.AddSingleton<TestItemUnitSeam>();
        builder.Services.AddSingleton<IItemUnitSeam>(provider => provider.GetRequiredService<TestItemUnitSeam>());
        builder.Services.AddSingleton<TestNumberSeriesCommandSeam>();
        builder.Services.AddSingleton<INumberSeriesCommandSeam>(provider => provider.GetRequiredService<TestNumberSeriesCommandSeam>());
        builder.Services.AddSingleton<TestFiscalYearSeam>();
        builder.Services.AddSingleton<IFiscalYearSeam>(provider => provider.GetRequiredService<TestFiscalYearSeam>());
        builder.Services.AddSingleton<TestFiscalPeriodSeam>();
        builder.Services.AddSingleton<IFiscalPeriodSeam>(provider => provider.GetRequiredService<TestFiscalPeriodSeam>());
        builder.Services.AddSingleton<TestPostingProfileValidationSeam>();
        builder.Services.AddSingleton<IPostingProfileValidationSeam>(provider => provider.GetRequiredService<TestPostingProfileValidationSeam>());
        // Milestone 2 step 8b (P8-8): the party seam after the class 0 lock and after the party's versioned update.
        builder.Services.AddSingleton<TestPartySeam>();
        builder.Services.AddSingleton<IPartySeam>(provider => provider.GetRequiredService<TestPartySeam>());
        // Milestone 3 step 3 (D-88): the seam after an address or contact command's party lock and after its last write.
        builder.Services.AddSingleton<TestPartyDetailSeam>();
        builder.Services.AddSingleton<IPartyDetailSeam>(provider => provider.GetRequiredService<TestPartyDetailSeam>());
        // Milestone 2 step 13 (P13-5 to P13-7): the identity seam of the unique key, lock class 0b and ANONYMISE races.
        builder.Services.AddSingleton<TestIdentitySeam>();
        builder.Services.AddSingleton<IIdentitySeam>(provider => provider.GetRequiredService<TestIdentitySeam>());
        builder.Services.AddSingleton<TestCompanyUpdateSeam>();
        builder.Services.AddSingleton<ICompanyUpdateSeam>(provider => provider.GetRequiredService<TestCompanyUpdateSeam>());
        // RR-62: the dispatcher's role probe (docs/development/test-seams.md).
        builder.Services.AddScoped<RoleProbeRecorder>();
        builder.Services.AddScoped<IScopeResolver<RoleProbe>, RoleProbeScopeResolver>();
        builder.Services.AddScoped<ICommandHandler<RoleProbe, RoleProbeResult>, RoleProbeHandler>();
        // RR-81: the write-attempting query (docs/development/test-seams.md).
        builder.Services.AddScoped<IQueryHandler<WriteAttemptQuery, long>, WriteAttemptQueryHandler>();
        builder.Services.AddKernelOrganisation();
        builder.Services.AddKernelSettings();
        builder.Services.AddKernelMasterData();
        builder.Services.AddKernelPosting();
        builder.Services.AddKernelDocuments();
        // Milestone 3 step 5 (D-90): the Purchasing module as the host registers it.
        builder.Services.AddSingleton(new ModuleDocumentTypes(PurchasingDocumentTypes.All));
        builder.Services.AddSingleton(PurchasingPermissions.All);
        foreach (ModuleClassifiedFields fields in PurchasingClassifiedFields.All)
        {
            builder.Services.AddSingleton(fields);
        }

        builder.Services.AddPurchasing();
        builder.Services.AddKernelMessaging(builder.Configuration);
        builder.Services.AddKernelOpenApi();
        builder.Services.AddKernelProblemDetails();
        // Step 13a (P13a-8): a test may replace a kernel registration, such as a scope resolver, after the kernel's own.
        configure?.Invoke(builder.Services);

        WebApplication app = builder.Build();
        // RR-72: the correlation id surrounds the exception handler, so a 500 and its log line carry it.
        app.UseKernelRequestPipeline();
        app.MapCommandRoutes(FixtureContracts.Routes);
        app.MapCommandRoutes(RoleProbeRoutes.Commands);
        app.MapQuery<WriteAttemptQuery, long>(WriteAttemptQueryRoutes.Query);
        app.MapQuery<GetCompany, CompanyInfo>(OrganisationRoutes.Company);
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
        // Milestone 2 step 8b (P8-12): the party commands and PARTY.READ, as the host maps them.
        app.MapCommandRoutes(PartyRoutes.Commands);
        app.MapQuery<GetParty, PartyView>(PartyRoutes.Party);
        app.MapQuery<ListParties, IReadOnlyList<PartyView>>(PartyRoutes.Parties);
        // Milestone 3 step 3 (D-88): the address and contact commands and reads, as the host maps them.
        app.MapCommandRoutes(AddressRoutes.Commands);
        app.MapQuery<GetAddress, AddressView>(AddressRoutes.Address);
        app.MapQuery<ListAddresses, IReadOnlyList<AddressView>>(AddressRoutes.Addresses);
        app.MapCommandRoutes(ContactRoutes.Commands);
        app.MapQuery<GetContact, ContactView>(ContactRoutes.Contact);
        app.MapQuery<ListContacts, IReadOnlyList<ContactView>>(ContactRoutes.Contacts);
        app.MapCommandRoutes(PartyRoleRoutes.Commands);
        app.MapQuery<GetPartyRole, PartyRoleView>(PartyRoleRoutes.PartyRole);
        app.MapQuery<ListPartyRoles, IReadOnlyList<PartyRoleView>>(PartyRoleRoutes.CompanyPartyRoles);
        app.MapCommandRoutes(MasterDataRoutes.Commands);
        app.MapQuery<GetItem, ItemView>(MasterDataRoutes.Item);
        app.MapQuery<GetItemByNumber, ItemView>(MasterDataRoutes.ItemByNumber);
        // Milestone 2 step 5 (D-71): the item posting group and posting profile rule commands and reads.
        // Milestone 2 step 7a: the ITEM_COMPANY lifecycle commands and ITEM_COMPANY.READ, as the host maps them.
        app.MapCommandRoutes(ItemCompanyRoutes.Commands);
        app.MapQuery<GetItemCompany, ItemCompanyRow>(ItemCompanyRoutes.ItemCompany);
        app.MapCommandRoutes(ItemPostingGroupRoutes.Commands);
        app.MapQuery<GetItemPostingGroup, ItemPostingGroupView>(ItemPostingGroupRoutes.Group);
        app.MapQuery<ListItemPostingGroups, IReadOnlyList<ItemPostingGroupView>>(ItemPostingGroupRoutes.Groups);
        app.MapCommandRoutes(LotRoutes.Commands);
        app.MapQuery<GetLot, LotView>(LotRoutes.Lot);
        app.MapQuery<ListLots, IReadOnlyList<LotView>>(LotRoutes.Lots);
        app.MapCommandRoutes(AttachmentRoutes.Commands);
        app.MapQuery<ListAttachments, IReadOnlyList<AttachmentView>>(AttachmentRoutes.Attachments);
        app.MapQuery<GetAttachment, AttachmentView>(AttachmentRoutes.Attachment);
        app.MapQuery<GetAttachmentContent, FileContent>(AttachmentRoutes.Content);
        app.MapCommandRoutes(ItemUnitRoutes.Commands);
        app.MapQuery<GetItemUnit, ItemUnitView>(ItemUnitRoutes.ItemUnit);
        app.MapQuery<ListItemUnits, IReadOnlyList<ItemUnitView>>(ItemUnitRoutes.ItemUnits);
        app.MapCommandRoutes(PaymentTermsRoutes.Commands);
        app.MapQuery<GetPaymentTerms, PaymentTermsView>(PaymentTermsRoutes.One);
        app.MapQuery<ListPaymentTerms, IReadOnlyList<PaymentTermsView>>(PaymentTermsRoutes.All);
        app.MapCommandRoutes(ExchangeRateRoutes.Commands);
        app.MapQuery<GetExchangeRate, ExchangeRateView>(ExchangeRateRoutes.One);
        app.MapQuery<ListExchangeRates, ExchangeRatePage>(ExchangeRateRoutes.All);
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
        // Milestone 2 step 13 (D-78): the user, role and role assignment commands and reads, as the host maps them.
        app.MapCommandRoutes(UserRoutes.Commands);
        app.MapQuery<GetUser, UserView>(UserRoutes.User);
        app.MapQuery<ListUsers, UserPage>(UserRoutes.Users);
        app.MapCommandRoutes(RoleRoutes.Commands);
        app.MapQuery<GetRole, RoleView>(RoleRoutes.Role);
        app.MapQuery<ListRoles, IReadOnlyList<RoleSummary>>(RoleRoutes.Roles);
        app.MapCommandRoutes(RoleAssignmentRoutes.Commands);
        app.MapQuery<GetRoleAssignment, RoleAssignmentView>(RoleAssignmentRoutes.RoleAssignment);
        app.MapQuery<ListRoleAssignments, RoleAssignmentPage>(RoleAssignmentRoutes.RoleAssignments);
        app.MapCommandRoutes(SodConflictRoutes.Commands);
        app.MapQuery<ListSodConflicts, IReadOnlyList<SodConflictView>>(SodConflictRoutes.SodConflicts);
        app.MapCommandRoutes(MasterDataDomainRoutes.Commands);
        app.MapQuery<GetMasterDataDomain, MasterDataDomainView>(MasterDataDomainRoutes.Domain);
        app.MapQuery<ListMasterDataDomains, IReadOnlyList<MasterDataDomainView>>(MasterDataDomainRoutes.Domains);
        app.MapQuery<ListAuditEvents, AuditEventPage>(AuditRoutes.AuditEvents);
        app.MapQuery<GetLatestInvariantRun, InvariantRunView>(InvariantRunRoutes.Latest);
        app.MapCommandRoutes(SettingRoutes.Commands);
        app.MapQuery<GetSetting, SettingReadView>(SettingRoutes.Setting);
        app.MapCommandRoutes(PurchaseOrderRoutes.Commands);
        app.MapQuery<GetPurchaseOrder, PurchaseOrderView>(PurchaseOrderRoutes.PurchaseOrder);
        app.MapQuery<ListPurchaseOrders, PurchaseOrderPage>(PurchaseOrderRoutes.CompanyPurchaseOrders);
        app.MapOpenApi().AllowAnonymous();
        await app.StartAsync();

        PipelineTestHost host = new(app, app.GetTestClient(), logs, new MeterListener(), db, superuserConnectionString);
        host._meterListener.InstrumentPublished = (instrument, listener) =>
        {
            if ((instrument.Meter.Name == PipelineTelemetry.SourceName && instrument.Name == "themis.command.retries") || instrument.Meter.Name == OutboxRelayTelemetry.MeterName || instrument.Meter.Name == IdempotencyPurgeTelemetry.MeterName)
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        host._meterListener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            switch (instrument.Name)
            {
                case "themis.command.retries":
                    host.Retries += value;
                    foreach (KeyValuePair<string, object?> tag in tags)
                    {
                        if (tag.Key == "sqlstate" && tag.Value is string sqlState)
                        {
                            host.RetriesBySqlState.AddOrUpdate(sqlState, value, (_, current) => current + value);
                        }
                    }

                    break;
                case OutboxRelayTelemetry.PublishedName:
                    host.Published += value;
                    break;
                case OutboxRelayTelemetry.OldestPendingAgeName:
                    host.OldestPendingAge = value;
                    break;
                case IdempotencyPurgeTelemetry.PurgedName:
                    host.Purged += value;
                    break;
                default:
                    break;
            }
        });
        host._meterListener.Start();
        return host;
    }

    /// <summary>A bearer token for the subject, minted by the test issuer; the clerk by default.</summary>
    public static string TokenFor(string? subject = null) => TestTokens.For(subject ?? TestUsers.ClerkSubject, TimeProvider.System);

    public Task<CommandReply> GetAsync(string path, string? subject = null, string? token = null, CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Get, path, null, null, null, token ?? TokenFor(subject ?? DefaultSubject(path)), null, cancellationToken);

    public Task<CommandReply> PostAsync(string path, object? body, string? idempotencyKey, string? ifMatch = null, string? subject = null, string? token = null, string? correlationId = null, CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Post, path, body, idempotencyKey, ifMatch, token ?? TokenFor(subject ?? DefaultSubject(path)), correlationId, cancellationToken);

    /// <summary>
    /// The settings routes default to the settings administrator, the fixture user who holds SETTINGS_ADMINISTRATOR
    /// since the clerk no longer does (RR-101); the organisation routes of milestone 2 step 3 (the chart of accounts,
    /// site and warehouse routes, since step 4 the account routes, since step 5 the item posting group and posting profile rule routes and since
    /// step 6 the fiscal year, fiscal period, number series and installation number series routes and VALIDATE_POSTING_PROFILE, since
    /// step 7a the ITEM_COMPANY routes and the company lifecycle commands, since step 7b ITEM.UPDATE, the company create and update, and the site, warehouse and posting profile rule reads under a company, since step 8b the party routes, since step 12 the lot routes, since milestone 3 step 2 the payment terms, exchange rate and item unit routes, since milestone 3 step 3 the address, contact and party role routes, since step 4 the attachment routes) to
    /// the organisation administrator, who holds ORGANISATION_ADMINISTRATOR; every other route, the company read and
    /// the item routes under a company among them, defaults to the clerk. A test that names a subject gets it.
    /// </summary>
    private static string DefaultSubject(string path)
    {
        if (path.StartsWith("/v1/kernel/settings", StringComparison.Ordinal))
        {
            return TestUsers.SettingsAdministratorSubject;
        }

        return IsOrganisationRoute(path) ? TestUsers.OrganisationAdministratorSubject : TestUsers.ClerkSubject;
    }

    private static bool IsOrganisationRoute(string path)
    {
        string route = path.Split('?')[0];
        if (route.StartsWith("/v1/kernel/charts-of-accounts", StringComparison.Ordinal) || route.StartsWith("/v1/kernel/accounts", StringComparison.Ordinal)
            || route.StartsWith("/v1/kernel/sites", StringComparison.Ordinal) || route.StartsWith("/v1/kernel/warehouses", StringComparison.Ordinal)
            || route.StartsWith("/v1/kernel/item-posting-groups", StringComparison.Ordinal) || route.StartsWith("/v1/kernel/posting-profile-rules", StringComparison.Ordinal)
            // Milestone 2 step 6: the fiscal year, fiscal period, number series and installation number series routes.
            || route.StartsWith("/v1/kernel/fiscal-years", StringComparison.Ordinal) || route.StartsWith("/v1/kernel/fiscal-periods", StringComparison.Ordinal)
            || route.StartsWith("/v1/kernel/number-series", StringComparison.Ordinal) || route.StartsWith("/v1/kernel/installation-number-series", StringComparison.Ordinal)
            // Milestone 2 step 7a: the ITEM_COMPANY lifecycle commands (since step 7b CREATE and UPDATE too).
            || route.StartsWith("/v1/kernel/item-companies", StringComparison.Ordinal)
            // Milestone 2 step 7b: ITEM.UPDATE; ITEM.CREATE at /v1/kernel/items stays the clerk's.
            || (route.StartsWith("/v1/kernel/items/", StringComparison.Ordinal) && route.EndsWith("/update", StringComparison.Ordinal))
            // Milestone 2 step 8b: the party commands and reads.
            || route.StartsWith("/v1/kernel/parties", StringComparison.Ordinal)
            // Milestone 3 step 3: the address, contact and party role commands and reads.
            || route.StartsWith("/v1/kernel/addresses", StringComparison.Ordinal) || route.StartsWith("/v1/kernel/contacts", StringComparison.Ordinal)
            || route.StartsWith("/v1/kernel/party-roles", StringComparison.Ordinal)
            // Milestone 2 step 12: the lot commands and reads.
            || route.StartsWith("/v1/kernel/lots", StringComparison.Ordinal)
            // Milestone 3 step 4: the attachment command and reads.
            || route.StartsWith("/v1/kernel/attachments", StringComparison.Ordinal)
            // Milestone 3 step 2: the payment terms, exchange rate and item unit commands and reads.
            || route.StartsWith("/v1/kernel/item-units", StringComparison.Ordinal)
            || route.StartsWith("/v1/kernel/payment-terms", StringComparison.Ordinal) || route.StartsWith("/v1/kernel/exchange-rates", StringComparison.Ordinal))
        {
            return true;
        }

        string[] segments = route.Trim('/').Split('/');
        // /v1/kernel/companies (create), /v1/kernel/companies/{id}/update, /v1/kernel/companies/{id}/sites[/{id}] and /warehouses[/{id}].
        return segments.Length >= 3 && segments[0] == "v1" && segments[1] == "kernel" && segments[2] == "companies"
            && (segments.Length == 3 || (segments.Length >= 5 && segments[4] is "update" or "sites" or "warehouses" or "posting-profile-rules" or "fiscal-years" or "number-series" or "posting-profile" or "deactivate" or "reactivate" or "item-companies" or "party-roles"));
    }

    /// <summary>A request with no token at all.</summary>
    public Task<CommandReply> PostAnonymousAsync(string path, object? body, string? idempotencyKey, CancellationToken cancellationToken = default) =>
        SendAsync(HttpMethod.Post, path, body, idempotencyKey, null, null, null, cancellationToken);

    private async Task<CommandReply> SendAsync(HttpMethod method, string path, object? body, string? idempotencyKey, string? ifMatch, string? token, string? correlationId, CancellationToken cancellationToken)
    {
        using HttpRequestMessage request = new(method, path);
        if (body is not null)
        {
            string json = body as string ?? JsonSerializer.Serialize(body);
            request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        }

        AddHeader(request, "Idempotency-Key", idempotencyKey);
        AddHeader(request, "If-Match", ifMatch);
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        AddHeader(request, "X-Correlation-Id", correlationId);

        using HttpResponseMessage response = await Client.SendAsync(request, cancellationToken);
        string content = await response.Content.ReadAsStringAsync(cancellationToken);
        return new CommandReply(
            (int)response.StatusCode,
            response.Content.Headers.ContentType?.MediaType,
            content,
            content.Length > 0 ? JsonNode.Parse(content) : null,
            response.Headers.TryGetValues("Idempotency-Replayed", out IEnumerable<string>? replayed) && replayed.Contains("true"),
            response.Headers.TryGetValues("X-Correlation-Id", out IEnumerable<string>? correlation) ? correlation.First() : null,
            response.Headers.ETag?.Tag);
    }

    /// <summary>A superuser view of what the command left behind.</summary>
    public async Task<object?> ScalarAsync(string sql, CancellationToken cancellationToken, params (string Name, object? Value)[] parameters)
    {
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(SuperuserConnectionString, cancellationToken);
        await using NpgsqlCommand command = new(sql, connection);
        foreach ((string name, object? value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        object? result = await command.ExecuteScalarAsync(cancellationToken);
        return result is DBNull ? null : result;
    }

    public async Task<long> CountAsync(string table, CancellationToken cancellationToken) =>
        (long)(await ScalarAsync($"SELECT count(*) FROM {table}", cancellationToken))!;

    /// <summary>Waits until a backend of the test database waits on a lock, so the second statement is proven to queue behind the first.</summary>
    public async Task WaitForLockWaiterAsync(CancellationToken cancellationToken)
    {
        for (int attempt = 0; attempt < 600; attempt++)
        {
            if ((long)(await ScalarAsync("SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'", cancellationToken))! > 0)
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(25), cancellationToken);
        }

        Assert.Fail("No backend waited on a lock within 15 seconds.");
    }

    /// <summary>
    /// Waits until a backend waits on a lock while <paramref name="second"/> runs, and fails at once when that command finishes instead:
    /// the lock it should have met is missing (RR-149). Without this a missing lock shows only as a timeout.
    /// </summary>
    public async Task WaitForLockWaiterAsync(Task<CommandReply> second, string missingLock, CancellationToken cancellationToken)
    {
        for (int attempt = 0; attempt < 600; attempt++)
        {
            if ((long)(await ScalarAsync("SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'", cancellationToken))! > 0)
            {
                return;
            }

            if (second.IsCompleted)
            {
                CommandReply reply = await second;
                Assert.Fail($"{missingLock}: the second command answered {reply.Status} {reply.Code} while the first still held its locks.");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(25), cancellationToken);
        }

        Assert.Fail("No backend waited on a lock within 15 seconds.");
    }

    public async ValueTask DisposeAsync()
    {
        _meterListener.Dispose();
        Client.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    private static string WithDatabase(string connectionString, string? database) =>
        database is null ? connectionString : new NpgsqlConnectionStringBuilder(connectionString) { Database = database }.ConnectionString;

    private static void AddHeader(HttpRequestMessage request, string name, string? value)
    {
        if (value is not null)
        {
            request.Headers.TryAddWithoutValidation(name, value);
        }
    }
}

internal sealed record CommandReply(int Status, string? MediaType, string Body, JsonNode? Json, bool Replayed, string? CorrelationId, string? ETag)
{
    public string? Code => Json?["code"]?.GetValue<string>();

    public string? RuleId => Json?["ruleId"]?.GetValue<string>();
}

/// <summary>Captures every log line with the key-value pairs of its enclosing scopes, to prove D-25.</summary>
internal sealed class CapturingLoggerProvider : ILoggerProvider, ISupportExternalScope
{
    private readonly List<LogLine> _lines = [];
    private IExternalScopeProvider _scopes = new LoggerExternalScopeProvider();

    public IReadOnlyList<LogLine> Lines
    {
        get
        {
            lock (_lines)
            {
                return [.. _lines];
            }
        }
    }

    public ILogger CreateLogger(string categoryName) => new CapturingLogger(this, categoryName);

    public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;

    public void Dispose()
    {
    }

    private void Add(string category, LogLevel level, string message)
    {
        Dictionary<string, object?> scopeValues = new(StringComparer.Ordinal);
        _scopes.ForEachScope((scope, state) =>
        {
            if (scope is IEnumerable<KeyValuePair<string, object>> pairs)
            {
                foreach ((string key, object value) in pairs)
                {
                    state[key] = value;
                }
            }
        }, scopeValues);

        lock (_lines)
        {
            _lines.Add(new LogLine(category, level, message, scopeValues));
        }
    }

    private sealed class CapturingLogger : ILogger
    {
        private readonly CapturingLoggerProvider _provider;
        private readonly string _category;

        public CapturingLogger(CapturingLoggerProvider provider, string category)
        {
            _provider = provider;
            _category = category;
        }

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => _provider._scopes.Push(state);

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            _provider.Add(_category, logLevel, exception is null ? formatter(state, exception) : formatter(state, exception) + " " + exception);
    }
}

internal sealed record LogLine(string Category, LogLevel Level, string Message, IReadOnlyDictionary<string, object?> Scopes);
