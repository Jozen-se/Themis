using System.Text.RegularExpressions;

namespace Themis.Architecture.Tests;

/// <summary>
/// R-LED-08, P8-8 (milestone 2 step 8b, "Tests, Step 8b", lock guard): the blocking advisory lock of Lock order class 0, the
/// party duplicate check lock, is taken in exactly one place in the source, the unit of work method that names the fixed key
/// pair. Any other blocking advisory lock would be a lock the Specification's lock order does not name. The dispatcher's
/// non-blocking pg_try_advisory_xact_lock is a different function and does not match.
/// </summary>
[Trait("Category", "Architecture")]
public sealed partial class AdvisoryLockScanTests
{
    [GeneratedRegex(@"\bpg_advisory_(?:xact_)?lock(?:_shared)?\b")]
    private static partial Regex BlockingAdvisoryLock();

    [Fact]
    public void R_LED_08_P8_8_a_source_scan_finds_pg_advisory_xact_lock_in_exactly_one_place_the_unit_of_work()
    {
        string root = RepositoryRoot();
        string[] files = [.. Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Split(Path.DirectorySeparatorChar).Any(segment => segment is "bin" or "obj"))];

        List<string> places = [];
        foreach (string file in files)
        {
            string[] lines = File.ReadAllLines(file);
            for (int index = 0; index < lines.Length; index++)
            {
                places.AddRange(BlockingAdvisoryLock().Matches(lines[index]).Select(match => $"{Path.GetRelativePath(root, file)}:{index + 1} {match.Value}"));
            }
        }

        Assert.True(files.Length > 100, $"Only {files.Length} files found in src; the scan looks broken.");
        string place = Assert.Single(places);
        Assert.StartsWith(Path.Combine("src", "Kernel", "Themis.Kernel.Persistence", "UnitOfWork", "NpgsqlUnitOfWork.cs") + ":", place, StringComparison.Ordinal);
        Assert.EndsWith(" pg_advisory_xact_lock", place, StringComparison.Ordinal);
    }

    [Fact]
    public void R_LED_08_P8_8_the_scan_pattern_finds_the_blocking_forms_and_not_the_dispatchers_try_lock()
    {
        Assert.Matches(BlockingAdvisoryLock(), "SELECT pg_advisory_xact_lock(1, 2)");
        Assert.Matches(BlockingAdvisoryLock(), "SELECT pg_advisory_lock(1)");
        Assert.Matches(BlockingAdvisoryLock(), "SELECT pg_advisory_xact_lock_shared(1)");
        Assert.DoesNotMatch(BlockingAdvisoryLock(), "SELECT pg_try_advisory_xact_lock(@key)");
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
