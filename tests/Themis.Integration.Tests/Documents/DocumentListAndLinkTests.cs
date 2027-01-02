using System.Text.Json.Nodes;
using Npgsql;
using Themis.Integration.Tests.MasterData;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Primitives;

namespace Themis.Integration.Tests.Documents;

/// <summary>The list and the line links of the document contract (milestone 3 step 5, release 5-1; P35-2, S5-4, D-90), on the type PROBE_PURCHASE.</summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class DocumentListAndLinkTests : PurchaseDocumentTestBase, IClassFixture<ModuleDocumentsDatabase>
{
    private static readonly DocumentStatusCode[] Released = [DocumentStatusCode.From("Released")];

    public DocumentListAndLinkTests(ModuleDocumentsDatabase db)
        : base(db)
    {
    }

    [Fact]
    public async Task S5_4_D_79_pages_of_a_list_hold_every_document_of_the_type_and_company_once_in_id_order()
    {
        List<Guid> expected = [];
        for (int count = 0; count < 5; count++)
        {
            expected.Add((await Data.DraftAsync(Data.Line())).Id);
        }

        // Not in the list: a document of another type, and one of another company.
        await Data.Orders.OrderAsync(Data.Item, "1");
        Guid second = await Data.SecondCompanyAsync();
        Guid elsewhere = await CopyAsync(expected[0], second);

        List<Guid> seen = [];
        List<int> sizes = [];
        for (Guid? after = null; sizes.Count == 0 || after is not null;)
        {
            ModuleDocumentPage page = await ListAsync(LifecycleTestData.Se01, after: after, limit: 2);
            seen.AddRange(page.Items.Select(item => item.Id));
            sizes.Add(page.Items.Count);
            after = page.Next;
        }

        Assert.Equal(expected.Order(PostgresUuidOrder), seen);
        Assert.Equal([2, 2, 1], sizes);
        // A last page that is exactly full has no next one.
        Assert.Null((await ListAsync(LifecycleTestData.Se01, limit: 5)).Next);
        Assert.Equal([elsewhere], (await ListAsync(second)).Items.Select(item => item.Id));
        // In the context of one company the documents of another are not there, whatever company the caller names (D-79).
        await using IKernelUnitOfWork unitOfWork = await Data.OpenAsync();
        Assert.Empty(Succeeded(await Data.Documents.ListAsync(unitOfWork, Type, second, null, null, null, null, Ct)).Items);
    }

    [Fact]
    public async Task S5_4_a_list_answers_the_header_and_takes_statuses_and_a_party_role()
    {
        ModuleDocument released = await Data.ReleasedAsync(await Data.DraftAsync(Data.Line()));
        (_, Guid role) = await Data.SupplierAsync();
        ModuleDocument other = await Data.SucceedAsync((documents, context) => documents.CreateAsync(context, Type, "CREATE", PurchaseProbeData.Header with { PartyRoleId = role, ExternalReference = "REF 1" }, [Data.Line()], null, Ct));

        ModuleDocumentSummary row = Assert.Single((await ListAsync(LifecycleTestData.Se01, Released)).Items);
        Assert.Equal(new ModuleDocumentSummary(released.Id, released.CompanyId, Type, released.Status, released.DocumentNumber, released.DocumentDate, released.Currency, Data.Role, released.WarehouseId, null, 2), row);
        Assert.Equal((other.Id, "REF 1"), (await ListAsync(LifecycleTestData.Se01, partyRole: role)).Items.Select(item => (item.Id, item.ExternalReference)).Single());
        Assert.Empty((await ListAsync(LifecycleTestData.Se01, Released, role)).Items);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(201)]
    public async Task S5_4_a_page_holds_1_to_200_rows(int limit)
    {
        await using IKernelUnitOfWork unitOfWork = await Data.OpenAsync();

        Error error = Assert.Single((await Data.Documents.ListAsync(unitOfWork, Type, LifecycleTestData.Se01, null, null, null, limit, Ct)).Errors);

        Assert.Equal(("limit_out_of_range", ErrorKind.Validation), (error.Code, error.Kind));
    }

    [Fact]
    public async Task S5_4_R_AUD_01_a_link_between_a_source_and_a_created_document_is_stored_audited_and_read_from_both_sides()
    {
        ModuleDocument source = await Data.DraftAsync(Data.Line(1), Data.Line(2));

        ModuleDocumentLink link = await LinkedAsync(source, 1, quantity: 2m, amount: 20.5m);

        ModuleDocument target = await Data.FindAsync(link.ToDocumentId);
        Assert.Equal((source.Id, source.Lines[1].Id, target.Lines[0].Id, DocumentLinkType.Fulfils, 2m, 20.5m), (link.FromDocumentId, link.FromLineId, link.ToLineId, link.LinkType, link.QuantityBase, link.Amount));
        foreach (Guid side in new[] { source.Id, target.Id })
        {
            await using IKernelUnitOfWork unitOfWork = await Data.OpenAsync();
            Assert.Equal([link], await Data.Documents.LinksAsync(unitOfWork, side, Ct));
        }

        JsonObject audit = await Data.AuditAsync(link.Id, "DocumentLink");
        Assert.Equal((source.Lines[1].Id.ToString(), "2", "20.5"), (audit["fromLineId"]!["after"]!.GetValue<string>(), audit["quantityBase"]!["after"]!.GetValue<string>(), audit["amount"]!["after"]!.GetValue<string>()));
    }

    [Fact]
    public async Task S6_5_SourceLinksAsync_counts_the_links_from_the_sources_lines_with_the_status_of_the_other_document_and_not_one_written_the_other_way()
    {
        ModuleDocument source = await Data.DraftAsync(Data.Line(1), Data.Line(2));
        ModuleDocumentLink link = await LinkedAsync(source, 1, quantity: 2m);
        ModuleDocumentLink wrongWay = await Data.SucceedAsync(async (documents, context) =>
        {
            Succeeded(await documents.LockSourceAsync(context, Type, source.Id, [source.Lines[0].Id], Ct));
            ModuleDocument created = Succeeded(await documents.CreateAsync(context, Type, "CREATE", Data.OfSupplier, [Data.Line()], null, Ct));
            return await documents.CreateLinkAsync(context, new ModuleDocumentLinkInput(LifecycleTestData.Se01, created.Lines[0].Id, source.Lines[0].Id, DocumentLinkType.Fulfils, 1m), Ct);
        });

        IReadOnlyList<ModuleSourceLink> counted = await Data.SucceedAsync(async (documents, context) =>
        {
            Succeeded(await documents.LockSourceAsync(context, Type, source.Id, [], Ct));
            return Result<IReadOnlyList<ModuleSourceLink>>.Success(await documents.SourceLinksAsync(context, source.Id, Ct));
        });

        // The contract does not refuse the wrong direction: a limit, recorded in docs/development.md. What counts a receipt must not see it.
        Assert.Equal([new ModuleSourceLink(link, Type, (await Data.FindAsync(link.ToDocumentId)).Status)], counted);
        Assert.Equal(source.Id, wrongWay.ToDocumentId);
    }

    [Fact]
    public async Task S5_4_a_link_to_a_line_not_in_the_company_or_without_a_quantity_is_a_400()
    {
        ModuleDocument source = await Data.DraftAsync(Data.Line());
        Guid second = await Data.SecondCompanyAsync();
        Guid elsewhere = await CopyAsync(source.Id, second);
        Guid line = (Guid)(await Host.ScalarAsync("SELECT id FROM kernel.document_line WHERE document_id = @id", Ct, ("id", elsewhere)))!;

        Assert.Equal("400 link_line_unknown", await LinkRefusalAsync(source, line, 1m));
        Assert.Equal("400 link_line_unknown", await LinkRefusalAsync(source, Guid.NewGuid(), 1m));
        Assert.Equal("400 link_quantity_invalid", await LinkRefusalAsync(source, source.Lines[0].Id, 0m));
        Assert.Equal("400 link_quantity_invalid", await LinkRefusalAsync(source, source.Lines[0].Id, -1m));
        Assert.Equal("400 value_out_of_range", await LinkRefusalAsync(source, source.Lines[0].Id, 0.0000001m));

        // And by the tables: neither side of a link may be a line of another company.
        foreach ((Guid from, Guid to, string constraint) in new[] { (source.Lines[0].Id, line, "fk_document_link_to_line_company"), (line, source.Lines[0].Id, "fk_document_link_from_line_company") })
        {
            PostgresException refused = await Assert.ThrowsAsync<PostgresException>(() => Host.ScalarAsync(
                "INSERT INTO kernel.document_link (id, company_id, from_line_id, to_line_id, link_type, quantity_base, created_at, created_by, updated_at, updated_by) VALUES (gen_random_uuid(), @company, @from, @to, 'Fulfils', 1, now(), gen_random_uuid(), now(), gen_random_uuid())",
                Ct, ("company", LifecycleTestData.Se01), ("from", from), ("to", to)));
            Assert.Equal(constraint, refused.ConstraintName);
        }
    }

    [Fact]
    public async Task R_LED_08_S5_4_a_link_to_a_document_the_transaction_does_not_hold_a_link_to_itself_and_a_second_link_of_the_type_are_defects_that_throw()
    {
        ModuleDocument source = await Data.DraftAsync(Data.Line());
        ModuleDocument notHeld = await Data.DraftAsync(Data.Line());
        Guid line = source.Lines[0].Id;

        await Data.AssertDefectAsync("is not one this transaction created or locked", async (documents, context) =>
        {
            Succeeded(await documents.LockSourceAsync(context, Type, source.Id, [line], Ct));
            await documents.CreateLinkAsync(context, new ModuleDocumentLinkInput(LifecycleTestData.Se01, notHeld.Lines[0].Id, line, DocumentLinkType.Fulfils, 1m), Ct);
        });
        await Data.AssertDefectAsync("is linked to itself", async (documents, context) =>
        {
            Succeeded(await documents.LockOwnAsync(context, Type, source.Id, 1, Ct));
            await documents.CreateLinkAsync(context, new ModuleDocumentLinkInput(LifecycleTestData.Se01, line, line, DocumentLinkType.Fulfils, 1m), Ct);
        });

        ModuleDocumentLink link = await LinkedAsync(source, 0);
        PostgresException twice = await Assert.ThrowsAsync<PostgresException>(() => Host.ScalarAsync(
            "INSERT INTO kernel.document_link (id, company_id, from_line_id, to_line_id, link_type, quantity_base, created_at, created_by, updated_at, updated_by) SELECT gen_random_uuid(), company_id, from_line_id, to_line_id, link_type, 5, created_at, created_by, updated_at, updated_by FROM kernel.document_link WHERE id = @id",
            Ct, ("id", link.Id)));
        Assert.Equal("ux_document_link_lines_type", twice.ConstraintName);
    }

    /// <summary>PostgreSQL's order of uuid is the order of the text.</summary>
    private static Comparer<Guid> PostgresUuidOrder { get; } = Comparer<Guid>.Create((left, right) => string.CompareOrdinal(left.ToString(), right.ToString()));

    private async Task<ModuleDocumentPage> ListAsync(Guid company, IReadOnlyCollection<DocumentStatusCode>? statuses = null, Guid? partyRole = null, Guid? after = null, int? limit = null)
    {
        await using IKernelUnitOfWork unitOfWork = await Data.OpenAsync(company);
        return Succeeded(await Data.Documents.ListAsync(unitOfWork, Type, company, statuses, partyRole, after, limit, Ct));
    }

    /// <summary>A new document whose line 1 is linked from a line of the source, in the direction of a goods receipt: from the order line to the receipt line (S6-5).</summary>
    private Task<ModuleDocumentLink> LinkedAsync(ModuleDocument source, int line, decimal quantity = 1m, decimal? amount = null) => Data.SucceedAsync(async (documents, context) =>
    {
        Succeeded(await documents.LockSourceAsync(context, Type, source.Id, [source.Lines[line].Id], Ct));
        ModuleDocument created = Succeeded(await documents.CreateAsync(context, Type, "CREATE", Data.OfSupplier, [Data.Line()], null, Ct));
        return await documents.CreateLinkAsync(context, new ModuleDocumentLinkInput(LifecycleTestData.Se01, source.Lines[line].Id, created.Lines[0].Id, DocumentLinkType.Fulfils, quantity, amount), Ct);
    });

    private Task<string> LinkRefusalAsync(ModuleDocument source, Guid toLine, decimal quantity) => Data.RefusalAsync(async (documents, context) =>
    {
        Succeeded(await documents.LockSourceAsync(context, Type, source.Id, [], Ct));
        ModuleDocument created = Succeeded(await documents.CreateAsync(context, Type, "CREATE", Data.OfSupplier, [Data.Line()], null, Ct));
        return await documents.CreateLinkAsync(context, new ModuleDocumentLinkInput(LifecycleTestData.Se01, created.Lines[0].Id, toLine, DocumentLinkType.Fulfils, quantity), Ct);
    });

    /// <summary>A copy of the document and its lines in another company, written past the commands: what matters here is only the company.</summary>
    private async Task<Guid> CopyAsync(Guid document, Guid company)
    {
        Guid copy = Guid.NewGuid();
        await Host.ScalarAsync(
            """
            BEGIN;
            SET LOCAL session_replication_role = replica;
            INSERT INTO kernel.document SELECT (jsonb_populate_record(NULL::kernel.document, to_jsonb(d) || jsonb_build_object('id', @copy, 'company_id', @company, 'draft_reference', @copy))).* FROM kernel.document d WHERE id = @id;
            INSERT INTO kernel.document_line SELECT (jsonb_populate_record(NULL::kernel.document_line, to_jsonb(l) || jsonb_build_object('id', gen_random_uuid(), 'company_id', @company, 'document_id', @copy))).* FROM kernel.document_line l WHERE document_id = @id;
            COMMIT;
            """, Ct, ("copy", copy), ("company", company), ("id", document));
        return copy;
    }
}
