START TRANSACTION;
ALTER TABLE kernel.document_line ADD account_id uuid;

ALTER TABLE kernel.document_line ADD amount numeric(20,4);

CREATE TABLE kernel.manual_journal (
    id uuid NOT NULL,
    company_id uuid NOT NULL,
    description character varying(200) NOT NULL,
    created_at timestamp with time zone NOT NULL,
    created_by uuid NOT NULL,
    updated_at timestamp with time zone NOT NULL,
    updated_by uuid NOT NULL,
    version bigint NOT NULL DEFAULT 1,
    extension jsonb NOT NULL DEFAULT ('{}'::jsonb),
    CONSTRAINT pk_manual_journal PRIMARY KEY (id),
    CONSTRAINT fk_manual_journal_document_company FOREIGN KEY (id, company_id) REFERENCES kernel.document (id, company_id) ON DELETE RESTRICT
);

CREATE INDEX "IX_document_line_account_id" ON kernel.document_line (account_id);

ALTER TABLE kernel.document_line ADD CONSTRAINT ck_document_line_account_line CHECK ((line_type = 'Account') = (account_id IS NOT NULL) AND (line_type = 'Account') = (amount IS NOT NULL));

ALTER TABLE kernel.document_line ADD CONSTRAINT ck_document_line_amount CHECK (amount IS NULL OR amount <> 0);

CREATE UNIQUE INDEX "IX_manual_journal_id_company_id" ON kernel.manual_journal (id, company_id);

ALTER TABLE kernel.document_line ADD CONSTRAINT fk_document_line_account FOREIGN KEY (account_id) REFERENCES kernel.account (id) ON DELETE RESTRICT;

GRANT SELECT, INSERT, UPDATE ON "kernel"."manual_journal" TO "themis_kernel";

INSERT INTO kernel.__ef_migrations_history ("MigrationId", "ProductVersion")
VALUES ('20261223221544_ManualJournalDocument', '10.0.16');

COMMIT;
