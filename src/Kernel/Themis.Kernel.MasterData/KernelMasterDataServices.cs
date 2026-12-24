using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.MasterData;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Security;

namespace Themis.Kernel.MasterData;

/// <summary>Registers ITEM.CREATE and the item queries and, since milestone 2 step 5, the item posting group commands and queries (P5-7); since step 7 the ITEM_COMPANY commands and ITEM.UPDATE; since step 12 the lot commands and queries (D-76). Called by the composition root only.</summary>
internal static class KernelMasterDataServices
{
    public static IServiceCollection AddKernelMasterData(this IServiceCollection services)
    {
        services.AddScoped<ICommandHandler<CreateItem, ItemView>, CreateItemHandler>();
        services.AddSingleton<ICommandValidator<CreateItem>, CreateItemValidator>();
        // RR-45: the unique index behind R-MD-05, so a race past the handler's check is the rule's rejection, not a 500.
        services.AddSingleton(new UniqueConstraintRule(CreateItemHandler.ItemNumberIndex, "R-MD-05", CreateItemHandler.ItemNumberDuplicateCode, "The item number already exists."));
        // The test seam of RR-45; the integration tests register theirs first (docs/development/test-seams.md).
        services.TryAddSingleton<IItemCreateSeam, NoItemCreateSeam>();
        services.AddScoped<IQueryHandler<GetItem, ItemView>, GetItemHandler>();
        services.AddScoped<IQueryHandler<GetItemByNumber, ItemView>, GetItemByNumberHandler>();

        // Milestone 2 step 5 (P5-7): the item posting group commands, installation scope and Normal, and their read.
        services.AddScoped<ICommandHandler<CreateItemPostingGroup, ItemPostingGroupView>, CreateItemPostingGroupHandler>();
        services.AddScoped<ICommandHandler<UpdateItemPostingGroup, ItemPostingGroupView>, UpdateItemPostingGroupHandler>();
        services.AddSingleton<ICommandValidator<CreateItemPostingGroup>, CreateItemPostingGroupValidator>();
        services.AddSingleton<ICommandValidator<UpdateItemPostingGroup>, UpdateItemPostingGroupValidator>();
        services.AddSingleton(new UniqueConstraintRule(ItemPostingGroups.CodeIndex, "R-MD-05", ItemPostingGroups.Duplicate, "The item posting group code already exists."));
        services.AddScoped<IQueryHandler<GetItemPostingGroup, ItemPostingGroupView>, GetItemPostingGroupHandler>();
        services.AddScoped<IQueryHandler<ListItemPostingGroups, IReadOnlyList<ItemPostingGroupView>>, ListItemPostingGroupsHandler>();

        // Milestone 2 step 7a (P7-1, P7-2, P7-4, P7-12): the ITEM_COMPANY lifecycle commands, their read and their test seam.
        services.TryAddSingleton<IItemCompanyLifecycleSeam, NoItemCompanyLifecycleSeam>();
        services.AddScoped<ICommandHandler<BlockItemCompany, ItemCompanyRow>, BlockItemCompanyHandler>();
        services.AddScoped<ICommandHandler<UnblockItemCompany, ItemCompanyRow>, UnblockItemCompanyHandler>();
        services.AddScoped<ICommandHandler<DeactivateItemCompany, ItemCompanyRow>, DeactivateItemCompanyHandler>();
        services.AddScoped<ICommandHandler<ReactivateItemCompany, ItemCompanyRow>, ReactivateItemCompanyHandler>();
        services.AddSingleton<ICommandValidator<BlockItemCompany>, BlockItemCompanyValidator>();
        services.AddSingleton<ItemCompanyScopeResolver>();
        services.AddSingleton<IScopeResolver<BlockItemCompany>>(provider => provider.GetRequiredService<ItemCompanyScopeResolver>());
        services.AddSingleton<IScopeResolver<UnblockItemCompany>>(provider => provider.GetRequiredService<ItemCompanyScopeResolver>());
        services.AddSingleton<IScopeResolver<DeactivateItemCompany>>(provider => provider.GetRequiredService<ItemCompanyScopeResolver>());
        services.AddSingleton<IScopeResolver<ReactivateItemCompany>>(provider => provider.GetRequiredService<ItemCompanyScopeResolver>());
        services.AddScoped<IQueryHandler<GetItemCompany, ItemCompanyRow>, GetItemCompanyHandler>();

        // Milestone 2 step 7b (P7-2 to P7-4, D-72): ITEM.UPDATE with its test seam, ITEM_COMPANY.CREATE and ITEM_COMPANY.UPDATE.
        services.TryAddSingleton<IItemUpdateSeam, NoItemUpdateSeam>();
        services.AddScoped<ICommandHandler<UpdateItem, ItemRecord>, UpdateItemHandler>();
        services.AddSingleton<ICommandValidator<UpdateItem>, UpdateItemValidator>();
        services.AddScoped<ICommandHandler<CreateItemCompany, ItemCompanyRow>, CreateItemCompanyHandler>();
        services.AddSingleton<ICommandValidator<CreateItemCompany>, CreateItemCompanyValidator>();
        // RR-45: the unique key behind R-MD-05 (one row per item and company), so a race past the handler's check is the rule's rejection.
        services.AddSingleton(new UniqueConstraintRule(ItemCompanyChecks.ItemCompanyIndex, "R-MD-05", ItemCompanyChecks.Duplicate, "The item already has a row in the company."));
        services.AddScoped<ICommandHandler<UpdateItemCompany, ItemCompanyRow>, UpdateItemCompanyHandler>();
        services.AddSingleton<ICommandValidator<UpdateItemCompany>, UpdateItemCompanyValidator>();
        services.AddSingleton<IScopeResolver<UpdateItemCompany>>(provider => provider.GetRequiredService<ItemCompanyScopeResolver>());

        // Milestone 2 step 12 (D-76, P12-2 to P12-6): the lot commands with their test seam, LOT.READ and the list by item.
        services.TryAddSingleton<ILotCreateSeam, NoLotCreateSeam>();
        services.AddScoped<ICommandHandler<CreateLot, LotView>, CreateLotHandler>();
        services.AddSingleton<ICommandValidator<CreateLot>, CreateLotValidator>();
        // RR-45: the unique index behind R-MD-05 (one lot number per item), so a race past the handler's check is the rule's rejection.
        services.AddSingleton(new UniqueConstraintRule(Lots.NumberIndex, "R-MD-05", Lots.Duplicate, "The item already has a lot with this number."));
        services.AddScoped<ICommandHandler<UpdateLot, LotView>, UpdateLotHandler>();
        services.AddSingleton<ICommandValidator<UpdateLot>, UpdateLotValidator>();
        services.AddScoped<ICommandHandler<BlockLot, LotView>, BlockLotHandler>();
        services.AddSingleton<ICommandValidator<BlockLot>, BlockLotValidator>();
        services.AddScoped<ICommandHandler<ReleaseLot, LotView>, ReleaseLotHandler>();
        services.AddSingleton<ICommandValidator<ReleaseLot>, ReleaseLotValidator>();
        services.AddScoped<IQueryHandler<GetLot, LotView>, GetLotHandler>();
        services.AddScoped<IQueryHandler<ListLots, IReadOnlyList<LotView>>, ListLotsHandler>();
        return services;
    }
}
