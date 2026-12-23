START TRANSACTION;
DROP INDEX kernel."IX_journal_entry_reversal_of_entry_id";

DROP INDEX kernel."IX_inventory_entry_reversal_of_entry_id";

ALTER TABLE kernel.document ADD reason text;

ALTER TABLE kernel.document ADD reversal_posting_date date;

ALTER TABLE kernel.document ADD reversed_at timestamp with time zone;

ALTER TABLE kernel.document ADD reversed_by uuid;

CREATE UNIQUE INDEX ux_journal_entry_reversal_of ON kernel.journal_entry (reversal_of_entry_id) WHERE reversal_of_entry_id IS NOT NULL;

CREATE UNIQUE INDEX ux_inventory_entry_reversal_of ON kernel.inventory_entry (reversal_of_entry_id) WHERE reversal_of_entry_id IS NOT NULL;

ALTER TABLE kernel.document ADD CONSTRAINT ck_document_reversal CHECK ((status = 'Reversed') = (reversed_at IS NOT NULL) AND (status = 'Reversed') = (reversed_by IS NOT NULL) AND (status = 'Reversed') = (reversal_posting_date IS NOT NULL));

INSERT INTO kernel.__ef_migrations_history ("MigrationId", "ProductVersion")
VALUES ('20261223030023_ReversalFieldsAndUniqueLinks', '10.0.16');

COMMIT;
