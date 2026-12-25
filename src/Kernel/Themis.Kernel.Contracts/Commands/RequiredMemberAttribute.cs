namespace Themis.Kernel.Contracts.Commands;

/// <summary>
/// Marks a required member of a command body, or of a line in it, whose type has a value of its own for "nothing sent" (0,
/// false, the first enum value) and is therefore declared nullable: an absent one is null and the command's validator refuses
/// it with 400 and <c>&lt;member&gt;_required</c> (R-API-05, D-77), never a silent default. The API description publishes the
/// member as required and not nullable, which its declared type alone would not say (RR-146).
/// </summary>
[AttributeUsage(AttributeTargets.Property, AllowMultiple = false, Inherited = false)]
public sealed class RequiredMemberAttribute : Attribute
{
}
