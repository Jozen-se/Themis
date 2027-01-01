using System.Text.Json.Nodes;
using Npgsql;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Security;

namespace Themis.Integration.Tests.Documents;

/// <summary>
/// The value store for the personal data of a module's documents, and the registration of a module's classified audit fields (milestone 3 step 5, release
/// 5-1; P35-3, S5-7, C-18, D-66, D-73, D-90). The extension row is the made up entity type ProbePurchase (<see cref="ModuleDocumentsDatabase.ModuleFields"/>).
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class DocumentValueStoreTests : PurchaseDocumentTestBase, IClassFixture<ModuleDocumentsDatabase>
{
    private const string Entity = ModuleDocumentsDatabase.ProbeEntity;
    private static readonly string Place = TestPersonalData.Name("Kim's garage");

    private readonly PostgresFixture _server;

    public DocumentValueStoreTests(ModuleDocumentsDatabase db, PostgresFixture server)
        : base(db)
    {
        _server = server;
    }

    [Fact]
    public async Task S5_7_D_73_a_module_s_value_is_a_row_under_the_document_s_id_and_reads_back_as_the_value_or_as_erased()
    {
        ModuleDocument document = await Data.DraftAsync(Data.Line());
        ModuleDocument other = await Data.DraftAsync(Data.Line());

        IReadOnlyDictionary<string, Guid> stored = await StoreAsync(document, new Dictionary<string, string?>(StringComparer.Ordinal) { ["incotermPlace"] = Place, ["deliveryNote"] = null });

        // No row for a value that is null.
        Guid row = Assert.Single(stored, field => field.Key == "incotermPlace").Value;
        Assert.Single(stored);
        Assert.Equal($"{Entity} {document.Id} incotermPlace {Place}", await Host.ScalarAsync("SELECT entity_type || ' ' || entity_id || ' ' || field || ' ' || value FROM kernel.personal_data_value WHERE id = @id", Ct, ("id", row)));

        // The reader passes no principal: that the caller may read the document is the caller's own check (the limit the contract states).
        Assert.Equal(new PersonalDataResolution(PersonalDataState.Value, Place), (await ReadAsync(document.Id, row))[row]);
        // Only values of the document asked for: the same id under another document, or one that is nowhere, is left out.
        Assert.Empty(await ReadAsync(other.Id, row));
        Assert.Empty(await ReadAsync(document.Id, Guid.NewGuid()));

        // D-79: a document of SE01 has no values for a query in SE02, as it has no row there.
        await using (IKernelUnitOfWork elsewhere = await Data.OpenAsync(await Data.SecondCompanyAsync()))
        {
            Assert.Empty(await Data.Documents.ReadValuesAsync(elsewhere, document.Id, [row], Ct));
        }

        await Host.ScalarAsync("UPDATE kernel.personal_data_value SET value = NULL, erased_at = now() WHERE id = @id", Ct, ("id", row));
        Assert.Equal(new PersonalDataResolution(PersonalDataState.Erased, null), (await ReadAsync(document.Id, row))[row]);
    }

    /// <summary>The audit trail's rows have the same document, entity type and field names as the store's, and a permission of their own.</summary>
    [Fact]
    public async Task D_66_S5_7_a_reference_of_the_document_s_audit_events_reads_back_as_nothing_before_and_after_value_alike()
    {
        ModuleDocument first = await Data.ReleasedAsync(await Data.DraftAsync(Data.Line()));
        await Data.SucceedAsync((documents, context) => documents.TransitionAsync(context, Type, first.Id, "REOPEN", 2, null, Ct));
        await Host.ScalarAsync("UPDATE kernel.address SET line1 = @line WHERE id = @id", Ct, ("id", Data.Address), ("line", TestPersonalData.Name("Nygatan 1")));
        ModuleDocument second = await Data.SucceedAsync((documents, context) => documents.TransitionAsync(context, Type, first.Id, "RELEASE", 3, new ModuleDocumentDerived(BillTo: new DocumentAddressSource(Data.Party, Data.Address)), null, Ct));

        Guid[] before = await ReferencesAsync("before"), after = await ReferencesAsync("after");
        Assert.Single(before);
        Assert.Equal(22, after.Length);
        Assert.Empty(await ReadAsync(first.Id, [.. before, .. after]));

        // The store's own row beside them answers.
        Assert.Equal(TestPersonalData.Name("Nygatan 1"), (await ReadAsync(first.Id, [.. after, second.BillTo!.Values["line1"]])).Single().Value.Value);

        async Task<Guid[]> ReferencesAsync(string side) => (Guid[])(await Host.ScalarAsync(
            "SELECT coalesce(array_agg((f.value -> @side ->> 'ref')::uuid), '{}') FROM kernel.audit_event e CROSS JOIN LATERAL jsonb_each(e.changes) f WHERE e.entity_id = @id AND f.value -> @side ->> 'ref' IS NOT NULL", Ct, ("side", side), ("id", first.Id)))!;
    }

    [Fact]
    public async Task S5_7_a_document_that_is_not_the_command_s_an_entity_type_or_field_not_registered_and_one_of_another_type_are_defects_that_throw()
    {
        ModuleDocument document = await Data.DraftAsync(Data.Line());
        ModuleDocument notHeld = await Data.DraftAsync(Data.Line());
        Dictionary<string, string?> place = new(StringComparer.Ordinal) { ["incotermPlace"] = Place };

        await DefectAsync("is not one this transaction created or locked as its own", Type, notHeld.Id, Entity, place);
        await DefectAsync("is not registered as classified", Type, document.Id, "ProbeReceipt", place);
        await DefectAsync("is not registered as classified", Type, document.Id, Entity, new Dictionary<string, string?>(StringComparer.Ordinal) { ["incoterm"] = Place });
        // The kernel's own entity type is not a module's to write, and the entity type belongs to one document type.
        await DefectAsync("is not registered as classified", Type, document.Id, "Document", new Dictionary<string, string?>(StringComparer.Ordinal) { ["billTo.line1"] = Place });
        await DefectAsync("is not registered as classified", "PROBE_POSTING", document.Id, Entity, place);

        Task DefectAsync(string message, string type, Guid id, string entity, IReadOnlyDictionary<string, string?> values) => Data.AssertDefectAsync(message, async (documents, context) =>
        {
            Succeeded(await documents.LockOwnAsync(context, Type, document.Id, 1, Ct));
            await documents.StoreValuesAsync(context, type, id, entity, values, Ct);
        });
    }

    [Fact]
    public async Task D_66_S5_7_a_classified_field_of_the_module_never_reaches_the_outbox_event()
    {
        Dictionary<string, FieldChange> plain = new(StringComparer.Ordinal) { ["incotermPlace"] = new FieldChange(null, Place) };
        ModuleDocument draft = await Data.DraftAsync(Data.Line());

        await Data.AssertDefectAsync("incotermPlace of PROBE_PURCHASE holds personal data", (documents, context) => documents.CreateAsync(context, Type, "CREATE", Data.OfSupplier, [Data.Line()], plain, Ct));
        await Data.AssertDefectAsync("incotermPlace of PROBE_PURCHASE holds personal data", (documents, context) => documents.ReplaceDraftAsync(context, Type, draft.Id, 1, Data.OfSupplier, [Data.Line(quantity: 2m)], plain, Ct));
        await Data.AssertDefectAsync("incotermPlace of PROBE_PURCHASE holds personal data", (documents, context) => documents.TransitionAsync(context, Type, draft.Id, "RELEASE", 1, plain, Ct));

        // Nor one of the document's own classified fields under the module's changes.
        await Data.AssertDefectAsync("billTo.line1 of PROBE_PURCHASE holds personal data", (documents, context) => documents.TransitionAsync(context, Type, draft.Id, "RELEASE", 1, new Dictionary<string, FieldChange>(StringComparer.Ordinal) { ["billTo.line1"] = new FieldChange(null, Place) }, Ct));

        // A field the module did not classify goes out, as before.
        await Data.SucceedAsync((documents, context) => documents.TransitionAsync(context, Type, draft.Id, "RELEASE", 1, new Dictionary<string, FieldChange>(StringComparer.Ordinal) { ["incoterm"] = new FieldChange(null, "DAP") }, Ct));
        Assert.Equal("DAP", (await Data.EventAsync(draft.Id))["changes"]!["incoterm"]!["after"]!.GetValue<string>());
    }

    [Fact]
    public async Task D_66_C_18_S5_7_the_audit_event_of_a_module_s_row_holds_a_reference_for_each_field_the_module_registered()
    {
        Guid entity = Guid.NewGuid();
        CommandReply reply = await Data.RunAsync((_, context) =>
        {
            context.Audit.Record(Entity, entity, new Dictionary<string, FieldChange>(StringComparer.Ordinal) { ["incotermPlace"] = new FieldChange(null, Place), ["incoterm"] = new FieldChange(null, "DAP") });
            return Task.FromResult<IReadOnlyList<Themis.Kernel.Primitives.Error>>([]);
        });
        Assert.True(reply.Status == 200, reply.Body);

        JsonObject audit = await Data.AuditAsync(entity, Entity);

        Assert.Equal("DAP", audit["incoterm"]!["after"]!.GetValue<string>());
        Assert.Equal(Place, await Host.ScalarAsync("SELECT value FROM kernel.personal_data_value WHERE id = @id", Ct, ("id", Guid.Parse(audit["incotermPlace"]!["after"]!["ref"]!.GetValue<string>()))));
    }

    [Fact]
    public async Task P8_17_C_18_S5_7_the_migrator_refuses_a_plain_value_in_a_field_a_module_registered_with_exit_code_10()
    {
        string database = await _server.CreateSeededDatabaseAsync(Ct);
        try
        {
            string migrator = new NpgsqlConnectionStringBuilder(database) { Username = "themis_migrator", Password = PostgresFixture.TestRolePassword }.ConnectionString;
            await ModuleDocumentsDatabase.ExecuteAsync(migrator,
                "INSERT INTO kernel.audit_event (id, command_id, occurred_at, user_id, command_name, entity_type, entity_id, changes) " +
                $"VALUES (gen_random_uuid(), gen_random_uuid(), now(), '{WellKnownUsers.System.Value}', 'P35_3.PLANT', '{Entity}', gen_random_uuid(), '{{\"deliveryNote\": {{\"before\": null, \"after\": \"Plain {TestPersonalData.Sentinel}\"}}}}')", Ct);

            // Not registered, the migrator cannot know the field; registered, it refuses the database.
            Assert.Equal(0, await Themis.Migrator.Program.RunAsync(["--connection", migrator], PostgresFixture.MigratorEnvironment));
            TextWriter original = Console.Error;
            using StringWriter captured = new();
            Console.SetError(captured);
            int exitCode;
            try
            {
                exitCode = await Themis.Migrator.Program.RunAsync(["--connection", migrator], PostgresFixture.MigratorEnvironment, ModuleDocumentsDatabase.ModuleFields);
            }
            finally
            {
                Console.SetError(original);
            }

            Assert.Equal(10, exitCode);
            Assert.Contains("P8-17", captured.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            await _server.DropDatabaseAsync(database, CancellationToken.None);
        }
    }

    private Task<IReadOnlyDictionary<string, Guid>> StoreAsync(ModuleDocument document, IReadOnlyDictionary<string, string?> values) => Data.SucceedAsync(async (documents, context) =>
    {
        Succeeded(await documents.LockOwnAsync(context, Type, document.Id, document.Version, Ct));
        return Themis.Kernel.Primitives.Result<IReadOnlyDictionary<string, Guid>>.Success(await documents.StoreValuesAsync(context, Type, document.Id, Entity, values, Ct));
    });

    private async Task<IReadOnlyDictionary<Guid, PersonalDataResolution>> ReadAsync(Guid document, params Guid[] ids)
    {
        await using IKernelUnitOfWork unitOfWork = await Data.OpenAsync();
        return await Data.Documents.ReadValuesAsync(unitOfWork, document, ids, Ct);
    }
}
