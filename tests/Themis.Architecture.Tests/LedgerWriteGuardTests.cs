using System.Globalization;
using System.Text.RegularExpressions;
using ArchUnitNET.Fluent;
using static ArchUnitNET.Fluent.ArchRuleDefinition;

namespace Themis.Architecture.Tests;

/// <summary>
/// R-LED-07 (RT-16): only the kernel posting service writes ledger rows, so every statement under src that adds rows to
/// inventory_entry, journal_entry or journal_line stands in LedgerStore.cs. Every kernel project writes as themis_kernel, so the
/// database cannot tell them apart; this guard does. It reads the SQL texts of the source with the literal reader of
/// <see cref="RowLockScanner"/>, and it holds the three mapped entities to the classes that map them, since a row can also be
/// written by adding an entity to the context. Texts that + joins are read as one text; a table name the guard cannot read whole counts
/// as a ledger table (RR-149). Two spellings are out of its reach: keywords that come from a value, and keywords in texts that something
/// other than + puts together where the first text ends right after INSERT or MERGE, such as Append("INSERT").Append(" INTO ..."); the
/// bare word is also the name of a privilege in GrantSql.cs. Tests may plant ledger rows; they are
/// not under src.
/// </summary>
[Trait("Category", "Architecture")]
public sealed partial class LedgerWriteGuardTests : IClassFixture<ArchitectureFixture>
{
    private const string LedgerStore = "src/Kernel/Themis.Kernel.Posting/LedgerStore.cs";

    /// <summary>What may stand between two words of a statement: white space and SQL comments.</summary>
    private const string Gap = @"(?:\s|--[^\n]*\n|/\*.*?\*/)+";

    /// <summary>An optional schema name with its point, quoted or not (a quote is escaped in a regular C# string).</summary>
    private const string Schema = @"(?:[\\""]*kernel[\\""]*\s*\.\s*)?";

    /// <summary>Where a name stops being readable: at an interpolation hole, a format placeholder ({0}, %I) or the end of the text.</summary>
    private const string Cut = @"(?:\u0001|\{\d|%|\z)";

    /// <summary>A name this guard cannot read whole: cut off, or written with the Unicode escapes of PostgreSQL.</summary>
    private const string UnreadableName = @"[\\""]*(?:U&|\w*[\\""]*" + Cut + ")";

    private const string LedgerTable = "(?<table>inventory_entry|journal_entry|journal_line)";

    private readonly ArchitectureFixture _architecture;

    public LedgerWriteGuardTests(ArchitectureFixture architecture)
    {
        _architecture = architecture;
    }

    /// <summary>A statement that adds rows to one of the three ledger tables.</summary>
    [GeneratedRegex(@"\b(?:(?:INSERT|MERGE)" + Gap + "INTO(?:" + Gap + "ONLY)?|COPY)" + Gap + Schema + @"[\\""]*" + LedgerTable + @"\b", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex LedgerInsert();

    /// <summary>A statement that adds rows to a table whose name, or whose keywords after the first, the text does not hold whole.</summary>
    [GeneratedRegex(@"\b(?:(?:INSERT|MERGE)" + Gap + "(?:" + Cut + "|INTO(?:" + Gap + "ONLY)?(?:" + Gap + Schema + ")?" + UnreadableName + ")|COPY" + Gap + "(?:" + Cut + @"|[\\""]*kernel[\\""]*\s*\.\s*" + UnreadableName + "))", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex UnreadableInsert();

    /// <summary>A character written as a C# escape (\u, \U, \x), which the literal reader leaves as it stands.</summary>
    [GeneratedRegex(@"\\(?:u(?<code>[0-9a-fA-F]{4})|U(?<code>[0-9a-fA-F]{8})|x(?<code>[0-9a-fA-F]{1,4}))")]
    private static partial Regex CharacterEscape();

    /// <summary>The migration operation that adds rows, up to the text that names the table; without such a text the table comes from elsewhere.</summary>
    [GeneratedRegex(@"\bInsertData\s*\((?:\s*table\s*:)?\s*(?:""(?<name>[^""]*)"")?")]
    private static partial Regex InsertDataOperation();

    /// <summary>An object made from a type found at run time, which the entity rule cannot see.</summary>
    [GeneratedRegex(@"\bActivator\s*\.\s*CreateInstance\b|\bGetUninitializedObject\b|\bConstructorInfo\b|\.\s*GetConstructors?\s*\(")]
    private static partial Regex RuntimeTypedObject();

    [Fact]
    public void R_LED_07_only_LedgerStore_holds_a_statement_that_adds_ledger_rows()
    {
        string root = RepositoryRoot();
        LedgerWrite[] writes = [.. SourceFiles(root).SelectMany(path => Scan(Relative(root, path), File.ReadAllText(path)))];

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

    [Fact]
    public void R_LED_07_no_product_code_makes_an_object_from_a_type_found_at_run_time_but_the_JSON_converter_factory()
    {
        string root = RepositoryRoot();

        string[] files = [.. SourceFiles(root).Where(path => RuntimeTypedObject().IsMatch(File.ReadAllText(path))).Select(path => Relative(root, path))];

        // Such an object could be a ledger entity handed to the context as object. The one allowed place makes converters.
        Assert.Equal(["src/Kernel/Themis.Kernel.Pipeline/Json/ThemisJson.cs"], files);
    }

    [Theory]
    [InlineData("context.Add(Activator.CreateInstance(type)!);")]
    [InlineData("context.Add(RuntimeHelpers.GetUninitializedObject(type));")]
    [InlineData("context.Add(type.GetConstructor([])!.Invoke([]));")]
    public void R_LED_07_the_scan_finds_an_object_made_from_a_type_found_at_run_time(string source) => Assert.Matches(RuntimeTypedObject(), source);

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
    // The split and indirect spellings (RR-149).
    [InlineData("string sql = \"INSERT \" + \"INTO kernel.journal_line (id) VALUES (@id)\";", "journal_line")]
    [InlineData("string sql = \"INSERT INTO kernel.journal_\" +\n    \"line (id) VALUES (@id)\";", "journal_line")]
    [InlineData("string sql = \"INSERT INTO kernel.journal\\u005fline (id) VALUES (@id)\";", "journal_line")]
    [InlineData("string sql = \"MERGE INTO ONLY kernel.journal_line AS t USING s ON false\";", "journal_line")]
    [InlineData("migrationBuilder.InsertData(\n    table: \"journal_entry\",\n    column: \"id\", value: id);", "journal_entry")]
    [InlineData("migrationBuilder.InsertData(\"inventory_entry\", \"id\", id);", "inventory_entry")]
    [InlineData("migrationBuilder.InsertData(table: name, column: \"id\", value: id);", null)]
    [InlineData("string sql = \"INSERT INTO kernel.\\U0000006Aournal_line (id) VALUES (@id)\";", "journal_line")]
    [InlineData("string sql = \"INSERT \" + rest;", null)]
    [InlineData("string sql = \"INSERT INTO kernel.journal_\" + suffix + \" (id) VALUES (@id)\";", null)]
    [InlineData("string sql = $\"INSERT INTO kernel.journal_{suffix} (id) VALUES (@id)\";", null)]
    [InlineData("string sql = string.Concat(\"INSERT INTO kernel.journal_\", \"line (id) VALUES (@id)\");", null)]
    [InlineData("string sql = string.Format(\"INSERT INTO kernel.{0} (id) VALUES (@id)\", table);", null)]
    [InlineData("string sql = \"DO $$ BEGIN EXECUTE format('INSERT INTO kernel.%I DEFAULT VALUES', t); END $$\";", null)]
    [InlineData("string sql = \"INSERT INTO kernel.\" + new string(['j', 'o', 'u', 'r', 'n', 'a', 'l', '_', 'l', 'i', 'n', 'e']);", null)]
    [InlineData("string sql = \"\"\"INSERT INTO kernel.U&\"journal\\005fline\" (id) VALUES (@id)\"\"\";", null)]
    [InlineData("connection.BeginBinaryImport($\"COPY kernel.{table} (id) FROM STDIN (FORMAT BINARY)\");", null)]
    public void R_LED_07_the_scan_finds_each_way_a_ledger_insert_is_written(string source, string? table)
    {
        LedgerWrite found = Assert.Single(Scan("src/Planted.cs", source));

        Assert.Equal(table, found.Table);
    }

    [Theory]
    [InlineData("string sql = \"INSERT INTO kernel.stock_balance (id) VALUES (@id)\";")]
    [InlineData("string sql = \"INSERT INTO kernel.journal_entry_note (id) VALUES (@id)\";")]
    [InlineData("string sql = \"SELECT 1 FROM kernel.journal_entry\";")]
    [InlineData("string sql = \"INSERT INTO kernel.stock_\" + \"balance (id) VALUES (@id)\";")]
    [InlineData("migrationBuilder.InsertData(table: \"unit\", column: \"id\", value: id);")]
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

    private static IEnumerable<string> SourceFiles(string root) =>
        Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(path => !path.Split(Path.DirectorySeparatorChar).Any(segment => segment is "bin" or "obj"))
            .Order(StringComparer.Ordinal);

    private static string Relative(string root, string path) => Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/');

    private static IEnumerable<LedgerWrite> Scan(string file, string source)
    {
        foreach ((int line, string text) in JoinedTexts(source))
        {
            HashSet<int> readable = [];
            foreach (Match insert in LedgerInsert().Matches(text))
            {
                readable.Add(insert.Index);
                yield return new LedgerWrite(file, line, insert.Groups["table"].Value.ToLowerInvariant());
            }

            foreach (Match insert in UnreadableInsert().Matches(text))
            {
                if (!readable.Contains(insert.Index))
                {
                    yield return new LedgerWrite(file, line, null);
                }
            }
        }

        foreach (Match operation in InsertDataOperation().Matches(source))
        {
            Group name = operation.Groups["name"];
            if (!name.Success || name.Value is "inventory_entry" or "journal_entry" or "journal_line")
            {
                yield return new LedgerWrite(file, source.AsSpan(0, operation.Index).Count('\n') + 1, name.Success ? name.Value : null);
            }
        }
    }

    /// <summary>The texts of the source, those that + joins directly to each other as one, character escapes decoded.</summary>
    private static List<(int Line, string Text)> JoinedTexts(string source)
    {
        List<(int Line, string Text)> texts = [];
        foreach (RowLockScanner.SourceLiteral literal in RowLockScanner.CSharpLiterals(source))
        {
            string text = CharacterEscape().Replace(literal.Text, escape => ((char)int.Parse(escape.Groups["code"].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToString());
            if (literal.JoinsPrevious)
            {
                texts[^1] = (texts[^1].Line, texts[^1].Text + text);
            }
            else
            {
                texts.Add((literal.Line, text));
            }
        }

        return texts;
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
