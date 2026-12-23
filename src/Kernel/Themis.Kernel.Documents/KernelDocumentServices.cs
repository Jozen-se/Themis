using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Security;

namespace Themis.Kernel.Documents;

/// <summary>Registers the state machine engine, the inventory adjustment and stock status change commands (drafts, POST and REVERSE) and reads, and the numbering service. Called by the composition root only.</summary>
internal static class KernelDocumentServices
{
    public static IServiceCollection AddKernelDocuments(this IServiceCollection services)
    {
        services.AddSingleton<IDocumentStateMachine, DocumentStateMachine>();
        services.AddSingleton<INumberSeriesService, NumberSeriesService>();
        services.AddScoped<ICommandHandler<CreateInventoryAdjustment, InventoryAdjustmentView>, CreateInventoryAdjustmentHandler>();
        services.AddScoped<ICommandHandler<UpdateInventoryAdjustment, InventoryAdjustmentView>, UpdateInventoryAdjustmentHandler>();
        services.AddScoped<ICommandHandler<DiscardInventoryAdjustment, InventoryAdjustmentView>, DiscardInventoryAdjustmentHandler>();
        services.AddScoped<ICommandHandler<PostInventoryAdjustment, InventoryAdjustmentView>, PostInventoryAdjustmentHandler>();
        services.AddScoped<ICommandHandler<ReverseInventoryAdjustment, InventoryAdjustmentView>, ReverseInventoryAdjustmentHandler>();
        services.AddSingleton<ICommandValidator<CreateInventoryAdjustment>, CreateInventoryAdjustmentValidator>();
        services.AddSingleton<ICommandValidator<UpdateInventoryAdjustment>, UpdateInventoryAdjustmentValidator>();
        services.AddSingleton<ICommandValidator<ReverseInventoryAdjustment>, ReverseInventoryAdjustmentValidator>();
        // Build Brief, Authorisation: a command on an existing record takes its scope from the record.
        services.AddSingleton<IScopeResolver<UpdateInventoryAdjustment>, InventoryAdjustmentScopeResolver>();
        services.AddSingleton<IScopeResolver<DiscardInventoryAdjustment>, InventoryAdjustmentScopeResolver>();
        services.AddSingleton<IScopeResolver<PostInventoryAdjustment>, InventoryAdjustmentScopeResolver>();
        services.AddSingleton<IScopeResolver<ReverseInventoryAdjustment>, InventoryAdjustmentScopeResolver>();
        services.AddScoped<IQueryHandler<GetInventoryAdjustment, InventoryAdjustmentView>, GetInventoryAdjustmentHandler>();
        // Milestone 2 step 10 (P10-2): the stock status change commands and read.
        services.AddScoped<ICommandHandler<CreateStockStatusChange, StockStatusChangeView>, CreateStockStatusChangeHandler>();
        services.AddScoped<ICommandHandler<UpdateStockStatusChange, StockStatusChangeView>, UpdateStockStatusChangeHandler>();
        services.AddScoped<ICommandHandler<DiscardStockStatusChange, StockStatusChangeView>, DiscardStockStatusChangeHandler>();
        services.AddScoped<ICommandHandler<PostStockStatusChange, StockStatusChangeView>, PostStockStatusChangeHandler>();
        services.AddScoped<ICommandHandler<ReverseStockStatusChange, StockStatusChangeView>, ReverseStockStatusChangeHandler>();
        services.AddSingleton<ICommandValidator<CreateStockStatusChange>, CreateStockStatusChangeValidator>();
        services.AddSingleton<ICommandValidator<UpdateStockStatusChange>, UpdateStockStatusChangeValidator>();
        services.AddSingleton<ICommandValidator<ReverseStockStatusChange>, ReverseStockStatusChangeValidator>();
        services.AddSingleton<IScopeResolver<UpdateStockStatusChange>, StockStatusChangeScopeResolver>();
        services.AddSingleton<IScopeResolver<DiscardStockStatusChange>, StockStatusChangeScopeResolver>();
        services.AddSingleton<IScopeResolver<PostStockStatusChange>, StockStatusChangeScopeResolver>();
        services.AddSingleton<IScopeResolver<ReverseStockStatusChange>, StockStatusChangeScopeResolver>();
        services.AddScoped<IQueryHandler<GetStockStatusChange, StockStatusChangeView>, GetStockStatusChangeHandler>();
        // Milestone 2 step 6: the number series command seam (docs/development/test-seams.md); the integration tests register theirs first.
        services.TryAddSingleton<INumberSeriesCommandSeam, NoNumberSeriesCommandSeam>();
        // Milestone 2 step 6 (P6-2, P6-6): the number series commands and reads.
        services.AddNumberSeriesCommands();
        return services;
    }
}
