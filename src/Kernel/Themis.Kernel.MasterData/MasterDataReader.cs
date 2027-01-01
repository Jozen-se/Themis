using Themis.Kernel.Contracts.MasterData;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.MasterData;

/// <summary>The reads of <see cref="IMasterDataReader"/> (S5-4, D-90) over the stores of the master data commands, as themis_kernel (R-DB-01); each hands the connection back as themis_app (RR-62).</summary>
internal sealed class MasterDataReader : IMasterDataReader
{
    public Task<ItemView?> GetItemInCompanyAsync(IUnitOfWork unitOfWork, Guid companyId, Guid itemId, CancellationToken cancellationToken) =>
        ItemStore.FindInCompanyAsync(unitOfWork, companyId, itemId, itemNumber: null, cancellationToken).ThenResetRoleAsync(unitOfWork, cancellationToken);

    public Task<ItemUnitView?> GetItemUnitAsync(IUnitOfWork unitOfWork, Guid itemId, UnitCode unitCode, CancellationToken cancellationToken) =>
        ItemUnitStore.FindByCodeAsync(unitOfWork, itemId, unitCode, cancellationToken).ThenResetRoleAsync(unitOfWork, cancellationToken);

    public Task<PaymentTermsView?> GetPaymentTermsAsync(IUnitOfWork unitOfWork, Guid paymentTermsId, CancellationToken cancellationToken) =>
        PaymentTermsStore.FindAsync(unitOfWork, paymentTermsId, cancellationToken).ThenResetRoleAsync(unitOfWork, cancellationToken);

    public Task<CurrencyInfo?> GetCurrencyAsync(IUnitOfWork unitOfWork, CurrencyCode currency, CancellationToken cancellationToken) =>
        FindCurrencyAsync(unitOfWork, currency, cancellationToken).ThenResetRoleAsync(unitOfWork, cancellationToken);

    private static async Task<CurrencyInfo?> FindCurrencyAsync(IUnitOfWork unitOfWork, CurrencyCode currency, CancellationToken cancellationToken) =>
        await unitOfWork.QueryAsync(DatabaseRole.Kernel, "SELECT minor_units FROM kernel.currency WHERE code = @code", new Dictionary<string, object?> { ["code"] = currency.Value },
            reader => new CurrencyInfo(currency, reader.GetInt32(0)), cancellationToken) is [var found] ? found : null;
}
