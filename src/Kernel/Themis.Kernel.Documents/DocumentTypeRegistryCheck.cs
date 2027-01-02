using System.Data.Common;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Persistence;

namespace Themis.Kernel.Documents;

/// <summary>What the comparison of the host's document types with the registry found: whether the database answered, and what the registry lacks or holds differently.</summary>
internal sealed record DocumentTypeRegistryResult(bool Reached, IReadOnlyList<string> Differences, Exception? Failure = null)
{
    public bool Agrees => Reached && Differences.Count == 0;
}

/// <summary>
/// Compares the document types this host declares, the kernel's and its modules', with the registry Themis.Migrator writes (D-40, C-17,
/// P31-6), so that a host deployed before its migrator ran says so instead of refusing every command on the new type. Rows the
/// registry has beyond the catalogue are accepted: a host of the version before still starts. The registry holds no company's rows,
/// so the read-only transaction needs no company context (D-79).
/// </summary>
internal sealed class DocumentTypeRegistryCheck
{
    private readonly DocumentTypeCatalogue _catalogue;
    private readonly IUnitOfWorkFactory _factory;

    public DocumentTypeRegistryCheck(DocumentTypeCatalogue catalogue, IUnitOfWorkFactory factory)
    {
        _catalogue = catalogue;
        _factory = factory;
    }

    public async Task<DocumentTypeRegistryResult> CompareAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using IKernelUnitOfWork unitOfWork = await _factory.BeginReadOnlyAsync(cancellationToken);
            HashSet<string> rows = new(StringComparer.Ordinal);
            foreach (string sql in Queries)
            {
                rows.UnionWith(await unitOfWork.QueryAsync(DatabaseRole.Kernel, sql, null, reader => reader.GetString(0), cancellationToken));
            }

            return new DocumentTypeRegistryResult(Reached: true, [.. _catalogue.All.SelectMany(Rows).Where(row => !rows.Contains(row))]);
        }
        catch (DbException exception) when (exception.SqlState is { } sqlState && !IsUnavailable(sqlState))
        {
            // The database answers but holds no registry this host can read: no schema or role yet, or one from before the statuses.
            return new DocumentTypeRegistryResult(Reached: true, [$"the registry cannot be read ({exception.Message})"], exception);
        }
        catch (DbException exception)
        {
            return new DocumentTypeRegistryResult(Reached: false, [], exception);
        }
    }

    /// <summary>One text per registry row; <see cref="Rows"/> writes the catalogue's in the same form.</summary>
    private static readonly string[] Queries =
    [
        "SELECT 'type ' || code || ' (' || number_assigned || ', gapless ' || gapless || ', inventory ' || posts_inventory || ', general ledger ' || posts_general_ledger || ', party role ' || coalesce(party_role, 'none') || ', movements ' || coalesce(nullif(array_to_string(movement_types, ' '), ''), 'none') || ')' FROM kernel.document_type",
        "SELECT 'status ' || document_type || ' ' || status || CASE WHEN open THEN ' (open)' ELSE '' END FROM kernel.document_type_status",
        "SELECT 'transition ' || document_type || ' ' || command || ' from ' || coalesce(from_status, 'no status') || ' to ' || to_status || ' (' || event_name || ')' FROM kernel.document_transition",
    ];

    private static IEnumerable<string> Rows(DocumentTypeDefinition type) =>
    [
        $"type {type.Code} ({type.NumberAssigned}, gapless {Text(type.Gapless)}, inventory {Text(type.PostsInventory)}, general ledger {Text(type.PostsGeneralLedger)}, party role {type.PartyRole ?? "none"}, movements {(type.MovementTypes.Count == 0 ? "none" : string.Join(' ', type.MovementTypes))})",
        .. type.Statuses.Select(status => $"status {type.Code} {status}{(type.OpenStatuses.Contains(status) ? " (open)" : string.Empty)}"),
        .. type.Transitions.Select(transition => $"transition {type.Code} {transition.Command} from {transition.From?.Value ?? "no status"} to {transition.To} ({transition.EventName})"),
    ];

    private static string Text(bool value) => value ? "true" : "false";

    /// <summary>Connection, resource, shutdown and login failures, and a database that does not exist: the database does not answer, as when the socket is closed.</summary>
    private static bool IsUnavailable(string sqlState) => sqlState.Length >= 2 && sqlState[..2] is "08" or "28" or "3D" or "53" or "57" or "58";
}
