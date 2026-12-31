START TRANSACTION;
ALTER TABLE kernel.item_company ADD preferred_supplier_role_id uuid;

ALTER TABLE kernel.address ADD CONSTRAINT ak_address_id_party_id UNIQUE (id, party_id);

CREATE TABLE kernel.party_role (
    id uuid NOT NULL,
    party_id uuid NOT NULL,
    company_id uuid NOT NULL,
    role_type character varying(20) NOT NULL,
    status character varying(20) NOT NULL,
    currency character varying(3) NOT NULL,
    payment_terms_id uuid NOT NULL,
    party_posting_group character varying(20) NOT NULL,
    vat_status character varying(20) NOT NULL,
    incoterm character varying(3),
    incoterm_place character varying(100),
    default_bill_to_address_id uuid,
    default_ship_to_address_id uuid,
    complete_delivery_only boolean NOT NULL DEFAULT FALSE,
    over_delivery_tolerance_pct numeric(7,4) NOT NULL DEFAULT 0.0,
    valid_from date NOT NULL,
    valid_to date,
    created_at timestamp with time zone NOT NULL,
    created_by uuid NOT NULL,
    updated_at timestamp with time zone NOT NULL,
    updated_by uuid NOT NULL,
    version bigint NOT NULL DEFAULT 1,
    extension jsonb NOT NULL DEFAULT ('{}'::jsonb),
    CONSTRAINT pk_party_role PRIMARY KEY (id),
    CONSTRAINT ak_party_role_id_company_id UNIQUE (id, company_id),
    CONSTRAINT ak_party_role_party_company_role_type UNIQUE (party_id, company_id, role_type),
    CONSTRAINT ck_party_role_incoterm CHECK (incoterm IS NULL OR incoterm IN ('EXW', 'FCA', 'CPT', 'CIP', 'DAP', 'DPU', 'DDP', 'FAS', 'FOB', 'CFR', 'CIF')),
    CONSTRAINT ck_party_role_over_delivery_tolerance_pct CHECK (over_delivery_tolerance_pct BETWEEN 0 AND 100),
    CONSTRAINT ck_party_role_party_posting_group CHECK (party_posting_group IN ('Domestic', 'EU', 'NonEU')),
    CONSTRAINT ck_party_role_role_type CHECK (role_type IN ('Customer', 'Supplier', 'Carrier')),
    CONSTRAINT ck_party_role_status CHECK (status IN ('Active', 'Blocked', 'Inactive')),
    CONSTRAINT ck_party_role_validity CHECK (isfinite(valid_from) AND (valid_to IS NULL OR (isfinite(valid_to) AND valid_to > valid_from))),
    CONSTRAINT ck_party_role_vat_status CHECK (vat_status IN ('Registered', 'NotRegistered')),
    CONSTRAINT fk_party_role_company FOREIGN KEY (company_id) REFERENCES kernel.company (id) ON DELETE RESTRICT,
    CONSTRAINT fk_party_role_currency FOREIGN KEY (currency) REFERENCES kernel.currency (code) ON DELETE RESTRICT,
    CONSTRAINT fk_party_role_default_bill_to_address FOREIGN KEY (default_bill_to_address_id, party_id) REFERENCES kernel.address (id, party_id) ON DELETE RESTRICT,
    CONSTRAINT fk_party_role_default_ship_to_address FOREIGN KEY (default_ship_to_address_id, party_id) REFERENCES kernel.address (id, party_id) ON DELETE RESTRICT,
    CONSTRAINT fk_party_role_party FOREIGN KEY (party_id) REFERENCES kernel.party (id) ON DELETE RESTRICT,
    CONSTRAINT fk_party_role_payment_terms FOREIGN KEY (payment_terms_id) REFERENCES kernel.payment_terms (id) ON DELETE RESTRICT
);

CREATE INDEX ix_item_company_preferred_supplier_role ON kernel.item_company (preferred_supplier_role_id, company_id);

CREATE INDEX ix_party_role_company_id ON kernel.party_role (company_id);

CREATE INDEX ix_party_role_currency ON kernel.party_role (currency);

CREATE INDEX ix_party_role_default_bill_to_address ON kernel.party_role (default_bill_to_address_id, party_id);

CREATE INDEX ix_party_role_default_ship_to_address ON kernel.party_role (default_ship_to_address_id, party_id);

CREATE INDEX ix_party_role_payment_terms_id ON kernel.party_role (payment_terms_id);

ALTER TABLE kernel.item_company ADD CONSTRAINT fk_item_company_preferred_supplier FOREIGN KEY (preferred_supplier_role_id, company_id) REFERENCES kernel.party_role (id, company_id) ON DELETE RESTRICT;

ALTER TABLE kernel.party_role ENABLE ROW LEVEL SECURITY;

ALTER TABLE kernel.party_role FORCE ROW LEVEL SECURITY;

CREATE POLICY rls_migrator_all ON kernel.party_role AS PERMISSIVE FOR ALL TO themis_migrator USING (true) WITH CHECK (true);

CREATE POLICY rls_kernel_select ON kernel.party_role AS PERMISSIVE FOR SELECT TO themis_kernel USING (kernel.company_visible(company_id));

CREATE POLICY rls_kernel_insert ON kernel.party_role AS PERMISSIVE FOR INSERT TO themis_kernel WITH CHECK (kernel.company_writable(company_id));

CREATE POLICY rls_kernel_update ON kernel.party_role AS PERMISSIVE FOR UPDATE TO themis_kernel USING (kernel.company_writable(company_id)) WITH CHECK (kernel.company_writable(company_id));

CREATE POLICY rls_kernel_delete ON kernel.party_role AS PERMISSIVE FOR DELETE TO themis_kernel USING (kernel.company_writable(company_id));

GRANT SELECT, INSERT, UPDATE ON "kernel"."party_role" TO "themis_kernel";

INSERT INTO kernel.__ef_migrations_history ("MigrationId", "ProductVersion")
VALUES ('20261231122819_PartyRole', '10.0.16');

COMMIT;
