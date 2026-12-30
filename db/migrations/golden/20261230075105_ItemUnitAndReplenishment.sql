START TRANSACTION;
ALTER TABLE kernel.item_company ADD lead_time_days integer;

ALTER TABLE kernel.item_company ADD reorder_point numeric(20,6);

ALTER TABLE kernel.item_company ADD reorder_quantity numeric(20,6);

ALTER TABLE kernel.item_company ADD safety_stock numeric(20,6);

CREATE TABLE kernel.item_unit (
    id uuid NOT NULL,
    item_id uuid NOT NULL,
    unit_code character varying(40) NOT NULL,
    factor_to_base numeric(20,10) NOT NULL,
    for_sales boolean NOT NULL,
    for_purchase boolean NOT NULL,
    created_at timestamp with time zone NOT NULL,
    created_by uuid NOT NULL,
    updated_at timestamp with time zone NOT NULL,
    updated_by uuid NOT NULL,
    version bigint NOT NULL DEFAULT 1,
    extension jsonb NOT NULL DEFAULT ('{}'::jsonb),
    CONSTRAINT pk_item_unit PRIMARY KEY (id),
    CONSTRAINT ak_item_unit_item_unit_code UNIQUE (item_id, unit_code),
    CONSTRAINT ck_item_unit_factor_to_base_positive CHECK (factor_to_base > 0 AND factor_to_base <> 'NaN'::numeric),
    CONSTRAINT ck_item_unit_purposes CHECK (for_sales OR for_purchase),
    CONSTRAINT fk_item_unit_item FOREIGN KEY (item_id) REFERENCES kernel.item (id) ON DELETE RESTRICT
);

GRANT SELECT, INSERT, UPDATE ON "kernel"."item_unit" TO "themis_kernel";

CREATE INDEX ix_item_company_item_default_purchase_unit ON kernel.item_company (item_id, default_purchase_unit);

ALTER TABLE kernel.item_company ADD CONSTRAINT ck_item_company_lead_time_days CHECK (lead_time_days IS NULL OR lead_time_days BETWEEN 0 AND 3650);

ALTER TABLE kernel.item_company ADD CONSTRAINT ck_item_company_reorder_point CHECK (reorder_point IS NULL OR (reorder_point >= 0 AND reorder_point <> 'NaN'::numeric));

ALTER TABLE kernel.item_company ADD CONSTRAINT ck_item_company_reorder_quantity CHECK (reorder_quantity IS NULL OR (reorder_quantity >= 0 AND reorder_quantity <> 'NaN'::numeric));

ALTER TABLE kernel.item_company ADD CONSTRAINT ck_item_company_safety_stock CHECK (safety_stock IS NULL OR (safety_stock >= 0 AND safety_stock <> 'NaN'::numeric));

ALTER TABLE kernel.item_company ADD CONSTRAINT fk_item_company_default_purchase_unit FOREIGN KEY (item_id, default_purchase_unit) REFERENCES kernel.item_unit (item_id, unit_code) ON DELETE RESTRICT;

INSERT INTO kernel.__ef_migrations_history ("MigrationId", "ProductVersion")
VALUES ('20261230075105_ItemUnitAndReplenishment', '10.0.16');

COMMIT;
