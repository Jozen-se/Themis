# Operations notes

Four facts that whoever runs a Themis installation needs to know before an upgrade, a restore or a backup. This is not the
operations guide: installation, backup and restore, monitoring and upgrades are still to be written. It says what the
software does today, not how a production installation should be run. Written for hardening release H-1 (H1-8, D-80).

## Two migrations block a large ledger while they run

Each migration runs in one transaction and keeps its locks until it commits. Two of them read a whole table that grows
with every posting, so on a database with a long history they take time, and nobody can use the table meanwhile:

| Migration | What it does | Blocked until it commits |
|---|---|---|
| `20261223030023_ReversalFieldsAndUniqueLinks` | Builds the unique indexes `ux_journal_entry_reversal_of` and `ux_inventory_entry_reversal_of` | Writes and reads of `kernel.journal_entry` and `kernel.inventory_entry` (it drops the older indexes on them first), and of `kernel.document` |
| `20261226222035_AccountLineItemFields` | Checks every row of `kernel.document_line` against `ck_document_line_account_line_item_fields` | Writes and reads of `kernel.document_line` |

An index build alone would block only the writes. Run Themis.Migrator with the host stopped, and time it on a copy of the
database first: how long the two take at a realistic size has not been measured. On a new installation both run on empty
tables.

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
