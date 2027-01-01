using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Primitives;

namespace Themis.Integration.Tests.Documents;

/// <summary>A host on the class's own database with a supplier, an item and the carrier of scripted commands (<see cref="PurchaseProbeData"/>), new for every test.</summary>
public abstract class PurchaseDocumentTestBase : IAsyncLifetime
{
    private protected const string Type = PurchaseProbeData.Type;

    private readonly ModuleDocumentsDatabase _db;

    protected PurchaseDocumentTestBase(ModuleDocumentsDatabase db)
    {
        _db = db;
    }

    private protected static CancellationToken Ct => TestContext.Current.CancellationToken;

    private protected PipelineTestHost Host { get; private set; } = null!;

    private protected PurchaseProbeData Data { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        await _db.ResetAsync(Ct);
        DocumentScript script = new();
        Host = await _db.StartHostAsync(new DocumentCallHold(), PurchaseProbeData.Register(script));
        Data = await PurchaseProbeData.CreateAsync(Host, script, Ct);
    }

    public async ValueTask DisposeAsync()
    {
        await Host.DisposeAsync();
        GC.SuppressFinalize(this);
    }

    private protected static T Succeeded<T>(Result<T> result) => result.IsSuccess ? result.Value : throw new InvalidOperationException("Refused: " + string.Join(" ", result.Errors.Select(error => $"{error.Code} {error.Message}")));
}
