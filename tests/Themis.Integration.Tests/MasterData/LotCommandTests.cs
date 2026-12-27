using System.Text.Json;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Organisation;

namespace Themis.Integration.Tests.MasterData;

/// <summary>
/// The lot commands and reads through the pipeline (milestone 2 step 12; D-76, P12-2 to P12-6): the shape checks, the number that is
/// unique for its item, the lot-tracked item a lot needs, versions, the two transitions with their reason, the audit and outbox events,
/// the permissions and the lot tracking of the item, which its first lot fixes (R-MD-06).
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class LotCommandTests : IAsyncLifetime
{
    private static readonly string Long = new('X', 101);

    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;
    private LifecycleTestData _items = null!;
    private LotTestData _lots = null!;

    public LotCommandTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _db.TruncateAsync(Ct);
        _host = await PipelineTestHost.StartAsync(_db);
        _items = new LifecycleTestData(_host, Ct);
        _lots = new LotTestData(_host, Ct);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        await _db.TruncateAsync(CancellationToken.None);
    }

    [Fact]
    public async Task D_76_D_43_LOT_CREATE_makes_a_Released_lot_with_trimmed_texts_one_audit_event_and_one_event_without_a_company_and_a_replay_writes_nothing()
    {
        Guid item = await _lots.ItemAsync("LOT-A");

        CommandReply reply = await _lots.CreateAsync(item, "l-001", "create", " H4711 ", "  ", "2026-01-10", "2026-01-10");
        CommandReply replay = await _lots.CreateAsync(item, "l-001", "create", " H4711 ", "  ", "2026-01-10", "2026-01-10");

        Assert.True(reply.Status == 200, reply.Body);
        Assert.Equal("\"1\"", reply.ETag);
        Guid lot = reply.Json!["id"]!.GetValue<Guid>();
        Assert.Equal(lot, replay.Json!["id"]!.GetValue<Guid>());
        Assert.Equal((item, "L-001", "H4711", "2026-01-10", "2026-01-10", "Released", 1L),
            (reply.Json["itemId"]!.GetValue<Guid>(), Text(reply, "lotNumber"), Text(reply, "heatNumber"), Text(reply, "manufacturedOn"), Text(reply, "expiresOn"), Text(reply, "status"), reply.Json["version"]!.GetValue<long>()));
        // An empty text is stored as none, and an expiry date on the manufacturing date is allowed.
        Assert.Null(reply.Json["supplierLotNumber"]);
        Assert.Equal(1L, await _host.CountAsync("kernel.lot", Ct));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.audit_event WHERE entity_type = 'Lot' AND entity_id = @id AND command_name = 'LOT.CREATE'", Ct, ("id", lot)));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE aggregate_type = 'LOT' AND aggregate_id = @id AND event_type = 'LOT_CREATED' AND company_id IS NULL", Ct, ("id", lot)));
    }

    [Fact]
    public async Task P12_3_LOT_CREATE_without_an_item_or_a_number_with_too_long_texts_or_dates_in_the_wrong_order_is_400_and_creates_nothing()
    {
        Guid item = await _lots.ItemAsync("LOT-B");

        CommandReply noItem = await _lots.CreateAsync(Guid.Empty, "L-1", "no-item");
        CommandReply noNumber = await _host.PostAsync(LotTestData.Lots, new { itemId = item }, "lot-no-number", cancellationToken: Ct);
        CommandReply many = await _lots.CreateAsync(item, "L-1", "many", Long, Long, "2026-02-02", "2026-02-01");
        CommandReply unknown = await _lots.CreateAsync(Guid.NewGuid(), "L-1", "unknown");
        CommandReply longest = await _lots.CreateAsync(item, "L-1", "longest", Long[1..] + " ", Long[1..]);

        Assert.Equal((400, "item_required"), (noItem.Status, noItem.Code));
        Assert.Equal((400, "lot_number_required"), (noNumber.Status, noNumber.Code));
        Assert.Equal((400, "heat_number_too_long|supplier_lot_number_too_long|lot_dates_invalid"), (many.Status, string.Join('|', many.Json!["errors"]!.AsArray().Select(error => error!["code"]!.GetValue<string>()))));
        Assert.Equal((400, "item_unknown"), (unknown.Status, unknown.Code));
        Assert.True(longest.Status == 200, longest.Body);
        Assert.Equal(1L, await _host.CountAsync("kernel.lot", Ct));
    }

    [Fact]
    public async Task R_MD_05_D_76_a_lot_number_is_unique_for_its_item_and_free_for_another_item_and_an_item_that_is_not_lot_tracked_takes_no_lot()
    {
        Guid item = await _lots.ItemAsync("LOT-C");
        Guid other = await _lots.ItemAsync("LOT-D");
        Guid plain = await _lots.ItemAsync("LOT-PLAIN", lotTracking: "None");
        await _lots.LotAsync(item, "L-1");

        CommandReply duplicate = await _lots.CreateAsync(item, "l-1", "duplicate");
        CommandReply elsewhere = await _lots.CreateAsync(other, "L-1", "elsewhere");
        CommandReply untracked = await _lots.CreateAsync(plain, "L-1", "untracked");

        Assert.Equal((422, "R-MD-05", "lot_number_duplicate"), (duplicate.Status, duplicate.RuleId, duplicate.Code));
        Assert.True(elsewhere.Status == 200, elsewhere.Body);
        Assert.Equal((422, "R-DOC-01", "item_not_lot_tracked"), (untracked.Status, untracked.RuleId, untracked.Code));
        Assert.Equal(2L, await _host.CountAsync("kernel.lot", Ct));
    }

    [Fact]
    public async Task R_API_02_D_76_LOT_UPDATE_replaces_the_four_fields_in_both_statuses_leaves_item_and_number_and_refuses_a_stale_version_and_an_unknown_lot()
    {
        Guid item = await _lots.ItemAsync("LOT-E");
        Guid lot = (await _lots.CreateAsync(item, "L-1", "e", "H1", "S1", "2026-01-01", "2027-01-01")).Json!["id"]!.GetValue<Guid>();

        CommandReply updated = await _lots.UpdateAsync(lot, 1, "e1", supplierLotNumber: "S2");
        CommandReply stale = await _lots.UpdateAsync(lot, 1, "e2", heatNumber: "H9");
        Assert.Equal(200, (await _lots.TransitionAsync(lot, "block", 2, "e")).Status);
        CommandReply whileBlocked = await _lots.UpdateAsync(lot, 3, "e3", heatNumber: "H2", expiresOn: "2028-01-01");
        CommandReply invalid = await _lots.UpdateAsync(lot, 4, "e4", Long, Long, "2026-02-02", "2026-02-01");
        CommandReply unknown = await _lots.UpdateAsync(Guid.NewGuid(), 1, "e5");

        Assert.True(updated.Status == 200, updated.Body);
        // A full replace: what is left out is cleared.
        Assert.Equal((null, "S2", null, null, "L-1", "\"2\""), (Text(updated, "heatNumber"), Text(updated, "supplierLotNumber"), Text(updated, "manufacturedOn"), Text(updated, "expiresOn"), Text(updated, "lotNumber"), updated.ETag));
        Assert.Equal((412, "version_stale"), (stale.Status, stale.Code));
        Assert.Equal((200, "H2", "2028-01-01", "Blocked"), (whileBlocked.Status, Text(whileBlocked, "heatNumber"), Text(whileBlocked, "expiresOn"), Text(whileBlocked, "status")));
        Assert.Equal((400, "heat_number_too_long|supplier_lot_number_too_long|lot_dates_invalid"), (invalid.Status, string.Join('|', invalid.Json!["errors"]!.AsArray().Select(error => error!["code"]!.GetValue<string>()))));
        Assert.Equal((404, "lot_not_found"), (unknown.Status, unknown.Code));
        Assert.Equal(2L, await _host.ScalarAsync("SELECT count(*) FROM kernel.audit_event WHERE entity_id = @id AND command_name = 'LOT.UPDATE'", Ct, ("id", lot)));
        Assert.Equal(2L, await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE aggregate_id = @id AND event_type = 'LOT_UPDATED'", Ct, ("id", lot)));
    }

    [Fact]
    public async Task R_DOC_01_D_76_LOT_BLOCK_LOT_and_LOT_RELEASE_LOT_need_a_reason_the_current_version_and_the_other_status_and_audit_the_reason()
    {
        Guid lot = await _lots.LotAsync(await _lots.ItemAsync("LOT-F"), "L-1");

        CommandReply releasedAlready = await _lots.TransitionAsync(lot, "release", 1, "f1");
        CommandReply blocked = await _lots.TransitionAsync(lot, "block", 1, "f2", "  Cracks found  ");
        CommandReply blockedAlready = await _lots.TransitionAsync(lot, "block", 2, "f3");
        CommandReply stale = await _lots.TransitionAsync(lot, "release", 1, "f4");
        CommandReply released = await _lots.TransitionAsync(lot, "release", 2, "f5", "Retested");

        Assert.Equal((422, "R-DOC-01", "transition_not_allowed"), (releasedAlready.Status, releasedAlready.RuleId, releasedAlready.Code));
        Assert.Equal((200, "Blocked", "\"2\""), (blocked.Status, Text(blocked, "status"), blocked.ETag));
        Assert.Equal((422, "R-DOC-01", "transition_not_allowed"), (blockedAlready.Status, blockedAlready.RuleId, blockedAlready.Code));
        Assert.Equal((412, "version_stale"), (stale.Status, stale.Code));
        Assert.Equal((200, "Released", "\"3\""), (released.Status, Text(released, "status"), released.ETag));
        Assert.Equal("Cracks found", await _host.ScalarAsync("SELECT changes->'reason'->>'after' FROM kernel.audit_event WHERE entity_id = @id AND command_name = 'LOT.BLOCK_LOT'", Ct, ("id", lot)));
        Assert.Equal("Retested", await _host.ScalarAsync("SELECT changes->'reason'->>'after' FROM kernel.audit_event WHERE entity_id = @id AND command_name = 'LOT.RELEASE_LOT'", Ct, ("id", lot)));
        Assert.Equal("LOT_BLOCKED,LOT_CREATED,LOT_RELEASED", await _host.ScalarAsync("SELECT string_agg(event_type, ',' ORDER BY event_type) FROM kernel.outbox_event WHERE aggregate_id = @id", Ct, ("id", lot)));

        foreach (string verb in new[] { "block", "release" })
        {
            CommandReply none = await _lots.TransitionAsync(lot, verb, 3, "none", "  ");
            CommandReply tooLong = await _lots.TransitionAsync(lot, verb, 3, "long", new string('x', 501));
            CommandReply unknown = await _lots.TransitionAsync(Guid.NewGuid(), verb, 1, "unknown");
            Assert.Equal((400, "reason_required"), (none.Status, none.Code));
            Assert.Equal((400, "reason_too_long"), (tooLong.Status, tooLong.Code));
            Assert.Equal((404, "lot_not_found"), (unknown.Status, unknown.Code));
        }
    }

    [Fact]
    public async Task D_47_D_76_the_lot_read_and_the_list_of_one_item_by_number_and_status()
    {
        Guid item = await _lots.ItemAsync("LOT-G");
        Guid second = await _lots.LotAsync(item, "L-2");
        Guid first = await _lots.LotAsync(item, "L-1");
        await _lots.LotAsync(await _lots.ItemAsync("LOT-H"), "L-0");
        Assert.Equal(200, (await _lots.TransitionAsync(second, "block", 1, "g")).Status);

        CommandReply one = await _host.GetAsync($"{LotTestData.Lots}/{second}", cancellationToken: Ct);
        CommandReply all = await _host.GetAsync($"{LotTestData.Lots}?itemId={item}", cancellationToken: Ct);
        CommandReply blocked = await _host.GetAsync($"{LotTestData.Lots}?itemId={item}&status=Blocked", cancellationToken: Ct);
        CommandReply unknown = await _host.GetAsync($"{LotTestData.Lots}/{Guid.NewGuid()}", cancellationToken: Ct);
        CommandReply noItem = await _host.GetAsync($"{LotTestData.Lots}?itemId={Guid.Empty}", cancellationToken: Ct);

        Assert.Equal((200, "L-2", "Blocked", "\"2\""), (one.Status, Text(one, "lotNumber"), Text(one, "status"), one.ETag));
        Assert.Equal([first, second], Ids(all));
        Assert.Equal([second], Ids(blocked));
        Assert.Equal((404, "lot_not_found"), (unknown.Status, unknown.Code));
        Assert.Equal((400, "item_required"), (noItem.Status, noItem.Code));
    }

    [Fact]
    public async Task RR_149_D_47_D_76_the_lot_list_of_an_item_stops_at_the_list_limit_with_the_first_lots_by_number_also_for_one_status()
    {
        Guid item = await _lots.ItemAsync("LOT-LIMIT");
        string system = Themis.Kernel.Contracts.Security.WellKnownUsers.System.Value.ToString();
        // One lot more than the limit in each status, the Blocked ones first by number.
        await _host.ScalarAsync(
            "INSERT INTO kernel.lot (id, item_id, lot_number, status, created_at, created_by, updated_at, updated_by) " +
            $"SELECT gen_random_uuid(), '{item}', s.prefix || lpad(n::text, 5, '0'), s.status, now(), '{system}', now(), '{system}' FROM generate_series(1, {OrganisationRoutes.ListLimit + 1}) n, (VALUES ('A-', 'Blocked'), ('B-', 'Released')) s(prefix, status)", Ct);

        CommandReply all = await _host.GetAsync($"{LotTestData.Lots}?itemId={item}", cancellationToken: Ct);
        CommandReply released = await _host.GetAsync($"{LotTestData.Lots}?itemId={item}&status=Released", cancellationToken: Ct);

        string[] Numbers(CommandReply reply) => [.. reply.Json!.AsArray().Select(lot => lot!["lotNumber"]!.GetValue<string>())];
        Assert.Equal((200, 200), (all.Status, released.Status));
        Assert.Equal((OrganisationRoutes.ListLimit, "A-00001", $"A-{OrganisationRoutes.ListLimit:00000}"), (Numbers(all).Length, Numbers(all)[0], Numbers(all)[^1]));
        Assert.Equal((OrganisationRoutes.ListLimit, "B-00001", $"B-{OrganisationRoutes.ListLimit:00000}"), (Numbers(released).Length, Numbers(released)[0], Numbers(released)[^1]));
    }

    [Fact]
    public async Task R_SEC_01_P12_2_a_user_without_the_lot_permissions_gets_403_on_every_command_and_read()
    {
        Guid item = await _lots.ItemAsync("LOT-I");
        Guid lot = await _lots.LotAsync(item, "L-1");
        const string clerk = TestUsers.ClerkSubject;

        CommandReply[] replies =
        [
            await _lots.CreateAsync(item, "L-2", "i1", subject: clerk),
            await _lots.UpdateAsync(lot, 1, "i2", subject: clerk),
            await _lots.TransitionAsync(lot, "block", 1, "i3", subject: clerk),
            await _lots.TransitionAsync(lot, "release", 1, "i4", subject: clerk),
            await _host.GetAsync($"{LotTestData.Lots}/{lot}", subject: clerk, cancellationToken: Ct),
            await _host.GetAsync($"{LotTestData.Lots}?itemId={item}", subject: clerk, cancellationToken: Ct),
        ];

        Assert.All(replies, reply => Assert.Equal(403, reply.Status));
        Assert.Equal((1L, 1L), (await _host.CountAsync("kernel.lot", Ct), await _items.VersionAsync("lot", lot)));
    }

    [Fact]
    public async Task R_MD_06_D_76_the_first_lot_fixes_the_items_lot_tracking_before_any_entry_and_leaves_its_type_unit_and_description_changeable()
    {
        Guid item = await _lots.ItemAsync("LOT-J");
        CommandReply without = await _items.UpdateItemAsync(item, 1, "j-off", lotTracking: "None");
        CommandReply back = await _items.UpdateItemAsync(item, 2, "j-on", lotTracking: "Required");
        await _lots.LotAsync(item, "L-1");

        CommandReply refused = await _items.UpdateItemAsync(item, 3, "j-refused", lotTracking: "None");
        CommandReply other = await _items.UpdateItemAsync(item, 3, "j-other", baseUnit: "KGM", lotTracking: "Required", description: "Renamed");

        Assert.Equal((200, 200), (without.Status, back.Status));
        Assert.Equal((422, "R-MD-06", "lot_tracking_fixed"), (refused.Status, refused.RuleId, refused.Code));
        Assert.True(other.Status == 200, other.Body);
        Assert.Equal("Required", await _host.ScalarAsync("SELECT lot_tracking FROM kernel.item WHERE id = @id", Ct, ("id", item)));
    }

    private static string? Text(CommandReply reply, string field) => reply.Json![field] is { } value && value.GetValueKind() == JsonValueKind.String ? value.GetValue<string>() : null;

    private static IEnumerable<Guid> Ids(CommandReply reply) => reply.Json!.AsArray().Select(lot => lot!["id"]!.GetValue<Guid>());
}
