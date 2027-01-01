using System.Diagnostics;
using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Themis.Host;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Identity;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Security;
using Themis.Kernel.Messaging;

namespace Themis.Kernel.Tests;

[Collection(HostTestGroup.Name)]
[Trait("Category", "Unit")]
public sealed class HostSmokeTests : IDisposable
{
    // The host runs as in production configuration with no connection string, so the test needs no database and
    // the readiness check reports the missing configuration.
    private readonly WebApplicationFactory<Program> _factory = new WebApplicationFactory<Program>()
        .WithWebHostBuilder(builder => builder.UseEnvironment("Testing"));

    [Fact]
    public async Task Liveness_endpoint_answers_healthy()
    {
        using HttpClient client = _factory.CreateClient();

        using HttpResponseMessage response = await client.GetAsync(new Uri("/health/live", UriKind.Relative), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("Healthy", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public void R_SEC_01_D_78_the_host_registers_no_operator_principal_so_it_refuses_every_operator_command()
    {
        Assert.Null(_factory.Services.GetService(typeof(IOperatorPrincipal)));
    }

    [Fact]
    public void C_17_P31_5_the_host_registers_the_document_types_of_the_same_modules_as_the_migrator_writes()
    {
        Assert.Equal(Themis.Migrator.Program.ModuleTypes.Select(module => module.Types), _factory.Services.GetServices<ModuleDocumentTypes>().Select(module => module.Types));
        Assert.Equal(DocumentTypes.All.Select(type => type.Code), _factory.Services.GetRequiredService<DocumentTypeCatalogue>().All.Take(DocumentTypes.All.Count).Select(type => type.Code));
    }

    [Fact]
    public void C_18_S5_7_the_host_registers_the_classified_audit_fields_of_the_same_modules_as_the_migrator_checks()
    {
        static IEnumerable<string> Text(IEnumerable<ModuleClassifiedFields> modules) => modules.Select(module => $"{module.EntityType} {module.DocumentType} {string.Join(' ', module.Fields)}");
        Assert.Equal(Text(Themis.Migrator.Program.ModuleFields), Text(_factory.Services.GetServices<ModuleClassifiedFields>()));
        Assert.Equal(new PersonalDataCatalogue(Themis.Migrator.Program.ModuleFields).Fields.Keys.Order(StringComparer.Ordinal), _factory.Services.GetRequiredService<PersonalDataCatalogue>().Fields.Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void R_SEC_01_S5_17_the_host_registers_the_permissions_of_the_same_modules_as_the_migrator_writes()
    {
        PermissionCatalogDefinition host = _factory.Services.GetRequiredService<PermissionCatalogue>().Definition;
        PermissionCatalogDefinition migrator = Identity.InstalledPermissions.Catalogue.Definition;
        Assert.Equal(migrator.Permissions, host.Permissions);
        Assert.Equal(migrator.Conflicts, host.Conflicts);
        Assert.Contains(host.Permissions, permission => permission.Code == "PURCHASE_ORDER.CREATE");
    }

    /// <summary>The catalogue is built when the host starts, so a module list that breaks a rule stops the start and no request finds it.</summary>
    [Fact]
    public void S5_17_D_90_the_host_does_not_start_with_a_permission_declared_twice()
    {
        using WebApplicationFactory<Program> twice = _factory.WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.AddSingleton(new ModulePermissions([new PermissionDefinition("ITEM.READ", PermissionRiskLevel.Normal)], []))));
        InvalidOperationException refused = Assert.Throws<InvalidOperationException>(() => twice.CreateClient());
        Assert.Contains("ITEM.READ is declared 2 times.", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Readiness_endpoint_reports_unhealthy_without_a_database()
    {
        using HttpClient client = _factory.CreateClient();

        using HttpResponseMessage response = await client.GetAsync(new Uri("/health/ready", UriKind.Relative), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
    }

    [Fact]
    public async Task Response_carries_a_correlation_id_when_none_is_sent()
    {
        using HttpClient client = _factory.CreateClient();

        using HttpResponseMessage response = await client.GetAsync(new Uri("/health/live", UriKind.Relative), TestContext.Current.CancellationToken);

        string correlationId = Assert.Single(response.Headers.GetValues("X-Correlation-Id"));
        Assert.False(string.IsNullOrWhiteSpace(correlationId));
    }

    [Fact]
    public async Task Response_echoes_the_correlation_id_an_integration_sends()
    {
        using HttpClient client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Correlation-Id", "erp-sync-2026-10-09-0001");

        using HttpResponseMessage response = await client.GetAsync(new Uri("/health/live", UriKind.Relative), TestContext.Current.CancellationToken);

        Assert.Equal("erp-sync-2026-10-09-0001", Assert.Single(response.Headers.GetValues("X-Correlation-Id")));
    }

    [Fact]
    public async Task An_unsafe_correlation_id_is_replaced()
    {
        using HttpClient client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Correlation-Id", "bad id with spaces");

        using HttpResponseMessage response = await client.GetAsync(new Uri("/health/live", UriKind.Relative), TestContext.Current.CancellationToken);

        Assert.NotEqual("bad id with spaces", Assert.Single(response.Headers.GetValues("X-Correlation-Id")));
    }

    [Fact]
    public async Task D_25_a_request_trace_is_visible_in_the_console_exporter_when_it_is_enabled()
    {
        // Milestone 1 acceptance: traces are visible in the console exporter. The host runs with Telemetry:ConsoleExporter on,
        // the request carries a known trace id, and the exporter's console output names that trace with the request's path.
        using WebApplicationFactory<Program> factory = new WebApplicationFactory<Program>()
            .WithWebHostBuilder(builder => builder.UseEnvironment("Testing").UseSetting("Telemetry:ConsoleExporter", "true"));
        const string traceId = "4bf92f3577b34da6a3ce929d0e0e4736";
        TextWriter original = Console.Out;
        using StringWriter console = new();
        Console.SetOut(console);
        try
        {
            using HttpClient client = factory.CreateClient();
            client.DefaultRequestHeaders.Add("traceparent", $"00-{traceId}-00f067aa0ba902b7-01");

            using HttpResponseMessage response = await client.GetAsync(new Uri("/health/live", UriKind.Relative), TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);

            // The server span ends after the response is on its way and is exported on that thread; wait for it to be printed.
            DateTimeOffset deadline = TimeProvider.System.GetUtcNow().AddSeconds(10);
            while (!console.ToString().Contains("url.path: /health/live", StringComparison.Ordinal) && TimeProvider.System.GetUtcNow() < deadline)
            {
                await Task.Delay(50, TestContext.Current.CancellationToken);
            }
        }
        finally
        {
            Console.SetOut(original);
        }

        string output = console.ToString();
        Assert.Contains($"Activity.TraceId:            {traceId}", output, StringComparison.Ordinal);
        Assert.Contains("url.path: /health/live", output, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("BatchSize", "0")]
    [InlineData("PollInterval", "00:00:00")]
    [InlineData("PollInterval", "-00:00:01")]
    public async Task Invalid_relay_options_stop_the_host_at_start_also_with_the_relay_disabled(string option, string value)
    {
        // Step 9 brief: Outbox:Relay:* are validated at every host start, enabled or not.
        OptionsValidationException failure = await StartRefusedAsync("--Outbox:Relay:Enabled=false", $"--Outbox:Relay:{option}={value}");

        Assert.Equal(typeof(OutboxRelayOptions), failure.OptionsType);
        Assert.Contains($"Outbox:Relay:{option}", Assert.Single(failure.Failures), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("BatchSize", "0")]
    [InlineData("Interval", "00:00:00")]
    public async Task RR_42_invalid_purge_options_stop_the_host_at_start_also_with_the_purge_disabled(string option, string value)
    {
        // Milestone 2 step 2 (RR-42): Idempotency:Purge:* are validated at every host start, enabled or not, like the relay's.
        OptionsValidationException failure = await StartRefusedAsync("--Idempotency:Purge:Enabled=false", $"--Idempotency:Purge:{option}={value}");

        Assert.Equal(typeof(IdempotencyPurgeOptions), failure.OptionsType);
        Assert.Contains($"Idempotency:Purge:{option}", Assert.Single(failure.Failures), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RR_149_a_host_that_starts_where_a_test_expects_a_refusal_is_stopped_and_its_test_fails_at_once()
    {
        (OptionsValidationException? refusal, IHostApplicationLifetime? started) = await RunHostAsync("--Outbox:Relay:Enabled=false");

        Assert.Null(refusal);
        Assert.NotNull(started);
        // The entry point has returned, so the server is down; a host left running would keep its port and its services for the rest of the run.
        Assert.True(started.ApplicationStopped.IsCancellationRequested);
        await Assert.ThrowsAnyAsync<Xunit.Sdk.XunitException>(() => StartRefusedAsync("--Outbox:Relay:Enabled=false"));
    }

    /// <summary>
    /// The options error the host's own entry point ends with (RT-18). The host is started as in production, not through the test
    /// server: the test server disposes the host while its start is failing, and then reports either the options error or an
    /// ObjectDisposedException, whichever comes first.
    /// </summary>
    private static async Task<OptionsValidationException> StartRefusedAsync(params string[] settings)
    {
        (OptionsValidationException? refusal, IHostApplicationLifetime? started) = await RunHostAsync(settings);
        Assert.True(started is null, "The host started although its options are invalid; it was stopped again.");
        return Assert.IsType<OptionsValidationException>(refusal);
    }

    /// <summary>
    /// Runs the host's entry point until it ends: with its options error, or, when it starts after all, stopped as soon as it runs
    /// (RR-149). The host is found as the test server finds it, through the event the host builder writes when a host is built, and only
    /// the one built on this run's own thread.
    /// </summary>
    private static async Task<(OptionsValidationException? Refusal, IHostApplicationLifetime? Started)> RunHostAsync(params string[] settings)
    {
        string[] args = ["--environment=Testing", "--urls=http://127.0.0.1:0", .. settings];
        IHostApplicationLifetime? started = null;
        Task host = Task.Factory.StartNew(() =>
        {
            int thread = Environment.CurrentManagedThreadId;
            using HostBuiltObserver observer = new(built =>
            {
                if (Environment.CurrentManagedThreadId != thread)
                {
                    return;
                }

                IHostApplicationLifetime lifetime = built.Services.GetRequiredService<IHostApplicationLifetime>();
                lifetime.ApplicationStarted.Register(() =>
                {
                    started = lifetime;
                    lifetime.StopApplication();
                });
            });
            Program.Main(args);
        }, TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            await host.WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken);
            return (null, started);
        }
        catch (OptionsValidationException refusal)
        {
            return (refusal, started);
        }
    }

    /// <summary>Calls back for every host built while it lives: the HostBuilt event of the Microsoft.Extensions.Hosting diagnostic source.</summary>
    private sealed class HostBuiltObserver : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
    {
        private readonly Action<IHost> _built;
        private readonly List<IDisposable> _subscriptions = [];

        public HostBuiltObserver(Action<IHost> built)
        {
            _built = built;
            _subscriptions.Add(DiagnosticListener.AllListeners.Subscribe(this));
        }

        public void OnNext(DiagnosticListener value)
        {
            if (value.Name == "Microsoft.Extensions.Hosting")
            {
                lock (_subscriptions)
                {
                    _subscriptions.Add(value.Subscribe(this));
                }
            }
        }

        public void OnNext(KeyValuePair<string, object?> value)
        {
            if (value is { Key: "HostBuilt", Value: IHost host })
            {
                _built(host);
            }
        }

        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }

        public void Dispose()
        {
            lock (_subscriptions)
            {
                _subscriptions.ForEach(subscription => subscription.Dispose());
            }
        }
    }

    public void Dispose() => _factory.Dispose();
}
