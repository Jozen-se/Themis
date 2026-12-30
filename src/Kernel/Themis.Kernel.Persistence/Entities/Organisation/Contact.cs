namespace Themis.Kernel.Persistence.Entities.Organisation;

/// <summary>Phase 0 Specification, Contact: a contact person of a party with four purposes and a status (D-88).</summary>
internal sealed class Contact : MasterDataRow
{
    public required Guid PartyId { get; set; }

    public required string Name { get; set; }

    public string? Email { get; set; }

    public string? Phone { get; set; }

    public string? JobTitle { get; set; }

    public bool ForOrdering { get; set; }

    public bool ForInvoicing { get; set; }

    public bool ForDelivery { get; set; }

    public bool ForCertificates { get; set; }

    public required string Status { get; set; }

    public bool IsAnonymised { get; set; }
}
