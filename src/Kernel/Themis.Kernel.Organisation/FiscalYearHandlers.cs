using Microsoft.Extensions.DependencyInjection;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Organisation;

/// <summary>STUB (milestone 2 step 6): the registrations of this feature, replaced when it is built.</summary>
internal static class FiscalYearCommandServices
{
    public static IServiceCollection AddFiscalYearCommands(this IServiceCollection services)
    {
        services.AddScoped<ICommandHandler<CreateFiscalYear, FiscalYearView>, FiscalYearStubCommandHandler<CreateFiscalYear, FiscalYearView>>();
        services.AddScoped<IQueryHandler<GetFiscalYear, FiscalYearView>, FiscalYearStubQueryHandler<GetFiscalYear, FiscalYearView>>();
        services.AddScoped<IQueryHandler<ListFiscalYears, IReadOnlyList<FiscalYearView>>, FiscalYearStubQueryHandler<ListFiscalYears, IReadOnlyList<FiscalYearView>>>();
        services.AddSingleton<IScopeResolver<GetFiscalYear>, FiscalYearStubScopeResolver<GetFiscalYear>>();
        return services;
    }
}

/// <summary>STUB: answers every request with an error until the feature is built.</summary>
internal sealed class FiscalYearStubCommandHandler<TCommand, TResult> : ICommandHandler<TCommand, TResult>
    where TCommand : ICommand<TResult>
{
    public Task<Result<TResult>> HandleAsync(TCommand command, ICommandContext context, CancellationToken cancellationToken) =>
        Task.FromResult(Result<TResult>.Failure([Error.Rule("R-DOC-01", "not_built", "Not built yet.")]));
}

/// <summary>STUB: answers every query with an error until the feature is built.</summary>
internal sealed class FiscalYearStubQueryHandler<TQuery, TResult> : IQueryHandler<TQuery, TResult>
    where TQuery : IQuery<TResult>
{
    public Task<Result<TResult>> HandleAsync(TQuery query, IQueryContext context, CancellationToken cancellationToken) =>
        Task.FromResult(Result<TResult>.Failure([Error.Rule("R-DOC-01", "not_built", "Not built yet.")]));
}

/// <summary>STUB: the installation scope until the feature is built.</summary>
internal sealed class FiscalYearStubScopeResolver<TRequest> : IScopeResolver<TRequest>
{
    public Task<Result<RequestScope>> ResolveAsync(TRequest request, IUnitOfWork unitOfWork, CancellationToken cancellationToken) =>
        Task.FromResult<Result<RequestScope>>(RequestScope.Installation);
}
