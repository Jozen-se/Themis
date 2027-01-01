using System.Reflection;
using Themis.FixtureModule.Contracts;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Identity;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Identity;

namespace Themis.Architecture.Tests;

/// <summary>
/// C-8, R-SEC-01 (milestone 3 step 1, P31-6): a system verb moves a document that another document's command locked. No command, permission or
/// route of the production assemblies or the fixture module carries one, so no request can ask for it and no role can hold it.
/// </summary>
[Trait("Category", "Architecture")]
public sealed class SystemVerbTests : IClassFixture<ArchitectureFixture>
{
    private readonly ArchitectureFixture _architecture;

    public SystemVerbTests(ArchitectureFixture architecture)
    {
        _architecture = architecture;
    }

    [Fact]
    public void R_SEC_01_R_DOC_01_no_command_no_permission_and_no_route_carries_a_system_verb()
    {
        Type[] types = [.. _architecture.ProductionAssemblyNames.Select(Assembly.Load).SelectMany(assembly => assembly.GetTypes())];
        string[] permissions =
        [
            .. types.Select(type => type.GetCustomAttribute<CommandAttribute>(inherit: false)?.PermissionCode ?? type.GetCustomAttribute<QueryAttribute>(inherit: false)?.PermissionCode).OfType<string>(),
            .. new PermissionCatalogue(PermissionCatalog.Definition, Themis.Migrator.Program.ModulePermissionLists).Definition.Permissions.Select(permission => permission.Code),
        ];
        string[] routes = [.. types.SelectMany(type => type.GetProperties(BindingFlags.Public | BindingFlags.Static))
            .Where(property => typeof(IEnumerable<ICommandRoute>).IsAssignableFrom(property.PropertyType))
            .SelectMany(property => (IEnumerable<ICommandRoute>)property.GetValue(null)!)
            .Select(route => route.Pattern)];

        // The fixture module, whose order has system verbs, is among what is searched.
        Assert.Contains($"{FixtureDocumentTypes.Receipt}.{FixtureDocumentTypes.AcceptVerb}", permissions);
        Assert.Contains("/v1/fixture/receipts/{id}/accept", routes);
        Assert.Contains("/v1/kernel/inventory-adjustments", routes);
        Assert.Contains(FixtureDocumentTypes.All, type => type.Transitions.Any(transition => DocumentTypes.IsSystemVerb(transition.Command)));

        Assert.DoesNotContain(permissions, CarriesSystemVerb);
        Assert.DoesNotContain(routes, CarriesSystemVerb);
    }

    [Theory]
    [InlineData("FIXTURE_ORDER.SYSTEM_RECEIVE_ALL", true)]
    [InlineData("/v1/fixture/orders/{id}/system-receive-all", true)]
    [InlineData("SYSTEM_SETTING.READ", false)]
    [InlineData("FIXTURE_ORDER.RELEASE", false)]
    public void R_SEC_01_the_check_knows_a_system_verb_in_a_permission_and_in_a_route(string text, bool carries) => Assert.Equal(carries, CarriesSystemVerb(text));

    /// <summary>The verb is what follows the dot of a permission code, or the last segment of a route.</summary>
    private static bool CarriesSystemVerb(string text) => DocumentTypes.IsSystemVerb(text.Split('.', '/')[^1].Replace('-', '_').ToUpperInvariant());
}
