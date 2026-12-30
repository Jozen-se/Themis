using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Documents;

namespace Themis.Host.Documents;

/// <summary>
/// The document types at host start (C-17, P31-6). Asking for the catalogue builds it, so a list that breaks a registry rule stops the
/// host at start, with or without a database, and not at the first command that needs it. With a database that answers, the host
/// refuses to start when the registry lacks a type, status or transition or holds it differently. A database that cannot be reached
/// does not stop the host, which is then not ready; <see cref="DocumentTypeReadinessCheck"/> compares later.
/// </summary>
internal sealed partial class DocumentTypeStartupCheck : IHostedService
{
    private readonly DocumentTypeRegistryCheck? _registry;
    private readonly ILogger<DocumentTypeStartupCheck> _logger;

    public DocumentTypeStartupCheck(DocumentTypeCatalogue catalogue, ILogger<DocumentTypeStartupCheck> logger, DocumentTypeRegistryCheck? registry = null)
    {
        ArgumentNullException.ThrowIfNull(catalogue);
        _registry = registry;
        _logger = logger;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        if (_registry is null)
        {
            return;
        }

        DocumentTypeRegistryResult result = await _registry.CompareAsync(cancellationToken);
        if (!result.Reached)
        {
            LogNotCompared(result.Failure);
        }
        else if (!result.Agrees)
        {
            throw new InvalidOperationException(Message(result), result.Failure);
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    internal static string Message(DocumentTypeRegistryResult result) =>
        $"The document type registry lacks what this host declares, or holds it differently; run Themis.Migrator of the same version first. Missing: {string.Join("; ", result.Differences)}.";

    [LoggerMessage(Level = LogLevel.Warning, Message = "The document type registry was not compared at start, because the database could not be reached; the host is not ready until it has been (C-17).")]
    private partial void LogNotCompared(Exception? exception);
}
