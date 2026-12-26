using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Security;

namespace Themis.Kernel.Identity;

/// <summary>
/// The resolver of D-73 (milestone 2 step 8a, P8-14): answers, per PersonalDataValue id, the value, restricted or erased.
/// AUDIT.READ_PERSONAL_DATA is checked once, at installation scope, through the access control the pipeline uses; an
/// erased row answers erased for every caller, with or without the permission (D-66). It reads on the caller's unit of
/// work as themis_kernel, changes nothing, and hands the connection back as themis_app on successful return (RR-62). The
/// audit trail query uses it (milestone 2 step 13, P13-12).
/// </summary>
internal sealed class PersonalDataResolver : IPersonalDataResolver
{
    private readonly IAccessControl _accessControl;

    public PersonalDataResolver(IAccessControl accessControl)
    {
        _accessControl = accessControl;
    }

    // RR-62: hands the connection back as themis_app on successful return.
    public Task<IReadOnlyDictionary<Guid, PersonalDataResolution>> ResolveAsync(IUnitOfWork unitOfWork, Principal principal, IReadOnlyCollection<Guid> ids, DateTimeOffset now, CancellationToken cancellationToken) =>
        ResolveCoreAsync(unitOfWork, principal, ids, now, cancellationToken).ThenResetRoleAsync(unitOfWork, cancellationToken);

    private async Task<IReadOnlyDictionary<Guid, PersonalDataResolution>> ResolveCoreAsync(IUnitOfWork unitOfWork, Principal principal, IReadOnlyCollection<Guid> ids, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(unitOfWork);
        ArgumentNullException.ThrowIfNull(principal);
        ArgumentNullException.ThrowIfNull(ids);
        Dictionary<Guid, PersonalDataResolution> answers = [];
        if (ids.Count == 0)
        {
            return answers;
        }

        // D-73, P8-14: Sensitive, checked by the resolver at installation scope (D-70: an assignment in any company satisfies it).
        bool mayRead = (await _accessControl.AuthorizeAsync(unitOfWork, principal, AuditPermissions.ReadPersonalData, RequestScope.Installation, now, cancellationToken)).IsSuccess;

        IReadOnlyList<(Guid Id, string? Value, bool Erased)> rows = await unitOfWork.QueryAsync(
            DatabaseRole.Kernel,
            "SELECT id, value, erased_at IS NOT NULL FROM kernel.personal_data_value WHERE id = ANY(@ids)",
            new Dictionary<string, object?> { ["ids"] = ids.Distinct().ToArray() },
            reader => (reader.GetGuid(0), reader.IsDBNull(1) ? null : reader.GetString(1), reader.GetBoolean(2)),
            cancellationToken);

        foreach ((Guid id, string? value, bool erased) in rows)
        {
            answers[id] = erased ? new PersonalDataResolution(PersonalDataState.Erased, null)
                : mayRead ? new PersonalDataResolution(PersonalDataState.Value, value)
                : new PersonalDataResolution(PersonalDataState.Restricted, null);
        }

        return answers;
    }
}
