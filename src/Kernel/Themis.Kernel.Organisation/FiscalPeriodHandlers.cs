using Microsoft.Extensions.DependencyInjection;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Organisation;

/// <summary>STUB (milestone 2 step 6): the registrations of this feature, replaced when it is built.</summary>
internal static class FiscalPeriodCommandServices
{
    public static IServiceCollection AddFiscalPeriodCommands(this IServiceCollection services)
    {
        services.AddScoped<ICommandHandler<SoftCloseFiscalPeriod, FiscalPeriodView>, FiscalPeriodStubCommandHandler<SoftCloseFiscalPeriod, FiscalPeriodView>>();
        services.AddScoped<ICommandHandler<ReopenFiscalPeriod, FiscalPeriodView>, FiscalPeriodStubCommandHandler<ReopenFiscalPeriod, FiscalPeriodView>>();
        services.AddScoped<ICommandHandler<CloseFiscalPeriod, FiscalPeriodView>, FiscalPeriodStubCommandHandler<CloseFiscalPeriod, FiscalPeriodView>>();
        services.AddSingleton<IScopeResolver<SoftCloseFiscalPeriod>, FiscalPeriodStubScopeResolver<SoftCloseFiscalPeriod>>();
        services.AddSingleton<IScopeResolver<ReopenFiscalPeriod>, FiscalPeriodStubScopeResolver<ReopenFiscalPeriod>>();
        services.AddSingleton<IScopeResolver<CloseFiscalPeriod>, FiscalPeriodStubScopeResolver<CloseFiscalPeriod>>();
        return services;
    }
}

/// <summary>STUB: answers every request with an error until the feature is built.</summary>
internal sealed class FiscalPeriodStubCommandHandler<TCommand, TResult> : ICommandHandler<TCommand, TResult>
    where TCommand : ICommand<TResult>
{
    public Task<Result<TResult>> HandleAsync(TCommand command, ICommandContext context, CancellationToken cancellationToken) =>
        Task.FromResult(Result<TResult>.Failure([Error.Rule("R-DOC-01", "not_built", "Not built yet.")]));
}

/// <summary>STUB: answers every query with an error until the feature is built.</summary>
internal sealed class FiscalPeriodStubQueryHandler<TQuery, TResult> : IQueryHandler<TQuery, TResult>
    where TQuery : IQuery<TResult>
{
    public Task<Result<TResult>> HandleAsync(TQuery query, IQueryContext context, CancellationToken cancellationToken) =>
        Task.FromResult(Result<TResult>.Failure([Error.Rule("R-DOC-01", "not_built", "Not built yet.")]));
}

/// <summary>STUB: the installation scope until the feature is built.</summary>
internal sealed class FiscalPeriodStubScopeResolver<TRequest> : IScopeResolver<TRequest>
{
    public Task<Result<RequestScope>> ResolveAsync(TRequest request, IUnitOfWork unitOfWork, CancellationToken cancellationToken) =>
        Task.FromResult<Result<RequestScope>>(RequestScope.Installation);
}
