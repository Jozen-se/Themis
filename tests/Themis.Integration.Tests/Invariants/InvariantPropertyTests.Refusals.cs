using Themis.Integration.Tests.Pipeline;

namespace Themis.Integration.Tests.Invariants;

/// <summary>
/// The refusals a random run states in advance (RR-149): what the run knows of each document and row from the replies alone decides whether the next
/// command must be refused, and with which status and code. It is written from the Specification's order of checks (the record, the permission, the
/// version, the state, then the guards) and works both ways: a refusal that is stated must come, and a code of <see cref="DecidedCodes"/> may come only
/// where it is stated. The other refusals (stock, periods, guards of master data, the validation of a draft) are accepted when their command declares
/// the code, and counted apart.
/// </summary>
public sealed partial class InvariantPropertyTests
{
    private const string RefusalsStated = "refusals stated in advance, with status and code";
    private const string RefusalsDeclared = "refusals accepted because the command declares the code";

    /// <summary>The settings a FourEyesOn step switches on, by its slot.</summary>
    private static readonly string[] FourEyesKeys = [FourEyesTestSettings.InventoryAdjustment, FourEyesTestSettings.ManualJournal, FourEyesTestSettings.StockStatusChange];

    /// <summary>The codes the run knows every case of; one of them without a stated refusal is a failure.</summary>
    private static readonly string[] DecidedCodes =
    [
        "permission_missing", "version_stale", "transition_not_allowed", "document_not_draft", "posting_date_required", "reversal_date_before_original", "four_eyes_required",
        "inventory_adjustment_not_found", "stock_status_change_not_found", "manual_journal_not_found", "item_company_not_found", "warehouse_not_found", "lot_not_found",
        "item_number_duplicate", "item_company_duplicate", "item_not_lot_tracked", "lot_number_duplicate", "item_unknown",
    ];

    /// <summary>A document as the run knows it from its own commands: its status, who created and last changed it, and its posting date.</summary>
    private sealed record KnownDocument(string Status, string? Creator, string? LastChanger, string? PostingDate);

    /// <summary>A refusal the run states; <paramref name="Before"/> are the codes of guards the command checks earlier and the run does not decide.</summary>
    private sealed record Refusal(int Status, string Code, params string[] Before);

    /// <summary>What is wrong with the reply given what the run stated, or null.</summary>
    private static string? RefusalDifference(Refusal? known, CommandReply reply) => known switch
    {
        null when reply.Status is 403 or 404 or 412 || DecidedCodes.Contains(reply.Code) => $"was refused where the run knows no reason for {reply.Status} {reply.Code}: {reply.Body}",
        null => null,
        _ when (reply.Status, reply.Code) == (known.Status, known.Code) || (reply.Status != 200 && known.Before.Contains(reply.Code)) => null,
        _ => $"answered {reply.Status} {reply.Code}; the run expects {known.Status} {known.Code}: {reply.Body}",
    };

    /// <summary>The refusal the step must get in this state; null when the run knows none.</summary>
    private static Refusal? RefusalOf(RunState state, Step step) => step.Kind switch
    {
        Kind.CreateItem when step.AsPreparer => new(403, "permission_missing"),
        Kind.CreateItem when state.Items.ContainsKey(step.Item) => new(422, "item_number_duplicate"),
        Kind.CreateItemCompany when state.Items.Count == 0 => new(400, "item_unknown"),
        Kind.CreateItemCompany when state.ItemRows.ContainsKey(state.Items.ContainsKey(step.Item) ? step.Item : state.IndexAt(step.Item)!.Value) => new(422, "item_company_duplicate"),
        Kind.LotCreate when state.IndexAt(step.Item) is null => new(400, "item_unknown"),
        Kind.LotCreate when !state.LotTracked.Contains(state.ItemAt(step.Item)) => new(422, "item_not_lot_tracked"),
        Kind.LotCreate when state.Lots.ContainsKey((state.ItemAt(step.Item), step.Lot!.Value)) => new(422, "lot_number_duplicate"),
        Kind.LotBlock or Kind.LotRelease => LotTarget(state, step) is { } lot
            ? VersionThenState(state, step, state.Lots[lot].Id, step.Kind == Kind.LotBlock ? ["Active"] : ["Blocked"])
            : new(404, "lot_not_found"),
        Kind.Update or Kind.Discard or Kind.Post or Kind.Reverse or Kind.StatusPost or Kind.StatusReverse or Kind.JournalPost or Kind.JournalReverse => DocumentRefusal(state, step),
        >= Kind.ItemBlock and <= Kind.PeriodClose => RowTarget(state, step).Row is { } row
            ? VersionThenState(state, step, row.Id, FromOf(step.Kind))
            : new(404, "item_company_not_found"),
        _ => null,
    };

    /// <summary>The statuses a lifecycle command starts from (Specification, State machines, part 1; R-PER-01).</summary>
    private static string[] FromOf(Kind kind) => kind switch
    {
        Kind.ItemBlock or Kind.WarehouseBlock => ["Active"],
        Kind.ItemUnblock or Kind.WarehouseUnblock => ["Blocked"],
        Kind.ItemDeactivate or Kind.WarehouseDeactivate => ["Active", "Blocked"],
        Kind.ItemReactivate or Kind.WarehouseReactivate => ["Inactive"],
        Kind.PeriodSoftClose => ["Open"],
        _ => ["SoftClosed"],
    };

    /// <summary>Master data, periods and lots check the version before the state (R-API-02, then R-DOC-01).</summary>
    private static Refusal? VersionThenState(RunState state, Step step, Guid row, string[] from) =>
        step.StaleVersion ? new(412, "version_stale")
        : from.Contains(state.Statuses.GetValueOrDefault(row, step.Period is null ? "Active" : step.Period == 1 ? "Closed" : "Open")) ? null
        : new(422, "transition_not_allowed");

    /// <summary>A document's command: the record, the permission in its company, the state, the version, the posting dates, and four-eyes posting after the guards on the lines.</summary>
    private static Refusal? DocumentRefusal(RunState state, Step step)
    {
        if (RunState.SlotOf(SlotsOf(state, step), step.Slot) is not { } slot)
        {
            return Updated(new(404, step.OnStatusChange ? "stock_status_change_not_found" : step.OnJournal ? "manual_journal_not_found" : "inventory_adjustment_not_found"));
        }

        if (step.AsPreparer)
        {
            return new(403, "permission_missing");
        }

        KnownDocument document = state.Documents[slot.Id];
        bool reversal = step.Kind is Kind.Reverse or Kind.StatusReverse or Kind.JournalReverse;
        if (document.Status != (reversal ? "Posted" : "Draft"))
        {
            return Updated(new(422, step.Kind == Kind.Update ? "document_not_draft" : "transition_not_allowed"));
        }

        if (step.StaleVersion)
        {
            return Updated(new(412, "version_stale"));
        }

        if (step.Kind is Kind.Update or Kind.Discard)
        {
            return null;
        }

        if ((reversal ? step.ReversalDate : document.PostingDate) is null)
        {
            return new(422, "posting_date_required");
        }

        if (reversal)
        {
            return string.CompareOrdinal(step.ReversalDate, document.PostingDate) < 0 ? new(422, "reversal_date_before_original") : null;
        }

        // R-SEC-03: neither the creator nor the last changer posts. The guards on the reason and the lines come first.
        return state.FourEyes(step.OnJournal ? 1 : step.OnStatusChange ? 2 : 0) && (step.Subject == document.Creator || step.Subject == document.LastChanger)
            ? new(422, "four_eyes_required", "reason_code_required", "item_not_active", "lot_required", "lot_not_allowed", "entered_unit_cost_on_outbound")
            : null;

        // The body of an UPDATE is validated before its document is read.
        Refusal Updated(Refusal refusal) => step.Kind == Kind.Update ? refusal with { Before = ["value_out_of_range"] } : refusal;
    }

    /// <summary>Keeps what the run knows after a command that succeeded.</summary>
    private static void Learn(RunState state, Step step, CommandReply reply)
    {
        if (step.Kind is Kind.FourEyesOn)
        {
            return;
        }

        Guid id = reply.Json!["id"]!.GetValue<Guid>();
        switch (step.Kind)
        {
            case Kind.Create or Kind.StatusCreate or Kind.JournalCreate:
                state.Documents[id] = new("Draft", step.Subject, step.Subject, step.Draft?.PostingDate ?? step.Status?.PostingDate ?? step.Journal?.PostingDate);
                break;
            case Kind.Update:
                state.Documents[id] = state.Documents[id] with { LastChanger = step.Subject, PostingDate = step.Draft!.PostingDate };
                break;
            case Kind.Discard or Kind.Post or Kind.Reverse or Kind.StatusPost or Kind.StatusReverse or Kind.JournalPost or Kind.JournalReverse:
                state.Documents[id] = state.Documents[id] with { Status = step.Kind is Kind.Discard ? "Discarded" : step.Kind is Kind.Post or Kind.StatusPost or Kind.JournalPost ? "Posted" : "Reversed" };
                break;
            case Kind.LotBlock or Kind.ItemBlock or Kind.WarehouseBlock:
                state.Statuses[id] = "Blocked";
                break;
            case Kind.LotRelease or Kind.ItemUnblock or Kind.ItemReactivate or Kind.WarehouseUnblock or Kind.WarehouseReactivate:
                state.Statuses[id] = "Active";
                break;
            case Kind.ItemDeactivate or Kind.WarehouseDeactivate:
                state.Statuses[id] = "Inactive";
                break;
            case Kind.PeriodSoftClose or Kind.PeriodReopen or Kind.PeriodClose:
                state.Statuses[id] = step.Kind is Kind.PeriodSoftClose ? "SoftClosed" : step.Kind is Kind.PeriodReopen ? "Open" : "Closed";
                break;
            default:
                break;
        }
    }

    /// <summary>
    /// Four-eyes posting in every document type, and the refusals the run states, each once (RR-149): the poster is the creator or the last changer; the stale
    /// version is the next, the one before and one far off; no permission; no posting date; a date before the original; and each wrong state. Each step expects its
    /// answer, and <see cref="RefusalOf"/> its code. The random run starts with it in every company.
    /// </summary>
    private static readonly Step[] EveryFourEyesStep =
    [
        new(Kind.CreateItem, 0, 0, null, false, false, Expect: 200),
        new(Kind.CreateItem, 0, 0, null, false, false, Expect: 422),
        new(Kind.CreateItem, 1, 0, null, false, true, Expect: 403),
        new(Kind.Create, 0, 0, new DraftSpec("CountDifference", "2026-02-15", 0, [new LineSpec(0, false, 10m, null, "Available", 1m)]), false, false, Expect: 200),
        new(Kind.StatusPost, 0, 0, null, false, false, Expect: 404),
        new(Kind.JournalReverse, 0, 0, null, false, false, "2026-12-20", Expect: 404),
        new(Kind.FourEyesOn, 0, 0, null, false, false, Expect: 200),
        new(Kind.FourEyesOn, 0, 1, null, false, false, Expect: 200),
        new(Kind.FourEyesOn, 0, 2, null, false, false, Expect: 200),
        new(Kind.Post, 0, 0, null, false, false, Expect: 422),
        new(Kind.Reverse, 0, 0, null, false, false, "2026-12-20", Expect: 422),
        new(Kind.Post, 0, 0, null, false, false, Expect: 200, ExpectCosts: [10m], BySecond: true),
        new(Kind.Reverse, 0, 0, null, true, false, "2026-12-20", Expect: 412),
        new(Kind.Reverse, 0, 0, null, true, false, "2026-12-20", Expect: 412, StaleBy: -1),
        new(Kind.Reverse, 0, 0, null, true, false, "2026-12-20", Expect: 412, StaleBy: 1000),
        new(Kind.Reverse, 0, 0, null, false, true, "2026-12-20", Expect: 403),
        new(Kind.Reverse, 0, 0, null, false, false, null, Expect: 422),
        new(Kind.Reverse, 0, 0, null, false, false, "2026-02-14", Expect: 422),
        new(Kind.StatusCreate, 0, 0, null, false, false, Status: new StatusSpec("QualityHold", "2026-03-15", 0, [new MoveSpec(0, 3m, null, "Available", "Blocked")]), Expect: 200),
        new(Kind.StatusPost, 0, 0, null, false, false, Expect: 422),
        new(Kind.StatusPost, 0, 0, null, false, false, Expect: 200, BySecond: true),
        new(Kind.StatusReverse, 0, 0, null, false, false, "2026-03-14", Expect: 422),
        // REVERSE is not under four-eyes: the creator may send it.
        new(Kind.StatusReverse, 0, 0, null, false, false, "2026-12-20", Expect: 200),
        new(Kind.Reverse, 0, 0, null, false, false, "2026-12-20", Expect: 200, ExpectCosts: [-10m]),
        new(Kind.Reverse, 0, 0, null, false, false, "2026-12-20", Expect: 422),
        new(Kind.JournalCreate, 0, 0, null, false, false, Journal: new JournalSpec("2026-04-15", [new PostingSpec(0, 5m), new PostingSpec(1, -5m)]), Expect: 200),
        new(Kind.JournalPost, 0, 0, null, false, false, Expect: 422),
        new(Kind.JournalPost, 0, 0, null, false, false, Expect: 200, BySecond: true),
        // The second poster changed it, so that user is the last changer and the clerk still the creator.
        new(Kind.Create, 0, 1, new DraftSpec("CountDifference", "2026-05-15", 0, [new LineSpec(0, false, 1m, null, "Available", 1m)]), false, false, Expect: 200),
        new(Kind.Update, 0, 1, new DraftSpec("CountDifference", "2026-05-15", 0, [new LineSpec(0, false, 2m, null, "Available", 1m)]), false, false, Expect: 200, BySecond: true),
        new(Kind.Post, 0, 1, null, false, false, Expect: 422, BySecond: true),
        new(Kind.Post, 0, 1, null, false, false, Expect: 422),
        new(Kind.Update, 0, 1, new DraftSpec("CountDifference", null, 0, [new LineSpec(0, false, 2m, null, "Available", 1m)]), false, false, Expect: 200),
        new(Kind.Post, 0, 1, null, false, false, Expect: 422),
        new(Kind.Discard, 0, 1, null, false, false, Expect: 200),
        new(Kind.Discard, 0, 1, null, false, false, Expect: 422),
        new(Kind.Update, 0, 1, new DraftSpec("CountDifference", "2026-05-15", 0, [new LineSpec(0, false, 2m, null, "Available", 1m)]), false, false, Expect: 422),
    ];
}
