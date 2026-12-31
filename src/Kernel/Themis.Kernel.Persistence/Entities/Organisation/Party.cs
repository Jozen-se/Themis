namespace Themis.Kernel.Persistence.Entities.Organisation;

/// <summary>Phase 0 Specification, Party: one per real-world entity per installation (R-MD-01); the three duplicate keys are derived (D-73, P8-6).</summary>
internal sealed class Party : MasterDataRow
{
    public required string PartyNumber { get; set; }

    public required string PartyType { get; set; }

    public required string Name { get; set; }

    public string? OrganisationNumber { get; set; }

    public string? VatNumber { get; set; }

    public required string CountryCode { get; set; }

    public string? Language { get; set; }

    public required string Status { get; set; }

    public string? DuplicateKeyOrganisation { get; set; }

    public string? DuplicateKeyVat { get; set; }

    public string? DuplicateKeyName { get; set; }

    /// <summary>D-88: derived from the Legal address with the latest valid_from; only the address commands and ANONYMISE write it.</summary>
    public string? DuplicateKeyPostal { get; set; }

    public bool IsSoleTrader { get; set; }

    public DateTimeOffset? AnonymisedAt { get; set; }
}
