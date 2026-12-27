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

    /// <summary>Nothing is stored: no connection, a wrong role, no or unreadable query files, a query error, a timeout, or the result refused.</summary>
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

    /// <summary>One run with explicit configuration, query folder and writers; the tests call it in process.</summary>
    public static async Task<int> RunAsync(string? connectionString, string? timeoutSeconds, string queryFolder, TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(output);
        ArgumentNullException.ThrowIfNull(error);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            await error.WriteLineAsync($"No connection string: set the environment variable {ConnectionVariable}; it names the role {InvariantRunner.RequiredRole}.");
            return CouldNotRun;
        }

        int seconds = DefaultTimeoutSeconds;
        if (!string.IsNullOrWhiteSpace(timeoutSeconds)
            && (!int.TryParse(timeoutSeconds, NumberStyles.None, CultureInfo.InvariantCulture, out seconds) || seconds is < 1 or > MaxTimeoutSeconds))
        {
            await error.WriteLineAsync($"{TimeoutVariable} is '{timeoutSeconds}'; it is a whole number of seconds from 1 to {MaxTimeoutSeconds}.");
            return CouldNotRun;
        }

        List<Finding> findings = [];
        try
        {
            QuerySet queries = await QuerySet.LoadAsync(queryFolder, cancellationToken);
            await using NpgsqlConnection connection = new(connectionString);
            await connection.OpenAsync(cancellationToken);
            InvariantRunner runner = new(connection, seconds);
            await runner.RequireRoleAsync(cancellationToken);
            DateTimeOffset startedAt = await runner.CheckAsync(queries, findings, cancellationToken);
            Guid run = await runner.StoreAsync(startedAt, Version, queries.Hash, findings, cancellationToken);
            await WriteAsync(output, findings);
            await output.WriteLineAsync($"Invariant check run {run}: {queries.Files.Count} queries, {findings.Count} findings.");
            return findings.Count == 0 ? Clean : Findings;
        }
#pragma warning disable CA1031 // The exit code is the program's answer to operations: whatever stops the run is 2 (P14-6), never an unhandled exception.
        catch (Exception exception)
#pragma warning restore CA1031
        {
            await error.WriteLineAsync($"The invariant check could not run; no result is recorded. {InvariantCheckException.Describe(exception)}");
            if (findings.Count > 0)
            {
                await error.WriteLineAsync("Found before it stopped, and not recorded:");
                await WriteAsync(error, findings);
            }

            return CouldNotRun;
        }
    }

    /// <summary>The build's version with its source revision, as the SDK writes it.</summary>
    private static string Version => typeof(Program).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;

    private static async Task WriteAsync(TextWriter writer, List<Finding> findings)
    {
        foreach (Finding finding in findings)
        {
            await writer.WriteLineAsync($"{finding.InvariantId}: {finding.RowCount} violating rows, {(finding.CompanyId is { } company ? $"company {company}" : "no company")}");
        }
    }
}
