using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Npgsql;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Posting;

namespace Themis.Integration.Tests.Invariants;

/// <summary>What one run of the invariant check program answered: its exit code, standard output and standard error.</summary>
internal sealed record InvariantCheckResult(int ExitCode, string Output, string Error);

/// <summary>
/// Running Themis.InvariantCheck in the tests, and violations committed for it to find (milestone 2 step 14, release 14-1). The
/// commands refuse every one of these rows, so they go in through the cleanup seam (docs/development/test-seams.md), and
/// <see cref="PostgresFixture.TruncateAsync"/> removes them.
/// </summary>
internal static class InvariantCheckData
{
    /// <summary>The second company, a copy of SE01's organisation rows.</summary>
    public static readonly PropertyCompany Other = PropertyCompany.All[2];

    private static readonly string SystemUser = WellKnownUsers.System.Value.ToString();
    private static readonly string Audit = $"now(), '{SystemUser}', now(), '{SystemUser}'";

    /// <summary>One run in process, on the query folder given or the one the program ships with.</summary>
    public static async Task<InvariantCheckResult> RunAsync(string? connectionString, CancellationToken cancellationToken, string? folder = null, string? timeoutSeconds = null, bool outputFails = false)
    {
        await using StringWriter output = outputFails ? new FullDiskWriter() : new StringWriter();
        await using StringWriter error = new();
        int exit = await Themis.InvariantCheck.Program.RunAsync(connectionString, timeoutSeconds, folder ?? InvariantQueries.Directory, output, error, cancellationToken);
        return new InvariantCheckResult(exit, output.ToString(), error.ToString());
    }

    /// <summary>One run of the built program as operations starts it, configured by its environment variables.</summary>
    public static async Task<InvariantCheckResult> RunProcessAsync(string connectionString, CancellationToken cancellationToken)
    {
        // The program's own build output with its own copy of the query files, not the copy beside the tests.
        string build = Path.Combine(RepositoryRoot(), "src", "Themis.InvariantCheck", Path.GetRelativePath(Path.Combine(RepositoryRoot(), "tests", "Themis.Integration.Tests"), AppContext.BaseDirectory));
        ProcessStartInfo start = new("dotnet", [Path.Combine(build, "Themis.InvariantCheck.dll")]) { RedirectStandardOutput = true, RedirectStandardError = true };
        start.Environment["ConnectionStrings__InvariantCheck"] = connectionString;
        using Process process = Process.Start(start)!;
        Task<string> output = process.StandardOutput.ReadToEndAsync(cancellationToken);
        Task<string> error = process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);
        return new InvariantCheckResult(process.ExitCode, await output, await error);
    }

    public static Task AddOtherCompanyAsync(PostgresFixture db, CancellationToken cancellationToken) => db.CleanupAsync(Other.CopySql(), cancellationToken);

    /// <summary>25 numbers of the company's journal entry series that no entry has: 25 rows of I-09, and of no other query.</summary>
    public static Task PlantGapsAsync(PostgresFixture db, Guid company, CancellationToken cancellationToken) =>
        db.CleanupAsync($"UPDATE kernel.number_series SET next_number = 26 WHERE company_id = '{company}' AND document_type = 'JOURNAL_ENTRY'", cancellationToken);

    /// <summary>
    /// A few rows in the company that violate every invariant with a query but I-02, whose violations the table constraints refuse: a
    /// Posted adjustment whose costed entry of a lot-tracked item is in another warehouse than its line, has no lot, no balance and no
    /// cost state; two journal entries of it outside every series, one unbalanced on a control account without a role, one reversing the
    /// other; a goods receipt accrual on its line that no receipt's cost explains; and a second item with a balance and a cost state and no
    /// entries. And a link of the document's two lines, which no query reads yet, so that the role's read of kernel.document_link has a row.
    /// </summary>
    public static Task PlantEveryViolationAsync(PostgresFixture db, Guid company, Guid warehouse, Guid otherWarehouse, Guid junePeriod, string prefix, CancellationToken cancellationToken)
    {
        Guid item = Guid.NewGuid();
        Guid second = Guid.NewGuid();
        Guid document = Guid.NewGuid();
        Guid line = Guid.NewGuid();
        Guid text = Guid.NewGuid();
        Guid entry = Guid.NewGuid();
        Guid reversing = Guid.NewGuid();
        const string june = "2026-06-15";
        return db.CleanupAsync(
            $"""
            INSERT INTO kernel.item (id, item_number, description, item_type, base_unit, lot_tracking, created_at, created_by, updated_at, updated_by)
            VALUES ('{item}', '{prefix}-1', 'Planted item', 'Stocked', 'H87', 'Required', {Audit}), ('{second}', '{prefix}-2', 'Planted item', 'Stocked', 'H87', 'None', {Audit});
            INSERT INTO kernel.document (id, company_id, document_type, status, document_number, draft_reference, document_date, posting_date, currency, warehouse_id, posted_at, posted_by, created_at, created_by, updated_at, updated_by)
            VALUES ('{document}', '{company}', 'INVENTORY_ADJUSTMENT', 'Posted', '{prefix}-DOC', '{document}', '{june}', '{june}', 'SEK', '{warehouse}', now(), '{SystemUser}', {Audit});
            INSERT INTO kernel.document_line (id, company_id, document_id, line_number, line_type, item_id, description, quantity, unit_code, quantity_base, warehouse_id, stock_status, line_status, created_at, created_by, updated_at, updated_by)
            VALUES ('{line}', '{company}', '{document}', 1, 'Item', '{item}', 'Planted line', 1, 'H87', 1, '{warehouse}', 'Available', 'Open', {Audit}),
                   ('{text}', '{company}', '{document}', 2, 'Text', NULL, 'Planted text', NULL, NULL, NULL, NULL, NULL, 'Open', {Audit});
            INSERT INTO kernel.document_link (id, company_id, from_line_id, to_line_id, link_type, quantity_base, created_at, created_by, updated_at, updated_by)
            VALUES (gen_random_uuid(), '{company}', '{line}', '{text}', 'Fulfils', 1, {Audit});
            INSERT INTO kernel.journal_entry (id, company_id, entry_number, fiscal_period_id, posting_date, document_date, source_document_id, command_id, description, recorded_at, recorded_by, reversal_of_entry_id)
            VALUES ('{entry}', '{company}', '{prefix}-JE1', '{junePeriod}', '{june}', '{june}', '{document}', gen_random_uuid(), 'Planted entry', now(), '{SystemUser}', NULL),
                   ('{reversing}', '{company}', '{prefix}-JE2', '{junePeriod}', '{june}', '{june}', '{document}', gen_random_uuid(), 'Planted entry', now(), '{SystemUser}', '{entry}');
            INSERT INTO kernel.journal_line (id, journal_entry_id, company_id, line_number, account_id, account_role, amount, txn_currency, txn_amount, source_line_id)
            VALUES (gen_random_uuid(), '{entry}', '{company}', 1, '{Milestone1GeneralLedgerFixture.InventoryAccountId}', NULL, 5, 'SEK', 5, NULL),
                   (gen_random_uuid(), '{entry}', '{company}', 2, '{Milestone1GeneralLedgerFixture.AdjustmentAccountId}', 'GOODS_RECEIVED_NOT_INVOICED', -3, 'SEK', -3, '{line}');
            INSERT INTO kernel.inventory_entry (id, company_id, item_id, warehouse_id, stock_status, movement_type, quantity_base, cost_amount, unit_cost, posting_date, document_date, source_line_id, journal_entry_id, command_id, recorded_at, recorded_by)
            VALUES (gen_random_uuid(), '{company}', '{item}', '{otherWarehouse}', 'Available', 'AdjustmentIn', 1, 4, 4, '{june}', '{june}', '{line}', '{entry}', gen_random_uuid(), now(), '{SystemUser}');
            INSERT INTO kernel.stock_balance (id, company_id, item_id, warehouse_id, stock_status, on_hand_base, reserved_base, created_at, created_by, updated_at, updated_by)
            VALUES (gen_random_uuid(), '{company}', '{second}', '{warehouse}', 'Available', 2, 0, {Audit});
            INSERT INTO kernel.item_cost_state (id, company_id, item_id, quantity_base, inventory_value, average_cost, created_at, created_by, updated_at, updated_by)
            VALUES (gen_random_uuid(), '{company}', '{second}', 2, 10, NULL, {Audit});
            """,
            cancellationToken);
    }

    public static string RepositoryRoot()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Themis.sln")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Themis.sln not found above the test output directory.");
    }

    public static async Task<object?> ScalarAsync(string connectionString, string sql, CancellationToken cancellationToken)
    {
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(connectionString, cancellationToken);
        await using NpgsqlCommand command = new(sql, connection);
        return await command.ExecuteScalarAsync(cancellationToken);
    }
}

/// <summary>Standard output on a full disk.</summary>
internal sealed class FullDiskWriter : StringWriter
{
    public override Task WriteLineAsync(string? value) => throw new IOException("No space left on device");
}

/// <summary>
/// A relay in front of the PostgreSQL server that passes everything on until the client sends its second COMMIT, which is the one of the
/// invariant check's result: that one reaches the server, its answer does not reach the client, and the connection ends.
/// </summary>
internal sealed class LostCommitProxy : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly string _host;
    private readonly int _port;
    private readonly Task _relay;

    public LostCommitProxy(string connectionString)
    {
        NpgsqlConnectionStringBuilder target = new(connectionString);
        (_host, _port) = (target.Host!, target.Port);
        _listener.Start();
        ConnectionString = new NpgsqlConnectionStringBuilder(connectionString) { Host = "127.0.0.1", Port = ((IPEndPoint)_listener.LocalEndpoint).Port, SslMode = SslMode.Disable, GssEncryptionMode = GssEncryptionMode.Disable }.ConnectionString;
        _relay = RelayAsync();
    }

    public string ConnectionString { get; }

    /// <summary>True once the server has answered a COMMIT that the client never heard of.</summary>
    public bool Withheld { get; private set; }

    private async Task RelayAsync()
    {
        using TcpClient client = await _listener.AcceptTcpClientAsync();
        using TcpClient server = new();
        await server.ConnectAsync(_host, _port);
        NetworkStream fromClient = client.GetStream();
        NetworkStream fromServer = server.GetStream();
        byte[] request = new byte[65536];
        byte[] answer = new byte[65536];
        int commits = 0;
        Task<int> asked = fromClient.ReadAsync(request).AsTask();
        Task<int> answered = fromServer.ReadAsync(answer).AsTask();
        while (true)
        {
            if (await Task.WhenAny(asked, answered) == asked)
            {
                int length = await asked;
                if (length == 0)
                {
                    return;
                }

                // The statement ends with a zero byte, so READ COMMITTED does not count.
                commits += Encoding.ASCII.GetString(request, 0, length).Contains("COMMIT\0", StringComparison.Ordinal) ? 1 : 0;
                await fromServer.WriteAsync(request.AsMemory(0, length));
                asked = fromClient.ReadAsync(request).AsTask();
            }
            else
            {
                int length = await answered;
                if (commits == 2)
                {
                    Withheld = length > 0;
                    return;
                }

                await fromClient.WriteAsync(answer.AsMemory(0, length));
                answered = fromServer.ReadAsync(answer).AsTask();
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        _listener.Stop();
        await _relay;
        _listener.Dispose();
    }
}

/// <summary>
/// A relay in front of the PostgreSQL server that passes everything on but the client's goodbye, the Terminate message and the end of the
/// connection: the server session lives until the relay is disposed, so what the client left behind in it can be seen.
/// </summary>
internal sealed class HeldSessionProxy : IAsyncDisposable
{
    private static readonly byte[] Terminate = [(byte)'X', 0, 0, 0, 4];

    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly TcpClient _server = new();
    private readonly string _host;
    private readonly int _port;

    public HeldSessionProxy(string connectionString)
    {
        NpgsqlConnectionStringBuilder target = new(connectionString);
        (_host, _port) = (target.Host!, target.Port);
        _listener.Start();
        ConnectionString = new NpgsqlConnectionStringBuilder(connectionString) { Host = "127.0.0.1", Port = ((IPEndPoint)_listener.LocalEndpoint).Port, ApplicationName = SessionName, SslMode = SslMode.Disable, GssEncryptionMode = GssEncryptionMode.Disable }.ConnectionString;
        ClientGone = RelayAsync();
    }

    public string ConnectionString { get; }

    /// <summary>The application name of the session on the server.</summary>
    public string SessionName { get; } = "held-" + Guid.NewGuid().ToString("N");

    /// <summary>Ends when the client has closed its connection.</summary>
    public Task ClientGone { get; }

    private async Task RelayAsync()
    {
        using TcpClient client = await _listener.AcceptTcpClientAsync();
        await _server.ConnectAsync(_host, _port);
        NetworkStream fromClient = client.GetStream();
        NetworkStream fromServer = _server.GetStream();
        _ = fromServer.CopyToAsync(fromClient).ContinueWith(copy => copy.Exception, TaskScheduler.Default);
        byte[] request = new byte[65536];
        int length;
        while ((length = await fromClient.ReadAsync(request)) > 0)
        {
            int passed = request.AsSpan(0, length).EndsWith(Terminate) ? length - Terminate.Length : length;
            await fromServer.WriteAsync(request.AsMemory(0, passed));
        }
    }

    public async ValueTask DisposeAsync()
    {
        _listener.Stop();
        await ClientGone.ContinueWith(relay => relay.Exception, TaskScheduler.Default);
        _server.Dispose();
        _listener.Dispose();
    }
}

/// <summary>A copy of the shipped query files in a folder of its own, for a test that adds or changes one; removed on dispose.</summary>
internal sealed class QueryFolder : IDisposable
{
    /// <summary>File names a run reads before and after every shipped query. No such invariants exist; the parts keep the names out of the check on cited IDs.</summary>
    public const string First = "I-" + "00.sql";
    public const string Last = "I-" + "99.sql";

    public QueryFolder(bool empty = false)
    {
        Directory.CreateDirectory(FullPath);
        foreach (string file in empty ? [] : Directory.GetFiles(InvariantQueries.Directory, "*.sql"))
        {
            File.Copy(file, Path.Combine(FullPath, Path.GetFileName(file)));
        }
    }

    public string FullPath { get; } = Path.Combine(Path.GetTempPath(), "themis-invariants-" + Guid.NewGuid().ToString("N"));

    public QueryFolder With(string name, string sql)
    {
        File.WriteAllText(Path.Combine(FullPath, name), sql);
        return this;
    }

    public void Dispose() => Directory.Delete(FullPath, recursive: true);
}
