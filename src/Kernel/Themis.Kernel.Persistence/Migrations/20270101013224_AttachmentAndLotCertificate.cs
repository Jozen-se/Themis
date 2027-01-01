using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Themis.Kernel.Persistence.Migrations;

/// <summary>
/// Milestone 3 step 4, release 4-1 (D-89): kernel.attachment, the metadata of a stored file, and kernel.attachment_content, its bytes, with the
/// one-time bind and the immutability of R-ATT-01 as triggers in the form of D-60; and lot.certificate_attachment_id, empty on every existing
/// row. Both new tables have a company, empty for an installation-wide owner, so they get the row-level security of every such table (D-79),
/// as literal text; a trigger keeps the company of the bytes that of the metadata. kernel.attachment allows one update, the bind, and one that
/// changes nothing; kernel.attachment_content allows none, through the function of the ledger tables. Explicit grants for themis_kernel: no
/// DELETE, and UPDATE of the three columns of the bind only. The new column takes ACCESS EXCLUSIVE on kernel.lot without a rewrite; its index
/// reads that table, and its foreign key takes SHARE ROW EXCLUSIVE on it; the two foreign keys to kernel.company take SHARE ROW EXCLUSIVE there; all
/// locks last until the migration commits. Fixed once merged (RR-39).
/// </summary>
internal sealed partial class AttachmentAndLotCertificate : Migration
{
    private static readonly string[] OwnerIndexColumns = ["owner_type", "owner_id", "created_at", "id"];

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "certificate_attachment_id",
            schema: "kernel",
            table: "lot",
            type: "uuid",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "attachment",
            schema: "kernel",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                owner_type = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                owner_id = table.Column<Guid>(type: "uuid", nullable: true),
                company_id = table.Column<Guid>(type: "uuid", nullable: true),
                file_name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                media_type = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                size_bytes = table.Column<long>(type: "bigint", nullable: false),
                sha256 = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                storage_key = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                classification = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                created_by = table.Column<Guid>(type: "uuid", nullable: false),
                bound_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                bound_by = table.Column<Guid>(type: "uuid", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_attachment", x => x.id);
                table.UniqueConstraint("ak_attachment_storage_key", x => x.storage_key);
                table.CheckConstraint("ck_attachment_bound", "(owner_id IS NULL) = (bound_at IS NULL) AND (owner_id IS NULL) = (bound_by IS NULL)");
                table.CheckConstraint("ck_attachment_classification", "classification IN ('Internal', 'Customer')");
                table.CheckConstraint("ck_attachment_file_name", "btrim(file_name) <> ''");
                table.CheckConstraint("ck_attachment_media_type", "media_type IN ('application/pdf', 'image/png', 'image/jpeg', 'image/tiff')");
                table.CheckConstraint("ck_attachment_owner_type", "owner_type IN ('Lot')");
                table.CheckConstraint("ck_attachment_sha256", "sha256 ~ '^[0-9a-f]{64}$'");
                table.CheckConstraint("ck_attachment_size_bytes", "size_bytes > 0");
                table.ForeignKey(
                    name: "fk_attachment_company",
                    column: x => x.company_id,
                    principalSchema: "kernel",
                    principalTable: "company",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "attachment_content",
            schema: "kernel",
            columns: table => new
            {
                attachment_id = table.Column<Guid>(type: "uuid", nullable: false),
                company_id = table.Column<Guid>(type: "uuid", nullable: true),
                content = table.Column<byte[]>(type: "bytea", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_attachment_content", x => x.attachment_id);
                table.ForeignKey(
                    name: "fk_attachment_content_attachment",
                    column: x => x.attachment_id,
                    principalSchema: "kernel",
                    principalTable: "attachment",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "fk_attachment_content_company",
                    column: x => x.company_id,
                    principalSchema: "kernel",
                    principalTable: "company",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateIndex(
            name: "ix_lot_certificate_attachment_id",
            schema: "kernel",
            table: "lot",
            column: "certificate_attachment_id");

        migrationBuilder.CreateIndex(
            name: "ix_attachment_company_id",
            schema: "kernel",
            table: "attachment",
            column: "company_id");

        migrationBuilder.CreateIndex(
            name: "ix_attachment_owner",
            schema: "kernel",
            table: "attachment",
            columns: OwnerIndexColumns);

        migrationBuilder.CreateIndex(
            name: "ix_attachment_content_company_id",
            schema: "kernel",
            table: "attachment_content",
            column: "company_id");

        migrationBuilder.AddForeignKey(
            name: "fk_lot_certificate_attachment",
            schema: "kernel",
            table: "lot",
            column: "certificate_attachment_id",
            principalSchema: "kernel",
            principalTable: "attachment",
            principalColumn: "id",
            onDelete: ReferentialAction.Restrict);

        // R-ATT-01 in the form of D-60: once stored, an attachment is bound to its owner once, and nothing else changes. An update that changes
        // no column passes: it takes nothing away.
        migrationBuilder.Sql(
            """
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
            """);
        migrationBuilder.Sql("ALTER FUNCTION kernel.attachment_bind_only() OWNER TO themis_migrator;");
        migrationBuilder.Sql("CREATE TRIGGER tr_attachment_immutable BEFORE UPDATE OR DELETE ON kernel.attachment FOR EACH ROW EXECUTE FUNCTION kernel.attachment_bind_only();");
        migrationBuilder.Sql("CREATE TRIGGER tr_attachment_no_truncate BEFORE TRUNCATE ON kernel.attachment FOR EACH STATEMENT EXECUTE FUNCTION kernel.attachment_bind_only();");
        // No role holds EXECUTE on the shared function (step 2b), and creating a trigger needs it: granted for these two statements only.
        migrationBuilder.Sql("GRANT EXECUTE ON FUNCTION kernel.ledger_row_immutable() TO themis_migrator;");
        migrationBuilder.Sql("CREATE TRIGGER tr_attachment_content_immutable BEFORE UPDATE OR DELETE ON kernel.attachment_content FOR EACH ROW EXECUTE FUNCTION kernel.ledger_row_immutable();");
        migrationBuilder.Sql("CREATE TRIGGER tr_attachment_content_no_truncate BEFORE TRUNCATE ON kernel.attachment_content FOR EACH STATEMENT EXECUTE FUNCTION kernel.ledger_row_immutable();");
        migrationBuilder.Sql("REVOKE ALL ON FUNCTION kernel.ledger_row_immutable() FROM themis_migrator;");

        // D-79, D-89: a composite foreign key does not hold an empty company, so a trigger compares the two. An empty or unknown attachment_id
        // passes here and meets NOT NULL or the foreign key. Neither row can change afterwards.
        migrationBuilder.Sql(
            """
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
            """);
        migrationBuilder.Sql("ALTER FUNCTION kernel.attachment_content_company() OWNER TO themis_migrator;");
        migrationBuilder.Sql("CREATE TRIGGER tr_attachment_content_company BEFORE INSERT ON kernel.attachment_content FOR EACH ROW EXECUTE FUNCTION kernel.attachment_content_company();");

        // As in step 2b: creating a trigger needs EXECUTE on its function, firing it does not, so the privilege is revoked last.
        migrationBuilder.Sql("REVOKE ALL ON FUNCTION kernel.attachment_bind_only() FROM PUBLIC;");
        migrationBuilder.Sql("REVOKE ALL ON FUNCTION kernel.attachment_bind_only() FROM themis_migrator;");
        migrationBuilder.Sql("REVOKE ALL ON FUNCTION kernel.attachment_content_company() FROM PUBLIC;");
        migrationBuilder.Sql("REVOKE ALL ON FUNCTION kernel.attachment_content_company() FROM themis_migrator;");

        // Row-level security on company scope (D-28, D-79), as migration RowLevelSecurity gave the tables before it; literal text (RR-39).
        migrationBuilder.Sql("ALTER TABLE kernel.attachment ENABLE ROW LEVEL SECURITY;");
        migrationBuilder.Sql("ALTER TABLE kernel.attachment FORCE ROW LEVEL SECURITY;");
        migrationBuilder.Sql("CREATE POLICY rls_migrator_all ON kernel.attachment AS PERMISSIVE FOR ALL TO themis_migrator USING (true) WITH CHECK (true);");
        migrationBuilder.Sql("CREATE POLICY rls_kernel_select ON kernel.attachment AS PERMISSIVE FOR SELECT TO themis_kernel USING (kernel.company_visible(company_id));");
        migrationBuilder.Sql("CREATE POLICY rls_kernel_insert ON kernel.attachment AS PERMISSIVE FOR INSERT TO themis_kernel WITH CHECK (kernel.company_writable(company_id));");
        migrationBuilder.Sql("CREATE POLICY rls_kernel_update ON kernel.attachment AS PERMISSIVE FOR UPDATE TO themis_kernel USING (kernel.company_writable(company_id)) WITH CHECK (kernel.company_writable(company_id));");
        migrationBuilder.Sql("CREATE POLICY rls_kernel_delete ON kernel.attachment AS PERMISSIVE FOR DELETE TO themis_kernel USING (kernel.company_writable(company_id));");
        migrationBuilder.Sql("ALTER TABLE kernel.attachment_content ENABLE ROW LEVEL SECURITY;");
        migrationBuilder.Sql("ALTER TABLE kernel.attachment_content FORCE ROW LEVEL SECURITY;");
        migrationBuilder.Sql("CREATE POLICY rls_migrator_all ON kernel.attachment_content AS PERMISSIVE FOR ALL TO themis_migrator USING (true) WITH CHECK (true);");
        migrationBuilder.Sql("CREATE POLICY rls_kernel_select ON kernel.attachment_content AS PERMISSIVE FOR SELECT TO themis_kernel USING (kernel.company_visible(company_id));");
        migrationBuilder.Sql("CREATE POLICY rls_kernel_insert ON kernel.attachment_content AS PERMISSIVE FOR INSERT TO themis_kernel WITH CHECK (kernel.company_writable(company_id));");
        migrationBuilder.Sql("CREATE POLICY rls_kernel_update ON kernel.attachment_content AS PERMISSIVE FOR UPDATE TO themis_kernel USING (kernel.company_writable(company_id)) WITH CHECK (kernel.company_writable(company_id));");
        migrationBuilder.Sql("CREATE POLICY rls_kernel_delete ON kernel.attachment_content AS PERMISSIVE FOR DELETE TO themis_kernel USING (kernel.company_writable(company_id));");

        // Explicit grants per table as literal text, fixed once merged (RR-39); the privilege matrix is the expected state the I-14 test checks.
        migrationBuilder.Sql("GRANT SELECT, INSERT ON \"kernel\".\"attachment\" TO \"themis_kernel\";");
        migrationBuilder.Sql("GRANT UPDATE (\"owner_id\", \"bound_at\", \"bound_by\") ON \"kernel\".\"attachment\" TO \"themis_kernel\";");
        migrationBuilder.Sql("GRANT SELECT, INSERT ON \"kernel\".\"attachment_content\" TO \"themis_kernel\";");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(
            name: "fk_lot_certificate_attachment",
            schema: "kernel",
            table: "lot");

        migrationBuilder.DropTable(
            name: "attachment_content",
            schema: "kernel");

        migrationBuilder.DropTable(
            name: "attachment",
            schema: "kernel");

        migrationBuilder.Sql("DROP FUNCTION IF EXISTS kernel.attachment_content_company();");
        migrationBuilder.Sql("DROP FUNCTION IF EXISTS kernel.attachment_bind_only();");

        migrationBuilder.DropIndex(
            name: "ix_lot_certificate_attachment_id",
            schema: "kernel",
            table: "lot");

        migrationBuilder.DropColumn(
            name: "certificate_attachment_id",
            schema: "kernel",
            table: "lot");
    }
}
