using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Themis.Kernel.Persistence.Migrations;

/// <summary>
/// Milestone 2 step 9, INVENTORY_ADJUSTMENT.REVERSE (step 9 brief, P9-1, P9-7; D-74). Adds to kernel.document the nullable
/// columns reason, reversed_at, reversed_by and reversal_posting_date with ck_document_reversal, which ties the last three to
/// status Reversed (reason is left out: other commands will set it), and replaces the two plain indexes on
/// reversal_of_entry_id of kernel.journal_entry and kernel.inventory_entry by unique partial ones, so an entry has at most one
/// reversing entry (R-LED-01). No change to existing rows: no document is Reversed and no entry reverses another before this
/// step. The table grants of themis_kernel on kernel.document cover the new columns. Fixed once merged (RR-39).
/// </summary>
internal sealed partial class ReversalFieldsAndUniqueLinks : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_journal_entry_reversal_of_entry_id",
            schema: "kernel",
            table: "journal_entry");

        migrationBuilder.DropIndex(
            name: "IX_inventory_entry_reversal_of_entry_id",
            schema: "kernel",
            table: "inventory_entry");

        migrationBuilder.AddColumn<string>(
            name: "reason",
            schema: "kernel",
            table: "document",
            type: "text",
            nullable: true);

        migrationBuilder.AddColumn<DateOnly>(
            name: "reversal_posting_date",
            schema: "kernel",
            table: "document",
            type: "date",
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "reversed_at",
            schema: "kernel",
            table: "document",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "reversed_by",
            schema: "kernel",
            table: "document",
            type: "uuid",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "ux_journal_entry_reversal_of",
            schema: "kernel",
            table: "journal_entry",
            column: "reversal_of_entry_id",
            unique: true,
            filter: "reversal_of_entry_id IS NOT NULL");

        migrationBuilder.CreateIndex(
            name: "ux_inventory_entry_reversal_of",
            schema: "kernel",
            table: "inventory_entry",
            column: "reversal_of_entry_id",
            unique: true,
            filter: "reversal_of_entry_id IS NOT NULL");

        migrationBuilder.AddCheckConstraint(
            name: "ck_document_reversal",
            schema: "kernel",
            table: "document",
            sql: "(status = 'Reversed') = (reversed_at IS NOT NULL) AND (status = 'Reversed') = (reversed_by IS NOT NULL) AND (status = 'Reversed') = (reversal_posting_date IS NOT NULL)");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "ux_journal_entry_reversal_of",
            schema: "kernel",
            table: "journal_entry");

        migrationBuilder.DropIndex(
            name: "ux_inventory_entry_reversal_of",
            schema: "kernel",
            table: "inventory_entry");

        migrationBuilder.DropCheckConstraint(
            name: "ck_document_reversal",
            schema: "kernel",
            table: "document");

        migrationBuilder.DropColumn(
            name: "reason",
            schema: "kernel",
            table: "document");

        migrationBuilder.DropColumn(
            name: "reversal_posting_date",
            schema: "kernel",
            table: "document");

        migrationBuilder.DropColumn(
            name: "reversed_at",
            schema: "kernel",
            table: "document");

        migrationBuilder.DropColumn(
            name: "reversed_by",
            schema: "kernel",
            table: "document");

        migrationBuilder.CreateIndex(
            name: "IX_journal_entry_reversal_of_entry_id",
            schema: "kernel",
            table: "journal_entry",
            column: "reversal_of_entry_id");

        migrationBuilder.CreateIndex(
            name: "IX_inventory_entry_reversal_of_entry_id",
            schema: "kernel",
            table: "inventory_entry",
            column: "reversal_of_entry_id");
    }
}
