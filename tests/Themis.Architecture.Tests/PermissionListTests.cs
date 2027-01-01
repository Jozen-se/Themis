namespace Themis.Architecture.Tests;

/// <summary>
/// S5-17, D-90 (milestone 3 step 5, release 5-2): the kernel's own permission list is not the installation's, so a check that read it would refuse
/// every permission of a module. Only the two places that build the combined catalogue read the whole list: the service registration and the migrator.
/// </summary>
[Trait("Category", "Architecture")]
public sealed class PermissionListTests
{
    private const string WholeList = "PermissionCatalog.Definition";

    [Fact]
    public void S5_17_D_90_only_the_registration_and_the_migrator_read_the_kernel_s_permission_list_as_a_whole()
    {
        string root = RepositoryRoot();
        string[] files = [.. Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Split(Path.DirectorySeparatorChar).Any(segment => segment is "bin" or "obj"))];

        Assert.True(files.Length > 100, $"Only {files.Length} files found in src; the scan looks broken.");
        Assert.Equal(["src/Kernel/Themis.Kernel.Identity/KernelIdentityServices.cs", "src/Themis.Migrator/Program.cs"],
            files.Where(path => File.ReadAllText(path).Contains(WholeList, StringComparison.Ordinal)).Select(path => Path.GetRelativePath(root, path).Replace('\\', '/')).Order(StringComparer.Ordinal));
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
