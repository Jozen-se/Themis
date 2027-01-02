using Microsoft.Extensions.DependencyInjection;
using Themis.FixtureModule.Application;
using Themis.FixtureModule.Contracts;
using Themis.FixtureModule.Infrastructure;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Security;

namespace Themis.FixtureModule;

/// <summary>
/// The module's registration, the one place that sees every layer (the composition entry a host calls; the layer
/// rules ARCH-05 apply to the five layer namespaces, not to this root). The host never calls it: the fixture module
/// is wired by the integration tests only. Identity is the real one from step 4: the tests sign their requests with
/// tokens from the test issuer and the users of the milestone 1 fixture.
/// </summary>
internal static class FixtureModuleServices
{
    public static IServiceCollection AddFixtureModule(this IServiceCollection services)
    {
        services.AddSingleton<FixtureFailureInjector>();
        services.AddSingleton<ICounterStore, SqlCounterStore>();
        services.AddScoped<ICommandHandler<CreateCounter, CounterSnapshot>, CreateCounterHandler>();
        services.AddScoped<ICommandHandler<TouchCounter, CounterSnapshot>, TouchCounterHandler>();
        // Build Brief, Authorisation: a command on an existing record takes its scope from the record.
        services.AddScoped<IScopeResolver<TouchCounter>, CounterScopeResolver>();
        // RR-40: the touch pair through Entity Framework and its barrier (docs/development/test-seams.md).
        services.AddSingleton<FixtureBarrier>();
        services.AddSingleton<ITrackedCounterStore, EntityFrameworkCounterStore>();
        services.AddScoped<ICommandHandler<TouchPair, TouchPairSnapshot>, TouchPairHandler>();
        services.AddScoped<IScopeResolver<TouchPair>, TouchPairScopeResolver>();
        services.AddSingleton<ICommandValidator<CreateCounter>, CreateCounterValidator>();
        // RR-62: the role probe after a call into the kernel (docs/development/test-seams.md).
        services.AddSingleton<IRoleProbeStore, RoleProbeStore>();
        services.AddScoped<ICommandHandler<ProbeRoleReset, CounterSnapshot>, ProbeRoleResetHandler>();
        services.AddScoped<IScopeResolver<ProbeRoleReset>, ProbeRoleResetScopeResolver>();
        // Milestone 3 step 1 (P31-8): the order and receipt documents over the kernel's document contract for modules.
        services.AddSingleton<IReceivingStore, SqlReceivingStore>();
        services.AddScoped<ICommandHandler<CreateOrder, FixtureDocument>, CreateOrderHandler>();
        services.AddScoped<ICommandHandler<UpdateOrder, FixtureDocument>, UpdateOrderHandler>();
        services.AddScoped<ICommandHandler<ReleaseOrder, FixtureDocument>, ReleaseOrderHandler>();
        services.AddScoped<ICommandHandler<CancelOrder, FixtureDocument>, CancelOrderHandler>();
        services.AddScoped<ICommandHandler<CreateReceiptFromOrder, FixtureDocument>, CreateReceiptFromOrderHandler>();
        services.AddScoped<ICommandHandler<AcceptReceipt, FixtureDocument>, AcceptReceiptHandler>();
        services.AddScoped<IScopeResolver<UpdateOrder>, FixtureDocumentScopeResolver>();
        services.AddScoped<IScopeResolver<ReleaseOrder>, FixtureDocumentScopeResolver>();
        services.AddScoped<IScopeResolver<CancelOrder>, FixtureDocumentScopeResolver>();
        services.AddScoped<IScopeResolver<CreateReceiptFromOrder>, FixtureDocumentScopeResolver>();
        services.AddScoped<IScopeResolver<AcceptReceipt>, FixtureDocumentScopeResolver>();
        // Milestone 3 step 6 (D-91, S6-3): a purchase and a goods receipt that posts, over the post call of the contract.
        services.AddScoped<ICommandHandler<CreatePurchase, FixtureDocument>, CreatePurchaseHandler>();
        services.AddScoped<ICommandHandler<ReleasePurchase, FixtureDocument>, ReleasePurchaseHandler>();
        services.AddScoped<ICommandHandler<CreateGoodsReceipt, FixtureDocument>, CreateGoodsReceiptHandler>();
        services.AddScoped<ICommandHandler<UpdateGoodsReceipt, FixtureDocument>, UpdateGoodsReceiptHandler>();
        services.AddScoped<ICommandHandler<PostGoodsReceipt, FixtureDocument>, PostGoodsReceiptHandler>();
        services.AddScoped<ICommandHandler<ReverseGoodsReceipt, FixtureDocument>, ReverseGoodsReceiptHandler>();
        services.AddScoped<IScopeResolver<ReleasePurchase>, GoodsReceiptScopeResolver>();
        services.AddScoped<IScopeResolver<CreateGoodsReceipt>, GoodsReceiptScopeResolver>();
        services.AddScoped<IScopeResolver<UpdateGoodsReceipt>, GoodsReceiptScopeResolver>();
        services.AddScoped<IScopeResolver<PostGoodsReceipt>, GoodsReceiptScopeResolver>();
        services.AddScoped<IScopeResolver<ReverseGoodsReceipt>, GoodsReceiptScopeResolver>();
        return services;
    }
}
