using Themis.Kernel.Contracts.Identity;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Identity;

/// <summary>
/// The segregation-of-duties check (R-SEC-02, D-70, D-78) as a pure function over permission sets and dates: a role, or the
/// roles one user holds in one company at the same time, may not contain both permissions of a conflict pair; a pair with an
/// installation-scope permission is checked over all of the user's assignments. The fixture seeder runs it before any insert;
/// ROLE_ASSIGNMENT.ASSIGN and RECOVER, ROLE.SET_PERMISSIONS, SOD_CONFLICT.CREATE, INSTALLATION.BOOTSTRAP and a COMPANY.UPDATE that changes
/// the time zone run the same function on the rows as they would stand, under the access control lock. Each violated pair is one error; its details name the pair and the user
/// ids, never a name.
/// </summary>
internal static class SegregationOfDuties
{
    public const string RuleId = "R-SEC-02";
    public const string ConflictCode = "segregation_of_duties_conflict";

    /// <summary>The installation-scope permissions of the catalogue in code; the marking has no column (D-70).</summary>
    public static IReadOnlySet<string> InstallationScope(PermissionCatalogDefinition catalogue)
    {
        ArgumentNullException.ThrowIfNull(catalogue);
        return catalogue.Permissions.Where(permission => permission.InstallationScope).Select(permission => permission.Code).ToHashSet(StringComparer.Ordinal);
    }

    /// <summary>The conflict pairs both of whose permissions the set holds; empty when the set is allowed.</summary>
    public static IReadOnlyList<SodConflictDefinition> Violations(IEnumerable<string> permissions, IEnumerable<SodConflictDefinition> conflicts)
    {
        ArgumentNullException.ThrowIfNull(permissions);
        ArgumentNullException.ThrowIfNull(conflicts);
        HashSet<string> held = new(permissions, StringComparer.Ordinal);
        return [.. conflicts.Where(pair => held.Contains(pair.PermissionA) && held.Contains(pair.PermissionB))];
    }

    /// <summary>Rejects a permission set that holds a conflict pair, naming each pair (R-SEC-02).</summary>
    public static Result Check(string subject, IEnumerable<string> permissions, IEnumerable<SodConflictDefinition> conflicts) =>
        ToResult(Violations(permissions, conflicts).Select(pair => Conflict(subject, pair, [])));

    /// <summary>
    /// Checks a whole fixture: each role on its own, then the roles each user is assigned, on the assignments' dates
    /// (R-SEC-02, D-70), through <see cref="CheckAssignments"/>.
    /// </summary>
    public static Result CheckFixture(IdentityFixtureDefinition fixture, PermissionCatalogDefinition catalogue)
    {
        ArgumentNullException.ThrowIfNull(fixture);
        ArgumentNullException.ThrowIfNull(catalogue);
        foreach (RoleDefinition role in fixture.Roles)
        {
            Result roleCheck = Check($"Role {role.Code}", role.Permissions, catalogue.Conflicts);
            if (!roleCheck.IsSuccess)
            {
                return roleCheck;
            }
        }

        Dictionary<Guid, RoleDefinition> roles = fixture.Roles.ToDictionary(role => role.Id);
        return CheckAssignments(
            fixture.Assignments.Select(assignment => new HeldPermissions(assignment.UserId, assignment.CompanyId, roles.TryGetValue(assignment.RoleId, out RoleDefinition? role) ? role.Permissions : [], assignment.ValidFrom, assignment.ValidTo)),
            catalogue.Conflicts,
            InstallationScope(catalogue));
    }

    /// <summary>
    /// R-SEC-02 and D-70 over the permissions users hold through their assignments: at no moment may a user hold both
    /// permissions of a pair in the same company; when either permission of the pair is installation-scope (it acts in every
    /// company, RR-52), the user may not hold both at one moment anywhere in the installation, each assignment being valid on
    /// the business date of its own company (R-TIME-01). A pair of two company-scope
    /// permissions held in different companies stays allowed, and so does a pair held one after the other. The caller cuts
    /// the periods to the days it asks about; a period that is empty then holds nothing.
    /// </summary>
    public static Result CheckAssignments(IEnumerable<HeldPermissions> held, IEnumerable<SodConflictDefinition> conflicts, IReadOnlySet<string> installationScope)
    {
        ArgumentNullException.ThrowIfNull(held);
        ArgumentNullException.ThrowIfNull(conflicts);
        ArgumentNullException.ThrowIfNull(installationScope);
        ILookup<Guid, HeldPermissions> byUser = held.ToLookup(row => row.UserId);
        List<Error> errors = [];
        foreach (SodConflictDefinition pair in conflicts)
        {
            bool acrossInstallation = installationScope.Contains(pair.PermissionA) || installationScope.Contains(pair.PermissionB);
            Guid[] users = [.. byUser.Where(rows => HoldsBoth([.. rows], pair, acrossInstallation)).Select(rows => rows.Key).Order()];
            if (users.Length > 0)
            {
                errors.Add(Conflict($"User {string.Join(", ", users)}{(acrossInstallation ? " across the installation" : " in one company")}", pair, users));
            }
        }

        return ToResult(errors);
    }

    private static bool HoldsBoth(IReadOnlyList<HeldPermissions> rows, SodConflictDefinition pair, bool acrossInstallation) =>
        rows.Where(row => row.Permissions.Contains(pair.PermissionA, StringComparer.Ordinal))
            .Any(first => rows.Any(second => (acrossInstallation || first.CompanyId == second.CompanyId)
                && second.Permissions.Contains(pair.PermissionB, StringComparer.Ordinal)
                && first.OverlapsWith(second)));

    /// <summary>The refusal of a new pair both of whose permissions the named roles hold (R-SEC-02, SOD_CONFLICT.CREATE); the details name the roles in place of users.</summary>
    public static Error RoleConflict(SodConflictDefinition pair, IReadOnlyList<Guid> roleIds) =>
        Error.Rule(RuleId, ConflictCode, $"Role {string.Join(", ", roleIds)} holds both permissions of the pair: {pair.PermissionA} with {pair.PermissionB}.", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["permissionA"] = pair.PermissionA,
            ["permissionB"] = pair.PermissionB,
            ["roleIds"] = string.Join(",", roleIds),
        });

    private static Error Conflict(string subject, SodConflictDefinition pair, IReadOnlyList<Guid> userIds) =>
        Error.Rule(RuleId, ConflictCode, $"{subject} would hold conflicting permissions: {pair.PermissionA} with {pair.PermissionB}.", new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["permissionA"] = pair.PermissionA,
            ["permissionB"] = pair.PermissionB,
            ["userIds"] = string.Join(",", userIds),
        });

    private static Result ToResult(IEnumerable<Error> errors)
    {
        Error[] found = [.. errors];
        return found.Length == 0 ? Result.Success() : Result.Failure(found);
    }
}

/// <summary>
/// The permissions one user holds in one company through one assignment (R-SEC-01: the assignment carries the scope), from
/// <paramref name="ValidFrom"/> (inclusive) to <paramref name="ValidTo"/> (exclusive, open when null), both business dates in
/// <paramref name="TimeZone"/>, the zone of the company (R-TIME-01). The identity fixture names no zone, and its dates are compared as dates.
/// </summary>
internal sealed record HeldPermissions(Guid UserId, Guid CompanyId, IReadOnlyList<string> Permissions, BusinessDate ValidFrom, BusinessDate? ValidTo, string? TimeZone = null)
{
    /// <summary>
    /// Whether a moment exists at which both assignments are valid. In one time zone that is a shared day. Across zones the same
    /// date starts and ends at different moments, so an assignment that ends tomorrow in a company to the west can meet one that
    /// starts tomorrow, or today, in a company to the east: the periods are compared as moments.
    /// </summary>
    public bool OverlapsWith(HeldPermissions other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (TimeZone is null || other.TimeZone is null || TimeZone == other.TimeZone)
        {
            return SharesADayWith(other);
        }

        return !IsEmpty && !other.IsEmpty && StartsBeforeTheEndOf(other) && other.StartsBeforeTheEndOf(this);
    }

    private bool IsEmpty => ValidTo is { } end && end <= ValidFrom;

    private bool StartsBeforeTheEndOf(HeldPermissions other) =>
        other.ValidTo is not { } end || DayStart.Earliest(ValidFrom, TimeZone!) < DayStart.Latest(end, other.TimeZone!);

    /// <summary>Whether a day exists on which both assignments are valid; an empty period shares none, not even with itself.</summary>
    private bool SharesADayWith(HeldPermissions other)
    {
        BusinessDate start = ValidFrom > other.ValidFrom ? ValidFrom : other.ValidFrom;
        return (ValidTo is not { } end || start < end) && (other.ValidTo is not { } otherEnd || start < otherEnd);
    }
}

/// <summary>
/// The moment a business date starts in a time zone (R-TIME-01), the inverse of <see cref="BusinessDate.InZone(DateTimeOffset, string)"/>.
/// Where a clock change skips or repeats midnight there are two candidates: the check takes the earliest for a start and the
/// latest for an end, so it can refuse a little too much there and never misses a pair (R-SEC-02).
/// </summary>
internal static class DayStart
{
    public static DateTimeOffset Earliest(BusinessDate date, string timeZoneId) => Midnights(date, timeZoneId).Min();

    public static DateTimeOffset Latest(BusinessDate date, string timeZoneId) => Midnights(date, timeZoneId).Max();

    private static IEnumerable<DateTimeOffset> Midnights(BusinessDate date, string timeZoneId)
    {
        TimeZoneInfo zone = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
        DateTime midnight = Midnight(date);
        TimeSpan[] offsets = zone.IsAmbiguousTime(midnight) ? zone.GetAmbiguousTimeOffsets(midnight)
            : zone.IsInvalidTime(midnight) ? [zone.GetUtcOffset(Midnight(date.AddDays(-1))), zone.GetUtcOffset(Midnight(date.AddDays(1)))]
            : [zone.GetUtcOffset(midnight)];
        return offsets.Select(offset => new DateTimeOffset(midnight, offset));
    }

    private static DateTime Midnight(BusinessDate date) => date.Value.ToDateTime(TimeOnly.MinValue);
}
