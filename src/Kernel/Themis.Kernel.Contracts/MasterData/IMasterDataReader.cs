using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Contracts.MasterData;

/// <summary>A currency with its minor units, the decimals an amount of it has (R-MON-02).</summary>
public sealed record CurrencyInfo(CurrencyCode Code, int MinorUnits);

/// <summary>
/// The master data a process module reads for its documents (milestone 3 step 5, S5-4, D-90), beside the organisation's own
/// <see cref="Organisation.IOrganisationReader"/>. Implemented in Themis.Kernel.MasterData on the caller's unit of work, so a command or a query
/// reads inside its own transaction; every call hands the connection back as themis_app (RR-62). Plain reads: a value that must not change
/// while a command decides on it is locked through the document contract first.
/// </summary>
public interface IMasterDataReader
{
    /// <summary>The item with its row in the company (D-43): its type, base unit, status and whether it may be purchased; null when it is not set up there.</summary>
    Task<ItemView?> GetItemInCompanyAsync(IUnitOfWork unitOfWork, Guid companyId, Guid itemId, CancellationToken cancellationToken);

    /// <summary>The item's unit with the code, its factor and purposes (R-UOM-01), or null when it has none; the base unit is no item unit.</summary>
    Task<ItemUnitView?> GetItemUnitAsync(IUnitOfWork unitOfWork, Guid itemId, UnitCode unitCode, CancellationToken cancellationToken);

    Task<PaymentTermsView?> GetPaymentTermsAsync(IUnitOfWork unitOfWork, Guid paymentTermsId, CancellationToken cancellationToken);

    Task<CurrencyInfo?> GetCurrencyAsync(IUnitOfWork unitOfWork, CurrencyCode currency, CancellationToken cancellationToken);
}
