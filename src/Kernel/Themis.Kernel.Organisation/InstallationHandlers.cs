using System.Globalization;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Identity;
using Themis.Kernel.Contracts.Messaging;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Organisation;

/// <summary>The codes of the operator commands on the installation (milestone 2 step 13; D-78).</summary>
internal static class InstallationErrors
{
    public const string InstallationExists = "installation_exists";
    public const string InstallationRequired = "installation_required";
    public const string ChartRequired = "chart_of_accounts_required";
    public const string CompanyRequired = "company_required";
    public const string AdministratorRequired = "administrator_required";
    public const string ChartCodeMismatch = "chart_of_accounts_code_mismatch";
}

/// <summary>The payload of the INSTALLATION events (D-78): the installation with who ran the operator command and why. Schema version 1.</summary>
internal sealed record InstallationEventPayload(Guid Id, Code Code, string Name, string DefaultLocale, InstallationStatus Status, long Version, string OperatorName, string Reason)
{
    public static InstallationEventPayload From(InstallationView i, string operatorName, string reason) => new(i.Id, i.Code, i.Name, i.DefaultLocale, i.Status, i.Version, operatorName, reason);
}

/// <summary>Raw SQL of the operator commands on the one Installation row, as themis_kernel (R-DB-01).</summary>
internal static class InstallationStore
{
    public static async Task<bool> ExistsAsync(IUnitOfWork unitOfWork, CancellationToken cancellationToken) =>
        await unitOfWork.ScalarAsync(DatabaseRole.Kernel, "SELECT EXISTS (SELECT 1 FROM kernel.installation)", null, cancellationToken) is true;

    public static Task InsertAsync(IUnitOfWork unitOfWork, InstallationView installation, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            "INSERT INTO kernel.installation (id, code, name, status, default_locale, created_at, created_by, updated_at, updated_by, version) VALUES (@id, @code, @name, @status, @locale, @now, @by, @now, @by, @version)",
            new Dictionary<string, object?>
            {
                ["id"] = installation.Id,
                ["code"] = installation.Code.Value,
                ["name"] = installation.Name,
                ["status"] = installation.Status.ToString(),
                ["locale"] = installation.DefaultLocale,
                ["now"] = now,
                ["by"] = by.Value,
                ["version"] = installation.Version,
            },
            cancellationToken);

    /// <summary>
    /// Lock class 1 (R-LED-08): moves the one installation from one status to the other, or finds none in it. The status in the
    /// WHERE clause is read again once the row lock is held, so of two operators asking for the same change one is refused.
    /// </summary>
    public static async Task<InstallationView?> MoveAsync(IUnitOfWork unitOfWork, InstallationStatus from, InstallationStatus to, DateTimeOffset now, UserId by, CancellationToken cancellationToken)
    {
        IReadOnlyList<InstallationView> rows = await unitOfWork.QueryAsync(DatabaseRole.Kernel,
            "UPDATE kernel.installation SET status = @to, updated_at = @now, updated_by = @by, version = version + 1 WHERE status = @from RETURNING id, code, name, default_locale, status, version",
            new Dictionary<string, object?> { ["from"] = from.ToString(), ["to"] = to.ToString(), ["now"] = now, ["by"] = by.Value },
            reader => new InstallationView(reader.GetGuid(0), Code.From(reader.GetString(1)), reader.GetString(2), reader.GetString(3), Enum.Parse<InstallationStatus>(reader.GetString(4)), reader.GetInt64(5)),
            cancellationToken);
        return rows.Count == 0 ? null : rows[0];
    }
}

/// <summary>
/// INSTALLATION.BOOTSTRAP (milestone 2 step 13; D-78, P13-2). Lock class 0 and then class 0b first (R-LED-08), since the company's
/// party and the administrator's assignment need them; the check for an Installation row reads after them, so two operators
/// cannot both pass it, and the unique index ux_installation_single is the backstop (RR-45). Then, in this order: the
/// Installation row, whose default locale the company's party takes; the chart and the company through the handlers of their
/// own commands; the administrator through USER.CREATE's handler; and the identity part through
/// <see cref="IInstallationIdentity"/>. Those handlers record their own audit and outbox events in this command's context.
/// </summary>
internal sealed class BootstrapInstallationHandler : ICommandHandler<BootstrapInstallation, BootstrapResult>
{
    private readonly ICommandHandler<CreateChartOfAccounts, ChartOfAccountsView> _charts;
    private readonly ICommandHandler<CreateCompany, CompanyInfo> _companies;
    private readonly ICommandHandler<CreateUser, UserView> _users;
    private readonly IInstallationIdentity _identity;

    public BootstrapInstallationHandler(
        ICommandHandler<CreateChartOfAccounts, ChartOfAccountsView> charts,
        ICommandHandler<CreateCompany, CompanyInfo> companies,
        ICommandHandler<CreateUser, UserView> users,
        IInstallationIdentity identity)
    {
        _charts = charts;
        _companies = companies;
        _users = users;
        _identity = identity;
    }

    public async Task<Result<BootstrapResult>> HandleAsync(BootstrapInstallation command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;
        await unitOfWork.LockPartyDuplicateCheckAsync(cancellationToken);
        await unitOfWork.LockAccessControlAsync(cancellationToken);

        // R-MD-05 (D-78): one installation per database.
        if (await InstallationStore.ExistsAsync(unitOfWork, cancellationToken))
        {
            return Error.Rule(OrganisationErrors.RuleUnique, InstallationErrors.InstallationExists, "The database already holds an installation; it is bootstrapped once.");
        }

        InstallationView installation = new(EntityId.New(), command.Installation.Code, command.Installation.Name.Trim(), command.Installation.DefaultLocale.Trim(), InstallationStatus.Active, Version: 1);
        await InstallationStore.InsertAsync(unitOfWork, installation, context.Now, context.Principal.UserId, cancellationToken);
        InstallationAudit.Record(context, "CREATE", installation, new Dictionary<string, FieldChange>(StringComparer.Ordinal)
        {
            ["code"] = new FieldChange(null, installation.Code.Value),
            ["name"] = new FieldChange(null, installation.Name),
            ["defaultLocale"] = new FieldChange(null, installation.DefaultLocale),
            ["status"] = new FieldChange(null, installation.Status.ToString()),
            ["version"] = new FieldChange(null, "1"),
        }, command);

        Result<ChartOfAccountsView> chart = await _charts.HandleAsync(BootstrapParts.Chart(command.ChartOfAccounts), context, cancellationToken);
        if (chart.IsFailure)
        {
            return Refused(chart, "chartOfAccounts");
        }

        Result<CompanyInfo> company = await _companies.HandleAsync(BootstrapParts.Company(command.Company, chart.Value.Id), context, cancellationToken);
        if (company.IsFailure)
        {
            return Refused(company, "company");
        }

        Result<UserView> administrator = await _users.HandleAsync(BootstrapParts.User(command.Administrator), context, cancellationToken);
        if (administrator.IsFailure)
        {
            return Refused(administrator, "administrator");
        }

        Result<RoleAssignmentView> assignment = await _identity.CreateAsync(context, administrator.Value.Id, company.Value.Id, cancellationToken);
        return assignment.IsFailure
            ? Result<BootstrapResult>.Failure(assignment.Errors)
            : new BootstrapResult(installation.Id, chart.Value.Id, company.Value.Id, administrator.Value.Id, assignment.Value.Id);
    }

    private static Result<BootstrapResult> Refused(Result part, string member) => Result<BootstrapResult>.Failure(part.Errors.Select(error => BootstrapParts.Within(error, member)));
}

/// <summary>The parts of a bootstrap file as the commands whose checks and code paths they take (P13-2).</summary>
internal static class BootstrapParts
{
    public static CreateChartOfAccounts Chart(BootstrapChartOfAccounts part) => new(part.Code, part.Name);

    public static CreateCompany Company(BootstrapCompany part, Guid chartOfAccountsId) => new(
        part.Code, part.LegalName, part.OrganisationNumber, part.CountryCode, part.BaseCurrency, part.TimeZone, part.FiscalYearStartMonth, chartOfAccountsId, part.TaxRoundingLevel, part.VatNumber, part.RoundingMode);

    public static CreateUser User(FirstAdministrator part) => new(part.ExternalSubject, part.DisplayName, IsServiceAccount: false, part.Email);

    /// <summary>The 400 of a part, with details.field as the path in the bootstrap file: legalName is company.legalName. Any other rejection stays as it is.</summary>
    public static Error Within(Error error, string member) =>
        error.Kind == ErrorKind.Validation && error.Details.TryGetValue("field", out string? field)
            ? Error.Validation(error.Code, error.Message, error.RuleId, new Dictionary<string, string>(error.Details, StringComparer.Ordinal) { ["field"] = $"{member}.{field}" })
            : error;
}

/// <summary>INSTALLATION.SUSPEND and INSTALLATION.RESUME (P13-3): the one status change, refused when the installation is already there (R-DOC-01).</summary>
internal sealed class InstallationStatusHandler : ICommandHandler<SuspendInstallation, InstallationView>, ICommandHandler<ResumeInstallation, InstallationView>
{
    public Task<Result<InstallationView>> HandleAsync(SuspendInstallation command, ICommandContext context, CancellationToken cancellationToken) =>
        MoveAsync(command, "SUSPEND", InstallationStatus.Active, InstallationStatus.Suspended, context, cancellationToken);

    public Task<Result<InstallationView>> HandleAsync(ResumeInstallation command, ICommandContext context, CancellationToken cancellationToken) =>
        MoveAsync(command, "RESUME", InstallationStatus.Suspended, InstallationStatus.Active, context, cancellationToken);

    private static async Task<Result<InstallationView>> MoveAsync(IOperatorCommand command, string verb, InstallationStatus from, InstallationStatus to, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        if (await InstallationStore.MoveAsync(context.UnitOfWork, from, to, context.Now, context.Principal.UserId, cancellationToken) is not { } installation)
        {
            return Error.Rule(OrganisationErrors.RuleGuard, OrganisationErrors.TransitionNotAllowed, $"INSTALLATION.{verb} is not allowed: the installation is {to} already.");
        }

        InstallationAudit.Record(context, verb, installation, new Dictionary<string, FieldChange>(StringComparer.Ordinal)
        {
            ["status"] = new FieldChange(from.ToString(), to.ToString()),
            ["version"] = new FieldChange((installation.Version - 1).ToString(CultureInfo.InvariantCulture), installation.Version.ToString(CultureInfo.InvariantCulture)),
        }, command);
        return installation;
    }
}

/// <summary>The audit event and the outbox event of an operator command on the installation (D-78): the system user is the actor, and both say who acted and why.</summary>
internal static class InstallationAudit
{
    public const string Entity = "Installation";
    public const string Type = "INSTALLATION";

    public static void Record(ICommandContext context, string verb, InstallationView installation, Dictionary<string, FieldChange> changes, IOperatorCommand command)
    {
        string operatorName = command.OperatorName!.Trim();
        string reason = command.Reason!.Trim();
        changes["operatorName"] = new FieldChange(null, operatorName);
        changes["reason"] = new FieldChange(null, reason);
        context.Audit.Record(Entity, installation.Id, changes);
        context.Outbox.Publish(EventNames.Generated(Type, verb), EventNames.DefaultSchemaVersion, Type, installation.Id, companyId: null, InstallationEventPayload.From(installation, operatorName, reason));
    }
}

/// <summary>
/// Shape checks of INSTALLATION.BOOTSTRAP (RR-51; P13-2): the operator fields, the four parts, and in each part the checks of
/// the command it stands for, under that command's codes, with details.field as the path in the file.
/// </summary>
internal sealed class BootstrapInstallationValidator : ICommandValidator<BootstrapInstallation>
{
    /// <summary>The longest default locale the column holds.</summary>
    public const int LocaleMaxLength = 35;

    private readonly ICommandValidator<CreateChartOfAccounts> _charts;
    private readonly ICommandValidator<CreateCompany> _companies;
    private readonly ICommandValidator<CreateUser> _users;

    public BootstrapInstallationValidator(ICommandValidator<CreateChartOfAccounts> charts, ICommandValidator<CreateCompany> companies, ICommandValidator<CreateUser> users)
    {
        _charts = charts;
        _companies = companies;
        _users = users;
    }

    public IEnumerable<Error> Validate(BootstrapInstallation command)
    {
        ArgumentNullException.ThrowIfNull(command);
        List<Error> errors = [.. OperatorCommandValidation.Validate(command)];
        Part(errors, command.Installation, InstallationErrors.InstallationRequired, "installation", Installation);
        Part(errors, command.ChartOfAccounts, InstallationErrors.ChartRequired, "chartOfAccounts", chart => _charts.Validate(BootstrapParts.Chart(chart)));
        // The chart gets its id with the bootstrap, so any id stands for it here; the code the company names is checked below.
        Part(errors, command.Company, InstallationErrors.CompanyRequired, "company", company => _companies.Validate(BootstrapParts.Company(company, EntityId.New())));
        Part(errors, command.Administrator, InstallationErrors.AdministratorRequired, "administrator", administrator => _users.Validate(BootstrapParts.User(administrator)));
        if (command.Company is not null && command.ChartOfAccounts is not null && command.Company.ChartOfAccountsCode != command.ChartOfAccounts.Code)
        {
            errors.Add(Error.Validation(InstallationErrors.ChartCodeMismatch, "The company names the chart of accounts of this file by its code.", details: OrganisationValidation.Field("company.chartOfAccountsCode")));
        }

        return errors;
    }

    private static IEnumerable<Error> Installation(InstallationDetails installation)
    {
        if (OrganisationValidation.RequiredCode(installation.Code, "code", "An installation") is { } code)
        {
            yield return code;
        }

        foreach (Error error in OrganisationValidation.Name(installation.Name, "name", "The name")
            .Concat(OrganisationValidation.Name(installation.DefaultLocale, "default_locale", "The default locale", maxLength: LocaleMaxLength)))
        {
            yield return error;
        }
    }

    private static void Part<T>(List<Error> errors, T? part, string requiredCode, string member, Func<T, IEnumerable<Error>> validate)
        where T : class
    {
        if (part is null)
        {
            errors.Add(Error.Validation(requiredCode, $"The bootstrap file has no {member}.", details: OrganisationValidation.Field(member)));
            return;
        }

        errors.AddRange(validate(part).Select(error => BootstrapParts.Within(error, member)));
    }
}

/// <summary>The operator name and the reason of INSTALLATION.SUSPEND and INSTALLATION.RESUME (RR-51; D-78).</summary>
internal sealed class InstallationStatusValidator : ICommandValidator<SuspendInstallation>, ICommandValidator<ResumeInstallation>
{
    public IEnumerable<Error> Validate(SuspendInstallation command) => OperatorCommandValidation.Validate(command);

    public IEnumerable<Error> Validate(ResumeInstallation command) => OperatorCommandValidation.Validate(command);
}
