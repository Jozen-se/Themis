using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Themis.Kernel.Persistence.Migrations;

/// <summary>
/// Milestone 2 step 6, the number series prefix template (step 6 brief, Build item 1; Specification, NumberSeries). The
/// migration first asserts that no PerFiscalYear series of a type other than JOURNAL_ENTRY exists and stops with an
/// exception when one does, because the only approved change to existing rows is the JOURNAL_ENTRY template. It then adds
/// number_series.prefix_template, sets JE{fiscal_year}- on every existing JOURNAL_ENTRY series (the data change the owner
/// approved on 2026-10-19, Build Brief step 6) with one audit event per changed row under the system user, command name
/// SYSTEM.MIGRATE and the one command id of this migration (R-AUD-01, D-51), written first from the rows themselves, and
/// the row's updated_at and updated_by, and only then adds the check that a PerFiscalYear series has a template
/// containing {fiscal_year} exactly once and a Continuous series has none. No new table, so no grant changes (I-14). Every
/// statement is literal text, fixed once merged (RR-39).
/// </summary>
internal sealed partial class NumberSeriesPrefixTemplate : Migration
{
    /// <summary>The system user of every seeded row (WellKnownUsers.System), as literal text so the migration never reads code.</summary>
    private const string SystemUserId = "00000000-0000-7000-8000-000000000001";
    private const string CommandId = "00000000-0000-7000-8000-000000000c00";

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Stop before any change when a PerFiscalYear series of another type exists: giving it a template is a data change the owner has not approved.
        migrationBuilder.Sql(
            "DO $$ BEGIN IF EXISTS (SELECT 1 FROM kernel.number_series WHERE scope = 'PerFiscalYear' AND document_type <> 'JOURNAL_ENTRY') " +
            "THEN RAISE EXCEPTION 'A PerFiscalYear number series of a type other than JOURNAL_ENTRY exists; only the JOURNAL_ENTRY template is an approved data change (step 6 brief).'; END IF; END $$;");

        migrationBuilder.Sql("ALTER TABLE kernel.number_series ADD prefix_template text NULL;");

        // The approved data change (owner, 2026-10-19; Build Brief step 6): every existing JOURNAL_ENTRY series gets JE{fiscal_year}-,
        // each with its audit event (R-AUD-01), as the earlier data-changing migrations write one.
        migrationBuilder.Sql(
            "INSERT INTO kernel.audit_event (id, command_id, occurred_at, user_id, command_name, entity_type, entity_id, changes) " +
            "SELECT gen_random_uuid(), '" + CommandId + "', now(), '" + SystemUserId + "', 'SYSTEM.MIGRATE', 'NumberSeries', s.id, " +
            "jsonb_build_object('prefixTemplate', jsonb_build_object('before', NULL, 'after', 'JE{fiscal_year}-')) " +
            "FROM kernel.number_series s WHERE s.document_type = 'JOURNAL_ENTRY' AND s.prefix_template IS NULL;");
        migrationBuilder.Sql(
            "UPDATE kernel.number_series SET prefix_template = 'JE{fiscal_year}-', updated_at = now(), updated_by = '" + SystemUserId + "' WHERE document_type = 'JOURNAL_ENTRY';");

        migrationBuilder.Sql(
            "ALTER TABLE kernel.number_series ADD CONSTRAINT ck_number_series_prefix_template CHECK (CASE WHEN scope = 'PerFiscalYear' THEN prefix_template IS NOT NULL AND length(prefix_template) - length(replace(prefix_template, '{fiscal_year}', '')) = 13 ELSE prefix_template IS NULL END);");
    }

    /// <inheritdoc />
    /// <remarks>The audit events of the Up stay (the D-60 triggers refuse their removal).</remarks>
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("ALTER TABLE kernel.number_series DROP CONSTRAINT ck_number_series_prefix_template;");
        migrationBuilder.Sql("ALTER TABLE kernel.number_series DROP COLUMN prefix_template;");
    }
}
