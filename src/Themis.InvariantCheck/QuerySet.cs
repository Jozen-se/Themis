using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Npgsql;

namespace Themis.InvariantCheck;

/// <summary>What stops a run, in words for the operator (P14-6).</summary>
internal sealed class InvariantCheckException : Exception
{
    public InvariantCheckException(string message)
        : base(message)
    {
    }

    public InvariantCheckException(string message, Exception innerException)
        : base(message, innerException)
    {
    }

    public InvariantCheckException()
    {
    }

    /// <summary>True when the COMMIT of the result was sent and not confirmed: the run may be stored or not (P14-6).</summary>
    public bool ResultMayBeStored { get; init; }

    /// <summary>The reason for the log. A PostgresException's detail can quote a row, so only its state and message are given.</summary>
    public static string Describe(Exception exception) =>
        exception is PostgresException postgres ? $"PostgreSQL error {postgres.SqlState}: {postgres.MessageText}" : exception.Message;
}

/// <summary>One query file: the invariant its name gives, and its text.</summary>
internal sealed record QueryFile(string InvariantId, string Sql);

/// <summary>
/// The query files of a folder in name order, one per invariant (db/invariants), and a hash of their names and contents, stored with the
/// run so that a stored result names what was asked (P14-5). An empty folder is an error, never a clean run.
/// </summary>
internal sealed partial record QuerySet(IReadOnlyList<QueryFile> Files, string Hash)
{
    [GeneratedRegex(@"^I-[0-9]{2}\z")]
    private static partial Regex InvariantId();

    public static async Task<QuerySet> LoadAsync(string folder, CancellationToken cancellationToken)
    {
        string[] paths = [.. Directory.GetFiles(folder, "*.sql").OrderBy(Path.GetFileName, StringComparer.Ordinal)];
        if (paths.Length == 0)
        {
            throw new InvariantCheckException($"No query file in {folder}.");
        }

        List<QueryFile> files = [];
        StringBuilder manifest = new();
        foreach (string path in paths)
        {
            string id = Path.GetFileNameWithoutExtension(path);
            if (!InvariantId().IsMatch(id))
            {
                throw new InvariantCheckException($"{Path.GetFileName(path)} is not named after an invariant (I-nn.sql).");
            }

            byte[] content = await File.ReadAllBytesAsync(path, cancellationToken);
            files.Add(new QueryFile(id, Encoding.UTF8.GetString(content)));
            manifest.Append(id).Append(' ').Append(Convert.ToHexStringLower(SHA256.HashData(content))).Append('\n');
        }

        return new QuerySet(files, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(manifest.ToString()))));
    }
}
