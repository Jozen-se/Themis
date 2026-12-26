START TRANSACTION;
CREATE FUNCTION kernel.company_visible(p_company_id uuid) RETURNS boolean
    LANGUAGE sql STABLE PARALLEL SAFE
    AS $$
        SELECT CASE coalesce(pg_catalog.current_setting('themis.company', true), '')
            WHEN '' THEN false
            WHEN 'installation' THEN true
            ELSE coalesce(p_company_id, pg_catalog.current_setting('themis.company', true)::uuid) = pg_catalog.current_setting('themis.company', true)::uuid
        END
    $$;

CREATE FUNCTION kernel.company_writable(p_company_id uuid) RETURNS boolean
    LANGUAGE sql STABLE PARALLEL SAFE
    AS $$
        SELECT CASE coalesce(pg_catalog.current_setting('themis.company', true), '')
            WHEN '' THEN false
            WHEN 'installation' THEN true
            ELSE coalesce(p_company_id = pg_catalog.current_setting('themis.company', true)::uuid, false)
        END
    $$;

REVOKE ALL ON FUNCTION kernel.company_visible(uuid), kernel.company_writable(uuid) FROM PUBLIC;

GRANT EXECUTE ON FUNCTION kernel.company_visible(uuid), kernel.company_writable(uuid) TO themis_kernel, themis_migrator;

ALTER TABLE kernel.document ENABLE ROW LEVEL SECURITY;

ALTER TABLE kernel.document FORCE ROW LEVEL SECURITY;

CREATE POLICY rls_migrator_all ON kernel.document AS PERMISSIVE FOR ALL TO themis_migrator USING (true) WITH CHECK (true);

CREATE POLICY rls_kernel_select ON kernel.document AS PERMISSIVE FOR SELECT TO themis_kernel USING (kernel.company_visible(company_id));

CREATE POLICY rls_kernel_insert ON kernel.document AS PERMISSIVE FOR INSERT TO themis_kernel WITH CHECK (kernel.company_writable(company_id));

CREATE POLICY rls_kernel_update ON kernel.document AS PERMISSIVE FOR UPDATE TO themis_kernel USING (kernel.company_writable(company_id)) WITH CHECK (kernel.company_writable(company_id));

CREATE POLICY rls_kernel_delete ON kernel.document AS PERMISSIVE FOR DELETE TO themis_kernel USING (kernel.company_writable(company_id));

ALTER TABLE kernel.document_line ENABLE ROW LEVEL SECURITY;

ALTER TABLE kernel.document_line FORCE ROW LEVEL SECURITY;

CREATE POLICY rls_migrator_all ON kernel.document_line AS PERMISSIVE FOR ALL TO themis_migrator USING (true) WITH CHECK (true);

CREATE POLICY rls_kernel_select ON kernel.document_line AS PERMISSIVE FOR SELECT TO themis_kernel USING (kernel.company_visible(company_id));

CREATE POLICY rls_kernel_insert ON kernel.document_line AS PERMISSIVE FOR INSERT TO themis_kernel WITH CHECK (kernel.company_writable(company_id));

CREATE POLICY rls_kernel_update ON kernel.document_line AS PERMISSIVE FOR UPDATE TO themis_kernel USING (kernel.company_writable(company_id)) WITH CHECK (kernel.company_writable(company_id));

CREATE POLICY rls_kernel_delete ON kernel.document_line AS PERMISSIVE FOR DELETE TO themis_kernel USING (kernel.company_writable(company_id));

ALTER TABLE kernel.fiscal_period ENABLE ROW LEVEL SECURITY;

ALTER TABLE kernel.fiscal_period FORCE ROW LEVEL SECURITY;

CREATE POLICY rls_migrator_all ON kernel.fiscal_period AS PERMISSIVE FOR ALL TO themis_migrator USING (true) WITH CHECK (true);

CREATE POLICY rls_kernel_select ON kernel.fiscal_period AS PERMISSIVE FOR SELECT TO themis_kernel USING (kernel.company_visible(company_id));

CREATE POLICY rls_kernel_insert ON kernel.fiscal_period AS PERMISSIVE FOR INSERT TO themis_kernel WITH CHECK (kernel.company_writable(company_id));

CREATE POLICY rls_kernel_update ON kernel.fiscal_period AS PERMISSIVE FOR UPDATE TO themis_kernel USING (kernel.company_writable(company_id)) WITH CHECK (kernel.company_writable(company_id));

CREATE POLICY rls_kernel_delete ON kernel.fiscal_period AS PERMISSIVE FOR DELETE TO themis_kernel USING (kernel.company_writable(company_id));

ALTER TABLE kernel.fiscal_year ENABLE ROW LEVEL SECURITY;

ALTER TABLE kernel.fiscal_year FORCE ROW LEVEL SECURITY;

CREATE POLICY rls_migrator_all ON kernel.fiscal_year AS PERMISSIVE FOR ALL TO themis_migrator USING (true) WITH CHECK (true);

CREATE POLICY rls_kernel_select ON kernel.fiscal_year AS PERMISSIVE FOR SELECT TO themis_kernel USING (kernel.company_visible(company_id));

CREATE POLICY rls_kernel_insert ON kernel.fiscal_year AS PERMISSIVE FOR INSERT TO themis_kernel WITH CHECK (kernel.company_writable(company_id));

CREATE POLICY rls_kernel_update ON kernel.fiscal_year AS PERMISSIVE FOR UPDATE TO themis_kernel USING (kernel.company_writable(company_id)) WITH CHECK (kernel.company_writable(company_id));

CREATE POLICY rls_kernel_delete ON kernel.fiscal_year AS PERMISSIVE FOR DELETE TO themis_kernel USING (kernel.company_writable(company_id));

ALTER TABLE kernel.inventory_adjustment ENABLE ROW LEVEL SECURITY;

ALTER TABLE kernel.inventory_adjustment FORCE ROW LEVEL SECURITY;

CREATE POLICY rls_migrator_all ON kernel.inventory_adjustment AS PERMISSIVE FOR ALL TO themis_migrator USING (true) WITH CHECK (true);

CREATE POLICY rls_kernel_select ON kernel.inventory_adjustment AS PERMISSIVE FOR SELECT TO themis_kernel USING (kernel.company_visible(company_id));

CREATE POLICY rls_kernel_insert ON kernel.inventory_adjustment AS PERMISSIVE FOR INSERT TO themis_kernel WITH CHECK (kernel.company_writable(company_id));

CREATE POLICY rls_kernel_update ON kernel.inventory_adjustment AS PERMISSIVE FOR UPDATE TO themis_kernel USING (kernel.company_writable(company_id)) WITH CHECK (kernel.company_writable(company_id));

CREATE POLICY rls_kernel_delete ON kernel.inventory_adjustment AS PERMISSIVE FOR DELETE TO themis_kernel USING (kernel.company_writable(company_id));

ALTER TABLE kernel.inventory_entry ENABLE ROW LEVEL SECURITY;

ALTER TABLE kernel.inventory_entry FORCE ROW LEVEL SECURITY;

CREATE POLICY rls_migrator_all ON kernel.inventory_entry AS PERMISSIVE FOR ALL TO themis_migrator USING (true) WITH CHECK (true);

CREATE POLICY rls_kernel_select ON kernel.inventory_entry AS PERMISSIVE FOR SELECT TO themis_kernel USING (kernel.company_visible(company_id));

CREATE POLICY rls_kernel_insert ON kernel.inventory_entry AS PERMISSIVE FOR INSERT TO themis_kernel WITH CHECK (kernel.company_writable(company_id));

CREATE POLICY rls_kernel_update ON kernel.inventory_entry AS PERMISSIVE FOR UPDATE TO themis_kernel USING (kernel.company_writable(company_id)) WITH CHECK (kernel.company_writable(company_id));

CREATE POLICY rls_kernel_delete ON kernel.inventory_entry AS PERMISSIVE FOR DELETE TO themis_kernel USING (kernel.company_writable(company_id));

ALTER TABLE kernel.item_company ENABLE ROW LEVEL SECURITY;

ALTER TABLE kernel.item_company FORCE ROW LEVEL SECURITY;

CREATE POLICY rls_migrator_all ON kernel.item_company AS PERMISSIVE FOR ALL TO themis_migrator USING (true) WITH CHECK (true);

CREATE POLICY rls_kernel_select ON kernel.item_company AS PERMISSIVE FOR SELECT TO themis_kernel USING (kernel.company_visible(company_id));

CREATE POLICY rls_kernel_insert ON kernel.item_company AS PERMISSIVE FOR INSERT TO themis_kernel WITH CHECK (kernel.company_writable(company_id));

CREATE POLICY rls_kernel_update ON kernel.item_company AS PERMISSIVE FOR UPDATE TO themis_kernel USING (kernel.company_writable(company_id)) WITH CHECK (kernel.company_writable(company_id));

CREATE POLICY rls_kernel_delete ON kernel.item_company AS PERMISSIVE FOR DELETE TO themis_kernel USING (kernel.company_writable(company_id));

ALTER TABLE kernel.item_cost_state ENABLE ROW LEVEL SECURITY;

ALTER TABLE kernel.item_cost_state FORCE ROW LEVEL SECURITY;

CREATE POLICY rls_migrator_all ON kernel.item_cost_state AS PERMISSIVE FOR ALL TO themis_migrator USING (true) WITH CHECK (true);

CREATE POLICY rls_kernel_select ON kernel.item_cost_state AS PERMISSIVE FOR SELECT TO themis_kernel USING (kernel.company_visible(company_id));

CREATE POLICY rls_kernel_insert ON kernel.item_cost_state AS PERMISSIVE FOR INSERT TO themis_kernel WITH CHECK (kernel.company_writable(company_id));

CREATE POLICY rls_kernel_update ON kernel.item_cost_state AS PERMISSIVE FOR UPDATE TO themis_kernel USING (kernel.company_writable(company_id)) WITH CHECK (kernel.company_writable(company_id));

CREATE POLICY rls_kernel_delete ON kernel.item_cost_state AS PERMISSIVE FOR DELETE TO themis_kernel USING (kernel.company_writable(company_id));

ALTER TABLE kernel.journal_entry ENABLE ROW LEVEL SECURITY;

ALTER TABLE kernel.journal_entry FORCE ROW LEVEL SECURITY;

CREATE POLICY rls_migrator_all ON kernel.journal_entry AS PERMISSIVE FOR ALL TO themis_migrator USING (true) WITH CHECK (true);

CREATE POLICY rls_kernel_select ON kernel.journal_entry AS PERMISSIVE FOR SELECT TO themis_kernel USING (kernel.company_visible(company_id));

CREATE POLICY rls_kernel_insert ON kernel.journal_entry AS PERMISSIVE FOR INSERT TO themis_kernel WITH CHECK (kernel.company_writable(company_id));

CREATE POLICY rls_kernel_update ON kernel.journal_entry AS PERMISSIVE FOR UPDATE TO themis_kernel USING (kernel.company_writable(company_id)) WITH CHECK (kernel.company_writable(company_id));

CREATE POLICY rls_kernel_delete ON kernel.journal_entry AS PERMISSIVE FOR DELETE TO themis_kernel USING (kernel.company_writable(company_id));

ALTER TABLE kernel.journal_line ENABLE ROW LEVEL SECURITY;

ALTER TABLE kernel.journal_line FORCE ROW LEVEL SECURITY;

CREATE POLICY rls_migrator_all ON kernel.journal_line AS PERMISSIVE FOR ALL TO themis_migrator USING (true) WITH CHECK (true);

CREATE POLICY rls_kernel_select ON kernel.journal_line AS PERMISSIVE FOR SELECT TO themis_kernel USING (kernel.company_visible(company_id));

CREATE POLICY rls_kernel_insert ON kernel.journal_line AS PERMISSIVE FOR INSERT TO themis_kernel WITH CHECK (kernel.company_writable(company_id));

CREATE POLICY rls_kernel_update ON kernel.journal_line AS PERMISSIVE FOR UPDATE TO themis_kernel USING (kernel.company_writable(company_id)) WITH CHECK (kernel.company_writable(company_id));

CREATE POLICY rls_kernel_delete ON kernel.journal_line AS PERMISSIVE FOR DELETE TO themis_kernel USING (kernel.company_writable(company_id));

ALTER TABLE kernel.manual_journal ENABLE ROW LEVEL SECURITY;

ALTER TABLE kernel.manual_journal FORCE ROW LEVEL SECURITY;

CREATE POLICY rls_migrator_all ON kernel.manual_journal AS PERMISSIVE FOR ALL TO themis_migrator USING (true) WITH CHECK (true);

CREATE POLICY rls_kernel_select ON kernel.manual_journal AS PERMISSIVE FOR SELECT TO themis_kernel USING (kernel.company_visible(company_id));

CREATE POLICY rls_kernel_insert ON kernel.manual_journal AS PERMISSIVE FOR INSERT TO themis_kernel WITH CHECK (kernel.company_writable(company_id));

CREATE POLICY rls_kernel_update ON kernel.manual_journal AS PERMISSIVE FOR UPDATE TO themis_kernel USING (kernel.company_writable(company_id)) WITH CHECK (kernel.company_writable(company_id));

CREATE POLICY rls_kernel_delete ON kernel.manual_journal AS PERMISSIVE FOR DELETE TO themis_kernel USING (kernel.company_writable(company_id));

ALTER TABLE kernel.number_series ENABLE ROW LEVEL SECURITY;

ALTER TABLE kernel.number_series FORCE ROW LEVEL SECURITY;

CREATE POLICY rls_migrator_all ON kernel.number_series AS PERMISSIVE FOR ALL TO themis_migrator USING (true) WITH CHECK (true);

CREATE POLICY rls_kernel_select ON kernel.number_series AS PERMISSIVE FOR SELECT TO themis_kernel USING (kernel.company_visible(company_id));

CREATE POLICY rls_kernel_insert ON kernel.number_series AS PERMISSIVE FOR INSERT TO themis_kernel WITH CHECK (kernel.company_writable(company_id));

CREATE POLICY rls_kernel_update ON kernel.number_series AS PERMISSIVE FOR UPDATE TO themis_kernel USING (kernel.company_writable(company_id)) WITH CHECK (kernel.company_writable(company_id));

CREATE POLICY rls_kernel_delete ON kernel.number_series AS PERMISSIVE FOR DELETE TO themis_kernel USING (kernel.company_writable(company_id));

ALTER TABLE kernel.outbox_event ENABLE ROW LEVEL SECURITY;

ALTER TABLE kernel.outbox_event FORCE ROW LEVEL SECURITY;

CREATE POLICY rls_migrator_all ON kernel.outbox_event AS PERMISSIVE FOR ALL TO themis_migrator USING (true) WITH CHECK (true);

CREATE POLICY rls_kernel_select ON kernel.outbox_event AS PERMISSIVE FOR SELECT TO themis_kernel USING (kernel.company_visible(company_id));

CREATE POLICY rls_kernel_insert ON kernel.outbox_event AS PERMISSIVE FOR INSERT TO themis_kernel WITH CHECK (kernel.company_writable(company_id) OR (company_id IS NULL AND kernel.company_visible(company_id)));

CREATE POLICY rls_kernel_update ON kernel.outbox_event AS PERMISSIVE FOR UPDATE TO themis_kernel USING (kernel.company_writable(company_id)) WITH CHECK (kernel.company_writable(company_id));

CREATE POLICY rls_kernel_delete ON kernel.outbox_event AS PERMISSIVE FOR DELETE TO themis_kernel USING (kernel.company_writable(company_id));

ALTER TABLE kernel.posting_profile_rule ENABLE ROW LEVEL SECURITY;

ALTER TABLE kernel.posting_profile_rule FORCE ROW LEVEL SECURITY;

CREATE POLICY rls_migrator_all ON kernel.posting_profile_rule AS PERMISSIVE FOR ALL TO themis_migrator USING (true) WITH CHECK (true);

CREATE POLICY rls_kernel_select ON kernel.posting_profile_rule AS PERMISSIVE FOR SELECT TO themis_kernel USING (kernel.company_visible(company_id));

CREATE POLICY rls_kernel_insert ON kernel.posting_profile_rule AS PERMISSIVE FOR INSERT TO themis_kernel WITH CHECK (kernel.company_writable(company_id));

CREATE POLICY rls_kernel_update ON kernel.posting_profile_rule AS PERMISSIVE FOR UPDATE TO themis_kernel USING (kernel.company_writable(company_id)) WITH CHECK (kernel.company_writable(company_id));

CREATE POLICY rls_kernel_delete ON kernel.posting_profile_rule AS PERMISSIVE FOR DELETE TO themis_kernel USING (kernel.company_writable(company_id));

ALTER TABLE kernel.role_assignment ENABLE ROW LEVEL SECURITY;

ALTER TABLE kernel.role_assignment FORCE ROW LEVEL SECURITY;

CREATE POLICY rls_migrator_all ON kernel.role_assignment AS PERMISSIVE FOR ALL TO themis_migrator USING (true) WITH CHECK (true);

CREATE POLICY rls_kernel_select ON kernel.role_assignment AS PERMISSIVE FOR SELECT TO themis_kernel USING (kernel.company_visible(NULL::uuid));

CREATE POLICY rls_kernel_insert ON kernel.role_assignment AS PERMISSIVE FOR INSERT TO themis_kernel WITH CHECK (kernel.company_writable(company_id));

CREATE POLICY rls_kernel_update ON kernel.role_assignment AS PERMISSIVE FOR UPDATE TO themis_kernel USING (kernel.company_writable(company_id)) WITH CHECK (kernel.company_writable(company_id));

CREATE POLICY rls_kernel_delete ON kernel.role_assignment AS PERMISSIVE FOR DELETE TO themis_kernel USING (kernel.company_writable(company_id));

ALTER TABLE kernel.setting_value ENABLE ROW LEVEL SECURITY;

ALTER TABLE kernel.setting_value FORCE ROW LEVEL SECURITY;

CREATE POLICY rls_migrator_all ON kernel.setting_value AS PERMISSIVE FOR ALL TO themis_migrator USING (true) WITH CHECK (true);

CREATE POLICY rls_kernel_select ON kernel.setting_value AS PERMISSIVE FOR SELECT TO themis_kernel USING (kernel.company_visible(company_id));

CREATE POLICY rls_kernel_insert ON kernel.setting_value AS PERMISSIVE FOR INSERT TO themis_kernel WITH CHECK (kernel.company_writable(company_id));

CREATE POLICY rls_kernel_update ON kernel.setting_value AS PERMISSIVE FOR UPDATE TO themis_kernel USING (kernel.company_writable(company_id)) WITH CHECK (kernel.company_writable(company_id));

CREATE POLICY rls_kernel_delete ON kernel.setting_value AS PERMISSIVE FOR DELETE TO themis_kernel USING (kernel.company_writable(company_id));

ALTER TABLE kernel.site ENABLE ROW LEVEL SECURITY;

ALTER TABLE kernel.site FORCE ROW LEVEL SECURITY;

CREATE POLICY rls_migrator_all ON kernel.site AS PERMISSIVE FOR ALL TO themis_migrator USING (true) WITH CHECK (true);

CREATE POLICY rls_kernel_select ON kernel.site AS PERMISSIVE FOR SELECT TO themis_kernel USING (kernel.company_visible(NULL::uuid));

CREATE POLICY rls_kernel_insert ON kernel.site AS PERMISSIVE FOR INSERT TO themis_kernel WITH CHECK (kernel.company_writable(company_id));

CREATE POLICY rls_kernel_update ON kernel.site AS PERMISSIVE FOR UPDATE TO themis_kernel USING (kernel.company_writable(company_id)) WITH CHECK (kernel.company_writable(company_id));

CREATE POLICY rls_kernel_delete ON kernel.site AS PERMISSIVE FOR DELETE TO themis_kernel USING (kernel.company_writable(company_id));

ALTER TABLE kernel.stock_balance ENABLE ROW LEVEL SECURITY;

ALTER TABLE kernel.stock_balance FORCE ROW LEVEL SECURITY;

CREATE POLICY rls_migrator_all ON kernel.stock_balance AS PERMISSIVE FOR ALL TO themis_migrator USING (true) WITH CHECK (true);

CREATE POLICY rls_kernel_select ON kernel.stock_balance AS PERMISSIVE FOR SELECT TO themis_kernel USING (kernel.company_visible(company_id));

CREATE POLICY rls_kernel_insert ON kernel.stock_balance AS PERMISSIVE FOR INSERT TO themis_kernel WITH CHECK (kernel.company_writable(company_id));

CREATE POLICY rls_kernel_update ON kernel.stock_balance AS PERMISSIVE FOR UPDATE TO themis_kernel USING (kernel.company_writable(company_id)) WITH CHECK (kernel.company_writable(company_id));

CREATE POLICY rls_kernel_delete ON kernel.stock_balance AS PERMISSIVE FOR DELETE TO themis_kernel USING (kernel.company_writable(company_id));

ALTER TABLE kernel.stock_status_change ENABLE ROW LEVEL SECURITY;

ALTER TABLE kernel.stock_status_change FORCE ROW LEVEL SECURITY;

CREATE POLICY rls_migrator_all ON kernel.stock_status_change AS PERMISSIVE FOR ALL TO themis_migrator USING (true) WITH CHECK (true);

CREATE POLICY rls_kernel_select ON kernel.stock_status_change AS PERMISSIVE FOR SELECT TO themis_kernel USING (kernel.company_visible(company_id));

CREATE POLICY rls_kernel_insert ON kernel.stock_status_change AS PERMISSIVE FOR INSERT TO themis_kernel WITH CHECK (kernel.company_writable(company_id));

CREATE POLICY rls_kernel_update ON kernel.stock_status_change AS PERMISSIVE FOR UPDATE TO themis_kernel USING (kernel.company_writable(company_id)) WITH CHECK (kernel.company_writable(company_id));

CREATE POLICY rls_kernel_delete ON kernel.stock_status_change AS PERMISSIVE FOR DELETE TO themis_kernel USING (kernel.company_writable(company_id));

ALTER TABLE kernel.warehouse ENABLE ROW LEVEL SECURITY;

ALTER TABLE kernel.warehouse FORCE ROW LEVEL SECURITY;

CREATE POLICY rls_migrator_all ON kernel.warehouse AS PERMISSIVE FOR ALL TO themis_migrator USING (true) WITH CHECK (true);

CREATE POLICY rls_kernel_select ON kernel.warehouse AS PERMISSIVE FOR SELECT TO themis_kernel USING (kernel.company_visible(NULL::uuid));

CREATE POLICY rls_kernel_insert ON kernel.warehouse AS PERMISSIVE FOR INSERT TO themis_kernel WITH CHECK (kernel.company_writable(company_id));

CREATE POLICY rls_kernel_update ON kernel.warehouse AS PERMISSIVE FOR UPDATE TO themis_kernel USING (kernel.company_writable(company_id)) WITH CHECK (kernel.company_writable(company_id));

CREATE POLICY rls_kernel_delete ON kernel.warehouse AS PERMISSIVE FOR DELETE TO themis_kernel USING (kernel.company_writable(company_id));

INSERT INTO kernel.__ef_migrations_history ("MigrationId", "ProductVersion")
VALUES ('20261226141824_RowLevelSecurity', '10.0.16');

COMMIT;
