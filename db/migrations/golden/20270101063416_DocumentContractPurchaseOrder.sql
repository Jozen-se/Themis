START TRANSACTION;
ALTER TABLE kernel.document_type_status ADD open boolean NOT NULL DEFAULT FALSE;

WITH changed AS (UPDATE kernel.document_type_status SET open = true, updated_at = now(), updated_by = '00000000-0000-7000-8000-000000000001', version = version + 1 WHERE status = 'Draft' AND document_type IN ('INVENTORY_ADJUSTMENT', 'STOCK_STATUS_CHANGE', 'MANUAL_JOURNAL') RETURNING id) INSERT INTO kernel.audit_event (id, command_id, occurred_at, user_id, command_name, entity_type, entity_id, changes) SELECT gen_random_uuid(), '00000000-0000-7000-8000-000000000e00', now(), '00000000-0000-7000-8000-000000000001', 'SYSTEM.MIGRATE', 'DocumentTypeStatus', id, jsonb_build_object('open', jsonb_build_object('before', 'False', 'after', 'True')) FROM changed;

CREATE TABLE kernel.document_link (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    from_line_id uuid NOT NULL,
    to_line_id uuid NOT NULL,
    link_type character varying(20) NOT NULL,
    quantity_base numeric(20,6) NOT NULL,
    amount numeric(20,4),
    created_at timestamp with time zone NOT NULL,
    created_by uuid NOT NULL,
    updated_at timestamp with time zone NOT NULL,
    updated_by uuid NOT NULL,
    version bigint NOT NULL DEFAULT 1,
    extension jsonb NOT NULL DEFAULT ('{}'::jsonb),
    CONSTRAINT pk_document_link PRIMARY KEY (id),
    CONSTRAINT ck_document_link_lines_differ CHECK (from_line_id <> to_line_id),
    CONSTRAINT ck_document_link_quantity_base CHECK (quantity_base > 0),
    CONSTRAINT ck_document_link_type CHECK (link_type IN ('Fulfils', 'Bills', 'Corrects', 'Returns')),
    CONSTRAINT fk_document_link_from_line_company FOREIGN KEY (from_line_id, company_id) REFERENCES kernel.document_line (id, company_id) ON DELETE RESTRICT,
    CONSTRAINT fk_document_link_to_line_company FOREIGN KEY (to_line_id, company_id) REFERENCES kernel.document_line (id, company_id) ON DELETE RESTRICT
);

CREATE INDEX "IX_document_link_from_line_id_company_id" ON kernel.document_link (from_line_id, company_id);

CREATE INDEX "IX_document_link_to_line_id_company_id" ON kernel.document_link (to_line_id, company_id);

CREATE UNIQUE INDEX ux_document_link_lines_type ON kernel.document_link (from_line_id, to_line_id, link_type);

ALTER TABLE kernel.document_link ENABLE ROW LEVEL SECURITY;

ALTER TABLE kernel.document_link FORCE ROW LEVEL SECURITY;

CREATE POLICY rls_migrator_all ON kernel.document_link AS PERMISSIVE FOR ALL TO themis_migrator USING (true) WITH CHECK (true);

CREATE POLICY rls_kernel_select ON kernel.document_link AS PERMISSIVE FOR SELECT TO themis_kernel USING (kernel.company_visible(company_id));

CREATE POLICY rls_kernel_insert ON kernel.document_link AS PERMISSIVE FOR INSERT TO themis_kernel WITH CHECK (kernel.company_writable(company_id));

CREATE POLICY rls_kernel_update ON kernel.document_link AS PERMISSIVE FOR UPDATE TO themis_kernel USING (kernel.company_writable(company_id)) WITH CHECK (kernel.company_writable(company_id));

CREATE POLICY rls_kernel_delete ON kernel.document_link AS PERMISSIVE FOR DELETE TO themis_kernel USING (kernel.company_writable(company_id));

GRANT SELECT, INSERT, UPDATE ON "kernel"."document_link" TO "themis_kernel";

ALTER TABLE kernel.document ADD COLUMN party_role_id uuid, ADD COLUMN exchange_rate numeric(20,10), ADD COLUMN bill_to_snapshot jsonb, ADD COLUMN ship_to_snapshot jsonb, ADD COLUMN party_address_snapshot jsonb, ADD CONSTRAINT ck_document_exchange_rate CHECK (exchange_rate IS NULL OR exchange_rate > 0), ADD CONSTRAINT ck_document_snapshots CHECK ((bill_to_snapshot IS NULL OR jsonb_typeof(bill_to_snapshot) = 'object') AND (ship_to_snapshot IS NULL OR jsonb_typeof(ship_to_snapshot) = 'object') AND (party_address_snapshot IS NULL OR jsonb_typeof(party_address_snapshot) = 'object')), ADD CONSTRAINT fk_document_party_role_company FOREIGN KEY (party_role_id, company_id) REFERENCES kernel.party_role (id, company_id) ON DELETE RESTRICT;

CREATE INDEX "IX_document_party_role_id_company_id" ON kernel.document (party_role_id, company_id);

ALTER TABLE kernel.document_line DROP CONSTRAINT fk_document_line_unit, DROP CONSTRAINT ck_document_line_account_line_item_fields, ADD COLUMN unit_price numeric(20,6), ADD COLUMN price_unit_qty numeric(20,6), ADD COLUMN discount_pct numeric(7,4), ADD COLUMN line_net_amount numeric(20,4), ADD COLUMN open_quantity_base numeric(20,6), ADD CONSTRAINT ck_document_line_account_line_item_fields CHECK (line_type <> 'Account' OR (item_id IS NULL AND quantity IS NULL AND unit_code IS NULL AND quantity_base IS NULL AND warehouse_id IS NULL AND lot_id IS NULL AND stock_status IS NULL AND to_stock_status IS NULL AND entered_unit_cost IS NULL AND unit_cost IS NULL AND cost_amount IS NULL AND unit_price IS NULL AND price_unit_qty IS NULL AND discount_pct IS NULL AND line_net_amount IS NULL AND open_quantity_base IS NULL)), ADD CONSTRAINT ck_document_line_unit_price CHECK (unit_price IS NULL OR unit_price >= 0), ADD CONSTRAINT ck_document_line_price_unit_qty CHECK (price_unit_qty IS NULL OR price_unit_qty > 0), ADD CONSTRAINT ck_document_line_discount_pct CHECK (discount_pct IS NULL OR discount_pct BETWEEN 0 AND 100), ADD CONSTRAINT ck_document_line_open_quantity_base CHECK (open_quantity_base IS NULL OR open_quantity_base >= 0);

DROP INDEX kernel."IX_document_line_unit_code";

INSERT INTO kernel.__ef_migrations_history ("MigrationId", "ProductVersion")
VALUES ('20270101063416_DocumentContractPurchaseOrder', '10.0.16');

COMMIT;
