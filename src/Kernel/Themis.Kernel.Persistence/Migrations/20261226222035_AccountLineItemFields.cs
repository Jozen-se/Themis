using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Themis.Kernel.Persistence.Migrations;

/// <summary>
/// Hardening release H-1 (H1-5; D-80, D-75, P11-2): a document line of type Account carries none of the eleven item fields. The
/// commands never wrote one; the check makes the database refuse it. Adding it reads every document line under an exclusive lock
/// (docs/operations-notes.md). No grant, row or policy changes. Fixed once merged (RR-39).
/// </summary>
internal sealed partial class AccountLineItemFields : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddCheckConstraint(
            name: "ck_document_line_account_line_item_fields",
            schema: "kernel",
            table: "document_line",
            sql: "line_type <> 'Account' OR (item_id IS NULL AND quantity IS NULL AND unit_code IS NULL AND quantity_base IS NULL AND warehouse_id IS NULL AND lot_id IS NULL AND stock_status IS NULL AND to_stock_status IS NULL AND entered_unit_cost IS NULL AND unit_cost IS NULL AND cost_amount IS NULL)");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropCheckConstraint(
            name: "ck_document_line_account_line_item_fields",
            schema: "kernel",
            table: "document_line");
    }
}
