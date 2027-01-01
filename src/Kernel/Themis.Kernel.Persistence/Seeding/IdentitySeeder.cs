using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Themis.Kernel.Contracts.Identity;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Persistence.Entities;
using Themis.Kernel.Persistence.Entities.Identity;
using Themis.Kernel.Persistence.Entities.Organisation;
using Themis.Kernel.Persistence.PersonalData;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Persistence.Seeding;

/// <summary>
/// Writes the system-defined permission catalogue and, on request, an identity fixture as themis_migrator, in one
/// transaction each, idempotently. The catalogue is seeded on every run of Themis.Migrator: a missing permission
/// or conflict pair is inserted, a permission's risk level is brought in line, nothing is ever removed (Phase 0
/// Specification, Security entities; R-SEC-02). Since milestone 2 step 13 (D-78, P13-4) the shipped system roles follow the
/// permissions in the same transaction: a role missing by its code is inserted with is_system true, and a permission its
/// definition lists and it lacks is added, one audit event of the role for either. The fixture inserts users, roles, role permissions and
/// assignments whose ids are missing. Every row inserted gets one audit event under the system user (R-AUD-01);
/// the seed is not a command and writes no outbox event. A fixture whose roles or assignments would give one user
/// both permissions of a conflict pair is refused before anything is written (R-SEC-02); the check itself lives in
/// Themis.Kernel.Identity and arrives as a function, since capabilities meet only through Contracts (ARCH-08).
/// </summary>
internal static class IdentitySeeder
{
    public const string CatalogueCommandName = "SYSTEM.SEED_CATALOGUE";
    public const string FixtureCommandName = OrganisationFixtureSeeder.CommandName;

    private static readonly JsonSerializerOptions ChangesJson = new(JsonSerializerDefaults.Web);

    public static async Task<int> ApplyCatalogueAsync(string migratorConnectionString, PermissionCatalogDefinition catalogue, DateTimeOffset now, UserId seededBy, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(catalogue);
        await using KernelDbContext context = KernelDbContextFactory.ForMigrations(migratorConnectionString);
        await using IDbContextTransaction transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        Guid by = seededBy.Value;
        // D-51: one command id per seeder call, shared by every audit event it writes.
        Guid commandId = EntityId.New();
        int changed = 0;

        foreach (PermissionDefinition definition in catalogue.Permissions)
        {
            PermissionCodes.Validated(definition.Code);
            string code = definition.Code;
            Permission? existing = await context.Permissions.SingleOrDefaultAsync(p => p.Code == code, cancellationToken);
            string riskLevel = definition.RiskLevel.ToString();
            if (existing is null)
            {
                Permission permission = new() { Id = EntityId.New(), Code = code, RiskLevel = riskLevel, CreatedAt = now, CreatedBy = by, UpdatedAt = now, UpdatedBy = by };
                context.Permissions.Add(permission);
                Audit(context, commandId, CatalogueCommandName, "Permission", permission.Id, now, by, new Dictionary<string, FieldChange> { ["code"] = new(null, code), ["riskLevel"] = new(null, riskLevel) });
                changed++;
            }
            else if (!string.Equals(existing.RiskLevel, riskLevel, StringComparison.Ordinal))
            {
                string before = existing.RiskLevel;
                existing.RiskLevel = riskLevel;
                existing.UpdatedAt = now;
                existing.UpdatedBy = by;
                existing.Version++;
                Audit(context, commandId, CatalogueCommandName, "Permission", existing.Id, now, by, new Dictionary<string, FieldChange> { ["riskLevel"] = new(before, riskLevel) });
                changed++;
            }
        }

        foreach (SodConflictDefinition pair in catalogue.Conflicts)
        {
            if (string.CompareOrdinal(pair.PermissionA, pair.PermissionB) >= 0)
            {
                throw new ArgumentException($"Conflict pair {pair.PermissionA} with {pair.PermissionB} is not in code order.", nameof(catalogue));
            }

            string a = pair.PermissionA;
            string b = pair.PermissionB;
            if (!await context.SodConflicts.AnyAsync(c => c.PermissionA == a && c.PermissionB == b, cancellationToken))
            {
                SodConflict conflict = new() { Id = EntityId.New(), PermissionA = a, PermissionB = b, CreatedAt = now, CreatedBy = by, UpdatedAt = now, UpdatedBy = by };
                context.SodConflicts.Add(conflict);
                Audit(context, commandId, CatalogueCommandName, "SodConflict", conflict.Id, now, by, new Dictionary<string, FieldChange> { ["permissionA"] = new(null, a), ["permissionB"] = new(null, b) });
                changed++;
            }
        }

        // D-78: after the permissions, which role_permission references.
        await context.SaveChangesAsync(cancellationToken);
        foreach (SystemRoleDefinition definition in catalogue.SystemRoles ?? [])
        {
            changed += await ApplySystemRoleAsync(context, commandId, definition, now, by, cancellationToken);
        }

        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return changed;
    }

    /// <summary>D-78, P13-4: the role by its code, with every permission of its definition; what it holds beyond them is left alone, since nothing is ever removed.</summary>
    private static async Task<int> ApplySystemRoleAsync(KernelDbContext context, Guid commandId, SystemRoleDefinition definition, DateTimeOffset now, Guid by, CancellationToken cancellationToken)
    {
        string code = definition.Code.Value;
        Role? role = await context.Roles.SingleOrDefaultAsync(r => r.Code == code, cancellationToken);
        if (role is { IsSystem: false })
        {
            throw new InvalidOperationException($"Role {code} exists but is not the shipped system role (D-78); the seeder never takes a role over.");
        }

        Dictionary<string, FieldChange> changes = new(StringComparer.Ordinal);
        List<string> held = [];
        if (role is null)
        {
            role = new() { Id = EntityId.New(), Code = code, Name = definition.Name, IsSystem = true, CreatedAt = now, CreatedBy = by, UpdatedAt = now, UpdatedBy = by };
            context.Roles.Add(role);
            changes["code"] = new(null, code);
            changes["name"] = new(null, definition.Name);
            changes["isSystem"] = new(null, "True");
            changes["version"] = new(null, "1");
        }
        else
        {
            Guid roleId = role.Id;
            held = await context.RolePermissions.Where(rp => rp.RoleId == roleId).Select(rp => rp.PermissionCode).ToListAsync(cancellationToken);
        }

        string[] missing = [.. definition.Permissions.Except(held, StringComparer.Ordinal)];
        if (missing.Length == 0)
        {
            return 0;
        }

        foreach (string permission in missing)
        {
            context.RolePermissions.Add(new() { Id = EntityId.New(), RoleId = role.Id, PermissionCode = PermissionCodes.Validated(permission), CreatedAt = now, CreatedBy = by, UpdatedAt = now, UpdatedBy = by });
        }

        bool created = changes.Count > 0;
        changes["permissions"] = new(created ? null : List(held), List([.. held, .. missing]));
        if (!created)
        {
            changes["version"] = new(role.Version.ToString(CultureInfo.InvariantCulture), (role.Version + 1).ToString(CultureInfo.InvariantCulture));
            role.Version++;
            role.UpdatedAt = now;
            role.UpdatedBy = by;
        }

        Audit(context, commandId, CatalogueCommandName, "Role", role.Id, now, by, changes);
        return 1;

        static string List(IEnumerable<string> permissions) => string.Join(",", permissions.Order(StringComparer.Ordinal));
    }

    public static async Task<Result<int>> ApplyFixtureAsync(string migratorConnectionString, IdentityFixtureDefinition fixture, Func<IdentityFixtureDefinition, Result> segregationOfDutiesCheck, DateTimeOffset now, UserId seededBy, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fixture);
        ArgumentNullException.ThrowIfNull(segregationOfDutiesCheck);
        // R-SEC-02: refused before any row is written.
        Result check = segregationOfDutiesCheck(fixture);
        if (check.IsFailure)
        {
            return Result<int>.Failure(check.Errors);
        }

        await using KernelDbContext context = KernelDbContextFactory.ForMigrations(migratorConnectionString);
        await using IDbContextTransaction transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        Guid by = seededBy.Value;
        // D-51: one command id per seeder call, shared by every audit event it writes.
        Guid commandId = EntityId.New();
        int inserted = 0;

        foreach (UserDefinition user in fixture.Users)
        {
            inserted += await AddIfMissingAsync(context, commandId, PersonalDataRegistry.UserEntity, user, user.Id, now, by, () => new UserAccount
            {
                Id = user.Id,
                ExternalSubject = user.ExternalSubject,
                DisplayName = user.DisplayName,
                Email = user.Email,
                IsServiceAccount = user.IsServiceAccount,
                Status = user.Status.ToString(),
                CreatedAt = now,
                CreatedBy = by,
                UpdatedAt = now,
                UpdatedBy = by,
            }, cancellationToken);
        }

        foreach (RoleDefinition role in fixture.Roles)
        {
            inserted += await AddIfMissingAsync(context, commandId, "Role", role with { Permissions = [] }, role.Id, now, by, () => new Role
            {
                Id = role.Id,
                Code = role.Code.Value,
                Name = role.Name,
                CreatedAt = now,
                CreatedBy = by,
                UpdatedAt = now,
                UpdatedBy = by,
            }, cancellationToken);

            foreach (string permissionCode in role.Permissions)
            {
                Guid roleId = role.Id;
                if (await context.RolePermissions.AnyAsync(rp => rp.RoleId == roleId && rp.PermissionCode == permissionCode, cancellationToken))
                {
                    continue;
                }

                RolePermission rolePermission = new() { Id = EntityId.New(), RoleId = role.Id, PermissionCode = PermissionCodes.Validated(permissionCode), CreatedAt = now, CreatedBy = by, UpdatedAt = now, UpdatedBy = by };
                context.RolePermissions.Add(rolePermission);
                Audit(context, commandId, FixtureCommandName, "RolePermission", rolePermission.Id, now, by, new Dictionary<string, FieldChange> { ["roleId"] = new(null, role.Id.ToString()), ["permissionCode"] = new(null, permissionCode) });
                inserted++;
            }
        }

        foreach (RoleAssignmentDefinition assignment in fixture.Assignments)
        {
            inserted += await AddIfMissingAsync(context, commandId, "RoleAssignment", assignment, assignment.Id, now, by, () => new RoleAssignment
            {
                Id = assignment.Id,
                UserId = assignment.UserId,
                RoleId = assignment.RoleId,
                CompanyId = assignment.CompanyId,
                SiteId = assignment.SiteId,
                ValidFrom = assignment.ValidFrom.Value,
                ValidTo = assignment.ValidTo?.Value,
                AssignedBy = by,
                CreatedAt = now,
                CreatedBy = by,
                UpdatedAt = now,
                UpdatedBy = by,
            }, cancellationToken);
        }

        // D-78: the master data domains with the roles that own them.
        foreach (MasterDataDomainDefinition domain in fixture.Domains ?? [])
        {
            inserted += await AddIfMissingAsync(context, commandId, "MasterDataDomain", domain, domain.Id, now, by, () => new MasterDataDomain
            {
                Id = domain.Id,
                Code = domain.Code,
                OwnerRoleId = domain.OwnerRoleId,
                CreatedAt = now,
                CreatedBy = by,
                UpdatedAt = now,
                UpdatedBy = by,
            }, cancellationToken);
        }

        await context.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return inserted;
    }

    private static async Task<int> AddIfMissingAsync<T>(KernelDbContext context, Guid commandId, string entityType, object definition, Guid id, DateTimeOffset now, Guid by, Func<T> create, CancellationToken cancellationToken)
        where T : MasterDataRow
    {
        if (await context.Set<T>().AnyAsync(row => row.Id == id, cancellationToken))
        {
            return 0;
        }

        context.Set<T>().Add(create());
        Audit(context, commandId, FixtureCommandName, entityType, id, now, by, ChangesFrom(definition));
        return 1;
    }

    /// <summary>R-AUD-01: one audit event per seeded row; since milestone 2 step 13 a user's display name and email are references (D-66, D-73).</summary>
    private static void Audit(KernelDbContext context, Guid commandId, string commandName, string entityType, Guid entityId, DateTimeOffset now, Guid by, IReadOnlyDictionary<string, FieldChange> changes) =>
        context.AuditEvents.Add(new AuditEvent
        {
            Id = EntityId.New(),
            CommandId = commandId,
            OccurredAt = now,
            UserId = by,
            CommandName = commandName,
            EntityType = entityType,
            EntityId = entityId,
            Changes = PersonalDataReferences.ChangesJsonWithReferences(context, PersonalDataCatalogue.KernelOnly, entityType, entityId, changes, now),
        });

    private static Dictionary<string, FieldChange> ChangesFrom(object definition)
    {
        JsonObject values = JsonSerializer.SerializeToNode(definition, definition.GetType(), ChangesJson)!.AsObject();
        Dictionary<string, FieldChange> changes = new(StringComparer.Ordinal);
        foreach ((string name, JsonNode? value) in values)
        {
            JsonNode? unwrapped = value is JsonObject { Count: 1 } single && single.TryGetPropertyValue("value", out JsonNode? inner) ? inner : value;
            string? after = unwrapped switch
            {
                null => null,
                JsonValue scalar => scalar.ToString(),
                _ => unwrapped.ToJsonString(ChangesJson),
            };
            changes[name] = new FieldChange(null, after);
        }

        return changes;
    }
}
