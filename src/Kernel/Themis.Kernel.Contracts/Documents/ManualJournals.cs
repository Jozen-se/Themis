using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Contracts.Documents;

/// <summary>
/// One line of a manual journal draft as the client sends it (milestone 2 step 11, P11-4): an account of the company's chart, a
/// signed amount that is not 0, debit positive (D-15), with at most 4 decimals, and an optional description of at most 200
/// characters; a line without one stores the header's description as it is at that write. Lines are matched by line number,
/// positive and unique in the request.
/// </summary>
public sealed record ManualJournalLineInput(
    [property: RequiredMember] int? LineNumber,
    Guid? AccountId = null,
    decimal? Amount = null,
    string? Description = null);

/// <summary>
/// MANUAL_JOURNAL.CREATE (milestone 2 step 11; D-75): a Draft for the company in the body, which is the command's scope (R-SEC-01).
/// The description holds 1 to 200 characters after trimming. The currency is the company's base currency, set by the system; the
/// draft reference is the document id. A draft may be unbalanced, may have fewer than two lines and may have no posting date: POST
/// decides all three.
/// </summary>
[CommandRules("R-DOC-01", "D-15", "D-40", "D-75")]
[CommandAudits("Document", "DocumentLine", "ManualJournal")]
[CommandEvents("MANUAL_JOURNAL_CREATED")]
[CommandErrors("document_date_required", "date_out_of_range", "line_number_required", "company_required", "description_required", "description_too_long", "external_reference_too_long", "line_number_not_positive", "line_number_duplicate", "account_required", "line_amount_required", "line_amount_zero", "line_amount_precision", "value_out_of_range", "line_limit_exceeded", "company_unknown", "account_unknown", "company_not_active", "account_other_chart")]
[CommandTransition("MANUAL_JOURNAL", "Draft", "Draft")]
[Command("MANUAL_JOURNAL.CREATE")]
[ScopeKinds(ScopeKind.Company)]
public sealed record CreateManualJournal(
    Guid CompanyId,
    [property: RequiredMember] BusinessDate? DocumentDate,
    string? Description = null,
    string? ExternalReference = null,
    BusinessDate? PostingDate = null,
    IReadOnlyList<ManualJournalLineInput>? Lines = null) : ICommand<ManualJournalView>, IScopedRequest
{
    public RequestScope Scope => RequestScope.ForCompany(CompanyId);
}

/// <summary>
/// MANUAL_JOURNAL.UPDATE (milestone 2 step 11): the whole draft on its current version (R-DOC-02, R-API-02). Lines are matched by
/// line number: a new number inserts, an existing one updates, a line left out becomes Cancelled, a cancelled number given again
/// reopens the line with the new values; nothing is deleted. Id from the route; the scope from the record.
/// </summary>
[CommandRules("R-DOC-02", "R-API-02", "R-DOC-01", "D-15", "D-75")]
[CommandAudits("Document", "DocumentLine", "ManualJournal")]
[CommandEvents("MANUAL_JOURNAL_UPDATED")]
[CommandErrors("document_date_required", "date_out_of_range", "line_number_required", "description_required", "description_too_long", "external_reference_too_long", "line_number_not_positive", "line_number_duplicate", "account_required", "line_amount_required", "line_amount_zero", "line_amount_precision", "value_out_of_range", "line_limit_exceeded", "manual_journal_not_found", "version_stale", "document_not_draft", "account_unknown", "account_other_chart")]
[CommandTransition("MANUAL_JOURNAL", "Draft", "Draft")]
[Command("MANUAL_JOURNAL.UPDATE")]
[ScopeKinds(ScopeKind.Company)]
public sealed record UpdateManualJournal(
    Guid Id,
    long ExpectedVersion,
    [property: RequiredMember] BusinessDate? DocumentDate,
    string? Description = null,
    string? ExternalReference = null,
    BusinessDate? PostingDate = null,
    IReadOnlyList<ManualJournalLineInput>? Lines = null) : ICommand<ManualJournalView>, IVersionedCommand;

/// <summary>MANUAL_JOURNAL.DISCARD (milestone 2 step 11): Draft to Discarded on the current version; the row stays (R-DOC-06).</summary>
[CommandRules("R-DOC-01", "R-DOC-06", "R-API-02")]
[CommandAudits("Document")]
[CommandEvents("MANUAL_JOURNAL_DISCARDED")]
[CommandErrors("manual_journal_not_found", "version_stale", "transition_not_allowed")]
[CommandTransition("MANUAL_JOURNAL", "Draft", "Discarded")]
[Command("MANUAL_JOURNAL.DISCARD")]
[ScopeKinds(ScopeKind.Company)]
public sealed record DiscardManualJournal(Guid Id, long ExpectedVersion) : ICommand<ManualJournalView>, IVersionedCommand;

/// <summary>
/// MANUAL_JOURNAL.POST (milestone 2 step 11; Sensitive permission; D-75): Draft to Posted on the current version. In one transaction
/// the posting service writes one journal entry with one line per Open line, in the base currency and without account roles, and
/// takes the gapless document number of the posting date's fiscal year and that year's journal entry number, or nothing happens
/// (R-LED-05, R-LED-07, R-DOC-07). The Open lines are at least two and sum to 0 (R-LED-02), no amount has more decimals than the
/// currency (R-MON-02), and every account is in the company's chart, Active and not a control account (R-ACC-01), decided on the
/// locked account rows (R-LED-08). A SoftClosed period needs FISCAL_PERIOD.POST_SOFT_CLOSED in the document's company (R-LED-04).
/// With the company's four-eyes setting of this document type on, the user who created the document or last changed it is refused (R-SEC-03, D-62).
/// </summary>
[CommandRules("R-LED-02", "R-LED-04", "R-LED-05", "R-LED-07", "R-LED-08", "R-ACC-01", "R-MON-02", "R-DOC-01", "R-DOC-07", "R-DOC-08", "D-65", "D-75", "R-SEC-03")]
[CommandAudits("Document")]
[CommandEvents("JOURNAL_POSTED")]
[CommandErrors("number_already_issued", "manual_journal_not_found", "version_stale", "transition_not_allowed", "four_eyes_required", "posting_date_required", "company_not_active", "no_open_lines", "journal_too_few_lines", "fiscal_period_not_found", "fiscal_period_not_open", "fiscal_period_soft_closed", "document_currency_not_base_currency", "amount_precision_exceeded", "journal_not_balanced", "account_other_chart", "account_not_active", "control_account_not_allowed", "number_series_missing")]
[CommandTransition("MANUAL_JOURNAL", "Draft", "Posted")]
[Command("MANUAL_JOURNAL.POST")]
[ScopeKinds(ScopeKind.Company)]
public sealed record PostManualJournal(Guid Id, long ExpectedVersion) : ICommand<ManualJournalView>, IVersionedCommand;

/// <summary>
/// MANUAL_JOURNAL.REVERSE (milestone 2 step 11; Sensitive permission; D-56, D-74, D-75): Posted to Reversed on the current version,
/// the whole document and once. The posting date is the reversal's own: not before the original posting date and in a period that
/// takes postings (R-LED-04). The posting service writes one reversing journal entry with the original lines and negated amounts
/// (R-LED-01), numbered in the reversal date's fiscal year; the document keeps its number and takes no other. A Blocked account
/// takes the reversal, an Inactive one does not (R-PP-03). The reason holds 1 to 500 characters after trimming.
/// </summary>
[CommandRules("R-LED-01", "R-LED-04", "R-LED-05", "R-LED-07", "R-LED-08", "R-PP-03", "R-DOC-01", "R-DOC-07", "R-DOC-08", "D-56", "D-74", "D-75")]
[CommandAudits("Document")]
[CommandEvents("MANUAL_JOURNAL_REVERSED")]
[CommandErrors("number_already_issued", "date_out_of_range", "reason_required", "reason_too_long", "manual_journal_not_found", "version_stale", "transition_not_allowed", "posting_date_required", "reversal_date_before_original", "company_not_active", "fiscal_period_not_found", "fiscal_period_not_open", "fiscal_period_soft_closed", "account_inactive", "number_series_missing")]
[CommandTransition("MANUAL_JOURNAL", "Posted", "Reversed")]
[Command("MANUAL_JOURNAL.REVERSE")]
[ScopeKinds(ScopeKind.Company)]
public sealed record ReverseManualJournal(Guid Id, long ExpectedVersion, BusinessDate? PostingDate = null, string? Reason = null) : ICommand<ManualJournalView>, IVersionedCommand;

/// <summary>A line of a manual journal as the API returns it; the signed amount travels as a string (D-15, D-37).</summary>
public sealed record ManualJournalLineView(
    Guid Id,
    int LineNumber,
    LineStatus LineStatus,
    Guid AccountId,
    decimal Amount,
    string Description,
    long Version);

/// <summary>
/// A manual journal with its header, its description and its non-Cancelled lines, as every command and the read return it. The
/// document number is empty until posting assigns it; the reason and the three reversal fields are empty until REVERSE sets them
/// (D-74); the version is the ETag (R-API-02).
/// </summary>
public sealed record ManualJournalView(
    Guid Id,
    Guid CompanyId,
    string DocumentType,
    DocumentStatus Status,
    string? DocumentNumber,
    string DraftReference,
    BusinessDate DocumentDate,
    BusinessDate? PostingDate,
    CurrencyCode Currency,
    string Description,
    string? ExternalReference,
    DateTimeOffset? PostedAt,
    Guid? PostedBy,
    string? Reason,
    DateTimeOffset? ReversedAt,
    Guid? ReversedBy,
    BusinessDate? ReversalPostingDate,
    long Version,
    IReadOnlyList<ManualJournalLineView> Lines) : IVersionedResult;

/// <summary>GET /v1/kernel/companies/{companyId}/manual-journals/{id} (MANUAL_JOURNAL.READ, D-47): the scope is the company in the route, checked before anything is loaded.</summary>
[Query("MANUAL_JOURNAL.READ")]
[ScopeKinds(ScopeKind.Company)]
public sealed record GetManualJournal(Guid CompanyId, Guid Id) : IQuery<ManualJournalView>, IScopedRequest
{
    public RequestScope Scope => RequestScope.ForCompany(CompanyId);
}
