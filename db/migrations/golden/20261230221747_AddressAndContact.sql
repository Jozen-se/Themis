START TRANSACTION;
ALTER TABLE kernel.party ADD duplicate_key_postal character varying(20);

CREATE TABLE kernel.address (
    id uuid NOT NULL,
    party_id uuid NOT NULL,
    is_legal boolean NOT NULL,
    is_bill_to boolean NOT NULL,
    is_ship_to boolean NOT NULL,
    attention character varying(200),
    line1 character varying(200) NOT NULL,
    line2 character varying(200),
    postal_code character varying(20) NOT NULL,
    city character varying(100) NOT NULL,
    region character varying(100),
    country_code character varying(2) NOT NULL,
    valid_from date NOT NULL,
    valid_to date,
    is_anonymised boolean NOT NULL DEFAULT FALSE,
    created_at timestamp with time zone NOT NULL,
    created_by uuid NOT NULL,
    updated_at timestamp with time zone NOT NULL,
    updated_by uuid NOT NULL,
    version bigint NOT NULL DEFAULT 1,
    extension jsonb NOT NULL DEFAULT ('{}'::jsonb),
    CONSTRAINT pk_address PRIMARY KEY (id),
    CONSTRAINT ck_address_anonymised CHECK (NOT is_anonymised OR (line1 = 'Anonymised' AND postal_code = 'Anonymised' AND city = 'Anonymised' AND attention IS NULL AND line2 IS NULL AND region IS NULL)),
    CONSTRAINT ck_address_purposes CHECK (is_legal OR is_bill_to OR is_ship_to),
    CONSTRAINT ck_address_validity CHECK (isfinite(valid_from) AND (valid_to IS NULL OR (isfinite(valid_to) AND valid_to > valid_from))),
    CONSTRAINT fk_address_party FOREIGN KEY (party_id) REFERENCES kernel.party (id) ON DELETE RESTRICT
);

CREATE TABLE kernel.contact (
    id uuid NOT NULL,
    party_id uuid NOT NULL,
    name character varying(200) NOT NULL,
    email character varying(254),
    phone character varying(50),
    job_title character varying(100),
    for_ordering boolean NOT NULL,
    for_invoicing boolean NOT NULL,
    for_delivery boolean NOT NULL,
    for_certificates boolean NOT NULL,
    status character varying(20) NOT NULL,
    is_anonymised boolean NOT NULL DEFAULT FALSE,
    created_at timestamp with time zone NOT NULL,
    created_by uuid NOT NULL,
    updated_at timestamp with time zone NOT NULL,
    updated_by uuid NOT NULL,
    version bigint NOT NULL DEFAULT 1,
    extension jsonb NOT NULL DEFAULT ('{}'::jsonb),
    CONSTRAINT pk_contact PRIMARY KEY (id),
    CONSTRAINT ck_contact_anonymised CHECK (NOT is_anonymised OR (status = 'Inactive' AND name = 'Anonymised contact' AND email IS NULL AND phone IS NULL AND job_title IS NULL)),
    CONSTRAINT ck_contact_status CHECK (status IN ('Active', 'Inactive')),
    CONSTRAINT fk_contact_party FOREIGN KEY (party_id) REFERENCES kernel.party (id) ON DELETE RESTRICT
);

CREATE INDEX ix_site_address_id ON kernel.site (address_id);

CREATE INDEX ix_address_party_id ON kernel.address (party_id);

CREATE INDEX ix_contact_party_id ON kernel.contact (party_id);

ALTER TABLE kernel.site ADD CONSTRAINT fk_site_address FOREIGN KEY (address_id) REFERENCES kernel.address (id) ON DELETE RESTRICT;

ALTER TABLE kernel.address ADD CONSTRAINT ex_address_legal_no_overlap EXCLUDE USING gist (party_id WITH =, daterange(valid_from, valid_to, '[)') WITH &&) WHERE (is_legal);

GRANT SELECT, INSERT, UPDATE ON "kernel"."address" TO "themis_kernel";

GRANT SELECT, INSERT, UPDATE ON "kernel"."contact" TO "themis_kernel";

INSERT INTO kernel.__ef_migrations_history ("MigrationId", "ProductVersion")
VALUES ('20261230221747_AddressAndContact', '10.0.16');

COMMIT;
