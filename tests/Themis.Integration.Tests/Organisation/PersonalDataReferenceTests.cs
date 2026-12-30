using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Identity;
using Themis.Kernel.Organisation;
using Themis.Kernel.Persistence.UnitOfWork;
using Themis.Kernel.Primitives;

namespace Themis.Integration.Tests.Organisation;

/// <summary>
/// Personal data by reference (milestone 2 step 8a, "Tests, Step 8a"; D-66, D-73, P8-3, P8-4, P8-6, P8-14, P8-17): the
/// company commands and the seeder write one kernel.personal_data_value row per classified value that is not null and a
/// reference in the audit entry; the resolver answers value, restricted or erased; the table refuses everything but
/// erasure, also to its owner; the party keys equal DuplicateKeys; and the migrator refuses a database with a plain
/// value. The leak guard (<see cref="PersonalDataLeakGuard"/>) checks every test class's audit and outbox rows.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class PersonalDataReferenceTests : IAsyncLifetime
{
    private const string CheckViolation = "23514";
    private const string InsufficientPrivilege = "42501";

    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;

    public PersonalDataReferenceTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _db.TruncateAsync(Ct);
        _host = await PipelineTestHost.StartAsync(_db);
    }

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task D_66_P8_3_COMPANY_CREATE_writes_one_value_row_per_classified_value_that_is_not_null_for_the_Company_and_its_Party_and_P8_6_the_keys_equal_DuplicateKeys()
    {
        CommandReply created = await _host.PostAsync(OrganisationBodies.Companies, OrganisationBodies.Company("PD01"), "pd-create", cancellationToken: Ct);
        CommandReply withoutVat = await _host.PostAsync(OrganisationBodies.Companies, OrganisationBodies.Company("PD02", legalName: TestPersonalData.Name("No Vat Bolts AB"), organisationNumber: TestPersonalData.OrganisationNumber("556677-0002"), vatNumber: null), "pd-create-novat", cancellationToken: Ct);
        Assert.True(created.Status == 200, created.Body);
        Assert.True(withoutVat.Status == 200, withoutVat.Body);
        Guid company = created.Json!["id"]!.GetValue<Guid>();
        Guid party = created.Json["partyId"]!.GetValue<Guid>();
        Guid companyWithoutVat = withoutVat.Json!["id"]!.GetValue<Guid>();

        // One row per classified value, each with the entity, the field, the value and no erasure.
        Assert.Equal(
            [("legalName", TestPersonalData.CompanyLegalName), ("organisationNumber", TestPersonalData.CompanyOrganisationNumber), ("vatNumber", TestPersonalData.CompanyVatNumber)],
            await ValueRowsAsync(PersonalDataRegistry.CompanyEntity, company));
        Assert.Equal(
            [("name", TestPersonalData.CompanyLegalName), ("organisationNumber", TestPersonalData.CompanyOrganisationNumber), ("vatNumber", TestPersonalData.CompanyVatNumber)],
            await ValueRowsAsync(PersonalDataRegistry.PartyEntity, party));
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.personal_data_value WHERE entity_id = ANY(@ids) AND (erased_at IS NOT NULL OR value IS NULL OR created_at IS NULL)", Ct, ("ids", new[] { company, party })));

        // Each audited value is the reference to its row; a null stays null and writes no row.
        Assert.Equal(TestPersonalData.CompanyLegalName, await ReferencedAsync("COMPANY.CREATE", company, "legalName", "after"));
        Assert.Equal(TestPersonalData.CompanyVatNumber, await ReferencedAsync("COMPANY.CREATE", party, "vatNumber", "after"));
        Assert.Equal("null", await _host.ScalarAsync("SELECT jsonb_typeof(changes->'vatNumber'->'after') FROM kernel.audit_event WHERE command_name = 'COMPANY.CREATE' AND entity_id = @id", Ct, ("id", companyWithoutVat)));
        Assert.Equal(["legalName", "organisationNumber"], (await ValueRowsAsync(PersonalDataRegistry.CompanyEntity, companyWithoutVat)).Select(row => row.Field));

        // P8-6: the keys COMPANY.CREATE writes are those DuplicateKeys gives for the party's values.
        Assert.Equal(
            DuplicateKeys.ForParty(CountryCode.From("SE"), TestPersonalData.CompanyOrganisationNumber, TestPersonalData.CompanyVatNumber, TestPersonalData.CompanyLegalName),
            await KeysAsync(party));
    }

    [Fact]
    public async Task D_66_COMPANY_UPDATE_of_the_legal_name_writes_a_before_and_an_after_row_for_the_Company_and_its_Party_and_an_unchanged_field_writes_none()
    {
        CommandReply created = await _host.PostAsync(OrganisationBodies.Companies, OrganisationBodies.Company("PD03"), "pd-update-create", cancellationToken: Ct);
        Guid company = created.Json!["id"]!.GetValue<Guid>();
        Guid party = created.Json["partyId"]!.GetValue<Guid>();
        await OrganisationTestUsers.GrantFixtureAdministratorAsync(_host, company, Ct);
        string renamed = TestPersonalData.Name("Nordic Bolts Renamed AB");

        CommandReply updated = await _host.PostAsync(
            OrganisationBodies.CompanyUpdate(company),
            new { legalName = renamed, organisationNumber = TestPersonalData.CompanyOrganisationNumber, vatNumber = TestPersonalData.CompanyVatNumber, countryCode = "SE", baseCurrency = "EUR", timeZone = "Europe/Stockholm", fiscalYearStartMonth = 1, chartOfAccountsId = Milestone1OrganisationFixture.ChartOfAccountsId, roundingMode = "HalfAwayFromZero", taxRoundingLevel = "Line" },
            "pd-update",
            ifMatch: "\"1\"",
            cancellationToken: Ct);

        Assert.True(updated.Status == 200, updated.Body);
        // Three rows from the create and two from the update for each entity: the before and after legal name, or party name.
        Assert.Equal(5L, await _host.ScalarAsync("SELECT count(*) FROM kernel.personal_data_value WHERE entity_id = @id", Ct, ("id", company)));
        Assert.Equal(5L, await _host.ScalarAsync("SELECT count(*) FROM kernel.personal_data_value WHERE entity_id = @id", Ct, ("id", party)));
        Assert.Equal((TestPersonalData.CompanyLegalName, renamed), (await ReferencedAsync("COMPANY.UPDATE", company, "legalName", "before"), await ReferencedAsync("COMPANY.UPDATE", company, "legalName", "after")));
        Assert.Equal((TestPersonalData.CompanyLegalName, renamed), (await ReferencedAsync("COMPANY.UPDATE", party, "name", "before"), await ReferencedAsync("COMPANY.UPDATE", party, "name", "after")));
        // The unchanged numbers are not in the update's audit entry, so they wrote no rows.
        Assert.Null(await _host.ScalarAsync("SELECT changes->'organisationNumber' FROM kernel.audit_event WHERE command_name = 'COMPANY.UPDATE' AND entity_id = @id", Ct, ("id", company)));
        Assert.Null(await _host.ScalarAsync("SELECT changes->'vatNumber' FROM kernel.audit_event WHERE command_name = 'COMPANY.UPDATE' AND entity_id = @id", Ct, ("id", party)));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.personal_data_value WHERE entity_id = @id AND field = 'organisationNumber'", Ct, ("id", company)));
        // P8-6: the keys COMPANY.UPDATE recomputes are those DuplicateKeys gives.
        Assert.Equal(DuplicateKeys.ForParty(CountryCode.From("SE"), TestPersonalData.CompanyOrganisationNumber, TestPersonalData.CompanyVatNumber, renamed), await KeysAsync(party));
        // P8-5: neither event carries a classified value.
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE payload ?| array['legalName', 'name', 'organisationNumber', 'vatNumber', 'organisationNumberNormalised', 'duplicateKey']", Ct));
    }

    [Fact]
    public async Task D_66_P8_3_the_seeded_fixture_company_and_party_hold_references_to_their_value_rows()
    {
        Assert.Equal(Milestone1OrganisationFixture.LegalName, await ReferencedAsync("SYSTEM.SEED_FIXTURE", Milestone1OrganisationFixture.CompanyId, "legalName", "after"));
        Assert.Equal(Milestone1OrganisationFixture.OrganisationNumber, await ReferencedAsync("SYSTEM.SEED_FIXTURE", Milestone1OrganisationFixture.CompanyId, "organisationNumber", "after"));
        Assert.Equal(Milestone1OrganisationFixture.VatNumber, await ReferencedAsync("SYSTEM.SEED_FIXTURE", Milestone1OrganisationFixture.CompanyId, "vatNumber", "after"));
        Assert.Equal(Milestone1OrganisationFixture.LegalName, await ReferencedAsync("SYSTEM.SEED_FIXTURE", Milestone1OrganisationFixture.CompanyPartyId, "name", "after"));
        Assert.Equal(3L, await _host.ScalarAsync("SELECT count(*) FROM kernel.personal_data_value WHERE entity_type = 'Party' AND entity_id = @id", Ct, ("id", Milestone1OrganisationFixture.CompanyPartyId)));
        Assert.Equal(3L, await _host.ScalarAsync("SELECT count(*) FROM kernel.personal_data_value WHERE entity_type = 'Company' AND entity_id = @id", Ct, ("id", Milestone1OrganisationFixture.CompanyId)));
        // The fixture audit holds no plain value, and the seeder no longer audits the derived keys (P8-3).
        Assert.Null(await _host.ScalarAsync("SELECT changes->'duplicateKey' FROM kernel.audit_event WHERE entity_id = @id", Ct, ("id", Milestone1OrganisationFixture.CompanyPartyId)));
        Assert.Null(await _host.ScalarAsync("SELECT changes->'organisationNumberNormalised' FROM kernel.audit_event WHERE entity_id = @id", Ct, ("id", Milestone1OrganisationFixture.CompanyId)));
    }

    [Fact]
    public async Task D_73_P8_14_the_resolver_returns_the_value_with_AUDIT_READ_PERSONAL_DATA_restricted_without_it_and_erased_for_both_once_the_row_is_erased()
    {
        CommandReply created = await _host.PostAsync(OrganisationBodies.Companies, OrganisationBodies.Company("PD04"), "pd-resolve", cancellationToken: Ct);
        Guid company = created.Json!["id"]!.GetValue<Guid>();
        Guid reference = (Guid)(await _host.ScalarAsync("SELECT (changes->'legalName'->'after'->>'ref')::uuid FROM kernel.audit_event WHERE command_name = 'COMPANY.CREATE' AND entity_id = @id", Ct, ("id", company)))!;
        Guid unknown = Guid.NewGuid();
        await using PersonalDataReaders readers = await PersonalDataReaders.CreateAsync(_db, Ct);
        string reader = await readers.AddReaderAsync(Ct);

        IReadOnlyDictionary<Guid, PersonalDataResolution> allowed = await ResolveAsync(reader, [reference, unknown]);
        IReadOnlyDictionary<Guid, PersonalDataResolution> restricted = await ResolveAsync(TestUsers.ClerkSubject, [reference]);

        Assert.Equal(new PersonalDataResolution(PersonalDataState.Value, TestPersonalData.CompanyLegalName), allowed[reference]);
        Assert.False(allowed.ContainsKey(unknown));
        Assert.Equal(new PersonalDataResolution(PersonalDataState.Restricted, null), restricted[reference]);

        // Erased by test data in 8a (ANONYMISE comes with step 8b): the value goes to null and erased_at is set, as the trigger allows.
        await _db.ExecuteAsSuperuserAsync($"UPDATE kernel.personal_data_value SET value = NULL, erased_at = now() WHERE id = '{reference}'", Ct);

        Assert.Equal(new PersonalDataResolution(PersonalDataState.Erased, null), (await ResolveAsync(reader, [reference]))[reference]);
        Assert.Equal(new PersonalDataResolution(PersonalDataState.Erased, null), (await ResolveAsync(TestUsers.ClerkSubject, [reference]))[reference]);
    }

    [Fact]
    public async Task P8_4_I_14_themis_kernel_cannot_delete_or_update_another_column_and_the_trigger_refuses_a_new_value_an_unerasure_delete_and_truncate_also_for_the_owner()
    {
        Guid row = Guid.NewGuid();

        await using (NpgsqlConnection app = await PostgresFixture.OpenAsync(_db.ConnectionStringFor("themis_app"), Ct))
        await using (NpgsqlTransaction transaction = await app.BeginTransactionAsync(Ct))
        {
            await ExecuteAsync(app, "SET LOCAL ROLE themis_kernel");
            await ExecuteAsync(app, $"INSERT INTO kernel.personal_data_value (id, entity_type, entity_id, field, value, created_at) VALUES ('{row}', 'Party', gen_random_uuid(), 'name', 'Planted {TestPersonalData.Sentinel}', now())");

            // Grants: no DELETE, and UPDATE only of value and erased_at.
            await AssertRefusedAsync(app, $"DELETE FROM kernel.personal_data_value WHERE id = '{row}'", InsufficientPrivilege);
            await AssertRefusedAsync(app, $"UPDATE kernel.personal_data_value SET field = 'legalName' WHERE id = '{row}'", InsufficientPrivilege);
            await AssertRefusedAsync(app, $"UPDATE kernel.personal_data_value SET entity_id = gen_random_uuid() WHERE id = '{row}'", InsufficientPrivilege);
            await AssertRefusedAsync(app, "TRUNCATE kernel.personal_data_value", InsufficientPrivilege);
            // Trigger: the value may only go to null, erased_at only from null.
            await AssertRefusedAsync(app, $"UPDATE kernel.personal_data_value SET value = 'Rewritten {TestPersonalData.Sentinel}' WHERE id = '{row}'", CheckViolation);
            await ExecuteAsync(app, $"UPDATE kernel.personal_data_value SET value = NULL, erased_at = now() WHERE id = '{row}'");
            await AssertRefusedAsync(app, $"UPDATE kernel.personal_data_value SET erased_at = NULL WHERE id = '{row}'", CheckViolation);
            await AssertRefusedAsync(app, $"UPDATE kernel.personal_data_value SET erased_at = now() + interval '1 day' WHERE id = '{row}'", CheckViolation);
            await AssertRefusedAsync(app, $"UPDATE kernel.personal_data_value SET value = 'Restored {TestPersonalData.Sentinel}' WHERE id = '{row}'", CheckViolation);
            await transaction.RollbackAsync(Ct);
        }

        // The owner role holds every privilege on the table; the trigger still refuses it.
        await using NpgsqlConnection owner = await PostgresFixture.OpenAsync(_db.ConnectionStringFor("themis_migrator"), Ct);
        await using NpgsqlTransaction ownerTransaction = await owner.BeginTransactionAsync(Ct);
        await ExecuteAsync(owner, $"INSERT INTO kernel.personal_data_value (id, entity_type, entity_id, field, value, created_at) VALUES ('{row}', 'Party', gen_random_uuid(), 'name', 'Planted {TestPersonalData.Sentinel}', now())");
        await AssertRefusedAsync(owner, $"UPDATE kernel.personal_data_value SET field = 'legalName' WHERE id = '{row}'", CheckViolation);
        await AssertRefusedAsync(owner, $"UPDATE kernel.personal_data_value SET created_at = created_at - interval '1 day' WHERE id = '{row}'", CheckViolation);
        await AssertRefusedAsync(owner, $"UPDATE kernel.personal_data_value SET value = 'Rewritten {TestPersonalData.Sentinel}' WHERE id = '{row}'", CheckViolation);
        await AssertRefusedAsync(owner, $"DELETE FROM kernel.personal_data_value WHERE id = '{row}'", CheckViolation);
        await AssertRefusedAsync(owner, "TRUNCATE kernel.personal_data_value", CheckViolation);
        await ownerTransaction.RollbackAsync(Ct);
    }

    [Fact]
    public async Task D_66_RT_23_a_personal_data_value_with_erased_at_set_and_its_value_kept_is_refused_on_insert_and_on_update_also_for_the_owner()
    {
        await using NpgsqlConnection owner = await PostgresFixture.OpenAsync(_db.ConnectionStringFor("themis_migrator"), Ct);
        await using NpgsqlTransaction transaction = await owner.BeginTransactionAsync(Ct);
        Guid row = Guid.NewGuid();
        string insert = "INSERT INTO kernel.personal_data_value (id, entity_type, entity_id, field, value, created_at, erased_at) VALUES ";
        await ExecuteAsync(owner, $"{insert}('{row}', 'Party', gen_random_uuid(), 'name', 'Planted {TestPersonalData.Sentinel}', now(), NULL)");

        foreach (string statement in new[]
        {
            $"UPDATE kernel.personal_data_value SET erased_at = now() WHERE id = '{row}'",
            $"{insert}(gen_random_uuid(), 'Party', gen_random_uuid(), 'name', 'Planted {TestPersonalData.Sentinel}', now(), now())",
        })
        {
            await transaction.SaveAsync("before", Ct);
            PostgresException refused = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(owner, statement));
            Assert.Equal((CheckViolation, "ck_personal_data_value_erased"), (refused.SqlState, refused.ConstraintName));
            await transaction.RollbackAsync("before", Ct);
        }

        // What ANONYMISE writes stays accepted.
        await ExecuteAsync(owner, $"UPDATE kernel.personal_data_value SET value = NULL, erased_at = now() WHERE id = '{row}'");
        await transaction.RollbackAsync(Ct);
    }

    [Fact]
    public async Task P8_6_D_88_the_migrated_schema_has_the_four_nullable_key_columns_and_is_sole_trader_and_no_duplicate_key_column_or_index()
    {
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_db.SuperuserConnectionString, Ct);
        List<(string Column, string Type, int? Length, string Nullable)> columns = [];
        await using (NpgsqlCommand query = new(
            "SELECT column_name, data_type, character_maximum_length, is_nullable FROM information_schema.columns WHERE table_schema = 'kernel' AND table_name = 'party' AND (column_name LIKE 'duplicate_key%' OR column_name = 'is_sole_trader') ORDER BY column_name",
            connection))
        await using (NpgsqlDataReader reader = await query.ExecuteReaderAsync(Ct))
        {
            while (await reader.ReadAsync(Ct))
            {
                columns.Add((reader.GetString(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetInt32(2), reader.GetString(3)));
            }
        }

        Assert.Equal(
            [
                ("duplicate_key_name", "character varying", (int?)260, "YES"),
                ("duplicate_key_organisation", "character varying", (int?)260, "YES"),
                // Milestone 3 step 3 (D-88): the postal key holds no country, so it is no longer than a postal code. It has no index: the name key has.
                ("duplicate_key_postal", "character varying", (int?)20, "YES"),
                ("duplicate_key_vat", "character varying", (int?)260, "YES"),
                ("is_sole_trader", "boolean", (int?)null, "NO"),
            ],
            columns);

        await using NpgsqlCommand indexes = new("SELECT string_agg(indexname, ',' ORDER BY indexname) FROM pg_indexes WHERE schemaname = 'kernel' AND tablename = 'party' AND indexname LIKE 'ix_party_duplicate_key%'", connection);
        Assert.Equal("ix_party_duplicate_key_name,ix_party_duplicate_key_organisation,ix_party_duplicate_key_vat", await indexes.ExecuteScalarAsync(Ct));
    }

    [Fact]
    public async Task P8_17_D_66_the_migrator_refuses_a_database_with_a_plain_value_in_a_registered_audit_field_with_exit_code_10()
    {
        string database = await _db.CreateSeededDatabaseAsync(Ct);
        try
        {
            string migrator = new NpgsqlConnectionStringBuilder(database) { Username = "themis_migrator", Password = PostgresFixture.TestRolePassword }.ConnectionString;

            // The seeded database holds references only, so a second run passes.
            Assert.Equal(0, await Themis.Migrator.Program.RunAsync(["--connection", migrator], PostgresFixture.MigratorEnvironment));

            await using (NpgsqlConnection connection = await PostgresFixture.OpenAsync(migrator, Ct))
            {
                await ExecuteAsync(connection, $"INSERT INTO kernel.audit_event (id, command_id, occurred_at, user_id, command_name, entity_type, entity_id, changes) VALUES (gen_random_uuid(), gen_random_uuid(), now(), '{WellKnownUsers.System.Value}', 'P8_17.PLANT', 'Party', gen_random_uuid(), '{{\"name\": {{\"before\": null, \"after\": \"Plain {TestPersonalData.Sentinel}\"}}}}')");
            }

            TextWriter original = Console.Error;
            using StringWriter captured = new();
            Console.SetError(captured);
            int exitCode;
            try
            {
                exitCode = await Themis.Migrator.Program.RunAsync(["--connection", migrator], PostgresFixture.MigratorEnvironment);
            }
            finally
            {
                Console.SetError(original);
            }

            Assert.Equal(10, exitCode);
            Assert.Contains("P8-17", captured.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            await _db.DropDatabaseAsync(database, CancellationToken.None);
        }
    }

    [Fact]
    public async Task D_66_D_78_the_migrator_refuses_a_plain_value_of_a_user_too_except_that_of_the_one_system_user()
    {
        string database = await _db.CreateSeededDatabaseAsync(Ct);
        try
        {
            string migrator = new NpgsqlConnectionStringBuilder(database) { Username = "themis_migrator", Password = PostgresFixture.TestRolePassword }.ConnectionString;
            await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(migrator, Ct);
            // Milestone 1 audited the system user in plain text; that row is the exception, and the run passes with it.
            await using (NpgsqlCommand plain = new("SELECT count(*) FROM kernel.audit_event WHERE entity_type = 'User' AND entity_id = @id AND jsonb_typeof(changes->'displayName'->'after') = 'string'", connection))
            {
                plain.Parameters.AddWithValue("id", WellKnownUsers.System.Value);
                Assert.Equal(1L, await plain.ExecuteScalarAsync(Ct));
            }

            Assert.Equal(0, await Themis.Migrator.Program.RunAsync(["--connection", migrator], PostgresFixture.MigratorEnvironment));

            await ExecuteAsync(connection, $"INSERT INTO kernel.audit_event (id, command_id, occurred_at, user_id, command_name, entity_type, entity_id, changes) VALUES (gen_random_uuid(), gen_random_uuid(), now(), '{WellKnownUsers.System.Value}', 'D78.PLANT', 'User', gen_random_uuid(), '{{\"displayName\": {{\"before\": null, \"after\": \"Plain {TestPersonalData.Sentinel}\"}}}}')");

            Assert.Equal(10, await Themis.Migrator.Program.RunAsync(["--connection", migrator], PostgresFixture.MigratorEnvironment));
        }
        finally
        {
            await _db.DropDatabaseAsync(database, CancellationToken.None);
        }
    }

    [Fact]
    public async Task RR_157_D_66_the_migrator_accepts_a_database_whose_earlier_user_events_hold_the_external_subject_as_plain_text_and_still_refuses_a_plain_display_name()
    {
        string database = await _db.CreateSeededDatabaseAsync(Ct);
        try
        {
            string migrator = new NpgsqlConnectionStringBuilder(database) { Username = "themis_migrator", Password = PostgresFixture.TestRolePassword }.ConnectionString;
            await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(migrator, Ct);
            async Task PlantAsync(string changes) =>
                await ExecuteAsync(connection, $"INSERT INTO kernel.audit_event (id, command_id, occurred_at, user_id, command_name, entity_type, entity_id, changes) VALUES (gen_random_uuid(), gen_random_uuid(), now(), '{WellKnownUsers.System.Value}', 'USER.CREATE', 'User', gen_random_uuid(), '{changes}')");

            await PlantAsync("{\"externalSubject\": {\"before\": null, \"after\": \"user-of-13-1\"}}");
            Assert.Equal(0, await Themis.Migrator.Program.RunAsync(["--connection", migrator], PostgresFixture.MigratorEnvironment));

            await PlantAsync("{\"externalSubject\": {\"before\": null, \"after\": \"user-of-13-1\"}, \"displayName\": {\"before\": null, \"after\": \"Plain\"}}");
            Assert.Equal(10, await Themis.Migrator.Program.RunAsync(["--connection", migrator], PostgresFixture.MigratorEnvironment));
        }
        finally
        {
            await _db.DropDatabaseAsync(database, CancellationToken.None);
        }
    }

    [Fact]
    public async Task D_66_the_leak_guard_finds_a_fixture_organisation_number_respelled_with_other_spaces_and_hyphens()
    {
        Guid planted = Guid.NewGuid();
        await _db.ExecuteAsMigratorAsync($"INSERT INTO kernel.audit_event (id, command_id, occurred_at, user_id, command_name, entity_type, entity_id, changes) VALUES ('{planted}', gen_random_uuid(), now(), '{WellKnownUsers.System.Value}', 'D66.PLANT', 'Planted', gen_random_uuid(), '{{\"note\": {{\"before\": null, \"after\": \"5555 5555-55\"}}}}')", Ct);
        try
        {
            string? found = await PersonalDataLeakGuard.FindAsync(_db, Ct);
            Assert.NotNull(found);
            Assert.Contains("D66.PLANT", found, StringComparison.Ordinal);
            Assert.Contains("5555555555", found, StringComparison.Ordinal);
        }
        finally
        {
            // D-60: audit events are insert-only even for the table owner, so the planted row goes through the cleanup seam.
            await _db.CleanupAsync($"DELETE FROM kernel.audit_event WHERE id = '{planted}'", CancellationToken.None);
        }

        Assert.Null(await PersonalDataLeakGuard.FindAsync(_db, Ct));
    }

    // ---- helpers --------------------------------------------------------------------------------------------------

    private async Task<IReadOnlyDictionary<Guid, PersonalDataResolution>> ResolveAsync(string subject, IReadOnlyCollection<Guid> ids)
    {
        await using AsyncServiceScope scope = _host.Services.CreateAsyncScope();
        IAccessControl access = scope.ServiceProvider.GetRequiredService<IAccessControl>();
        IPersonalDataResolver resolver = scope.ServiceProvider.GetRequiredService<IPersonalDataResolver>();
        await using NpgsqlDataSource dataSource = NpgsqlDataSource.Create(_db.ConnectionStringFor("themis_app"));
        await using NpgsqlUnitOfWork unitOfWork = await NpgsqlUnitOfWork.BeginAsync(dataSource, Ct, installationContext: true);
        Result<Principal> principal = await access.ResolvePrincipalAsync(unitOfWork, new AuthenticatedSubject(subject), Ct);
        Assert.True(principal.IsSuccess);
        IReadOnlyDictionary<Guid, PersonalDataResolution> answers = await resolver.ResolveAsync(unitOfWork, principal.Value, ids, TimeProvider.System.GetUtcNow(), Ct);
        // RR-62: the resolver hands the connection back as themis_app.
        Assert.Null(unitOfWork.CurrentRole);
        await unitOfWork.RollbackAsync(Ct);
        return answers;
    }

    private async Task<List<(string Field, string? Value)>> ValueRowsAsync(string entityType, Guid entityId)
    {
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_db.SuperuserConnectionString, Ct);
        await using NpgsqlCommand query = new("SELECT field, value FROM kernel.personal_data_value WHERE entity_type = @type AND entity_id = @id ORDER BY field", connection);
        query.Parameters.AddWithValue("type", entityType);
        query.Parameters.AddWithValue("id", entityId);
        List<(string Field, string? Value)> rows = [];
        await using NpgsqlDataReader reader = await query.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            rows.Add((reader.GetString(0), reader.IsDBNull(1) ? null : reader.GetString(1)));
        }

        return rows;
    }

    /// <summary>The value the D-66 reference of one audited field points to, from the one audit event of the command and entity.</summary>
    private async Task<string?> ReferencedAsync(string command, Guid entityId, string field, string side) =>
        (string?)await _host.ScalarAsync(
            "SELECT v.value FROM kernel.audit_event a JOIN kernel.personal_data_value v ON v.id = (a.changes -> @field -> @side ->> 'ref')::uuid AND v.entity_id = a.entity_id AND v.field = @field WHERE a.command_name = @command AND a.entity_id = @id",
            Ct, ("field", field), ("side", side), ("command", command), ("id", entityId));

    private async Task<DuplicateKeySet> KeysAsync(Guid party) =>
        new(
            (string?)await _host.ScalarAsync("SELECT duplicate_key_organisation FROM kernel.party WHERE id = @id", Ct, ("id", party)),
            (string?)await _host.ScalarAsync("SELECT duplicate_key_vat FROM kernel.party WHERE id = @id", Ct, ("id", party)),
            (string?)await _host.ScalarAsync("SELECT duplicate_key_name FROM kernel.party WHERE id = @id", Ct, ("id", party)));

    /// <summary>Runs the statement in a savepoint and expects the SQLSTATE; the transaction stays usable.</summary>
    private static async Task AssertRefusedAsync(NpgsqlConnection connection, string sql, string sqlState)
    {
        await ExecuteAsync(connection, "SAVEPOINT probe");
        PostgresException error = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(connection, sql));
        Assert.Equal((sql, sqlState), (sql, error.SqlState));
        if (sqlState == CheckViolation)
        {
            Assert.Equal("ct_personal_data_value_immutable", error.ConstraintName);
        }

        await ExecuteAsync(connection, "ROLLBACK TO SAVEPOINT probe");
    }

    private static async Task ExecuteAsync(NpgsqlConnection connection, string sql)
    {
        await using NpgsqlCommand command = new(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }
}

/// <summary>
/// The users who may read personal data (milestone 2 step 8a, D-73), written as test data like <see cref="Posting.SoftClosedPosters"/>
/// and removed on dispose: a test-only role holding AUDIT.READ_PERSONAL_DATA, assigned in SE01, which satisfies the resolver's
/// installation-scope check (D-70). The production fixture never grants the permission; its commands come with step 13.
/// </summary>
internal sealed class PersonalDataReaders : IAsyncDisposable
{
    private readonly PostgresFixture _db;
    private readonly List<Guid> _users = [];
    private readonly Guid _role = Guid.NewGuid();

    private PersonalDataReaders(PostgresFixture db)
    {
        _db = db;
    }

    public static async Task<PersonalDataReaders> CreateAsync(PostgresFixture db, CancellationToken cancellationToken)
    {
        PersonalDataReaders readers = new(db);
        string system = WellKnownUsers.System.Value.ToString();
        string audit = $"now(), '{system}', now(), '{system}'";
        string code = "PERSONAL_DATA_READER_" + readers._role.ToString("N")[..8].ToUpperInvariant();
        await db.ExecuteAsMigratorAsync(
            $"INSERT INTO kernel.role (id, code, name, created_at, created_by, updated_at, updated_by) VALUES ('{readers._role}', '{code}', 'Personal data reader (test only)', {audit}); " +
            $"INSERT INTO kernel.role_permission (id, role_id, permission_code, created_at, created_by, updated_at, updated_by) VALUES (gen_random_uuid(), '{readers._role}', '{PermissionCatalog.AuditReadPersonalData}', {audit})",
            cancellationToken);
        return readers;
    }

    /// <summary>A user holding the test role company-wide in SE01; returns the token subject.</summary>
    public async Task<string> AddReaderAsync(CancellationToken cancellationToken)
    {
        Guid user = Guid.NewGuid();
        string subject = "pdreader-" + Guid.NewGuid().ToString("N");
        string system = WellKnownUsers.System.Value.ToString();
        await _db.ExecuteAsMigratorAsync($"INSERT INTO kernel.user_account (id, external_subject, display_name, is_service_account, status, created_at, created_by, updated_at, updated_by) VALUES ('{user}', '{subject}', 'Personal data reader', false, 'Active', now(), '{system}', now(), '{system}')", cancellationToken);
        _users.Add(user);
        await _db.ExecuteAsMigratorAsync(
            "INSERT INTO kernel.role_assignment (id, user_id, role_id, company_id, site_id, valid_from, valid_to, assigned_by, created_at, created_by, updated_at, updated_by) " +
            $"VALUES ('{Guid.NewGuid()}', '{user}', '{_role}', '{Milestone1OrganisationFixture.CompanyId}', NULL, '2026-01-01', NULL, '{system}', now(), '{system}', now(), '{system}')",
            cancellationToken);
        return subject;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (Guid user in _users)
        {
            await _db.ExecuteAsMigratorAsync($"DELETE FROM kernel.role_assignment WHERE user_id = '{user}'; DELETE FROM kernel.user_account WHERE id = '{user}'", CancellationToken.None);
        }

        await _db.ExecuteAsMigratorAsync($"DELETE FROM kernel.role_assignment WHERE role_id = '{_role}'; DELETE FROM kernel.role_permission WHERE role_id = '{_role}'; DELETE FROM kernel.role WHERE id = '{_role}'", CancellationToken.None);
    }
}
