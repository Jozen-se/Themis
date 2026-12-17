using System.Data.Common;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.MasterData;
using Themis.Kernel.Contracts.Messaging;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.MasterData;

/// <summary>The codes, names and audit fields of the item posting group commands (milestone 2 step 5, P5-7).</summary>
internal static class ItemPostingGroups
{
    public const string AggregateType = "ITEM_POSTING_GROUP";
    public const string Entity = "ItemPostingGroup";
    public const string Duplicate = "item_posting_group_duplicate";
    public const string NotFound = "item_posting_group_not_found";
    public const string CodeFixed = "item_posting_group_code_fixed";
    public const string CodeIndex = "ak_item_posting_group_code";
    public const int NameMaxLength = 200;

    public static Dictionary<string, string> Field(string name) => new(StringComparer.Ordinal) { ["field"] = name };

    public static IReadOnlyDictionary<string, FieldChange> Changes(ItemPostingGroupView? before, ItemPostingGroupView after)
    {
        Dictionary<string, FieldChange> changes = new(StringComparer.Ordinal);
        if (before is null)
        {
            changes["code"] = new(null, after.Code.Value);
        }

        if (before is null || !string.Equals(before.Name, after.Name, StringComparison.Ordinal))
        {
            changes["name"] = new(before?.Name, after.Name);
        }

        return changes;
    }

    public static IEnumerable<Error> Name(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            yield return Error.Validation("name_required", "An item posting group has a name.", details: Field("name"));
        }
        else if (name.Trim().Length > NameMaxLength)
        {
            yield return Error.Validation("name_too_long", $"A name holds at most {NameMaxLength} characters.", details: Field("name"));
        }
    }
}

/// <summary>
/// ITEM_POSTING_GROUP.CREATE (milestone 2 step 5 brief, item 2; P5-7): the code is unique in the installation (R-MD-05, 422;
/// the unique key ak_item_posting_group_code catches a race, RR-45). No R-PP-05 guard: a new group is not active until an item
/// uses it (P5-4). One audit event and one ITEM_POSTING_GROUP_CREATED event with no company, an installation-scope aggregate (D-50).
/// </summary>
internal sealed class CreateItemPostingGroupHandler : ICommandHandler<CreateItemPostingGroup, ItemPostingGroupView>
{
    private readonly IItemCreateSeam _seam;

    public CreateItemPostingGroupHandler(IItemCreateSeam seam)
    {
        _seam = seam;
    }

    public async Task<Result<ItemPostingGroupView>> HandleAsync(CreateItemPostingGroup command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;

        // R-MD-05: the code is unique in the installation; two creates racing past this check meet ak_item_posting_group_code (RR-45).
        if (await ItemStore.ItemPostingGroupExistsAsync(unitOfWork, command.Code, cancellationToken))
        {
            return Error.Rule("R-MD-05", ItemPostingGroups.Duplicate, $"Item posting group {command.Code} already exists.");
        }

        await _seam.AfterDuplicateCheckAsync(command.Code, cancellationToken);

        ItemPostingGroupView group = new(EntityId.New(), command.Code, command.Name.Trim(), Version: 1);
        await ItemPostingGroupStore.InsertAsync(unitOfWork, group, context.Now, context.Principal.UserId, cancellationToken);
        context.Audit.Record(ItemPostingGroups.Entity, group.Id, ItemPostingGroups.Changes(null, group));
        context.Outbox.Publish(EventNames.Generated(ItemPostingGroups.AggregateType, "CREATE"), EventNames.DefaultSchemaVersion, ItemPostingGroups.AggregateType, group.Id, companyId: null, group);
        return group;
    }
}

/// <summary>
/// ITEM_POSTING_GROUP.UPDATE (step 5 brief, item 2; P5-7): the name on the current version (R-API-02), by the versioned update
/// of the row (lock class 1). The code is fixed and refused by the validator. No R-PP-05 guard (P5-4).
/// </summary>
internal sealed class UpdateItemPostingGroupHandler : ICommandHandler<UpdateItemPostingGroup, ItemPostingGroupView>
{
    public async Task<Result<ItemPostingGroupView>> HandleAsync(UpdateItemPostingGroup command, ICommandContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(command);
        ArgumentNullException.ThrowIfNull(context);
        IUnitOfWork unitOfWork = context.UnitOfWork;
        ItemPostingGroupView? before = await ItemPostingGroupStore.FindAsync(unitOfWork, command.Id, cancellationToken);
        if (before is null)
        {
            return Error.NotFound(ItemPostingGroups.NotFound, $"Item posting group {command.Id} does not exist.");
        }

        if (before.Version != command.ExpectedVersion)
        {
            return Error.PreconditionFailed("version_stale", $"Item posting group {command.Id} is at version {before.Version}, not {command.ExpectedVersion}.");
        }

        ItemPostingGroupView after = before with { Name = command.Name.Trim(), Version = before.Version + 1 };

        // Lock class 1 (R-LED-08): the versioned update of the row (R-API-02).
        if (await ItemPostingGroupStore.UpdateAsync(unitOfWork, after, command.ExpectedVersion, context.Now, context.Principal.UserId, cancellationToken) != 1)
        {
            return Error.PreconditionFailed("version_stale", $"Item posting group {command.Id} changed since version {command.ExpectedVersion} was read.");
        }

        context.Audit.Record(ItemPostingGroups.Entity, after.Id, ItemPostingGroups.Changes(before, after));
        context.Outbox.Publish(EventNames.Generated(ItemPostingGroups.AggregateType, "UPDATE"), EventNames.DefaultSchemaVersion, ItemPostingGroups.AggregateType, after.Id, companyId: null, after);
        return after;
    }
}

/// <summary>Shape checks before the transaction (RR-51): a code and a name of at most 200 characters.</summary>
internal sealed class CreateItemPostingGroupValidator : ICommandValidator<CreateItemPostingGroup>
{
    public IEnumerable<Error> Validate(CreateItemPostingGroup command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.Code.Value is null)
        {
            yield return Error.Validation("code_required", "An item posting group has a code.", details: ItemPostingGroups.Field("code"));
        }

        foreach (Error error in ItemPostingGroups.Name(command.Name))
        {
            yield return error;
        }
    }
}

/// <summary>P5-7: the code is fixed from creation, so a request carrying one is invalid input (400, item_posting_group_code_fixed).</summary>
internal sealed class UpdateItemPostingGroupValidator : ICommandValidator<UpdateItemPostingGroup>
{
    public IEnumerable<Error> Validate(UpdateItemPostingGroup command)
    {
        ArgumentNullException.ThrowIfNull(command);
        if (command.Code is not null)
        {
            yield return Error.Validation(ItemPostingGroups.CodeFixed, "An item posting group's code never changes; ITEM_POSTING_GROUP.UPDATE takes no code.", details: ItemPostingGroups.Field("code"));
        }

        foreach (Error error in ItemPostingGroups.Name(command.Name))
        {
            yield return error;
        }
    }
}

/// <summary>GET one item posting group (ITEM_POSTING_GROUP.READ): 404 when it does not exist.</summary>
internal sealed class GetItemPostingGroupHandler : IQueryHandler<GetItemPostingGroup, ItemPostingGroupView>
{
    public async Task<Result<ItemPostingGroupView>> HandleAsync(GetItemPostingGroup query, IQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(context);
        ItemPostingGroupView? group = await ItemPostingGroupStore.FindAsync(context.UnitOfWork, query.Id, cancellationToken);
        return group is null ? Error.NotFound(ItemPostingGroups.NotFound, $"Item posting group {query.Id} does not exist.") : group;
    }
}

/// <summary>GET every item posting group (ITEM_POSTING_GROUP.READ), ordered by code, at most OrganisationRoutes.ListLimit rows.</summary>
internal sealed class ListItemPostingGroupsHandler : IQueryHandler<ListItemPostingGroups, IReadOnlyList<ItemPostingGroupView>>
{
    public async Task<Result<IReadOnlyList<ItemPostingGroupView>>> HandleAsync(ListItemPostingGroups query, IQueryContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(context);
        return Result<IReadOnlyList<ItemPostingGroupView>>.Success(await ItemPostingGroupStore.ListAsync(context.UnitOfWork, OrganisationRoutes.ListLimit, cancellationToken));
    }
}

/// <summary>Raw SQL on the command's unit of work as themis_kernel (R-DB-01) for the item posting group commands and queries. Nothing here deletes a row (R-MD-03).</summary>
internal static class ItemPostingGroupStore
{
    private const string Columns = "id, code, name, version";

    public static async Task<ItemPostingGroupView?> FindAsync(IUnitOfWork unitOfWork, Guid id, CancellationToken cancellationToken)
    {
        IReadOnlyList<ItemPostingGroupView> rows = await unitOfWork.QueryAsync(DatabaseRole.Kernel, $"SELECT {Columns} FROM kernel.item_posting_group WHERE id = @id",
            new Dictionary<string, object?> { ["id"] = id }, Read, cancellationToken);
        return rows.Count == 0 ? null : rows[0];
    }

    public static Task<IReadOnlyList<ItemPostingGroupView>> ListAsync(IUnitOfWork unitOfWork, int limit, CancellationToken cancellationToken) =>
        unitOfWork.QueryAsync(DatabaseRole.Kernel, $"SELECT {Columns} FROM kernel.item_posting_group ORDER BY code LIMIT @limit",
            new Dictionary<string, object?> { ["limit"] = limit }, Read, cancellationToken);

    public static Task InsertAsync(IUnitOfWork unitOfWork, ItemPostingGroupView group, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            "INSERT INTO kernel.item_posting_group (id, code, name, created_at, created_by, updated_at, updated_by, version) VALUES (@id, @code, @name, @now, @by, @now, @by, @version)",
            new Dictionary<string, object?> { ["id"] = group.Id, ["code"] = group.Code.Value, ["name"] = group.Name, ["now"] = now, ["by"] = by.Value, ["version"] = group.Version },
            cancellationToken);

    /// <summary>Lock class 1 (R-LED-08): the versioned update of the name; 0 rows means the version is stale (R-API-02).</summary>
    public static Task<int> UpdateAsync(IUnitOfWork unitOfWork, ItemPostingGroupView group, long expectedVersion, DateTimeOffset now, UserId by, CancellationToken cancellationToken) =>
        unitOfWork.ExecuteAsync(DatabaseRole.Kernel,
            "UPDATE kernel.item_posting_group SET name = @name, updated_at = @now, updated_by = @by, version = @version WHERE id = @id AND version = @expected",
            new Dictionary<string, object?> { ["id"] = group.Id, ["name"] = group.Name, ["now"] = now, ["by"] = by.Value, ["version"] = group.Version, ["expected"] = expectedVersion },
            cancellationToken);

    private static ItemPostingGroupView Read(DbDataReader reader) => new(reader.GetGuid(0), Code.From(reader.GetString(1)), reader.GetString(2), reader.GetInt64(3));
}
