START TRANSACTION;
DO $$ BEGIN IF EXISTS (SELECT 1 FROM kernel.number_series WHERE scope = 'PerFiscalYear' AND document_type <> 'JOURNAL_ENTRY') THEN RAISE EXCEPTION 'A PerFiscalYear number series of a type other than JOURNAL_ENTRY exists; only the JOURNAL_ENTRY template is an approved data change (step 6 brief).'; END IF; END $$;

ALTER TABLE kernel.number_series ADD prefix_template text NULL;

UPDATE kernel.number_series SET prefix_template = 'JE{fiscal_year}-' WHERE document_type = 'JOURNAL_ENTRY';

ALTER TABLE kernel.number_series ADD CONSTRAINT ck_number_series_prefix_template CHECK (CASE WHEN scope = 'PerFiscalYear' THEN prefix_template IS NOT NULL AND length(prefix_template) - length(replace(prefix_template, '{fiscal_year}', '')) = 13 ELSE prefix_template IS NULL END);

INSERT INTO kernel.__ef_migrations_history ("MigrationId", "ProductVersion")
VALUES ('20261217224841_NumberSeriesPrefixTemplate', '10.0.16');

COMMIT;
