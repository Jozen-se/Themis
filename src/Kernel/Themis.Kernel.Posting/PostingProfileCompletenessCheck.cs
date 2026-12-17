using Themis.Kernel.Contracts.MasterData;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Posting;

/// <summary>
/// The completeness check of D-71 on a unit of work (step 5 brief, item 3; P5-2, P5-3, P5-5, P5-17; RR-144): one
/// implementation next to <see cref="PostingRuleActivity"/>, used as the R-PP-05 guard by ITEM.CREATE and
/// POSTING_PROFILE_RULE.END now, and by step 6's VALIDATE_POSTING_PROFILE and step 7's activations later. It reads the
/// company's fiscal periods, active groups and rules in statements that start after the caller's company row lock (class
/// 1b), applies the one pending change, and hands them to <see cref="PostingProfileGaps"/>, which calls the resolver's own
/// Resolve on the same rule rows.
/// </summary>
internal sealed class PostingProfileCompletenessCheck : IPostingProfileCompleteness
{
    // RR-62: hands the connection back as themis_app on successful return.
    public Task<IReadOnlyList<PostingProfileGap>> FindGapsAsync(IUnitOfWork unitOfWork, Guid companyId, PendingProfileChange? change, CancellationToken cancellationToken) =>
        FindCoreAsync(unitOfWork, companyId, change, cancellationToken).ThenResetRoleAsync(unitOfWork, cancellationToken);

    private static async Task<IReadOnlyList<PostingProfileGap>> FindCoreAsync(IUnitOfWork unitOfWork, Guid companyId, PendingProfileChange? change, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(unitOfWork);
        Code companyCode = await PostingProfileRuleStore.CompanyCodeAsync(unitOfWork, companyId, cancellationToken)
            ?? throw new InvalidOperationException($"Company {companyId} has no row; the caller locks it before the check (D-71).");
        IReadOnlyList<HorizonPeriod> periods = await PostingProfileRuleStore.PeriodsAsync(unitOfWork, companyId, cancellationToken);
        if (PostingProfileGaps.HorizonStart(periods) is null)
        {
            // P5-5: a company with no period that is not Closed has an empty horizon; step 6's CREATE_YEAR then runs the check.
            return [];
        }

        IReadOnlyList<ActiveGroup> active = await PostingProfileRuleStore.ActiveGroupsAsync(unitOfWork, companyId, cancellationToken);
        IReadOnlyList<CheckedCombination> combinations;
        PendingRuleEnd? ending = null;
        PostingProfileRuleView? endingRule = null;
        switch (change)
        {
            case null:
                combinations = PostingProfileGaps.ForGroups(active);
                break;
            case PendingItemActivation activation:
                // P5-17: the roles the new item's type makes count for its group, for that group only.
                combinations = PostingProfileGaps.ForGroups([new ActiveGroup(activation.ItemPostingGroup, new HashSet<ItemType> { activation.ItemType })]);
                break;
            case PendingRuleEnd end:
                ending = end;
                endingRule = await PostingProfileRuleStore.FindAsync(unitOfWork, end.RuleId, cancellationToken)
                    ?? throw new InvalidOperationException($"Posting profile rule {end.RuleId} has no row; rules are never deleted (R-MD-03).");
                if (!PostingEvents.IsCounted(endingRule.AccountRole))
                {
                    // Specification, Posting profile commands: END of a rule whose role is not counted runs no check.
                    return [];
                }

                // The ending rule can only open gaps for the combinations it matches: its role, the groups its item posting group
                // key allows that count the role, and the values of its other keys.
                PostingKeys ruleKeys = endingRule.ToKeys();
                combinations = [.. PostingProfileGaps.ForGroups(active.Where(group => ruleKeys.ItemPostingGroup is not { } key || key == group.ItemPostingGroup))
                    .Where(combination => string.Equals(combination.AccountRole, endingRule.AccountRole, StringComparison.Ordinal) && Covers(endingRule.AccountRole, ruleKeys, combination.Keys))];
                break;
            default:
                throw new ArgumentException($"Unknown pending change {change.GetType().Name}.", nameof(change));
        }

        if (combinations.Count == 0)
        {
            return [];
        }

        List<PostingRuleCandidate> rules = [];
        foreach (string role in combinations.Select(combination => combination.AccountRole).Distinct(StringComparer.Ordinal))
        {
            rules.AddRange(await PostingProfileStore.RulesAsync(unitOfWork, companyId, role, cancellationToken));
        }

        if (ending is not null)
        {
            // The pending END applied: the rule's new end replaces its stored one.
            int index = rules.FindIndex(rule => rule.Id == ending.RuleId);
            if (index >= 0)
            {
                rules[index] = rules[index] with { ValidTo = ending.ValidTo };
            }
        }

        return PostingProfileGaps.Find(companyId, companyCode, periods, combinations, rules);
    }

    /// <summary>Whether a rule with these keys matches a line with the combination's keys (resolution step 1, only the role's keys compared).</summary>
    private static bool Covers(string accountRole, PostingKeys rule, PostingKeys line)
    {
        AccountRoleDefinition role = AccountRoles.Get(accountRole);
        return (!role.Uses(MappingKeys.ItemPostingGroup) || rule.ItemPostingGroup is null || rule.ItemPostingGroup == line.ItemPostingGroup)
            && (!role.Uses(MappingKeys.PartyPostingGroup) || rule.PartyPostingGroup is null || rule.PartyPostingGroup == line.PartyPostingGroup)
            && (!role.Uses(MappingKeys.ShipToScope) || rule.ShipToScope is null || rule.ShipToScope == line.ShipToScope)
            && (!role.Uses(MappingKeys.TaxCode) || rule.TaxCodeId is null || rule.TaxCodeId == line.TaxCodeId)
            && (!role.Uses(MappingKeys.ReasonCode) || rule.ReasonCode is null || rule.ReasonCode == line.ReasonCode);
    }
}
