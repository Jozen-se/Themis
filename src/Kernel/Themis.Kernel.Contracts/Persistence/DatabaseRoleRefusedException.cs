namespace Themis.Kernel.Contracts.Persistence;

/// <summary>
/// A statement of a command or query asked for a database role its list does not name (R-DB-01, I-14; RR-33). A defect in
/// code, not a rejection: the request ends in 500, its transaction rolls back and nothing is retried. The message, which only
/// the log carries, names the request and the role.
/// </summary>
public sealed class DatabaseRoleRefusedException : InvalidOperationException
{
    public DatabaseRoleRefusedException(string requestName, DatabaseRole role)
        : base($"{requestName} asked for the database role {role.Name}, which is not on the list of roles it may switch to (R-DB-01, RR-33).")
    {
    }
}
