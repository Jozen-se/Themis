using System.Globalization;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Contracts.Settings;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Documents;

/// <summary>A line of a draft request, whatever its document type: a stock status change names a to status, an inventory adjustment may name an entered unit cost, and both may name a lot (D-76).</summary>
internal sealed record DraftLine(int LineNumber, Guid ItemId, decimal Quantity, Guid? WarehouseId, StockStatus StockStatus, StockStatus? ToStockStatus, decimal? EnteredUnitCost, Guid? LotId);

/// <summary>
/// What the draft commands of the stock document types share (milestone 1 step 7; moved out of the inventory adjustment handlers
/// unchanged in milestone 2 step 10): resolving the header's warehouse and every line against the company, and matching an
/// UPDATE's lines by number. Unknown references and references to another company are 400s with their own code and no ruleId, found
/// inside the transaction and therefore stored as the key's result; the database constraints are the second line of defence (Build
/// Brief, Errors). A quantity finer than the item's base unit allows is R-INV-02 (422, code quantity_precision).
/// </summary>
internal static class DocumentDrafts
{
    public const string LineLimitExceeded = "line_limit_exceeded";

    /// <summary>
    /// RR-54: more lines than the effective document.max_lines at the installation or the company is a 400, read inside the
    /// transaction so the rejection is stored as the key's result, like an unknown reference; it is not R-SET-01.
    /// </summary>
    public static async Task<Error?> LineLimitErrorAsync(ISettingsReader settings, IUnitOfWork unitOfWork, Guid companyId, int lineCount, CancellationToken cancellationToken)
    {
        int limit = await settings.GetIntegerAsync(unitOfWork, SettingKeys.DocumentMaxLines, SettingTarget.ForCompany(companyId), cancellationToken);
        return lineCount > limit
            ? Error.Validation(LineLimitExceeded, $"A document holds at most {limit} lines here; {lineCount} were given.", details: new Dictionary<string, string>(StringComparer.Ordinal) { ["field"] = "lines", ["limit"] = limit.ToString(System.Globalization.CultureInfo.InvariantCulture) })
            : null;
    }

    public static async Task<Result<Guid?>> ResolveHeaderWarehouseAsync(IUnitOfWork unitOfWork, Guid companyId, Guid? warehouseId, CancellationToken cancellationToken)
    {
        if (warehouseId is not { } warehouse)
        {
            return (Guid?)null;
        }

        if (await DocumentStore.WarehouseAsync(unitOfWork, warehouse, cancellationToken) is not { } found)
        {
            return Error.Validation("warehouse_unknown", $"Warehouse {warehouse} does not exist.");
        }

        if (found.CompanyId != companyId)
        {
            return Error.Validation("warehouse_other_company", $"Warehouse {warehouse} belongs to another company.");
        }

        // R-DOC-01 (milestone 2 step 7, P7-6): a plain check; POST decides on its read after the company row lock.
        return found.Status == MasterDataStatus.Active
            ? warehouse
            : Error.Rule(PostingGuardCodes.RuleId, PostingGuardCodes.WarehouseNotActive, $"Warehouse {warehouse} is {found.Status}; a draft names only an Active warehouse.");
    }

    /// <summary>The lines as they will be stored: item snapshot, base unit, quantity at the unit's decimals, warehouse from the line or the header.</summary>
    public static async Task<Result<IReadOnlyList<DocumentLineRow>>> ResolveLinesAsync(IUnitOfWork unitOfWork, Guid documentId, Guid companyId, Guid? headerWarehouse, IReadOnlyList<DraftLine> inputs, CancellationToken cancellationToken)
    {
        List<DocumentLineRow> lines = [];
        foreach (DraftLine input in inputs)
        {
            Dictionary<string, string> details = new(StringComparer.Ordinal) { ["lineNumber"] = input.LineNumber.ToString(CultureInfo.InvariantCulture) };

            // D-43: the item must be set up in the document's company; the line references its ItemCompany row.
            ItemSnapshot? item = await DocumentStore.ItemInCompanyAsync(unitOfWork, input.ItemId, companyId, cancellationToken);
            if (item is null)
            {
                return Error.Validation("line_item_unknown", $"Line {input.LineNumber}: item {input.ItemId} is not set up in company {companyId}.", details: With(details, "itemId"));
            }

            // R-INV-02: a quantity in the base unit carries at most the unit's decimals; a finer value is a rule violation (422).
            if (!Quantity.FitsUnit(input.Quantity, item.UnitDecimals))
            {
                return Error.Rule("R-INV-02", Quantity.PrecisionCode, $"Line {input.LineNumber}: quantity {input.Quantity} has more decimals than unit {item.BaseUnit} allows ({item.UnitDecimals}).", With(details, "quantity"));
            }

            // R-DOC-01 (milestone 2 step 7, P7-6): a plain check on the item's row in the company; POST decides after the company row lock.
            if (item.Status != MasterDataStatus.Active)
            {
                return Error.Rule(PostingGuardCodes.RuleId, PostingGuardCodes.ItemNotActive, $"Line {input.LineNumber}: item {input.ItemId} is {item.Status} in the company; a draft line names only an Active item.", With(details, "itemId"));
            }

            // D-76 (P12-7): a named lot is the item's; whether the item needs one is decided at POST. A lot is never deleted and keeps
            // its item, so the answer holds without a lock.
            if (input.LotId is { } lot)
            {
                if (await DocumentStore.LotItemAsync(unitOfWork, lot, cancellationToken) is not { } lotItem)
                {
                    return Error.Validation("line_lot_unknown", $"Line {input.LineNumber}: lot {lot} does not exist.", details: With(details, "lotId"));
                }

                if (lotItem != input.ItemId)
                {
                    return Error.Validation("line_lot_other_item", $"Line {input.LineNumber}: lot {lot} belongs to another item than {input.ItemId}.", details: With(details, "lotId"));
                }
            }

            Guid? warehouseId = input.WarehouseId ?? headerWarehouse;
            if (warehouseId is not { } warehouse)
            {
                return Error.Validation("line_warehouse_required", $"Line {input.LineNumber}: a stock line names a warehouse, on the line or on the header.", details: With(details, "warehouseId"));
            }

            if (input.WarehouseId is not null)
            {
                if (await DocumentStore.WarehouseAsync(unitOfWork, warehouse, cancellationToken) is not { } found)
                {
                    return Error.Validation("line_warehouse_unknown", $"Line {input.LineNumber}: warehouse {warehouse} does not exist.", details: With(details, "warehouseId"));
                }

                if (found.CompanyId != companyId)
                {
                    return Error.Validation("line_warehouse_other_company", $"Line {input.LineNumber}: warehouse {warehouse} belongs to another company.", details: With(details, "warehouseId"));
                }

                // R-DOC-01 (milestone 2 step 7, P7-6): a plain check; the header's warehouse was checked when it was resolved.
                if (found.Status != MasterDataStatus.Active)
                {
                    return Error.Rule(PostingGuardCodes.RuleId, PostingGuardCodes.WarehouseNotActive, $"Line {input.LineNumber}: warehouse {warehouse} is {found.Status}; a draft line names only an Active warehouse.", With(details, "warehouseId"));
                }
            }

            // Milestone 1: the base unit only, so the base quantity is the quantity (factor 1); costs are set at posting (step 8).
            decimal quantity = DecimalRounding.AtScale(input.Quantity, item.UnitDecimals);
            lines.Add(new DocumentLineRow(EntityId.New(), documentId, input.LineNumber, LineStatus.Open, input.ItemId, item.Description, quantity, item.BaseUnit, quantity, warehouse, input.StockStatus,
                input.EnteredUnitCost is { } cost ? DecimalRounding.Trim(cost) : null, UnitCost: null, CostAmount: null, Version: 1, item.UnitDecimals, input.ToStockStatus, input.LotId));
        }

        return lines;
    }

    /// <summary>
    /// Specification, shared rules: the wanted lines against the stored ones by line number. A new number inserts, a changed line
    /// updates, a line left out becomes Cancelled, a cancelled number given again reopens; nothing is deleted. One audit event per
    /// changed line (R-AUD-01). Returns the lines as stored, without the Cancelled ones, and the line events.
    /// </summary>
    public static async Task<(IReadOnlyList<DocumentLineRow> Stored, IReadOnlyList<DocumentLineEvent> Events)> MergeLinesAsync(ICommandContext context, Guid documentId, Guid companyId, IReadOnlyList<DocumentLineRow> wanted, CancellationToken cancellationToken)
    {
        IUnitOfWork unitOfWork = context.UnitOfWork;
        DateTimeOffset now = context.Now;
        UserId by = context.Principal.UserId;
        IReadOnlyList<DocumentLineRow> existing = await DocumentStore.LinesAsync(unitOfWork, documentId, cancellationToken);
        Dictionary<int, DocumentLineRow> byNumber = existing.ToDictionary(line => line.LineNumber);
        List<DocumentLineEvent> lineEvents = [];
        List<DocumentLineRow> stored = [];
        foreach (DocumentLineRow line in wanted)
        {
            if (!byNumber.Remove(line.LineNumber, out DocumentLineRow? current))
            {
                await DocumentStore.InsertLineAsync(unitOfWork, companyId, line, now, by, cancellationToken);
                Record(context, lineEvents, null, line, LineChange.Inserted);
                stored.Add(line);
                continue;
            }

            if (current.LineStatus == LineStatus.Cancelled)
            {
                DocumentLineRow reopened = line with { Id = current.Id, Version = current.Version + 1 };
                await DocumentStore.UpdateLineAsync(unitOfWork, reopened, now, by, cancellationToken);
                Record(context, lineEvents, current, reopened, LineChange.Reopened);
                stored.Add(reopened);
                continue;
            }

            DocumentLineRow kept = line with { Id = current.Id, LineStatus = current.LineStatus, UnitCost = current.UnitCost, CostAmount = current.CostAmount, Version = current.Version };
            if (DocumentAudit.SameContent(current, kept))
            {
                stored.Add(current);
                continue;
            }

            DocumentLineRow changed = kept with { Version = current.Version + 1 };
            await DocumentStore.UpdateLineAsync(unitOfWork, changed, now, by, cancellationToken);
            Record(context, lineEvents, current, changed, LineChange.Changed);
            stored.Add(changed);
        }

        foreach (DocumentLineRow left in byNumber.Values.Where(line => line.LineStatus != LineStatus.Cancelled))
        {
            DocumentLineRow cancelled = left with { LineStatus = LineStatus.Cancelled, Version = left.Version + 1 };
            await DocumentStore.UpdateLineAsync(unitOfWork, cancelled, now, by, cancellationToken);
            Record(context, lineEvents, left, cancelled, LineChange.Cancelled);
        }

        return (stored, lineEvents);
    }

    internal static string? Trimmed(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>The header's and the extension's changed fields in one payload; the extension's fields never collide with the header's except version, which is the header's.</summary>
    internal static IReadOnlyDictionary<string, FieldChange> Merge(IReadOnlyDictionary<string, FieldChange> header, IReadOnlyDictionary<string, FieldChange> extension)
    {
        Dictionary<string, FieldChange> merged = new(header, StringComparer.Ordinal);
        foreach ((string field, FieldChange change) in extension)
        {
            merged.TryAdd(field, change);
        }

        return merged;
    }

    private static void Record(ICommandContext context, List<DocumentLineEvent> events, DocumentLineRow? before, DocumentLineRow after, LineChange change)
    {
        IReadOnlyDictionary<string, FieldChange> changes = DocumentAudit.LineChanges(before, after);
        context.Audit.Record(DocumentAudit.LineEntity, after.Id, changes);
        events.Add(new DocumentLineEvent(after.Id, after.LineNumber, change, changes));
    }

    private static Dictionary<string, string> With(Dictionary<string, string> details, string field)
    {
        details["field"] = field;
        return details;
    }
}
