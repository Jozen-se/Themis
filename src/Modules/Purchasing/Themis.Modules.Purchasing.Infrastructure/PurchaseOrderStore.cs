using Microsoft.EntityFrameworkCore;
using Themis.Kernel.Contracts.Persistence;
using Themis.Modules.Purchasing.Application;
using Themis.Modules.Purchasing.Domain;

namespace Themis.Modules.Purchasing.Infrastructure;

/// <summary>The module's rows through its data context, on the command's connection and transaction, as themis_purchasing (D-41, R-DB-01).</summary>
internal sealed class PurchaseOrderStore : IPurchaseOrderStore
{
    public async Task<PurchaseOrder?> FindAsync(IUnitOfWork unitOfWork, Guid id, CancellationToken cancellationToken)
    {
        await using PurchasingDbContext context = await PurchasingDbContext.OnUnitOfWorkAsync(unitOfWork, cancellationToken);
        return await context.PurchaseOrders.AsNoTracking().SingleOrDefaultAsync(order => order.Id == id, cancellationToken);
    }

    public async Task<IReadOnlyDictionary<Guid, PurchaseOrderLine>> LinesAsync(IUnitOfWork unitOfWork, Guid orderId, CancellationToken cancellationToken)
    {
        await using PurchasingDbContext context = await PurchasingDbContext.OnUnitOfWorkAsync(unitOfWork, cancellationToken);
        return await context.PurchaseOrderLines.AsNoTracking().Where(line => line.PurchaseOrderId == orderId).ToDictionaryAsync(line => line.Id, cancellationToken);
    }

    public async Task SaveAsync(IUnitOfWork unitOfWork, PurchaseOrder? order, bool isNew, IReadOnlyList<PurchaseOrderLine> newLines, IReadOnlyList<PurchaseOrderLine> changedLines, CancellationToken cancellationToken)
    {
        await using PurchasingDbContext context = await PurchasingDbContext.OnUnitOfWorkAsync(unitOfWork, cancellationToken);
        if (order is not null)
        {
            context.Entry(order).State = isNew ? EntityState.Added : EntityState.Modified;
        }

        context.PurchaseOrderLines.AddRange(newLines);
        context.PurchaseOrderLines.UpdateRange(changedLines);
        await context.SaveChangesAsync(cancellationToken);
    }
}
