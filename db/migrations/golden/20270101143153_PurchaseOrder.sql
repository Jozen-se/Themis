DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM pg_namespace WHERE nspname = 'purchasing') THEN
        CREATE SCHEMA purchasing;
    END IF;
END $EF$;
CREATE TABLE IF NOT EXISTS purchasing.__ef_migrations_history (
    "MigrationId" character varying(150) NOT NULL,
    "ProductVersion" character varying(32) NOT NULL,
    CONSTRAINT "PK___ef_migrations_history" PRIMARY KEY ("MigrationId")
);

START TRANSACTION;
DO $EF$
BEGIN
    IF NOT EXISTS(SELECT 1 FROM pg_namespace WHERE nspname = 'purchasing') THEN
        CREATE SCHEMA purchasing;
    END IF;
END $EF$;

CREATE TABLE purchasing.purchase_order (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    requested_receipt_date date,
    incoterm character varying(3),
    incoterm_place uuid,
    payment_terms_id uuid,
    supplier_address_id uuid,
    released_at timestamp with time zone,
    created_at timestamp with time zone NOT NULL,
    created_by uuid NOT NULL,
    updated_at timestamp with time zone NOT NULL,
    updated_by uuid NOT NULL,
    version bigint NOT NULL DEFAULT 1,
    extension jsonb NOT NULL DEFAULT ('{}'::jsonb),
    CONSTRAINT pk_purchase_order PRIMARY KEY (id),
    CONSTRAINT ak_purchase_order_id_company_id UNIQUE (id, company_id),
    CONSTRAINT ck_purchase_order_dates_finite CHECK ((requested_receipt_date IS NULL OR isfinite(requested_receipt_date)) AND (released_at IS NULL OR isfinite(released_at))),
    CONSTRAINT ck_purchase_order_incoterm CHECK (incoterm IS NULL OR incoterm IN ('EXW', 'FCA', 'CPT', 'CIP', 'DAP', 'DPU', 'DDP', 'FAS', 'FOB', 'CFR', 'CIF')),
    CONSTRAINT fk_purchase_order_document_company FOREIGN KEY (id, company_id) REFERENCES kernel.document (id, company_id) ON DELETE RESTRICT,
    CONSTRAINT fk_purchase_order_payment_terms FOREIGN KEY (payment_terms_id) REFERENCES kernel.payment_terms (id) ON DELETE RESTRICT,
    CONSTRAINT fk_purchase_order_supplier_address FOREIGN KEY (supplier_address_id) REFERENCES kernel.address (id) ON DELETE RESTRICT
);

CREATE TABLE purchasing.purchase_order_line (
    id uuid NOT NULL,
    purchase_order_id uuid NOT NULL,
    company_id uuid NOT NULL,
    expected_date date,
    over_receipt_tolerance_pct numeric(7,4),
    supplier_item_number character varying(40),
    created_at timestamp with time zone NOT NULL,
    created_by uuid NOT NULL,
    updated_at timestamp with time zone NOT NULL,
    updated_by uuid NOT NULL,
    version bigint NOT NULL DEFAULT 1,
    extension jsonb NOT NULL DEFAULT ('{}'::jsonb),
    CONSTRAINT pk_purchase_order_line PRIMARY KEY (id),
    CONSTRAINT ak_purchase_order_line_id_company_id UNIQUE (id, company_id),
    CONSTRAINT ck_purchase_order_line_expected_date_finite CHECK (expected_date IS NULL OR isfinite(expected_date)),
    CONSTRAINT ck_purchase_order_line_over_receipt_tolerance_pct CHECK (over_receipt_tolerance_pct IS NULL OR over_receipt_tolerance_pct BETWEEN 0 AND 100),
    CONSTRAINT ck_purchase_order_line_supplier_item_number CHECK (supplier_item_number IS NULL OR btrim(supplier_item_number) <> ''),
    CONSTRAINT fk_purchase_order_line_document_line_company FOREIGN KEY (id, company_id) REFERENCES kernel.document_line (id, company_id) ON DELETE RESTRICT,
    CONSTRAINT fk_purchase_order_line_order_company FOREIGN KEY (purchase_order_id, company_id) REFERENCES purchasing.purchase_order (id, company_id) ON DELETE RESTRICT
);

CREATE INDEX ix_purchase_order_payment_terms_id ON purchasing.purchase_order (payment_terms_id);

CREATE INDEX ix_purchase_order_supplier_address_id ON purchasing.purchase_order (supplier_address_id);

CREATE INDEX ix_purchase_order_line_order ON purchasing.purchase_order_line (purchase_order_id, company_id);

ALTER TABLE purchasing.purchase_order ENABLE ROW LEVEL SECURITY;

ALTER TABLE purchasing.purchase_order FORCE ROW LEVEL SECURITY;

CREATE POLICY rls_migrator_all ON purchasing.purchase_order AS PERMISSIVE FOR ALL TO themis_migrator USING (true) WITH CHECK (true);

CREATE POLICY rls_purchasing_select ON purchasing.purchase_order AS PERMISSIVE FOR SELECT TO themis_purchasing USING (kernel.company_visible(company_id));

CREATE POLICY rls_purchasing_insert ON purchasing.purchase_order AS PERMISSIVE FOR INSERT TO themis_purchasing WITH CHECK (kernel.company_writable(company_id));

CREATE POLICY rls_purchasing_update ON purchasing.purchase_order AS PERMISSIVE FOR UPDATE TO themis_purchasing USING (kernel.company_writable(company_id)) WITH CHECK (kernel.company_writable(company_id));

CREATE POLICY rls_purchasing_delete ON purchasing.purchase_order AS PERMISSIVE FOR DELETE TO themis_purchasing USING (kernel.company_writable(company_id));

ALTER TABLE purchasing.purchase_order_line ENABLE ROW LEVEL SECURITY;

ALTER TABLE purchasing.purchase_order_line FORCE ROW LEVEL SECURITY;

CREATE POLICY rls_migrator_all ON purchasing.purchase_order_line AS PERMISSIVE FOR ALL TO themis_migrator USING (true) WITH CHECK (true);

CREATE POLICY rls_purchasing_select ON purchasing.purchase_order_line AS PERMISSIVE FOR SELECT TO themis_purchasing USING (kernel.company_visible(company_id));

CREATE POLICY rls_purchasing_insert ON purchasing.purchase_order_line AS PERMISSIVE FOR INSERT TO themis_purchasing WITH CHECK (kernel.company_writable(company_id));

CREATE POLICY rls_purchasing_update ON purchasing.purchase_order_line AS PERMISSIVE FOR UPDATE TO themis_purchasing USING (kernel.company_writable(company_id)) WITH CHECK (kernel.company_writable(company_id));

CREATE POLICY rls_purchasing_delete ON purchasing.purchase_order_line AS PERMISSIVE FOR DELETE TO themis_purchasing USING (kernel.company_writable(company_id));

GRANT SELECT, INSERT, UPDATE ON "purchasing"."purchase_order" TO "themis_purchasing";

GRANT SELECT, INSERT, UPDATE ON "purchasing"."purchase_order_line" TO "themis_purchasing";

GRANT EXECUTE ON FUNCTION kernel.company_visible(uuid), kernel.company_writable(uuid) TO themis_purchasing;

INSERT INTO purchasing.__ef_migrations_history ("MigrationId", "ProductVersion")
VALUES ('20270101143153_PurchaseOrder', '10.0.16');

COMMIT;
