# Operations notes

What whoever runs a Themis installation needs to know before an upgrade, a restore or a backup, and to run the invariant check. This is not the
operations guide: installation, backup and restore, monitoring and upgrades are still to be written. It says what the
software does today, not how a production installation should be run. Written for hardening release H-1 (H1-8, D-80); the invariant check was added with release 14-1.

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

## The invariant check

`Themis.InvariantCheck` reads the whole database and reports rows that break one of the invariants of the
[Specification](design/themis-phase-0-specification.md) which a query can check, such as a journal entry that does not sum
to 0 or stock that differs from its entries (D-80; the list is in [db/invariants](../db/invariants/README.md)). Nothing in Themis starts it: run it from
a scheduler of your own, daily for example, and let the scheduler alert on every exit code but 0.

```bash
export ConnectionStrings__InvariantCheck="Host=<server>;Port=5432;Database=<database>;Username=themis_invariant;Password=<from your secret store>"
dotnet Themis.InvariantCheck.dll
```

| Exit code | Meaning | What to do |
|---|---|---|
| 0 | The run is stored and found nothing | Nothing |
| 1 | The run is stored and has findings | See below |
| 2 | The check could not run or could not store its result, or another run was in progress. Nothing is stored, and standard error says why and lists what it had found until then. One exception: when the connection is lost while the result is being committed, the run may be stored or not, and standard error says that | Remove the cause and run it again |

The program writes one line per finding, with the invariant, the number of rows and the company, to standard output. If that
fails after the result is stored, on a full log disk for example, the exit code is still 0 or 1. The
stored run, with up to 20 rows per finding, is read with `GET /v1/kernel/invariant-runs/latest`, for which the caller needs
INVARIANT_RUN.READ (shipped with the role ACCESS_ADMINISTRATOR). **That permission is installation-wide wherever it is
assigned**, as SETTING.SET is (R-SEC-01, RR-52): a holder in any one company can read the findings of every company, with their
sample rows. Access reviews should treat it so.

**A finding means that stored data contradicts itself.** The commands and the database should make that impossible, so treat it as a defect
or as a change made past the application, find the cause first and keep the rows. Correct by reversal and a new posting (R-LED-01),
never by changing a ledger row. A finding clears only when a later run no longer finds it, so run the check again after the
correction. A finding that no command can correct needs a fix from whoever maintains the software.

**It decides whether a period can be closed.** FISCAL_PERIOD.CLOSE is refused with `invariant_check_failed` while the latest run
has a finding of that company, or one that belongs to no company. Otherwise it is refused with `invariant_check_stale` when that
run finished longer ago than the setting `fiscal_period.invariant_check_max_age_hours` allows (36 hours by default, 0 to 8,760,
for the whole installation; 0 switches the age rule off, not the other one). An installation on which the check has never run is
not refused, so close periods only once the check is scheduled.

What to know before you schedule it:

- **An existing database gets the role first.** Run `db/bootstrap/01-roles.sql` again as a superuser before Themis.Migrator, and
  give `themis_invariant` a password of its own. Without the role the migrator stops with exit code 8 and `PostgreSQL error 42704: role
  "themis_invariant" does not exist`. The migrations before that one stay applied; run the script and then the migrator again.
- **The credential** belongs to `themis_invariant` alone. The role reads the ledgers, documents and stock of every company and can
  write only its own results, but whoever holds the password can store a false clean run. Keep it out of the host's configuration.
- **A long run holds back vacuum.** All queries share one snapshot, so while they run PostgreSQL cannot remove row versions that
  have died since the start, in any table. Run it at a quiet time. `InvariantCheck__StatementTimeoutSeconds` limits each query, not the run
  (1 to 86,400, 1,800 when it is not set); a query that reaches it gives exit code 2.
- **One run at a time.** A run that starts while another is in progress in the same database ends with exit code 2. If a run was
  cut off from the database, the server can take some time to notice, and new runs are refused until then.
- **Two clocks.** The age of a run is the host's clock minus the time the database wrote. If the two differ, the limit is off by as much.
- **The results are not tamper-proof.** The application and `themis_invariant` cannot change or delete a stored run; the owner role
  `themis_migrator` can, and no trigger stops it, unlike for the ledgers.
- **Results are kept.** Nothing removes old runs. A clean run is one small row.
- **It runs while the installation is suspended** as well.
- **Use the program of the same release as the database.** The program does not check this.
