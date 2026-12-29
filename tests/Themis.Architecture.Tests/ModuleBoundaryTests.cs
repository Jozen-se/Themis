using System.Reflection;
using ArchUnitNET.Fluent;
using Themis.Kernel.Contracts.Security;

namespace Themis.Architecture.Tests;

/// <summary>
/// The rules of <see cref="ThemisArchitectureRules"/> hold for the production code and the fixture module (D-26).
/// </summary>
[Trait("Category", "Architecture")]
public sealed class ModuleBoundaryTests : IClassFixture<ArchitectureFixture>
{
    private readonly ArchitectureFixture _architecture;

    public ModuleBoundaryTests(ArchitectureFixture architecture)
    {
        _architecture = architecture;
    }

    [Fact]
    public void R_SEC_01_D_78_only_Themis_Operator_registers_the_operator_principal_and_it_never_migrates()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Themis.sln")))
        {
            directory = directory.Parent;
        }

        string source = Path.Combine(directory!.FullName, "src");
        string[] callers = [.. Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories)
            .Where(file => File.ReadLines(file).Any(line => line.Contains(".AddKernelOperator()", StringComparison.Ordinal)))
            .Select(file => Path.GetRelativePath(source, file).Split(Path.DirectorySeparatorChar)[0])];
        string tool = string.Join('\n', Directory.EnumerateFiles(Path.Combine(source, "Themis.Operator"), "*.cs").Select(File.ReadAllText));

        Assert.Equal(["Themis.Operator"], callers);
        Assert.DoesNotContain("KernelMigrations", tool, StringComparison.Ordinal);
        Assert.DoesNotContain("Migrate", tool, StringComparison.Ordinal);
    }

    [Fact]
    public void R_SEC_01_D_78_the_kernels_own_operator_principal_is_the_only_one_so_no_module_or_host_can_run_operator_commands()
    {
        // The interface stands in Contracts, where a module could implement and register it: the dispatcher would then skip the role check there.
        string[] implementations = [.. _architecture.ProductionAssemblyNames
            .Select(Assembly.Load)
            .SelectMany(assembly => assembly.GetTypes())
            .Where(type => type.IsClass && typeof(IOperatorPrincipal).IsAssignableFrom(type))
            .Select(type => type.FullName!)];

        Assert.Equal(["Themis.Kernel.Identity.OperatorPrincipal"], implementations);
    }

    [Fact]
    public void The_production_architecture_holds_the_kernel_the_host_the_migrator_the_fixture_module_and_Purchasing()
    {
        string[] expected =
        [
            "Themis.Host", "Themis.Migrator", "Themis.Operator", "Themis.FixtureModule",
            "Themis.Kernel.Primitives", "Themis.Kernel.Contracts", "Themis.Kernel.Pipeline", "Themis.Kernel.Persistence",
            "Themis.Kernel.Organisation", "Themis.Kernel.MasterData", "Themis.Kernel.Documents", "Themis.Kernel.Posting",
            "Themis.Kernel.Messaging", "Themis.Kernel.Identity", "Themis.Kernel.Settings",
            "Themis.Modules.Purchasing.Contracts", "Themis.Modules.Purchasing.Domain", "Themis.Modules.Purchasing.Application",
            "Themis.Modules.Purchasing.Infrastructure", "Themis.Modules.Purchasing.Api",
        ];
        foreach (string name in expected)
        {
            Assert.Contains(name, _architecture.ProductionAssemblyNames);
        }

        Assert.DoesNotContain(_architecture.ProductionAssemblyNames, name => name.EndsWith("Tests", StringComparison.Ordinal));
        Assert.Equal(["Themis.FixtureModule", "Themis.Modules.Purchasing"], ThemisArchitectureRules.ModuleRoots(_architecture.Production));
        Assert.Equal(["Documents", "Identity", "MasterData", "Messaging", "Organisation", "Persistence", "Pipeline", "Posting", "Settings"], ThemisArchitectureRules.KernelCapabilities(_architecture.Production));
    }

    [Fact]
    public void ARCH_01_namespaces_follow_assembly_names() => AssertHold(ThemisArchitectureRules.NamespacesFollowAssemblyNames(_architecture.Production));

    [Fact]
    public void ARCH_02_kernel_depends_on_no_module_host_or_migrator() => AssertHolds("ARCH-02", ThemisArchitectureRules.KernelDependsOnNoModuleHostOrMigrator);

    [Fact]
    public void ARCH_03_nothing_depends_on_the_host_or_the_migrator() => AssertHolds("ARCH-03", ThemisArchitectureRules.NothingDependsOnHostOrMigrator);

    [Fact]
    public void ARCH_04_modules_use_only_primitives_and_contracts() => AssertHold(ThemisArchitectureRules.ModulesUseOnlyPrimitivesAndContracts(_architecture.Production));

    [Fact]
    public void ARCH_05_module_layers_depend_downwards() => AssertHold(ThemisArchitectureRules.LayersDependDownwards(_architecture.Production));

    [Fact]
    public void ARCH_06_shared_types_are_framework_free() => AssertHolds("ARCH-06", ThemisArchitectureRules.SharedTypesAreFrameworkFree);

    [Fact]
    public void ARCH_07_public_types_only_in_the_shared_surface() => AssertHolds("ARCH-07", ThemisArchitectureRules.PublicTypesOnlyInSharedSurface);

    [Fact]
    public void ARCH_08_kernel_capabilities_use_only_contracts() => AssertHold(ThemisArchitectureRules.KernelCapabilitiesUseOnlyContracts(_architecture.Production));

    [Fact]
    public void ARCH_09_D_80_the_invariant_check_program_uses_no_kernel_project_no_module_and_no_other_program()
    {
        Assert.Contains("Themis.InvariantCheck", _architecture.ProductionAssemblyNames);
        AssertHolds("ARCH-09", ThemisArchitectureRules.InvariantCheckUsesNothingOfThemis);
        // A reference nothing uses would not show in the types.
        Assert.DoesNotContain(Assembly.Load("Themis.InvariantCheck").GetReferencedAssemblies(), name => name.Name!.StartsWith("Themis.", StringComparison.Ordinal));
    }

    private void AssertHold(IEnumerable<(string Id, IArchRule Rule)> rules)
    {
        foreach ((string id, IArchRule rule) in rules)
        {
            AssertHolds(id, rule);
        }
    }

    private void AssertHolds(string id, IArchRule rule)
    {
        IReadOnlyList<string> violations = ArchitectureFixture.Violations(rule, _architecture.Production);
        Assert.True(violations.Count == 0, $"{id} violated:{Environment.NewLine}{string.Join(Environment.NewLine, violations)}");
    }
}
