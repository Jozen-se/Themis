using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Posting;

/// <summary>
/// The hidden-rule warning of VALIDATE_POSTING_PROFILE (milestone 2 step 6 brief, P6-4; Specification, Configuration check) as
/// a pure function over a company's rules: for each pair of rules with the same role and overlapping validity, where neither
/// rule's keys specialise the other's and both match some key combination, one warning naming both rules, the shared key
/// pattern (the most specific pattern both match: the union of their keys), the overlap dates and the winner. The winner is
/// the rule resolution itself picks for the shared pattern on the first day of the overlap (<see cref="AccountResolver.Winner"/>,
/// R-PP-01, D-19), which is a third, more specific rule when one wins there (D4, owner 2026-12-18); the hidden rule is the pair's
/// rule that ranks lower in the key order. The
/// Specification's example: (TRADE_GOODS, any) hides (any, EU) for the combination (TRADE_GOODS, EU). A warning never blocks a
/// command (P6-4).
/// </summary>
internal static class PostingProfileWarnings
{
    public static IReadOnlyList<HiddenRuleWarning> Find(IEnumerable<PostingRuleCandidate> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        List<HiddenRuleWarning> warnings = [];
        foreach (IGrouping<string, PostingRuleCandidate> byRole in rules.GroupBy(rule => rule.AccountRole, StringComparer.Ordinal))
        {
            AccountRoleDefinition? role = AccountRoles.Find(byRole.Key);
            if (role is null)
            {
                continue;
            }

            PostingRuleCandidate[] candidates = [.. byRole.OrderBy(rule => rule.Id)];
            for (int i = 0; i < candidates.Length; i++)
            {
                for (int j = i + 1; j < candidates.Length; j++)
                {
                    if (Warn(role, candidates[i], candidates[j], candidates) is { } warning)
                    {
                        warnings.Add(warning);
                    }
                }
            }
        }

        return [.. warnings
            .OrderBy(warning => warning.AccountRole, StringComparer.Ordinal)
            .ThenBy(warning => warning.From)
            .ThenBy(warning => warning.WinnerRuleId)
            .ThenBy(warning => warning.HiddenRuleId)];
    }

    /// <summary>The P6-4 warning for one pair of the same role judged on its own, or null when the pair hides nothing.</summary>
    public static HiddenRuleWarning? Warn(AccountRoleDefinition role, PostingRuleCandidate left, PostingRuleCandidate right) =>
        Warn(role, left, right, [left, right]);

    /// <summary>
    /// The P6-4 warning for one pair of the same role, or null when the pair hides nothing. The winner is the rule resolution picks for
    /// the shared key pattern on the first day of the overlap among all of the role's <paramref name="rules"/> (D4, owner 2026-12-18),
    /// so a third, more specific rule is named when it wins there; the hidden rule is the pair's rule that ranks lower.
    /// </summary>
    public static HiddenRuleWarning? Warn(AccountRoleDefinition role, PostingRuleCandidate left, PostingRuleCandidate right, IReadOnlyList<PostingRuleCandidate> rules)
    {
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentNullException.ThrowIfNull(role);
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);

        // P6-4: overlapping validity; valid_from inclusive, valid_to exclusive (Specification, Effective dating).
        BusinessDate from = left.ValidFrom >= right.ValidFrom ? left.ValidFrom : right.ValidFrom;
        BusinessDate? to = (left.ValidTo, right.ValidTo) switch
        {
            (null, null) => null,
            ({ } l, null) => l,
            (null, { } r) => r,
            ({ } l, { } r) => l <= r ? l : r,
        };
        if (to is { } end && end <= from)
        {
            return null;
        }

        // P6-4: neither rule's keys specialise the other's (each sets a key of the role the other leaves empty). One that
        // specialises the other wins only where it is meant to, which is the point of the key order (R-PP-01).
        if (Specialises(role, left.Keys, right.Keys) || Specialises(role, right.Keys, left.Keys))
        {
            return null;
        }

        // P6-4: both match some key combination, and the resolver's key order (R-PP-01, D-19) picks the winner there.
        // WouldBeat is false for both when a key both set differs, so no combination matches both.
        PostingRuleCandidate winner;
        PostingRuleCandidate hidden;
        if (AccountResolver.WouldBeat(role, left.Keys, right.Keys))
        {
            (winner, hidden) = (left, right);
        }
        else if (AccountResolver.WouldBeat(role, right.Keys, left.Keys))
        {
            (winner, hidden) = (right, left);
        }
        else
        {
            return null;
        }

        // D4: the rule resolution picks for the shared pattern, which is a third rule when one matches it more specifically.
        PostingKeys shared = Shared(role, left.Keys, right.Keys);
        PostingRuleCandidate resolved = AccountResolver.Winner(role, from, shared, rules) ?? winner;
        return new HiddenRuleWarning(role.Code, resolved.Id, hidden.Id, shared, from, to);
    }

    /// <summary>Whether <paramref name="specific"/> sets every key of the role that <paramref name="general"/> sets (identical key sets included).</summary>
    private static bool Specialises(AccountRoleDefinition role, PostingKeys specific, PostingKeys general) =>
        AccountRoles.RankingOrder.All(key => !role.Uses(key) || !general.Has(key) || specific.Has(key));

    /// <summary>The most specific pattern both rules match: each key of the role set by either rule (the values agree where both set it).</summary>
    private static PostingKeys Shared(AccountRoleDefinition role, PostingKeys left, PostingKeys right) => new(
        role.Uses(MappingKeys.ItemPostingGroup) ? left.ItemPostingGroup ?? right.ItemPostingGroup : null,
        role.Uses(MappingKeys.PartyPostingGroup) ? left.PartyPostingGroup ?? right.PartyPostingGroup : null,
        role.Uses(MappingKeys.ShipToScope) ? left.ShipToScope ?? right.ShipToScope : null,
        role.Uses(MappingKeys.TaxCode) ? left.TaxCodeId ?? right.TaxCodeId : null,
        role.Uses(MappingKeys.ReasonCode) ? left.ReasonCode ?? right.ReasonCode : null);
}
