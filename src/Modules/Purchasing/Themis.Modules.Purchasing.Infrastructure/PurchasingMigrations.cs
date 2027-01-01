using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Themis.Modules.Purchasing.Infrastructure;

/// <summary>
/// Applies the module's migrations (S5-5, D-90), after the kernel's and as themis_migrator. Only Themis.Migrator calls it; the
/// application never does. The script generation serves the golden migration scripts of RR-39, as KernelMigrations does for the kernel.
/// </summary>
internal static class PurchasingMigrations
{
    internal const string DesignTimeConnectionString = "Host=localhost;Database=themis;Username=themis_migrator;Password=design-time";

    public static async Task<IReadOnlyList<string>> PendingAsync(string migratorConnectionString, CancellationToken cancellationToken)
    {
        await using PurchasingDbContext context = PurchasingDbContext.ForMigrations(migratorConnectionString);
        return [.. await context.Database.GetPendingMigrationsAsync(cancellationToken)];
    }

    public static async Task ApplyAsync(string migratorConnectionString, CancellationToken cancellationToken)
    {
        await using PurchasingDbContext context = PurchasingDbContext.ForMigrations(migratorConnectionString);
        await context.Database.MigrateAsync(cancellationToken);
    }

    /// <summary>The ids of every migration the module holds, in order; needs no database.</summary>
    public static IReadOnlyList<string> All()
    {
        using PurchasingDbContext context = PurchasingDbContext.ForMigrations(DesignTimeConnectionString);
        return [.. context.Database.GetMigrations()];
    }

    /// <summary>The SQL of one migration on its own, from the one before it (none for the first), not idempotent and without a database (RR-39).</summary>
    public static string GenerateScript(string? fromMigration, string toMigration)
    {
        using PurchasingDbContext context = PurchasingDbContext.ForMigrations(DesignTimeConnectionString);
        return context.GetService<IMigrator>().GenerateScript(fromMigration ?? Migration.InitialDatabase, toMigration, MigrationsSqlGenerationOptions.Default);
    }
}
