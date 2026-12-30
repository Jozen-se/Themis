using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Contracts.MasterData;

/// <summary>Phase 0 Specification, ItemUnit: what a unit of an item may be used for.</summary>
public enum ItemUnitPurpose
{
    Sales,
    Purchase,
}

/// <summary>
/// ITEM_UNIT.CREATE (milestone 3 step 2, P32-9, P32-11, D-86): a pack level of an item, where 1 unit is factorToBase base units. The unit
/// code is a unit of measure or a pack code such as BOX, never the item's base unit (400, unit_code_is_base_unit) and unique for the
/// item (R-MD-05, 422 also under a race, RR-45); the factor is above zero; the purposes are Sales, Purchase or both. The command
/// reads the item row FOR SHARE before it writes, so an ITEM.UPDATE of the base unit cannot cross it (R-MD-06). A code is not
/// checked against a list, and an item unit cannot be removed. Installation scope, as the item (D-43), and Normal.
/// </summary>
[CommandRules("D-86", "R-MD-05", "RR-45", "R-MD-06", "R-MON-01", "R-LED-08", "D-43")]
[CommandAudits("ItemUnit")]
[CommandEvents("ITEM_UNIT_CREATED")]
[CommandErrors("item_required", "unit_code_required", "factor_to_base_required", "factor_to_base_not_positive", "value_out_of_range", "purposes_required", "item_unknown", "unit_code_is_base_unit", "item_unit_duplicate")]
[Command("ITEM_UNIT.CREATE")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record CreateItemUnit(
    Guid ItemId,
    UnitCode UnitCode,
    [property: RequiredMember] decimal? FactorToBase,
    [property: RequiredMember] IReadOnlyList<ItemUnitPurpose>? Purposes) : ICommand<ItemUnitView>, IScopedRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>
/// ITEM_UNIT.UPDATE (P32-9 to P32-11, P32-13, D-86): the factor and the purposes on the current version (R-API-02). The item and the unit code
/// are fixed from creation: a request carrying one is invalid input (400, item_unit_key_fixed). The factor is fixed once a line of the
/// item with this unit stands on a document that is neither Draft nor Discarded, a Cancelled line included (R-UOM-01,
/// item_unit_factor_fixed); a different factor needs a new unit code. The purpose Purchase stays while the item's row in any company
/// names the unit as its default purchase unit (R-DOC-01, item_unit_purpose_in_use).
/// </summary>
[CommandRules("D-86", "R-API-02", "R-UOM-01", "R-DOC-01", "R-MON-01", "R-LED-08")]
[CommandAudits("ItemUnit")]
[CommandEvents("ITEM_UNIT_UPDATED")]
[CommandErrors("item_unit_key_fixed", "factor_to_base_required", "factor_to_base_not_positive", "value_out_of_range", "purposes_required", "item_unit_not_found", "version_stale", "item_unit_factor_fixed", "item_unit_purpose_in_use")]
[Command("ITEM_UNIT.UPDATE")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record UpdateItemUnit(
    Guid Id,
    [property: RequiredMember] decimal? FactorToBase,
    [property: RequiredMember] IReadOnlyList<ItemUnitPurpose>? Purposes,
    long ExpectedVersion,
    Guid? ItemId = null,
    UnitCode? UnitCode = null) : ICommand<ItemUnitView>, IVersionedCommand, IScopedRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>An item unit as the commands and queries return it (Specification, ItemUnit): 1 unitCode is factorToBase base units of the item.</summary>
public sealed record ItemUnitView(Guid Id, Guid ItemId, UnitCode UnitCode, Rate FactorToBase, IReadOnlyList<ItemUnitPurpose> Purposes, long Version) : IVersionedResult;

/// <summary>GET /v1/kernel/item-units/{id} (ITEM_UNIT.READ): installation scope; a missing item unit is 404.</summary>
[Query("ITEM_UNIT.READ")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record GetItemUnit(Guid Id) : IQuery<ItemUnitView>, IScopedRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>GET /v1/kernel/item-units?itemId= (ITEM_UNIT.READ): the units of one item ordered by unit code, at most <see cref="Organisation.OrganisationRoutes.ListLimit"/> rows.</summary>
[Query("ITEM_UNIT.READ")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record ListItemUnits(Guid ItemId) : IQuery<IReadOnlyList<ItemUnitView>>, IScopedRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>The item unit routes (P32-9; Build Brief, API conventions).</summary>
public static class ItemUnitRoutes
{
    public const string ItemUnits = "/v1/kernel/item-units";
    public const string ItemUnit = "/v1/kernel/item-units/{id}";
    public const string Update = "/v1/kernel/item-units/{id}/update";

    /// <summary>The command routes the composition root maps through the kernel pipeline.</summary>
    public static IReadOnlyList<ICommandRoute> Commands { get; } =
    [
        new CommandRoute<CreateItemUnit, ItemUnitView>(ItemUnits),
        new CommandRoute<UpdateItemUnit, ItemUnitView>(Update),
    ];
}
