namespace Themis.Architecture.Tests;

/// <summary>
/// R-LED-08: every row lock statement in src is ordered or provably single row, so two commands that lock rows of one
/// table take them in one order and cannot deadlock on each other. Reads the source files under src, as the other
/// source-reading architecture tests do; the scanner is <see cref="RowLockScanner"/>. Whether an ORDER BY uses the key
/// the Lock order table names for its class is not checked here; the reviewer keeps it as a focus point. Self-tests
/// against fixtures are in <see cref="RuleSelfTests"/>.
/// </summary>
[Trait("Category", "Architecture")]
public sealed class RowLockGuardTests
{
    /// <summary>
    /// R-LED-08: named exceptions, keyed by "file: statement" as the scanner reports them, each with its lock class and
    /// reason. Empty at the start; a statement that fits neither kind goes to the planner, never into this list unasked.
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, string> Exceptions = new Dictionary<string, string>(StringComparer.Ordinal);

    [Fact]
    public void R_LED_08_every_row_lock_statement_in_src_is_ordered_or_single_row()
    {
        string root = RepositoryRoot();
        RowLockStatement[] statements = [.. Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Split(Path.DirectorySeparatorChar).Any(segment => segment is "bin" or "obj"))
            .Order(StringComparer.Ordinal)
            .SelectMany(path => RowLockScanner.Scan(Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/'), File.ReadAllText(path)))];

        // A scan that finds no lock statement has stopped reading the source; src has held row locks since milestone 1.
        Assert.True(statements.Length > 0, "No row lock statement found under src; the R-LED-08 guard reads nothing (RR-84).");

        RowLockStatement[] failures = [.. statements.Where(statement => statement.Failure is not null && !Exceptions.ContainsKey($"{statement.File}: {statement.Statement}"))];
        Assert.True(failures.Length == 0,
            $"Row lock statements that are neither ordered nor single row (R-LED-08):{Environment.NewLine}{string.Join(Environment.NewLine, failures.Select(failure => failure.ToString()))}");
    }

    [Fact]
    public void R_LED_08_the_row_lock_exception_list_is_empty() => Assert.Empty(Exceptions);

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
