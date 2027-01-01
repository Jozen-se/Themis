# Themis

An open source ERP for distributors of industrial fasteners and components, built backend-first and API-first: a
kernel with organisation, parties, items, documents and immutable ledgers, then purchasing and sales, then finance
through a first financial close. C# on .NET 10, PostgreSQL, a modular monolith with enforced module boundaries.
Apache-2.0.

Status: milestone 2 (kernel complete): steps 1, 2, 2a, 2b and 3 to 7 are merged, step 7 in two releases (7a with its P7-14 follow-up, and 7b). Step 4 added the chart of accounts and accounts (installation-scope and Sensitive, D-69): an account an active posting profile rule references cannot be blocked or deactivated (R-PP-05, D-56), a posting locks the accounts it resolved FOR SHARE (R-PP-02), conflict pairs with an installation-scope permission are checked across companies (D-70), the command catalogue lives in code with a generated [`docs/commands.md`](docs/commands.md) (RR-07), and the OpenAPI document [`openapi/v1.json`](openapi/v1.json) is committed and checked for breaking changes (RR-10). Step 5 added item posting groups and posting profile rules with the posting profile completeness check (R-PP-05, D-71): every command that could open a gap in the profile is refused when it would. Step 6 added fiscal years and periods (CREATE_YEAR, SOFT_CLOSE, REOPEN, CLOSE), number series commands for company and installation series (D-52) and the VALIDATE_POSTING_PROFILE query; a posting and a period change are serialised by the company row lock. Step 7 added the master data lifecycle: in 7a, with its P7-14 follow-up, BLOCK, UNBLOCK, DEACTIVATE and REACTIVATE of item company rows and warehouses, and DEACTIVATE and REACTIVATE of companies, with every status a posting relies on read after its company row lock (RR-67, RR-145); in 7b, ITEM.UPDATE with item number, type, base unit and lot tracking fixed under R-MD-06 (D-72), ITEM_COMPANY.CREATE and ITEM_COMPANY.UPDATE. After step 7, the drill-gap guards made CI fail on floating point anywhere in the compiled Themis assemblies (R-MON-01, D-37) and on a row lock statement that is neither ordered nor single row (R-LED-08), and every test stage now reports in one CI run. The test and development seeder keeps the accounts 1460 and TEST-ADJ for the tests. Milestone 1 is complete (tag `milestone-1`, acceptance map in [`docs/milestones/milestone-1.md`](docs/milestones/milestone-1.md)). Step 8a (merged) moves personal data in audit events to references (D-66, D-73): every legal name, organisation number and VAT number of a Party or Company audit entry is a `{"ref": ...}` to a row of `kernel.personal_data_value`, which only erasure may change; party and company events carry no classified field; the party table has three duplicate keys in place of `duplicate_key`; and AUDIT.READ_PERSONAL_DATA awaits its step 13 command. Recreate every development and test database for step 8a: Themis.Migrator refuses a database whose audit trail holds a plain value (exit code 10, P8-17). Step 8b (merged) adds the party commands under `/v1/kernel/parties` (CREATE, UPDATE, BLOCK, UNBLOCK, DEACTIVATE, REACTIVATE, ANONYMISE, READ and the list) with the R-MD-01 duplicate check: every active key of the installation setting `master_data.duplicate_check_fields` is compared with every party that is not anonymised, after a blocking advisory lock taken first (Lock order class 0, P8-8); a match is refused unless the caller overrides it with a reason and PARTY.OVERRIDE_DUPLICATE (P8-15). A company's own party keeps its name and numbers on the company (D-64), and ANONYMISE erases every value row of an Inactive Person or sole trader (R-MD-03, P8-13). Step 8c (merged) completes step 8 with the company side of the check: COMPANY.CREATE and a COMPANY.UPDATE that changes the legal name, organisation number, VAT number or country take the same class 0 lock first and run the R-MD-01 check after the R-MD-05 checks, with the same override (P8-8, P8-9), and COMPANY.CREATE with `partyId` and `partyVersion` links an existing Organisation party whose country and organisation number match, by a versioned update of the party (P8-10). With step 8c, step 8 is complete. Step 9 (merged) adds INVENTORY_ADJUSTMENT.REVERSE (D-56, D-74): a Posted adjustment is reversed whole and once with a reason and a posting date of its own, by opposite inventory entries and one reversing journal entry on the original accounts, linked to the entries they reverse (R-LED-01, R-PP-03); outbound lines come back at their exact original amount and inbound lines go out at the moving average (P9-6). The posting service now has one general method for new postings and reversals, and every cost is computed exactly and rounded once (P9-13). Step 10 (merged) adds STOCK_STATUS_CHANGE (R-INV-08, D-75): a second document type that moves stock between Available and Blocked in the same warehouse with two inventory entries per line at cost 0, no journal entry and no change of the item's cost state, with the draft, POST and REVERSE commands of the adjustment. Step 11 (merged) adds MANUAL_JOURNAL (D-75): a third document type whose lines name an account and a signed amount and which posts one balanced journal entry in the base currency on Active accounts that are not control accounts (R-ACC-01, R-LED-02), with a gapless document number per fiscal year from a series NUMBER_SERIES.CREATE makes and FISCAL_YEAR.CREATE copies, and with the draft, POST and REVERSE commands of the other two; the conflict pairs of MANUAL_JOURNAL.POST take effect (R-SEC-02), and since step 13 a second person posts it by default (R-SEC-03). Step 12 (merged) adds lots (D-76): installation-wide lots of lot-tracked items with CREATE, UPDATE, BLOCK_LOT and RELEASE_LOT, a lot on the lines, entries and balances of INVENTORY_ADJUSTMENT and STOCK_STATUS_CHANGE and on their reversals, cost still per company and item (R-INV-05), the view `reporting.stock_by_lot` and invariant I-18. Step 13, release 13-1, adds access administration (D-78): the operator tool `Themis.Operator` with the bootstrap of an empty installation, SUSPEND and RESUME (503 for every other command) and the recovery of the access administrator; the shipped role ACCESS_ADMINISTRATOR and five owner roles for the master data domains; and the commands on users, roles and role assignments with the dated segregation of duties check (R-SEC-02, D-70). Recreate every development and test database for step 13. Release 13-2 adds four-eyes posting as a company setting per document type, on by default for adjustments and manual journals (R-SEC-03, D-62), the commands for conflict pairs and for the owner roles of the master data domains, and the audit trail query `GET /v1/kernel/audit-events`, in which personal data shows only to a holder of AUDIT.READ_PERSONAL_DATA (D-73). Release 13-3 ships two conflict pairs that keep AUDIT.READ_PERSONAL_DATA away from whoever gives out roles (D-78). Release 13-4 makes a change of a company's time zone run the conflict pair check again (R-SEC-02). Hardening release H-1 (D-80) makes the audit trail query answer for an event whose stored change it cannot read, compares a company's time zone without regard to letter case, names the field and the allowed values when an enumeration value is refused, keeps item fields off account lines in the database, and adds invariant I-19, which ties every inventory entry to its document line. Step 14, release 14-1 (D-80), adds the invariant check program `Themis.InvariantCheck`, which runs every query of `db/invariants` as its own read-only login role `themis_invariant` on one snapshot and stores the run with its findings, a refusal of FISCAL_PERIOD.CLOSE while the latest run has findings that count for the company or is too old (R-DOC-01), and the query `GET /v1/kernel/invariant-runs/latest`. An existing database runs `db/bootstrap/01-roles.sql` again before the migrator. Release 14-2 (D-80), tests and documentation only, adds the generated [`docs/acceptance-map.md`](docs/acceptance-map.md), which lists every rule, invariant and built scenario with the tests that carry its ID in their names or the reason it has none (RR-127), tests for the built scenarios that no single test walked before, and a tried backup and restore in [`docs/operations-notes.md`](docs/operations-notes.md). Milestone 3 (purchasing), release 1-1, adds the five empty projects of the first process module, Purchasing, with its database role `themis_purchasing` and schema `purchasing`, and makes the unit of work refuse a database role that the assembly of a command or query does not declare (RR-33). An existing database runs `db/bootstrap/01-roles.sql` again before the migrator. Release 1-2 lets a document type declare its own statuses and a module its own document types (C-17): the database refuses a status the type does not have. Its migration reads the whole of `kernel.document`. Release 1-3 adds the contract through which a module creates, changes and locks the kernel document behind its own document types (C-8), and checks the document types when the host starts: a host whose registry lacks one refuses to start, so Themis.Migrator runs first. It has no migration, and no process module uses the contract yet. Release 4-1 (step 4) adds files as attachments (D-89, R-ATT-01): a PDF, PNG, JPEG or TIFF is uploaded once, kept unchanged in the database with its checksum, and bound once as the certificate of a lot. Release 5-2 (step 5) adds the purchase order as a draft (D-90): PURCHASE_ORDER.CREATE, UPDATE, CANCEL and two reads, with the first tables, migration and permissions of a process module. An existing database needs `db/bootstrap/01-roles.sql` run again before the migrator if that was not done since release 1-1. Release 5-3 adds PURCHASE_ORDER.RELEASE and REOPEN and the cancelling of a released order: a release stores the net amount and the open quantity of each line and the supplier's, bill-to and ship-to addresses as they are then. It has no migration, and the migrator still runs before the host. Receipts are not built.

## Documents

The design lives in four documents; the code is built from them and never invents a rule. Snapshots in
[`docs/design/`](docs/design/): the Foundation Design (principles, rules, decision log), the Phase 0 Specification
(entities, state machines, posting profile, invariants), the Phase 1 Specification, part 1: purchasing, and the Build
Brief (stack, layout, database roles, current milestone). [`CLAUDE.md`](CLAUDE.md) carries the ground rules;
[`docs/development.md`](docs/development.md) explains how to run the stack and the tests.

## Pinned components

Versions are not repeated here, so this page cannot fall behind them (RR-69). Every NuGet package version is held in
one place, [`Directory.Packages.props`](Directory.Packages.props); the other components are pinned where the table
says.

| Component | Where pinned |
|---|---|
| .NET SDK (10.0.1xx band, D-06) | `global.json` |
| PostgreSQL (image `postgres`, D-04) | `compose.yaml`, `tests/Themis.Integration.Tests/PostgresFixture.cs` |
| Keycloak (image `quay.io/keycloak/keycloak`, D-12) | `compose.yaml`, `tests/Themis.Integration.Tests/Identity/KeycloakSmokeTests.cs` |
| Local tools: `dotnet-ef` (migrations) and `nuget-license` (licence scan, D-38) | `.config/dotnet-tools.json` |
| Every NuGet package below | `Directory.Packages.props` |

The packages, by purpose:

- Database: `Npgsql`, `Npgsql.EntityFrameworkCore.PostgreSQL`, `Microsoft.EntityFrameworkCore`,
  `Microsoft.EntityFrameworkCore.Relational` and `Microsoft.EntityFrameworkCore.Design` (migrations of the kernel data
  context, applied by Themis.Migrator only).
- API: `Microsoft.AspNetCore.OpenApi`, `Scalar.AspNetCore` (MIT; the API reference page in development) and
  `Microsoft.AspNetCore.Authentication.JwtBearer`.
- Telemetry: `OpenTelemetry.Extensions.Hosting`, `OpenTelemetry.Exporter.Console`,
  `OpenTelemetry.Exporter.OpenTelemetryProtocol`, `OpenTelemetry.Instrumentation.AspNetCore`,
  `OpenTelemetry.Instrumentation.Http` and `OpenTelemetry.Instrumentation.Runtime`.
- Tests: `xunit.v3` on the Microsoft.Testing.Platform runner, `Microsoft.AspNetCore.Mvc.Testing`,
  `Microsoft.AspNetCore.TestHost`, `TngTech.ArchUnitNET` (Apache-2.0), `Testcontainers.PostgreSql`,
  `Testcontainers.Keycloak` and `CsCheck` (Apache-2.0; property-based invariant tests).
- Analysis: `Microsoft.CodeAnalysis.BannedApiAnalyzers`.

An architecture test checks that every package this list names is in `Directory.Packages.props` (RR-69).

Every package version is held in `Directory.Packages.props` and the committed `packages.lock.json` files; CI
restores in locked mode. Dependabot updates the central file and the directly affected lock files only, so the
workflow `.github/workflows/dependabot-lock-files.yml` regenerates the rest on its pull requests and runs CI and the
DCO check again on the result (RR-134).

## Toolchain notes

- **Architecture tests use ArchUnitNET**, the alternative named in D-26. NetArchTest.Rules was rejected: last
  release May 2021, no licence expression on NuGet. Its maintained fork NetArchTest.eNhancedEdition was checked and
  rejected too: last release June 2025, against ArchUnitNET's August 2026 release under Apache-2.0.
- **Property-based invariant tests use CsCheck** (brief: FsCheck or CsCheck). CsCheck is C# native, Apache-2.0,
  shrinks to the smallest failing case and prints the seed to repeat a run; FsCheck would add an F# runtime dependency
  to a C# code base.

## Quick start

This sets up a development database with test data. To install Themis for yourself, from an empty machine to a first posting and a backup,
follow [`docs/installation.md`](docs/installation.md): a database with the test data cannot be turned into an installation.

```bash
docker compose up -d                        # or: podman compose up -d
dotnet tool restore
dotnet build
dotnet test
export THEMIS_MIGRATOR_CONNECTION="Host=localhost;Port=5432;Database=themis;Username=themis_migrator;Password=themis"
# Test data only. For an installation of your own, leave this out and follow docs/installation.md instead.
DOTNET_ENVIRONMENT=Development dotnet run --project src/Themis.Migrator -- --fixture milestone-1
dotnet run --project src/Themis.Host        # http://localhost:5080/health/ready, API reference at /scalar
```

The compose stack's Keycloak realm (`docker/keycloak/themis-realm.json`) has the API client `themis-api` and the
two test users `clerk` and `preparer` of the milestone 1 fixture; see docs/development.md, Identity, for a token.

## Contributing

Every commit is signed off under the Developer Certificate of Origin (`git commit -s`, D-36); a CI check enforces it
on pull requests. See [CONTRIBUTING.md](CONTRIBUTING.md).

## Licence

Apache License 2.0, see [LICENSE](LICENSE).
