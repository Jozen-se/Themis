using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Contracts.Posting;

/// <summary>
/// VALIDATE_POSTING_PROFILE (milestone 2 step 6 brief, Build item 6; P6-3, P6-4): a company-scope query under
/// POSTING_PROFILE_RULE.READ, with no Idempotency-Key, audit or outbox event and no row lock. It runs as one REPEATABLE READ READ
/// ONLY transaction (<see cref="QuerySnapshotAttribute"/>), so every statement reads one snapshot, and calls the step 5
/// completeness check with no pending change. It returns the gaps (D-71), the roles of the events whose document types are not
/// built as information (D-67) and the hidden-rule warnings (P6-4). Warnings never block a command. SOFT_CLOSE runs the same
/// code under its company row lock.
/// </summary>
[Query("POSTING_PROFILE_RULE.READ")]
[QuerySnapshot]
[ScopeKinds(ScopeKind.Company)]
public sealed record ValidatePostingProfile(Guid CompanyId) : IQuery<PostingProfileValidation>, IScopedRequest
{
    public RequestScope Scope => RequestScope.ForCompany(CompanyId);
}

/// <summary>A posting event whose document type is not built in this release: its roles are listed as information, not as gaps (D-67).</summary>
public sealed record UnbuiltPostingEvent(string EventId, string Description, string? DocumentType, IReadOnlyList<string> Roles);

/// <summary>
/// The hidden-rule warning (P6-4, D4 and E2, owner 2026-12-18): a pair of the company's rules with the same role and overlapping
/// validity, where neither rule's keys specialise the other's and both match some key combination (<see cref="SharedKeys"/>, the
/// most specific pattern both match). <see cref="HiddenRuleId"/> is the pair's rule that the key order ranks lower.
/// <see cref="WinnerRuleId"/> is the rule that resolution picks for <see cref="SharedKeys"/> on <see cref="From"/>, the first day
/// of the overlap, among all the company's rules of the role: the pair's higher-ranking rule, or a third, more specific rule that
/// matches the pattern on that day, which then replaces the pair's winner in the warning. The warning spans <see cref="From"/> to
/// <see cref="To"/> (exclusive; null means open-ended), the pair's overlap; the winner is not resolved again later in it.
/// </summary>
public sealed record HiddenRuleWarning(string AccountRole, Guid WinnerRuleId, Guid HiddenRuleId, PostingKeys SharedKeys, BusinessDate From, BusinessDate? To);

/// <summary>What VALIDATE_POSTING_PROFILE returns (P6-3): the company, its gaps, the information on unbuilt events and the warnings; complete when there is no gap.</summary>
public sealed record PostingProfileValidation(
    Guid CompanyId,
    bool Complete,
    IReadOnlyList<PostingProfileGap> Gaps,
    IReadOnlyList<UnbuiltPostingEvent> Information,
    IReadOnlyList<HiddenRuleWarning> Warnings);

/// <summary>The route of VALIDATE_POSTING_PROFILE (step 6 brief, Build item 6).</summary>
public static class PostingProfileValidationRoutes
{
    public const string Validation = "/v1/kernel/companies/{companyId}/posting-profile/validation";
}
