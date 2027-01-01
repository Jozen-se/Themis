using System.Globalization;
using Npgsql;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Security;

namespace Themis.Integration.Tests.Documents;

/// <summary>What the attachment tests share (milestone 3 step 4; D-89): a small file of each kind and ATTACHMENT.CREATE as a client sends it. Every file name carries the sentinel (D-66).</summary>
internal sealed class AttachmentTestData
{
    public const string Route = "/v1/kernel/attachments";
    public const string Pdf = "application/pdf";

    private readonly PipelineTestHost _host;
    private readonly CancellationToken _ct;

    public AttachmentTestData(PipelineTestHost host, CancellationToken cancellationToken)
    {
        _host = host;
        _ct = cancellationToken;
    }

    /// <summary>A content that starts as a PDF does; the text makes it differ from another.</summary>
    public static byte[] PdfBytes(string text = "certificate") => [.. "%PDF-1.7\n"u8, .. System.Text.Encoding.UTF8.GetBytes(text)];

    public static string Name(string name = "certificate") => TestPersonalData.Name(name) + ".pdf";

    /// <summary>The body of ATTACHMENT.CREATE with every required member; a test changes the ones it is about.</summary>
    public static Dictionary<string, object?> Body(byte[]? content = null, string? fileName = null, string mediaType = Pdf) => new(StringComparer.Ordinal)
    {
        ["ownerType"] = "Lot",
        ["fileName"] = fileName ?? Name(),
        ["mediaType"] = mediaType,
        ["classification"] = "Internal",
        ["content"] = Convert.ToBase64String(content ?? PdfBytes()),
    };

    public Task<CommandReply> CreateAsync(object body, string key, string? subject = null) => _host.PostAsync(Route, body, "attachment-" + key, subject: subject, cancellationToken: _ct);

    /// <summary>An unbound attachment.</summary>
    public async Task<Guid> AttachmentAsync(string key)
    {
        CommandReply reply = await CreateAsync(Body(PdfBytes(key)), key);
        Assert.True(reply.Status == 200, reply.Body);
        return reply.Json!["id"]!.GetValue<Guid>();
    }

    /// <summary>LOT.CREATE or, with a lot, LOT.UPDATE that names the attachment as the certificate.</summary>
    public Task<CommandReply> CreateLotAsync(Guid item, string number, Guid? certificate, string key) =>
        _host.PostAsync("/v1/kernel/lots", new { itemId = item, lotNumber = number, certificateAttachmentId = certificate }, "lot-" + key, cancellationToken: _ct);

    public Task<CommandReply> UpdateLotAsync(Guid lot, long version, Guid? certificate, string key) =>
        _host.PostAsync($"/v1/kernel/lots/{lot}/update", new { certificateAttachmentId = certificate }, "lot-update-" + key, ifMatch: $"\"{version.ToString(CultureInfo.InvariantCulture)}\"", cancellationToken: _ct);

    /// <summary>A row in both tables as the owner writes it, unbound, of the company or of none: no command gives an attachment a company in milestone 3 step 4.</summary>
    public static async Task<Guid> PlantAsync(PostgresFixture db, Guid? company, CancellationToken cancellationToken)
    {
        Guid id = Guid.NewGuid();
        await db.ExecuteAsMigratorAsync(InsertSql(id, company), cancellationToken);
        return id;
    }

    public static async Task<Guid> PlantAsync(NpgsqlConnection connection, Guid? company, CancellationToken cancellationToken)
    {
        Guid id = Guid.NewGuid();
        await using NpgsqlCommand command = new(InsertSql(id, company), connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
        return id;
    }

    private static string InsertSql(Guid id, Guid? company)
    {
        string companyId = company is null ? "NULL" : $"'{company}'";
        return $"INSERT INTO kernel.attachment (id, owner_type, company_id, file_name, media_type, size_bytes, sha256, storage_key, classification, created_at, created_by) " +
            $"VALUES ('{id}', 'Lot', {companyId}, '{Name("planted")}', '{Pdf}', 5, encode(sha256('%PDF-'::bytea), 'hex'), '{id}', 'Internal', now(), '{WellKnownUsers.System.Value}'); " +
            $"INSERT INTO kernel.attachment_content (attachment_id, company_id, content) VALUES ('{id}', {companyId}, '%PDF-'::bytea)";
    }
}
