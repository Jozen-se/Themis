START TRANSACTION;
CREATE TABLE kernel.invariant_run (
    id uuid NOT NULL,
    started_at timestamp with time zone NOT NULL,
    finished_at timestamp with time zone NOT NULL,
    runner_version character varying(100) NOT NULL,
    query_hash character varying(64) NOT NULL,
    CONSTRAINT pk_invariant_run PRIMARY KEY (id),
    CONSTRAINT ck_invariant_run_query_hash CHECK (query_hash ~ '^[0-9a-f]{64}$'),
    CONSTRAINT ck_invariant_run_times CHECK (finished_at >= started_at)
);

CREATE TABLE kernel.invariant_finding (
    id uuid NOT NULL,
    run_id uuid NOT NULL,
    invariant_id character varying(10) NOT NULL,
    company_id uuid,
    row_count bigint NOT NULL,
    sample jsonb NOT NULL,
    CONSTRAINT pk_invariant_finding PRIMARY KEY (id),
    CONSTRAINT ck_invariant_finding_invariant_id CHECK (invariant_id ~ '^I-[0-9]{2}$'),
    CONSTRAINT ck_invariant_finding_row_count CHECK (row_count > 0),
    CONSTRAINT ck_invariant_finding_sample CHECK (CASE WHEN jsonb_typeof(sample) = 'array' THEN jsonb_array_length(sample) BETWEEN 1 AND 20 ELSE false END),
    CONSTRAINT fk_invariant_finding_run FOREIGN KEY (run_id) REFERENCES kernel.invariant_run (id) ON DELETE RESTRICT
);

CREATE UNIQUE INDEX ux_invariant_finding_run_invariant_company ON kernel.invariant_finding (run_id, invariant_id, company_id) NULLS NOT DISTINCT;

CREATE INDEX ix_invariant_run_finished_at ON kernel.invariant_run (finished_at, id);

GRANT USAGE ON SCHEMA kernel TO themis_invariant;

GRANT USAGE ON SCHEMA reporting TO themis_invariant;

GRANT SELECT ON "kernel"."document" TO "themis_invariant";

GRANT SELECT ON "kernel"."document_line" TO "themis_invariant";

GRANT SELECT ON "kernel"."fiscal_period" TO "themis_invariant";

GRANT SELECT ON "kernel"."inventory_entry" TO "themis_invariant";

GRANT SELECT ON "kernel"."item_cost_state" TO "themis_invariant";

GRANT SELECT ON "kernel"."journal_entry" TO "themis_invariant";

GRANT SELECT ON "kernel"."journal_line" TO "themis_invariant";

GRANT SELECT ON "kernel"."number_series" TO "themis_invariant";

GRANT SELECT ON "kernel"."stock_balance" TO "themis_invariant";

GRANT SELECT ON "kernel"."account" TO "themis_invariant";

GRANT SELECT ON "kernel"."company" TO "themis_invariant";

GRANT SELECT ON "kernel"."document_type" TO "themis_invariant";

GRANT SELECT ON "kernel"."item" TO "themis_invariant";

GRANT SELECT ON "reporting"."stock_by_warehouse" TO "themis_invariant";

GRANT SELECT, INSERT ON "kernel"."invariant_run" TO "themis_invariant";

GRANT SELECT, INSERT ON "kernel"."invariant_finding" TO "themis_invariant";

GRANT SELECT ON "kernel"."invariant_run" TO "themis_kernel";

GRANT SELECT ON "kernel"."invariant_finding" TO "themis_kernel";

CREATE POLICY rls_invariant_select ON kernel.document AS PERMISSIVE FOR SELECT TO themis_invariant USING (true);

CREATE POLICY rls_invariant_select ON kernel.document_line AS PERMISSIVE FOR SELECT TO themis_invariant USING (true);

CREATE POLICY rls_invariant_select ON kernel.fiscal_period AS PERMISSIVE FOR SELECT TO themis_invariant USING (true);

CREATE POLICY rls_invariant_select ON kernel.inventory_entry AS PERMISSIVE FOR SELECT TO themis_invariant USING (true);

CREATE POLICY rls_invariant_select ON kernel.item_cost_state AS PERMISSIVE FOR SELECT TO themis_invariant USING (true);

CREATE POLICY rls_invariant_select ON kernel.journal_entry AS PERMISSIVE FOR SELECT TO themis_invariant USING (true);

CREATE POLICY rls_invariant_select ON kernel.journal_line AS PERMISSIVE FOR SELECT TO themis_invariant USING (true);

CREATE POLICY rls_invariant_select ON kernel.number_series AS PERMISSIVE FOR SELECT TO themis_invariant USING (true);

CREATE POLICY rls_invariant_select ON kernel.stock_balance AS PERMISSIVE FOR SELECT TO themis_invariant USING (true);

ALTER TABLE kernel.invariant_finding ENABLE ROW LEVEL SECURITY;

ALTER TABLE kernel.invariant_finding FORCE ROW LEVEL SECURITY;

CREATE POLICY rls_migrator_all ON kernel.invariant_finding AS PERMISSIVE FOR ALL TO themis_migrator USING (true) WITH CHECK (true);

CREATE POLICY rls_kernel_select ON kernel.invariant_finding AS PERMISSIVE FOR SELECT TO themis_kernel USING (kernel.company_visible(company_id));

CREATE POLICY rls_kernel_insert ON kernel.invariant_finding AS PERMISSIVE FOR INSERT TO themis_kernel WITH CHECK (kernel.company_writable(company_id));

CREATE POLICY rls_kernel_update ON kernel.invariant_finding AS PERMISSIVE FOR UPDATE TO themis_kernel USING (kernel.company_writable(company_id)) WITH CHECK (kernel.company_writable(company_id));

CREATE POLICY rls_kernel_delete ON kernel.invariant_finding AS PERMISSIVE FOR DELETE TO themis_kernel USING (kernel.company_writable(company_id));

CREATE POLICY rls_invariant_select ON kernel.invariant_finding AS PERMISSIVE FOR SELECT TO themis_invariant USING (true);

CREATE POLICY rls_invariant_insert ON kernel.invariant_finding AS PERMISSIVE FOR INSERT TO themis_invariant WITH CHECK (true);

INSERT INTO kernel.__ef_migrations_history ("MigrationId", "ProductVersion")
VALUES ('20261227221817_InvariantCheck', '10.0.16');

COMMIT;
