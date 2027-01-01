using Microsoft.Extensions.DependencyInjection;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Security;
using Themis.Modules.Purchasing.Application;
using Themis.Modules.Purchasing.Contracts;

namespace Themis.Modules.Purchasing.Infrastructure;

/// <summary>Registers the module for the composition root: its handlers, validators, scopes and store. What the module declares to the kernel (document types, permissions, classified fields) the root registers itself, from the lists in Contracts that Themis.Migrator reads too.</summary>
internal static class PurchasingServices
{
    public static IServiceCollection AddPurchasing(this IServiceCollection services)
    {
        services.AddSingleton<IPurchaseOrderStore, PurchaseOrderStore>();
        services.AddScoped<PurchaseOrderRows>();
        services.AddScoped<ICommandHandler<CreatePurchaseOrder, PurchaseOrderView>, CreatePurchaseOrderHandler>();
        services.AddScoped<ICommandHandler<UpdatePurchaseOrder, PurchaseOrderView>, UpdatePurchaseOrderHandler>();
        services.AddScoped<ICommandHandler<ReleasePurchaseOrder, PurchaseOrderView>, ReleasePurchaseOrderHandler>();
        services.AddScoped<ICommandHandler<ReopenPurchaseOrder, PurchaseOrderView>, ReopenPurchaseOrderHandler>();
        services.AddScoped<ICommandHandler<CancelPurchaseOrder, PurchaseOrderView>, CancelPurchaseOrderHandler>();
        services.AddSingleton<ICommandValidator<CreatePurchaseOrder>, CreatePurchaseOrderValidator>();
        services.AddSingleton<ICommandValidator<UpdatePurchaseOrder>, UpdatePurchaseOrderValidator>();
        services.AddSingleton<ICommandValidator<CancelPurchaseOrder>, CancelPurchaseOrderValidator>();
        // Build Brief, Authorisation: a command on an existing record takes its scope from the record.
        services.AddSingleton<IScopeResolver<UpdatePurchaseOrder>, PurchaseOrderScopeResolver>();
        services.AddSingleton<IScopeResolver<ReleasePurchaseOrder>, PurchaseOrderScopeResolver>();
        services.AddSingleton<IScopeResolver<ReopenPurchaseOrder>, PurchaseOrderScopeResolver>();
        services.AddSingleton<IScopeResolver<CancelPurchaseOrder>, PurchaseOrderScopeResolver>();
        services.AddScoped<IQueryHandler<GetPurchaseOrder, PurchaseOrderView>, GetPurchaseOrderHandler>();
        services.AddScoped<IQueryHandler<ListPurchaseOrders, PurchaseOrderPage>, ListPurchaseOrdersHandler>();
        return services;
    }
}
