using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Security;

namespace Themis.Integration.Tests.Identity;

/// <summary>
/// AUDIT.READ (milestone 2 step 13, release 13-2, P13-12; R-AUD-01, D-66, D-73, D-78, Specification, Audit trail query): the
/// filters, the paging and the four states of a personal data reference. Events whose time matters are written by the test itself.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class AuditTrailQueryTests : IClassFixture<SeededDatabase>, IAsyncLifetime
{
    private const string Events = "/v1/kernel/audit-events";

    private readonly PostgresFixture _server;
    private readonly SeededDatabase _db;
    private AccessControlHarness _access = null!;

    public AuditTrailQueryTests(PostgresFixture server, SeededDatabase db)
    {
        _server = server;
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _access = await AccessControlHarness.StartAsync(_server, _db);

    public ValueTask DisposeAsync() => _access.DisposeAsync();

    private async Task<Guid> PlantAsync(Guid entity, string time, string type = "Planted", Guid? user = null, Guid? command = null, Guid? id = null, string changes = "{}")
    {
        Guid planted = id ?? Guid.NewGuid();
        await _access.ScalarAsync(
            "INSERT INTO kernel.audit_event (id, command_id, occurred_at, user_id, command_name, entity_type, entity_id, changes) VALUES (@id, @command, @time::timestamptz, @user, 'AUDIT.PLANT', @type, @entity, @changes::jsonb)",
            ("id", planted), ("command", command ?? Guid.NewGuid()), ("time", time), ("user", user ?? WellKnownUsers.System.Value), ("type", type), ("entity", entity), ("changes", changes));
        return planted;
    }

    private async Task<(Guid[] Ids, Guid? Next, JsonArray Items)> ReadAsync(string filter, string? subject = null)
    {
        CommandReply reply = await _access.GetAsync($"{Events}?{filter}", subject);
        Assert.True(reply.Status == 200, reply.Body);
        JsonArray items = reply.Json!["items"]!.AsArray();
        return ([.. items.Select(item => item!["id"]!.GetValue<Guid>())], reply.Json["next"]?.GetValue<Guid>(), items);
    }

    private async Task AssertRefusedAsync(string filter, string code)
    {
        CommandReply reply = await _access.GetAsync($"{Events}?{filter}");
        Assert.Equal((400, code), (reply.Status, reply.Code));
    }

    [Fact]
    public async Task R_AUD_01_an_event_shows_its_stored_columns_with_before_and_after_and_is_found_by_entity_by_user_and_by_command()
    {
        CommandReply created = await _access.PostAsync(AccessControlHarness.Roles, new { code = AccessControlHarness.Unique("AUD").ToUpperInvariant(), name = "Before" }, key: "audit-role-1");
        Guid role = AccessControlHarness.Id(created);
        Assert.Equal(200, (await _access.PostAsync($"{AccessControlHarness.Roles}/{role}/update", new { name = "After" }, 1)).Status);

        (_, Guid? next, JsonArray items) = await ReadAsync($"entityType=Role&entityId={role}");

        Assert.Null(next);
        Assert.Equal(["ROLE.CREATE", "ROLE.UPDATE"], items.Select(item => item!["commandName"]!.GetValue<string>()));
        JsonNode create = items[0]!;
        Assert.Equal(("Role", role, AccessControlHarness.AdministratorId, "audit-role-1"),
            (create["entityType"]!.GetValue<string>(), create["entityId"]!.GetValue<Guid>(), create["userId"]!.GetValue<Guid>(), create["idempotencyKey"]!.GetValue<string>()));
        Assert.Equal(await _access.ScalarAsync("SELECT correlation_id FROM kernel.audit_event WHERE id = @id", ("id", create["id"]!.GetValue<Guid>())), create["correlationId"]?.GetValue<string>());
        Assert.Null(create["changes"]!["name"]!["before"]);
        Assert.Equal(("Before", "After"), (items[1]!["changes"]!["name"]!["before"]!.GetValue<string>(), items[1]!["changes"]!["name"]!["after"]!.GetValue<string>()));

        Guid command = create["commandId"]!.GetValue<Guid>();
        Assert.Equal([create["id"]!.GetValue<Guid>()], (await ReadAsync($"commandId={command}")).Ids);
        Assert.Contains(create["id"]!.GetValue<Guid>(), (await ReadAsync($"userId={AccessControlHarness.AdministratorId}&limit=200")).Ids);
        // Every filter given holds: the right command of another user is no match.
        Assert.Empty((await ReadAsync($"commandId={command}&userId={WellKnownUsers.System.Value}")).Ids);
        Assert.Empty((await ReadAsync($"entityType=User&entityId={role}")).Ids);
    }

    [Fact]
    public async Task P13_12_a_filter_is_required_the_entity_is_named_whole_the_range_and_the_limit_are_checked_and_an_unknown_cursor_is_refused()
    {
        Guid id = Guid.NewGuid();
        await AssertRefusedAsync(string.Empty, "audit_filter_required");
        await AssertRefusedAsync("from=2026-01-01T00:00:00Z&to=2026-02-01T00:00:00Z", "audit_filter_required");
        await AssertRefusedAsync("entityType=Role", "audit_entity_incomplete");
        await AssertRefusedAsync($"entityId={id}&userId={id}", "audit_entity_incomplete");
        await AssertRefusedAsync($"userId={id}&from=2026-02-01T00:00:00Z&to=2026-01-01T00:00:00Z", "audit_range_invalid");
        await AssertRefusedAsync($"userId={id}&limit=0", "limit_out_of_range");
        await AssertRefusedAsync($"userId={id}&limit=201", "limit_out_of_range");
        await AssertRefusedAsync($"userId={id}&after={id}", "audit_cursor_unknown");
        // An instant without an offset would mean the server's own time zone.
        Assert.Equal(400, (await _access.GetAsync($"{Events}?userId={id}&from=2026-02-01T00:00:00")).Status);
        Assert.Equal(400, (await _access.GetAsync($"{Events}?userId={id}&from=2026-02-01")).Status);
        Assert.Empty((await ReadAsync($"userId={id}&from=2026-02-01T00:00:00Z&to=2026-02-01T00:00:00Z")).Ids);
    }

    [Fact]
    public async Task P13_12_from_is_inclusive_and_to_exclusive_as_instants_whatever_their_offset()
    {
        Guid entity = Guid.NewGuid();
        await PlantAsync(entity, "2026-03-01 09:59:59.999999+00");
        Guid first = await PlantAsync(entity, "2026-03-01 10:00:00+00");
        Guid last = await PlantAsync(entity, "2026-03-01 10:59:59.999999+00");
        await PlantAsync(entity, "2026-03-01 11:00:00+00");

        (Guid[] utc, _, _) = await ReadAsync($"entityType=Planted&entityId={entity}&from=2026-03-01T10:00:00Z&to=2026-03-01T11:00:00Z");
        (Guid[] offset, _, _) = await ReadAsync($"entityType=Planted&entityId={entity}&from=2026-03-01T12:00:00%2B02:00&to=2026-03-01T13:00:00%2B02:00");

        Assert.Equal([first, last], utc);
        Assert.Equal(utc, offset);
        Assert.Equal(3, (await ReadAsync($"entityType=Planted&entityId={entity}&from=2026-03-01T10:00:00Z")).Ids.Length);
    }

    [Fact]
    public async Task P13_12_pages_follow_time_then_id_without_a_gap_or_a_repeat_also_through_events_of_one_instant_and_while_events_are_added()
    {
        Guid entity = Guid.NewGuid();
        Guid[] ids = [.. Enumerable.Range(1, 7).Select(n => Guid.Parse($"0000000{n}-0000-7000-8000-{entity.ToString("N")[..12]}"))];
        // Three events share one instant and are written out of order; ids 6 and 7 are older than their ids suggest.
        foreach (int n in new[] { 4, 2, 3 })
        {
            await PlantAsync(entity, "2026-04-01 10:00:00+00", id: ids[n - 1]);
        }

        await PlantAsync(entity, "2026-04-01 09:00:00+00", id: ids[6]);
        await PlantAsync(entity, "2026-04-01 09:30:00+00", id: ids[5]);
        await PlantAsync(entity, "2026-04-01 11:00:00+00", id: ids[0]);
        string filter = $"entityType=Planted&entityId={entity}";

        (Guid[] one, Guid? next, _) = await ReadAsync($"{filter}&limit=2");
        Assert.Equal([ids[6], ids[5]], one);
        Assert.Equal(ids[5], next);
        (Guid[] two, next, _) = await ReadAsync($"{filter}&limit=2&after={next}");
        Assert.Equal([ids[1], ids[2]], two);
        await PlantAsync(entity, "2026-04-01 12:00:00+00", id: ids[4]);
        (Guid[] three, next, _) = await ReadAsync($"{filter}&limit=2&after={next}");
        Assert.Equal([ids[3], ids[0]], three);
        (Guid[] four, next, _) = await ReadAsync($"{filter}&limit=2&after={next}");
        Assert.Equal([ids[4]], four);
        Assert.Null(next);
        Assert.Empty((await ReadAsync($"{filter}&after={ids[4]}")).Ids);
    }

    [Fact]
    public async Task P13_12_a_cursor_from_another_filter_set_continues_after_that_events_time_and_id()
    {
        (Guid entity, Guid other) = (Guid.NewGuid(), Guid.NewGuid());
        Guid before = await PlantAsync(entity, "2026-05-01 10:00:00+00");
        Guid cursor = await PlantAsync(other, "2026-05-01 11:00:00+00");
        Guid after = await PlantAsync(entity, "2026-05-01 12:00:00+00");

        Assert.Equal([before, after], (await ReadAsync($"entityType=Planted&entityId={entity}")).Ids);
        Assert.Equal([after], (await ReadAsync($"entityType=Planted&entityId={entity}&after={cursor}")).Ids);
    }

    [Fact]
    public async Task P13_12_a_page_holds_100_events_unless_the_limit_says_otherwise()
    {
        Guid entity = Guid.NewGuid();
        await _access.ScalarAsync(
            "INSERT INTO kernel.audit_event (id, command_id, occurred_at, user_id, command_name, entity_type, entity_id, changes) " +
            "SELECT gen_random_uuid(), gen_random_uuid(), '2026-06-01 10:00:00+00'::timestamptz + n * interval '1 second', @user, 'AUDIT.PLANT', 'Planted', @entity, '{}' FROM generate_series(1, 101) n",
            ("user", WellKnownUsers.System.Value), ("entity", entity));

        (Guid[] page, Guid? next, _) = await ReadAsync($"entityType=Planted&entityId={entity}");
        (Guid[] whole, Guid? none, _) = await ReadAsync($"entityType=Planted&entityId={entity}&limit=200");

        Assert.Equal((100, page[^1]), (page.Length, next));
        Assert.Equal((101, (Guid?)null), (whole.Length, none));
    }

    [Fact]
    public async Task D_66_D_73_a_reference_shows_as_resolved_restricted_erased_or_unavailable_and_its_id_never()
    {
        (Guid role, _) = await _access.CreateRoleAsync("AUDIT.READ", "AUDIT.READ_PERSONAL_DATA");
        (Guid auditor, string auditorSubject) = await _access.CreateUserAsync();
        await _access.AssignAsync(auditor, role);
        string email = $"{TestPersonalData.Sentinel}@example.com";
        (Guid user, string subject) = await _access.CreateUserAsync(email);
        string filter = $"entityType=User&entityId={user}";

        // The external subject is personal data too since release 13-2.
        JsonNode resolved = (await ReadAsync(filter, auditorSubject)).Items[0]!["changes"]!;
        Assert.Equal(("resolved", email), (resolved["email"]!["after"]!["state"]!.GetValue<string>(), resolved["email"]!["after"]!["value"]!.GetValue<string>()));
        Assert.Equal(("resolved", subject), (resolved["externalSubject"]!["after"]!["state"]!.GetValue<string>(), resolved["externalSubject"]!["after"]!["value"]!.GetValue<string>()));
        Assert.Null(resolved["email"]!["before"]);

        // The access administrator holds AUDIT.READ and not AUDIT.READ_PERSONAL_DATA.
        CommandReply restricted = await _access.GetAsync($"{Events}?{filter}");
        JsonNode changes = restricted.Json!["items"]![0]!["changes"]!;
        Assert.All(["externalSubject", "displayName", "email"], field => Assert.Equal("{\"state\":\"restricted\"}", changes[field]!["after"]!.ToJsonString()));
        Assert.Equal("Active", changes["status"]!["after"]!.GetValue<string>());
        Assert.DoesNotContain(TestPersonalData.Sentinel, restricted.Body, StringComparison.Ordinal);
        Assert.DoesNotContain(subject, restricted.Body, StringComparison.Ordinal);
        await AssertNoReferenceAsync(user, restricted.Body);

        Assert.Equal(200, (await _access.PostAsync($"{AccessControlHarness.Users}/{user}/disable", new { reason = TestPersonalData.Name("Left") }, 1)).Status);
        Assert.Equal(200, (await _access.PostAsync($"{AccessControlHarness.Users}/{user}/anonymise", new { reason = "Asked for" }, 2)).Status);
        foreach (string? reader in new[] { auditorSubject, null })
        {
            JsonNode erased = (await ReadAsync(filter, reader)).Items[0]!["changes"]!;
            Assert.All(["externalSubject", "displayName", "email"], field => Assert.Equal("{\"state\":\"erased\"}", erased[field]!["after"]!.ToJsonString()));
        }

        Guid entity = Guid.NewGuid();
        Guid missing = Guid.NewGuid();
        await PlantAsync(entity, "2026-07-01 10:00:00+00", changes: $$"""{"name": {"before": null, "after": {"ref": "{{missing}}"} }, "odd": {"before": {"ref": "x"}, "after": "plain"} }""");
        CommandReply unavailable = await _access.GetAsync($"{Events}?entityType=Planted&entityId={entity}", auditorSubject);
        JsonNode odd = unavailable.Json!["items"]![0]!["changes"]!;
        Assert.Equal("{\"state\":\"unavailable\"}", odd["name"]!["after"]!.ToJsonString());
        Assert.Equal("{\"state\":\"unavailable\"}", odd["odd"]!["before"]!.ToJsonString());
        Assert.Equal("plain", odd["odd"]!["after"]!.GetValue<string>());
        Assert.DoesNotContain(missing.ToString(), unavailable.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RR_158_D_66_D_73_an_audit_query_that_meets_a_USER_ANONYMISE_between_its_two_reads_shows_every_field_as_its_one_snapshot_has_it_and_the_next_query_shows_all_erased()
    {
        (Guid role, _) = await _access.CreateRoleAsync("AUDIT.READ", "AUDIT.READ_PERSONAL_DATA");
        (Guid auditor, string auditorSubject) = await _access.CreateUserAsync();
        await _access.AssignAsync(auditor, role);
        string email = $"race-{TestPersonalData.Sentinel}@example.com";
        (Guid user, string subject) = await _access.CreateUserAsync(email);
        Assert.Equal(200, (await _access.PostAsync($"{AccessControlHarness.Users}/{user}/disable", new { reason = "x" }, 1)).Status);
        SeamHold hold = new();
        // A host of its own on the same database, whose resolver waits between the read of the events and the read of the values.
        await using PipelineTestHost reading = await PipelineTestHost.StartAsync(_server, new NpgsqlConnectionStringBuilder(_db.SuperuserConnectionString).Database, services =>
        {
            Type resolver = services.Last(service => service.ServiceType == typeof(IPersonalDataResolver)).ImplementationType!;
            services.AddSingleton<IPersonalDataResolver>(provider => new PausingResolver((IPersonalDataResolver)ActivatorUtilities.CreateInstance(provider, resolver), hold));
        });
        string path = $"{Events}?entityType=User&entityId={user}";

        Task<CommandReply> query = reading.GetAsync(path, auditorSubject, cancellationToken: Ct);
        await hold.Paused.WaitAsync(SeamHold.Wait, Ct);
        CommandReply anonymised = await _access.PostAsync($"{AccessControlHarness.Users}/{user}/anonymise", new { reason = "Asked for" }, 2);
        hold.Release();
        CommandReply during = await query;
        CommandReply after = await reading.GetAsync(path, auditorSubject, cancellationToken: Ct);

        Assert.True(anonymised.Status == 200, anonymised.Body);
        JsonNode shown = during.Json!["items"]![0]!["changes"]!;
        Assert.Equal((email, subject), (shown["email"]!["after"]!["value"]!.GetValue<string>(), shown["externalSubject"]!["after"]!["value"]!.GetValue<string>()));
        Assert.Equal("resolved", shown["displayName"]!["after"]!["state"]!.GetValue<string>());
        AssertErased(after);
    }

    [Fact]
    public async Task RR_158_D_66_D_73_an_audit_query_beside_a_USER_ANONYMISE_that_has_not_committed_does_not_wait_and_shows_the_values_until_the_commit()
    {
        (Guid role, _) = await _access.CreateRoleAsync("AUDIT.READ", "AUDIT.READ_PERSONAL_DATA");
        (Guid auditor, string auditorSubject) = await _access.CreateUserAsync();
        await _access.AssignAsync(auditor, role);
        string email = $"held-{TestPersonalData.Sentinel}@example.com";
        (Guid user, _) = await _access.CreateUserAsync(email);
        Assert.Equal(200, (await _access.PostAsync($"{AccessControlHarness.Users}/{user}/disable", new { reason = "x" }, 1)).Status);
        SeamHold hold = new();
        _access.Host.IdentitySeam.AfterVersionedUpdate = (_, _, cancellationToken) => hold.EnterAsync(cancellationToken);
        string path = $"{Events}?entityType=User&entityId={user}";

        Task<CommandReply> anonymising = _access.PostAsync($"{AccessControlHarness.Users}/{user}/anonymise", new { reason = "Asked for" }, 2);
        await hold.Paused.WaitAsync(SeamHold.Wait, Ct);
        CommandReply beside = await _access.GetAsync(path, auditorSubject);
        Assert.False(anonymising.IsCompleted);
        hold.Release();
        CommandReply anonymised = await anonymising;

        Assert.True(anonymised.Status == 200, anonymised.Body);
        Assert.Equal(("resolved", email), (beside.Json!["items"]![0]!["changes"]!["email"]!["after"]!["state"]!.GetValue<string>(), beside.Json["items"]![0]!["changes"]!["email"]!["after"]!["value"]!.GetValue<string>()));
        AssertErased(await _access.GetAsync(path, auditorSubject));
    }

    private static void AssertErased(CommandReply reply)
    {
        Assert.True(reply.Status == 200, reply.Body);
        Assert.All(["externalSubject", "displayName", "email"], field => Assert.Equal("{\"state\":\"erased\"}", reply.Json!["items"]![0]!["changes"]![field]!["after"]!.ToJsonString()));
        Assert.DoesNotContain(TestPersonalData.Sentinel, reply.Body, StringComparison.Ordinal);
    }

    private sealed class PausingResolver : IPersonalDataResolver
    {
        private readonly IPersonalDataResolver _inner;
        private readonly SeamHold _hold;

        public PausingResolver(IPersonalDataResolver inner, SeamHold hold)
        {
            _inner = inner;
            _hold = hold;
        }

        public async Task<IReadOnlyDictionary<Guid, PersonalDataResolution>> ResolveAsync(IUnitOfWork unitOfWork, Principal principal, IReadOnlyCollection<Guid> ids, DateTimeOffset now, CancellationToken cancellationToken)
        {
            await _hold.EnterAsync(cancellationToken);
            return await _inner.ResolveAsync(unitOfWork, principal, ids, now, cancellationToken);
        }
    }

    [Fact]
    public async Task H1_1_R_AUD_01_D_66_D_80_an_event_whose_stored_change_is_no_set_of_before_and_after_pairs_shows_no_changes_and_unreadableChanges_and_never_its_value()
    {
        const string Hidden = "HIDDEN-VALUE";
        string deep = string.Concat(Enumerable.Repeat("[", 80)) + $"\"{Hidden}\"" + string.Concat(Enumerable.Repeat("]", 80));
        string[] unreadable =
        [
            "null",
            "5",
            $"\"{Hidden}\"",
            $"[{{\"before\": null, \"after\": \"{Hidden}\"}}]",
            $"{{\"name\": \"{Hidden}\"}}",
            "{\"name\": null}",
            $"{{\"name\": [\"{Hidden}\"]}}",
            $"{{\"name\": {{\"after\": \"{Hidden}\"}}}}",
            $"{{\"name\": {{\"before\": \"{Hidden}\"}}}}",
            $"{{\"name\": {{\"before\": null, \"after\": [\"{Hidden}\"]}}}}",
            // One bad member makes the whole event unreadable: a part of a change is never shown as all of it.
            $"{{\"code\": {{\"before\": null, \"after\": \"{Hidden}\"}}, \"name\": 5}}",
            deep,
        ];
        Guid entity = Guid.NewGuid();
        List<Guid> planted = [];
        foreach (string changes in unreadable)
        {
            planted.Add(await PlantAsync(entity, $"2026-08-01 10:00:{planted.Count:00}+00", changes: changes));
        }

        Guid readable = await PlantAsync(entity, "2026-08-01 11:00:00+00", changes: """{"name": {"before": null, "after": "Shown"} }""");
        Guid empty = await PlantAsync(entity, "2026-08-01 12:00:00+00");

        CommandReply reply = await _access.GetAsync($"{Events}?entityType=Planted&entityId={entity}");

        Assert.True(reply.Status == 200, reply.Body);
        JsonArray items = reply.Json!["items"]!.AsArray();
        // Every event is there, in order, with its other columns.
        Assert.Equal([.. planted, readable, empty], items.Select(item => item!["id"]!.GetValue<Guid>()));
        Assert.All(items.Take(unreadable.Length), item => Assert.Equal(("{}", true, "AUDIT.PLANT"), (item!["changes"]!.ToJsonString(), item["unreadableChanges"]!.GetValue<bool>(), item["commandName"]!.GetValue<string>())));
        Assert.DoesNotContain(Hidden, reply.Body, StringComparison.Ordinal);
        Assert.Equal(("Shown", false), (items[^2]!["changes"]!["name"]!["after"]!.GetValue<string>(), items[^2]!["unreadableChanges"]!.GetValue<bool>()));
        Assert.Equal(("{}", false), (items[^1]!["changes"]!.ToJsonString(), items[^1]!["unreadableChanges"]!.GetValue<bool>()));
    }

    [Fact]
    public async Task R_SEC_01_RR_157_reading_needs_AUDIT_READ_and_writes_no_audit_event()
    {
        string filter = $"{Events}?userId={AccessControlHarness.AdministratorId}";
        object? before = await _access.ScalarAsync("SELECT count(*) FROM kernel.audit_event");

        CommandReply refused = await _access.GetAsync(filter, TestUsers.PreparerSubject);
        CommandReply read = await _access.GetAsync(filter);

        Assert.Equal((403, "R-SEC-01"), (refused.Status, refused.RuleId));
        Assert.Equal(200, read.Status);
        Assert.Equal(before, await _access.ScalarAsync("SELECT count(*) FROM kernel.audit_event"));
    }

    [Fact]
    public async Task P13_12_the_table_has_one_index_per_filter_in_the_order_of_the_pages()
    {
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_db.SuperuserConnectionString, Ct);
        await using NpgsqlCommand command = new("SELECT indexname || ' ' || substring(indexdef from '\\(.*\\)') FROM pg_indexes WHERE schemaname = 'kernel' AND tablename = 'audit_event' ORDER BY indexname COLLATE \"C\"", connection);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(Ct);
        List<string> indexes = [];
        while (await reader.ReadAsync(Ct))
        {
            indexes.Add(reader.GetString(0));
        }

        Assert.Equal(
            ["ix_audit_event_command_time (command_id, occurred_at, id)", "ix_audit_event_entity_time (entity_type, entity_id, occurred_at, id)", "ix_audit_event_user_time (user_id, occurred_at, id)", "pk_audit_event (id)"],
            indexes);
    }

    /// <summary>D-66: no id of a value row of the entity's events is in the answer.</summary>
    private async Task AssertNoReferenceAsync(Guid entity, string body)
    {
        string ids = (string)(await _access.ScalarAsync(
            "SELECT string_agg(c.value -> s.side ->> 'ref', ',') FROM kernel.audit_event a CROSS JOIN LATERAL jsonb_each(a.changes) c CROSS JOIN (VALUES ('before'), ('after')) s(side) WHERE a.entity_id = @id AND c.value -> s.side ->> 'ref' IS NOT NULL", ("id", entity)))!;
        Assert.All(ids.Split(','), id => Assert.DoesNotContain(id, body, StringComparison.Ordinal));
    }
}
