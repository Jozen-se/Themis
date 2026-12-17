using System.Reflection;

namespace Themis.Architecture.Tests;

/// <summary>
/// P5-13 (milestone 2 step 5): the incomplete-profile test seam, which removes fixture posting profile rules past the R-PP-05
/// guard, cannot be reached in a production build. It lives only in the integration test project; no project under src
/// references that project, no assembly the host or the migrator loads is that project, and no file under src names the seam.
/// </summary>
[Trait("Category", "Architecture")]
public sealed class IncompleteProfileSeamTests
{
    private const string Seam = "IncompleteProfileSeam";
    private const string TestAssembly = "Themis.Integration.Tests";

    [Fact]
    public void P5_13_no_file_in_src_names_the_incomplete_profile_seam_and_it_lives_only_in_the_integration_test_project()
    {
        string root = RepositoryRoot();
        string[] files = [.. Directory.EnumerateFiles(Path.Combine(root, "src"), "*", SearchOption.AllDirectories)
            .Where(path => !path.Split(Path.DirectorySeparatorChar).Any(segment => segment is "bin" or "obj"))];

        string[] offenders = [.. files.Where(path => File.ReadAllText(path).Contains(Seam, StringComparison.Ordinal)).Select(path => Path.GetRelativePath(root, path))];

        Assert.True(files.Length > 100, $"Only {files.Length} files found in src; the scan looks broken.");
        Assert.Empty(offenders);
        // The scan finds the seam where it is allowed: the integration test project, as an internal type.
        string seamFile = Path.Combine(root, "tests", TestAssembly, "Posting", Seam + ".cs");
        Assert.True(File.Exists(seamFile), $"{seamFile} is missing; the scan would prove nothing.");
        Assert.Contains($"internal sealed class {Seam}", File.ReadAllText(seamFile), StringComparison.Ordinal);
    }

    [Fact]
    public void P5_13_no_project_under_src_references_the_integration_test_project()
    {
        string root = RepositoryRoot();
        string[] projects = [.. Directory.EnumerateFiles(Path.Combine(root, "src"), "*.csproj", SearchOption.AllDirectories)];

        // InternalsVisibleTo names the test assembly on purpose; a reference is a ProjectReference or Reference element.
        string[] offenders = [.. projects
            .Where(path => File.ReadLines(path).Any(line => line.Contains("Reference Include=", StringComparison.Ordinal) && line.Contains(TestAssembly, StringComparison.Ordinal)))
            .Select(path => Path.GetRelativePath(root, path))];

        Assert.True(projects.Length > 5, $"Only {projects.Length} projects found in src; the scan looks broken.");
        Assert.Empty(offenders);
    }

    [Fact]
    public void P5_13_no_assembly_the_host_or_the_migrator_references_transitively_is_the_integration_test_assembly()
    {
        HashSet<string> seen = new(StringComparer.Ordinal);
        Queue<Assembly> pending = new([typeof(Themis.Host.Program).Assembly, typeof(Themis.Migrator.Program).Assembly]);
        while (pending.Count > 0)
        {
            Assembly assembly = pending.Dequeue();
            if (!seen.Add(assembly.GetName().Name!))
            {
                continue;
            }

            foreach (AssemblyName reference in assembly.GetReferencedAssemblies())
            {
                if (reference.Name is { } name && name.StartsWith("Themis.", StringComparison.Ordinal) && !seen.Contains(name))
                {
                    pending.Enqueue(Assembly.Load(reference));
                }
            }
        }

        Assert.Contains("Themis.Kernel.Posting", seen);
        Assert.DoesNotContain(TestAssembly, seen);
        Assert.DoesNotContain(seen, name => name.EndsWith(".Tests", StringComparison.Ordinal));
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
