# Process modules

Purchasing is the first process module (Phase 1, D-30). Its five projects exist since milestone 3 step 1 and hold no command,
table or migration yet; its first document comes with step 5. The test-only fixture module under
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
(`PurchasingDocumentTypes.All`, empty until its first document; `docs/development.md`, Documents). Register it in two places:
`ModuleDocumentTypes` in `Themis.Host` and `ModuleTypes` in `Themis.Migrator`, which writes the registry rows on every run. A module
needs no migration for its document types. Its handlers create, change and lock the kernel document behind each through `IModuleDocuments`
and write their own extension rows beside it (`docs/development.md`, Documents).

The module's `Contracts` assembly declares its database roles once, with `[assembly: DatabaseRoles("themis_kernel", ...)]`
(R-DB-01, RR-33; `docs/development.md`, Module role switching). The database side of a module (role, schema, grants) is
described in `db/bootstrap/01-roles.sql`.
