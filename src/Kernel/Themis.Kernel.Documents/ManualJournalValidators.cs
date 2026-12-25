using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Documents;

/// <summary>
/// Validation before any business statement (P11-4): the header's description holds 1 to 200 characters after trimming; line numbers
/// are positive and unique; a line names an account and a signed amount (D-15) that is not 0, has at most 4 decimals and fits its
/// column (RR-46); a line description holds at most 200 characters. Whether an amount fits the currency's minor units, and whether
/// the lines balance, is decided at POST (R-MON-02, R-LED-02).
/// </summary>
internal static class ManualJournalValidation
{
    /// <summary>The width of manual_journal.description, document_line.description and journal_entry.description.</summary>
    public const int DescriptionMaxLength = 200;

    public const string DescriptionTooLong = "description_too_long";

    public static IEnumerable<Error> Header(BusinessDate? documentDate, BusinessDate? postingDate, string? description, string? externalReference)
    {
        Dictionary<string, string> field = new(StringComparer.Ordinal) { ["field"] = "description" };
        if (string.IsNullOrWhiteSpace(description))
        {
            yield return Error.Validation("description_required", "A manual journal needs a description.", details: field);
        }
        else if (description.Trim().Length > DescriptionMaxLength)
        {
            yield return Error.Validation(DescriptionTooLong, $"A description holds at most {DescriptionMaxLength} characters.", details: field);
        }

        foreach (Error error in InventoryAdjustmentValidation.Header(documentDate, postingDate, externalReference))
        {
            yield return error;
        }
    }

    public static IEnumerable<Error> Lines(IReadOnlyList<ManualJournalLineInput>? lines)
    {
        HashSet<int> numbers = [];
        foreach (ManualJournalLineInput line in lines ?? [])
        {
            if (InventoryAdjustmentValidation.LineNumber(line.LineNumber, numbers) is { } numberError)
            {
                yield return numberError;
            }

            if (line.AccountId is null || line.AccountId == Guid.Empty)
            {
                yield return Error.Validation("account_required", "A line names an account.", details: InventoryAdjustmentValidation.LineDetails(line.LineNumber, "accountId"));
            }

            if (AmountError(line) is { } amountError)
            {
                yield return amountError;
            }

            if (line.Description is { } description && description.Trim().Length > DescriptionMaxLength)
            {
                yield return Error.Validation(DescriptionTooLong, $"A line description holds at most {DescriptionMaxLength} characters.", details: InventoryAdjustmentValidation.LineDetails(line.LineNumber, "description"));
            }
        }
    }

    private static Error? AmountError(ManualJournalLineInput line)
    {
        if (line.Amount is not { } amount)
        {
            return Error.Validation("line_amount_required", "A line has an amount, debit positive.", details: InventoryAdjustmentValidation.LineDetails(line.LineNumber, "amount"));
        }

        if (amount == 0)
        {
            return Error.Validation("line_amount_zero", "A line's amount is not zero.", details: InventoryAdjustmentValidation.LineDetails(line.LineNumber, "amount"));
        }

        // The column would round a finer amount silently (R-MON-02).
        if (DecimalRounding.Scale(DecimalRounding.Trim(amount)) > InventoryAdjustmentValidation.AmountScale)
        {
            return Error.Validation("line_amount_precision", $"An amount has at most {InventoryAdjustmentValidation.AmountScale} decimals.", details: InventoryAdjustmentValidation.LineDetails(line.LineNumber, "amount"));
        }

        return DecimalBounds.FitsNumeric(amount, InventoryAdjustmentValidation.AmountPrecision, InventoryAdjustmentValidation.AmountScale)
            ? null
            : Error.Validation(InventoryAdjustmentValidation.ValueOutOfRangeCode, $"An amount holds at most {InventoryAdjustmentValidation.AmountPrecision - InventoryAdjustmentValidation.AmountScale} digits before the decimal point.", details: InventoryAdjustmentValidation.LineDetails(line.LineNumber, "amount"));
    }
}

internal sealed class CreateManualJournalValidator : ICommandValidator<CreateManualJournal>
{
    public IEnumerable<Error> Validate(CreateManualJournal command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.CompanyId == Guid.Empty)
        {
            yield return Error.Validation("company_required", "A manual journal is created in a company.", details: InventoryAdjustmentValidation.LineDetails(null, "companyId"));
        }

        foreach (Error error in ManualJournalValidation.Header(command.DocumentDate, command.PostingDate, command.Description, command.ExternalReference).Concat(ManualJournalValidation.Lines(command.Lines)))
        {
            yield return error;
        }
    }
}

internal sealed class UpdateManualJournalValidator : ICommandValidator<UpdateManualJournal>
{
    public IEnumerable<Error> Validate(UpdateManualJournal command)
    {
        ArgumentNullException.ThrowIfNull(command);
        return ManualJournalValidation.Header(command.DocumentDate, command.PostingDate, command.Description, command.ExternalReference).Concat(ManualJournalValidation.Lines(command.Lines));
    }
}
