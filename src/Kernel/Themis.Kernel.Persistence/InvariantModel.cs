using Microsoft.EntityFrameworkCore;
using Themis.Kernel.Persistence.Entities.Invariants;

namespace Themis.Kernel.Persistence;

/// <summary>
/// The result tables of the invariant check program (milestone 2 step 14; D-80, P14-5). Insert-only by grants: themis_invariant holds
/// SELECT and INSERT, the kernel role SELECT, and nobody UPDATE or DELETE (I-14); there is no immutability trigger, so their owner,
/// themis_migrator, is not held back.
/// </summary>
internal static class InvariantModel
{
    public static void Configure(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<InvariantRun>(entity =>
        {
            entity.ToTable("invariant_run");
            entity.HasKey(e => e.Id).HasName("pk_invariant_run");
            entity.Property(e => e.Id).HasColumnName("id");
            entity.Property(e => e.StartedAt).HasColumnName("started_at");
            entity.Property(e => e.FinishedAt).HasColumnName("finished_at");
            entity.Property(e => e.RunnerVersion).HasColumnName("runner_version").HasMaxLength(100);
            entity.Property(e => e.QueryHash).HasColumnName("query_hash").HasMaxLength(64);
            // CLOSE and INVARIANT_RUN.READ read the run that finished last.
            entity.HasIndex(e => new { e.FinishedAt, e.Id }).HasDatabaseName("ix_invariant_run_finished_at");
            entity.ToTable(table =>
            {
                table.HasCheckConstraint("ck_invariant_run_times", "finished_at >= started_at");
                table.HasCheckConstraint("ck_invariant_run_query_hash", "query_hash ~ '^[0-9a-f]{64}$'");
            });
        });

        modelBuilder.Entity<InvariantFinding>(entity =>
        {
            entity.ToTable("invariant_finding");
            entity.HasKey(e => e.Id).HasName("pk_invariant_finding");
            entity.Property(e => e.Id).HasColumnName("id");
            entity.Property(e => e.RunId).HasColumnName("run_id");
            entity.Property(e => e.InvariantId).HasColumnName("invariant_id").HasMaxLength(10);
            entity.Property(e => e.CompanyId).HasColumnName("company_id");
            entity.Property(e => e.RowCount).HasColumnName("row_count");
            entity.Property(e => e.Sample).HasColumnName("sample").HasColumnType("jsonb");
            entity.HasOne<InvariantRun>().WithMany().HasForeignKey(e => e.RunId).HasConstraintName("fk_invariant_finding_run").OnDelete(DeleteBehavior.Restrict);
            // One finding per run, invariant and company; NULLS NOT DISTINCT so the finding without a company is one too.
            entity.HasIndex(e => new { e.RunId, e.InvariantId, e.CompanyId }).IsUnique().AreNullsDistinct(false).HasDatabaseName("ux_invariant_finding_run_invariant_company");
            entity.ToTable(table =>
            {
                table.HasCheckConstraint("ck_invariant_finding_invariant_id", "invariant_id ~ '^I-[0-9]{2}$'");
                table.HasCheckConstraint("ck_invariant_finding_row_count", "row_count > 0");
                // CASE, because AND gives no order of evaluation and jsonb_array_length raises on anything but an array.
                table.HasCheckConstraint("ck_invariant_finding_sample", "CASE WHEN jsonb_typeof(sample) = 'array' THEN jsonb_array_length(sample) BETWEEN 1 AND 20 ELSE false END");
            });
        });
    }
}
