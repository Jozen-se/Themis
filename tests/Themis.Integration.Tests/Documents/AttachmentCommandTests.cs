using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Themis.Integration.Tests.MasterData;
using Themis.Integration.Tests.Organisation;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Organisation;

namespace Themis.Integration.Tests.Documents;

/// <summary>
/// ATTACHMENT.CREATE, the three reads and the certificate of a lot through the pipeline (milestone 3 step 4; D-89, R-ATT-01): the checks with
/// their codes, the size limit in force, the fingerprint, the audit and outbox events without the file name (D-66), the download with its
/// headers, and the one-time bind by LOT.CREATE and LOT.UPDATE.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class AttachmentCommandTests : IAsyncLifetime
{
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00];

    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;
    private AttachmentTestData _attachments = null!;
    private LotTestData _lots = null!;

    public AttachmentCommandTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _db.TruncateAsync(Ct);
        _host = await PipelineTestHost.StartAsync(_db);
        _attachments = new AttachmentTestData(_host, Ct);
        _lots = new LotTestData(_host, Ct);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        await _db.TruncateAsync(CancellationToken.None);
    }

    /// <summary>S4-12: step 3 of scenario SC-19, "LOT.CREATE L1 with a certificate attachment", and change C-23.</summary>
    [Fact]
    public async Task SC_19_step_3_C_23_R_ATT_01_an_attachment_is_created_LOT_CREATE_takes_it_as_the_certificate_and_LOT_READ_and_the_attachment_reads_show_it()
    {
        Guid item = await _lots.ItemAsync("SC19-3");
        byte[] content = AttachmentTestData.PdfBytes("EN 10204 3.1");

        CommandReply created = await _attachments.CreateAsync(AttachmentTestData.Body(content), "sc19");
        Assert.True(created.Status == 200, created.Body);
        Guid attachment = created.Json!["id"]!.GetValue<Guid>();
        CommandReply lot = await _attachments.CreateLotAsync(item, "L1", attachment, "sc19");

        Assert.True(lot.Status == 200, lot.Body);
        Guid lotId = lot.Json!["id"]!.GetValue<Guid>();
        CommandReply read = await _host.GetAsync($"{LotTestData.Lots}/{lotId}", cancellationToken: Ct);
        CommandReply bound = await _host.GetAsync($"{AttachmentTestData.Route}/{attachment}", cancellationToken: Ct);
        CommandReply ofLot = await _host.GetAsync($"{AttachmentTestData.Route}?ownerType=Lot&ownerId={lotId}", cancellationToken: Ct);
        Assert.Equal(attachment, read.Json!["certificateAttachmentId"]!.GetValue<Guid>());
        Assert.Equal((200, lotId, false), (bound.Status, bound.Json!["ownerId"]!.GetValue<Guid>(), bound.Json["boundAt"] is null));
        Assert.Equal($"[{bound.Body}]", ofLot.Body);
        using HttpResponseMessage file = await DownloadAsync(attachment);
        Assert.Equal(content, await file.Content.ReadAsByteArrayAsync(Ct));
    }

    [Fact]
    public async Task R_ATT_01_D_66_D_89_CREATE_computes_size_and_sha256_trims_the_name_and_records_one_audit_event_with_a_reference_and_one_event_without_the_name()
    {
        byte[] content = AttachmentTestData.PdfBytes();
        string sha256 = Convert.ToHexStringLower(SHA256.HashData(content));
        Dictionary<string, object?> body = AttachmentTestData.Body(content, $"  {AttachmentTestData.Name()} ");
        body["classification"] = "Customer";
        body["sha256"] = sha256;

        CommandReply created = await _attachments.CreateAsync(body, "create");

        Assert.True(created.Status == 200, created.Body);
        Guid id = created.Json!["id"]!.GetValue<Guid>();
        Assert.Null(created.ETag);
        Assert.Equal(["bound_at", "classification", "company_id", "created_at", "created_by", "file_name", "id", "media_type", "owner_id", "owner_type", "sha256", "size_bytes"], created.Json.AsObject().Select(member => Snake(member.Key)).Order(StringComparer.Ordinal));
        Assert.Equal(("Lot", null, null, AttachmentTestData.Name(), "application/pdf", (long)content.Length, sha256, "Customer", null),
            (Text(created, "ownerType"), Text(created, "ownerId"), Text(created, "companyId"), Text(created, "fileName"), Text(created, "mediaType"), created.Json["sizeBytes"]!.GetValue<long>(), Text(created, "sha256"), Text(created, "classification"), Text(created, "boundAt")));
        Assert.Equal(AttachmentTestData.Name(), await PartyBodies.ReferencedAsync(_host, "ATTACHMENT.CREATE", id, "fileName", "after", Ct));
        Assert.Equal("classification,fileName,mediaType,ownerType,sha256,sizeBytes", await AuditFieldsAsync("ATTACHMENT.CREATE", id));
        JsonObject payload = (await PartyBodies.PayloadAsync(_host, "ATTACHMENT_CREATED", id, Ct)).AsObject();
        Assert.Equal(["classification", "companyId", "id", "mediaType", "ownerType", "sha256", "sizeBytes"], payload.Select(member => member.Key).Order(StringComparer.Ordinal));
        Assert.Equal(content, await _host.ScalarAsync("SELECT content FROM kernel.attachment_content WHERE attachment_id = @id AND company_id IS NULL", Ct, ("id", id)));
    }

    public static TheoryData<string, string, string> Refusals => new()
    {
        { "ownerType", "Document", "owner_type_not_supported" },
        { "ownerType", "lot", "owner_type_not_supported" },
        { "fileName", "   ", "file_name_required" },
        { "fileName", "a/b.pdf", "file_name_invalid" },
        { "fileName", "a\\b.pdf", "file_name_invalid" },
        { "fileName", "a\"b.pdf", "file_name_invalid" },
        { "fileName", "a\u0007b.pdf", "file_name_invalid" },
        { "fileName", "a\r\nb.pdf", "file_name_invalid" },
        { "fileName", new string('x', 201), "file_name_too_long" },
        { "mediaType", "text/html", "media_type_not_supported" },
        { "mediaType", "application/PDF", "media_type_not_supported" },
        { "classification", "PersonalData", "classification_not_supported" },
        { "classification", "Secret", "request_body_invalid" },
        { "content", string.Empty, "content_required" },
        { "content", "JVBERi0=x", "content_invalid" },
        { "content", "JVBERi0", "content_invalid" },
        { "content", "JVBE\u0000Ri0=", "content_invalid" },
        { "content", "SGVsbG8=", "content_media_type_mismatch" },
        { "sha256", string.Empty, "sha256_invalid" },
        { "sha256", "ABCDEF", "sha256_invalid" },
        { "sha256", "0000000000000000000000000000000000000000000000000000000000000000", "sha256_mismatch" },
    };

    [Theory]
    [MemberData(nameof(Refusals))]
    public async Task R_ATT_01_D_89_CREATE_refuses_a_wrong_member_with_400_and_its_code_without_a_rule_and_stores_nothing(string member, string value, string code)
    {
        Dictionary<string, object?> body = AttachmentTestData.Body();
        body[member] = value;

        CommandReply reply = await _attachments.CreateAsync(body, "refused");

        Assert.Equal((400, code, null), (reply.Status, reply.Code, reply.RuleId));
        Assert.Equal((0L, 0L, 0L), (await _host.CountAsync("kernel.attachment", Ct), await _host.CountAsync("kernel.attachment_content", Ct), await _host.CountAsync("kernel.idempotency_record", Ct)));
    }

    [Theory]
    [InlineData("{\"content\": 5}")]
    [InlineData("{\"content\": [\"JVBERi0=\"]}")]
    [InlineData("{\"content\": \"\\ud800\"}")]
    [InlineData("{\"content\": \"JVBERi0=\", \"Content\": \"JVBERi0=\"}")]
    [InlineData("{\"fileName\": \"a\\u0000b\", \"content\": \"JVBERi0=\"}")]
    public async Task D_77_D_89_only_the_text_of_the_content_member_is_left_out_of_the_scan_and_any_other_unreadable_body_is_still_400(string body)
    {
        CommandReply reply = await _attachments.CreateAsync(body, "unreadable");

        Assert.Equal((400, "request_body_invalid"), (reply.Status, reply.Code));
    }

    [Theory]
    [InlineData("image/png", "iVBORw0KGgo=", true)]
    [InlineData("image/png", "iVBORw0KGg==", false)]
    [InlineData("image/jpeg", "/9j/4A==", true)]
    [InlineData("image/jpeg", "/9g=", false)]
    [InlineData("image/tiff", "SUkqAA==", true)]
    [InlineData("image/tiff", "TU0AKg==", true)]
    [InlineData("image/tiff", "SUkAKg==", false)]
    [InlineData("application/pdf", "JVBERi0=", true)]
    [InlineData("application/pdf", "JVBERg==", false)]
    public async Task R_ATT_01_the_first_bytes_of_the_content_fit_the_media_type(string mediaType, string content, bool accepted)
    {
        Dictionary<string, object?> body = AttachmentTestData.Body(mediaType: mediaType);
        body["content"] = content;

        CommandReply reply = await _attachments.CreateAsync(body, "signature");

        Assert.Equal(accepted ? (200, null) : (400, "content_media_type_mismatch"), (reply.Status, reply.Code));
    }

    [Fact]
    public async Task R_API_04_D_89_the_same_bytes_written_another_way_replay_the_command_and_other_bytes_under_the_key_are_refused()
    {
        Dictionary<string, object?> body = AttachmentTestData.Body();
        CommandReply first = await _attachments.CreateAsync(body, "fingerprint");
        body["content"] = ((string)body["content"]!).Insert(8, " \r\n");
        CommandReply same = await _attachments.CreateAsync(body, "fingerprint");
        CommandReply other = await _attachments.CreateAsync(AttachmentTestData.Body(AttachmentTestData.PdfBytes("other")), "fingerprint");

        Assert.True(first.Status == 200, first.Body);
        Assert.Equal((200, true, first.Body), (same.Status, same.Replayed, same.Body));
        Assert.Equal((422, "R-API-04"), (other.Status, other.RuleId));
        Assert.Equal(1L, await _host.CountAsync("kernel.attachment", Ct));
    }

    [Fact]
    public async Task R_ATT_01_R_SET_01_the_content_holds_at_most_the_setting_times_2_20_bytes_and_a_refusal_is_the_stored_answer_of_its_key()
    {
        Assert.Equal(200, (await SetLimitAsync(1, version: 0)).Status);
        byte[] largest = new byte[1_048_576];
        AttachmentTestData.PdfBytes().CopyTo(largest, 0);
        byte[] tooLarge = [.. largest, 0];

        CommandReply fits = await _attachments.CreateAsync(AttachmentTestData.Body(largest), "fits");
        CommandReply refused = await _attachments.CreateAsync(AttachmentTestData.Body(tooLarge), "too-large");
        Assert.Equal(200, (await SetLimitAsync(2, version: 1)).Status);
        CommandReply replayed = await _attachments.CreateAsync(AttachmentTestData.Body(tooLarge), "too-large");
        CommandReply newKey = await _attachments.CreateAsync(AttachmentTestData.Body(tooLarge), "too-large-2");

        Assert.Equal((200, 200), (fits.Status, newKey.Status));
        Assert.Equal((400, "content_too_large", null), (refused.Status, refused.Code, refused.RuleId));
        Assert.Equal((400, "content_too_large", true), (replayed.Status, replayed.Code, replayed.Replayed));
        Assert.Equal(1_048_576L, fits.Json!["sizeBytes"]!.GetValue<long>());
    }

    [Fact]
    public async Task D_47_D_89_the_content_is_sent_as_a_download_with_its_media_type_and_both_forms_of_its_name_and_is_never_cached_or_guessed_at()
    {
        string name = $"Intyg å {TestPersonalData.Sentinel}.png";
        Guid id = (await _attachments.CreateAsync(AttachmentTestData.Body(Png, name, "image/png"), "headers")).Json!["id"]!.GetValue<Guid>();

        using HttpResponseMessage response = await DownloadAsync(id);

        Assert.Equal(200, (int)response.StatusCode);
        Assert.Equal(Png, await response.Content.ReadAsByteArrayAsync(Ct));
        HttpContentHeaders headers = response.Content.Headers;
        Assert.Equal(("image/png", (long?)Png.Length), (headers.ContentType!.ToString(), headers.ContentLength));
        Assert.Equal($"attachment; filename=\"Intyg _ {TestPersonalData.Sentinel}.png\"; filename*=UTF-8''Intyg%20%C3%A5%20{TestPersonalData.Sentinel}.png", Assert.Single(headers.GetValues("Content-Disposition")));
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal("no-store", response.Headers.CacheControl!.ToString());
        Assert.Null(response.Headers.ETag);
    }

    [Fact]
    public async Task R_ATT_01_a_stored_content_that_no_longer_has_its_sha256_is_a_500_without_a_code_and_a_log_line_that_names_the_attachment_and_not_the_file()
    {
        Guid id = await _attachments.AttachmentAsync("damaged");
        // Only a superuser can do this, with the triggers off.
        await _db.CleanupAsync($"UPDATE kernel.attachment_content SET content = content || 'x'::bytea WHERE attachment_id = '{id}'", Ct);

        CommandReply reply = await _host.GetAsync($"{AttachmentTestData.Route}/{id}/content", cancellationToken: Ct);

        Assert.Equal((500, null), (reply.Status, reply.Code));
        Assert.Contains(_host.Logs.Lines, line => line.Message.Contains(id.ToString(), StringComparison.Ordinal) && line.Message.Contains("sha256", StringComparison.Ordinal));
        Assert.DoesNotContain(_host.Logs.Lines, line => line.Message.Contains(TestPersonalData.Sentinel, StringComparison.Ordinal));
    }

    [Fact]
    public async Task D_89_the_reads_answer_404_for_an_unknown_id_and_the_list_needs_an_owner_type_and_an_owner()
    {
        CommandReply one = await _host.GetAsync($"{AttachmentTestData.Route}/{Guid.NewGuid()}", cancellationToken: Ct);
        CommandReply content = await _host.GetAsync($"{AttachmentTestData.Route}/{Guid.NewGuid()}/content", cancellationToken: Ct);
        CommandReply noType = await _host.GetAsync($"{AttachmentTestData.Route}?ownerId={Guid.NewGuid()}", cancellationToken: Ct);
        CommandReply otherType = await _host.GetAsync($"{AttachmentTestData.Route}?ownerType=Item&ownerId={Guid.NewGuid()}", cancellationToken: Ct);
        CommandReply noOwner = await _host.GetAsync($"{AttachmentTestData.Route}?ownerType=Lot", cancellationToken: Ct);
        CommandReply none = await _host.GetAsync($"{AttachmentTestData.Route}?ownerType=Lot&ownerId={Guid.NewGuid()}", cancellationToken: Ct);

        Assert.All([one, content], reply => Assert.Equal((404, "attachment_not_found", "application/problem+json"), (reply.Status, reply.Code, reply.MediaType)));
        Assert.Equal((400, "owner_type_required"), (noType.Status, noType.Code));
        Assert.Equal((400, "owner_type_not_supported"), (otherType.Status, otherType.Code));
        Assert.Equal((400, "owner_id_required"), (noOwner.Status, noOwner.Code));
        Assert.Equal((200, "[]"), (none.Status, none.Body));
    }

    [Fact]
    public async Task R_SEC_01_D_89_a_user_without_the_permissions_is_refused_the_command_and_every_read()
    {
        Guid id = await _attachments.AttachmentAsync("permission");
        string clerk = TestUsers.ClerkSubject;

        CommandReply[] refused =
        [
            await _attachments.CreateAsync(AttachmentTestData.Body(), "clerk", clerk),
            await _host.GetAsync($"{AttachmentTestData.Route}/{id}", clerk, cancellationToken: Ct),
            await _host.GetAsync($"{AttachmentTestData.Route}?ownerType=Lot&ownerId={id}", clerk, cancellationToken: Ct),
            await _host.GetAsync($"{AttachmentTestData.Route}/{id}/content", clerk, cancellationToken: Ct),
        ];

        Assert.All(refused, reply => Assert.Equal((403, "R-SEC-01"), (reply.Status, reply.RuleId)));
    }

    [Fact]
    public async Task R_SEC_01_D_79_D_89_the_reads_by_id_take_their_scope_from_the_row_so_an_attachment_of_another_company_is_refused()
    {
        // Not AccountTestData.CreateCompanyAsync, which gives the calling user a role in the new company too.
        CommandReply created = await _host.PostAsync(OrganisationBodies.Companies, OrganisationBodies.Company("ATTA", legalName: TestPersonalData.Name("Company ATTA"), organisationNumber: TestPersonalData.OrganisationNumber("556000-0021"), vatNumber: null), "company-atta", cancellationToken: Ct);
        Assert.True(created.Status == 200, created.Body);
        Guid company = created.Json!["id"]!.GetValue<Guid>();
        Guid own = await AttachmentTestData.PlantAsync(_db, Milestone1OrganisationFixture.CompanyId, Ct);
        Guid other = await AttachmentTestData.PlantAsync(_db, company, Ct);

        foreach (string content in new[] { string.Empty, "/content" })
        {
            using HttpResponseMessage allowed = await SendAsync($"{AttachmentTestData.Route}/{own}{content}");
            CommandReply refused = await _host.GetAsync($"{AttachmentTestData.Route}/{other}{content}", cancellationToken: Ct);
            Assert.Equal((200, 403), ((int)allowed.StatusCode, refused.Status));
        }
    }

    [Fact]
    public async Task R_ATT_01_C_23_LOT_UPDATE_binds_moves_and_clears_the_certificate_restating_it_writes_no_bind_and_every_bound_attachment_stays_readable()
    {
        Guid item = await _lots.ItemAsync("CERT-A");
        Guid lot = await _lots.LotAsync(item, "L-1");
        Guid first = await _attachments.AttachmentAsync("cert-1");
        Guid second = await _attachments.AttachmentAsync("cert-2");

        CommandReply bound = await _attachments.UpdateLotAsync(lot, 1, first, "1");
        CommandReply restated = await _attachments.UpdateLotAsync(lot, 2, first, "2");
        CommandReply moved = await _attachments.UpdateLotAsync(lot, 3, second, "3");
        CommandReply cleared = await _attachments.UpdateLotAsync(lot, 4, null, "4");
        CommandReply back = await _attachments.UpdateLotAsync(lot, 5, first, "5");

        Assert.All([bound, restated, moved, cleared, back], reply => Assert.True(reply.Status == 200, reply.Body));
        Assert.Equal([first, first, second, null, first], new[] { bound, restated, moved, cleared, back }.Select(reply => reply.Json!["certificateAttachmentId"]?.GetValue<Guid>()));
        foreach (Guid attachment in new[] { first, second })
        {
            Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE event_type = 'ATTACHMENT_BOUND' AND aggregate_id = @id AND company_id IS NULL", Ct, ("id", attachment)));
            Assert.Equal($"LOT.UPDATE ||{lot}", await _host.ScalarAsync("SELECT string_agg(command_name || ' ' || coalesce(changes -> 'ownerId' ->> 'before', '') || '||' || (changes -> 'ownerId' ->> 'after'), ',') FROM kernel.audit_event WHERE entity_type = 'Attachment' AND entity_id = @id AND command_name LIKE 'LOT.%'", Ct, ("id", attachment)));
        }

        Assert.Equal($$"""{"id":"{{first}}","ownerId":"{{lot}}","ownerType":"Lot"}""", Sorted(await PartyBodies.PayloadAsync(_host, "ATTACHMENT_BOUND", first, Ct)));
        CommandReply list = await _host.GetAsync($"{AttachmentTestData.Route}?ownerType=Lot&ownerId={lot}", cancellationToken: Ct);
        Assert.Equal([first, second], list.Json!.AsArray().Select(row => row!["id"]!.GetValue<Guid>()));
        // The lot's own audit event names the certificate before and after, and its events carry it.
        Assert.Equal($"|{first},{first}|{second},{second}|,|{first}", await _host.ScalarAsync("SELECT string_agg(coalesce(changes -> 'certificateAttachmentId' ->> 'before', '') || '|' || coalesce(changes -> 'certificateAttachmentId' ->> 'after', ''), ',' ORDER BY (changes -> 'version' ->> 'after')::int) FROM kernel.audit_event WHERE entity_type = 'Lot' AND entity_id = @id AND changes ? 'certificateAttachmentId'", Ct, ("id", lot)));
        Assert.Equal($"{first},{first},{second},,{first}", await _host.ScalarAsync("SELECT string_agg(coalesce(payload ->> 'certificateAttachmentId', ''), ',' ORDER BY (payload ->> 'version')::int) FROM kernel.outbox_event WHERE event_type = 'LOT_UPDATED' AND aggregate_id = @id", Ct, ("id", lot)));
    }

    [Fact]
    public async Task R_ATT_01_D_89_an_attachment_of_one_lot_is_422_for_another_lot_and_an_unknown_one_400_and_neither_command_leaves_a_trace_on_the_lot()
    {
        Guid item = await _lots.ItemAsync("CERT-B");
        Guid attachment = await _attachments.AttachmentAsync("cert-b");
        CommandReply owner = await _attachments.CreateLotAsync(item, "L-1", attachment, "b1");
        Guid lot = await _lots.LotAsync(item, "L-2");
        long events = await _host.CountAsync("kernel.outbox_event", Ct);

        CommandReply createBound = await _attachments.CreateLotAsync(item, "L-3", attachment, "b3");
        CommandReply updateBound = await _attachments.UpdateLotAsync(lot, 1, attachment, "b2");
        CommandReply createUnknown = await _attachments.CreateLotAsync(item, "L-4", Guid.NewGuid(), "b4");
        CommandReply updateUnknown = await _attachments.UpdateLotAsync(lot, 1, Guid.NewGuid(), "b5");

        Assert.Equal(200, owner.Status);
        Assert.All([createBound, updateBound], reply => Assert.Equal((422, "R-ATT-01", "certificate_attachment_bound"), (reply.Status, reply.RuleId, reply.Code)));
        Assert.All([createUnknown, updateUnknown], reply => Assert.Equal((400, null, "certificate_attachment_unknown"), (reply.Status, reply.RuleId, reply.Code)));
        Assert.Equal((2L, events), (await _host.CountAsync("kernel.lot", Ct), await _host.CountAsync("kernel.outbox_event", Ct)));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT version FROM kernel.lot WHERE id = @id", Ct, ("id", lot)));
    }

    /// <summary>No row of another owner type can exist yet (ck_attachment_owner_type), so a stand-in for the contract gives one.</summary>
    [Fact]
    public async Task D_89_an_attachment_of_another_owner_type_is_no_certificate_of_a_lot()
    {
        Guid item = await _lots.ItemAsync("CERT-C");
        await using PipelineTestHost host = await PipelineTestHost.StartAsync(_db, configure: services => services.AddSingleton<IAttachmentBinding, ItemAttachments>());

        CommandReply reply = await new AttachmentTestData(host, Ct).CreateLotAsync(item, "L-1", Guid.NewGuid(), "c1");

        Assert.Equal((400, "certificate_attachment_unknown"), (reply.Status, reply.Code));
    }

    private sealed class ItemAttachments : IAttachmentBinding
    {
        public Task<AttachmentReference?> FindAsync(IUnitOfWork unitOfWork, Guid id, CancellationToken cancellationToken) => Task.FromResult<AttachmentReference?>(new(id, "Item", null));

        public Task<bool> BindAsync(ICommandContext context, AttachmentReference attachment, Guid ownerId, CancellationToken cancellationToken) => throw new InvalidOperationException("Never bound.");
    }

    private Task<HttpResponseMessage> DownloadAsync(Guid id) => SendAsync($"{AttachmentTestData.Route}/{id}/content");

    private async Task<HttpResponseMessage> SendAsync(string path)
    {
        using HttpRequestMessage request = new(HttpMethod.Get, path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", PipelineTestHost.TokenFor(TestUsers.OrganisationAdministratorSubject));
        return await _host.Client.SendAsync(request, Ct);
    }

    private Task<CommandReply> SetLimitAsync(int megabytes, int version) =>
        _host.PostAsync("/v1/kernel/settings/set", new { key = "attachment.max_size_mb", level = "Installation", value = megabytes.ToString(System.Globalization.CultureInfo.InvariantCulture) }, $"limit-{megabytes}", ifMatch: $"\"{version}\"", cancellationToken: Ct);

    private async Task<string?> AuditFieldsAsync(string command, Guid id) =>
        (string?)await _host.ScalarAsync("SELECT string_agg(k, ',' ORDER BY k COLLATE \"C\") FROM kernel.audit_event a CROSS JOIN LATERAL jsonb_object_keys(a.changes) k WHERE a.command_name = @command AND a.entity_type = 'Attachment' AND a.entity_id = @id", Ct, ("command", command), ("id", id));

    private static string Sorted(JsonNode payload) => new JsonObject(payload.AsObject().OrderBy(member => member.Key, StringComparer.Ordinal).Select(member => KeyValuePair.Create(member.Key, member.Value?.DeepClone()))).ToJsonString();

    private static string Snake(string name) => string.Concat(name.Select(character => char.IsUpper(character) ? "_" + char.ToLowerInvariant(character) : character.ToString()));

    private static string? Text(CommandReply reply, string member) => reply.Json![member]?.GetValue<string>();
}
