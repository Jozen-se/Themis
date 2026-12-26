using System.Reflection;
using Themis.Kernel.Contracts.Security;

namespace Themis.Architecture.Tests;

/// <summary>
/// D-79, milestone 2 step 13a (P13a-1, P13a-3): the company context that the row-level security policies read is set only by
/// the unit of work, the installation context is opened only by the callers named here, and the request types that may run in
/// it are listed. Source-reading tests like <see cref="ReadOnlyQueryTests"/>: a handler can still run SQL through the unit of
/// work, so "a handler cannot set the context" is held here and not by the database (a defence against mistakes, D-41).
/// </summary>
[Trait("Category", "Architecture")]
public sealed class CompanyContextTests : IClassFixture<ArchitectureFixture>
{
    /// <summary>
    /// P13a-3: every request type whose declared scope kinds include Installation (65 at step 13a). Such a request keeps the
    /// installation context when its resolved scope is Installation and sees every company. A type that joins or leaves fails here.
    /// </summary>
    internal static readonly string[] InstallationScopeRequests =
    [
        "Themis.Kernel.Contracts.Documents.GetInstallationNumberSeries",
        "Themis.Kernel.Contracts.Documents.ListInstallationNumberSeries",
        "Themis.Kernel.Contracts.Documents.UpdateInstallationNumberSeries",
        "Themis.Kernel.Contracts.Identity.AnonymiseUser",
        "Themis.Kernel.Contracts.Identity.AssignRole",
        "Themis.Kernel.Contracts.Identity.CreateRole",
        "Themis.Kernel.Contracts.Identity.CreateSodConflict",
        "Themis.Kernel.Contracts.Identity.CreateUser",
        "Themis.Kernel.Contracts.Identity.DisableUser",
        "Themis.Kernel.Contracts.Identity.EnableUser",
        "Themis.Kernel.Contracts.Identity.EndRoleAssignment",
        "Themis.Kernel.Contracts.Identity.GetMasterDataDomain",
        "Themis.Kernel.Contracts.Identity.GetRole",
        "Themis.Kernel.Contracts.Identity.GetRoleAssignment",
        "Themis.Kernel.Contracts.Identity.GetUser",
        "Themis.Kernel.Contracts.Identity.ListAuditEvents",
        "Themis.Kernel.Contracts.Identity.ListMasterDataDomains",
        "Themis.Kernel.Contracts.Identity.ListRoleAssignments",
        "Themis.Kernel.Contracts.Identity.ListRoles",
        "Themis.Kernel.Contracts.Identity.ListSodConflicts",
        "Themis.Kernel.Contracts.Identity.ListUsers",
        "Themis.Kernel.Contracts.Identity.RecoverAccessAdministrator",
        "Themis.Kernel.Contracts.Identity.SetMasterDataDomainOwner",
        "Themis.Kernel.Contracts.Identity.SetRolePermissions",
        "Themis.Kernel.Contracts.Identity.UpdateRole",
        "Themis.Kernel.Contracts.Identity.UpdateUser",
        "Themis.Kernel.Contracts.MasterData.BlockLot",
        "Themis.Kernel.Contracts.MasterData.CreateItemPostingGroup",
        "Themis.Kernel.Contracts.MasterData.CreateLot",
        "Themis.Kernel.Contracts.MasterData.GetItemPostingGroup",
        "Themis.Kernel.Contracts.MasterData.GetLot",
        "Themis.Kernel.Contracts.MasterData.ListItemPostingGroups",
        "Themis.Kernel.Contracts.MasterData.ListLots",
        "Themis.Kernel.Contracts.MasterData.ReleaseLot",
        "Themis.Kernel.Contracts.MasterData.UpdateItem",
        "Themis.Kernel.Contracts.MasterData.UpdateItemPostingGroup",
        "Themis.Kernel.Contracts.MasterData.UpdateLot",
        "Themis.Kernel.Contracts.Organisation.AnonymiseParty",
        "Themis.Kernel.Contracts.Organisation.BlockAccount",
        "Themis.Kernel.Contracts.Organisation.BlockParty",
        "Themis.Kernel.Contracts.Organisation.BootstrapInstallation",
        "Themis.Kernel.Contracts.Organisation.CreateAccount",
        "Themis.Kernel.Contracts.Organisation.CreateChartOfAccounts",
        "Themis.Kernel.Contracts.Organisation.CreateCompany",
        "Themis.Kernel.Contracts.Organisation.CreateParty",
        "Themis.Kernel.Contracts.Organisation.DeactivateAccount",
        "Themis.Kernel.Contracts.Organisation.DeactivateParty",
        "Themis.Kernel.Contracts.Organisation.GetAccount",
        "Themis.Kernel.Contracts.Organisation.GetChartOfAccounts",
        "Themis.Kernel.Contracts.Organisation.GetParty",
        "Themis.Kernel.Contracts.Organisation.ListAccounts",
        "Themis.Kernel.Contracts.Organisation.ListChartsOfAccounts",
        "Themis.Kernel.Contracts.Organisation.ListParties",
        "Themis.Kernel.Contracts.Organisation.ReactivateAccount",
        "Themis.Kernel.Contracts.Organisation.ReactivateParty",
        "Themis.Kernel.Contracts.Organisation.ResumeInstallation",
        "Themis.Kernel.Contracts.Organisation.SuspendInstallation",
        "Themis.Kernel.Contracts.Organisation.UnblockAccount",
        "Themis.Kernel.Contracts.Organisation.UnblockParty",
        "Themis.Kernel.Contracts.Organisation.UpdateAccount",
        "Themis.Kernel.Contracts.Organisation.UpdateChartOfAccounts",
        "Themis.Kernel.Contracts.Organisation.UpdateParty",
        "Themis.Kernel.Contracts.Settings.ClearSetting",
        "Themis.Kernel.Contracts.Settings.GetSetting",
        "Themis.Kernel.Contracts.Settings.SetSetting",
    ];

    private readonly ArchitectureFixture _architecture;

    public CompanyContextTests(ArchitectureFixture architecture)
    {
        _architecture = architecture;
    }

    [Fact]
    public void D_79_P13a_1_only_the_unit_of_work_and_the_migration_name_the_setting_themis_company()
    {
        Assert.Equal(
            [
                "src/Kernel/Themis.Kernel.Persistence/Migrations/20261226141824_RowLevelSecurity.cs",
                "src/Kernel/Themis.Kernel.Persistence/UnitOfWork/NpgsqlUnitOfWork.cs",
            ],
            SourceFilesContaining("themis.company"));
    }

    [Fact]
    public void D_79_P13a_1_only_the_dispatchers_the_outbox_relay_and_the_idempotency_purge_open_the_installation_context()
    {
        Assert.Equal(
            [
                "src/Kernel/Themis.Kernel.Contracts/Persistence/IUnitOfWork.cs",
                "src/Kernel/Themis.Kernel.Messaging/IdempotencyPurgePass.cs",
                "src/Kernel/Themis.Kernel.Messaging/OutboxRelayPass.cs",
                "src/Kernel/Themis.Kernel.Persistence/UnitOfWork/UnitOfWorkFactory.cs",
                "src/Kernel/Themis.Kernel.Pipeline/Dispatch/CommandDispatcher.cs",
                "src/Kernel/Themis.Kernel.Pipeline/Dispatch/QueryDispatcher.cs",
            ],
            SourceFilesContaining("UnitOfWorkContext.Installation"));
    }

    [Fact]
    public void D_79_P13a_1_only_the_two_dispatchers_narrow_the_context()
    {
        Assert.Equal(
            [
                "src/Kernel/Themis.Kernel.Pipeline/Dispatch/CommandDispatcher.cs",
                "src/Kernel/Themis.Kernel.Pipeline/Dispatch/QueryDispatcher.cs",
            ],
            SourceFilesContaining(".NarrowAsync("));
    }

    [Fact]
    public void D_79_P13a_3_the_request_types_that_may_run_in_the_installation_context_are_listed()
    {
        string[] actual = [.. AppDomain.CurrentDomain.GetAssemblies()
            .Where(assembly => _architecture.ProductionAssemblyNames.Contains(assembly.GetName().Name!) && !CommandCatalogueTests.ExcludedAssemblies.Contains(assembly.GetName().Name!))
            .SelectMany(assembly => assembly.GetTypes())
            .Where(type => type.GetCustomAttribute<ScopeKindsAttribute>(inherit: false)?.Kinds.Contains(ScopeKind.Installation) == true)
            .Select(type => type.FullName!)
            .Order(StringComparer.Ordinal)];

        Assert.Equal(InstallationScopeRequests, actual);
        Assert.Equal(65, actual.Length);
    }

    private static string[] SourceFilesContaining(string text)
    {
        string root = RepositoryRoot();
        return [.. Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Split(Path.DirectorySeparatorChar).Any(segment => segment is "bin" or "obj"))
            .Where(path => File.ReadAllText(path).Contains(text, StringComparison.Ordinal))
            .Select(path => Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/'))
            .Order(StringComparer.Ordinal)];
    }

    private static string RepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Themis.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Themis.sln not found above the test output directory.");
    }
}
