-- I-08: every InventoryEntry with cost not 0 links to a JournalEntry; every Posted or Reversed document whose type posts
-- to the general ledger has exactly one original journal entry (one that is not a reversal) when one of its original
-- inventory entries has a cost, and none otherwise; a Reversed document of a type with inventory entries has exactly one
-- reversing journal entry when one of its reversing inventory entries has a cost, and none otherwise; for a type that
-- declares the movement type Receipt the cost of its original entries decides, because the reversal undoes the accrual also
-- when it takes no stock value (D-91); a Posted document has no reversing entry. A document of a type that posts to the
-- general ledger and not to inventory (MANUAL_JOURNAL, D-75): it has exactly one original journal entry once Posted and
-- exactly one reversing one once Reversed (R-INV-06, R-LED-05, D-74, P11-10). The database refuses a costed entry without a
-- journal entry (ck_inventory_entry_journal_entry); the document part is checked here. An entry is reversing when it names
-- the entry it reverses in reversal_of_entry_id.
WITH documents AS (SELECT d.company_id,
                          d.id,
                          d.status,
                          t.posts_inventory,
                          'Receipt' = ANY (t.movement_types) AS declares_receipt,
                          j.original_journals,
                          j.reversing_journals,
                          c.original_costed,
                          CASE WHEN 'Receipt' = ANY (t.movement_types) THEN c.original_costed ELSE c.reversing_costed END AS costed_to_reverse,
                          c.reversing_entries
                   FROM kernel.document d
                            JOIN kernel.document_type t ON t.code = d.document_type AND t.posts_general_ledger
                            CROSS JOIN LATERAL (SELECT count(*) FILTER (WHERE j.reversal_of_entry_id IS NULL) AS original_journals,
                                                       count(*) FILTER (WHERE j.reversal_of_entry_id IS NOT NULL) AS reversing_journals
                                                FROM kernel.journal_entry j
                                                WHERE j.source_document_id = d.id) j
                            CROSS JOIN LATERAL (SELECT count(*) FILTER (WHERE e.cost_amount <> 0 AND e.reversal_of_entry_id IS NULL) AS original_costed,
                                                       count(*) FILTER (WHERE e.cost_amount <> 0 AND e.reversal_of_entry_id IS NOT NULL) AS reversing_costed,
                                                       count(*) FILTER (WHERE e.reversal_of_entry_id IS NOT NULL) AS reversing_entries
                                                FROM kernel.inventory_entry e
                                                         JOIN kernel.document_line l ON l.id = e.source_line_id
                                                WHERE l.document_id = d.id) c
                   WHERE d.status IN ('Posted', 'Reversed'))
SELECT e.company_id,
       e.id AS entity_id,
       'kernel.inventory_entry' AS table_name,
       'costed entry without a journal entry' AS violation
FROM kernel.inventory_entry e
WHERE e.cost_amount <> 0
  AND e.journal_entry_id IS NULL
UNION ALL
SELECT d.company_id,
       d.id,
       'kernel.document',
       CASE WHEN d.original_journals = 0 AND NOT d.posts_inventory THEN 'posted document of a type that posts to the general ledger only and no journal entry'
            WHEN d.original_journals = 0 THEN 'posted document with a costed entry and no journal entry'
            WHEN d.posts_inventory AND d.original_costed = 0 THEN 'posted document without a costed entry and a journal entry'
            ELSE 'posted document with more than one journal entry' END
FROM documents d
WHERE d.original_journals <> CASE WHEN NOT d.posts_inventory OR d.original_costed > 0 THEN 1 ELSE 0 END
UNION ALL
SELECT d.company_id,
       d.id,
       'kernel.document',
       CASE WHEN d.reversing_journals = 0 AND NOT d.posts_inventory THEN 'reversed document of a type that posts to the general ledger only and no reversing journal entry'
            WHEN d.reversing_journals = 0 AND d.declares_receipt THEN 'reversed receipt with a cost and no reversing journal entry'
            WHEN d.reversing_journals = 0 THEN 'reversed document with a costed reversing entry and no reversing journal entry'
            WHEN d.declares_receipt AND d.costed_to_reverse = 0 THEN 'reversed receipt without a cost and a reversing journal entry'
            WHEN d.posts_inventory AND d.costed_to_reverse = 0 THEN 'reversed document without a costed reversing entry and a reversing journal entry'
            ELSE 'reversed document with more than one reversing journal entry' END
FROM documents d
WHERE d.status = 'Reversed'
  AND d.reversing_journals <> CASE WHEN NOT d.posts_inventory OR d.costed_to_reverse > 0 THEN 1 ELSE 0 END
UNION ALL
SELECT d.company_id,
       d.id,
       'kernel.document',
       'posted document with a reversing entry'
FROM documents d
WHERE d.status = 'Posted'
  AND (d.reversing_journals > 0 OR d.reversing_entries > 0)
ORDER BY 1, 2;
