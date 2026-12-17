using Themis.Kernel.Contracts.MasterData;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Posting;

/// <summary>A fiscal period of the company as the completeness check reads it: inclusive dates and whether it is Closed.</summary>
internal sealed record HorizonPeriod(BusinessDate Start, BusinessDate End, bool Closed);

/// <summary>An item posting group active in the company (an Active ItemCompany row uses it) with the item types that use it there.</summary>
internal sealed record ActiveGroup(Code ItemPostingGroup, IReadOnlySet<ItemType> ItemTypes);

/// <summary>One role and one value of each of its keys that the completeness check resolves (D-71): a slice of the profile.</summary>
internal sealed record CheckedCombination(string AccountRole, PostingKeys Keys);

/// <summary>
/// The completeness check of D-71 as a pure function (step 5 brief, item 3; P5-2, P5-5, RR-144). The horizon runs from the
/// first day of the company's earliest fiscal period that is not Closed, with no end; dates inside Closed periods need no
/// rule, dates between fiscal years do, and a company with no period that is not Closed has an empty horizon. For each
/// checked combination the horizon is split at its start, at each candidate rule's valid_from and valid_to and at the
/// edges of the Closed periods; the Closed segments are removed, and the resolver's own <see cref="AccountResolver.Resolve"/>
/// runs on the same rule rows at the start of each remaining segment, so the check and a posting can never disagree. Between
/// two breakpoints no rule starts or ends, so the resolution of a segment's first day holds for the whole segment. Adjacent
/// failing segments are reported as one gap; the last segment is open.
/// </summary>
internal static class PostingProfileGaps
{
    /// <summary>The first day of the horizon, or null when every period is Closed or the company has none (P5-5).</summary>
    public static BusinessDate? HorizonStart(IEnumerable<HorizonPeriod> periods) =>
        periods.Where(period => !period.Closed).Select(period => (BusinessDate?)period.Start).Min();

    /// <summary>The gaps of the combinations, in the order given and by date within each.</summary>
    public static IReadOnlyList<PostingProfileGap> Find(
        Guid companyId,
        Code companyCode,
        IReadOnlyList<HorizonPeriod> periods,
        IReadOnlyList<CheckedCombination> combinations,
        IReadOnlyList<PostingRuleCandidate> rules)
    {
        ArgumentNullException.ThrowIfNull(periods);
        ArgumentNullException.ThrowIfNull(combinations);
        ArgumentNullException.ThrowIfNull(rules);
        List<PostingProfileGap> gaps = [];
        if (HorizonStart(periods) is not { } start)
        {
            return gaps;
        }

        List<HorizonPeriod> closed = [.. periods.Where(period => period.Closed && period.End >= start)];
        foreach (CheckedCombination combination in combinations)
        {
            List<PostingRuleCandidate> candidates = [.. rules.Where(rule => string.Equals(rule.AccountRole, combination.AccountRole, StringComparison.Ordinal))];
            List<BusinessDate> breakpoints = Breakpoints(start, closed, candidates);
            BusinessDate? gapFrom = null;
            foreach (BusinessDate segment in breakpoints)
            {
                bool failing = !InsideClosed(segment, closed) && AccountResolver.Resolve(combination.AccountRole, segment, combination.Keys, candidates).IsFailure;
                if (failing)
                {
                    gapFrom ??= segment;
                    continue;
                }

                if (gapFrom is { } from)
                {
                    gaps.Add(new PostingProfileGap(companyId, companyCode, combination.AccountRole, combination.Keys, from, segment));
                    gapFrom = null;
                }
            }

            if (gapFrom is { } openFrom)
            {
                gaps.Add(new PostingProfileGap(companyId, companyCode, combination.AccountRole, combination.Keys, openFrom, To: null));
            }
        }

        return gaps;
    }

    /// <summary>
    /// The combinations to check for one group and one role: the group in the item posting group key when the role uses it,
    /// and every value of each other key of the role (P5-5: the four reason codes of INVENTORY_ADJUSTMENT). A tax code key
    /// cannot be enumerated before TaxCode exists (Phase 2, D-55), and no counted role uses one before then.
    /// </summary>
    public static IEnumerable<CheckedCombination> Combinations(string accountRole, Code? itemPostingGroup)
    {
        AccountRoleDefinition role = AccountRoles.Get(accountRole);
        if (role.Uses(MappingKeys.TaxCode))
        {
            throw new InvalidOperationException($"{role.Code} is keyed by tax code, which cannot be enumerated before TaxCode exists (D-55); it is not a counted role in Phase 0.");
        }

        IEnumerable<PostingKeys> keys = [new PostingKeys(role.Uses(MappingKeys.ItemPostingGroup) ? itemPostingGroup : null)];
        if (role.Uses(MappingKeys.PartyPostingGroup))
        {
            keys = keys.SelectMany(key => Enum.GetValues<PartyPostingGroup>().Select(value => key with { PartyPostingGroup = value }));
        }

        if (role.Uses(MappingKeys.ShipToScope))
        {
            keys = keys.SelectMany(key => Enum.GetValues<ShipToScope>().Select(value => key with { ShipToScope = value }));
        }

        if (role.Uses(MappingKeys.ReasonCode))
        {
            keys = keys.SelectMany(key => Enum.GetValues<ReasonCode>().Select(value => key with { ReasonCode = value }));
        }

        return keys.Select(key => new CheckedCombination(role.Code, key));
    }

    /// <summary>The checked combinations of the active groups: for each group, every role counted for the item types that use it (P5-17).</summary>
    public static IReadOnlyList<CheckedCombination> ForGroups(IEnumerable<ActiveGroup> groups)
    {
        List<CheckedCombination> combinations = [];
        foreach (ActiveGroup group in groups)
        {
            foreach (string role in PostingEvents.CountedRoles.Where(role => group.ItemTypes.Any(type => PostingEvents.CountedRolesFor(type).Contains(role, StringComparer.Ordinal))))
            {
                combinations.AddRange(Combinations(role, group.ItemPostingGroup));
            }
        }

        return combinations;
    }

    private static List<BusinessDate> Breakpoints(BusinessDate start, IReadOnlyList<HorizonPeriod> closed, IEnumerable<PostingRuleCandidate> candidates)
    {
        SortedSet<BusinessDate> points = [start];
        foreach (PostingRuleCandidate rule in candidates)
        {
            points.Add(rule.ValidFrom);
            if (rule.ValidTo is { } to)
            {
                points.Add(to);
            }
        }

        foreach (HorizonPeriod period in closed)
        {
            points.Add(period.Start);
            points.Add(period.End.AddDays(1));
        }

        return [.. points.Where(point => point >= start)];
    }

    private static bool InsideClosed(BusinessDate date, IReadOnlyList<HorizonPeriod> closed) =>
        closed.Any(period => date >= period.Start && date <= period.End);
}
