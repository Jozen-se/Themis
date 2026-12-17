using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Contracts.MasterData;

/// <summary>
/// ITEM_POSTING_GROUP.CREATE (milestone 2 step 5 brief, item 2; P5-7, D-71): an installation-wide item posting group with
/// a code unique in the installation (R-MD-05, 422 also under a race, RR-45) and a name of at most 200 characters.
/// Installation scope and Normal. No R-PP-05 guard: a new group is not active in any company until an Active
/// ItemCompany row uses it, so it cannot make a posting profile incomplete (P5-4).
/// </summary>
[CommandRules("D-71", "R-MD-05", "RR-45")]
[CommandAudits("ItemPostingGroup")]
[CommandEvents("ITEM_POSTING_GROUP_CREATED")]
[CommandErrors("code_required", "name_required", "name_too_long", "item_posting_group_duplicate")]
[Command("ITEM_POSTING_GROUP.CREATE")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record CreateItemPostingGroup(Code Code, string Name) : ICommand<ItemPostingGroupView>, IScopedRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>
/// ITEM_POSTING_GROUP.UPDATE (step 5 brief, item 2; P5-7): the name on the current version (R-API-02). The code is fixed
/// from creation and the command takes none: a request carrying a code is invalid input (400,
/// item_posting_group_code_fixed). No R-PP-05 guard: renaming a group does not change which items use it (P5-4).
/// </summary>
[CommandRules("D-71", "R-API-02", "R-MD-06")]
[CommandAudits("ItemPostingGroup")]
[CommandEvents("ITEM_POSTING_GROUP_UPDATED")]
[CommandErrors("item_posting_group_code_fixed", "name_required", "name_too_long", "item_posting_group_not_found", "version_stale")]
[Command("ITEM_POSTING_GROUP.UPDATE")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record UpdateItemPostingGroup(Guid Id, string Name, long ExpectedVersion, Code? Code = null) : ICommand<ItemPostingGroupView>, IVersionedCommand, IScopedRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>An item posting group as the commands and queries return it (Specification, ItemPostingGroup).</summary>
public sealed record ItemPostingGroupView(Guid Id, Code Code, string Name, long Version) : IVersionedResult;

/// <summary>GET /v1/kernel/item-posting-groups/{id} (ITEM_POSTING_GROUP.READ): installation scope; a missing group is 404.</summary>
[Query("ITEM_POSTING_GROUP.READ")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record GetItemPostingGroup(Guid Id) : IQuery<ItemPostingGroupView>, IScopedRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>GET /v1/kernel/item-posting-groups (ITEM_POSTING_GROUP.READ): every group ordered by code, at most <see cref="Organisation.OrganisationRoutes.ListLimit"/> rows (the step 3 list limit).</summary>
[Query("ITEM_POSTING_GROUP.READ")]
[ScopeKinds(ScopeKind.Installation)]
public sealed record ListItemPostingGroups : IQuery<IReadOnlyList<ItemPostingGroupView>>, IScopedRequest
{
    public RequestScope Scope => RequestScope.Installation;
}

/// <summary>The item posting group routes (step 5 brief, item 2; Build Brief, API conventions).</summary>
public static class ItemPostingGroupRoutes
{
    public const string Groups = "/v1/kernel/item-posting-groups";
    public const string Group = "/v1/kernel/item-posting-groups/{id}";
    public const string GroupUpdate = "/v1/kernel/item-posting-groups/{id}/update";

    /// <summary>The command routes the composition root maps through the kernel pipeline.</summary>
    public static IReadOnlyList<ICommandRoute> Commands { get; } =
    [
        new CommandRoute<CreateItemPostingGroup, ItemPostingGroupView>(Groups),
        new CommandRoute<UpdateItemPostingGroup, ItemPostingGroupView>(GroupUpdate),
    ];
}
