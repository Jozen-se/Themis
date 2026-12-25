using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Contracts.Posting;

/// <summary>
/// POSTING_PROFILE_RULE.CREATE (milestone 2 step 5 brief, item 5; P5-8, P5-9, P5-10, P5-18, P5-19; D-71): a rule mapping an
/// account role to an account in the company of the body, which is the command's scope (R-SEC-01). Company scope and
/// Sensitive. Invalid input (400) is checked first and the rule checks (422) only on valid input, every violation of a
/// stage returned together: R-PP-07 (no ship-to scope, no tax code, an Active account in the company's chart), R-PP-04
/// (the control flag), R-PP-06 (no key outside the role) and R-MD-02 (no overlap, and a valid_from after every posted line
/// whose recorded rule the new rule would beat). Takes the company row FOR UPDATE (class 1b), then reads the account FOR
/// SHARE (D-69).
/// </summary>
[CommandRules("D-55", "D-69", "D-71", "R-PP-04", "R-PP-06", "R-PP-07", "R-MD-02", "R-MD-06", "R-LED-08", "RR-150")]
[CommandAudits("PostingProfileRule")]
[CommandEvents("POSTING_PROFILE_RULE_CREATED")]
[CommandErrors("date_out_of_range", "company_required", "account_role_required", "account_role_unknown", "account_role_not_rule_mapped", "account_required", "valid_from_required", "valid_to_not_after_valid_from", "company_unknown", "account_unknown", "item_posting_group_unknown",
    "ship_to_scope_not_available", "tax_code_not_available", "account_not_active", "account_other_chart", "account_control_mismatch", "key_not_in_role", "posting_rule_overlap", "posting_rule_used_after_date")]
[Command("POSTING_PROFILE_RULE.CREATE")]
[ScopeKinds(ScopeKind.Company)]
public sealed record CreatePostingProfileRule(
    Guid CompanyId,
    string AccountRole,
    Guid AccountId,
    BusinessDate? ValidFrom,
    BusinessDate? ValidTo = null,
    Code? ItemPostingGroup = null,
    PartyPostingGroup? PartyPostingGroup = null,
    ShipToScope? ShipToScope = null,
    Guid? TaxCodeId = null,
    ReasonCode? ReasonCode = null) : ICommand<PostingProfileRuleView>, IScopedRequest
{
    public RequestScope Scope => RequestScope.ForCompany(CompanyId);

    /// <summary>The rule's mapping keys (a method, so it is no member of the request body).</summary>
    public PostingKeys ToKeys() => new(ItemPostingGroup, PartyPostingGroup, ShipToScope, TaxCodeId, ReasonCode);
}

/// <summary>
/// POSTING_PROFILE_RULE.UPDATE (step 5 brief, item 5; P5-8, D-71): changes the rule's account from the date
/// <see cref="EffectiveFrom"/> (D). The rule is shortened to end at D and its successor, with the same role, keys and end
/// and the new account, is inserted, both in this command. When no journal line references the rule and D equals its
/// valid_from, the account changes in place. Except for the in-place change, D lies after valid_from, before the current
/// valid_to when there is one (posting_rule_date_out_of_range), and after the latest posting date of every journal line
/// that references the rule (posting_rule_used_after_date), both 422 under R-MD-02. The new account passes the R-PP-07 and
/// R-PP-04 checks. A rule's role, keys and valid_from never change, nor does its end here: a request carrying any of them
/// is invalid input (400, posting_rule_field_fixed). Locks its rule row by the versioned update (class 1), then the company
/// row FOR UPDATE (class 1b), then reads its new account FOR SHARE.
/// </summary>
[CommandRules("D-69", "D-71", "R-API-02", "R-PP-04", "R-PP-07", "R-MD-02", "R-LED-08", "RR-150")]
[CommandAudits("PostingProfileRule")]
[CommandEvents("POSTING_PROFILE_RULE_UPDATED")]
[CommandErrors("date_out_of_range", "posting_rule_field_fixed", "account_required", "effective_from_required", "posting_rule_not_found", "version_stale", "account_unknown", "account_not_active", "account_other_chart", "account_control_mismatch", "posting_rule_date_out_of_range", "posting_rule_used_after_date")]
[Command("POSTING_PROFILE_RULE.UPDATE")]
[ScopeKinds(ScopeKind.Company)]
public sealed record UpdatePostingProfileRule(
    Guid Id,
    Guid AccountId,
    BusinessDate? EffectiveFrom,
    long ExpectedVersion,
    string? AccountRole = null,
    Code? ItemPostingGroup = null,
    PartyPostingGroup? PartyPostingGroup = null,
    ShipToScope? ShipToScope = null,
    Guid? TaxCodeId = null,
    ReasonCode? ReasonCode = null,
    BusinessDate? ValidFrom = null,
    BusinessDate? ValidTo = null) : ICommand<PostingProfileRuleChange>, IVersionedCommand;

/// <summary>
/// POSTING_PROFILE_RULE.END (step 5 brief, item 5; P5-6, P5-8, D-71): sets or shortens valid_to; it never extends or clears
/// it, because a rule is extended by creating a new one. The new valid_to lies after valid_from, before the current valid_to
/// when there is one (posting_rule_date_out_of_range) and after the latest posting date of every journal line that
/// references the rule (posting_rule_used_after_date), both 422 under R-MD-02. Rejected under R-PP-05 when the profile
/// would become incomplete (posting_profile_incomplete); END of a rule whose role is not counted runs no check. The role,
/// keys and valid_from are fixed (400, posting_rule_field_fixed). Locks its rule row by the versioned update (class 1),
/// then the company row FOR UPDATE (class 1b).
/// </summary>
[CommandRules("D-71", "R-API-02", "R-PP-05", "R-MD-02", "R-LED-08", "RR-144")]
[CommandAudits("PostingProfileRule")]
[CommandEvents("POSTING_PROFILE_RULE_ENDED")]
[CommandErrors("date_out_of_range", "posting_rule_field_fixed", "valid_to_required", "posting_rule_not_found", "version_stale", "posting_rule_date_out_of_range", "posting_rule_used_after_date", "posting_profile_incomplete")]
[Command("POSTING_PROFILE_RULE.END")]
[ScopeKinds(ScopeKind.Company)]
public sealed record EndPostingProfileRule(
    Guid Id,
    BusinessDate? ValidTo,
    long ExpectedVersion,
    string? AccountRole = null,
    Code? ItemPostingGroup = null,
    PartyPostingGroup? PartyPostingGroup = null,
    ShipToScope? ShipToScope = null,
    Guid? TaxCodeId = null,
    ReasonCode? ReasonCode = null,
    BusinessDate? ValidFrom = null) : ICommand<PostingProfileRuleView>, IVersionedCommand;

/// <summary>A posting profile rule as the commands and queries return it (Specification, PostingProfileRule); valid_to is exclusive.</summary>
public sealed record PostingProfileRuleView(
    Guid Id,
    Guid CompanyId,
    string AccountRole,
    Code? ItemPostingGroup,
    PartyPostingGroup? PartyPostingGroup,
    ShipToScope? ShipToScope,
    Guid? TaxCodeId,
    ReasonCode? ReasonCode,
    Guid AccountId,
    Guid ChartId,
    BusinessDate ValidFrom,
    BusinessDate? ValidTo,
    long Version) : IVersionedResult
{
    /// <summary>The rule's mapping keys (a method, so it is no member of the API response or an event payload).</summary>
    public PostingKeys ToKeys() => new(ItemPostingGroup, PartyPostingGroup, ShipToScope, TaxCodeId, ReasonCode);
}

/// <summary>
/// What POSTING_PROFILE_RULE.UPDATE returns (P5-8, P5-15): the rule that carries the new account from D, which is the
/// successor or, for an in-place change, the rule itself, and the shortened predecessor when there is one. The ETag is the
/// version of <see cref="Rule"/>.
/// </summary>
public sealed record PostingProfileRuleChange(PostingProfileRuleView Rule, PostingProfileRuleView? Predecessor) : IVersionedResult
{
    public long Version => Rule.Version;
}

/// <summary>GET /v1/kernel/posting-profile-rules/{id} (POSTING_PROFILE_RULE.READ): the scope is the rule's company; a missing rule is 404.</summary>
[Query("POSTING_PROFILE_RULE.READ")]
[ScopeKinds(ScopeKind.Company)]
public sealed record GetPostingProfileRule(Guid Id) : IQuery<PostingProfileRuleView>;

/// <summary>
/// GET /v1/kernel/companies/{companyId}/posting-profile-rules (POSTING_PROFILE_RULE.READ): the company's rules, optionally
/// of one role and valid on one date, ordered by role, valid_from and id, at most
/// <see cref="Organisation.OrganisationRoutes.ListLimit"/> rows (the step 3 list limit).
/// </summary>
[Query("POSTING_PROFILE_RULE.READ")]
[ScopeKinds(ScopeKind.Company)]
public sealed record ListPostingProfileRules(Guid CompanyId, string? AccountRole = null, BusinessDate? Date = null) : IQuery<IReadOnlyList<PostingProfileRuleView>>, IScopedRequest
{
    public RequestScope Scope => RequestScope.ForCompany(CompanyId);
}

/// <summary>The posting profile rule routes (step 5 brief, item 5; Build Brief, API conventions).</summary>
public static class PostingProfileRuleRoutes
{
    public const string Rules = "/v1/kernel/posting-profile-rules";
    public const string Rule = "/v1/kernel/posting-profile-rules/{id}";
    public const string RuleUpdate = "/v1/kernel/posting-profile-rules/{id}/update";
    public const string RuleEnd = "/v1/kernel/posting-profile-rules/{id}/end";
    public const string CompanyRules = "/v1/kernel/companies/{companyId}/posting-profile-rules";

    /// <summary>The command routes the composition root maps through the kernel pipeline.</summary>
    public static IReadOnlyList<ICommandRoute> Commands { get; } =
    [
        new CommandRoute<CreatePostingProfileRule, PostingProfileRuleView>(Rules),
        new CommandRoute<UpdatePostingProfileRule, PostingProfileRuleChange>(RuleUpdate),
        new CommandRoute<EndPostingProfileRule, PostingProfileRuleView>(RuleEnd),
    ];
}
