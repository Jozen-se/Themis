using Npgsql;
using Themis.FixtureModule.Contracts;
using Themis.Integration.Tests.MasterData;
using Themis.Integration.Tests.Pipeline;
using static Themis.Integration.Tests.Documents.ModuleDocumentTestData;

namespace Themis.Integration.Tests.Documents;

/// <summary>
/// Milestone 3 step 1, release 1-3 (P31-8): the document contract for modules (P31-6), proven by the fixture module's order and receipt, whose
/// handlers know only Themis.Kernel.Contracts. What two commands do to each other is in <see cref="ModuleDocumentRaceTests"/>, what the
/// contract refuses in <see cref="ModuleDocumentContractTests"/>.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class ModuleDocumentTests : IClassFixture<ModuleDocumentsDatabase>, IAsyncLifetime
{
    private readonly ModuleDocumentsDatabase _db;
    private PipelineTestHost _host = null!;
    private ModuleDocumentTestData _data = null!;

    public ModuleDocumentTests(ModuleDocumentsDatabase db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _db.ResetAsync(Ct);
        _host = await _db.StartHostAsync(new DocumentCallHold());
        _data = new ModuleDocumentTestData(_host, Ct);
        await _data.SeriesAsync();
    }

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task R_DOC_01_R_DOC_02_P31_8_a_modules_document_makes_only_the_transitions_its_type_declares_from_each_of_its_statuses_and_only_a_draft_is_edited()
    {
        Guid item = await _data.ItemAsync();
        Dictionary<string, string> verbs = new() { ["update"] = "UPDATE", ["release"] = "RELEASE", ["cancel"] = "CANCEL" };
        foreach (string status in FixtureDocumentTypes.All[0].Statuses.Select(status => status.Value))
        {
            foreach ((string path, string verb) in verbs)
            {
                Doc order = await _data.OrderAsync(item, "5");
                await _host.ScalarAsync("UPDATE kernel.document SET status = @status WHERE id = @id", Ct, ("status", status), ("id", order.Id));
                string? to = FixtureDocumentTypes.All[0].Transitions.SingleOrDefault(t => t.Command == verb && t.From?.Value == status)?.To.Value;

                CommandReply reply = path == "update" ? await _data.UpdateOrderAsync(order, item, "6") : await _data.OrderCommandAsync(order, path);

                (int, string?) expected = to is not null ? (200, null) : (422, path == "update" ? "document_not_draft" : "transition_not_allowed");
                Assert.Equal((status, verb, expected), (status, verb, (reply.Status, reply.Code)));
                Assert.Equal(to is null ? $"{status} 1" : $"{to} 2", await _data.StateAsync(order.Id));
            }
        }

        // The database holds the same line for a status of another type, whoever writes it.
        Doc one = await _data.OrderAsync(item, "5");
        PostgresException refused = await Assert.ThrowsAsync<PostgresException>(() => _host.ScalarAsync("UPDATE kernel.document SET status = 'Accepted' WHERE id = @id", Ct, ("id", one.Id)));
        Assert.Equal("fk_document_type_status", refused.ConstraintName);
    }

    [Fact]
    public async Task R_API_02_P31_8_a_draft_is_replaced_as_a_whole_under_its_version_and_a_stale_update_changes_nothing()
    {
        Guid item = await _data.ItemAsync();
        Doc order = await _data.OrderAsync(item, "5", "7");
        Doc updated = Doc.Of(await _data.UpdateOrderAsync(order, item, "6"));
        Assert.Equal((order.Id, order.Number, "Draft", 2L), (updated.Id, updated.Number, updated.Status, updated.Version));
        Assert.Equal(order.Lines[0], Assert.Single(updated.Lines));

        string before = await _data.RowsAsync();
        CommandReply stale = await _data.UpdateOrderAsync(order, item, "9");

        Assert.Equal((412, "version_stale"), (stale.Status, stale.Code));
        Assert.Equal(before, await _data.RowsAsync());
        Assert.Equal("FIXTURE_ORDER_CREATED FIXTURE_ORDER_UPDATED", await _data.EventsAsync(order.Id));
    }

    [Fact]
    public async Task R_API_01_P31_8_a_type_numbered_on_create_takes_one_number_and_keeps_it_when_the_request_is_sent_again()
    {
        Guid item = await _data.ItemAsync();
        string key = NewKey();
        CommandReply first = await _host.PostAsync(Orders, OrderBody(item, FixtureFailure.None, "5"), key, cancellationToken: Ct);
        CommandReply again = await _host.PostAsync(Orders, OrderBody(item, FixtureFailure.None, "5"), key, cancellationToken: Ct);
        Doc next = await _data.OrderAsync(item, "5");

        Assert.Equal((200, false, 200, true), (first.Status, first.Replayed, again.Status, again.Replayed));
        Assert.Equal(first.Body, again.Body);
        Assert.Equal(("FO-0001", "FO-0002"), (Doc.Of(first).Number, next.Number));
        Assert.Equal("FO-0001", await _host.ScalarAsync("SELECT document_number FROM kernel.document WHERE id = @id", Ct, ("id", Doc.Of(first).Id)));
        Assert.Equal(3L, await _host.ScalarAsync("SELECT next_number FROM kernel.number_series WHERE document_type = 'FIXTURE_ORDER'", Ct));
        // A receipt is numbered by its posting, so it has none.
        Doc released = Doc.Of(await _data.OrderCommandAsync(next, "release"));
        Assert.Null((await _data.ReceiptAsync(released.Id, (released.Lines[0], "1"))).Number);
    }

    [Fact]
    public async Task R_DOC_08_P31_6_a_type_numbered_on_create_is_refused_without_a_number_series_and_nothing_is_kept()
    {
        Guid item = await _data.ItemAsync();
        await _host.ScalarAsync("DELETE FROM kernel.number_series WHERE document_type = 'FIXTURE_ORDER'", Ct);
        string before = await _data.RowsAsync();

        CommandReply refused = await _host.PostAsync(Orders, OrderBody(item, FixtureFailure.None, "5"), NewKey(), cancellationToken: Ct);

        Assert.Equal((422, "R-DOC-08", "number_series_missing"), (refused.Status, refused.RuleId, refused.Code));
        Assert.Equal(before, await _data.RowsAsync());
    }

    [Fact]
    public async Task P31_6_R_AUD_01_a_system_transition_writes_the_orders_event_and_audit_under_the_receipts_command_and_no_request_can_ask_for_it()
    {
        Doc order = await _data.ReleasedOrderAsync(await _data.ItemAsync(), "10", "4");
        Doc part = await _data.ReceiptAsync(order.Id, (order.Lines[0], "10"));
        Doc rest = await _data.ReceiptAsync(order.Id, (order.Lines[1], "4"));

        foreach (string verb in new[] { FixtureDocumentTypes.ReceivePartVerb, FixtureDocumentTypes.ReceiveAllVerb })
        {
            foreach (string path in new[] { verb, verb.ToLowerInvariant(), verb.ToLowerInvariant().Replace('_', '-') })
            {
                Assert.Equal(404, (await _data.OrderCommandAsync(order, path)).Status);
            }
        }

        Assert.Equal("Released 2", await _data.StateAsync(order.Id));
        CommandReply accepted = await _data.AcceptAsync(part, correlationId: "p31-6-part");
        Assert.True(accepted.Status == 200, accepted.Body);
        Assert.Equal("PartlyReceived 3", await _data.StateAsync(order.Id));
        Assert.Equal(200, (await _data.AcceptAsync(rest)).Status);
        Assert.Equal("Received 4", await _data.StateAsync(order.Id));

        Assert.Equal("FIXTURE_ORDER_CREATED FIXTURE_ORDER_RELEASED FIXTURE_ORDER_PARTLY_RECEIVED FIXTURE_ORDER_RECEIVED", await _data.EventsAsync(order.Id));
        // One command: the order's audit event has the command id, name, user and correlation id of the receipt's own.
        const string by = "SELECT concat_ws(' ', command_id, command_name, user_id, correlation_id) FROM kernel.audit_event WHERE entity_type = 'Document' AND entity_id = @id AND changes->'status'->>'after' = @to";
        string? receiptBy = (string?)await _host.ScalarAsync(by, Ct, ("id", part.Id), ("to", "Accepted"));
        Assert.Contains(" FIXTURE_RECEIPT.ACCEPT ", receiptBy, StringComparison.Ordinal);
        Assert.EndsWith(" p31-6-part", receiptBy, StringComparison.Ordinal);
        Assert.Equal(receiptBy, await _host.ScalarAsync(by, Ct, ("id", order.Id), ("to", "PartlyReceived")));
        // The module's received quantity joins the order's event (D-44).
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE aggregate_id = @id AND event_type = 'FIXTURE_ORDER_PARTLY_RECEIVED' AND payload::text LIKE '%received.' || @line || '%'", Ct, ("id", order.Id), ("line", order.Lines[0].ToString())));
    }

    [Fact]
    public async Task I_14_R_DB_01_the_modules_role_writes_no_kernel_table_and_a_command_that_tries_keeps_nothing()
    {
        Doc order = await _data.ReleasedOrderAsync(await _data.ItemAsync(), "10");
        Doc receipt = await _data.ReceiptAsync(order.Id, (order.Lines[0], "10"));

        string before = await _data.RowsAsync();
        Assert.Equal(500, (await _data.CreateReceiptAsync(order.Id, FixtureFailure.WriteKernelTable, NewKey(), (order.Lines[0], "1"))).Status);
        Assert.Equal(500, (await _data.AcceptAsync(receipt, FixtureFailure.WriteKernelTable)).Status);
        Assert.Equal(before, await _data.RowsAsync());

        await using NpgsqlConnection connection = await PostgresFixture.OpenAsync(_db.ConnectionStringFor("themis_app"), Ct);
        foreach (string sql in new[]
        {
            $"UPDATE kernel.document SET status = 'Released' WHERE id = '{order.Id}'",
            $"SELECT id FROM kernel.document WHERE id = '{order.Id}' FOR UPDATE",
            $"DELETE FROM kernel.document_line WHERE document_id = '{order.Id}'",
            $"INSERT INTO kernel.document_line SELECT * FROM kernel.document_line WHERE document_id = '{order.Id}'",
            "UPDATE kernel.number_series SET next_number = 1",
        })
        {
            await using NpgsqlCommand command = new($"SET ROLE {FixtureContracts.RoleName}; {sql}", connection);
            Assert.Equal((sql, "42501"), (sql, (await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync(Ct))).SqlState));
        }
    }

    [Theory]
    [InlineData(FixtureFailure.RejectAfterWrite, 422)]
    [InlineData(FixtureFailure.ThrowAfterWrite, 500)]
    public async Task D_41_P31_8_the_kernels_rows_and_the_modules_extension_rows_are_kept_or_lost_together(FixtureFailure failure, int status)
    {
        Doc order = await _data.ReleasedOrderAsync(await _data.ItemAsync(), "10");
        Doc receipt = await _data.ReceiptAsync(order.Id, (order.Lines[0], "4"));
        string before = await _data.RowsAsync();

        Assert.Equal(status, (await _data.CreateReceiptAsync(order.Id, failure, NewKey(), (order.Lines[0], "6"))).Status);
        Assert.Equal(status, (await _data.AcceptAsync(receipt, failure)).Status);
        Assert.Equal(before, await _data.RowsAsync());

        Assert.Equal(200, (await _data.AcceptAsync(receipt)).Status);
        Assert.Equal(("Accepted 2", "PartlyReceived 3"), (await _data.StateAsync(receipt.Id), await _data.StateAsync(order.Id)));
        Assert.Equal(4m, await _host.ScalarAsync("SELECT received FROM fixture.order_line_receipt WHERE order_line_id = @id", Ct, ("id", order.Lines[0])));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM fixture.receipt_claim c JOIN kernel.document_line l ON l.id = c.receipt_line_id AND l.document_id = c.receipt_id WHERE c.receipt_id = @id", Ct, ("id", receipt.Id)));
    }

    [Fact]
    public async Task D_41_a_command_run_again_after_a_serialization_failure_writes_its_documents_number_and_extension_rows_once()
    {
        Guid item = await _data.ItemAsync();
        Doc order = Doc.Of(await _host.PostAsync(Orders, OrderBody(item, FixtureFailure.SerializationFailureOnFirstAttempt, "10"), NewKey(), cancellationToken: Ct));
        Assert.Equal((1L, "FO-0001"), (_host.Retries, order.Number));
        order = Doc.Of(await _data.OrderCommandAsync(order, "release"));
        Doc receipt = Doc.Of(await _data.CreateReceiptAsync(order.Id, FixtureFailure.SerializationFailureOnFirstAttempt, NewKey(), (order.Lines[0], "4")));
        Doc accepted = Doc.Of(await _data.AcceptAsync(receipt, FixtureFailure.SerializationFailureOnFirstAttempt));

        // The lock order of the first attempt is not held against the second: each command ran twice and answered once.
        Assert.Equal((3L, 3L), (_host.Retries, _host.RetriesBySqlState["40001"]));
        Assert.Equal(("Accepted", 2L), (accepted.Status, accepted.Version));
        Assert.Equal("PartlyReceived 3", await _data.StateAsync(order.Id));
        Assert.Equal((2L, 2L, 1L), (await _host.CountAsync("kernel.document", Ct), await _host.CountAsync("kernel.document_line", Ct), await _host.CountAsync("fixture.receipt_claim", Ct)));
        Assert.Equal(4m, await _host.ScalarAsync("SELECT sum(received) FROM fixture.order_line_receipt", Ct));
        Assert.Equal(2L, await _host.ScalarAsync("SELECT next_number FROM kernel.number_series WHERE document_type = 'FIXTURE_ORDER'", Ct));
        Assert.Equal("FIXTURE_ORDER_CREATED FIXTURE_ORDER_RELEASED FIXTURE_ORDER_PARTLY_RECEIVED", await _data.EventsAsync(order.Id));
        Assert.Equal("FIXTURE_RECEIPT_CREATED FIXTURE_RECEIPT_ACCEPTED", await _data.EventsAsync(receipt.Id));
    }

    [Fact]
    public async Task R_DOC_01_P31_8_a_draft_of_a_modules_type_holds_off_the_deactivation_of_its_company()
    {
        Doc order = await _data.OrderAsync(await _data.ItemAsync(), "5");
        Task<CommandReply> Deactivate() => _host.PostAsync(LifecycleTestData.CompanyCommand(LifecycleTestData.Se01, "deactivate"), new { }, NewKey(), "\"1\"", cancellationToken: Ct);

        CommandReply refused = await Deactivate();
        Assert.Equal((422, "R-DOC-01", "open_documents"), (refused.Status, refused.RuleId, refused.Code));
        Assert.Contains($"FIXTURE_ORDER {order.Number}", refused.Body, StringComparison.Ordinal);

        Assert.Equal(200, (await _data.OrderCommandAsync(order, "cancel")).Status);
        CommandReply deactivated = await Deactivate();
        Assert.True(deactivated.Status == 200, deactivated.Body);

        // P7-7: and an Inactive company takes no new document of a module's type.
        CommandReply create = await _host.PostAsync(Orders, OrderBody(await _data.ItemAsync(), FixtureFailure.None, "5"), NewKey(), cancellationToken: Ct);
        Assert.Equal((422, "company_not_active"), (create.Status, create.Code));
    }
}
