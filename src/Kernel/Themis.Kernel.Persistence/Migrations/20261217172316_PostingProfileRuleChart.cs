using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Themis.Kernel.Persistence.Migrations;

/// <summary>
/// Milestone 2 step 5, the posting profile rule's chart (D-69, D-71; step 5 brief, item 1 and P5-11). The migration first
/// asserts that no rule's account lies outside its company's chart and stops with an exception when one does, so it never
/// fills a value that the composite keys would then refuse. It then adds posting_profile_rule.chart_id empty, fills it
/// from each rule's company, makes it required, and adds the unique keys on account (id, chart_id) and company (id,
/// chart_of_accounts_id) and the composite foreign keys (account_id, chart_id) and (company_id, chart_id), so the database
/// keeps a rule's account in its company's chart. The fill adds a derived value and changes no existing one; the owner
/// confirmed that reading on 2026-12-16 (P5-11). No new table, so no grant changes (I-14). Every statement is literal
/// text, fixed once merged (RR-39).
/// </summary>
internal sealed partial class PostingProfileRuleChart : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // P5-11: stop before any change when a rule's account lies outside its company's chart.
        migrationBuilder.Sql(
            "DO $$ BEGIN IF EXISTS (SELECT 1 FROM kernel.posting_profile_rule r JOIN kernel.account a ON a.id = r.account_id JOIN kernel.company c ON c.id = r.company_id WHERE a.chart_id <> c.chart_of_accounts_id) " +
            "THEN RAISE EXCEPTION 'A posting profile rule maps to an account outside its company''s chart of accounts; correct the rule before this migration (D-69, P5-11).'; END IF; END $$;");

        migrationBuilder.Sql("ALTER TABLE kernel.posting_profile_rule ADD chart_id uuid NULL;");
        migrationBuilder.Sql("UPDATE kernel.posting_profile_rule r SET chart_id = c.chart_of_accounts_id FROM kernel.company c WHERE c.id = r.company_id;");
        migrationBuilder.Sql("ALTER TABLE kernel.posting_profile_rule ALTER COLUMN chart_id SET NOT NULL;");

        migrationBuilder.Sql("ALTER TABLE kernel.company ADD CONSTRAINT ak_company_id_chart_of_accounts UNIQUE (id, chart_of_accounts_id);");
        migrationBuilder.Sql("ALTER TABLE kernel.account ADD CONSTRAINT ak_account_id_chart UNIQUE (id, chart_id);");
        migrationBuilder.Sql("CREATE INDEX \"IX_posting_profile_rule_account_id_chart_id\" ON kernel.posting_profile_rule (account_id, chart_id);");
        migrationBuilder.Sql("CREATE INDEX \"IX_posting_profile_rule_company_id_chart_id\" ON kernel.posting_profile_rule (company_id, chart_id);");
        migrationBuilder.Sql("ALTER TABLE kernel.posting_profile_rule ADD CONSTRAINT fk_posting_profile_rule_account_chart FOREIGN KEY (account_id, chart_id) REFERENCES kernel.account (id, chart_id) ON DELETE RESTRICT;");
        migrationBuilder.Sql("ALTER TABLE kernel.posting_profile_rule ADD CONSTRAINT fk_posting_profile_rule_company_chart FOREIGN KEY (company_id, chart_id) REFERENCES kernel.company (id, chart_of_accounts_id) ON DELETE RESTRICT;");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("ALTER TABLE kernel.posting_profile_rule DROP CONSTRAINT fk_posting_profile_rule_company_chart;");
        migrationBuilder.Sql("ALTER TABLE kernel.posting_profile_rule DROP CONSTRAINT fk_posting_profile_rule_account_chart;");
        migrationBuilder.Sql("DROP INDEX kernel.\"IX_posting_profile_rule_company_id_chart_id\";");
        migrationBuilder.Sql("DROP INDEX kernel.\"IX_posting_profile_rule_account_id_chart_id\";");
        migrationBuilder.Sql("ALTER TABLE kernel.account DROP CONSTRAINT ak_account_id_chart;");
        migrationBuilder.Sql("ALTER TABLE kernel.company DROP CONSTRAINT ak_company_id_chart_of_accounts;");
        migrationBuilder.Sql("ALTER TABLE kernel.posting_profile_rule DROP COLUMN chart_id;");
    }
}
