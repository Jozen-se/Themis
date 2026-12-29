using Microsoft.EntityFrameworkCore;
using Themis.Kernel.Contracts.Persistence;
using Themis.Modules.Purchasing.Contracts;

namespace Themis.Modules.Purchasing.Infrastructure;

/// <summary>
/// The Purchasing module's data context (D-26), enlisted in the command's connection and transaction (D-41). Every
/// asynchronous statement switches to themis_purchasing first through <see cref="PurchasingRoleInterceptor"/> (R-DB-01,
/// RR-62). It maps no table yet: the first one comes in step 5 (P31-1).
/// </summary>
internal sealed class PurchasingDbContext : DbContext
{
    public PurchasingDbContext(DbContextOptions<PurchasingDbContext> options)
        : base(options)
    {
    }

    public static async Task<PurchasingDbContext> OnUnitOfWorkAsync(IUnitOfWork unitOfWork, CancellationToken cancellationToken)
    {
        UnitOfWorkConnection shared = await unitOfWork.ForRoleAsync(PurchasingRoleInterceptor.Role, cancellationToken);
        DbContextOptions<PurchasingDbContext> options = new DbContextOptionsBuilder<PurchasingDbContext>()
            .UseNpgsql(shared.Connection)
            .AddInterceptors(new PurchasingRoleInterceptor(unitOfWork))
            .Options;
        PurchasingDbContext context = new(options);
        await context.Database.UseTransactionAsync(shared.Transaction, cancellationToken);
        return context;
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.HasDefaultSchema(PurchasingContracts.SchemaName);
}
