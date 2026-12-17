using Microsoft.Extensions.DependencyInjection;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Documents;

/// <summary>STUB (milestone 2 step 6): the registrations of this feature, replaced when it is built.</summary>
internal static class NumberSeriesCommandServices
{
    public static IServiceCollection AddNumberSeriesCommands(this IServiceCollection services)
    {
        services.AddScoped<ICommandHandler<CreateNumberSeries, NumberSeriesView>, NumberSeriesStubCommandHandler<CreateNumberSeries, NumberSeriesView>>();
        services.AddScoped<ICommandHandler<UpdateNumberSeries, NumberSeriesView>, NumberSeriesStubCommandHandler<UpdateNumberSeries, NumberSeriesView>>();
        services.AddScoped<ICommandHandler<UpdateInstallationNumberSeries, NumberSeriesView>, NumberSeriesStubCommandHandler<UpdateInstallationNumberSeries, NumberSeriesView>>();
        services.AddScoped<IQueryHandler<GetNumberSeries, NumberSeriesView>, NumberSeriesStubQueryHandler<GetNumberSeries, NumberSeriesView>>();
        services.AddScoped<IQueryHandler<ListNumberSeries, IReadOnlyList<NumberSeriesView>>, NumberSeriesStubQueryHandler<ListNumberSeries, IReadOnlyList<NumberSeriesView>>>();
        services.AddScoped<IQueryHandler<GetInstallationNumberSeries, NumberSeriesView>, NumberSeriesStubQueryHandler<GetInstallationNumberSeries, NumberSeriesView>>();
        services.AddScoped<IQueryHandler<ListInstallationNumberSeries, IReadOnlyList<NumberSeriesView>>, NumberSeriesStubQueryHandler<ListInstallationNumberSeries, IReadOnlyList<NumberSeriesView>>>();
        services.AddSingleton<IScopeResolver<UpdateNumberSeries>, NumberSeriesStubScopeResolver<UpdateNumberSeries>>();
        services.AddSingleton<IScopeResolver<GetNumberSeries>, NumberSeriesStubScopeResolver<GetNumberSeries>>();
        return services;
    }
}

/// <summary>STUB: answers every request with an error until the feature is built.</summary>
internal sealed class NumberSeriesStubCommandHandler<TCommand, TResult> : ICommandHandler<TCommand, TResult>
    where TCommand : ICommand<TResult>
{
    public Task<Result<TResult>> HandleAsync(TCommand command, ICommandContext context, CancellationToken cancellationToken) =>
        Task.FromResult(Result<TResult>.Failure([Error.Rule("R-DOC-01", "not_built", "Not built yet.")]));
}

/// <summary>STUB: answers every query with an error until the feature is built.</summary>
internal sealed class NumberSeriesStubQueryHandler<TQuery, TResult> : IQueryHandler<TQuery, TResult>
    where TQuery : IQuery<TResult>
{
    public Task<Result<TResult>> HandleAsync(TQuery query, IQueryContext context, CancellationToken cancellationToken) =>
        Task.FromResult(Result<TResult>.Failure([Error.Rule("R-DOC-01", "not_built", "Not built yet.")]));
}

/// <summary>STUB: the installation scope until the feature is built.</summary>
internal sealed class NumberSeriesStubScopeResolver<TRequest> : IScopeResolver<TRequest>
{
    public Task<Result<RequestScope>> ResolveAsync(TRequest request, IUnitOfWork unitOfWork, CancellationToken cancellationToken) =>
        Task.FromResult<Result<RequestScope>>(RequestScope.Installation);
}
