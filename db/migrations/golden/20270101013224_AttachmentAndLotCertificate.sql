START TRANSACTION;
ALTER TABLE kernel.lot ADD certificate_attachment_id uuid;

CREATE TABLE kernel.attachment (
    id uuid NOT NULL,
    owner_type character varying(40) NOT NULL,
    owner_id uuid,
    company_id uuid,
    file_name character varying(200) NOT NULL,
    media_type character varying(100) NOT NULL,
    size_bytes bigint NOT NULL,
    sha256 character varying(64) NOT NULL,
    storage_key character varying(200) NOT NULL,
    classification character varying(20) NOT NULL,
    created_at timestamp with time zone NOT NULL,
    created_by uuid NOT NULL,
    bound_at timestamp with time zone,
    bound_by uuid,
    CONSTRAINT pk_attachment PRIMARY KEY (id),
    CONSTRAINT ak_attachment_storage_key UNIQUE (storage_key),
    CONSTRAINT ck_attachment_bound CHECK ((owner_id IS NULL) = (bound_at IS NULL) AND (owner_id IS NULL) = (bound_by IS NULL)),
    CONSTRAINT ck_attachment_classification CHECK (classification IN ('Internal', 'Customer')),
    CONSTRAINT ck_attachment_file_name CHECK (btrim(file_name) <> ''),
    CONSTRAINT ck_attachment_media_type CHECK (media_type IN ('application/pdf', 'image/png', 'image/jpeg', 'image/tiff')),
    CONSTRAINT ck_attachment_owner_type CHECK (owner_type IN ('Lot')),
    CONSTRAINT ck_attachment_sha256 CHECK (sha256 ~ '^[0-9a-f]{64}$'),
    CONSTRAINT ck_attachment_size_bytes CHECK (size_bytes > 0),
    CONSTRAINT fk_attachment_company FOREIGN KEY (company_id) REFERENCES kernel.company (id) ON DELETE RESTRICT
);

CREATE TABLE kernel.attachment_content (
    attachment_id uuid NOT NULL,
    company_id uuid,
    content bytea NOT NULL,
    CONSTRAINT pk_attachment_content PRIMARY KEY (attachment_id),
    CONSTRAINT fk_attachment_content_attachment FOREIGN KEY (attachment_id) REFERENCES kernel.attachment (id) ON DELETE RESTRICT,
    CONSTRAINT fk_attachment_content_company FOREIGN KEY (company_id) REFERENCES kernel.company (id) ON DELETE RESTRICT
);

CREATE INDEX ix_lot_certificate_attachment_id ON kernel.lot (certificate_attachment_id);

CREATE INDEX ix_attachment_company_id ON kernel.attachment (company_id);

CREATE INDEX ix_attachment_owner ON kernel.attachment (owner_type, owner_id, created_at, id);

CREATE INDEX ix_attachment_content_company_id ON kernel.attachment_content (company_id);

ALTER TABLE kernel.lot ADD CONSTRAINT fk_lot_certificate_attachment FOREIGN KEY (certificate_attachment_id) REFERENCES kernel.attachment (id) ON DELETE RESTRICT;

CREATE FUNCTION kernel.attachment_bind_only() RETURNS trigger
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = pg_catalog, kernel, pg_temp
AS $$
BEGIN
    IF TG_OP = 'UPDATE' THEN
        IF NEW IS NOT DISTINCT FROM OLD THEN
            RETURN NEW;
        END IF;

        IF OLD.owner_id IS NULL AND OLD.bound_at IS NULL AND OLD.bound_by IS NULL
            AND NEW.owner_id IS NOT NULL AND NEW.bound_at IS NOT NULL AND NEW.bound_by IS NOT NULL
            AND NEW.id = OLD.id
            AND NEW.owner_type = OLD.owner_type
            AND NEW.company_id IS NOT DISTINCT FROM OLD.company_id
            AND NEW.file_name = OLD.file_name
            AND NEW.media_type = OLD.media_type
            AND NEW.size_bytes = OLD.size_bytes
            AND NEW.sha256 = OLD.sha256
            AND NEW.storage_key = OLD.storage_key
            AND NEW.classification = OLD.classification
            AND NEW.created_at = OLD.created_at
            AND NEW.created_by = OLD.created_by THEN
            RETURN NEW;
        END IF;
    END IF;

    RAISE EXCEPTION 'kernel.attachment allows only the one-time bind of an unbound attachment to its owner: % refused (R-ATT-01, D-60)', TG_OP
        USING ERRCODE = '23514', CONSTRAINT = 'ct_attachment_immutable', TABLE = TG_TABLE_NAME, SCHEMA = TG_TABLE_SCHEMA;
    RETURN NULL;
END
$$;

ALTER FUNCTION kernel.attachment_bind_only() OWNER TO themis_migrator;

CREATE TRIGGER tr_attachment_immutable BEFORE UPDATE OR DELETE ON kernel.attachment FOR EACH ROW EXECUTE FUNCTION kernel.attachment_bind_only();

CREATE TRIGGER tr_attachment_no_truncate BEFORE TRUNCATE ON kernel.attachment FOR EACH STATEMENT EXECUTE FUNCTION kernel.attachment_bind_only();

GRANT EXECUTE ON FUNCTION kernel.ledger_row_immutable() TO themis_migrator;

CREATE TRIGGER tr_attachment_content_immutable BEFORE UPDATE OR DELETE ON kernel.attachment_content FOR EACH ROW EXECUTE FUNCTION kernel.ledger_row_immutable();

CREATE TRIGGER tr_attachment_content_no_truncate BEFORE TRUNCATE ON kernel.attachment_content FOR EACH STATEMENT EXECUTE FUNCTION kernel.ledger_row_immutable();

REVOKE ALL ON FUNCTION kernel.ledger_row_immutable() FROM themis_migrator;

CREATE FUNCTION kernel.attachment_content_company() RETURNS trigger
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = pg_catalog, kernel, pg_temp
AS $$
BEGIN
    IF EXISTS (SELECT 1 FROM kernel.attachment a WHERE a.id = NEW.attachment_id AND a.company_id IS DISTINCT FROM NEW.company_id) THEN
        RAISE EXCEPTION 'kernel.attachment_content names another company than its attachment % (D-79, D-89)', NEW.attachment_id
            USING ERRCODE = '23514', CONSTRAINT = 'ct_attachment_content_company', TABLE = TG_TABLE_NAME, SCHEMA = TG_TABLE_SCHEMA;
    END IF;

    RETURN NEW;
END
$$;

ALTER FUNCTION kernel.attachment_content_company() OWNER TO themis_migrator;

CREATE TRIGGER tr_attachment_content_company BEFORE INSERT ON kernel.attachment_content FOR EACH ROW EXECUTE FUNCTION kernel.attachment_content_company();

REVOKE ALL ON FUNCTION kernel.attachment_bind_only() FROM PUBLIC;

REVOKE ALL ON FUNCTION kernel.attachment_bind_only() FROM themis_migrator;

REVOKE ALL ON FUNCTION kernel.attachment_content_company() FROM PUBLIC;

REVOKE ALL ON FUNCTION kernel.attachment_content_company() FROM themis_migrator;

ALTER TABLE kernel.attachment ENABLE ROW LEVEL SECURITY;

ALTER TABLE kernel.attachment FORCE ROW LEVEL SECURITY;

CREATE POLICY rls_migrator_all ON kernel.attachment AS PERMISSIVE FOR ALL TO themis_migrator USING (true) WITH CHECK (true);

CREATE POLICY rls_kernel_select ON kernel.attachment AS PERMISSIVE FOR SELECT TO themis_kernel USING (kernel.company_visible(company_id));

CREATE POLICY rls_kernel_insert ON kernel.attachment AS PERMISSIVE FOR INSERT TO themis_kernel WITH CHECK (kernel.company_writable(company_id));

CREATE POLICY rls_kernel_update ON kernel.attachment AS PERMISSIVE FOR UPDATE TO themis_kernel USING (kernel.company_writable(company_id)) WITH CHECK (kernel.company_writable(company_id));

CREATE POLICY rls_kernel_delete ON kernel.attachment AS PERMISSIVE FOR DELETE TO themis_kernel USING (kernel.company_writable(company_id));

ALTER TABLE kernel.attachment_content ENABLE ROW LEVEL SECURITY;

ALTER TABLE kernel.attachment_content FORCE ROW LEVEL SECURITY;

CREATE POLICY rls_migrator_all ON kernel.attachment_content AS PERMISSIVE FOR ALL TO themis_migrator USING (true) WITH CHECK (true);

CREATE POLICY rls_kernel_select ON kernel.attachment_content AS PERMISSIVE FOR SELECT TO themis_kernel USING (kernel.company_visible(company_id));

CREATE POLICY rls_kernel_insert ON kernel.attachment_content AS PERMISSIVE FOR INSERT TO themis_kernel WITH CHECK (kernel.company_writable(company_id));

CREATE POLICY rls_kernel_update ON kernel.attachment_content AS PERMISSIVE FOR UPDATE TO themis_kernel USING (kernel.company_writable(company_id)) WITH CHECK (kernel.company_writable(company_id));

CREATE POLICY rls_kernel_delete ON kernel.attachment_content AS PERMISSIVE FOR DELETE TO themis_kernel USING (kernel.company_writable(company_id));

GRANT SELECT, INSERT ON "kernel"."attachment" TO "themis_kernel";

GRANT UPDATE ("owner_id", "bound_at", "bound_by") ON "kernel"."attachment" TO "themis_kernel";

GRANT SELECT, INSERT ON "kernel"."attachment_content" TO "themis_kernel";

INSERT INTO kernel.__ef_migrations_history ("MigrationId", "ProductVersion")
VALUES ('20270101013224_AttachmentAndLotCertificate', '10.0.16');

COMMIT;
