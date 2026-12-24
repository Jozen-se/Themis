using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Posting;

/// <summary>
/// The posting of a manual journal and its reversal (milestone 2 step 11, P11-5 to P11-9; D-75, R-LED-07), after the company row lock
/// of class 1b and the company status check that every kind shares.
/// </summary>
internal sealed partial class InventoryPostingService
{
    public const string NoOpenLines = "no_open_lines";
    public const string TooFewLines = "journal_too_few_lines";
    public const string NotBalanced = "journal_not_balanced";
    public const string PrecisionExceeded = "amount_precision_exceeded";
    public const string AccountNotActive = "account_not_active";
    public const string ControlAccountNotAllowed = "control_account_not_allowed";

    /// <summary>A document type whose lines are journal lines: it posts to the general ledger and not to inventory (I-08, P11-6).</summary>
    private static bool PostsJournalLines(DocumentTypeDefinition type) => type is { PostsGeneralLedger: true, PostsInventory: false };

    /// <summary>
    /// One journal entry with one line per Open line of the document in line number order, or, for a reversal, the original entry's
    /// lines with negated amounts, linked to it (R-LED-01). The guards of a new posting in their order: the number of lines (R-DOC-01,
    /// R-LED-02), the period (R-LED-04), the currency (D-65), the amounts' decimals (R-MON-02) and their sum (R-LED-02), the accounts on
    /// their locked rows, and the series (R-DOC-08); a reversal has the period, the accounts and the series. Locks after class 1b: the accounts,
    /// then the number series (R-LED-08, P11-7); nothing of classes 2 and 3 and no fiscal_period row. A line has no account role,
    /// posting rule, item or warehouse (P11-6), so the INVENTORY sum of I-06 leaves it out.
    /// </summary>
    private async Task<Result<PostingOutcome>> PostJournalAsync(PostingRequest request, JournalPosting? posting, CompanyTerms terms, ICommandContext context, CancellationToken cancellationToken)
    {
        IUnitOfWork unitOfWork = context.UnitOfWork;
        DateTimeOffset now = context.Now;
        UserId by = context.Principal.UserId;
        if (posting is not null && LineCountGuard(posting) is { } tooFew)
        {
            return tooFew;
        }

        Result<FiscalPeriodInfo> period = await PostingPeriodAsync(unitOfWork, request, cancellationToken);
        if (period.IsFailure)
        {
            return Result<PostingOutcome>.Failure(period.Errors);
        }

        if (posting is not null && AmountGuards(posting, terms) is { } refused)
        {
            return refused;
        }

        // P11-9: the original entry, found by the document and checked against its Open lines; no lock, since ledger rows never change (R-LED-06).
        OriginalJournal? original = posting is null
            ? await ReversalStore.JournalOriginalAsync(unitOfWork, request.CompanyId, request.DocumentId, terms.BaseCurrency, cancellationToken)
            : null;
        JournalPostingLine[] lines = [.. (original?.Lines ?? posting!.Lines).OrderBy(line => line.LineNumber)];

        // D-69, R-LED-08 (P11-7): the accounts of every line, FOR SHARE in one statement in id order; the locked rows decide.
        Dictionary<Guid, LockedJournalAccount> accounts = (await LockAccountsAsync(unitOfWork, [.. lines.Select(line => line.AccountId).Distinct()], cancellationToken)).ToDictionary(account => account.Id);
        foreach (JournalPostingLine line in lines)
        {
            LockedJournalAccount account = accounts[line.AccountId];
            if ((original is null ? PostedAccountGuard(line, account, request.CompanyId, terms) : ReversedAccountGuard(line, account)) is { } notAllowed)
            {
                return notAllowed;
            }
        }

        // Last lock class (R-DOC-07, R-DOC-08): the document's gapless number and the journal entry number, both of the posting date's
        // fiscal year and in one statement. A reversal takes no document number and needs no series for one (D-74, P11-9).
        NumberRequest entryNumber = new(DocumentTypes.JournalEntry, period.Value.FiscalYearId);
        Result<IReadOnlyList<NumberTaken>> taken = await _numbers.TakeAsync(unitOfWork, request.CompanyId,
            posting is null ? [entryNumber] : [new NumberRequest(posting.DocumentNumberSeries, period.Value.FiscalYearId), entryNumber], now, by, cancellationToken);
        if (taken.IsFailure)
        {
            return Result<PostingOutcome>.Failure(taken.Errors);
        }

        // R-LED-01: a reversal negates; a stored amount is never 0 (ck_document_line_amount, I-02).
        int sign = original is null ? 1 : -1;
        JournalEntryRow entry = new(EntityId.New(), taken.Value[^1].Number, period.Value.Id, request.JournalDescription, original?.Entry.Id,
            [.. lines.Select((line, index) => new JournalLineRow(EntityId.New(), index + 1, line.AccountId, AccountRole: null, PostingRuleId: null, sign * line.Amount, ItemId: null, WarehouseId: null, line.LineId))]);
        LedgerHeader header = new(request.DocumentId, request.CompanyId, request.PostingDate, original?.Entry.DocumentDate ?? posting!.DocumentDate, terms.BaseCurrency);
        await LedgerStore.InsertJournalEntryAsync(unitOfWork, header, entry, context.CommandId.Value, now, by, cancellationToken);
        await _hook.AfterLedgerWritesAsync(unitOfWork, request.DocumentId, context, cancellationToken);
        return new PostingOutcome(posting is null ? null : taken.Value[0].Number, entry.Id, entry.EntryNumber, []);
    }

    /// <summary>R-LED-02 (P11-5): an entry has at least two lines; none at all is the guard every posting document has (R-DOC-01).</summary>
    private static Error? LineCountGuard(JournalPosting posting) => posting.Lines.Count switch
    {
        0 => Error.Rule("R-DOC-01", NoOpenLines, "Posting needs at least one Open line."),
        1 => Error.Rule("R-LED-02", TooFewLines, "A manual journal needs at least two Open lines; it has one."),
        _ => null,
    };

    /// <summary>The currency, decimals and balance of a new manual journal (P11-5), on the terms read under the company row lock (D-65).</summary>
    private static Error? AmountGuards(JournalPosting posting, CompanyTerms terms)
    {
        if (terms.BaseCurrency != posting.Currency.Value)
        {
            return Error.Rule("R-DOC-01", CurrencyNotBase, $"The document's currency {posting.Currency} is not the company's base currency {terms.BaseCurrency}; discard the draft and create it again.");
        }

        foreach (JournalPostingLine line in posting.Lines.OrderBy(line => line.LineNumber))
        {
            // R-MON-02: refused, never rounded.
            if (DecimalRounding.Scale(DecimalRounding.Trim(line.Amount)) > terms.MinorUnits)
            {
                return Error.Rule("R-MON-02", PrecisionExceeded, $"Line {line.LineNumber}: amount {line.Amount} has more decimals than {terms.BaseCurrency} allows ({terms.MinorUnits}).", LineDetails(line.LineNumber));
            }
        }

        decimal sum = posting.Lines.Sum(line => line.Amount);
        return sum == 0 ? null : Error.Rule("R-LED-02", NotBalanced, $"The Open lines sum to {DecimalRounding.Trim(sum)}; a journal entry sums to 0.");
    }

    /// <summary>The accounts of a new manual journal (P11-5): of the company's chart, Active, and never a control account (R-ACC-01).</summary>
    private static Error? PostedAccountGuard(JournalPostingLine line, LockedJournalAccount account, Guid companyId, CompanyTerms terms)
    {
        if (account.ChartId != terms.ChartOfAccountsId)
        {
            return Error.Rule(PostingGuardCodes.RuleId, PostingGuardCodes.AccountOtherChart, $"Line {line.LineNumber}: account {account.Id} is not in the chart of accounts of company {companyId}.", LineDetails(line.LineNumber));
        }

        if (account.Status != MasterDataStatus.Active)
        {
            return Error.Rule(PostingGuardCodes.RuleId, AccountNotActive, $"Line {line.LineNumber}: account {account.Id} is {account.Status}; a manual journal posts to Active accounts only.", LineDetails(line.LineNumber));
        }

        return account.IsControl
            ? Error.Rule("R-ACC-01", ControlAccountNotAllowed, $"Line {line.LineNumber}: account {account.Id} is a control account; a manual journal never posts to one.", LineDetails(line.LineNumber))
            : null;
    }

    /// <summary>The accounts of a reversal (R-PP-03, D-56, P11-9): Active and Blocked pass; control flag and chart are not checked again.</summary>
    private static Error? ReversedAccountGuard(JournalPostingLine line, LockedJournalAccount account) =>
        account.Status == MasterDataStatus.Inactive
            ? Error.Rule("R-PP-03", AccountInactive, $"Line {line.LineNumber}: the reversal posts to account {account.Id}, which is Inactive; reactivate the account first (a Blocked account takes a reversal, D-56).", LineDetails(line.LineNumber))
            : null;
}
