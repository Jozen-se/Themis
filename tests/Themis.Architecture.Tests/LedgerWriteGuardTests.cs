using System.Text.RegularExpressions;
using ArchUnitNET.Fluent;
using static ArchUnitNET.Fluent.ArchRuleDefinition;

namespace Themis.Architecture.Tests;

/// <summary>
/// R-LED-07 (RT-16): only the kernel posting service writes ledger rows, so every statement under src that adds rows to
/// inventory_entry, journal_entry or journal_line stands in LedgerStore.cs. Every kernel project writes as themis_kernel, so the
/// database cannot tell them apart; this guard does. It reads the SQL texts of the source with the literal reader of
/// <see cref="RowLockScanner"/>, and it holds the three mapped entities to the classes that map them, since a row can also be
/// written by adding an entity to the context. Tests may plant ledger rows; they are not under src.
/// </summary>
[Trait("Category", "Architecture")]
public sealed partial class LedgerWriteGuardTests : IClassFixture<ArchitectureFixture>
{
    private const string LedgerStore = "src/Kernel/Themis.Kernel.Posting/LedgerStore.cs";

    /// <summary>What may stand between two words of a statement: white space and SQL comments.</summary>
    private const string Gap = @"(?:\s|--[^\n]*\n|/\*.*?\*/)+";

    /// <summary>An optional schema name with its point, quoted or not (a quote is escaped in a regular C# string).</summary>
    private const string Schema = @"(?:[\\""]*kernel[\\""]*\s*\.\s*)?";

    private readonly ArchitectureFixture _architecture;

    public LedgerWriteGuardTests(ArchitectureFixture architecture)
    {
        _architecture = architecture;
    }

    /// <summary>A statement that adds rows to one of the three ledger tables.</summary>
    [GeneratedRegex(@"\b(?:(?:INSERT|MERGE)" + Gap + "INTO|COPY)" + Gap + Schema + @"[\\""]*(?<table>inventory_entry|journal_entry|journal_line)\b", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex LedgerInsert();

    /// <summary>A statement that adds rows to a table whose name comes from an interpolation hole or from another text.</summary>
    [GeneratedRegex(@"\b(?:INSERT|MERGE)" + Gap + "INTO(?:" + Gap + Schema + @")?[\\""]*(?:\u0001|\z)", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex UnreadableInsert();

    [Fact]
    public void R_LED_07_only_LedgerStore_holds_a_statement_that_adds_ledger_rows()
    {
        string root = RepositoryRoot();
        LedgerWrite[] writes = [.. Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Split(Path.DirectorySeparatorChar).Any(segment => segment is "bin" or "obj"))
            .Order(StringComparer.Ordinal)
            .SelectMany(path => Scan(Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/'), File.ReadAllText(path)))];

        LedgerWrite[] elsewhere = [.. writes.Where(write => write.File != LedgerStore || write.Table is null)];
        Assert.True(elsewhere.Length == 0,
            $"Ledger rows are added only by the posting service, in {LedgerStore}, and the table of an INSERT is written out so that this guard can read it (R-LED-07):{Environment.NewLine}{string.Join(Environment.NewLine, elsewhere.AsEnumerable())}");
        // The one place of each table is found, so the scan still reads the source (RR-84).
        Assert.Equal(["inventory_entry", "journal_entry", "journal_line"], writes.Select(write => write.Table!).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void R_LED_07_the_mapped_ledger_entities_are_used_only_where_they_are_mapped()
    {
        IArchRule rule = LedgerEntitiesStayInTheirMapping;

        IReadOnlyList<string> violations = ArchitectureFixture.Violations(rule, _architecture.Production);

        Assert.True(violations.Count == 0, string.Join(Environment.NewLine, violations));
        Assert.Equal(["InventoryEntry", "JournalEntry", "JournalLine"], Types().That().HaveFullNameMatching(EntityNames).GetObjects(_architecture.Production).Select(type => type.Name).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("await unitOfWork.ExecuteAsync(role, \"INSERT INTO kernel.inventory_entry (id) VALUES (@id)\");", "inventory_entry")]
    [InlineData("string sql = \"\"\"\n    insert into\n        kernel.journal_entry (id)\n    \"\"\";", "journal_entry")]
    [InlineData("string sql = @\"INSERT /* why */ INTO \"\"kernel\"\".\"\"journal_line\"\" (id)\";", "journal_line")]
    [InlineData("string sql = \"INSERT INTO \\\"journal_line\\\" SELECT 1\";", "journal_line")]
    [InlineData("string sql = \"WITH a AS (SELECT 1) INSERT INTO journal_entry SELECT 1\";", "journal_entry")]
    [InlineData("string sql = \"DO $$ BEGIN EXECUTE 'INSERT INTO kernel.journal_line (id) VALUES (1)'; END $$\";", "journal_line")]
    [InlineData("string sql = \"MERGE INTO kernel.journal_line AS t USING s ON false\";", "journal_line")]
    [InlineData("connection.BeginBinaryImport(\"COPY kernel.inventory_entry (id) FROM STDIN (FORMAT BINARY)\");", "inventory_entry")]
    [InlineData("string sql = $\"INSERT INTO kernel.{table} (id) VALUES (@id)\";", null)]
    [InlineData("string sql = \"INSERT INTO \" + table;", null)]
    [InlineData("string sql = \"INSERT INTO kernel.\" + table;", null)]
    [InlineData("string sql = $\"insert into kernel.{table} (id) values (@id)\";", null)]
    [InlineData("string sql = \"insert into \" + table;", null)]
    public void R_LED_07_the_scan_finds_each_way_a_ledger_insert_is_written(string source, string? table)
    {
        LedgerWrite found = Assert.Single(Scan("src/Planted.cs", source));

        Assert.Equal(table, found.Table);
    }

    [Theory]
    [InlineData("string sql = \"INSERT INTO kernel.stock_balance (id) VALUES (@id)\";")]
    [InlineData("string sql = \"INSERT INTO kernel.journal_entry_note (id) VALUES (@id)\";")]
    [InlineData("string sql = \"SELECT 1 FROM kernel.journal_entry\";")]
    [InlineData("// INSERT INTO kernel.journal_entry is written by the posting service\nstring sql = \"SELECT 1\";")]
    public void R_LED_07_the_scan_leaves_other_statements_and_comments_alone(string source) => Assert.Empty(Scan("src/Planted.cs", source));

    [Fact]
    public void R_LED_07_the_entity_rule_catches_a_class_that_makes_a_ledger_entity_and_allows_the_mapping()
    {
        IReadOnlyList<string> violations = ArchitectureFixture.Violations(LedgerEntitiesStayInTheirMapping, _architecture.Fixtures);

        Assert.Contains(violations, violation => violation.Contains("Themis.Kernel.Documents.WritesLedgerEntity", StringComparison.Ordinal));
        Assert.DoesNotContain(violations, violation => violation.Contains("LedgerModel", StringComparison.Ordinal));
    }

    private const string EntityNames = @"^Themis\.Kernel\.\w+\.Entities\.Posting\.(?:InventoryEntry|JournalEntry|JournalLine)\z";

    /// <summary>The entities themselves, the context that lists them and the class that maps them, compiler-generated nested classes included.</summary>
    private static IArchRule LedgerEntitiesStayInTheirMapping =>
        Types().That().ResideInNamespaceMatching(@"^Themis(?:\.|$)").And().DoNotHaveFullNameMatching(EntityNames)
            .And().DoNotHaveFullNameMatching(@"^Themis\.Kernel\.\w+\.(?:KernelDbContext|LedgerModel)(?:[+/].*)?\z")
            .Should().NotDependOnAnyTypesThat().HaveFullNameMatching(EntityNames)
            .Because("R-LED-07: ledger rows are added by LedgerStore.cs in SQL; the mapped entities serve the migrations only").WithoutRequiringPositiveResults();

    private static IEnumerable<LedgerWrite> Scan(string file, string source)
    {
        foreach (RowLockScanner.SourceLiteral literal in RowLockScanner.CSharpLiterals(source))
        {
            foreach (Match insert in LedgerInsert().Matches(literal.Text))
            {
                yield return new LedgerWrite(file, literal.Line, insert.Groups["table"].Value.ToLowerInvariant());
            }

            foreach (Match _ in UnreadableInsert().Matches(literal.Text))
            {
                yield return new LedgerWrite(file, literal.Line, null);
            }
        }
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

    /// <summary>One statement that adds rows: its file, the line its text starts on, and the ledger table, or null when the text does not say which table.</summary>
    private sealed record LedgerWrite(string File, int Line, string? Table)
    {
        public override string ToString() => $"{File}:{Line}: {Table ?? "an INSERT whose table comes from elsewhere"}";
    }
}
