START TRANSACTION;
ALTER TABLE kernel.document_line ADD to_stock_status character varying(20);

CREATE TABLE kernel.stock_status_change (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    reason_code character varying(20),
    created_at timestamp with time zone NOT NULL,
    created_by uuid NOT NULL,
    updated_at timestamp with time zone NOT NULL,
    updated_by uuid NOT NULL,
    version bigint NOT NULL DEFAULT 1,
    extension jsonb NOT NULL DEFAULT ('{}'::jsonb),
    CONSTRAINT pk_stock_status_change PRIMARY KEY (id),
    CONSTRAINT ck_stock_status_change_reason_code CHECK (reason_code IS NULL OR reason_code IN ('QualityHold', 'Damaged', 'Release', 'Other')),
    CONSTRAINT fk_stock_status_change_document_company FOREIGN KEY (id, company_id) REFERENCES kernel.document (id, company_id) ON DELETE RESTRICT
);

ALTER TABLE kernel.document_line ADD CONSTRAINT ck_document_line_to_stock_status CHECK (to_stock_status IS NULL OR to_stock_status IN ('Available', 'Blocked'));

ALTER TABLE kernel.document_line ADD CONSTRAINT ck_document_line_to_stock_status_differs CHECK (to_stock_status IS NULL OR to_stock_status IS DISTINCT FROM stock_status);

CREATE UNIQUE INDEX "IX_stock_status_change_id_company_id" ON kernel.stock_status_change (id, company_id);

GRANT SELECT, INSERT, UPDATE ON "kernel"."stock_status_change" TO "themis_kernel";

INSERT INTO kernel.__ef_migrations_history ("MigrationId", "ProductVersion")
VALUES ('20261223151801_StockStatusChangeDocument', '10.0.16');

COMMIT;
