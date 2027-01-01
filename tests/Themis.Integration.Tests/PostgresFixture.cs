using Npgsql;
using Testcontainers.PostgreSql;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Documents;
using Themis.Kernel.MasterData;
using Themis.Kernel.Organisation;
using Themis.Kernel.Posting;

namespace Themis.Integration.Tests;

/// <summary>
/// One PostgreSQL database per test run with the Themis bootstrap applied from db/bootstrap/01-roles.sql, followed
/// by the fixture module's test-only bootstrap, the kernel migrations and the milestone 1 organisation fixture applied
/// by Themis.Migrator exactly as an operator runs it, and the fixture table. Uses an existing server when THEMIS_TEST_CONNECTION (a superuser
/// connection string to PostgreSQL 16 or later) is set, otherwise a Testcontainers PostgreSQL container.
/// </summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    private const string ConnectionEnvironmentVariable = "THEMIS_TEST_CONNECTION";
    private const string Image = "postgres:19";

    /// <summary>
    /// The test-only placeholder password of the four LOGIN roles. 01-roles.sql sets no password (RR-65), so the
    /// fixture sets this one after every run of it; the psql script db/bootstrap/02-role-passwords.psql, which sets
    /// real values from variables, is proven by CI's compose job instead.
    /// </summary>
    public const string TestRolePassword = "themis";

    /// <summary>The environment every in-process migrator run names, so the fixture guard of RR-70 lets the test fixture load.</summary>
    public const string MigratorEnvironment = "Testing";

    private const string TestRolePasswordsSql =
        "ALTER ROLE themis_migrator PASSWORD '" + TestRolePassword + "'; " +
        "ALTER ROLE themis_app PASSWORD '" + TestRolePassword + "'; " +
        "ALTER ROLE themis_reporting PASSWORD '" + TestRolePassword + "'; " +
        "ALTER ROLE themis_invariant PASSWORD '" + TestRolePassword + "';";

    private PostgreSqlContainer? _container;

    /// <summary>Superuser connection string, used only to set up and inspect the database.</summary>
    public string SuperuserConnectionString { get; private set; } = string.Empty;

    public async ValueTask InitializeAsync()
    {
        string? existing = Environment.GetEnvironmentVariable(ConnectionEnvironmentVariable);
        if (!string.IsNullOrWhiteSpace(existing))
        {
            SuperuserConnectionString = await CreateDatabaseAsync(existing);
        }
        else
        {
            _container = new PostgreSqlBuilder(Image).WithDatabase("themis").Build();
            await _container.StartAsync();
            SuperuserConnectionString = _container.GetConnectionString();
        }

        await ExecuteAsSuperuserAsync(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "db", "bootstrap", "01-roles.sql")), CancellationToken.None);
        await ExecuteAsSuperuserAsync(TestRolePasswordsSql, CancellationToken.None);
        await ExecuteAsSuperuserAsync(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "fixture-bootstrap.sql")), CancellationToken.None);

        // Only Themis.Migrator applies migrations (brief, Migrations); the tests take the same path.
        MigratorExitCode = await Themis.Migrator.Program.RunAsync(["--connection", ConnectionStringFor("themis_migrator"), "--fixture", "milestone-1"], MigratorEnvironment);
        if (MigratorExitCode != 0)
        {
            throw new InvalidOperationException($"Themis.Migrator exited with {MigratorExitCode}.");
        }

        await ExecuteAsMigratorAsync(FixtureSchema.CreateSql + FourEyesTestSettings.OffSql(Milestone1OrganisationFixture.CompanyId), CancellationToken.None);
    }

    /// <summary>Exit code of the migrator run that prepared the database; 0 when the migrations applied.</summary>
    public int MigratorExitCode { get; private set; } = -1;

    /// <summary>
    /// Removes every row the pipeline tests wrote, the ledgers and caches of step 8 included, through the cleanup seam
    /// (the D-60 triggers refuse even the table owner), so each test class starts from empty tables; the seeded rows stay,
    /// and the seeded number series are wound back to their first number (version 1) since numbering tests advance them.
    /// Since milestone 2 step 3 it also removes the companies, parties, sites, warehouses, charts and role assignments
    /// the organisation command tests create, restores SE01, its party, site, warehouse and chart to the fixture's values
    /// at version 1, and winds the PARTY series back to the number after the fixture's party, not to 1, since the fixture
    /// party took P-000001 from it (D-64). Since step 4 it also restores the fixture's accounts and posting profile rules
    /// and removes every other one (RR-133). Since step 6 it also restores the fixture's fiscal calendar and number series formats.
    /// Since step 8a it first runs the D-66 leak guard (<see cref="PersonalDataLeakGuard"/>) on what the previous test class
    /// left, then wipes, then throws when the guard found a leak, so the failure is the next test class's ordinary test failure
    /// and the classes after it start clean; and it removes the PersonalDataValue rows the test commands wrote, keeping the
    /// rows the seeded audit events refer to. Since step 13 it leaves four-eyes posting switched off for SE01
    /// (<see cref="FourEyesTestSettings"/>); a class that tests the settings themselves asks for a table without any value.
    /// </summary>
    public async Task TruncateAsync(CancellationToken cancellationToken, bool fourEyesOff = true)
    {
        string? leak = await PersonalDataLeakGuard.FindAsync(this, cancellationToken);
        await WipeAsync(cancellationToken);
        if (fourEyesOff)
        {
            await FourEyesTestSettings.SwitchOffAsync(this, Milestone1OrganisationFixture.CompanyId, cancellationToken);
        }

        if (leak is not null)
        {
            throw new InvalidOperationException(leak);
        }
    }

    private async Task WipeAsync(CancellationToken cancellationToken) =>
        await CleanupAsync(
            // D-66, P8-4 (milestone 2 step 8a): the value rows of the test commands go before their audit events; the rows the seeded
            // (SYSTEM.%) audit events refer to stay. The trigger does not fire under the cleanup seam's replica mode.
            PersonalDataLeakGuard.ValueRowCleanupSql +
            "TRUNCATE kernel.idempotency_record, kernel.outbox_event, kernel.setting_value, kernel.journal_line, kernel.journal_entry, kernel.inventory_entry, kernel.stock_balance, kernel.item_cost_state, kernel.document_link, kernel.document_line, kernel.inventory_adjustment, kernel.stock_status_change, kernel.manual_journal, kernel.document, purchasing.purchase_order_line, purchasing.purchase_order, kernel.item_company, kernel.item_unit, kernel.party_role, kernel.lot, kernel.attachment_content, kernel.attachment, kernel.item, kernel.payment_terms, kernel.exchange_rate, kernel.invariant_finding, kernel.invariant_run, fixture.counter, fixture.guarded_counter, fixture.receipt_claim, fixture.order_line_receipt; " +
            "DELETE FROM kernel.audit_event WHERE command_name NOT LIKE 'SYSTEM.%'; " +
            OrganisationCleanupSql +
            // Since milestone 2 step 5: the item posting groups the group and rule tests create go (items and rules are gone by now), and
            // the fixture's TRADE_GOODS is restored as seeded at version 1.
            $"DELETE FROM kernel.item_posting_group WHERE id <> '{Milestone1MasterDataFixture.TradeGoodsId}'; " +
            $"UPDATE kernel.item_posting_group SET name = 'Trade goods', version = 1 WHERE id = '{Milestone1MasterDataFixture.TradeGoodsId}'; " +
            "UPDATE kernel.number_series SET next_number = CASE WHEN company_id IS NULL AND document_type = 'PARTY' THEN 2 ELSE 1 END, version = 1; " +
            FiscalCalendarCleanupSql, cancellationToken);

    /// <summary>
    /// Milestone 2 step 6: the fiscal years, periods and number series the step 6 command tests create in SE01 go, and the fixture's
    /// own are restored as seeded at version 1: fiscal year 2026 Open with period 1 Closed and the rest Open, the IA and JE2026 series
    /// with their format, and the PARTY series with its default format (the counters are wound back above). Journal entries are gone
    /// by now, so no row references a removed period.
    /// </summary>
    private static string FiscalCalendarCleanupSql
    {
        get
        {
            Guid company = Milestone1OrganisationFixture.CompanyId;
            Guid year = Milestone1OrganisationFixture.FiscalYearId;
            return
                $"DELETE FROM kernel.number_series WHERE company_id = '{company}' AND id NOT IN ('{Milestone1NumberSeriesFixture.InventoryAdjustmentSeriesId}', '{Milestone1NumberSeriesFixture.JournalEntrySeriesId}', '{Milestone1NumberSeriesFixture.StockStatusChangeSeriesId}', '{Milestone1NumberSeriesFixture.ManualJournalSeriesId}'); " +
                $"DELETE FROM kernel.fiscal_period WHERE company_id = '{company}' AND fiscal_year_id <> '{year}'; " +
                $"DELETE FROM kernel.fiscal_year WHERE company_id = '{company}' AND id <> '{year}'; " +
                $"UPDATE kernel.fiscal_year SET status = 'Open', version = 1 WHERE id = '{year}'; " +
                $"UPDATE kernel.fiscal_period SET status = CASE WHEN period_number = 1 THEN 'Closed' ELSE 'Open' END, version = 1 WHERE fiscal_year_id = '{year}'; " +
                $"UPDATE kernel.number_series SET prefix = '{Milestone1NumberSeriesFixture.InventoryAdjustmentPrefix}', padding = {Milestone1NumberSeriesFixture.Padding} WHERE id = '{Milestone1NumberSeriesFixture.InventoryAdjustmentSeriesId}'; " +
                $"UPDATE kernel.number_series SET prefix = '{Milestone1NumberSeriesFixture.StockStatusChangePrefix}', padding = {Milestone1NumberSeriesFixture.Padding} WHERE id = '{Milestone1NumberSeriesFixture.StockStatusChangeSeriesId}'; " +
                $"UPDATE kernel.number_series SET prefix = '{Milestone1NumberSeriesFixture.JournalEntryPrefix}', prefix_template = '{Milestone1NumberSeriesFixture.JournalEntryPrefixTemplate}', padding = {Milestone1NumberSeriesFixture.Padding} WHERE id = '{Milestone1NumberSeriesFixture.JournalEntrySeriesId}'; " +
                $"UPDATE kernel.number_series SET prefix = '{Milestone1NumberSeriesFixture.ManualJournalPrefix}', prefix_template = '{Milestone1NumberSeriesFixture.ManualJournalPrefixTemplate}', padding = {Milestone1NumberSeriesFixture.Padding} WHERE id = '{Milestone1NumberSeriesFixture.ManualJournalSeriesId}'; " +
                "UPDATE kernel.number_series SET prefix = 'P-', padding = 6 WHERE company_id IS NULL AND document_type = 'PARTY'; ";
        }
    }

    /// <summary>The organisation rows the step 3 tests create, removed, and the fixture's own rows restored (milestone 2 step 3).</summary>
    private static string OrganisationCleanupSql
    {
        get
        {
            Guid company = Milestone1OrganisationFixture.CompanyId;
            Guid party = Milestone1OrganisationFixture.CompanyPartyId;
            Guid chart = Milestone1OrganisationFixture.ChartOfAccountsId;
            Guid site = Milestone1OrganisationFixture.SiteId;
            Guid warehouse = Milestone1OrganisationFixture.WarehouseId;
            string legalName = Milestone1OrganisationFixture.LegalName.Replace("'", "''", StringComparison.Ordinal);
            string organisationNumber = Milestone1OrganisationFixture.OrganisationNumber;
            string vatNumber = Milestone1OrganisationFixture.VatNumber;
            string normalised = DuplicateKeys.Normalise(organisationNumber);
            // R-MD-01, P8-6 (milestone 2 step 8a): the fixture party's three keys, as the fixture computes them.
            PartyDefinition fixtureParty = Milestone1OrganisationFixture.Definition.CompanyParty;
            // Milestone 2 step 8c (carried from the 8b review, item b): the language and anonymised_at are restored as seeded too.
            string language = fixtureParty.Language is { } locale ? $"'{locale.Replace("'", "''", StringComparison.Ordinal)}'" : "NULL";
            return
                $"DELETE FROM kernel.role_assignment WHERE company_id <> '{company}'; " +
                $"DELETE FROM kernel.number_series WHERE company_id IS NOT NULL AND company_id <> '{company}'; " +
                GeneralLedgerCleanupSql(company, chart) +
                $"DELETE FROM kernel.fiscal_period WHERE company_id <> '{company}'; " +
                $"DELETE FROM kernel.fiscal_year WHERE company_id <> '{company}'; " +
                $"DELETE FROM kernel.warehouse WHERE id <> '{warehouse}'; " +
                $"DELETE FROM kernel.site WHERE id <> '{site}'; " +
                // Milestone 3 step 3 (D-88): no fixture address, contact or party role exists, so all go, before the parties they name.
                "UPDATE kernel.item_company SET preferred_supplier_role_id = NULL WHERE preferred_supplier_role_id IS NOT NULL; DELETE FROM kernel.party_role; " +
                "UPDATE kernel.site SET address_id = NULL WHERE address_id IS NOT NULL; DELETE FROM kernel.address; DELETE FROM kernel.contact; " +
                $"DELETE FROM kernel.company WHERE id <> '{company}'; " +
                $"DELETE FROM kernel.party WHERE id <> '{party}'; " +
                $"DELETE FROM kernel.chart_of_accounts WHERE id <> '{chart}'; " +
                $"UPDATE kernel.company SET legal_name = '{legalName}', organisation_number = '{organisationNumber}', organisation_number_normalised = '{normalised}', vat_number = '{vatNumber}', country_code = 'SE', base_currency = 'SEK', time_zone = 'Europe/Stockholm', fiscal_year_start_month = 1, chart_of_accounts_id = '{chart}', rounding_mode = 'HalfAwayFromZero', tax_rounding_level = 'Line', status = 'Active', version = 1 WHERE id = '{company}'; " +
                $"UPDATE kernel.party SET name = '{legalName}', organisation_number = '{organisationNumber}', vat_number = '{vatNumber}', country_code = 'SE', duplicate_key_organisation = '{fixtureParty.DuplicateKeyOrganisation}', duplicate_key_vat = '{fixtureParty.DuplicateKeyVat}', duplicate_key_name = '{fixtureParty.DuplicateKeyName}', duplicate_key_postal = NULL, is_sole_trader = false, language = {language}, anonymised_at = NULL, status = 'Active', version = 1 WHERE id = '{party}'; " +
                $"UPDATE kernel.site SET name = 'Main site', time_zone = NULL, version = 1 WHERE id = '{site}'; " +
                $"UPDATE kernel.warehouse SET name = 'Main warehouse', is_default = true, status = 'Active', version = 1 WHERE id = '{warehouse}'; " +
                $"UPDATE kernel.chart_of_accounts SET name = 'BAS-kontoplan', template = 'BAS 2026', version = 1 WHERE id = '{chart}'; ";
        }
    }

    /// <summary>
    /// RR-133 (milestone 2 step 4): every posting profile rule and account the fixture did not seed is removed, the rules
    /// of other companies and of SE01 alike, and the fixture's own rules and accounts are written back as seeded at
    /// version 1 by an upsert, so a test that blocks, renames, retypes or deletes 1460, TEST-ADJ or one of SE01's rules
    /// leaves nothing behind. Accounts go before rules on the way back, rules before accounts on the way out; the cleanup
    /// runs with foreign key triggers off, so the order only keeps the references whole.
    /// </summary>
    private static string GeneralLedgerCleanupSql(Guid company, Guid chart)
    {
        GeneralLedgerFixtureDefinition fixture = Milestone1GeneralLedgerFixture.For(company, chart);
        string rules = string.Join(", ", fixture.Rules.Select(rule => $"'{rule.Id}'"));
        string accounts = string.Join(", ", fixture.Accounts.Select(account => $"'{account.Id}'"));
        string system = WellKnownUsers.System.Value.ToString();
        string audit = $"now(), '{system}', now(), '{system}', 1";
        System.Text.StringBuilder sql = new();
        sql.Append($"DELETE FROM kernel.posting_profile_rule WHERE id NOT IN ({rules}); ");
        sql.Append($"DELETE FROM kernel.account WHERE id NOT IN ({accounts}); ");
        foreach (AccountDefinition account in fixture.Accounts)
        {
            sql.Append("INSERT INTO kernel.account (id, chart_id, account_number, name, account_type, is_control, status, created_at, created_by, updated_at, updated_by, version) ")
                .Append($"VALUES ('{account.Id}', '{account.ChartId}', {Text(account.AccountNumber.Value)}, {Text(account.Name)}, '{account.AccountType}', {(account.IsControl ? "true" : "false")}, '{account.Status}', {audit}) ")
                .Append("ON CONFLICT (id) DO UPDATE SET chart_id = EXCLUDED.chart_id, account_number = EXCLUDED.account_number, name = EXCLUDED.name, account_type = EXCLUDED.account_type, ")
                .Append("is_control = EXCLUDED.is_control, status = EXCLUDED.status, version = 1; ");
        }

        foreach (PostingProfileRuleDefinition rule in fixture.Rules)
        {
            // D-69 (milestone 2 step 5): the rule's chart is its company's, the fixture chart.
            sql.Append("INSERT INTO kernel.posting_profile_rule (id, company_id, account_role, item_posting_group, party_posting_group, ship_to_scope, tax_code_id, reason_code, account_id, chart_id, valid_from, valid_to, created_at, created_by, updated_at, updated_by, version) ")
                .Append($"VALUES ('{rule.Id}', '{rule.CompanyId}', {Text(rule.AccountRole)}, {Text(rule.ItemPostingGroup?.Value)}, {Text(rule.PartyPostingGroup?.ToString())}, {Text(rule.ShipToScope?.ToString())}, ")
                .Append($"{(rule.TaxCodeId is { } tax ? $"'{tax}'" : "NULL")}, {Text(rule.ReasonCode?.ToString())}, '{rule.AccountId}', '{chart}', '{rule.ValidFrom}', {Text(rule.ValidTo?.ToString())}, {audit}) ")
                .Append("ON CONFLICT (id) DO UPDATE SET company_id = EXCLUDED.company_id, account_role = EXCLUDED.account_role, item_posting_group = EXCLUDED.item_posting_group, ")
                .Append("party_posting_group = EXCLUDED.party_posting_group, ship_to_scope = EXCLUDED.ship_to_scope, tax_code_id = EXCLUDED.tax_code_id, reason_code = EXCLUDED.reason_code, ")
                .Append("account_id = EXCLUDED.account_id, chart_id = EXCLUDED.chart_id, valid_from = EXCLUDED.valid_from, valid_to = EXCLUDED.valid_to, version = 1; ");
        }

        return sql.ToString();

        static string Text(string? value) => value is null ? "NULL" : $"'{value.Replace("'", "''", StringComparison.Ordinal)}'";
    }

    /// <summary>
    /// Removes every posting profile rule and account the fixture did not seed and writes the fixture's own back as seeded
    /// (RR-133), without touching any other table: the restore half of the incomplete-profile test seam (P5-13).
    /// </summary>
    public Task RestoreGeneralLedgerFixtureAsync(CancellationToken cancellationToken) =>
        CleanupAsync(GeneralLedgerCleanupSql(Milestone1OrganisationFixture.CompanyId, Milestone1OrganisationFixture.ChartOfAccountsId), cancellationToken);

    /// <summary>
    /// The test cleanup seam of milestone 2 step 2b (docs/development/test-seams.md; D-60): runs the statements as the
    /// superuser in one explicit transaction after <c>SET LOCAL session_replication_role = replica</c>, so the D-60
    /// triggers, which a superuser stays outside of, do not fire on the test's own cleanup. Foreign key triggers do not
    /// fire either, so the statements must keep the references whole themselves. Production code never sets
    /// session_replication_role (an architecture test checks src), and no role but a superuser may (pg_parameter_acl).
    /// </summary>
    public async Task CleanupAsync(string sql, CancellationToken cancellationToken)
    {
        await using NpgsqlConnection connection = await OpenAsync(SuperuserConnectionString, cancellationToken);
        await using NpgsqlTransaction transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using (NpgsqlCommand replica = new("SET LOCAL session_replication_role = replica", connection, transaction))
        {
            await replica.ExecuteNonQueryAsync(cancellationToken);
        }

        await using (NpgsqlCommand command = new(sql, connection, transaction))
        {
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>A database with nothing in it, not even the bootstrap, for the drift test that restores a schema dump into it (RR-39); the caller drops it.</summary>
    public async Task<string> CreateBareDatabaseAsync() => await CreateDatabaseAsync(SuperuserConnectionString);

    /// <summary>A second, empty database on the same server for a test that needs the migrator's work from scratch; the caller drops it.</summary>
    public async Task<string> CreateEmptyDatabaseAsync(CancellationToken cancellationToken, bool linguisticCollation = false)
    {
        // With linguisticCollation the database sorts text by ICU's en-US rules, whatever the server's own default is (RT-23).
        string connectionString = await CreateDatabaseAsync(SuperuserConnectionString, linguisticCollation ? " TEMPLATE template0 LOCALE_PROVIDER icu ICU_LOCALE 'en-US'" : string.Empty);
        await using NpgsqlConnection connection = await OpenAsync(connectionString, cancellationToken);
        await using NpgsqlCommand bootstrap = new(await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "db", "bootstrap", "01-roles.sql"), cancellationToken), connection);
        await bootstrap.ExecuteNonQueryAsync(cancellationToken);
        await using NpgsqlCommand passwords = new(TestRolePasswordsSql, connection);
        await passwords.ExecuteNonQueryAsync(cancellationToken);
        return connectionString;
    }

    /// <summary>
    /// A second database on the same server, bootstrapped, migrated and seeded with the milestone 1 fixture exactly as
    /// this fixture's own, to serve as the template of the property-based runs (step 11); the caller drops it.
    /// </summary>
    public async Task<string> CreateSeededDatabaseAsync(CancellationToken cancellationToken, bool linguisticCollation = false)
    {
        string connectionString = await CreateEmptyDatabaseAsync(cancellationToken, linguisticCollation);
        string migrator = new NpgsqlConnectionStringBuilder(connectionString) { Username = "themis_migrator", Password = TestRolePassword }.ConnectionString;
        int exitCode = await Themis.Migrator.Program.RunAsync(["--connection", migrator, "--fixture", "milestone-1"], MigratorEnvironment);
        if (exitCode != 0)
        {
            throw new InvalidOperationException($"Themis.Migrator exited with {exitCode} on {new NpgsqlConnectionStringBuilder(connectionString).Database}.");
        }

        return connectionString;
    }

    /// <summary>
    /// A fresh database cloned from a template with <c>CREATE DATABASE ... TEMPLATE</c> (step 11: every property
    /// sequence starts from a clean clone). PostgreSQL refuses the clone while any other session is connected to the
    /// template, so the pooled connections are released first and any remaining session on it is ended. Clones are
    /// created one at a time; the caller drops the clone.
    /// </summary>
    public async Task<string> CloneDatabaseAsync(string templateConnectionString, CancellationToken cancellationToken)
    {
        string template = new NpgsqlConnectionStringBuilder(templateConnectionString).Database!;
        string clone = "themis_clone_" + Guid.NewGuid().ToString("N")[..12];
        await CloneLock.WaitAsync(cancellationToken);
        try
        {
            NpgsqlConnection.ClearAllPools();
            await using NpgsqlConnection connection = await OpenAsync(SuperuserConnectionString, cancellationToken);
            await using (NpgsqlCommand terminate = new("SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = @template AND pid <> pg_backend_pid()", connection))
            {
                terminate.Parameters.AddWithValue("template", template);
                await terminate.ExecuteNonQueryAsync(cancellationToken);
            }

            await using NpgsqlCommand create = new($"CREATE DATABASE \"{clone}\" TEMPLATE \"{template}\"", connection);
            await create.ExecuteNonQueryAsync(cancellationToken);
        }
        finally
        {
            CloneLock.Release();
        }

        return new NpgsqlConnectionStringBuilder(SuperuserConnectionString) { Database = clone }.ConnectionString;
    }

    private static readonly SemaphoreSlim CloneLock = new(1, 1);

    public async Task DropDatabaseAsync(string connectionString, CancellationToken cancellationToken)
    {
        string name = new NpgsqlConnectionStringBuilder(connectionString).Database!;
        NpgsqlConnection.ClearAllPools();
        await ExecuteAsSuperuserAsync($"DROP DATABASE IF EXISTS \"{name}\" WITH (FORCE)", cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        // D-66 (milestone 2 step 8a): the leak guard also runs on what the last test class left.
        string? leak = string.IsNullOrEmpty(SuperuserConnectionString) ? null : await PersonalDataLeakGuard.FindAsync(this, CancellationToken.None);
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }

        if (leak is not null)
        {
            throw new InvalidOperationException(leak);
        }
    }

    /// <summary>Connection string for a login role against the test database (the test-only placeholder password).</summary>
    public string ConnectionStringFor(string role) =>
        new NpgsqlConnectionStringBuilder(SuperuserConnectionString) { Username = role, Password = TestRolePassword }.ConnectionString;

    public static async Task<NpgsqlConnection> OpenAsync(string connectionString, CancellationToken cancellationToken)
    {
        NpgsqlConnection connection = new(connectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    public async Task ExecuteAsSuperuserAsync(string sql, CancellationToken cancellationToken)
    {
        await using NpgsqlConnection connection = await OpenAsync(SuperuserConnectionString, cancellationToken);
        await using NpgsqlCommand command = new(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    /// <summary>Runs DDL the way a migration does: as themis_migrator, so that ownership and grants are real.</summary>
    public async Task ExecuteAsMigratorAsync(string sql, CancellationToken cancellationToken)
    {
        await using NpgsqlConnection connection = await OpenAsync(ConnectionStringFor("themis_migrator"), cancellationToken);
        await using NpgsqlCommand command = new(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<string> CreateDatabaseAsync(string superuserConnectionString, string options = "")
    {
        string databaseName = "themis_test_" + Guid.NewGuid().ToString("N")[..12];
        await using (NpgsqlConnection connection = new(superuserConnectionString))
        {
            await connection.OpenAsync();
            await using NpgsqlCommand command = new($"CREATE DATABASE \"{databaseName}\"{options}", connection);
            await command.ExecuteNonQueryAsync();
        }

        return new NpgsqlConnectionStringBuilder(superuserConnectionString) { Database = databaseName }.ConnectionString;
    }
}

[CollectionDefinition(Name)]
public sealed class PostgresTestGroup : ICollectionFixture<PostgresFixture>
{
    public const string Name = "PostgreSQL";
}
