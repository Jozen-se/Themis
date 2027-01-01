using System.Globalization;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Primitives;
using Themis.Modules.Purchasing.Contracts;
using Themis.Modules.Purchasing.Domain;

namespace Themis.Modules.Purchasing.Application;

/// <summary>
/// The shape checks the module owns, before any statement (RR-51, R-API-05): required members, a quantity above zero, which the document contract
/// leaves to the module, and the fields of the module's own rows. The contract checks the rest of the header and the lines.
/// </summary>
internal static class PurchaseOrderValidation
{
    public const int SupplierItemNumberMaxLength = 40;
    public const int ReasonMaxLength = 500;

    public static IEnumerable<Error> Fields(IPurchaseOrderFields fields)
    {
        if (fields.DocumentDate is null)
        {
            yield return Error.Validation("document_date_required", "A document has a document date.", details: Field("documentDate"));
        }

        foreach (Error error in BusinessDateRange.Check(("documentDate", fields.DocumentDate), ("requestedReceiptDate", fields.RequestedReceiptDate)))
        {
            yield return error;
        }

        if (fields.Incoterm is { } incoterm && !Incoterms.All.Contains(incoterm, StringComparer.Ordinal))
        {
            yield return Error.Validation("incoterm_unknown", $"The incoterm is one of {string.Join(", ", Incoterms.All)}.", details: Field("incoterm"));
        }

        if (Trimmed(fields.IncotermPlace) is { Length: > Incoterms.PlaceMaxLength })
        {
            yield return Error.Validation("incoterm_place_too_long", $"The incoterm place holds at most {Incoterms.PlaceMaxLength} characters.", details: Field("incotermPlace"));
        }

        foreach (Error error in (fields.Lines ?? []).SelectMany(Line))
        {
            yield return error;
        }
    }

    public static string? Trimmed(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>The details of an error: the JSON member it names and, for a line that has a number, the line (RR-133).</summary>
    public static Dictionary<string, string> Field(string field, int? lineNumber = null)
    {
        Dictionary<string, string> details = new(StringComparer.Ordinal) { ["field"] = field };
        if (lineNumber is { } number)
        {
            details["lineNumber"] = number.ToString(CultureInfo.InvariantCulture);
        }

        return details;
    }

    private static IEnumerable<Error> Line(PurchaseOrderLineInput line)
    {
        if (line.LineNumber is null)
        {
            yield return Error.Validation("line_number_required", "A line has a number.", details: Field("lineNumber"));
        }

        if (line.Quantity is null)
        {
            yield return Error.Validation("line_quantity_required", "A line has a quantity.", details: Field("quantity", line.LineNumber));
        }
        else if (line.Quantity <= 0)
        {
            yield return Error.Validation("line_quantity_not_positive", "An order line orders a quantity above zero.", details: Field("quantity", line.LineNumber));
        }

        foreach (Error error in BusinessDateRange.Check(("expectedDate", line.ExpectedDate)))
        {
            yield return error;
        }

        if (line.SupplierItemNumber is { } number && (string.IsNullOrWhiteSpace(number) || number.Trim().Length > SupplierItemNumberMaxLength))
        {
            yield return Error.Validation("supplier_item_number_invalid", $"A supplier item number holds 1 to {SupplierItemNumberMaxLength} characters; leave it out when there is none.", details: Field("supplierItemNumber", line.LineNumber));
        }
    }
}

internal sealed class CreatePurchaseOrderValidator : ICommandValidator<CreatePurchaseOrder>
{
    public IEnumerable<Error> Validate(CreatePurchaseOrder command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.CompanyId == Guid.Empty)
        {
            yield return Error.Validation("company_required", "A purchase order is created in a company.", details: PurchaseOrderValidation.Field("companyId"));
        }

        if (command.SupplierRoleId == Guid.Empty)
        {
            yield return Error.Validation("party_role_required", "A purchase order names a supplier role.", details: PurchaseOrderValidation.Field("supplierRoleId"));
        }

        foreach (Error error in PurchaseOrderValidation.Fields(command))
        {
            yield return error;
        }
    }
}

internal sealed class UpdatePurchaseOrderValidator : ICommandValidator<UpdatePurchaseOrder>
{
    public IEnumerable<Error> Validate(UpdatePurchaseOrder command)
    {
        ArgumentNullException.ThrowIfNull(command);
        return PurchaseOrderValidation.Fields(command);
    }
}

internal sealed class CancelPurchaseOrderValidator : ICommandValidator<CancelPurchaseOrder>
{
    public IEnumerable<Error> Validate(CancelPurchaseOrder command)
    {
        ArgumentNullException.ThrowIfNull(command);
        string? reason = PurchaseOrderValidation.Trimmed(command.Reason);
        if (reason is null)
        {
            yield return Error.Validation("reason_required", "Cancelling an order needs a reason.", details: PurchaseOrderValidation.Field("reason"));
        }
        else if (reason.Length > PurchaseOrderValidation.ReasonMaxLength)
        {
            yield return Error.Validation("reason_too_long", $"A reason holds at most {PurchaseOrderValidation.ReasonMaxLength} characters.", details: PurchaseOrderValidation.Field("reason"));
        }
    }
}
