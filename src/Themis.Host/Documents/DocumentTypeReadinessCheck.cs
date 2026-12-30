using Microsoft.Extensions.Diagnostics.HealthChecks;
using Themis.Kernel.Documents;

namespace Themis.Host.Documents;

/// <summary>
/// The comparison of <see cref="DocumentTypeStartupCheck"/> for a host that started without its database: not ready until the registry
/// has been compared once and agreed. The registry changes only when Themis.Migrator runs, so an agreement is not asked for again.
/// </summary>
internal sealed class DocumentTypeReadinessCheck : IHealthCheck
{
    private readonly DocumentTypeRegistryCheck _registry;
    private volatile bool _agreed;

    public DocumentTypeReadinessCheck(DocumentTypeRegistryCheck registry)
    {
        _registry = registry;
    }

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        if (!_agreed)
        {
            DocumentTypeRegistryResult result = await _registry.CompareAsync(cancellationToken);
            if (!result.Agrees)
            {
                return HealthCheckResult.Unhealthy(result.Reached ? DocumentTypeStartupCheck.Message(result) : "The document type registry has not been compared: PostgreSQL is not reachable.", result.Failure);
            }

            _agreed = true;
        }

        return HealthCheckResult.Healthy();
    }
}
