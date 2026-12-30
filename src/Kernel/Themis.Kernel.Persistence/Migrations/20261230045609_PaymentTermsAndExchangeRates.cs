using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Themis.Kernel.Persistence.Migrations;

/// <summary>
/// Milestone 3 step 2, release 2-1 (P32-2, P32-3, P32-6; D-86): kernel.payment_terms and kernel.exchange_rate, installation-wide master
/// data without a company, so without row-level security. A payment terms code is unique, and so is a rate's pair, date and type
/// (R-MD-05); a rate is above zero and not NaN, which PostgreSQL sorts above every number. Explicit grants for themis_kernel, no DELETE.
/// Both tables are new and empty and no existing row is read or changed; the two foreign keys take SHARE ROW EXCLUSIVE on
/// kernel.currency until the migration commits. Fixed once merged (RR-39).
/// </summary>
internal sealed partial class PaymentTermsAndExchangeRates : Migration
{
    private static readonly string[] PairTypeDateColumns = ["from_currency", "to_currency", "rate_type", "rate_date"];

    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "exchange_rate",
            schema: "kernel",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                from_currency = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: false),
                to_currency = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: false),
                rate_date = table.Column<DateOnly>(type: "date", nullable: false),
                rate = table.Column<decimal>(type: "numeric(20,10)", nullable: false),
                rate_type = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                source = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                created_by = table.Column<Guid>(type: "uuid", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_by = table.Column<Guid>(type: "uuid", nullable: false),
                version = table.Column<long>(type: "bigint", nullable: false, defaultValue: 1L),
                extension = table.Column<string>(type: "jsonb", nullable: false, defaultValueSql: "'{}'::jsonb")
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_exchange_rate", x => x.id);
                table.CheckConstraint("ck_exchange_rate_currencies_differ", "from_currency <> to_currency");
                table.CheckConstraint("ck_exchange_rate_rate_date_finite", "isfinite(rate_date)");
                table.CheckConstraint("ck_exchange_rate_rate_positive", "rate > 0 AND rate <> 'NaN'::numeric");
                table.CheckConstraint("ck_exchange_rate_rate_type", "rate_type IN ('Daily', 'Manual')");
                table.ForeignKey(
                    name: "fk_exchange_rate_from_currency",
                    column: x => x.from_currency,
                    principalSchema: "kernel",
                    principalTable: "currency",
                    principalColumn: "code",
                    onDelete: ReferentialAction.Restrict);
                table.ForeignKey(
                    name: "fk_exchange_rate_to_currency",
                    column: x => x.to_currency,
                    principalSchema: "kernel",
                    principalTable: "currency",
                    principalColumn: "code",
                    onDelete: ReferentialAction.Restrict);
            });

        migrationBuilder.CreateTable(
            name: "payment_terms",
            schema: "kernel",
            columns: table => new
            {
                id = table.Column<Guid>(type: "uuid", nullable: false),
                code = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                net_days = table.Column<int>(type: "integer", nullable: false),
                basis = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                created_by = table.Column<Guid>(type: "uuid", nullable: false),
                updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                updated_by = table.Column<Guid>(type: "uuid", nullable: false),
                version = table.Column<long>(type: "bigint", nullable: false, defaultValue: 1L),
                extension = table.Column<string>(type: "jsonb", nullable: false, defaultValueSql: "'{}'::jsonb")
            },
            constraints: table =>
            {
                table.PrimaryKey("pk_payment_terms", x => x.id);
                table.UniqueConstraint("ak_payment_terms_code", x => x.code);
                table.CheckConstraint("ck_payment_terms_basis", "basis IN ('DocumentDate', 'EndOfMonth')");
                table.CheckConstraint("ck_payment_terms_net_days", "net_days BETWEEN 0 AND 365");
            });

        migrationBuilder.CreateIndex(
            name: "IX_exchange_rate_to_currency",
            schema: "kernel",
            table: "exchange_rate",
            column: "to_currency");

        migrationBuilder.CreateIndex(
            name: "ux_exchange_rate_pair_date_type",
            schema: "kernel",
            table: "exchange_rate",
            columns: PairTypeDateColumns,
            unique: true);

        // Explicit grants (Build Brief, database roles): literal SQL, so the script never moves with the privilege matrix.
        migrationBuilder.Sql("GRANT SELECT, INSERT, UPDATE ON \"kernel\".\"payment_terms\" TO \"themis_kernel\";");
        migrationBuilder.Sql("GRANT SELECT, INSERT, UPDATE ON \"kernel\".\"exchange_rate\" TO \"themis_kernel\";");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "exchange_rate",
            schema: "kernel");

        migrationBuilder.DropTable(
            name: "payment_terms",
            schema: "kernel");
    }
}
