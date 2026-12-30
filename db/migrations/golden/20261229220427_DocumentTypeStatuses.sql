START TRANSACTION;
CREATE TABLE kernel.document_type_status (
    id uuid NOT NULL,
    document_type character varying(40) NOT NULL,
    status character varying(20) NOT NULL,
    created_at timestamp with time zone NOT NULL,
    created_by uuid NOT NULL,
    updated_at timestamp with time zone NOT NULL,
    updated_by uuid NOT NULL,
    version bigint NOT NULL DEFAULT 1,
    extension jsonb NOT NULL DEFAULT ('{}'::jsonb),
    CONSTRAINT pk_document_type_status PRIMARY KEY (id),
    CONSTRAINT ak_document_type_status_type_status UNIQUE (document_type, status),
    CONSTRAINT fk_document_type_status_type FOREIGN KEY (document_type) REFERENCES kernel.document_type (code) ON DELETE RESTRICT
);

GRANT SELECT ON "kernel"."document_type_status" TO "themis_kernel";

WITH added AS (INSERT INTO kernel.document_type_status (id, document_type, status, created_at, created_by, updated_at, updated_by) SELECT gen_random_uuid(), t.code, s.status, now(), '00000000-0000-7000-8000-000000000001', now(), '00000000-0000-7000-8000-000000000001' FROM kernel.document_type t CROSS JOIN (VALUES ('Draft'), ('Posted'), ('Discarded'), ('Reversed')) AS s(status) WHERE t.code IN ('INVENTORY_ADJUSTMENT', 'STOCK_STATUS_CHANGE', 'MANUAL_JOURNAL') RETURNING id, document_type, status) INSERT INTO kernel.audit_event (id, command_id, occurred_at, user_id, command_name, entity_type, entity_id, changes) SELECT gen_random_uuid(), '00000000-0000-7000-8000-000000000d00', now(), '00000000-0000-7000-8000-000000000001', 'SYSTEM.MIGRATE', 'DocumentTypeStatus', id, jsonb_build_object('documentType', jsonb_build_object('before', NULL, 'after', document_type), 'status', jsonb_build_object('before', NULL, 'after', status)) FROM added;

ALTER TABLE kernel.document_transition DROP CONSTRAINT ck_document_transition_from_status;

ALTER TABLE kernel.document_transition DROP CONSTRAINT ck_document_transition_to_status;

DROP INDEX kernel.ux_document_transition_type_command_from;

ALTER TABLE kernel.document_transition ALTER COLUMN from_status DROP NOT NULL;

CREATE UNIQUE INDEX ux_document_transition_type_command_from ON kernel.document_transition (document_type, command, from_status) NULLS NOT DISTINCT;

CREATE INDEX "IX_document_transition_document_type_from_status" ON kernel.document_transition (document_type, from_status);

CREATE INDEX "IX_document_transition_document_type_to_status" ON kernel.document_transition (document_type, to_status);

ALTER TABLE kernel.document_transition ADD CONSTRAINT fk_document_transition_from_status FOREIGN KEY (document_type, from_status) REFERENCES kernel.document_type_status (document_type, status) ON DELETE RESTRICT;

ALTER TABLE kernel.document_transition ADD CONSTRAINT fk_document_transition_to_status FOREIGN KEY (document_type, to_status) REFERENCES kernel.document_type_status (document_type, status) ON DELETE RESTRICT;

CREATE INDEX "IX_document_document_type_status" ON kernel.document (document_type, status);

ALTER TABLE kernel.document ADD CONSTRAINT fk_document_type_status FOREIGN KEY (document_type, status) REFERENCES kernel.document_type_status (document_type, status) ON DELETE RESTRICT;

DROP INDEX kernel."IX_document_document_type";

ALTER TABLE kernel.document DROP CONSTRAINT ck_document_status;

INSERT INTO kernel.__ef_migrations_history ("MigrationId", "ProductVersion")
VALUES ('20261229220427_DocumentTypeStatuses', '10.0.16');

COMMIT;
