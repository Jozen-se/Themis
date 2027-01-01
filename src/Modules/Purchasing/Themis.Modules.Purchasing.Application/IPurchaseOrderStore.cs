using Themis.Kernel.Contracts.Persistence;
using Themis.Modules.Purchasing.Domain;

namespace Themis.Modules.Purchasing.Application;

/// <summary>Persistence port of the module's own rows; every statement runs as themis_purchasing (R-DB-01). The document row the kernel locked holds another command on the same order off.</summary>
internal interface IPurchaseOrderStore
{
    Task<PurchaseOrder?> FindAsync(IUnitOfWork unitOfWork, Guid id, CancellationToken cancellationToken);

    /// <summary>The rows of every line the order ever had, those of Cancelled lines included, by line id.</summary>
    Task<IReadOnlyDictionary<Guid, PurchaseOrderLine>> LinesAsync(IUnitOfWork unitOfWork, Guid orderId, CancellationToken cancellationToken);

    /// <summary>Writes what changed in one step: a null order is left as it is.</summary>
    Task SaveAsync(IUnitOfWork unitOfWork, PurchaseOrder? order, bool isNew, IReadOnlyList<PurchaseOrderLine> newLines, IReadOnlyList<PurchaseOrderLine> changedLines, CancellationToken cancellationToken);
}
