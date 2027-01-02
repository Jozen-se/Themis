-- I-19: an InventoryEntry names the item, warehouse and lot of its document line (reversing entries too), and a Cancelled line has
-- no entries. A document line has a to-status only when its document is a stock status change. For each line that is not
-- Cancelled of a Posted or Reversed stock status change, the entries that are not reversing entries are exactly two: one out of
-- the line's stock status and one into its to-status, each with the line's base quantity (R-INV-01, R-INV-08, D-76). The item,
-- warehouse and lot of those two are held by the first part. For each line that is not Cancelled of a Posted or Reversed
-- document of a type that declares the movement type Receipt (D-91), the entries that are not reversing entries are exactly
-- one, of type Receipt with the line's base quantity and stock status, and a Reversed document has exactly one reversing
-- entry for the line. What a reversing entry must match is I-16. One row per entry or line and broken part.
SELECT e.company_id,
       e.id AS entity_id,
       'kernel.inventory_entry' AS table_name,
       v.violation
FROM kernel.inventory_entry e
         JOIN kernel.document_line l ON l.id = e.source_line_id
         CROSS JOIN LATERAL (VALUES (e.item_id IS DISTINCT FROM l.item_id, 'entry of another item than its document line'),
                                    (e.warehouse_id IS DISTINCT FROM l.warehouse_id, 'entry of another warehouse than its document line'),
                                    (e.lot_id IS DISTINCT FROM l.lot_id, 'entry of another lot than its document line'),
                                    (l.line_status = 'Cancelled', 'entry of a Cancelled document line')) v (broken, violation)
WHERE v.broken
UNION ALL
SELECT l.company_id,
       l.id,
       'kernel.document_line',
       'line with a to-status of a document that is not a stock status change'
FROM kernel.document_line l
         JOIN kernel.document d ON d.id = l.document_id
WHERE l.to_stock_status IS NOT NULL
  AND d.document_type <> 'STOCK_STATUS_CHANGE'
UNION ALL
SELECT l.company_id,
       l.id,
       'kernel.document_line',
       v.violation
FROM kernel.document_line l
         JOIN kernel.document d ON d.id = l.document_id
         CROSS JOIN LATERAL (SELECT count(*) AS original_entries,
                                    count(*) FILTER (WHERE e.quantity_base < 0 AND e.quantity_base = -l.quantity_base AND e.stock_status = l.stock_status) AS entries_out,
                                    count(*) FILTER (WHERE e.quantity_base > 0 AND e.quantity_base = l.quantity_base AND e.stock_status = l.to_stock_status) AS entries_in
                             FROM kernel.inventory_entry e
                             WHERE e.source_line_id = l.id
                               AND e.reversal_of_entry_id IS NULL) t
         CROSS JOIN LATERAL (VALUES (t.original_entries <> 2, 'status change line without exactly two original entries'),
                                    (t.entries_out <> 1, 'status change line without one entry of its quantity out of its stock status'),
                                    (t.entries_in <> 1, 'status change line without one entry of its quantity into its to-status')) v (broken, violation)
WHERE d.document_type = 'STOCK_STATUS_CHANGE'
  AND d.status IN ('Posted', 'Reversed')
  AND l.line_status <> 'Cancelled'
  AND v.broken
UNION ALL
SELECT l.company_id,
       l.id,
       'kernel.document_line',
       v.violation
FROM kernel.document_line l
         JOIN kernel.document d ON d.id = l.document_id
         JOIN kernel.document_type t ON t.code = d.document_type
         CROSS JOIN LATERAL (SELECT count(*) FILTER (WHERE e.reversal_of_entry_id IS NULL) AS original_entries,
                                    count(*) FILTER (WHERE e.reversal_of_entry_id IS NULL AND e.movement_type = 'Receipt' AND e.quantity_base = l.quantity_base AND e.stock_status = l.stock_status) AS receipts,
                                    count(*) FILTER (WHERE e.reversal_of_entry_id IS NOT NULL) AS reversing_entries
                             FROM kernel.inventory_entry e
                             WHERE e.source_line_id = l.id) c
         CROSS JOIN LATERAL (VALUES (c.original_entries <> 1 OR c.receipts <> 1, 'receipt line without exactly one original Receipt entry of its quantity in its stock status'),
                                    (d.status = 'Reversed' AND c.reversing_entries <> 1, 'line of a reversed receipt without exactly one reversing entry')) v (broken, violation)
WHERE 'Receipt' = ANY (t.movement_types)
  AND d.status IN ('Posted', 'Reversed')
  AND l.line_status <> 'Cancelled'
  AND v.broken
ORDER BY 1, 3, 2, 4;
