using System.Text.Json.Nodes;
using Themis.Integration.Tests.MasterData;
using Themis.Integration.Tests.Organisation;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Primitives;

namespace Themis.Integration.Tests.Documents;

/// <summary>
/// The transition of a module's document that stores what it derived, in the order of its locks (milestone 3 step 5, release 5-1; P35-2, P35-3, S5-4,
/// S5-7, D-90), on the type PROBE_PURCHASE.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class PurchaseTransitionContractTests : PurchaseDocumentTestBase, IClassFixture<ModuleDocumentsDatabase>
{
    public PurchaseTransitionContractTests(ModuleDocumentsDatabase db)
        : base(db)
    {
    }

    [Fact]
    public async Task S5_4_S5_7_a_transition_stores_the_status_and_all_it_derived_in_one_version_and_no_personal_value_in_the_document_or_its_event()
    {
        ModuleDocument draft = await Data.DraftAsync(Data.Line(1), Data.Line(2, 5m));

        ModuleDocument released = await Data.ReleasedAsync(draft);

        Assert.Equal(("Released", 2L, "Released for test", "11.25"), (released.Status.ToString(), released.Version, released.Reason, released.ExchangeRate.ToString()));
        Assert.Equal([(1, 30.5m, 3m, 2L), (2, 30.5m, 5m, 2L)], released.Lines.Select(line => (line.LineNumber, line.LineNetAmount ?? 0m, line.OpenQuantityBase ?? 0m, line.Version)));
        Assert.All(new[] { released.PartyAddress, released.BillTo, released.ShipTo }, snapshot =>
        {
            Assert.Equal((Data.Address, "SE"), (snapshot!.AddressId, snapshot.CountryCode.Value));
            Assert.Equal(DocumentSnapshots.AddressFields.Order(StringComparer.Ordinal), snapshot.Values.Keys.Order(StringComparer.Ordinal));
        });
        // Three snapshots of seven fields, each value a row of its own under the document's id.
        Assert.Equal(21, released.PartyAddress!.Values.Values.Concat(released.BillTo!.Values.Values).Concat(released.ShipTo!.Values.Values).Distinct().Count());
        Assert.Equal(
            [("attention", "Goods in"), ("city", "Stockholm"), ("line1", "Lagergatan 7"), ("line2", "Port 3"), ("partyName", "Probe Supplier"), ("postalCode", "75320"), ("region", "Uppland")],
            (await ValuesAsync(released.Id, released.BillTo.Values)).OrderBy(value => value.Key, StringComparer.Ordinal).Select(value => (value.Key, Plain(value.Value))));

        // One audit event of the document with a reference for every value; one outbox event without the classified fields.
        JsonObject audit = await Data.AuditAsync(released.Id);
        Assert.Equal(("Draft", "Released"), (audit["status"]!["before"]!.GetValue<string>(), audit["status"]!["after"]!.GetValue<string>()));
        Assert.NotNull(audit["billTo.line1"]!["after"]!["ref"]);
        Assert.Equal(Data.Address.ToString(), audit["billTo.addressId"]!["after"]!.GetValue<string>());
        JsonObject changes = (await Data.EventAsync(released.Id))["changes"]!.AsObject();
        Assert.Equal(("SE", "Released for test"), (changes["billTo.countryCode"]!["after"]!.GetValue<string>(), changes["reason"]!["after"]!.GetValue<string>()));
        Assert.DoesNotContain(changes, change => DocumentSnapshots.ClassifiedFields.Contains(change.Key));
        Assert.Equal(1L, await Host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE aggregate_id = @id AND event_type = 'PROBE_PURCHASE_RELEASED'", Ct, ("id", released.Id)));
        Assert.Equal(0L, await Host.ScalarAsync($"SELECT count(*) FROM kernel.document d WHERE d::text LIKE '%{TestPersonalData.Sentinel}%'", Ct));
        Assert.Equal(0L, await Host.ScalarAsync($"SELECT count(*) FROM kernel.outbox_event e WHERE e::text LIKE '%{TestPersonalData.Sentinel}%'", Ct));
    }

    [Fact]
    public async Task R_API_02_S5_4_a_stale_version_a_wrong_status_and_an_amount_too_large_write_nothing_of_what_was_derived()
    {
        ModuleDocument draft = await Data.DraftAsync(Data.Line());

        Assert.Equal("412 R-API-02 version_stale", await TransitionRefusalAsync(draft, "RELEASE", 7, Data.Derived(draft)));
        Assert.Equal("422 R-DOC-01 transition_not_allowed", await TransitionRefusalAsync(draft, "CANCEL", 1, Data.Derived(draft)));
        Assert.Equal("400 value_out_of_range", await TransitionRefusalAsync(draft, "RELEASE", 1, new ModuleDocumentDerived(Reason: "x", Lines: [new(draft.Lines[0].Id, LineNetAmount: 10000000000000000m)])));
    }

    [Fact]
    public async Task S5_4_an_address_of_another_party_a_line_of_another_document_and_a_value_finer_than_its_column_are_defects_that_throw()
    {
        ModuleDocument draft = await Data.DraftAsync(Data.Line());
        ModuleDocument other = await Data.DraftAsync(Data.Line());
        (Guid party, _) = await Data.SupplierAsync();
        Guid line = draft.Lines[0].Id;

        await DefectAsync("is not an address of party", new ModuleDocumentDerived(BillTo: new DocumentAddressSource(party, Data.Address)));
        await DefectAsync("does not exist", new ModuleDocumentDerived(ShipTo: new DocumentAddressSource(Guid.NewGuid(), Data.Address)));
        await DefectAsync("is not a line of", new ModuleDocumentDerived(Lines: [new(other.Lines[0].Id, 1m)]));
        await DefectAsync("is named twice", new ModuleDocumentDerived(Lines: [new(line, 1m), new(line, 2m)]));
        await DefectAsync("a line net amount has at most", new ModuleDocumentDerived(Lines: [new(line, 1.00001m)]));
        await DefectAsync("an open quantity is not negative", new ModuleDocumentDerived(Lines: [new(line, OpenQuantityBase: -1m)]));
        await DefectAsync("an open quantity is not negative", new ModuleDocumentDerived(Lines: [new(line, OpenQuantityBase: 0.5m)]));

        await DefectAsync("the exchange rate of a document is above 0", new ModuleDocumentDerived(ExchangeRate: Rate.From(0m)));
        await DefectAsync("the exchange rate of a document is above 0", new ModuleDocumentDerived(ExchangeRate: Rate.From(-1m)));

        Task DefectAsync(string message, ModuleDocumentDerived derived) =>
            Data.AssertDefectAsync(message, (documents, context) => documents.TransitionAsync(context, Type, draft.Id, "RELEASE", 1, derived, null, Ct));
    }

    [Fact]
    public async Task S5_4_a_changed_line_of_a_reopened_document_loses_what_the_release_derived_and_an_unchanged_one_keeps_it()
    {
        ModuleDocument released = await Data.ReleasedAsync(await Data.DraftAsync(Data.Line(1), Data.Line(2), Data.Line(3)));
        await Data.SucceedAsync((documents, context) => documents.TransitionAsync(context, Type, released.Id, "REOPEN", 2, null, Ct));

        ModuleDocument replaced = await Data.SucceedAsync((documents, context) => documents.ReplaceDraftAsync(context, Type, released.Id, 3, Data.OfSupplier, [Data.Line(1, price: "11"), Data.Line(2)], null, Ct));

        Assert.Equal([(1, null, null), (2, 30.5m, 3m)], replaced.Lines.Select(line => (line.LineNumber, line.LineNetAmount, line.OpenQuantityBase)));
        // The cancelled line has no open quantity left either.
        Assert.Equal("Cancelled ", await Host.ScalarAsync("SELECT line_status || ' ' || coalesce(line_net_amount::text, '') || coalesce(open_quantity_base::text, '') FROM kernel.document_line WHERE id = @id", Ct, ("id", released.Lines[2].Id)));
        // What the header got from the release stays until a later release replaces it.
        Assert.Equal(("Released for test", "11.25"), (replaced.Reason, replaced.ExchangeRate.ToString()));
    }

    [Fact]
    public async Task R_AUD_01_S5_7_releasing_again_to_the_same_address_makes_new_value_rows_and_no_audit_change_of_the_address()
    {
        ModuleDocument first = await Data.ReleasedAsync(await Data.DraftAsync(Data.Line()));
        ModuleDocument reopened = await Data.SucceedAsync((documents, context) => documents.TransitionAsync(context, Type, first.Id, "REOPEN", 2, null, Ct));
        Assert.Equal(first.BillTo!.Values, reopened.BillTo!.Values);

        ModuleDocument second = await Data.ReleasedAsync(reopened);

        Assert.Empty(first.BillTo.Values.Values.Intersect(second.BillTo!.Values.Values));
        Assert.DoesNotContain(await Data.AuditAsync(first.Id), change => change.Key.StartsWith("billTo.", StringComparison.Ordinal));
        // The rows of the first release stay under the document's id, where an erasure finds them.
        Assert.Equal((long)first.BillTo.Values.Count, await Host.ScalarAsync("SELECT count(*) FROM kernel.personal_data_value WHERE id = ANY(@ids) AND entity_type = 'Document' AND entity_id = @id", Ct, ("ids", first.BillTo.Values.Values.ToArray()), ("id", first.Id)));
    }

    /// <summary>S5-8: with the whole set named, a snapshot the transition leaves out is emptied, and the audit trail says so; without that, it stays as before.</summary>
    [Fact]
    public async Task S5_8_R_AUD_01_a_transition_that_names_all_snapshots_empties_the_ones_it_leaves_out_and_one_that_does_not_keeps_them()
    {
        ModuleDocument first = await Data.ReleasedAsync(await Data.DraftAsync(Data.Line()));
        await Data.SucceedAsync((documents, context) => documents.TransitionAsync(context, Type, first.Id, "REOPEN", 2, null, Ct));
        DocumentAddressSource source = new(Data.Party, Data.Address);
        ModuleDocument kept = await Data.SucceedAsync((documents, context) => documents.TransitionAsync(context, Type, first.Id, "RELEASE", 3, new ModuleDocumentDerived(PartyAddress: source), null, Ct));
        Assert.Equal(first.BillTo!.Values, kept.BillTo!.Values);
        Assert.Equal(first.ShipTo!.Values, kept.ShipTo!.Values);
        await Data.SucceedAsync((documents, context) => documents.TransitionAsync(context, Type, first.Id, "REOPEN", 4, null, Ct));

        ModuleDocument emptied = await Data.SucceedAsync((documents, context) => documents.TransitionAsync(context, Type, first.Id, "RELEASE", 5, new ModuleDocumentDerived(PartyAddress: source, BillTo: source, AllSnapshots: true), null, Ct));

        Assert.Equal((true, true, false), (emptied.PartyAddress is not null, emptied.BillTo is not null, emptied.ShipTo is not null));
        Assert.Equal(1L, await Host.ScalarAsync("SELECT count(*) FROM kernel.document WHERE id = @id AND ship_to_snapshot IS NULL AND bill_to_snapshot IS NOT NULL", Ct, ("id", first.Id)));
        JsonObject audit = await Data.AuditAsync(first.Id);
        Assert.Equal((Data.Address.ToString(), true), (audit["shipTo.addressId"]!["before"]!.GetValue<string>(), audit["shipTo.addressId"]!["after"] is null));
        Assert.True(audit["shipTo.line1"]!["before"]!["ref"] is not null && audit["shipTo.line1"]!["after"] is null);
        Assert.DoesNotContain(audit, change => change.Key.StartsWith("billTo.", StringComparison.Ordinal));
    }

    /// <summary>R-INV-02: the item went from kilograms to pieces while the line of 1.5 kg was a draft. Another value that is too fine stays a defect (the test above).</summary>
    [Fact]
    public async Task R_INV_02_S5_10_an_open_quantity_that_is_the_line_s_own_base_quantity_and_too_fine_for_the_new_base_unit_is_refused()
    {
        LifecycleTestData lifecycle = new(Host, Ct);
        Assert.Equal(200, (await lifecycle.UpdateItemAsync(Data.Item, 1, ModuleDocumentTestData.NewKey(), baseUnit: "KGM")).Status);
        ModuleDocument draft = await Data.DraftAsync(Data.Line(quantity: 1.5m));
        Assert.Equal(200, (await lifecycle.UpdateItemAsync(Data.Item, 2, ModuleDocumentTestData.NewKey(), baseUnit: "H87")).Status);
        // With this unit the line is one of the new base unit's, whose decimals then bind the open quantity.
        await lifecycle.ItemUnitAsync(Data.Item, "KGM", ModuleDocumentTestData.NewKey(), "1");

        Assert.Equal("422 R-INV-02 quantity_precision", await TransitionRefusalAsync(draft, "RELEASE", 1, new ModuleDocumentDerived(Lines: [new(draft.Lines[0].Id, 30m, 1.5m)])));
    }

    [Fact]
    public async Task R_MD_03_S5_7_an_anonymised_party_and_address_leave_no_value_in_the_snapshot_and_not_their_placeholder_texts()
    {
        (Guid party, Guid role) = await Data.SupplierAsync(partyType: "Person");
        Guid address = await Data.AddressAsync(party);
        ModuleDocument draft = await Data.SucceedAsync((documents, context) => documents.CreateAsync(context, Type, "CREATE", PurchaseProbeData.Header with { PartyRoleId = role }, [Data.Line()], null, Ct));
        // PARTY_ROLE.DEACTIVATE is refused while a draft names the role (open_documents, release 5-4), and PARTY.DEACTIVATE after it, so the two rows become Inactive by a
        // statement that changes what those commands change, status and version. What the test is about, the erasure and the kernel's read after it, runs as built.
        await Host.ScalarAsync("UPDATE kernel.party_role SET status = 'Inactive', version = version + 1 WHERE id = @id", Ct, ("id", role));
        await Host.ScalarAsync("UPDATE kernel.party SET status = 'Inactive', version = version + 1 WHERE id = @id", Ct, ("id", party));
        CommandReply reply = await PartyBodies.CommandAsync(Host, party, "anonymise", 2, ModuleDocumentTestData.NewKey(), Ct);
        Assert.True(reply.Status == 200, reply.Body);

        ModuleDocument released = await Data.SucceedAsync((documents, context) => documents.TransitionAsync(context, Type, draft.Id, "RELEASE", 1, new ModuleDocumentDerived(PartyAddress: new DocumentAddressSource(party, address)), null, Ct));

        Assert.Equal((address, "SE", 0), (released.PartyAddress!.AddressId, released.PartyAddress.CountryCode.Value, released.PartyAddress.Values.Count));
        Assert.Equal(0L, await Host.ScalarAsync("SELECT count(*) FROM kernel.personal_data_value WHERE entity_type = 'Document' AND entity_id = @id", Ct, ("id", released.Id)));
    }

    public static TheoryData<string> Orders => [.. OutOfOrderCalls.Keys];

    /// <summary>The calls before the last one are in order and the last is not (the places of the release 1-3 calls are in ModuleDocumentContractTests).</summary>
    private static Dictionary<string, Func<PurchaseTransitionContractTests, ModuleDocument, IModuleDocuments, ICommandContext, Task>> OutOfOrderCalls { get; } = new(StringComparer.Ordinal)
    {
        ["the own document after the company"] = async (t, own, documents, context) =>
        {
            Succeeded(await documents.LockCompanyAsync(context, LifecycleTestData.Se01, Ct));
            await documents.LockOwnAsync(context, Type, own.Id, 1, Ct);
        },
        ["a transition of an own document not locked before the company"] = async (t, own, documents, context) =>
        {
            Succeeded(await documents.LockCompanyAsync(context, LifecycleTestData.Se01, Ct));
            await documents.TransitionAsync(context, Type, own.Id, "RELEASE", 1, null, Ct);
        },
        ["a source after the company"] = async (t, own, documents, context) =>
        {
            Succeeded(await documents.LockCompanyAsync(context, LifecycleTestData.Se01, Ct));
            await documents.LockSourceAsync(context, Type, own.Id, [], Ct);
        },
        ["the company after the item units"] = async (t, own, documents, context) =>
        {
            await documents.LockItemUnitsAsync(context, [], Ct);
            await documents.LockCompanyAsync(context, LifecycleTestData.Se01, Ct);
        },
        ["the company twice"] = async (t, own, documents, context) =>
        {
            Succeeded(await documents.LockCompanyAsync(context, LifecycleTestData.Se01, Ct));
            await documents.LockCompanyAsync(context, LifecycleTestData.Se01, Ct);
        },
        ["the party role without the company"] = async (t, own, documents, context) =>
        {
            Succeeded(await documents.LockOwnAsync(context, Type, own.Id, 1, Ct));
            await documents.LockPartyRoleAsync(context, Type, t.Data.Role, Ct);
        },
        ["the party role after the item units"] = async (t, own, documents, context) =>
        {
            Succeeded(await documents.LockCompanyAsync(context, LifecycleTestData.Se01, Ct));
            await documents.LockItemUnitsAsync(context, [], Ct);
            await documents.LockPartyRoleAsync(context, Type, t.Data.Role, Ct);
        },
        ["the item units after a created document"] = async (t, own, documents, context) =>
        {
            Succeeded(await documents.CreateAsync(context, Type, "CREATE", t.Data.OfSupplier, [t.Data.Line()], null, Ct));
            await documents.LockItemUnitsAsync(context, [], Ct);
        },
        ["the own document changed after a created one"] = async (t, own, documents, context) =>
        {
            Succeeded(await documents.LockOwnAsync(context, Type, own.Id, 1, Ct));
            Succeeded(await documents.CreateAsync(context, Type, "CREATE", t.Data.OfSupplier, [t.Data.Line()], null, Ct));
            await documents.TransitionAsync(context, Type, own.Id, "RELEASE", 1, null, Ct);
        },
    };

    [Theory]
    [MemberData(nameof(Orders))]
    public async Task R_LED_08_P35_2_a_call_out_of_the_lock_order_throws_and_nothing_is_kept(string calls)
    {
        ModuleDocument own = await Data.DraftAsync(Data.Line());

        await Data.AssertDefectAsync("R-LED-08: a command locks ", (documents, context) => OutOfOrderCalls[calls](this, own, documents, context));
    }

    [Fact]
    public async Task R_LED_08_P35_2_a_document_created_after_the_company_and_the_role_were_locked_has_both()
    {
        Guid second = await Data.SecondCompanyAsync();
        (_, Guid other) = await Data.SupplierAsync();

        await Data.AssertDefectAsync("it names others", async (documents, context) =>
        {
            Succeeded(await documents.LockCompanyAsync(context, LifecycleTestData.Se01, Ct));
            await documents.CreateAsync(context, Type, "CREATE", Data.OfSupplier with { CompanyId = second }, [Data.Line()], null, Ct);
        });
        await Data.AssertDefectAsync("it names others", async (documents, context) =>
        {
            Succeeded(await documents.LockCompanyAsync(context, LifecycleTestData.Se01, Ct));
            Succeeded(await documents.LockPartyRoleAsync(context, Type, other, Ct));
            await documents.CreateAsync(context, Type, "CREATE", Data.OfSupplier, [Data.Line()], null, Ct);
        });
    }

    [Fact]
    public async Task S5_4_a_lock_answers_what_is_stored_or_refuses_what_is_not_there()
    {
        Guid unit = await Data.UnitAsync("BX", "100");
        ModuleDocument draft = await Data.DraftAsync(Data.Line());

        Assert.Equal("404 document_not_found", await Data.RefusalAsync((documents, context) => documents.LockOwnAsync(context, Type, Guid.NewGuid(), 1, Ct)));
        Assert.Equal("412 R-API-02 version_stale", await Data.RefusalAsync((documents, context) => documents.LockOwnAsync(context, Type, draft.Id, 2, Ct)));
        Assert.Equal("400 company_unknown", await Data.RefusalAsync((documents, context) => documents.LockCompanyAsync(context, Guid.NewGuid(), Ct)));
        Assert.Equal("400 party_role_unknown", await Data.RefusalAsync(async (documents, context) =>
        {
            Succeeded(await documents.LockCompanyAsync(context, LifecycleTestData.Se01, Ct));
            return await documents.LockPartyRoleAsync(context, Type, Guid.NewGuid(), Ct);
        }));
        PartyRoleView role = await Data.SucceedAsync(async (documents, context) =>
        {
            Assert.Equal(CompanyStatus.Active, Succeeded(await documents.LockCompanyAsync(context, LifecycleTestData.Se01, Ct)).Status);
            return await documents.LockPartyRoleAsync(context, Type, Data.Role, Ct);
        });
        Assert.Equal((Data.Role, Data.Party, MasterDataStatus.Active), (role.Id, role.PartyId, role.Status));
        await Data.RunAsync(async (documents, context) =>
        {
            Assert.Equal([(unit, 100m)], (await documents.LockItemUnitsAsync(context, [unit, Guid.NewGuid()], Ct)).Select(locked => (locked.Id, locked.FactorToBase.Value)));
            return [];
        });
        Assert.Null(Data.Thrown);
    }

    private async Task<Dictionary<string, string>> ValuesAsync(Guid document, IReadOnlyDictionary<string, Guid> fields)
    {
        await using IKernelUnitOfWork unitOfWork = await Data.OpenAsync();
        IReadOnlyDictionary<Guid, PersonalDataResolution> values = await Data.Documents.ReadValuesAsync(unitOfWork, document, [.. fields.Values], Ct);
        return fields.ToDictionary(field => field.Key, field => values[field.Value].Value!, StringComparer.Ordinal);
    }

    private static string Plain(string value)
    {
        Assert.Contains(TestPersonalData.Sentinel, value, StringComparison.Ordinal);
        return value.StartsWith(PurchaseProbeData.PartyName, StringComparison.Ordinal) ? "Probe Supplier" : value.Replace(TestPersonalData.Sentinel, string.Empty, StringComparison.Ordinal).Trim();
    }

    private Task<string> TransitionRefusalAsync(ModuleDocument document, string verb, long version, ModuleDocumentDerived derived) =>
        Data.RefusalAsync((documents, context) => documents.TransitionAsync(context, Type, document.Id, verb, version, derived, null, Ct));
}
