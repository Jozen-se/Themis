# Local development

## Toolchain

- .NET SDK as pinned in `global.json` (10.0.113 or a later patch of the 10.0.1xx band, D-06).
- Docker or Podman with a compose plugin, for the local stack and for the integration tests, which start PostgreSQL
  through Testcontainers. Podman needs two optional settings; see Podman below.
- `curl` and `jq`, for the examples that call the API from a shell.
- No other tools: the licence scanner is a local dotnet tool restored by `dotnet tool restore`.

## The local stack

`docker compose up -d` (or `podman compose up -d`) starts:

| Service | Image | Port | Credentials (development only) |
|---|---|---|---|
| PostgreSQL | `postgres:19` | 127.0.0.1:5432 | superuser `postgres` / `postgres`, database `themis` |
| Keycloak | `quay.io/keycloak/keycloak:26.8` | 127.0.0.1:8080 | admin console `admin` / `admin`; realm `themis`, client `themis-api` (secret `themis-dev-secret`), users `clerk` / `clerk` and `preparer` / `preparer` |

Both ports are published on the loopback interface only (RR-79), and every credential in the table is a development
placeholder. The PostgreSQL volume is mounted at `/var/lib/postgresql`, the path `postgres:19` expects (RR-59).
The image keeps each major version's data in its own directory under it (`19/docker` for `postgres:19`). On a volume
that `postgres:18` created, `postgres:19` refuses to start and names `/var/lib/postgresql/18/docker`. Either way below
starts from `docker compose down`.

- To start again on an empty database, run `docker volume rm themis_postgres-data`. This deletes all local PostgreSQL
  data and nothing else. `docker compose down -v` deletes the `keycloak-data` volume as well: the `themis` realm is
  re-imported on the next start, but any change made by hand in the local Keycloak is lost.
- To keep the data, dump it from a `postgres:18` container on the old volume, then restore it into 19:

  ```bash
  docker run -d --name themis-pg18 -v themis_postgres-data:/var/lib/postgresql postgres:18
  until docker exec themis-pg18 pg_isready -U postgres; do sleep 1; done
  # The volume is removed only if the dump succeeded and ends with pg_dumpall's completion marker.
  docker exec themis-pg18 pg_dumpall -U postgres --clean --if-exists > themis-18.sql \
    && grep -q 'PostgreSQL database cluster dump complete' themis-18.sql \
    && docker rm -f themis-pg18 \
    && docker volume rm themis_postgres-data
  docker compose up -d --wait
  docker compose exec -T postgres psql -U postgres -d postgres -q < themis-18.sql
  ```

  If the dump fails, the block deletes nothing: the old volume stays, and `postgres:19` refuses to start on it. Fix the
  cause, run `docker rm -f themis-pg18`, and run the block again. The restore reports two harmless errors about the
  `postgres` role itself (`current user cannot be dropped` and `role "postgres" already exists`). `pg_upgrade` is not
  an option here: it needs the binaries of both versions, and the `postgres:19` image ships only 19.

On first start PostgreSQL runs `docker/postgres/initdb/10-themis-bootstrap.sh` (that directory alone is the image's
`/docker-entrypoint-initdb.d`; `db/bootstrap` is mounted read-only at `/themis-bootstrap`). The script runs two files:

1. `db/bootstrap/01-roles.sql` creates the roles and the `kernel` and `reporting` schemas, revokes every default and
   installs the `btree_gist` extension, which the no-overlap exclusion constraints on effective-dated rows need (R-MD-02;
   first used by `kernel.posting_profile_rule`). It is plain SQL and sets no password (RR-65).
2. `db/bootstrap/02-role-passwords.psql` (psql only, `ON_ERROR_STOP`) sets the four LOGIN passwords from the psql
   variables `themis_migrator_password`, `themis_app_password`, `themis_reporting_password` and, since milestone 2 step 14,
   `themis_invariant_password`. The compose script fills them with `\getenv` from `THEMIS_MIGRATOR_PASSWORD`,
   `THEMIS_APP_PASSWORD`, `THEMIS_REPORTING_PASSWORD` and `THEMIS_INVARIANT_PASSWORD`,
   which `compose.yaml` defaults to the placeholder `themis`, so no password appears on a command line. A missing
   variable stops the bootstrap with a non-zero exit code and a message naming it.

A database made by hand needs both files run once as a superuser, see A database without the compose stack below; without them the
migrations fail. A real installation supplies its own passwords through the same psql variables; choosing, storing and
handing over those values happens outside the coder's work (Build Brief, Secrets). The integration tests run
`01-roles.sql` through Npgsql and then set a test-only placeholder password with `ALTER ROLE`
(`PostgresFixture.TestRolePassword`); CI's compose job proves the psql script. The roles:

| Role | Login | Purpose |
|---|---|---|
| `themis_migrator` | yes, password from `themis_migrator_password` (`themis` in development) | Owns schemas, tables and views; used only by `Themis.Migrator` |
| `themis_app` | yes, password from `themis_app_password` (`themis` in development) | The application's connection; no table privileges; `SET LOCAL ROLE` to a module role inside each transaction (R-DB-01, D-41) |
| `themis_kernel` | no | The kernel's role; privileges only as granted explicitly by migrations |
| `themis_purchasing` | no | The Purchasing module's role (D-26); USAGE on `purchasing` and `kernel`; SELECT, INSERT and UPDATE on the module's tables, and EXECUTE on the two functions their row-level security calls |
| `themis_reporting` | yes, password from `themis_reporting_password` (`themis` in development) | BI tools; SELECT on `reporting` views only |
| `themis_invariant` | yes, password from `themis_invariant_password` (`themis` in development) | `Themis.InvariantCheck` only (D-80); SELECT on what the invariant queries read, SELECT and INSERT on its two result tables; no BYPASSRLS |
| `themis_fixture` | no | Test-only module role, created by the integration tests |

PostgreSQL runs the init scripts only on an empty volume. To reset the database, or to switch an existing local stack
to this bootstrap (it used `/var/lib/postgresql/data` and mounted `db/bootstrap` directly before milestone 2 step 2a),
run `docker compose down`, then `docker volume rm themis_postgres-data` (above); the next start re-runs the bootstrap.

When `db/bootstrap/01-roles.sql` changes, an existing development or test database needs the file run again: once per
database, as a superuser. It is safe to re-run and touches no table, row or password. The last change is release 1-1 of
milestone 3: the role `themis_purchasing` and the schema `purchasing`. Run it before the migrator. The change before it was the second
retest's fix release (F2-6): nobody but a superuser may execute PostgreSQL's large object functions in this database. Without the
re-run nothing breaks, but every role can still store large objects, and `PrivilegeMatrixTests` describes a database that has it. The
change before that was release 14-1 of milestone 2 (D-80): the role `themis_invariant`. It must run **before** the migrator: without the role the migration
`InvariantCheck` stops with exit code 8 and `PostgreSQL error 42704: role "themis_invariant" does not exist`; the migrations
before it stay applied, and after the re-run the same migrator command applies the rest. The role has no password until one is
set, for the local stack with `ALTER ROLE themis_invariant PASSWORD 'themis'`. Before that came release R3 of the
retest fixes (RT-23, D-77): the default privilege that keeps PUBLIC from executing a function the migrations create names
no schema now, because the earlier form had no effect. Without the re-run nothing breaks, since every function also
has a REVOKE of its own, but `PrivilegeMatrixTests` describes a database that has it. For the local stack:

```bash
docker compose exec -T postgres psql -U postgres -d themis -v ON_ERROR_STOP=1 < db/bootstrap/01-roles.sql
```

### A database without the compose stack

A PostgreSQL server of your own, or a database restored from a backup, gets the roles and their passwords by hand. Run this from the root
of the repository as a superuser, with the four passwords exported in the shell as `THEMIS_MIGRATOR_PASSWORD`, `THEMIS_APP_PASSWORD`,
`THEMIS_REPORTING_PASSWORD` and `THEMIS_INVARIANT_PASSWORD`, so that none of them is on a command line. `PGHOST` and `PGUSER` name the server
and the superuser:

```bash
createdb themis     # leave this out for a database that exists
psql -d themis -v ON_ERROR_STOP=1 -f db/bootstrap/01-roles.sql
psql -d themis -v ON_ERROR_STOP=1 \
  -c '\getenv themis_migrator_password THEMIS_MIGRATOR_PASSWORD' \
  -c '\getenv themis_app_password THEMIS_APP_PASSWORD' \
  -c '\getenv themis_reporting_password THEMIS_REPORTING_PASSWORD' \
  -c '\getenv themis_invariant_password THEMIS_INVARIANT_PASSWORD' \
  -f db/bootstrap/02-role-passwords.psql
```

It was tried with the `psql` of PostgreSQL 16; a version without `\getenv` needs the variables set with `-v`, as the header of the second file
shows, which puts the passwords on the command line.

### Podman

`podman compose up -d` runs the same stack. Two optional settings help with rootless Podman:

- `DOCKER_HOST` pointing at the Podman socket, for example
  `export DOCKER_HOST=unix://$XDG_RUNTIME_DIR/podman/podman.sock`, so Testcontainers and docker-compatible tools
  find Podman instead of a Docker daemon.
- `TESTCONTAINERS_RYUK_DISABLED=true`, because the Ryuk clean-up container needs privileged access to the socket,
  which rootless Podman does not give it; the integration tests then rely on their own disposal of the container.

Keycloak uses its own file database in development; the realm is imported from `docker/keycloak/themis-realm.json`.

## Migrator and host

```bash
export THEMIS_MIGRATOR_CONNECTION="Host=localhost;Port=5432;Database=themis;Username=themis_migrator;Password=themis"
dotnet run --project src/Themis.Migrator     # verifies the role, applies the pending kernel migrations, seeds the permission catalogue
# Test data only. For an installation of your own, leave the next line out and run the bootstrap (The operator tool, below).
DOTNET_ENVIRONMENT=Development dotnet run --project src/Themis.Migrator -- --fixture milestone-1   # also seeds the milestone 1 fixtures (idempotent); refused outside Development, Test or Testing (RR-70)
dotnet run --project src/Themis.Host
curl -i http://localhost:5080/health/live     # 200 as soon as the process serves requests
curl -i http://localhost:5080/health/ready    # 200 when PostgreSQL answers as themis_app and the document type registry holds what the host declares, 503 otherwise
open http://localhost:5080/scalar             # API reference (development only); the description is at /openapi/v1.json
```

A database with the fixture can never be bootstrapped, so decide before you load it. The order of an installation of your own is in
[installation.md](installation.md).

The milestone 1 organisation fixture (step 3 brief; `THEMIS_MIGRATOR_FIXTURE=milestone-1` is the environment form)
runs only in tests and local development, never as part of a production migration. The migrator enforces it (RR-70):
a fixture loads only when `DOTNET_ENVIRONMENT` is `Development`, `Test` or `Testing` (any letter case); unset means
Production, and the run stops with exit code 9 before it opens a connection. The tests name their environment
(`Testing`) when they call the migrator in process. It is one installation
`THEMIS-DEV` (sv-SE), the company's own party (Themis Fictitious Fasteners AB, organisation number 555555-5555, SE;
since milestone 2 step 3 its number `P-000001` is taken from the installation-level PARTY series the
`OrganisationCommands` migration creates, through `NumberSeriesService` on the seeder's own connection, so the series
stands at 2 after the fixture, D-64), the chart of accounts `BAS` (header only), company `SE01` (SEK,
Europe/Stockholm, fiscal year start month 1, HalfAwayFromZero, tax rounding level Line as a test value until D-10, no
payment tolerance), site `MAIN`, default warehouse `MAIN` and fiscal year 2026 with 12 monthly periods, period 1 Closed
and periods 2 to 12 Open. Every value but the party number is test data with fixed identifiers; the rows are written by
`themis_migrator` with the system user as `created_by`, each with one audit event under command name
`SYSTEM.SEED_FIXTURE` (R-AUD-01), and a second run inserts nothing. Its definition lives in `Themis.Kernel.Organisation` (`Milestone1OrganisationFixture`) and the
writer in `Themis.Kernel.Persistence` (`OrganisationFixtureSeeder`). The identity fixture of step 4 (users, roles
and assignments, see Identity below) is seeded with it by `IdentitySeeder`, after the segregation-of-duties check
(R-SEC-02); a fixture that fails the check makes the migrator exit with code 4. The master data fixture of step 5
(the item posting group `TRADE_GOODS`, see Master data below) is seeded after it by `MasterDataFixtureSeeder`, and the
general ledger fixture of step 6 (two accounts and, since milestone 2 step 5, five posting profile rules, see General ledger below) after that by
`GeneralLedgerFixtureSeeder`, behind the posting profile rule check; a fixture that fails it exits with code 5. The
number series fixture of step 7 (two series, see Documents below) follows by `NumberSeriesFixtureSeeder`. Every seeder
writes its audit events with one command id per call (D-51, see Posting below). On every run,
fixture or not, the migrator also writes the document type registry from the catalogue in code (`DocumentTypeSeeder`,
exit code 7 if the catalogue breaks a registry rule), and it refuses with exit code 6 to apply the step 7 migration on
a database whose outbox already holds rows (D-50, see Documents below).

The organisation reads (`IOrganisationReader` in Contracts, implemented in `Themis.Kernel.Organisation`) give the
company, the warehouse with its site and company, the business date of a UTC instant in the company's time zone
(R-TIME-01) and the fiscal period of a business date, rejected with R-LED-04 outside every fiscal year. The company
is also served by `GET /v1/kernel/companies/{id}` (permission `COMPANY.READ`), the first query of the pipeline.
Since milestone 3 step 5 it also gives a party role, a party's name without the fixed text of an anonymised one, and a party's addresses; `IMasterDataReader`
(`Themis.Kernel.MasterData`) gives an item in a company, its units, payment terms and currencies, for the guards of a process module.
Since milestone 2 step 3 the organisation is also written through the API: see Organisation commands below.

Migrations live in `src/Kernel/Themis.Kernel.Persistence/Migrations` and are generated with the pinned tool:

```bash
dotnet ef migrations add <Name> --project src/Kernel/Themis.Kernel.Persistence --startup-project src/Kernel/Themis.Kernel.Persistence --output-dir Migrations
```

Make the generated classes `internal sealed` (ARCH-07). A migration's SQL is fixed once it is merged (Build Brief,
Migrations; RR-39): every statement it emits is literal text in the migration file, never a call into code that can
change later. Grants are written out per table or view (copy the statements `GrantSql` renders for the new
`KernelPrivilegeMatrix` entries, which stay the expected state the I-14 test compares the database with), constraints
and views are literal SQL, and a later change to a grant, a constraint or a view goes in a new migration. Two tests
keep this honest:

- **Golden scripts** (`db/migrations/golden/<migration>.sql`, `MigrationGoldenScriptTests`): each migration's script,
  generated on its own from the migration before it with `IMigrator.GenerateScript` (not idempotent, no database),
  equals its committed file, with the EF product version and the line endings normalised. A new migration adds its
  file with `THEMIS_GOLDEN_RECORD=1 dotnet test --project tests/Themis.Kernel.Tests --filter-class
  Themis.Kernel.Tests.Migrations.MigrationGoldenScriptTests`; a changed script of a merged migration, also one caused
  by a provider or EF upgrade, needs the owner's review before the file is updated. Each file holds the real product
  version, and the comparison masks it on both sides. `THEMIS_GOLDEN_RECORD=1` writes the script as generated and only
  the files that do not exist yet, so record mode never rewrites a merged file; an approved change is delete, then record, reviewed
  by the owner under RR-39 (RR-137). The product version is the one
  value an EF patch update changes in every script, so only that literal of the history insert is masked; until
  RR-135 the mask's pattern expected a quoted table name and matched nothing, and a guard test now proves it matches
  every golden file exactly once.
- **Drift dumps** (`db/migrations/drift/<tag>.sql`, `MigrationDriftTests`): a schema-only `pg_dump` with ACLs of a
  database built by the tag's own `Themis.Migrator`, followed by the data that run wrote (the rows the migrations
  seed, the system catalogues the migrator applies, the migration history) as INSERT statements, since the head
  migrator's seeders need the system user the migrations create. The audit events of that run are left out: they carry
  no command id, which the audit check constraint refuses on a restore. The test restores it into a bare database,
  runs the head migrator on it and compares the PostgreSQL catalog (tables, columns, constraints, indexes, views,
  functions, triggers, ownership, grants, comments) with a database built from scratch; the one pg_dump round-trip
  artefact, CHECK lists stored with per-element casts after a restore, is normalised before the comparison. When a
  milestone tag is cut, build a database with that tag's migrator (bootstrap first, no fixture) and commit
  `pg_dump --schema-only` followed by `pg_dump --data-only --column-inserts --exclude-table-data=kernel.audit_event`,
  with the psql `\restrict` guard lines removed so the file runs through Npgsql (db/migrations/README.md has the
  commands).

Milestone 2 step 1 adds the hardening migration (`HardeningBackstops`): the no-overlap exclusion constraint on
fiscal periods (RR-44; it stops with a message on a database that already holds overlapping periods), the CHECK that
keeps stock on hand at or above 0 (RR-47, I-03) and the deferred constraint triggers that reject at commit a journal
entry with fewer than two lines or out of balance (RR-47, I-01). The trigger function is SECURITY DEFINER with a fixed
search path and nobody, PUBLIC and its owner included, holds EXECUTE on it; a test asserts that no role holds EXECUTE
on any kernel or reporting function outside extensions, apart from the two row-level security functions of step 13a,
which `themis_kernel` and `themis_migrator` may execute (see Row-level security on company scope). The triggers raise SQLSTATE 23514 with constraint name
`ct_journal_entry_balanced`, which the pipeline neither retries nor maps; they are backstops behind code that checks
first, and a commit they refuse is a 500 with the SQLSTATE in the log, no idempotency record and the key free for the
retry.

Milestone 2 step 2b adds two migrations. `LedgerImmutability` (D-60, RR-63) puts a BEFORE UPDATE OR DELETE row
trigger and a BEFORE TRUNCATE statement trigger on `journal_entry`, `journal_line`, `inventory_entry`, `audit_event`
and `setting_value`; each raises SQLSTATE 23514 with constraint name `ct_<table>_immutable`, so even the table owner
`themis_migrator` cannot change ledger and audit rows (a superuser stays outside the guarantee). The function follows
the RR-47 convention (SECURITY DEFINER, owned by `themis_migrator`, fixed search path, nobody holds EXECUTE), and the
pipeline never retries or maps 23514. A later migration that must change such rows disables and re-enables the
triggers inside its own script and needs the owner's review. `ReadOnlySystemCatalogues` (RR-64) revokes INSERT and
UPDATE on `permission` and `sod_conflict` from `themis_kernel`; the migrator still writes both. A development
database from before step 2b is migrated forward; nothing is recreated. Tests clean their database through
`PostgresFixture.CleanupAsync` (docs/development/test-seams.md).

Release R3 of the retest fixes adds `DatabaseHardening` (RT-23, D-77). The three SECURITY DEFINER trigger functions name
`pg_temp` last in their search path, because PostgreSQL otherwise searches it first for tables. `ck_sod_conflict_order`
compares its two codes with collation "C", so the database orders a conflict pair as the code does, under any database
collation; the migration stops with a message that names the pairs on a database that holds one in the other order. And
`ck_personal_data_value_erased` refuses a personal data row that has `erased_at` set and keeps its value (D-66). A
development or test database is migrated forward; nothing is recreated.

Milestone 2 step 13 adds `UsersRolesAndInstallation` (D-78): `user_account.anonymised_at`, `role.is_system`, the table
`master_data_domain`, `role_assignment.valid_to` on or after `valid_from` (an assignment ended on its first day), DELETE on
`role_permission` for ROLE.SET_PERMISSIONS, and the unique index `ux_installation_single`, which keeps the database to one
installation; the migration stops with a message on a database that holds two. Recreate development and test databases for
it (see Identity below). Release 13-2 adds `ConflictPairsDomainsAndAuditQuery`: INSERT on `sod_conflict` and UPDATE of
the owner role, version and changed-by columns of `master_data_domain` for `themis_kernel`, and three indexes on
`audit_event`, by entity, by user and by command id, each followed by time and id, of which two replace the indexes on
entity and user. A database of release 13-1 is migrated forward; nothing is recreated.

Milestone 3 step 5 (release 5-2, S5-5, D-90) gives a process module migrations of its own. After the kernel's, Themis.Migrator applies those of each
module it names in `Modules`, as `themis_migrator`, and keeps their history in the module's schema (`purchasing.__ef_migrations_history`). How a module adds a table, a
permission or a classified field: [src/Modules/README.md](../src/Modules/README.md). A kernel migration cannot be rolled back below a table a module's foreign keys
name while the module's tables are there.

The migrator's exit codes:

| Code | Meaning |
|---|---|
| 0 | Up to date, or everything applied and seeded |
| 1 | Usage error: no connection string, or an unknown fixture name |
| 2 | Connected as another role than `themis_migrator` (D-41) |
| 3 | PostgreSQL is not reachable |
| 4 | The identity fixture violates segregation of duties (R-SEC-02) |
| 5 | The general ledger fixture violates the posting profile rules (R-PP-04, R-PP-06, or an account outside the chart or not Active) |
| 6 | The database holds outbox rows written before the D-50 envelope and must be recreated before the step 7 migration |
| 7 | The document type catalogue in code breaks a registry rule |
| 8 | PostgreSQL refused a statement; the SQLSTATE and message are printed (RR-48), for example `P0001` from the overlap check of RR-44 |
| 9 | A fixture was asked for while `DOTNET_ENVIRONMENT` is not `Development`, `Test` or `Testing` (unset means Production); the message names the environment and the fixture, and nothing was opened (RR-70) |
| 10 | The database holds a Party, Company or User audit event with a plain value in a field the personal data registry lists, written before milestone 2 step 8a (Party, Company) or step 13 (User), and must be recreated (D-66, P8-17); checked on every run, before any migration. A plain external subject of a user, as release 13-1 wrote it, is accepted (RR-157) |
| 11 | The schema or the role of a process module is missing, and the message names which (run `db/bootstrap/01-roles.sql` again), or PostgreSQL refused a migration of a module, with the SQLSTATE and message (S5-5, D-90). The kernel's migrations before it stay applied; the seeders have not run |
| 12 | The permission catalogue in code, the kernel's list with those of the modules, breaks a rule: a malformed or repeated code, or a conflict pair that is repeated, names an unknown code or is not in ordinal order (S5-17); checked before a connection is opened |

A run is not one transaction: each migration applies in its own transaction and each seeder commits on its own, so
a failure leaves the steps before it applied. Every step is safe to re-run: the migrations history skips applied
migrations and the seeders insert only what is missing, so the same command is repeated once the cause is resolved.

The host never applies migrations. Its configuration comes from `appsettings.json`, `appsettings.Development.json`
and the environment; the connection string key is `ConnectionStrings:Themis` (environment variable
`ConnectionStrings__Themis`). Secrets never go into the repository. How to publish the programs for a server, and what the host needs
outside Development: [installation.md](installation.md#14-on-a-server-of-your-own).

Telemetry (D-25): traces print to the console in development (`Telemetry:ConsoleExporter`), and everything is
exported over OTLP when `OTEL_EXPORTER_OTLP_ENDPOINT` is set. Every response carries `X-Correlation-Id`; send one
to trace an integration's own call through the logs.

## Tests

| Category | Project | Needs |
|---|---|---|
| Architecture | `tests/Themis.Architecture.Tests` | nothing; ARCH-01 to ARCH-08, each proven against fixtures |
| Unit | `tests/Themis.Kernel.Tests` | nothing; the host starts in memory without a database |
| Integration | `tests/Themis.Integration.Tests` | Docker or Podman, or `THEMIS_TEST_CONNECTION` pointing at a PostgreSQL 16+ superuser |
| Invariant | `tests/Themis.Invariants.Tests` and `tests/Themis.Integration.Tests/Invariants` | the primitives and the JSON number contract need nothing; the property-based runs over the real pipeline need PostgreSQL like the integration tests |

```bash
dotnet test
dotnet test --filter-trait "Category=Integration" --ignore-exit-code 8
THEMIS_TEST_CONNECTION="Host=localhost;Port=5432;Database=postgres;Username=postgres;Password=postgres" dotnet test --filter-trait "Category=Integration" --ignore-exit-code 8
```

`--ignore-exit-code 8` tolerates test projects in which the trait filter matches nothing.

The integration tests apply the bootstrap to a fresh database, run `Themis.Migrator` with the milestone 1 fixture
against it and create the fixture module's table, then attempt the writes the role model must refuse (I-14): the login role writing a table, a
module role writing outside its schema, a module role updating or deleting where only SELECT and INSERT were granted,
the reporting role touching `kernel`, and the login role assuming the migrator role. The privilege matrix test
compares every table and column privilege of every grantee but the owner, `PUBLIC` and roles nobody declared among them, in every
schema that is not PostgreSQL's own, with the declared matrix in `Themis.Kernel.Persistence` (plus the fixture table's own), so a
migration cannot grant more than it declares. `LedgerWriteGuardTests` (architecture tests) fail when SQL text or an Entity Framework
entity writes `journal_entry`, `journal_line` or `inventory_entry` anywhere but in the posting service's own store (R-LED-05, R-LED-07). They read texts joined by `+` as one, and refuse a table name they
cannot read whole (cut off at a hole, a placeholder or the end of the text), a migration's `InsertData` on a ledger table and an object
made from a type found at run time. They cannot see a statement whose keywords come from a value, or whose first text ends right after
`INSERT` or `MERGE` and is put together by something other than `+`, such as `Append("INSERT").Append(" INTO ...")`.

The command pipeline tests start an in-memory host (`tests/Themis.Integration.Tests/Pipeline`) wired like
`Themis.Host`, with the fixture module's two commands on `/v1/fixture/counters`, the kernel's own commands and
queries (the company read, `ITEM.CREATE` and the item reads, the inventory adjustments, the settings, and since
milestone 2 step 3 the organisation commands and reads) and the real identity
capability behind the test token issuer: the tests mint bearer tokens for the fixture's users (see Identity below).
Create shares `ITEM.CREATE` with the real command and touch runs under the test-only permission `FIXTURE.TOUCH` (see
Documents below); the post stand-in of step 4 retired in step 8, whose permission tests run against the real
`INVENTORY_ADJUSTMENT.POST`. A counter belongs to a company and optionally a site, which is where its scope comes from.
The fixture commands take a `failure` member that injects a rejection, an exception, a serialization failure on the
first attempt or a write to a kernel table after the business write, so the tests prove what the pipeline leaves
behind in each case. The test implementations of the kernel's seams (the posting hook's `PostingFailureSwitch` and
`TestPostingHook`, the relay's `TestOutboxRelaySeam`, the organisation create and company update seams of milestone 2
step 3) live in `tests/Themis.Integration.Tests/Pipeline/TestSeams.cs`
and are registered before the kernel's registrations, which keep them; the register of every test-only part is
`docs/development/test-seams.md` (Build Brief, Test seams).

Two tests create a database that sorts text by ICU's en-US rules, to prove that the order of conflict pairs does not follow the
database's collation (`MigrationDriftTests`, RT-23, and `SettingCommandTests`, H1-7). They need a PostgreSQL built with ICU. The
official `postgres` images and the Debian and Ubuntu packages are; on a server without it these two tests fail when they
create the database, and the others are not affected.

The Keycloak smoke test starts a Keycloak container with the realm export and signs in as the clerk. Without a
container runtime it is skipped; set `THEMIS_TEST_KEYCLOAK` to the base URL of a running Keycloak with the realm
(for example `http://localhost:8080` from the compose stack) to run it against that, or
`THEMIS_TEST_REQUIRE_KEYCLOAK=true` (as CI does) to fail instead of skipping.

## The command pipeline

The order of a command's checks since milestone 2 step 1 (RR-51): 401 without a signed-in subject, 400 without an
`Idempotency-Key`, then inside the transaction the subject's user row (403), the validators (400; pure, run on every
attempt, never stored), the scope (404 for a missing record, 403 `scope_undeclared`) and the authorisation (403),
then the advisory lock and the idempotency record. An expired idempotency record counts as absent: it is deleted in
the command's transaction under the advisory lock and the key runs as new; a 412, a failure or a D-41 retry rolls the
delete back (RR-42; the host's purge removes the rest, see Settings). Inside the handler's savepoint,
a unique violation (23505) of a constraint a capability registered as a `UniqueConstraintRule` becomes that rule's
rejection (in milestone 1 `ux_item_item_number` to R-MD-05 `item_number_duplicate`) and is stored as the key's
result; any other database failure stays a 500 (RR-45). Since milestone 2 step 2b the dispatcher maps no numeric
overflow: the posting service turns a 22003 from its own writes into the 422 under R-DOC-01 with code
`amount_out_of_range`, stored like any rejection, and an overflow anywhere else is a 500 (RR-46, RR-83). The retry check of D-41 reads SQLSTATE 40001 and 40P01 wherever they sit in the
exception chain, so a deadlock Entity Framework wraps in a `DbUpdateException` is retried too (RR-40). Validators
also refuse any quantity, base quantity, entered cost or quantity times entered cost outside the range of its column
with 400 `value_out_of_range` (RR-46). A caller's `X-Correlation-Id` is accepted only as one value of at most 128
ASCII letters, digits, dots, dashes, underscores and colons; anything else is replaced and the replacement logged at
warning, and the command id stays the trusted audit link (RR-53, D-51). A query string key given twice is a 400
`query_parameter_repeated` (RR-56).

Every command goes through `Themis.Kernel.Pipeline` (brief, One command, one transaction):

| Step | What happens | Rules |
|---|---|---|
| Headers | `Idempotency-Key` is required (400 without it); `If-Match` is required on commands that change an existing record (428 without it) and its value becomes the command's `expectedVersion`, overwriting anything the body supplies; route values such as `{id}` are merged into the body and win over it: a body member that names a route value in any letter case must carry the same value (ids compared as Guid values), else 400 `route_body_mismatch` with no ruleId and nothing stored, and every body member that names `expectedVersion` in any letter case is dropped before the `If-Match` value is written (RR-73). Every success returns the record's new version as the `ETag` header, ready for the next `If-Match` | R-API-01, R-API-02 |
| Authentication | the bearer token is validated against the configured provider (issuer, audience, signature, lifetime); a token without a `sub` claim fails validation. A fallback authorization policy requires an authenticated user on every endpoint, so a request without a valid token is 401 before any header, body or validator is looked at, also on a path no endpoint matches; without a configured provider a scheme that authenticates nobody stands in, so the answer is 401, never 500. Every 401 is the same problem body (`authentication_required`, R-SEC-01, the correlation id) with `WWW-Authenticate: Bearer` and no error details. The health endpoints, and OpenAPI and Scalar in Development, are anonymous on purpose. The token's `sub` claim is the only claim read; roles and email in the token are ignored | D-12, R-SEC-01, RR-71 |
| Validation | validators run before any statement; their outcome is never stored | R-API-03 |
| Required members | a member marked `[RequiredMember]` in Contracts and left out (or `null`, where its type allows it) is 400 `<member>_required` with the member named in the error's `field`, after the user is resolved; no command fills in a value the caller did not send. The OpenAPI description publishes the same members as required. Where a state machine row of the Specification names a rule and code for an absent member, that row wins: a reversal without `postingDate` is 422 R-LED-04 `posting_date_required` | R-API-05, D-77, RR-51 |
| Malformed input | a body the contract cannot read is 400 `request_body_invalid`, never 500: an enum value that is not exactly one defined name as the OpenAPI description spells it (so also a number, a numeric string, names joined by commas, another letter case or surrounding spaces), a NUL character, a lone surrogate, a member given twice, a `null` list item, a decimal of more than 28 significant digits or 28 decimals, or in exponent form; a query answers `request_invalid` for the same enum texts and for a NUL. The refusal of an enum value names the field, also in `details.field` (such as `roundingMode` or `lines[0].stockStatus`), and the allowed names (H1-3). A command sent with a content type that is not JSON is 415 `unsupported_media_type` with the same problem body and no ruleId, after the 401 of a missing token and before every 400 and 403 (F2-4); one sent with a body and no content type is 400 `request_body_invalid` | R-API-03, D-77, D-80 |
| Dates | every business date a command takes lies from 1900-01-01 to 2999-12-31, else 400 `date_out_of_range`; so does the end of a fiscal year computed from its start. The tables `document`, `inventory_entry` and `journal_entry` also refuse an infinite date with a check, so a development or test database that already holds one is recreated before the migration | D-77 |
| Authorisation | inside the transaction, before any business statement and again on every retry: the subject's User row becomes the principal (403 `subject_unknown`, `user_disabled`; no user is created on login), the command names its scope from its own data or from the record it loads (403 `scope_undeclared`), and the principal must hold the permission named by `[Command("TYPE.COMMAND")]` through a role assigned in that company (and site, where one applies) and valid on the company's business date, `valid_from` inclusive to `valid_to` exclusive (403 `permission_missing`, `out_of_scope`). A site-limited assignment never satisfies a command without a site. Every 403 carries `ruleId` R-SEC-01 and none is stored | R-SEC-01, R-TIME-01, D-47 |
| Transaction | one connection as `themis_app`, one transaction; each statement switches with `SET LOCAL ROLE` to the role that owns the table (the kernel stores to `themis_kernel`, a module's own SQL to its role). The role is reset to `themis_app` before each call into module code and when a kernel Contracts service returns (see Module role switching below). A query runs in a read-only transaction (`SET TRANSACTION READ ONLY`): a write or a row lock in a query is refused with 25006 and answers 500 (RR-81) | D-41, R-DB-01, RR-62 |
| Duplicate | a transaction-scoped advisory lock on (user, key) is tried, never waited for: a second request while the first runs gets 409 at once | R-API-01 |
| Replay | a stored record with the same request fingerprint (command type, body and If-Match version) is replayed with the header `Idempotency-Replayed: true`; a different fingerprint is rejected with 422 and R-API-04 | R-API-01, R-API-04 |
| Handler | runs inside a savepoint; a rejection rolls back to the savepoint, so the business writes disappear while the rejection itself is stored as the key's result and committed. Not stored: authorisation and validation outcomes, the 409 duplicate, a missing If-Match (428) and a stale version (412), so a retry with the fresh version runs afresh | R-API-03, R-API-02 |
| Success | the buffered audit events (one per changed entity, with user, time, command, key and correlation id) and outbox rows (`TYPE_VERB` in past tense, schema version 1) are written as `themis_kernel`, then the idempotency record, then commit | R-AUD-01, D-44 |
| Retry | only SQLSTATE 40001 and 40P01 restart the whole command, authorisation included, at most twice; the retries are counted in the metric `themis.command.retries` | D-41 |
| Errors | problem details (RFC 9457) with `code`, `ruleId`, `correlationId` and `errors`; an unhandled exception rolls everything back, stores nothing and returns 500 | R-API-03 |
| Queries | `GET` only; a query names its permission with `[Query("TYPE.READ")]` and its scope like a command, is authenticated and authorised the same way, runs in one read-only transaction that is rolled back, and returns its result or problem details; no idempotency, audit or outbox | P-04, R-SEC-01, D-47 |
| Numbers | decimals are JSON strings on output and strings or numbers on input; integers stay numbers; the OpenAPI description declares decimals as `string` with format `decimal`, integers as `integer`, keeps `expectedVersion` out of request schemas and documents the `Idempotency-Key`, `If-Match` and `ETag` headers | D-37, R-API-02 |

Idempotency records expire after the number of days in the setting `idempotency.retention_days` (7 by default), and a pass in the host
deletes expired ones (see Settings).

### A request by hand

A create and a post, with every header they need. `$TOKEN` is a bearer token (see Identity), and the ids are those of your own records:

```bash
curl -i -X POST http://localhost:5080/v1/kernel/inventory-adjustments \
  -H "Authorization: Bearer $TOKEN" \
  -H "Idempotency-Key: count-2026-001" \
  -H "Content-Type: application/json" \
  -d '{"companyId": "<company id>", "documentDate": "2026-12-28", "postingDate": "2026-12-28", "reasonCode": "CountDifference",
       "warehouseId": "<warehouse id>",
       "lines": [{"lineNumber": 1, "itemId": "<item id>", "quantity": "5", "stockStatus": "Available", "enteredUnitCost": "1.50"}]}'

curl -i -X POST http://localhost:5080/v1/kernel/inventory-adjustments/<document id>/post \
  -H "Authorization: Bearer $TOKEN" \
  -H "Idempotency-Key: count-2026-001-post" \
  -H 'If-Match: "1"' \
  -H "Content-Type: application/json" \
  -d '{}'
```

- **Send a JSON body with every command**, also one that takes no content, such as POST, SOFT_CLOSE and CLOSE: `{}`. A request that says
  `Content-Type: application/json` and sends no body, as `curl` does without `-d`, is 400 `request_body_invalid`. Another content type, as
  `curl` sends with `-d` and no header, is 415 `unsupported_media_type`.
- **`If-Match` is the record's version**, as the `ETag` header or the `version` member of the last answer gives it. `"1"` with its quotes,
  as in the `ETag`, and the bare `1` are both accepted.
- **`Idempotency-Key`** is a text of your own, new for each request. Sending the same request again with the same key replays its answer.

A caller outside HTTP (a background service, a test) dispatches through `ICommandDispatcher` with a `CommandEnvelope`;
when it supplies no correlation id, the pipeline creates one, so audit events always carry it (D-25).

### Module role switching

A statement runs only under the role that owns it (R-DB-01, RR-62). The command and query dispatchers reset the
connection to `themis_app` (`SET LOCAL ROLE NONE`) immediately before the scope resolver and the handler, and take the
business savepoint after the reset. Every kernel service a module calls through `Themis.Kernel.Contracts`
(`IOrganisationReader`, `ISettingsReader`, `IPostingService`, `INumberSeriesService`, `IAccountResolver`,
`IAccessControl`) resets the role on successful return through the one internal helper `KernelServiceRole`; a service
that throws or caught a database error does not, since the transaction is then aborted. An architecture test keeps
that list exact (`KernelServiceRoleTests`).

`IUnitOfWork` no longer exposes `Connection` and `Transaction`. A module takes them from `ForRoleAsync(role)`, which
switches to its role first, and a module's Entity Framework context adds a command interceptor that calls
`EnsureRoleAsync(role)` before every statement (the fixture module's `FixtureRoleInterceptor` is the pattern). A raw
ADO.NET statement after a kernel call, or a context built without the interceptor, therefore runs as `themis_app` and
is refused with 42501. The posting service alone turns a numeric overflow (22003) of its own writes into the 422
`amount_out_of_range` under R-DOC-01; an overflow anywhere else is a 500 (RR-83).

**A request may switch only to the roles its assembly declares** (RR-33, milestone 3 step 1). An assembly with commands or
queries carries `[assembly: DatabaseRoles(...)]` once: the kernel's Contracts assembly names `themis_kernel`, a module's its
own role and `themis_kernel`, which the pipeline and the kernel services need. The same attribute on a command or query
narrows the list for that request; it cannot add a role or leave out `themis_kernel`. The dispatchers hand the list to the
unit of work (`RestrictRoles`) right after the transaction begins. A call that names another role throws
`DatabaseRoleRefusedException` before anything is sent: the request answers 500, nothing is stored or retried, and the log
names the request and the role, the answer neither. Code that catches the exception does not get past it, because the
dispatcher checks again after the scope resolver and the handler. A module names `themis_kernel` in that attribute and
nowhere else; `DatabaseRoleDeclarationTests` reads the compiled assemblies for it. It is a guard against mistakes, not
against hostile code. The scan does not see a role name put together at run time, a UTF-8 literal (`"..."u8`), or the role read
from `IUnitOfWork.CurrentRole` after `LockPartyDuplicateCheckAsync` or `LockAccessControlAsync`, which leave the connection as
`themis_kernel`. A `SET ROLE` sent as text on the shared connection passes the unit of work. So does a connection of the
module's own: `NpgsqlDataSource` is in the container. `DatabaseRoleDeclarationTests` pins the code that names it (the unit of work, its
registration and the host's readiness check), read from the compiled assemblies; it does not see a connection made from a connection string. When code hides the refusal and then
fails with another error, only that error is logged, without the refused role, and a 40001 or 40P01 is retried as usual (D-41).
The exception is a unique violation that a `UniqueConstraintRule` maps to a rejection: the dispatcher then raises the refusal, and
the log names the role.

## Row-level security on company scope

Since milestone 2 step 13a (D-79) the database itself refuses to show or change a row of another company than the one
a request names, on the 20 `kernel` tables that had a `company_id` column then (`document`, `document_line`, `fiscal_period`,
`fiscal_year`, `inventory_adjustment`, `inventory_entry`, `item_company`, `item_cost_state`, `journal_entry`,
`journal_line`, `manual_journal`, `number_series`, `outbox_event`, `posting_profile_rule`, `role_assignment`,
`setting_value`, `site`, `stock_balance`, `stock_status_change`, `warehouse`) and, since step 14, on `invariant_finding`. Row-level security is enabled and forced
on each, so the owner `themis_migrator` is bound too; no Themis role has BYPASSRLS, and the migration
`RowLevelSecurity` needs no superuser and no SECURITY DEFINER. It is a defence against mistakes, such as a query that
forgets its company filter, not against hostile code in the process: `themis_kernel` can call `set_config` itself.

**The context.** One transaction-local setting, `themis.company`, set by the unit of work with
`pg_catalog.set_config('themis.company', value, true)`, so it ends with the transaction and never leaks through the
connection pool. Its values: absent or empty (no context: no guarded row is visible and no write is accepted, fail
closed), `installation` (every row visible and writable), or a company id. Any other value raises 22P02 as soon as a
guarded row is checked, null-company rows and the read-open tables included; a statement that checks no row returns 0
rows without an error. A company id that is well formed but names no company (the all-zero id, say) is not malformed: it
sees the null-company rows and the read-open tables, as any company context does, and nothing else. Two SQL functions
read it, `kernel.company_visible(company_id)` and `kernel.company_writable(company_id)`: STABLE, not SECURITY DEFINER,
no SET clause (so PostgreSQL inlines them into the policies), with a SQL-standard body (`RETURN CASE ... END`) that
PostgreSQL binds when the function is created, so no operator, type or function in it is looked up on the caller's
search path; EXECUTE for `themis_kernel` and `themis_migrator` only. A module's role gets it with its first table that has
a company; `themis_purchasing` has none yet.

**The policies.** Per table, one policy per statement kind for `themis_kernel`: SELECT uses visible (the context is
installation, the row's company equals the context, or the row has no company); INSERT, UPDATE and DELETE use writable
(installation, or the row's company is not null and equals the context), UPDATE also for the new row. So in a company
context another company's row gives 0 rows to SELECT, UPDATE and DELETE, an INSERT for another company is refused, and a
null-company row is readable while an UPDATE or DELETE of it touches 0 rows. Two exceptions: `role_assignment`, `site`
and `warehouse` are readable in every context that is set (the access check reads all of a user's assignments, and
commands name another company's site or warehouse in their refusals), and an `outbox_event` with no company may be
inserted in any context that is set (COMPANY.UPDATE publishes a party event). `themis_migrator` has one allow-all
policy per table, so migrations, the seeders and the invariant queries of `db/invariants` work unchanged. The `company`
table, `audit_event`, `idempotency_record` and `document_transition` have no policy. `PolicyCatalogueTests` generates
the expected outcome of every statement kind per table from the catalogue, and fails when a table with a company column
in any schema but PostgreSQL's own has no policy; the one table it exempts by name is `fixture.counter`, of the test-only module.

**A module's table.** `RowLevelSecuritySql`, beside `GrantSql`, renders the same form for a module's table and role (milestone 3
step 1): enabled, forced, the allow-all policy for `themis_migrator`, and `rls_<module>_select`, `_insert`, `_update` and `_delete`.
Today only test tables of the fixture module are created with it; `ModuleTablePolicyTests` proves on `fixture.guarded_counter` that a module
reads and writes no row of another company, and none without a context.

**Its life in a request.** The command and query dispatchers open the transaction in the installation context
(`IUnitOfWorkFactory.BeginAsync(UnitOfWorkContext.Installation, ...)`), because the installation status, the principal,
the scope resolver and the access check read rows of every company before the request's company is known. Once the
scope is resolved and the permission granted, and before the idempotency lock and lookup, the business savepoint and
any handler code, the dispatcher calls `NarrowAsync(scope)` once: to the company for a Company or Site scope; an
Installation scope keeps the installation context. After that the unit of work refuses to set it again, and it refuses a
savepoint before narrowing, since a rollback to it would widen the context. The outbox relay and the idempotency purge
open their transactions in the installation context too; any other caller gets a transaction without a context. An
architecture test (`CompanyContextTests`) lists the callers of `UnitOfWorkContext.Installation` and `NarrowAsync`, keeps
the setting's name (in any case and spacing) and `set_config` out of every other source file, and holds the list of the
65 request types that declare the Installation scope. A source test cannot see a name built at run time, by
concatenation or from a computed value. Every log line after narrowing carries the scope `CompanyContext` (the company id, or
`installation`).

**Tests and psql sessions.** A test or a psql session that works as `themis_kernel` on a guarded table sets the context
first, in the same transaction, before or after `SET LOCAL ROLE` (the setting survives the role switch):

```sql
BEGIN;
SELECT pg_catalog.set_config('themis.company', 'installation', true);  -- or a company id
SET LOCAL ROLE themis_kernel;
SELECT count(*) FROM kernel.journal_line;
ROLLBACK;
```

Without it the count is 0. In C# tests `TestCompanyContext.InstallationSql` and `TestCompanyContext.CompanySql(id)` give
the same statements; a test that opens `NpgsqlUnitOfWork` itself passes `installationContext: true`, or
`UnitOfWorkContext.Installation` through the factory. A session as `themis_migrator` (the owner) sees every row through
its allow-all policy, and a superuser bypasses row-level security altogether, so neither proves a policy.

**The BI role sees every company.** The two reporting views run with their owner's rights, so the owner's allow-all
policy lets `themis_reporting` read every company's rows through them, with or without a context; it still cannot read a
kernel table. The `themis_reporting` credentials stay installation-wide and are handed out accordingly (see Reporting).
The audit trail and the idempotency records are installation-wide as well in Phase 0.

**A 500 from a policy.** A read that a policy filters returns no row, and the existing not-found handling answers. A
write that a policy refuses raises 42501 with the message `new row violates row-level security policy for table "<table>"`.
It is not mapped to a 4xx: the transaction rolls back, nothing is stored, it is not retried (only 40001 and 40P01 are),
and the answer is 500. It means a bug: some code tried to write a row of another company than the request's, or a
null-company row outside the installation context. The dispatcher logs the error once while the `CorrelationId`,
`UserId` and `CompanyContext` scopes are still open, and the exception handler logs it again afterwards; the two lines
share the correlation id. A request that the client cancels is not logged by the dispatcher, as before step 13a. 42501 is also the ordinary privilege error, so read the message, never the code alone.

**Behaviour to know.** These are PostgreSQL's rules, kept as known limits. The row lock has a test in
`PolicyCatalogueTests`; the foreign key and the unique key have tests in `ForeignKeyAndConflictTests`, each on one table
as an example:

- `SELECT ... FOR SHARE` or `FOR UPDATE` needs the UPDATE policy as well, so a locking read of a read-open row of another
  company (`site`, `warehouse`, `role_assignment`) or of a null-company row returns 0 rows although the plain read sees
  it. No merged statement takes such a lock; one that needs it is a design question, not a code change.
- Foreign key checks bypass the policies: a single-column foreign key to another company's row or to a null-company row
  is accepted (the composite foreign keys that carry `company_id` refuse it). Six single-column foreign keys point at
  guarded tables, as before step 13a: `journal_entry.fiscal_period_id`, `journal_entry.reversal_of_entry_id`,
  `inventory_entry.reversal_of_entry_id`, `journal_line.posting_rule_id`, `item_cost_state.last_inventory_entry_id` and
  `stock_balance.last_inventory_entry_id`.
- A unique violation (23505) is raised against a hidden row too, so a duplicate key can show that a row of another
  company exists. `ON CONFLICT DO NOTHING` against a hidden row does nothing silently; `ON CONFLICT DO UPDATE` against
  one is refused with 42501. The two `ON CONFLICT` clauses in product code (`LedgerStore`, on `item_cost_state` and
  `stock_balance`) are `DO NOTHING` on keys that start with `company_id`, written in the request's own company.
- PostgreSQL cannot estimate the policies' CASE expression, so its row estimates drop. A reviewer measured with 100,000
  generated rows per large table: for the stock on hand of one company it expected 1 row where 20,000 came (19,860
  without the policies), and in a join a hash join became a nested loop, 154 ms against 97 ms. The index conditions
  stay. The step's own timings come from small data; measure again at a realistic volume before Phase 1 lists and reports.
- FORCE binds the owner too, so `pg_dump` as `themis_migrator` fails with `query would be affected by row-level security
  policy for table "site"`. A superuser's dump works; take backups as a superuser (RR-27).

## Identity

Themis never handles passwords (D-12). The host trusts one OpenID Connect provider, configured in section `Identity`
of `appsettings`: `Authority` (the issuer, `http://localhost:8080/realms/themis` for the compose stack), `Audience`
(`themis-api`) and `RequireHttpsMetadata` (false only for the local stack). Tokens are validated by the standard
JWT bearer handler against the provider's discovery document. Without an authority the host starts, serves its
health endpoints and answers 401 to every command and query.

Permissions, roles and assignments live in the ERP (Phase 0 Specification, Security entities):

| Table | Holds |
|---|---|
| `user_account` | a user per OpenID Connect subject (`external_subject`), display name and email (all three personal data), service account flag, status Active or Disabled. Named `user_account` because `user` is reserved in PostgreSQL |
| `permission` | the command catalogue: one row per command plus one `TYPE.READ` per resource type with a query (D-47), with a risk level (`INVENTORY_ADJUSTMENT.POST` is Sensitive). Seeded by `Themis.Migrator` on every run from `PermissionCatalog` in `Themis.Kernel.Identity`; a unit test keeps catalogue and command types equal in both directions |
| `role`, `role_permission` | named sets of permissions; `is_system` marks the shipped role ACCESS_ADMINISTRATOR |
| `master_data_domain` | the five master data domains, each with the role that owns it (since step 13, D-78). The owner role records who answers for the domain and grants nothing |
| `role_assignment` | a role held by a user in one company, optionally narrowed to one site, valid from `valid_from` (inclusive) to `valid_to` (exclusive) on the company's business date (R-TIME-01). Assignments end by `valid_to`; nothing is deleted |
| `sod_conflict` | the pairs one user may not hold in the same company (R-SEC-02), seeded with the specification's v1 examples and added to by SOD_CONFLICT.CREATE; the fixture seeder refuses a fixture that combines a pair |

The system user (`WellKnownUsers.System`, subject `themis:system`) owns every row written outside a command:
migrations and fixture seeds. Audit events and idempotency records reference the user table; the system user can
never act through the API. Since milestone 2 step 13 it is also the actor of the operator commands.

The milestone 1 fixture (`--fixture milestone-1`) adds two users, mapped to the users of the Keycloak realm in
`docker/keycloak/themis-realm.json`, both assigned to company SE01 without site restriction:

| User | Password (compose stack only) | Roles | May post | May create items |
|---|---|---|---|---|
| `clerk` | `clerk` | INVENTORY_PREPARER, INVENTORY_POSTER, ITEM_MAINTAINER, JOURNAL_PREPARER and JOURNAL_POSTER | yes | yes |
| `preparer` | `preparer` | INVENTORY_PREPARER and JOURNAL_PREPARER | no | no |

INVENTORY_PREPARER grants COMPANY.READ, ITEM.READ and CREATE, UPDATE, DISCARD and READ of INVENTORY_ADJUSTMENT and,
since milestone 2 step 10, of STOCK_STATUS_CHANGE;
INVENTORY_POSTER grants POST and REVERSE of both document types; since milestone 2 step 11 JOURNAL_PREPARER grants CREATE,
UPDATE, DISCARD and READ of MANUAL_JOURNAL and JOURNAL_POSTER its POST, REVERSE and READ; ITEM_MAINTAINER grants ITEM.CREATE and ITEM.READ (step 5
brief, acceptance 6: the preparer without ITEM.CREATE gets 403). The fixture seeder only inserts, so a development
database seeded before ITEM.CREATE left INVENTORY_PREPARER keeps the old row; reset the stack (`docker compose down
-v`) to get the current fixture. To call the API from the compose stack, take a token with the password grant and
send it as a bearer token:

```bash
curl -s -X POST http://localhost:8080/realms/themis/protocol/openid-connect/token \
  -d grant_type=password -d client_id=themis-api -d client_secret=themis-dev-secret \
  -d username=clerk -d password=clerk | jq -r .access_token
```

A token of this realm expires after 300 seconds. The API accepts it for up to five minutes more and then answers 401 `authentication_required`; take a new one
before it expires.

**The `sub` of a user.** The bootstrap file and USER.CREATE want a user's external subject: the `sub` claim of their token. In Keycloak it is the
user's ID in the admin console. To read it from a token in `$TOKEN`:

```bash
jq -rR 'split(".")[1] | gsub("-"; "+") | gsub("_"; "/") | @base64d | fromjson | .sub' <<< "$TOKEN"
```

**Test token issuer.** The integration tests configure `Identity:TestIssuer:Issuer` and
`Identity:TestIssuer:SigningKey` (base64, at least 32 bytes) instead of an authority and mint their own HMAC-signed
tokens, so issuer, audience, signature and lifetime are still validated without a provider running. The host refuses
to start with a test issuer configured outside the Development and Test environments.

### Users, roles, role assignments, conflict pairs and domain owners

Milestone 2 step 13 (D-78) adds the commands on the tables above, all installation scope and Sensitive, with
their reads (`docs/commands.md` lists each command's rules, events and error codes):

| Route under `/v1/kernel` | Commands and reads |
|---|---|
| `/users` | USER.CREATE, UPDATE, DISABLE, ENABLE and ANONYMISE; one user, and the list paged with `after` and `limit` (1 to 200, default 100), answered as `items` and `next` |
| `/roles` | ROLE.CREATE, UPDATE and SET_PERMISSIONS; one role with its permissions, and the list |
| `/role-assignments` | ROLE_ASSIGNMENT.ASSIGN and END; one assignment, and the list by `userId`, `roleId` or `companyId`, paged as the users |
| `/sod-conflicts` | SOD_CONFLICT.CREATE with `permissionA` and `permissionB`; the list. No command changes or deletes a pair |
| `/master-data-domains` | MASTER_DATA_DOMAIN.SET_OWNER on `/{code}/set-owner`; one domain by its code, and the five |
| `/audit-events` | AUDIT.READ, see The audit trail below |

- **Personal data.** A user's external subject, display name and email, and the reason of DISABLE, ENABLE and ANONYMISE, are personal data
  (D-73): audit events hold references and outbox events hold the id, the status and the service account flag only.
  ANONYMISE erases every value written before it. The reason of the ANONYMISE itself is written after the erasure and
  stays, so it should not name the person. The system user's row is the one exception: a migration of milestone 1 audited
  it in plain text, and it names no person.
- **Segregation of duties.** ASSIGN and SET_PERMISSIONS check the pairs of `sod_conflict` (R-SEC-02) day by day, from the
  company's business date or `validFrom` on: a pair counts only on a day on which both assignments are valid, `valid_to`
  being the first day that is not. A pair with an installation-scope permission counts across companies (D-70). Both
  commands take one advisory lock before any row lock (Lock order, class 0b), so two of them cannot each pass a check that
  the other makes untrue.
- **A new time zone.** An assignment is valid on the business dates of its company, so a new zone moves it. A
  COMPANY.UPDATE that changes the time zone (possible until the first posting) takes the same lock and checks, with the new
  zone, every user who has an assignment there that has not ended, over all of that user's assignments. It is refused with
  422 `segregation_of_duties_conflict` when such a user would hold a pair, also one they already held for another reason:
  end one of the assignments first. Any other COMPANY.UPDATE takes no such lock (release 13-4).
- **A new conflict pair.** SOD_CONFLICT.CREATE takes the same lock and is refused while a role holds both permissions (the
  answer names the roles, also one nobody is assigned) or a user holds both now or later (it names the users). Pairs the
  code ships, and permissions a release adds to the shipped role, come from the migrator, which checks no holder: such a
  pair shows at the user's next assignment change (known limit, RR-157).
- **Reading personal data.** Two shipped pairs (D-78, release 13-3) keep AUDIT.READ_PERSONAL_DATA away from a holder of
  ROLE_ASSIGNMENT.ASSIGN or ROLE.SET_PERMISSIONS, in any company, so nobody can hold it while they give out roles.
  An access administrator can still schedule it for themself for a period without their administrator role, which the audit
  trail shows (RR-158). Give it to another user, through a role that holds neither of those two.
- **Permissions of a process module** (S5-17, D-90). `PermissionCatalogue` joins the kernel's `PermissionCatalog` with the list each module declares in its
  Contracts project (`ModulePermissions`). The migrator writes it, and ROLE.SET_PERMISSIONS, SOD_CONFLICT.CREATE and the scope check of an installation permission
  read it, so a permission of a module is granted like any other. The host refuses to start, and the migrator gives exit code 12, when the list
  breaks a rule. `PermissionListTests` keeps code from reading the kernel's list as the installation's. No shipped or owner role holds a module's permission.
- **The shipped role.** `ACCESS_ADMINISTRATOR` (`role.is_system`) is seeded with the permission catalogue on every migrator
  run, which also adds a permission a new release gives it, with an audit event. No command changes it (`role_is_system`).

**Recreate every development and test database for step 13.** The fixture seeder now writes a user's name and email as
references, and Themis.Migrator refuses a database whose audit trail holds them in plain text (exit code 10). For the
compose stack that is `docker compose down -v`, then the steps under The local stack.

### The audit trail

`GET /v1/kernel/audit-events` (AUDIT.READ; Sensitive, installation scope, held by ACCESS_ADMINISTRATOR) reads the audit events of
every company in order of time and id. Reading writes no audit event.

| Parameter | Meaning |
|---|---|
| `entityType` with `entityId`, `userId`, `commandId` | At least one of the three; an event matches every filter given. `userId` is the acting user. The entity types are the names in the Audits rows of [commands.md](commands.md), such as `Document` |
| `from` (inclusive), `to` (exclusive) | Instants with an offset, such as `2026-01-31T08:00:00Z`; write the plus sign of `+01:00` as `%2B` |
| `after`, `limit` | The id of the last event seen, and 1 to 200 events (default 100); `next` in the answer is the next `after` |

An event whose stored change is not a set of before and after pairs is returned with an empty `changes` and
`unreadableChanges` true, never as a 500, and its stored value is not shown (H1-1, D-80); for every other event `unreadableChanges` is
false. No command writes such an event.

A value that is personal data shows as an object: `{"state": "resolved", "value": ...}` for a caller who also holds
AUDIT.READ_PERSONAL_DATA, which no shipped role has, and else `{"state": "restricted"}`; `erased` and `unavailable` show for
every caller. Two known limits (RR-157): an event that commits late with an earlier time can be missed by a reader already
past it, and the external subject in the events of release 13-1 is plain text, which shows as stored and no erasure reaches.

## The operator tool

`Themis.Operator` runs the four operator commands (D-78). They have no HTTP route and no role can hold them; Themis.Host
refuses them. Whoever runs the tool needs access to the server itself: it connects to PostgreSQL as `themis_app` with the
connection string of the host, so **access to the server is the only control on who may run it**.

```bash
export ConnectionStrings__Themis="Host=localhost;Port=5432;Database=themis;Username=themis_app;Password=themis"
dotnet run --project src/Themis.Operator -- bootstrap bootstrap.json --operator-name "Test Operator" --reason "First set-up"
dotnet run --project src/Themis.Operator -- suspend --operator-name "Test Operator" --reason "Restore test"
dotnet run --project src/Themis.Operator -- resume --operator-name "Test Operator" --reason "Restore test done"
dotnet run --project src/Themis.Operator -- grant-access-administrator <external subject> <company code> --operator-name "Test Operator" --reason "Nobody can assign roles"
```

| Verb | Command | What it does |
|---|---|---|
| `bootstrap <file>` | INSTALLATION.BOOTSTRAP | Sets an empty installation up, once |
| `suspend`, `resume` | INSTALLATION.SUSPEND, RESUME | Stops every command with 503 `installation_suspended` while queries keep working, and starts them again |
| `grant-access-administrator` | ROLE_ASSIGNMENT.RECOVER | Gives ACCESS_ADMINISTRATOR in a company to an existing Active user, for an installation where nobody can assign roles any more |

- **Every run is audited** with the system user as actor. The operator name (1 to 200 characters) and the reason (1 to 500)
  are required and stand in plain text in the audit event and in the outbox event, which leaves Themis for its consumers.
  The operator name is free text and is **not** classified as personal data, so no erasure ever reaches it: give a
  name that may stay for good, such as a function or a staff signature, and name no other person in the reason.
- **The tool takes no password** and reads the connection string from the environment only. It never migrates: run
  Themis.Migrator first.
- **`suspend` does not wait for commands that are already running.** One that started before the suspension still commits after
  the tool returns. Before a backup or a restore, stop the host as well.
- **Every run is a new command.** Repeating `bootstrap`, `suspend` or `resume` is refused. Repeating
  `grant-access-administrator` makes a second assignment of the same role; read the assignments first if an answer was lost.
- **Output.** The result is JSON on standard output. A refusal is problem details (R-API-03) on standard error.

| Exit code | Meaning |
|---|---|
| 0 | Done |
| 1 | Usage error, or a bootstrap file or argument that cannot be read |
| 2 | Connected as another role than `themis_app` |
| 3 | PostgreSQL is not reachable |
| 4 | The command was refused; the problem details say why |
| 8 | PostgreSQL refused a statement |

### Bootstrap

A database that Themis.Migrator set up without a fixture answers every command 503 `installation_not_bootstrapped`. A read answers 403
`subject_unknown` instead, because no user exists yet: before the bootstrap that points at the missing set-up, not at the user. The
bootstrap creates, in one transaction and by the checks of the commands for each: the installation, the first chart of
accounts (header only), the first company with a party of its own, the first administrator, the five owner roles with the
five master data domains, and the administrator's assignment of ACCESS_ADMINISTRATOR in the company from its business date
on. It is refused when an installation exists (`installation_exists`), so a database with the milestone 1 fixture cannot be
bootstrapped. A sample file, with test data only:

```json
{
  "installation": { "code": "THEMIS-TEST", "name": "Themis test installation", "defaultLocale": "sv-SE" },
  "chartOfAccounts": { "code": "BAS", "name": "Test chart of accounts" },
  "company": {
    "code": "SE99",
    "legalName": "Example Fasteners Test AB",
    "organisationNumber": "555555-0000",
    "countryCode": "SE",
    "baseCurrency": "SEK",
    "timeZone": "Europe/Stockholm",
    "fiscalYearStartMonth": 1,
    "chartOfAccountsCode": "BAS",
    "taxRoundingLevel": "Line"
  },
  "administrator": { "externalSubject": "<the sub claim the identity provider issues; see Identity>", "displayName": "Test Administrator" }
}
```

`vatNumber` and `roundingMode` of the company and `email` of the administrator are optional. A real file holds personal
data: keep it out of the repository and delete it after the run. A refusal names a member by its path in the file, such as
`company.legalName`.

The administrator can then sign in, create users and roles and assign them, and nothing else. The owner roles
(`ORGANISATION_OWNER`, `CHART_OWNER`, `PARTY_OWNER`, `ITEM_OWNER`, `POSTING_PROFILE_OWNER`) hold the commands and reads of
their master data and are ordinary roles that an administrator may change. Some permissions are in none of them and
need a role of the installation's own:

- fiscal years, fiscal periods and settings, which are no master data domain, and every document command;
- PARTY.ANONYMISE and PARTY.OVERRIDE_DUPLICATE, so that whoever creates parties does not also override the duplicate check;
- ADDRESS.ANONYMISE and CONTACT.ANONYMISE, which erase for good, as PARTY.ANONYMISE does.

## Master data

Step 5 brings the master data entities of the Phase 0 Specification into the kernel (P-02): `unit_of_measure`,
`currency`, `item_posting_group`, `item` and `item_company`. Reference data is seeded by the migration itself, in
every installation, with one audit event per row under the system user and command name `SYSTEM.MIGRATE`
(R-AUD-01): the units `H87` (piece, 0 decimals), `KGM` (kilogram, 3) and `MTR` (metre, 3), and the currencies `SEK`
and `EUR` (2 minor units). The rows carry fixed, name-derived identifiers so that a re-run on a restored database
inserts nothing. The item posting group `TRADE_GOODS` is company configuration, not reference data, so it comes only
with `--fixture milestone-1`, under `SYSTEM.SEED_FIXTURE` like the organisation fixture. References to reference data
are by code and are real, validated foreign keys: `item.base_unit` to `unit_of_measure.code`,
`company.base_currency` to `currency.code`, `item_company.item_posting_group` to `item_posting_group.code`; the
default warehouse of an item in a company must belong to that company (company scope convention). The kernel role
holds SELECT, INSERT and UPDATE on the five tables and never DELETE (R-MD-03).

An item is installation-wide and its company row holds what differs per company (D-43). `ITEM.CREATE`
(`POST /v1/kernel/items`) creates both in one command for the company in the body, which is also the command's scope
(R-SEC-01). The item number is stored uppercase and is unique per installation; a duplicate is 422 with ruleId
`R-MD-05` and code `item_number_duplicate`; a sales multiple or minimum order quantity finer than the base unit's
decimals is 422 with ruleId `R-INV-02` and code `quantity_precision`, the field named in the error's details, the
same rejection `Quantity.Create` gives everywhere (Build Brief, Errors: a value that breaks a rule tied to master
data is a 422 with that rule). An unknown base unit, item posting group or default warehouse, or a warehouse of
another company, is a 400 with its own code (`base_unit_unknown`, `item_posting_group_unknown`,
`default_warehouse_unknown`, `default_warehouse_other_company`) and no ruleId. Found inside the transaction, all of
these are stored as the key's result, so a replay returns the same status (Build Brief, Errors). Shape
errors (`description_required`, `net_weight_kg_negative`, `net_weight_kg_precision` and the like) are refused before
the transaction and are not stored, so a corrected retry with the same key runs. An unknown enum value such as a
costing method other than `MovingAverage` is refused at binding. The command writes one audit event and one outbox
event per created row: `ITEM_CREATED` with the item's id as aggregate id and `ITEM_COMPANY_CREATED` with the company
row's id (D-44). Sales multiple and minimum order quantity are returned at the base unit's decimals (`10` pieces,
`0.250` kilograms) and the net weight without trailing zeros, on create and on read alike, so both return the same
text whatever scale the client sent (D-37, R-INV-02); the columns themselves are `numeric(20,6)`, and a net weight
with more than six decimals is refused (`net_weight_kg_precision`).

The reads `GET /v1/kernel/companies/{companyId}/items/{id}` and
`GET /v1/kernel/companies/{companyId}/items/by-number/{itemNumber}` need `ITEM.READ` in the company of the route
(D-47); the scope is checked before anything is loaded, so a company the user is not assigned to is 403 even for an
item that exists, and an item without a row in that company is 404 `item_not_found`. Item updates and status changes
have commands of their own ([commands.md](commands.md)), and so have the item units below; attribute templates and prices are not built. The default
sales unit is refused (`default_unit_not_supported`) until sales is built.

### Item units and replenishment

Milestone 3 step 2, release 2-2 adds `kernel.item_unit` (D-86): a pack level of an item, installation-wide like the item, where 1 unit is
`factorToBase` base units. No document can use one yet: every line is in the base unit until milestone 3 step 5.

| Command | Route | What it does |
|---|---|---|
| `ITEM_UNIT.CREATE` | `POST /v1/kernel/item-units` | `itemId`, `unitCode` (unique for the item, `item_unit_duplicate` under R-MD-05; never the item's base unit, `unit_code_is_base_unit`), `factorToBase` above zero, `purposes`: Sales, Purchase or both |
| `ITEM_UNIT.UPDATE` | `POST /v1/kernel/item-units/{id}/update` | restates factor and purposes; the item and the code are fixed (`item_unit_key_fixed`) |

The reads are `GET /v1/kernel/item-units/{id}` and `GET /v1/kernel/item-units?itemId=`, ordered by unit code, with `ITEM_UNIT.READ`. The three
permissions are installation-scope and Normal, and the owner role `ITEM_OWNER` holds them.

- The factor is a `Rate`, a string in JSON, never rounded. It is fixed once a line of the item with the unit stands on a document that is neither
  Draft nor Discarded, a Cancelled line included (R-UOM-01, `item_unit_factor_fixed`); a different factor then needs a new code.
- A unit code is not checked against a list, so a mistyped one is accepted. It cannot be renamed or removed.
- Item units have no row-level security, because they have no company.

An ItemCompany row has five more members, on `ITEM.CREATE`, `ITEM_COMPANY.CREATE` and `ITEM_COMPANY.UPDATE`. Nothing reads them yet:

| Member | Value |
|---|---|
| `defaultPurchaseUnit` | empty, which means the item's base unit, or the code of an item unit of the item for Purchase. Any other value, the base unit's own code included, is 400 `default_purchase_unit_invalid`. `ITEM.CREATE` takes none, because a new item has no item units |
| `reorderPoint`, `reorderQuantity`, `safetyStock` | a quantity in the base unit, 0 or more, with at most its decimals (`quantity_precision` under R-INV-02) |
| `leadTimeDays` | 0 to 3,650 |

- **`ITEM_COMPANY.UPDATE` restates the whole row.** A client that does not send the five members clears them.
- An item unit that a row names as its default, in any company and row status, keeps the purpose Purchase (R-DOC-01, `item_unit_purpose_in_use`).
- `ITEM.UPDATE` refuses another base unit while the item has an item unit, or while a row in any company and status holds one of the three
  quantities, 0 included (R-MD-06, `base_unit_fixed`; the message names the companies). `ITEM_COMPANY.UPDATE` does not take an Inactive row, so
  reactivate the row, clear the value, and deactivate it again. An item unit cannot be removed, so it fixes the base unit for good.
- Locks (R-LED-08): the item row, then the ItemCompany row, then the item unit row, then the company row. `ITEM_UNIT.CREATE` and a command that
  sets one of the three quantities hold the item row FOR SHARE against a change of the base unit; a command that names a default holds the item
  unit row FOR SHARE against the removal of its purpose.

### Addresses and contacts of a party

Milestone 3 step 3, release 3-1 adds `kernel.address` and `kernel.contact` (D-88). Both belong to a party and to the installation, so they have no
company and no row-level security. No document uses them yet.

| Command | Route | What it does |
|---|---|---|
| `ADDRESS.CREATE` | `POST /v1/kernel/addresses` | `partyId`, `purposes` (Legal, BillTo, ShipTo, at least one), `line1`, `postalCode`, `city`, `countryCode`, `validFrom`; optional `attention`, `line2`, `region`, `validTo` |
| `ADDRESS.UPDATE` | `POST /v1/kernel/addresses/{id}/update` | restates the address in place; the party is fixed (`address_party_fixed`) |
| `ADDRESS.ANONYMISE` | `POST /v1/kernel/addresses/{id}/anonymise` | erases one address that has a `validTo` and that no site and no party role names (`address_not_ended`, `address_in_use`) |
| `CONTACT.CREATE`, `CONTACT.UPDATE` | `POST /v1/kernel/contacts`, `.../{id}/update` | `name`; optional `email`, `phone`, `jobTitle`, `purposes` (Ordering, Invoicing, Delivery, Certificates) |
| `CONTACT.DEACTIVATE`, `CONTACT.REACTIVATE` | `.../{id}/deactivate`, `.../{id}/reactivate` | between Active and Inactive |
| `CONTACT.ANONYMISE` | `POST /v1/kernel/contacts/{id}/anonymise` | erases one Inactive contact |

The reads are `GET` on the same paths, one record or the list of one `partyId`, with `ADDRESS.READ` and `CONTACT.READ`. All ten permissions are
installation-scope, the two ANONYMISE Sensitive and the others Normal.

- `validTo` is the first day the address is no longer valid. A party has at most one Legal address at a time (R-MD-02, `legal_address_overlap`);
  `ex_address_legal_no_overlap` is the backstop.
- CREATE and UPDATE are refused on an Inactive and on an anonymised party (R-DOC-01), and allowed on a Blocked one. The other commands look only at
  the address or contact. A company's own party takes addresses and contacts as any other.
- The texts of an address, and the name, e-mail address, phone number and job title of a contact, are classified (D-66): the audit event holds
  references, and the outbox events hold none of them.
- **The duplicate check (R-MD-01).** `kernel.party.duplicate_key_postal` holds the normalised postal code of the Legal address with the latest
  `validFrom`. A match on the name needs equal postal keys, or none on either side. Every address command on an address that is Legal before or
  after it writes the key under lock class 0 and, but for ANONYMISE, checks the name again when the key changed. The key is no part of
  the party record: it raises no version, so the check reads it itself after the lock for every caller.
- **Erasure.** An erased address or contact has `isAnonymised` true and a fixed text, and takes only the read (`address_anonymised`,
  `contact_anonymised`). `PARTY.ANONYMISE` erases every address and contact of the party in its own transaction, each with its own audit event and event.
- **A site** takes an `addressId` of its company's own party (`address_unknown`, `address_other_party`). `SITE.UPDATE` restates the site, so one without
  it clears the address. The foreign key does not hold whose address it is; the commands do.
- Locks (R-LED-08): class 0 when the address is Legal, then the party row FOR SHARE, then its postal key, then the address or contact row. The party is
  written **before** the address on purpose: a command on the same address that is not Legal holds the party FOR SHARE and still has to write
  the address, so the other order lets the two wait for each other. A SITE command holds the address row FOR SHARE.

### Party roles and the preferred supplier

Milestone 3 step 3, release 3-2 adds `kernel.party_role` (D-88): the terms on which one company deals with a party. There is one role per party,
company and role type (R-MD-05, `party_role_duplicate`). A role has a company, so its permissions are company-scope and row-level security hides
the roles of other companies (D-79). Only the role type Supplier is accepted yet (`role_type_not_supported`), and no document reads a role yet.

| Command | Route | What it does |
|---|---|---|
| `PARTY_ROLE.CREATE` | `POST /v1/kernel/party-roles` | `partyId`, `companyId`, `roleType`, `currency`, `paymentTermsId`, `partyPostingGroup` (Domestic, EU, NonEU), `vatStatus` (Registered, NotRegistered), `validFrom`; optional `incoterm`, `incotermPlace`, `defaultBillToAddressId`, `defaultShipToAddressId`, `completeDeliveryOnly`, `overDeliveryTolerancePct`, `validTo` |
| `PARTY_ROLE.UPDATE` | `POST /v1/kernel/party-roles/{id}/update` | restates the role in place, Active or Blocked; the party, the company and the role type are fixed (`party_role_party_fixed`, `party_role_company_fixed`, `party_role_type_fixed`) |
| `PARTY_ROLE.BLOCK`, `PARTY_ROLE.UNBLOCK` | `.../{id}/block`, `.../{id}/unblock` | between Active and Blocked; BLOCK takes a `reason`, which is classified (D-66) and in no event |
| `PARTY_ROLE.DEACTIVATE`, `PARTY_ROLE.REACTIVATE` | `.../{id}/deactivate`, `.../{id}/reactivate` | from Active or Blocked to Inactive, and back to Active |

The reads are `GET /v1/kernel/companies/{companyId}/party-roles/{id}` and `GET /v1/kernel/companies/{companyId}/party-roles`, which `partyId`
narrows to one party, with `PARTY_ROLE.READ`. They show ids and never the party's name.

- **The party (R-DOC-01).** CREATE, UNBLOCK and REACTIVATE need it Active and not anonymised. PARTY.BLOCK leaves the roles as they are.
  PARTY.DEACTIVATE is refused while a role of the party is Active or Blocked in any company (`party_has_active_roles`, which names up to ten).
  A company's own party is never a supplier of that company (`party_own_company`), and may be one of another.
- **The company.** CREATE needs it Active (`company_not_active`); the other commands do not look at it.
- **The default addresses** are addresses of the role's own party with the purpose BillTo or ShipTo, and not anonymised. They are checked when a command
  changes them, so an address that ends or loses its purpose later stays named. ADDRESS.ANONYMISE is refused while a role of any status names
  the address.
- **Personal data.** `incotermPlace` is free text and can hold a sole trader's home address, so it is classified as the reason of a BLOCK is (D-66): the audit
  event holds a reference and no outbox event has it. PARTY.ANONYMISE erases the stored values of both in every company, and empties the place
  on each role that holds one, with a new version, an audit event and the event `PARTY_ROLE_ANONYMISED`. Other roles do not change.
- **Documents (milestone 3 step 5, release 5-4; S5-9, S5-11).** PARTY_ROLE.DEACTIVATE is refused while a document in an open status names the role (`open_documents`). PARTY.ANONYMISE is refused while a
  document of the party must be kept (`retention_period_open`), and erases the party's data on its documents: see "What a master data command asks of the documents" below.
- `incoterm` is one of the eleven Incoterms 2020 codes (`incoterm_unknown`).
- `overDeliveryTolerancePct` is a `Percent`: a decimal string with at most four decimals, never rounded, here from 0 to 100.
- **The preferred supplier.** `preferredSupplierRoleId` on `ITEM.CREATE`, `ITEM_COMPANY.CREATE` and `ITEM_COMPANY.UPDATE` names a role of the row's company:
  400 `preferred_supplier_unknown` when it does not exist or belongs to another company, `preferred_supplier_not_supplier` for another role
  type, 422 `preferred_supplier_inactive` for an Inactive role. A Blocked role is accepted, an unchanged value is not checked again, and
  `ITEM_COMPANY.UPDATE` without the member clears it. PARTY_ROLE.DEACTIVATE does not look for these rows.
- Locks (R-LED-08): every role command but READ holds the party row FOR SHARE before its own row; then the default addresses it newly names, FOR
  SHARE in id order. CREATE reads the company **without** a lock: COMPANY.UPDATE locks its company before its party, and a role command
  that held the party and then waited for a company would take the two in the other order. PARTY.DEACTIVATE and ADDRESS.ANONYMISE read
  the roles in a statement after their own update. PARTY.ANONYMISE writes the roles last, after the addresses and contacts, in id order.

### Payment terms and exchange rates

Milestone 3 step 2, release 2-1 adds two installation-wide entities (D-86) in `kernel.payment_terms` and `kernel.exchange_rate`. Nothing uses
them yet: no due date is computed and no document stores a rate.

| Command | Route | What it does |
|---|---|---|
| `PAYMENT_TERMS.CREATE` | `POST /v1/kernel/payment-terms` | `code` (unique, `payment_terms_duplicate` under R-MD-05), `name`, `netDays` 0 to 365, `basis` DocumentDate or EndOfMonth |
| `PAYMENT_TERMS.UPDATE` | `POST /v1/kernel/payment-terms/{id}/update` | restates name, net days and basis; the code is fixed (`payment_terms_code_fixed`) |
| `EXCHANGE_RATE.CREATE` | `POST /v1/kernel/exchange-rates` | 1 `fromCurrency` = `rate` x `toCurrency` on `rateDate`, with `rateType` Daily or Manual and an optional `source`; unique per pair, date and type (`exchange_rate_duplicate` under R-MD-05) |
| `EXCHANGE_RATE.UPDATE` | `POST /v1/kernel/exchange-rates/{id}/update` | restates rate and source, and a source left out is cleared; the pair, date and type are fixed (`exchange_rate_key_fixed`) |

The reads are `GET` on the same paths, with `PAYMENT_TERMS.READ` and `EXCHANGE_RATE.READ`. The payment terms are one list by code. The rates come
in pages by id, the order of entry, as the user list: `after`, `limit` (100, at most 200), and the filters `fromCurrency`, `toCurrency`, `rateType`,
`dateFrom` and `dateTo`, both dates inclusive. All six permissions are installation-scope and Normal; of the owner roles, `PARTY_OWNER`
holds those of the payment terms and `CHART_OWNER` those of the rates.

- A rate is a `Rate` (`Themis.Kernel.Primitives`): at most ten digits before the decimal point and ten after it, a string in JSON (D-37), never
  rounded. One that does not fit is 400 `value_out_of_range`, one that is not above zero 400 `rate_not_positive`.
- A rate can be changed, and one for an earlier date added, at any time. Nothing checks whether a document has used it.
- Neither table has row-level security, because neither has a company. That only an installation-scope permission writes them is held by the
  pipeline, not by the database.

`IExchangeRateLookup` is the one rule for the rate of a document (R-MON-03, P32-5): from the document's currency to the company's base currency it
gives 1 when they are the same, else the Daily rate of the date, else the latest earlier Daily rate that is no more days old than
`document.exchange_rate_max_age_days` allows (0 by default, so none), else 422 `exchange_rate_missing`. It never uses a Manual rate, the inverse
or a third currency. The setting's value is the one in force when the lookup runs, not on the rate date. The result says which date the rate is of
and whether it is older; the caller writes an older one to its audit event. The interface is internal to the kernel, so a module cannot call it. **It has
no caller yet**: the first is the posting of the goods receipt, milestone 3 step 7.

## General ledger

Step 6 brings the general ledger core into the kernel: `kernel.account` (number unique per chart, R-MD-05; type,
control flag and status as in the Specification) and `kernel.posting_profile_rule` (a company's mapping of an account
role to an account, keyed by the role's mapping keys, effective-dated). Both are company configuration, so they come
with `--fixture milestone-1` only, each row with one `SYSTEM.SEED_FIXTURE` audit event and no outbox event: in the
BAS chart, `1460` Lager av handelsvaror (Asset, control) and `TEST-ADJ` "Test placeholder, inventory adjustment
(D-20 open)" (Expense, non-control, letters on purpose so it can never be mistaken for a BAS account), and the rules
INVENTORY for `TRADE_GOODS` to 1460 and INVENTORY_ADJUSTMENT for `TRADE_GOODS` with reason `CountDifference` to
TEST-ADJ, both valid from 2026-01-01 open-ended. Since milestone 2 step 5 (P5-13) the reasons `Scrap`, `Other` and
`OpeningBalance` have their own rules to TEST-ADJ too, so the profile is complete for `TRADE_GOODS` and ITEM.CREATE
accepts its items; the R-PP-02 tests remove a rule through the incomplete-profile test seam. Since step 5 every rule
also carries `chart_id`, its company's chart, with composite foreign keys `(account_id, chart_id)` to the account and
`(company_id, chart_id)` to the company, so a rule's account always lies in its company's chart (D-69).

The account roles are the Specification's system-defined list, a catalogue in code (`AccountRoles` in
`Themis.Kernel.Contracts`, no table, D-46) with each role's mapping keys and whether it must map to a control
account. The database constraints are generated from it: the `account_role` check lists the roles; R-PP-06 (a rule
sets only the keys of its role) is a check per role; R-PP-04 is the stored column `expects_control` with a composite
foreign key `(account_id, expects_control)` to the account's `(id, is_control)`, so a control role cannot point at a
non-control account and a referenced account cannot flip its control flag. The no-overlap rule (R-MD-02) is an
exclusion constraint over company, role, the five keys and the half-open validity range; an empty key is coalesced to
a sentinel inside the constraint, so two rules that both leave the same key empty overlap, while the stored columns
stay NULL and mean "any value" for resolution. An integration test probes every role against the database, so a role
added to the catalogue without its migration fails CI. `tax_code_id` exists without a foreign key until the TaxCode
table does; the R-PP-06 check keeps it empty for every milestone 1 role.

`PostingProfileValidator` (`Themis.Kernel.Posting`) is the rule check the seeder and, since milestone 2 step 5, the
posting profile rule commands run: no ship-to scope and no tax code yet, the account Active and in the company's chart
(R-PP-07), R-PP-04 and R-PP-06, every violation a 422 with its rule. `IAccountResolver` (contract in
`Themis.Kernel.Contracts`, implemented in `Themis.Kernel.Posting`) resolves an account for a company, role, posting
date and the line's keys on the command's unit of work, exactly as the Specification's algorithm says: candidates
valid on the date whose non-empty keys equal the line's, only the role's keys compared; ranked by item posting group,
then party posting group or ship-to scope, then tax code, then reason code (R-PP-01, D-19); no candidate is a
rejection with R-PP-02 naming the role, the keys and the date; a winner whose account is not Active is R-PP-02 as
well, and resolution never falls back to a less specific rule (D-49). The result carries the account, the role and
the rule id for the journal line's explainability. Step 8 calls it; nothing posts in step 6.

## Documents

Step 7 brings the document framework into the kernel (D-39, D-40): the registry tables `document_type`,
`document_type_status` (since milestone 3 step 1) and `document_transition`, the shared tables `document` and `document_line`, the INVENTORY_ADJUSTMENT extension
`inventory_adjustment` (one row per document, keyed by the document id, holding `reason_code`) and `number_series`.
`document_link` came with milestone 3 step 5 (see the document contract below); `attachment` came with milestone 3 step 4 (see Attachments below). The registry is a catalogue in code (`DocumentTypes` in
`Themis.Kernel.Contracts`) that `Themis.Migrator` writes to these tables on every run under `SYSTEM.SEED_CATALOGUE`,
inserting what is missing and aligning what differs, never removing: INVENTORY_ADJUSTMENT (number on post, not
gapless, posts inventory and the general ledger), and since milestone 2 step 10 STOCK_STATUS_CHANGE (see Stock status change below) and since step 11 MANUAL_JOURNAL (see Manual journals below), with the transitions CREATE, UPDATE, DISCARD and POST and their event
names (`INVENTORY_ADJUSTMENT_CREATED`, `_UPDATED`, `_DISCARDED`, and the business name `INVENTORY_ADJUSTED` for POST,
D-44), and JOURNAL_ENTRY as a numbering-only row so that journal entry series can name it. A numbering-only row posts
nothing, names no party role and has no transitions; the catalogue check and the database check
`ck_document_type_numbering_only` both refuse otherwise, and the migrator exits with 7 if the catalogue breaks a
registry rule. The kernel role only reads the registry; it holds SELECT, INSERT and UPDATE on the other tables and
never DELETE (R-DOC-06, R-MD-03).

**A type declares its own statuses, and a module its own types** (C-17, milestone 3 step 1). Each `DocumentTypeDefinition` lists the
statuses a document of the type may have (`DocumentStatusCode`: a capital and up to 19 more letters); the kernel's three types have the
four of the `DocumentStatus` enum, which their views keep. A document and both ends of a transition reference a status of their own type by
foreign key (`fk_document_type_status`, `fk_document_transition_from_status`, `fk_document_transition_to_status`), so the database
refuses any other with 23503. `ck_document_reversal` still ties the reversal columns to the status `Reversed`. A command that creates a
document starts from no status (`From` null) and may have any verb. Only the kernel's three types keep the older form, CREATE from Draft to
Draft (`DocumentTypes.CreatedFromDraft`); the catalogue check refuses it for every other type. There is one target per type, verb and from-status, so a verb allowed from two statuses is two transitions. A module lists its types
in its Contracts project, `Themis.Host` registers the list as `ModuleDocumentTypes` and `Themis.Migrator` names it in `ModuleTypes`; a test
compares the two. The migrator writes the combined catalogue, and NUMBER_SERIES.CREATE reads it (`DocumentTypeCatalogue`). An
architecture test holds the event names a command declares to it; nothing checks an event name at run time.
A module type that reverses must call that status `Reversed`. An event name belongs to one document type only, and to no master data command (D-85); the catalogue check refuses it otherwise.

Each status of a type carries a flag `open` in the registry (`DocumentTypeDefinition.OpenStatuses`, milestone 3 step 5, S5-9, D-90): Draft for the kernel's three
types. The seeder aligns it and the registry check compares it. The guards below read it from the registry, so a new type needs no change in them.

**What a master data command asks of the documents** (`IDocumentReferences`, release 5-4; S5-9, S5-11, S5-12, D-90). The service belongs to the kernel's document services; its callers are the kernel's own
handlers, never a module. Each read takes no lock and runs after the caller's own lock or update, so it sees what a command that held the row before has committed.

| Command | Refused while | Code |
|---|---|---|
| COMPANY.DEACTIVATE | a document of the company is open | `open_documents` |
| WAREHOUSE.DEACTIVATE | an open document names the warehouse, on its header or on a line that is not Cancelled | `open_documents` |
| ITEM_COMPANY.DEACTIVATE | an open document of the company has a line on the item that is not Cancelled | `open_documents` |
| PARTY_ROLE.DEACTIVATE | an open document names the role | `open_documents` |
| ITEM.UPDATE that changes the type or the base unit | a document of any company that is open and no longer a Draft has such a line on the item | `open_documents` |
| PARTY.ANONYMISE | a document of the party, in any company, must still be kept | `retention_period_open` |

- All answer 422 under R-DOC-01 and name at most ten documents by type and number, with the full count in the details. The last two reach across companies, so they put the company's code in front: **the answer names company
  codes and document numbers of companies in which the caller may hold no permission.**
- **Which documents are kept.** One that holds an address snapshot (supplier, bill-to or ship-to) or was posted, in any status: a cancelled or reopened order too, and not a draft that was never released. Posted is read from
  `posted_at`, so a reversed document counts. It is kept through the seventh calendar year after the calendar year in which its fiscal year ended. The number of years is the setting `document.retention_years` of the document's company.
  The fiscal year is the one that holds the posting date, or the document date when there is none; without such a fiscal year the year of that date counts. The fiscal years of a company do not overlap, since FISCAL_YEAR.CREATE starts each on the day after the latest one ends. "Now" is the date
  in the company's time zone.
- **What the erasure reaches.** Every value row of the party's documents in every company, those of earlier releases and earlier places included: the supplier's name and address texts of the snapshot, and every field of an entity that a
  module registers in the personal data catalogue (today the Incoterm place). **A module field that is added later is therefore erased by default; whether it is the supplier's personal data needs a decision when it is added.**
  The bill-to and ship-to texts stay, since they are the company's own, and so do the address id and the country code. No document, version, audit event or outbox event of a document changes; the Party audit event holds the
  number of documents in `documentsErased`. ADDRESS.ANONYMISE and CONTACT.ANONYMISE do not reach the copies on documents (S5-15).
- **What is not held off.** An UPDATE of a draft checks and writes its lines without a lock on the company; only its outbox row waits for one. So it can add a line beside a WAREHOUSE.DEACTIVATE or ITEM_COMPANY.DEACTIVATE
  whose guard does not see that line. The draft then names an Inactive row, and its RELEASE is refused (`PurchaseOrderReleaseRaceTests`).
- **Cost**, measured locally once on PostgreSQL 16 with 120,000 documents and 1.56 million value rows, 20,000 documents of the party: the retention read 28 ms, the erasure of 100,000 values 2.6 s, the company guard 51 ms, the
  warehouse guard 70 ms, the role guard 23 ms, the item guard 6 ms.

**The host checks its document types when it starts** (`DocumentTypeStartupCheck`, P31-6). It builds the catalogue, so a list that breaks a
registry rule stops the host at start and not at the first command. It then compares the catalogue with the registry in one read-only
transaction and refuses to start when the registry lacks a type, status or transition, or holds a type's flags differently: run the
migrator before the new host. Rows the registry has beyond the catalogue are accepted, so a host of the version before still starts. A
database that cannot be reached does not stop the host: it logs a warning, and `/health/ready` answers 503 until the registry has been compared and
agrees (`DocumentTypeReadinessCheck`). Such a host is not ready, but it does not refuse commands by itself: what is sent to it past the
readiness check, once the database answers, runs. 

The fixture module's
`FixtureDocumentTypes` is the pattern; the migrator does not know it, and `DocumentTypeStatusTests` writes it to a database of its own.

**A module reaches its documents through one contract** (`IModuleDocuments`, `Themis.Kernel.Contracts`; C-8, P31-6). The kernel writes the
document, its lines, their audit events and the one outbox event, as `themis_kernel`; the module writes and audits its extension rows
itself, as its own role, in the same transaction, and passes their changed fields along for the event. A new draft passes the checks of a kernel
draft: an Active company, the line limit, Active items and warehouses.

| Call | What it does | Lock order (R-LED-08) |
|---|---|---|
| `LockOwnAsync` | Locks the command's own document and reads it, for a command that needs other locks before its write | class 1, first |
| `ReplaceDraftAsync`, `TransitionAsync` | Change the command's own document under its version | class 1, first; or later, until a document is created or posted, when the command already holds that document |
| `LockSourceAsync` | Locks one source document, then the claimed lines in id order, and reads both after the locks | class 1a, after the own document |
| `SystemTransitionAsync` | Moves the source by a system verb, once `LockSourceAsync` has succeeded | holds the lock already |
| `LockCompanyAsync` | Locks the company row FOR SHARE and reads it after the lock | class 1b, after the source |
| `LockPartyRoleAsync` | Locks one party role row FOR SHARE, or FOR NO KEY UPDATE with `PartyRoleLock.Exclusive`, and reads it after the lock; the company must be locked first | after the company |
| `LockItemUnitsAsync` | Locks item unit rows FOR SHARE in one statement in id order, and returns them as locked | after the party role |
| `CreateAsync` | Creates a Draft, with its number when the type is numbered on create | after all of these; the number is the last lock |
| `CreateLinkAsync` | Links two lines of documents the command holds or created | holds the locks already |
| `StoreValuesAsync` | Stores personal values of the module's own row | holds the lock already |
| `PostAsync` | Posts the command's own document, with its source's change (below) | last: the posting service takes the cost states, balances, accounts and number series |
| `ReverseAsync` | Reverses the command's own posted document, with its source's change (below) | last, as `PostAsync`; the command holds its document, the company and the source it changes, and needs no party role |
| `SourceLinksAsync` | The links from the lines of the locked source, with the type and status of each document they lead to | holds the lock already |
| `FindAsync`, `ListAsync`, `LinksAsync`, `ReadValuesAsync`, `StatusesAsync` | Read a document with its lines, a page of headers, links, personal values, the statuses of given ids | none |

`LockOwnAsync` is the class 1 lock of a module command that needs other locks before its write (`SELECT ... FOR UPDATE`), such as the RELEASE of a purchase order: a second
command on the document waits there and then finds the new version (412). A command that has nothing to lock in between needs no such call; its versioned update is the lock.

The contract throws (500, nothing kept) when a command calls it out of that order. It keeps the order for its own calls only: a module's own
statements are the module's to place, and a row they lock after a `CreateAsync` that took a number is locked after the last lock class. It also
throws for a document type no module declares, for a transition to `Posted` or `Reversed` outside `PostAsync` and `ReverseAsync`, and for a system verb outside
`SystemTransitionAsync`.

A **system verb** starts with `SYSTEM_` (`DocumentTypes.IsSystemVerb`), creates no document and has one target status. No command and no permission carries
one (`SystemVerbTests`), so no request can ask for it; its audit and outbox events name the command that ran and its user.

**A document with a party** (milestone 3 step 5, release 5-1, S5-3, S5-4, D-90). A type that names a party role (`Supplier`) needs `PartyRoleId` in the header, a role of that
type in the document's company; any other type has none. Company, currency and party role do not change after CREATE. A line may be in a pack unit: an `ItemUnit` of the item
with the purpose Purchase on a type with a supplier and Sales on one with a customer; a type without a party is in base units only. `quantity_base` is the exact product of
quantity and factor (`DecimalBounds.TryMultiplyExact`, in whole numbers, since `decimal` rounds a long product without a sign of it). A product the base unit cannot hold is
422 `quantity_precision`, never rounded. That helper, called from `DocumentDrafts`, is the only place that decides it for a pack line. An UPDATE writes `quantity_base` again when a factor changed
since.

A transition may carry what it derived (`ModuleDocumentDerived`): the reason, the exchange rate, three address snapshots, and per line the net amount and the open quantity. All of it
and the status are one change of the document, one version and one outbox event. A line that changes afterwards loses its two derived fields, and so does a cancelled one; the header keeps its own until the
next transition replaces them. A snapshot the transition does not name stays too, unless the command sets `AllSnapshots`: then the three it names are the whole set, a stored one it leaves out is
emptied, and the document's audit event shows that (release 5-3). An open quantity that is the line's own stored base quantity and no longer fits the decimals of the item's base unit is 422
`quantity_precision` (R-INV-02): an ITEM.UPDATE of the base unit can bring a draft there. Any other open quantity or net amount that is too fine stays a defect of the handler (500).

**Personal values of a document** (S5-7, C-18, D-66, D-73). The party's name and address in a snapshot are rows of `personal_data_value` under the document's id; the column holds the address id, the
country and `{"ref": "<row id>"}` per value. The module passes only the ids of the party and the address, and the kernel reads the texts at the transition. Nothing is stored for the name of an
anonymised party or the fields of an anonymised address: the snapshot then has no such field, and the fixed text that stands in the master data is not copied. Writing a snapshot again makes new rows; the old ones stay until an erasure.
A module keeps personal values of its own extension row the same way: it registers the fields per entity type and document type (`ModuleClassifiedFields`, in its Contracts project, registered by `Themis.Host`
and named in `ModuleFields` of `Themis.Migrator`; a test compares the two), calls `StoreValuesAsync` and keeps the ids. `PersonalDataCatalogue` joins these with the kernel's `PersonalDataRegistry`. The audit store
then writes references for them, the migrator refuses a plain value (exit code 10), and a registered field, or one of the document's own classified fields such as `billTo.line1`, among the changes passed for the outbox event throws.

Its limits, which reviews look for:

- `ReadValuesAsync` answers for a document that is visible in the caller's company and cannot check that the caller may read it. A query reads the document under its own READ permission first. It leaves out
  the references of the document's audit events, which need AUDIT.READ_PERSONAL_DATA. It does answer an older value row of the document, from before a snapshot was
  written again or the module stored another value of its own with `StoreValuesAsync`, to a caller that kept its id.
- A kernel draft line whose unit later became a pack unit of its item (ITEM.UPDATE of the base unit, then ITEM_UNIT.CREATE) shows its base quantity with the decimals of the new base unit: the same value, such as
  `10.000` for `10`. POST refuses such a line, as before.
- That the unit of a line exists is held by the commands, not by a constraint: `fk_document_line_unit` went, since a pack code need not be a unit of measure.
- The status of a locked company, party role or unit is the module's to judge; the contract answers what is stored.
- The contract does not know which module calls it, so a module could name another module's document type.
- It does not compare the verb with the command that runs, so a handler could make a declared transition that belongs to another command and its permission.
- A draft line accepts a negative quantity (zero is a 400). Of the kernel's own drafts an inventory adjustment does too, where it removes stock; a stock status
  change refuses it. A module type that has none, such as an order, refuses it in the module.

The fixture module's order and receipt are the pattern (`OrderHandlers`, `ReceiptHandlers`); `ModuleDocumentTests`, `ModuleDocumentRaceTests` and
`ModuleDocumentContractTests` prove the contract with them on a database of their own. The type `PROBE_PURCHASE` of the tests stands in for the purchase order: `PurchaseDraftContractTests`,
`PurchaseTransitionContractTests`, `DocumentListAndLinkTests`, `DocumentValueStoreTests` and `PurchaseLockRaceTests`. The purchase order uses the contract; no process module posts yet.

**A module's document that is posted** (milestone 3 step 6, release 6-1; D-91, S6-3, S6-5, E-14). The goods receipt of release 6-4 is the first user; until then only the fixture module's
purchase and goods receipt (`GoodsReceiptHandlers`) post, in the tests.

- **The declaration.** A type names the movement types its posting may write (`DocumentTypeDefinition.MovementTypes`, stored in `document_type.movement_types`), and the posting service throws for any other. A module's
  type declares Receipt or none. With Receipt it must post stock and general ledger, have the party role Supplier and take its number on post; its drafts may then name a Blocked item or warehouse
  (C-28), and its posting accepts one. Inactive is refused.
- **`PostAsync` does all of it once.** It checks the transition, the version, and with a four-eyes setting that neither the creator nor the last changer posts (R-SEC-03). The posting service writes one Receipt
  entry per line that is not Cancelled, and debits INVENTORY and credits GOODS_RECEIVED_NOT_INVOICED with the line's cost (E-14). The document then gets its status, number, dates, rate 1 and costs in one
  version, with an audit event for the header and one per line, and one outbox event. The party role stands on every ledger row that the posting writes, and on no row of the kernel's own types.
- **The cost of a line is its line net amount**, in the company's currency (another currency is refused until milestone 3 step 7, D-65). A line of cost 0 writes its stock and no journal lines.
- **A base quantity is compared, not recalculated:** the posting service reads the unit's factor again and answers `line_base_quantity_stale` or `line_unit_not_allowed` (R-UOM-01).
- **The source** gets one new version per post, with its open quantities and line statuses. It gets a status and an outbox event only when the post names a system verb. A system verb to the status it has already throws.
- **Links go from the line that is fulfilled to the line that fulfils it**, from the order line to the receipt line. `SourceLinksAsync` reads that side only.
- **Locks.** Own document, source with its lines, company, party role, item units, then `PostAsync`; nothing can be locked or changed after it. A command that decides on what other documents of the role have written takes
  the role with `PartyRoleLock.Exclusive`; commands that only name the role wait for neither mode.

Its limits:

- **The net amount is the module's.** The kernel checks that it is there, not negative and within the currency's minor units, and does not recompute it from quantity and price. I-20 compares the ledger with the stored
  amount, so it cannot find one that was calculated wrongly.
- **The direction of a link is not checked**, because the contract does not know which type fulfils which. A link written the other way round is stored and not counted.
- A document that `SourceLinksAsync` shows as Draft can still be discarded meanwhile, since DISCARD does not lock the source. Posted is final for the command.
- A post can become part of the three-way deadlock of RR-165: a command on the party role, a command that waits to lock the company for itself, and the post, which holds the company and waits for the role. PostgreSQL ends
  one of them, and the command runs again as a whole (D-41).

**The reversal of such a document follows the mirror rule** (release 6-2; D-91, C-21, D-74 as amended). `ReverseAsync` takes the document, its version, the verb, a posting date, a reason and the source's change. The fixture's
`FIXTURE_GOODS_RECEIPT.REVERSE` is the pattern, `ModuleDocumentReversalTests` the proof. The kernel's own document types reverse as before.

For each line, in line number order, C is the cost the receipt stored and V the value the stock has at that moment:

| Situation | Stock takes out (X) | Accrual takes back | Difference line |
|---|---|---|---|
| Stock is left after it, and V is at least C | C | C | none |
| Stock is left after it, and V is below C | V, so what is left has the value 0 | C | C less X, credit |
| It empties the stock | V, also when V is above C | C | C less X: credit when positive, debit when negative, none when 0 |
| There is less stock than the line brought | refused, `stock_insufficient` | | |

- **The accrual is undone exactly**, so a reversed receipt leaves nothing in GOODS_RECEIVED_NOT_INVOICED. Nothing is rounded: C and V are stored amounts.
- **The copied lines** keep the account, role and rule of the original (R-PP-03); a Blocked account passes, an Inactive one is refused.
- **The difference line** (RECEIPT_REVERSAL_DIFFERENCE) is the one line a reversal resolves: on the reversal's posting date, with the posting group that the item has now, and only when the difference is not 0. Its rule must exist
  (`posting_rule_missing`) and its account be Active (`posting_rule_account_not_active`). R-PP-04 keeps it apart from the two copied accounts, since it may not be a control account and they are; the guard would take the
  stricter condition if one account had both kinds of line, which no test can reach.
- **Rule history.** The difference line counts as a use of its rule, so that rule cannot be ended, changed or beaten on or before the reversal's date (`PostingProfileRuleStore.LatestPostingDateAsync`). Copied lines still do not count.
- **The journal entry** is written when any original line had a cost, also when every X is 0; I-08 and I-20 check it.
- **Guards**, in this order: `transition_not_allowed`, `version_stale` (412), `reversal_date_before_original`, then those of the posting service. Four-eyes posting does not apply. An empty reason or one above 500 characters throws: the command's validator answers it
  with a 400.
- **The party role** is copied from the original entries to every new ledger row. Its row is not locked and its status not read, so the receipt of an Inactive supplier can be reversed.
- **The source** changes as at a post. The module computes the open quantity: the base quantity less the Posted receipts without this one, at least 0. A line that was closed short stays Closed with 0, so the fixture's POST leaves a fully
  received line Open with 0.
- **Trace.** One audit event for the document and none for its lines, one outbox event, and the source's own as at a post.

Limits of the reversal:

- **A cost 0 line has no accounts to copy.** When it empties a stock that still has a value, the whole reversal is refused (`reversal_without_original_accounts`); correct the stock with an adjustment.
- **With such a line the line numbers can decide.** Example: 20 pieces worth 200 are left, and the receipt has 10 pieces at cost 100 and 10 at cost 0. With the cost 0 line last, it would take the remaining 100 and is refused. With it first, it takes 0,
  the other line empties the stock, takes 200 and books a difference of 100.
- **Company currency only.** An original in another currency throws until milestone 3 step 7 (D-65).

The state machine engine (`DocumentStateMachine`, `Themis.Kernel.Documents`) allows a command only if
`document_transition` lists it for the document's type and current status, else 422 with ruleId `R-DOC-01` and code
`transition_not_allowed`; UPDATE checks first that the document is a Draft, else 422 `R-DOC-02` `document_not_draft`.
Guards and effects per type stay in the type's handlers. Company scope is enforced by composite foreign keys: the
header's and each line's warehouse `(warehouse_id, company_id)` to the warehouse, the line's `(document_id, company_id)`
to its document, and the line's `(item_id, company_id)` to the item's ItemCompany row (D-43), for which the step 5
unique index on `item_company` became the alternate key `ak_item_company_item_company`.

The commands (permissions `INVENTORY_ADJUSTMENT.CREATE`, `UPDATE`, `DISCARD`; the preparer and the clerk hold them):

- `POST /v1/kernel/inventory-adjustments` creates a Draft for the company in the body (the scope, R-SEC-01): document
  date, optional reason code, header warehouse, external reference and posting date, and lines. The currency is the
  company's base currency, set by the system; `draft_reference` is the document id as text, set once (R-DOC-04). A
  draft may be incomplete: the POST guards (reason code, at least one Open line, items Stocked and Active, stock
  coverage, period open) run at posting (see Posting below).
- `POST /v1/kernel/inventory-adjustments/{id}/update` with `If-Match` carries the whole draft (R-DOC-02, R-API-02).
  Lines are matched by line number: a new number inserts, an existing one updates when its content differs, a line
  left out becomes Cancelled, a cancelled number given again reopens it with the new values; nothing is deleted. The
  document version advances on every UPDATE; a line's version advances when the line changes.
- `POST /v1/kernel/inventory-adjustments/{id}/discard` with `If-Match` moves a Draft to Discarded; the row and its
  lines stay (R-DOC-06). A second DISCARD finds no transition (R-DOC-01).
- `GET /v1/kernel/companies/{companyId}/inventory-adjustments/{id}` (`INVENTORY_ADJUSTMENT.READ`, D-47) returns the
  header, the reason code and the non-Cancelled lines; the ETag is the version. The scope is the company in the route,
  checked before anything is loaded: another company is 403 `out_of_scope`, a missing draft 404
  `inventory_adjustment_not_found`.

A line names an item set up in the company (D-43), a signed quantity in the item's base unit (positive adds stock,
negative removes it), the warehouse (the header's when left out), the stock status (Available, Blocked) and an optional
entered unit cost. Shape errors are 400 before the transaction and not stored: `line_number_not_positive`,
`line_number_duplicate`, `line_item_required`, `line_quantity_zero`, `line_entered_unit_cost_negative`,
`line_entered_unit_cost_precision`, `external_reference_too_long`, `company_required`. Unknown references and rows of
another company are 400s found inside the transaction and stored as the key's result (Build Brief, Errors):
`warehouse_unknown`, `warehouse_other_company`, `line_item_unknown` (no ItemCompany row in the company),
`line_warehouse_unknown`, `line_warehouse_other_company`, `line_warehouse_required`; every line error names the line in
`details.lineNumber`. A quantity finer than the base unit's decimals is 422 `R-INV-02` `quantity_precision`, as for
items. Lots, units other than the base unit, costs and the POST command are out of step 7. Every command writes one
audit event per changed row (the document, each inserted, changed, cancelled or reopened line, the extension when the
reason code changes; R-AUD-01) and one outbox event per document, named by the registry, whose payload carries the id,
the changed fields and the line changes (D-44).

The outbox carries the event envelope of D-50 since this step: `aggregate_type`, `aggregate_id`, `company_id` (empty
only for installation-scope aggregates such as `ITEM_CREATED`), `occurred_at`, `command_name` and `correlation_id`,
never the idempotency key or the user. Publishers name the aggregate type and company (`IOutboxWriter.Publish`); the
pipeline fills the command name and correlation id. The three NOT NULL columns have no default, so the step 7
migration first checks that `kernel.outbox_event` is empty and stops otherwise; `Themis.Migrator` checks the same
before applying anything and exits with 6 and a message telling the owner to recreate the database. Development and
test databases hold nothing worth keeping before milestone 1 is done (D-50), and CI starts empty.

Numbering (`INumberSeriesService`, implemented in `Themis.Kernel.Documents`; R-DOC-07, R-LED-08): every series, gapless
or not, takes its numbers from its locked `number_series` row, never from a database sequence. A command asks for every
number it needs in one call; the service locks the series rows in one `SELECT ... ORDER BY id FOR UPDATE`, primary key
order, as the last lock class of the lock order, formats each number as the prefix plus the sequence padded to at least
`padding` digits (after `IA-999999` comes `IA-1000000`) and advances the rows. A failed transaction returns its numbers
with the rollback. A series the company does not have is refused with `number_series_missing`; which rule a posting
date in a fiscal year without a JOURNAL_ENTRY series breaks is R-DOC-08 (D-52, see Posting below). The database enforces the
Specification's rules: `fiscal_year_id` exactly when the scope is PerFiscalYear and of the series' company, one series
per company, type and fiscal year (`NULLS NOT DISTINCT`), gapless where the type requires it (the stored
`type_requires_gapless` is tied to the registry by a composite foreign key), JOURNAL_ENTRY series always gapless and
PerFiscalYear. `--fixture milestone-1` seeds four series for SE01 under `SYSTEM.SEED_FIXTURE`: INVENTORY_ADJUSTMENT
continuous, prefix `IA-`, padding 6, not gapless (`IA-000001` first), and JOURNAL_ENTRY per fiscal year 2026, prefix
`JE2026-`, padding 6, gapless (`JE2026-000001` first), and since milestone 2 step 10 STOCK_STATUS_CHANGE continuous,
prefix `SSC-`, padding 6, not gapless (`SSC-000001` first), and since step 11 MANUAL_JOURNAL per fiscal year 2026, prefix `MJ2026-`, padding 6,
gapless (`MJ2026-000001` first). Posting is the first caller (see Posting below). Since
milestone 2 step 3 a series may belong to the installation instead of a company (`company_id` empty, Continuous only,
`ck_number_series_installation_continuous`): the `OrganisationCommands` migration registers the numbering-only type
PARTY and one installation-level PARTY series (prefix `P-`, padding 6, not gapless) with an audit event each under
`SYSTEM.MIGRATE`, and `INumberSeriesService.TakeInstallationAsync` takes from such a series (D-64); a company-scoped
request for a type the company has no series of, or an installation request for a company type, is R-DOC-08.

The fixture module's touch command no longer stands in for INVENTORY_ADJUSTMENT.UPDATE: the optimistic concurrency
and ETag tests run against the real command, while the touch command keeps the failure injection under the
`themis_fixture` role on the test-only permission `FIXTURE.TOUCH`, which the integration tests' fixture bootstrap
(`FixtureSchema`) seeds with the role `FIXTURE_TESTER` and the clerk's assignment, outside the production catalogue
(owner's decision on step 7). Two decisions
on the step 7 drafts are tested explicitly: a line sent without a warehouse takes the header's warehouse as it is on
that write, and the stored line value is what posting reads; an UPDATE that repeats the stored draft still advances
the version, with one audit event for the document row and one `INVENTORY_ADJUSTMENT_UPDATED` event whose changed
fields hold only the version.

### Purchase orders

Milestone 3 step 5 (S5-6, D-90) builds the purchase order, the first document of a process module: release 5-2 PURCHASE_ORDER.CREATE, UPDATE and CANCEL under
`/v1/purchasing/purchase-orders`, and two reads under `/v1/purchasing/companies/{companyId}/purchase-orders`, one order and a page of them; release 5-3 RELEASE and REOPEN, and CANCEL of a Released
order (`docs/commands.md` lists rules, events and error codes). Release 5-4 adds the guards of other commands on open orders and the erasure of an order's personal data. Receipts and CLOSE_SHORT are not built.

- **Two rows per order.** The kernel document holds number, date, supplier role, currency, warehouse, lines, quantities and prices; `purchasing.purchase_order` and
  `purchase_order_line` hold the rest, each under the id of its kernel row. A line that is left out and comes back later goes on with the row it had. The module's row has a version
  of its own, for the audit trail only: If-Match is always the document's.
- **CREATE copies, UPDATE does not.** CREATE takes the currency and the payment terms from the supplier role when the request leaves them out, and the incoterm with its place
  when it gives neither of the two. **UPDATE replaces the whole draft: a member it leaves out becomes empty**, the payment terms, the incoterm and its place included.
  So a client reads the order, changes what it wants and sends everything back. Company, supplier role and currency are fixed from CREATE and may be sent back unchanged.
- **Status of the supplier.** CREATE and RELEASE ask for an Active role. An order of a supplier that was blocked since can still be changed, reopened and cancelled.
- **The Incoterm place is personal data** (D-73): `purchase_order.incoterm_place` is the id of a row of `personal_data_value`, no event carries it or that it changed, and the list read
  leaves it out. The same text sent again keeps its row; another text gets a new one, and the older row stays until PARTY.ANONYMISE erases both.
  After that the order keeps its reference, and the answer has no place and `incotermPlaceErased` true. An UPDATE that sends this answer back leaves it so.
  **An erased place can be neither replaced nor removed:** an UPDATE with a new place is refused once the supplier is anonymised (422 `party_anonymised`, R-DOC-01), since a party is anonymised only once and no command could
  erase the new place; an UPDATE without a place keeps the erased state. Only an order that was open before release 5-4 can be in this state. The check reads the party without a lock, so for such an order an ANONYMISE that
  runs at the same time as the UPDATE is not held off.
- **RELEASE** (`PurchaseOrderRelease.cs`) judges everything again that CREATE judged, since any of it may have changed: the company, the supplier role, the header warehouse, each line's item, unit, price
  and warehouse, and the supplier's address. The first failure is the answer, in the order of the code: company, role, header warehouse, lines in line order, address. It then stores, in one change of
  the document, a net amount and an open quantity per line and the three address snapshots, and on the module's rows the time and the supplier's over-receipt tolerance.
- **The net amount of a line** (S5-10) is quantity x price x (100 - discount) / (100 x price unit), exact, and rounded once to the minor units of the order's currency with the company's rounding mode
  (`PurchaseOrderAmounts`; R-MON-02). The order has no total and no exchange rate. A price of 0 is a price; a line without one refuses the release.
- **A base quantity is compared, not recalculated.** When a pack unit's factor changed after the draft was written, RELEASE answers `line_base_quantity_stale`; UPDATE calculates it again. Once the order is
  Released the factor cannot change (R-UOM-01).
- **The addresses** (S5-8) are those valid on the document date. The supplier's is the one the order names, or else its Legal one, and must exist. Bill-to is the company's own BillTo address with the latest first
  day, then the lowest id, or else its Legal one; ship-to is the address of the header warehouse's site, as the site names it. Those two may be absent, and a second release empties one that is absent now.
  No lock holds an address. An ADDRESS.ANONYMISE that ends between the choice and the kernel's read leaves no text to store, so RELEASE checks the supplier's snapshot after the write and refuses;
  nothing of the release is kept. An own address erased in that moment is stored with its id, its country and the party's name alone; the other texts are then empty and `erased` is false, since there was no row to erase.
- **REOPEN changes the status alone.** The draft still shows the amounts, addresses, tolerance and time of its last release. An UPDATE then clears the two derived fields of the lines it changes, and the next
  RELEASE writes all of it again. Value rows of the earlier snapshots stay under the order's id, where PARTY.ANONYMISE finds them.
- **Who sees the addresses.** The answer of every command on an order is the whole order, so a holder of `PURCHASE_ORDER.RELEASE` without `PURCHASE_ORDER.READ` sees the address texts of the order that they release. The stored
  idempotency response holds them too, and the Incoterm place, until it expires and the purge job removes it: the setting `idempotency.retention_days`, 7 days unless set (1 to 90, D-45). PARTY.ANONYMISE does not reach a stored
  response; this is a recorded limit. The list and the events carry none of these texts.
- **The cost of showing them.** An order is read with one statement for all its personal values, which passes over the audit events of the document to leave their references out. Measured once on PostgreSQL 16 with 21
  values: 2.5 ms, 47 ms with 100 further audit events that hold snapshots, 433 ms with 1,000. An order gets at most one such event per release.
- **Locks.** CREATE locks the company and then the supplier role, UPDATE, CANCEL and REOPEN the order, and RELEASE the order, the company, the supplier role and the item units of its lines in
  id order, the last three shared (R-LED-08). The shared lock on the company also holds off the BLOCK and DEACTIVATE of its warehouses and item rows and a change of an item's type or base unit, which lock the company for
  themselves. RELEASE can become part of a
  deadlock with a command on the supplier role and an ITEM.UPDATE, which locks several companies; PostgreSQL ends one of them, and the command runs again as a whole (D-41; `PurchaseOrderReleaseRaceTests`).
  **Not held off, and accepted as limits:** an ITEM_COMPANY.UPDATE of `purchase_allowed`, a SITE.UPDATE of the address used for ship-to, and an ADDRESS.UPDATE. The first two, when they end after the release read, give the
  result of a release that came first: a Released order for an item whose purchase was just stopped, or without the new ship-to address. An ADDRESS.UPDATE between the choice of an address and the kernel's read
  can put its new text or dates into the order.
  A reference a draft names, such as the payment terms or the
  supplier's address, is checked without a lock.
- **The list** takes one `status` and one `supplierRoleId`, `after` and `limit`; a status no order has gives an empty page.

## Posting

**Reading what was posted.** Phase 0 has no API route for journal entries or inventory entries and no list of documents: a document is read by
its id. Stock is read from the `reporting` views with SQL (see Reporting), not from the API.

Step 8 brings the posting service into the kernel (R-LED-05, R-LED-07): the ledger tables `journal_entry`,
`journal_line` and `inventory_entry`, insert-only for the kernel role (I-11, R-LED-06; the privilege matrix declares
SELECT and INSERT and nothing else), and the caches `item_cost_state` (quantity, inventory value and the informational
average cost per company and item) and `stock_balance` (on hand and reserved per company, item, warehouse, lot and
stock status; the unique key is `NULLS NOT DISTINCT` because `lot_id` is NULL for an item without lots, see Lots below).
Company scope is enforced by composite foreign keys as in the document tables (D-43). Ledger rows carry `command_id`,
`recorded_at` and `recorded_by` and get no audit event of their own (D-51); `inventory_entry` references its journal
entry whenever its cost is not 0 (R-INV-06, by check).

`POST /v1/kernel/inventory-adjustments/{id}/post` with `If-Match` (permission `INVENTORY_ADJUSTMENT.POST`, Sensitive;
the clerk and the poster hold it, the preparer does not, R-SEC-01, R-SEC-02) turns a Draft into Posted. The handler
(`PostInventoryAdjustmentHandler`, `Themis.Kernel.Documents`) runs the guards before any lock, in this order and
each with its rule and code: Draft with the POST transition in the registry (`R-DOC-01` `transition_not_allowed`);
a posting date in an Open period (`R-LED-04` `posting_date_required`, `fiscal_period_not_open`; SoftClosed is refused
too, since `FISCAL_PERIOD.POST_SOFT_CLOSED` does not exist in milestone 1); the guards without a rule of their own
under R-DOC-01 with a code naming the guard: `no_open_lines`, `reason_code_required`, `item_not_stocked`,
`item_not_active` (the item's ItemCompany row in the document's company), `lot_required` and
`lot_not_allowed` (milestone 2 step 12, see Lots below); and `R-INV-05` `entered_unit_cost_on_outbound`. POST uses each line's
stored warehouse and stock status and never re-defaults them from the header. Every rejection is 422 with the rule id,
stored as the key's result (R-API-03); nothing of the posting exists after it, the version included.

Then the lock order (R-LED-08), at Read Committed and without statement-level retries (D-41): class 1, the document
row by its versioned UPDATE, which is the one version increment of the command (R-API-02); the posting service
(`IPostingService.PostAsync` in Contracts with a `NewPosting` since milestone 2 step 9, `InventoryPostingService` in
`Themis.Kernel.Posting`; see Reversal below) takes class 2, the
`item_cost_state` rows of the lines' items, and class 3, the `stock_balance` rows of the lines' balance keys, each
by one ordered `INSERT ... ON CONFLICT DO NOTHING` for the missing rows followed by one `SELECT ... ORDER BY ... FOR
UPDATE` in key order; then one pass over the Open lines in line order carrying the cost state and the stock from
line to line (R-INV-09): the moving average algorithm (`MovingAverageCost`; steps 1, 2, 3 and 6 of the
Specification, R-INV-05, R-INV-07, with `q x value / quantity` computed exactly and rounded once to the currency's
minor unit, R-MON-02; an inbound line without an entered cost needs stock or a stored average, else `R-INV-05`
`entered_unit_cost_required`), the stock check per balance key (`R-INV-03` `stock_insufficient`; Available stock is
limited by its reservations, 0 in milestone 1, R-INV-04), and for every line with a non-zero cost both accounts
through the resolver (INVENTORY by item posting group, INVENTORY_ADJUSTMENT by item posting group and reason code;
R-PP-01, R-PP-02, D-49). The journal entry is built in memory: one per document, two lines per non-zero-cost line with
the debit line first (E-01 inbound: debit INVENTORY, credit INVENTORY_ADJUSTMENT; E-02 outbound: the reverse), each
carrying `account_role`, `posting_rule_id`, `item_id`, `warehouse_id` and `source_line_id`, amounts signed debit
positive, the transaction amount in the company currency; a zero-cost line writes its inventory entry and no journal
lines, and a document whose lines all have zero cost writes no journal entry (I-02, I-08). Last lock class: the
number series in one statement, the document's series always and the JOURNAL_ENTRY series of the posting date's
fiscal year only when a journal entry is written (D-52); a missing series is `R-DOC-08` `number_series_missing`,
naming the type and the fiscal year. The inventory adjustment number comes first, the journal entry number last
(R-DOC-07, I-09; a failed transaction gives both back). Then the writes, in this order: the journal entry with its
lines, the inventory entries (movement types `AdjustmentIn` and `AdjustmentOut`), the cache updates, the document
(Posted, `document_number`, `posted_at`, `posted_by`; the version stays as the lock left it) and the lines
(`cost_amount` signed like the quantity, `unit_cost` as cost over base quantity to 10 decimals, R-DOC-05). Nothing on
a ledger table is updated afterwards. The whole command is one transaction: a failure after the inventory entries
leaves nothing behind, not even the idempotency record (R-LED-05), and a serialization failure on the first attempt
is retried once as a whole (D-41).

Audit (R-AUD-01 as amended by D-51): one audit event for the document row and one per costed line, all with the
command's id; the ledger rows, the caches and the series counters are traced through them. `audit_event.command_id`
arrived with the step 8 migration as a nullable column plus a `CHECK (command_id IS NOT NULL) NOT VALID`, which stays
NOT VALID: the pipeline fills the column on every event, every seeder uses one command id per call, rows written before
the column (among them the `SYSTEM.MIGRATE` rows of the step 4 and 5 data migrations, which run before the column
exists on any database) keep it empty, and no audit row is ever changed. The outbox event is `INVENTORY_ADJUSTED` (the
business name of POST, D-44) with the envelope of D-50, whose payload carries the id, the changed fields of the
document (`status`, `documentNumber`, `postedAt`, `postedBy`, `version`) and per line `unitCost` and `costAmount`
with the change `Posted`.

The posting service's hook (`IPostingHook`, internal to `Themis.Kernel.Posting` since step 9, called after the ledger
writes and before the document update) exists for the failure-injection tests of the Build Brief; `AddKernelPosting`
registers the production hook, which does nothing, and the integration tests register theirs first (see
`docs/development/test-seams.md`). The 13 reference calculations of the Build
Brief run as unit tests of the algorithm (`MovingAverageCostTests`) and end to end through the pipeline
(`InventoryAdjustmentPostingTests`), which also prove the guards, the transaction boundary, idempotency and versions,
the lock order under concurrency (two adjustments on the same items in opposite line order, and two on new items racing
the cache inserts), the audit and outbox convention, the role model on the new tables (I-14) and the invariants I-01,
I-02, I-03, I-04, I-06, I-08 and I-09 after every posting. Not in step 8: REVERSE (milestone 2 step 9, below), lots (milestone 2 step 12, below), reservations, units other
than the base unit, multi-currency and ROUNDING lines, the outbox relay, the reporting view, property-based runs and
the fiscal year commands.

### Reversal

Milestone 2 step 9 adds `POST /v1/kernel/inventory-adjustments/{id}/reverse` with `If-Match` and the body
`{postingDate, reason}` (permission `INVENTORY_ADJUSTMENT.REVERSE`, Sensitive, granted by the fixture to the role that
holds POST; D-56, D-74). It turns a Posted adjustment into Reversed, whole and once, and writes nothing else to the
original: the document keeps its number, its lines and their costs, and gains `reason`, `reversed_at`, `reversed_by` and
`reversal_posting_date` (`ck_document_reversal` ties the last three to the status).

The posting service has one method, `IPostingService.PostAsync`, with two kinds of request. A `NewPosting` names its
movements, each with its movement type and the account roles of its debit and credit; a `ReversalPosting` names only the
document, the date, the soft-closed flag and the description. The service derives its guards from the kind, and finds a
reversal's originals itself after the locks (`ReversalStore`): every line must match exactly one original inventory entry
of its own and, when that has a cost, exactly two original journal lines, or the command fails as a broken ledger. No
caller can therefore link an entry of another document. The lock order is POST's (R-LED-08); the original ledger rows
are read without a lock, since they never change (R-LED-06).

- Order (P9-3, R-INV-09): first the lines that bring stock back, then the lines that take it out, each group in line
  number order, so a document that added and removed the same stock can be reversed.
- Cost (P9-6): an outbound original comes back at the amount copied from its entry; an inbound original goes out at the
  moving average of that moment (R-INV-05, R-INV-07), so the reversal's cost can differ from the original's and the
  difference stays in stock value (D-56).
- Accounts (R-PP-03): account, role and rule are copied from the original journal lines and never resolved again. A Blocked
  account passes, an Inactive one is refused (`account_inactive`). Known limit (P9-2): a line whose original had no cost has
  no accounts to copy, so when its reversal has a cost the whole reversal is refused with
  `reversal_without_original_accounts`; correct the document with a new adjustment.
- Guards, in this order: `transition_not_allowed`, the version, `posting_date_required`, `reversal_date_before_original`;
  then in the service `company_not_active`, `item_not_active` and `warehouse_not_active` (Inactive only; Blocked passes),
  the period of the reversal date as for POST, `stock_insufficient`, the accounts, `number_series_missing`;
  `amount_out_of_range` where an amount does not fit. The reason holds 1 to 500 characters after trimming (400).
- Numbers (P9-5): only a JOURNAL_ENTRY number, from the fiscal year of the reversal date, and only when a line has a cost.
- Trace (P9-8): one audit event for the document row, one `INVENTORY_ADJUSTMENT_REVERSED` event with the header changes and
  no lines. The entries name what they reverse in `reversal_of_entry_id`, unique per original (`ux_inventory_entry_reversal_of`,
  `ux_journal_entry_reversal_of`). I-08 checks the original and the reversing journal entry separately.
- Posting profile rules (P9-10): a reversing line may be dated after the end of the rule it copies, so the check that a rule
  change leaves no posted line behind (R-MD-02) counts only lines of entries that are not reversals.

Exact costs (P9-13): `DecimalRounding.MultiplyDivide` computes `q x value / quantity` on exact integers and rounds once to
the minor unit, for every input. The decimal type alone would round twice where the exact value needs more than 28 to 29
digits, and overflow on a large product. The average cost and the unit cost (10 decimals) still divide in decimal. An
amount that does not fit at all is `amount_out_of_range`, no longer a 500. Within one posting each role with its keys is
resolved once (P9-14).

### Stock status change

Milestone 2 step 10 adds the document type STOCK_STATUS_CHANGE (R-INV-08, D-75): it moves stock of an item between the
stock statuses Available and Blocked in the same warehouse. Its extension table `stock_status_change` holds the reason code
(`QualityHold`, `Damaged`, `Release` or `Other`), and `document_line` gained `to_stock_status`. The routes are those of the adjustment
under `/v1/kernel/stock-status-changes`, with the permissions `STOCK_STATUS_CHANGE.CREATE`, `UPDATE`, `DISCARD`, `POST`, `REVERSE`
and `READ`. A company needs a number series for the type (`NUMBER_SERIES.CREATE`) before its first POST.

- Draft (P10-3): a line has a positive quantity, a from status (`stockStatus`, Available when left out) and another status in
  `toStockStatus`; all three are checked with 400. The other checks and the rules for lines are the adjustment's.
- Posting (P10-5, P10-7): the handler hands the posting service `StatusMovement`s, which carry no cost and no account. Each line
  writes a `StatusOut` entry on the from key and a `StatusIn` entry on the to key, both at cost 0 and without a journal entry.
  The item's cost state row is locked, so postings of one item stay in one order, but not written. A request that mixes status
  movements with costed ones is a programming error and throws.
- Stock (P10-6): lines run in line number order, so a later line can use what an earlier one brought. A move needs its quantity
  on the from key, and one out of Available must leave the reservations covered (`stock_insufficient`, R-INV-03, R-INV-04).
- Reversal (P10-8): the lines run in descending order with the keys swapped, and every entry names the original it reverses. It is
  refused when the stock has left the to key. It takes no number and leaves the lines as they are.
- Deactivation (P10-13): a Draft status change is an open document for ITEM_COMPANY.DEACTIVATE, WAREHOUSE.DEACTIVATE and
  COMPANY.DEACTIVATE, as any document in an open status is.

### Manual journals

Milestone 2 step 11 adds the document type MANUAL_JOURNAL (D-75, R-LED-07): it posts to the general ledger only. Its extension
table `manual_journal` holds the description, and `document_line` gained `account_id` and the signed `amount`, debit positive (D-15),
both set exactly on lines of type `Account`. The routes are those of the other documents under `/v1/kernel/manual-journals`, with
the permissions `MANUAL_JOURNAL.CREATE`, `UPDATE`, `DISCARD`, `POST`, `REVERSE` and `READ`; POST and REVERSE are Sensitive, and POST
conflicts with the four account commands CREATE, UPDATE, UNBLOCK and REACTIVATE and with FISCAL_PERIOD.REOPEN (R-SEC-02).

- Draft (P11-4): a line names an account of the company's chart and an amount that is not 0 with at most 4 decimals. A draft may be
  unbalanced, have fewer than two lines or have no posting date; POST decides. A line without a description takes the header's.
- Number series (P11-3): one gapless series per fiscal year. `NUMBER_SERIES.CREATE` takes `seriesScope` PerFiscalYear,
  `fiscalYearId`, `prefixTemplate` and `padding`, and no prefix; `FISCAL_YEAR.CREATE` copies the type's latest series, and a
  company's first year gets none. A posting date in a year without one is `number_series_missing` (R-DOC-08).
- Posting (P11-5 to P11-7): the handler hands the posting service a `JournalPosting`. After the company row lock the service checks
  the number of lines, the period, the currency, the decimals and the sum (R-LED-02, R-MON-02), locks the accounts FOR SHARE in one
  statement and refuses one that is of another chart, not Active or a control account (R-ACC-01), then takes both numbers in one
  statement. It writes one journal line per Open line without account role or posting rule.
- Reversal (P11-9): the original entry is found by the document and checked against its lines, then written with negated amounts and
  linked. A Blocked account takes the reversal, an Inactive one does not (R-PP-03). It takes an entry number and no document number.
- Deactivation (P11-12): a Draft journal with an Open line on the account counts as an open document for ACCOUNT.DEACTIVATE;
  ACCOUNT.BLOCK does not look at drafts. An UPDATE of a draft can cross a deactivation; POST then refuses the account.
- Four-eyes posting (R-SEC-03, see below) is on by default: one person who holds both journal roles cannot post a journal they
  created or last changed.

### Four-eyes posting

Milestone 2 step 13 (release 13-2; R-SEC-03, D-62): POST of a document is refused with 422 `four_eyes_required` when the
company's setting for the document type is on and the user who posts created the document or last changed it. The setting is a
company value, changed with SETTING.SET and audited as every setting:

| Setting | Default |
|---|---|
| `security.four_eyes_posting.inventory_adjustment` | on |
| `security.four_eyes_posting.manual_journal` | on |
| `security.four_eyes_posting.stock_status_change` | off |

The check runs on the locked document after the version check, and before any number is taken. A service account counts as any
user, and REVERSE is not checked. The fixture keeps the defaults, so in a development database the preparer creates and the
clerk posts. The test database switches it off for the companies in which one user prepares and posts (`FourEyesTestSettings`,
docs/development/test-seams.md); `FourEyesPostingTests` runs on the defaults.

### Lots

Milestone 2 step 12 adds the lot (D-76): installation-wide master data of a lot-tracked item, in `kernel.lot`, with a lot number that
is unique per item, optional heat and supplier lot numbers, manufacturing and expiry dates, and the status Released or Blocked.

| Command | Route | What it does |
|---|---|---|
| `LOT.CREATE` | `POST /v1/kernel/lots` | `itemId` of an item with lot tracking Required (`item_not_lot_tracked`), `lotNumber` (trimmed, at most 40 characters, `lot_number_duplicate` under R-MD-05), the optional fields; the lot starts Released |
| `LOT.UPDATE` | `POST /v1/kernel/lots/{id}/update` | restates the optional fields; the item and the lot number stay |
| `LOT.BLOCK_LOT`, `LOT.RELEASE_LOT` | `POST /v1/kernel/lots/{id}/block`, `/release` | the lot's own status, with a reason that is kept in the audit event only |

`GET /v1/kernel/lots/{id}` and `GET /v1/kernel/lots?itemId=` need `LOT.READ`. All five permissions are installation-scope.

- Both commands take the optional `certificateAttachmentId` since milestone 3 step 4 (C-23): the file that is the lot's certificate, see Attachments below.
- The lot's status and the stock status are two things. In Phase 0 a Blocked lot stops nothing: its stock can be adjusted, moved
  and reversed. `expires_on` is recorded and has no effect.
- Draft (P12-7): a line of INVENTORY_ADJUSTMENT or STOCK_STATUS_CHANGE takes an optional `lotId`. An unknown lot is 400
  `line_lot_unknown`, a lot of another item 400 `line_lot_other_item`. A missing lot is accepted; POST decides.
- Posting (P12-8): a line of a lot-tracked item needs a lot (`lot_required`) and another line has none (`lot_not_allowed`), checked by
  the handler and again by the posting service after the company row lock. The service also refuses a lot that is not of the item
  (`lot_not_of_item`). All three are 422 under R-DOC-01.
- Stock (P12-9): balances, the class 3 lock statement and the R-INV-03 check are per lot. Cost stays per company and item (R-INV-05).
- Reversal (P12-10): both reversals take the lot of the entry they reverse.
- Lot tracking of an item is fixed from its first inventory entry or its first lot (R-MD-06): ITEM.UPDATE looks for a lot too, and
  LOT.CREATE locks the item row FOR SHARE, so of two at once the second sees the first.
- Database: the foreign keys `fk_document_line_lot_item`, `fk_inventory_entry_lot_item` and `fk_stock_balance_lot_item` hold a lot to
  its item, and I-18 reports a lot-tracked item's entry or balance without a lot and another item's with one.

### Attachments

Milestone 3 step 4 adds the attachment (D-89, R-ATT-01): a file with its metadata in `kernel.attachment` and its bytes in `kernel.attachment_content`.
A lot is the only owner type so far, and its certificate the only use.

| Command or read | Route | What it does |
|---|---|---|
| `ATTACHMENT.CREATE` | `POST /v1/kernel/attachments` | JSON with the file as base64 in `content`; PDF, PNG, JPEG or TIFF, whose first bytes must fit; the server computes `sizeBytes` and `sha256`, and a `sha256` the request sends must match |
| `ATTACHMENT.READ` | `GET /v1/kernel/attachments/{id}`, `?ownerType=Lot&ownerId=` | the metadata of one, or of the files bound to one owner |
| `ATTACHMENT_CONTENT.READ` | `GET /v1/kernel/attachments/{id}/content` | the file as a download, only when its bytes still have the stored sha256; otherwise 500 and a log line |

- **Bound once.** A new attachment has no owner. LOT.CREATE or LOT.UPDATE that names it as `certificateAttachmentId` binds it with one statement that matches
  only an unbound row (`WHERE ... owner_id IS NULL`), so of two lot commands at once one wins and the other is 422 under R-ATT-01
  (`certificate_attachment_bound`) and leaves nothing (`AttachmentRaceTests`). An attachment the lot already owns is taken without a new bind, so a lot can
  return to an earlier certificate. Clearing or replacing the certificate unbinds nothing.
- **Never changed.** The trigger of `kernel.attachment` lets the one bind pass, and an update that changes no column; the trigger of
  `kernel.attachment_content` refuses every update. Neither table takes a DELETE or a TRUNCATE (D-60, `AttachmentImmutabilityTests`).
- **A later owner type needs a migration.** The checks `ck_attachment_owner_type` and `ck_attachment_classification` hold the lists the command accepts: the owner
  type Lot, and the classifications Internal and Customer. Extend the table and `AttachmentOwnerTypes` together. An owner that belongs to a company must also give the
  attachment its company; both tables have `company_id` and row-level security, and it is empty for a lot.
  The list and the bind do **not** compare the company of an attachment with the caller's company or the owner's, and `ATTACHMENT_BOUND` names no company: an owner
  type with a company must add that check, a scope of its own for the list, and the company in the event. Today no command gives an attachment a company.
- **The file store** is `IAttachmentContentStore`, with one implementation that writes to PostgreSQL. The metadata row keeps a `storage_key`.
- **The file name is personal data** (D-66): the audit event holds a reference, the outbox event and the log do not have it.
- **The request.** The content is decoded once, when the request is bound (`AttachmentContent`), and counts in the request fingerprint by its sha256, so the same
  bytes in another base64 text replay the key. Its text is left out of the scan for a NUL character, which every other member passes.

Two additions to the pipeline came with it, and another request type can use them:

- `[RequestBodyLimit(bytes)]` on a command gives its route a request body limit of its own. A body above the limit of its route is 400 `request_body_too_large`, on every
  route. When the declared length is at most 64 MiB, the server takes the body and throws it away for up to a few seconds, so that a client that sends everything first
  still reads the answer. Above 64 MiB it answers and closes the connection at once. The in-memory test server has no limits, so `RequestBodyLimitTests` starts a real one.
- A query whose result is `FileContent`, with `[AnswersFile(media types)]`, answers with a file in place of JSON, after the same sign-in, scope and permission checks.
  The answer is `Content-Disposition: attachment`, with `X-Content-Type-Options: nosniff` and `Cache-Control: no-store`.

## Outbox relay

Step 9 brings the outbox relay (D-53; Build Brief, step 9): every committed outbox event is picked up, logged and
marked published. Nothing leaves the system yet; delivery is at least once, and the delivery terms for integrations
(ordering per aggregate, claiming with a lease, retries and back-off, dead letters, retention) stay open under D-50
and D-53, so consumers must be idempotent.

The pass (`OutboxRelayPass`, `Themis.Kernel.Messaging`) is one short transaction on its own connection through the
unit of work as `themis_kernel` (R-DB-01). It is not a command: no permission, Idempotency-Key, If-Match, audit event
or outbox event of its own (D-53). It records the age of the oldest unpublished event, claims the unpublished events
with `SELECT ... ORDER BY occurred_at, id LIMIT batch FOR UPDATE SKIP LOCKED` (the partial index on `occurred_at`
where `published_at IS NULL` serves it), so two passes never hold the same event at the same time, logs each event,
sets `published_at` to the pass's UTC time from the injected `TimeProvider` (R-TIME-01) and `attempts` to
`attempts + 1`, the only two columns the kernel role may update, and commits. `attempts` therefore counts committed
passes and is 1 for every published event in step 9; a pass that fails rolls back its updates with it and the next pass
handles the events again, so a crash loop shows in the age of the oldest waiting event, not in `attempts` (counting
each try needs a committed claim with a lease column, which comes with the D-50 terms). The relay never uses the
command pipeline's whole-command retry (D-41 is about commands). Published rows stay; `themis_kernel` has no DELETE on
`outbox_event`, and retention becomes a migrator or operator task when the D-50 terms are settled.

The background loop (`OutboxRelayHostedService`, `Themis.Host`) runs the pass: after a full batch the next pass runs
at once; after a partial or empty batch, or a failed pass, it waits `PollInterval`. Cancellation ends the loop between
passes; a pass in flight rolls back. The host registers the loop only when a connection string is configured. Its
options are host configuration, not settings-table defaults (Build Brief, Settings; P-11 covers what a company
adjusts): `Outbox:Relay:Enabled` (default true), `Outbox:Relay:PollInterval` (default `00:00:01`) and
`Outbox:Relay:BatchSize` (default 100), validated at every host start, enabled or not; an interval or batch size at or
below zero stops the host with the offending key in the message. The integration tests run with the relay disabled and
call the pass directly, so no test waits on the timer.

Log and telemetry (D-25; Build Brief, Observability): one Information line per published event from
`Themis.Kernel.Messaging.OutboxRelayPass` with the D-50 envelope (event id, type, schema version, aggregate type and
id, company, command name, correlation id, `occurred_at`) and the `attempts` being committed, never the payload and no
user; the event's command name and correlation id are also log scopes, so the line sits next to the command's own
lines in a filter. Lines about a pass itself (start, failure, stop) carry neither. Two instruments on the meter
`Themis.Kernel.Messaging`, exported like the pipeline's: the counter `themis.outbox.published`, incremented after the
commit, and the gauge `themis.outbox.oldest_pending_age` in whole seconds (0 when none), recorded at the start of every
pass before claiming, so a failing pass still updates it. The age gauge is what shows a stuck relay.

The pass has a test seam between the claim and the commit (`IOutboxRelaySeam`, see `docs/development/test-seams.md`).
The relay tests (`OutboxRelayTests`) post an adjustment and run one pass, publish every event type of the milestone
oldest first, run two passes concurrently with the first held after its claim, fail a pass after its claim, and show
that a rolled-back command leaves no event; the host tests prove the loop and the option validation. Not in step 9:
external delivery, a broker or webhooks, the D-50 delivery terms, a counter of retried events, LISTEN/NOTIFY wake-up,
the reporting view (step 10) and property-based runs (step 11).

## Settings

Milestone 2 step 2 brings the settings framework (RR-12, P-11; D-58; Phase 0 Specification, Settings entities):
every configurable default of the Foundation's classification list lives in one catalogue, nothing reads a
configurable default from code, and the idempotency retention is the first setting, which ends D-45.

The catalogue (`SettingCatalog`, `Themis.Kernel.Settings`) follows the `PermissionCatalog` pattern: one definition
per configurable default with its key, value type, documented default, validation (min, max, allowed values), the
levels a value may be written at, whether the caller dates its values, the lock, the backing (Setting, Column, Data or
Planned with its phase and the levels that phase adds) and the rule and decision that make it a default. Since
milestone 2 step 2a (D-63) only Setting and Column definitions have a value type: a Planned definition carries only
its key, description, rule, decision where there is one, phase and levels, and gets its type, default and validation
from the specification of the phase that builds it; a Data definition holds no copy of its entity's rows and no
validation. The check `ck_setting_definition_shape` holds every row to that shape. The architecture test
`SettingCatalogCoverageTests` reads the Foundation's list and the specification's milestone 2 definitions from the
snapshots and holds the catalogue to them in both directions, by rule ID and against an expected list of keys (RR-97).
A database created before step 2a holds Planned rows with invented types, which the new check refuses: recreate it
(`docker compose down -v`, then the migrator); no migration rewrites those rows. `Themis.Migrator` writes the
catalogue to `kernel.setting_definition` on every run through `SettingDefinitionSeeder`, as it writes the document
type registry (D-40): a missing row is inserted, a differing one aligned, each with an audit event under the system
user; a stored value that a tightened range left outside its definition is printed as a warning and never changed,
and a definition that left the catalogue is marked retired and printed, never deleted, because values reference it.
The kernel role only reads the table.

Values live in `kernel.setting_value`, insert-only: SETTING.SET inserts a Set row and SETTING.CLEAR a Cleared row,
each with the slot's next version (a slot is a definition, a level and the company, site or warehouse the level
needs; a check ties the target columns to the level and composite foreign keys keep a site or warehouse inside its
company). The kernel role holds SELECT and INSERT and no UPDATE or DELETE, which the privilege matrix test proves
(R-SET-01, I-14). Both commands are Sensitive and require If-Match with the slot's current version, 0 for a slot
with no rows yet (R-API-02: 412 when stale, 428 when missing); a write that loses a concurrent race on the unique
version index `ux_setting_value_slot_version` gets the same 412 through a `UniqueConstraintRule` of kind
PreconditionFailed (RR-45), and like every 412 it is not stored as the key's result. One scope resolver
(`SettingScopeResolver`) serves SET, CLEAR and READ inside the transaction (D-63, RR-102): an Installation value
declares installation scope (RR-52), so a holder of SETTING.SET with a company-wide assignment in any company changes
installation values for every company, and access reviews treat SETTING.SET and SETTING.CLEAR as installation-wide; a
Company value declares its company, a Site value its company and site, and a Warehouse value the warehouse's company
and site, read from the warehouse row, so a site-limited assignment for that site may write it. A site or warehouse
that does not exist or belongs to another company declares the body's company, and the handler's target check
answers 400, stored as the key's result. The site serves the scope only; a warehouse value stores no site. Rejections
(confirmed by D-63): a value of the wrong type or outside
its validation, an unknown key, a target that does not fit the level and a valid_from on a plain definition are 400;
a locked definition, a level the definition does not allow, and SET or CLEAR on a definition backed by a column, data
or a planned feature are 422 under R-SET-01. CLEAR on a slot with no rows is a 400 with code `setting_value_absent`,
READ of an unknown key is a 404, and a Code value must pass the token check (letters, digits, `_`, `-`, `.`, `,` and
`|`, anchored at the end of input, RR-82). Each write has one audit event
(entity `SettingValue`) and one outbox event `SETTING_CHANGED` (aggregate type `SETTING`, the company empty for an
Installation value) carrying key, level, target, previous and new value (D-44, D-50). SETTING.READ returns the
effective value at a target with its source (a level, the default or a column) and the current version of each
allowed level at that target; for a Data definition the source is Data and the answer carries the entity's rows, read
in the query's transaction: for `security.sod_conflicts`, `conflictPairs`, the permission code pairs of
`kernel.sod_conflict` (RR-98), and for `master_data.domains`, `masterDataDomains`, the domain codes with their owner role
ids (R-MD-04). The value type is empty for Data and Planned definitions. In the fixture the settings
permissions belong to their own user, the settings administrator (`eeeeeeee-3333-4333-8333-eeeeeeeeeeee`, test tokens
only), not to the milestone 1 clerk (RR-101); a database seeded before step 2a gave them to the clerk and is
recreated.

The reader (`SettingsReader`, `ISettingsReader` in Contracts) runs inside the caller's transaction: for one
definition, level and target, a plain definition takes the row with the highest version; a history-bearing one the
row with the latest valid_from on or before the business date, ties going to the highest version (R-TIME-01, in the
company's time zone; installation values use the requesting company's date, or the UTC date without a company). A
Cleared row means no value at that level. The effective value is the first found at the warehouse, then its site
(completed from the warehouse row when not given), then its company, then installation, then the definition's
default; a level the definition does not allow is skipped; a Column-backed definition reads its entity's column. No
cache across requests in v1 (D-41). The milestone 2 definitions: `idempotency.retention_days` (7, 1 to 90,
installation only; stamped on the record at insert, so a change applies to records written after it),
`document.max_lines` (1,000, 1 to 10,000, installation or company; inventory adjustment CREATE and UPDATE reject more
lines with 400 `line_limit_exceeded`, stored as the key's result), `inventory.negative_stock_allowed` (false, company
or warehouse, locked until a costing rule for negative quantities exists, D-09), and the Column-backed
`company.rounding_mode` and `company.tax_rounding_level`, readable through SETTING.READ with source Column, set by
COMPANY.CREATE (the rounding mode from this documented default when the body leaves it out, P-11) and changed by
COMPANY.UPDATE until the company's first posting, or first posted tax line for the VAT level (milestone 2 step 3;
R-MD-06, D-65; D-10 stays open). Every other configurable default of the list is a Data or Planned definition.

The purge of expired idempotency records (RR-42; R-AUD-01 as amended by D-58) is a pass beside the relay
(`IdempotencyPurgePass`, `Themis.Kernel.Messaging`), run by the host's `IdempotencyPurgeHostedService` on a timer
and like the relay outside the command pipeline: one short transaction as `themis_kernel`, which holds DELETE on the
table for exactly this, deleting one bounded batch of records whose expiry has passed, so it never holds a long lock
and never conflicts with the dispatcher's own removal of an expired record under the advisory lock. It writes no
audit event; its Information log line and the counter `themis.idempotency.purged` on the meter
`Themis.Kernel.Idempotency` are the record. After a full batch the next pass runs at once; after a partial or empty
batch, or a failed pass (logged, the next pass retries), the loop waits the interval. The host options are
`Idempotency:Purge:Enabled` (default true), `Idempotency:Purge:Interval` (default `00:05:00`) and
`Idempotency:Purge:BatchSize` (default 1000), validated at every host start, enabled or not. The integration tests
run with the purge disabled and call the pass directly.

Test seams: the definition seam (`ISettingDefinitionSeam`) lets the integration tests add a history-bearing
definition and one writable at every level beside the catalogue, and the write seam (`ISettingWriteSeam`) pauses a
write after its version check for the race test (docs/development/test-seams.md). Not in step 2: unlocking negative
stock, moving the rounding columns, any Planned definition's feature, a settings cache; COMPANY.UPDATE came with step 3.

## Organisation commands

Milestone 2 step 3 brings the organisation commands (step 3 brief; D-64, D-65, R-MD-06, RR-74): the chart of accounts
header, the company, the site and the warehouse get CREATE and UPDATE and a read each, all through the command pipeline
with its permission, Idempotency-Key, If-Match on changes, audit events and outbox event (Build Brief, Conventions).
The capability lives in `Themis.Kernel.Organisation`; the contracts in `Themis.Kernel.Contracts.Organisation`
(`OrganisationCommands.cs`, `OrganisationRoutes`).

| Command or read | Route | Permission (risk) | Scope |
|---|---|---|---|
| `CHART_OF_ACCOUNTS.CREATE` | `POST /v1/kernel/charts-of-accounts` | `CHART_OF_ACCOUNTS.CREATE` (Sensitive) | installation |
| `CHART_OF_ACCOUNTS.UPDATE` | `POST /v1/kernel/charts-of-accounts/{id}/update` | `CHART_OF_ACCOUNTS.UPDATE` (Sensitive) | installation |
| `CHART_OF_ACCOUNTS.READ` | `GET /v1/kernel/charts-of-accounts/{id}`, `GET /v1/kernel/charts-of-accounts` | `CHART_OF_ACCOUNTS.READ` | installation |
| `COMPANY.CREATE` | `POST /v1/kernel/companies` | `COMPANY.CREATE` (Sensitive) | installation |
| `COMPANY.UPDATE` | `POST /v1/kernel/companies/{id}/update` | `COMPANY.UPDATE` (Sensitive) | the company of the record |
| `SITE.CREATE` | `POST /v1/kernel/sites` | `SITE.CREATE` | the company in the body |
| `SITE.UPDATE` | `POST /v1/kernel/sites/{id}/update` | `SITE.UPDATE` | the site's company |
| `SITE.READ` | `GET /v1/kernel/companies/{companyId}/sites/{id}`, `GET /v1/kernel/companies/{companyId}/sites` | `SITE.READ` | the company of the route |
| `WAREHOUSE.CREATE` | `POST /v1/kernel/warehouses` | `WAREHOUSE.CREATE` | the site in the body, read from the site row (its company and id); a site that does not exist or belongs to another company than the body names declares the body's company, and the command is 400 |
| `WAREHOUSE.UPDATE` | `POST /v1/kernel/warehouses/{id}/update` | `WAREHOUSE.UPDATE` | the warehouse's site, from the row |
| `WAREHOUSE.READ` | `GET /v1/kernel/companies/{companyId}/warehouses/{id}`, `GET /v1/kernel/companies/{companyId}/warehouses[?siteId=]` | `WAREHOUSE.READ` | one warehouse: its site; a list: the site when given, else the company |

Installation scope is satisfied by a company-wide assignment in any company and by nothing less (D-47, RR-52): a
site-limited assignment gets 403 `out_of_scope` on the creates. A command on an existing record takes its scope from
the record (Build Brief, Authorisation); a missing record is 404 (`chart_of_accounts_not_found`, `company_not_found`,
`site_not_found`, `warehouse_not_found`), never a scope. The warehouse scope is the site, so an administrator limited
to one site creates, updates, reads and lists the warehouses of that site and nothing else; a company-wide warehouse
list and the site list are company-scoped, which a site-limited assignment never satisfies. The lists are ordered by
code and return at most 1,000 rows (`OrganisationRoutes.ListLimit`; paging comes with the API hardening step).

For access reviews: a chart of accounts is shared by the companies that use it, so `CHART_OF_ACCOUNTS.CREATE` and
`CHART_OF_ACCOUNTS.UPDATE` act installation-wide, and so does `COMPANY.CREATE`, which brings a new company into the
installation. A holder of any of the three with a company-wide assignment in one company changes what every company
sees, as a holder of `SETTING.SET` does with an installation value (RR-52); review them as installation-wide
permissions, not as permissions of the company the assignment names.

`COMPANY.CREATE` takes every attribute of the Specification's Company but `payment_tolerance` (Phase 2): code, legal
name, organisation number, VAT number (optional), country, base currency (a seeded Currency), IANA time zone, fiscal
year start month, chart of accounts, VAT rounding level (required while D-10 is open, D-65) and rounding mode (the
documented default of `company.rounding_mode` when left out, read as a setting, P-11). In the same command it writes
the company's own party (D-64): an Organisation party from the legal name, organisation number, VAT number and
country, in the installation's default locale, numbered from the installation-level PARTY series as the last lock
class (R-LED-08); the duplicate check against other parties came with step 8. The code is unique per installation and
the organisation number per country, compared normalised like the duplicate key (R-MD-05, 422 `company_code_duplicate`
or `organisation_number_duplicate`; the column `organisation_number_normalised` and the unique indexes
`ux_company_code` and `ux_company_country_organisation_number` catch a race, RR-45; `ux_company_party` keeps one
company per party). An unknown currency or chart is 400 `base_currency_unknown` or `chart_of_accounts_unknown`,
found inside the transaction and stored as the key's result; shape errors (`legal_name_required`, `time_zone_invalid`
for anything but an IANA name, a Windows id included, `fiscal_year_start_month_out_of_range`,
`tax_rounding_level_required` and the like) are refused before the transaction and not stored (RR-51). The command
writes two audit events and two events: `PARTY_CREATED` (aggregate `PARTY`, no company: an installation-scope
aggregate) and `COMPANY_CREATED` (aggregate `COMPANY`, the new company's id) (D-44, D-50). The creator's installation
scope does not reach the new company: commands and reads that belong to it answer 403 `out_of_scope` until an access administrator has
assigned roles in the new company, so do that right after COMPANY.CREATE. An access administrator of any company can. `CHART_OF_ACCOUNTS.CREATE` (code, name, template) and `SITE.CREATE` (company,
code, name, optional IANA time zone, empty meaning the company's) and `WAREHOUSE.CREATE` (company, site, code, name,
default flag; status Active; a site that does not exist or belongs to another company than the body names is 400
`site_unknown` or `site_other_company`, stored as the key's result, never a foreign-key 500) follow the same shape with `chart_of_accounts_code_duplicate`, `site_code_duplicate` (per
company) and `warehouse_code_duplicate` (per company) and the events `CHART_OF_ACCOUNTS_CREATED` (no company),
`SITE_CREATED` and `WAREHOUSE_CREATED` (the company).

The UPDATE commands restate the record's changeable attributes on its current version (R-API-02: `If-Match`, 412
`version_stale` when stale, 428 `if_match_required` when missing, neither stored). A code in the body that differs
from the stored one is 422 under R-MD-06 (`chart_of_accounts_code_fixed`, `company_code_fixed`, `site_code_fixed`,
`warehouse_code_fixed`); an equal code in any case is ignored. `COMPANY.UPDATE` changes every attribute until its
trigger has fired (D-65): the first fiscal year fixes the fiscal year start month
(`company_fiscal_year_start_month_fixed`), the first posting profile rule or posting fixes the chart
(`company_chart_of_accounts_fixed`), the first posting fixes base currency, time zone, country, organisation number and
rounding mode (`company_base_currency_fixed`, `company_time_zone_fixed`, `company_country_code_fixed`,
`company_organisation_number_fixed`, `company_rounding_mode_fixed`), one 422 error per blocked attribute, stored as the
key's result. The VAT rounding level is fixed from the first posted tax line, which milestone 2 never writes, so it
still changes. The organisation number is rechecked against the other companies of the country on change
(`organisation_number_duplicate`). The company's own party follows the legal name, organisation number, VAT number and
country in the same command, with its duplicate key recomputed, its own audit event and `PARTY_UPDATED` only when one
of them changed (D-64); `COMPANY_UPDATED` always. Status changes, `WAREHOUSE.BLOCK` and the rest of the lifecycle came
with step 7; `PARTY.UPDATE`, which refuses the fields the company commands own, with step 8.

Lock order, class 1 and 1b (D-65, R-LED-08): the versioned UPDATE of the company row is class 1; a posting locks the
company row with `SELECT ... FOR SHARE` (never FOR KEY SHARE, which an ordinary UPDATE passes) right after it ordered
its lines and reads base currency and rounding mode from that row, and the currency's minor units in a second
statement (a join inside the locking statement would be re-checked against the currency row read before the wait).
So the two commands serialise without deadlock in either order: a posting first makes the update wait, and the update
then reads the committed posting in its own statements after the UPDATE returned and answers 422; an update first makes
the posting wait, and the posting then meets the new row. Costing rounds every money amount in the company's rounding
mode (RR-74; the unit cost itself stays at 10 decimals half away from zero), and a draft whose currency is no longer
the company's base currency is rejected on POST with 422 `R-DOC-01` `document_currency_not_base_currency` (discard it
and create it again); the POST handler no longer looks the currency up itself. `InventoryAdjustmentPosting` lost its
`MinorUnits` for that reason (milestone 2 step 9 replaced that type by `NewPosting`). The `CompanyInfo` read gains `PartyId`, `OrganisationNumber`, `VatNumber` and
`ChartOfAccountsId`; `SiteInfo` gains `Version`; the new `WarehouseView` and `ChartOfAccountsView` are what the
commands and queries return.

A site's default warehouse moves within the site: `WAREHOUSE.CREATE` with the flag or `WAREHOUSE.UPDATE` setting it
locks the site row, then the site's warehouses in id order, clears the previous default with its own version, audit
event and `WAREHOUSE_UPDATED` event (a holder of its old version gets 412 afterwards) and then writes the new one; the
partial unique index `ux_warehouse_site_default` stays as the backstop (mapped to 422 `R-DOC-01`
`warehouse_default_taken`). Only an Active warehouse becomes the default (422 `R-DOC-01` `warehouse_not_active`);
clearing the flag leaves the site without a default. One defensive 400, `company_unknown` on `SITE.CREATE`, cannot be
reached through the pipeline, which answers 403 first.

The migration `20261024165237_OrganisationCommands` makes `number_series.company_id` nullable with its check, adds
`company.organisation_number_normalised` (backfilled from `organisation_number` with the duplicate key's
normalisation), the two unique indexes, and the PARTY type and series. The milestone 1 fixture gains a fifth user,
the organisation administrator (`44444444-4444-4444-8444-444444444444`, subject
`ffffffff-4444-4444-8444-ffffffffffff`, test tokens only), who holds the new role ORGANISATION_ADMINISTRATOR
(`00000000-0000-7000-8000-000000000305`, the eleven new permissions and COMPANY.READ) company-wide in SE01 through
assignment `00000000-0000-7000-8000-000000000407`; the clerk holds none of them. Test seams: the organisation create seam
(`IOrganisationCreateSeam`) holds a create after its duplicate checks for the RR-45 race tests, and the company update
seam (`ICompanyUpdateSeam`) holds `COMPANY.UPDATE` after its versioned UPDATE for the D-65 concurrency tests
(docs/development/test-seams.md). Not in step 3: company, site and warehouse status changes, party commands and the
party duplicate check, fiscal year and number series commands, the chart's accounts, addresses, paging of the lists,
the first administrator of a real installation.

## Accounts and the command catalogue

Milestone 2 step 4 (D-69, D-70) builds the accounts of a chart through commands; the test and development seeder keeps
`1460` and `TEST-ADJ` for the tests.

| Command | Route | Notes |
|---|---|---|
| `ACCOUNT.CREATE` | `POST /v1/kernel/accounts` | `chartId`, `accountNumber` (a Code, unique per chart, R-MD-05), `name`, `accountType`, `isControl`; Active |
| `ACCOUNT.UPDATE` | `POST /v1/kernel/accounts/{id}/update` | name, type and control flag on the current version, in Active or Blocked; a differing `accountNumber` or `chartId` in the body is 422 (`account_number_fixed`, `account_chart_fixed`) |
| `ACCOUNT.BLOCK` | `POST /v1/kernel/accounts/{id}/block` | `reason` required, at most 500 characters (400 `reason_required`, `reason_too_long`); the reason is in the audit event's changes and the `ACCOUNT_BLOCKED` payload, with no column |
| `ACCOUNT.UNBLOCK`, `ACCOUNT.DEACTIVATE`, `ACCOUNT.REACTIVATE` | `POST /v1/kernel/accounts/{id}/unblock`, `/deactivate`, `/reactivate` | the master data lifecycle; another state is 422 `transition_not_allowed` under R-DOC-01 |
| `ACCOUNT.READ` | `GET /v1/kernel/accounts/{id}`, `GET /v1/kernel/charts-of-accounts/{chartId}/accounts` | one account, or the chart's accounts by account number, at most 1,000 |

Each lifecycle command runs the versioned update of the account row first (lock class 1), then every guard in its own
statement. BLOCK and DEACTIVATE are rejected with `account_used_by_posting_rule` (R-PP-05) while an active posting profile
rule of any company references the account, naming each rule's company, role, keys and validity; a rule is inactive only
when its whole validity lies inside Closed fiscal periods of its company, so in a company without fiscal years every rule
is active. The definition is written once (`PostingRuleActivity`, behind `IPostingRuleActivity`) for
VALIDATE_POSTING_PROFILE to reuse in step 6. DEACTIVATE also needs a zero balance over all history in every company
(`account_balance_not_zero`, R-DOC-01): until year-end close exists, a Revenue or Expense account with history cannot be
deactivated. UPDATE refuses a type or control flag change after the account's first journal line or first rule in any
company (`account_type_fixed`, `account_control_fixed`, R-MD-06) before it writes either, so
`fk_posting_profile_rule_account_control` never answers in its place. A posting reads the accounts it resolved FOR SHARE
just before the number series, and the status from that lock decides (R-PP-02).

For access reviews: the six account commands are Sensitive and installation-scope. A holder with a company-wide
assignment in one company changes the accounts of every company that shares the chart, as a holder of
`CHART_OF_ACCOUNTS.UPDATE` does; review them as installation-wide permissions. The catalogue marks each permission
installation-scope or not beside its risk level (`PermissionDefinition.InstallationScope`): `COMPANY.CREATE`, the three
chart of accounts permissions, the seven account permissions and `SETTING.SET`, `SETTING.CLEAR` and `SETTING.READ`
(whose installation-level requests declare installation scope). A conflict pair with an installation-scope permission
is checked across all of a user's assignments, not per company (D-70); the four account pairs with
`MANUAL_JOURNAL.POST` replace `ACCOUNT.MAINTAIN`, whose row the migration `RetireAccountMaintainPair` deletes with its
audit event. The organisation administrator of the fixture holds the account permissions and no `MANUAL_JOURNAL.POST`.

The command catalogue (RR-07) is in code: beside `[Command]`, every command declares `[CommandRules]`,
`[CommandAudits]`, `[CommandEvents]` (each in `EventNames.Registered`), `[CommandErrors]` and, for a document command,
`[CommandTransition]`. The architecture test `CommandCatalogueTests` fails when an entry is missing or wrong, or when no
test method name cites a declared rule ID, and compares the generated [`docs/commands.md`](commands.md):

```bash
THEMIS_COMMANDS_RECORD=1 dotnet test --project tests/Themis.Architecture.Tests --filter-class Themis.Architecture.Tests.CommandCatalogueTests
```

Since the merge controls task (MC-6) it also fails when a declared error code is a word of no test source, comments aside, and
is not in `tests/Themis.Architecture.Tests/error-codes-without-a-test.txt`, and when a code on that list has a test or is no longer
declared; the list only shrinks. Like the rule ID check it is a naming bar: it does not prove that a test runs the command.

Test seams of step 4 (docs/development/test-seams.md): the account status seam sets an account's status without the
R-PP-05 guard, at once or held in an open transaction, for the lock-order tests.

## The acceptance map

[`docs/acceptance-map.md`](acceptance-map.md) lists every rule and invariant of the Foundation and Specification snapshots, and every
scenario marked as built, with the tests whose names carry its ID (D-80, RR-127). It shows that such a test exists, not that the test proves
the rule. The architecture test `AcceptanceMapTests` compares the file with the snapshots and the test sources, so adding, renaming or
removing a test with an ID in its name means regenerating it:

```bash
THEMIS_ACCEPTANCE_MAP_RECORD=1 dotnet test --project tests/Themis.Architecture.Tests --filter-class Themis.Architecture.Tests.AcceptanceMapTests
```

An ID without a test needs a reason in `tests/Themis.Architecture.Tests/ids-without-a-test.txt`; when it gets a test, the line must go. A
note in `partly-tested-ids.txt` beside it marks one whose tests do not cover all of it, because the rest is not built yet. The test does not check that a note
or a reason is still true.

## Posting profiles

Milestone 2 step 5 (D-71, R-PP-07, the amended R-PP-05) builds a company's posting profile through commands: the item
posting groups and the rules that map account roles to accounts. Since then a profile can never become incomplete through
an item or a rule change: the gap stops the master data change, never a later posting (D-32).

| Command | Route | Notes |
|---|---|---|
| `ITEM_POSTING_GROUP.CREATE` | `POST /v1/kernel/item-posting-groups` | `code` (unique in the installation, R-MD-05), `name` (at most 200 characters); installation-scope, Normal; no R-PP-05 guard |
| `ITEM_POSTING_GROUP.UPDATE` | `POST /v1/kernel/item-posting-groups/{id}/update` | the name only; a `code` in the body is 400 `item_posting_group_code_fixed` |
| `ITEM_POSTING_GROUP.READ` | `GET /v1/kernel/item-posting-groups/{id}`, `GET /v1/kernel/item-posting-groups` | one group, or every group by code |
| `POSTING_PROFILE_RULE.CREATE` | `POST /v1/kernel/posting-profile-rules` | `companyId`, `accountRole`, `accountId`, `validFrom`, `validTo` (exclusive, optional) and the role's keys; company-scope, Sensitive |
| `POSTING_PROFILE_RULE.UPDATE` | `POST /v1/kernel/posting-profile-rules/{id}/update` | a new `accountId` from `effectiveFrom`: the rule ends there and a successor with the same role, keys and end starts there; returns the successor and the predecessor |
| `POSTING_PROFILE_RULE.END` | `POST /v1/kernel/posting-profile-rules/{id}/end` | a new `validTo` after valid_from and earlier than the current valid_to when there is one; rejected under R-PP-05 when the profile would become incomplete |
| `POSTING_PROFILE_RULE.READ` | `GET /v1/kernel/posting-profile-rules/{id}`, `GET /v1/kernel/companies/{companyId}/posting-profile-rules?accountRole=&date=` | one rule, or the company's rules by role and valid_from |

How a company's profile is set up, in this order:

1. The item posting group, with `ITEM_POSTING_GROUP.CREATE` (once per installation; groups are installation-wide).
2. The rules for every counted role, with `POSTING_PROFILE_RULE.CREATE`, valid from the first day of the company's earliest
   fiscal period that is not Closed, open-ended: in Phase 0 an `INVENTORY` rule to a control account and
   `INVENTORY_ADJUSTMENT` rules to non-control accounts for each of the four reason codes (`OpeningBalance`,
   `CountDifference`, `Scrap`, `Other`), or one `INVENTORY_ADJUSTMENT` rule with no reason, which maps every reason. A
   rule with no item posting group maps every group. The account must be Active and in the company's chart (R-PP-07);
   a ship-to scope waits for the EU country list (Phase 1) and a tax code for TaxCode (Phase 2), and both are refused now.
3. The items, with `ITEM.CREATE`. A Stocked item activates its group in the company, and the command is rejected with
   `posting_profile_incomplete` (R-PP-05) naming every gap (company, role, keys and dates) while a counted role has no
   rule with an Active account on some date of the horizon. Service and NonStocked items make no role count in Phase 0.

The completeness check (`PostingProfileCompletenessCheck`, behind `IPostingProfileCompleteness`, next to
`IPostingRuleActivity`) splits the horizon at each rule's dates and the Closed periods and calls the resolver's own
`Resolve` at the start of each segment, so the check and a posting never disagree. VALIDATE_POSTING_PROFILE (step 6)
calls the same code. The counted roles come from the posting event catalogue (`PostingEvents`): the roles of the events
whose document types are built.

Since milestone 3 step 6, release 6-1 (S6-14, D-91) two more roles can be mapped, by item posting group: `GOODS_RECEIVED_NOT_INVOICED`, a control account, and `RECEIPT_REVERSAL_DIFFERENCE`, which is none. They are not
counted yet, so no command is refused for lack of them; release 6-4 counts both. Until then VALIDATE_POSTING_PROFILE lists the goods receipt (E-14) as information with INVENTORY and GOODS_RECEIVED_NOT_INVOICED, and
Themis.Migrator prints at the end of every run which groups of Active Stocked items lack a rule for either role (`GoodsReceiptProfileReport`). It never changes the exit code.

A rule change is a new validity period: role, keys and valid_from never change (400 `posting_rule_field_fixed`), and a
change or end date must lie after the latest posting date of every journal line that records the rule
(`posting_rule_used_after_date`, R-MD-02). Every command that changes the profile takes the company row FOR UPDATE (lock
class 1b), so it runs alone per company, against postings and item creations, which hold the row FOR SHARE. Changing the
`INVENTORY` rule's account leaves the stock value already posted on the old account; no Phase 0 command moves it
(RR-151, Gate D2).

For access reviews: the three rule commands are Sensitive and conflict with `INVENTORY_ADJUSTMENT.POST` (R-SEC-02, P5-12);
the organisation administrator of the fixture holds them and no `INVENTORY_ADJUSTMENT.POST`. The milestone 1 fixture
holds a complete profile for `TRADE_GOODS` (P5-13); the R-PP-02 posting tests remove a rule through a test seam instead.

## Fiscal years, periods and number series

Milestone 2 step 6 (P6-1 to P6-13) lets a company run its own accounting calendar through audited commands instead of the
fixture seeder: its number series, its fiscal years with their journal entry series, and the period close.

| Command | Route | Notes |
|---|---|---|
| `NUMBER_SERIES.CREATE` | `POST /v1/kernel/number-series` | `companyId`, `documentType` (not a numbering-only type: `JOURNAL_ENTRY` series come from `FISCAL_YEAR.CREATE`, `PARTY` is installation-level), `prefix` (absent means none: with padding 6 the first number is then `000001`), `padding` (required, `padding_required`; 0 to 18, P6-22) and `startNumber` (at least 1, below 10^18); the prefix plus the wider of the padding and 19 digits holds at most 40 characters, the width of every number column (`number_format_too_long`); Continuous, except a `MANUAL_JOURNAL` series, which is PerFiscalYear (`number_series_scope_not_allowed`; milestone 2 step 11): it takes `fiscalYearId` (`fiscal_year_unknown`) and `prefixTemplate` instead of `prefix`, starts at 1, and its expanded prefix must differ from every other of the type (`number_series_prefix_taken`); one per company, type and, for `MANUAL_JOURNAL`, fiscal year (`number_series_exists`, R-MD-05); company-scope, Sensitive |
| `NUMBER_SERIES.UPDATE` | `POST /v1/kernel/number-series/{id}/update` | the whole format, as `COMPANY.UPDATE` restates a company: a Continuous series takes `prefix` (absent means none) and `padding` (required, `padding_required`); a PerFiscalYear series (journal entry, and manual journal since step 11) takes `prefixTemplate` and `padding`, both required, and no `prefix`: while it has given no number its prefix is the template expanded with its own year code, afterwards the template applies to later years only, and a new template is accepted only on the type's latest series; every format fits the number columns (`number_format_too_long`); a gapless series keeps its format once a number is taken (`number_series_format_fixed`); type, scope, gapless flag and next number never change (`number_series_field_fixed`); a padding is 0 to 18 (P6-22); a re-expanded prefix equal to another prefix of the same type in the company is refused (`number_series_prefix_taken`, P6-21) |
| `NUMBER_SERIES.READ` | `GET /v1/kernel/number-series/{id}`, `GET /v1/kernel/companies/{companyId}/number-series` | one company series, or the company's series |
| `INSTALLATION_NUMBER_SERIES.UPDATE` | `POST /v1/kernel/installation-number-series/{id}/update` | the PARTY series' `prefix` and `padding` (required); installation-scope, Sensitive |
| `INSTALLATION_NUMBER_SERIES.READ` | `GET /v1/kernel/installation-number-series/{id}`, `GET /v1/kernel/installation-number-series` | one installation-level series (read it for its version before an update), or all of them |
| `FISCAL_YEAR.CREATE` | `POST /v1/kernel/fiscal-years` | `companyId`, `code`; for the first year only `startDate`, `months` (1 to 18), `journalEntryPrefixTemplate` (with `{fiscal_year}` exactly once and ending with a character that is not a digit, for example `JE{fiscal_year}-`) and `journalEntryPadding` (0 to 18, P6-22); a later year starts the day after the latest one and runs 12 months; every new prefix must differ from every existing prefix of its type in the company (`number_series_prefix_taken`, P6-21; since step 11 for every copied type); company-scope, Sensitive |
| `FISCAL_YEAR.READ` | `GET /v1/kernel/fiscal-years/{id}`, `GET /v1/kernel/companies/{companyId}/fiscal-years` | a year with its periods (their versions are the ETags of the period commands) |
| `FISCAL_PERIOD.SOFT_CLOSE` | `POST /v1/kernel/fiscal-periods/{id}/soft-close` | Open to SoftClosed; rejected with `posting_profile_incomplete` (R-PP-05) on a gap |
| `FISCAL_PERIOD.REOPEN` | `POST /v1/kernel/fiscal-periods/{id}/reopen` | SoftClosed to Open, with a `reason` of at most 500 characters |
| `FISCAL_PERIOD.CLOSE` | `POST /v1/kernel/fiscal-periods/{id}/close` | SoftClosed to Closed, final (R-PER-01); every earlier period Closed, I-06 holds up to the period's end, and the latest invariant check run does not stand in the way (D-80, The invariant check program below) |
| `VALIDATE_POSTING_PROFILE` | `GET /v1/kernel/companies/{companyId}/posting-profile/validation` | a query under `POSTING_PROFILE_RULE.READ`: the gaps, the roles of unbuilt events as information and the hidden-rule warnings, read from one snapshot |

A company is set up in this order:

1. Its number series for the document types it uses, with `NUMBER_SERIES.CREATE` (for example `INVENTORY_ADJUSTMENT`,
   prefix `IA-`, padding 6). Journal entry series are never created this way. A
   `MANUAL_JOURNAL` series names a fiscal year, so it comes after step 2.
2. Its first fiscal year, with `FISCAL_YEAR.CREATE`, giving the start date, the number of months (the year must end on
   the last day before the company's fiscal year start month) and the journal entry template and padding. The command
   creates the periods, all Open, and the year's `JOURNAL_ENTRY` series; from then on the fiscal year start month is
   fixed (R-MD-06). Every later year is appended with only a code and copies each per-fiscal-year series from its
   latest one (`JE{fiscal_year}-` gives `JE2027-` for year code 2027).
3. Its item posting groups and posting profile rules (Posting profiles, above). When a company's periods are all
   Closed (or it has none), `FISCAL_YEAR.CREATE` itself runs the completeness check after its inserts.
4. Its items, with `ITEM.CREATE`.

Month end runs `FISCAL_PERIOD.SOFT_CLOSE`, then `FISCAL_PERIOD.CLOSE`. A SoftClosed period still takes postings from a
user who holds `FISCAL_PERIOD.POST_SOFT_CLOSED` in the document's company; anyone else gets `fiscal_period_soft_closed`
(R-LED-04). `FISCAL_PERIOD.REOPEN` returns a SoftClosed period to Open with a reason. `CLOSE` needs every earlier
period of the company Closed and the inventory ledger to reconcile with the general ledger (I-06) at every posting date
up to the period's end; a Closed period is final in v1. Since step 14 (D-80) it is also refused while the latest invariant
check run has a finding of the company or one without a company (`invariant_check_failed`), and otherwise while that run
finished longer ago than `fiscal_period.invariant_check_max_age_hours` allows (`invariant_check_stale`); both under
R-DOC-01, at most one of the two. A run that finished more than five minutes after the command's time is disregarded, and when every
run is, `CLOSE` is refused with `invariant_check_stale`, also with the setting at 0 (F2-5). Before the first run nothing is refused.

Locks (P6-1, P6-2, P6-13): the company row is the one lock per company. Every company-scope step 6 change command takes
it FOR UPDATE (lock class 1b); a posting holds it FOR SHARE until commit and reads its period in its own statement right
after taking it, so a period never changes state under a posting in flight and no posting locks a fiscal_period row
beyond its foreign key's KEY SHARE. The period commands first lock their own period row by its versioned update (class
1), and `NUMBER_SERIES.UPDATE` locks its own series row by its versioned update after the company row (class Last).
Taking a number advances the series' next number without changing its version, so an If-Match read before a posting
still holds.

## Reporting

Step 10 brings the first reporting view, `reporting.stock_by_warehouse` (step 10 brief; D-54, I-15), created by a
migration, owned by `themis_migrator` and running with its owner's rights (Build Brief, Database roles), with SELECT
granted to `themis_reporting` and nothing else: it is the first privilege matrix entry for that role, and the role
still holds no privilege on any `kernel` table (I-14). A BI tool logged in as `themis_reporting` reads current stock
quantity and value per company, item and warehouse from it.

One row per company, item and warehouse with stock on hand, summed over stock statuses and lots; rows with `on_hand_total` 0 are left out. The columns, which BI tools bind to: `company_id`,
`company_code`, `item_id`, `item_number`, `item_description`, `warehouse_id`, `warehouse_code`, `unit_code` (the item's
base unit), `on_hand_total`, `on_hand_available` (the Available stock status), `on_hand_blocked`, `reserved` (0 in
milestone 1; Available minus reservations will be a separate column), `stock_value`, `currency_code` (the company's
base currency) and `item_average_cost` (the item's company-level average, the same on every warehouse row). Money and
quantities are `numeric` (R-MON-01). A test compares the columns and types with a declared list, so any change to the
view is a visible test change.

The view reads the caches only, `stock_balance` for quantities and `item_cost_state` for value, written in the posting
transaction and kept equal to the inventory entries by I-03 and I-04; it never reads journal lines or inventory
entries, and the tests compare it with them. Value per warehouse is the allocation of D-54: the item's
`inventory_value` times the warehouse's `on_hand_total` over the item's `quantity_base`, each share rounded down to
the company currency's minor unit, the rounding difference to the warehouse with the largest `on_hand_total`, then
the lowest `warehouse_id`, so the warehouse values sum to `inventory_value` exactly and none is negative (I-15). It is
one query with window functions, the zero filter in `HAVING` and `NULLIF(quantity_base, 0)` in the division. The
definition is the versioned KPI `docs/kpi/stock-value.md` (version 1, owner the role Finance owner); the view's
comment names it. The version lives in the document, not in the view name: a change of meaning gets a new view name
and version 2, added columns do not.

`reporting.stock_by_lot` (milestone 2 step 12, D-76) shows the same stock one level down: one row per company, item, warehouse, lot
and stock status with stock on hand. Its columns are `company_id`, `company_code`, `item_id`, `item_number`, `item_description`,
`warehouse_id`, `warehouse_code`, `lot_id`, `lot_number`, `lot_status`, `stock_status`, `unit_code` and `on_hand`. The three lot columns
are empty for stock of an item without lots. It shows no value, because cost is per company and item. Owner, grants and the declared
column list work as for the first view.

Operations note: each view returns every company of the installation, also since row-level security was added in
milestone 2 step 13a (the views run with their owner's rights; see Row-level security on company scope), so the
`themis_reporting` credentials are installation-wide and are handed out accordingly. Not in step 10: the star schema,
other KPI definitions, values at a past date, a read replica.

## Invariant queries and property-based runs

Step 11 writes every checkable invariant once as a query in `db/invariants` (`I-01.sql` to `I-20.sql`, named by ID;
see the README there): each returns the violating rows with their company first and takes no parameters. The same files serve
the tests and the invariant check program (below), and on committed data both run them as `themis_invariant` (RR-88). `InvariantQueryTests` proves them: every invariant of the Specification has a query, is held by
the privilege tests (I-11, I-14) or is listed with the phase that makes it checkable (I-05 reservations and I-10
document links in Phase 1; I-07 receivables, I-12 open items and I-13 ROUNDING lines in Phase 2; never faked as
passing); every query is empty on the seeded database; where a constraint makes a violation impossible the test shows
the constraint rejecting the row (`ck_journal_line_amount`, `ck_journal_line_txn_sign`, `ck_inventory_entry_quantity`
for I-02, `ck_inventory_entry_journal_entry` for the entry part of I-08, `ck_item_cost_state_value` for the zero-value
part of I-04, `ux_journal_entry_company_number` for I-09 duplicates), and for every other part the table owner plants
a violating row with its parents inside a rolled-back transaction and the query must report it. Two parts of I-15 are
guaranteed by the view's definition and cannot be planted (the warehouse values always sum to the item value because
the remainder goes to one warehouse; a warehouse without stock never has a row); `StockByWarehouseViewTests` proves
them on real postings. Its part on rows for an item without a cost state is shown with a changed view inside the rolled-back
transaction, because the migrated view joins the cost state. I-16 (reversing entries, merge controls task) has a planted row for each of its parts; the foreign
keys give another company its own document, line and warehouse, so that plant reports those parts too. Since milestone 2 step 11 I-08 and I-09 cover manual journals and I-17 keeps
journal lines without an account role off control accounts, each with a planted row. Since step 12 I-16 compares the lot and I-18
keeps lots on lot-tracked items and off the others. I-19 (hardening release H-1) ties an entry to its document line and the two
entries of a stock status change line to its two stock statuses and its quantity, with a planted row for each of its parts.
I-20 (milestone 3 step 6) ties the accrual of goods receipts to their stock entries and net amounts, for every type that declares the movement type Receipt. It compares the change on each date instead of a balance, so a
finding names the date that is wrong. Since release 6-2 I-08 takes the cost of the receipt, not of its reversal, to decide whether a reversed receipt needs a reversing journal entry, and I-19 demands exactly one Receipt entry per
receipt line and, once Reversed, exactly one reversing entry. Each new part has its planted row, and the reversals of `ModuleDocumentReversalTests` and `ReceiptPropertyTests` run against all three.

`InvariantPropertyTests` (trait `Category=Invariant`, in the integration test project because it needs the pipeline
host and PostgreSQL) runs random command sequences through the real pipeline over HTTP with CsCheck: ITEM.CREATE and
INVENTORY_ADJUSTMENT CREATE, UPDATE, DISCARD and POST and (since milestone 2 step 10) STOCK_STATUS_CHANGE and (since step 11) MANUAL_JOURNAL CREATE, POST and REVERSE and (since step 12) LOT CREATE, BLOCK_LOT and RELEASE_LOT with random items (also unknown ones, and lot-tracked ones), lots (also none and another item's), signed quantities, entered
costs present or absent, stock statuses, reason codes (Scrap included), posting dates across the Open periods, the
Closed period 1, none and a date outside every fiscal year, two warehouses, stale versions, the clerk and the preparer,
the four lifecycle commands of item company rows and warehouses, SOFT_CLOSE, REOPEN and CLOSE of periods, interleaved with relay
passes. A rejected command (400, 403, 404, 412, 422) is a valid outcome; a 500 fails the run, and so
do a 422 whose code the command does not declare and a success on a stale version. Since the hardening release H-2 (RR-149) the run also
states a refusal in advance where it can: from its own commands it knows each document's status, version, posting date, creator and last
changer, and the status of each item company row, warehouse, period and lot. A stated refusal must come with its status and code, and
those codes may come nowhere else (`InvariantPropertyTests.Refusals.cs`). Refusals for stock, periods, reasons, line guards and the
validation of a draft are not stated; they are accepted when the command declares the code, and the run prints how many of each it had.
After every command every query in `db/invariants` must return no rows. Every sequence starts from a fresh database
cloned with `CREATE DATABASE ... TEMPLATE` from a template that the test class migrates and seeds once (the milestone
1 fixture plus the companies of `PropertyCompany`); the clone is dropped afterwards. The run is
deterministic from its seed: the seed is the first sequence and every further sequence's seed is drawn from it. A
failing sequence is shrunk by CsCheck to the smallest failing one and the failure names the shrunk sequence's seed
and commands; setting `THEMIS_PROPERTY_SEED` to that seed reproduces it as the first sequence. The concurrent variant
runs two random lists of posted adjustments, status changes and manual journals on the same three items, one of them lot-tracked with two lots, at once: the invariants hold afterwards and no
command retried after a deadlock (SQLSTATE 40P01, R-LED-08); on failure it logs the seed and both lists and does not
shrink. Settings, all environment variables: `THEMIS_PROPERTY_SEQUENCES` (200 by default, the pull request run),
`THEMIS_PROPERTY_SEED`, `THEMIS_PROPERTY_THREADS` (2), `THEMIS_PROPERTY_SHRINK_ITERATIONS` (100). The test output
lists the seed, the outcomes per command and status, and the checks made and skipped. On a pull request and on main the
category `Invariant` runs in the CI job "Random sequences", beside "Build and test", which runs the other test categories. Among
those is the category `Replay` (MC-3): every sequence that once failed, from its stored commands, on every pull request, at the same time as the
random run and not before it. The random run takes 2,000 sequences instead of 200 on a pull request that changes the posting, documents, primitives,
persistence or pipeline project of the kernel, `db/invariants` or the file that runs those queries (`InvariantQueries.cs`). Known limit: a
change to any other file under the tests, the generator of the sequences included, takes 200 (run 2,000 locally before such a change is handed over). The workflow `.github/workflows/invariants-long-run.yml` runs
the same tests with many more sequences on manual start; a nightly schedule comes when the repository goes public.

Since the merge controls task (MC-4, MC-5) a sequence runs in one of three companies: SE01 (HalfEven, two decimals), one in a
test currency without decimals and one that rounds halves away from zero. Costs and quantities are also drawn from a weighted
set of edge values: cost 0, amounts that round to 0, exact halves, the smallest unit of the currency and of the cost scale,
and the column limits. The run starts with one fixed sequence per company, `EveryLifecycleStep`, which expects each answer and
performs every lifecycle command, so what the run must have exercised does not depend on the seed. Some random sequences open by emptying stock of zero value and reversing that, or by taking a period, an item
or a warehouse through its states. After every posting, reversal and status change `StockWatch` compares the stock, per lot since step 12:

- After every reversal: per item, warehouse and stock status it moved exactly the opposite of what the document's posting
  moved, and nothing else. This is always compared.
- After every reversal: each quantity the document moved is what it was before the posting. This is skipped, per item,
  warehouse and stock status, when another document moved the same one in between; made and skipped are both counted.
- After every status change and its reversal: the stock value of every item is unchanged.

Since the retest fix release R2 (D-77) one sequence in five stocks an item in a second company and runs some of its later steps there, and
one item in three is in kilograms, whose lines take thousandths. A second fixed sequence per company, `EveryCostStep`, does both and
reverses a document that took out before it brought in, whose cost depends on the order the lines are undone in (D-74). After every command
no amount has more decimals than its currency (RR-74). After every posting and reversal `CostModel` compares what was written with an
expectation of its own: it carries quantity, value and average per company and item, computes the cost of each line by the algorithm of the
Specification as an exact fraction, and shares no code with the product. The entries, the cost and unit cost of the document lines, the
journal lines of each line, every cost state row and the last entry each cache row names must agree. Amounts must be equal. The stored
average and unit cost must be the exact quotient at ten decimals, half away from zero, or what the quotient as the decimal type holds it
(28 or 29 significant digits) gives at ten decimals. The two differ only where that cut makes an exact half of the tenth decimal out of a
value beside it, such as 5,000,000,000,000,000.00 over 0.011 kg (`CostRoundingTests`). A truncated average fails for every seed: `EveryCostStep` has 2 over 3 pieces. The run prints how many
quotients of more than 28 digits it met and how many differed. The model does not say whether a refused command should have been accepted, which account a line posts to, or anything about
manual journals, and the concurrent variant runs without it, because the order of recording is not known there.

Since the hardening release H-2 one sequence in four switches four-eyes posting on for the three document types through SETTING.SET, and a
second poster sends most of its later POST steps (R-SEC-03). A stale version is the next one, the one before or one further off. A third
fixed sequence per company, `EveryFourEyesStep`, has every stated refusal of a document once. The three fixed sequences, counted apart, prove for every
seed that each document type was posted, reversed and refused, that a quantity had decimals, that an item was stocked in two companies and
that a reversal had a cost; the fixed pair of the concurrent variant does the same for its reversals and status changes. A failure in a
fixed sequence prints the stored form too. The bars on the random sequences alone (a posting, a reversal and a refusal of adjustments and status changes,
and the four of the concurrent variant) are met by chance, with a wide margin at 200 sequences.

Goods receipts have a run of their own (`ReceiptPropertyTests`, milestone 3 step 6, release 6-1), because the random sequences above have no document type that posts them before release 6-4. It sends random purchases, receipts, reversals of receipts (release 6-2) and
adjustments through the fixture module in SE01, compares stock, costs and journal lines with `CostModel` and checks every query after each posting. It runs one sequence for every 40 of `THEMIS_PROPERTY_SEQUENCES`, and at least
20. Each sequence ends with a receipt whose stock is sold beside other stock at another price before it is reversed, so every run has differences on both sides; the run fails when one of its outcomes came up fewer than five times.
It prints its seed, and `THEMIS_PROPERTY_SEED` starts it from that seed; it does not shrink.

```bash
THEMIS_PROPERTY_SEQUENCES=20 dotnet test --project tests/Themis.Integration.Tests --filter-trait "Category=Invariant"
THEMIS_PROPERTY_SEED=77n5PqrBEsc1 dotnet test --project tests/Themis.Integration.Tests --filter-trait "Category=Invariant"   # reproduce a reported sequence
```

## The invariant check program

`Themis.InvariantCheck` (milestone 2 step 14; D-80, RR-88) runs every query of `db/invariants` once against a database, stores
the result and ends. It references no other Themis project (ARCH-09), never migrates and takes no arguments. What an operator
needs is in [operations-notes.md](operations-notes.md), The invariant check. Locally:

```bash
export ConnectionStrings__InvariantCheck="Host=localhost;Port=5432;Database=themis;Username=themis_invariant;Password=themis"
dotnet run --project src/Themis.InvariantCheck; echo "exit code $?"
```

- **One snapshot.** All queries run in one read-only REPEATABLE READ transaction, so a violation committed after the run
  started is left for the next one. The result is written in a second transaction. A session advisory lock spans both, so a
  second run at the same time is refused (exit code 2) and cannot hide what the first one found.
  `InvariantCheck__StatementTimeoutSeconds` limits each query (1 to 86,400 seconds, 1,800 when it is not set).
- **The query files** are copied beside the program at build time. A file is named after its invariant and returns `company_id`
  (uuid, null for a row of no company) as its first column. The rows of one query and company are one finding. An empty folder,
  another file name or another first column stops the run.
- **What is stored.** `kernel.invariant_run`: when it started and finished by the database's clock, the program's version and a
  hash of the query files. `kernel.invariant_finding`: per invariant and company the number of rows and the first 20 of them,
  every value as text. Insert-only by grants; no audit or outbox event (R-AUD-01). `invariant_finding.company_id` has no foreign
  key, so a finding that names a company that does not exist is stored too.
- **The role** `themis_invariant` is the exception to R-DB-01 that D-80 makes: it holds its privileges itself. Its grants are
  `KernelPrivilegeMatrix.InvariantCheck`, and each guarded table it reads has the policy `rls_invariant_select`. A query that reads a
  new table needs both, and `InvariantCheckRoleTests` compares what the role and the owner see.
- **Reading the result.** `GET /v1/kernel/invariant-runs/latest` (INVARIANT_RUN.READ, shipped to ACCESS_ADMINISTRATOR): without
  `companyId` every finding, with it those of the company and those without a company, and their number. The permission is
  installation-wide wherever it is assigned (RR-52): a holder in any company can read every company's findings. 404
  `invariant_run_not_found` before the first run. A new column in a query is shown there, so `InvariantCheckRoleTests` holds the
  list of columns, none of which may be personal data.

## The OpenAPI document

The OpenAPI document is generated from code (D-06) and committed as `openapi/v1.json` (RR-10). The unit test
`OpenApiDocumentTests` starts `Themis.Host` through its own `Program` in Development, where the host maps
`/openapi/v1.json`, with a connection string at a closed port and the relay and the purge off, so no database is
needed; it fails on any difference from the committed file (line endings and the trailing newline are normalised). A
change that adds, removes or reshapes a route regenerates the file in one command and commits it with the change:

```bash
THEMIS_OPENAPI_RECORD=1 dotnet test --project tests/Themis.Kernel.Tests --filter-class Themis.Kernel.Tests.OpenApi.OpenApiDocumentTests
```

Unlike the golden migration scripts, record mode rewrites the file: the document is meant to change, and what the
change does to clients is the next check. The workflow `.github/workflows/openapi.yml` compares the pull request's
`openapi/v1.json` with the base branch's using oasdiff (`.github/scripts/openapi-check.sh`) and fails on a breaking
change, as oasdiff classifies it at level ERR, unless the pull request carries the `api-breaking` label, which the
owner sets; adding or removing a label reruns the check. While the base branch has no `openapi/v1.json` the check passes
with a notice. oasdiff is not a NuGet package: its licence is recorded in `eng/licenses/oasdiff.md` and the workflow
builds it from source, pinned by version and by its module checksum in the Go checksum database, with Go installed by
actions/setup-go (pinned by commit SHA) at the pinned toolchain. `.github/scripts/openapi-check-selftest.sh` proves the check on
synthetic breaking changes built from the committed document. To run the check by hand, build the pinned version
(`GOTOOLCHAIN=go1.26.10 go install github.com/oasdiff/oasdiff@v1.34.1`) and run:

```bash
OASDIFF=oasdiff .github/scripts/openapi-check-selftest.sh
OASDIFF=oasdiff .github/scripts/openapi-check.sh origin/main openapi/v1.json false
```

## Linting, formatting, the licence scan and the DCO check

```bash
dotnet format Themis.sln                      # fix
dotnet format Themis.sln --verify-no-changes  # what CI runs
dotnet nuget-license -i Themis.sln -t -a eng/licenses/allowed-licenses.json -mapping eng/licenses/license-url-mappings.json -override eng/licenses/package-overrides.json -o Table
```

Warnings are errors. `float`, `double`, `Half` and the static clock (`DateTime.Now`, `DateTime.UtcNow`) do not
compile (R-MON-01, R-TIME-01); see `eng/BannedSymbols.txt`.

Every commit carries a `Signed-off-by` line matching its author (Developer Certificate of Origin, D-36; `git commit
-s`). The workflow `.github/workflows/dco.yml` runs `.github/scripts/dco-check.sh` over a pull request's commits and
fails when one lacks it; dependabot[bot], github-actions[bot] and merge commits are exempt, squash commits on `main`
are not checked. When the Dependabot lock files workflow pushes a regenerated commit, it dispatches the DCO workflow on
that commit, as it dispatches CI, so "DCO sign-off" reports on the new head (RR-134). A dispatched run takes no input:
`.github/scripts/dco-dispatch.sh` checks `refs/remotes/origin/main..<head>`, the commits on the head that main does not
have, with main named by its full ref and required to exist as exactly that ref, so a tag cannot shadow it. `.github/scripts/dco-check-selftest.sh` proves the script on synthetic repositories. See
`CONTRIBUTING.md`.
