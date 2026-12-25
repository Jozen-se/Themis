START TRANSACTION;
ALTER TABLE kernel.role_assignment DROP CONSTRAINT ck_role_assignment_validity;

ALTER TABLE kernel.user_account ADD anonymised_at timestamp with time zone;

ALTER TABLE kernel.role ADD is_system boolean NOT NULL DEFAULT FALSE;

CREATE TABLE kernel.master_data_domain (
    id uuid NOT NULL,
    code character varying(40) NOT NULL,
    owner_role_id uuid NOT NULL,
    created_at timestamp with time zone NOT NULL,
    created_by uuid NOT NULL,
    updated_at timestamp with time zone NOT NULL,
    updated_by uuid NOT NULL,
    version bigint NOT NULL DEFAULT 1,
    extension jsonb NOT NULL DEFAULT ('{}'::jsonb),
    CONSTRAINT pk_master_data_domain PRIMARY KEY (id),
    CONSTRAINT ck_master_data_domain_code CHECK (code IN ('ORGANISATION', 'CHART_OF_ACCOUNTS', 'PARTY', 'ITEM', 'POSTING_PROFILE')),
    CONSTRAINT fk_master_data_domain_owner_role FOREIGN KEY (owner_role_id) REFERENCES kernel.role (id) ON DELETE RESTRICT
);

ALTER TABLE kernel.user_account ADD CONSTRAINT ck_user_account_anonymised CHECK (anonymised_at IS NULL OR (status = 'Disabled' AND email IS NULL));

ALTER TABLE kernel.role_assignment ADD CONSTRAINT ck_role_assignment_validity CHECK (valid_to IS NULL OR valid_to >= valid_from);

CREATE INDEX ix_master_data_domain_owner_role ON kernel.master_data_domain (owner_role_id);

CREATE UNIQUE INDEX ux_master_data_domain_code ON kernel.master_data_domain (code);

DO $$
BEGIN
    IF (SELECT count(*) FROM kernel.installation) > 1 THEN
        RAISE EXCEPTION 'kernel.installation holds more than one row; a database holds one installation (D-78)';
    END IF;
END
$$;

CREATE UNIQUE INDEX ux_installation_single ON kernel.installation ((true));

GRANT SELECT, INSERT ON "kernel"."master_data_domain" TO "themis_kernel";

GRANT DELETE ON "kernel"."role_permission" TO "themis_kernel";

INSERT INTO kernel.__ef_migrations_history ("MigrationId", "ProductVersion")
VALUES ('20261225202242_UsersRolesAndInstallation', '10.0.16');

COMMIT;
