using System.Collections.Concurrent;
using System.Diagnostics;
using Themis.Integration.Tests.Organisation;
using Themis.Integration.Tests.Pipeline;
using static Themis.Integration.Tests.Posting.ReversalTestData;

namespace Themis.Integration.Tests.Posting;

/// <summary>
/// R-LED-08 and D-61 on the statements PostgreSQL receives (retest finding RT-22 f; PARTY.CREATE and COMPANY.CREATE: RR-149): once a command has locked its number
/// series, and once it has begun to write the ledger, nothing is read any more but settings, and no row is locked explicitly. The
/// statements come from Npgsql's own trace of the command's connection, so no seam in the product is needed. A handler that reads the
/// document's lines for its answer after the posting service returned, as the three REVERSE handlers did, shows here as a SELECT after
/// the number.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class StatementOrderTests : IAsyncLifetime
{
    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;
    private ManualJournalTestData _journals = null!;
    private StatusChangeTestData _changes = null!;

    public StatementOrderTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private ReversalTestData Adjustments => _changes.Adjustments;

    public async ValueTask InitializeAsync()
    {
        await _db.TruncateAsync(Ct);
        _host = await PipelineTestHost.StartAsync(_db);
        _journals = new ManualJournalTestData(_db, _host, Ct);
        _changes = new StatusChangeTestData(_db, _host, Ct);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        await _db.TruncateAsync(CancellationToken.None);
    }

    [Fact]
    public async Task R_LED_08_D_61_RT_22_an_inventory_adjustment_reads_nothing_after_its_number_on_POST_and_on_REVERSE()
    {
        Guid item = await Adjustments.ItemAsync("ORDER-ADJUSTMENT");
        Guid id = await Adjustments.DraftAsync("order-adjustment", [Line(1, item, "10", "2.00"), Line(2, item, "5", "3.00")]);

        AssertNothingReadAfterTheNumber(await StatementsAsync(() => Adjustments.MasterData.PostAsync(id, "order-adjustment-post")), takesNumber: true);
        AssertNothingReadAfterTheNumber(await StatementsAsync(() => Adjustments.ReverseAsync(id, "order-adjustment")), takesNumber: true);
    }

    [Fact]
    public async Task R_LED_08_D_61_RT_22_a_manual_journal_reads_nothing_after_its_number_on_POST_and_on_REVERSE()
    {
        (Guid debit, Guid credit) = await _journals.AccountsAsync();
        Guid id = await _journals.DraftAsync("order-journal", ManualJournalTestData.Pair(debit, credit));

        AssertNothingReadAfterTheNumber(await StatementsAsync(() => _journals.PostAsync(id, "order-journal")), takesNumber: true);
        AssertNothingReadAfterTheNumber(await StatementsAsync(() => _journals.ReverseAsync(id, "order-journal")), takesNumber: true);
    }

    [Fact]
    public async Task R_LED_08_D_61_RT_22_a_stock_status_change_reads_nothing_after_its_number_on_POST_nor_after_its_first_ledger_row_on_REVERSE_which_takes_none()
    {
        (Guid item, _) = await _changes.StockedItemAsync("ORDER-STATUS");
        Guid id = await _changes.DraftAsync("order-status", StatusChangeTestData.Move(1, item, "4"));

        AssertNothingReadAfterTheNumber(await StatementsAsync(() => _changes.PostAsync(id, "order-status")), takesNumber: true);
        // R-INV-08, D-74: no journal entry and no document number, so the first ledger row is the point after which nothing is read.
        AssertNothingReadAfterTheNumber(await StatementsAsync(() => _changes.ReverseAsync(id, "order-status")), takesNumber: false);
    }

    [Fact]
    public async Task RR_149_R_LED_08_D_61_PARTY_CREATE_and_COMPANY_CREATE_read_nothing_after_the_party_number()
    {
        AssertNothingReadAfterTheMasterDataNumber("kernel.party", await StatementsAsync(() => _host.PostAsync(PartyBodies.Parties, PartyBodies.Create(TestPersonalData.Name("Ordered party")), "order-party", cancellationToken: Ct)));
        AssertNothingReadAfterTheMasterDataNumber("kernel.company", await StatementsAsync(() => _host.PostAsync(OrganisationBodies.Companies,
            CompanyBodies.Create("ORD1", TestPersonalData.Name("Ordered company"), TestPersonalData.OrganisationNumber("553100-0001")), "order-company", cancellationToken: Ct)));
    }

    /// <summary>The same rule for a command that numbers master data: it writes no ledger, so its own insert stands in for the ledger row.</summary>
    private static void AssertNothingReadAfterTheMasterDataNumber(string table, IReadOnlyList<string> statements)
    {
        string all = string.Join(Environment.NewLine, statements.Select((statement, index) => $"{index}: {statement}"));
        int number = Index(statements, statement => Has(statement, "kernel.number_series") && Has(statement, "FOR UPDATE"));
        int insert = Index(statements, statement => Has(statement, $"INSERT INTO {table} "));
        Assert.True(number >= 0 && number < insert, $"The number series lock is at {number} and the insert into {table} at {insert}.{Environment.NewLine}{all}");
        // The duplicate check read the table, and before the number: without this a trace that misses reads would pass.
        Assert.Contains(statements.Take(number), statement => IsRead(statement) && Has(statement, table));
        AssertNoneLate(statements, number, all);
    }

    private static void AssertNothingReadAfterTheNumber(IReadOnlyList<string> statements, bool takesNumber)
    {
        string all = string.Join(Environment.NewLine, statements.Select((statement, index) => $"{index}: {statement}"));
        int number = Index(statements, statement => Has(statement, "kernel.number_series") && Has(statement, "FOR UPDATE"));
        int ledger = Index(statements, statement => Has(statement, "INSERT INTO kernel.inventory_entry") || Has(statement, "INSERT INTO kernel.journal_entry"));
        Assert.True(takesNumber ? number >= 0 && number < ledger : number < 0 && ledger >= 0, $"The number series lock is at {number} and the first ledger row at {ledger}.{Environment.NewLine}{all}");
        // The document's lines were read, and before the number: without this a trace that misses reads would pass.
        int from = takesNumber ? number : ledger;
        Assert.Contains(statements.Take(from), statement => IsRead(statement) && Has(statement, "kernel.document_line"));

        AssertNoneLate(statements, from, all);
    }

    private static void AssertNoneLate(IReadOnlyList<string> statements, int from, string all)
    {
        string[] late = [.. statements.Skip(from + 1).Where(statement => (IsRead(statement) && !Has(statement, "kernel.setting_value")) || Has(statement, "FOR UPDATE") || Has(statement, "FOR SHARE"))];
        Assert.True(late.Length == 0, $"Read or locked after the number (R-LED-08, D-61):{Environment.NewLine}{string.Join(Environment.NewLine, late)}{Environment.NewLine}All statements:{Environment.NewLine}{all}");
    }

    private static bool Has(string statement, string text) => statement.Contains(text, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whatever does not start as a write or as a transaction command counts as a read, a WITH included.</summary>
    private static bool IsRead(string statement) =>
        !((string[])["INSERT", "UPDATE", "DELETE", "SET LOCAL ROLE", "SAVEPOINT", "RELEASE", "COMMIT"]).Any(start => statement.StartsWith(start, StringComparison.OrdinalIgnoreCase));

    private static int Index(IReadOnlyList<string> statements, Func<string, bool> match)
    {
        for (int index = 0; index < statements.Count; index++)
        {
            if (match(statements[index]))
            {
                return index;
            }
        }

        return -1;
    }

    /// <summary>The statements of the connection the command stored its result on, in the order they were sent, on one line each.</summary>
    private static async Task<IReadOnlyList<string>> StatementsAsync(Func<Task<CommandReply>> command)
    {
        ConcurrentQueue<(string Connection, string Text)> seen = new();
        using ActivityListener listener = new()
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if ((activity.GetTagItem("db.query.text") ?? activity.GetTagItem("db.statement")) is string text)
                {
                    seen.Enqueue(($"{activity.GetTagItem("db.npgsql.connection_id")}", string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))));
                }
            },
        };
        ActivitySource.AddActivityListener(listener);
        CommandReply reply = await command();
        Assert.True(reply.Status == 200, reply.Body);

        (string Connection, string Text)[] all = [.. seen];
        string connection = Assert.Single(all.Where(statement => Has(statement.Text, "INSERT INTO kernel.idempotency_record")).Select(statement => statement.Connection).Distinct());
        Assert.NotEmpty(connection);
        return [.. all.Where(statement => statement.Connection == connection).Select(statement => statement.Text)];
    }
}
