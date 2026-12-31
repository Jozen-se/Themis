namespace Themis.Kernel.Persistence.Entities.Organisation;

/// <summary>Phase 0 Specification, Address: a party's address with its purposes and validity (R-MD-02, D-88); the exclusion constraint is written in the migration.</summary>
internal sealed class Address : MasterDataRow
{
    public required Guid PartyId { get; set; }

    public bool IsLegal { get; set; }

    public bool IsBillTo { get; set; }

    public bool IsShipTo { get; set; }

    public string? Attention { get; set; }

    public required string Line1 { get; set; }

    public string? Line2 { get; set; }

    public required string PostalCode { get; set; }

    public required string City { get; set; }

    public string? Region { get; set; }

    public required string CountryCode { get; set; }

    public required DateOnly ValidFrom { get; set; }

    public DateOnly? ValidTo { get; set; }

    public bool IsAnonymised { get; set; }
}
