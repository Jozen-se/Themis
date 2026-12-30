using Microsoft.Extensions.DependencyInjection;
using Themis.FixtureModule.Contracts;
using Themis.Integration.Tests.MasterData;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Primitives;

namespace Themis.Integration.Tests.Documents;

/// <summary>
/// What the document contract for modules (P31-6) refuses. FIXTURE_ORDER.RELEASE runs the test's own steps here instead of its handler, so
/// each test makes the calls a wrong handler would make, in a real command on a real database.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class ModuleDocumentContractTests : IClassFixture<ModuleDocumentsDatabase>, IAsyncLifetime
{
    private const string Order = FixtureDocumentTypes.Order;
    private const string Receipt = FixtureDocumentTypes.Receipt;
    private const string OutOfOrder = "R-LED-08: a command locks its own existing document";

    private readonly ModuleDocumentsDatabase _db;
    private readonly ScriptedRelease _script = new();
    private PipelineTestHost _host = null!;
    private ModuleDocumentTestData _data = null!;
    private Guid _item;
    private Doc _own = null!;
    private Doc _source = null!;

    public ModuleDocumentContractTests(ModuleDocumentsDatabase db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static ModuleDocumentHeader Header => new(LifecycleTestData.Se01, BusinessDate.Parse(LifecycleTestData.June), WarehouseId: LifecycleTestData.DefaultWarehouse);

    private IReadOnlyList<ModuleDocumentLineInput> Lines => [new(1, _item, 1m, StockStatus.Available)];

    public async ValueTask InitializeAsync()
    {
        await _db.ResetAsync(Ct);
        _host = await _db.StartHostAsync(new DocumentCallHold(), services => services.AddSingleton<ICommandHandler<ReleaseOrder, FixtureDocument>>(provider => _script.With(provider.GetRequiredService<IModuleDocuments>())));
        _data = new ModuleDocumentTestData(_host, Ct);
        await _data.SeriesAsync();
        _item = await _data.ItemAsync();
        _own = await _data.OrderAsync(_item, "5");
        _source = await _data.OrderAsync(_item, "5");
    }

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task R_LED_08_P31_6_a_command_locks_its_own_document_then_a_source_then_creates_and_takes_a_number_last()
    {
        CommandReply reply = await RunAsync(async (documents, context) =>
        {
            Succeeded(await documents.ReplaceDraftAsync(context, Order, _own.Id, 1, Header, Lines, null, Ct));
            Succeeded(await documents.TransitionAsync(context, Order, _own.Id, "RELEASE", 2, null, Ct));
            Succeeded(await documents.LockSourceAsync(context, Order, _source.Id, _source.Lines, Ct));
            Succeeded(await documents.CreateAsync(context, Receipt, "CREATE_FROM_ORDER", Header, Lines, null, Ct));
            return await documents.CreateAsync(context, Order, "CREATE", Header, Lines, null, Ct);
        });

        Assert.True(reply.Status == 200, reply.Body);
        Assert.Equal(("Released 3", 4L), (await _data.StateAsync(_own.Id), await _host.CountAsync("kernel.document", Ct)));
    }

    public static TheoryData<string> Orders => [.. OutOfOrderCalls.Keys];

    /// <summary>The first call is in order and the second is not; "own" and "source" are two orders of the test.</summary>
    private static Dictionary<string, Func<ModuleDocumentContractTests, IModuleDocuments, ICommandContext, Task>> OutOfOrderCalls { get; } = new(StringComparer.Ordinal)
    {
        ["own document after a source"] = async (t, documents, context) =>
        {
            Succeeded(await documents.LockSourceAsync(context, Order, t._source.Id, t._source.Lines, Ct));
            await documents.TransitionAsync(context, Order, t._own.Id, "RELEASE", 1, null, Ct);
        },
        ["own draft after a source"] = async (t, documents, context) =>
        {
            Succeeded(await documents.LockSourceAsync(context, Order, t._source.Id, [], Ct));
            await documents.ReplaceDraftAsync(context, Order, t._own.Id, 1, Header, t.Lines, null, Ct);
        },
        ["own document after a created one"] = async (t, documents, context) =>
        {
            Succeeded(await documents.CreateAsync(context, Receipt, "CREATE_FROM_ORDER", Header, t.Lines, null, Ct));
            await documents.TransitionAsync(context, Order, t._own.Id, "RELEASE", 1, null, Ct);
        },
        ["a second own document"] = async (t, documents, context) =>
        {
            Succeeded(await documents.TransitionAsync(context, Order, t._own.Id, "RELEASE", 1, null, Ct));
            await documents.TransitionAsync(context, Order, t._source.Id, "RELEASE", 1, null, Ct);
        },
        ["a source after a created document"] = async (t, documents, context) =>
        {
            Succeeded(await documents.CreateAsync(context, Receipt, "CREATE_FROM_ORDER", Header, t.Lines, null, Ct));
            await documents.LockSourceAsync(context, Order, t._source.Id, [], Ct);
        },
        ["a second source"] = async (t, documents, context) =>
        {
            Succeeded(await documents.LockSourceAsync(context, Order, t._source.Id, [], Ct));
            await documents.LockSourceAsync(context, Order, t._own.Id, [], Ct);
        },
        ["the own document as source"] = async (t, documents, context) =>
        {
            Succeeded(await documents.TransitionAsync(context, Order, t._own.Id, "RELEASE", 1, null, Ct));
            await documents.LockSourceAsync(context, Order, t._own.Id, [], Ct);
        },
        ["a document created after a number was taken"] = async (t, documents, context) =>
        {
            Succeeded(await documents.CreateAsync(context, Order, "CREATE", Header, t.Lines, null, Ct));
            await documents.CreateAsync(context, Receipt, "CREATE_FROM_ORDER", Header, t.Lines, null, Ct);
        },
    };

    [Theory]
    [MemberData(nameof(Orders))]
    public async Task R_LED_08_P31_6_a_call_out_of_the_lock_order_throws_and_nothing_is_kept(string calls) =>
        await AssertDefectAsync(OutOfOrder, (documents, context) => OutOfOrderCalls[calls](this, documents, context));

    [Fact]
    public async Task R_LED_05_D_74_P31_6_the_contract_moves_no_document_to_Posted_or_Reversed()
    {
        Guid id = Guid.Empty;
        CommandReply created = await RunAsync(async (documents, context) =>
        {
            Result<ModuleDocument> document = await documents.CreateAsync(context, "PROBE_POSTING", "CREATE", Header, Lines, null, Ct);
            id = document.Value.Id;
            return document;
        });
        Assert.True(created.Status == 200, created.Body);

        await AssertDefectAsync("POST moves a document to Posted; only a posting does that", (documents, context) => documents.TransitionAsync(context, "PROBE_POSTING", id, "POST", 1, null, Ct));
        await _host.ScalarAsync("UPDATE kernel.document SET status = 'Posted' WHERE id = @id", Ct, ("id", id));
        await AssertDefectAsync("REVERSE moves a document to Reversed; only a posting does that", (documents, context) => documents.TransitionAsync(context, "PROBE_POSTING", id, "REVERSE", 1, null, Ct));
        Assert.Equal("Posted 1", await _data.StateAsync(id));
    }

    [Theory]
    [InlineData(DocumentTypes.InventoryAdjustment)]
    [InlineData(DocumentTypes.ManualJournal)]
    [InlineData("JOURNAL_ENTRY")]
    [InlineData("NO_SUCH_TYPE")]
    public async Task C_17_P31_6_the_contract_serves_the_types_modules_declare_and_no_other(string type)
    {
        const string message = "is not a document type a module of this host declares";
        await AssertDefectAsync(message, (documents, context) => documents.CreateAsync(context, type, "CREATE", Header, Lines, null, Ct));
        await AssertDefectAsync(message, (documents, context) => documents.ReplaceDraftAsync(context, type, _own.Id, 1, Header, Lines, null, Ct));
        await AssertDefectAsync(message, (documents, context) => documents.TransitionAsync(context, type, _own.Id, "RELEASE", 1, null, Ct));
        await AssertDefectAsync(message, (documents, context) => documents.LockSourceAsync(context, type, _source.Id, [], Ct));
        await AssertDefectAsync(message, (documents, context) => documents.FindAsync(context.UnitOfWork, type, _own.Id, Ct));
    }

    [Fact]
    public async Task P31_6_a_system_transition_takes_a_system_verb_on_the_locked_source_and_no_other_call_takes_one()
    {
        await _host.ScalarAsync("UPDATE kernel.document SET status = 'Released' WHERE id = ANY(@ids)", Ct, ("ids", new[] { _own.Id, _source.Id }));

        await AssertDefectAsync("is a system verb", (documents, context) => documents.TransitionAsync(context, Order, _own.Id, FixtureDocumentTypes.ReceiveAllVerb, 1, null, Ct));
        await AssertDefectAsync("is not the source this transaction locked", (documents, context) => documents.SystemTransitionAsync(context, _source.Id, FixtureDocumentTypes.ReceiveAllVerb, null, Ct));
        await AssertDefectAsync("is not the source this transaction locked", async (documents, context) =>
        {
            Succeeded(await documents.LockSourceAsync(context, Order, _source.Id, [], Ct));
            await documents.SystemTransitionAsync(context, _own.Id, FixtureDocumentTypes.ReceiveAllVerb, null, Ct);
        });
        // A handler that goes on after a refused lock: the source is of another type, or lacks a claimed line.
        await AssertDefectAsync("is not the source this transaction locked", async (documents, context) =>
        {
            Assert.True((await documents.LockSourceAsync(context, Receipt, _source.Id, [], Ct)).IsFailure);
            await documents.SystemTransitionAsync(context, _source.Id, FixtureDocumentTypes.ReceiveAllVerb, null, Ct);
        });
        await AssertDefectAsync("is not the source this transaction locked", async (documents, context) =>
        {
            Assert.True((await documents.LockSourceAsync(context, Order, _source.Id, [Guid.NewGuid()], Ct)).IsFailure);
            await documents.SystemTransitionAsync(context, _source.Id, FixtureDocumentTypes.ReceiveAllVerb, null, Ct);
        });
        await AssertDefectAsync("is not a system verb", async (documents, context) =>
        {
            Succeeded(await documents.LockSourceAsync(context, Order, _source.Id, [], Ct));
            await documents.SystemTransitionAsync(context, _source.Id, "CANCEL", null, Ct);
        });
    }

    [Fact]
    public async Task P31_6_a_draft_keeps_its_company() =>
        await AssertDefectAsync("a draft keeps its company", (documents, context) => documents.ReplaceDraftAsync(context, Order, _own.Id, 1, Header with { CompanyId = Guid.NewGuid() }, Lines, null, Ct));

    [Fact]
    public async Task P31_6_a_document_that_is_not_there_is_a_404_and_an_unknown_source_or_line_a_400()
    {
        Guid none = Guid.NewGuid();
        // A document of another type is not there either.
        Assert.Equal((404, "document_not_found"), await RefusalAsync((documents, context) => documents.TransitionAsync(context, Order, none, "RELEASE", 1, null, Ct)));
        Assert.Equal((404, "document_not_found"), await RefusalAsync((documents, context) => documents.TransitionAsync(context, Receipt, _own.Id, "ACCEPT", 1, null, Ct)));
        Assert.Equal((404, "document_not_found"), await RefusalAsync((documents, context) => documents.ReplaceDraftAsync(context, Order, none, 1, Header, Lines, null, Ct)));
        Assert.Equal((400, "source_document_unknown"), await RefusalAsync((documents, context) => documents.LockSourceAsync(context, Order, none, [], Ct)));
        Assert.Equal((400, "source_document_unknown"), await RefusalAsync((documents, context) => documents.LockSourceAsync(context, Receipt, _source.Id, [], Ct)));
        Assert.Equal((400, "source_line_unknown"), await RefusalAsync((documents, context) => documents.LockSourceAsync(context, Order, _source.Id, [_source.Lines[0], none], Ct)));
        Assert.Equal((400, "source_line_unknown"), await RefusalAsync((documents, context) => documents.LockSourceAsync(context, Order, _source.Id, _own.Lines, Ct)));
        Assert.Equal((422, "transition_not_allowed"), await RefusalAsync((documents, context) => documents.CreateAsync(context, Order, "CREATE_FROM_ORDER", Header, Lines, null, Ct)));
    }

    [Fact]
    public async Task P31_6_a_modules_draft_is_checked_as_a_kernel_draft_is()
    {
        Task<(int, string?)> Create(ModuleDocumentHeader header, params ModuleDocumentLineInput[] lines) => RefusalAsync((documents, context) => documents.CreateAsync(context, Order, "CREATE", header, lines, null, Ct));
        ModuleDocumentLineInput line = Lines[0];

        Assert.Equal((400, "company_unknown"), await Create(Header with { CompanyId = Guid.NewGuid() }, line));
        Assert.Equal((400, "warehouse_unknown"), await Create(Header with { WarehouseId = Guid.NewGuid() }, line));
        Assert.Equal((400, "line_item_unknown"), await Create(Header, line with { ItemId = Guid.NewGuid() }));
        Assert.Equal((400, "line_number_duplicate"), await Create(Header, line, line));
        Assert.Equal((400, "line_quantity_zero"), await Create(Header, line with { Quantity = 0m }));
        Assert.Equal((422, Quantity.PrecisionCode), await Create(Header, line with { Quantity = 0.5m }));
        Assert.Equal((400, "external_reference_too_long"), await Create(Header with { ExternalReference = new string('x', 1000) }, line));
    }

    [Fact]
    public async Task RR_54_P31_6_a_modules_draft_holds_no_more_lines_than_the_setting_allows_on_create_and_on_replace()
    {
        IReadOnlyList<ModuleDocumentLineInput> many = [.. Enumerable.Range(1, 1500).Select(number => Lines[0] with { LineNumber = number })];

        Assert.Equal((400, "line_limit_exceeded"), await RefusalAsync((documents, context) => documents.CreateAsync(context, Order, "CREATE", Header, many, null, Ct)));
        Assert.Equal((400, "line_limit_exceeded"), await RefusalAsync((documents, context) => documents.ReplaceDraftAsync(context, Order, _own.Id, 1, Header, many, null, Ct)));
    }

    /// <summary>The command answers 500 for an InvalidOperationException with this text, and leaves every row as it was.</summary>
    private async Task AssertDefectAsync(string message, Func<IModuleDocuments, ICommandContext, Task> calls)
    {
        string before = await _data.RowsAsync();
        CommandReply reply = await RunAsync(async (documents, context) =>
        {
            await calls(documents, context);
            return await documents.FindAsync(context.UnitOfWork, Order, _own.Id, Ct) ?? throw new InvalidOperationException("The test's own order is gone.");
        });

        Assert.True(reply.Status == 500, $"{message}: {reply.Status} {reply.Body}");
        Assert.Contains(message, Assert.IsType<InvalidOperationException>(_script.Thrown).Message, StringComparison.Ordinal);
        Assert.Equal(before, await _data.RowsAsync());
    }

    private async Task<(int Status, string? Code)> RefusalAsync(Func<IModuleDocuments, ICommandContext, Task<Result<ModuleDocument>>> call)
    {
        string before = await _data.RowsAsync();
        CommandReply reply = await RunAsync(call);
        Assert.Equal(before, await _data.RowsAsync());
        return (reply.Status, reply.Code);
    }

    private Task<CommandReply> RunAsync(Func<IModuleDocuments, ICommandContext, Task<Result<ModuleDocument>>> script)
    {
        _script.Thrown = null;
        _script.Run = script;
        return _data.OrderCommandAsync(_own, "release");
    }

    private static void Succeeded(Result<ModuleDocument> result) => Assert.True(result.IsSuccess, string.Join(" ", result.Errors.Select(error => error.Message)));

    /// <summary>Stands in for the handler of FIXTURE_ORDER.RELEASE.</summary>
    private sealed class ScriptedRelease : ICommandHandler<ReleaseOrder, FixtureDocument>
    {
        private IModuleDocuments _documents = null!;

        public Func<IModuleDocuments, ICommandContext, Task<Result<ModuleDocument>>> Run { get; set; } = null!;

        public Exception? Thrown { get; set; }

        public ScriptedRelease With(IModuleDocuments documents)
        {
            _documents = documents;
            return this;
        }

        public async Task<Result<FixtureDocument>> HandleAsync(ReleaseOrder command, ICommandContext context, CancellationToken cancellationToken)
        {
            try
            {
                Result<ModuleDocument> result = await Run(_documents, context);
                return result.IsFailure
                    ? Result<FixtureDocument>.Failure(result.Errors)
                    : new FixtureDocument(result.Value.Id, result.Value.DocumentNumber, result.Value.Status, result.Value.Version, []);
            }
            catch (Exception exception)
            {
                Thrown = exception;
                throw;
            }
        }
    }
}
