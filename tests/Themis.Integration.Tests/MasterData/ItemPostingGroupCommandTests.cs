using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.MasterData;

namespace Themis.Integration.Tests.MasterData;

/// <summary>
/// ITEM_POSTING_GROUP.CREATE, UPDATE and the group reads end to end through the pipeline (milestone 2 step 5 brief, item 2;
/// P5-4, P5-7, D-71): the code is unique in the installation (R-MD-05, 422 also under a race, RR-45), fixed from creation
/// (400 item_posting_group_code_fixed), the name holds at most 200 characters, UPDATE changes the name on the current
/// version (R-API-02), and a new group with no rules is accepted because no item uses it yet (no R-PP-05 guard, P5-4).
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class ItemPostingGroupCommandTests : IAsyncLifetime
{
    private const string Groups = "/v1/kernel/item-posting-groups";

    /// <summary>Every group these tests create starts with this prefix, so the cleanup removes exactly them.</summary>
    private const string Prefix = "IPGT-";

    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;

    public ItemPostingGroupCommandTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _db.TruncateAsync(Ct);
        _host = await PipelineTestHost.StartAsync(_db);
    }

    public async ValueTask DisposeAsync()
    {
        _host.ItemCreateSeam.AfterDuplicateCheck = null;
        await _db.TruncateAsync(CancellationToken.None);
        // Item posting groups are not part of the shared truncate; the groups these tests created go through the cleanup seam (D-60).
        await _db.CleanupAsync($"DELETE FROM kernel.item_posting_group WHERE code LIKE '{Prefix}%'", CancellationToken.None);
        await _host.DisposeAsync();
    }

    private static string Update(Guid id) => $"{Groups}/{id}/update";

    private async Task<long> GroupCountAsync(string code) =>
        (long)(await _host.ScalarAsync("SELECT count(*) FROM kernel.item_posting_group WHERE code = @code", Ct, ("code", code)))!;

    private async Task<Guid> CreateGroupAsync(string code, string name = "Test group")
    {
        CommandReply reply = await _host.PostAsync(Groups, new { code, name }, "ipg-create-" + code, cancellationToken: Ct);
        Assert.True(reply.Status == 200, reply.Body);
        return reply.Json!["id"]!.GetValue<Guid>();
    }

    [Fact]
    public async Task R_MD_05_P5_7_a_duplicate_group_code_is_422_item_posting_group_duplicate_and_the_rejection_is_the_key_result()
    {
        CommandReply first = await _host.PostAsync(Groups, new { code = Prefix + "DUP", name = "First" }, "ipg-dup-1", cancellationToken: Ct);
        CommandReply duplicate = await _host.PostAsync(Groups, new { code = Prefix + "DUP", name = "Second" }, "ipg-dup-2", cancellationToken: Ct);
        CommandReply replay = await _host.PostAsync(Groups, new { code = Prefix + "DUP", name = "Second" }, "ipg-dup-2", cancellationToken: Ct);
        CommandReply fixtureDuplicate = await _host.PostAsync(Groups, new { code = Milestone1MasterDataFixture.TradeGoodsCode, name = "Again" }, "ipg-dup-fixture", cancellationToken: Ct);

        Assert.True(first.Status == 200, first.Body);
        Assert.Equal(422, duplicate.Status);
        Assert.Equal("application/problem+json", duplicate.MediaType);
        Assert.Equal(("R-MD-05", "item_posting_group_duplicate"), (duplicate.RuleId, duplicate.Code));
        Assert.Equal(1L, await GroupCountAsync(Prefix + "DUP"));
        Assert.Equal("First", await _host.ScalarAsync("SELECT name FROM kernel.item_posting_group WHERE code = @code", Ct, ("code", Prefix + "DUP")));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE event_type = 'ITEM_POSTING_GROUP_CREATED'", Ct));
        // R-API-03: the rejection is the key's result.
        Assert.Equal(422, replay.Status);
        Assert.True(replay.Replayed);
        Assert.Equal("item_posting_group_duplicate", replay.Code);
        Assert.Equal(422, fixtureDuplicate.Status);
        Assert.Equal(("R-MD-05", "item_posting_group_duplicate"), (fixtureDuplicate.RuleId, fixtureDuplicate.Code));
    }

    [Fact]
    public async Task R_MD_05_RR_45_P5_7_two_creates_racing_past_the_duplicate_check_end_with_one_group_and_the_loser_answers_422_not_500()
    {
        string code = Prefix + "RACE";
        TaskCompletionSource paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int holds = 0;
        // ITEM_POSTING_GROUP.CREATE calls the item create seam after its duplicate pre-check with the group code.
        _host.ItemCreateSeam.AfterDuplicateCheck = async (value, cancellationToken) =>
        {
            if (value.Value == code && Interlocked.Exchange(ref holds, 1) == 0)
            {
                paused.TrySetResult();
                await release.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken);
            }
        };

        Task<CommandReply> loser = _host.PostAsync(Groups, new { code, name = "Loser" }, "ipg-race-loser", cancellationToken: Ct);
        await paused.Task.WaitAsync(TimeSpan.FromSeconds(15), Ct);
        CommandReply winner = await _host.PostAsync(Groups, new { code, name = "Winner" }, "ipg-race-winner", cancellationToken: Ct);
        Assert.True(winner.Status == 200, winner.Body);
        release.SetResult();
        CommandReply lost = await loser;

        Assert.Equal(422, lost.Status);
        Assert.Equal(("R-MD-05", "item_posting_group_duplicate"), (lost.RuleId, lost.Code));
        Assert.Contains(_host.Logs.Lines, line => line.Message.Contains("ak_item_posting_group_code", StringComparison.Ordinal) && line.Message.Contains("23505", StringComparison.Ordinal));
        Assert.Equal(1L, await GroupCountAsync(code));
        Assert.Equal("Winner", await _host.ScalarAsync("SELECT name FROM kernel.item_posting_group WHERE code = @code", Ct, ("code", code)));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE event_type = 'ITEM_POSTING_GROUP_CREATED'", Ct));
        // Stored like any other rejection (R-API-03, R-API-01).
        CommandReply replay = await _host.PostAsync(Groups, new { code, name = "Loser" }, "ipg-race-loser", cancellationToken: Ct);
        Assert.Equal(422, replay.Status);
        Assert.True(replay.Replayed);
        Assert.Equal("item_posting_group_duplicate", replay.Code);
    }

    [Fact]
    public async Task P5_7_UPDATE_refuses_a_code_with_400_item_posting_group_code_fixed_and_stores_nothing()
    {
        string code = Prefix + "FIXED";
        Guid id = await CreateGroupAsync(code, "Fixed code");

        CommandReply reply = await _host.PostAsync(Update(id), new { code = Prefix + "OTHER", name = "Renamed" }, "ipg-code-fixed", ifMatch: "\"1\"", cancellationToken: Ct);

        Assert.Equal(400, reply.Status);
        Assert.Equal("application/problem+json", reply.MediaType);
        Assert.Null(reply.RuleId);
        Assert.Contains(reply.Json!["errors"]!.AsArray(), error => error!["code"]!.GetValue<string>() == "item_posting_group_code_fixed");
        Assert.Equal(code, await _host.ScalarAsync("SELECT code FROM kernel.item_posting_group WHERE id = @id", Ct, ("id", id)));
        Assert.Equal("Fixed code", await _host.ScalarAsync("SELECT name FROM kernel.item_posting_group WHERE id = @id", Ct, ("id", id)));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT version FROM kernel.item_posting_group WHERE id = @id", Ct, ("id", id)));
        Assert.Equal(0L, await GroupCountAsync(Prefix + "OTHER"));
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE event_type = 'ITEM_POSTING_GROUP_UPDATED'", Ct));
        // Invalid input is checked before the transaction and not stored (RR-51).
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.idempotency_record WHERE key = 'ipg-code-fixed'", Ct));
    }

    [Fact]
    public async Task P5_7_a_name_over_200_characters_is_400_name_too_long_on_CREATE_and_UPDATE()
    {
        string longName = new('N', 201);
        string code = Prefix + "LONG";
        Guid id = await CreateGroupAsync(Prefix + "SHORT", "Short");

        CommandReply create = await _host.PostAsync(Groups, new { code, name = longName }, "ipg-long-create", cancellationToken: Ct);
        CommandReply update = await _host.PostAsync(Update(id), new { name = longName }, "ipg-long-update", ifMatch: "\"1\"", cancellationToken: Ct);
        CommandReply edge = await _host.PostAsync(Groups, new { code, name = new string('N', 200) }, "ipg-edge-create", cancellationToken: Ct);

        Assert.Equal(400, create.Status);
        Assert.Null(create.RuleId);
        Assert.Contains(create.Json!["errors"]!.AsArray(), error => error!["code"]!.GetValue<string>() == "name_too_long");
        Assert.Equal(400, update.Status);
        Assert.Null(update.RuleId);
        Assert.Contains(update.Json!["errors"]!.AsArray(), error => error!["code"]!.GetValue<string>() == "name_too_long");
        Assert.Equal("Short", await _host.ScalarAsync("SELECT name FROM kernel.item_posting_group WHERE id = @id", Ct, ("id", id)));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT version FROM kernel.item_posting_group WHERE id = @id", Ct, ("id", id)));
        // Exactly 200 characters is accepted.
        Assert.True(edge.Status == 200, edge.Body);
        Assert.Equal(200, edge.Json!["name"]!.GetValue<string>().Length);
    }

    [Fact]
    public async Task P5_7_R_API_02_UPDATE_changes_the_name_on_the_current_version_and_a_stale_version_is_412()
    {
        string code = Prefix + "RENAME";
        Guid id = await CreateGroupAsync(code, "Before");

        CommandReply renamed = await _host.PostAsync(Update(id), new { name = "After" }, "ipg-rename", ifMatch: "\"1\"", cancellationToken: Ct);
        CommandReply stale = await _host.PostAsync(Update(id), new { name = "Stale" }, "ipg-rename-stale", ifMatch: "\"1\"", cancellationToken: Ct);
        CommandReply unknown = await _host.PostAsync(Update(Guid.NewGuid()), new { name = "Nobody" }, "ipg-rename-unknown", ifMatch: "\"1\"", cancellationToken: Ct);

        Assert.True(renamed.Status == 200, renamed.Body);
        Assert.Equal("\"2\"", renamed.ETag);
        Assert.Equal(id, renamed.Json!["id"]!.GetValue<Guid>());
        Assert.Equal(code, renamed.Json["code"]!.GetValue<string>());
        Assert.Equal("After", renamed.Json["name"]!.GetValue<string>());
        Assert.Equal(2L, renamed.Json["version"]!.GetValue<long>());
        Assert.Equal(412, stale.Status);
        Assert.Equal("version_stale", stale.Code);
        Assert.Equal(404, unknown.Status);
        Assert.Equal("item_posting_group_not_found", unknown.Code);
        Assert.Equal("After", await _host.ScalarAsync("SELECT name FROM kernel.item_posting_group WHERE id = @id", Ct, ("id", id)));
        Assert.Equal(2L, await _host.ScalarAsync("SELECT version FROM kernel.item_posting_group WHERE id = @id", Ct, ("id", id)));
        // R-AUD-01: one audit event with the name before and after; one ITEM_POSTING_GROUP_UPDATED event, installation scope (D-50).
        Assert.Equal("Before", await _host.ScalarAsync("SELECT changes->'name'->>'before' FROM kernel.audit_event WHERE command_name = 'ITEM_POSTING_GROUP.UPDATE'", Ct));
        Assert.Equal("After", await _host.ScalarAsync("SELECT changes->'name'->>'after' FROM kernel.audit_event WHERE command_name = 'ITEM_POSTING_GROUP.UPDATE'", Ct));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE event_type = 'ITEM_POSTING_GROUP_UPDATED'", Ct));
        Assert.Null(await _host.ScalarAsync("SELECT company_id FROM kernel.outbox_event WHERE event_type = 'ITEM_POSTING_GROUP_UPDATED'", Ct));
    }

    [Fact]
    public async Task P5_4_D_71_D_50_a_group_with_no_rules_is_created_without_an_R_PP_05_guard_read_by_id_and_listed_and_published_without_a_company()
    {
        string code = Prefix + "NORULES";

        CommandReply created = await _host.PostAsync(Groups, new { code, name = "  No rules yet  " }, "ipg-norules", cancellationToken: Ct);

        // P5-4: no rule maps the group in any company, and the create is accepted, because no item uses the group yet.
        Assert.True(created.Status == 200, created.Body);
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.posting_profile_rule WHERE item_posting_group = @code", Ct, ("code", code)));
        Guid id = created.Json!["id"]!.GetValue<Guid>();
        Assert.Equal("\"1\"", created.ETag);
        Assert.Equal(code, created.Json["code"]!.GetValue<string>());
        Assert.Equal("No rules yet", created.Json["name"]!.GetValue<string>());
        Assert.Equal(1L, created.Json["version"]!.GetValue<long>());

        CommandReply byId = await _host.GetAsync($"{Groups}/{id}", cancellationToken: Ct);
        CommandReply list = await _host.GetAsync(Groups, cancellationToken: Ct);
        CommandReply missing = await _host.GetAsync($"{Groups}/{Guid.NewGuid()}", cancellationToken: Ct);

        Assert.Equal(200, byId.Status);
        Assert.Equal(created.Body, byId.Body);
        Assert.Equal("\"1\"", byId.ETag);
        Assert.Equal(200, list.Status);
        string[] codes = [.. list.Json!.AsArray().Select(group => group!["code"]!.GetValue<string>())];
        Assert.Contains(code, codes);
        Assert.Contains(Milestone1MasterDataFixture.TradeGoodsCode, codes);
        Assert.Equal(codes.Order(StringComparer.Ordinal), codes);
        Assert.Equal(404, missing.Status);
        Assert.Equal("item_posting_group_not_found", missing.Code);

        // D-50: an installation-scope aggregate; the envelope carries no company. One audit event (R-AUD-01).
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE event_type = 'ITEM_POSTING_GROUP_CREATED'", Ct));
        Assert.Equal("ITEM_POSTING_GROUP", await _host.ScalarAsync("SELECT aggregate_type FROM kernel.outbox_event WHERE event_type = 'ITEM_POSTING_GROUP_CREATED'", Ct));
        Assert.Equal(id, await _host.ScalarAsync("SELECT aggregate_id FROM kernel.outbox_event WHERE event_type = 'ITEM_POSTING_GROUP_CREATED'", Ct));
        Assert.Null(await _host.ScalarAsync("SELECT company_id FROM kernel.outbox_event WHERE event_type = 'ITEM_POSTING_GROUP_CREATED'", Ct));
        Assert.Equal(code, await _host.ScalarAsync("SELECT payload->>'code' FROM kernel.outbox_event WHERE event_type = 'ITEM_POSTING_GROUP_CREATED'", Ct));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.audit_event WHERE command_name = 'ITEM_POSTING_GROUP.CREATE' AND entity_type = 'ItemPostingGroup'", Ct));
        Assert.Equal(id, await _host.ScalarAsync("SELECT entity_id FROM kernel.audit_event WHERE command_name = 'ITEM_POSTING_GROUP.CREATE'", Ct));
        Assert.Equal(code, await _host.ScalarAsync("SELECT changes->'code'->>'after' FROM kernel.audit_event WHERE command_name = 'ITEM_POSTING_GROUP.CREATE'", Ct));
    }
}
