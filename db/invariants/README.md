# Invariant queries

One SQL file per checkable invariant of the Phase 0 Specification, named by its ID (`I-01.sql`, ...). Each query
returns the violating rows; an empty result means the invariant holds. The first column is `company_id` (uuid), the
company the row belongs to, null for a row of no company (P14-2). The queries take no parameters, read every company and
run as `themis_invariant`, a login role that may read what they read and nothing else (D-80, RR-88): a query that reads a
new table needs a grant and, on a table with a company, a policy for that role in the same pull request. No column may
hold personal data, because the rows are stored and shown (P14-8). They are written once (Build Brief, step 11) and read in two places:

- the tests: `tests/Themis.Integration.Tests/Invariants` runs every query after every command of the property-based
  runs and plants a violation of every part a constraint does not already refuse, to prove that the query reports it (the planted rows are read in the same transaction, as the table owner);
- `Themis.InvariantCheck` (milestone 2 step 14), which runs the same files against an installation and stores what they
  return (docs/operations-notes.md, The invariant check).

| File | Invariant | Where the database already refuses the violation |
|---|---|---|
| `I-01.sql` | Every journal entry sums to 0 (R-LED-02) | |
| `I-02.sql` | No zero journal line or zero-quantity inventory entry; transaction and company amounts share a sign | `ck_journal_line_amount`, `ck_journal_line_txn_sign`, `ck_inventory_entry_quantity` |
| `I-03.sql` | Stock balance = sum of the entries per key, never below 0 (R-INV-01, R-INV-03, D-09) | `ck_stock_balance_on_hand` for the negative part (RR-47) |
| `I-04.sql` | Item cost state = sums of the entries per company and item; value 0 at quantity 0 (R-INV-05, R-INV-07) | `ck_item_cost_state_value` for the zero-value part |
| `I-06.sql` | INVENTORY-role balance = sum of the entry costs, per company, at every posting date (R-INV-06, R-ACC-01) | |
| `I-08.sql` | A costed entry links to a journal entry; a Posted or Reversed document has one original journal entry exactly when an original line has a cost, a Reversed one has one reversing journal entry exactly when a reversing line has a cost (for a type that declares the movement type Receipt: when an original line has one, D-91), and a Posted one has no reversing entry; a document of a type that posts to the general ledger only (MANUAL_JOURNAL) has one original journal entry once Posted and one reversing one once Reversed (R-INV-06, R-LED-05, D-74, D-75) | `ck_inventory_entry_journal_entry` for the entry part |
| `I-09.sql` | Gapless series have no gaps or duplicates (R-DOC-04, R-DOC-07); JOURNAL_ENTRY series and, since milestone 2 step 11, MANUAL_JOURNAL series with the numbers of the posted documents; a number not 1 to 18 digits after its prefix, or taken by no gapless series of its type, company and fiscal year, is reported (RR-77) | `ux_journal_entry_company_number` and `ux_document_company_type_number` for duplicates |
| `I-15.sql` | The reported warehouse values sum to the item cost state and the INVENTORY balance, none negative, none without stock (D-54) | `ck_stock_balance_on_hand` and `ck_item_cost_state_value` make a negative value impossible; the sum and the no-stock parts hold by the view's definition |
| `I-16.sql` | A reversing entry names an original entry of the same company and document, and its document is Reversed; a reversing inventory entry also has the line, item, warehouse, lot and stock status of the entry it names and the opposite quantity; costs are not compared (R-LED-01, D-74, D-76, P9-6) | `fk_journal_entry_reversal_of` and `fk_inventory_entry_reversal_of` make the named entry exist; every part is checked here |
| `I-17.sql` | No journal line without an account role is on a control account (R-ACC-01, D-75) | |
| `I-18.sql` | An inventory entry or stock balance of a lot-tracked item names a lot, and one of another item names none (R-INV-01, D-76) | `fk_inventory_entry_lot_item` and `fk_stock_balance_lot_item` make a named lot one of the row's own item, so that part of I-18 has no query |
| `I-19.sql` | An inventory entry names the item, warehouse and lot of its document line; a Cancelled line has no entries; only a stock status change's line has a to-status; each line of a Posted or Reversed stock status change that is not Cancelled has exactly two entries that are not reversing ones, one out of its stock status and one into its to-status, each with its base quantity; each line that is not Cancelled of a Posted or Reversed document of a type that declares the movement type Receipt has exactly one entry that is not a reversing one, a Receipt with its base quantity and stock status, and once Reversed exactly one reversing entry (R-INV-01, R-INV-08, D-76, D-91) | `ck_document_line_to_stock_status_differs` keeps the two statuses of a line apart; every part is checked here |
| `I-20.sql` | For each line of a document type that declares the movement type Receipt: the GOODS_RECEIVED_NOT_INVOICED journal lines that name it equal minus the cost of its receipt, and minus its line net amount in transaction currency, until its reversal and 0 from then; per company and date, that role and RECEIPT_REVERSAL_DIFFERENCE together equal minus the cost of all entries of such documents (R-INV-06, R-ACC-01, D-81, D-91). | |

Not covered here: I-11 and I-14 are role and privilege statements, proven by the privilege matrix and role model tests
in `tests/Themis.Integration.Tests`; I-05, I-07, I-10, I-12 and I-13 need entities of later phases (reservations,
receivables, document links, open items, ROUNDING lines) and are listed with their phase in
`tests/Themis.Integration.Tests/Invariants/InvariantQueries.cs`, never faked as passing.
