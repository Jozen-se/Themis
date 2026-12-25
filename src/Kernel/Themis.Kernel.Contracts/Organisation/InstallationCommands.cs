using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Contracts.Organisation;

/// <summary>The installation of a bootstrap file: its code, its name and the locale new parties get (P13-2).</summary>
public sealed record InstallationDetails(Code Code, string Name, string DefaultLocale);

/// <summary>The first chart of accounts header of a bootstrap file, by the checks of CHART_OF_ACCOUNTS.CREATE.</summary>
public sealed record BootstrapChartOfAccounts(Code Code, string Name);

/// <summary>
/// The first company of a bootstrap file: the members of COMPANY.CREATE, naming the chart by its code. It always gets a new
/// party of its own (D-64), since no party exists yet, so the party link and the duplicate override have no place here.
/// </summary>
public sealed record BootstrapCompany(
    Code Code,
    string LegalName,
    string OrganisationNumber,
    CountryCode CountryCode,
    CurrencyCode BaseCurrency,
    string TimeZone,
    int? FiscalYearStartMonth,
    Code ChartOfAccountsCode,
    TaxRoundingLevel? TaxRoundingLevel,
    string? VatNumber = null,
    RoundingMode? RoundingMode = null);

/// <summary>The first administrator of an installation (P13-2), by the checks of USER.CREATE: the subject the identity provider issues, the display name and an optional email.</summary>
public sealed record FirstAdministrator(string ExternalSubject, string DisplayName, string? Email = null);

/// <summary>
/// INSTALLATION.BOOTSTRAP (milestone 2 step 13; D-78, P13-2): an operator command that sets an empty installation up in one
/// transaction: the Installation row (Active), the first chart of accounts header and the first company with its own party
/// by the code paths and checks of their commands, the first administrator, the five owner roles, the five master data
/// domains and the administrator's assignment of ACCESS_ADMINISTRATOR in the company. Refused when an Installation row
/// exists (R-MD-05, installation_exists; the database holds at most one). It takes lock class 0 and then class 0b before it
/// writes (R-LED-08). Its other refusals are those of the commands whose checks it runs, under their own codes. One audit
/// event and one outbox event per row; the operator name and the reason are in those of the Installation row.
/// </summary>
[CommandRules("D-64", "D-78", "R-LED-08", "R-MD-05", "R-SEC-02", "RR-45")]
[CommandAudits("Installation", "ChartOfAccounts", "Party", "Company", "User", "Role", "MasterDataDomain", "RoleAssignment")]
[CommandEvents("INSTALLATION_CREATED", "CHART_OF_ACCOUNTS_CREATED", "PARTY_CREATED", "COMPANY_CREATED", "USER_CREATED", "ROLE_CREATED", "MASTER_DATA_DOMAIN_CREATED", "ROLE_ASSIGNMENT_ASSIGNED")]
[CommandErrors("operator_name_required", "operator_name_too_long", "reason_required", "reason_too_long", "installation_required", "chart_of_accounts_required", "company_required", "administrator_required", "code_required", "name_required", "name_too_long", "default_locale_required", "default_locale_too_long", "chart_of_accounts_code_mismatch", "installation_exists")]
[Command("INSTALLATION.BOOTSTRAP")]
[OperatorCommand(RunsBeforeBootstrap = true, RunsWhileSuspended = true)]
[ScopeKinds(ScopeKind.Installation)]
public sealed record BootstrapInstallation(
    InstallationDetails Installation,
    BootstrapChartOfAccounts ChartOfAccounts,
    BootstrapCompany Company,
    FirstAdministrator Administrator,
    string? OperatorName,
    string? Reason) : ICommand<BootstrapResult>, IScopedRequest, IOperatorCommand
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>What the bootstrap created, by id, for the operator.</summary>
public sealed record BootstrapResult(Guid InstallationId, Guid ChartOfAccountsId, Guid CompanyId, Guid AdministratorUserId, Guid RoleAssignmentId);

/// <summary>
/// INSTALLATION.SUSPEND (P13-3): an operator command, Active to Suspended; every other command but RESUME and BOOTSTRAP is
/// then answered 503 installation_suspended, while queries keep working. Refused when already Suspended (R-DOC-01).
/// </summary>
[CommandRules("D-78", "R-DOC-01")]
[CommandAudits("Installation")]
[CommandEvents("INSTALLATION_SUSPENDED")]
[CommandErrors("operator_name_required", "operator_name_too_long", "reason_required", "reason_too_long", "transition_not_allowed")]
[Command("INSTALLATION.SUSPEND")]
[OperatorCommand(RunsWhileSuspended = true)]
[ScopeKinds(ScopeKind.Installation)]
public sealed record SuspendInstallation(string? OperatorName, string? Reason) : ICommand<InstallationView>, IScopedRequest, IOperatorCommand
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>INSTALLATION.RESUME (P13-3): an operator command, Suspended to Active. Refused when already Active (R-DOC-01).</summary>
[CommandRules("D-78", "R-DOC-01")]
[CommandAudits("Installation")]
[CommandEvents("INSTALLATION_RESUMED")]
[CommandErrors("operator_name_required", "operator_name_too_long", "reason_required", "reason_too_long", "transition_not_allowed")]
[Command("INSTALLATION.RESUME")]
[OperatorCommand(RunsWhileSuspended = true)]
[ScopeKinds(ScopeKind.Installation)]
public sealed record ResumeInstallation(string? OperatorName, string? Reason) : ICommand<InstallationView>, IScopedRequest, IOperatorCommand
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>The installation as SUSPEND and RESUME return it.</summary>
public sealed record InstallationView(Guid Id, Code Code, string Name, string DefaultLocale, InstallationStatus Status, long Version) : IVersionedResult;
