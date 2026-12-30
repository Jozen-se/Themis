using Themis.FixtureModule.Domain;
using Themis.Kernel.Contracts.Persistence;

namespace Themis.FixtureModule.Application;

/// <summary>Persistence port of the module's extension rows of orders and receipts; every statement runs as themis_fixture (R-DB-01).</summary>
internal interface IReceivingStore
{
    Task InsertClaimAsync(IUnitOfWork unitOfWork, ReceiptClaim claim, CancellationToken cancellationToken);

    Task<IReadOnlyList<ReceiptClaim>> ClaimsAsync(IUnitOfWork unitOfWork, Guid receiptId, CancellationToken cancellationToken);

    /// <summary>The received quantity of each line of the order that has one.</summary>
    Task<IReadOnlyDictionary<Guid, decimal>> ReceivedAsync(IUnitOfWork unitOfWork, Guid orderId, CancellationToken cancellationToken);

    /// <summary>Adds the claim to its order line's received quantity. The order row the kernel locked holds other receipts off.</summary>
    Task<ReceivedChange> ReceiveAsync(IUnitOfWork unitOfWork, ReceiptClaim claim, CancellationToken cancellationToken);
}
