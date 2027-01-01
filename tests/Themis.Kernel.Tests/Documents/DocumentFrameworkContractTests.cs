using System.Reflection;
using System.Text.Json;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.Messaging;
using Themis.Kernel.Contracts.Persistence;
using Themis.Kernel.Contracts.Posting;
using Themis.Kernel.Contracts.Queries;
using Themis.Kernel.Documents;
using Themis.Kernel.Pipeline.Json;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Tests.Documents;

/// <summary>
/// The parts of step 7 that need no database: the document type registry as a catalogue (D-40) with its registry
/// rules, the shape validation of the draft commands, the number format with padding as a minimum width, the audit
/// changes (R-AUD-01), the event names (D-44), the JSON shape of the views (D-37) and the number series fixture.
/// </summary>
[Trait("Category", "Unit")]
public sealed class DocumentFrameworkContractTests
{
    private static readonly Guid Company = Guid.Parse("00000000-0000-7000-8000-000000000104");
    private static readonly Guid Item = Guid.NewGuid();
    private static readonly Guid Warehouse = Guid.NewGuid();

    private static InventoryAdjustmentLineInput Line(int number = 1, decimal quantity = 10m, decimal? cost = null, Guid? item = null) =>
        new(number, item ?? Item, quantity, Warehouse, StockStatus.Available, cost);

    private static CreateInventoryAdjustment Create(Guid? company = null, string? externalReference = null, params InventoryAdjustmentLineInput[] lines) =>
        new(company ?? Company, BusinessDate.Parse("2026-06-15"), ReasonCode.CountDifference, Warehouse, externalReference, null, lines);

    [Fact]
    public void D_40_D_64_the_registry_lists_INVENTORY_ADJUSTMENT_with_five_transitions_and_JOURNAL_ENTRY_and_PARTY_as_numbering_only()
    {
        DocumentTypeDefinition adjustment = DocumentTypes.Get(DocumentTypes.InventoryAdjustment);
        DocumentTypeDefinition journal = DocumentTypes.Get(DocumentTypes.JournalEntry);
        DocumentTypeDefinition party = DocumentTypes.Get(DocumentTypes.Party);

        // STOCK_STATUS_CHANGE is the fourth type since milestone 2 step 10, MANUAL_JOURNAL the fifth since step 11 (D-75).
        Assert.Equal(5, DocumentTypes.All.Count);
        // D-64: party numbers are not legal document numbers, so the PARTY row is numbering only and not gapless (Specification, NumberSeries).
        Assert.True(party.IsNumberingOnly);
        Assert.False(party.Gapless);
        Assert.Empty(party.Transitions);
        Assert.Equal(NumberAssignment.OnPost, adjustment.NumberAssigned);
        Assert.False(adjustment.Gapless);
        Assert.True(adjustment.PostsInventory);
        Assert.True(adjustment.PostsGeneralLedger);
        Assert.Null(adjustment.PartyRole);
        Assert.Equal(
            [("CREATE", DocumentStatus.Draft, DocumentStatus.Draft, "INVENTORY_ADJUSTMENT_CREATED"), ("UPDATE", DocumentStatus.Draft, DocumentStatus.Draft, "INVENTORY_ADJUSTMENT_UPDATED"), ("DISCARD", DocumentStatus.Draft, DocumentStatus.Discarded, "INVENTORY_ADJUSTMENT_DISCARDED"), ("POST", DocumentStatus.Draft, DocumentStatus.Posted, "INVENTORY_ADJUSTED"), ("REVERSE", DocumentStatus.Posted, DocumentStatus.Reversed, "INVENTORY_ADJUSTMENT_REVERSED")],
            adjustment.Transitions.Select(t => (t.Command, t.From, t.To, t.EventName)));
        // R-DOC-01: only listed transitions exist; a second DISCARD or an UPDATE on a Discarded draft finds none.
        Assert.NotNull(adjustment.FindTransition("DISCARD", DocumentStatus.Draft));
        Assert.Null(adjustment.FindTransition("DISCARD", DocumentStatus.Discarded));
        Assert.Null(adjustment.FindTransition("UPDATE", DocumentStatus.Posted));
        // D-74: only a Posted document is reversed, and once.
        Assert.NotNull(adjustment.FindTransition("REVERSE", DocumentStatus.Posted));
        Assert.Null(adjustment.FindTransition("REVERSE", DocumentStatus.Draft));
        Assert.Null(adjustment.FindTransition("REVERSE", DocumentStatus.Discarded));
        Assert.Null(adjustment.FindTransition("REVERSE", DocumentStatus.Reversed));

        Assert.True(journal.IsNumberingOnly);
        Assert.True(journal.Gapless);
        Assert.False(journal.PostsInventory);
        Assert.False(journal.PostsGeneralLedger);
        Assert.Empty(journal.Transitions);
        Assert.Empty(DocumentTypes.Violations(DocumentTypes.All));
    }

    [Fact]
    public void A_numbering_only_row_with_a_posting_flag_or_a_transition_and_a_type_without_CREATE_are_refused_by_the_registry_rules()
    {
        DocumentTypeDefinition postingJournal = new("JOURNAL_ENTRY", NumberAssignment.NumberingOnly, true, false, PostsGeneralLedger: true, null, [], []);
        DocumentTypeDefinition transitioningJournal = new("JOURNAL_ENTRY", NumberAssignment.NumberingOnly, true, false, false, null, [], [new("POST", DocumentStatus.Draft, DocumentStatus.Posted, "JOURNAL_POSTED")]);
        DocumentTypeDefinition noCreate = new("MANUAL_JOURNAL", NumberAssignment.OnPost, true, false, true, null, [DocumentStatus.Draft, DocumentStatus.Posted], [new("POST", DocumentStatus.Draft, DocumentStatus.Posted, "JOURNAL_POSTED")]);
        DocumentTypeDefinition duplicate = new("MANUAL_JOURNAL", NumberAssignment.OnPost, true, false, true, null, [DocumentStatus.Draft], [new("CREATE", DocumentStatus.Draft, DocumentStatus.Draft, "A"), new("CREATE", DocumentStatus.Draft, DocumentStatus.Draft, "B")]);

        Assert.Single(DocumentTypes.Violations([postingJournal]));
        Assert.Single(DocumentTypes.Violations([transitioningJournal]));
        Assert.Single(DocumentTypes.Violations([noCreate]));
        Assert.Single(DocumentTypes.Violations([duplicate]));
        Assert.Contains(DocumentTypes.Violations([noCreate, noCreate]), violation => violation.Contains("twice", StringComparison.Ordinal));
        Assert.Throws<ArgumentException>(() => new DocumentTransition("post", DocumentStatus.Draft, DocumentStatus.Posted, "X"));
    }

    [Fact]
    public void C_17_P31_5_a_type_is_created_from_no_status_with_any_verb_into_Draft_and_names_only_statuses_it_declares()
    {
        DocumentStatusCode open = DocumentStatusCode.From("Open");
        static DocumentTypeDefinition Type(IReadOnlyList<DocumentStatusCode> statuses, params DocumentTransition[] transitions) => new("PROBE", NumberAssignment.OnCreate, false, false, false, null, statuses, transitions);
        DocumentTransition fromOrder = new("CREATE_FROM_ORDER", null, DocumentStatus.Draft, "PROBE_CREATED");

        Assert.Empty(DocumentTypes.Violations([Type([DocumentStatus.Draft, open], fromOrder, new("OPEN", DocumentStatus.Draft, open, "PROBE_OPENED"), new("UPDATE", open, open, "PROBE_UPDATED"), new("UPDATE", DocumentStatus.Draft, DocumentStatus.Draft, "PROBE_UPDATED"))]));
        // No creation at all, a creation into another status, a creation listed twice, a status listed twice, and a status the type does not declare at either end.
        Assert.Contains("a transition from no status", Assert.Single(DocumentTypes.Violations([Type([DocumentStatus.Draft], new DocumentTransition("UPDATE", DocumentStatus.Draft, DocumentStatus.Draft, "PROBE_UPDATED"))])), StringComparison.Ordinal);
        Assert.Contains("created as a Draft", Assert.Single(DocumentTypes.Violations([Type([DocumentStatus.Draft, open], fromOrder, new("IMPORT", null, open, "PROBE_IMPORTED"))])), StringComparison.Ordinal);
        Assert.Contains("appear once", Assert.Single(DocumentTypes.Violations([Type([DocumentStatus.Draft], fromOrder, fromOrder)])), StringComparison.Ordinal);
        Assert.Contains("listed once", Assert.Single(DocumentTypes.Violations([Type([DocumentStatus.Draft, DocumentStatus.Draft], fromOrder)])), StringComparison.Ordinal);
        Assert.Contains("(Open)", Assert.Single(DocumentTypes.Violations([Type([DocumentStatus.Draft], fromOrder, new("OPEN", DocumentStatus.Draft, open, "PROBE_OPENED"))])), StringComparison.Ordinal);
        Assert.Contains("(Open)", Assert.Single(DocumentTypes.Violations([Type([DocumentStatus.Draft], fromOrder, new("CLOSE", open, DocumentStatus.Draft, "PROBE_CLOSED"))])), StringComparison.Ordinal);
        // Only the kernel's three types keep the older form, CREATE from Draft to Draft (P31-7).
        DocumentTransition fromDraft = new(DocumentTypes.CreateVerb, DocumentStatus.Draft, DocumentStatus.Draft, "PROBE_CREATED");
        Assert.Equal(["INVENTORY_ADJUSTMENT", "STOCK_STATUS_CHANGE", "MANUAL_JOURNAL"], DocumentTypes.CreatedFromDraft);
        Assert.Equal(DocumentTypes.CreatedFromDraft, DocumentTypes.All.Where(type => type.FindTransition(DocumentTypes.CreateVerb, DocumentStatus.Draft) is not null).Select(type => type.Code));
        Assert.Equal(2, DocumentTypes.Violations([Type([DocumentStatus.Draft], fromDraft)]).Count);
        Assert.Contains("CREATE starts from no status", Assert.Single(DocumentTypes.Violations([Type([DocumentStatus.Draft], fromOrder, fromDraft)])), StringComparison.Ordinal);
        Assert.Contains("numbering-only", Assert.Single(DocumentTypes.Violations([new("PROBE", NumberAssignment.NumberingOnly, false, false, false, null, [DocumentStatus.Draft], [])])), StringComparison.Ordinal);
    }

    [Fact]
    public void R_DOC_01_P31_6_a_system_verb_creates_no_document_and_names_its_one_target_status_and_no_other_does()
    {
        DocumentStatusCode part = DocumentStatusCode.From("Part"), all = DocumentStatusCode.From("All");
        DocumentTransition create = new("CREATE", null, DocumentStatus.Draft, "PROBE_CREATED");
        DocumentTransition toPart = new("SYSTEM_TAKE_PART", DocumentStatus.Draft, part, "PROBE_PARTLY_TAKEN");
        IReadOnlyList<string> Violations(params DocumentTransition[] more) =>
            DocumentTypes.Violations([new("PROBE", NumberAssignment.OnPost, false, false, false, null, [DocumentStatus.Draft, part, all], [create, toPart, .. more])]);

        // From several statuses to the one target, and an ordinary verb to the same status.
        Assert.Empty(Violations(toPart with { From = part }, new("SYSTEM_TAKE_ALL", part, all, "PROBE_TAKEN"), new("SPLIT", DocumentStatus.Draft, part, "PROBE_SPLIT")));
        Assert.Contains("creates no document", Assert.Single(Violations(new DocumentTransition("SYSTEM_IMPORT", null, DocumentStatus.Draft, "PROBE_IMPORTED"))), StringComparison.Ordinal);
        Assert.Contains("one target status", Assert.Single(Violations(new DocumentTransition("SYSTEM_TAKE_PART", part, all, "PROBE_TAKEN"))), StringComparison.Ordinal);
        Assert.Contains("one target status", Assert.Single(Violations(new DocumentTransition("SYSTEM_SPLIT", DocumentStatus.Draft, part, "PROBE_SPLIT"))), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Draft", true)]
    [InlineData("PartlyReceived", true)]
    [InlineData("Abcdefghijklmnopqrst", true)]
    [InlineData("Abcdefghijklmnopqrstu", false)]
    [InlineData("draft", false)]
    [InlineData("Partly received", false)]
    [InlineData("Draft\n", false)]
    [InlineData("", false)]
    public void C_17_a_status_is_a_capital_and_up_to_nineteen_letters(string value, bool valid) =>
        Assert.Equal(valid, DocumentStatusCode.TryFrom(value, out _));

    [Fact]
    public void D_44_P31_5_the_combined_catalogue_adds_the_modules_types_and_event_names_and_refuses_a_code_two_lists_declare()
    {
        DocumentTypeDefinition module = new("PROBE", NumberAssignment.OnCreate, false, false, false, null, [DocumentStatus.Draft], [new("CREATE", null, DocumentStatus.Draft, "PROBE_CREATED")]);
        DocumentTypeCatalogue combined = new([new ModuleDocumentTypes([module]), new ModuleDocumentTypes([])]);

        Assert.Equal([.. DocumentTypes.All, module], combined.All);
        Assert.Same(module, combined.Find("PROBE"));
        Assert.Null(combined.Find("NO_SUCH_TYPE"));
        Assert.Equal(["PROBE_CREATED"], combined.EventTypeNames.Except(EventNames.Registered));
        Assert.Empty(EventNames.Registered.Except(combined.EventTypeNames));
        Assert.Contains("listed twice", Assert.Throws<InvalidOperationException>(() => new DocumentTypeCatalogue([new ModuleDocumentTypes([module]), new ModuleDocumentTypes([module])])).Message, StringComparison.Ordinal);
        Assert.Contains("listed twice", Assert.Throws<InvalidOperationException>(() => new DocumentTypeCatalogue([new ModuleDocumentTypes([module with { Code = DocumentTypes.ManualJournal }])])).Message, StringComparison.Ordinal);
    }

    [Fact]
    public void D_85_a_modules_type_takes_no_event_name_of_another_type_or_of_a_master_data_command()
    {
        foreach (string taken in new[] { DocumentTypes.JournalPostedEvent, "ITEM_CREATED" })
        {
            DocumentTypeDefinition borrowing = new("PROBE", NumberAssignment.OnCreate, false, false, false, null, [DocumentStatus.Draft],
                [new("CREATE", null, DocumentStatus.Draft, "PROBE_CREATED"), new("CLOSE", DocumentStatus.Draft, DocumentStatus.Draft, taken)]);
            Assert.Contains($"{taken}: an event name belongs to one document type", Assert.Throws<InvalidOperationException>(() => new DocumentTypeCatalogue([new ModuleDocumentTypes([borrowing])])).Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void The_commands_name_their_permissions_and_the_create_scope_is_the_company_in_the_body()
    {
        Assert.Equal("INVENTORY_ADJUSTMENT.CREATE", typeof(CreateInventoryAdjustment).GetCustomAttribute<CommandAttribute>()!.PermissionCode);
        Assert.Equal("INVENTORY_ADJUSTMENT.UPDATE", typeof(UpdateInventoryAdjustment).GetCustomAttribute<CommandAttribute>()!.PermissionCode);
        Assert.Equal("INVENTORY_ADJUSTMENT.DISCARD", typeof(DiscardInventoryAdjustment).GetCustomAttribute<CommandAttribute>()!.PermissionCode);
        Assert.Equal("INVENTORY_ADJUSTMENT.POST", typeof(PostInventoryAdjustment).GetCustomAttribute<CommandAttribute>()!.PermissionCode);
        Assert.Equal("INVENTORY_ADJUSTMENT.REVERSE", typeof(ReverseInventoryAdjustment).GetCustomAttribute<CommandAttribute>()!.PermissionCode);
        Assert.Equal("INVENTORY_ADJUSTMENT.READ", typeof(GetInventoryAdjustment).GetCustomAttribute<QueryAttribute>()!.PermissionCode);
        Assert.Equal(Company, Create(lines: Line()).Scope.CompanyId);
        Assert.True(typeof(IVersionedCommand).IsAssignableFrom(typeof(UpdateInventoryAdjustment)));
        Assert.True(typeof(IVersionedCommand).IsAssignableFrom(typeof(DiscardInventoryAdjustment)));
        Assert.True(typeof(IVersionedCommand).IsAssignableFrom(typeof(PostInventoryAdjustment)));
        Assert.True(typeof(IVersionedCommand).IsAssignableFrom(typeof(ReverseInventoryAdjustment)));
        // Five inventory adjustment commands and, since milestone 2 step 10, five stock status change commands, and since step 11 five manual journal ones.
        Assert.Equal(15, DocumentRoutes.Commands.Count);
        Assert.Empty(new CreateInventoryAdjustmentValidator().Validate(Create(lines: [Line(1), Line(2, -3m, 2.5m)])));
        Assert.Empty(new CreateInventoryAdjustmentValidator().Validate(Create()));
    }

    [Theory]
    [InlineData("company", "company_required")]
    [InlineData("reference", "external_reference_too_long")]
    [InlineData("zero-number", "line_number_not_positive")]
    [InlineData("duplicate", "line_number_duplicate")]
    [InlineData("item", "line_item_required")]
    [InlineData("quantity", "line_quantity_zero")]
    [InlineData("cost-negative", "line_entered_unit_cost_negative")]
    [InlineData("cost-precision", "line_entered_unit_cost_precision")]
    public void A_shape_error_is_a_validation_error_with_its_own_code_and_no_ruleId_before_the_transaction(string which, string code)
    {
        CreateInventoryAdjustment command = which switch
        {
            "company" => Create(company: Guid.Empty, lines: Line()),
            "reference" => Create(externalReference: new string('x', 201), lines: Line()),
            "zero-number" => Create(lines: Line(0)),
            "duplicate" => Create(lines: [Line(1), Line(1)]),
            "item" => Create(lines: Line(item: Guid.Empty)),
            "quantity" => Create(lines: Line(quantity: 0m)),
            "cost-negative" => Create(lines: Line(cost: -1m)),
            _ => Create(lines: Line(cost: 0.00000000001m)),
        };

        Error error = Assert.Single(new CreateInventoryAdjustmentValidator().Validate(command));
        Error? onUpdate = new UpdateInventoryAdjustmentValidator().Validate(new UpdateInventoryAdjustment(Guid.NewGuid(), 1, command.DocumentDate, command.ReasonCode, command.WarehouseId, command.ExternalReference, null, command.Lines)).SingleOrDefault();

        Assert.Equal(code, error.Code);
        Assert.Null(error.RuleId);
        Assert.Equal(ErrorKind.Validation, error.Kind);
        // The same line and header checks run for UPDATE; only the company is the create command's own.
        Assert.Equal(which == "company" ? null : code, onUpdate?.Code);
    }

    [Fact]
    public void Padding_is_a_minimum_width_so_the_number_after_IA_999999_is_IA_1000000()
    {
        Assert.Equal("IA-000001", NumberFormat.Format("IA-", 6, 1));
        Assert.Equal("IA-999999", NumberFormat.Format("IA-", 6, 999999));
        Assert.Equal("IA-1000000", NumberFormat.Format("IA-", 6, 1000000));
        Assert.Equal("JE2026-000001", NumberFormat.Format("JE2026-", 6, 1));
        Assert.Equal("7", NumberFormat.Format(null, 0, 7));
        Assert.Throws<ArgumentOutOfRangeException>(() => NumberFormat.Format("X", 6, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => NumberFormat.Format("X", 21, 1));
    }

    [Fact]
    public void The_milestone_1_fixture_holds_the_IA_continuous_series_and_the_gapless_JE2026_series_per_fiscal_year()
    {
        Guid fiscalYear = Guid.NewGuid();
        NumberSeriesFixtureDefinition fixture = Milestone1NumberSeriesFixture.For(Company, fiscalYear);

        // The third is the STOCK_STATUS_CHANGE series of milestone 2 step 10 (P10-1), the fourth the MANUAL_JOURNAL series of step 11 (P11-1).
        Assert.Equal(4, fixture.Series.Count);
        NumberSeriesDefinition adjustment = fixture.Series.Single(s => s.DocumentType == DocumentTypes.InventoryAdjustment);
        NumberSeriesDefinition journal = fixture.Series.Single(s => s.DocumentType == DocumentTypes.JournalEntry);
        Assert.Equal((NumberSeriesScope.Continuous, (Guid?)null, "IA-", 6, 1L, false), (adjustment.Scope, adjustment.FiscalYearId, adjustment.Prefix, adjustment.Padding, adjustment.NextNumber, adjustment.Gapless));
        Assert.Equal((NumberSeriesScope.PerFiscalYear, (Guid?)fiscalYear, "JE2026-", 6, 1L, true), (journal.Scope, journal.FiscalYearId, journal.Prefix, journal.Padding, journal.NextNumber, journal.Gapless));
        NumberSeriesDefinition manual = fixture.Series.Single(s => s.DocumentType == DocumentTypes.ManualJournal);
        Assert.Equal((NumberSeriesScope.PerFiscalYear, (Guid?)fiscalYear, "MJ2026-", 6, 1L, true), (manual.Scope, manual.FiscalYearId, manual.Prefix, manual.Padding, manual.NextNumber, manual.Gapless));
        Assert.All(fixture.Series, series => Assert.Equal(Company, series.CompanyId));
        Assert.Equal("IA-000001", NumberFormat.Format(adjustment.Prefix, adjustment.Padding, adjustment.NextNumber));
        Assert.Equal("JE2026-000001", NumberFormat.Format(journal.Prefix, journal.Padding, journal.NextNumber));
    }

    [Fact]
    public void R_AUD_01_the_audit_changes_hold_the_fields_that_differ_and_an_unchanged_line_is_left_alone()
    {
        Guid document = Guid.NewGuid();
        DocumentLineRow line = new(Guid.NewGuid(), document, 1, LineStatus.Open, Item, "Hex bolt M8", 10m, "H87", 10m, Warehouse, StockStatus.Available, 2.5m, null, null, 1, 0);
        DocumentRow header = new(document, Company, "INVENTORY_ADJUSTMENT", DocumentStatus.Draft, null, document.ToString(), new DateOnly(2026, 6, 15), null, "SEK", Warehouse, null, null, null, 1, ReasonCode.CountDifference, 1);

        IReadOnlyDictionary<string, FieldChange> created = DocumentAudit.LineChanges(null, line);
        IReadOnlyDictionary<string, FieldChange> cancelled = DocumentAudit.LineChanges(line, line with { LineStatus = LineStatus.Cancelled, Version = 2 });
        IReadOnlyDictionary<string, FieldChange> discarded = DocumentAudit.DocumentChanges(header, header with { Status = DocumentStatus.Discarded, Version = 2 });
        IReadOnlyDictionary<string, FieldChange> extension = DocumentAudit.InventoryAdjustmentChanges(null, header);

        Assert.Equal(12, created.Count);
        Assert.All(created.Values, change => Assert.Null(change.Before));
        Assert.Equal("10", created["quantity"].After);
        Assert.Equal("2.5", created["enteredUnitCost"].After);
        Assert.Equal(["lineStatus", "version"], cancelled.Keys.Order());
        Assert.Equal(("Open", "Cancelled"), (cancelled["lineStatus"].Before, cancelled["lineStatus"].After));
        Assert.Equal(["status", "version"], discarded.Keys.Order());
        Assert.Equal("2026-06-15", DocumentAudit.DocumentChanges(null, header)["documentDate"].After);
        Assert.Equal("CountDifference", extension["reasonCode"].After);
        Assert.True(DocumentAudit.SameContent(line, line with { Id = Guid.NewGuid(), Version = 7, Quantity = 10.000m }));
        Assert.False(DocumentAudit.SameContent(line, line with { Quantity = 11m }));
        Assert.False(DocumentAudit.SameContent(line, line with { EnteredUnitCost = null }));
        // S5-3: a changed factor changes only the base quantity; each price field counts, and what a transition derived does not.
        Assert.False(DocumentAudit.SameContent(line, line with { QuantityBase = 20m }));
        Assert.False(DocumentAudit.SameContent(line, line with { UnitPrice = 1m }));
        Assert.False(DocumentAudit.SameContent(line, line with { PriceUnitQty = 100m }));
        Assert.False(DocumentAudit.SameContent(line, line with { DiscountPct = 5m }));
        Assert.True(DocumentAudit.SameContent(line, line with { LineNetAmount = 25m, OpenQuantityBase = 10m }));
    }

    [Fact]
    public void S5_9_an_open_status_is_one_of_the_type_s_own_once_and_the_kernel_s_types_are_open_as_a_Draft_only()
    {
        DocumentTypeDefinition adjustment = DocumentTypes.Get(DocumentTypes.InventoryAdjustment);

        Assert.All(DocumentTypes.All, type => Assert.Equal(type.IsNumberingOnly ? [] : [DocumentStatus.Draft], type.OpenStatuses));
        Assert.Single(DocumentTypes.Violations([adjustment with { OpenStatuses = [DocumentStatusCode.From("Released")] }]));
        Assert.Single(DocumentTypes.Violations([adjustment with { OpenStatuses = [DocumentStatus.Draft, DocumentStatus.Draft] }]));
        Assert.Single(DocumentTypes.Violations([DocumentTypes.All.First(type => type.IsNumberingOnly) with { OpenStatuses = [DocumentStatus.Draft] }]));
    }

    [Fact]
    public void D_44_the_registry_names_the_events_and_D_37_the_view_serialises_decimals_as_strings_and_the_command_reads_lines()
    {
        Assert.Equal("INVENTORY_ADJUSTMENT_UPDATED", EventNames.Generated(DocumentTypes.InventoryAdjustment, DocumentTypes.UpdateVerb));
        Assert.Equal("INVENTORY_ADJUSTED", DocumentTypes.Get(DocumentTypes.InventoryAdjustment).FindTransition("POST", DocumentStatus.Draft)!.EventName);

        InventoryAdjustmentLineView lineView = new(Guid.NewGuid(), 1, LineStatus.Open, Item, "Hex bolt M8", -2.500m, UnitCode.From("KGM"), -2.500m, Warehouse, StockStatus.Blocked, 1.25m, null, null, 1, null);
        InventoryAdjustmentView view = new(Guid.NewGuid(), Company, "INVENTORY_ADJUSTMENT", DocumentStatus.Draft, null, "ref", BusinessDate.Parse("2026-06-15"), null, CurrencyCode.From("SEK"), null, null, ReasonCode.Scrap, null, null, null, null, null, null, 1, [lineView]);

        string json = JsonSerializer.Serialize(view, ThemisJson.Options);
        using JsonDocument document = JsonDocument.Parse(json);
        JsonElement line = document.RootElement.GetProperty("lines")[0];
        CreateInventoryAdjustment command = JsonSerializer.Deserialize<CreateInventoryAdjustment>($$"""{"companyId": "{{Company}}", "documentDate": "2026-06-15", "reasonCode": "CountDifference", "lines": [{"lineNumber": 1, "itemId": "{{Item}}", "quantity": "10", "stockStatus": "Available"}, {"lineNumber": 2, "itemId": "{{Item}}", "quantity": -3, "stockStatus": "Blocked", "enteredUnitCost": "2.50"}]}""", ThemisJson.Options)!;

        Assert.Equal("Draft", document.RootElement.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, document.RootElement.GetProperty("documentNumber").ValueKind);
        Assert.Equal("2026-06-15", document.RootElement.GetProperty("documentDate").GetString());
        Assert.Equal("SEK", document.RootElement.GetProperty("currency").GetString());
        Assert.Equal("Scrap", document.RootElement.GetProperty("reasonCode").GetString());
        Assert.Equal(JsonValueKind.Number, document.RootElement.GetProperty("version").ValueKind);
        Assert.Equal("-2.500", line.GetProperty("quantity").GetString());
        Assert.Equal("1.25", line.GetProperty("enteredUnitCost").GetString());
        Assert.Equal("KGM", line.GetProperty("unitCode").GetString());
        Assert.Equal("Blocked", line.GetProperty("stockStatus").GetString());
        Assert.Equal(2, command.Lines!.Count);
        Assert.Equal(10m, command.Lines[0].Quantity);
        Assert.Equal(StockStatus.Available, command.Lines[0].StockStatus);
        Assert.Null(command.Lines[0].WarehouseId);
        Assert.Equal(-3m, command.Lines[1].Quantity);
        Assert.Equal(2.50m, command.Lines[1].EnteredUnitCost);
        Assert.Equal(ReasonCode.CountDifference, command.ReasonCode);
    }
}
