using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Themis.Kernel.Persistence.Migrations;

/// <summary>
/// Milestone 3 step 6, release 6-1 (D-91; C-10, C-20): what a posting of a module's document needs. kernel.document_type gains the movement
/// types a posting of the type may write (S6-3), set on the kernel's two stock types with one SYSTEM.MIGRATE event per row (D-51). The posting
/// profile accepts the two account roles of the goods receipt; expects_control is a stored expression, which PostgreSQL 16 cannot change in
/// place, so the column, its index and its foreign key are dropped and added again. themis_invariant may read kernel.document_link (D-80). An
/// inventory entry may have the movement type Receipt, and both ledger tables gain the party role of the document, empty on every existing
/// row. The two ledger tables are changed last. Until the commit the migration holds ACCESS EXCLUSIVE on document_type from its first statement, then
/// on posting_profile_rule (rewritten for its stored column), account, document_link and the two ledger tables, and SHARE ROW EXCLUSIVE on
/// party_role, so nothing is posted from the start. No ledger row is written, and the insert-only triggers stay (D-60). Fixed once merged (RR-39).
/// </summary>
internal sealed partial class ModulePosting : Migration
{
    /// <summary>The system user of every seeded row (WellKnownUsers.System), as literal text so the migration never reads code.</summary>
    private const string SystemUserId = "00000000-0000-7000-8000-000000000001";

    private const string CommandId = "00000000-0000-7000-8000-000000000f00";

    private static readonly string[] AccountColumns = ["account_id", "expects_control"];

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(
            "ALTER TABLE kernel.document_type " +
            "ADD COLUMN movement_types character varying(20)[] NOT NULL DEFAULT '{}'::character varying[], " +
            "ADD CONSTRAINT ck_document_type_movement_types CHECK (movement_types <@ ARRAY['AdjustmentIn', 'AdjustmentOut', 'Issue', 'ReturnIn', 'StatusOut', 'StatusIn', 'Receipt']::character varying[] AND (cardinality(movement_types) = 0 OR posts_inventory));");

        // D-91 (S6-3): what the two stock types of the kernel have posted since they were built.
        migrationBuilder.Sql(
            "WITH declared (code, movement_types) AS (VALUES ('INVENTORY_ADJUSTMENT', ARRAY['AdjustmentIn', 'AdjustmentOut']::character varying[]), ('STOCK_STATUS_CHANGE', ARRAY['StatusOut', 'StatusIn']::character varying[])), " +
            "changed AS (UPDATE kernel.document_type t SET movement_types = d.movement_types, updated_at = now(), updated_by = '" + SystemUserId + "', version = t.version + 1 " +
            "FROM declared d WHERE d.code = t.code RETURNING t.id, t.movement_types) " +
            "INSERT INTO kernel.audit_event (id, command_id, occurred_at, user_id, command_name, entity_type, entity_id, changes) " +
            "SELECT gen_random_uuid(), '" + CommandId + "', now(), '" + SystemUserId + "', 'SYSTEM.MIGRATE', 'DocumentType', id, " +
            "jsonb_build_object('movementTypes', jsonb_build_object('before', '', 'after', array_to_string(movement_types, ', '))) FROM changed;");

        // C-10: the role list and R-PP-06 with the two roles of the goods receipt; R-PP-04 through expects_control, of which
        // GOODS_RECEIVED_NOT_INVOICED is the fourth.
        migrationBuilder.Sql(
            "ALTER TABLE kernel.posting_profile_rule " +
            "DROP CONSTRAINT ck_posting_profile_rule_account_role, " +
            "DROP CONSTRAINT ck_posting_profile_rule_keys_by_role, " +
            "DROP CONSTRAINT fk_posting_profile_rule_account_control, " +
            "DROP COLUMN expects_control;");
        migrationBuilder.Sql(
            "ALTER TABLE kernel.posting_profile_rule " +
            "ADD COLUMN expects_control boolean NOT NULL GENERATED ALWAYS AS (account_role IN ('INVENTORY', 'RECEIVABLES', 'OUTPUT_VAT', 'GOODS_RECEIVED_NOT_INVOICED')) STORED, " +
            "ADD CONSTRAINT ck_posting_profile_rule_account_role CHECK (account_role IN ('INVENTORY', 'COGS', 'REVENUE', 'RECEIVABLES', 'OUTPUT_VAT', 'BANK', 'PAYMENT_DIFFERENCE', 'REALISED_FX', 'ROUNDING', 'INVENTORY_ADJUSTMENT', 'VAT_SETTLEMENT', 'OPENING_BALANCE', 'GOODS_RECEIVED_NOT_INVOICED', 'RECEIPT_REVERSAL_DIFFERENCE')), " +
            "ADD CONSTRAINT ck_posting_profile_rule_keys_by_role CHECK (" +
            "(account_role = 'INVENTORY' AND party_posting_group IS NULL AND ship_to_scope IS NULL AND tax_code_id IS NULL AND reason_code IS NULL)" +
            " OR (account_role = 'COGS' AND party_posting_group IS NULL AND tax_code_id IS NULL AND reason_code IS NULL)" +
            " OR (account_role = 'REVENUE' AND party_posting_group IS NULL AND reason_code IS NULL)" +
            " OR (account_role = 'RECEIVABLES' AND item_posting_group IS NULL AND ship_to_scope IS NULL AND tax_code_id IS NULL AND reason_code IS NULL)" +
            " OR (account_role = 'OUTPUT_VAT' AND item_posting_group IS NULL AND party_posting_group IS NULL AND ship_to_scope IS NULL AND reason_code IS NULL)" +
            " OR (account_role = 'BANK' AND item_posting_group IS NULL AND party_posting_group IS NULL AND ship_to_scope IS NULL AND tax_code_id IS NULL AND reason_code IS NULL)" +
            " OR (account_role = 'PAYMENT_DIFFERENCE' AND item_posting_group IS NULL AND party_posting_group IS NULL AND ship_to_scope IS NULL AND tax_code_id IS NULL AND reason_code IS NULL)" +
            " OR (account_role = 'REALISED_FX' AND item_posting_group IS NULL AND party_posting_group IS NULL AND ship_to_scope IS NULL AND tax_code_id IS NULL AND reason_code IS NULL)" +
            " OR (account_role = 'ROUNDING' AND item_posting_group IS NULL AND party_posting_group IS NULL AND ship_to_scope IS NULL AND tax_code_id IS NULL AND reason_code IS NULL)" +
            " OR (account_role = 'INVENTORY_ADJUSTMENT' AND party_posting_group IS NULL AND ship_to_scope IS NULL AND tax_code_id IS NULL)" +
            " OR (account_role = 'VAT_SETTLEMENT' AND item_posting_group IS NULL AND party_posting_group IS NULL AND ship_to_scope IS NULL AND tax_code_id IS NULL AND reason_code IS NULL)" +
            " OR (account_role = 'OPENING_BALANCE' AND item_posting_group IS NULL AND party_posting_group IS NULL AND ship_to_scope IS NULL AND tax_code_id IS NULL AND reason_code IS NULL)" +
            " OR (account_role = 'GOODS_RECEIVED_NOT_INVOICED' AND party_posting_group IS NULL AND ship_to_scope IS NULL AND tax_code_id IS NULL AND reason_code IS NULL)" +
            " OR (account_role = 'RECEIPT_REVERSAL_DIFFERENCE' AND party_posting_group IS NULL AND ship_to_scope IS NULL AND tax_code_id IS NULL AND reason_code IS NULL)" +
            "), " +
            "ADD CONSTRAINT fk_posting_profile_rule_account_control FOREIGN KEY (account_id, expects_control) REFERENCES kernel.account (id, is_control) ON DELETE RESTRICT;");
        migrationBuilder.Sql("CREATE INDEX \"IX_posting_profile_rule_account_id_expects_control\" ON kernel.posting_profile_rule (account_id, expects_control);");

        // D-80 (P14-3): the invariant check reads the links from the release that checks I-10 on; explicit as every grant and policy of that role.
        migrationBuilder.Sql("GRANT SELECT ON \"kernel\".\"document_link\" TO \"themis_invariant\";");
        migrationBuilder.Sql("CREATE POLICY rls_invariant_select ON kernel.document_link AS PERMISSIVE FOR SELECT TO themis_invariant USING (true);");

        // The two ledger tables last, one statement each: the checks of one statement share one scan of the table.
        migrationBuilder.Sql(
            "ALTER TABLE kernel.inventory_entry " +
            "DROP CONSTRAINT ck_inventory_entry_movement_type, " +
            "ADD COLUMN party_role_id uuid, " +
            "ADD CONSTRAINT ck_inventory_entry_movement_type CHECK (movement_type IN ('AdjustmentIn', 'AdjustmentOut', 'Issue', 'ReturnIn', 'StatusOut', 'StatusIn', 'Receipt')), " +
            "ADD CONSTRAINT fk_inventory_entry_party_role_company FOREIGN KEY (party_role_id, company_id) REFERENCES kernel.party_role (id, company_id) ON DELETE RESTRICT;");
        migrationBuilder.Sql("CREATE INDEX ix_inventory_entry_party_role ON kernel.inventory_entry (party_role_id, company_id) WHERE party_role_id IS NOT NULL;");

        migrationBuilder.Sql(
            "ALTER TABLE kernel.journal_line " +
            "ADD COLUMN party_role_id uuid, " +
            "ADD CONSTRAINT fk_journal_line_party_role_company FOREIGN KEY (party_role_id, company_id) REFERENCES kernel.party_role (id, company_id) ON DELETE RESTRICT;");
        migrationBuilder.Sql("CREATE INDEX ix_journal_line_party_role ON kernel.journal_line (party_role_id, company_id) WHERE party_role_id IS NOT NULL;");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("DROP POLICY rls_invariant_select ON kernel.document_link;");
        migrationBuilder.Sql("REVOKE SELECT ON \"kernel\".\"document_link\" FROM \"themis_invariant\";");

        migrationBuilder.DropForeignKey(
            name: "fk_inventory_entry_party_role_company",
            schema: "kernel",
            table: "inventory_entry");

        migrationBuilder.DropForeignKey(
            name: "fk_journal_line_party_role_company",
            schema: "kernel",
            table: "journal_line");

        migrationBuilder.DropCheckConstraint(
            name: "ck_posting_profile_rule_account_role",
            schema: "kernel",
            table: "posting_profile_rule");

        migrationBuilder.DropCheckConstraint(
            name: "ck_posting_profile_rule_keys_by_role",
            schema: "kernel",
            table: "posting_profile_rule");

        migrationBuilder.DropIndex(
            name: "ix_journal_line_party_role",
            schema: "kernel",
            table: "journal_line");

        migrationBuilder.DropIndex(
            name: "ix_inventory_entry_party_role",
            schema: "kernel",
            table: "inventory_entry");

        migrationBuilder.DropCheckConstraint(
            name: "ck_inventory_entry_movement_type",
            schema: "kernel",
            table: "inventory_entry");

        migrationBuilder.DropCheckConstraint(
            name: "ck_document_type_movement_types",
            schema: "kernel",
            table: "document_type");

        migrationBuilder.DropColumn(
            name: "party_role_id",
            schema: "kernel",
            table: "journal_line");

        migrationBuilder.DropColumn(
            name: "party_role_id",
            schema: "kernel",
            table: "inventory_entry");

        migrationBuilder.DropColumn(
            name: "movement_types",
            schema: "kernel",
            table: "document_type");

        migrationBuilder.DropForeignKey(
            name: "fk_posting_profile_rule_account_control",
            schema: "kernel",
            table: "posting_profile_rule");

        migrationBuilder.DropColumn(
            name: "expects_control",
            schema: "kernel",
            table: "posting_profile_rule");

        migrationBuilder.AddColumn<bool>(
            name: "expects_control",
            schema: "kernel",
            table: "posting_profile_rule",
            type: "boolean",
            nullable: false,
            computedColumnSql: "account_role IN ('INVENTORY', 'RECEIVABLES', 'OUTPUT_VAT')",
            stored: true);

        migrationBuilder.CreateIndex(
            name: "IX_posting_profile_rule_account_id_expects_control",
            schema: "kernel",
            table: "posting_profile_rule",
            columns: AccountColumns);

        migrationBuilder.Sql("ALTER TABLE kernel.posting_profile_rule ADD CONSTRAINT fk_posting_profile_rule_account_control FOREIGN KEY (account_id, expects_control) REFERENCES kernel.account (id, is_control) ON DELETE RESTRICT;");

        migrationBuilder.AddCheckConstraint(
            name: "ck_posting_profile_rule_account_role",
            schema: "kernel",
            table: "posting_profile_rule",
            sql: "account_role IN ('INVENTORY', 'COGS', 'REVENUE', 'RECEIVABLES', 'OUTPUT_VAT', 'BANK', 'PAYMENT_DIFFERENCE', 'REALISED_FX', 'ROUNDING', 'INVENTORY_ADJUSTMENT', 'VAT_SETTLEMENT', 'OPENING_BALANCE')");

        migrationBuilder.AddCheckConstraint(
            name: "ck_posting_profile_rule_keys_by_role",
            schema: "kernel",
            table: "posting_profile_rule",
            sql: "(account_role = 'INVENTORY' AND party_posting_group IS NULL AND ship_to_scope IS NULL AND tax_code_id IS NULL AND reason_code IS NULL) OR (account_role = 'COGS' AND party_posting_group IS NULL AND tax_code_id IS NULL AND reason_code IS NULL) OR (account_role = 'REVENUE' AND party_posting_group IS NULL AND reason_code IS NULL) OR (account_role = 'RECEIVABLES' AND item_posting_group IS NULL AND ship_to_scope IS NULL AND tax_code_id IS NULL AND reason_code IS NULL) OR (account_role = 'OUTPUT_VAT' AND item_posting_group IS NULL AND party_posting_group IS NULL AND ship_to_scope IS NULL AND reason_code IS NULL) OR (account_role = 'BANK' AND item_posting_group IS NULL AND party_posting_group IS NULL AND ship_to_scope IS NULL AND tax_code_id IS NULL AND reason_code IS NULL) OR (account_role = 'PAYMENT_DIFFERENCE' AND item_posting_group IS NULL AND party_posting_group IS NULL AND ship_to_scope IS NULL AND tax_code_id IS NULL AND reason_code IS NULL) OR (account_role = 'REALISED_FX' AND item_posting_group IS NULL AND party_posting_group IS NULL AND ship_to_scope IS NULL AND tax_code_id IS NULL AND reason_code IS NULL) OR (account_role = 'ROUNDING' AND item_posting_group IS NULL AND party_posting_group IS NULL AND ship_to_scope IS NULL AND tax_code_id IS NULL AND reason_code IS NULL) OR (account_role = 'INVENTORY_ADJUSTMENT' AND party_posting_group IS NULL AND ship_to_scope IS NULL AND tax_code_id IS NULL) OR (account_role = 'VAT_SETTLEMENT' AND item_posting_group IS NULL AND party_posting_group IS NULL AND ship_to_scope IS NULL AND tax_code_id IS NULL AND reason_code IS NULL) OR (account_role = 'OPENING_BALANCE' AND item_posting_group IS NULL AND party_posting_group IS NULL AND ship_to_scope IS NULL AND tax_code_id IS NULL AND reason_code IS NULL)");

        migrationBuilder.AddCheckConstraint(
            name: "ck_inventory_entry_movement_type",
            schema: "kernel",
            table: "inventory_entry",
            sql: "movement_type IN ('AdjustmentIn', 'AdjustmentOut', 'Issue', 'ReturnIn', 'StatusOut', 'StatusIn')");
    }
}
