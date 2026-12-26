using Npgsql;
using Themis.Kernel.Contracts.Persistence;

namespace Themis.Kernel.Persistence.UnitOfWork;

/// <summary>Opens the application's connection (themis_app) from the shared data source and begins the command's transaction.</summary>
internal sealed class UnitOfWorkFactory : IUnitOfWorkFactory
{
    private readonly NpgsqlDataSource _dataSource;

    public UnitOfWorkFactory(NpgsqlDataSource dataSource)
    {
        _dataSource = dataSource;
    }

    public async Task<IKernelUnitOfWork> BeginAsync(CancellationToken cancellationToken) =>
        await NpgsqlUnitOfWork.BeginAsync(_dataSource, cancellationToken);

    public async Task<IKernelUnitOfWork> BeginReadOnlyAsync(CancellationToken cancellationToken) =>
        await NpgsqlUnitOfWork.BeginAsync(_dataSource, cancellationToken, readOnly: true);

    // Milestone 2 step 6 (P6-3): one snapshot for every statement of the query.
    public async Task<IKernelUnitOfWork> BeginReadOnlySnapshotAsync(CancellationToken cancellationToken) =>
        await NpgsqlUnitOfWork.BeginAsync(_dataSource, cancellationToken, readOnly: true, snapshot: true);

    // D-79, P13a-1: the same three with a company context; the callers that pass Installation are listed by an architecture test.
    public async Task<IKernelUnitOfWork> BeginAsync(UnitOfWorkContext context, CancellationToken cancellationToken) =>
        await NpgsqlUnitOfWork.BeginAsync(_dataSource, cancellationToken, installationContext: context == UnitOfWorkContext.Installation);

    public async Task<IKernelUnitOfWork> BeginReadOnlyAsync(UnitOfWorkContext context, CancellationToken cancellationToken) =>
        await NpgsqlUnitOfWork.BeginAsync(_dataSource, cancellationToken, readOnly: true, installationContext: context == UnitOfWorkContext.Installation);

    public async Task<IKernelUnitOfWork> BeginReadOnlySnapshotAsync(UnitOfWorkContext context, CancellationToken cancellationToken) =>
        await NpgsqlUnitOfWork.BeginAsync(_dataSource, cancellationToken, readOnly: true, snapshot: true, installationContext: context == UnitOfWorkContext.Installation);
}
