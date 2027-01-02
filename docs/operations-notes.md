# Operations notes

What whoever runs a Themis installation needs to know before an upgrade, a restore or a backup, and to run the invariant check. This is not the
operations guide: a backup routine, monitoring and upgrades are still to be written. The order of a first installation is in [installation.md](installation.md). It says what the
software does today and what was tried, not how a production installation should be run. Written for hardening release H-1 (H1-8, D-80);
the invariant check was added with release 14-1, the backup and restore trial with release 14-2, large objects with the fixes of the second
retest.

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
| `20261229220427_DocumentTypeStatuses` | `kernel.document` |
| `20261230075105_ItemUnitAndReplenishment` | `kernel.item_company` |
| `20261230221747_AddressAndContact` | `kernel.site` |
| `20261231122819_PartyRole` | `kernel.item_company`, `kernel.address` |
| `20270101063416_DocumentContractPurchaseOrder` | `kernel.document`, `kernel.document_line`; also builds an index on `kernel.document` |
| `20270102164948_ModulePosting` | `kernel.inventory_entry`, `kernel.journal_line`; also builds an index on each |

The examples come from the server log of one Themis.Migrator run on an empty PostgreSQL 16 database with
`log_min_messages = debug1`, which names each index build and each table check. How long they take at a realistic size has
not been measured, but for two, on one development machine with the rows just written: the new checks of `20270101063416_DocumentContractPurchaseOrder` on one million document lines took about 170 ms, and the changes of
`20270102164948_ModulePosting` to one million inventory entries and two million journal lines about 1 second. **No document can be created, changed or posted from the
first statement of `ModulePosting` until it commits.** It locks six tables against reading and writing (ACCESS EXCLUSIVE), in this order: `kernel.document_type`, `kernel.posting_profile_rule`, `kernel.account`,
`kernel.document_link`, `kernel.inventory_entry` and `kernel.journal_line`; `kernel.party_role` can be read and not changed. It writes `posting_profile_rule` anew as a whole, which is a small table, and neither ledger table. Run Themis.Migrator with the host stopped, and time the upgrade on a copy of the database first. On a
new installation they all run on empty tables.

## Run the migrator before the new host

Since milestone 3, release 1-3, the host compares the document types it declares with the registry Themis.Migrator writes. When the registry
lacks one, the host does not start; the error names what is missing and says to run Themis.Migrator of the same version. When the database does not
answer at start, the host starts, logs a warning, and `/health/ready` answers 503 until the comparison has been made and agrees. So send
requests to a host only when `/health/ready` answers 200: a host that is not ready does not refuse them by itself. A host of the version before still
starts on a registry that has more.

## Run the bootstrap script again before the migrator

An upgrade that adds a database role or a schema needs `db/bootstrap/01-roles.sql` run again on the existing database, as a superuser, **before**
Themis.Migrator ([development.md](development.md#the-local-stack) has the command). It is safe to repeat and changes no table, row or
password. Milestone 3, release 1-1 adds the role `themis_purchasing`, which cannot log in and so has no password, and the empty schema
`purchasing`. The migrations of that release do not need them, so nothing reported a script that was not run. Since milestone 3, release 5-2 the
migrations of purchasing do: without the schema or the role Themis.Migrator ends with exit code 11, and its message names what is missing and the
script to run. The kernel's migrations of that run stay applied. Run the script, then Themis.Migrator again.

## Payment terms and exchange rates: give the owner roles their permissions

Milestone 3, release 2-1 adds payment terms and exchange rates with six permissions. No bootstrap script is needed before the migrator, and the
migration reads no existing table; it blocks changes to `kernel.currency` until it commits, so run it with the host stopped, as always.

An installation that was set up **before** that release must do one thing itself. Themis.Migrator adds the six permissions to the catalogue,
but the owner roles are written once, when the installation is bootstrapped, and are the installation's to change after that. So on an upgraded
installation nobody can use the new commands and reads until a user with the role ACCESS_ADMINISTRATOR adds the permissions:

| Role | Permissions to add |
|---|---|
| `PARTY_OWNER` | `PAYMENT_TERMS.CREATE`, `PAYMENT_TERMS.UPDATE`, `PAYMENT_TERMS.READ` |
| `CHART_OWNER` | `EXCHANGE_RATE.CREATE`, `EXCHANGE_RATE.UPDATE`, `EXCHANGE_RATE.READ` |

The command is ROLE.SET_PERMISSIONS (`POST /v1/kernel/roles/{id}/set-permissions`). It takes the **whole** list of the role's permissions, so read the
role first and send its present list with the three added; a list of only the three takes the others away. A role of the installation's own
works as well. A new installation has the permissions from the start.

## Item units: give the item owner role its permissions

Milestone 3, release 2-2 adds item units with three permissions, and four empty columns to `kernel.item_company`. No bootstrap script is needed
before the migrator. The migration blocks reads and writes of `kernel.item_company`, and changes to `kernel.item`, until it commits. It reads
`kernel.item_company` once for each of its four checks and once for an index; it changes no row. In a trial on a table of the same shape with
1,000,000 rows, the four checks took about 0.1 s each and the index 0.4 s. That was one run on one machine with synthetic rows, so time your own
copy as described above.

The migration stops, and changes nothing, when a row holds a `default_purchase_unit`. No command could store one before this release, so such a
row was changed directly in the database; find it with `SELECT id, item_id, default_purchase_unit FROM kernel.item_company WHERE default_purchase_unit IS NOT NULL`.

As with the payment terms above, an installation that was set up **before** the release must add the permissions to its role with ROLE.SET_PERMISSIONS,
which takes the **whole** list of the role's permissions:

| Role | Permissions to add |
|---|---|
| `ITEM_OWNER` | `ITEM_UNIT.CREATE`, `ITEM_UNIT.UPDATE`, `ITEM_UNIT.READ` |

A client that sends `ITEM_COMPANY.UPDATE` restates the whole row, so one that was written before this release clears the row's default purchase
unit, reorder point, reorder quantity, safety stock and lead time each time it is used. Update such a client before the values are entered.

## Addresses and contacts: permissions and what an erasure leaves

Milestone 3, release 3-1 adds addresses and contacts of a party with ten permissions, an empty column on `kernel.party` and the foreign key of
the address of a site. No bootstrap script is needed before the migrator. The migration blocks reads and writes of `kernel.party`, and changes
to `kernel.site`, until it commits; it reads `kernel.site` and changes no row. It stops, and changes nothing, when a site holds an
`address_id`. No command could store one before this release, so such a value was written directly in the database; find it with
`SELECT id, code, address_id FROM kernel.site WHERE address_id IS NOT NULL`.

As with the payment terms above, an installation that was set up **before** the release must add the permissions to its role with ROLE.SET_PERMISSIONS,
which takes the **whole** list of the role's permissions:

| Role | Permissions to add |
|---|---|
| `PARTY_OWNER` | `ADDRESS.CREATE`, `ADDRESS.UPDATE`, `ADDRESS.READ`, `CONTACT.CREATE`, `CONTACT.UPDATE`, `CONTACT.DEACTIVATE`, `CONTACT.REACTIVATE`, `CONTACT.READ` |

`ADDRESS.ANONYMISE` and `CONTACT.ANONYMISE` are in no owner role, in a new installation as well: both erase for good. Give them on purpose, in a role
of the installation's own, to whoever handles requests for erasure, together with `PARTY.ANONYMISE`.

A client that sends `SITE.UPDATE` restates the whole site, so one that was written before this release clears the site's address each time it is used.

What to know about the duplicate check and about erasures:

- **Two parties of one name in two places.** The check on the name now also compares the postal code of the Legal address. Two parties of the same
  name match when the codes are equal, or when either has no Legal address. A new party has none, so the second one of a name still needs
  `PARTY.OVERRIDE_DUPLICATE`, or is created under another name, given its address, and renamed.
- A postal code without a letter or a digit, such as `-`, counts as none, so the name alone decides.
- `ADDRESS.ANONYMISE` of a Legal address can leave the party with another postal code, or none. No check runs then, because a match must not
  stop an erasure; so two parties that match can remain until one of them is changed.
- An erased Legal address keeps its dates, so its period stays taken: another Legal address cannot start in it.
- `ADDRESS.ANONYMISE` needs an address with an end. An Inactive party takes no `ADDRESS.UPDATE`, so to end an open address of one, reactivate the
  party, set the end, erase the address, and deactivate the party again.
- The address of a site is not erased while the site names it. Change the site first.
- `PARTY.ANONYMISE` erases every address and contact of the party too, without asking for an end or an earlier deactivation. A contact that was still
  Active becomes Inactive, and its audit event says so.
- As with a party, the stored answer of an earlier request can hold the erased text until it expires, and a backup made before
  the erasure still holds it.

## Supplier roles: permissions, and what changes for parties, addresses and item rows

Milestone 3, release 3-2 adds the roles of a party in a company with seven permissions, and an empty column on `kernel.item_company` for the
preferred supplier. No bootstrap script is needed before the migrator. The migration blocks reads and writes of `kernel.item_company` and
`kernel.address`, and changes to `kernel.party`, `kernel.company`, `kernel.currency` and `kernel.payment_terms`, until it commits; it reads
`kernel.item_company` twice and `kernel.address` once and changes no row. In a trial on tables of the same shape with 1,000,000 rows each, the
index and the foreign key of `kernel.item_company` took 0.2 s and 0.1 s and the unique key of `kernel.address` 0.4 s. That was one run on one
machine with synthetic rows, so time your own copy as described above.

As with the payment terms above, an installation that was set up **before** the release must add the permissions to its role with ROLE.SET_PERMISSIONS,
which takes the **whole** list of the role's permissions:

| Role | Permissions to add |
|---|---|
| `PARTY_OWNER` | `PARTY_ROLE.CREATE`, `PARTY_ROLE.UPDATE`, `PARTY_ROLE.BLOCK`, `PARTY_ROLE.UNBLOCK`, `PARTY_ROLE.DEACTIVATE`, `PARTY_ROLE.REACTIVATE`, `PARTY_ROLE.READ` |

These permissions count per company, unlike those on the party itself. A user who has `PARTY_OWNER` in one company maintains the roles of that
company, and needs the role for the whole installation to maintain the party, its addresses and its contacts.

A client that sends `ITEM_COMPANY.UPDATE` restates the whole row, so one that was written before this release clears the row's preferred supplier each
time it is used. Update such a client before the values are entered.

What to know:

- `PARTY.DEACTIVATE` is refused while the party has an Active or Blocked role in any company. The answer names up to ten of them; deactivate the roles first.
- `PARTY_ROLE.DEACTIVATE` does not look for item rows that name the role as preferred supplier. Since release 5-4 it is refused while an open order names the role (below).
- A default address that ends, or loses its purpose, stays on the role. Nothing reads it for a supplier yet.
- `ADDRESS.ANONYMISE` is refused while a role names the address, an Inactive role too. Send `PARTY_ROLE.UPDATE` without the address first. An Inactive role
  takes no update, so reactivate it, change it and deactivate it again; that needs the party Active.
- `PARTY.ANONYMISE` erases the reasons given when the party's roles were blocked and their incoterm places, in every company. A role that
  held a place gets a new version; the other terms stay. The place is free text, so it is personal data for a sole trader: a client reads it with
  `PARTY_ROLE.READ`, and no event carries it.

## Attachments and lot certificates: permissions, body limit and storage

Milestone 3, release 4-1 adds files (attachments), the certificate of a lot and three permissions. No bootstrap script is needed before the
migrator. The migration blocks reads and writes of `kernel.lot`, and changes to `kernel.company`, until it commits; it gives every lot an empty
column, reads the table for an index and a foreign key, and changes no row.

As with the payment terms above, an installation that was set up **before** the release must add the permissions to its role with ROLE.SET_PERMISSIONS,
which takes the **whole** list of the role's permissions:

| Role | Permissions to add |
|---|---|
| `ITEM_OWNER` | `ATTACHMENT.CREATE`, `ATTACHMENT.READ`, `ATTACHMENT_CONTENT.READ` |

`ATTACHMENT.READ` shows the metadata, the file name included; `ATTACHMENT_CONTENT.READ` gives the file itself. A role can have the first without the second.

A client that sends `LOT.UPDATE` restates the whole lot, so one that was written before this release clears the lot's certificate each time it is used.
The file stays stored, and the lot can name it again. Update such a client before certificates are entered.

`LOT.CREATE` and `LOT.UPDATE` have one more member, which changes the fingerprint stored with an `Idempotency-Key`. A client that sent one of them before the
upgrade and repeats it with the same key after it gets 422 under R-API-04 instead of the stored answer, and nothing is written. First read whether the lot has the
change; if it does not, send the command again with a new key.

**Body limit.** `POST /v1/kernel/attachments` accepts a request body of at most 33,554,432 bytes (32 MiB); every other route keeps the server's own limit of
30,000,000 bytes. A reverse proxy in front of the host needs a limit of at least 32 MiB for this one route, and can have a much lower one for all
others. A body above the limit is answered with 400 `request_body_too_large`. A client that sends the whole body before it reads the answer gets it
while the body it declares is at most 64 MiB and arrives within a few seconds; otherwise the server closes the connection, and the
client may see a broken connection instead of the answer.

The size of the file itself is limited by the setting `attachment.max_size_mb`. A file above it is answered with 400 `content_too_large`, and that answer
is stored with the request's `Idempotency-Key`. After the setting is raised, the client sends the file again with a **new** key.

**Storage.** The files are in the database, in `kernel.attachment_content`. The database, its write-ahead log, its backups and any replica grow
with every file, and no setting or command limits the total or removes a file. Watch the size:

```sql
SELECT count(*) AS files, pg_size_pretty(pg_total_relation_size('kernel.attachment_content')) AS stored FROM kernel.attachment_content;
```

**Statement logs.** PostgreSQL settings that write the parameters of statements to the log, such as `log_statement = 'all'` or a `log_min_duration_statement`
that an upload passes, write the bytes of the file there too, unless `log_parameter_max_length` limits them. Set that limit before you use them.

What to know:

- The first bytes of a file are compared with its media type, and nothing else. Themis does **not** scan a file for malware. The file is sent as a
  download, never shown in the browser by the server, but whoever opens it needs a scanner of their own.
- A file can be neither changed nor deleted, also by `PARTY.ANONYMISE`. Do not upload a file that holds personal data: the classification `PersonalData` is
  refused, but Themis cannot see what a file holds.
- A file that was uploaded and never named by a lot stays stored. `SELECT id, created_at FROM kernel.attachment WHERE owner_id IS NULL` lists them.
- An answer 500 on `GET /v1/kernel/attachments/{id}/content`, with a log line that names R-ATT-01, means that the stored file is missing or no longer has the
  checksum from its upload. Restore the database from a backup and compare.

## Purchase orders: bootstrap script, permissions, number series, and what an update empties

Milestone 3, release 5-2 adds the purchase order as a draft, with the first two tables of the schema `purchasing`. The migration changes no existing row. It
takes a lock on `kernel.document`, `kernel.document_line`, `kernel.payment_terms` and `kernel.address` that holds off changes to them until it
commits, so run it with the host stopped, as always.

What an installation does itself, in this order:

1. Run `db/bootstrap/01-roles.sql` again if it was not run since release 1-1 (above), then Themis.Migrator.
2. Give a role the permissions `PURCHASE_ORDER.CREATE`, `PURCHASE_ORDER.UPDATE`, `PURCHASE_ORDER.CANCEL` and `PURCHASE_ORDER.READ` with ROLE.SET_PERMISSIONS, which takes the **whole** list of
   the role's permissions. No shipped role holds them, on a new installation either. They count per company.
3. Create a number series for the document type `PURCHASE_ORDER` in each company that orders, with NUMBER_SERIES.CREATE. Without one PURCHASE_ORDER.CREATE is refused with `number_series_missing`.

What to know:

- **PURCHASE_ORDER.UPDATE replaces the whole draft.** A member the request leaves out becomes empty: the payment terms, the incoterm, its place, the supplier's address, the requested
  date and the reference. Only CREATE copies terms from the supplier role. A client therefore reads the order first and sends everything back, the changed members included.
- The Incoterm place is free text and counts as personal data. A client reads it with `PURCHASE_ORDER.READ`; no event carries it. PARTY.ANONYMISE erases it (release 5-4, below).
- An order cannot be received or invoiced yet. A draft can be changed, released or cancelled, a released one reopened or cancelled (below), and a cancelled one stays as it is.
- An open order holds off the deactivation of what it names (release 5-4, below). PARTY_ROLE.BLOCK is not refused.

### Releasing and reopening an order (release 5-3)

There is no migration. Run Themis.Migrator before the new host all the same: it adds the status Released, its transitions and two permissions, and a host that finds them missing refuses to
start. Then give a role `PURCHASE_ORDER.RELEASE` and `PURCHASE_ORDER.REOPEN` with ROLE.SET_PERMISSIONS, which takes the **whole** list. No shipped role holds them.

What to know:

- **RELEASE needs more than a draft does**: an Active supplier role, a header warehouse, a price on every line (zero is allowed), items that are Stocked, Active and allowed for purchase, Active warehouses, and an
  address of the supplier that is valid on the order date: the one the order names, or its Legal one. The answer names the first thing that is missing, with the line number for a line.
- `line_base_quantity_stale` means that the contents of a pack unit changed after the draft was written. Send the draft again with PURCHASE_ORDER.UPDATE, which calculates the quantity, and release it.
- To correct a released order, reopen it, update it and release it again. The reopened draft shows the amounts and addresses of its last release until the next one replaces them.
- A released order holds the supplier's and the company's names and addresses as they were. PARTY.ANONYMISE erases the supplier's (release 5-4, below).
- Whoever may release an order sees these addresses in the answer, also without `PURCHASE_ORDER.READ`. The stored answer keeps them until it expires, 7 days unless the setting `idempotency.retention_days` says otherwise.

### Deactivating and erasing what orders name (release 5-4)

There is no migration, no new permission and no new setting. What changes is that commands which succeeded before can now be refused.

- **`open_documents` (422).** COMPANY.DEACTIVATE, WAREHOUSE.DEACTIVATE, ITEM_COMPANY.DEACTIVATE and PARTY_ROLE.DEACTIVATE are refused while a draft or released order names the row, and so is an ITEM.UPDATE that changes the item's type
  or base unit while a released order has the item. The answer names up to ten documents and the full count. Cancel those orders, or take the line off a draft, and send the command again. To stop new orders meanwhile, block the row.
- **`retention_period_open` (422).** PARTY.ANONYMISE is refused while a document of the party must be kept: one that was released or posted, a cancelled or reopened one too. The answer names up to ten, latest first, each with the last day it is kept.
  Nothing is erased. Send the command again after the latest of those days; there is no way around it in the system. A request for erasure meanwhile is a matter for whoever answers for personal data in the company.
- The period is the setting `document.retention_years` of each company, 7 unless set: full calendar years after the calendar year in which the fiscal year ended. A lower value makes documents erasable earlier, so change it only when the law that
  applies to the company allows it.
- **Both answers can name other companies.** ITEM.UPDATE and PARTY.ANONYMISE reach across the installation, so a refusal shows company codes and document numbers of companies in which the caller may hold no permission. Give these two permissions with that
  in mind.
- PARTY.ANONYMISE erases the supplier's name and address and the Incoterm place on every order of the party, in every company. The company's own bill-to and ship-to addresses, numbers, dates, items, quantities and prices stay. The audit event of the party says how many
  documents were reached (`documentsErased`). ADDRESS.ANONYMISE and CONTACT.ANONYMISE do not change an order.
- **A stored answer can outlive the erasure.** The answer of an earlier command on an order holds the texts until it expires: 7 days unless the setting `idempotency.retention_days` says otherwise (1 to 90). A backup made before the erasure holds them too.
- An order that became open before this release beside a role, warehouse or item row that is Inactive now stays as it is. Its RELEASE is refused; reactivate the row or change or cancel the order.
- When the supplier of such an order is anonymised, its erased Incoterm place can be neither replaced nor removed: PURCHASE_ORDER.UPDATE with a new place answers 422 `party_anonymised`. Cancel the order.

## Goods receipts: map two account roles before release 6-4

Milestone 3, release 6-1 prepares the posting of goods receipts. It adds no command and no permission, and no role needs a change. It adds two account roles of the posting profile:

| Role | Account | Used for |
|---|---|---|
| `GOODS_RECEIVED_NOT_INVOICED` | a control account, usually a liability | what was received and not yet invoiced |
| `RECEIPT_REVERSAL_DIFFERENCE` | an account that is no control account | the difference between what a receipt cost and what its reversal takes out |

**Map both after this release and before release 6-4**, with POSTING_PROFILE_RULE.CREATE, for every item posting group that an Active Stocked item uses, from the first day of the earliest fiscal period that is not Closed. A
rule without an item posting group maps every group. From release 6-4 on both roles count: a company that lacks a rule is then refused where the posting profile is checked, for example at ITEM.CREATE and FISCAL_PERIOD.SOFT_CLOSE (422
`posting_profile_incomplete`).

Themis.Migrator prints at the end of every run what is missing, and stops nothing:

```
Posting profile: 1 gap(s) for the goods receipt roles, which postings of goods receipts will need (D-71). Nothing is stopped.
Posting profile: company SE01, role GOODS_RECEIVED_NOT_INVOICED, item group TRADE_GOODS, from 2026-01-01 (open-ended).
```

When nothing is missing it prints one line that says so. The invariant check has one more query, I-20, which ties the accrual to the receipts; it finds nothing before the first receipt is posted.

**What the reversal of a receipt does to stock and accounts** (release 6-2; no installation can reverse a receipt before release 6-5). It adds no command, permission, setting or migration.

- The accrual of the receipt is taken back exactly. The stock gives back the receipt's cost if it still has that much value. Whatever it cannot give, or gives more because it is emptied, is booked on the account of `RECEIPT_REVERSAL_DIFFERENCE`.
- When the stock has less value than the receipt cost, the pieces that stay have the value 0. The next receipt or an adjustment gives them a cost again.
- The difference account is needed only when there is a difference. It must then have a rule on the reversal's date (422 `posting_rule_missing`) and be Active (422 `posting_rule_account_not_active`). The accounts of the receipt itself may be Blocked.
- After a reversal with a difference, the rule of that account cannot be ended or changed on or before the reversal's date (422 `posting_rule_used_after_date`).
- The reversal of a receipt with a line of cost 0 is refused (422 `reversal_without_original_accounts`) when that line would take stock value with it. Correct the stock with an inventory adjustment.
- The invariant checks I-08 and I-19 have new parts for receipts. They find nothing before the first receipt is posted.

## A time zone stored in another letter case

Since fix release TZ-1 (D-87) a time zone name is accepted only in its official IANA spelling, such as `Europe/Stockholm`. Before it, a name in
another letter case, such as `europe/stockholm`, could be stored when the server had already seen the official spelling. After a restart the
server cannot read such a name, and commands and reads for that company answer 500 until it happens to look the official spelling
up. The release changes no stored row. As a superuser, look for such names after the upgrade:

```sql
SELECT 'company' AS kind, code, time_zone FROM kernel.company WHERE time_zone NOT IN (SELECT name FROM pg_timezone_names)
UNION ALL
SELECT 'site', code, time_zone FROM kernel.site WHERE time_zone NOT IN (SELECT name FROM pg_timezone_names);
```

The query compares with the names PostgreSQL knows, and those can differ from the names the host knows: the image `postgres:19` lacks some older names,
such as `Asia/Calcutta`. A row in the result is therefore one to look at, not always one to repair.

- **Company:** send COMPANY.UPDATE with the company's present values and the official spelling. This works after the first posting too, because the
  same zone in another letter case is not a change of zone (R-MD-06), and it leaves an audit event. When several
  companies are stored this way, the update of one can answer 500 because the server reads another of them first. Send the update for
  each company, then repeat those that answered 500: in a trial with three companies the second round succeeded. Do not restart the
  server between the rounds, because each update, also one that answers 500, makes the running server look one official spelling up.
  Read the present values with SQL first, since reading the company through the API can answer 500 as well. The operator tool's
  `grant-access-administrator` is a new process each time and fails for such a company until its name is corrected.
- **Site:** send SITE.UPDATE with the official spelling. No command reads the time zone of a site today, so nothing fails until then.

## Which database roles a request may use

Each command and query may switch only to the database roles its part of the software declares (RR-33; the lists for commands are in
[commands.md](commands.md#database-roles)). One that asks for another is a defect in the software: it answers 500, stores nothing, and the
log has an error line with `asked for the database role`, the command or query and the role. Report it; nothing in the database needs repair.
If the code hides the refusal and then fails with another error, the log usually shows only that other error. One kind is different: a
violation of a unique constraint that the pipeline answers with a rejection. The refusal is then raised again, and the log names the role.

This covers everything that goes through the command and query pipeline: the HTTP routes and the commands of `Themis.Operator`. It does
not cover what works on the database without a command or query:

- the outbox relay and the purge of expired idempotency records, two background services of the host that use the kernel's role;
- `Themis.Migrator`, with its seeders, which connects as `themis_migrator`;
- `Themis.InvariantCheck`, which connects as `themis_invariant`;
- the readiness check of the host, which sends `SELECT 1` as `themis_app`.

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

## Large objects are closed in the Themis database only

PostgreSQL lets every role store large objects, in a system table that no grant of Themis covers. Themis uses none, so
`db/bootstrap/01-roles.sql` takes the functions away from everyone but a superuser. This holds for the Themis database only: another database on
the same server is yours to close.

A database whose bootstrap script ran before this was added (F2-6) keeps the functions open until the script is run again as a superuser
([development.md](development.md#the-local-stack) has the command). It changes no table, row or password. It does not remove large
objects that exist already; `SELECT count(*) FROM pg_largeobject_metadata` shows whether there are any.

## pg_dump fails as themis_migrator

Row-level security is enabled and forced on every table with a `company_id` column (D-79), and forced policies bind the
owner of the tables too. `pg_dump` refuses to read a table through a policy, so as `themis_migrator` it stops, exit code 1,
with an error such as `query would be affected by row-level security policy for table "document"` (which table it names can
differ). Take the dump as a superuser, to whom no policy applies (RR-27), and check the exit code of every backup: a
dump that stopped leaves an incomplete file behind.

## Backup and restore: what was tried

Row-level security does not stop a full backup or its restore, as long as the superuser takes the dump. This was tried once, by hand, on
2026-12-28 with PostgreSQL 16.16 and its own `pg_dump` and `pg_restore`: a test database with two companies, stock, journals, reversals,
settings, users and an anonymised party (1,628 rows in 45 tables), restored into a new, empty PostgreSQL 16 server.

Stop the host first; suspending is not enough (see above). Then:

```bash
# On the old server, as a superuser. Keep the file only if the exit code is 0. pg_dump must be of the server's version or newer.
pg_dump -Fc -f themis.dump <database>

# On the new server, as a superuser: an empty database, then the roles, then the data.
createdb <database>
psql -d <database> -v ON_ERROR_STOP=1 -f db/bootstrap/01-roles.sql
pg_restore --clean --if-exists --exit-on-error -d <database> themis.dump
```

An older `pg_dump` refuses a newer server with exit code 1 and leaves an empty file. For the compose stack, use the one in the container:

```bash
docker compose exec -T postgres pg_dump -U postgres -Fc themis > themis.dump
```

`--clean --if-exists` is needed because the bootstrap script has already made the schemas; here it removes only those empty schemas and the
extension. **It drops what is there, so use it only on a database you have just created.** Set the passwords of the four login roles as for a
new installation ([development.md](development.md#a-database-without-the-compose-stack)): a dump of one database holds neither roles nor passwords. The file holds everything the database
holds, personal data included, so protect it as you protect the database.

What was compared between the two databases, and found equal:

- the number of rows and a hash of the content of every table of the schema `kernel`;
- the schema as `pg_dump --schema-only` writes it, and from the catalogues the owners, grants, row-level security flags, policies, triggers,
  functions and constraints. The text of some CHECK constraints and policies differs in how PostgreSQL writes a list of allowed values
  (the casts), not in the values;
- as `themis_app` with the kernel's role, the rows visible in journal, stock and document tables without a company, for each company and for the
  installation; and that the database still refuses a change of a journal entry by the superuser and of an audit event by the owner role.

On the restored database Themis.InvariantCheck ended with exit code 0 and Themis.Migrator found nothing to apply.

What fails, and how it shows:

| Tried | Result |
|---|---|
| Dump as `themis_migrator` | Exit code 1, as described above. The file it leaves can be listed, but restoring it stops with `could not read from input file: end of file` |
| Restore on a server without the roles | Exit code 1, `role "themis_migrator" does not exist` |
| Restore after the bootstrap script without `--clean --if-exists` | Exit code 1, `schema "kernel" already exists` |
| Restore into an empty database on a server that has the roles, without the bootstrap script | Exit code 0 and equal content, **but every login role of the server may connect to the database**. The dump does not carry the rights on the database itself; running the bootstrap script afterwards sets them |

What was not tried: a database of realistic size and the time it takes, PostgreSQL 19 (which CI uses) or a restore into another version, a dump while
the host is running, physical backups and point-in-time recovery, a restore over an existing database, encryption, and starting the host on
the restored database. No test repeats the trial. Try your own backup by restoring it, and compare, before you rely on it.

## The invariant check

`Themis.InvariantCheck` reads the whole database and reports rows that break one of the invariants of the
[Specification](design/themis-phase-0-specification.md) which a query can check, such as a journal entry that does not sum
to 0 or stock that differs from its entries (D-80; the list is in [db/invariants](../db/invariants/README.md)). Nothing in Themis starts it: run it from
a scheduler of your own, daily for example, and let the scheduler alert on every exit code but 0.

```bash
export ConnectionStrings__InvariantCheck="Host=<server>;Port=5432;Database=<database>;Username=themis_invariant;Password=<from your secret store>"
dotnet Themis.InvariantCheck.dll
```

`dotnet publish src/Themis.InvariantCheck -c Release -o <folder>` makes the program; run it from that folder. The host is made the same
way: [installation.md](installation.md#14-on-a-server-of-your-own) has the settings and the port it needs on a server.

| Exit code | Meaning | What to do |
|---|---|---|
| 0 | The run is stored and found nothing | Nothing; what that says is below |
| 1 | The run is stored and has findings | See below |
| 2 | The check could not run or could not store its result, or another run was in progress. Nothing is stored, and standard error says why and lists what it had found until then. One exception: when the connection is lost while the result is being committed, the run may be stored or not, and standard error says that | Remove the cause and run it again |

The program writes one line per finding, with the invariant, the number of rows and the company, to standard output. If that
fails after the result is stored, on a full log disk for example, the exit code is still 0 or 1. The
stored run, with up to 20 rows per finding, is read with `GET /v1/kernel/invariant-runs/latest`, for which the caller needs
INVARIANT_RUN.READ (shipped with the role ACCESS_ADMINISTRATOR). **That permission is installation-wide wherever it is
assigned**, as SETTING.SET is (R-SEC-01, RR-52): a holder in any one company can read the findings of every company, with their
sample rows. Access reviews should treat it so.

**A clean run means that the twelve invariants the program queries hold** in what it read: I-01 to I-04, I-06, I-08, I-09 and I-15 to I-19.
It is not a proof that every ledger row matches the document it came from. Rows that were changed past the application so that
these twelve still hold are not found.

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
- **It needs a direct connection to the database.** The lock that keeps two runs apart belongs to the database session. Behind a connection
  pooler that switches sessions between transactions (transaction pooling), the lock can stay behind in a session the program no longer uses, so
  that later runs are refused, or two runs can go on at the same time. Connect to PostgreSQL itself.
- **Two clocks.** The age of a run is the host's clock minus the time the database wrote. If the two differ, the limit is off by as much.
  FISCAL_PERIOD.CLOSE disregards a run that finished more than five minutes after the host's time, such as one stored while the database's
  clock was wrong, and decides on the latest run that counts. When every stored run lies that far ahead it is refused with
  `invariant_check_stale`, also when the age setting is 0. The way out is to correct the clock and run the check again. Until the host's time
  has passed it, `GET /v1/kernel/invariant-runs/latest` still shows the run in the future, not the one CLOSE decides on.
  **Such a run is disregarded only until its date has come.** From then on it counts as the latest run until a newer one is stored, and hides
  what a run in between found. So after correcting a clock, run the check again once that date has passed, or CLOSE can pass on the old result.
- **The results are not tamper-proof.** The application and `themis_invariant` cannot change or delete a stored run; the owner role
  `themis_migrator` can, and no trigger stops it, unlike for the ledgers.
- **Results are kept.** Nothing removes old runs. A clean run is one small row.
- **It runs while the installation is suspended** as well.
- **Use the program of the same release as the database.** The program does not check this.
