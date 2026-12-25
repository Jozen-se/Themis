using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Themis.Kernel.Persistence.Migrations;

/// <summary>
/// Retest fix release R1 (D-77, RF-2 and RF-6). Three checks that no date of kernel.document, kernel.inventory_entry and
/// kernel.journal_entry is one of PostgreSQL's infinities, as which the first and last calendar day were stored (RT-01); a
/// database that holds such a row must be recreated, since ledger rows never change. And reporting.stock_by_warehouse, replaced with
/// the same columns, owner and grants: a warehouse's share is divided in whole minor units with div(), which cuts exactly, where
/// the numeric division before it kept about 16 significant digits and could round a large share up (RT-05, D-54). Fixed once
/// merged (RR-39).
/// </summary>
internal sealed partial class FiniteDatesAndStockValueShares : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddCheckConstraint(
            name: "ck_journal_entry_dates_finite",
            schema: "kernel",
            table: "journal_entry",
            sql: "isfinite(document_date) AND isfinite(posting_date)");

        migrationBuilder.AddCheckConstraint(
            name: "ck_inventory_entry_dates_finite",
            schema: "kernel",
            table: "inventory_entry",
            sql: "isfinite(document_date) AND isfinite(posting_date)");

        migrationBuilder.AddCheckConstraint(
            name: "ck_document_dates_finite",
            schema: "kernel",
            table: "document",
            sql: "isfinite(document_date) AND (posting_date IS NULL OR isfinite(posting_date)) AND (reversal_posting_date IS NULL OR isfinite(reversal_posting_date))");

        // D-54 as in the ReportingStockByWarehouse migration; only share_value differs.
        migrationBuilder.Sql(
            """
            CREATE OR REPLACE VIEW reporting.stock_by_warehouse AS
            WITH balance AS (
                SELECT b.company_id, b.item_id, b.warehouse_id,
                       sum(b.on_hand_base) AS on_hand_total,
                       coalesce(sum(b.on_hand_base) FILTER (WHERE b.stock_status = 'Available'), 0) AS on_hand_available,
                       coalesce(sum(b.on_hand_base) FILTER (WHERE b.stock_status = 'Blocked'), 0) AS on_hand_blocked,
                       sum(b.reserved_base) AS reserved
                FROM kernel.stock_balance b
                GROUP BY b.company_id, b.item_id, b.warehouse_id
                HAVING sum(b.on_hand_base) <> 0
            ),
            share AS (
                SELECT bal.company_id, bal.item_id, bal.warehouse_id,
                       bal.on_hand_total, bal.on_hand_available, bal.on_hand_blocked, bal.reserved,
                       s.inventory_value, s.average_cost,
                       trunc(div(s.inventory_value * power(10::numeric, cur.minor_units) * bal.on_hand_total, NULLIF(s.quantity_base, 0)) * power(10::numeric, -cur.minor_units), cur.minor_units) AS share_value,
                       row_number() OVER (PARTITION BY bal.company_id, bal.item_id ORDER BY bal.on_hand_total DESC, bal.warehouse_id) AS allocation_rank
                FROM balance bal
                JOIN kernel.item_cost_state s ON s.company_id = bal.company_id AND s.item_id = bal.item_id
                JOIN kernel.company c ON c.id = bal.company_id
                JOIN kernel.currency cur ON cur.code = c.base_currency
            ),
            allocated AS (
                SELECT sh.*,
                       sh.share_value + CASE WHEN sh.allocation_rank = 1 THEN sh.inventory_value - sum(sh.share_value) OVER (PARTITION BY sh.company_id, sh.item_id) ELSE 0 END AS stock_value
                FROM share sh
            )
            SELECT a.company_id,
                   c.code AS company_code,
                   a.item_id,
                   i.item_number,
                   i.description AS item_description,
                   a.warehouse_id,
                   w.code AS warehouse_code,
                   i.base_unit AS unit_code,
                   a.on_hand_total,
                   a.on_hand_available,
                   a.on_hand_blocked,
                   a.reserved,
                   a.stock_value,
                   c.base_currency AS currency_code,
                   a.average_cost AS item_average_cost
            FROM allocated a
            JOIN kernel.company c ON c.id = a.company_id
            JOIN kernel.item i ON i.id = a.item_id
            JOIN kernel.warehouse w ON w.id = a.warehouse_id
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql(
            """
            CREATE OR REPLACE VIEW reporting.stock_by_warehouse AS
            WITH balance AS (
                SELECT b.company_id, b.item_id, b.warehouse_id,
                       sum(b.on_hand_base) AS on_hand_total,
                       coalesce(sum(b.on_hand_base) FILTER (WHERE b.stock_status = 'Available'), 0) AS on_hand_available,
                       coalesce(sum(b.on_hand_base) FILTER (WHERE b.stock_status = 'Blocked'), 0) AS on_hand_blocked,
                       sum(b.reserved_base) AS reserved
                FROM kernel.stock_balance b
                GROUP BY b.company_id, b.item_id, b.warehouse_id
                HAVING sum(b.on_hand_base) <> 0
            ),
            share AS (
                SELECT bal.company_id, bal.item_id, bal.warehouse_id,
                       bal.on_hand_total, bal.on_hand_available, bal.on_hand_blocked, bal.reserved,
                       s.inventory_value, s.average_cost,
                       trunc(s.inventory_value * bal.on_hand_total / NULLIF(s.quantity_base, 0), cur.minor_units) AS share_value,
                       row_number() OVER (PARTITION BY bal.company_id, bal.item_id ORDER BY bal.on_hand_total DESC, bal.warehouse_id) AS allocation_rank
                FROM balance bal
                JOIN kernel.item_cost_state s ON s.company_id = bal.company_id AND s.item_id = bal.item_id
                JOIN kernel.company c ON c.id = bal.company_id
                JOIN kernel.currency cur ON cur.code = c.base_currency
            ),
            allocated AS (
                SELECT sh.*,
                       sh.share_value + CASE WHEN sh.allocation_rank = 1 THEN sh.inventory_value - sum(sh.share_value) OVER (PARTITION BY sh.company_id, sh.item_id) ELSE 0 END AS stock_value
                FROM share sh
            )
            SELECT a.company_id,
                   c.code AS company_code,
                   a.item_id,
                   i.item_number,
                   i.description AS item_description,
                   a.warehouse_id,
                   w.code AS warehouse_code,
                   i.base_unit AS unit_code,
                   a.on_hand_total,
                   a.on_hand_available,
                   a.on_hand_blocked,
                   a.reserved,
                   a.stock_value,
                   c.base_currency AS currency_code,
                   a.average_cost AS item_average_cost
            FROM allocated a
            JOIN kernel.company c ON c.id = a.company_id
            JOIN kernel.item i ON i.id = a.item_id
            JOIN kernel.warehouse w ON w.id = a.warehouse_id
            """);

        migrationBuilder.DropCheckConstraint(
            name: "ck_journal_entry_dates_finite",
            schema: "kernel",
            table: "journal_entry");

        migrationBuilder.DropCheckConstraint(
            name: "ck_inventory_entry_dates_finite",
            schema: "kernel",
            table: "inventory_entry");

        migrationBuilder.DropCheckConstraint(
            name: "ck_document_dates_finite",
            schema: "kernel",
            table: "document");
    }
}
