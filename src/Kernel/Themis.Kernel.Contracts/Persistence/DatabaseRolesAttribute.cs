namespace Themis.Kernel.Contracts.Persistence;

/// <summary>
/// The database roles the commands and queries of an assembly may switch to (R-DB-01, D-26, I-14; RR-33). Every assembly that
/// holds commands or queries declares the list once: the kernel's Contracts assembly its kernel role, a module's its own role
/// and the kernel role, which the pipeline and the kernel services a handler calls need. On a command or query the attribute
/// narrows the assembly's list; it can add nothing to it and keeps the kernel role. The dispatchers hand the list to the unit
/// of work, which refuses any other role before a statement is sent (<see cref="IKernelUnitOfWork.RestrictRoles"/>). An
/// assembly that declares nothing fails an architecture test, and each of its requests is answered with 500.
/// </summary>
[AttributeUsage(AttributeTargets.Assembly | AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class DatabaseRolesAttribute : Attribute
{
    public DatabaseRolesAttribute(params string[] roles)
    {
        Roles = roles;
    }

    public IReadOnlyList<string> Roles { get; }
}
