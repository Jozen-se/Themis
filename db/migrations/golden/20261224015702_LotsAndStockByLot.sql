START TRANSACTION;
ALTER TABLE kernel.stock_balance DROP CONSTRAINT ck_stock_balance_lot_id;

ALTER TABLE kernel.inventory_entry DROP CONSTRAINT ck_inventory_entry_lot_id;

ALTER TABLE kernel.document_line ADD lot_id uuid;

CREATE TABLE kernel.lot (
    id uuid NOT NULL,
    item_id uuid NOT NULL,
    lot_number character varying(40) NOT NULL,
    heat_number character varying(100),
    supplier_lot_number character varying(100),
    manufactured_on date,
    expires_on date,
    status character varying(20) NOT NULL,
    created_at timestamp with time zone NOT NULL,
    created_by uuid NOT NULL,
    updated_at timestamp with time zone NOT NULL,
    updated_by uuid NOT NULL,
    version bigint NOT NULL DEFAULT 1,
    extension jsonb NOT NULL DEFAULT ('{}'::jsonb),
    CONSTRAINT pk_lot PRIMARY KEY (id),
    CONSTRAINT ak_lot_id_item_id UNIQUE (id, item_id),
    CONSTRAINT ck_lot_status CHECK (status IN ('Released', 'Blocked')),
    CONSTRAINT fk_lot_item FOREIGN KEY (item_id) REFERENCES kernel.item (id) ON DELETE RESTRICT
);

CREATE INDEX "IX_stock_balance_lot_id_item_id" ON kernel.stock_balance (lot_id, item_id);

CREATE INDEX "IX_inventory_entry_lot_id_item_id" ON kernel.inventory_entry (lot_id, item_id);

CREATE INDEX "IX_document_line_lot_id_item_id" ON kernel.document_line (lot_id, item_id);

ALTER TABLE kernel.document_line ADD CONSTRAINT ck_document_line_lot_item CHECK (lot_id IS NULL OR item_id IS NOT NULL);

CREATE UNIQUE INDEX ux_lot_item_lot_number ON kernel.lot (item_id, lot_number);

ALTER TABLE kernel.document_line ADD CONSTRAINT fk_document_line_lot_item FOREIGN KEY (lot_id, item_id) REFERENCES kernel.lot (id, item_id) ON DELETE RESTRICT;

ALTER TABLE kernel.inventory_entry ADD CONSTRAINT fk_inventory_entry_lot_item FOREIGN KEY (lot_id, item_id) REFERENCES kernel.lot (id, item_id) ON DELETE RESTRICT;

ALTER TABLE kernel.stock_balance ADD CONSTRAINT fk_stock_balance_lot_item FOREIGN KEY (lot_id, item_id) REFERENCES kernel.lot (id, item_id) ON DELETE RESTRICT;

CREATE VIEW reporting.stock_by_lot AS
SELECT b.company_id,
       c.code AS company_code,
       b.item_id,
       i.item_number,
       i.description AS item_description,
       b.warehouse_id,
       w.code AS warehouse_code,
       b.lot_id,
       l.lot_number,
       l.status AS lot_status,
       b.stock_status,
       i.base_unit AS unit_code,
       b.on_hand_base AS on_hand
FROM kernel.stock_balance b
JOIN kernel.company c ON c.id = b.company_id
JOIN kernel.item i ON i.id = b.item_id
JOIN kernel.warehouse w ON w.id = b.warehouse_id
LEFT JOIN kernel.lot l ON l.id = b.lot_id
WHERE b.on_hand_base <> 0

COMMENT ON VIEW reporting.stock_by_lot IS 'Current stock quantity per company, item, warehouse, lot and stock status with the status of the lot (D-76), from the balance cache; the lot is empty for stock without one, and rows without stock are left out. It has no value: cost is per company and item (R-INV-05).'

GRANT SELECT, INSERT, UPDATE ON "kernel"."lot" TO "themis_kernel";

GRANT SELECT ON "reporting"."stock_by_lot" TO "themis_reporting";

INSERT INTO kernel.__ef_migrations_history ("MigrationId", "ProductVersion")
VALUES ('20261224015702_LotsAndStockByLot', '10.0.16');

COMMIT;
