using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Themis.Kernel.Contracts.Persistence;
using Themis.Modules.Purchasing.Contracts;

namespace Themis.Modules.Purchasing.Infrastructure;

/// <summary>
/// The module data context's command interceptor (RR-62, R-DB-01): before each statement the context sends, switch to
/// themis_purchasing through <see cref="IUnitOfWork.EnsureRoleAsync"/> whenever the current role differs, so a statement
/// after a call into the kernel, which hands the connection back as themis_app, still runs as the module. Only the
/// asynchronous paths switch: the module uses no synchronous Entity Framework call. A synchronous one would run as whatever
/// role is current: themis_app after a reset, which is refused, but themis_kernel after one of the two lock methods of
/// <see cref="IUnitOfWork"/>, which do not hand the connection back.
/// </summary>
internal sealed class PurchasingRoleInterceptor : DbCommandInterceptor
{
    public static readonly DatabaseRole Role = DatabaseRole.From(PurchasingContracts.RoleName);

    private readonly IUnitOfWork _unitOfWork;

    public PurchasingRoleInterceptor(IUnitOfWork unitOfWork)
    {
        _unitOfWork = unitOfWork;
    }

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        await _unitOfWork.EnsureRoleAsync(Role, cancellationToken);
        return result;
    }

    public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        await _unitOfWork.EnsureRoleAsync(Role, cancellationToken);
        return result;
    }

    public override async ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
    {
        await _unitOfWork.EnsureRoleAsync(Role, cancellationToken);
        return result;
    }
}
