using System.Globalization;
using System.Reflection;
using Npgsql;

namespace Themis.InvariantCheck;

/// <summary>
/// The invariant check program (milestone 2 step 14; D-80, RR-88, P14-1, P14-6): one run reads every query of db/invariants on one
/// snapshot, stores the run with its findings and ends. It takes no arguments. The connection string comes from the environment
/// variable <c>ConnectionStrings__InvariantCheck</c> and names the role themis_invariant; <c>InvariantCheck__StatementTimeoutSeconds</c>
/// limits each query, 1 to 86400 seconds, 1800 when it is not set. The result goes to standard output, errors to standard error.
/// Exit codes: 0 no finding, 1 findings, 2 the check could not run or its result could not be stored.
/// </summary>
public static class Program
{
    /// <summary>The run is stored and found nothing.</summary>
    public const int Clean = 0;

    /// <summary>The run is stored and found violating rows.</summary>
    public const int Findings = 1;

    /// <summary>
    /// Nothing is stored: no connection, a wrong role, another run in progress, no or unreadable query files, a query error, a timeout, or
    /// the result refused. One exception: when the connection is lost during the COMMIT of the result, nobody can know, and the error says so.
    /// </summary>
    public const int CouldNotRun = 2;

    private const string ConnectionVariable = "ConnectionStrings__InvariantCheck";
    private const string TimeoutVariable = "InvariantCheck__StatementTimeoutSeconds";
    private const int DefaultTimeoutSeconds = 1800;
    private const int MaxTimeoutSeconds = 86400;

    public static Task<int> Main() => RunAsync(
        Environment.GetEnvironmentVariable(ConnectionVariable),
        Environment.GetEnvironmentVariable(TimeoutVariable),
        Path.Combine(AppContext.BaseDirectory, "db", "invariants"),
        Console.Out,
        Console.Error,
        CancellationToken.None);

    /// <summary>
    /// One run with explicit configuration, query folder and writers; the tests call it in process. The exit code tells what is stored:
    /// output or errors that cannot be written, on a full log disk for example, never change it.
    /// </summary>
    public static async Task<int> RunAsync(string? connectionString, string? timeoutSeconds, string queryFolder, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            await TryWriteAsync(error, $"No connection string: set the environment variable {ConnectionVariable}; it names the role {InvariantRunner.RequiredRole}.");
            return CouldNotRun;
        }

        int seconds = DefaultTimeoutSeconds;
        if (!string.IsNullOrWhiteSpace(timeoutSeconds)
            && (!int.TryParse(timeoutSeconds, NumberStyles.None, CultureInfo.InvariantCulture, out seconds) || seconds is < 1 or > MaxTimeoutSeconds))
        {
            await TryWriteAsync(error, $"{TimeoutVariable} is '{timeoutSeconds}'; it is a whole number of seconds from 1 to {MaxTimeoutSeconds}.");
            return CouldNotRun;
        }

        List<Finding> findings = [];
        string? stored = null;
        try
        {
            QuerySet queries = await QuerySet.LoadAsync(queryFolder, cancellationToken);
            // Not pooled: closing the connection ends the session, and with it the lock of the run.
            await using NpgsqlConnection connection = new(new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString);
            await connection.OpenAsync(cancellationToken);
            InvariantRunner runner = new(connection, seconds);
            await runner.RequireRoleAsync(cancellationToken);
            await runner.RequireOnlyRunAsync(cancellationToken);
            DateTimeOffset startedAt = await runner.CheckAsync(queries, findings, cancellationToken);
            Guid run = await runner.StoreAsync(startedAt, Version, queries.Hash, findings, cancellationToken);
            stored = $"Invariant check run {run}: {queries.Files.Count} queries, {findings.Count} findings.";
            await runner.ReleaseAsync(cancellationToken);
        }
#pragma warning disable CA1031 // The exit code is the program's answer to operations: whatever stops the run is 2 (P14-6), never an unhandled exception.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            // Once the run is stored, an error while the connection closes changes nothing about it.
            if (stored is null)
            {
                string result = exception is InvariantCheckException { ResultMayBeStored: true } ? "it is not known whether the result is recorded" : "no result is recorded";
                await TryWriteAsync(error, $"The invariant check could not run; {result}. {InvariantCheckException.Describe(exception)}");
                if (findings.Count > 0)
                {
                    await TryWriteAsync(error, ["Found before it stopped:", .. Lines(findings)]);
                }

                return CouldNotRun;
            }
        }

        if (await TryWriteAsync(output, [.. Lines(findings), stored!]) is { } unwritten)
        {
            await TryWriteAsync(error, $"{stored} The run is stored, but the output could not be written. {unwritten}");
        }

        return findings.Count == 0 ? Clean : Findings;
    }

    /// <summary>The build's version with its source revision, as the SDK writes it.</summary>
    private static string Version => typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;

    private static IEnumerable<string> Lines(List<Finding> findings) =>
        findings.Select(finding => $"{finding.InvariantId}: {finding.RowCount} violating rows, {(finding.CompanyId is { } company ? $"company {company}" : "no company")}");

    /// <summary>Writes the lines and returns null, or the reason why they could not be written.</summary>
    private static async Task<string?> TryWriteAsync(TextWriter writer, params string[] lines)
    {
        try
        {
            foreach (string line in lines)
            {
                await writer.WriteLineAsync(line);
            }

            await writer.FlushAsync();
            return null;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            return exception.Message;
        }
    }
}
