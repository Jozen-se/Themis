using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Settings;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Documents;

/// <summary>See <see cref="IDocumentReferences"/>. Raw SQL as themis_kernel (R-DB-01); every call hands the connection back without a role (RR-62).</summary>
internal sealed class DocumentReferenceReads : IDocumentReferences
{
    private const string LineNames = "EXISTS (SELECT 1 FROM kernel.document_line l WHERE l.document_id = d.id AND l.line_status <> 'Cancelled' AND ";

    /// <summary>A document is known by its number; one without, such as a Draft of a kernel type, by its draft reference.</summary>
    private const string Name = "d.document_type, ' ', coalesce(d.document_number, d.draft_reference)";

    /// <summary>The fields of the snapshot that belongs to the party; bill-to and ship-to are the company's own.</summary>
    private static readonly string[] PartyFields = [.. DocumentSnapshots.AddressFields.Select(field => DocumentSnapshots.Field(DocumentSnapshots.PartyAddress, field))];

    private readonly ISettingsReader _settings;
    private readonly PersonalDataCatalogue _classified;

    public DocumentReferenceReads(ISettingsReader settings, PersonalDataCatalogue classified)
    {
        _settings = settings;
        _classified = classified;
    }

    public Task<NamedDocuments?> OpenOfCompanyAsync(IUnitOfWork unitOfWork, Guid companyId, CancellationToken cancellationToken) =>
        OpenAsync(unitOfWork, "d.company_id = @company", new() { ["company"] = companyId }, cancellationToken);

    public Task<NamedDocuments?> OpenOfWarehouseAsync(IUnitOfWork unitOfWork, Guid companyId, Guid warehouseId, CancellationToken cancellationToken) =>
        OpenAsync(unitOfWork, $"d.company_id = @company AND (d.warehouse_id = @warehouse OR {LineNames}l.warehouse_id = @warehouse))", new() { ["company"] = companyId, ["warehouse"] = warehouseId }, cancellationToken);

    public Task<NamedDocuments?> OpenOfItemCompanyAsync(IUnitOfWork unitOfWork, Guid companyId, Guid itemId, CancellationToken cancellationToken) =>
        OpenAsync(unitOfWork, $"d.company_id = @company AND {LineNames}l.item_id = @item)", new() { ["company"] = companyId, ["item"] = itemId }, cancellationToken);

    public Task<NamedDocuments?> OpenOfPartyRoleAsync(IUnitOfWork unitOfWork, Guid partyRoleId, CancellationToken cancellationToken) =>
        OpenAsync(unitOfWork, "d.party_role_id = @role", new() { ["role"] = partyRoleId }, cancellationToken);

    public Task<NamedDocuments?> OpenPastDraftOfItemAsync(IUnitOfWork unitOfWork, Guid itemId, CancellationToken cancellationToken) =>
        NamedAsync(unitOfWork,
            $"""
            SELECT concat(c.code, ' ', {Name}), count(*) OVER ()
            FROM kernel.document d
            JOIN kernel.document_type_status s ON s.document_type = d.document_type AND s.status = d.status AND s.open
            JOIN kernel.company c ON c.id = d.company_id
            WHERE d.status <> 'Draft' AND {LineNames}l.item_id = @item)
            ORDER BY c.code, d.document_type, coalesce(d.document_number, d.draft_reference)
            """,
            new() { ["item"] = itemId }, cancellationToken);

    public Task<NamedDocuments?> RetainedOfPartyAsync(IUnitOfWork unitOfWork, Guid partyId, DateTimeOffset now, CancellationToken cancellationToken) =>
        RetainedCoreAsync(unitOfWork, partyId, now, cancellationToken).ThenResetRoleAsync(unitOfWork, cancellationToken);

    public Task<long> EraseOfPartyAsync(IUnitOfWork unitOfWork, Guid partyId, DateTimeOffset now, CancellationToken cancellationToken) =>
        EraseCoreAsync(unitOfWork, partyId, now, cancellationToken).ThenResetRoleAsync(unitOfWork, cancellationToken);

    private static Task<NamedDocuments?> OpenAsync(IUnitOfWork unitOfWork, string condition, Dictionary<string, object?> parameters, CancellationToken cancellationToken) =>
        NamedAsync(unitOfWork,
            $"""
            SELECT concat({Name}), count(*) OVER ()
            FROM kernel.document d
            JOIN kernel.document_type_status s ON s.document_type = d.document_type AND s.status = d.status AND s.open
            WHERE {condition}
            ORDER BY d.document_type, coalesce(d.document_number, d.draft_reference)
            """,
            parameters, cancellationToken);

    private static Task<NamedDocuments?> NamedAsync(IUnitOfWork unitOfWork, string sql, Dictionary<string, object?> parameters, CancellationToken cancellationToken) =>
        NamedCoreAsync(unitOfWork, sql, parameters, cancellationToken).ThenResetRoleAsync(unitOfWork, cancellationToken);

    private static async Task<NamedDocuments?> NamedCoreAsync(IUnitOfWork unitOfWork, string sql, Dictionary<string, object?> parameters, CancellationToken cancellationToken)
    {
        IReadOnlyList<(string Name, long Total)> rows = await unitOfWork.QueryAsync(DatabaseRole.Kernel, $"{sql}\nLIMIT {DocumentReferences.MaxNamed}", parameters, reader => (reader.GetString(0), reader.GetInt64(1)), cancellationToken);
        return rows.Count == 0 ? null : new NamedDocuments([.. rows.Select(row => row.Name)], rows[0].Total);
    }

    private async Task<NamedDocuments?> RetainedCoreAsync(IUnitOfWork unitOfWork, Guid partyId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        IReadOnlyList<(Guid Id, string TimeZone)> companies = await unitOfWork.QueryAsync(DatabaseRole.Kernel,
            "SELECT c.id, c.time_zone FROM kernel.company c WHERE c.id IN (SELECT r.company_id FROM kernel.party_role r WHERE r.party_id = @party) ORDER BY c.id",
            new Dictionary<string, object?> { ["party"] = partyId },
            reader => (reader.GetGuid(0), reader.GetString(1)),
            cancellationToken);
        int[] years = new int[companies.Count];
        int[] current = new int[companies.Count];
        for (int i = 0; i < companies.Count; i++)
        {
            years[i] = await _settings.GetIntegerAsync(unitOfWork, SettingKeys.DocumentRetentionYears, SettingTarget.ForCompany(companies[i].Id), cancellationToken);
            current[i] = BusinessDate.InZone(now, companies[i].TimeZone).Value.Year;
        }

        // A document is kept to the last day of its last year, so it is kept while today's year is not past that year.
        return await NamedCoreAsync(unitOfWork,
            $"""
            SELECT concat(c.code, ' ', {Name}, ' (kept to ', k.last_year, '-12-31)'), count(*) OVER ()
            FROM unnest(@companies, @years, @current) p (company_id, years, current_year)
            JOIN kernel.company c ON c.id = p.company_id
            JOIN kernel.party_role r ON r.company_id = p.company_id AND r.party_id = @party
            JOIN kernel.document d ON d.party_role_id = r.id AND d.company_id = r.company_id
            CROSS JOIN LATERAL (SELECT max(y.end_date) AS end_date FROM kernel.fiscal_year y WHERE y.company_id = d.company_id AND coalesce(d.posting_date, d.document_date) BETWEEN y.start_date AND y.end_date) f
            CROSS JOIN LATERAL (SELECT extract(year FROM coalesce(f.end_date, d.posting_date, d.document_date))::integer + p.years AS last_year) k
            WHERE (d.party_address_snapshot IS NOT NULL OR d.bill_to_snapshot IS NOT NULL OR d.ship_to_snapshot IS NOT NULL OR d.posted_at IS NOT NULL)
              AND k.last_year >= p.current_year
            ORDER BY k.last_year DESC, c.code, d.document_type, coalesce(d.document_number, d.draft_reference)
            """,
            new() { ["party"] = partyId, ["companies"] = companies.Select(company => company.Id).ToArray(), ["years"] = years, ["current"] = current }, cancellationToken);
    }

    private async Task<long> EraseCoreAsync(IUnitOfWork unitOfWork, Guid partyId, DateTimeOffset now, CancellationToken cancellationToken) =>
        (await unitOfWork.QueryAsync(DatabaseRole.Kernel,
            """
            WITH erased AS (
                UPDATE kernel.personal_data_value v SET value = NULL, erased_at = @now
                FROM kernel.document d JOIN kernel.party_role r ON r.id = d.party_role_id
                WHERE r.party_id = @party AND v.entity_id = d.id AND v.erased_at IS NULL
                  AND ((v.entity_type = @document AND v.field = ANY(@fields)) OR v.entity_type = ANY(@modules))
                RETURNING v.entity_id)
            SELECT count(DISTINCT entity_id) FROM erased
            """,
            new Dictionary<string, object?> { ["party"] = partyId, ["now"] = now, ["document"] = DocumentAudit.DocumentEntity, ["fields"] = PartyFields, ["modules"] = _classified.ModuleEntityTypes.ToArray() },
            reader => reader.GetInt64(0),
            cancellationToken))[0];
}
