START TRANSACTION;
CREATE TABLE kernel.personal_data_value (
    id uuid NOT NULL,
    entity_type character varying(40) NOT NULL,
    entity_id uuid NOT NULL,
    field character varying(64) NOT NULL,
    value text,
    created_at timestamp with time zone NOT NULL,
    erased_at timestamp with time zone,
    CONSTRAINT pk_personal_data_value PRIMARY KEY (id)
);

CREATE INDEX ix_personal_data_value_entity ON kernel.personal_data_value (entity_type, entity_id);

GRANT SELECT, INSERT ON "kernel"."personal_data_value" TO "themis_kernel";

GRANT UPDATE ("value", "erased_at") ON "kernel"."personal_data_value" TO "themis_kernel";

CREATE FUNCTION kernel.personal_data_value_immutable() RETURNS trigger
LANGUAGE plpgsql
SECURITY DEFINER
SET search_path = pg_catalog, kernel
AS $$
BEGIN
    IF TG_OP = 'UPDATE'
        AND NEW.id = OLD.id
        AND NEW.entity_type = OLD.entity_type
        AND NEW.entity_id = OLD.entity_id
        AND NEW.field = OLD.field
        AND NEW.created_at = OLD.created_at
        AND (NEW.value IS NOT DISTINCT FROM OLD.value OR NEW.value IS NULL)
        AND (NEW.erased_at IS NOT DISTINCT FROM OLD.erased_at OR OLD.erased_at IS NULL) THEN
        RETURN NEW;
    END IF;

    RAISE EXCEPTION 'kernel.personal_data_value allows only erasure, value to null and erased_at once: % refused (D-73, P8-4)', TG_OP
        USING ERRCODE = '23514', CONSTRAINT = 'ct_personal_data_value_immutable', TABLE = TG_TABLE_NAME, SCHEMA = TG_TABLE_SCHEMA;
    RETURN NULL;
END
$$;

ALTER FUNCTION kernel.personal_data_value_immutable() OWNER TO themis_migrator;

CREATE TRIGGER tr_personal_data_value_immutable BEFORE UPDATE OR DELETE ON kernel.personal_data_value FOR EACH ROW EXECUTE FUNCTION kernel.personal_data_value_immutable();

CREATE TRIGGER tr_personal_data_value_no_truncate BEFORE TRUNCATE ON kernel.personal_data_value FOR EACH STATEMENT EXECUTE FUNCTION kernel.personal_data_value_immutable();

REVOKE ALL ON FUNCTION kernel.personal_data_value_immutable() FROM PUBLIC;

REVOKE ALL ON FUNCTION kernel.personal_data_value_immutable() FROM themis_migrator;

DROP INDEX kernel.ix_party_duplicate_key;

ALTER TABLE kernel.party DROP COLUMN duplicate_key;

ALTER TABLE kernel.party ADD duplicate_key_name character varying(260);

ALTER TABLE kernel.party ADD duplicate_key_organisation character varying(260);

ALTER TABLE kernel.party ADD duplicate_key_vat character varying(260);

ALTER TABLE kernel.party ADD is_sole_trader boolean NOT NULL DEFAULT FALSE;

CREATE INDEX ix_party_duplicate_key_name ON kernel.party (duplicate_key_name);

CREATE INDEX ix_party_duplicate_key_organisation ON kernel.party (duplicate_key_organisation);

CREATE INDEX ix_party_duplicate_key_vat ON kernel.party (duplicate_key_vat);

ALTER TABLE kernel.party ADD CONSTRAINT ck_party_sole_trader CHECK (party_type = 'Organisation' OR NOT is_sole_trader);

INSERT INTO kernel.__ef_migrations_history ("MigrationId", "ProductVersion")
VALUES ('20261219175452_PersonalDataReferences', '10.0.16');

COMMIT;
