START TRANSACTION;
DROP INDEX kernel."IX_audit_event_user_id";

DROP INDEX kernel.ix_audit_event_entity;

CREATE INDEX ix_audit_event_command_time ON kernel.audit_event (command_id, occurred_at, id);

CREATE INDEX ix_audit_event_entity_time ON kernel.audit_event (entity_type, entity_id, occurred_at, id);

CREATE INDEX ix_audit_event_user_time ON kernel.audit_event (user_id, occurred_at, id);

GRANT INSERT ON "kernel"."sod_conflict" TO "themis_kernel";

GRANT UPDATE ("owner_role_id", "version", "updated_at", "updated_by") ON "kernel"."master_data_domain" TO "themis_kernel";

INSERT INTO kernel.__ef_migrations_history ("MigrationId", "ProductVersion")
VALUES ('20261225223927_ConflictPairsDomainsAndAuditQuery', '10.0.16');

COMMIT;
