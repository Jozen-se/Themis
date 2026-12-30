using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Organisation;

/// <summary>
/// Raw SQL of the party commands and reads (milestone 2 step 8b; D-73, P8-8, P8-11 to P8-13) on the command's unit of work as
/// themis_kernel (R-DB-01). Lock class 1 is the party row, always by a versioned UPDATE (R-API-02), never SELECT ... FOR
/// UPDATE; COMPANY.UPDATE writes its company's party by an unconditional update after its company row (P8-11). Nothing here
/// deletes a row (R-MD-03).
/// </summary>
internal static class PartyStore
{
    /// <summary>The fixed name ANONYMISE writes in place of the party's name (D-73, P8-13).</summary>
    public const string AnonymisedName = "Anonymised party";

    private static Dictionary<string, object?> Id(Guid id) => new() { ["id"] = id };

    public static Task<PartyRow?> FindAsync(IUnitOfWork unitOfWork, Guid id, CancellationToken cancellationToken) => OrganisationStore.FindPartyAsync(unitOfWork, id, cancellationToken);

    /// <summary>
    /// The parties ordered by party number, at most <paramref name="limit"/> rows, filtered by the given status, type, country and
    /// number (PARTY.READ, P8-12). Anonymised parties are listed. An optional filter is a clause, not a null parameter (42P08).
    /// </summary>
    public static Task<IReadOnlyList<PartyRow>> ListAsync(IUnitOfWork unitOfWork, ListParties filter, int limit, CancellationToken cancellationToken)
    {
        Dictionary<string, object?> parameters = new() { ["limit"] = limit };
        List<string> conditions = [];
        if (filter.Status is { } status)
        {
            parameters["status"] = status.ToString();
            conditions.Add("status = @status");
        }

        if (filter.PartyType is { } type)
        {
            parameters["type"] = type.ToString();
            conditions.Add("party_type = @type");
        }

        if (filter.CountryCode is { Value: { } country })
        {
            parameters["country"] = country;
            conditions.Add("country_code = @country");
        }

        if (!string.IsNullOrWhiteSpace(filter.PartyNumber))
        {
            parameters["number"] = filter.PartyNumber.Trim();
            conditions.Add("party_number = @number");
        }

        string where = conditions.Count == 0 ? string.Empty : " WHERE " + string.Join(" AND ", conditions);
        return unitOfWork.QueryAsync(DatabaseRole.Kernel, $"SELECT {OrganisationStore.PartyColumns} FROM kernel.party{where} ORDER BY party_number LIMIT @limit", parameters, OrganisationStore.ReadParty, cancellationToken);
    }

    /// <summary>
    /// Lock class 1 of PARTY.UPDATE (P8-8, P8-12): the versioned UPDATE of the record's changeable fields and keys; 0 rows means
    /// the version is stale (R-API-02). It changes no column of a unique or referenced key.
    /// </summary>
    public static Task<int> UpdateAsync(IUnitOfWork unitOfWork, PartyRow party, long expectedVersion, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            """
            UPDATE kernel.party
            SET name = @name, organisation_number = @organisationNumber, vat_number = @vatNumber, country_code = @country, language = @language, is_sole_trader = @isSoleTrader,
                duplicate_key_organisation = @keyOrganisation, duplicate_key_vat = @keyVat, duplicate_key_name = @keyName, updated_at = @now, updated_by = @by, version = @version
            WHERE id = @id AND version = @expected
            """,
            new Dictionary<string, object?>
            {
                ["id"] = party.Id,
                ["name"] = party.Name,
                ["organisationNumber"] = party.OrganisationNumber,
                ["vatNumber"] = party.VatNumber,
                ["country"] = party.CountryCode.Value,
                ["language"] = party.Language,
                ["isSoleTrader"] = party.IsSoleTrader,
                ["keyOrganisation"] = party.Keys.Organisation,
                ["keyVat"] = party.Keys.Vat,
                ["keyName"] = party.Keys.Name,
                ["now"] = now,
                ["by"] = by.Value,
                ["version"] = party.Version,
                ["expected"] = expectedVersion,
            },
            cancellationToken);

    /// <summary>
    /// Lock class 1 of the party lifecycle commands and ANONYMISE (P8-12, P7-12): the plain versioned UPDATE of status and
    /// version; 0 rows means the version is stale (R-API-02).
    /// </summary>
    public static Task<int> UpdateStatusAsync(IUnitOfWork unitOfWork, Guid id, MasterDataStatus status, long version, long expectedVersion, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            "UPDATE kernel.party SET status = @status, updated_at = @now, updated_by = @by, version = @version WHERE id = @id AND version = @expected",
            new Dictionary<string, object?> { ["id"] = id, ["status"] = status.ToString(), ["version"] = version, ["expected"] = expectedVersion, ["now"] = now, ["by"] = by.Value },
            cancellationToken);

    /// <summary>D-64, P8-11: whether the party is a company's own party; a plain read that takes no lock, in a statement after the party's own row lock.</summary>
    public static async Task<bool> IsCompanyPartyAsync(IUnitOfWork unitOfWork, Guid partyId, CancellationToken cancellationToken) =>
        await unitOfWork.ScalarAsync(DatabaseRole.Kernel, "SELECT EXISTS (SELECT 1 FROM kernel.company WHERE party_id = @id)", Id(partyId), cancellationToken) is true;

    /// <summary>
    /// R-MD-01 (D-73, P8-8): the parties that are not anonymised, whatever their status, that share one of the given keys, ordered by
    /// party number, at most <paramref name="limit"/> rows, leaving out <paramref name="exceptPartyId"/>. Read in a statement after
    /// the class 0 lock. Only the keys given take part; a key that is not given is a clause left out, not a null parameter. The name
    /// key matches together with <paramref name="postalKey"/> (D-88): equal, or empty on either side.
    /// </summary>
    public static async Task<IReadOnlyList<(Guid Id, string PartyNumber)>> MatchesAsync(IUnitOfWork unitOfWork, DuplicateKeySet keys, string? postalKey, Guid? exceptPartyId, int limit, CancellationToken cancellationToken)
    {
        Dictionary<string, object?> parameters = new() { ["limit"] = limit };
        List<string> any = [];
        if (keys.Organisation is { } organisation)
        {
            parameters["organisation"] = organisation;
            any.Add("duplicate_key_organisation = @organisation");
        }

        if (keys.Vat is { } vat)
        {
            parameters["vat"] = vat;
            any.Add("duplicate_key_vat = @vat");
        }

        if (keys.Name is { } name)
        {
            parameters["name"] = name;
            string postal = string.Empty;
            if (postalKey is not null)
            {
                parameters["postal"] = postalKey;
                postal = " AND (duplicate_key_postal IS NULL OR duplicate_key_postal = @postal)";
            }

            any.Add($"(duplicate_key_name = @name{postal})");
        }

        if (any.Count == 0)
        {
            return [];
        }

        string except = string.Empty;
        if (exceptPartyId is { } exceptId)
        {
            parameters["except"] = exceptId;
            except = " AND id <> @except";
        }

        return await unitOfWork.QueryAsync(DatabaseRole.Kernel,
            $"SELECT id, party_number FROM kernel.party WHERE anonymised_at IS NULL{except} AND ({string.Join(" OR ", any)}) ORDER BY party_number LIMIT @limit",
            parameters, reader => (reader.GetGuid(0), reader.GetString(1)), cancellationToken);
    }

    /// <summary>R-MD-01 (D-88): the party's stored postal key, or null; read in a statement after the class 0 lock, which every writer of the key but PARTY.ANONYMISE holds.</summary>
    public static async Task<string?> PostalKeyAsync(IUnitOfWork unitOfWork, Guid id, CancellationToken cancellationToken) =>
        await unitOfWork.ScalarAsync(DatabaseRole.Kernel, "SELECT duplicate_key_postal FROM kernel.party WHERE id = @id", Id(id), cancellationToken) as string;

    /// <summary>
    /// D-88: writes the party's postal key when it differs, and returns whether it did. Only address commands call it, under class 0 and
    /// with the party row held FOR SHARE. It raises no version and leaves updated_at, since the party record itself does not change.
    /// </summary>
    public static async Task<bool> UpdatePostalKeyAsync(IUnitOfWork unitOfWork, Guid id, string? postalKey, CancellationToken cancellationToken) =>
        await unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            "UPDATE kernel.party SET duplicate_key_postal = CAST(@postal AS varchar) WHERE id = @id AND duplicate_key_postal IS DISTINCT FROM CAST(@postal AS varchar)",
            new Dictionary<string, object?> { ["id"] = id, ["postal"] = postalKey }, cancellationToken) == 1;

    /// <summary>
    /// ANONYMISE's effects on the party row (D-73, P8-13), after its class 1 update and its guards: the fixed name, no numbers,
    /// no keys, anonymised_at set. The status and the version are those the class 1 update wrote.
    /// </summary>
    public static async Task AnonymiseAsync(IUnitOfWork unitOfWork, Guid id, DateTimeOffset now, CancellationToken cancellationToken)
    {
        int rows = await unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            """
            UPDATE kernel.party
            SET name = @name, organisation_number = NULL, vat_number = NULL, duplicate_key_organisation = NULL, duplicate_key_vat = NULL, duplicate_key_name = NULL, duplicate_key_postal = NULL, anonymised_at = @now
            WHERE id = @id AND anonymised_at IS NULL
            """,
            new Dictionary<string, object?> { ["id"] = id, ["name"] = AnonymisedName, ["now"] = now },
            cancellationToken);
        if (rows != 1)
        {
            throw new InvalidOperationException($"Party {id} changed under its own row lock; the guards found it not anonymised (D-73).");
        }
    }

    /// <summary>
    /// ANONYMISE (D-66, D-73, D-88, P8-13; carried from the 8a review, item a): every PersonalDataValue row of the party, the address or the contact loses its value
    /// and gets erased_at in one statement, never one without the other. Rows erased earlier are left as they are.
    /// </summary>
    public static Task<int> EraseValuesAsync(IUnitOfWork unitOfWork, string entityType, Guid id, DateTimeOffset now, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            "UPDATE kernel.personal_data_value SET value = NULL, erased_at = @now WHERE entity_type = @entityType AND entity_id = @id AND erased_at IS NULL",
            new Dictionary<string, object?> { ["id"] = id, ["entityType"] = entityType, ["now"] = now },
            cancellationToken);

    /// <summary>
    /// Lock class 1 of COMPANY.CREATE with partyId (milestone 2 step 8c; D-64, P8-10): the versioned UPDATE of the linked party's
    /// name, organisation number as the command writes it, VAT number and keys, which always raises the version; 0 rows means
    /// partyVersion is stale (R-API-02), so a PARTY.BLOCK, DEACTIVATE or UPDATE that crossed the link answers 412 on one side.
    /// The country is not written: the link requires it to be the command's already.
    /// </summary>
    public static Task<int> LinkCompanyPartyAsync(IUnitOfWork unitOfWork, PartyRow party, long expectedVersion, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            """
            UPDATE kernel.party
            SET name = @name, organisation_number = @organisationNumber, vat_number = @vatNumber,
                duplicate_key_organisation = @keyOrganisation, duplicate_key_vat = @keyVat, duplicate_key_name = @keyName, updated_at = @now, updated_by = @by, version = @version
            WHERE id = @id AND version = @expected
            """,
            new Dictionary<string, object?>
            {
                ["id"] = party.Id,
                ["name"] = party.Name,
                ["organisationNumber"] = party.OrganisationNumber,
                ["vatNumber"] = party.VatNumber,
                ["keyOrganisation"] = party.Keys.Organisation,
                ["keyVat"] = party.Keys.Vat,
                ["keyName"] = party.Keys.Name,
                ["now"] = now,
                ["by"] = by.Value,
                ["version"] = party.Version,
                ["expected"] = expectedVersion,
            },
            cancellationToken);

    /// <summary>
    /// COMPANY.UPDATE's party write (milestone 2 step 8b, P8-11): an unconditional update of the four fields the company owns and
    /// the keys, which raises the version, after the company row lock (Lock order, 1b). The returned row carries the version the
    /// update wrote, so the audit entry and PARTY_UPDATED carry the row's version; a PARTY.UPDATE of the language that crossed it
    /// is kept. Null when the party does not exist.
    /// </summary>
    public static async Task<PartyRow?> UpdateCompanyPartyAsync(IUnitOfWork unitOfWork, Guid id, string name, string? organisationNumber, string? vatNumber, CountryCode country, DuplicateKeySet keys, DateTimeOffset now, UserId by, CancellationToken cancellationToken)
    {
        IReadOnlyList<PartyRow> rows = await unitOfWork.QueryAsync(DatabaseRole.Kernel,
            $"""
            UPDATE kernel.party
            SET name = @name, organisation_number = @organisationNumber, vat_number = @vatNumber, country_code = @country,
                duplicate_key_organisation = @keyOrganisation, duplicate_key_vat = @keyVat, duplicate_key_name = @keyName, updated_at = @now, updated_by = @by, version = version + 1
            WHERE id = @id
            RETURNING {OrganisationStore.PartyColumns}
            """,
            new Dictionary<string, object?>
            {
                ["id"] = id,
                ["name"] = name,
                ["organisationNumber"] = organisationNumber,
                ["vatNumber"] = vatNumber,
                ["country"] = country.Value,
                ["keyOrganisation"] = keys.Organisation,
                ["keyVat"] = keys.Vat,
                ["keyName"] = keys.Name,
                ["now"] = now,
                ["by"] = by.Value,
            },
            OrganisationStore.ReadParty,
            cancellationToken);
        return rows.Count == 0 ? null : rows[0];
    }
}
