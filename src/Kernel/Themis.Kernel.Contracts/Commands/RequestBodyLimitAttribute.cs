namespace Themis.Kernel.Contracts.Commands;

/// <summary>
/// The largest request body, in bytes, that the route of this command reads, in place of the host's own limit (D-89). A body above the limit in
/// force is a 400 (request_body_too_large) on every command route.
/// </summary>
[AttributeUsage(AttributeTargets.Class, Inherited = false)]
public sealed class RequestBodyLimitAttribute : Attribute
{
    public RequestBodyLimitAttribute(long bytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytes);
        Bytes = bytes;
    }

    public long Bytes { get; }
}
