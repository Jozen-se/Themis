# Process modules

Purchasing is the first process module (Phase 1, D-30). Its first document, the purchase order as a draft, came with milestone 3 step 5
(`docs/development.md`, Purchase orders). The test-only fixture module under
`tests/Fixtures/Themis.FixtureModule` proves the boundary rules as well.

A process module follows one five-project template under `src/Modules/<Name>/`, named `Themis.Modules.<Name>.<Layer>`:

| Project | Holds | May reference outside the module |
|---|---|---|
| `Contracts` | Commands, queries, DTOs, integration events. The only project other modules may reference; the only one with public types. | `Themis.Kernel.Primitives`, `Themis.Kernel.Contracts` |
| `Domain` | Aggregates, value objects, domain rules. No framework references. | the same |
| `Application` | Command and query handlers, orchestration, outbox writes. | the same, plus other modules' `Contracts` |
| `Infrastructure` | Its own data context, schema, role and migrations (D-26, D-41); external adapters. | the same |
| `Api` | Endpoint registration, thin. | the same |

Once `Themis.Host` references a new module, the architecture tests apply the boundary rules to it without a change. These tests
pin exact lists and need an edit for a new module: `ModuleBoundaryTests` (the modules) and `DatabaseRoleDeclarationTests` (the
modules' assemblies and the database roles each declares), and, for its role and schema, `PrivilegeMatrixTests`,
`DatabaseRoleModelTests` and the other database tests that list every role. A table with a `company_id` column also goes on the
list in `PolicyCatalogueTests`.

The module's `Contracts` project lists the module's document types, with their statuses and transitions, in one static list
(`PurchasingDocumentTypes.All`; `docs/development.md`, Documents). Register it in two places:
`ModuleDocumentTypes` in `Themis.Host` and `ModuleTypes` in `Themis.Migrator`, which writes the registry rows on every run. A module
needs no migration for its document types. Its handlers create, change and lock the kernel document behind each through `IModuleDocuments`
and write their own extension rows beside it (`docs/development.md`, Documents).

How a module adds (milestone 3 step 5, S5-5, S5-7, S5-17, D-90; Purchasing is the pattern):

- **A migration.** From the module's Infrastructure project: `dotnet ef migrations add <Name> --project src/Modules/<Name>/Themis.Modules.<Name>.Infrastructure`. The data context maps the
  kernel tables it refers to as stubs with `ExcludeFromMigrations`, so a foreign key to them is possible and the migration does not create them. The module's role needs no privilege on a kernel
  table for that. Write grants, policies and every other raw SQL as literal text (RR-39) and record the golden script. A module's first migration also names the module in `Modules` of
  `Themis.Migrator`, which applies it after the kernel's.
- **A table.** With `company_id`, a foreign key to its kernel row that includes the company, the seven row-level security statements and SELECT, INSERT, UPDATE for the module's role; the
  list in the module's `<Name>Privileges`, `PolicyCatalogueTests` and the clean-up lists of `PostgresFixture` and `ModuleDocumentsDatabase`. `PurchasingMigrationTests` compares the literal SQL with the helpers' form. The
  first migration also grants EXECUTE on `kernel.company_visible(uuid)` and `kernel.company_writable(uuid)`, which the policies call as the module's role.
- **A permission.** In the one `ModulePermissions` list of the Contracts project, with the module's own conflict pairs in ordinal order. Registered in `Themis.Host` and `Themis.Operator` and
  named in `ModulePermissionLists` of `Themis.Migrator`.
- **A classified field.** In the one `ModuleClassifiedFields` list of the Contracts project, registered in `Themis.Host` and named in `ModuleFields` of `Themis.Migrator`. The value goes through
  `StoreValuesAsync`, the module keeps the id, and the field never goes into the changes passed for the outbox event.

The module's `Contracts` assembly declares its database roles once, with `[assembly: DatabaseRoles("themis_kernel", ...)]`
(R-DB-01, RR-33; `docs/development.md`, Module role switching). The database side of a module (role, schema, grants) is
described in `db/bootstrap/01-roles.sql`.
