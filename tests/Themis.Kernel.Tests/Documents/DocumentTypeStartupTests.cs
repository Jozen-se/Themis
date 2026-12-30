using System.Data.Common;
using System.Net;
using System.Reflection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Themis.Host;
using Themis.Host.Documents;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Documents;

namespace Themis.Kernel.Tests.Documents;

/// <summary>
/// What the host does with its document types when it starts (C-17, P31-6), on the host's own registrations. The comparison with a real
/// registry is proven in Themis.Integration.Tests, DocumentTypeRegistryCheckTests; here the registry's answer is a stand-in.
/// </summary>
[Collection(HostTestGroup.Name)]
[Trait("Category", "Unit")]
public sealed class DocumentTypeStartupTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task C_17_P31_6_a_document_type_that_breaks_a_registry_rule_stops_the_host_at_start_with_and_without_a_database(bool database)
    {
        // A second type of the same code breaks a rule of the registry.
        await using ServiceProvider services = await HostServicesAsync(database, services => services.AddSingleton(new ModuleDocumentTypes([DocumentTypes.All[0]])));

        InvalidOperationException refused = Assert.Throws<InvalidOperationException>(() => services.GetServices<IHostedService>().ToList());
        Assert.Contains("The document type catalogue breaks a registry rule", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task C_17_P31_6_the_host_starts_with_a_registry_that_agrees_and_refuses_one_that_lacks_a_row()
    {
        Registry registry = new();
        await using ServiceProvider services = await HostServicesAsync(database: true, services => services.AddSingleton(registry.Factory));
        DocumentTypeStartupCheck check = Assert.Single(services.GetServices<IHostedService>().OfType<DocumentTypeStartupCheck>());

        // Against an empty registry every row is missing, which gives the rows of one that agrees.
        IReadOnlyList<string> every = (await services.GetRequiredService<DocumentTypeRegistryCheck>().CompareAsync(Ct)).Differences;
        registry.Rows = [.. every, "status SOME_OLDER_TYPE Draft"];
        await check.StartAsync(Ct);

        registry.Rows = [.. every.Skip(1)];
        InvalidOperationException refused = await Assert.ThrowsAsync<InvalidOperationException>(() => check.StartAsync(Ct));
        Assert.Contains("run Themis.Migrator of the same version first", refused.Message, StringComparison.Ordinal);
        Assert.Contains($"Missing: {every[0]}.", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task C_17_P31_6_a_host_whose_database_does_not_answer_starts_and_is_not_ready()
    {
        await using WebApplicationFactory<Program> factory = Host(database: true, _ => { });
        using HttpClient client = factory.CreateClient();

        using HttpResponseMessage live = await client.GetAsync(new Uri("/health/live", UriKind.Relative), Ct);
        using HttpResponseMessage ready = await client.GetAsync(new Uri("/health/ready", UriKind.Relative), Ct);
        Assert.Equal((HttpStatusCode.OK, HttpStatusCode.ServiceUnavailable), (live.StatusCode, ready.StatusCode));
        HealthReport report = await factory.Services.GetRequiredService<HealthCheckService>().CheckHealthAsync(check => check.Name == "document-types", Ct);
        Assert.Equal(HealthStatus.Unhealthy, Assert.Single(report.Entries).Value.Status);
    }

    [Fact]
    public async Task C_17_P31_6_readiness_compares_until_the_registry_agrees_once()
    {
        Registry registry = new();
        await using ServiceProvider services = await HostServicesAsync(database: true, services => services.AddSingleton(registry.Factory));
        IReadOnlyList<string> every = (await services.GetRequiredService<DocumentTypeRegistryCheck>().CompareAsync(Ct)).Differences;
        async Task<(HealthStatus, string?)> Check()
        {
            HealthReport report = await services.GetRequiredService<HealthCheckService>().CheckHealthAsync(check => check.Name == "document-types", Ct);
            HealthReportEntry entry = Assert.Single(report.Entries).Value;
            return (entry.Status, entry.Description);
        }

        registry.Rows = null;
        Assert.Equal((HealthStatus.Unhealthy, "The document type registry has not been compared: PostgreSQL is not reachable."), await Check());
        registry.Rows = [];
        Assert.Equal(HealthStatus.Unhealthy, (await Check()).Item1);
        registry.Rows = every;
        Assert.Equal((HealthStatus.Healthy, null), await Check());
        registry.Rows = null;
        Assert.Equal((HealthStatus.Healthy, null), await Check());
    }

    /// <summary>
    /// The host's registrations with the test's own after them, as a provider of its own that starts nothing. A host resolves every hosted
    /// service before it starts one, so what fails here fails its start; the test server's own disposal race (RT-18) stays out of it.
    /// </summary>
    private static async Task<ServiceProvider> HostServicesAsync(bool database, Action<IServiceCollection> configure)
    {
        ServiceCollection copy = [];
        await using WebApplicationFactory<Program> factory = Host(database, services =>
        {
            foreach (ServiceDescriptor service in services)
            {
                ((ICollection<ServiceDescriptor>)copy).Add(service);
            }
        });
        _ = factory.Services;
        configure(copy);
        return copy.BuildServiceProvider();
    }

    private static WebApplicationFactory<Program> Host(bool database, Action<IServiceCollection> configure) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing").UseSetting("Outbox:Relay:Enabled", "false").UseSetting("Idempotency:Purge:Enabled", "false");
            if (database)
            {
                // Nothing listens on port 1.
                builder.UseSetting("ConnectionStrings:Themis", "Host=127.0.0.1;Port=1;Database=themis;Username=themis_app;Password=themis;Timeout=2");
            }

            builder.ConfigureTestServices(configure);
        });

    /// <summary>A registry that answers every query with <see cref="Rows"/>, or does not answer when they are null.</summary>
    private sealed class Registry
    {
        public Registry()
        {
            Factory = Proxy.Of<IUnitOfWorkFactory>((_, _) => Rows is null ? throw new NoAnswer() : Task.FromResult(UnitOfWork));
            UnitOfWork = Proxy.Of<IKernelUnitOfWork>((method, _) => method == nameof(IAsyncDisposable.DisposeAsync) ? ValueTask.CompletedTask : Task.FromResult(Rows!));
        }

        public IReadOnlyList<string>? Rows { get; set; } = [];

        public IUnitOfWorkFactory Factory { get; }

        private IKernelUnitOfWork UnitOfWork { get; }

        private sealed class NoAnswer : DbException;
    }

    /// <summary>An interface answered by one delegate; public and not sealed, as DispatchProxy asks.</summary>
    public class Proxy : DispatchProxy
    {
        private Func<string, object?[]?, object?> _answer = null!;

        internal static T Of<T>(Func<string, object?[]?, object?> answer)
            where T : class
        {
            T proxy = Create<T, Proxy>();
            ((Proxy)(object)proxy)._answer = answer;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => _answer(targetMethod!.Name, args);
    }
}
