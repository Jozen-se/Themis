START TRANSACTION;
DO $$ BEGIN IF EXISTS (SELECT 1 FROM kernel.posting_profile_rule r JOIN kernel.account a ON a.id = r.account_id JOIN kernel.company c ON c.id = r.company_id WHERE a.chart_id <> c.chart_of_accounts_id) THEN RAISE EXCEPTION 'A posting profile rule maps to an account outside its company''s chart of accounts; correct the rule before this migration (D-69, P5-11).'; END IF; END $$;

ALTER TABLE kernel.posting_profile_rule ADD chart_id uuid NULL;

UPDATE kernel.posting_profile_rule r SET chart_id = c.chart_of_accounts_id FROM kernel.company c WHERE c.id = r.company_id;

ALTER TABLE kernel.posting_profile_rule ALTER COLUMN chart_id SET NOT NULL;

ALTER TABLE kernel.company ADD CONSTRAINT ak_company_id_chart_of_accounts UNIQUE (id, chart_of_accounts_id);

ALTER TABLE kernel.account ADD CONSTRAINT ak_account_id_chart UNIQUE (id, chart_id);

CREATE INDEX "IX_posting_profile_rule_account_id_chart_id" ON kernel.posting_profile_rule (account_id, chart_id);

CREATE INDEX "IX_posting_profile_rule_company_id_chart_id" ON kernel.posting_profile_rule (company_id, chart_id);

ALTER TABLE kernel.posting_profile_rule ADD CONSTRAINT fk_posting_profile_rule_account_chart FOREIGN KEY (account_id, chart_id) REFERENCES kernel.account (id, chart_id) ON DELETE RESTRICT;

ALTER TABLE kernel.posting_profile_rule ADD CONSTRAINT fk_posting_profile_rule_company_chart FOREIGN KEY (company_id, chart_id) REFERENCES kernel.company (id, chart_of_accounts_id) ON DELETE RESTRICT;

INSERT INTO kernel.__ef_migrations_history ("MigrationId", "ProductVersion")
VALUES ('20261217172316_PostingProfileRuleChart', '10.0.16');

COMMIT;
