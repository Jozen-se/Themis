using System.Data.Common;
using System.Globalization;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.MasterData;
using Themis.Kernel.Contracts.Messaging;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.MasterData;

/// <summary>The codes, checks and audit fields of the payment terms commands (milestone 3 step 2, P32-2, D-86).</summary>
internal static class PaymentTermsRules
{
    public const string AggregateType = "PAYMENT_TERMS";
    public const string Entity = "PaymentTerms";
    public const string Duplicate = "payment_terms_duplicate";
    public const string NotFound = "payment_terms_not_found";
    public const string CodeFixed = "payment_terms_code_fixed";
    public const string CodeIndex = "ak_payment_terms_code";
    public const int NameMaxLength = 200;
    public const int MaxNetDays = 365;

    public static Dictionary<string, string> Field(string name) => new(StringComparer.Ordinal) { ["field"] = name };

    /// <summary>R-AUD-01: the fields that changed; new payment terms record every field.</summary>
    public static Dictionary<string, FieldChange> Changes(PaymentTermsView? before, PaymentTermsView after)
    {
        Dictionary<string, FieldChange> changes = new(StringComparer.Ordinal);
        Add(changes, "code", before?.Code.Value, after.Code.Value);
        Add(changes, "name", before?.Name, after.Name);
        Add(changes, "netDays", before?.NetDays.ToString(CultureInfo.InvariantCulture), after.NetDays.ToString(CultureInfo.InvariantCulture));
        Add(changes, "basis", before?.Basis.ToString(), after.Basis.ToString());
        Add(changes, "version", before?.Version.ToString(CultureInfo.InvariantCulture), after.Version.ToString(CultureInfo.InvariantCulture));
        return changes;
    }

    /// <summary>The checks PAYMENT_TERMS.CREATE and UPDATE share.</summary>
    public static IEnumerable<Error> Attributes(string? name, int? netDays, PaymentTermsBasis? basis)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            yield return Error.Validation("name_required", "Payment terms have a name.", details: Field("name"));
        }
        else if (name.Trim().Length > NameMaxLength)
        {
            yield return Error.Validation("name_too_long", $"A name holds at most {NameMaxLength} characters.", details: Field("name"));
        }

        if (netDays is null)
        {
            yield return Error.Validation("net_days_required", "Payment terms have a number of net days.", details: Field("netDays"));
        }
        else if (netDays is < 0 or > MaxNetDays)
        {
            yield return Error.Validation("net_days_out_of_range", $"Net days are 0 to {MaxNetDays}.", details: Field("netDays"));
        }

        if (basis is null)
        {
            yield return Error.Validation("basis_required", "The basis (DocumentDate or EndOfMonth) is required.", details: Field("basis"));
        }
    }

    private static void Add(Dictionary<string, FieldChange> changes, string field, string? before, string? after)
    {
        if (!string.Equals(before, after, StringComparison.Ordinal))
        {
            changes[field] = new FieldChange(before, after);
        }
    }
}

/// <summary>
/// PAYMENT_TERMS.CREATE (P32-2): the code is unique in the installation (R-MD-05, 422; the unique key ak_payment_terms_code
/// catches a race, RR-45). One audit event and one PAYMENT_TERMS_CREATED event with no company, an installation-scope aggregate (D-50).
/// </summary>
internal sealed class CreatePaymentTermsHandler : ICommandHandler<CreatePaymentTerms, PaymentTermsView>
{
    private readonly IItemCreateSeam _seam;

    public CreatePaymentTermsHandler(IItemCreateSeam seam)
    {
        _seam = seam;
    }

    public async Task<Result<PaymentTermsView>> HandleAsync(CreatePaymentTerms command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;

        // R-MD-05: two creates racing past this check meet ak_payment_terms_code (RR-45).
        if (await PaymentTermsStore.CodeExistsAsync(unitOfWork, command.Code, cancellationToken))
        {
            return Error.Rule("R-MD-05", PaymentTermsRules.Duplicate, $"Payment terms {command.Code} already exist.");
        }

        await _seam.AfterDuplicateCheckAsync(command.Code, cancellationToken);

        PaymentTermsView terms = new(EntityId.New(), command.Code, command.Name.Trim(), command.NetDays!.Value, command.Basis!.Value, Version: 1);
        await PaymentTermsStore.InsertAsync(unitOfWork, terms, context.Now, context.Principal.UserId, cancellationToken);
        context.Audit.Record(PaymentTermsRules.Entity, terms.Id, PaymentTermsRules.Changes(null, terms));
        context.Outbox.Publish(EventNames.Generated(PaymentTermsRules.AggregateType, "CREATE"), EventNames.DefaultSchemaVersion, PaymentTermsRules.AggregateType, terms.Id, companyId: null, terms);
        return terms;
    }
}

/// <summary>PAYMENT_TERMS.UPDATE (P32-2): name, net days and basis by the versioned update of the row (R-API-02, lock class 1).</summary>
internal sealed class UpdatePaymentTermsHandler : ICommandHandler<UpdatePaymentTerms, PaymentTermsView>
{
    public async Task<Result<PaymentTermsView>> HandleAsync(UpdatePaymentTerms command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;
        PaymentTermsView? before = await PaymentTermsStore.FindAsync(unitOfWork, command.Id, cancellationToken);
        if (before is null)
        {
            return Error.NotFound(PaymentTermsRules.NotFound, $"Payment terms {command.Id} do not exist.");
        }

        if (before.Version != command.ExpectedVersion)
        {
            return Error.PreconditionFailed("version_stale", $"Payment terms {command.Id} are at version {before.Version}, not {command.ExpectedVersion}.");
        }

        PaymentTermsView after = before with { Name = command.Name.Trim(), NetDays = command.NetDays!.Value, Basis = command.Basis!.Value, Version = before.Version + 1 };
        if (await PaymentTermsStore.UpdateAsync(unitOfWork, after, command.ExpectedVersion, context.Now, context.Principal.UserId, cancellationToken) != 1)
        {
            return Error.PreconditionFailed("version_stale", $"Payment terms {command.Id} changed since version {command.ExpectedVersion} was read.");
        }

        context.Audit.Record(PaymentTermsRules.Entity, after.Id, PaymentTermsRules.Changes(before, after));
        context.Outbox.Publish(EventNames.Generated(PaymentTermsRules.AggregateType, "UPDATE"), EventNames.DefaultSchemaVersion, PaymentTermsRules.AggregateType, after.Id, companyId: null, after);
        return after;
    }
}

/// <summary>Shape checks before the transaction (RR-51, R-API-05).</summary>
internal sealed class CreatePaymentTermsValidator : ICommandValidator<CreatePaymentTerms>
{
    public IEnumerable<Error> Validate(CreatePaymentTerms command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.Code.Value is null)
        {
            yield return Error.Validation("code_required", "Payment terms have a code.", details: PaymentTermsRules.Field("code"));
        }

        foreach (Error error in PaymentTermsRules.Attributes(command.Name, command.NetDays, command.Basis))
        {
            yield return error;
        }
    }
}

/// <summary>P32-2: the code is fixed from creation, so a request carrying one is invalid input (400, payment_terms_code_fixed).</summary>
internal sealed class UpdatePaymentTermsValidator : ICommandValidator<UpdatePaymentTerms>
{
    public IEnumerable<Error> Validate(UpdatePaymentTerms command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.Code is not null)
        {
            yield return Error.Validation(PaymentTermsRules.CodeFixed, "The code of payment terms never changes; PAYMENT_TERMS.UPDATE takes no code.", details: PaymentTermsRules.Field("code"));
        }

        foreach (Error error in PaymentTermsRules.Attributes(command.Name, command.NetDays, command.Basis))
        {
            yield return error;
        }
    }
}

/// <summary>GET one row (PAYMENT_TERMS.READ): 404 when it does not exist.</summary>
internal sealed class GetPaymentTermsHandler : IQueryHandler<GetPaymentTerms, PaymentTermsView>
{
    public async Task<Result<PaymentTermsView>> HandleAsync(GetPaymentTerms query, IQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(context);
        PaymentTermsView? terms = await PaymentTermsStore.FindAsync(context.UnitOfWork, query.Id, cancellationToken);
        return terms is null ? Error.NotFound(PaymentTermsRules.NotFound, $"Payment terms {query.Id} do not exist.") : terms;
    }
}

/// <summary>GET every row (PAYMENT_TERMS.READ), ordered by code, at most OrganisationRoutes.ListLimit rows.</summary>
internal sealed class ListPaymentTermsHandler : IQueryHandler<ListPaymentTerms, IReadOnlyList<PaymentTermsView>>
{
    public async Task<Result<IReadOnlyList<PaymentTermsView>>> HandleAsync(ListPaymentTerms query, IQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(context);
        return Result<IReadOnlyList<PaymentTermsView>>.Success(await PaymentTermsStore.ListAsync(context.UnitOfWork, OrganisationRoutes.ListLimit, cancellationToken));
    }
}

/// <summary>Raw SQL on the command's unit of work as themis_kernel (R-DB-01). Nothing here deletes a row (R-MD-03).</summary>
internal static class PaymentTermsStore
{
    private const string Columns = "id, code, name, net_days, basis, version";

    public static async Task<bool> CodeExistsAsync(IUnitOfWork unitOfWork, Code code, CancellationToken cancellationToken) =>
        await unitOfWork.ScalarAsync(DatabaseRole.Kernel, "SELECT count(*) FROM kernel.payment_terms WHERE code = @code", new Dictionary<string, object?> { ["code"] = code.Value }, cancellationToken) is long count && count > 0;

    public static async Task<PaymentTermsView?> FindAsync(IUnitOfWork unitOfWork, Guid id, CancellationToken cancellationToken)
    {
        IReadOnlyList<PaymentTermsView> rows = await unitOfWork.QueryAsync(DatabaseRole.Kernel, $"SELECT {Columns} FROM kernel.payment_terms WHERE id = @id",
            new Dictionary<string, object?> { ["id"] = id }, Read, cancellationToken);
        return rows.Count == 0 ? null : rows[0];
    }

    public static Task<IReadOnlyList<PaymentTermsView>> ListAsync(IUnitOfWork unitOfWork, int limit, CancellationToken cancellationToken) =>
        unitOfWork.QueryAsync(DatabaseRole.Kernel, $"SELECT {Columns} FROM kernel.payment_terms ORDER BY code LIMIT @limit",
            new Dictionary<string, object?> { ["limit"] = limit }, Read, cancellationToken);

    public static Task InsertAsync(IUnitOfWork unitOfWork, PaymentTermsView terms, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            "INSERT INTO kernel.payment_terms (id, code, name, net_days, basis, created_at, created_by, updated_at, updated_by, version) VALUES (@id, @code, @name, @netDays, @basis, @now, @by, @now, @by, @version)",
            new Dictionary<string, object?> { ["id"] = terms.Id, ["code"] = terms.Code.Value, ["name"] = terms.Name, ["netDays"] = terms.NetDays, ["basis"] = terms.Basis.ToString(), ["now"] = now, ["by"] = by.Value, ["version"] = terms.Version },
            cancellationToken);

    /// <summary>Lock class 1 (R-LED-08): the versioned update; 0 rows means the version is stale (R-API-02).</summary>
    public static Task<int> UpdateAsync(IUnitOfWork unitOfWork, PaymentTermsView terms, long expectedVersion, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            "UPDATE kernel.payment_terms SET name = @name, net_days = @netDays, basis = @basis, updated_at = @now, updated_by = @by, version = @version WHERE id = @id AND version = @expected",
            new Dictionary<string, object?> { ["id"] = terms.Id, ["name"] = terms.Name, ["netDays"] = terms.NetDays, ["basis"] = terms.Basis.ToString(), ["now"] = now, ["by"] = by.Value, ["version"] = terms.Version, ["expected"] = expectedVersion },
            cancellationToken);

    private static PaymentTermsView Read(DbDataReader reader) =>
        new(reader.GetGuid(0), Code.From(reader.GetString(1)), reader.GetString(2), reader.GetInt32(3), Enum.Parse<PaymentTermsBasis>(reader.GetString(4)), reader.GetInt64(5));
}
