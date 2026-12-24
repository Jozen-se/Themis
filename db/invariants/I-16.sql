-- I-16: a reversing entry (one that names the entry it reverses in reversal_of_entry_id) names an entry of the same
-- company and the same document that is not itself a reversing entry, and its document is Reversed. A reversing
-- InventoryEntry also names an entry of the same document line, item, warehouse, lot (or none, as the original) and stock
-- status, and has the opposite quantity (R-LED-01, D-74, D-76). Costs are not compared: an inbound line is reversed at the moving average (P9-6). One row
-- per entry and broken part.
SELECT r.company_id,
       r.id AS entity_id,
       'kernel.journal_entry' AS table_name,
       v.violation
FROM kernel.journal_entry r
         JOIN kernel.journal_entry o ON o.id = r.reversal_of_entry_id
         JOIN kernel.document d ON d.id = r.source_document_id
         CROSS JOIN LATERAL (VALUES (r.company_id <> o.company_id, 'reversing journal entry of an entry of another company'),
                                    (r.source_document_id <> o.source_document_id, 'reversing journal entry of an entry of another document'),
                                    (o.reversal_of_entry_id IS NOT NULL, 'reversing journal entry of a reversing entry'),
                                    (d.status <> 'Reversed', 'reversing journal entry of a document that is not Reversed')) v (broken, violation)
WHERE v.broken
UNION ALL
SELECT r.company_id,
       r.id,
       'kernel.inventory_entry',
       v.violation
FROM kernel.inventory_entry r
         JOIN kernel.inventory_entry o ON o.id = r.reversal_of_entry_id
         JOIN kernel.document_line rl ON rl.id = r.source_line_id
         JOIN kernel.document_line ol ON ol.id = o.source_line_id
         JOIN kernel.document d ON d.id = rl.document_id
         CROSS JOIN LATERAL (VALUES (r.company_id <> o.company_id, 'reversing inventory entry of an entry of another company'),
                                    (rl.document_id <> ol.document_id, 'reversing inventory entry of an entry of another document'),
                                    (o.reversal_of_entry_id IS NOT NULL, 'reversing inventory entry of a reversing entry'),
                                    (d.status <> 'Reversed', 'reversing inventory entry of a document that is not Reversed'),
                                    (r.source_line_id <> o.source_line_id, 'reversing inventory entry of an entry of another document line'),
                                    (r.item_id <> o.item_id, 'reversing inventory entry of an entry of another item'),
                                    (r.warehouse_id <> o.warehouse_id, 'reversing inventory entry of an entry of another warehouse'),
                                    (r.lot_id IS DISTINCT FROM o.lot_id, 'reversing inventory entry of an entry of another lot'),
                                    (r.stock_status <> o.stock_status, 'reversing inventory entry of an entry of another stock status'),
                                    (r.quantity_base <> -o.quantity_base, 'reversing inventory entry without the opposite quantity')) v (broken, violation)
WHERE v.broken
ORDER BY 1, 2, 4;
