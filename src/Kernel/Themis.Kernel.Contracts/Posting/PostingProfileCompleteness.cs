using System.Globalization;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.MasterData;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Contracts.Posting;

/// <summary>
/// One posting event of the Specification's table (Posting rules per event): its id, the document type that produces it
/// (none for an event that is not tied to one document type: at settlement, or any entry), the account roles its lines
/// resolve, and the item types that can produce it (none for an event whose roles are not keyed by an item).
/// </summary>
public sealed record PostingEventDefinition(string Id, string Description, string? DocumentType, IReadOnlyList<string> Roles, IReadOnlyList<ItemType> ItemTypes);

/// <summary>
/// The posting event catalogue (Specification, Completeness; D-71, P5-3, P5-17): a code list of the posting events E-01 to
/// E-14 with their document types, roles and item types. A role counts for R-PP-05 only when an event whose document type
/// is built resolves it (D-67), and for an item posting group only when an Active ItemCompany row of an item whose type can
/// produce that event uses the group. ROUNDING (E-10, any entry) is not counted while every entry is in the company
/// currency (D-65); it counts from the release that allows postings in a foreign currency (P5-3). A test ties the counted
/// roles to the built events.
/// </summary>
public static class PostingEvents
{
    private static readonly ItemType[] Stocked = [ItemType.Stocked];
    private static readonly ItemType[] AnyItem = [ItemType.Stocked, ItemType.NonStocked, ItemType.Service];

    /// <summary>
    /// The document types whose commands are built in this release and post to the general ledger (D-67): read from the
    /// document type registry (<see cref="DocumentTypes.All"/>, PostsGeneralLedger), never kept by hand, so a later step that
    /// registers a posting document type makes its events' roles count at once. INVENTORY_ADJUSTMENT since milestone 1.
    /// </summary>
    public static IReadOnlySet<string> BuiltDocumentTypes { get; } =
        DocumentTypes.All.Where(type => type.PostsGeneralLedger).Select(type => type.Code).ToHashSet(StringComparer.Ordinal);

    public static IReadOnlyList<PostingEventDefinition> All { get; } =
    [
        new("E-01", "Inventory adjustment in", DocumentTypes.InventoryAdjustment, [AccountRoles.Inventory, AccountRoles.InventoryAdjustment], Stocked),
        new("E-02", "Inventory adjustment out", DocumentTypes.InventoryAdjustment, [AccountRoles.InventoryAdjustment, AccountRoles.Inventory], Stocked),
        new("E-03", "Goods issue", "DELIVERY", [AccountRoles.CostOfGoodsSold, AccountRoles.Inventory], Stocked),
        new("E-04", "Customer invoice", "CUSTOMER_INVOICE", [AccountRoles.Receivables, AccountRoles.Revenue, AccountRoles.OutputVat], AnyItem),
        new("E-05", "Credit note", "CREDIT_NOTE", [AccountRoles.Revenue, AccountRoles.OutputVat, AccountRoles.Receivables], AnyItem),
        new("E-06", "Customer payment", "CUSTOMER_PAYMENT", [AccountRoles.Bank, AccountRoles.Receivables], []),
        new("E-07", "Payment difference within tolerance (at settlement)", null, [AccountRoles.PaymentDifference, AccountRoles.Receivables], []),
        new("E-08", "Customer return", "CUSTOMER_RETURN", [AccountRoles.Inventory, AccountRoles.CostOfGoodsSold], Stocked),
        new("E-09", "Manual journal", "MANUAL_JOURNAL", [], []),
        new("E-10", "Rounding residue (any entry)", null, [AccountRoles.Rounding], []),
        new("E-11", "Realised exchange difference (at settlement)", null, [AccountRoles.Receivables, AccountRoles.RealisedFx], []),
        new("E-12", "VAT settlement", "VAT_SETTLEMENT", [AccountRoles.OutputVat, AccountRoles.VatSettlement], []),
        new("E-13", "Opening open item", "OPENING_OPEN_ITEMS", [AccountRoles.Receivables, AccountRoles.OpeningBalance], []),
        // D-91 (S6-14): not built, because no kernel type posts it; the release that builds the goods receipt's POST derives the built types from the combined catalogue.
        new("E-14", "Goods receipt", "GOODS_RECEIPT", [AccountRoles.Inventory, AccountRoles.GoodsReceivedNotInvoiced], Stocked),
    ];

    /// <summary>The events whose document type is built (D-67).</summary>
    public static IReadOnlyList<PostingEventDefinition> Built { get; } = [.. All.Where(posting => posting.DocumentType is { } type && BuiltDocumentTypes.Contains(type))];

    /// <summary>The counted roles: those of the built events, in catalogue order (D-67, P5-3); in Phase 0 INVENTORY and INVENTORY_ADJUSTMENT.</summary>
    public static IReadOnlyList<string> CountedRoles { get; } = [.. Built.SelectMany(posting => posting.Roles).Distinct(StringComparer.Ordinal)];

    /// <summary>The counted roles an item of the type makes count for its group (P5-17): the roles of the built events it can produce.</summary>
    public static IReadOnlyList<string> CountedRolesFor(ItemType itemType) =>
        [.. Built.Where(posting => posting.ItemTypes.Contains(itemType)).SelectMany(posting => posting.Roles).Distinct(StringComparer.Ordinal)];

    public static bool IsCounted(string accountRole) => CountedRoles.Contains(accountRole, StringComparer.Ordinal);
}

/// <summary>
/// A gap in a company's posting profile (D-71, RR-144): for the company, role and keys, no rule resolves to an Active account
/// from <see cref="From"/> to <see cref="To"/> (exclusive; null means open-ended).
/// </summary>
public sealed record PostingProfileGap(Guid CompanyId, Code CompanyCode, string AccountRole, PostingKeys Keys, BusinessDate From, BusinessDate? To)
{
    public string Describe() =>
        $"company {CompanyCode.Value}, role {AccountRole}, {Keys.Describe()}, from {From}" + (To is { } to ? $" to {to} (exclusive)" : " (open-ended)");
}

/// <summary>A change the completeness check applies before it looks for gaps (step 5 brief, item 3): one pending change at most.</summary>
public abstract record PendingProfileChange;

/// <summary>An Active ItemCompany row about to use the group in the company, for an item of the type (ITEM.CREATE; step 7's activations).</summary>
public sealed record PendingItemActivation(Code ItemPostingGroup, ItemType ItemType) : PendingProfileChange;

/// <summary>A rule about to end at <see cref="ValidTo"/> (exclusive), as POSTING_PROFILE_RULE.END sets it.</summary>
public sealed record PendingRuleEnd(Guid RuleId, BusinessDate ValidTo) : PendingProfileChange;

/// <summary>
/// The completeness check of D-71 (step 5 brief, item 3; P5-2, P5-5, P5-17; RR-144), implemented once by the posting
/// capability next to <see cref="IPostingRuleActivity"/>. For the company, every item posting group active there (an Active
/// ItemCompany row uses it), every role counted for that group and every value of the role's other keys, resolution must
/// find a rule whose account is Active on every date from the first day of the company's earliest fiscal period that is
/// not Closed onwards, with no end, dates inside Closed periods excepted; a company with no such period has an empty
/// horizon. With no pending change the whole company is checked (step 6's VALIDATE_POSTING_PROFILE); with one, the check
/// covers what the change touches: the group and the roles an activation makes count, or the role and the groups an ending
/// rule can cover, and returns every gap in that slice after the change, gaps that were already there included. The caller holds the company row lock (class 1b) before it calls, so the reads are final (P5-19).
/// </summary>
public interface IPostingProfileCompleteness
{
    Task<IReadOnlyList<PostingProfileGap>> FindGapsAsync(IUnitOfWork unitOfWork, Guid companyId, PendingProfileChange? change, CancellationToken cancellationToken);
}

/// <summary>The R-PP-05 rejection of a command that would make the posting profile incomplete (D-71, P5-6).</summary>
public static class PostingProfileIncomplete
{
    public const string RuleId = "R-PP-05";
    public const string Code = "posting_profile_incomplete";

    /// <summary>One 422 naming every gap: company, role, keys and dates; the details carry the count.</summary>
    public static Error For(IReadOnlyList<PostingProfileGap> gaps, string action)
    {
        ArgumentNullException.ThrowIfNull(gaps);
        Dictionary<string, string> details = new(StringComparer.Ordinal) { ["gaps"] = gaps.Count.ToString(CultureInfo.InvariantCulture) };
        return Error.Rule(RuleId, Code, $"{action} would leave the posting profile incomplete: {string.Join("; ", gaps.Select(gap => gap.Describe()))} (R-PP-05, D-71).", details);
    }
}
