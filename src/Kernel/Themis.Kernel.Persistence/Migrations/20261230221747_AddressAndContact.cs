using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Themis.Kernel.Persistence.Migrations;

/// <summary>
/// Milestone 3 step 3, release 3-1 (D-88): kernel.address and kernel.contact, the two kinds of details of a party, which belong to the
/// installation and so have no row-level security; the postal key of a party, empty on every existing row, since no address exists yet; and
/// the foreign key of site.address_id. ex_address_legal_no_overlap keeps one Legal address per party at a time (R-MD-02) and uses
/// btree_gist, which the bootstrap script installs. Explicit grants for themis_kernel, no DELETE. The new column takes ACCESS EXCLUSIVE on
/// kernel.party without a rewrite; the foreign key reads kernel.site under SHARE ROW EXCLUSIVE; all locks last until the migration commits.
/// No command ever wrote site.address_id: a value put there by hand stops the migration. Fixed once merged (RR-39).
/// </summary>
internal sealed partial class AddressAndContact : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "duplicate_key_postal",
            schema: "kernel",
            table: "party",
            type: "character varying(20)",
            maxLength: 20,
            nullable: true);

        migrationBuilder.CreateTable(
            name: "address",
            schema: "kernel",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                party_id = table.Column<Guid>(type: "uuid", nullable: false),
                is_legal = table.Column<bool>(type: "boolean", nullable: false),
                is_bill_to = table.Column<bool>(type: "boolean", nullable: false),
                is_ship_to = table.Column<bool>(type: "boolean", nullable: false),
                attention = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                line1 = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                line2 = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                postal_code = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                city = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                region = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                country_code = table.Column<string>(type: "character varying(2)", maxLength: 2, nullable: false),
                valid_from = table.Column<DateOnly>(type: "date", nullable: false),
                valid_to = table.Column<DateOnly>(type: "date", nullable: true),
                is_anonymised = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                created_by = table.Column<Guid>(type: "uuid", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_by = table.Column<Guid>(type: "uuid", nullable: false),
                version = table.Column<long>(type: "bigint", nullable: false, defaultValue: 1L),
                extension = table.Column<string>(type: "jsonb", nullable: false, defaultValueSql: "'{}'::jsonb")
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_address", x => x.id);
                table.CheckConstraint("ck_address_anonymised", "NOT is_anonymised OR (line1 = 'Anonymised' AND postal_code = 'Anonymised' AND city = 'Anonymised' AND attention IS NULL AND line2 IS NULL AND region IS NULL)");
                table.CheckConstraint("ck_address_purposes", "is_legal OR is_bill_to OR is_ship_to");
                table.CheckConstraint("ck_address_validity", "isfinite(valid_from) AND (valid_to IS NULL OR (isfinite(valid_to) AND valid_to > valid_from))");
                table.ForeignKey(
                    name: "fk_address_party",
                    column: x => x.party_id,
                    principalSchema: "kernel",
                    principalTable: "party",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "contact",
            schema: "kernel",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                party_id = table.Column<Guid>(type: "uuid", nullable: false),
                name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                email = table.Column<string>(type: "character varying(254)", maxLength: 254, nullable: true),
                phone = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                job_title = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                for_ordering = table.Column<bool>(type: "boolean", nullable: false),
                for_invoicing = table.Column<bool>(type: "boolean", nullable: false),
                for_delivery = table.Column<bool>(type: "boolean", nullable: false),
                for_certificates = table.Column<bool>(type: "boolean", nullable: false),
                status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                is_anonymised = table.Column<bool>(type: "boolean", nullable: false, defaultValue: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                created_by = table.Column<Guid>(type: "uuid", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_by = table.Column<Guid>(type: "uuid", nullable: false),
                version = table.Column<long>(type: "bigint", nullable: false, defaultValue: 1L),
                extension = table.Column<string>(type: "jsonb", nullable: false, defaultValueSql: "'{}'::jsonb")
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_contact", x => x.id);
                table.CheckConstraint("ck_contact_anonymised", "NOT is_anonymised OR (status = 'Inactive' AND name = 'Anonymised contact' AND email IS NULL AND phone IS NULL AND job_title IS NULL)");
                table.CheckConstraint("ck_contact_status", "status IN ('Active', 'Inactive')");
                table.ForeignKey(
                    name: "fk_contact_party",
                    column: x => x.party_id,
                    principalSchema: "kernel",
                    principalTable: "party",
                    principalColumn: "id",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateIndex(
            name: "ix_site_address_id",
            schema: "kernel",
            table: "site",
            column: "address_id");

        migrationBuilder.CreateIndex(
            name: "ix_address_party_id",
            schema: "kernel",
            table: "address",
            column: "party_id");

        migrationBuilder.CreateIndex(
            name: "ix_contact_party_id",
            schema: "kernel",
            table: "contact",
            column: "party_id");

        migrationBuilder.AddForeignKey(
            name: "fk_site_address",
            schema: "kernel",
            table: "site",
            column: "address_id",
            principalSchema: "kernel",
            principalTable: "address",
            principalColumn: "id",
            onDelete: ReferentialAction.Restrict);

        // R-MD-02 (D-88): at most one Legal address of a party at a time, an anonymised one included.
        migrationBuilder.Sql("ALTER TABLE kernel.address ADD CONSTRAINT ex_address_legal_no_overlap EXCLUDE USING gist (party_id WITH =, daterange(valid_from, valid_to, '[)') WITH &&) WHERE (is_legal);");

        // Explicit grants per table as literal text, fixed once merged (RR-39); the privilege matrix is the expected state the I-14 test checks.
        migrationBuilder.Sql("GRANT SELECT, INSERT, UPDATE ON \"kernel\".\"address\" TO \"themis_kernel\";");
        migrationBuilder.Sql("GRANT SELECT, INSERT, UPDATE ON \"kernel\".\"contact\" TO \"themis_kernel\";");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(
            name: "fk_site_address",
            schema: "kernel",
            table: "site");

        migrationBuilder.DropTable(
            name: "address",
            schema: "kernel");

        migrationBuilder.DropTable(
            name: "contact",
            schema: "kernel");

        migrationBuilder.DropIndex(
            name: "ix_site_address_id",
            schema: "kernel",
            table: "site");

        migrationBuilder.DropColumn(
            name: "duplicate_key_postal",
            schema: "kernel",
            table: "party");
    }
}
