# Operations notes

Four facts that whoever runs a Themis installation needs to know before an upgrade, a restore or a backup. This is not the
operations guide: installation, backup and restore, monitoring and upgrades are still to be written. It says what the
software does today, not how a production installation should be run. Written for hardening release H-1 (H1-8, D-80).

## A migration can block a large ledger while it runs

Each migration runs in one transaction and keeps its locks until it commits. A migration that adds a check, an index or
another validated constraint to a ledger, document or audit table reads that whole table. These tables grow with use, so
on a database with a long history that takes time. An index build alone blocks the writes to the table; adding a check, or
dropping an index first, blocks the reads as well.

Known examples, for a database that is upgraded from before them. This is not a complete list: any migration, also a later
one, can do the same.

| Migration | Reads the whole of |
|---|---|
| `20261223030023_ReversalFieldsAndUniqueLinks` | `kernel.journal_entry`, `kernel.inventory_entry`, `kernel.document` |
| `20261223151801_StockStatusChangeDocument` | `kernel.document_line` |
| `20261223221544_ManualJournalDocument` | `kernel.document_line` |
| `20261224015702_LotsAndStockByLot` | `kernel.inventory_entry`, `kernel.document_line` |
| `20261224122347_FiniteDatesAndStockValueShares` | `kernel.journal_entry`, `kernel.inventory_entry`, `kernel.document` |
| `20261225223927_ConflictPairsDomainsAndAuditQuery` | `kernel.audit_event` |
| `20261226222035_AccountLineItemFields` | `kernel.document_line` |

The examples come from the server log of one Themis.Migrator run on an empty PostgreSQL 16 database with
`log_min_messages = debug1`, which names each index build and each table check. How long they take at a realistic size has
not been measured. Run Themis.Migrator with the host stopped, and time the upgrade on a copy of the database first. On a
new installation they all run on empty tables.

## Suspending an installation does not wait for commands in flight

`Themis.Operator suspend` (INSTALLATION.SUSPEND) refuses every command that starts after it with 503
`installation_suspended`. A command that started before it goes on, and can commit after the tool has returned. Queries keep
working. Suspending is therefore not enough before a backup or a restore: stop the host as well.

## The operator's recovery path needs access to the database

When nobody can assign roles any more, `Themis.Operator grant-access-administrator` (ROLE_ASSIGNMENT.RECOVER) gives an
existing Active user the role ACCESS_ADMINISTRATOR in a company. It has no HTTP route. It runs where it can reach PostgreSQL
and connects as `themis_app` with the host's connection string, so:

- somebody must still hold that connection string and have access to a machine that reaches the database, also when the
  person who set the installation up has left;
- that access is the only control on who may run it. The run is audited with the operator name and the reason it was given,
  and nothing checks either of them.

The tool and its exit codes: [development.md](development.md), The operator tool.

## pg_dump fails as themis_migrator

Row-level security is enabled and forced on every table with a `company_id` column (D-79), and forced policies bind the
owner of the tables too. `pg_dump` refuses to read a table through a policy, so as `themis_migrator` it stops, exit code 1,
with an error such as `query would be affected by row-level security policy for table "document"` (which table it names can
differ). Take the dump as a superuser, to whom no policy applies (RR-27), and check the exit code of every backup: a
dump that stopped leaves an incomplete file behind.
