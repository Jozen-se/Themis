-- I-18: every InventoryEntry and StockBalance row of a lot-tracked item names a lot, and no such row of an item that is not
-- lot-tracked names one (R-INV-01, D-76). An item's lot tracking is fixed from its first entry or first lot (R-MD-06), so the
-- value read here is the one the row was written under. That the lot is one of the row's own item is held by the foreign
-- keys fk_inventory_entry_lot_item and fk_stock_balance_lot_item, so it is not checked here.
SELECT r.company_id,
       r.id AS entity_id,
       r.table_name,
       v.violation
FROM (SELECT e.company_id, e.id, e.item_id, e.lot_id, 'kernel.inventory_entry' AS table_name FROM kernel.inventory_entry e
      UNION ALL
      SELECT b.company_id, b.id, b.item_id, b.lot_id, 'kernel.stock_balance' FROM kernel.stock_balance b) r
         JOIN kernel.item i ON i.id = r.item_id
         CROSS JOIN LATERAL (VALUES (i.lot_tracking = 'Required' AND r.lot_id IS NULL, 'row of a lot-tracked item without a lot'),
                                    (i.lot_tracking <> 'Required' AND r.lot_id IS NOT NULL, 'row with a lot of an item that is not lot-tracked')) v (broken, violation)
WHERE v.broken
ORDER BY 1, 3, 2;
