using System.ComponentModel;
using System.Reflection;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Pipeline.Dispatch;

namespace Themis.Architecture.Tests;

/// <summary>
/// RR-33, R-DB-01, I-14 (milestone 3 step 1, P31-4): every assembly with commands or queries declares the database roles they may
/// switch to, the lists are pinned here, and a module names the kernel role in that declaration and nowhere else.
/// </summary>
[Trait("Category", "Architecture")]
public sealed class DatabaseRoleDeclarationTests : IClassFixture<ArchitectureFixture>
{
    private readonly ArchitectureFixture _architecture;

    public DatabaseRoleDeclarationTests(ArchitectureFixture architecture)
    {
        _architecture = architecture;
    }

    [Fact]
    public void RR_33_R_DB_01_every_command_and_query_of_the_production_assemblies_and_the_fixture_module_has_a_valid_list_of_roles()
    {
        Type[] requests = [.. Assemblies().SelectMany(assembly => assembly.GetTypes()).Where(IsRequest)];
        Assert.Contains(requests, type => type.Assembly.GetName().Name == "Themis.Kernel.Contracts");
        Assert.Contains(requests, type => type.Assembly.GetName().Name == "Themis.FixtureModule");

        Assert.Empty(Problems(requests));
    }

    [Fact]
    public void RR_33_R_DB_01_the_declared_lists_are_the_kernels_own_role_and_for_a_module_its_role_and_the_kernels()
    {
        Assert.Equal(
            [
                "Themis.FixtureModule: themis_fixture, themis_kernel",
                "Themis.Kernel.Contracts: themis_kernel",
                "Themis.Modules.Purchasing.Contracts: themis_kernel, themis_purchasing",
            ],
            Assemblies()
                .Select(assembly => (assembly.GetName().Name, assembly.GetCustomAttribute<DatabaseRolesAttribute>()?.Roles))
                .Where(declared => declared.Roles is not null)
                .Select(declared => $"{declared.Name}: {string.Join(", ", declared.Roles!.Order(StringComparer.Ordinal))}")
                .Order(StringComparer.Ordinal));
    }

    [Fact]
    public void RR_33_the_check_reports_a_command_whose_assembly_declares_nothing()
    {
        // This test assembly carries no declaration, so its synthetic command is such a one.
        string problem = Assert.Single(Problems([typeof(UndeclaredCommand)]));

        Assert.Contains(nameof(UndeclaredCommand), problem, StringComparison.Ordinal);
        Assert.Contains("carries no [assembly: DatabaseRoles", problem, StringComparison.Ordinal);
    }

    [Fact]
    public void RR_33_R_DB_01_I_14_no_module_and_not_the_fixture_module_names_the_kernel_role_except_as_an_argument_of_the_DatabaseRoles_attribute()
    {
        string[] modules = [.. _architecture.ProductionAssemblyNames.Where(name => name.StartsWith("Themis.Modules.", StringComparison.Ordinal) || name == "Themis.FixtureModule")];
        // The five projects of Purchasing and the fixture module; the roots are those the boundary rules find.
        Assert.Equal(6, modules.Length);
        Assert.All(ThemisArchitectureRules.ModuleRoots(_architecture.Production), root => Assert.Contains(modules, name => name == root || name.StartsWith(root + ".", StringComparison.Ordinal)));

        Assert.Empty(modules.SelectMany(name => KernelRoleScanner.Scan(PathOf(name)).Select(use => $"{name}: {use}")));
    }

    [Fact]
    [Description("themis_kernel as an argument of another attribute, for the scan to find")]
    public void RR_33_the_scan_finds_the_name_in_a_string_a_constant_and_another_attribute_and_the_reference_to_DatabaseRole_Kernel()
    {
        Assert.NotEqual(PlantedConstant, DatabaseRole.Kernel.Name);

        IReadOnlyList<string> uses = KernelRoleScanner.Scan(PathOf("Themis.Architecture.Tests"));

        Assert.Contains("string \"SET ROLE Themis_Kernel\"", uses);
        Assert.Contains("constant", uses);
        Assert.Contains("argument of System.ComponentModel.DescriptionAttribute", uses);
        Assert.Contains("DatabaseRole.Kernel", uses);
        Assert.Contains("DatabaseRole.Kernel", KernelRoleScanner.Scan(PathOf("Themis.Kernel.Persistence")));
    }

    [Fact]
    public void RR_33_R_DB_01_both_dispatchers_restrict_their_unit_of_work_and_the_only_others_that_open_one_are_the_relay_and_the_purge()
    {
        string source = Path.Combine(RepositoryRoot(), "src");
        string[] files = [.. Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories).Where(path => !path.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj"))];
        string[] Names(Func<string, bool> matches) => [.. files.Where(path => matches(File.ReadAllText(path))).Select(path => Path.GetFileName(path)).Order(StringComparer.Ordinal)];

        Assert.Equal(["CommandDispatcher.cs", "QueryDispatcher.cs"], Names(text => text.Contains("unitOfWork.RestrictRoles(", StringComparison.Ordinal)));
        // Whoever holds the factory can open one: beside its declaration, its implementation and the registration these four.
        Assert.Equal(
            ["CommandDispatcher.cs", "IUnitOfWork.cs", "IdempotencyPurgePass.cs", "KernelPersistenceServices.cs", "OutboxRelayPass.cs", "QueryDispatcher.cs", "UnitOfWorkFactory.cs"],
            Names(text => text.Contains("IUnitOfWorkFactory", StringComparison.Ordinal)));
    }

    private const string PlantedConstant = "SET ROLE Themis_Kernel";

    private IEnumerable<Assembly> Assemblies() => _architecture.ProductionAssemblyNames.Select(Assembly.Load);

    private static bool IsRequest(Type type) =>
        type.GetCustomAttribute<CommandAttribute>(inherit: false) is not null || type.GetCustomAttribute<QueryAttribute>(inherit: false) is not null
        || type.GetInterfaces().Any(candidate => candidate.IsGenericType && (candidate.GetGenericTypeDefinition() == typeof(ICommand<>) || candidate.GetGenericTypeDefinition() == typeof(IQuery<>)));

    /// <summary>The refusal of each request whose roles the dispatcher could not read, by the code the dispatcher runs.</summary>
    private static List<string> Problems(IEnumerable<Type> requests)
    {
        List<string> problems = [];
        foreach (Type request in requests)
        {
            try
            {
                _ = RequestRoles.For(request);
            }
            catch (Exception exception) when (exception is InvalidOperationException or ArgumentException)
            {
                problems.Add(exception.Message);
            }
        }

        return problems;
    }

    private static string PathOf(string assembly) => Path.Combine(AppContext.BaseDirectory, assembly + ".dll");

    private static string RepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Themis.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Themis.sln not found above the test output directory.");
    }

    [Command("SYNTHETIC.CREATE")]
    private sealed record UndeclaredCommand : ICommand<string>;
}
