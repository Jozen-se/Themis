using Themis.Kernel.Contracts.MasterData;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Posting;

/// <summary>
/// What an installation must still map before it can post goods receipts (milestone 3 step 6, S6-14): the check of D-71 for the two account
/// roles that no built command counts yet, for the groups of Active Stocked items of every company. Themis.Migrator prints it on every run;
/// it refuses nothing. The counted roles of D-71 stay those of <see cref="PostingEvents.CountedRoles"/>.
/// </summary>
internal static class GoodsReceiptProfileReport
{
    /// <summary>The roles of a goods receipt and its reversal beside INVENTORY, which is counted already.</summary>
    public static IReadOnlyList<string> Roles { get; } = [AccountRoles.GoodsReceivedNotInvoiced, AccountRoles.ReceiptReversalDifference];

    public static async Task<IReadOnlyList<PostingProfileGap>> FindAsync(IUnitOfWork unitOfWork, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(unitOfWork);
        List<PostingProfileGap> gaps = [];
        foreach ((Guid companyId, Code companyCode) in await PostingProfileRuleStore.CompaniesAsync(unitOfWork, cancellationToken))
        {
            IReadOnlyList<HorizonPeriod> periods = await PostingProfileRuleStore.PeriodsAsync(unitOfWork, companyId, cancellationToken);
            CheckedCombination[] combinations = [.. (await PostingProfileRuleStore.ActiveGroupsAsync(unitOfWork, companyId, cancellationToken))
                .Where(group => group.ItemTypes.Contains(ItemType.Stocked))
                .SelectMany(group => Roles.SelectMany(role => PostingProfileGaps.Combinations(role, group.ItemPostingGroup)))];
            gaps.AddRange(PostingProfileGaps.Find(companyId, companyCode, periods, combinations, await PostingProfileStore.CompanyRulesAsync(unitOfWork, companyId, cancellationToken)));
        }

        return gaps;
    }

    /// <summary>The lines the migrator prints: a count, then one line per company, role, group and period without a rule.</summary>
    public static IEnumerable<string> Lines(IReadOnlyList<PostingProfileGap> gaps) => gaps.Count == 0
        ? ["Posting profile: every item group in use has rules for the goods receipt roles."]
        : [$"Posting profile: {gaps.Count} gap(s) for the goods receipt roles, which postings of goods receipts will need (D-71). Nothing is stopped.", .. gaps.Select(gap => $"Posting profile: {gap.Describe()}.")];
}
