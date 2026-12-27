using System.Text.Json.Nodes;
using Themis.Integration.Tests.Identity;
using Themis.Integration.Tests.MasterData;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Identity;

namespace Themis.Integration.Tests.Posting;

/// <summary>
/// Four-eyes posting (milestone 2 step 13, release 13-2, P13-8; R-SEC-03, D-62, D-78, Specification, Four-eyes posting) on a database
/// of its own, which starts with the product defaults: on for inventory adjustments and manual journals, off for stock status changes.
/// The users prepare and post; what stands in their way is only who created the document and who last changed it.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class FourEyesPostingTests : IClassFixture<SeededDatabase>, IAsyncLifetime
{
    private const string Adjustment = "INVENTORY_ADJUSTMENT";
    private const string Journal = "MANUAL_JOURNAL";
    private const string StatusChange = "STOCK_STATUS_CHANGE";

    private readonly PostgresFixture _server;
    private readonly SeededDatabase _db;
    private AccessControlHarness _access = null!;

    public FourEyesPostingTests(PostgresFixture server, SeededDatabase db)
    {
        _server = server;
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => _access = await AccessControlHarness.StartAsync(_server, _db);

    public ValueTask DisposeAsync() => _access.DisposeAsync();

    [Fact]
    public async Task R_SEC_03_D_62_the_product_fixture_keeps_the_defaults_so_the_creator_posts_a_status_change_and_neither_the_creator_nor_the_last_changer_an_adjustment_or_a_manual_journal()
    {
        string database = await _server.CreateSeededDatabaseAsync(Ct);
        try
        {
            await using PipelineTestHost host = await PipelineTestHost.StartAsync(_server, new Npgsql.NpgsqlConnectionStringBuilder(database).Database);
            Assert.Equal(0L, await host.CountAsync("kernel.setting_value", Ct));
            foreach ((string key, string value) in new[] { (FourEyesTestSettings.InventoryAdjustment, "true"), (FourEyesTestSettings.ManualJournal, "true"), (FourEyesTestSettings.StockStatusChange, "false") })
            {
                CommandReply read = await host.GetAsync($"/v1/kernel/settings/{key}?companyId={AccessControlHarness.Company}", TestUsers.SettingsAdministratorSubject, cancellationToken: Ct);
                Assert.Equal((200, value, "Default"), (read.Status, read.Json!["value"]!.GetValue<string>(), read.Json["source"]!.GetValue<string>()));
            }

            Documents documents = new(host);
            foreach (string type in new[] { Adjustment, Journal })
            {
                Guid draft = await documents.DraftAsync(type, TestUsers.ClerkSubject);
                await documents.AssertRefusedAsync(await documents.PostAsync(type, draft, TestUsers.ClerkSubject), type, draft, version: 1);

                // The default binds the last changer, who did not create the draft, as much as the creator.
                Guid changed = await documents.DraftAsync(type, TestUsers.PreparerSubject);
                CommandReply update = await documents.UpdateAsync(type, changed, Guid.Empty, TestUsers.ClerkSubject);
                Assert.True(update.Status == 200, update.Body);
                await documents.AssertRefusedAsync(await documents.PostAsync(type, changed, TestUsers.ClerkSubject, version: 2), type, changed, version: 2);
            }

            Assert.Equal(0L, await host.CountAsync("kernel.setting_value", Ct));

            // The status change moves stock, which someone else than its creator posted.
            Guid moved = await documents.StockedItemAsync(TestUsers.ClerkSubject, await PosterAsync(host));
            Guid change = await documents.StatusChangeAsync(moved, TestUsers.ClerkSubject);
            Assert.Equal(200, (await documents.PostAsync(StatusChange, change, TestUsers.ClerkSubject)).Status);
        }
        finally
        {
            await _server.DropDatabaseAsync(database, CancellationToken.None);
        }
    }

    [Theory]
    [InlineData(Adjustment)]
    [InlineData(Journal)]
    [InlineData(StatusChange)]
    public async Task R_SEC_03_INVENTORY_ADJUSTMENT_POST_MANUAL_JOURNAL_POST_and_STOCK_STATUS_CHANGE_POST_refuse_the_creator_and_the_last_changer_and_accept_a_third_user(string type)
    {
        await SetAsync(type, on: true);
        Documents documents = new(_access.Host);
        (string creator, string changer, string third) = (await UserAsync(), await UserAsync(), await UserAsync());
        Guid stocked = type == StatusChange ? await documents.StockedItemAsync(creator, third) : Guid.Empty;
        Guid id = type == StatusChange ? await documents.StatusChangeAsync(stocked, creator) : await documents.DraftAsync(type, creator);

        await documents.AssertRefusedAsync(await documents.PostAsync(type, id, creator), type, id, version: 1);

        // A second user's change does not free the creator, and binds the second user too.
        CommandReply updated = await documents.UpdateAsync(type, id, stocked, changer);
        Assert.True(updated.Status == 200, updated.Body);
        CommandReply byCreator = await documents.PostAsync(type, id, creator, version: 2);
        CommandReply byChanger = await documents.PostAsync(type, id, changer, version: 2);
        await documents.AssertRefusedAsync(byCreator, type, id, version: 2);
        await documents.AssertRefusedAsync(byChanger, type, id, version: 2);

        // R-API-02 comes first: a stale version is 412 for the creator too.
        Assert.Equal(412, (await documents.PostAsync(type, id, creator, version: 1)).Status);

        CommandReply posted = await documents.PostAsync(type, id, third, version: 2);
        Assert.True(posted.Status == 200, posted.Body);
        Assert.Equal("Posted", posted.Json!["status"]!.GetValue<string>());

        // REVERSE is not checked: the poster, now the last changer, reverses.
        CommandReply reversed = await documents.ReverseAsync(type, id, third, version: 3);
        Assert.True(reversed.Status == 200, reversed.Body);
    }

    [Fact]
    public async Task R_SEC_03_R_API_01_the_refusal_is_stored_as_the_keys_result_and_a_new_key_posts_once_the_setting_is_off_which_is_audited()
    {
        await SetAsync(Adjustment, on: true);
        Documents documents = new(_access.Host);
        string creator = await UserAsync();
        Guid id = await documents.DraftAsync(Adjustment, creator);
        CommandReply refused = await documents.PostAsync(Adjustment, id, creator, key: "four-eyes-replay");
        await documents.AssertRefusedAsync(refused, Adjustment, id, version: 1);

        Guid setting = await SetAsync(Adjustment, on: false);

        CommandReply replay = await documents.PostAsync(Adjustment, id, creator, key: "four-eyes-replay");
        Assert.True(replay.Replayed);
        Assert.Equal((refused.Status, refused.Code), (replay.Status, replay.Code));
        CommandReply posted = await documents.PostAsync(Adjustment, id, creator);
        Assert.True(posted.Status == 200, posted.Body);
        JsonNode audit = await _access.AuditAsync("SETTING.SET", setting);
        Assert.Equal(("true", "false"), (audit["value"]!["before"]!.GetValue<string>(), audit["value"]!["after"]!.GetValue<string>()));
    }

    [Fact]
    public async Task R_SEC_03_D_62_each_document_type_follows_its_own_setting()
    {
        await SetAsync(Adjustment, on: false);
        await SetAsync(Journal, on: true);
        Documents documents = new(_access.Host);
        string user = await UserAsync();
        Guid adjustment = await documents.DraftAsync(Adjustment, user);
        Guid journal = await documents.DraftAsync(Journal, user);

        Assert.Equal(200, (await documents.PostAsync(Adjustment, adjustment, user)).Status);
        await documents.AssertRefusedAsync(await documents.PostAsync(Journal, journal, user), Journal, journal, version: 1);
    }

    [Fact]
    public async Task R_SEC_03_a_service_account_counts_as_any_user()
    {
        await SetAsync(Journal, on: true);
        Documents documents = new(_access.Host);
        string service = await UserAsync(isServiceAccount: true);
        string other = await UserAsync(isServiceAccount: true);
        Guid id = await documents.DraftAsync(Journal, service);

        await documents.AssertRefusedAsync(await documents.PostAsync(Journal, id, service), Journal, id, version: 1);
        Assert.Equal(200, (await documents.PostAsync(Journal, id, other)).Status);
    }

    // ---- helpers --------------------------------------------------------------------------------------------------

    /// <summary>A user with the four fixture roles that prepare and post, through the commands.</summary>
    private async Task<string> UserAsync(bool isServiceAccount = false)
    {
        string subject = AccessControlHarness.Unique("eyes");
        CommandReply user = await _access.PostAsync(AccessControlHarness.Users, AccessControlHarness.UserBody(subject, isServiceAccount: isServiceAccount));
        Assert.True(user.Status == 200, user.Body);
        foreach (Guid role in new[] { Milestone1IdentityFixture.PreparerRoleId, Milestone1IdentityFixture.PosterRoleId, Milestone1IdentityFixture.JournalPreparerRoleId, Milestone1IdentityFixture.JournalPosterRoleId })
        {
            await _access.AssignAsync(AccessControlHarness.Id(user), role);
        }

        return subject;
    }

    /// <summary>The fixture's preparer, who holds no poster role, given it as test data: the second person of the product fixture.</summary>
    private static async Task<string> PosterAsync(PipelineTestHost host)
    {
        await host.ScalarAsync(
            "INSERT INTO kernel.role_assignment (id, user_id, role_id, company_id, valid_from, assigned_by, created_at, created_by, updated_at, updated_by) " +
            $"SELECT gen_random_uuid(), '{Milestone1IdentityFixture.PreparerId}', '{Milestone1IdentityFixture.PosterRoleId}', '{AccessControlHarness.Company}', '2026-01-01', assigned_by, now(), assigned_by, now(), assigned_by FROM kernel.role_assignment LIMIT 1", Ct);
        return TestUsers.PreparerSubject;
    }

    /// <summary>SETTING.SET of the type's setting for SE01, on whatever version it has; returns the new value's id.</summary>
    private async Task<Guid> SetAsync(string type, bool on)
    {
        string key = "security.four_eyes_posting." + type.ToLowerInvariant();
        long version = Convert.ToInt64(await _access.ScalarAsync("SELECT coalesce(max(version), 0) FROM kernel.setting_value WHERE definition_key = @key", ("key", key)), System.Globalization.CultureInfo.InvariantCulture);
        CommandReply reply = await _access.PostAsync("/v1/kernel/settings/set", new { key, level = "Company", companyId = AccessControlHarness.Company, value = on ? "true" : "false" }, version, TestUsers.SettingsAdministratorSubject);
        Assert.True(reply.Status == 200, reply.Body);
        return AccessControlHarness.Id(reply);
    }

    /// <summary>Documents of the three types on one host, each command as the user it names.</summary>
    private sealed class Documents
    {
        private readonly PipelineTestHost _host;
        private int _keys;

        public Documents(PipelineTestHost host)
        {
            _host = host;
        }

        private static string Route(string type) => type switch
        {
            Adjustment => LifecycleTestData.Adjustments,
            Journal => ManualJournalTestData.Journals,
            _ => StatusChangeTestData.Changes,
        };

        private string Key() => $"four-eyes-{Interlocked.Increment(ref _keys)}-{Guid.NewGuid():N}";

        private async Task<Guid> CreatedAsync(string path, object body, string? subject)
        {
            CommandReply reply = await _host.PostAsync(path, body, Key(), subject: subject, cancellationToken: Ct);
            Assert.True(reply.Status == 200, reply.Body);
            return AccessControlHarness.Id(reply);
        }

        private async Task<Guid> ItemAsync() => (await new LifecycleTestData(_host, Ct).ItemAsync(AccessControlHarness.Unique("EYES").ToUpperInvariant())).Item;

        /// <summary>A draft adjustment of a new item, or a draft journal on two new accounts.</summary>
        public async Task<Guid> DraftAsync(string type, string subject) => type == Adjustment
            ? await CreatedAsync(Route(type), new { companyId = AccessControlHarness.Company, documentDate = LifecycleTestData.June, reasonCode = "CountDifference", warehouseId = LifecycleTestData.DefaultWarehouse, postingDate = LifecycleTestData.June, lines = new[] { ReversalTestData.Line(1, await ItemAsync(), "10", "2.00") } }, subject)
            : await CreatedAsync(Route(type), new { companyId = AccessControlHarness.Company, documentDate = LifecycleTestData.June, description = ManualJournalTestData.Text, postingDate = LifecycleTestData.June, lines = ManualJournalTestData.Pair(await AccountAsync("Expense"), await AccountAsync("Liability")) }, subject);

        private async Task<Guid> AccountAsync(string type) =>
            (await Organisation.AccountTestData.CreateAccountAsync(_host, AccessControlHarness.Unique("EY").ToUpperInvariant(), type, chart: null, cancellationToken: Ct)).Id;

        /// <summary>An item with stock, on an adjustment the first user prepared and the second posted.</summary>
        public async Task<Guid> StockedItemAsync(string preparer, string poster)
        {
            Guid item = await ItemAsync();
            Guid adjustment = await CreatedAsync(Route(Adjustment), new { companyId = AccessControlHarness.Company, documentDate = LifecycleTestData.June, reasonCode = "CountDifference", warehouseId = LifecycleTestData.DefaultWarehouse, postingDate = LifecycleTestData.June, lines = new[] { ReversalTestData.Line(1, item, "10", "2.00") } }, preparer);
            CommandReply posted = await PostAsync(Adjustment, adjustment, poster);
            Assert.True(posted.Status == 200, posted.Body);
            return item;
        }

        public Task<Guid> StatusChangeAsync(Guid item, string subject) => CreatedAsync(Route(StatusChange),
            new { companyId = AccessControlHarness.Company, documentDate = LifecycleTestData.June, reasonCode = "QualityHold", postingDate = LifecycleTestData.June, lines = new[] { StatusChangeTestData.Move(1, item, "4") } }, subject);

        /// <summary>UPDATE of the version 1 draft, with new lines.</summary>
        public async Task<CommandReply> UpdateAsync(string type, Guid id, Guid stocked, string subject)
        {
            object body = type switch
            {
                Adjustment => new { documentDate = LifecycleTestData.June, reasonCode = "CountDifference", warehouseId = LifecycleTestData.DefaultWarehouse, postingDate = LifecycleTestData.June, lines = new[] { ReversalTestData.Line(1, await ItemAsync(), "7", "2.00") } },
                Journal => new { documentDate = LifecycleTestData.June, description = "Changed", postingDate = LifecycleTestData.June, lines = ManualJournalTestData.Pair(await AccountAsync("Expense"), await AccountAsync("Liability"), "70") },
                _ => new { documentDate = LifecycleTestData.June, reasonCode = "QualityHold", postingDate = LifecycleTestData.June, lines = new[] { StatusChangeTestData.Move(1, stocked, "3") } },
            };
            return await _host.PostAsync($"{Route(type)}/{id}/update", body, Key(), ifMatch: "\"1\"", subject: subject, cancellationToken: Ct);
        }

        public Task<CommandReply> PostAsync(string type, Guid id, string subject, long version = 1, string? key = null) =>
            _host.PostAsync($"{Route(type)}/{id}/post", null, key ?? Key(), ifMatch: $"\"{version}\"", subject: subject, cancellationToken: Ct);

        public Task<CommandReply> ReverseAsync(string type, Guid id, string subject, long version) =>
            _host.PostAsync($"{Route(type)}/{id}/reverse", new { postingDate = ReversalTestData.July, reason = "Wrong" }, Key(), ifMatch: $"\"{version}\"", subject: subject, cancellationToken: Ct);

        /// <summary>The refusal names no user, and the document, the ledgers, the audit trail and the outbox are as they were.</summary>
        public async Task AssertRefusedAsync(CommandReply reply, string type, Guid id, long version)
        {
            Assert.Equal((422, "R-SEC-03", "four_eyes_required"), (reply.Status, reply.RuleId, reply.Code));
            foreach (string column in new[] { "created_by", "updated_by" })
            {
                Assert.DoesNotContain(((Guid)(await _host.ScalarAsync($"SELECT {column} FROM kernel.document WHERE id = @id", Ct, ("id", id)))!).ToString(), reply.Body, StringComparison.Ordinal);
            }

            Assert.Equal($"Draft|{version}|f", await _host.ScalarAsync("SELECT concat_ws('|', status, version, document_number IS NOT NULL) FROM kernel.document WHERE id = @id", Ct, ("id", id)));
            Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.journal_entry WHERE source_document_id = @id", Ct, ("id", id)));
            Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.audit_event WHERE entity_id = @id AND command_name = @name", Ct, ("id", id), ("name", type + ".POST")));
        }
    }
}
