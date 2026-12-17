using Themis.Kernel.Contracts.Identity;
using Themis.Kernel.Identity;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Tests.Identity;

/// <summary>
/// R-SEC-02 and D-71 (milestone 2 step 5, P5-12): whoever decides where inventory adjustments post does not post them. The
/// conflict pairs POSTING_PROFILE_RULE.CREATE, UPDATE and END with INVENTORY_ADJUSTMENT.POST are catalogue data, and the
/// segregation-of-duties check refuses a role that holds one of the rule commands together with the posting.
/// </summary>
[Trait("Category", "Unit")]
public sealed class PostingProfileSegregationTests
{
    private static readonly IReadOnlyList<SodConflictDefinition> Conflicts = PermissionCatalog.Definition.Conflicts;

    [Theory]
    [InlineData("POSTING_PROFILE_RULE.CREATE")]
    [InlineData("POSTING_PROFILE_RULE.UPDATE")]
    [InlineData("POSTING_PROFILE_RULE.END")]
    public void R_SEC_02_D_71_P5_12_a_role_holding_a_posting_profile_rule_command_with_INVENTORY_ADJUSTMENT_POST_is_refused_with_the_pair_named(string ruleCommand)
    {
        Result refused = SegregationOfDuties.Check("Role TEST", [ruleCommand, "INVENTORY_ADJUSTMENT.POST", "ITEM.CREATE"], Conflicts);
        Result ruleCommandAlone = SegregationOfDuties.Check("Role TEST", [ruleCommand, "POSTING_PROFILE_RULE.READ", "ITEM.CREATE"], Conflicts);
        Result postingAlone = SegregationOfDuties.Check("Role TEST", ["INVENTORY_ADJUSTMENT.POST", "POSTING_PROFILE_RULE.READ", "ITEM.CREATE"], Conflicts);

        Assert.True(refused.IsFailure);
        Assert.Equal("R-SEC-02", refused.Primary!.RuleId);
        Assert.Equal("segregation_of_duties_conflict", refused.Primary.Code);
        // The catalogue stores each pair in one order; the message names the pair as stored.
        Assert.Contains($"INVENTORY_ADJUSTMENT.POST with {ruleCommand}", refused.Primary.Message, StringComparison.Ordinal);
        Assert.True(ruleCommandAlone.IsSuccess);
        Assert.True(postingAlone.IsSuccess);
    }

    [Fact]
    public void R_SEC_02_D_71_P5_12_the_catalogue_holds_exactly_the_three_rule_command_pairs_with_INVENTORY_ADJUSTMENT_POST_and_none_for_READ()
    {
        string[] withPosting = [.. Conflicts
            .Where(pair => pair.PermissionA.StartsWith("POSTING_PROFILE_RULE.", StringComparison.Ordinal) || pair.PermissionB.StartsWith("POSTING_PROFILE_RULE.", StringComparison.Ordinal))
            .Select(pair => string.Join(" + ", new[] { pair.PermissionA, pair.PermissionB }.Order(StringComparer.Ordinal)))
            .Order(StringComparer.Ordinal)];

        Assert.Equal(
            ["INVENTORY_ADJUSTMENT.POST + POSTING_PROFILE_RULE.CREATE", "INVENTORY_ADJUSTMENT.POST + POSTING_PROFILE_RULE.END", "INVENTORY_ADJUSTMENT.POST + POSTING_PROFILE_RULE.UPDATE"],
            withPosting);
    }
}
