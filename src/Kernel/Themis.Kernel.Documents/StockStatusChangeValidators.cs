using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Documents;

/// <summary>
/// Validation before any business statement (P10-3), as for the inventory adjustment: line numbers are positive and unique, a
/// quantity is above zero and fits its column (RR-46), and a line names a to status other than the status the stock leaves.
/// Whether a quantity fits the item's unit is decided inside the transaction (R-INV-02, a 422).
/// </summary>
internal static class StockStatusChangeValidation
{
    public static IEnumerable<Error> Lines(IReadOnlyList<StockStatusChangeLineInput>? lines)
    {
        HashSet<int> numbers = [];
        foreach (StockStatusChangeLineInput line in lines ?? [])
        {
            if (InventoryAdjustmentValidation.LineNumber(line.LineNumber, numbers) is { } numberError)
            {
                yield return numberError;
            }

            if (line.ItemId == Guid.Empty)
            {
                yield return Error.Validation("line_item_required", "A line names an item.", details: InventoryAdjustmentValidation.LineDetails(line.LineNumber, "itemId"));
            }

            if (line.Quantity is not { } quantity)
            {
                yield return Error.Validation("line_quantity_required", "A line has a quantity.", details: InventoryAdjustmentValidation.LineDetails(line.LineNumber, "quantity"));
            }
            else if (quantity <= 0)
            {
                yield return Error.Validation("line_quantity_not_positive", "A status change moves a quantity above zero.", details: InventoryAdjustmentValidation.LineDetails(line.LineNumber, "quantity"));
            }
            else if (!DecimalBounds.FitsNumeric(quantity, InventoryAdjustmentValidation.QuantityPrecision, InventoryAdjustmentValidation.QuantityScale))
            {
                yield return Error.Validation(InventoryAdjustmentValidation.ValueOutOfRangeCode, $"A quantity holds at most {InventoryAdjustmentValidation.QuantityPrecision - InventoryAdjustmentValidation.QuantityScale} digits before the decimal point.", details: InventoryAdjustmentValidation.LineDetails(line.LineNumber, "quantity"));
            }

            if (line.StockStatus is null)
            {
                yield return Error.Validation("stock_status_required", "A line names the status the stock leaves.", details: InventoryAdjustmentValidation.LineDetails(line.LineNumber, "stockStatus"));
            }

            if (line.ToStockStatus is not { } to)
            {
                yield return Error.Validation("to_stock_status_required", "A line names the status the stock enters.", details: InventoryAdjustmentValidation.LineDetails(line.LineNumber, "toStockStatus"));
            }
            else if (to == line.StockStatus)
            {
                yield return Error.Validation("to_stock_status_same", $"A line moves stock to another status than {line.StockStatus}.", details: InventoryAdjustmentValidation.LineDetails(line.LineNumber, "toStockStatus"));
            }
        }
    }
}

internal sealed class CreateStockStatusChangeValidator : ICommandValidator<CreateStockStatusChange>
{
    public IEnumerable<Error> Validate(CreateStockStatusChange command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.CompanyId == Guid.Empty)
        {
            yield return Error.Validation("company_required", "A stock status change is created in a company.", details: InventoryAdjustmentValidation.LineDetails(null, "companyId"));
        }

        foreach (Error error in InventoryAdjustmentValidation.Header(command.DocumentDate, command.PostingDate, command.ExternalReference).Concat(StockStatusChangeValidation.Lines(command.Lines)))
        {
            yield return error;
        }
    }
}

internal sealed class UpdateStockStatusChangeValidator : ICommandValidator<UpdateStockStatusChange>
{
    public IEnumerable<Error> Validate(UpdateStockStatusChange command)
    {
        ArgumentNullException.ThrowIfNull(command);
        return InventoryAdjustmentValidation.Header(command.DocumentDate, command.PostingDate, command.ExternalReference).Concat(StockStatusChangeValidation.Lines(command.Lines));
    }
}
