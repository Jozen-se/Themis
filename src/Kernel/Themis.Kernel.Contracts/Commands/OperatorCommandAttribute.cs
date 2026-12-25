namespace Themis.Kernel.Contracts.Commands;

/// <summary>
/// Marks an operator command (milestone 2 step 13; D-78; Specification, Operator commands): no role can hold its permission,
/// it has no HTTP route, and only the operator tool dispatches it, as the system user and without a role assignment check. The
/// permission catalogue lists these commands apart from the permissions. The two members say which state of the installation
/// the command may run in besides Active (Specification, Installation status); every other command is answered 503.
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class OperatorCommandAttribute : Attribute
{
    /// <summary>The command may run while no Installation row exists.</summary>
    public bool RunsBeforeBootstrap { get; init; }

    /// <summary>The command may run while the installation is Suspended.</summary>
    public bool RunsWhileSuspended { get; init; }
}

/// <summary>
/// What every operator command carries (D-78): who runs it (1 to 200 characters, free text, not classified as personal data)
/// and why (1 to 500 characters). Both go into the command's audit event and its outbox event.
/// </summary>
public interface IOperatorCommand
{
    string? OperatorName { get; }

    string? Reason { get; }
}
