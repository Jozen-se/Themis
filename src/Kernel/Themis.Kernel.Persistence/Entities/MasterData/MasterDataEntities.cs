using Themis.Kernel.Persistence.Entities.Organisation;

namespace Themis.Kernel.Persistence.Entities.MasterData;

/// <summary>Phase 0 Specification, UnitOfMeasure: the global reference list, seeded by migration (Reference data).</summary>
internal sealed class UnitOfMeasure : MasterDataRow
{
    public required string Code { get; set; }

    public required string Name { get; set; }

    public required string Dimension { get; set; }

    public required int Decimals { get; set; }
}

/// <summary>Phase 0 Specification, Currency: reference data seeded by migration; minor units drive rounding (R-MON-02).</summary>
internal sealed class Currency : MasterDataRow
{
    public required string Code { get; set; }

    public required string Name { get; set; }

    public required int MinorUnits { get; set; }
}

/// <summary>Phase 0 Specification, Posting groups: the item posting group list (code, name) the posting profile keys on (R-PP-01).</summary>
internal sealed class ItemPostingGroup : MasterDataRow
{
    public required string Code { get; set; }

    public required string Name { get; set; }
}

/// <summary>Phase 0 Specification, Item: installation-wide identity (D-43); item number unique per installation (R-MD-05).</summary>
internal sealed class Item : MasterDataRow
{
    public required string ItemNumber { get; set; }

    public required string Description { get; set; }

    public required string ItemType { get; set; }

    public required string BaseUnit { get; set; }

    public required string LotTracking { get; set; }

    public Guid? AttributeTemplateId { get; set; }

    public decimal? NetWeightKg { get; set; }

    public decimal? SalesMultiple { get; set; }

    public decimal? MinOrderQty { get; set; }
}

/// <summary>Phase 0 Specification, Lot (milestone 2 step 12, D-76): a lot of a lot-tracked item, installation-wide; the number unique per item (R-MD-05). The certificate is an attachment bound to the lot (milestone 3 step 4, D-89).</summary>
internal sealed class Lot : MasterDataRow
{
    public required Guid ItemId { get; set; }

    public required string LotNumber { get; set; }

    public string? HeatNumber { get; set; }

    public string? SupplierLotNumber { get; set; }

    public DateOnly? ManufacturedOn { get; set; }

    public DateOnly? ExpiresOn { get; set; }

    public required string Status { get; set; }

    public Guid? CertificateAttachmentId { get; set; }
}

/// <summary>Phase 0 Specification, ItemCompany: one row per item and company (D-43), unique pair (R-MD-05).</summary>
internal sealed class ItemCompany : MasterDataRow
{
    public required Guid ItemId { get; set; }

    public required Guid CompanyId { get; set; }

    public required string Status { get; set; }

    public required string ItemPostingGroup { get; set; }

    public required string TaxClass { get; set; }

    public required string CostingMethod { get; set; }

    public required bool SalesAllowed { get; set; }

    public required bool PurchaseAllowed { get; set; }

    public Guid? DefaultWarehouseId { get; set; }

    public string? DefaultSalesUnit { get; set; }

    public string? DefaultPurchaseUnit { get; set; }

    public decimal? ReorderPoint { get; set; }

    public decimal? ReorderQuantity { get; set; }

    public decimal? SafetyStock { get; set; }

    public int? LeadTimeDays { get; set; }

    public Guid? PreferredSupplierRoleId { get; set; }
}

/// <summary>Phase 0 Specification, ItemUnit (milestone 3 step 2, D-86): a pack level of an item, installation-wide; the unit code unique for the item (R-MD-05), never the item's base unit; 1 unit = factor_to_base base units.</summary>
internal sealed class ItemUnit : MasterDataRow
{
    public required Guid ItemId { get; set; }

    public required string UnitCode { get; set; }

    public required decimal FactorToBase { get; set; }

    public required bool ForSales { get; set; }

    public required bool ForPurchase { get; set; }
}

/// <summary>Phase 0 Specification, PaymentTerms (milestone 3 step 2, D-86): installation-wide; the code is unique (R-MD-05) and fixed from creation.</summary>
internal sealed class PaymentTerms : MasterDataRow
{
    public required string Code { get; set; }

    public required string Name { get; set; }

    public required int NetDays { get; set; }

    public required string Basis { get; set; }
}

/// <summary>Phase 0 Specification, ExchangeRate (milestone 3 step 2, D-86): 1 from_currency = rate x to_currency; unique per pair, date and type (R-MD-05).</summary>
internal sealed class ExchangeRate : MasterDataRow
{
    public required string FromCurrency { get; set; }

    public required string ToCurrency { get; set; }

    public required DateOnly RateDate { get; set; }

    public required decimal Rate { get; set; }

    public required string RateType { get; set; }

    public string? Source { get; set; }
}
