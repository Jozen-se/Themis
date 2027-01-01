using System.Text.RegularExpressions;
using Npgsql;
using Themis.Kernel.Contracts.Identity;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Identity;
using Themis.Kernel.Organisation;
using Themis.Kernel.Persistence;

namespace Themis.Integration.Tests.Hardening;

/// <summary>
/// RR-39 (Build Brief, Migrations): a database built by the migrator of the git tag milestone-1 and migrated to head
/// equals a database built from scratch at head, compared on the PostgreSQL catalog (tables, columns, constraints,
/// indexes, views, functions, triggers, ownership, grants, comments). The tag's database is the committed schema-only
/// dump with the rows that migrator run wrote, audit events excepted (db/migrations/drift/milestone-1.sql); each later
/// milestone tag adds its own.
/// Also RR-44 and RR-48: the hardening migration stops on a database with overlapping fiscal periods, the migrator
/// reports the PostgreSQL error with its SQLSTATE under exit code 8, nothing is applied, and the run is safe to repeat.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed partial class MigrationDriftTests
{
    private const string HardeningMigration = "20261018232940_HardeningBackstops";
    private const string MigrationBeforeHardening = "20261018212855_ReportingStockByWarehouse";
    private const string PrefixTemplateMigration = "20261217224841_NumberSeriesPrefixTemplate";
    private const string MigrationBeforePrefixTemplate = "20261217172316_PostingProfileRuleChart";

    private const string DatabaseHardeningMigration = "20261225173634_DatabaseHardening";
    private const string MigrationBeforeDatabaseHardening = "20261224122347_FiniteDatesAndStockValueShares";

    private readonly PostgresFixture _db;

    public MigrationDriftTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task RR_39_the_milestone_1_database_migrated_to_head_has_the_same_catalog_as_a_database_built_from_scratch_and_D_69_the_retired_ACCOUNT_MAINTAIN_pair_is_deleted_with_its_audit_event()
    {
        string restored = await _db.CreateBareDatabaseAsync();
        string fresh = await _db.CreateEmptyDatabaseAsync(Ct);
        try
        {
            string dump = await File.ReadAllTextAsync(Path.Combine(DriftDirectory(), "milestone-1.sql"), Ct);
            await using (NpgsqlConnection connection = await PostgresFixture.OpenAsync(restored, Ct))
            {
                await using NpgsqlCommand restore = new(dump, connection) { CommandTimeout = 120 };
                await restore.ExecuteNonQueryAsync(Ct);
                // Milestone 3 step 1 (P31-2): stands for the repeated bootstrap an existing installation must run (docs/operations-notes.md, "Run
                // the bootstrap script again before the migrator"): what 01-roles.sql grants on a compared schema since the tag. Not the whole
                // script, because its default privilege would hide a function whose migration forgot its own REVOKE.
                await using NpgsqlCommand bootstrapSinceTheTag = new(
                    "GRANT USAGE ON SCHEMA kernel TO themis_purchasing; CREATE SCHEMA purchasing AUTHORIZATION themis_migrator; REVOKE ALL ON SCHEMA purchasing FROM PUBLIC; GRANT USAGE ON SCHEMA purchasing TO themis_purchasing", connection);
                await bootstrapSinceTheTag.ExecuteNonQueryAsync(Ct);
            }

            Assert.Equal(8L, await ScalarAsync(restored, "SELECT count(*) FROM kernel.__ef_migrations_history"));
            Assert.Equal(0, await Themis.Migrator.Program.RunAsync(["--connection", Migrator(restored)], PostgresFixture.MigratorEnvironment));
            Assert.Equal(0, await Themis.Migrator.Program.RunAsync(["--connection", Migrator(fresh)], PostgresFixture.MigratorEnvironment));

            // D-69, R-SEC-02 (step 4, planner's option a): the tag's database held the ACCOUNT.MAINTAIN pair; the head migrator
            // deletes it with its SYSTEM. audit event, and the catalogue seed after the migrations adds the four pairs that replace it.
            Assert.Equal(0L, await ScalarAsync(restored, "SELECT count(*) FROM kernel.sod_conflict WHERE permission_a = 'ACCOUNT.MAINTAIN'"));
            Assert.Equal(1L, await ScalarAsync(restored, "SELECT count(*) FROM kernel.audit_event WHERE command_name = 'SYSTEM.MIGRATE' AND entity_type = 'SodConflict' AND changes->'permissionA'->>'before' = 'ACCOUNT.MAINTAIN' AND changes->'permissionB'->>'before' = 'MANUAL_JOURNAL.POST' AND changes->'permissionA'->>'after' IS NULL AND user_id = '00000000-0000-7000-8000-000000000001'"));
            Assert.Equal(4L, await ScalarAsync(restored, "SELECT count(*) FROM kernel.sod_conflict WHERE permission_b = 'MANUAL_JOURNAL.POST' AND permission_a IN ('ACCOUNT.CREATE', 'ACCOUNT.UPDATE', 'ACCOUNT.UNBLOCK', 'ACCOUNT.REACTIVATE')"));
            Assert.Equal(0L, await ScalarAsync(fresh, "SELECT count(*) FROM kernel.sod_conflict WHERE permission_a = 'ACCOUNT.MAINTAIN'"));

            IReadOnlyList<string> migrated = await CatalogAsync(restored);
            IReadOnlyList<string> scratch = await CatalogAsync(fresh);
            Assert.True(migrated.Count > 200, "The catalog snapshot looks empty.");
            string[] onlyMigrated = [.. migrated.Except(scratch, StringComparer.Ordinal)];
            string[] onlyScratch = [.. scratch.Except(migrated, StringComparer.Ordinal)];
            Assert.True(onlyMigrated.Length == 0 && onlyScratch.Length == 0,
                $"The migrated milestone-1 database and the fresh database differ (RR-39).{Environment.NewLine}Only after migrating from the tag:{Environment.NewLine}{string.Join(Environment.NewLine, onlyMigrated)}{Environment.NewLine}Only from scratch:{Environment.NewLine}{string.Join(Environment.NewLine, onlyScratch)}");
        }
        finally
        {
            await _db.DropDatabaseAsync(restored, CancellationToken.None);
            await _db.DropDatabaseAsync(fresh, CancellationToken.None);
        }
    }

    [Fact]
    public async Task RR_44_the_hardening_migration_stops_on_overlapping_fiscal_periods_and_RR_48_the_migrator_reports_the_error_with_its_SQLSTATE_under_exit_code_8_then_applies_cleanly_once_resolved()
    {
        string database = await _db.CreateEmptyDatabaseAsync(Ct);
        try
        {
            await KernelMigrations.ApplyUpToAsync(Migrator(database), MigrationBeforeHardening, Ct);
            // The database stands at the schema before hardening, which the fixture seeder no longer writes (the company's
            // organisation_number_normalised and the PARTY series arrive with milestone 2 step 3), so the rows the overlap needs
            // are written here in that schema's shape: the party, the chart, the company and fiscal year 2026 of the fixture.
            Guid overlap = Guid.NewGuid();
            string system = WellKnownUsers.System.Value.ToString();
            string audit = $"now(), '{system}', now(), '{system}'";
            await ExecuteAsync(Migrator(database), $"INSERT INTO kernel.party (id, party_number, party_type, name, organisation_number, country_code, status, duplicate_key, created_at, created_by, updated_at, updated_by) VALUES ('{Milestone1OrganisationFixture.CompanyPartyId}', 'P-000001', 'Organisation', '{Milestone1OrganisationFixture.LegalName}', '{Milestone1OrganisationFixture.OrganisationNumber}', 'SE', 'Active', 'FIXTURE', {audit})");
            await ExecuteAsync(Migrator(database), $"INSERT INTO kernel.chart_of_accounts (id, code, name, created_at, created_by, updated_at, updated_by) VALUES ('{Milestone1OrganisationFixture.ChartOfAccountsId}', 'BAS', 'BAS-kontoplan', {audit})");
            await ExecuteAsync(Migrator(database), $"INSERT INTO kernel.company (id, code, party_id, legal_name, organisation_number, country_code, base_currency, time_zone, fiscal_year_start_month, chart_of_accounts_id, rounding_mode, tax_rounding_level, status, created_at, created_by, updated_at, updated_by) VALUES ('{Milestone1OrganisationFixture.CompanyId}', 'SE01', '{Milestone1OrganisationFixture.CompanyPartyId}', '{Milestone1OrganisationFixture.LegalName}', '{Milestone1OrganisationFixture.OrganisationNumber}', 'SE', 'SEK', 'Europe/Stockholm', 1, '{Milestone1OrganisationFixture.ChartOfAccountsId}', 'HalfAwayFromZero', 'Line', 'Active', {audit})");
            await ExecuteAsync(Migrator(database), $"INSERT INTO kernel.fiscal_year (id, company_id, code, start_date, end_date, status, created_at, created_by, updated_at, updated_by) VALUES ('{Milestone1OrganisationFixture.FiscalYearId}', '{Milestone1OrganisationFixture.CompanyId}', '2026', '2026-01-01', '2026-12-31', 'Open', {audit})");
            await ExecuteAsync(Migrator(database), $"INSERT INTO kernel.fiscal_period (id, fiscal_year_id, company_id, period_number, start_date, end_date, status, created_at, created_by, updated_at, updated_by) VALUES (gen_random_uuid(), '{Milestone1OrganisationFixture.FiscalYearId}', '{Milestone1OrganisationFixture.CompanyId}', 6, '2026-06-01', '2026-06-30', 'Open', {audit})");
            await ExecuteAsync(Migrator(database), $"INSERT INTO kernel.fiscal_period (id, fiscal_year_id, company_id, period_number, start_date, end_date, status, created_at, created_by, updated_at, updated_by) VALUES ('{overlap}', '{Milestone1OrganisationFixture.FiscalYearId}', '{Milestone1OrganisationFixture.CompanyId}', 13, '2026-06-20', '2026-07-10', 'Open', now(), '{system}', now(), '{system}')");

            (int exitCode, string error) = await RunMigratorAsync(database);

            Assert.Equal(8, exitCode);
            Assert.Contains("PostgreSQL error P0001", error, StringComparison.Ordinal);
            Assert.Contains("overlapping periods", error, StringComparison.Ordinal);
            Assert.Contains("RR-44", error, StringComparison.Ordinal);
            Assert.Equal(0L, await ScalarAsync(database, $"SELECT count(*) FROM kernel.__ef_migrations_history WHERE \"MigrationId\" = '{HardeningMigration}'"));
            Assert.Equal(0L, await ScalarAsync(database, "SELECT count(*) FROM pg_constraint WHERE conname = 'ex_fiscal_period_no_overlap'"));

            // Resolved by the operator, the same run applies the migration: every step is safe to re-run.
            await ExecuteAsync(Migrator(database), $"DELETE FROM kernel.fiscal_period WHERE id = '{overlap}'");
            (int resolvedExitCode, _) = await RunMigratorAsync(database);
            Assert.Equal(0, resolvedExitCode);
            Assert.Equal(1L, await ScalarAsync(database, "SELECT count(*) FROM pg_constraint WHERE conname = 'ex_fiscal_period_no_overlap'"));
        }
        finally
        {
            await _db.DropDatabaseAsync(database, CancellationToken.None);
        }
    }

    [Fact]
    public async Task R_AUD_01_RR_39_the_prefix_template_migration_stops_on_a_PerFiscalYear_series_of_another_type_then_sets_JE_fiscal_year_on_every_JOURNAL_ENTRY_series_with_an_audit_event_each()
    {
        // Step 6 brief, Build item 1: a database at head with the milestone 1 fixture (SE01 and its JOURNAL_ENTRY 2026 series), rolled back
        // to the migration before this one, so the data change and the guard run on rows that existed before the column did.
        string database = await _db.CreateEmptyDatabaseAsync(Ct);
        try
        {
            Assert.Equal(0, await Themis.Migrator.Program.RunAsync(["--connection", Migrator(database), "--fixture", "milestone-1"], PostgresFixture.MigratorEnvironment));
            // The fixture's MANUAL_JOURNAL series (milestone 2 step 11, P11-1) did not exist at that level, and the migration refuses its scope for every type but JOURNAL_ENTRY.
            await ExecuteAsync(Migrator(database), $"DELETE FROM kernel.number_series WHERE id = '{Themis.Kernel.Documents.Milestone1NumberSeriesFixture.ManualJournalSeriesId}'");
            // Nor did the shipped role (milestone 2 step 13, D-78): rolled back it would lose its is_system mark, and the seeder takes no role over.
            await ExecuteAsync(Migrator(database), "DELETE FROM kernel.role_permission WHERE role_id IN (SELECT id FROM kernel.role WHERE is_system); DELETE FROM kernel.role WHERE is_system");
            // Nor did the tables of the Purchasing module (milestone 3 step 5), whose foreign keys name kernel tables that the roll back drops:
            // PostgreSQL refuses to drop a table another one refers to. Only the tables of the schema purchasing go; the migrator run below applies them again.
            await ExecuteAsync(Migrator(database), "DROP TABLE purchasing.purchase_order_line, purchasing.purchase_order, purchasing.__ef_migrations_history");
            // Nor its document type, whose creation from no status a registry of that level cannot hold; the same run writes it again.
            await ExecuteAsync(Migrator(database), "DELETE FROM kernel.document_transition WHERE document_type = 'PURCHASE_ORDER'; DELETE FROM kernel.document_type_status WHERE document_type = 'PURCHASE_ORDER'; DELETE FROM kernel.document_type WHERE code = 'PURCHASE_ORDER'");
            await KernelMigrations.ApplyUpToAsync(Migrator(database), MigrationBeforePrefixTemplate, Ct);
            Assert.Equal(0L, await ScalarAsync(database, "SELECT count(*) FROM information_schema.columns WHERE table_schema = 'kernel' AND table_name = 'number_series' AND column_name = 'prefix_template'"));
            Guid series = Themis.Kernel.Documents.Milestone1NumberSeriesFixture.JournalEntrySeriesId;
            Guid otherType = Guid.NewGuid();
            string system = WellKnownUsers.System.Value.ToString();
            await ExecuteAsync(Migrator(database), "UPDATE kernel.number_series SET updated_by = '00000000-0000-7000-8000-000000000999' WHERE id = '" + series + "'");
            await ExecuteAsync(Migrator(database),
                "INSERT INTO kernel.number_series (id, company_id, document_type, scope, fiscal_year_id, prefix, padding, next_number, gapless, type_requires_gapless, created_at, created_by, updated_at, updated_by) " +
                $"VALUES ('{otherType}', '{Milestone1OrganisationFixture.CompanyId}', 'INVENTORY_ADJUSTMENT', 'PerFiscalYear', '{Milestone1OrganisationFixture.FiscalYearId}', 'IA2026-', 6, 1, false, false, now(), '{system}', now(), '{system}')");

            // The guard: a PerFiscalYear series of another type stops the migration before any change (the only approved data change is JE's).
            (int exitCode, string error) = await RunMigratorAsync(database);
            Assert.Equal(8, exitCode);
            Assert.Contains("PostgreSQL error P0001", error, StringComparison.Ordinal);
            Assert.Contains("only the JOURNAL_ENTRY template is an approved data change", error, StringComparison.Ordinal);
            Assert.Equal(0L, await ScalarAsync(database, $"SELECT count(*) FROM kernel.__ef_migrations_history WHERE \"MigrationId\" = '{PrefixTemplateMigration}'"));
            Assert.Equal(0L, await ScalarAsync(database, "SELECT count(*) FROM information_schema.columns WHERE table_schema = 'kernel' AND table_name = 'number_series' AND column_name = 'prefix_template'"));

            // Resolved by the operator, the migration applies: the JOURNAL_ENTRY series gets its template, the row's audit fields and one
            // SYSTEM.MIGRATE audit event (R-AUD-01); the Continuous series get none, and the check holds afterwards.
            await ExecuteAsync(Migrator(database), $"DELETE FROM kernel.number_series WHERE id = '{otherType}'");
            (int resolvedExitCode, string resolvedError) = await RunMigratorAsync(database);
            Assert.True(resolvedExitCode == 0, resolvedError);
            Assert.Equal("JE{fiscal_year}-", await ScalarAsync(database, $"SELECT prefix_template FROM kernel.number_series WHERE id = '{series}'"));
            Assert.Equal(Guid.Parse(system), await ScalarAsync(database, $"SELECT updated_by FROM kernel.number_series WHERE id = '{series}'"));
            Assert.Equal(0L, await ScalarAsync(database, "SELECT count(*) FROM kernel.number_series WHERE scope = 'Continuous' AND prefix_template IS NOT NULL"));
            Assert.Equal(1L, await ScalarAsync(database,
                "SELECT count(*) FROM kernel.audit_event WHERE command_name = 'SYSTEM.MIGRATE' AND entity_type = 'NumberSeries' AND entity_id = '" + series + "' " +
                $"AND user_id = '{system}' AND changes->'prefixTemplate'->>'before' IS NULL AND changes->'prefixTemplate'->>'after' = 'JE{{fiscal_year}}-'"));
            Assert.Equal(1L, await ScalarAsync(database, "SELECT count(*) FROM pg_constraint WHERE conname = 'ck_number_series_prefix_template'"));
        }
        finally
        {
            await _db.DropDatabaseAsync(database, CancellationToken.None);
        }
    }

    [Fact]
    public async Task R_SEC_02_RT_23_a_conflict_pair_is_ordered_as_the_code_orders_it_under_a_linguistic_collation_and_the_migration_stops_on_a_pair_in_the_other_order()
    {
        // Audit probe P09h: ordinally '.' sorts before '_', so the code writes ITEM.UPDATE first; the linguistic order is the other way round.
        const string First = "ITEM.UPDATE";
        const string Second = "ITEM_COMPANY.UPDATE";
        SodConflictDefinition pair = PermissionCatalog.Pair(Second, First);
        Assert.Equal((First, Second), (pair.PermissionA, pair.PermissionB));

        string system = WellKnownUsers.System.Value.ToString();
        string audit = $"now(), '{system}', now(), '{system}'";
        string InsertPair(string a, string b) => $"INSERT INTO kernel.sod_conflict (id, permission_a, permission_b, created_at, created_by, updated_at, updated_by) VALUES (gen_random_uuid(), '{a}', '{b}', {audit})";
        string database = await _db.CreateEmptyDatabaseAsync(Ct, linguisticCollation: true);
        try
        {
            Assert.Equal(true, await ScalarAsync(database, $"SELECT '{Second}' < '{First}'"));
            await KernelMigrations.ApplyUpToAsync(Migrator(database), MigrationBeforeDatabaseHardening, Ct);
            foreach (string code in new[] { First, Second })
            {
                await ExecuteAsync(Migrator(database), $"INSERT INTO kernel.permission (id, code, risk_level, created_at, created_by, updated_at, updated_by) VALUES (gen_random_uuid(), '{code}', 'Normal', {audit})");
            }

            // The finding: the check before this migration refuses the pair as the code orders it, and takes it only the other way round.
            PostgresException before = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(Migrator(database), InsertPair(First, Second)));
            Assert.Equal("ck_sod_conflict_order", before.ConstraintName);
            await ExecuteAsync(Migrator(database), InsertPair(Second, First));

            // The guard names the pair and applies nothing.
            (int exitCode, string error) = await RunMigratorAsync(database);
            Assert.Equal(8, exitCode);
            Assert.Contains("PostgreSQL error P0001", error, StringComparison.Ordinal);
            Assert.Contains($"{Second} / {First}", error, StringComparison.Ordinal);
            Assert.Equal(0L, await ScalarAsync(database, $"SELECT count(*) FROM kernel.__ef_migrations_history WHERE \"MigrationId\" = '{DatabaseHardeningMigration}'"));
            Assert.Equal(0L, await ScalarAsync(database, "SELECT count(*) FROM pg_proc WHERE pronamespace = 'kernel'::regnamespace AND array_to_string(proconfig, ';') LIKE '%pg_temp%'"));

            // Resolved by the operator, the same run applies it, and from then on the database orders a pair as the code does.
            await ExecuteAsync(Migrator(database), "DELETE FROM kernel.sod_conflict");
            (int resolvedExitCode, string resolvedError) = await RunMigratorAsync(database);
            Assert.True(resolvedExitCode == 0, resolvedError);
            PostgresException reversed = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(Migrator(database), InsertPair(Second, First)));
            Assert.Equal("ck_sod_conflict_order", reversed.ConstraintName);
            await ExecuteAsync(Migrator(database), InsertPair(First, Second));
        }
        finally
        {
            await _db.DropDatabaseAsync(database, CancellationToken.None);
        }
    }

    private static readonly SemaphoreSlim ConsoleLock = new(1, 1);

    /// <summary>Runs the migrator in process with its error output captured.</summary>
    private static async Task<(int ExitCode, string Error)> RunMigratorAsync(string database)
    {
        await ConsoleLock.WaitAsync(Ct);
        TextWriter original = Console.Error;
        try
        {
            await using StringWriter captured = new();
            Console.SetError(captured);
            int exitCode = await Themis.Migrator.Program.RunAsync(["--connection", Migrator(database)], PostgresFixture.MigratorEnvironment);
            Console.SetError(original);
            return (exitCode, captured.ToString());
        }
        finally
        {
            Console.SetError(original);
            ConsoleLock.Release();
        }
    }

    private static string Migrator(string connectionString) => new NpgsqlConnectionStringBuilder(connectionString) { Username = "themis_migrator", Password = PostgresFixture.TestRolePassword }.ConnectionString;

    private static async Task<object?> ScalarAsync(string connectionString, string sql)
    {
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(connectionString, Ct);
        await using NpgsqlCommand command = new(sql, connection);
        return await command.ExecuteScalarAsync(Ct);
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(connectionString, Ct);
        await using NpgsqlCommand command = new(sql, connection);
        await command.ExecuteNonQueryAsync(Ct);
    }

    /// <summary>One line per catalog fact of the kernel, reporting and purchasing schemas, sorted, so two databases compare as sets.</summary>
    private static async Task<IReadOnlyList<string>> CatalogAsync(string connectionString)
    {
        const string Query =
            """
            SELECT 'schema ' || n.nspname || ' owner=' || pg_get_userbyid(n.nspowner) || ' acl=' || coalesce(n.nspacl::text, 'default')
            FROM pg_namespace n WHERE n.nspname IN ('kernel', 'reporting', 'purchasing')
            UNION ALL
            SELECT 'table ' || schemaname || '.' || tablename || ' owner=' || tableowner FROM pg_tables WHERE schemaname IN ('kernel', 'reporting', 'purchasing')
            UNION ALL
            SELECT 'column ' || table_schema || '.' || table_name || '.' || column_name || ' ' || data_type
                   || coalesce('(' || character_maximum_length || ')', '') || coalesce('(' || numeric_precision || ',' || numeric_scale || ')', '')
                   || ' null=' || is_nullable || ' default=' || coalesce(column_default, '') || ' position=' || ordinal_position
            FROM information_schema.columns WHERE table_schema IN ('kernel', 'reporting', 'purchasing')
            UNION ALL
            SELECT 'constraint ' || n.nspname || '.' || c.relname || ' ' || con.conname || ' ' || pg_get_constraintdef(con.oid) || ' validated=' || con.convalidated || ' deferrable=' || con.condeferrable
            FROM pg_constraint con JOIN pg_class c ON c.oid = con.conrelid JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname IN ('kernel', 'reporting', 'purchasing')
            UNION ALL
            SELECT 'index ' || schemaname || '.' || tablename || ' ' || indexdef FROM pg_indexes WHERE schemaname IN ('kernel', 'reporting', 'purchasing')
            UNION ALL
            SELECT 'view ' || schemaname || '.' || viewname || ' owner=' || viewowner || ' ' || definition FROM pg_views WHERE schemaname IN ('kernel', 'reporting', 'purchasing')
            UNION ALL
            SELECT 'function ' || n.nspname || '.' || p.proname || ' owner=' || pg_get_userbyid(p.proowner) || ' acl=' || coalesce(p.proacl::text, 'default') || ' ' || pg_get_functiondef(p.oid)
            FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace
            WHERE n.nspname IN ('kernel', 'reporting', 'purchasing') AND NOT EXISTS (SELECT 1 FROM pg_depend d WHERE d.objid = p.oid AND d.deptype = 'e')
            UNION ALL
            SELECT 'trigger ' || n.nspname || '.' || c.relname || ' ' || t.tgname || ' ' || pg_get_triggerdef(t.oid)
            FROM pg_trigger t JOIN pg_class c ON c.oid = t.tgrelid JOIN pg_namespace n ON n.oid = c.relnamespace WHERE NOT t.tgisinternal AND n.nspname IN ('kernel', 'reporting', 'purchasing')
            UNION ALL
            SELECT 'grant ' || grantee || ' ' || table_schema || '.' || table_name || ' ' || privilege_type || ' grantable=' || is_grantable
            FROM information_schema.role_table_grants WHERE table_schema IN ('kernel', 'reporting', 'purchasing')
            UNION ALL
            SELECT 'column-grant ' || grantee || ' ' || table_schema || '.' || table_name || '.' || column_name || ' ' || privilege_type
            FROM information_schema.role_column_grants WHERE table_schema IN ('kernel', 'reporting', 'purchasing')
            UNION ALL
            SELECT 'comment ' || n.nspname || '.' || c.relname || ' ' || obj_description(c.oid, 'pg_class')
            FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname IN ('kernel', 'reporting', 'purchasing') AND obj_description(c.oid, 'pg_class') IS NOT NULL
            UNION ALL
            SELECT 'sequence ' || schemaname || '.' || sequencename || ' owner=' || sequenceowner || ' ' || data_type FROM pg_sequences WHERE schemaname IN ('kernel', 'reporting', 'purchasing')
            UNION ALL
            -- D-79, P13a-8 (milestone 2 step 13a): the row-level security flags of every table and every policy.
            SELECT 'row-level-security ' || n.nspname || '.' || c.relname || ' enabled=' || c.relrowsecurity || ' forced=' || c.relforcerowsecurity
            FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname IN ('kernel', 'reporting', 'purchasing') AND c.relkind IN ('r', 'p')
            UNION ALL
            SELECT 'policy ' || schemaname || '.' || tablename || ' ' || policyname || ' ' || permissive || ' ' || roles::text || ' ' || cmd
                   || ' using=' || coalesce(qual, '') || ' check=' || coalesce(with_check, '')
            FROM pg_policies WHERE schemaname IN ('kernel', 'reporting', 'purchasing')
            """;
        List<string> lines = [];
        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(connectionString, Ct);
        await using NpgsqlCommand command = new(Query, connection);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync(Ct);
        while (await reader.ReadAsync(Ct))
        {
            lines.Add(NormaliseCheckList(reader.GetString(0)));
        }

        lines.Sort(StringComparer.Ordinal);
        return lines;
    }

    /// <summary>
    /// pg_dump writes a CHECK list as PostgreSQL deparses it, <c>ARRAY[('A'::character varying)::text, ...]</c>, and
    /// re-parsing that text stores the casts per element, while the migration's <c>IN ('A', ...)</c> is stored as one
    /// array cast, <c>(ARRAY['A'::character varying, ...])::text[]</c>. The two are the same constraint; the restored form
    /// is rewritten to the original one so that only real drift remains.
    /// </summary>
    private static string NormaliseCheckList(string line) =>
        line.StartsWith("constraint ", StringComparison.Ordinal)
            ? DumpedCheckList().Replace(line, match => "(ARRAY[" + DumpedCheckElement().Replace(match.Groups[1].Value, "'$1'::character varying") + "])::text[]")
            : line;

    [GeneratedRegex(@"ARRAY\[((?:\('[^']*'::character varying\)::text(?:, )?)+)\]")]
    private static partial Regex DumpedCheckList();

    [GeneratedRegex(@"\('([^']*)'::character varying\)::text")]
    private static partial Regex DumpedCheckElement();

    private static string DriftDirectory()
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Themis.sln")))
        {
            directory = directory.Parent;
        }

        return Path.Combine(directory?.FullName ?? throw new InvalidOperationException("Themis.sln not found above the test output directory."), "db", "migrations", "drift");
    }
}
