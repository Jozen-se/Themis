using System.Data.Common;
using System.Globalization;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Documents;

/// <summary>Raw SQL on the command's unit of work as themis_kernel (R-DB-01) for the links between document lines (Phase 0 Specification, DocumentLink; D-90). A link is inserted and read; nothing changes or deletes one.</summary>
internal static class DocumentLinkStore
{
    public const string LinkEntity = "DocumentLink";

    /// <summary>The documents of those of the lines that exist in the company.</summary>
    public static async Task<IReadOnlyDictionary<Guid, Guid>> DocumentsOfLinesAsync(IUnitOfWork unitOfWork, Guid companyId, Guid[] lineIds, CancellationToken cancellationToken) =>
        (await unitOfWork.QueryAsync(DatabaseRole.Kernel, "SELECT id, document_id FROM kernel.document_line WHERE company_id = @company AND id = ANY(@ids)",
            new Dictionary<string, object?> { ["company"] = companyId, ["ids"] = lineIds }, reader => (Line: reader.GetGuid(0), Document: reader.GetGuid(1)), cancellationToken)).ToDictionary(line => line.Line, line => line.Document);

    public static Task InsertAsync(IUnitOfWork unitOfWork, ModuleDocumentLink link, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            """
            INSERT INTO kernel.document_link (id, company_id, from_line_id, to_line_id, link_type, quantity_base, amount, created_at, created_by, updated_at, updated_by, version)
            VALUES (@id, @company, @from, @to, @type, @quantity, CAST(@amount AS numeric), @now, @by, @now, @by, 1)
            """,
            new Dictionary<string, object?> { ["id"] = link.Id, ["company"] = link.CompanyId, ["from"] = link.FromLineId, ["to"] = link.ToLineId, ["type"] = link.LinkType.ToString(), ["quantity"] = link.QuantityBase, ["amount"] = link.Amount, ["now"] = now, ["by"] = by.Value },
            cancellationToken);

    /// <summary>The links from or to a line of the document, in id order.</summary>
    public static Task<IReadOnlyList<ModuleDocumentLink>> OfDocumentAsync(IUnitOfWork unitOfWork, Guid documentId, CancellationToken cancellationToken) =>
        unitOfWork.QueryAsync(DatabaseRole.Kernel,
            """
            SELECT k.id, k.company_id, f.document_id, k.from_line_id, t.document_id, k.to_line_id, k.link_type, k.quantity_base, k.amount
            FROM kernel.document_link k
            JOIN kernel.document_line f ON f.id = k.from_line_id
            JOIN kernel.document_line t ON t.id = k.to_line_id
            WHERE k.from_line_id IN (SELECT id FROM kernel.document_line WHERE document_id = @document)
               OR k.to_line_id IN (SELECT id FROM kernel.document_line WHERE document_id = @document)
            ORDER BY k.id
            """,
            new Dictionary<string, object?> { ["document"] = documentId },
            ReadLink,
            cancellationToken);

    /// <summary>The links from a line of the document, in id order, with the type and the status of the document each leads to (D-91, S6-4).</summary>
    public static Task<IReadOnlyList<ModuleSourceLink>> FromDocumentAsync(IUnitOfWork unitOfWork, Guid documentId, CancellationToken cancellationToken) =>
        unitOfWork.QueryAsync(DatabaseRole.Kernel,
            """
            SELECT k.id, k.company_id, f.document_id, k.from_line_id, t.document_id, k.to_line_id, k.link_type, k.quantity_base, k.amount, d.document_type, d.status
            FROM kernel.document_line f
            JOIN kernel.document_link k ON k.from_line_id = f.id
            JOIN kernel.document_line t ON t.id = k.to_line_id
            JOIN kernel.document d ON d.id = t.document_id
            WHERE f.document_id = @document
            ORDER BY k.id
            """,
            new Dictionary<string, object?> { ["document"] = documentId },
            reader => new ModuleSourceLink(ReadLink(reader), reader.GetString(9), DocumentStatusCode.From(reader.GetString(10))),
            cancellationToken);

    /// <summary>R-AUD-01: a link has an audit event of its own and no outbox event; the event of the command's document tells what happened.</summary>
    public static IReadOnlyDictionary<string, FieldChange> Changes(ModuleDocumentLink link)
    {
        Dictionary<string, FieldChange> changes = new(StringComparer.Ordinal);
        DocumentAudit.Add(changes, "companyId", null, link.CompanyId.ToString());
        DocumentAudit.Add(changes, "fromLineId", null, link.FromLineId.ToString());
        DocumentAudit.Add(changes, "toLineId", null, link.ToLineId.ToString());
        DocumentAudit.Add(changes, "linkType", null, link.LinkType.ToString());
        DocumentAudit.Add(changes, "quantityBase", null, link.QuantityBase.ToString(CultureInfo.InvariantCulture));
        DocumentAudit.Add(changes, "amount", null, link.Amount?.ToString(CultureInfo.InvariantCulture));
        DocumentAudit.Add(changes, "version", null, "1");
        return changes;
    }

    private static ModuleDocumentLink ReadLink(DbDataReader reader) =>
        new(reader.GetGuid(0), reader.GetGuid(1), reader.GetGuid(2), reader.GetGuid(3), reader.GetGuid(4), reader.GetGuid(5), Enum.Parse<DocumentLinkType>(reader.GetString(6)),
            DecimalRounding.Trim(reader.GetDecimal(7)), reader.IsDBNull(8) ? null : DecimalRounding.Trim(reader.GetDecimal(8)));
}
