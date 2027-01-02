using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Contracts.Posting;

/// <summary>Phase 0 Specification, InventoryEntry.movement_type: the movements of Phases 0 to 3; Receipt since milestone 3 step 6 (D-91).</summary>
public enum MovementType
{
    AdjustmentIn,
    AdjustmentOut,
    Issue,
    ReturnIn,
    StatusOut,
    StatusIn,
    Receipt,
}

/// <summary>
/// An account role a movement posts to, with the mapping key the document knows (R-PP-01): the reason code, where the role
/// uses it. The item posting group is never handed over: the posting service adds it from its own read after the company
/// row lock (milestone 2 step 7, P7-1, RR-67).
/// </summary>
public sealed record PostingRole(string AccountRole, ReasonCode? ReasonCode = null);

/// <summary>
/// A document line a new posting moves stock for, in one of three kinds: <see cref="PostingMovement"/>, which has a cost and two accounts,
/// <see cref="StatusMovement"/> (milestone 2 step 10, P10-5), which has neither (R-INV-08), and <see cref="ReceiptMovement"/> (D-91). One posting holds movements
/// of one kind only. The stock status is the line's stored one: for a status move the status the stock leaves. The lot is the
/// line's stored one too, none for an item that is not lot-tracked (milestone 2 step 12, D-76): every entry and balance of the
/// movement carries it.
/// </summary>
public abstract record StockMovement(Guid LineId, int LineNumber, Guid ItemId, Guid WarehouseId, StockStatus StockStatus, UnitCode UnitCode, decimal QuantityBase, Guid? LotId);

/// <summary>
/// A move between two stock statuses of one item in one warehouse (milestone 2 step 10, P10-5; R-INV-08, D-75): the positive base
/// quantity leaves <see cref="StockMovement.StockStatus"/> and enters <see cref="ToStockStatus"/>. The posting service writes a
/// StatusOut and a StatusIn entry for it, both at cost 0, and no journal line.
/// </summary>
public sealed record StatusMovement(
    Guid LineId,
    int LineNumber,
    Guid ItemId,
    Guid WarehouseId,
    StockStatus StockStatus,
    StockStatus ToStockStatus,
    UnitCode UnitCode,
    decimal QuantityBase,
    Guid? LotId = null)
    : StockMovement(LineId, LineNumber, ItemId, WarehouseId, StockStatus, UnitCode, QuantityBase, LotId);

/// <summary>
/// One costed movement of a new posting (milestone 2 step 9, P9-12): the document line it comes from, its item, the stored
/// warehouse and stock status (never re-defaulted from the header, Specification DocumentLine.warehouse_id), the unit the
/// line was entered in, the signed base quantity (positive adds stock, negative removes it) with its movement type, the
/// entered unit cost of an inbound line, and the roles its cost is debited and credited to. The posting service takes the
/// item posting group and every status it relies on from its own read after the company row lock (P7-1, RR-67).
/// </summary>
public sealed record PostingMovement(
    Guid LineId,
    int LineNumber,
    Guid ItemId,
    Guid WarehouseId,
    StockStatus StockStatus,
    UnitCode UnitCode,
    decimal QuantityBase,
    MovementType MovementType,
    decimal? EnteredUnitCost,
    PostingRole Debit,
    PostingRole Credit,
    Guid? LotId = null)
    : StockMovement(LineId, LineNumber, ItemId, WarehouseId, StockStatus, UnitCode, QuantityBase, LotId);

/// <summary>
/// A goods receipt line (milestone 3 step 6, S6-15; E-14): stock that comes in at a given cost, the line net amount in the company
/// currency. The unit is the item's base unit or the code of one of its item units; the posting service checks on its own read that the
/// base quantity is the quantity times that unit's factor, and accepts a Blocked item or warehouse for this kind only (C-28). It chooses
/// the two account roles itself, so no caller names them.
/// </summary>
public sealed record ReceiptMovement(
    Guid LineId,
    int LineNumber,
    Guid ItemId,
    Guid WarehouseId,
    StockStatus StockStatus,
    UnitCode UnitCode,
    decimal Quantity,
    decimal QuantityBase,
    decimal CostAmount,
    Guid? LotId = null)
    : StockMovement(LineId, LineNumber, ItemId, WarehouseId, StockStatus, UnitCode, QuantityBase, LotId);

/// <summary>
/// The rejection codes of the posting's master data guards (Specification, INVENTORY_ADJUSTMENT POST): guards without a
/// rule of their own, rejected under R-DOC-01. The document framework checks them early on its own read; the posting
/// service decides on its read after the company row lock (milestone 2 step 7, RR-67).
/// </summary>
public static class PostingGuardCodes
{
    public const string RuleId = "R-DOC-01";
    public const string CompanyNotActive = "company_not_active";
    public const string ItemNotStocked = "item_not_stocked";
    public const string ItemNotActive = "item_not_active";
    public const string LotRequired = "lot_required";

    /// <summary>A line that names a lot although its item is not lot-tracked (milestone 2 step 12, D-76, P12-8).</summary>
    public const string LotNotAllowed = "lot_not_allowed";

    /// <summary>A line whose lot does not exist or is another item's (D-76, P12-8): the draft commands and the foreign key refuse it first, so only a caller of the posting service can meet it.</summary>
    public const string LotNotOfItem = "lot_not_of_item";

    public const string LineUnitNotBaseUnit = "line_unit_not_base_unit";

    /// <summary>A receipt line whose unit is neither the item's base unit nor the code of one of its item units (D-91).</summary>
    public const string LineUnitNotAllowed = "line_unit_not_allowed";

    /// <summary>A receipt line whose base quantity is not its quantity times the unit's present factor (D-91, R-UOM-01).</summary>
    public const string LineBaseQuantityStale = "line_base_quantity_stale";

    public const string WarehouseNotActive = "warehouse_not_active";

    /// <summary>A manual journal line's account of another chart than the company's (milestone 2 step 11, P11-4, P11-5).</summary>
    public const string AccountOtherChart = "account_other_chart";
}

/// <summary>
/// What the document framework hands the posting service after the command's guards passed and the document row is locked
/// (lock class 1), in one of three kinds (milestone 2 step 9, P9-12; step 11, P11-6): <see cref="NewPosting"/>,
/// <see cref="JournalPosting"/> and <see cref="ReversalPosting"/>. All name the document, its company, the date to post on and whether the user holds FISCAL_PERIOD.POST_SOFT_CLOSED in the
/// document's company (P6-8). The posting service derives its guards from the kind; no caller passes an amount, an account, an
/// entry id or a choice of guards, with one exception (P11-6): a <see cref="JournalPosting"/> hands over the accounts and amounts of
/// the document's own lines, and the posting service decides every guard on them itself. The fiscal period and year are read by the posting service right after its company row
/// lock, where it applies R-LED-04 (P6-1).
/// </summary>
public abstract record PostingRequest(Guid DocumentId, Guid CompanyId, BusinessDate PostingDate, bool MayPostSoftClosed, string JournalDescription);

/// <summary>
/// A document's first posting: the document's currency (compared with the base currency the posting reads under lock class
/// 1b, D-65; the minor units and the rounding mode come from that read too), its document date, the document type whose
/// number series gives the document its number (R-DOC-07), and its movements, all of one kind (P10-5), of movement types the document type declares (D-91, S6-3). The party role goes on every ledger row (C-20). The number follows
/// <see cref="PostingRequest.JournalDescription"/> in the journal entry's description, because it is taken by the posting.
/// </summary>
public sealed record NewPosting(
    Guid DocumentId,
    Guid CompanyId,
    CurrencyCode Currency,
    BusinessDate PostingDate,
    BusinessDate DocumentDate,
    bool MayPostSoftClosed,
    string DocumentNumberSeries,
    string JournalDescription,
    IReadOnlyList<StockMovement> Movements,
    Guid? PartyRoleId = null)
    : PostingRequest(DocumentId, CompanyId, PostingDate, MayPostSoftClosed, JournalDescription);

/// <summary>
/// An Open line of a manual journal as stored on the document (milestone 2 step 11, P11-6): its account and its signed amount in
/// the document's currency, debit positive (D-15). The one place a caller names an account and an amount.
/// </summary>
public sealed record JournalPostingLine(Guid LineId, int LineNumber, Guid AccountId, decimal Amount);

/// <summary>
/// The first posting of a document whose lines are journal lines (milestone 2 step 11, P11-6; D-75): MANUAL_JOURNAL. It has no stock
/// movements by construction, and its document type posts to the general ledger and not to inventory; the posting service refuses
/// one of another type, and a <see cref="NewPosting"/> of such a type, with an exception. Every guard on company, period,
/// currency, balance, precision and accounts is the posting service's (P11-5). <see cref="PostingRequest.JournalDescription"/> is
/// the whole description of the journal entry: the document number is not added to it. The document number comes from the type's series of the
/// posting date's fiscal year (R-DOC-07).
/// </summary>
public sealed record JournalPosting(
    Guid DocumentId,
    Guid CompanyId,
    CurrencyCode Currency,
    BusinessDate PostingDate,
    BusinessDate DocumentDate,
    bool MayPostSoftClosed,
    string DocumentNumberSeries,
    string JournalDescription,
    IReadOnlyList<JournalPostingLine> Lines)
    : PostingRequest(DocumentId, CompanyId, PostingDate, MayPostSoftClosed, JournalDescription);

/// <summary>
/// The reversal of everything a posted document wrote (R-LED-01, D-56, D-74), dated <see cref="PostingRequest.PostingDate"/>.
/// The posting service finds the original entries and journal lines itself, by the document's lines, and tells a status change
/// from a costed document by their to status (P10-8) and a manual journal by the document's type (P11-9).
/// </summary>
public sealed record ReversalPosting(Guid DocumentId, Guid CompanyId, BusinessDate PostingDate, bool MayPostSoftClosed, string JournalDescription)
    : PostingRequest(DocumentId, CompanyId, PostingDate, MayPostSoftClosed, JournalDescription);

/// <summary>An inventory entry the posting wrote and the line it belongs to (a status move writes two for its line, P10-5): the signed cost and the unit cost of that entry; POST stores both on the line (R-DOC-05), a reversal leaves the line as it is.</summary>
public sealed record PostedLine(Guid LineId, Guid InventoryEntryId, MovementType MovementType, decimal CostAmount, decimal UnitCost);

/// <summary>The outcome of a posting: the document number when one was assigned (a reversal assigns none, D-74), the journal entry when one was written (I-08), and every inventory entry of every line (none for a manual journal, P11-6).</summary>
public sealed record PostingOutcome(string? DocumentNumber, Guid? JournalEntryId, string? EntryNumber, IReadOnlyList<PostedLine> Lines);

/// <summary>
/// The kernel posting service (R-LED-05, R-LED-07): the only writer of inventory and journal entries, in the
/// command's single transaction. It locks the company row, the cost states and the stock balances in the lock order
/// (R-LED-08), costs the movements with the moving average algorithm (R-INV-05, R-INV-07, R-INV-09), checks stock
/// (R-INV-03, R-INV-04), resolves the accounts of a new posting (R-PP-01, R-PP-02) or copies the original ones of a
/// reversal (R-PP-03), takes the numbers as the last lock class (R-DOC-07, R-DOC-08) and writes the journal entry, the
/// inventory entries and the cache updates. The document framework updates the document and its lines afterwards and
/// writes the audit and outbox events.
/// </summary>
public interface IPostingService
{
    Task<Result<PostingOutcome>> PostAsync(PostingRequest request, ICommandContext context, CancellationToken cancellationToken);
}
