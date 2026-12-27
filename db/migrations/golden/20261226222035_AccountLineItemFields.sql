START TRANSACTION;
ALTER TABLE kernel.document_line ADD CONSTRAINT ck_document_line_account_line_item_fields CHECK (line_type <> 'Account' OR (item_id IS NULL AND quantity IS NULL AND unit_code IS NULL AND quantity_base IS NULL AND warehouse_id IS NULL AND lot_id IS NULL AND stock_status IS NULL AND to_stock_status IS NULL AND entered_unit_cost IS NULL AND unit_cost IS NULL AND cost_amount IS NULL));

INSERT INTO kernel.__ef_migrations_history ("MigrationId", "ProductVersion")
VALUES ('20261226222035_AccountLineItemFields', '10.0.16');

COMMIT;
