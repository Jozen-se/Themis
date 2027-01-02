using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Security;

namespace Themis.Kernel.Organisation;

/// <summary>
/// Registers the organisation reads, the company query and, since milestone 2 step 3, the organisation commands and
/// queries (chart of accounts header, company, site, warehouse). Called by the composition root only; the integration
/// tests register their own seams first (Build Brief, Test seams).
/// </summary>
internal static class KernelOrganisationServices
{
    public static IServiceCollection AddKernelOrganisation(this IServiceCollection services)
    {
        services.AddSingleton<IOrganisationReader, OrganisationReader>();
        services.AddScoped<IQueryHandler<GetCompany, CompanyInfo>, GetCompanyHandler>();
        services.AddScoped<IScopeResolver<GetCompany>, GetCompanyScopeResolver>();

        // Milestone 2 step 13 (D-78): the operator commands on the installation. Only the operator tool registers the principal they
        // run as (AddKernelOperator()); in every other host the dispatcher refuses them.
        services.AddScoped<ICommandHandler<BootstrapInstallation, BootstrapResult>, BootstrapInstallationHandler>();
        services.AddScoped<ICommandHandler<SuspendInstallation, InstallationView>, InstallationStatusHandler>();
        services.AddScoped<ICommandHandler<ResumeInstallation, InstallationView>, InstallationStatusHandler>();
        services.AddSingleton<ICommandValidator<BootstrapInstallation>, BootstrapInstallationValidator>();
        services.AddSingleton<ICommandValidator<SuspendInstallation>, InstallationStatusValidator>();
        services.AddSingleton<ICommandValidator<ResumeInstallation>, InstallationStatusValidator>();
        services.AddSingleton(new UniqueConstraintRule("ux_installation_single", OrganisationErrors.RuleUnique, InstallationErrors.InstallationExists, "The database already holds an installation; it is bootstrapped once."));

        // The test seams of step 3 (docs/development/test-seams.md); the production host has no other registration.
        services.TryAddSingleton<IOrganisationCreateSeam, NoOrganisationCreateSeam>();
        services.TryAddSingleton<ICompanyUpdateSeam, NoCompanyUpdateSeam>();

        services.AddScoped<ICommandHandler<CreateChartOfAccounts, ChartOfAccountsView>, CreateChartOfAccountsHandler>();
        services.AddScoped<ICommandHandler<UpdateChartOfAccounts, ChartOfAccountsView>, UpdateChartOfAccountsHandler>();
        services.AddScoped<ICommandHandler<CreateCompany, CompanyInfo>, CreateCompanyHandler>();
        services.AddScoped<ICommandHandler<UpdateCompany, CompanyInfo>, UpdateCompanyHandler>();
        services.AddScoped<ICommandHandler<CreateSite, SiteInfo>, CreateSiteHandler>();
        services.AddScoped<ICommandHandler<UpdateSite, SiteInfo>, UpdateSiteHandler>();
        services.AddScoped<ICommandHandler<CreateWarehouse, WarehouseView>, CreateWarehouseHandler>();
        services.AddScoped<ICommandHandler<UpdateWarehouse, WarehouseView>, UpdateWarehouseHandler>();

        // Milestone 2 step 4 (D-69): the account commands, installation scope and Sensitive.
        services.AddScoped<ICommandHandler<CreateAccount, AccountView>, CreateAccountHandler>();
        services.AddScoped<ICommandHandler<UpdateAccount, AccountView>, UpdateAccountHandler>();
        services.AddScoped<ICommandHandler<BlockAccount, AccountView>, BlockAccountHandler>();
        services.AddScoped<ICommandHandler<UnblockAccount, AccountView>, UnblockAccountHandler>();
        services.AddScoped<ICommandHandler<DeactivateAccount, AccountView>, DeactivateAccountHandler>();
        // R-PP-05 (D-69): BLOCK and DEACTIVATE check the active rules through IPostingRuleActivity, which the posting
        // capability registers; a host that maps them without it fails at start (RR-149).
        services.AddSingleton(new CommandServiceRequirement(typeof(BlockAccount), typeof(IPostingRuleActivity), "AddKernelPosting()"));
        services.AddSingleton(new CommandServiceRequirement(typeof(DeactivateAccount), typeof(IPostingRuleActivity), "AddKernelPosting()"));
        // S5-9, S5-11 (D-90): these ask the document framework which documents name their row.
        services.AddSingleton(new CommandServiceRequirement(typeof(DeactivateWarehouse), typeof(IDocumentReferences), "AddKernelDocuments()"));
        services.AddSingleton(new CommandServiceRequirement(typeof(DeactivateCompany), typeof(IDocumentReferences), "AddKernelDocuments()"));
        services.AddSingleton(new CommandServiceRequirement(typeof(DeactivatePartyRole), typeof(IDocumentReferences), "AddKernelDocuments()"));
        services.AddSingleton(new CommandServiceRequirement(typeof(AnonymiseParty), typeof(IDocumentReferences), "AddKernelDocuments()"));
        services.AddScoped<ICommandHandler<ReactivateAccount, AccountView>, ReactivateAccountHandler>();
        services.AddSingleton<ICommandValidator<CreateAccount>, CreateAccountValidator>();
        services.AddSingleton<ICommandValidator<UpdateAccount>, UpdateAccountValidator>();
        services.AddSingleton<ICommandValidator<BlockAccount>, BlockAccountValidator>();
        services.AddSingleton<AccountScopeResolver>();
        services.AddSingleton<IScopeResolver<UpdateAccount>>(provider => provider.GetRequiredService<AccountScopeResolver>());
        services.AddSingleton<IScopeResolver<BlockAccount>>(provider => provider.GetRequiredService<AccountScopeResolver>());
        services.AddSingleton<IScopeResolver<UnblockAccount>>(provider => provider.GetRequiredService<AccountScopeResolver>());
        services.AddSingleton<IScopeResolver<DeactivateAccount>>(provider => provider.GetRequiredService<AccountScopeResolver>());
        services.AddSingleton<IScopeResolver<ReactivateAccount>>(provider => provider.GetRequiredService<AccountScopeResolver>());
        services.AddSingleton(new UniqueConstraintRule("ux_account_chart_number", OrganisationErrors.RuleUnique, OrganisationErrors.AccountNumberDuplicate, "The account number already exists in the chart."));
        services.AddScoped<IQueryHandler<GetAccount, AccountView>, GetAccountHandler>();
        services.AddScoped<IQueryHandler<ListAccounts, IReadOnlyList<AccountView>>, ListAccountsHandler>();

        services.AddSingleton<ICommandValidator<CreateChartOfAccounts>, CreateChartOfAccountsValidator>();
        services.AddSingleton<ICommandValidator<UpdateChartOfAccounts>, UpdateChartOfAccountsValidator>();
        services.AddSingleton<ICommandValidator<CreateCompany>, CreateCompanyValidator>();
        services.AddSingleton<ICommandValidator<UpdateCompany>, UpdateCompanyValidator>();
        services.AddSingleton<ICommandValidator<CreateSite>, CreateSiteValidator>();
        services.AddSingleton<ICommandValidator<UpdateSite>, UpdateSiteValidator>();
        services.AddSingleton<ICommandValidator<CreateWarehouse>, CreateWarehouseValidator>();
        services.AddSingleton<ICommandValidator<UpdateWarehouse>, UpdateWarehouseValidator>();

        // Build Brief, Authorisation: a command or read on an existing record takes its scope from the record.
        services.AddSingleton<IScopeResolver<UpdateChartOfAccounts>, ChartOfAccountsScopeResolver>();
        services.AddSingleton<IScopeResolver<UpdateCompany>, UpdateCompanyScopeResolver>();
        services.AddSingleton<IScopeResolver<UpdateSite>, UpdateSiteScopeResolver>();
        services.AddSingleton<IScopeResolver<CreateWarehouse>, WarehouseScopeResolver>();
        services.AddSingleton<IScopeResolver<UpdateWarehouse>, WarehouseScopeResolver>();
        services.AddSingleton<IScopeResolver<GetWarehouse>, WarehouseScopeResolver>();

        // RR-45: the unique indexes behind R-MD-05, so a race past the handler's check is the rule's rejection, not a 500;
        // the partial index of the site's default is the backstop of the default move (a guard, R-DOC-01).
        // R-DOC-01 (D-77): as for a document number, a party number the PARTY series already gave before its format changed.
        services.AddSingleton(new UniqueConstraintRule("ux_party_party_number", NumberAlreadyIssued.RuleId, NumberAlreadyIssued.Code, NumberAlreadyIssued.Message("party")));
        services.AddSingleton(new UniqueConstraintRule("ux_company_code", OrganisationErrors.RuleUnique, OrganisationErrors.CompanyCodeDuplicate, "The company code already exists."));
        services.AddSingleton(new UniqueConstraintRule("ux_company_country_organisation_number", OrganisationErrors.RuleUnique, OrganisationErrors.OrganisationNumberDuplicate, "A company of the country with this organisation number already exists."));
        // D-64, H1-4 (D-80): a second company for a party, found only by the index, is the refusal of COMPANY.CREATE's own check.
        services.AddSingleton(new UniqueConstraintRule("ux_company_party", OrganisationErrors.RuleUnique, OrganisationErrors.PartyAlreadyCompanyParty, "The party is already a company's own party (D-64)."));
        services.AddSingleton(new UniqueConstraintRule("ux_chart_of_accounts_code", OrganisationErrors.RuleUnique, OrganisationErrors.ChartCodeDuplicate, "The chart of accounts code already exists."));
        services.AddSingleton(new UniqueConstraintRule("ux_site_company_code", OrganisationErrors.RuleUnique, OrganisationErrors.SiteCodeDuplicate, "The site code already exists in the company."));
        services.AddSingleton(new UniqueConstraintRule("ux_warehouse_company_code", OrganisationErrors.RuleUnique, OrganisationErrors.WarehouseCodeDuplicate, "The warehouse code already exists in the company."));
        services.AddSingleton(new UniqueConstraintRule("ux_warehouse_site_default", OrganisationErrors.RuleGuard, OrganisationErrors.WarehouseDefaultTaken, "The site already has a default warehouse."));

        services.AddScoped<IQueryHandler<GetChartOfAccounts, ChartOfAccountsView>, GetChartOfAccountsHandler>();
        services.AddScoped<IQueryHandler<ListChartsOfAccounts, IReadOnlyList<ChartOfAccountsView>>, ListChartsOfAccountsHandler>();
        services.AddScoped<IQueryHandler<GetSite, SiteInfo>, GetSiteHandler>();
        services.AddScoped<IQueryHandler<ListSites, IReadOnlyList<SiteInfo>>, ListSitesHandler>();
        services.AddScoped<IQueryHandler<GetWarehouse, WarehouseView>, GetWarehouseHandler>();
        services.AddScoped<IQueryHandler<ListWarehouses, IReadOnlyList<WarehouseView>>, ListWarehousesHandler>();
        // Milestone 2 step 7a (P7-6, P7-7, P7-12): the warehouse and company lifecycle commands and their test seam.
        services.TryAddSingleton<IOrganisationLifecycleSeam, NoOrganisationLifecycleSeam>();
        services.AddScoped<ICommandHandler<BlockWarehouse, WarehouseView>, BlockWarehouseHandler>();
        services.AddScoped<ICommandHandler<UnblockWarehouse, WarehouseView>, UnblockWarehouseHandler>();
        services.AddScoped<ICommandHandler<DeactivateWarehouse, WarehouseView>, DeactivateWarehouseHandler>();
        services.AddScoped<ICommandHandler<ReactivateWarehouse, WarehouseView>, ReactivateWarehouseHandler>();
        services.AddScoped<ICommandHandler<DeactivateCompany, CompanyInfo>, DeactivateCompanyHandler>();
        services.AddScoped<ICommandHandler<ReactivateCompany, CompanyInfo>, ReactivateCompanyHandler>();
        services.AddSingleton<ICommandValidator<BlockWarehouse>, BlockWarehouseValidator>();
        services.AddSingleton<LifecycleScopeResolver>();
        services.AddSingleton<IScopeResolver<BlockWarehouse>>(provider => provider.GetRequiredService<LifecycleScopeResolver>());
        services.AddSingleton<IScopeResolver<UnblockWarehouse>>(provider => provider.GetRequiredService<LifecycleScopeResolver>());
        services.AddSingleton<IScopeResolver<DeactivateWarehouse>>(provider => provider.GetRequiredService<LifecycleScopeResolver>());
        services.AddSingleton<IScopeResolver<ReactivateWarehouse>>(provider => provider.GetRequiredService<LifecycleScopeResolver>());
        services.AddSingleton<IScopeResolver<DeactivateCompany>>(provider => provider.GetRequiredService<LifecycleScopeResolver>());
        services.AddSingleton<IScopeResolver<ReactivateCompany>>(provider => provider.GetRequiredService<LifecycleScopeResolver>());
        // Milestone 2 step 8b (D-73, P8-8, P8-12 to P8-15): the party commands and reads, the duplicate check and the party seam.
        services.TryAddSingleton<IPartySeam, NoPartySeam>();
        services.AddScoped<PartyDuplicateCheck>();
        services.AddScoped<ICommandHandler<CreateParty, PartyView>, CreatePartyHandler>();
        services.AddScoped<ICommandHandler<UpdateParty, PartyView>, UpdatePartyHandler>();
        services.AddScoped<ICommandHandler<BlockParty, PartyView>, BlockPartyHandler>();
        services.AddScoped<ICommandHandler<UnblockParty, PartyView>, UnblockPartyHandler>();
        services.AddScoped<ICommandHandler<DeactivateParty, PartyView>, DeactivatePartyHandler>();
        services.AddScoped<ICommandHandler<ReactivateParty, PartyView>, ReactivatePartyHandler>();
        services.AddScoped<ICommandHandler<AnonymiseParty, PartyView>, AnonymisePartyHandler>();
        services.AddSingleton<ICommandValidator<CreateParty>, CreatePartyValidator>();
        services.AddSingleton<ICommandValidator<UpdateParty>, UpdatePartyValidator>();
        services.AddSingleton<ICommandValidator<BlockParty>, BlockPartyValidator>();
        services.AddSingleton<PartyScopeResolver>();
        services.AddSingleton<IScopeResolver<UpdateParty>>(provider => provider.GetRequiredService<PartyScopeResolver>());
        services.AddSingleton<IScopeResolver<BlockParty>>(provider => provider.GetRequiredService<PartyScopeResolver>());
        services.AddSingleton<IScopeResolver<UnblockParty>>(provider => provider.GetRequiredService<PartyScopeResolver>());
        services.AddSingleton<IScopeResolver<DeactivateParty>>(provider => provider.GetRequiredService<PartyScopeResolver>());
        services.AddSingleton<IScopeResolver<ReactivateParty>>(provider => provider.GetRequiredService<PartyScopeResolver>());
        services.AddSingleton<IScopeResolver<AnonymiseParty>>(provider => provider.GetRequiredService<PartyScopeResolver>());
        services.AddScoped<IQueryHandler<GetParty, PartyView>, GetPartyHandler>();
        services.AddScoped<IQueryHandler<ListParties, IReadOnlyList<PartyView>>, ListPartiesHandler>();
        // Milestone 3 step 3 (D-88): the address and contact commands and reads with their test seam. The exclusion constraint behind
        // R-MD-02 is the backstop of the overlap check, which runs under class 0.
        services.TryAddSingleton<IPartyDetailSeam, NoPartyDetailSeam>();
        services.AddScoped<ICommandHandler<CreateAddress, AddressView>, CreateAddressHandler>();
        services.AddScoped<ICommandHandler<UpdateAddress, AddressView>, UpdateAddressHandler>();
        services.AddScoped<ICommandHandler<AnonymiseAddress, AddressView>, AnonymiseAddressHandler>();
        services.AddSingleton<ICommandValidator<CreateAddress>, CreateAddressValidator>();
        services.AddSingleton<ICommandValidator<UpdateAddress>, UpdateAddressValidator>();
        services.AddSingleton(new UniqueConstraintRule(Addresses.OverlapConstraint, Addresses.RuleOverlap, Addresses.LegalOverlap, "Another Legal address of the party overlaps this validity."));
        services.AddScoped<IQueryHandler<GetAddress, AddressView>, GetAddressHandler>();
        services.AddScoped<IQueryHandler<ListAddresses, IReadOnlyList<AddressView>>, ListAddressesHandler>();
        services.AddScoped<ICommandHandler<CreateContact, ContactView>, CreateContactHandler>();
        services.AddScoped<ICommandHandler<UpdateContact, ContactView>, UpdateContactHandler>();
        services.AddScoped<ICommandHandler<DeactivateContact, ContactView>, DeactivateContactHandler>();
        services.AddScoped<ICommandHandler<ReactivateContact, ContactView>, ReactivateContactHandler>();
        services.AddScoped<ICommandHandler<AnonymiseContact, ContactView>, AnonymiseContactHandler>();
        services.AddSingleton<ICommandValidator<CreateContact>, CreateContactValidator>();
        services.AddSingleton<ICommandValidator<UpdateContact>, UpdateContactValidator>();
        services.AddScoped<IQueryHandler<GetContact, ContactView>, GetContactHandler>();
        services.AddScoped<IQueryHandler<ListContacts, IReadOnlyList<ContactView>>, ListContactsHandler>();
        // Milestone 3 step 3, release 3-2 (D-88): the party role commands and reads; ak_party_role_party_company_role_type is the backstop of the
        // R-MD-05 check for two concurrent creates (RR-45). They share the seam of the address and contact commands.
        services.AddScoped<ICommandHandler<CreatePartyRole, PartyRoleView>, CreatePartyRoleHandler>();
        services.AddScoped<ICommandHandler<UpdatePartyRole, PartyRoleView>, UpdatePartyRoleHandler>();
        services.AddScoped<ICommandHandler<BlockPartyRole, PartyRoleView>, BlockPartyRoleHandler>();
        services.AddScoped<ICommandHandler<UnblockPartyRole, PartyRoleView>, UnblockPartyRoleHandler>();
        services.AddScoped<ICommandHandler<DeactivatePartyRole, PartyRoleView>, DeactivatePartyRoleHandler>();
        services.AddScoped<ICommandHandler<ReactivatePartyRole, PartyRoleView>, ReactivatePartyRoleHandler>();
        services.AddSingleton<ICommandValidator<CreatePartyRole>, CreatePartyRoleValidator>();
        services.AddSingleton<ICommandValidator<UpdatePartyRole>, UpdatePartyRoleValidator>();
        services.AddSingleton<ICommandValidator<BlockPartyRole>, BlockPartyRoleValidator>();
        services.AddSingleton(new UniqueConstraintRule(PartyRoles.UniqueKey, OrganisationErrors.RuleUnique, PartyRoles.Duplicate, "The party already has this role in the company."));
        services.AddSingleton<PartyRoleScopeResolver>();
        services.AddSingleton<IScopeResolver<UpdatePartyRole>>(provider => provider.GetRequiredService<PartyRoleScopeResolver>());
        services.AddSingleton<IScopeResolver<BlockPartyRole>>(provider => provider.GetRequiredService<PartyRoleScopeResolver>());
        services.AddSingleton<IScopeResolver<UnblockPartyRole>>(provider => provider.GetRequiredService<PartyRoleScopeResolver>());
        services.AddSingleton<IScopeResolver<DeactivatePartyRole>>(provider => provider.GetRequiredService<PartyRoleScopeResolver>());
        services.AddSingleton<IScopeResolver<ReactivatePartyRole>>(provider => provider.GetRequiredService<PartyRoleScopeResolver>());
        services.AddScoped<IQueryHandler<GetPartyRole, PartyRoleView>, GetPartyRoleHandler>();
        services.AddScoped<IQueryHandler<ListPartyRoles, IReadOnlyList<PartyRoleView>>, ListPartyRolesHandler>();
        // Milestone 2 step 6: the fiscal year and period seams (docs/development/test-seams.md); the integration tests register theirs first.
        services.TryAddSingleton<IFiscalYearSeam, NoFiscalYearSeam>();
        services.TryAddSingleton<IFiscalPeriodSeam, NoFiscalPeriodSeam>();
        // Milestone 2 step 6 (P6-1, P6-5, P6-9, P6-10): the fiscal year and period commands and reads.
        services.AddFiscalYearCommands();
        services.AddFiscalPeriodCommands();
        // Milestone 2 step 14 (D-80, P14-8): the latest invariant check run.
        services.AddScoped<IQueryHandler<GetLatestInvariantRun, InvariantRunView>, GetLatestInvariantRunHandler>();
        return services;
    }
}
