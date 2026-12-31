namespace Themis.Kernel.Persistence.Entities.Organisation;

/// <summary>
/// Phase 0 Specification, PartyRole: what one company does with a party, one row per party, company and role type (R-MD-05, D-88), with
/// row-level security on the company (D-79). price_list_id and credit_limit come with sales.
/// </summary>
internal sealed class PartyRole : MasterDataRow
{
    public required Guid PartyId { get; set; }

    public required Guid CompanyId { get; set; }

    public required string RoleType { get; set; }

    public required string Status { get; set; }

    public required string Currency { get; set; }

    public required Guid PaymentTermsId { get; set; }

    public required string PartyPostingGroup { get; set; }

    public required string VatStatus { get; set; }

    public string? Incoterm { get; set; }

    public string? IncotermPlace { get; set; }

    public Guid? DefaultBillToAddressId { get; set; }

    public Guid? DefaultShipToAddressId { get; set; }

    public bool CompleteDeliveryOnly { get; set; }

    public decimal OverDeliveryTolerancePct { get; set; }

    public required DateOnly ValidFrom { get; set; }

    public DateOnly? ValidTo { get; set; }
}
