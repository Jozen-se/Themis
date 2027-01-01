using Npgsql;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Identity;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Identity;
using Themis.Kernel.Organisation;
using Themis.Kernel.Persistence.Seeding;
using Themis.Kernel.Primitives;
using Themis.Kernel.Settings;

namespace Themis.Integration.Tests.Identity;

/// <summary>
/// Milestone 1 step 4 (approved brief): the security tables exist with their grants (I-14), the permission catalogue
/// and the identity fixture are seeded idempotently with audit events under the system user (R-AUD-01), the two
/// foreign keys to the user are validated, the catalogue in the database equals the catalogue in code in both
/// directions, and a fixture that combines a conflict pair is refused (R-SEC-02).
/// RT-25 (RR-149): the class reads a database of its own, so what it finds does not depend on the class that ran before.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class IdentityFixtureTests : IClassFixture<SeededDatabase>
{
    private const string InsufficientPrivilege = "42501";
    private const string ForeignKeyViolation = "23503";

    private readonly SeededDatabase _db;
    private readonly PostgresFixture _server;

    public IdentityFixtureTests(SeededDatabase db, PostgresFixture server)
    {
        _db = db;
        _server = server;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task RR_101_the_fixture_holds_the_system_user_the_clerk_the_preparer_the_settings_and_organisation_administrators_their_roles_the_owner_roles_and_their_assignments_in_SE01()
    {
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_db.SuperuserConnectionString, Ct);

        // The system user, the clerk, the preparer, the settings administrator (RR-101) and the organisation administrator (milestone 2 step 3).
        Assert.Equal(5L, await ScalarAsync(connection, "SELECT count(*) FROM kernel.user_account"));
        Assert.Equal("Active", await ScalarAsync(connection, "SELECT status FROM kernel.user_account WHERE id = @id", ("id", WellKnownUsers.System.Value)));
        Assert.Equal(true, await ScalarAsync(connection, "SELECT is_service_account FROM kernel.user_account WHERE id = @id", ("id", WellKnownUsers.System.Value)));
        Assert.Equal(WellKnownUsers.SystemSubject, await ScalarAsync(connection, "SELECT external_subject FROM kernel.user_account WHERE id = @id", ("id", WellKnownUsers.System.Value)));
        Assert.Equal(Milestone1IdentityFixture.ClerkSubject, await ScalarAsync(connection, "SELECT external_subject FROM kernel.user_account WHERE id = @id", ("id", Milestone1IdentityFixture.ClerkId)));
        Assert.Equal(Milestone1IdentityFixture.PreparerSubject, await ScalarAsync(connection, "SELECT external_subject FROM kernel.user_account WHERE id = @id", ("id", Milestone1IdentityFixture.PreparerId)));
        Assert.Equal(Milestone1IdentityFixture.SettingsAdministratorSubject, await ScalarAsync(connection, "SELECT external_subject FROM kernel.user_account WHERE id = @id", ("id", Milestone1IdentityFixture.SettingsAdministratorId)));
        Assert.Equal(Milestone1IdentityFixture.OrganisationAdministratorSubject, await ScalarAsync(connection, "SELECT external_subject FROM kernel.user_account WHERE id = @id", ("id", Milestone1IdentityFixture.OrganisationAdministratorId)));

        // The integration tests' fixture bootstrap adds the test-only FIXTURE_TESTER role for the fixture module's touch command (FixtureSchema); the seeded rows are counted without it.
        // Since milestone 2 step 13 (D-78) also the shipped ACCESS_ADMINISTRATOR, seeded with the catalogue, and the five owner roles, which no fixture user holds.
        Assert.Equal(7L + 1L + 5L, await ScalarAsync(connection, "SELECT count(*) FROM kernel.role WHERE id <> @fixture", ("fixture", FixtureSchema.TouchRoleId)));
        // Since milestone 2 step 5 the organisation administrator also holds the seven item posting group and rule permissions (D-71),
        // since step 6 the ten fiscal year, period and number series permissions, since step 7a the eleven lifecycle permissions (P7-10),
        // since step 7b ITEM.UPDATE, ITEM_COMPANY.CREATE and ITEM_COMPANY.UPDATE, and since step 8b the eight party
        // permissions; the poster role holds INVENTORY_ADJUSTMENT.REVERSE since step 9 (P9-9), and
        // the preparer and poster roles hold the six stock status change permissions since step 10 (P10-2); the JOURNAL_PREPARER and
        // JOURNAL_POSTER roles hold four and three manual journal permissions since step 11, READ in both (P11-2); the
        // organisation administrator holds the five lot permissions since step 12 (P12-2).
        // The shipped role holds 19 permissions, five of them since release 13-2 and one since step 14 (P14-8), and the five owner roles 59 together (step 13, P13-2, P13-4), 68 since milestone 3 step 2 and 83 since step 3.
        // Milestone 3 step 2 (P32-7): the six payment terms and exchange rate permissions, held by the organisation administrator and by two owner roles, three each, and (P32-16) the three item unit permissions, held by the organisation administrator and the item owner.
        Assert.Equal(118L + 19L + 86L, await ScalarAsync(connection, "SELECT count(*) FROM kernel.role_permission WHERE role_id <> @fixture", ("fixture", FixtureSchema.TouchRoleId)));
        Assert.Equal("ACCESS_ADMINISTRATOR", await ScalarAsync(connection, "SELECT string_agg(code, ',') FROM kernel.role WHERE is_system"));
        Assert.Equal(5L, await ScalarAsync(connection, "SELECT count(*) FROM kernel.master_data_domain d JOIN kernel.role r ON r.id = d.owner_role_id AND r.code IN ('ORGANISATION_OWNER', 'CHART_OWNER', 'PARTY_OWNER', 'ITEM_OWNER', 'POSTING_PROFILE_OWNER')"));
        Assert.Equal(9L, await ScalarAsync(connection, "SELECT count(*) FROM kernel.role_assignment WHERE role_id <> @fixture", ("fixture", FixtureSchema.TouchRoleId)));
        Assert.Equal(9L, await ScalarAsync(connection, "SELECT count(*) FROM kernel.role_assignment WHERE company_id = @company AND site_id IS NULL AND valid_to IS NULL AND role_id <> @fixture", ("company", Milestone1OrganisationFixture.CompanyId), ("fixture", FixtureSchema.TouchRoleId)));
        Assert.Equal(new DateOnly(2026, 1, 1), await ScalarAsync(connection, "SELECT min(valid_from) FROM kernel.role_assignment"));
        Assert.Equal(WellKnownUsers.System.Value, await ScalarAsync(connection, "SELECT DISTINCT assigned_by FROM kernel.role_assignment"));

        // The clerk may post and create items, the preparer may do neither (step 4 brief; step 5 brief, acceptance 6).
        const string permissionsOf = "SELECT count(*) FROM kernel.role_assignment a JOIN kernel.role_permission rp ON rp.role_id = a.role_id WHERE a.user_id = @user AND rp.permission_code = @permission";
        Assert.Equal(1L, await ScalarAsync(connection, permissionsOf, ("user", Milestone1IdentityFixture.ClerkId), ("permission", "INVENTORY_ADJUSTMENT.POST")));
        Assert.Equal(0L, await ScalarAsync(connection, permissionsOf, ("user", Milestone1IdentityFixture.PreparerId), ("permission", "INVENTORY_ADJUSTMENT.POST")));
        Assert.Equal(1L, await ScalarAsync(connection, permissionsOf, ("user", Milestone1IdentityFixture.ClerkId), ("permission", "ITEM.CREATE")));
        Assert.Equal(0L, await ScalarAsync(connection, permissionsOf, ("user", Milestone1IdentityFixture.PreparerId), ("permission", "ITEM.CREATE")));
        Assert.Equal(1L, await ScalarAsync(connection, permissionsOf, ("user", Milestone1IdentityFixture.PreparerId), ("permission", "ITEM.READ")));
        // RR-101: the settings permissions belong to the settings administrator, not to the clerk.
        Assert.Equal(1L, await ScalarAsync(connection, permissionsOf, ("user", Milestone1IdentityFixture.SettingsAdministratorId), ("permission", "SETTING.SET")));
        Assert.Equal(0L, await ScalarAsync(connection, permissionsOf, ("user", Milestone1IdentityFixture.ClerkId), ("permission", "SETTING.SET")));
        Assert.Equal(0L, await ScalarAsync(connection, permissionsOf, ("user", Milestone1IdentityFixture.ClerkId), ("permission", "SETTING.READ")));
        // Milestone 2 step 3: the organisation commands belong to the organisation administrator, not to the clerk.
        Assert.Equal(1L, await ScalarAsync(connection, permissionsOf, ("user", Milestone1IdentityFixture.OrganisationAdministratorId), ("permission", "COMPANY.CREATE")));
        Assert.Equal(0L, await ScalarAsync(connection, permissionsOf, ("user", Milestone1IdentityFixture.ClerkId), ("permission", "COMPANY.CREATE")));
    }

    [Fact]
    public async Task The_permission_catalogue_in_the_database_equals_the_catalogue_in_code_in_both_directions_with_POST_Sensitive()
    {
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_db.SuperuserConnectionString, Ct);
        List<(string Code, string Risk)> rows = [];
        await using (NpgsqlCommand command = new("SELECT code, risk_level FROM kernel.permission WHERE code NOT LIKE 'FIXTURE.%' ORDER BY code COLLATE \"C\"", connection))
        await using (NpgsqlDataReader reader = await command.ExecuteReaderAsync(Ct))
        {
            while (await reader.ReadAsync(Ct))
            {
                rows.Add((reader.GetString(0), reader.GetString(1)));
            }
        }

        Assert.Equal(
            InstalledPermissions.Catalogue.Definition.Permissions.Select(p => (p.Code, p.RiskLevel.ToString())).OrderBy(p => p.Code, StringComparer.Ordinal),
            rows);
        Assert.Contains(("INVENTORY_ADJUSTMENT.POST", "Sensitive"), rows);

        List<(string A, string B)> pairs = [];
        await using (NpgsqlCommand command = new("SELECT permission_a, permission_b FROM kernel.sod_conflict ORDER BY permission_a COLLATE \"C\", permission_b COLLATE \"C\"", connection))
        await using (NpgsqlDataReader reader = await command.ExecuteReaderAsync(Ct))
        {
            while (await reader.ReadAsync(Ct))
            {
                pairs.Add((reader.GetString(0), reader.GetString(1)));
            }
        }

        Assert.Equal(InstalledPermissions.Catalogue.Definition.Conflicts.Select(c => (c.PermissionA, c.PermissionB)).Order(), pairs);
    }

    [Fact]
    public async Task R_AUD_01_every_seeded_identity_row_has_an_audit_event_under_the_system_user_and_seeding_again_changes_nothing()
    {
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_db.SuperuserConnectionString, Ct);
        const string fixtureAudit = "FROM kernel.audit_event WHERE command_name = 'SYSTEM.SEED_FIXTURE' AND entity_type IN ('User', 'Role', 'RolePermission', 'RoleAssignment', 'MasterDataDomain')";
        // The settings tests register test-only definitions (test.*) in the shared database through the same seeder; they are not the catalogue's.
        const string catalogueAudit = "FROM kernel.audit_event WHERE command_name = 'SYSTEM.SEED_CATALOGUE' AND NOT (entity_type = 'SettingDefinition' AND entity_id IN (SELECT id FROM kernel.setting_definition WHERE key LIKE 'test.%'))";

        // 4 users (the settings administrator since milestone 2 step 2a, RR-101; the organisation administrator since
        // milestone 2 step 3), 7 roles (JOURNAL_PREPARER and JOURNAL_POSTER since step 11), 89 role permissions (the seven account permissions since step 4, the seven item posting group
        // and rule permissions since step 5, the ten fiscal year, period and number series permissions since step 6, the eleven
        // lifecycle permissions since step 7a, 3 more since step 7b, the eight party permissions since step 8b, INVENTORY_ADJUSTMENT.REVERSE since step 9,
        // the six stock status change permissions since step 10, the seven of the two journal roles since step 11, the five lot permissions since step 12, the six of P32-7 and the three of P32-16 since milestone 3 step 2, the ten address and contact and the seven party role permissions since step 3, the three attachment permissions since step 4: 118), 9 assignments;
        // and since step 13 (D-78) the five owner roles with their permissions (59, 68 since milestone 3 step 2 and 83 since step 3) and the five master data domains.
        Assert.Equal(4L + 7L + 118L + 9L + 5L + 86L + 5L, await ScalarAsync(connection, $"SELECT count(*) {fixtureAudit}"));
        Assert.Equal(234L, await ScalarAsync(connection, $"SELECT count(DISTINCT entity_id) {fixtureAudit}"));
        // SYSTEM.SEED_CATALOGUE also covers the document type registry since step 7 (D-40): one event per type and per transition, and since milestone 3 step 1 one per status of a type (C-17).
        // The PARTY type is written by the OrganisationCommands migration (milestone 2 step 3, SYSTEM.MIGRATE), not by the catalogue seeder.
        IReadOnlyList<DocumentTypeDefinition> types = new DocumentTypeCatalogue(Themis.Migrator.Program.ModuleTypes).All;
        long registryRows = types.Count(type => type.Code != DocumentTypes.Party) + types.Sum(type => type.Statuses.Count + type.Transitions.Count);
        // Since milestone 2 step 2 it also covers the settings catalogue (D-58): one event per definition; since step 13 the shipped role, one event with its permissions (D-78, P13-4).
        Assert.Equal(InstalledPermissions.Catalogue.Definition.Permissions.Count + InstalledPermissions.Catalogue.Definition.Conflicts.Count + registryRows + SettingCatalog.Definitions.Count + 1, await ScalarAsync(connection, $"SELECT count(*) {catalogueAudit}"));
        Assert.Equal(WellKnownUsers.System.Value, await ScalarAsync(connection, $"SELECT DISTINCT user_id {fixtureAudit}"));
        Assert.Equal(1L, await ScalarAsync(connection, "SELECT count(*) FROM kernel.audit_event WHERE command_name = 'SYSTEM.MIGRATE' AND entity_type = 'User'"));
        // The external subject is a reference since release 13-2 (P13-10, D-73).
        Assert.Equal(Milestone1IdentityFixture.ClerkSubject, await ScalarAsync(connection, $"SELECT (SELECT value FROM kernel.personal_data_value WHERE id = (changes->'externalSubject'->'after'->>'ref')::uuid) {fixtureAudit} AND entity_id = @id", ("id", Milestone1IdentityFixture.ClerkId)));

        Assert.Equal(0, await Themis.Migrator.Program.RunAsync(["--connection", _db.ConnectionStringFor("themis_migrator"), "--fixture", "milestone-1"], PostgresFixture.MigratorEnvironment));

        Assert.Equal(234L, await ScalarAsync(connection, $"SELECT count(*) {fixtureAudit}"));
        Assert.Equal(5L, await ScalarAsync(connection, "SELECT count(*) FROM kernel.user_account"));
        Assert.Equal((long)InstalledPermissions.Catalogue.Definition.Permissions.Count, await ScalarAsync(connection, "SELECT count(*) FROM kernel.permission WHERE code NOT LIKE 'FIXTURE.%'"));
    }

    [Fact]
    public async Task R_AUD_01_D_78_the_catalogue_seeder_gives_the_shipped_role_the_permissions_it_lacks_keeps_its_others_and_audits_the_change_once()
    {
        // A database of its own: the test changes seeded rows that the other tests of the class count.
        await using SeededDatabase own = new(_server);
        await own.InitializeAsync();
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(own.SuperuserConnectionString, Ct);
        string[] migrator = ["--connection", own.ConnectionStringFor("themis_migrator")];
        // As a database seeded before a release that adds a permission to the role.
        await ScalarAsync(connection, "DELETE FROM kernel.role_permission WHERE permission_code = 'USER.READ' AND role_id = (SELECT id FROM kernel.role WHERE code = 'ACCESS_ADMINISTRATOR')");
        const string held = "SELECT count(*) FROM kernel.role_permission rp JOIN kernel.role r ON r.id = rp.role_id WHERE r.code = 'ACCESS_ADMINISTRATOR'";
        const string audits = "SELECT count(*) FROM kernel.audit_event a JOIN kernel.role r ON r.id = a.entity_id WHERE r.code = 'ACCESS_ADMINISTRATOR' AND a.command_name = 'SYSTEM.SEED_CATALOGUE'";
        long auditsBefore = (long)(await ScalarAsync(connection, audits))!;
        long versionBefore = (long)(await ScalarAsync(connection, "SELECT version FROM kernel.role WHERE code = 'ACCESS_ADMINISTRATOR'"))!;

        Assert.Equal(0, await Themis.Migrator.Program.RunAsync(migrator, PostgresFixture.MigratorEnvironment));
        Assert.Equal(0, await Themis.Migrator.Program.RunAsync(migrator, PostgresFixture.MigratorEnvironment));

        Assert.Equal(19L, await ScalarAsync(connection, held));
        Assert.Equal(auditsBefore + 1, await ScalarAsync(connection, audits));
        Assert.Equal(versionBefore + 1, await ScalarAsync(connection, "SELECT version FROM kernel.role WHERE code = 'ACCESS_ADMINISTRATOR'"));
    }

    [Fact]
    public async Task The_foreign_keys_from_audit_and_idempotency_records_to_the_user_are_validated_and_enforced()
    {
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_db.SuperuserConnectionString, Ct);

        Assert.Equal(true, await ScalarAsync(connection, "SELECT convalidated FROM pg_constraint WHERE conname = 'fk_audit_event_user'"));
        Assert.Equal(true, await ScalarAsync(connection, "SELECT convalidated FROM pg_constraint WHERE conname = 'fk_idempotency_record_user'"));
        Assert.Equal(0L, await ScalarAsync(connection, "SELECT count(*) FROM kernel.audit_event e LEFT JOIN kernel.user_account u ON u.id = e.user_id WHERE u.id IS NULL"));

        await using NpgsqlConnection kernel = await PostgresFixture.OpenAsync(_db.ConnectionStringFor("themis_app"), Ct);
        PostgresException orphan = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(kernel,
            "SET LOCAL ROLE themis_kernel; INSERT INTO kernel.audit_event (id, command_id, occurred_at, user_id, command_name, entity_type, entity_id, changes) VALUES (gen_random_uuid(), gen_random_uuid(), now(), gen_random_uuid(), 'TEST.ORPHAN', 'Test', gen_random_uuid(), '{}')"));
        Assert.Equal(ForeignKeyViolation, orphan.SqlState);
    }

    [Fact]
    public async Task I_14_the_kernel_role_reads_every_security_table_writes_users_roles_and_assignments_only_and_deletes_only_D_78_role_permissions()
    {
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_db.ConnectionStringFor("themis_app"), Ct);
        foreach (string table in new[] { "user_account", "permission", "role", "role_permission", "role_assignment", "sod_conflict" })
        {
            Assert.NotNull(await ScalarAsync(connection, $"SET LOCAL ROLE themis_kernel; SELECT count(*) FROM kernel.{table}"));
            if (table == "role_permission")
            {
                // Milestone 2 step 13 (P13-6): ROLE.SET_PERMISSIONS replaces a role's rows, so this table alone may be deleted from.
                Assert.Equal(0, await ExecuteAsync(connection, "SET LOCAL ROLE themis_kernel; DELETE FROM kernel.role_permission WHERE false"));
                continue;
            }

            PostgresException refused = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection, $"SET LOCAL ROLE themis_kernel; DELETE FROM kernel.{table} WHERE false"));
            Assert.Equal(InsufficientPrivilege, refused.SqlState);
        }

        // UPDATE is granted where a command changes rows (a user is Disabled, an assignment gets its valid_to), and refused to the fixture role.
        foreach (string table in new[] { "user_account", "role", "role_permission", "role_assignment" })
        {
            Assert.Equal(0, await ExecuteAsync(connection, $"SET LOCAL ROLE themis_kernel; UPDATE kernel.{table} SET id = id WHERE false"));
        }

        PostgresException fixture = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection, "SET LOCAL ROLE themis_fixture; SELECT count(*) FROM kernel.user_account"));
        Assert.Equal(InsufficientPrivilege, fixture.SqlState);
    }

    [Theory]
    [InlineData("permission")]
    [InlineData("sod_conflict")]
    public async Task RR_64_P13_9_the_kernel_role_reads_a_system_catalogue_and_is_refused_UPDATE_and_DELETE_on_it_and_INSERT_too_except_of_a_conflict_pair(string table)
    {
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_db.ConnectionStringFor("themis_app"), Ct);
        string system = WellKnownUsers.System.Value.ToString();
        string insert = table == "permission"
            ? $"INSERT INTO kernel.permission (id, code, risk_level, created_at, created_by, updated_at, updated_by) VALUES (gen_random_uuid(), 'RR64.PROBE', 'Normal', now(), '{system}', now(), '{system}')"
            : $"INSERT INTO kernel.sod_conflict (id, permission_a, permission_b, created_at, created_by, updated_at, updated_by) VALUES (gen_random_uuid(), 'A.X', 'B.Y', now(), '{system}', now(), '{system}')";

        Assert.True((long)(await ScalarAsync(connection, $"SET LOCAL ROLE themis_kernel; SELECT count(*) FROM kernel.{table}"))! > 0);
        PostgresException updated = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection, $"SET LOCAL ROLE themis_kernel; UPDATE kernel.{table} SET id = id WHERE false"));
        PostgresException deleted = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection, $"SET LOCAL ROLE themis_kernel; DELETE FROM kernel.{table} WHERE false"));
        Assert.Equal((InsufficientPrivilege, InsufficientPrivilege), (updated.SqlState, deleted.SqlState));

        // SOD_CONFLICT.CREATE inserts pairs since release 13-2; the permission catalogue stays the migrator's. Every statement here is rolled back.
        Exception? inserted = await Record.ExceptionAsync(() => ExecuteAsync(connection, $"SET LOCAL ROLE themis_kernel; {insert}"));
        if (table == "permission")
        {
            Assert.Equal(InsufficientPrivilege, Assert.IsType<PostgresException>(inserted).SqlState);
        }
        else
        {
            Assert.Null(inserted);
        }
    }

    [Fact]
    public async Task R_SEC_02_a_fixture_whose_role_combines_a_conflict_pair_is_refused_and_nothing_is_written()
    {
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_db.SuperuserConnectionString, Ct);
        long rolesBefore = (long)(await ScalarAsync(connection, "SELECT count(*) FROM kernel.role"))!;
        RoleDefinition conflicting = new(Guid.NewGuid(), Code.From("CONFLICTING"), "Reopens and posts", ["FISCAL_PERIOD.REOPEN", "MANUAL_JOURNAL.POST"]);
        IdentityFixtureDefinition fixture = new([], [conflicting], []);

        Result<int> refused = await IdentitySeeder.ApplyFixtureAsync(
            _db.ConnectionStringFor("themis_migrator"), fixture,
            definition => SegregationOfDuties.CheckFixture(definition, InstalledPermissions.Catalogue.Definition),
            TimeProvider.System.GetUtcNow(), WellKnownUsers.System, Ct);

        Assert.True(refused.IsFailure);
        Assert.Equal("R-SEC-02", refused.Primary!.RuleId);
        Assert.Equal(rolesBefore, await ScalarAsync(connection, "SELECT count(*) FROM kernel.role"));
    }

    [Fact]
    public async Task The_database_keeps_the_security_model_consistent()
    {
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_db.ConnectionStringFor("themis_migrator"), Ct);
        string system = WellKnownUsers.System.Value.ToString();

        // A role permission must name a catalogue permission; an assignment's site must belong to its company; valid_to follows valid_from; a pair is stored in order.
        PostgresException unknownPermission = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection,
            $"INSERT INTO kernel.role_permission (id, role_id, permission_code, created_at, created_by, updated_at, updated_by) VALUES (gen_random_uuid(), '{Milestone1IdentityFixture.PosterRoleId}', 'NO.SUCH', now(), '{system}', now(), '{system}')"));
        Assert.Equal(ForeignKeyViolation, unknownPermission.SqlState);
        PostgresException foreignSite = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection,
            $"INSERT INTO kernel.role_assignment (id, user_id, role_id, company_id, site_id, valid_from, assigned_by, created_at, created_by, updated_at, updated_by) VALUES (gen_random_uuid(), '{Milestone1IdentityFixture.ClerkId}', '{Milestone1IdentityFixture.PosterRoleId}', '{Milestone1OrganisationFixture.CompanyId}', gen_random_uuid(), '2026-01-01', '{system}', now(), '{system}', now(), '{system}')"));
        Assert.Equal(ForeignKeyViolation, foreignSite.SqlState);
        PostgresException backwards = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection,
            $"INSERT INTO kernel.role_assignment (id, user_id, role_id, company_id, valid_from, valid_to, assigned_by, created_at, created_by, updated_at, updated_by) VALUES (gen_random_uuid(), '{Milestone1IdentityFixture.ClerkId}', '{Milestone1IdentityFixture.PosterRoleId}', '{Milestone1OrganisationFixture.CompanyId}', '2026-02-01', '2026-01-01', '{system}', now(), '{system}', now(), '{system}')"));
        Assert.Equal("23514", backwards.SqlState);
        PostgresException unordered = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection,
            $"INSERT INTO kernel.sod_conflict (id, permission_a, permission_b, created_at, created_by, updated_at, updated_by) VALUES (gen_random_uuid(), 'B.X', 'A.Y', now(), '{system}', now(), '{system}')"));
        Assert.Equal("23514", unordered.SqlState);
    }

    private static async Task<object?> ScalarAsync(NpgsqlConnection connection, string sql, params (string Name, object Value)[] parameters)
    {
        await using NpgsqlCommand command = new(sql, connection);
        foreach ((string name, object value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        object? result = await command.ExecuteScalarAsync(Ct);
        return result is DBNull ? null : result;
    }

    private static async Task<int> ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(Ct);
        await using NpgsqlCommand command = new(sql, connection, transaction);
        int rows = await command.ExecuteNonQueryAsync(Ct);
        await transaction.RollbackAsync(Ct);
        return rows;
    }
}
