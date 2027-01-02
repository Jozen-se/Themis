using System.Data.Common;
using System.Globalization;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.MasterData;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Posting;

/// <summary>
/// The kernel posting service (R-LED-05, R-LED-07; milestone 1 step 8, made general in milestone 2 step 9, P9-12). It takes a
/// <see cref="NewPosting"/>, a <see cref="JournalPosting"/> or a <see cref="ReversalPosting"/> after the document framework ran the guards and locked the document
/// row (class 1), and derives its guards from that kind. For both, in this order: it reads the company row FOR SHARE (class 1b,
/// D-65), taking the base currency, its minor units, the rounding mode and the company status from that locked read, and refuses
/// an Inactive company (R-DOC-01, P7-7); reads the lines' master data in the next statement and applies the guards of the kind
/// there (P7-1, P7-6, RR-67, P9-4); resolves the posting date's fiscal period in its own statement and applies R-LED-04 (P6-1,
/// P6-8): an Open period posts, a SoftClosed one only with FISCAL_PERIOD.POST_SOFT_CLOSED, a Closed one or a date in no period is
/// rejected; no fiscal_period row is locked beyond the foreign key's KEY SHARE. It then takes the locks of classes 2 and 3 in the
/// lock order (R-LED-08), so every stock and cost check runs on locked rows; costs the lines with the moving average algorithm in
/// the company's rounding mode (RR-74, R-MON-02), carrying the cost state and stock from line to line (R-INV-05, R-INV-07,
/// R-INV-09); refuses a line that would take its balance key below 0, Available stock less its reservations (R-INV-03, R-INV-04);
/// builds the one journal entry in memory (D-15); locks the accounts it posts to FOR SHARE and decides on the status read there
/// (the lock class just before the number series, D-69); takes the numbers as the last lock class, the journal entry series only
/// when a journal entry is written (R-DOC-07, R-DOC-08, D-52); then writes the journal entry with its lines, the inventory entries
/// (one per costed line, referencing the entry when the cost is not 0, R-INV-06; a zero-cost line writes no journal lines, I-02, I-08) and
/// the cache updates. Ledger rows carry the command id, time and user (D-51). Nothing on a ledger table is updated afterwards
/// (R-LED-06).
/// <para>
/// A new posting works its movements in line order, resolves both accounts of every movement with a non-zero cost (R-PP-01, R-PP-02,
/// D-49; each role and set of keys once per posting, P9-14; E-01, E-02) and posts to Active accounts only. A reversal (D-56, D-74)
/// finds the original entries and journal lines itself after class 3, brings stock back at the amount copied from the original
/// entry and then takes stock out at the algorithm's cost (P9-3, P9-6), copies account, role and rule from the original journal
/// lines (R-PP-03) and may post to a Blocked account, never to an Inactive one. The reversal of a document that declares Receipt follows
/// the mirror rule instead (D-91): stock out at the receipt's own cost as far as the value on hand allows, the accrual undone exactly, and
/// the rest in a difference line, which is the one line a reversal resolves (C-21).
/// </para>
/// <para>
/// A status change (milestone 2 step 10; R-INV-08, D-75) takes the same guards and locks, with the balance rows of both keys of
/// every line, and runs no costing: per line a StatusOut and a StatusIn entry at cost 0, no account, no journal entry and no
/// JOURNAL_ENTRY number. The cost state rows are locked and not written (P10-6, P10-7). Its reversal works the lines in
/// descending line number order with two linked entries per line (P10-8).
/// </para>
/// <para>
/// A manual journal and its reversal (milestone 2 step 11; D-75) share the company lock, the period check, the account lock and the
/// number series with the others and take no lock of classes 2 and 3; they are in InventoryPostingService.Journals.cs.
/// </para>
/// </summary>
internal sealed partial class InventoryPostingService : IPostingService
{
    public const string StockInsufficient = "stock_insufficient";
    public const string SeriesMissing = "number_series_missing";
    public const string AmountOutOfRange = "amount_out_of_range";
    public const string CurrencyNotBase = "document_currency_not_base_currency";
    public const string ReversalWithoutOriginalAccounts = "reversal_without_original_accounts";
    public const string AccountInactive = "account_inactive";

    /// <summary>E-14 (D-91): the two roles of a goods receipt line, chosen here and by no caller.</summary>
    private static readonly PostingRole Stock = new(AccountRoles.Inventory);
    private static readonly PostingRole Accrual = new(AccountRoles.GoodsReceivedNotInvoiced);

    private const string NumericValueOutOfRange = "22003";

    private readonly IAccountResolver _accounts;
    private readonly INumberSeriesService _numbers;
    private readonly IOrganisationReader _organisation;
    private readonly IPostingHook _hook;
    private readonly IPostingLockSeam _seam;
    private readonly DocumentTypeCatalogue _types;

    public InventoryPostingService(IAccountResolver accounts, INumberSeriesService numbers, IOrganisationReader organisation, IPostingHook hook, IPostingLockSeam seam, DocumentTypeCatalogue types)
    {
        _accounts = accounts;
        _numbers = numbers;
        _organisation = organisation;
        _hook = hook;
        _seam = seam;
        _types = types;
    }

    public async Task<Result<PostingOutcome>> PostAsync(PostingRequest request, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(context);
        Result<PostingOutcome> outcome;
        try
        {
            outcome = await PostCoreAsync(request, context, cancellationToken);
        }
        catch (LedgerOverflow)
        {
            // RR-83: an amount that overflows its ledger or cache column is the posting's rejection under R-DOC-01 (the
            // Specification's shared rule for guards without their own rule). The statement failed, so the transaction is
            // aborted: no role reset here (RR-62), and the dispatcher's rollback to its savepoint clears the state.
            return OutOfRange();
        }

        // RR-62: hands the connection back as themis_app on successful return.
        await KernelServiceRole.ResetAsync(context.UnitOfWork, cancellationToken);
        return outcome;
    }

    private static Error OutOfRange(Dictionary<string, string>? details = null) =>
        Error.Rule("R-DOC-01", AmountOutOfRange, "An amount computed by the posting exceeds the range of the column that stores it.", details);

    private async Task<Result<PostingOutcome>> PostCoreAsync(PostingRequest request, ICommandContext context, CancellationToken cancellationToken)
    {
        IUnitOfWork unitOfWork = context.UnitOfWork;
        DateTimeOffset now = context.Now;
        UserId by = context.Principal.UserId;
        NewPosting? posting = request as NewPosting;
        JournalPosting? journal = request as JournalPosting;
        if (posting is null && journal is null && request is not ReversalPosting)
        {
            throw new ArgumentException($"{request.GetType().Name} is not a kind of posting this service knows (P9-12).", nameof(request));
        }

        // P10-5: a caller's mistake, not a rejection; checked before any lock.
        if (posting is not null && posting.Movements.OfType<StatusMovement>().ToArray() is { Length: > 0 } statusMovements
            && (statusMovements.Length != posting.Movements.Count || statusMovements.Any(movement => movement.QuantityBase <= 0 || movement.ToStockStatus == movement.StockStatus)))
        {
            throw new ArgumentException("A posting holds costed movements or status moves, never both, and a status move takes a positive quantity to another status (P10-5).", nameof(request));
        }

        // D-91 (S6-15): a receipt line brings stock in, at a cost of 0 or more; the same mistakes of a caller.
        if (posting is not null && posting.Movements.OfType<ReceiptMovement>().ToArray() is { Length: > 0 } receipts
            && (receipts.Length != posting.Movements.Count || receipts.Any(movement => movement.QuantityBase <= 0 || movement.CostAmount < 0)))
        {
            throw new ArgumentException("A posting of receipt lines holds nothing else, and a receipt line has a quantity above 0 and a cost of 0 or more (D-91).", nameof(request));
        }

        // P11-6: a document posts either stock movements or journal lines, as its type says; the other kind is a caller's mistake.
        if ((posting?.DocumentNumberSeries ?? journal?.DocumentNumberSeries) is { } documentType && PostsJournalLines(_types.Get(documentType)) != journal is not null)
        {
            throw new ArgumentException($"A {documentType} document is not posted by a {request.GetType().Name}: stock movements and journal lines never mix (P11-6).", nameof(request));
        }

        // D-91 (S6-3): the registry says what a posting of the type may write into the inventory; anything else is a caller's mistake.
        if (posting?.Movements.SelectMany(TypesOf).Except(_types.Get(posting.DocumentNumberSeries).MovementTypes).ToArray() is { Length: > 0 } undeclared)
        {
            throw new ArgumentException($"The type {posting.DocumentNumberSeries} does not declare the movement type {string.Join(", ", undeclared)} (D-91).", nameof(request));
        }

        // R-LED-08, class 1b (D-65): the company row FOR SHARE, after the document row and before ItemCostState; the base
        // currency and the rounding mode come from that locked row and the minor units from the currency row read right
        // after it, never from an earlier read, so a COMPANY.UPDATE of them cannot cross this posting: its versioned
        // UPDATE waits behind the share lock, and its R-MD-06 checks then see these entries.
        await _seam.BeforeCompanyLockAsync(request.DocumentId, request.CompanyId, cancellationToken);
        CompanyTerms terms = await LedgerStore.LockCompanyTermsAsync(unitOfWork, request.CompanyId, cancellationToken);
        await _seam.AfterCompanyLockAsync(request.DocumentId, request.CompanyId, cancellationToken);

        // R-DOC-01 (P7-7): an Inactive company posts nothing; the status comes from the class 1b statement itself.
        if (terms.Status != CompanyStatus.Active)
        {
            return Error.Rule(PostingGuardCodes.RuleId, PostingGuardCodes.CompanyNotActive, $"Company {request.CompanyId} is {terms.Status}; an Inactive company posts nothing until it is reactivated.");
        }

        // P11-6, P11-9: a manual journal by its request, its reversal by the document's type, read before any line is.
        DocumentTypeDefinition? reversed = request is ReversalPosting ? await ReversalStore.DocumentTypeAsync(unitOfWork, _types, request.CompanyId, request.DocumentId, cancellationToken) : null;
        if (journal is not null || (reversed is not null && PostsJournalLines(reversed)))
        {
            return await PostJournalAsync(request, journal, terms, context, cancellationToken);
        }

        // The movements in the order they are worked: a new posting's in line order, a reversal's from the document's posted lines (P9-3).
        IReadOnlyList<StockMovement> movements = posting is null ? [] : [.. posting.Movements.OrderBy(movement => movement.LineNumber)];
        (IReadOnlyList<StockLine> lines, IReadOnlyList<StatusMove> moves) = posting is null
            ? await ReversalStore.LinesAsync(unitOfWork, request.CompanyId, request.DocumentId, cancellationToken)
            : new ReversalLines(
                [.. movements.Where(movement => movement is not StatusMovement).Select(movement => new StockLine(movement.LineId, movement.LineNumber, Key(movement), movement.QuantityBase))],
                [.. movements.OfType<StatusMovement>().Select(movement => new StatusMove(movement.LineId, movement.LineNumber, Key(movement), Key(movement) with { StockStatus = movement.ToStockStatus }, movement.QuantityBase))]);
        if (moves.Count > 0)
        {
            // One line per move for the guards and the item locks; both keys differ only in the status.
            lines = [.. moves.Select(move => move.Out)];
        }

        // RR-67 (P7-1, P7-6): every status, the item posting group and the base unit, read in the statement after the company row
        // lock; this read decides, whatever the document framework read before the lock.
        IReadOnlyList<LineMasterData> masterData = await LedgerStore.ReadLineMasterDataAsync(unitOfWork, request.CompanyId, lines, movements, cancellationToken);
        if (masterData.Count != lines.Count)
        {
            throw new InvalidOperationException($"The locked read returned {masterData.Count} rows for {lines.Count} lines.");
        }

        Error? refused = posting is null ? ReversalLineGuards(lines, masterData) : NewPostingLineGuards(movements, masterData);
        if (refused is not null)
        {
            return refused;
        }

        Result<FiscalPeriodInfo> period = await PostingPeriodAsync(unitOfWork, request, cancellationToken);
        if (period.IsFailure)
        {
            return Result<PostingOutcome>.Failure(period.Errors);
        }

        // Not rechecked for a reversal (P9-4): the base currency cannot change once entries exist (R-MD-06, D-65).
        if (posting is not null && terms.BaseCurrency != posting.Currency.Value)
        {
            // Specification, INVENTORY_ADJUSTMENT POST: a guard without a rule of its own, under R-DOC-01 with a code naming it.
            // A receipt has the currency of its order, so creating it again would not help (D-91).
            string remedy = movements.Any(movement => movement is ReceiptMovement) ? "; a receipt in another currency cannot be posted." : "; discard the draft and create it again.";
            return Error.Rule("R-DOC-01", CurrencyNotBase, $"The document's currency {posting.Currency} is not the company's base currency {terms.BaseCurrency}{remedy}");
        }

        // R-LED-08, classes 2 and 3: every row the lines touch, inserted when missing and locked in key order, before any check reads it.
        PostingWork work = new(
            terms,
            await LedgerStore.LockCostStatesAsync(unitOfWork, request.CompanyId, [.. lines.Select(line => line.Key.ItemId)], now, by, cancellationToken),
            await LedgerStore.LockBalancesAsync(unitOfWork, request.CompanyId, [.. lines.Select(line => line.Key), .. moves.Select(move => move.To)], now, by, cancellationToken));

        // One pass over the lines in their order, carrying the cost state and the stock from line to line (R-INV-09).
        Result<PostingBasis> costed = moves.Count > 0
            ? await MoveStatusesAsync(unitOfWork, request, posting, moves, work, cancellationToken)
            : reversed is { DeclaresReceipt: true }
                ? await CostReceiptReversalAsync(unitOfWork, request, lines, masterData, work, cancellationToken)
            : posting is null
                ? await CostReversalAsync(unitOfWork, request, lines, work, cancellationToken)
                : await CostMovementsAsync(unitOfWork, posting, movements, lines, masterData, work, cancellationToken);
        if (costed.IsFailure)
        {
            return Result<PostingOutcome>.Failure(costed.Errors);
        }

        // D-69, R-LED-08: the accounts the lines resolved or copied, FOR SHARE on the account table alone, just before the number
        // series; the status read from the lock decides (R-PP-02, R-PP-03). Zero-cost lines have no account, so they lock nothing.
        if (await LockedAccountGuardAsync(unitOfWork, request.PostingDate, work, cancellationToken) is { } inactive)
        {
            return inactive;
        }

        // Last lock class: the series the command uses, the journal entry series only when a journal entry is written (D-52); the
        // document's number first, the JE number last (R-DOC-07). A reversal takes no document number (D-74, P9-5).
        List<NumberRequest> requests = [];
        if (posting is not null)
        {
            requests.Add(new NumberRequest(posting.DocumentNumberSeries));
        }

        if (work.JournalLines.Count > 0)
        {
            requests.Add(new NumberRequest(DocumentTypes.JournalEntry, period.Value.FiscalYearId));
        }

        IReadOnlyList<NumberTaken> taken = [];
        if (requests.Count > 0)
        {
            Result<IReadOnlyList<NumberTaken>> numbers = await _numbers.TakeAsync(unitOfWork, request.CompanyId, requests, now, by, cancellationToken);
            if (numbers.IsFailure)
            {
                return Result<PostingOutcome>.Failure(numbers.Errors);
            }

            taken = numbers.Value;
        }

        string? documentNumber = posting is null ? null : taken[0].Number;
        JournalEntryRow? entry = null;
        if (work.JournalLines.Count > 0)
        {
            string description = documentNumber is null ? request.JournalDescription : $"{request.JournalDescription} {documentNumber}";
            entry = new JournalEntryRow(EntityId.New(), taken[^1].Number, period.Value.Id, description, costed.Value.ReversedJournalEntryId, [.. work.JournalLines.Select((journalLine, index) => journalLine with { LineNumber = index + 1 })]);
            // R-LED-02: the entry balances by construction; checked before anything is written.
            if (entry.Lines.Sum(journalLine => journalLine.Amount) != 0)
            {
                throw new InvalidOperationException($"Journal entry {entry.EntryNumber} does not balance (R-LED-02).");
            }
        }

        try
        {
            await WriteAsync(unitOfWork, new LedgerHeader(request.DocumentId, request.CompanyId, request.PostingDate, costed.Value.DocumentDate, terms.BaseCurrency, costed.Value.PartyRoleId), entry, work, context.CommandId.Value, now, by, cancellationToken);
        }
        catch (DbException exception) when (exception.SqlState == NumericValueOutOfRange)
        {
            // RR-83: only a 22003 from the posting's own statements becomes its rejection; anywhere else it stays a 500.
            throw new LedgerOverflow(exception);
        }

        await _hook.AfterLedgerWritesAsync(unitOfWork, request.DocumentId, context, cancellationToken);
        return new PostingOutcome(documentNumber, entry?.Id, entry?.EntryNumber, [.. work.Entries.Select(row => new PostedLine(row.SourceLineId, row.Id, row.MovementType, row.CostAmount, row.UnitCost))]);
    }

    /// <summary>
    /// R-LED-04 and P6-1 (milestone 2 step 6): the period of the posting date, read in its own statement after the company row
    /// lock, never as a join in the locking statement and never locked beyond the journal entry's foreign key (KEY SHARE).
    /// Every period command takes the company row FOR UPDATE, so the status read here cannot change before this posting
    /// commits, and a period command that came first has committed before this read. The same for both kinds (P9-4).
    /// </summary>
    private async Task<Result<FiscalPeriodInfo>> PostingPeriodAsync(IUnitOfWork unitOfWork, PostingRequest request, CancellationToken cancellationToken)
    {
        Result<FiscalPeriodInfo> period = await _organisation.ResolveFiscalPeriodAsync(unitOfWork, request.CompanyId, request.PostingDate, cancellationToken);
        if (period.IsFailure)
        {
            return period;
        }

        switch (period.Value.Status)
        {
            case FiscalPeriodStatus.Open:
                return period;
            case FiscalPeriodStatus.SoftClosed when request.MayPostSoftClosed:
                // P6-8: the handler evaluated FISCAL_PERIOD.POST_SOFT_CLOSED in the document's company.
                return period;
            case FiscalPeriodStatus.SoftClosed:
                return Error.Rule("R-LED-04", FiscalPeriodCodes.SoftClosed, $"Fiscal period {period.Value.PeriodNumber} of the posting date {request.PostingDate} is SoftClosed; posting there needs {FiscalPeriodPermissions.PostSoftClosed} in the document's company.");
            default:
                return Error.Rule("R-LED-04", FiscalPeriodCodes.NotOpen, $"Fiscal period {period.Value.PeriodNumber} of the posting date {request.PostingDate} is {period.Value.Status}; posting needs an Open period.");
        }
    }

    /// <summary>
    /// A new posting's movements in line order (R-INV-09): the cost, the stock check, and for every non-zero cost both accounts
    /// by the roles the movement names (R-PP-01, R-PP-02, D-49), the debit line first (D-15): E-01 and E-02 for an adjustment, E-14 for a receipt.
    /// </summary>
    private async Task<Result<PostingBasis>> CostMovementsAsync(IUnitOfWork unitOfWork, NewPosting posting, IReadOnlyList<StockMovement> movements, IReadOnlyList<StockLine> lines, IReadOnlyList<LineMasterData> masterData, PostingWork work, CancellationToken cancellationToken)
    {
        // P9-14: within one posting each role with its keys resolves once, on the one posting date; every line with them reuses it.
        Dictionary<(string Role, PostingKeys Keys), AccountResolution> resolved = [];
        for (int index = 0; index < movements.Count; index++)
        {
            StockLine line = lines[index];
            bool inbound = line.QuantityBase > 0;
            (Result<InventoryEntryRow> entry, PostingRole debitRole, PostingRole creditRole) = movements[index] switch
            {
                PostingMovement movement when inbound => (work.MoveIn(line, movement.MovementType, state => MovingAverageCost.Inbound(state, line.QuantityBase, movement.EnteredUnitCost, work.Terms.MinorUnits, work.Terms.RoundingMode), reversalOf: null), movement.Debit, movement.Credit),
                PostingMovement movement => (work.MoveOut(line, movement.MovementType, state => work.Outbound(state, line), reversalOf: null), movement.Debit, movement.Credit),
                // D-91 (E-14): the cost is the amount handed over, rounded once before it, so the algorithm adds it as it is (R-INV-05, R-MON-02).
                ReceiptMovement receipt => (work.MoveIn(line, MovementType.Receipt, state => MovingAverageCost.InboundAtAmount(state, line.QuantityBase, receipt.CostAmount), reversalOf: null), Stock, Accrual),
                _ => throw new InvalidOperationException($"Line {line.LineNumber} has no costed movement (P10-5)."),
            };
            if (entry.IsFailure)
            {
                return Result<PostingBasis>.Failure(entry.Errors);
            }

            decimal cost = Math.Abs(entry.Value.CostAmount);
            if (cost == 0)
            {
                // I-02, I-08: a zero-cost line writes its inventory entry and no journal lines.
                continue;
            }

            // P7-1: the group from the read after the company row lock, never from the document framework's earlier read. The role
            // that carries the stock resolves first: the debit of an inbound movement, the credit of an outbound one.
            Code group = masterData[index].ItemPostingGroup!.Value;
            Dictionary<PostingRole, (AccountResolution Account, PostingKeys Keys)> sides = [];
            foreach (PostingRole role in inbound ? new[] { debitRole, creditRole } : [creditRole, debitRole])
            {
                PostingKeys keys = new(group, ReasonCode: role.ReasonCode);
                if (!resolved.TryGetValue((role.AccountRole, keys), out AccountResolution? account))
                {
                    Result<AccountResolution> resolution = await _accounts.ResolveAsync(unitOfWork, posting.CompanyId, role.AccountRole, posting.PostingDate, keys, cancellationToken);
                    if (resolution.IsFailure)
                    {
                        return Result<PostingBasis>.Failure(resolution.Errors);
                    }

                    account = resolution.Value;
                    resolved[(role.AccountRole, keys)] = account;
                }

                sides[role] = (account, keys);
            }

            (AccountResolution debit, PostingKeys debitKeys) = sides[debitRole];
            (AccountResolution credit, PostingKeys creditKeys) = sides[creditRole];
            work.AddJournalLine(line, debit.AccountId, debit.AccountRole, debit.PostingRuleId, cost, debitKeys);
            work.AddJournalLine(line, credit.AccountId, credit.AccountRole, credit.PostingRuleId, -cost, creditKeys);
        }

        return new PostingBasis(posting.DocumentDate, null, posting.PartyRoleId);
    }

    /// <summary>
    /// A reversal's lines in their order (P9-3): stock comes back at the amount copied from the original entry with its sign
    /// flipped, then stock goes out as an outbound movement of the algorithm (step 3 with R-INV-07), so stock value never turns
    /// negative (D-56, P9-6). Each costed line copies account, role and rule of its two original journal lines with the opposite
    /// sign and its own cost, the debit first (R-PP-03, D-15); it never resolves again.
    /// </summary>
    private static async Task<Result<PostingBasis>> CostReversalAsync(IUnitOfWork unitOfWork, PostingRequest request, IReadOnlyList<StockLine> lines, PostingWork work, CancellationToken cancellationToken)
    {
        // R-LED-08: read after class 3 and without a lock; ledger rows never change (R-LED-06).
        IReadOnlyDictionary<Guid, OriginalPosting> originals = await ReversalStore.OriginalsAsync(unitOfWork, request.CompanyId, request.DocumentId, work.Terms.BaseCurrency, lines, cancellationToken);
        foreach (StockLine line in lines)
        {
            OriginalPosting original = originals[line.LineId];
            // Math.Abs, not a minus sign: the negation of a stored 0 is a decimal negative zero, which InboundAtAmount refuses. An
            // outbound entry's cost is never above 0 (ck_inventory_entry_cost_sign).
            Result<InventoryEntryRow> entry = line.QuantityBase > 0
                ? work.MoveIn(line, MovementType.AdjustmentIn, state => MovingAverageCost.InboundAtAmount(state, line.QuantityBase, Math.Abs(original.Entry.CostAmount)), original.Entry.Id)
                : work.MoveOut(line, MovementType.AdjustmentOut, state => work.Outbound(state, line), original.Entry.Id);
            if (entry.IsFailure)
            {
                return Result<PostingBasis>.Failure(entry.Errors);
            }

            decimal cost = Math.Abs(entry.Value.CostAmount);
            if (cost == 0)
            {
                // I-02, I-08: also when the original line had a cost; the reversal then writes fewer journal lines, or none (D-74).
                continue;
            }

            if (original.Accounts is not { } accounts)
            {
                // R-PP-03 (P9-2): the known limit; the whole reversal is refused rather than resolving accounts the original never had.
                return Error.Rule("R-PP-03", ReversalWithoutOriginalAccounts, $"Line {line.LineNumber}: the original line had no cost and wrote no journal lines, so its reversal with a cost of {cost} has no accounts to reuse; correct the document by a new adjustment.", LineDetails(line));
            }

            // The original credit account is debited and the original debit account credited.
            work.AddJournalLine(line, accounts.Credit.AccountId, accounts.Credit.AccountRole!, accounts.Credit.PostingRuleId!.Value, cost, keys: null);
            work.AddJournalLine(line, accounts.Debit.AccountId, accounts.Debit.AccountRole!, accounts.Debit.PostingRuleId!.Value, -cost, keys: null);
        }

        return ReversalBasis(originals);
    }

    /// <summary>
    /// The reversal of a receipt by the mirror rule (D-74 as amended by D-91; purchasing specification section 7), line by line in line
    /// number order. C is the cost the receipt stored and X what the movement takes: the whole value when it empties the item's stock, else C
    /// as far as the value on hand allows. The accrual account is debited with C, so the accrual is undone exactly whatever happened to the
    /// stock since; INVENTORY is credited with X; and what remains, D = C - X, goes to RECEIPT_REVERSAL_DIFFERENCE. The first two copy
    /// account, role and rule of the original lines (R-PP-03). The difference has no original line, so it is resolved on the reversal's
    /// posting date (R-PP-02, C-21), and only when there is one. A line whose receipt cost nothing writes no journal line (I-02); when it
    /// empties a stock that has a value, the accrual it would need was never there and the whole reversal is refused.
    /// </summary>
    private async Task<Result<PostingBasis>> CostReceiptReversalAsync(IUnitOfWork unitOfWork, PostingRequest request, IReadOnlyList<StockLine> lines, IReadOnlyList<LineMasterData> masterData, PostingWork work, CancellationToken cancellationToken)
    {
        // R-LED-08: read after class 3 and without a lock; ledger rows never change (R-LED-06).
        IReadOnlyDictionary<Guid, OriginalPosting> originals = await ReversalStore.OriginalsAsync(unitOfWork, request.CompanyId, request.DocumentId, work.Terms.BaseCurrency, lines, cancellationToken);
        // P9-14: the difference role resolves once per item posting group; the date is the same for every line.
        Dictionary<PostingKeys, AccountResolution> resolved = [];
        for (int index = 0; index < lines.Count; index++)
        {
            StockLine line = lines[index];
            OriginalPosting original = originals[line.LineId];
            decimal received = original.Entry.CostAmount;
            Result<InventoryEntryRow> entry = work.MoveOut(line, MovementType.Receipt, state => MovingAverageCost.OutboundAtAmount(state, -line.QuantityBase, received), original.Entry.Id);
            if (entry.IsFailure)
            {
                return Result<PostingBasis>.Failure(entry.Errors);
            }

            decimal taken = Math.Abs(entry.Value.CostAmount);
            decimal difference = received - taken;
            if (original.Accounts is not { } accounts)
            {
                if (difference != 0)
                {
                    return Error.Rule("R-PP-03", ReversalWithoutOriginalAccounts, $"Line {line.LineNumber}: the receipt line had no cost and wrote no journal lines, so its reversal, which takes the last stock with a value of {taken}, has no accounts to reuse; correct the stock by an inventory adjustment.", LineDetails(line));
                }

                continue;
            }

            if (accounts.Debit.AccountRole != AccountRoles.Inventory || accounts.Credit.AccountRole != AccountRoles.GoodsReceivedNotInvoiced)
            {
                throw new InvalidOperationException($"Document {request.DocumentId} cannot be reversed: line {line.LineNumber} was not posted as a receipt (E-14, D-91).");
            }

            work.AddJournalLine(line, accounts.Credit.AccountId, accounts.Credit.AccountRole, accounts.Credit.PostingRuleId!.Value, received, keys: null);
            if (taken != 0)
            {
                work.AddJournalLine(line, accounts.Debit.AccountId, accounts.Debit.AccountRole, accounts.Debit.PostingRuleId!.Value, -taken, keys: null);
            }

            if (difference == 0)
            {
                continue;
            }

            PostingKeys keys = new(masterData[index].ItemPostingGroup!.Value);
            if (!resolved.TryGetValue(keys, out AccountResolution? account))
            {
                Result<AccountResolution> resolution = await _accounts.ResolveAsync(unitOfWork, request.CompanyId, AccountRoles.ReceiptReversalDifference, request.PostingDate, keys, cancellationToken);
                if (resolution.IsFailure)
                {
                    return Result<PostingBasis>.Failure(resolution.Errors);
                }

                account = resolution.Value;
                resolved[keys] = account;
            }

            work.AddJournalLine(line, account.AccountId, account.AccountRole, account.PostingRuleId, -difference, keys);
        }

        return ReversalBasis(originals);
    }

    /// <summary>What a reversal's ledger rows take from the originals: the document date, the journal entry they undo and the party role (C-20).</summary>
    private static PostingBasis ReversalBasis(IReadOnlyDictionary<Guid, OriginalPosting> originals)
    {
        StoredInventoryEntry[] entries = [.. originals.Values.Select(original => original.Entry)];
        return new PostingBasis(entries[0].DocumentDate, entries.Select(original => original.JournalEntryId).FirstOrDefault(id => id is not null), entries[0].PartyRoleId);
    }

    /// <summary>
    /// The moves of a status change or of its reversal, in their order on running balances (P10-6, P10-8): no costing, no account
    /// and no journal line (R-INV-08). A reversal links each entry to the one it undoes: its StatusOut to the original StatusIn on
    /// the same key, and its StatusIn to the original StatusOut.
    /// </summary>
    private static async Task<Result<PostingBasis>> MoveStatusesAsync(IUnitOfWork unitOfWork, PostingRequest request, NewPosting? posting, IReadOnlyList<StatusMove> moves, PostingWork work, CancellationToken cancellationToken)
    {
        // R-LED-08: read after class 3 and without a lock; ledger rows never change (R-LED-06).
        IReadOnlyDictionary<Guid, OriginalStatusEntries>? originals = posting is null
            ? await ReversalStore.StatusOriginalsAsync(unitOfWork, request.CompanyId, request.DocumentId, moves, cancellationToken)
            : null;
        foreach (StatusMove move in moves)
        {
            OriginalStatusEntries? original = originals?[move.LineId];
            if (work.MoveStatus(move, original?.In.Id, original?.Out.Id) is { } refused)
            {
                return refused;
            }
        }

        return new PostingBasis(posting?.DocumentDate ?? originals!.Values.First().Out.DocumentDate, null, posting?.PartyRoleId);
    }

    private static IEnumerable<MovementType> TypesOf(StockMovement movement) => movement switch
    {
        PostingMovement costed => [costed.MovementType],
        StatusMovement => [MovementType.StatusOut, MovementType.StatusIn],
        ReceiptMovement => [MovementType.Receipt],
        _ => throw new InvalidOperationException($"{movement.GetType().Name} is not a kind of movement this service knows."),
    };

    private static BalanceKey Key(StockMovement movement) => new(movement.ItemId, movement.WarehouseId, movement.LotId, movement.StockStatus);

    /// <summary>
    /// D-69: the accounts of the journal lines, locked FOR SHARE in id order; the status in the locked rows decides. A new posting
    /// needs Active ones (R-PP-02, naming role, keys and date in the same shape as AccountResolver); a reversal passes Active and
    /// Blocked and refuses Inactive, naming role, account, line and the original rule (R-PP-03, D-56, P9-4). Whether a line was resolved or
    /// copied decides, not the kind of posting: a receipt reversal's difference line is resolved and needs an Active account like a new
    /// posting's (C-21, D-91). Should a copied line name the same account, the stricter condition holds; R-PP-04 keeps the two roles of a receipt
    /// and the difference on accounts of different kinds, so no command leads there.
    /// </summary>
    private static async Task<Error?> LockedAccountGuardAsync(IUnitOfWork unitOfWork, BusinessDate postingDate, PostingWork work, CancellationToken cancellationToken)
    {
        if (work.JournalLines.Count == 0)
        {
            return null;
        }

        Guid[] accounts = [.. work.JournalLines.Select(journalLine => journalLine.AccountId).Distinct()];
        IReadOnlyList<LockedJournalAccount> locked = await LockAccountsAsync(unitOfWork, accounts, cancellationToken);

        foreach ((Guid accountId, MasterDataStatus status, _, _, _) in locked)
        {
            if (status == MasterDataStatus.Active)
            {
                continue;
            }

            JournalLineRow[] own = [.. work.JournalLines.Where(candidate => candidate.AccountId == accountId)];
            JournalLineRow journalLine = own.FirstOrDefault(candidate => work.Sources[candidate.Id].Keys is not null) ?? own[0];
            (StockLine line, PostingKeys? keys) = work.Sources[journalLine.Id];
            if (keys is null && status == MasterDataStatus.Blocked)
            {
                continue;
            }

            return keys is null
                ? Error.Rule("R-PP-03", AccountInactive, $"Line {line.LineNumber}: the reversal posts {journalLine.AccountRole} to account {accountId}, which posting rule {journalLine.PostingRuleId} gave the original line and which is {status}; reactivate the account first (a Blocked account takes a reversal, D-56).", LineDetails(line))
                : Error.Rule("R-PP-02", AccountResolver.AccountNotActive, $"no active account for {journalLine.AccountRole}, {keys.Describe()}, posting date {postingDate}: rule {journalLine.PostingRuleId} maps to account {accountId}, which is {status} (D-69)");
        }

        return null;
    }

    /// <summary>The one statement of the account lock class (D-69, P11-7), with a row for every account asked for.</summary>
    private static async Task<IReadOnlyList<LockedJournalAccount>> LockAccountsAsync(IUnitOfWork unitOfWork, Guid[] accounts, CancellationToken cancellationToken)
    {
        IReadOnlyList<LockedJournalAccount> locked = await LedgerStore.LockAccountsAsync(unitOfWork, accounts, cancellationToken);
        return locked.Count == accounts.Length
            ? locked
            : throw new InvalidOperationException("An account of the posting has no row to lock; accounts are never deleted (R-MD-03).");
    }

    private static Dictionary<string, string> LineDetails(StockLine line) => LineDetails(line.LineNumber);

    private static Dictionary<string, string> LineDetails(int lineNumber) => new(StringComparer.Ordinal) { ["lineNumber"] = lineNumber.ToString(CultureInfo.InvariantCulture) };

    /// <summary>
    /// The master data guards of a new posting on the read after the company row lock (P7-1, P7-6; RR-67), line by line in line
    /// order, each under R-DOC-01 with its own code: the item set up in the company and Stocked, its row Active, a lot
    /// on the line exactly when the item is lot-tracked (D-76, P12-8), the line's unit still the item's base unit, the warehouse
    /// Active, and the lot one of the item. The lot's status is not read: a Blocked lot can be adjusted and moved in Phase 0. A receipt line
    /// differs in two points (D-91): a Blocked item or warehouse is accepted, so that a Released order can complete (C-28), and its unit may be
    /// one of the item's item units, whose factor must still give the line's base quantity.
    /// </summary>
    private static Error? NewPostingLineGuards(IReadOnlyList<StockMovement> movements, IReadOnlyList<LineMasterData> read)
    {
        for (int index = 0; index < movements.Count; index++)
        {
            StockMovement line = movements[index];
            LineMasterData data = read[index];
            Dictionary<string, string> details = LineDetails(line.LineNumber);
            if (data.ItemType != ItemType.Stocked || data.ItemPostingGroup is null)
            {
                return Error.Rule(PostingGuardCodes.RuleId, PostingGuardCodes.ItemNotStocked, $"Line {line.LineNumber}: item {line.ItemId} is not a Stocked item.", details);
            }

            ReceiptMovement? receipt = line as ReceiptMovement;
            if (!Usable(data.ItemStatus, receipt is not null))
            {
                return Error.Rule(PostingGuardCodes.RuleId, PostingGuardCodes.ItemNotActive, $"Line {line.LineNumber}: item {line.ItemId} is {data.ItemStatus} in the company.", details);
            }

            if (data.LotTracking == LotTracking.Required && line.LotId is null)
            {
                return Error.Rule(PostingGuardCodes.RuleId, PostingGuardCodes.LotRequired, $"Line {line.LineNumber}: item {line.ItemId} is lot-tracked and needs a lot.", details);
            }

            if (data.LotTracking == LotTracking.None && line.LotId is not null)
            {
                return Error.Rule(PostingGuardCodes.RuleId, PostingGuardCodes.LotNotAllowed, $"Line {line.LineNumber}: item {line.ItemId} is not lot-tracked and takes no lot.", details);
            }

            if (receipt is not null)
            {
                if ((data.BaseUnit == line.UnitCode ? 1m : data.UnitFactor) is not { } factor)
                {
                    return Error.Rule(PostingGuardCodes.RuleId, PostingGuardCodes.LineUnitNotAllowed, $"Line {line.LineNumber}: unit {line.UnitCode.Value} is neither the base unit {data.BaseUnit?.Value} of item {line.ItemId} nor one of its item units.", details);
                }

                if (!IsProduct(receipt.Quantity, factor, receipt.QuantityBase))
                {
                    return Error.Rule(PostingGuardCodes.RuleId, PostingGuardCodes.LineBaseQuantityStale, $"Line {line.LineNumber}: the base quantity {receipt.QuantityBase.ToString(CultureInfo.InvariantCulture)} is not {receipt.Quantity.ToString(CultureInfo.InvariantCulture)} {line.UnitCode.Value} at the unit's present factor {factor.ToString(CultureInfo.InvariantCulture)}.", details);
                }
            }
            else if (data.BaseUnit != line.UnitCode)
            {
                return Error.Rule(PostingGuardCodes.RuleId, PostingGuardCodes.LineUnitNotBaseUnit, $"Line {line.LineNumber}: the line is in unit {line.UnitCode.Value}, but the base unit of item {line.ItemId} is {data.BaseUnit?.Value}; discard the draft and create it again.", details);
            }

            if (!Usable(data.WarehouseStatus, receipt is not null))
            {
                string status = data.WarehouseStatus?.ToString() ?? "not in the company";
                string rule = receipt is null ? "only an Active warehouse takes postings" : "an Inactive warehouse takes no receipt";
                return Error.Rule(PostingGuardCodes.RuleId, PostingGuardCodes.WarehouseNotActive, $"Line {line.LineNumber}: warehouse {line.WarehouseId} is {status}; {rule}.", details);
            }

            if (line.LotId is { } lot && data.LotItemId != line.ItemId)
            {
                return Error.Rule(PostingGuardCodes.RuleId, PostingGuardCodes.LotNotOfItem, $"Line {line.LineNumber}: lot {lot} is not a lot of item {line.ItemId}.", details);
            }
        }

        return null;
    }

    /// <summary>Whether quantity x factor is exactly the base quantity (R-INV-02, R-UOM-01), at the six decimals a stored quantity can have.</summary>
    private static bool IsProduct(decimal quantity, decimal factor, decimal quantityBase) =>
        DecimalBounds.ProductFitsNumeric(quantity, factor, 20, 6) && DecimalBounds.TryMultiplyExact(quantity, factor, 6, out decimal product) && product == quantityBase;

    private static bool Usable(MasterDataStatus? status, bool receipt) => status == MasterDataStatus.Active || (receipt && status == MasterDataStatus.Blocked);

    /// <summary>
    /// The master data guards of a reversal on the same read (P9-4, D-74), in line number order: the item's row in the company and
    /// the warehouse are not Inactive; Blocked is allowed, since a reversal takes back what was already posted. Item type, lot
    /// tracking and unit are not checked again: they cannot change once entries exist (R-MD-06, D-72). The lot is the original
    /// line's, copied, and has no guard (D-76, P12-10).
    /// </summary>
    private static Error? ReversalLineGuards(IReadOnlyList<StockLine> lines, IReadOnlyList<LineMasterData> read)
    {
        foreach ((StockLine line, LineMasterData data) in lines.Zip(read).OrderBy(pair => pair.First.LineNumber))
        {
            if (data.ItemStatus is null or MasterDataStatus.Inactive)
            {
                return Error.Rule(PostingGuardCodes.RuleId, PostingGuardCodes.ItemNotActive, $"Line {line.LineNumber}: item {line.Key.ItemId} is Inactive in the company; reactivate it before the reversal (a Blocked item can be reversed).", LineDetails(line));
            }

            if (data.WarehouseStatus is null or MasterDataStatus.Inactive)
            {
                return Error.Rule(PostingGuardCodes.RuleId, PostingGuardCodes.WarehouseNotActive, $"Line {line.LineNumber}: warehouse {line.Key.WarehouseId} is Inactive; reactivate it before the reversal (a Blocked warehouse can be reversed).", LineDetails(line));
            }
        }

        return null;
    }

    /// <summary>The writes, in this order: the journal entry with its lines, the inventory entries, the cache updates (R-LED-05).</summary>
    private static async Task WriteAsync(IUnitOfWork unitOfWork, LedgerHeader header, JournalEntryRow? entry, PostingWork work, Guid commandId, DateTimeOffset now, UserId by, CancellationToken cancellationToken)
    {
        if (entry is not null)
        {
            await LedgerStore.InsertJournalEntryAsync(unitOfWork, header, entry, commandId, now, by, cancellationToken);
        }

        Dictionary<Guid, Guid> lastEntryByItem = [];
        Dictionary<BalanceKey, Guid> lastEntryByKey = [];
        foreach (InventoryEntryRow row in work.Entries)
        {
            // R-INV-06: an entry with a cost references the journal entry.
            await LedgerStore.InsertInventoryEntryAsync(unitOfWork, header, row, row.CostAmount == 0 ? null : entry!.Id, commandId, now, by, cancellationToken);
            if (row.MovementType is not (MovementType.StatusOut or MovementType.StatusIn))
            {
                // P10-7 (D-75): a status entry leaves the locked cost state row as it is, its last entry reference included.
                lastEntryByItem[row.Key.ItemId] = row.Id;
            }

            lastEntryByKey[row.Key] = row.Id;
        }

        foreach ((Guid itemId, Guid lastEntry) in lastEntryByItem)
        {
            await LedgerStore.UpdateCostStateAsync(unitOfWork, work.CostStates[itemId], work.State[itemId], lastEntry, now, by, cancellationToken);
        }

        foreach ((BalanceKey key, Guid lastEntry) in lastEntryByKey)
        {
            await LedgerStore.UpdateBalanceAsync(unitOfWork, work.Balances[key], work.OnHand[key], lastEntry, now, by, cancellationToken);
        }
    }

    /// <summary>What the pass over the lines learned besides the rows: the document date of the entries and, for a reversal, the original journal entry when there was one; and the party role every ledger row names (C-20).</summary>
    private sealed record PostingBasis(BusinessDate DocumentDate, Guid? ReversedJournalEntryId, Guid? PartyRoleId);

    /// <summary>The locked rows of classes 2 and 3, the cost state and stock carried from line to line, and the ledger rows built on the way (R-INV-09).</summary>
    private sealed class PostingWork
    {
        public PostingWork(CompanyTerms terms, IReadOnlyList<CostStateRow> costStates, IReadOnlyList<BalanceRow> balances)
        {
            Terms = terms;
            CostStates = costStates.ToDictionary(row => row.ItemId);
            Balances = balances.ToDictionary(row => row.Key);
            State = costStates.ToDictionary(row => row.ItemId, row => row.State);
            OnHand = balances.ToDictionary(row => row.Key, row => row.OnHand);
        }

        public CompanyTerms Terms { get; }

        public Dictionary<Guid, CostStateRow> CostStates { get; }

        public Dictionary<BalanceKey, BalanceRow> Balances { get; }

        public Dictionary<Guid, CostState> State { get; }

        public Dictionary<BalanceKey, decimal> OnHand { get; }

        public List<InventoryEntryRow> Entries { get; } = [];

        public List<JournalLineRow> JournalLines { get; } = [];

        /// <summary>The line each journal line belongs to and the keys it resolved with (none for a copied one), so a rejection from the account lock can name them.</summary>
        public Dictionary<Guid, (StockLine Line, PostingKeys? Keys)> Sources { get; } = [];

        /// <summary>An inbound movement at the cost the given step of the algorithm sets (R-INV-05).</summary>
        public Result<InventoryEntryRow> MoveIn(StockLine line, MovementType movement, Func<CostState, Result<Costing>> cost, Guid? reversalOf)
        {
            try
            {
                Result<Costing> costing = cost(State[line.Key.ItemId]);
                return costing.IsFailure
                    ? Result<InventoryEntryRow>.Failure(costing.Errors.Select(error => Error.Rule(error.RuleId!, error.Code, $"Line {line.LineNumber}: {error.Message}", LineDetails(line))))
                    : Add(line, movement, costing.Value, reversalOf);
            }
            catch (OverflowException)
            {
                // P9-13: a cost that does not even fit a decimal is the same rejection as one that does not fit its column. No
                // statement failed, so the service returns normally and resets the role (RR-62).
                return OutOfRange(LineDetails(line));
            }
        }

        /// <summary>
        /// An outbound movement at the cost the given step of the algorithm sets (R-INV-07), after the stock check.
        /// </summary>
        public Result<InventoryEntryRow> MoveOut(StockLine line, MovementType movement, Func<CostState, Costing> cost, Guid? reversalOf)
        {
            if (StockGuard(line) is { } insufficient)
            {
                return insufficient;
            }

            try
            {
                return Add(line, movement, cost(State[line.Key.ItemId]), reversalOf);
            }
            catch (OverflowException)
            {
                // P9-13, as above.
                return OutOfRange(LineDetails(line));
            }
        }

        /// <summary>Step 3: what an outbound line costs at the average (R-INV-05), the whole value when it empties the stock.</summary>
        public Costing Outbound(CostState state, StockLine line) => MovingAverageCost.Outbound(state, -line.QuantityBase, Terms.MinorUnits, Terms.RoundingMode);

        /// <summary>
        /// A status move (R-INV-08, P10-7): the stock check on the key it takes from, then a StatusOut and a StatusIn entry at cost
        /// 0. The cost state is neither read nor changed. A reversal names the original entry each of the two undoes.
        /// </summary>
        public Error? MoveStatus(StatusMove move, Guid? outReversalOf, Guid? inReversalOf)
        {
            if (StockGuard(move.Out) is { } insufficient)
            {
                return insufficient;
            }

            Record(move.Out, MovementType.StatusOut, costAmount: 0m, unitCost: 0m, outReversalOf);
            Record(move.In, MovementType.StatusIn, costAmount: 0m, unitCost: 0m, inReversalOf);
            return null;
        }

        public void AddJournalLine(StockLine line, Guid accountId, string accountRole, Guid postingRuleId, decimal amount, PostingKeys? keys)
        {
            JournalLineRow row = new(EntityId.New(), 0, accountId, accountRole, postingRuleId, amount, line.Key.ItemId, line.Key.WarehouseId, line.LineId);
            JournalLines.Add(row);
            Sources[row.Id] = (line, keys);
        }

        private InventoryEntryRow Add(StockLine line, MovementType movement, Costing costing, Guid? reversalOf)
        {
            decimal unitCost = costing.CostAmount == 0 ? 0m : MovingAverageCost.UnitCost(costing.CostAmount, line.QuantityBase);
            State[line.Key.ItemId] = costing.Next;
            return Record(line, movement, costing.CostAmount, unitCost, reversalOf);
        }

        private InventoryEntryRow Record(StockLine line, MovementType movement, decimal costAmount, decimal unitCost, Guid? reversalOf)
        {
            InventoryEntryRow entry = new(EntityId.New(), line.Key, movement, line.QuantityBase, costAmount, unitCost, line.LineId, reversalOf);
            OnHand[line.Key] += line.QuantityBase;
            Entries.Add(entry);
            return entry;
        }

        /// <summary>
        /// R-INV-03 and R-INV-04: the stock a line takes is on its balance key; Available stock is limited by its reservations (0 until
        /// reservations exist).
        /// </summary>
        private Error? StockGuard(StockLine line)
        {
            decimal quantity = -line.QuantityBase;
            decimal available = OnHand[line.Key] - (line.Key.StockStatus == StockStatus.Available ? Balances[line.Key].Reserved : 0m);
            return quantity > available
                ? Error.Rule("R-INV-03", StockInsufficient, $"Line {line.LineNumber}: {quantity} exceeds the {available} {line.Key.StockStatus} on hand of item {line.Key.ItemId} in warehouse {line.Key.WarehouseId}{(line.Key.LotId is { } lot ? $", lot {lot}" : string.Empty)}.", LineDetails(line))
                : null;
        }
    }

    /// <summary>A 22003 raised by the posting's own writes, carried to <see cref="PostAsync"/> (RR-83).</summary>
    private sealed class LedgerOverflow : Exception
    {
        public LedgerOverflow(DbException inner)
            : base("A posting write overflowed its column (SQLSTATE 22003).", inner)
        {
        }
    }
}
