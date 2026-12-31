using Themis.Integration.Tests.Pipeline;
using static Themis.Integration.Tests.Organisation.PartyDetailBodies;

namespace Themis.Integration.Tests.Organisation;

/// <summary>
/// The races of the party role commands (milestone 3 step 3, release 3-2, P33-8, P33-11, D-88; R-LED-08, lock order row 1) against the
/// commands on the party, on the addresses and on the companies. The seams are those of <see cref="PartyDetailRaceTests"/>
/// (docs/development/test-seams.md). Every race asserts zero retries, so a deadlock the dispatcher retried cannot pass as a slow success.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class PartyRoleRaceTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);
    private static readonly string[] BillAndShip = ["BillTo", "ShipTo"];

    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;

    public PartyRoleRaceTests(PostgresFixture db)
    {
        _db = db;
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _db.TruncateAsync(Ct);
        _host = await PipelineTestHost.StartAsync(_db);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        await _db.TruncateAsync(CancellationToken.None);
    }

    // ---- the party row --------------------------------------------------------------------------------------------------

    /// <summary>The role command holds the party: PARTY.DEACTIVATE waits and then finds the role, PARTY.BLOCK waits and leaves it.</summary>
    [Theory]
    [InlineData("CREATE", "deactivate")]
    [InlineData("UNBLOCK", "deactivate")]
    [InlineData("REACTIVATE", "deactivate")]
    [InlineData("CREATE", "block")]
    [InlineData("UNBLOCK", "block")]
    [InlineData("REACTIVATE", "block")]
    public async Task P33_8_R_DOC_01_R_LED_08_D_88_a_role_command_that_holds_the_party_makes_the_party_command_wait(string command, string partyVerb)
    {
        (Guid party, Func<Task<CommandReply>> role) = await ReadyAsync(command);

        (CommandReply won, CommandReply waited) = await CrossAsync(HoldAfterWrites($"PARTY_ROLE.{command}"), role, () => PartyBodies.CommandAsync(_host, party, partyVerb, 1, "party", Ct));

        Assert.True(won.Status == 200, won.Body);
        if (partyVerb == "block")
        {
            Assert.True(waited.Status == 200, waited.Body);
        }
        else
        {
            Assert.Equal((422, "R-DOC-01", "party_has_active_roles"), (waited.Status, waited.RuleId, waited.Code));
        }

        await AssertNoActiveRoleOfAnInactivePartyAsync();
    }

    /// <summary>The party command has the party: the role command waits and is refused by the status the party has then.</summary>
    [Theory]
    [InlineData("CREATE", "deactivate", "party_inactive")]
    [InlineData("REACTIVATE", "deactivate", "party_inactive")]
    [InlineData("CREATE", "block", "party_blocked")]
    [InlineData("UNBLOCK", "block", "party_blocked")]
    [InlineData("REACTIVATE", "block", "party_blocked")]
    public async Task P33_8_R_DOC_01_R_LED_08_D_88_a_role_command_that_waits_for_the_party_command_is_refused(string command, string partyVerb, string code)
    {
        (Guid party, Func<Task<CommandReply>> role) = await ReadyAsync(command);

        (CommandReply won, CommandReply refused) = await CrossAsync(HoldAfterPartyUpdate(partyVerb.ToUpperInvariant()), () => PartyBodies.CommandAsync(_host, party, partyVerb, 1, "party", Ct), role);

        Assert.True(won.Status == 200, won.Body);
        Assert.Equal((422, "R-DOC-01", code), (refused.Status, refused.RuleId, refused.Code));
        await AssertNoActiveRoleOfAnInactivePartyAsync();
    }

    /// <summary>A Blocked role makes PARTY.DEACTIVATE fail, so an UNBLOCK that crosses it finds the party Active again.</summary>
    [Fact]
    public async Task P33_8_R_DOC_01_R_LED_08_D_88_an_UNBLOCK_that_waits_for_a_refused_PARTY_DEACTIVATE_goes_through()
    {
        (Guid party, Func<Task<CommandReply>> role) = await ReadyAsync("UNBLOCK");

        (CommandReply refused, CommandReply unblocked) = await CrossAsync(HoldAfterPartyUpdate("DEACTIVATE"), () => PartyBodies.CommandAsync(_host, party, "deactivate", 1, "party", Ct), role);

        Assert.Equal((422, "R-DOC-01", "party_has_active_roles"), (refused.Status, refused.RuleId, refused.Code));
        Assert.True(unblocked.Status == 200, unblocked.Body);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R_MD_03_R_DOC_01_R_LED_08_D_88_no_role_of_an_anonymised_party_is_reactivated(bool partyFirst)
    {
        TestSupplier supplier = await PartyRoleBodies.SupplierAsync(_host, "Race Erased", Ct, partyType: "Person");
        await ChangedAsync(supplier.Role, "block", 1);
        await ChangedAsync(supplier.Role, "deactivate", 2);
        Assert.Equal(200, (await PartyBodies.CommandAsync(_host, supplier.Party, "deactivate", 1, "deactivate", Ct)).Status);
        Task<CommandReply> Anonymise() => PartyBodies.CommandAsync(_host, supplier.Party, "anonymise", 2, "anonymise", Ct);
        Task<CommandReply> Reactivate() => PartyRoleBodies.CommandAsync(_host, supplier.Role, "reactivate", 3, "reactivate", Ct);

        // The party is Inactive already, so REACTIVATE is refused in both orders; held after its party row it makes the erasure wait.
        (CommandReply first, CommandReply second) = partyFirst
            ? await CrossAsync(HoldAfterPartyUpdate("ANONYMISE"), Anonymise, Reactivate)
            : await CrossAsync(HoldAfterParty("PARTY_ROLE.REACTIVATE"), Reactivate, Anonymise);

        (CommandReply anonymised, CommandReply refused) = partyFirst ? (first, second) : (second, first);
        Assert.True(anonymised.Status == 200, anonymised.Body);
        Assert.Equal((422, "R-DOC-01", partyFirst ? "party_anonymised" : "party_inactive"), (refused.Status, refused.RuleId, refused.Code));
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.personal_data_value WHERE entity_type = 'PartyRole' AND value IS NOT NULL", Ct));
    }

    // ---- the default addresses ------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("CREATE", true)]
    [InlineData("CREATE", false)]
    [InlineData("UPDATE", true)]
    [InlineData("UPDATE", false)]
    public async Task R_DOC_01_R_LED_08_D_88_a_role_never_names_an_anonymised_address_that_it_set(string command, bool roleFirst)
    {
        (Guid party, Guid terms, Guid? role) = await PartyWithTermsAsync("Race Address", withRole: command == "UPDATE");
        Guid address = await IdAsync(CreateAddressAsync(_host, Address(party, BillAndShip, validTo: "2027-01-01"), "address", Ct));
        Task<CommandReply> Name() => role is { } id
            ? PartyRoleBodies.CommandAsync(_host, id, "update", 1, "name", Ct, PartyRoleBodies.Fields(terms).With("defaultBillToAddressId", address).With("defaultShipToAddressId", address))
            : PartyRoleBodies.CreateAsync(_host, PartyRoleBodies.Create(party, terms).With("defaultShipToAddressId", address), "name", Ct);
        Task<CommandReply> Anonymise() => ChangeAsync(_host, AddressesRoute, address, "anonymise", 1, null, "anonymise", Ct);

        (CommandReply won, CommandReply lost) = roleFirst
            ? await CrossAsync(HoldAfterWrites($"PARTY_ROLE.{command}"), Name, Anonymise)
            : await CrossAsync(HoldAfterWrites("ADDRESS.ANONYMISE"), Anonymise, Name);

        Assert.True(won.Status == 200, won.Body);
        Assert.Equal((422, "R-DOC-01", roleFirst ? "address_in_use" : "address_anonymised"), (lost.Status, lost.RuleId, lost.Code));
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.party_role r JOIN kernel.address a ON a.id IN (r.default_bill_to_address_id, r.default_ship_to_address_id) WHERE a.is_anonymised", Ct));
    }

    // ---- two roles, two companies ---------------------------------------------------------------------------------------

    [Fact]
    public async Task R_MD_05_D_88_two_CREATEs_of_one_role_at_once_the_second_is_refused_by_the_rule()
    {
        (Guid party, Guid terms, _) = await PartyWithTermsAsync("Race Twice", withRole: false);

        // Both hold the party FOR SHARE, so the second meets the first on the unique constraint, which answers with the rule.
        (CommandReply won, CommandReply lost) = await CrossAsync(HoldAfterWrites("PARTY_ROLE.CREATE"),
            () => PartyRoleBodies.CreateAsync(_host, PartyRoleBodies.Create(party, terms), "first", Ct),
            () => PartyRoleBodies.CreateAsync(_host, PartyRoleBodies.Create(party, terms), "second", Ct));

        Assert.True(won.Status == 200, won.Body);
        Assert.Equal((422, "R-MD-05", "party_role_duplicate"), (lost.Status, lost.RuleId, lost.Code));
    }

    /// <summary>PARTY_ROLE.CREATE reads the company without a lock: it does not wait for a COMPANY.UPDATE that has the company row.</summary>
    [Fact]
    public async Task R_LED_08_D_88_a_CREATE_does_not_wait_for_a_command_that_holds_the_company_row()
    {
        (Guid company, _) = await PartyBodies.CreateCompanyAsync(_host, "RCE1", "770000-0011", Ct);
        (Guid party, Guid terms, _) = await PartyWithTermsAsync("Race Company", withRole: false);
        Hold hold = new();
        _host.CompanyUpdateSeam.AfterVersionedUpdate = (_, cancellationToken) => hold.EnterAsync(cancellationToken);
        Task<CommandReply> update = CompanyUpdateAsync(company, "RCE1", "770000-0011", "EUR");
        await Task.WhenAny(hold.Paused, update).WaitAsync(Wait, Ct);
        Assert.True(hold.Paused.IsCompleted, "COMPANY.UPDATE did not reach the seam.");

        CommandReply created = await PartyRoleBodies.CreateAsync(_host, PartyRoleBodies.Create(party, terms, company), "create", Ct).WaitAsync(Wait, Ct);
        bool stillHeld = !update.IsCompleted;
        hold.Release();

        Assert.True(created.Status == 200, created.Body);
        Assert.True(stillHeld, "COMPANY.UPDATE ended before it was released.");
        Assert.Equal(200, (await update).Status);
        Assert.Equal(0L, _host.Retries);
    }

    /// <summary>
    /// Two companies become each other's supplier while both change their organisation number, which locks the company row, its key and its
    /// party row: both CREATEs hold a party that a COMPANY.UPDATE needs, and nothing ends in a deadlock.
    /// </summary>
    [Fact]
    public async Task R_LED_08_D_64_D_88_two_companies_that_supply_each_other_and_change_at_once_never_deadlock()
    {
        (Guid first, Guid firstParty) = await PartyBodies.CreateCompanyAsync(_host, "RCE2", "770000-0012", Ct);
        (Guid second, Guid secondParty) = await PartyBodies.CreateCompanyAsync(_host, "RCE3", "770000-0013", Ct);
        Guid terms = await PartyRoleBodies.TermsAsync(_host, Ct);
        int waiting = 0;
        TaskCompletionSource both = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _host.PartyDetailSeam.AfterPartyLock = async (_, cancellationToken) =>
        {
            if (Interlocked.Increment(ref waiting) == 2)
            {
                both.SetResult();
            }

            await release.Task.WaitAsync(Wait, cancellationToken);
        };
        Task<CommandReply>[] creates =
        [
            PartyRoleBodies.CreateAsync(_host, PartyRoleBodies.Create(firstParty, terms, second), "first-supplies-second", Ct),
            PartyRoleBodies.CreateAsync(_host, PartyRoleBodies.Create(secondParty, terms, first), "second-supplies-first", Ct),
        ];
        await both.Task.WaitAsync(Wait, Ct);
        Task<CommandReply> firstUpdate = CompanyUpdateAsync(first, "RCE2", "770000-0022", "SEK");
        await _host.WaitForLockWaiterAsync(firstUpdate, "The party row the first CREATE holds", Ct);
        Task<CommandReply> secondUpdate = CompanyUpdateAsync(second, "RCE3", "770000-0023", "SEK");
        release.SetResult();

        CommandReply[] replies = await Task.WhenAll([.. creates, firstUpdate, secondUpdate]);

        Assert.All(replies, reply => Assert.True(reply.Status == 200, reply.Body));
        Assert.Equal(0L, _host.Retries);
    }

    // ---- helpers --------------------------------------------------------------------------------------------------------

    private Task<CommandReply> CompanyUpdateAsync(Guid company, string code, string organisationNumber, string currency) => _host.PostAsync(
        OrganisationBodies.CompanyUpdate(company),
        OrganisationBodies.Se01Update(legalName: TestPersonalData.Name($"Company {code}"), organisationNumber: TestPersonalData.OrganisationNumber(organisationNumber), vatNumber: null, baseCurrency: currency),
        $"update-{code}", ifMatch: "\"1\"", cancellationToken: Ct);

    /// <summary>A party at version 1 and the role command on it, ready to run once: CREATE of its first role, UNBLOCK or REACTIVATE of one.</summary>
    private async Task<(Guid Party, Func<Task<CommandReply>> Run)> ReadyAsync(string command)
    {
        (Guid party, Guid terms, Guid? existing) = await PartyWithTermsAsync("Race Role", withRole: command != "CREATE");
        if (existing is not { } role)
        {
            return (party, () => PartyRoleBodies.CreateAsync(_host, PartyRoleBodies.Create(party, terms), "role", Ct));
        }

        await ChangedAsync(role, command == "UNBLOCK" ? "block" : "deactivate", 1);
        return (party, () => PartyRoleBodies.CommandAsync(_host, role, command.ToLowerInvariant(), 2, "role", Ct));
    }

    private async Task<(Guid Party, Guid Terms, Guid? Role)> PartyWithTermsAsync(string name, bool withRole)
    {
        if (withRole)
        {
            TestSupplier supplier = await PartyRoleBodies.SupplierAsync(_host, name, Ct);
            return (supplier.Party, supplier.Terms, supplier.Role);
        }

        return (await PartyRoleBodies.PartyAsync(_host, name, Ct), await PartyRoleBodies.TermsAsync(_host, Ct), null);
    }

    private async Task ChangedAsync(Guid role, string verb, long version)
    {
        CommandReply reply = await PartyRoleBodies.CommandAsync(_host, role, verb, version, $"setup-{verb}", Ct);
        Assert.True(reply.Status == 200, reply.Body);
    }

    private async Task AssertNoActiveRoleOfAnInactivePartyAsync() =>
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.party_role r JOIN kernel.party p ON p.id = r.party_id WHERE r.status <> 'Inactive' AND p.status = 'Inactive'", Ct));

    /// <summary>Holds the first command at the seam, proves that the second waits on a lock, releases, and proves that nothing was retried.</summary>
    private async Task<(CommandReply First, CommandReply Second)> CrossAsync(Hold hold, Func<Task<CommandReply>> first, Func<Task<CommandReply>> second)
    {
        Task<CommandReply> held = first();
        await Task.WhenAny(hold.Paused, held).WaitAsync(Wait, Ct);
        Assert.True(hold.Paused.IsCompleted, held.IsCompleted ? (await held).Body : "The first command did not reach the seam.");
        Task<CommandReply> waiting = second();
        await _host.WaitForLockWaiterAsync(waiting, "The lock the race needs", Ct);
        hold.Release();
        (CommandReply, CommandReply) replies = (await held, await waiting);
        Assert.Equal(0L, _host.Retries);
        return replies;
    }

    private Hold HoldAfterParty(string command)
    {
        Hold hold = new();
        _host.PartyDetailSeam.AfterPartyLock = (seen, cancellationToken) => seen == command ? hold.EnterAsync(cancellationToken) : Task.CompletedTask;
        return hold;
    }

    private Hold HoldAfterWrites(string command)
    {
        Hold hold = new();
        _host.PartyDetailSeam.AfterWrites = (seen, cancellationToken) => seen == command ? hold.EnterAsync(cancellationToken) : Task.CompletedTask;
        return hold;
    }

    private Hold HoldAfterPartyUpdate(string verb)
    {
        Hold hold = new();
        _host.PartySeam.AfterVersionedUpdate = (seen, _, cancellationToken) => seen == verb ? hold.EnterAsync(cancellationToken) : Task.CompletedTask;
        return hold;
    }

    /// <summary>Holds the first command that reaches the seam until released; later ones pass.</summary>
    private sealed class Hold
    {
        private readonly TaskCompletionSource _paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _holds;

        public Task Paused => _paused.Task;

        public void Release() => _release.TrySetResult();

        public async Task EnterAsync(CancellationToken cancellationToken)
        {
            if (Interlocked.Exchange(ref _holds, 1) == 0)
            {
                _paused.TrySetResult();
                await _release.Task.WaitAsync(Wait, cancellationToken);
            }
        }
    }
}
