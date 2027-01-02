using Npgsql;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Identity;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Documents;
using Themis.Kernel.Identity;
using Themis.Kernel.MasterData;
using Themis.Kernel.Organisation;
using Themis.Kernel.Persistence;
using Themis.Kernel.Persistence.Seeding;
using Themis.Kernel.Posting;
using Themis.Kernel.Primitives;
using Themis.Kernel.Settings;
using Themis.Modules.Purchasing.Contracts;
using Themis.Modules.Purchasing.Infrastructure;

namespace Themis.Migrator;

/// <summary>
/// Applies the kernel migrations and then each module's as themis_migrator, seeds the system catalogues (permissions, the document type
/// registry) and, on request, a named fixture. Connection string: argument <c>--connection</c> or the environment
/// variable <c>THEMIS_MIGRATOR_CONNECTION</c>. Fixture: argument <c>--fixture milestone-1</c> or the environment
/// variable <c>THEMIS_MIGRATOR_FIXTURE</c>; the milestone 1 fixtures (brief, steps 3 to 7) are seeded idempotently
/// after the migrations. Exit codes: 0 up to date, 1 usage error, 2 connected as the wrong role, 3 database
/// unreachable, 4 the fixture violates segregation of duties (R-SEC-02), 5 the fixture violates the posting profile
/// rules (R-PP-04, R-PP-06, or an account outside the company's chart or not Active), 6 the database holds outbox
/// rows written before the event envelope of D-50 and must be recreated before the step 7 migration, 7 the
/// document type catalogue in code breaks a registry rule, 8 PostgreSQL refused a statement (reported with its
/// SQLSTATE and message, RR-48), 9 a fixture was asked for outside Development, Test or Testing (RR-70), 10 the
/// database holds a Party, Company, User, Address, Contact, PartyRole, Attachment, Document or module audit event with a plain value in a field the personal data catalogue lists, written
/// before milestone 2 step 8a (Party, Company) or step 13 (User), and must be recreated (D-66, P8-17; checked on every run,
/// before any migration; the system user's own event is left out, since that user is no person), 11 the migrations of a module failed, or the
/// module's schema or role is missing because db/bootstrap/01-roles.sql was not run again (S5-5, D-90), 12 the permission catalogue in code breaks a
/// rule (S5-17; checked before a connection is opened). The
/// environment is DOTNET_ENVIRONMENT, read by <see cref="Main"/>; unset means Production. A run is not one transaction: each migration and each seeder commits on its own,
/// and every step is safe to re-run. The settings catalogue (D-58) is written on every run; a stored value outside a
/// tightened range and a definition that left the catalogue are printed as warnings and never changed. So are the gaps of the posting profile for the
/// account roles of a goods receipt (S6-14, D-91), at the end of every run.
/// </summary>
public static class Program
{
    private const string ConnectionVariable = "THEMIS_MIGRATOR_CONNECTION";
    private const string FixtureVariable = "THEMIS_MIGRATOR_FIXTURE";
    private const string RequiredRole = "themis_migrator";
    private const string Milestone1Fixture = "milestone-1";
    private const string EnvironmentVariable = "DOTNET_ENVIRONMENT";

    /// <summary>The environments a fixture may load in (RR-70); compared without regard to letter case.</summary>
    private static readonly string[] FixtureEnvironments = ["Development", "Test", "Testing"];

    /// <summary>The document types each process module declares in its Contracts project (C-17, P31-5); the host registers the same lists.</summary>
    public static IReadOnlyList<ModuleDocumentTypes> ModuleTypes { get; } = [new(PurchasingDocumentTypes.All)];

    /// <summary>The classified audit fields each process module declares in its Contracts project (S5-7, D-90); the host registers the same lists.</summary>
    public static IReadOnlyList<ModuleClassifiedFields> ModuleFields { get; } = [.. PurchasingClassifiedFields.All];

    /// <summary>The permissions each process module declares in its Contracts project (S5-17, D-90); the host and the operator tool register the same lists.</summary>
    public static IReadOnlyList<ModulePermissions> ModulePermissionLists { get; } = [PurchasingPermissions.All];

    /// <summary>The process modules with migrations of their own, in the order they are applied, after the kernel's (S5-5, D-90).</summary>
    internal static IReadOnlyList<ModuleMigrations> Modules { get; } =
    [
        new("Purchasing", PurchasingContracts.SchemaName, PurchasingContracts.RoleName, PurchasingMigrations.PendingAsync, PurchasingMigrations.ApplyAsync),
    ];

    public static Task<int> Main(string[] args) => RunAsync(args, Environment.GetEnvironmentVariable(EnvironmentVariable));

    /// <summary>The migrator run for an explicit environment; in-process callers such as the tests name theirs (RR-70), and may name the classified fields or the permissions of a module of their own.</summary>
    public static async Task<int> RunAsync(string[] args, string? environment, IReadOnlyList<ModuleClassifiedFields>? moduleFields = null, IReadOnlyList<ModulePermissions>? modulePermissions = null)
    {
        string? connectionString = ReadOption(args, "--connection", ConnectionVariable);
        if (string.IsNullOrWhiteSpace(connectionString))
        {
            Console.Error.WriteLine($"Usage: themis-migrator --connection \"<connection string>\" [--fixture {Milestone1Fixture}] (or set {ConnectionVariable} and {FixtureVariable}).");
            return 1;
        }

        string? fixture = ReadOption(args, "--fixture", FixtureVariable);
        if (!string.IsNullOrWhiteSpace(fixture) && !string.Equals(fixture, Milestone1Fixture, StringComparison.Ordinal))
        {
            Console.Error.WriteLine($"Unknown fixture '{fixture}'. The only fixture is '{Milestone1Fixture}'.");
            return 1;
        }

        // RR-70: test data never reaches a real database by accident; refused before any connection is opened.
        if (!string.IsNullOrWhiteSpace(fixture) && !FixtureEnvironments.Contains(environment, StringComparer.OrdinalIgnoreCase))
        {
            string named = string.IsNullOrWhiteSpace(environment) ? $"Production ({EnvironmentVariable} is unset)" : environment;
            Console.Error.WriteLine($"Fixture '{fixture}' refused in environment '{named}'. Fixtures load only when {EnvironmentVariable} is Development, Test or Testing (RR-70).");
            return 9;
        }

        PermissionCatalogue permissions;
        try
        {
            permissions = new PermissionCatalogue(PermissionCatalog.Definition, modulePermissions ?? ModulePermissionLists);
        }
        catch (InvalidOperationException refused)
        {
            Console.Error.WriteLine(refused.Message);
            return 12;
        }

        try
        {
            await using NpgsqlConnection connection = new(connectionString);
            await connection.OpenAsync();

            await using (NpgsqlCommand whoAmI = new("SELECT current_user", connection))
            {
                string? role = (string?)await whoAmI.ExecuteScalarAsync();
                if (!string.Equals(role, RequiredRole, StringComparison.Ordinal))
                {
                    Console.Error.WriteLine($"Connected as '{role}'. Migrations run only as '{RequiredRole}' (D-41).");
                    return 2;
                }
            }

            await using (NpgsqlCommand schemas = new("SELECT string_agg(nspname, ', ' ORDER BY nspname) FROM pg_namespace WHERE nspname IN ('kernel', 'reporting')", connection))
            {
                string? found = (string?)await schemas.ExecuteScalarAsync();
                Console.WriteLine($"Connected to '{connection.Database}' as {RequiredRole}. Bootstrapped schemas: {found ?? "none"}.");
            }

            // D-66, P8-17 (milestone 2 step 8a): a database whose audit trail holds a classified value in plain text was written before
            // the references and is recreated, never migrated; checked on every run, before any migration.
            if (await AuditHoldsPlainPersonalDataAsync(connection, new PersonalDataCatalogue(moduleFields ?? ModuleFields)))
            {
                Console.Error.WriteLine("kernel.audit_event holds a Party, Company, User, Address, Contact, PartyRole, Attachment, Document or module audit event with a plain value in a personal data field, written before milestone 2 step 8a or step 13 (D-66). Recreate the database before running Themis.Migrator (step 8 brief, P8-17); development and test databases are recreated when such a step lands.");
                return 10;
            }

            // Only Themis.Migrator applies migrations; the application never calls Migrate() (brief, Migrations).
            IReadOnlyList<string> pending = await KernelMigrations.PendingAsync(connectionString, CancellationToken.None);
            if (pending.Count == 0)
            {
                Console.WriteLine("Kernel schema is up to date. Nothing to apply.");
            }
            else
            {
                // D-50: the envelope migration adds NOT NULL columns to kernel.outbox_event that existing rows cannot carry; the
                // migration itself stops too, but this check gives the owner the message before anything is applied.
                if (pending.Any(name => name.EndsWith(EnvelopeMigration, StringComparison.Ordinal)) && await OutboxHoldsRowsAsync(connection))
                {
                    Console.Error.WriteLine("kernel.outbox_event holds rows written before the D-50 event envelope. Recreate the database before running Themis.Migrator (step 7 brief); development and test databases hold nothing worth keeping before milestone 1 is done.");
                    return 6;
                }

                Console.WriteLine($"Applying {pending.Count} kernel migration(s): {string.Join(", ", pending)}.");
                IReadOnlyList<string> applied = await KernelMigrations.ApplyAsync(connectionString, CancellationToken.None);
                Console.WriteLine($"Applied {applied.Count} migration(s) as {RequiredRole}.");
            }

            foreach (ModuleMigrations module in Modules)
            {
                if (!await ApplyModuleAsync(connection, connectionString, module))
                {
                    return 11;
                }
            }

            DateTimeOffset now = TimeProvider.System.GetUtcNow();

            // The permission catalogue is system data (Phase 0 Specification, Security entities): seeded on every run.
            int catalogued = await IdentitySeeder.ApplyCatalogueAsync(connectionString, permissions.Definition, now, WellKnownUsers.System, CancellationToken.None);
            Console.WriteLine($"Permission catalogue: {catalogued} row(s) inserted or updated, the rest already present.");

            // D-40, C-17: the document type registry is system data too, written on every run from the catalogues in code, the kernel's and the modules'.
            IReadOnlyList<DocumentTypeDefinition> documentTypes = [.. DocumentTypes.All, .. ModuleTypes.SelectMany(module => module.Types)];
            Result<int> registry = await DocumentTypeSeeder.ApplyCatalogueAsync(connectionString, documentTypes, now, WellKnownUsers.System, CancellationToken.None);
            if (registry.IsFailure)
            {
                Console.Error.WriteLine($"Document type registry refused: {string.Join(" ", registry.Errors.Select(error => error.Message))}");
                return 7;
            }

            Console.WriteLine($"Document type registry: {registry.Value} row(s) inserted or updated, the rest already present.");

            // D-58: the settings catalogue is system data too, written from the code catalogue on every run; stored values a
            // tightened range left behind and definitions that left the catalogue are reported, never changed or deleted.
            SettingCatalogReport settings = await SettingDefinitionSeeder.ApplyCatalogueAsync(connectionString, SettingCatalog.Definitions, SettingValueFormat.IsValid, now, WellKnownUsers.System, CancellationToken.None);
            Console.WriteLine($"Settings catalogue: {settings.Changed} row(s) inserted or updated, {settings.Retired} retired, the rest already present.");
            foreach (string warning in settings.Warnings)
            {
                Console.WriteLine($"Settings catalogue warning: {warning}");
            }

            if (!string.IsNullOrWhiteSpace(fixture))
            {
                // The milestone 1 fixtures (brief, steps 3 and 4), written by the migrator only and idempotent.
                OrganisationFixtureDefinition organisation = Milestone1OrganisationFixture.Definition;
                // D-64: the fixture party's number comes from the PARTY series through the numbering service COMPANY.CREATE uses.
                NumberSeriesService numbering = new();
                int inserted = await OrganisationFixtureSeeder.ApplyAsync(connectionString, organisation, async (unitOfWork, cancellationToken) =>
                {
                    Result<IReadOnlyList<NumberTaken>> taken = await numbering.TakeInstallationAsync(unitOfWork, [new NumberRequest(DocumentTypes.Party)], now, WellKnownUsers.System, cancellationToken);
                    return taken.IsSuccess ? taken.Value[0].Number : throw new InvalidOperationException($"The PARTY series is missing: {taken.Primary}");
                }, now, WellKnownUsers.System, CancellationToken.None);
                Console.WriteLine($"Fixture '{fixture}' (organisation): {inserted} row(s) inserted, the rest already present.");

                // R-SEC-02: a role or an assignment that would give one user both permissions of a conflict pair is refused.
                IdentityFixtureDefinition identity = Milestone1IdentityFixture.For(organisation.Company.Id);
                Result<int> identityRows = await IdentitySeeder.ApplyFixtureAsync(connectionString, identity, definition => SegregationOfDuties.CheckFixture(definition, permissions.Definition), now, WellKnownUsers.System, CancellationToken.None);
                if (identityRows.IsFailure)
                {
                    Console.Error.WriteLine($"Fixture '{fixture}' refused: {identityRows.Primary}");
                    return 4;
                }

                Console.WriteLine($"Fixture '{fixture}' (identity): {identityRows.Value} row(s) inserted, the rest already present.");

                // Step 5: the item posting group is company configuration, fixture-seeded; units and currencies came with the migration.
                int masterDataRows = await MasterDataFixtureSeeder.ApplyAsync(connectionString, Milestone1MasterDataFixture.Definition, now, WellKnownUsers.System, CancellationToken.None);
                Console.WriteLine($"Fixture '{fixture}' (master data): {masterDataRows} row(s) inserted, the rest already present.");

                // Step 6: accounts and posting profile rules are company configuration, fixture-seeded after the rule check
                // (account in the company's chart, Active, R-PP-04, R-PP-06); the database constraints are the second line of defence.
                GeneralLedgerFixtureDefinition generalLedger = Milestone1GeneralLedgerFixture.For(organisation.Company.Id, organisation.Company.ChartOfAccountsId);
                Dictionary<Guid, Guid> chartByCompany = new() { [organisation.Company.Id] = organisation.Company.ChartOfAccountsId };
                Result<int> ledgerRows = await GeneralLedgerFixtureSeeder.ApplyAsync(connectionString, generalLedger, definition => PostingProfileValidator.CheckFixture(definition, chartByCompany), now, WellKnownUsers.System, CancellationToken.None);
                if (ledgerRows.IsFailure)
                {
                    Console.Error.WriteLine($"Fixture '{fixture}' refused: {ledgerRows.Primary}");
                    return 5;
                }

                Console.WriteLine($"Fixture '{fixture}' (general ledger): {ledgerRows.Value} row(s) inserted, the rest already present.");

                // Step 7: number series are company configuration, fixture-seeded (IA- continuous, JE2026- per fiscal year, gapless).
                int seriesRows = await NumberSeriesFixtureSeeder.ApplyAsync(connectionString, Milestone1NumberSeriesFixture.For(organisation.Company.Id, organisation.FiscalYear.Id), now, WellKnownUsers.System, CancellationToken.None);
                Console.WriteLine($"Fixture '{fixture}' (number series): {seriesRows} row(s) inserted, the rest already present.");
            }

            // S6-14 (D-91): what an installation must still map before it can post goods receipts; printed, and never a refusal.
            await using (NpgsqlTransaction reading = await connection.BeginTransactionAsync())
            {
                foreach (string line in GoodsReceiptProfileReport.Lines(await GoodsReceiptProfileReport.FindAsync(new SeedingUnitOfWork(connection, reading), CancellationToken.None)))
                {
                    Console.WriteLine(line);
                }
            }

            return 0;
        }
        catch (Exception exception) when (FindPostgresError(exception) is { } postgres)
        {
            // RR-48: a database error is reported with its SQLSTATE and message under its own exit code; the run is not one
            // transaction, every step is safe to re-run (docs/development.md, Migrator and host).
            Console.Error.WriteLine($"PostgreSQL error {postgres.SqlState}: {postgres.MessageText}{(postgres.Detail is { } detail ? $" {detail}" : string.Empty)}");
            return 8;
        }
        catch (NpgsqlException exception)
        {
            Console.Error.WriteLine($"PostgreSQL is not reachable: {exception.Message}");
            return 3;
        }
    }

    /// <summary>
    /// S5-5: the module's pending migrations, with a message of their own when they cannot be applied. The schema and the role come from the
    /// bootstrap script, which an installation older than the module has to run again; without them nothing of the module is applied.
    /// </summary>
    internal static async Task<bool> ApplyModuleAsync(NpgsqlConnection connection, string connectionString, ModuleMigrations module)
    {
        await using (NpgsqlCommand missing = new("SELECT concat_ws(' and ', CASE WHEN to_regnamespace(@schema) IS NULL THEN 'schema ' || @schema END, CASE WHEN to_regrole(@role) IS NULL THEN 'role ' || @role END)", connection))
        {
            missing.Parameters.AddWithValue("schema", module.Schema);
            missing.Parameters.AddWithValue("role", module.Role);
            if (await missing.ExecuteScalarAsync() is string { Length: > 0 } names)
            {
                Console.Error.WriteLine($"Module {module.Name}: {names} missing. Run db/bootstrap/01-roles.sql on this database again, then Themis.Migrator.");
                return false;
            }
        }

        try
        {
            IReadOnlyList<string> pending = await module.PendingAsync(connectionString, CancellationToken.None);
            if (pending.Count == 0)
            {
                Console.WriteLine($"Module {module.Name} is up to date. Nothing to apply.");
                return true;
            }

            Console.WriteLine($"Applying {pending.Count} migration(s) of module {module.Name}: {string.Join(", ", pending)}.");
            await module.ApplyAsync(connectionString, CancellationToken.None);
            Console.WriteLine($"Applied {pending.Count} migration(s) of module {module.Name} as {RequiredRole}.");
            return true;
        }
        catch (Exception exception) when (FindPostgresError(exception) is { } postgres)
        {
            Console.Error.WriteLine($"Module {module.Name}: PostgreSQL error {postgres.SqlState}: {postgres.MessageText}");
            return false;
        }
    }

    /// <summary>One module's migrations as this program applies them, with the schema and the role they need.</summary>
    internal sealed record ModuleMigrations(string Name, string Schema, string Role, Func<string, CancellationToken, Task<IReadOnlyList<string>>> PendingAsync, Func<string, CancellationToken, Task> ApplyAsync);

    /// <summary>The PostgreSQL error in the chain, also when Entity Framework wraps it (RR-40, RR-48).</summary>
    private static PostgresException? FindPostgresError(Exception exception)
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is PostgresException postgres)
            {
                return postgres;
            }
        }

        return null;
    }

    /// <summary>The name of the step 7 migration that adds the D-50 envelope columns.</summary>
    private const string EnvelopeMigration = "_DocumentFrameworkTables";

    private static async Task<bool> OutboxHoldsRowsAsync(NpgsqlConnection connection)
    {
        // A fresh database has no outbox table yet; the existence check runs first, since PostgreSQL parses a subquery before a CASE guards it.
        await using NpgsqlCommand exists = new("SELECT to_regclass('kernel.outbox_event') IS NOT NULL", connection);
        if (await exists.ExecuteScalarAsync() is not true)
        {
            return false;
        }

        await using NpgsqlCommand rows = new("SELECT EXISTS (SELECT 1 FROM kernel.outbox_event)", connection);
        return await rows.ExecuteScalarAsync() is true;
    }

    /// <summary>
    /// P8-17: true when an audit event of an entity type the personal data catalogue lists, the kernel's or a module's, holds a JSON string, not a reference
    /// object, as the before or after value of a registered field. A fresh database has no audit table yet. The one exception is the
    /// system user's row, which a migration of milestone 1 wrote with its audit event in plain text: it names no person (D-73), so every
    /// database holds it. The external subject of a User is left out: earlier events keep it as plain text (RR-157).
    /// </summary>
    private static async Task<bool> AuditHoldsPlainPersonalDataAsync(NpgsqlConnection connection, PersonalDataCatalogue catalogue)
    {
        await using NpgsqlCommand exists = new("SELECT to_regclass('kernel.audit_event') IS NOT NULL", connection);
        if (await exists.ExecuteScalarAsync() is not true)
        {
            return false;
        }

        foreach ((string entityType, IReadOnlySet<string> fields) in catalogue.Fields)
        {
            await using NpgsqlCommand plain = new(
                "SELECT EXISTS (SELECT 1 FROM kernel.audit_event a CROSS JOIN LATERAL jsonb_each(a.changes) c " +
                "WHERE a.entity_type = @entityType AND a.entity_id <> @systemUser AND c.key = ANY(@fields) AND (jsonb_typeof(c.value -> 'before') = 'string' OR jsonb_typeof(c.value -> 'after') = 'string'))",
                connection);
            plain.Parameters.AddWithValue("entityType", entityType);
            plain.Parameters.AddWithValue("systemUser", WellKnownUsers.System.Value);
            // RR-157: the external subject joined the registry with release 13-2, and the events of release 13-1 keep it as plain text.
            plain.Parameters.AddWithValue("fields", fields.Where(field => (entityType, field) != (PersonalDataRegistry.UserEntity, "externalSubject")).ToArray());
            if (await plain.ExecuteScalarAsync() is true)
            {
                return true;
            }
        }

        return false;
    }

    private static string? ReadOption(string[] args, string option, string environmentVariable)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], option, StringComparison.Ordinal))
            {
                return args[i + 1];
            }
        }

        return Environment.GetEnvironmentVariable(environmentVariable);
    }
}
