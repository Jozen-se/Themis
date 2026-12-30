using System.Data.Common;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Organisation;

/// <summary>Raw SQL on the command's unit of work as themis_kernel (R-DB-01) for the addresses (milestone 3 step 3, D-88). Nothing here deletes a row (R-MD-03).</summary>
internal static class AddressStore
{
    private const string Columns = "id, party_id, is_legal, is_bill_to, is_ship_to, attention, line1, line2, postal_code, city, region, country_code, valid_from, valid_to, is_anonymised, version";

    private static Dictionary<string, object?> Id(Guid id) => new() { ["id"] = id };

    public static async Task<AddressView?> FindAsync(IUnitOfWork unitOfWork, Guid id, CancellationToken cancellationToken) =>
        await unitOfWork.QueryAsync(DatabaseRole.Kernel, $"SELECT {Columns} FROM kernel.address WHERE id = @id", Id(id), Read, cancellationToken) is [var address] ? address : null;

    /// <summary>The first read of a command on an existing address: 404, 412 (R-API-02) and the refusal of an anonymised one (R-DOC-01, D-88), which takes ADDRESS.READ only.</summary>
    public static async Task<Result<AddressView>> ReadForChangeAsync(IUnitOfWork unitOfWork, Guid id, long expectedVersion, CancellationToken cancellationToken)
    {
        AddressView? address = await FindAsync(unitOfWork, id, cancellationToken);
        return address is null ? Error.NotFound(Addresses.NotFound, $"Address {id} does not exist.")
            : address.Version != expectedVersion ? Error.PreconditionFailed(OrganisationErrors.VersionStale, $"Address {id} is at version {address.Version}, not {expectedVersion}.")
            : address.IsAnonymised ? Error.Rule(OrganisationErrors.RuleGuard, Addresses.Anonymised, $"Address {id} was anonymised and can only be read (R-MD-03).")
            : address;
    }

    public static Error Stale(Guid id, long expectedVersion) => Error.PreconditionFailed(OrganisationErrors.VersionStale, $"Address {id} changed since version {expectedVersion} was read.");

    public static Task<IReadOnlyList<AddressView>> ListAsync(IUnitOfWork unitOfWork, Guid partyId, int limit, CancellationToken cancellationToken) =>
        unitOfWork.QueryAsync(DatabaseRole.Kernel, $"SELECT {Columns} FROM kernel.address WHERE party_id = @party ORDER BY valid_from, id LIMIT @limit",
            new Dictionary<string, object?> { ["party"] = partyId, ["limit"] = limit }, Read, cancellationToken);

    /// <summary>Every address of the party that is not anonymised, in id order, for PARTY.ANONYMISE, which holds the party row exclusively (lock order row 1); no limit, since none may be left.</summary>
    public static Task<IReadOnlyList<AddressView>> ToEraseAsync(IUnitOfWork unitOfWork, Guid partyId, CancellationToken cancellationToken) =>
        unitOfWork.QueryAsync(DatabaseRole.Kernel, $"SELECT {Columns} FROM kernel.address WHERE party_id = @party AND NOT is_anonymised ORDER BY id", new Dictionary<string, object?> { ["party"] = partyId }, Read, cancellationToken);

    /// <summary>R-MD-01 (D-88): the start and the postal code of the party's Legal address with the latest valid_from, leaving out <paramref name="exceptId"/> and anonymised ones; two Legal addresses never start on one day (R-MD-02).</summary>
    public static async Task<(BusinessDate ValidFrom, string PostalCode)?> LatestLegalAsync(IUnitOfWork unitOfWork, Guid partyId, Guid exceptId, CancellationToken cancellationToken) =>
        await unitOfWork.QueryAsync(DatabaseRole.Kernel,
            "SELECT valid_from, postal_code FROM kernel.address WHERE party_id = @party AND id <> @id AND is_legal AND NOT is_anonymised ORDER BY valid_from DESC LIMIT 1",
            new Dictionary<string, object?> { ["party"] = partyId, ["id"] = exceptId },
            reader => (new BusinessDate(reader.GetFieldValue<DateOnly>(0)), reader.GetString(1)),
            cancellationToken) is [var latest] ? latest : null;

    /// <summary>R-MD-02: another Legal address of the party whose validity overlaps the given one, with the ranges of ex_address_legal_no_overlap, or null.</summary>
    public static async Task<Guid?> LegalOverlapAsync(IUnitOfWork unitOfWork, AddressView address, CancellationToken cancellationToken) =>
        await unitOfWork.ScalarAsync(DatabaseRole.Kernel,
            """
            SELECT id FROM kernel.address
            WHERE party_id = @party AND id <> @id AND is_legal AND daterange(valid_from, valid_to, '[)') && daterange(CAST(@from AS date), CAST(@to AS date), '[)')
            ORDER BY valid_from LIMIT 1
            """,
            new Dictionary<string, object?> { ["party"] = address.PartyId, ["id"] = address.Id, ["from"] = address.ValidFrom.Value, ["to"] = address.ValidTo?.Value }, cancellationToken) is Guid id ? id : null;

    /// <summary>The codes of the sites, of any company, that name the address, with their company code; one more than a refusal names. Read in installation context, which sees every company (D-79).</summary>
    public static Task<IReadOnlyList<string>> SitesNamingAsync(IUnitOfWork unitOfWork, Guid id, CancellationToken cancellationToken) =>
        unitOfWork.QueryAsync(DatabaseRole.Kernel,
            "SELECT c.code || '/' || s.code FROM kernel.site s JOIN kernel.company c ON c.id = s.company_id WHERE s.address_id = @id ORDER BY c.code, s.code LIMIT @limit",
            new Dictionary<string, object?> { ["id"] = id, ["limit"] = Addresses.MaxNamed + 1 }, reader => reader.GetString(0), cancellationToken);

    /// <summary>
    /// The address row FOR SHARE for a SITE command that names it (lock order row 1, D-88), and whether it is anonymised; an
    /// ADDRESS.ANONYMISE waits for the command and then finds the site, or this lock waits for it.
    /// </summary>
    public static async Task<bool> LockIsAnonymisedAsync(IUnitOfWork unitOfWork, Guid id, CancellationToken cancellationToken) =>
        await unitOfWork.QueryAsync(DatabaseRole.Kernel, "SELECT is_anonymised FROM kernel.address WHERE id = @id FOR SHARE", Id(id), reader => reader.GetBoolean(0), cancellationToken) is [true];

    public static Task InsertAsync(IUnitOfWork unitOfWork, AddressView address, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            """
            INSERT INTO kernel.address (id, party_id, is_legal, is_bill_to, is_ship_to, attention, line1, line2, postal_code, city, region, country_code, valid_from, valid_to, is_anonymised, created_at, created_by, updated_at, updated_by, version)
            VALUES (@id, @party, @legal, @billTo, @shipTo, @attention, @line1, @line2, @postalCode, @city, @region, @country, @from, @to, @anonymised, @now, @by, @now, @by, @version)
            """,
            new Dictionary<string, object?>(Values(address, now, by)) { ["party"] = address.PartyId },
            cancellationToken);

    /// <summary>Lock class 1 (R-LED-08): the plain versioned UPDATE; 0 rows means the version is stale (R-API-02). It changes no column of the key or of the reference to the party.</summary>
    public static Task<int> UpdateAsync(IUnitOfWork unitOfWork, AddressView after, long expectedVersion, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            """
            UPDATE kernel.address
            SET is_legal = @legal, is_bill_to = @billTo, is_ship_to = @shipTo, attention = @attention, line1 = @line1, line2 = @line2, postal_code = @postalCode, city = @city, region = @region,
                country_code = @country, valid_from = @from, valid_to = @to, is_anonymised = @anonymised, updated_at = @now, updated_by = @by, version = @version
            WHERE id = @id AND version = @expected
            """,
            new Dictionary<string, object?>(Values(after, now, by)) { ["expected"] = expectedVersion },
            cancellationToken);

    private static Dictionary<string, object?> Values(AddressView address, DateTimeOffset now, UserId by) => new()
    {
        ["id"] = address.Id,
        ["legal"] = address.Purposes.Contains(AddressPurpose.Legal),
        ["billTo"] = address.Purposes.Contains(AddressPurpose.BillTo),
        ["shipTo"] = address.Purposes.Contains(AddressPurpose.ShipTo),
        ["attention"] = address.Attention,
        ["line1"] = address.Line1,
        ["line2"] = address.Line2,
        ["postalCode"] = address.PostalCode,
        ["city"] = address.City,
        ["region"] = address.Region,
        ["country"] = address.CountryCode.Value,
        ["from"] = address.ValidFrom.Value,
        ["to"] = address.ValidTo?.Value,
        ["anonymised"] = address.IsAnonymised,
        ["now"] = now,
        ["by"] = by.Value,
        ["version"] = address.Version,
    };

    private static AddressView Read(DbDataReader reader) => new(
        reader.GetGuid(0),
        reader.GetGuid(1),
        [.. new[] { (AddressPurpose.Legal, reader.GetBoolean(2)), (AddressPurpose.BillTo, reader.GetBoolean(3)), (AddressPurpose.ShipTo, reader.GetBoolean(4)) }.Where(purpose => purpose.Item2).Select(purpose => purpose.Item1)],
        PartyDetails.OptionalText(reader, 5),
        reader.GetString(6),
        PartyDetails.OptionalText(reader, 7),
        reader.GetString(8),
        reader.GetString(9),
        PartyDetails.OptionalText(reader, 10),
        CountryCode.From(reader.GetString(11)),
        new BusinessDate(reader.GetFieldValue<DateOnly>(12)),
        reader.IsDBNull(13) ? null : new BusinessDate(reader.GetFieldValue<DateOnly>(13)),
        reader.GetBoolean(14),
        reader.GetInt64(15));
}
