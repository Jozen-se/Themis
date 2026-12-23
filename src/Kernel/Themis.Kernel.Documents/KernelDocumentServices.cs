using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Security;

namespace Themis.Kernel.Documents;

/// <summary>Registers the state machine engine, the inventory adjustment commands (drafts, POST and REVERSE) and read, and the numbering service. Called by the composition root only.</summary>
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
        // Milestone 2 step 6: the number series command seam (docs/development/test-seams.md); the integration tests register theirs first.
        services.TryAddSingleton<INumberSeriesCommandSeam, NoNumberSeriesCommandSeam>();
        // Milestone 2 step 6 (P6-2, P6-6): the number series commands and reads.
        services.AddNumberSeriesCommands();
        return services;
    }
}
