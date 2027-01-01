using Themis.Kernel.Contracts.Security;

namespace Themis.Kernel.Contracts.Identity;

/// <summary>
/// The permissions one process module declares in its Contracts project, with its own segregation-of-duties pairs (S5-17, D-90). The host and
/// the operator tool register one per module; Themis.Migrator names the same lists.
/// </summary>
public sealed record ModulePermissions(IReadOnlyList<PermissionDefinition> Permissions, IReadOnlyList<SodConflictDefinition> Conflicts);

/// <summary>
/// The permissions and conflict pairs of the installation in code: the kernel's own and those of its modules (S5-17, D-90). Themis.Migrator
/// seeds it on every run, and every check that asks whether a code is a permission, or is installation scope (D-70), reads it. A list with a
/// malformed code, a code or pair declared twice, or a module pair that names an unknown code or has its codes out of order is refused when
/// the catalogue is built. The system roles are the kernel's alone: a shipped role gains no permission of a module (D-78).
/// </summary>
public sealed class PermissionCatalogue
{
    private readonly HashSet<string> _codes;

    public PermissionCatalogue(PermissionCatalogDefinition kernel, IEnumerable<ModulePermissions> modules)
    {
        ArgumentNullException.ThrowIfNull(kernel);
        ArgumentNullException.ThrowIfNull(modules);
        ModulePermissions[] declared = [.. modules];
        Definition = kernel with
        {
            Permissions = [.. kernel.Permissions, .. declared.SelectMany(module => module.Permissions)],
            Conflicts = [.. kernel.Conflicts, .. declared.SelectMany(module => module.Conflicts)],
        };
        _codes = Definition.Permissions.Select(permission => permission.Code).ToHashSet(StringComparer.Ordinal);
        string[] violations =
        [
            .. Definition.Permissions.Where(permission => !PermissionCodes.IsValid(permission.Code)).Select(permission => $"'{permission.Code}' is not a TYPE.VERB permission code."),
            .. Definition.Permissions.GroupBy(permission => permission.Code, StringComparer.Ordinal).Where(group => group.Count() > 1).Select(group => $"{group.Key} is declared {group.Count()} times."),
            .. Definition.Conflicts.GroupBy(pair => pair).Where(group => group.Count() > 1).Select(group => $"The pair {group.Key.PermissionA} with {group.Key.PermissionB} is declared {group.Count()} times."),
            .. declared.SelectMany(module => module.Conflicts).SelectMany(PairViolations),
        ];
        if (violations.Length > 0)
        {
            throw new InvalidOperationException($"The permission catalogue is refused: {string.Join(" ", violations)}");
        }
    }

    /// <summary>The kernel's permissions and pairs first, then each module's in the order given; the system roles of the kernel.</summary>
    public PermissionCatalogDefinition Definition { get; }

    public bool Contains(string permissionCode) => _codes.Contains(permissionCode);

    private IEnumerable<string> PairViolations(SodConflictDefinition pair)
    {
        foreach (string code in new[] { pair.PermissionA, pair.PermissionB }.Where(code => !_codes.Contains(code)))
        {
            yield return $"The pair {pair.PermissionA} with {pair.PermissionB} names {code}, which is no permission.";
        }

        if (string.CompareOrdinal(pair.PermissionA, pair.PermissionB) >= 0)
        {
            yield return $"The pair {pair.PermissionA} with {pair.PermissionB} is not two codes in ordinal order.";
        }
    }
}
