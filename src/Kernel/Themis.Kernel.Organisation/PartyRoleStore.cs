using System.Data.Common;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Organisation;

/// <summary>An address row as a party role command holds it FOR SHARE.</summary>
internal sealed record PartyRoleAddress(bool IsBillTo, bool IsShipTo, bool IsAnonymised);

/// <summary>
/// Raw SQL on the command's unit of work as themis_kernel (R-DB-01) for the party roles. A role is seen and written in its own company's
/// context only (D-79); the reads that name roles of every company run in the installation context. Nothing here deletes a row (R-MD-03).
/// </summary>
internal static class PartyRoleStore
{
    private const string Columns = "r.id, r.party_id, r.company_id, r.role_type, r.status, r.currency, r.payment_terms_id, r.party_posting_group, r.vat_status, r.incoterm, r.incoterm_place, "
        + "r.default_bill_to_address_id, r.default_ship_to_address_id, r.complete_delivery_only, r.over_delivery_tolerance_pct, r.valid_from, r.valid_to, r.version";

    /// <summary>One role by its id, in the company when one is given; else null.</summary>
    public static async Task<PartyRoleView?> FindAsync(IUnitOfWork unitOfWork, Guid id, Guid? companyId, CancellationToken cancellationToken)
    {
        string inCompany = companyId is null ? string.Empty : " AND r.company_id = @company";
        return await unitOfWork.QueryAsync(DatabaseRole.Kernel, $"SELECT {Columns} FROM kernel.party_role r WHERE r.id = @id{inCompany}",
            new Dictionary<string, object?> { ["id"] = id, ["company"] = companyId }, Read, cancellationToken) is [var role] ? role : null;
    }

    public static Task<IReadOnlyList<PartyRoleView>> ListAsync(IUnitOfWork unitOfWork, Guid companyId, Guid? partyId, int limit, CancellationToken cancellationToken)
    {
        string ofParty = partyId is null ? string.Empty : " AND r.party_id = @party";
        return unitOfWork.QueryAsync(DatabaseRole.Kernel,
            $"SELECT {Columns} FROM kernel.party_role r JOIN kernel.party p ON p.id = r.party_id WHERE r.company_id = @company{ofParty} ORDER BY p.party_number, r.role_type, r.id LIMIT @limit",
            new Dictionary<string, object?> { ["company"] = companyId, ["party"] = partyId, ["limit"] = limit }, Read, cancellationToken);
    }

    /// <summary>R-MD-05: whether the party already has the role in the company, whatever its status.</summary>
    public static async Task<bool> ExistsAsync(IUnitOfWork unitOfWork, Guid partyId, Guid companyId, PartyRoleType roleType, CancellationToken cancellationToken) =>
        await unitOfWork.ScalarAsync(DatabaseRole.Kernel, "SELECT EXISTS (SELECT 1 FROM kernel.party_role WHERE party_id = @party AND company_id = @company AND role_type = @type)",
            new Dictionary<string, object?> { ["party"] = partyId, ["company"] = companyId, ["type"] = roleType.ToString() }, cancellationToken) is true;

    public static async Task<bool> PaymentTermsExistAsync(IUnitOfWork unitOfWork, Guid id, CancellationToken cancellationToken) =>
        await unitOfWork.ScalarAsync(DatabaseRole.Kernel, "SELECT EXISTS (SELECT 1 FROM kernel.payment_terms WHERE id = @id)", new Dictionary<string, object?> { ["id"] = id }, cancellationToken) is true;

    /// <summary>Lock order row 1 (R-LED-08, D-88): the named addresses of the party FOR SHARE, in one statement ordered by id; an address that is not the party's is left out.</summary>
    public static async Task<IReadOnlyDictionary<Guid, PartyRoleAddress>> LockAddressesForShareAsync(IUnitOfWork unitOfWork, Guid partyId, Guid[] ids, CancellationToken cancellationToken) =>
        (await unitOfWork.QueryAsync(DatabaseRole.Kernel, "SELECT id, is_bill_to, is_ship_to, is_anonymised FROM kernel.address WHERE party_id = @party AND id = ANY(@ids) ORDER BY id FOR SHARE",
            new Dictionary<string, object?> { ["party"] = partyId, ["ids"] = ids },
            reader => (Id: reader.GetGuid(0), Row: new PartyRoleAddress(reader.GetBoolean(1), reader.GetBoolean(2), reader.GetBoolean(3))),
            cancellationToken)).ToDictionary(address => address.Id, address => address.Row);

    /// <summary>P33-8: the roles of the party that are Active or Blocked, in any company, as company code/role type; one more than a refusal names. Read in installation context, in a statement after the party's row lock.</summary>
    public static Task<IReadOnlyList<string>> ActiveOrBlockedAsync(IUnitOfWork unitOfWork, Guid partyId, CancellationToken cancellationToken) =>
        NamedAsync(unitOfWork, "r.party_id = @id AND r.status IN ('Active', 'Blocked')", partyId, cancellationToken);

    /// <summary>D-88: the roles, of any company and status, whose default address is this one; one more than a refusal names. Read in installation context, in a statement after the address's own update.</summary>
    public static Task<IReadOnlyList<string>> NamingAddressAsync(IUnitOfWork unitOfWork, Guid addressId, CancellationToken cancellationToken) =>
        NamedAsync(unitOfWork, "(r.default_bill_to_address_id = @id OR r.default_ship_to_address_id = @id)", addressId, cancellationToken);

    /// <summary>D-66, D-88 (PARTY.ANONYMISE): every PersonalDataValue row of the party's roles loses its value and gets erased_at: the block reasons and the incoterm places.</summary>
    public static Task<int> EraseValuesAsync(IUnitOfWork unitOfWork, Guid partyId, DateTimeOffset now, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            "UPDATE kernel.personal_data_value SET value = NULL, erased_at = @now WHERE entity_type = @entityType AND entity_id IN (SELECT id FROM kernel.party_role WHERE party_id = @party) AND erased_at IS NULL",
            new Dictionary<string, object?> { ["party"] = partyId, ["entityType"] = PersonalDataRegistry.PartyRoleEntity, ["now"] = now },
            cancellationToken);

    /// <summary>D-88 (PARTY.ANONYMISE): the roles of the party, in any company, that hold an incoterm place, in id order. Read in installation context by the command that holds the party row exclusively (lock order row 1).</summary>
    public static Task<IReadOnlyList<PartyRoleView>> ToEraseAsync(IUnitOfWork unitOfWork, Guid partyId, CancellationToken cancellationToken) =>
        unitOfWork.QueryAsync(DatabaseRole.Kernel, $"SELECT {Columns} FROM kernel.party_role r WHERE r.party_id = @party AND r.incoterm_place IS NOT NULL ORDER BY r.id", new Dictionary<string, object?> { ["party"] = partyId }, Read, cancellationToken);

    public static Task InsertAsync(IUnitOfWork unitOfWork, PartyRoleView role, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            """
            INSERT INTO kernel.party_role (id, party_id, company_id, role_type, status, currency, payment_terms_id, party_posting_group, vat_status, incoterm, incoterm_place, default_bill_to_address_id, default_ship_to_address_id,
                complete_delivery_only, over_delivery_tolerance_pct, valid_from, valid_to, created_at, created_by, updated_at, updated_by, version)
            VALUES (@id, @party, @company, @type, @status, @currency, @terms, @group, @vat, @incoterm, @place, @billTo, @shipTo, @complete, @tolerance, @from, @to, @now, @by, @now, @by, @version)
            """,
            new Dictionary<string, object?>(Values(role, now, by)) { ["party"] = role.PartyId, ["company"] = role.CompanyId, ["type"] = role.RoleType.ToString() },
            cancellationToken);

    /// <summary>Lock class 1 (R-LED-08): the plain versioned UPDATE; 0 rows means the version is stale (R-API-02). It changes no column of a key, so the KEY SHARE of an ItemCompany row that names the role passes it.</summary>
    public static Task<int> UpdateAsync(IUnitOfWork unitOfWork, PartyRoleView after, long expectedVersion, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            """
            UPDATE kernel.party_role
            SET status = @status, currency = @currency, payment_terms_id = @terms, party_posting_group = @group, vat_status = @vat, incoterm = @incoterm, incoterm_place = @place,
                default_bill_to_address_id = @billTo, default_ship_to_address_id = @shipTo, complete_delivery_only = @complete, over_delivery_tolerance_pct = @tolerance,
                valid_from = @from, valid_to = @to, updated_at = @now, updated_by = @by, version = @version
            WHERE id = @id AND version = @expected
            """,
            new Dictionary<string, object?>(Values(after, now, by)) { ["expected"] = expectedVersion },
            cancellationToken);

    private static Task<IReadOnlyList<string>> NamedAsync(IUnitOfWork unitOfWork, string condition, Guid id, CancellationToken cancellationToken) =>
        unitOfWork.QueryAsync(DatabaseRole.Kernel,
            $"SELECT c.code || '/' || r.role_type FROM kernel.party_role r JOIN kernel.company c ON c.id = r.company_id WHERE {condition} ORDER BY c.code, r.role_type LIMIT @limit",
            new Dictionary<string, object?> { ["id"] = id, ["limit"] = Addresses.MaxNamed + 1 }, reader => reader.GetString(0), cancellationToken);

    private static Dictionary<string, object?> Values(PartyRoleView role, DateTimeOffset now, UserId by) => new()
    {
        ["id"] = role.Id,
        ["status"] = role.Status.ToString(),
        ["currency"] = role.Currency.Value,
        ["terms"] = role.PaymentTermsId,
        ["group"] = role.PartyPostingGroup.ToString(),
        ["vat"] = role.VatStatus.ToString(),
        ["incoterm"] = role.Incoterm,
        ["place"] = role.IncotermPlace,
        ["billTo"] = role.DefaultBillToAddressId,
        ["shipTo"] = role.DefaultShipToAddressId,
        ["complete"] = role.CompleteDeliveryOnly,
        ["tolerance"] = role.OverDeliveryTolerancePct.Value,
        ["from"] = role.ValidFrom.Value,
        ["to"] = role.ValidTo?.Value,
        ["now"] = now,
        ["by"] = by.Value,
        ["version"] = role.Version,
    };

    private static PartyRoleView Read(DbDataReader reader) => new(
        reader.GetGuid(0),
        reader.GetGuid(1),
        reader.GetGuid(2),
        Enum.Parse<PartyRoleType>(reader.GetString(3)),
        Enum.Parse<MasterDataStatus>(reader.GetString(4)),
        CurrencyCode.From(reader.GetString(5)),
        reader.GetGuid(6),
        Enum.Parse<PartyPostingGroup>(reader.GetString(7)),
        Enum.Parse<VatStatus>(reader.GetString(8)),
        reader.IsDBNull(9) ? null : reader.GetString(9),
        PartyDetails.OptionalText(reader, 10),
        reader.IsDBNull(11) ? null : reader.GetGuid(11),
        reader.IsDBNull(12) ? null : reader.GetGuid(12),
        reader.GetBoolean(13),
        Percent.From(reader.GetDecimal(14)),
        new BusinessDate(reader.GetFieldValue<DateOnly>(15)),
        reader.IsDBNull(16) ? null : new BusinessDate(reader.GetFieldValue<DateOnly>(16)),
        reader.GetInt64(17));
}
