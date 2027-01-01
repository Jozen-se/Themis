using Npgsql;
using Themis.Integration.Tests.MasterData;
using Themis.Integration.Tests.Organisation;
using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Organisation;

namespace Themis.Integration.Tests.Documents;

/// <summary>
/// The locks a RELEASE of a purchase order takes through the document contract, against the commands that change what it read (milestone 3 step 5, release 5-1;
/// P35-2, S5-4, R-LED-08, D-90). Each pair runs both ways: the RELEASE first, with the other command waiting for it, and the other command first, whose
/// change the RELEASE then sees after its lock. No pair needs a retry.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class PurchaseLockRaceTests : PurchaseDocumentTestBase, IClassFixture<ModuleDocumentsDatabase>
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);

    public PurchaseLockRaceTests(ModuleDocumentsDatabase db)
        : base(db)
    {
    }

    public static TheoryData<string> Changes => ["PARTY_ROLE.BLOCK", "ITEM_UNIT.UPDATE", "COMPANY.DEACTIVATE"];

    [Theory]
    [MemberData(nameof(Changes))]
    public async Task R_LED_08_P35_2_a_command_that_changes_what_a_RELEASE_read_waits_until_the_RELEASE_ends(string change)
    {
        Guid unit = await Data.UnitAsync("BX", "100");
        ModuleDocument draft = await Data.DraftAsync(Data.Line(unit: "BX"));
        LifecycleTestData.Gate gate = new();
        Func<Task<CommandReply>> release = await Data.PreparedAsync((documents, context) => Data.ReleaseAsync(documents, context, draft, [unit], after => after == "units" ? gate.HoldAsync(Ct) : Task.CompletedTask));

        Task<CommandReply> releasing = release();
        await ReachedAsync(gate, releasing);
        Task<CommandReply> changing = ChangeAsync(change, unit);
        await Host.WaitForLockWaiterAsync(changing, $"The lock of a RELEASE that {change} needs", Ct);
        gate.Release();

        Assert.True((await releasing).Status == 200, $"{(await releasing).Body} {Data.Thrown}");
        Assert.Equal("Released", (await Data.FindAsync(draft.Id)).Status.ToString());
        CommandReply changed = await changing;
        // R-UOM-01: the factor of a unit on a released line stays. R-DOC-01: the orders that carry the scripts are Drafts of the company. The role's command looks at no document.
        Assert.Equal(change switch { "ITEM_UNIT.UPDATE" => (422, "R-UOM-01"), "COMPANY.DEACTIVATE" => (422, "R-DOC-01"), _ => (200, null) }, (changed.Status, changed.RuleId));
        Assert.Equal(0L, Host.Retries);
    }

    [Theory]
    [InlineData("PARTY_ROLE.BLOCK", "party_role_not_active")]
    [InlineData("ITEM_UNIT.UPDATE", "line_base_quantity_stale")]
    public async Task RR_67_P35_2_a_RELEASE_that_waited_for_the_change_decides_on_what_it_left(string change, string refusal)
    {
        Guid unit = await Data.UnitAsync("BX", "100");
        ModuleDocument draft = await Data.DraftAsync(Data.Line(unit: "BX"));
        Func<Task<CommandReply>> release = await Data.PreparedAsync((documents, context) => Data.ReleaseAsync(documents, context, draft, [unit]));
        LifecycleTestData.Gate gate = new();
        Host.PartyDetailSeam.AfterWrites = (_, cancellationToken) => gate.HoldAsync(cancellationToken);
        Host.ItemUnitSeam.AfterLocks = (_, cancellationToken) => gate.HoldAsync(cancellationToken);

        Task<CommandReply> changing = ChangeAsync(change, unit);
        await ReachedAsync(gate, changing);
        Task<CommandReply> releasing = release();
        await Host.WaitForLockWaiterAsync(releasing, $"The lock of {change} that a RELEASE needs", Ct);
        gate.Release();

        Assert.True((await changing).Status == 200, (await changing).Body);
        Assert.Equal((422, refusal), ((await releasing).Status, (await releasing).Code));
        Assert.Equal(("Draft", 1L), ((await Data.FindAsync(draft.Id)).Status.ToString(), (await Data.FindAsync(draft.Id)).Version));
        Assert.Equal(0L, Host.Retries);
    }

    /// <summary>COMPANY.DEACTIVATE refuses while the company has a Draft, so its change of the status stands in here as a raw one.</summary>
    [Fact]
    public async Task RR_67_P35_2_a_RELEASE_that_waited_for_a_change_of_the_company_s_status_decides_on_what_it_left()
    {
        ModuleDocument draft = await Data.DraftAsync(Data.Line());
        Func<Task<CommandReply>> release = await Data.PreparedAsync((documents, context) => Data.ReleaseAsync(documents, context, draft, []));
        NpgsqlConnection connection = await PostgresFixture.OpenAsync(Host.SuperuserConnectionString, Ct);
        await using HeldStatus change = new(connection, await connection.BeginTransactionAsync(Ct));
        await using (NpgsqlCommand deactivate = new($"UPDATE kernel.company SET status = 'Inactive' WHERE id = '{LifecycleTestData.Se01}'", connection))
        {
            await deactivate.ExecuteNonQueryAsync(Ct);
        }

        Task<CommandReply> releasing = release();
        await Host.WaitForLockWaiterAsync(releasing, "The company row lock of a RELEASE", Ct);
        await change.CommitAsync(Ct);

        Assert.Equal((422, "company_not_active"), ((await releasing).Status, (await releasing).Code));
        Assert.Equal("Draft", (await Data.FindAsync(draft.Id)).Status.ToString());
        Assert.Equal(0L, Host.Retries);
    }

    /// <summary>Two RELEASEs of one order: the second waits at <see cref="IModuleDocuments.LockOwnAsync"/>, before it takes or reads anything else, and finds the new version.</summary>
    [Fact]
    public async Task R_LED_08_R_API_02_D_90_a_second_command_on_the_document_waits_at_the_lock_of_the_own_document()
    {
        ModuleDocument draft = await Data.DraftAsync(Data.Line());
        LifecycleTestData.Gate gate = new();
        Func<Task<CommandReply>> first = await Data.PreparedAsync((documents, context) => Data.ReleaseAsync(documents, context, draft, [], after => after == "own" ? gate.HoldAsync(Ct) : Task.CompletedTask));
        bool passed = false;
        Func<Task<CommandReply>> second = await Data.PreparedAsync((documents, context) => Data.ReleaseAsync(documents, context, draft, [], _ =>
        {
            passed = true;
            return Task.CompletedTask;
        }));

        Task<CommandReply> releasing = first();
        await ReachedAsync(gate, releasing);
        Task<CommandReply> waiting = second();
        await Host.WaitForLockWaiterAsync(waiting, "The row lock of the own document", Ct);
        Assert.False(passed);
        gate.Release();

        Assert.True((await releasing).Status == 200, (await releasing).Body);
        Assert.Equal((412, "R-API-02", "version_stale"), ((await waiting).Status, (await waiting).RuleId, (await waiting).Code));
        Assert.False(passed);
        Assert.Equal(0L, Host.Retries);
    }

    /// <summary>Two orders share the company, the supplier and the units: their shared locks pass each other, so neither waits.</summary>
    [Fact]
    public async Task R_LED_08_P35_2_two_RELEASEs_that_name_the_same_units_in_opposite_order_do_not_wait_for_each_other()
    {
        Guid[] units = [await Data.UnitAsync("BX", "100"), await Data.UnitAsync("PK", "10")];
        ModuleDocument held = await Data.DraftAsync(Data.Line(1, unit: "BX"), Data.Line(2, unit: "PK"));
        ModuleDocument passing = await Data.DraftAsync(Data.Line(1, unit: "PK"), Data.Line(2, unit: "BX"));
        LifecycleTestData.Gate gate = new();
        Func<Task<CommandReply>> first = await Data.PreparedAsync((documents, context) => Data.ReleaseAsync(documents, context, held, units, after => after == "units" ? gate.HoldAsync(Ct) : Task.CompletedTask));
        Func<Task<CommandReply>> second = await Data.PreparedAsync((documents, context) => Data.ReleaseAsync(documents, context, passing, [.. units.Reverse()]));

        Task<CommandReply> releasing = first();
        await ReachedAsync(gate, releasing);
        CommandReply reply = await second().WaitAsync(Wait, Ct);
        bool stillHeld = !releasing.IsCompleted;
        gate.Release();

        Assert.True(reply.Status == 200, reply.Body);
        Assert.True(stillHeld, "The first RELEASE ended before it was let go.");
        Assert.True((await releasing).Status == 200, (await releasing).Body);
        Assert.Equal(0L, Host.Retries);
    }

    /// <summary>
    /// SE02 supplies SE01, and while a RELEASE in SE01 holds the company and the role, a command on the role, which has SE02's party row, and the COMPANY.UPDATE of
    /// both companies wait behind it. All end without a retry. That the company comes before the role is held by the contract itself
    /// (PurchaseTransitionContractTests, the party role without the company).
    /// </summary>
    [Fact]
    public async Task R_LED_08_D_90_a_RELEASE_beside_a_command_on_its_role_and_a_COMPANY_UPDATE_of_both_companies_never_deadlocks()
    {
        Guid second = await Data.SecondCompanyAsync();
        Guid role = await Data.RoleAsync((Guid)(await Host.ScalarAsync("SELECT party_id FROM kernel.company WHERE id = @id", Ct, ("id", second)))!);
        ModuleDocument draft = await Data.SucceedAsync((documents, context) => documents.CreateAsync(context, Type, "CREATE", PurchaseProbeData.Header with { PartyRoleId = role }, [Data.Line()], null, Ct));
        LifecycleTestData.Gate gate = new();
        Func<Task<CommandReply>> release = await Data.PreparedAsync((documents, context) => Data.ReleaseAsync(documents, context, draft, [], after => after == "role" ? gate.HoldAsync(Ct) : Task.CompletedTask, snapshots: false));

        Task<CommandReply> releasing = release();
        await ReachedAsync(gate, releasing);
        Task<CommandReply> blocking = PartyRoleBodies.CommandAsync(Host, role, "block", 1, ModuleDocumentTestData.NewKey(), Ct);
        await WaitersAsync(1);
        Task<CommandReply> supplier = RenameAsync(second, TestPersonalData.OrganisationNumber("556000-0002"), null, "EUR");
        await WaitersAsync(2);
        Task<CommandReply> buyer = RenameAsync(LifecycleTestData.Se01, Milestone1OrganisationFixture.OrganisationNumber, Milestone1OrganisationFixture.VatNumber, "SEK");
        await WaitersAsync(3);
        gate.Release();

        CommandReply[] replies = await Task.WhenAll(releasing, blocking, supplier, buyer);
        Assert.All(replies, reply => Assert.True(reply.Status == 200, $"{reply.Body} {Data.Thrown}"));
        Assert.Equal(0L, Host.Retries);

        async Task<CommandReply> RenameAsync(Guid company, string organisationNumber, string? vatNumber, string currency) => await Host.PostAsync(OrganisationBodies.CompanyUpdate(company),
            OrganisationBodies.Se01Update(legalName: TestPersonalData.Name($"Race {Guid.NewGuid():N}"), organisationNumber: organisationNumber, vatNumber: vatNumber, baseCurrency: currency),
            ModuleDocumentTestData.NewKey(), ifMatch: $"\"{await new LifecycleTestData(Host, Ct).VersionAsync("company", company)}\"", cancellationToken: Ct);
    }

    private Task<CommandReply> ChangeAsync(string change, Guid unit) => change switch
    {
        "PARTY_ROLE.BLOCK" => PartyRoleBodies.CommandAsync(Host, Data.Role, "block", 1, ModuleDocumentTestData.NewKey(), Ct),
        "ITEM_UNIT.UPDATE" => new LifecycleTestData(Host, Ct).UpdateItemUnitAsync(unit, 1, ModuleDocumentTestData.NewKey(), "200"),
        _ => new LifecycleTestData(Host, Ct).CompanyCommandAsync(LifecycleTestData.Se01, "deactivate", 1, ModuleDocumentTestData.NewKey()),
    };

    private static async Task ReachedAsync(LifecycleTestData.Gate gate, Task<CommandReply> running)
    {
        await Task.WhenAny(gate.Paused, running).WaitAsync(Wait, Ct);
        Assert.True(gate.Paused.IsCompleted, running.IsCompleted ? (await running).Body : "The command did not reach the pause.");
    }

    /// <summary>Waits until that many backends of this database wait on a lock.</summary>
    private async Task WaitersAsync(long count)
    {
        for (int attempt = 0; attempt < 600; attempt++)
        {
            if ((long)(await Host.ScalarAsync("SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'", Ct))! >= count)
            {
                return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(25), Ct);
        }

        Assert.Fail($"Fewer than {count} commands waited on a lock within 15 seconds.");
    }
}
