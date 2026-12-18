using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Messaging;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Documents;

/// <summary>The registrations of the number series commands and reads (milestone 2 step 6; P6-2, P6-6, P6-13).</summary>
internal static class NumberSeriesCommandServices
{
    public static IServiceCollection AddNumberSeriesCommands(this IServiceCollection services)
    {
        services.AddScoped<ICommandHandler<CreateNumberSeries, NumberSeriesView>, CreateNumberSeriesHandler>();
        services.AddScoped<ICommandHandler<UpdateNumberSeries, NumberSeriesView>, UpdateNumberSeriesHandler>();
        services.AddScoped<ICommandHandler<UpdateInstallationNumberSeries, NumberSeriesView>, UpdateInstallationNumberSeriesHandler>();
        services.AddSingleton<ICommandValidator<CreateNumberSeries>, CreateNumberSeriesValidator>();
        services.AddSingleton<ICommandValidator<UpdateNumberSeries>, UpdateNumberSeriesValidator>();
        services.AddSingleton<ICommandValidator<UpdateInstallationNumberSeries>, UpdateInstallationNumberSeriesValidator>();
        // Build Brief, Authorisation: a command or read on an existing company series takes its scope from the series' company.
        services.AddSingleton<NumberSeriesScopeResolver>();
        services.AddSingleton<IScopeResolver<UpdateNumberSeries>>(provider => provider.GetRequiredService<NumberSeriesScopeResolver>());
        services.AddSingleton<IScopeResolver<GetNumberSeries>>(provider => provider.GetRequiredService<NumberSeriesScopeResolver>());
        services.AddScoped<IQueryHandler<GetNumberSeries, NumberSeriesView>, GetNumberSeriesHandler>();
        services.AddScoped<IQueryHandler<ListNumberSeries, IReadOnlyList<NumberSeriesView>>, ListNumberSeriesHandler>();
        services.AddScoped<IQueryHandler<GetInstallationNumberSeries, NumberSeriesView>, GetInstallationNumberSeriesHandler>();
        services.AddScoped<IQueryHandler<ListInstallationNumberSeries, IReadOnlyList<NumberSeriesView>>, ListInstallationNumberSeriesHandler>();
        // R-MD-05 (P6-6, RR-45): a second series of the company and type that only the unique index finds is the same 422 as the pre-check.
        services.AddSingleton(new UniqueConstraintRule(NumberSeriesRules.UniqueIndex, "R-MD-05", NumberSeriesRules.Exists, "The company already has a number series of this document type."));
        return services;
    }
}

/// <summary>The codes, names and audit fields shared by the number series commands (milestone 2 step 6; P6-6, P6-11).</summary>
internal static class NumberSeriesRules
{
    public const string AggregateType = "NUMBER_SERIES";
    public const string Entity = "NumberSeries";
    public const string NotFound = "number_series_not_found";
    public const string VersionStale = "version_stale";
    public const string Exists = "number_series_exists";
    public const string FieldFixed = "number_series_field_fixed";
    public const string FormatFixed = "number_series_format_fixed";
    public const string PrefixTooLong = "prefix_too_long";
    public const string PaddingOutOfRange = "padding_out_of_range";
    public const string PaddingRequired = "padding_required";
    public const string TemplateInvalid = "prefix_template_invalid";
    public const string TemplateNotAllowed = "prefix_template_not_allowed";
    public const string TemplateRequired = "prefix_template_required";
    public const string FormatTooLong = "number_format_too_long";
    public const string StartNumberOutOfRange = "start_number_out_of_range";
    public const string PrefixTaken = "number_series_prefix_taken";
    public const string UniqueIndex = "ux_number_series_company_type_year";

    public static Dictionary<string, string> Field(string name) => new(StringComparer.Ordinal) { ["field"] = name };

    /// <summary>An empty prefix is no prefix, as the column stores it.</summary>
    public static string? Normalise(string? prefix) => string.IsNullOrEmpty(prefix) ? null : prefix;

    /// <summary>The changed fields of a series' audit event (R-AUD-01): every field from its value before (nothing on create) to its value after.</summary>
    public static IReadOnlyDictionary<string, FieldChange> Changes(NumberSeriesView? before, NumberSeriesView after)
    {
        Dictionary<string, FieldChange> changes = new(StringComparer.Ordinal);
        Add("companyId", before?.CompanyId?.ToString(), after.CompanyId?.ToString());
        Add("documentType", before?.DocumentType, after.DocumentType);
        Add("scope", before?.SeriesScope.ToString(), after.SeriesScope.ToString());
        Add("fiscalYearId", before?.FiscalYearId?.ToString(), after.FiscalYearId?.ToString());
        Add("prefix", before?.Prefix, after.Prefix);
        Add("prefixTemplate", before?.PrefixTemplate, after.PrefixTemplate);
        Add("padding", before?.Padding.ToString(CultureInfo.InvariantCulture), after.Padding.ToString(CultureInfo.InvariantCulture));
        Add("nextNumber", before?.NextNumber.ToString(CultureInfo.InvariantCulture), after.NextNumber.ToString(CultureInfo.InvariantCulture));
        Add("gapless", before?.Gapless.ToString(), after.Gapless.ToString());
        return changes;

        void Add(string name, string? from, string? to)
        {
            if (before is null || !string.Equals(from, to, StringComparison.Ordinal))
            {
                changes[name] = new FieldChange(from, to);
            }
        }
    }

    /// <summary>The prefix and padding shape checks shared by every number series command (Specification, NumberSeries): at most 40 characters, padding 0 to 18 (E3).</summary>
    public static IEnumerable<Error> FormatShape(string? prefix, int padding)
    {
        if (prefix is { Length: > NumberSeriesPrefix.MaxPrefixLength })
        {
            yield return Error.Validation(PrefixTooLong, $"A prefix holds at most {NumberSeriesPrefix.MaxPrefixLength} characters; this one has {prefix.Length}.", details: Field("prefix"));
        }

        if (padding is < 0 or > NumberFormat.MaxPadding)
        {
            yield return Error.Validation(PaddingOutOfRange, $"The padding is 0 to {NumberFormat.MaxPadding}; {padding} is outside it.", details: Field("padding"));
        }
    }

    /// <summary>
    /// D1 (owner 2026-12-18): the expanded prefix plus the wider of the padding and the counter's 19 digits holds at most 40 characters,
    /// the width of every number column, so no number the format gives can exceed it; otherwise 400 number_format_too_long.
    /// </summary>
    public static Error? FormatLength(string? expandedPrefix, int padding, string field) =>
        NumberSeriesPrefix.Fits(expandedPrefix, padding)
            ? null
            : Error.Validation(FormatTooLong, $"A number is the prefix ({expandedPrefix?.Length ?? 0} characters) and a counter of up to {NumberSeriesPrefix.MaxCounterDigits} digits padded to {padding}; together they exceed the {NumberSeriesPrefix.MaxNumberLength} characters a number column holds (D1).", details: Field(field));

    /// <summary>The template shape (Specification, NumberSeries; D3): {fiscal_year} exactly once, and a last character that is a literal non-digit.</summary>
    public static Error TemplateInvalidError(string field) =>
        Error.Validation(TemplateInvalid, $"A prefix template contains {NumberSeriesPrefix.FiscalYearToken} exactly once and ends with a character that is not a digit (D3).", details: Field(field));

    /// <summary>P6-6: scope, document type, the gapless flag and next_number never change by command; a request carrying any of them is invalid input, naming them.</summary>
    public static Error? FixedFields(string? documentType, NumberSeriesScope? scope, bool? gapless, long? nextNumber)
    {
        List<string> named = [];
        if (documentType is not null)
        {
            named.Add("documentType");
        }

        if (scope is not null)
        {
            named.Add("seriesScope");
        }

        if (gapless is not null)
        {
            named.Add("gapless");
        }

        if (nextNumber is not null)
        {
            named.Add("nextNumber");
        }

        return named.Count == 0
            ? null
            : Error.Validation(FieldFixed, $"A number series' document type, scope, gapless flag and next number never change by command; the request carries {string.Join(", ", named)} (P6-6).", details: Field(string.Join(",", named)));
    }

    /// <summary>
    /// Loads a series for an update and checks its version (R-API-02): a missing series, or one on the other level (a company series
    /// for INSTALLATION_NUMBER_SERIES.UPDATE, an installation-level one for NUMBER_SERIES.UPDATE), is 404.
    /// </summary>
    public static async Task<Result<StoredNumberSeries>> LoadAsync(IUnitOfWork unitOfWork, Guid id, long expectedVersion, bool installation, CancellationToken cancellationToken)
    {
        StoredNumberSeries? series = await NumberSeriesStore.FindAsync(unitOfWork, id, cancellationToken);
        if (series is null || (series.View.CompanyId is null) != installation)
        {
            return Error.NotFound(NotFound, installation ? $"Installation-level number series {id} does not exist." : $"Company number series {id} does not exist.");
        }

        if (series.View.Version != expectedVersion)
        {
            return Error.PreconditionFailed(VersionStale, $"Number series {id} is at version {series.View.Version}, not {expectedVersion}.");
        }

        return series;
    }

    /// <summary>
    /// The versioned update of the series row (R-API-02): for a company series lock class Last after the company row (R-LED-08,
    /// P6-2), for an installation-level series its only lock. 0 rows means another change committed since the version was read.
    /// </summary>
    public static async Task<Error?> LockVersionAsync(StoredNumberSeries series, long expectedVersion, ICommandContext context, CancellationToken cancellationToken) =>
        await NumberSeriesStore.LockVersionAsync(context.UnitOfWork, series.View.Id, expectedVersion, context.Now, context.Principal.UserId, cancellationToken) == 1
            ? null
            : Error.PreconditionFailed(VersionStale, $"Number series {series.View.Id} changed since version {expectedVersion} was read.");

    /// <summary>
    /// R-DOC-01 (P6-6): a gapless series keeps its prefix and padding once next_number is above 1, so I-09 can still parse every
    /// number it gave; other series may change them at any time. Checked on the row the versioned update locked.
    /// </summary>
    public static Error? FormatFrozen(NumberSeriesView series, string? prefix, int padding) =>
        series.Gapless && series.NextNumber > 1 && (!string.Equals(series.Prefix, prefix, StringComparison.Ordinal) || series.Padding != padding)
            ? Error.Rule("R-DOC-01", FormatFixed, $"Number series {series.Id} is gapless and has given numbers up to {series.NextNumber - 1}; its prefix and padding are fixed (P6-6).")
            : null;

    /// <summary>Applies the new format, writes the audit event and NUMBER_SERIES_UPDATED with the view (R-AUD-01, D-44, P6-11), one each for the one changed row.</summary>
    public static async Task<NumberSeriesView> ApplyAsync(NumberSeriesView before, string? prefix, int padding, string? prefixTemplate, ICommandContext context, CancellationToken cancellationToken)
    {
        await NumberSeriesStore.SetFormatAsync(context.UnitOfWork, before.Id, prefix, padding, prefixTemplate, cancellationToken);
        NumberSeriesView after = before with { Prefix = prefix, Padding = padding, PrefixTemplate = prefixTemplate, Version = before.Version + 1 };
        context.Audit.Record(Entity, after.Id, Changes(before, after));
        context.Outbox.Publish(EventNames.Generated(AggregateType, "UPDATE"), EventNames.DefaultSchemaVersion, AggregateType, after.Id, after.CompanyId, after);
        return after;
    }
}

/// <summary>
/// NUMBER_SERIES.CREATE (milestone 2 step 6 brief, Build item 2; P6-6, P6-13): lock class 1b, the company row FOR UPDATE, then
/// the duplicate pre-check in its own statement (422 under R-MD-05, number_series_exists; the unique index maps a race to the
/// same answer, RR-45), then the insert of a Continuous series whose gapless flag comes from the document type and whose
/// next_number is the start number (R-DOC-07). One audit event and NUMBER_SERIES_CREATED (P6-11).
/// </summary>
internal sealed class CreateNumberSeriesHandler : ICommandHandler<CreateNumberSeries, NumberSeriesView>
{
    private readonly INumberSeriesCommandSeam _seam;

    public CreateNumberSeriesHandler(INumberSeriesCommandSeam seam)
    {
        _seam = seam;
    }

    public async Task<Result<NumberSeriesView>> HandleAsync(CreateNumberSeries command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;
        DocumentTypeDefinition type = DocumentTypes.Get(command.DocumentType);

        // Lock class 1b (R-LED-08, P6-1, P6-13): the company row FOR UPDATE before anything of the company's series is read.
        if (!await NumberSeriesStore.LockCompanyForUpdateAsync(unitOfWork, command.CompanyId, cancellationToken))
        {
            return Error.Validation("company_unknown", $"Company {command.CompanyId} does not exist.", details: NumberSeriesRules.Field("companyId"));
        }

        // R-MD-05 (P6-6): until Gate D2 one series per company and document type; read after the company row lock.
        if (await NumberSeriesStore.ExistsAsync(unitOfWork, command.CompanyId, type.Code, cancellationToken))
        {
            return Error.Rule("R-MD-05", NumberSeriesRules.Exists, $"Company {command.CompanyId} already has a {type.Code} number series.", NumberSeriesRules.Field("documentType"));
        }

        await _seam.AfterLocksAsync("CREATE", command.CompanyId, cancellationToken);

        // R-DOC-07 (P6-6): the gapless flag is copied from the document type, never chosen by the caller.
        NumberSeriesView created = new(EntityId.New(), command.CompanyId, type.Code, NumberSeriesScope.Continuous, FiscalYearId: null, NumberSeriesRules.Normalise(command.Prefix),
            PrefixTemplate: null, command.Padding!.Value, command.StartNumber, type.Gapless, Version: 1);
        await NumberSeriesStore.InsertAsync(unitOfWork, created, type.Gapless, context.Now, context.Principal.UserId, cancellationToken);
        context.Audit.Record(NumberSeriesRules.Entity, created.Id, NumberSeriesRules.Changes(null, created));
        context.Outbox.Publish(EventNames.Generated(NumberSeriesRules.AggregateType, "CREATE"), EventNames.DefaultSchemaVersion, NumberSeriesRules.AggregateType, created.Id, created.CompanyId, created);
        return created;
    }
}

/// <summary>
/// NUMBER_SERIES.UPDATE (step 6 brief, Build item 2; P6-2, P6-6, P6-13): loads the company series and checks its version
/// (R-API-02), takes lock class 1b (the company row FOR UPDATE), then lock class Last (its own row by its versioned update,
/// never class 1, P6-2), then checks on the locked row: a template only on the type's latest PerFiscalYear series and expanded
/// within 40 characters; a gapless series' format fixed once it gave a number (R-DOC-01). One audit event and
/// NUMBER_SERIES_UPDATED (P6-11).
/// </summary>
internal sealed class UpdateNumberSeriesHandler : ICommandHandler<UpdateNumberSeries, NumberSeriesView>
{
    private readonly INumberSeriesCommandSeam _seam;

    public UpdateNumberSeriesHandler(INumberSeriesCommandSeam seam)
    {
        _seam = seam;
    }

    public async Task<Result<NumberSeriesView>> HandleAsync(UpdateNumberSeries command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;

        Result<StoredNumberSeries> loaded = await NumberSeriesRules.LoadAsync(unitOfWork, command.Id, command.ExpectedVersion, installation: false, cancellationToken);
        if (loaded.IsFailure)
        {
            return Result<NumberSeriesView>.Failure(loaded.Errors);
        }

        StoredNumberSeries series = loaded.Value;
        Guid companyId = series.View.CompanyId!.Value;

        // Lock class 1b (R-LED-08, P6-2, P6-13): the company row FOR UPDATE, before the series row, as postings take them.
        if (!await NumberSeriesStore.LockCompanyForUpdateAsync(unitOfWork, companyId, cancellationToken))
        {
            throw new InvalidOperationException($"Company {companyId} of number series {series.View.Id} has no row (fk_number_series_company).");
        }

        // Lock class Last (R-LED-08, P6-2): the series row by its versioned update, after the company row, never class 1.
        if (await NumberSeriesRules.LockVersionAsync(series, command.ExpectedVersion, context, cancellationToken) is { } stale)
        {
            return stale;
        }

        await _seam.AfterLocksAsync("UPDATE", companyId, cancellationToken);

        // The checks run on the row as the versioned update locked it, read in a statement after both locks.
        StoredNumberSeries locked = await NumberSeriesStore.FindAsync(unitOfWork, series.View.Id, cancellationToken)
            ?? throw new InvalidOperationException($"Number series {series.View.Id} disappeared under its own row lock.");
        NumberSeriesView before = locked.View with { Version = locked.View.Version - 1 };
        int padding = command.Padding!.Value;
        if (before.SeriesScope == NumberSeriesScope.PerFiscalYear)
        {
            return await UpdatePerFiscalYearAsync(command, locked, before, padding, companyId, context, cancellationToken);
        }

        // A Continuous series (the owner's answer (b), P6-6): its prefix and padding as given; a template is refused (P6-6).
        string? prefix = NumberSeriesRules.Normalise(command.Prefix);
        if (command.PrefixTemplate is not null)
        {
            return Error.Validation(NumberSeriesRules.TemplateNotAllowed, $"Number series {before.Id} is Continuous; only a PerFiscalYear series takes a prefix template (P6-6).", details: NumberSeriesRules.Field("prefixTemplate"));
        }

        // R-DOC-01 (P6-6): a gapless series' format is fixed once next_number is above 1.
        if (NumberSeriesRules.FormatFrozen(before, prefix, padding) is { } frozen)
        {
            return frozen;
        }

        return await NumberSeriesRules.ApplyAsync(before, prefix, padding, before.PrefixTemplate, context, cancellationToken);
    }

    /// <summary>
    /// D3 (owner 2026-12-18): a PerFiscalYear series (in Phase 0 a JOURNAL_ENTRY series) takes its prefix only from its template. The
    /// request carries the template and the padding (400 when absent) and no prefix (400 number_series_field_fixed). While next_number is
    /// 1 the series' own prefix is the new template expanded with its own fiscal year code; once a number is taken its prefix and padding
    /// stay (422 R-DOC-01 number_series_format_fixed) and the template applies to later years only. A template on a series that is not
    /// its type's latest is refused unless it is the current one (P6-6). The expanded prefix and the padding fit the number columns (D1).
    /// </summary>
    private static async Task<Result<NumberSeriesView>> UpdatePerFiscalYearAsync(UpdateNumberSeries command, StoredNumberSeries locked, NumberSeriesView before, int padding, Guid companyId, ICommandContext context, CancellationToken cancellationToken)
    {
        List<Error> invalid = [];
        // An empty prefix is no prefix on every path (Normalise), so only a non-empty one is refused here.
        if (NumberSeriesRules.Normalise(command.Prefix) is not null)
        {
            invalid.Add(Error.Validation(NumberSeriesRules.FieldFixed, $"Number series {before.Id} is PerFiscalYear; its prefix comes only from its template (D3).", details: NumberSeriesRules.Field("prefix")));
        }

        if (command.PrefixTemplate is not { } template)
        {
            invalid.Add(Error.Validation(NumberSeriesRules.TemplateRequired, $"Number series {before.Id} is PerFiscalYear; the request carries its prefix template (D3).", details: NumberSeriesRules.Field("prefixTemplate")));
            return Result<NumberSeriesView>.Failure(invalid);
        }

        // P6-6: a new template only on the type's latest PerFiscalYear series, the one the next FISCAL_YEAR.CREATE copies.
        if (!string.Equals(template, before.PrefixTemplate, StringComparison.Ordinal)
            && await NumberSeriesStore.LatestPerFiscalYearAsync(context.UnitOfWork, companyId, before.DocumentType, cancellationToken) != before.Id)
        {
            invalid.Add(Error.Validation(NumberSeriesRules.TemplateNotAllowed, $"Number series {before.Id} is not the latest PerFiscalYear {before.DocumentType} series of its company; only that series takes a new prefix template (P6-6).", details: NumberSeriesRules.Field("prefixTemplate")));
        }

        // D1: the template expanded with the series' own fiscal year code, and the padding, fit the number columns.
        string expanded = NumberSeriesPrefix.Expand(template, locked.FiscalYearCode!);
        if (NumberSeriesRules.FormatLength(expanded, padding, "prefixTemplate") is { } tooLong)
        {
            invalid.Add(tooLong);
        }

        if (invalid.Count > 0)
        {
            return Result<NumberSeriesView>.Failure(invalid);
        }

        // D3: once a number is taken the series keeps its prefix and padding; the new template is for later years.
        string? prefix = before.NextNumber > 1 ? before.Prefix : expanded;
        if (before.NextNumber > 1 && padding != before.Padding)
        {
            return Error.Rule("R-DOC-01", NumberSeriesRules.FormatFixed, $"Number series {before.Id} has given numbers up to {before.NextNumber - 1}; its prefix and padding are fixed and a new template applies to later years only (D3).");
        }

        // E1 (owner 2026-12-18): a re-expanded prefix equal to another JOURNAL_ENTRY series' prefix of the company would let two years
        // give the same number (ux_journal_entry_company_number). Every prefix ends with a non-digit, so equal prefixes are the only way.
        // Read under the company row lock that FISCAL_YEAR.CREATE also takes, so no new prefix can appear meanwhile.
        if (!string.Equals(prefix, before.Prefix, StringComparison.Ordinal)
            && await NumberSeriesStore.PrefixTakenAsync(context.UnitOfWork, companyId, before.DocumentType, prefix, before.Id, cancellationToken))
        {
            return Error.Rule("R-DOC-01", NumberSeriesRules.PrefixTaken, $"Prefix {prefix} is already the prefix of another {before.DocumentType} series of company {companyId}; two fiscal years would give the same numbers (E1).", NumberSeriesRules.Field("prefixTemplate"));
        }

        return await NumberSeriesRules.ApplyAsync(before, prefix, padding, template, context, cancellationToken);
    }
}

/// <summary>
/// INSTALLATION_NUMBER_SERIES.UPDATE (step 6 brief, Build item 2; P6-6): the prefix and padding of an installation-level series,
/// today the PARTY series, on its current version (R-API-02). It locks only its own row, by its versioned update; the PARTY series
/// is not gapless, so its format may change at any time, while a gapless one would keep it once it gave a number (R-DOC-01). One
/// audit event and NUMBER_SERIES_UPDATED with no company (D-50).
/// </summary>
internal sealed class UpdateInstallationNumberSeriesHandler : ICommandHandler<UpdateInstallationNumberSeries, NumberSeriesView>
{
    public async Task<Result<NumberSeriesView>> HandleAsync(UpdateInstallationNumberSeries command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;

        Result<StoredNumberSeries> loaded = await NumberSeriesRules.LoadAsync(unitOfWork, command.Id, command.ExpectedVersion, installation: true, cancellationToken);
        if (loaded.IsFailure)
        {
            return Result<NumberSeriesView>.Failure(loaded.Errors);
        }

        // The only lock (P6-6): the series row by its versioned update.
        if (await NumberSeriesRules.LockVersionAsync(loaded.Value, command.ExpectedVersion, context, cancellationToken) is { } stale)
        {
            return stale;
        }

        StoredNumberSeries locked = await NumberSeriesStore.FindAsync(unitOfWork, command.Id, cancellationToken)
            ?? throw new InvalidOperationException($"Number series {command.Id} disappeared under its own row lock.");
        NumberSeriesView before = locked.View with { Version = locked.View.Version - 1 };
        string? prefix = NumberSeriesRules.Normalise(command.Prefix);
        if (NumberSeriesRules.FormatFrozen(before, prefix, command.Padding!.Value) is { } frozen)
        {
            return frozen;
        }

        return await NumberSeriesRules.ApplyAsync(before, prefix, command.Padding!.Value, before.PrefixTemplate, context, cancellationToken);
    }
}

/// <summary>
/// Shape checks of NUMBER_SERIES.CREATE before the transaction (RR-51), all together: a company; a known document type other than
/// JOURNAL_ENTRY, whose series come only from FISCAL_YEAR.CREATE; a Continuous scope until Gate D2 (P6-6); a prefix of at most 40
/// characters, a padding (required) of 0 to 18 and a start number of at least 1.
/// </summary>
internal sealed class CreateNumberSeriesValidator : ICommandValidator<CreateNumberSeries>
{
    public IEnumerable<Error> Validate(CreateNumberSeries command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.CompanyId == Guid.Empty)
        {
            yield return Error.Validation("company_required", "A number series is created in a company.", details: NumberSeriesRules.Field("companyId"));
        }

        if (string.IsNullOrWhiteSpace(command.DocumentType))
        {
            yield return Error.Validation("document_type_required", "A number series names its document type.", details: NumberSeriesRules.Field("documentType"));
        }
        else if (DocumentTypes.Find(command.DocumentType) is null)
        {
            yield return Error.Validation("document_type_unknown", $"{command.DocumentType} is not a document type.", details: NumberSeriesRules.Field("documentType"));
        }
        else if (DocumentTypes.Get(command.DocumentType).IsNumberingOnly)
        {
            // P6-6 and the owner's answer of 2026-12-18 (a): a numbering-only type takes no company series here. JOURNAL_ENTRY series come only
            // from FISCAL_YEAR.CREATE; the PARTY series is installation-level (INSTALLATION_NUMBER_SERIES.UPDATE).
            yield return Error.Validation("number_series_type_not_allowed", $"{command.DocumentType} is a numbering-only type: JOURNAL_ENTRY series are created by FISCAL_YEAR.CREATE and the PARTY series is installation-level, so NUMBER_SERIES.CREATE takes neither (P6-6).", details: NumberSeriesRules.Field("documentType"));
        }

        if (command.SeriesScope != NumberSeriesScope.Continuous)
        {
            // P6-6: until Gate D2 a company series of a type other than JOURNAL_ENTRY is Continuous; the posting asks for its number with no fiscal year.
            yield return Error.Validation("number_series_scope_not_allowed", $"A {command.SeriesScope} series of a type other than JOURNAL_ENTRY is not allowed until Gate D2 (P6-6).", details: NumberSeriesRules.Field("seriesScope"));
        }

        // The owner's answer (b) extended to CREATE (2026-12-18): the request carries the padding; an absent padding is invalid input,
        // as for NUMBER_SERIES.UPDATE, never a default.
        if (command.Padding is not { } padding)
        {
            yield return Error.Validation(NumberSeriesRules.PaddingRequired, "NUMBER_SERIES.CREATE carries the whole format; the padding is required.", details: NumberSeriesRules.Field("padding"));
        }
        else
        {
            List<Error> shape = [.. NumberSeriesRules.FormatShape(command.Prefix, padding)];
            foreach (Error error in shape)
            {
                yield return error;
            }

            if (shape.Count == 0 && NumberSeriesRules.FormatLength(NumberSeriesRules.Normalise(command.Prefix), padding, "prefix") is { } tooLong)
            {
                yield return tooLong;
            }
        }

        // D2 (owner 2026-12-18): a start number is at least 1 and below 10^18, so the counter never overflows its bigint.
        if (command.StartNumber < 1 || command.StartNumber >= NumberSeriesPrefix.StartNumberLimit)
        {
            yield return Error.Validation(NumberSeriesRules.StartNumberOutOfRange, $"The start number is at least 1 and below 10^18; {command.StartNumber} is not.", details: NumberSeriesRules.Field("startNumber"));
        }
    }
}

/// <summary>Shape checks of NUMBER_SERIES.UPDATE before the transaction (RR-51): no fixed field (P6-6), the prefix and padding limits, and a template with {fiscal_year} exactly once.</summary>
internal sealed class UpdateNumberSeriesValidator : ICommandValidator<UpdateNumberSeries>
{
    public IEnumerable<Error> Validate(UpdateNumberSeries command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (NumberSeriesRules.FixedFields(command.DocumentType, command.SeriesScope, command.Gapless, command.NextNumber) is { } fixedError)
        {
            yield return fixedError;
        }

        // The owner's answer of 2026-12-18 (b): the command carries the whole format, as COMPANY.UPDATE does; an absent prefix means no
        // prefix, and an absent padding is invalid input.
        if (command.Padding is not { } padding)
        {
            yield return Error.Validation(NumberSeriesRules.PaddingRequired, "NUMBER_SERIES.UPDATE carries the whole format; the padding is required.", details: NumberSeriesRules.Field("padding"));
        }
        else
        {
            List<Error> shape = [.. NumberSeriesRules.FormatShape(command.Prefix, padding)];
            foreach (Error error in shape)
            {
                yield return error;
            }

            if (shape.Count == 0 && NumberSeriesRules.FormatLength(NumberSeriesRules.Normalise(command.Prefix), padding, "prefix") is { } tooLong)
            {
                yield return tooLong;
            }
        }

        if (command.PrefixTemplate is not null && !NumberSeriesPrefix.IsValidTemplate(command.PrefixTemplate))
        {
            yield return NumberSeriesRules.TemplateInvalidError("prefixTemplate");
        }
    }
}

/// <summary>Shape checks of INSTALLATION_NUMBER_SERIES.UPDATE before the transaction (RR-51): no fixed field, the prefix and padding limits, and never a template (P6-6).</summary>
internal sealed class UpdateInstallationNumberSeriesValidator : ICommandValidator<UpdateInstallationNumberSeries>
{
    public IEnumerable<Error> Validate(UpdateInstallationNumberSeries command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (NumberSeriesRules.FixedFields(command.DocumentType, command.SeriesScope, command.Gapless, command.NextNumber) is { } fixedError)
        {
            yield return fixedError;
        }

        // D5 (owner 2026-12-18): as NUMBER_SERIES.UPDATE (answer b), the command carries the whole format; an absent prefix means no
        // prefix, and an absent padding is invalid input.
        if (command.Padding is not { } padding)
        {
            yield return Error.Validation(NumberSeriesRules.PaddingRequired, "INSTALLATION_NUMBER_SERIES.UPDATE carries the whole format; the padding is required.", details: NumberSeriesRules.Field("padding"));
        }
        else
        {
            List<Error> shape = [.. NumberSeriesRules.FormatShape(command.Prefix, padding)];
            foreach (Error error in shape)
            {
                yield return error;
            }

            if (shape.Count == 0 && NumberSeriesRules.FormatLength(NumberSeriesRules.Normalise(command.Prefix), padding, "prefix") is { } tooLong)
            {
                yield return tooLong;
            }
        }

        if (command.PrefixTemplate is not null)
        {
            yield return Error.Validation(NumberSeriesRules.TemplateNotAllowed, "An installation-level series is Continuous and takes no prefix template (P6-6).", details: NumberSeriesRules.Field("prefixTemplate"));
        }
    }
}

/// <summary>The scope of a command or read on an existing company series: the series' company (Build Brief, Authorisation); a missing or installation-level series is 404.</summary>
internal sealed class NumberSeriesScopeResolver :
    IScopeResolver<UpdateNumberSeries>,
    IScopeResolver<GetNumberSeries>
{
    public Task<Result<RequestScope>> ResolveAsync(UpdateNumberSeries request, IUnitOfWork unitOfWork, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ResolveAsync(request.Id, unitOfWork, cancellationToken);
    }

    public Task<Result<RequestScope>> ResolveAsync(GetNumberSeries request, IUnitOfWork unitOfWork, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        return ResolveAsync(request.Id, unitOfWork, cancellationToken);
    }

    private static async Task<Result<RequestScope>> ResolveAsync(Guid id, IUnitOfWork unitOfWork, CancellationToken cancellationToken)
    {
        StoredNumberSeries? series = await NumberSeriesStore.FindAsync(unitOfWork, id, cancellationToken);
        return series?.View.CompanyId is { } company
            ? RequestScope.ForCompany(company)
            : Error.NotFound(NumberSeriesRules.NotFound, $"Company number series {id} does not exist.");
    }
}

/// <summary>GET one company series (NUMBER_SERIES.READ): 404 when it does not exist or is installation-level.</summary>
internal sealed class GetNumberSeriesHandler : IQueryHandler<GetNumberSeries, NumberSeriesView>
{
    public async Task<Result<NumberSeriesView>> HandleAsync(GetNumberSeries query, IQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(context);
        StoredNumberSeries? series = await NumberSeriesStore.FindAsync(context.UnitOfWork, query.Id, cancellationToken);
        return series is { View.CompanyId: not null } ? series.View : Error.NotFound(NumberSeriesRules.NotFound, $"Company number series {query.Id} does not exist.");
    }
}

/// <summary>GET a company's series (NUMBER_SERIES.READ), at most OrganisationRoutes.ListLimit rows.</summary>
internal sealed class ListNumberSeriesHandler : IQueryHandler<ListNumberSeries, IReadOnlyList<NumberSeriesView>>
{
    public async Task<Result<IReadOnlyList<NumberSeriesView>>> HandleAsync(ListNumberSeries query, IQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(context);
        return Result<IReadOnlyList<NumberSeriesView>>.Success(await NumberSeriesStore.ListAsync(context.UnitOfWork, query.CompanyId, OrganisationRoutes.ListLimit, cancellationToken));
    }
}

/// <summary>GET one installation-level series (INSTALLATION_NUMBER_SERIES.READ), read for its version before an update (F-5); a company series is 404 here.</summary>
internal sealed class GetInstallationNumberSeriesHandler : IQueryHandler<GetInstallationNumberSeries, NumberSeriesView>
{
    public async Task<Result<NumberSeriesView>> HandleAsync(GetInstallationNumberSeries query, IQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(context);
        StoredNumberSeries? series = await NumberSeriesStore.FindAsync(context.UnitOfWork, query.Id, cancellationToken);
        return series is { View.CompanyId: null } ? series.View : Error.NotFound(NumberSeriesRules.NotFound, $"Installation-level number series {query.Id} does not exist.");
    }
}

/// <summary>GET every installation-level series (INSTALLATION_NUMBER_SERIES.READ), at most OrganisationRoutes.ListLimit rows.</summary>
internal sealed class ListInstallationNumberSeriesHandler : IQueryHandler<ListInstallationNumberSeries, IReadOnlyList<NumberSeriesView>>
{
    public async Task<Result<IReadOnlyList<NumberSeriesView>>> HandleAsync(ListInstallationNumberSeries query, IQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(context);
        return Result<IReadOnlyList<NumberSeriesView>>.Success(await NumberSeriesStore.ListInstallationAsync(context.UnitOfWork, OrganisationRoutes.ListLimit, cancellationToken));
    }
}
