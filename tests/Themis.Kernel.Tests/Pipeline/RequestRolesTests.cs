using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Pipeline.Dispatch;

namespace Themis.Kernel.Tests.Pipeline;

/// <summary>The roles a request may switch to, from the declarations (R-DB-01, I-14; RR-33, milestone 3 step 1, P31-4).</summary>
[Trait("Category", "Unit")]
public sealed class RequestRolesTests
{
    private static readonly string[] Module = ["themis_kernel", "themis_fixture"];

    [Fact]
    public void R_DB_01_RR_33_a_request_takes_the_list_of_its_assembly_and_may_narrow_it()
    {
        Assert.Equal(["themis_fixture", "themis_kernel"], Names(RequestRoles.Read("Request", Module, null)));
        Assert.Equal(["themis_kernel"], Names(RequestRoles.Read("Request", Module, ["themis_kernel"])));
    }

    [Fact]
    public void R_DB_01_RR_33_a_missing_list_a_widened_one_one_without_the_kernel_role_and_a_name_that_is_no_role_are_refused()
    {
        Assert.Contains("carries no [assembly: DatabaseRoles", Refusal(null, null), StringComparison.Ordinal);
        Assert.Contains("carries no [assembly: DatabaseRoles", Refusal(null, Module), StringComparison.Ordinal);
        Assert.Contains("adds nothing", Refusal(["themis_kernel"], Module), StringComparison.Ordinal);
        Assert.Contains("leave out themis_kernel", Refusal(["themis_fixture"], null), StringComparison.Ordinal);
        Assert.Contains("leave out themis_kernel", Refusal(Module, ["themis_fixture"]), StringComparison.Ordinal);
        Assert.Contains("leave out themis_kernel", Refusal(Module, []), StringComparison.Ordinal);
        Assert.Throws<ArgumentException>(() => RequestRoles.Read("Request", ["themis_kernel", "postgres"], null));
    }

    [Fact]
    public void R_DB_01_RR_33_a_request_of_an_assembly_that_declares_nothing_is_refused()
    {
        // This test assembly carries no declaration.
        Assert.Throws<InvalidOperationException>(() => RequestRoles.For(typeof(RequestRolesTests)));
    }

    private static string Refusal(string[]? assembly, string[]? own) =>
        Assert.Throws<InvalidOperationException>(() => RequestRoles.Read("Request", assembly, own)).Message;

    private static IEnumerable<string> Names(IEnumerable<DatabaseRole> roles) => roles.Select(role => role.Name).Order(StringComparer.Ordinal);
}
