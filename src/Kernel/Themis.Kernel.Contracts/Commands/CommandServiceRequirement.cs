namespace Themis.Kernel.Contracts.Commands;

/// <summary>
/// A service that a command's handler needs and another kernel capability registers, declared by the module that
/// registers the handler. Mapping the command checks that the service is registered, so a host that maps the command
/// without the capability fails at start, not with a 500 at the first request; the same fail-fast as the scope (D-47)
/// and the settings reader (D-58). <paramref name="Registration"/> names the call that registers the service.
/// </summary>
public sealed record CommandServiceRequirement(Type Command, Type Service, string Registration);
