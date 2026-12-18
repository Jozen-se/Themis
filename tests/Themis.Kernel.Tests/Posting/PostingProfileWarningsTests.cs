using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Posting;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Tests.Posting;

/// <summary>
/// The hidden-rule warning of VALIDATE_POSTING_PROFILE on in-memory rules (milestone 2 step 6 brief, P6-4; Specification,
/// Configuration check): a pair of rules of one role with overlapping validity, neither specialising the other and both
/// matching some combination, is one warning naming both rules, the shared key pattern, the overlap dates and the winner in
/// the resolver's key order (R-PP-01, D-19); a pair where one specialises the other, whose validities do not overlap, or that no
/// combination matches is none.
/// </summary>
[Trait("Category", "Unit")]
public sealed class PostingProfileWarningsTests
{
    private static readonly Code TradeGoods = Code.From("TRADE_GOODS");
    private static readonly Code Freight = Code.From("FREIGHT");
    private static readonly Guid Account = Guid.Parse("00000000-0000-7000-8000-00000000b001");
    private static readonly Guid Se25 = Guid.Parse("00000000-0000-7000-8000-00000000b025");

    private static PostingRuleCandidate Rule(string role, PostingKeys keys, string from = "2026-01-01", string? to = null) =>
        new(Guid.NewGuid(), role, keys, Account, MasterDataStatus.Active, BusinessDate.Parse(from), to is null ? null : BusinessDate.Parse(to));

    [Fact]
    public void P6_4_R_PP_01_the_Specification_example_TRADE_GOODS_any_hides_any_EU_for_TRADE_GOODS_EU_and_the_item_group_rule_wins()
    {
        PostingRuleCandidate groupOnly = Rule(AccountRoles.CostOfGoodsSold, new PostingKeys(ItemPostingGroup: TradeGoods));
        PostingRuleCandidate scopeOnly = Rule(AccountRoles.CostOfGoodsSold, new PostingKeys(ShipToScope: ShipToScope.EU));

        HiddenRuleWarning warning = Assert.Single(PostingProfileWarnings.Find([scopeOnly, groupOnly]));

        Assert.Equal(AccountRoles.CostOfGoodsSold, warning.AccountRole);
        Assert.Equal(groupOnly.Id, warning.WinnerRuleId);
        Assert.Equal(scopeOnly.Id, warning.HiddenRuleId);
        Assert.Equal(new PostingKeys(ItemPostingGroup: TradeGoods, ShipToScope: ShipToScope.EU), warning.SharedKeys);
        Assert.Equal(BusinessDate.Parse("2026-01-01"), warning.From);
        Assert.Null(warning.To);
    }

    [Fact]
    public void P6_4_D_19_the_winner_follows_the_key_order_whatever_the_later_keys_hold()
    {
        // (any group, EU, SE25) sets two keys, (TRADE_GOODS, any, any) one; the item posting group still ranks first (D-19).
        PostingRuleCandidate groupOnly = Rule(AccountRoles.Revenue, new PostingKeys(ItemPostingGroup: TradeGoods));
        PostingRuleCandidate scopeAndTax = Rule(AccountRoles.Revenue, new PostingKeys(ShipToScope: ShipToScope.EU, TaxCodeId: Se25));

        HiddenRuleWarning warning = Assert.Single(PostingProfileWarnings.Find([groupOnly, scopeAndTax]));

        Assert.Equal((groupOnly.Id, scopeAndTax.Id), (warning.WinnerRuleId, warning.HiddenRuleId));
        Assert.Equal(new PostingKeys(TradeGoods, ShipToScope: ShipToScope.EU, TaxCodeId: Se25), warning.SharedKeys);
    }

    [Fact]
    public void R_PP_01_P6_4_the_dates_are_the_overlap_of_the_two_validities()
    {
        PostingRuleCandidate groupOnly = Rule(AccountRoles.InventoryAdjustment, new PostingKeys(ItemPostingGroup: TradeGoods), "2026-01-01", "2026-09-01");
        PostingRuleCandidate reasonOnly = Rule(AccountRoles.InventoryAdjustment, new PostingKeys(ReasonCode: ReasonCode.Scrap), "2026-03-01", "2026-12-01");

        HiddenRuleWarning warning = Assert.Single(PostingProfileWarnings.Find([groupOnly, reasonOnly]));

        Assert.Equal((groupOnly.Id, reasonOnly.Id), (warning.WinnerRuleId, warning.HiddenRuleId));
        Assert.Equal(new PostingKeys(TradeGoods, ReasonCode: ReasonCode.Scrap), warning.SharedKeys);
        Assert.Equal((BusinessDate.Parse("2026-03-01"), BusinessDate.Parse("2026-09-01")), (warning.From, warning.To!.Value));
    }

    [Fact]
    public void R_PP_01_P6_4_an_open_ended_rule_overlaps_up_to_the_other_rules_end()
    {
        PostingRuleCandidate groupOnly = Rule(AccountRoles.InventoryAdjustment, new PostingKeys(ItemPostingGroup: TradeGoods), "2026-05-01");
        PostingRuleCandidate reasonOnly = Rule(AccountRoles.InventoryAdjustment, new PostingKeys(ReasonCode: ReasonCode.Scrap), "2026-01-01", "2026-08-01");

        HiddenRuleWarning warning = Assert.Single(PostingProfileWarnings.Find([groupOnly, reasonOnly]));

        Assert.Equal((BusinessDate.Parse("2026-05-01"), BusinessDate.Parse("2026-08-01")), (warning.From, warning.To!.Value));
    }

    [Fact]
    public void P6_4_R_PP_01_no_warning_when_one_rule_specialises_the_other_and_D4_a_more_specific_third_rule_is_named_the_winner()
    {
        PostingRuleCandidate general = Rule(AccountRoles.InventoryAdjustment, new PostingKeys(ItemPostingGroup: TradeGoods));
        PostingRuleCandidate specific = Rule(AccountRoles.InventoryAdjustment, new PostingKeys(TradeGoods, ReasonCode: ReasonCode.Scrap));
        PostingRuleCandidate reasonOnly = Rule(AccountRoles.InventoryAdjustment, new PostingKeys(ReasonCode: ReasonCode.Scrap));
        PostingRuleCandidate catchAll = Rule(AccountRoles.InventoryAdjustment, PostingKeys.None);

        // specific specialises general, reasonOnly and catchAll; general and reasonOnly specialise catchAll. Only general and
        // reasonOnly are a pair where neither specialises the other.
        IReadOnlyList<HiddenRuleWarning> warnings = PostingProfileWarnings.Find([general, specific, reasonOnly, catchAll]);

        HiddenRuleWarning warning = Assert.Single(warnings);
        // D4 (owner 2026-12-18): the winner is the rule resolution picks for the shared pattern (TRADE_GOODS, Scrap), here the more
        // specific third rule, not the pair's own winner; reasonOnly is the pair's rule that ranks lower.
        Assert.Equal((specific.Id, reasonOnly.Id), (warning.WinnerRuleId, warning.HiddenRuleId));
        Assert.Null(PostingProfileWarnings.Warn(AccountRoles.Get(AccountRoles.InventoryAdjustment), general, specific));
        Assert.Null(PostingProfileWarnings.Warn(AccountRoles.Get(AccountRoles.InventoryAdjustment), catchAll, reasonOnly));
    }

    [Fact]
    public void R_PP_01_P6_4_D4_the_reviewers_case_names_the_third_rule_that_resolution_picks_and_the_pair_alone_names_the_pair_winner()
    {
        // A = (TRADE_GOODS, any), B = (any, Scrap), C = (TRADE_GOODS, Scrap), one role, all open-ended.
        PostingRuleCandidate a = Rule(AccountRoles.InventoryAdjustment, new PostingKeys(ItemPostingGroup: TradeGoods));
        PostingRuleCandidate b = Rule(AccountRoles.InventoryAdjustment, new PostingKeys(ReasonCode: ReasonCode.Scrap));
        PostingRuleCandidate c = Rule(AccountRoles.InventoryAdjustment, new PostingKeys(TradeGoods, ReasonCode: ReasonCode.Scrap));
        AccountRoleDefinition role = AccountRoles.Get(AccountRoles.InventoryAdjustment);

        HiddenRuleWarning withC = Assert.Single(PostingProfileWarnings.Find([a, b, c]));
        HiddenRuleWarning withoutC = Assert.Single(PostingProfileWarnings.Find([a, b]));

        // With C, resolution of (TRADE_GOODS, Scrap) picks C, and the warning names it; without C it picks A.
        Assert.Equal((c.Id, b.Id), (withC.WinnerRuleId, withC.HiddenRuleId));
        Assert.Equal((a.Id, b.Id), (withoutC.WinnerRuleId, withoutC.HiddenRuleId));
        Assert.Equal(c.Id, AccountResolver.Winner(role, withC.From, withC.SharedKeys, [a, b, c])!.Id);
    }

    [Theory]
    [InlineData("2026-01-01", "2026-06-01", "2026-06-01", null)]
    [InlineData("2026-06-01", null, "2026-01-01", "2026-06-01")]
    [InlineData("2026-01-01", "2026-03-01", "2026-07-01", "2026-09-01")]
    public void R_PP_01_P6_4_no_warning_when_the_validities_do_not_overlap(string leftFrom, string? leftTo, string rightFrom, string? rightTo)
    {
        PostingRuleCandidate groupOnly = Rule(AccountRoles.InventoryAdjustment, new PostingKeys(ItemPostingGroup: TradeGoods), leftFrom, leftTo);
        PostingRuleCandidate reasonOnly = Rule(AccountRoles.InventoryAdjustment, new PostingKeys(ReasonCode: ReasonCode.Scrap), rightFrom, rightTo);

        Assert.Empty(PostingProfileWarnings.Find([groupOnly, reasonOnly]));
    }

    [Fact]
    public void R_PP_01_P6_4_no_warning_when_no_combination_matches_both_rules()
    {
        // Both set the item posting group, with different values: no line carries both, so neither hides the other.
        PostingRuleCandidate tradeGoods = Rule(AccountRoles.InventoryAdjustment, new PostingKeys(ItemPostingGroup: TradeGoods));
        PostingRuleCandidate freightScrap = Rule(AccountRoles.InventoryAdjustment, new PostingKeys(Freight, ReasonCode: ReasonCode.Scrap));
        // Both set the ship-to scope with different values, each with another key the other lacks.
        PostingRuleCandidate tradeGoodsEu = Rule(AccountRoles.Revenue, new PostingKeys(TradeGoods, ShipToScope: ShipToScope.EU));
        PostingRuleCandidate domesticSe25 = Rule(AccountRoles.Revenue, new PostingKeys(ShipToScope: ShipToScope.Domestic, TaxCodeId: Se25));

        Assert.Empty(PostingProfileWarnings.Find([tradeGoods, freightScrap, tradeGoodsEu, domesticSe25]));
    }

    [Fact]
    public void R_PP_01_P6_4_rules_of_different_roles_are_never_paired()
    {
        PostingRuleCandidate cogs = Rule(AccountRoles.CostOfGoodsSold, new PostingKeys(ItemPostingGroup: TradeGoods));
        PostingRuleCandidate revenue = Rule(AccountRoles.Revenue, new PostingKeys(ShipToScope: ShipToScope.EU));

        Assert.Empty(PostingProfileWarnings.Find([cogs, revenue]));
    }
}
