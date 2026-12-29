using System.Collections.Concurrent;
using System.Reflection;
using Themis.Kernel.Contracts.Persistence;

namespace Themis.Kernel.Pipeline.Dispatch;

/// <summary>
/// The database roles a command or query may switch to (R-DB-01, I-14; RR-33): its assembly's <see cref="DatabaseRolesAttribute"/>,
/// or its own, which narrows that list. A missing or invalid declaration throws, so the request fails closed with 500.
/// </summary>
internal static class RequestRoles
{
    private static readonly ConcurrentDictionary<Type, IReadOnlyCollection<DatabaseRole>> Cache = new();

    public static IReadOnlyCollection<DatabaseRole> For(Type requestType) =>
        Cache.GetOrAdd(requestType, static type => Read(
            type.FullName!,
            type.Assembly.GetCustomAttribute<DatabaseRolesAttribute>()?.Roles,
            type.GetCustomAttribute<DatabaseRolesAttribute>(inherit: false)?.Roles));

    /// <summary>The roles of a request from its assembly's declaration and, when it has one, its own.</summary>
    internal static IReadOnlyCollection<DatabaseRole> Read(string requestType, IReadOnlyList<string>? assemblyRoles, IReadOnlyList<string>? ownRoles)
    {
        if (assemblyRoles is null)
        {
            throw new InvalidOperationException($"{requestType}: its assembly carries no [assembly: DatabaseRoles(...)]; every assembly with commands or queries declares the roles they may switch to (R-DB-01, RR-33).");
        }

        HashSet<DatabaseRole> assembly = [.. assemblyRoles.Select(DatabaseRole.From)];
        HashSet<DatabaseRole> roles = ownRoles is null ? assembly : [.. ownRoles.Select(DatabaseRole.From)];
        if (!roles.IsSubsetOf(assembly))
        {
            throw new InvalidOperationException($"{requestType} declares a database role its assembly does not; a request narrows the list and adds nothing (R-DB-01, RR-33).");
        }

        return roles.Contains(DatabaseRole.Kernel)
            ? roles
            : throw new InvalidOperationException($"{requestType}: the declared database roles leave out {DatabaseRole.Kernel.Name}, which the pipeline itself needs (R-DB-01, RR-33).");
    }
}
