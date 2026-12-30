START TRANSACTION;
CREATE TABLE kernel.exchange_rate (
    id uuid NOT NULL,
    from_currency character varying(3) NOT NULL,
    to_currency character varying(3) NOT NULL,
    rate_date date NOT NULL,
    rate numeric(20,10) NOT NULL,
    rate_type character varying(20) NOT NULL,
    source character varying(100),
    created_at timestamp with time zone NOT NULL,
    created_by uuid NOT NULL,
    updated_at timestamp with time zone NOT NULL,
    updated_by uuid NOT NULL,
    version bigint NOT NULL DEFAULT 1,
    extension jsonb NOT NULL DEFAULT ('{}'::jsonb),
    CONSTRAINT pk_exchange_rate PRIMARY KEY (id),
    CONSTRAINT ck_exchange_rate_currencies_differ CHECK (from_currency <> to_currency),
    CONSTRAINT ck_exchange_rate_rate_date_finite CHECK (isfinite(rate_date)),
    CONSTRAINT ck_exchange_rate_rate_positive CHECK (rate > 0 AND rate <> 'NaN'::numeric),
    CONSTRAINT ck_exchange_rate_rate_type CHECK (rate_type IN ('Daily', 'Manual')),
    CONSTRAINT fk_exchange_rate_from_currency FOREIGN KEY (from_currency) REFERENCES kernel.currency (code) ON DELETE RESTRICT,
    CONSTRAINT fk_exchange_rate_to_currency FOREIGN KEY (to_currency) REFERENCES kernel.currency (code) ON DELETE RESTRICT
);

CREATE TABLE kernel.payment_terms (
    id uuid NOT NULL,
    code character varying(40) NOT NULL,
    name character varying(200) NOT NULL,
    net_days integer NOT NULL,
    basis character varying(20) NOT NULL,
    created_at timestamp with time zone NOT NULL,
    created_by uuid NOT NULL,
    updated_at timestamp with time zone NOT NULL,
    updated_by uuid NOT NULL,
    version bigint NOT NULL DEFAULT 1,
    extension jsonb NOT NULL DEFAULT ('{}'::jsonb),
    CONSTRAINT pk_payment_terms PRIMARY KEY (id),
    CONSTRAINT ak_payment_terms_code UNIQUE (code),
    CONSTRAINT ck_payment_terms_basis CHECK (basis IN ('DocumentDate', 'EndOfMonth')),
    CONSTRAINT ck_payment_terms_net_days CHECK (net_days BETWEEN 0 AND 365)
);

CREATE INDEX "IX_exchange_rate_to_currency" ON kernel.exchange_rate (to_currency);

CREATE UNIQUE INDEX ux_exchange_rate_pair_date_type ON kernel.exchange_rate (from_currency, to_currency, rate_type, rate_date);

GRANT SELECT, INSERT, UPDATE ON "kernel"."payment_terms" TO "themis_kernel";

GRANT SELECT, INSERT, UPDATE ON "kernel"."exchange_rate" TO "themis_kernel";

INSERT INTO kernel.__ef_migrations_history ("MigrationId", "ProductVersion")
VALUES ('20261230045609_PaymentTermsAndExchangeRates', '10.0.16');

COMMIT;
