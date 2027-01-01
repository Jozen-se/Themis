using Themis.Kernel.Contracts.Identity;
using Themis.Kernel.Identity;

namespace Themis.Kernel.Tests.Identity;

/// <summary>The one list of permissions of an installation, the kernel's and its modules' (milestone 3 step 5, release 5-2; S5-17, D-90, R-SEC-02): what it refuses, and what it keeps of the kernel's.</summary>
[Trait("Category", "Unit")]
public sealed class PermissionCatalogueTests
{
    [Fact]
    public void S5_17_D_90_the_permissions_and_pairs_of_a_module_follow_the_kernel_s_and_the_shipped_roles_stay_as_they_are()
    {
        SodConflictDefinition pair = new("PROBE.CREATE", "PROBE.READ");
        PermissionCatalogue catalogue = Catalogue([Permission("PROBE.CREATE"), Permission("PROBE.READ")], pair);

        Assert.Equal([.. PermissionCatalog.Definition.Permissions.Select(permission => permission.Code), "PROBE.CREATE", "PROBE.READ"], catalogue.Definition.Permissions.Select(permission => permission.Code));
        Assert.Equal([.. PermissionCatalog.Definition.Conflicts, pair], catalogue.Definition.Conflicts);
        Assert.Same(PermissionCatalog.Definition.SystemRoles, catalogue.Definition.SystemRoles);
        Assert.Equal((true, true, false), (catalogue.Contains("PROBE.READ"), catalogue.Contains("ITEM.READ"), catalogue.Contains("PROBE.UPDATE")));
    }

    [Theory]
    [InlineData("ITEM.READ", "ITEM.READ is declared 2 times.")]
    [InlineData("probe.read", "'probe.read' is not a TYPE.VERB permission code.")]
    [InlineData("PROBE", "'PROBE' is not a TYPE.VERB permission code.")]
    public void S5_17_D_90_a_malformed_code_and_one_that_is_declared_already_are_refused(string code, string message) =>
        Assert.Contains(message, Refused([Permission(code)]), StringComparison.Ordinal);

    [Theory]
    [InlineData("ITEM.READ", "PROBE.CLOSE", "names PROBE.CLOSE, which is no permission.")]
    [InlineData("PROBE.READ", "ITEM.READ", "is not two codes in ordinal order.")]
    [InlineData("PROBE.READ", "PROBE.READ", "is not two codes in ordinal order.")]
    public void S5_17_R_SEC_02_a_pair_of_a_module_names_two_known_codes_in_ordinal_order(string first, string second, string message) =>
        Assert.Contains(message, Refused([Permission("PROBE.READ")], new SodConflictDefinition(first, second)), StringComparison.Ordinal);

    [Fact]
    public void S5_17_R_SEC_02_a_pair_declared_twice_is_refused_also_when_the_first_is_the_kernel_s()
    {
        SodConflictDefinition pair = new("ITEM.READ", "PROBE.READ");
        Assert.Contains("is declared 2 times.", Refused([Permission("PROBE.READ")], pair, pair), StringComparison.Ordinal);
        Assert.Contains("is declared 2 times.", Refused([], PermissionCatalog.Definition.Conflicts[0]), StringComparison.Ordinal);
    }

    private static PermissionDefinition Permission(string code) => new(code, PermissionRiskLevel.Normal);

    private static string Refused(IReadOnlyList<PermissionDefinition> permissions, params SodConflictDefinition[] conflicts) =>
        Assert.Throws<InvalidOperationException>(() => Catalogue(permissions, conflicts)).Message;

    private static PermissionCatalogue Catalogue(IReadOnlyList<PermissionDefinition> permissions, params SodConflictDefinition[] conflicts) =>
        new(PermissionCatalog.Definition, [new ModulePermissions(permissions, conflicts)]);
}
