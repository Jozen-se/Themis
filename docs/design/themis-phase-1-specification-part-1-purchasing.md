<!-- SNAPSHOT. Do not edit by hand. Regenerate from the live document. -->

> **Snapshot** of the live document *Themis Phase 1 Specification, part 1: purchasing* (https://claude.ai/code/artifact/338296ad-9e1f-491f-a941-9de3c3ae1a91), revision 59, taken 2026-12-29.
> The live document is authoritative; this copy exists so that code review and offline reading can cite rule IDs
> without leaving the repository. Where this copy and the live document differ, the live document wins.
> Diagrams are not reproduced; their captions are kept in place.

# Themis Phase 1 Specification, part 1: purchasing

2026-12-29 · Sebastian Hansson · Draft by the planner. Status: FROZEN at revision 58 by the owner on 2026-12-29 (18:08 UTC, “Freeze with all nine”; Foundation Design D-82). Nothing here may be built until a release names the step and the revision. A change to this text is a recorded change under D-57.

## Purpose and status

Part 1 of the Phase 1 specification decided at the Phase 1 gate (D-81): purchase order and goods receipt, milestone 3. Part 2 covers sales. It adds to the Phase 0 Specification and changes it only where section 2 says so (D-57). Where this text is silent, the Phase 0 Specification holds.

This revision merges the earlier draft, its two overriding sections and the accountant answers into one text; the findings of the final check are worked in. Every point that needed the owner is decided (section 15), except the confirmations listed there for the freeze card. By the owner’s decision of 2026-12-29 (D-81 as amended) this part will be frozen and built on draft accountant answers; an accountant signs the posting events and invariants before Phase 1 closes.

The main lesson of the checks: the built kernel posts only in the company currency, only in the base unit, and only for its own three document types. A goods receipt in the supplier’s unit and currency therefore needs changes to the kernel’s posting contract, which this text names and puts in steps of their own.

## 1. Scope

In: supplier roles with addresses, contacts and payment terms; purchase units per item; exchange rates; purchase orders; goods receipts into lots; one certificate per lot; the goods receipt posting E-14 and its reversal; one new invariant; the replenishment parameters as data; the Purchasing module with its schema and role; the scenario harness (RR-22).

Out, with the phase that takes it: supplier invoices, price and quantity variance, landed cost, payables, input VAT, period-end revaluation of the accrual, supplier payment and return to supplier (Phase 2); purchase approval workflow (Phase 2, RR-24); requests for quotation and order confirmations (gap G-07, in no phase); the planning run and building trade between group companies (phases of their own, D-81); rendering and sending of documents (D-81); bulk import and item attributes (out of Phase 1, D-81).

A purchase order line names a Stocked item. Services, non-stocked items and charge lines such as freight come with the supplier invoice design in Phase 2.

## 2. Changes to earlier text (D-57)

| # | Where | Change | Basis |
|---|---|---|---|
| C-1 | Attachment | `storage_key` means the location in the file store; content sits behind one storage interface, first implementation in PostgreSQL, size limit in a settings table. Attachment gains `company_id`, which is empty for an attachment of an installation-wide owner such as a lot (readable everywhere, writable in installation context, D-79); otherwise the row-level security form applies | D-81; `company_id` is new here |
| C-2 | UnitConversion | Removed | D-81 |
| C-3 | E-14 (drafted in Phase 0) | Landed cost is confirmed in the Phase 2 specification. The sentence “Cancelling a receipt is an outbound movement at the moving average on the same accounts”, the “Reversals” paragraph and the comment on I-16 change to the mirror rule of section 7 | D-81; D-74 as amended 2026-12-29 |
| C-4 | ExchangeRate, “A document uses the latest Daily rate on or before its document date” | One rule for every document: the Daily rate of the document’s rate date, or an earlier one no older than the kernel setting `document.exchange_rate_max_age_days` (section 8). For a goods receipt the rate date is the posting date | D-81; owner 2026-12-29 |
| C-5 | D-65 and the posting contract: a document whose currency is not the company currency is rejected, and the transaction amount equals the company amount | A goods receipt may be in another currency. The posting contract gains the document’s rate and a transaction amount per line. Other kernel document types keep the guard; part 2 lifts it for its two types | Follows from D-81’s foreign-currency receipt |
| C-6 | Posting service guard `line_unit_not_base_unit` | A goods receipt line may be in an ItemUnit; the posting service takes the stored base quantity and checks it against the factor. Other kernel types keep the guard; part 2 lifts it for its two types | New here |
| C-7 | Movement types | Receipt is added; its reversal is an entry of the same type with a negative quantity | Foreseen in the code comment |
| C-8 | Document framework | A contract through which a module registers a document type, its extension tables and its state machine with the kernel, and calls the posting service (section 12.1). None exists today | D-39 names the ownership; the contract is new here |
| C-9 | Lock order | A new row 1a (section 10) | New here |
| C-10 | Account roles | GOODS_RECEIVED_NOT_INVOICED: mapping key item posting group; must map to a control account. RECEIPT_REVERSAL_DIFFERENCE: mapping key item posting group; not a control account (section 7) | First role named in Phase 0; the second is new here |
| C-11 | Invariants | I-20 (section 9); nineteen becomes twenty. I-08 is extended for reversed receipts | D-81 |
| C-12 | ItemCompany | Planning parameters (section 4); `default_purchase_unit` is accepted from this part on | D-81 |
| C-13 | DEACTIVATE guards and the meaning of Blocked | Section 6, “Master data and open documents” | Phase 0: each phase adds its documents |
| C-14 | Scenario catalogue | SC-19 gains its script (section 11) | D-81 |
| C-15 | Costing | A Receipt enters the moving average at a given cost amount (the code has that path only for reversals). A reversed Receipt leaves at a given amount, capped as section 7 states (the code has outbound at the average only) | New here; D-74 as amended |
| C-16 | Reversals | The reversal store refuses journal lines in another currency than the company’s, and every reversal writes entries of type AdjustmentIn or AdjustmentOut. For a goods receipt both change (section 12.2); adjustment reversals keep their behaviour | New here |
| C-17 | Document statuses | Released, PartlyReceived, Received and Cancelled, and a transition made by the system without a command, are added through the contract of C-8 | New here |
| C-18 | Document header | A third address snapshot, `party_address_snapshot`, beside bill-to and ship-to, whose personal fields are stored as PersonalDataValue references (D-66) | New here |
| C-19 | Purchase order header `exchange_rate` | Stays empty: an order neither releases nor posts with an amount in company currency | New here |
| C-20 | Ledger rows | `party_role_id` on inventory entries and as a journal line analysis key, specified in Phase 0 and not built, arrives with the goods receipt, the first posting that has a supplier | Phase 0 text |
| C-21 | R-PP-03 (“reversals reuse the original lines’ accounts and never resolve again”) | One exception: the difference line of a reversed goods receipt resolves the role RECEIPT_REVERSAL_DIFFERENCE (section 7). To confirm on the freeze card | Follows from the mirror rule |

| # | Where | Change | Basis |
|---|---|---|---|
| C-22 | Kernel document and line rows | The built document row has no party role, exchange rate or snapshots, and the built line has no unit price, price unit quantity, discount percent, line net amount or open base quantity. All are specified in Phase 0 and are built with step 5 | Phase 0 text |
| C-23 | LOT.CREATE and LOT.UPDATE | Accept the certificate attachment | D-81 |
| C-24 | PARTY.ANONYMISE and D-73 | The retention guard of section 12.4. The personal fields of a document snapshot live in the erasable table and are readable with the document’s READ permission. To confirm on the freeze card | D-66; new here |
| C-25 | Settings | The definitions of section 14 | P-11 |
| C-26 | Posting event catalogue and the Completeness paragraph | E-14 is built; GOODS_RECEIVED_NOT_INVOICED and RECEIPT_REVERSAL_DIFFERENCE are counted roles; the sentence that the lines of a reversing entry are not counted gains the exception of C-21 | D-81; follows from the mirror rule |
| C-27 | I-10 | For purchasing it counts the links of Posted receipts only, and gets its query (section 9) | New here |
| C-28 | Posting service status guard | For a goods receipt POST a Blocked item or warehouse is accepted, never an Inactive one, so that a Released order can complete as the Phase 0 Specification says | Phase 0 text on Blocked |
| C-29 | R-UOM-01 | The factor of an ItemUnit is fixed once a document line that is not Draft or Discarded uses it, so from the RELEASE of an order (section 12.2) | Narrows when the rule bites |

Not changed, although the first draft tried: a posting never creates a lot (D-76), and only one role ships (D-78).

## 3. Kernel entities that arrive with this part

All are defined in the Phase 0 Specification and are built as written unless noted. Each gets the standard commands, permissions of the form TYPE.COMMAND, Idempotency-Key, If-Match, audit events and outbox events. They stay provisional under D-46 until part 2 is frozen, which confirms them.

| Entity | Notes |
|---|---|
| PaymentTerms | Stored on the order; no due date is computed before Phase 2 |
| ExchangeRate | Commands CREATE, UPDATE and READ. UPDATE corrects a wrong rate with an audit event; posted documents keep the rate they stored |
| ItemUnit | R-UOM-01 takes effect: the factor is fixed once a document line that is not Draft or Discarded uses it (C-29) |
| PartyRole | Built for role type Supplier. `price_list_id` and `credit_limit` arrive with part 2. `over_delivery_tolerance_pct` is the over-receipt tolerance default. `complete_delivery_only` is stored false and unread for a supplier. `vat_status` and `party_posting_group` are required as specified; nothing reads them before Phase 2 |
| Address, Contact | As specified. The duplicate name key of a party is extended with the postal code of its Legal address when it has one; ADDRESS.CREATE and UPDATE of a Legal address rerun the duplicate check under lock class 0, with the same override. Both hold personal data (D-66, D-73) |
| DocumentLink | Link type Fulfils, purchase order line to goods receipt line |
| Attachment | C-1. Commands CREATE (content and metadata together), READ, DOWNLOAD; no UPDATE, no DELETE |
| Lot | Gains `certificate_attachment_id`, set by LOT.CREATE or LOT.UPDATE. A receipt line names a lot that already exists (D-76) |

## 4. Replenishment parameters on ItemCompany (data only)

| Attribute | Type | Req | Rule |
|---|---|---|---|
| `reorder_point`, `reorder_quantity`, `safety_stock` | Quantity | N | Base unit; 0 or more |
| `lead_time_days` | integer | N | 0 or more |
| `preferred_supplier_role_id` | → PartyRole | N | A Supplier role of the same company |

Nothing reads them in Phase 1. Per warehouse values wait for the planning phase.

## 5. The Purchasing module and its documents

Projects Themis.Modules.Purchasing.* as the repository’s module layout says; schema `purchasing`; role `themis_purchasing` (D-26). Its tables carry `company_id` and use the kernel’s row-level security form; the grants the module role needs on the kernel’s security functions are listed in the step brief. With this first module role the pipeline gets the allow-list of which role each command may switch to (RR-33).

| Code | Number assigned | Gapless | Posts inventory | Posts GL | Party role |
|---|---|---|---|---|---|
| PURCHASE_ORDER | On create | No | No | No | Supplier |
| GOODS_RECEIPT | On post | No | Yes | Yes | Supplier |

Extension tables, one-to-one with the kernel rows (D-16, D-39, RR-18):

| Table | Attributes |
|---|---|
| `purchasing.purchase_order` | `requested_receipt_date`, `incoterm`, `incoterm_place`, `payment_terms_id`, `supplier_address_id`, `released_at` (D) |
| `purchasing.purchase_order_line` | `expected_date`, `over_receipt_tolerance_pct` (copied from the role at RELEASE), `supplier_item_number` (free text; a reference entity comes with gap G-03) |
| `purchasing.goods_receipt` | `supplier_delivery_note_number`, `received_at` (D) |

Price, quantity, unit, warehouse, lot and stock status stay on the kernel line. A receipt has the currency of its order, and at POST its lines store the order line’s price, price unit quantity and discount (R-DOC-05).

## 6. State machines

**PURCHASE_ORDER**

| From | Command | To | Guards | Effects |
|---|---|---|---|---|
| (none) | CREATE | Draft | Company Active; supplier role Active; a number series exists; currency given, default from the role | Order number assigned |
| Draft | UPDATE | Draft | Shared draft rules |  |
| Draft | RELEASE | Released | Supplier role Active; the supplier has an address; header warehouse given; at least one Open line; every line: item Stocked, ItemCompany Active with `purchase_allowed`, unit the base unit or an ItemUnit with purpose Purchase, quantity above 0, unit price given and not negative, warehouse Active | Terms fixed; tolerance copied to the lines; the three address snapshots stored (section 12.3); `released_at` set; event PURCHASE_ORDER_RELEASED |
| Released | REOPEN | Draft | No goods receipt was ever linked, except Discarded ones |  |
| Released, PartlyReceived, Received | (system, on receipt POST or REVERSE) | Released, PartlyReceived or Received | From the lines: Received when every line is fully received or Closed; Released when nothing is received; otherwise PartlyReceived | The order’s version is bumped; event named after the new status (PURCHASE_ORDER_PARTLY_RECEIVED, PURCHASE_ORDER_RECEIVED, PURCHASE_ORDER_RELEASED) |
| PartlyReceived | CLOSE_SHORT | Received | Reason given; no Draft receipt on the remaining quantity | Remaining line quantity Closed; a later reversal reopens no Closed line |
| Draft, Released | CANCEL | Cancelled | No Posted or Draft receipt linked; reason given | Event PURCHASE_ORDER_CANCELLED |

A purchase order posts nothing and stores no exchange rate. Prices are entered by hand; supplier price lists belong to gap G-04. A PartlyReceived order cannot be amended: close it short and create a new order, as for sales.

**GOODS_RECEIPT**

| From | Command | To | Guards | Effects |
|---|---|---|---|---|
| (none) | CREATE_FROM_ORDER | Draft | Order Released or PartlyReceived; each line names one Open line of that order and a quantity above 0; several lines may name the same order line, for example one per lot | Links of type Fulfils; item and unit copied from the order line |
| Draft | UPDATE | Draft | Shared draft rules; the item, unit and order line of a line cannot change; lines may be cancelled, and lines added for Open lines of the same order |  |
| Draft | POST | Posted | Order Released or PartlyReceived; supplier role not Inactive; company Active; posting date in a period under R-LED-04; every Open line: its base quantity, with the other Open lines of this receipt on the same order line and the Posted receipts of that order line, within the order line’s base quantity plus tolerance (R-DOC-03, I-10); item Stocked and not Inactive in the company; warehouse not Inactive (C-28); stock status Available or Blocked; lot given for a lot-tracked item and refused otherwise, the lot existing and of the item; an exchange rate under section 8 when the order currency is not the company currency; duplicate control (below) | Receipt number assigned; `received_at` set; price fields stored on the lines; inventory entries of type Receipt and one journal entry per E-14 (sections 7 and 8); link quantities fixed; order line open quantities and order status updated; events GOODS_RECEIPT_POSTED and, when the order status changes, the order’s event |
| Posted | REVERSE | Reversed | Reason; reversal posting date not before the original’s, in a period under R-LED-04; the whole receipt, once; each line’s quantity is still on its balance row (warehouse, lot, stock status); from milestone 4 also the stock guard of part 2, section 5 | Reversing entries and one reversing journal entry under the mirror rule (section 7); order lines and order status restored; event GOODS_RECEIPT_REVERSED |
| Draft | DISCARD | Discarded |  |  |

Only Posted receipts count toward an order line’s received quantity; Draft, Discarded and Reversed ones do not. An order line received short stays open. The document date of a receipt is the day it is created; its posting date is given at POST. The warehouse of a receipt line defaults to that of the order line and may be another Active or Blocked warehouse of the company. The terms of an order are copied from the supplier role at CREATE, may be edited in Draft and are fixed at RELEASE.

**Master data and open documents (C-13).** Open purchasing documents are purchase orders in Draft, Released or PartlyReceived and goods receipts in Draft. DEACTIVATE of an ItemCompany row, a warehouse, a company or a supplier role is refused while an open purchasing document names it, as for the Phase 0 documents. Blocked means no new order and no RELEASE. A Blocked supplier role does not stop a receipt against an order that is already Released; neither does a Blocked item or warehouse, as the Phase 0 Specification says of Released documents (C-28). An Inactive one does.

**Duplicate control (RR-16).** POST is refused when another Posted receipt of the same supplier role carries the same non-empty `supplier_delivery_note_number`, unless the caller sends `overrideDuplicate` with a reason and holds GOODS_RECEIPT.OVERRIDE_DUPLICATE (Sensitive, checked in the handler, written to the audit event), the pattern of the party duplicate check. So that two receipts posted at the same moment cannot both pass, a POST that carries a delivery note number locks the supplier role row first (section 10).

## 7. Posting: E-14 and its reversal

| Event | Debit | Credit | Amount |
|---|---|---|---|
| E-14 Goods receipt (POST) | INVENTORY (item posting group) | GOODS_RECEIVED_NOT_INVOICED (item posting group) | The line’s cost amount of section 8; one journal entry per receipt |

A line whose cost amount is 0 writes its inventory entry and no journal lines (I-02, I-08). The two sides mirror each other line by line, so E-14 itself produces no ROUNDING residue. The order price is provisional cost: the supplier invoice of Phase 2 corrects stock, or cost of sales for what has left.

Goods receipt is the first event that uses GOODS_RECEIVED_NOT_INVOICED and RECEIPT_REVERSAL_DIFFERENCE and the first that may post in a foreign currency. Both roles are counted roles for the posting groups of Stocked items (R-PP-05): under D-71 and D-81 the release that builds them first checks every existing posting profile (ROUNDING with the foreign-currency step), and GOODS_RECEIPT.POST and GOODS_RECEIPT.REVERSE get the D-71 conflict pairs (section 10). POST resolves INVENTORY and the accrual only; REVERSE resolves the difference role only when a difference is not 0. A profile without a role is reported by VALIDATE_POSTING_PROFILE, and a command that needs the role is refused with `posting_rule_missing` until it is mapped.

**Reversal: the mirror rule (D-74 as amended 2026-12-29).** Whole document, once, line by line in line order, on the item’s running cost state. For a line with stored receipt cost C and quantity q, where the item has value V and quantity Q before the line:

- stock removed X = V when Q minus q is 0; otherwise X = the smaller of C and V;
- difference D = C minus X, of either sign;
- inventory entry: type Receipt, quantity minus q, cost minus X, linked to the original through the reversal link; the average is recalculated from what is left;
- journal: debit the accrual C, in the original currency, amount and rate, on the copied account; credit INVENTORY X on the copied account; D on the role RECEIPT_REVERSAL_DIFFERENCE (credit when D is above 0, debit when below). When X differs from C, the INVENTORY line and the difference line are in the company currency only, with the transaction amount equal to the company amount. A line whose amount is 0 is not written (I-02).

The receipt’s own value is therefore exact for the accrual always, and for stock whenever the stock can carry it. The reversal needs no exchange rate of its own date.

The difference line is resolved on the reversal’s posting date, needs an Active account, and counts under D-71 as a new posting’s line does; the built rule-history protection skips reversing entries and must not skip this line. With no rule the reversal is refused (R-PP-02), only when a difference arises. A line that wrote no journal lines (cost 0) reverses with no journal lines; if a difference arises on such a line the reversal is refused (`reversal_without_original_accounts`).

Worked cases (hypothetical):

| Case | Result |
|---|---|
| 100 on hand worth 800; receipt of 100 at 10.00; reverse | Stock 100 worth 800, average 8.00; accrual 0; no difference |
| The same, but 150 sold first | Refused: the quantity is not there. The accrual of 1,000 stays until Phase 2 gives it a clearing path |
| The same, but 100 sold at the blended 9.00 first (100 worth 900 left) | X = 900: stock 0 worth 0; accrual 0; difference 100 credit, because cost of sales was booked 100 too high for goods that cost 800 |
| Quantity left above zero but C above V | X = V: the stock left has value 0 and later issues cost 0 until a new receipt; the difference takes the rest |

## 8. Value of a receipt

Per line, in this order, each computed exactly and rounded once (R-MON-02):

1. Line net amount in the order currency = quantity × unit price ÷ price unit quantity × (1 − discount percent ÷ 100), rounded to that currency’s minor units. This is the journal line’s transaction amount.
2. Cost amount in company currency = line net amount × the receipt’s stored rate, rounded to the company currency’s minor units; with the company currency as order currency the rate is 1. This is the inventory entry’s cost and the journal line’s company amount, so I-06 holds by construction.
3. Unit cost = cost amount ÷ base quantity, stored for information.

This follows the existing rule that a journal line is converted from transaction to company currency at the document’s stored rate and rounded per line.

Exchange rate: the Daily rate from the order currency to the company currency (no inverse, and no rate through a third currency) on the receipt’s posting date. If none exists, the latest earlier Daily rate no more than `document.exchange_rate_max_age_days` old (kernel setting, default 0, range 0 to 7); each use of an older rate is written to the audit event. If none qualifies the command is refused (R-MON-03, `exchange_rate_missing`). The posting service finds the rate on its own read and stores it on the receipt. With the default, a receipt posted on a day without a rate, such as a weekend, is refused until a rate is entered or the setting is raised.

The receipt enters the moving average as an inbound movement with a given cost (R-INV-05).

## 9. Invariants

**I-20.** For every goods receipt line whose cost is not 0: the journal lines in role GOODS_RECEIVED_NOT_INVOICED that carry the line as their source line sum, in company currency, to minus the cost of the line’s original Receipt entry up to the reversal’s posting date and to 0 from it; in transaction currency they sum to minus the line net amount stored on the document line, and to 0 from the reversal. Per company and at any date, in company currency: the lines in roles GOODS_RECEIVED_NOT_INVOICED and RECEIPT_REVERSAL_DIFFERENCE together equal minus the cost of all inventory entries of goods receipt documents, receipts and their reversals together. A difference is never on the accrual.

It has a query in the form of I-06, joined from the inventory entry through its document line to the document type, so it runs in the nightly check and counts for FISCAL_PERIOD.CLOSE (D-80); the grants and the read policy the check’s role needs come in the same pull request. The accrual role maps to a control account (C-10), so no manual journal can break it (I-17). A query under GOODS_RECEIPT.READ, in the company context, lists the lines of Posted receipts whose cost is not 0, with both amounts and the age in days from the posting date; until Phase 2 every such line is open. The Phase 2 specification extends I-20 when invoices arrive.

**I-08, extended.** A reversed receipt has its reversing journal entry whenever any original line had a cost, also when every X is 0.

**I-10 for purchasing (C-27).** For every purchase order line, the base quantities of the links from Posted receipts are within the line’s base quantity plus tolerance; links of Draft, Discarded and Reversed receipts do not count. Its query arrives with step 6, and the query of I-13 with step 7.

I-16 holds unchanged: its query does not compare costs.

## 10. Locks, permissions, events, queries

- **Lock order.** The posting service takes classes 1b, 2, 3, the accounts and the series in one call, and a module has no hook inside it. So a receipt command locks, before that call: the receipt (class 1); then, as a new row 1a in the lock order table, the source document it claims (the purchase order row, FOR UPDATE), the source lines it claims in id order (FOR UPDATE), and, for a POST with a delivery note number, the supplier role row (FOR NO KEY UPDATE). CREATE_FROM_ORDER locks the order row too. Order commands lock only the order row and never a receipt, so the two directions cannot cross. Class 4 is specified in part 2.
- **Permissions.** PURCHASE_ORDER.CREATE, UPDATE, RELEASE, REOPEN, CLOSE_SHORT, CANCEL, READ; GOODS_RECEIPT.CREATE_FROM_ORDER, UPDATE, POST, REVERSE, DISCARD, OVERRIDE_DUPLICATE, READ; those of section 3. No new shipped role (D-78). Conflict pairs: PURCHASE_ORDER.RELEASE with GOODS_RECEIPT.POST; and POSTING_PROFILE_RULE.CREATE, UPDATE and END each with GOODS_RECEIPT.POST and with GOODS_RECEIPT.REVERSE (six pairs under D-71; REVERSE has them because it can resolve the difference role). GOODS_RECEIPT.POST, REVERSE and OVERRIDE_DUPLICATE are Sensitive, as the built posting commands are. Four-eyes (R-SEC-03) applies to GOODS_RECEIPT.POST where the company switches it on; REVERSE needs one person.
- **Events** follow D-44. GOODS_RECEIPT_POSTED carries the lines with item, warehouse, lot, stock status and base quantity, for part 2’s backorder allocation from the outbox (D-74).
- **Queries.** READ of each type returns the document with its extension, lines, links and stored snapshots: the document data a layout needs (D-81). Lists follow the Phase 0 list rules, narrowed to the company context (D-79).

## 11. Scenario SC-19

Purchase order in the supplier’s unit, partial receipt with lots and certificates. Hypothetical figures.

1. Item SCREW, base unit piece, lot-tracked, ItemUnit BOX = 200 pieces for purchase. Supplier role in EUR; company currency SEK; Daily rate 11.50 for day 1.
2. Purchase order: 50 BOX at 12.00 EUR per BOX. RELEASE.
3. LOT.CREATE L1 with a certificate attachment. Receipt 1 from the order: 30 BOX into L1, posting date day 1. POST.
4. Expect: 6,000 pieces on hand in L1, Available; line net 360.00 EUR; cost 4,140.00 SEK; average 0.69; journal INVENTORY against GOODS_RECEIVED_NOT_INVOICED with both amounts; order PartlyReceived with 20 BOX open; I-03, I-04, I-06, I-10, I-18, I-19 and I-20 hold.
5. Changing the factor of BOX is now refused (R-UOM-01).
6. Receipt 2: 25 BOX. POST is refused (over the open quantity with a tolerance of 0).
7. LOT.CREATE L2. Receipt 2 corrected to 20 BOX into lot L2 on day 2, for which no rate exists: refused with the default setting; accepted after the day 2 rate of 11.60 is entered: 4,000 pieces, 240.00 EUR, 2,784.00 SEK; stock 10,000 pieces worth 6,924.00. Order Received.
8. REVERSE receipt 2: stock is 6,000 pieces worth 4,140.00 again; the accrual stands at minus 360.00 EUR and minus 4,140.00 SEK; no difference; the order is PartlyReceived again. I-04, I-08, I-16 and I-20 hold.
9. A second item, not lot-tracked, with an order of its own in the company currency, all on one day: 100 on hand worth 800; receipt of 100 at 10.00; an inventory adjustment takes out 100 at the average 9.00; REVERSE the receipt: stock 0 worth 0, accrual 0, RECEIPT_REVERSAL_DIFFERENCE 100 credit. All invariants hold.

The Phase 2 steps of RR-20 were walked only this far: the receipt line keeps its quantity, order currency net amount, rate and cost amount, which is what an invoice match needs. Condition on the Phase 2 specification: it states how an invoice price difference is split between stock on hand and goods already sold before milestone 3 step 6 is released, or confirms that these stored values suffice.

## 12. Kernel changes in detail

Written after reading the built contracts (Themis.Kernel.Contracts, Posting and Documents on main 1e0b4e8).

**12.1 Document contract for modules (C-8).** Today each kernel document type has its own handlers inside the kernel, and no contract lets a module own a type. The kernel’s Contracts project gains one, through which a module, and only through it:

- registers its document types, statuses and transitions with the kernel at start-up, so that the kernel’s list of types is no longer a closed list in its Contracts project (C-17);
- creates a document of a registered type as a Draft with header and lines, and replaces a draft under the shared draft rules (lines matched by number, a version per accepted update);
- moves a document through a transition of the state machine the module declares for its type, under the document’s versioned update (lock class 1), with the audit event and the outbox event of D-44;
- locks a second document row and chosen lines of it in id order (the order and its lines, from a receipt command);
- takes a number for a type numbered on create, and hands a type numbered on post to the posting service;
- creates, changes and reads DocumentLinks, and reads documents with lines and links for its queries;
- writes the derived fields of a kernel row at a transition: the stored rate, the snapshots, a line’s price fields, its status and its open quantity;
- calls the posting service.

- makes the system transition of the second document it locked (the order, from a receipt command), through a reserved verb that is no permission, with one registry row per target status;
- locks a master data row a guard depends on (the supplier role row);
- reads, through kernel queries, the master data its guards and snapshots need: party role, address, item unit, item in company, warehouse and site, payment terms;
- uses the kernel’s four-eyes check and the permission check made in a handler;
- stores the personal fields of a snapshot through the kernel’s erasable table.

The module never writes a kernel table itself; its role has no write grant on the kernel schema (I-14), and its own tables hold only the extension rows. How the role changes between the kernel’s writes and the module’s writes inside the one transaction follows D-41 and is fixed in the step 1 brief, after reading how the fixture module does it. The tables are the registry; start-up only binds the module’s handlers to them and verifies them. The registry rows of a module’s document types are seeded by the migration of the step that builds the type (D-40).

**12.2 Posting contract (C-5, C-6, C-7, C-15, C-16, C-20).** A new posting may carry movements of type Receipt, and only a GOODS_RECEIPT may:

- name a document currency other than the company currency; the posting service then finds the rate under section 8 on its own read, stores it on the document and uses it;
- name a unit that is an ItemUnit of the item; the posting service posts the base quantity handed over;
- hand over, per movement, the line net amount in the document currency. This is the second place a caller passes an amount, after the manual journal. The posting service computes the cost itself: line net amount times the rate, rounded to the company currency’s minor units, and writes it as the entry’s cost and the journal line’s company amount, with the line net amount as transaction amount.

The posting service keeps every guard it has today (company, period, item, warehouse, lot, accounts, series) and decides them on its own reads. It writes the document’s party role on its ledger rows (C-20).

The posting service checks, on its own read, that the base quantity handed over equals the line quantity times the factor of the ItemUnit. A receipt line and its order line use the same factor, because ITEM_UNIT.UPDATE refuses a change of a factor once a document line that is not Draft or Discarded uses the unit (R-UOM-01, C-29). For a goods receipt POST the posting service accepts a Blocked item or warehouse (C-28). The amount handover is built with step 6, where the rate is always 1; the rate lookup and the transaction amount come with step 7.

A reversal of a goods receipt names only the document, as every reversal does. The service applies the mirror rule of section 7: entries of type Receipt with negative quantity; accrual lines that repeat the original currency, amount and rate, so the accrual account holds one currency per receipt; and the difference line, the one line of a reversal that resolves an account.

**12.3 Addresses on a purchase order.** A purchase order’s header warehouse is required. RELEASE stores three snapshots on the kernel document (R-DOC-05): `party_address_snapshot` (C-18), from the address named in `supplier_address_id` or else the supplier party’s Legal address; `ship_to_snapshot` from the address of the site of the header warehouse, when it has one; `bill_to_snapshot` from the company’s own party, its BillTo address or else its Legal one. RELEASE is refused when the supplier has no address; the other two may be empty. The role’s default bill-to and ship-to addresses are not read for a supplier. Address needs no new purpose.

**12.4 Anonymise and retention (D-66).** PARTY.ANONYMISE gains a guard, read by the kernel on kernel tables only: it is refused while a document that has its party address snapshot stored (set at RELEASE) or was Posted names a supplier role of the party and is younger than the retention period. The period is a setting, `document.retention_years`, documented default 7, counted from the end of the calendar year in which the document’s fiscal year ended (the purchase order counts too, as price evidence for the receipt). The fiscal year is the one that holds the posting date of a receipt or the document date of an order; where none does, the calendar year of that date counts. A released document is never changed (R-DOC-05): the personal fields of the party address snapshot (the attention line, and the name of a sole trader) are stored from the start as PersonalDataValue references, readable with the READ permission of the document, so ANONYMISE, once allowed, erases them as it erases the party’s other values, and the party’s addresses and contacts are erased with it.

## 13. Known limits of Phase 1 (for the operations notes and the accountant’s sign-off)

- Stock value holds no freight or duty until Phase 2: a manual journal at period end.
- A foreign currency accrual is not revalued at period end until Phase 2; the accrual lines keep currency and amount so that it is possible.
- Goods owned but in transit at period end (risk passed before physical receipt, for example FCA or FOB) need a manual accrual.
- A posting date may lie anywhere in an open period; the registration time is stored on every document and ledger row. No limit on backdating is added.
- The mirror rule is exact only when nothing was issued between receipt and reversal. Example: 100 at 8.00, receipt of 100 at 10.00, 50 sold at 9.00, reverse: 50 are left worth 350, average 7.00, below both purchase prices, and no difference is posted. Only at quantity zero or when the value runs out does the share already sold reach the income statement.
- A receipt that cannot be reversed because the goods are gone leaves its accrual open until Phase 2.
- Example account mapping (accounts are data, P-11): accrual BAS 2995, stock 1460, cost of goods sold 4960, adjustments in sub-accounts of 496x, exchange differences 3960 and 7960; an opening balance is posted against a migration clearing account, never to the income statement.

- A receipt line with cost 0 cannot be reversed when a difference would arise, which happens when other stock of the item was issued in between; it is corrected with an inventory adjustment.
- Accountant answer 2 asks that only the share of the received goods already sold reaches the income statement. The mirror rule does that only at quantity zero or when the value runs out (the fifth limit above); a share per receipt needs cost layers, which the moving average does not keep.

## 14. Remaining detail (new in this revision)

- **Tolerance.** The allowed base quantity of an order line is its base quantity × (1 + tolerance percent ÷ 100), computed exactly and compared without rounding.
- **Resource types and scopes.** PURCHASE_ORDER, GOODS_RECEIPT and PARTY_ROLE are company scope, as ITEM_COMPANY is beside ITEM. PAYMENT_TERMS, ITEM_UNIT, EXCHANGE_RATE, ADDRESS and CONTACT are installation scope. ATTACHMENT is company scope, or installation scope when its owner is installation-wide.
- **New error codes** (problem details with rule id, R-API-03): `order_not_receivable`, `duplicate_delivery_note`, `receipt_linked`, `draft_receipt_open`, `supplier_address_missing`, `retention_period_open` (all R-DOC-01, as for a guard without a rule of its own); `over_receipt` (R-DOC-03); `exchange_rate_missing` (R-MON-03).
- **Existing codes the commands return**, with the rule ids they carry today: `lot_required`, `lot_not_allowed`, `lot_not_of_item`, `item_not_active`, `warehouse_not_active`, `company_not_active`, `number_series_missing`, `fiscal_period_not_found`, `fiscal_period_not_open`, `fiscal_period_soft_closed`, `reversal_date_before_original`, `four_eyes_required`, `stock_insufficient`, `posting_rule_missing`, `posting_rule_account_not_active`, `account_inactive`, `reversal_without_original_accounts`. A step brief may add codes for guards it finds; it lists them.
- **Settings** (P-11). `document.exchange_rate_max_age_days`: whole number 0 to 7, default 0, Installation and Company level (R-MON-03). `document.retention_years`: whole number 7 to 50, default 7, Company level (R-MD-03). `attachment.max_size_mb`: whole number 1 to 100, default 20, Installation level; the figures are the planner’s. `security.four_eyes_posting.goods_receipt`: yes or no, default no, Company level (R-SEC-03). The existing Planned setting `document.over_delivery_tolerance_percent` stays unread: the tolerance lives on the supplier role.
- **Audit shapes.** Each command writes the audit event of its document with before and after of the changed fields, as the built documents do; POST and REVERSE add the stored rate, whether an older rate was used, and the override reason when the duplicate control was overridden. The exact member lists are fixed in each step brief and recorded in the acceptance map.
- **Volumes** are unknown (PG-02), so nothing here states a throughput or latency target.

## 15. Decisions of the owner on this part

| When (UTC) | Decision |
|---|---|
| 2026-12-29 15:09 | Phase 1 gate approved as recommended (D-81) |
| 2026-12-29 15:35 | “Approve all seven”: no lot creation at POST (LOT.CREATE first, D-76); supplier item number as free text; service and freight lines in Phase 2; EXCHANGE_RATE.UPDATE with audit; one exchange rate rule for all documents; conflict pair RELEASE with POST; reversal at the moving average (later superseded) |
| 2026-12-29 15:52 | “Same rule as other documents”: four-eyes on POST only where switched on; REVERSE needs one person |
| 2026-12-29 17:27 | “Build on them, sign-off later”: frozen and built on the draft accountant answers; an accountant signs before Phase 1 closes (D-81 amended) |
| 2026-12-29 17:27 | “Approve the mirror rule”: a reversed receipt removes its own value and clears the accrual in the original currency, amount and rate (D-74 amended); supersedes the reversal choice of 15:35 |

To confirm on the freeze card, because the planner’s text goes beyond what those cards showed:

1. R-PP-03 gains one exception: the difference line of a reversed receipt resolves an account (C-21). With it, GOODS_RECEIPT.REVERSE gets the D-71 conflict pairs, can be refused for a missing rule, and the note in D-74 that reversing lines are outside the validity check gains the same exception.
2. RECEIPT_REVERSAL_DIFFERENCE is a new counted account role: every company maps it before the release that builds the receipt. The draft accountant answers named account 4960; a company may map the role there.
3. When the stock left cannot carry the receipt’s value, the stock left is valued at 0 and the rest goes to the difference role (section 7, last worked case).
4. While stock and value remain, a reversal posts no difference, although goods of the receipt were sold at the blended cost (section 13). This departs from the draft accountant answer 2 and is for the accountant’s sign-off.
5. The older-rate setting has the range 0 to 7 days, not 0 to 31 (section 8).
6. No limit on backdating a posting date is added (section 13).
7. The personal fields of a document’s address snapshot are kept in the erasable table of D-73 and are readable with the document’s READ permission, not only with AUDIT.READ_PERSONAL_DATA (C-24).
8. An attachment of an installation-wide owner, such as a lot certificate, has no company and is readable in every company (C-1).
9. Documents are kept from anonymisation for `document.retention_years`, default 7 and never below 7 (section 12.4).

The freeze is recorded in the Foundation Design as one decision entry that also logs the choices of 15:35 and 15:52 above and the note on D-65 (C-5), as D-57 asks.

Trade between group companies is designed in part 2. This part promises only that a supplier may be a party linked to a company of the installation (D-64).

## 16. The accountant answers

Source: “Themis goods receipt and goods issue: accountant answers” (https://claude.ai/artifact/SLMGUXGmrZTuMFzxt2reK8), answers 1 to 10. By its own words it holds draft answers written as an accountant would give them and does not replace the accountant’s sign-off. The planner did not verify the legal sources it cites. Where each answer landed:

| Answer | Landed in |
|---|---|
| 1 Order price valuation, accrual account, provisional cost | Sections 7, 11 (condition on Phase 2), 13 (mapping) |
| 2 and 10 Reversal must mirror the original | Section 7, mirror rule |
| 3 Rate of the posting date; cap and log the fallback | Section 8 |
| 4 Period-end revaluation of the accrual | Section 13, Phase 2 |
| 5 Freight and duty | Section 13 |
| 6 and 7 Accounts | Section 13 |
| 8 Retention | Section 12.4 |
| 9 What the accrual control must prove | Section 9 (per line, open lines query); points on invoices are for Phase 2 |
| Risks: cut-off, price differences, edge cases, chart of accounts | Sections 13, 11, 7; accounts are data |

## 17. Milestone 3 in outline

For the Build Brief once this part is frozen; each step gets its own brief and release.

1. Document framework contract for modules; Purchasing module scaffold, role, row-level security form, role allow-list.
2. PaymentTerms; ExchangeRate with the rate lookup and its setting; ItemUnit; the ItemCompany additions except the preferred supplier.
3. PartyRole (Supplier), Address, Contact, the postal code in the duplicate key, the preferred supplier on ItemCompany.
4. Attachment with the file store; lot certificate.
5. The kernel document and line columns (C-22), DocumentLink, the purchase order, the DEACTIVATE guards of C-13 and the ANONYMISE guard of section 12.4.
6. Goods receipt in the company currency: movement type Receipt, posting in an ItemUnit, the amount handover, E-14, the mirror rule with reversing entries of type Receipt, I-20, the I-08 extension, the I-10 query, the two new counted roles, party role on ledger rows, the status guard of C-28.
7. Goods receipt in a foreign currency: the rate and the transaction amount, the D-65 guard for this type, reversal lines in another currency, the I-13 query, ROUNDING as a counted role.
8. Scenario harness and SC-19; milestone close.

## Independent checks and limits

- First check (first draft): 12 Fails, 13 Gaps, 5 Notes. Lots are no longer created by a posting; no new roles ship; the foreign-currency receipt, the pack unit and module-owned documents became named kernel changes; the lock order was rewritten.
- Second check (with the kernel detail): 10 Fails, 8 Gaps, 1 Note. It confirmed that the lock order has no cycle with existing commands and that the role switching of a module fits I-14.
- Third check (the mirror rule, after the accountant answers): 6 Fails, 9 Gaps, 4 Notes. The first wording would have left a negative stock value, which the database refuses; the formula of section 7 is its correction.
- All findings are worked in. Final check of the consolidated text (revision 28): 7 Fails, 25 Gaps, 8 Notes. Every worked case and SC-19 figure recomputed correctly, and the formula breaks no built constraint. Its findings are worked into this revision, which has not been checked again.
- Written from the snapshots and code on main 1e0b4e8 and D-81 with its amendments. No accountant has signed it. No code was run.
