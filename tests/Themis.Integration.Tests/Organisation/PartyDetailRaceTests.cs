using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Organisation;
using static Themis.Integration.Tests.Organisation.PartyDetailBodies;

namespace Themis.Integration.Tests.Organisation;

/// <summary>
/// The races of the address and contact commands (milestone 3 step 3, D-88; R-LED-08, lock order class 0 and row 1). The party detail seam
/// holds a command after its party row or after its last write, the party and company update seams hold the other side
/// (docs/development/test-seams.md). Every race asserts zero retries, so a deadlock the dispatcher retried cannot pass as a slow success.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class PartyDetailRaceTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(15);

    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;

    public PartyDetailRaceTests(PostgresFixture db)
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

    // ---- R-MD-01: the postal key under class 0 -------------------------------------------------------------------------

    [Fact]
    public async Task R_MD_01_R_LED_08_D_88_two_parties_of_one_name_that_move_to_one_postal_code_at_once_are_never_both_accepted()
    {
        (Guid first, Guid firstAddress) = await PartyWithAddressAsync("Race House", "111 11");
        (Guid second, Guid secondAddress) = await PartyWithAddressAsync("Race House B", "222 22");
        await RenameAsync(second, "Race House", "setup");

        (CommandReply won, CommandReply lost) = await CrossAsync(HoldAfterParty("ADDRESS.UPDATE"),
            () => ChangeAsync(_host, AddressesRoute, firstAddress, "update", 1, Address(null, postalCode: "333 33"), "move-1", Ct),
            () => ChangeAsync(_host, AddressesRoute, secondAddress, "update", 1, Address(null, postalCode: "333-33"), "move-2", Ct));

        Assert.True(won.Status == 200, won.Body);
        Assert.Equal((422, "R-MD-01", "duplicate_party"), (lost.Status, lost.RuleId, lost.Code));
        Assert.EndsWith($":{first}", PartyBodies.Matches(lost), StringComparison.Ordinal);
        Assert.Equal("22222", await PostalKeyAsync(_host, second, Ct));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R_MD_01_R_LED_08_D_88_an_address_command_and_a_PARTY_UPDATE_that_match_only_together_are_never_both_accepted(bool addressFirst)
    {
        await PartyWithAddressAsync("Race Name", "111 11");
        (Guid party, Guid address) = await PartyWithAddressAsync("Race Other", "222 22");
        Task<CommandReply> Move() => ChangeAsync(_host, AddressesRoute, address, "update", 1, Address(null, postalCode: "111 11"), "move", Ct);
        Task<CommandReply> Rename() => _host.PostAsync(PartyBodies.Path(party, "update"), PartyBodies.Update(TestPersonalData.Name("Race Name")), "rename", ifMatch: "\"1\"", cancellationToken: Ct);

        (CommandReply won, CommandReply lost) = addressFirst
            ? await CrossAsync(HoldAfterParty("ADDRESS.UPDATE"), Move, Rename)
            : await CrossAsync(HoldAfterClassZero("UPDATE"), Rename, Move);

        Assert.True(won.Status == 200, won.Body);
        Assert.Equal((422, "R-MD-01", "duplicate_party"), (lost.Status, lost.RuleId, lost.Code));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R_MD_01_R_LED_08_D_64_D_88_an_address_command_on_a_companys_own_party_and_its_COMPANY_UPDATE_that_match_only_together_are_never_both_accepted(bool addressFirst)
    {
        await PartyWithAddressAsync("Race Firm", "111 11");
        (Guid company, Guid party) = await PartyBodies.CreateCompanyAsync(_host, "RAC1", "770000-0001", Ct);
        Guid address = await IdAsync(CreateAddressAsync(_host, Address(party, postalCode: "222 22"), "company-address", Ct));
        Task<CommandReply> Move() => ChangeAsync(_host, AddressesRoute, address, "update", 1, Address(null, postalCode: "111 11"), "move", Ct);
        Task<CommandReply> Rename() => _host.PostAsync(
            OrganisationBodies.CompanyUpdate(company),
            OrganisationBodies.Se01Update(legalName: TestPersonalData.Name("Race Firm"), organisationNumber: TestPersonalData.OrganisationNumber("770000-0001"), vatNumber: null, baseCurrency: "EUR"),
            "rename", ifMatch: "\"1\"", cancellationToken: Ct);
        Hold company0 = new();
        _host.CompanyUpdateSeam.AfterVersionedUpdate = addressFirst ? null : (_, cancellationToken) => company0.EnterAsync(cancellationToken);

        (CommandReply won, CommandReply lost) = addressFirst
            ? await CrossAsync(HoldAfterParty("ADDRESS.UPDATE"), Move, Rename)
            : await CrossAsync(company0, Rename, Move);

        Assert.True(won.Status == 200, won.Body);
        Assert.Equal((422, "R-MD-01", "duplicate_party"), (lost.Status, lost.RuleId, lost.Code));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R_MD_01_R_LED_08_D_88_two_parties_of_one_name_that_get_a_new_address_in_one_postal_code_at_once_are_never_both_accepted(bool firstPartyFirst)
    {
        Guid first = await PartyAsync("Race Twin");
        Guid second = await PartyAsync("Race Twin B");
        await IdAsync(CreateAddressAsync(_host, Address(first, postalCode: "111 11", validTo: "2027-01-01"), "first", Ct));
        await IdAsync(CreateAddressAsync(_host, Address(second, postalCode: "222 22", validTo: "2027-01-01"), "second", Ct));
        await RenameAsync(second, "Race Twin", "setup");
        Task<CommandReply> Create(Guid party) => CreateAddressAsync(_host, Address(party, postalCode: "333 33", validFrom: "2027-01-01"), $"next-{party}", Ct);
        (Guid winner, Guid loser) = firstPartyFirst ? (first, second) : (second, first);

        // The two write different parties, so the only lock the second can wait for is class 0.
        (CommandReply won, CommandReply lost) = await CrossAsync(HoldAfterWrites("ADDRESS.CREATE"), () => Create(winner), () => Create(loser));

        Assert.True(won.Status == 200, won.Body);
        Assert.Equal((422, "R-MD-01", "duplicate_party"), (lost.Status, lost.RuleId, lost.Code));
        Assert.EndsWith($":{winner}", PartyBodies.Matches(lost), StringComparison.Ordinal);
        Assert.Equal(("33333", firstPartyFirst ? "22222" : "11111"), (await PostalKeyAsync(_host, winner, Ct), await PostalKeyAsync(_host, loser, Ct)));
    }

    /// <summary>
    /// The erased address gave the key, and the one that is left gets another postal code at the same time. Without class 0 the erasure
    /// reads the old code of the address that is left, waits for the party row, and then stores that old code as the key.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R_MD_01_R_LED_08_D_88_ADDRESS_ANONYMISE_and_an_UPDATE_of_the_Legal_address_that_is_left_never_store_an_old_postal_key(bool updateFirst)
    {
        Guid party = await PartyAsync("Race Key");
        Guid left = await IdAsync(CreateAddressAsync(_host, Address(party, postalCode: "222 22", validTo: "2026-06-01"), "left", Ct));
        Guid erased = await IdAsync(CreateAddressAsync(_host, Address(party, postalCode: "111 11", validFrom: "2026-06-01", validTo: "2027-01-01"), "erased", Ct));
        Task<CommandReply> Move() => ChangeAsync(_host, AddressesRoute, left, "update", 1, Address(null, postalCode: "333 33", validTo: "2026-06-01"), "move", Ct);
        Task<CommandReply> Erase() => ChangeAsync(_host, AddressesRoute, erased, "anonymise", 1, null, "erase", Ct);

        (CommandReply first, CommandReply second) = updateFirst
            ? await CrossAsync(HoldAfterWrites("ADDRESS.UPDATE"), Move, Erase)
            : await CrossAsync(HoldAfterWrites("ADDRESS.ANONYMISE"), Erase, Move);

        Assert.All([first, second], reply => Assert.True(reply.Status == 200, reply.Body));
        Assert.Equal("33333", await PostalKeyAsync(_host, party, Ct));
    }

    [Fact]
    public async Task R_MD_02_R_LED_08_D_88_two_Legal_addresses_of_one_party_at_once_the_second_waits_and_is_refused_by_the_rule_and_not_by_the_constraint()
    {
        Guid party = await PartyAsync("Race Legal");

        (CommandReply won, CommandReply lost) = await CrossAsync(HoldAfterWrites("ADDRESS.CREATE"),
            () => CreateAddressAsync(_host, Address(party), "legal-1", Ct),
            () => CreateAddressAsync(_host, Address(party, validFrom: "2026-06-01"), "legal-2", Ct));

        Assert.True(won.Status == 200, won.Body);
        Assert.Equal((422, "R-MD-02", "legal_address_overlap"), (lost.Status, lost.RuleId, lost.Code));
        Assert.Contains(won.Json!["id"]!.GetValue<Guid>().ToString(), lost.Body, StringComparison.Ordinal);
    }

    /// <summary>
    /// The command that makes the address Legal writes the party row, which the other holds FOR SHARE. Were the address written before the
    /// party, each would wait for the other here: the other one still has to write the address.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R_LED_08_D_88_an_UPDATE_that_makes_an_address_Legal_and_one_that_does_not_never_deadlock_on_the_party_and_the_address(bool heldAfterParty)
    {
        Guid party = await PartyAsync("Race Order");
        Guid address = await IdAsync(CreateAddressAsync(_host, Address(party, ShipTo), "create", Ct));

        (CommandReply won, CommandReply lost) = await CrossAsync(heldAfterParty ? HoldAfterParty("ADDRESS.UPDATE") : HoldAfterWrites("ADDRESS.UPDATE"),
            () => ChangeAsync(_host, AddressesRoute, address, "update", 1, Address(null, ShipTo, "222 22"), "plain", Ct),
            () => ChangeAsync(_host, AddressesRoute, address, "update", 1, Address(null, Legal, "333 33"), "legal", Ct));

        Assert.True(won.Status == 200, won.Body);
        Assert.Equal((412, "version_stale"), (lost.Status, lost.Code));
        Assert.Null(await PostalKeyAsync(_host, party, Ct));
    }

    // ---- lock order row 1: the party row --------------------------------------------------------------------------------

    [Theory]
    [InlineData("ADDRESS.CREATE")]
    [InlineData("ADDRESS.UPDATE")]
    [InlineData("CONTACT.CREATE")]
    [InlineData("CONTACT.UPDATE")]
    public async Task R_DOC_01_R_LED_08_D_88_a_command_that_holds_the_party_makes_PARTY_DEACTIVATE_wait_and_one_that_waits_for_it_is_refused(string command)
    {
        (Guid party, Guid address) = await PartyWithAddressAsync("Race Party", "111 11");
        Guid contact = await IdAsync(CreateContactAsync(_host, Contact(party), "contact", Ct));
        Task<CommandReply> Run(string key, long version) => command switch
        {
            "ADDRESS.CREATE" => CreateAddressAsync(_host, Address(party, ShipTo), key, Ct),
            "ADDRESS.UPDATE" => ChangeAsync(_host, AddressesRoute, address, "update", version, Address(null, postalCode: "222 22"), key, Ct),
            "CONTACT.CREATE" => CreateContactAsync(_host, Contact(party), key, Ct),
            _ => ChangeAsync(_host, ContactsRoute, contact, "update", version, Contact(null), key, Ct),
        };

        (CommandReply held, CommandReply deactivated) = await CrossAsync(HoldAfterWrites(command), () => Run("held", 1), () => PartyBodies.CommandAsync(_host, party, "deactivate", 1, "deactivate", Ct));
        Assert.True(held.Status == 200, held.Body);
        Assert.True(deactivated.Status == 200, deactivated.Body);
        Assert.Equal(200, (await PartyBodies.CommandAsync(_host, party, "reactivate", 2, "reactivate", Ct)).Status);

        (CommandReply second, CommandReply refused) = await CrossAsync(HoldAfterPartyUpdate("DEACTIVATE"), () => PartyBodies.CommandAsync(_host, party, "deactivate", 3, "deactivate-2", Ct), () => Run("waits", 2));
        Assert.True(second.Status == 200, second.Body);
        Assert.Equal((422, "R-DOC-01", "party_inactive"), (refused.Status, refused.RuleId, refused.Code));
    }

    [Theory]
    [InlineData("ADDRESS.CREATE")]
    [InlineData("ADDRESS.UPDATE")]
    [InlineData("CONTACT.CREATE")]
    [InlineData("CONTACT.UPDATE")]
    public async Task R_MD_03_R_DOC_01_R_LED_08_D_88_a_command_that_waits_for_PARTY_ANONYMISE_stores_nothing_and_is_refused(string command)
    {
        (Guid party, Guid address) = await PartyWithAddressAsync("Race Erased", "111 11", "Person");
        Guid contact = await IdAsync(CreateContactAsync(_host, Contact(party), "contact", Ct));
        Assert.Equal(200, (await PartyBodies.CommandAsync(_host, party, "deactivate", 1, "deactivate", Ct)).Status);

        (CommandReply anonymised, CommandReply refused) = await CrossAsync(HoldAfterPartyUpdate("ANONYMISE"), () => PartyBodies.CommandAsync(_host, party, "anonymise", 2, "anonymise", Ct), () => command switch
        {
            "ADDRESS.CREATE" => CreateAddressAsync(_host, Address(party, ShipTo), "waits", Ct),
            "ADDRESS.UPDATE" => ChangeAsync(_host, AddressesRoute, address, "update", 1, Address(null), "waits", Ct),
            "CONTACT.CREATE" => CreateContactAsync(_host, Contact(party), "waits", Ct),
            _ => ChangeAsync(_host, ContactsRoute, contact, "update", 1, Contact(null), "waits", Ct),
        });

        Assert.True(anonymised.Status == 200, anonymised.Body);
        Assert.Equal((422, "R-DOC-01", "party_anonymised"), (refused.Status, refused.RuleId, refused.Code));
        await AssertErasedAsync(party);
    }

    [Theory]
    [InlineData("ADDRESS.ANONYMISE")]
    [InlineData("CONTACT.REACTIVATE")]
    public async Task R_MD_03_R_LED_08_D_88_PARTY_ANONYMISE_waits_for_a_command_on_an_address_or_contact_and_then_erases_what_it_left(string command)
    {
        Guid party = await PartyAsync("Race Left", "Person");
        Guid address = await IdAsync(CreateAddressAsync(_host, Address(party, validTo: "2027-01-01"), "address", Ct));
        Guid contact = await IdAsync(CreateContactAsync(_host, Contact(party), "contact", Ct));
        Assert.Equal(200, (await ChangeAsync(_host, ContactsRoute, contact, "deactivate", 1, null, "contact-deactivate", Ct)).Status);
        Assert.Equal(200, (await PartyBodies.CommandAsync(_host, party, "deactivate", 1, "deactivate", Ct)).Status);

        (CommandReply held, CommandReply anonymised) = await CrossAsync(HoldAfterWrites(command),
            () => command == "ADDRESS.ANONYMISE" ? ChangeAsync(_host, AddressesRoute, address, "anonymise", 1, null, "held", Ct) : ChangeAsync(_host, ContactsRoute, contact, "reactivate", 2, null, "held", Ct),
            () => PartyBodies.CommandAsync(_host, party, "anonymise", 2, "anonymise", Ct));

        Assert.True(held.Status == 200, held.Body);
        Assert.True(anonymised.Status == 200, anonymised.Body);
        await AssertErasedAsync(party);
        // Each record was erased once.
        Assert.Equal(2L, await _host.ScalarAsync("SELECT count(*) FROM kernel.audit_event WHERE command_name LIKE '%.ANONYMISE' AND entity_id IN (@address, @contact)", Ct, ("address", address), ("contact", contact)));
    }

    // ---- the address of a site ------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("SITE.UPDATE", true)]
    [InlineData("SITE.UPDATE", false)]
    [InlineData("SITE.CREATE", true)]
    [InlineData("SITE.CREATE", false)]
    public async Task R_DOC_01_R_LED_08_D_88_a_site_never_ends_with_an_anonymised_address(string command, bool siteFirst)
    {
        Guid address = await IdAsync(CreateAddressAsync(_host, Address(Milestone1OrganisationFixture.CompanyPartyId, ShipTo, validTo: "2027-01-01"), "address", Ct));
        Task<CommandReply> Site() => command == "SITE.UPDATE"
            ? _host.PostAsync(OrganisationBodies.SiteUpdate(Milestone1OrganisationFixture.SiteId), new { name = "Main site", addressId = address }, "site", ifMatch: "\"1\"", cancellationToken: Ct)
            : _host.PostAsync(OrganisationBodies.Sites, new { companyId = Milestone1OrganisationFixture.CompanyId, code = "NORTH", name = "North", addressId = address }, "site", cancellationToken: Ct);
        Task<CommandReply> Anonymise() => ChangeAsync(_host, AddressesRoute, address, "anonymise", 1, null, "anonymise", Ct);

        (CommandReply won, CommandReply lost) = siteFirst
            ? await CrossAsync(HoldAfterWrites(command), Site, Anonymise)
            : await CrossAsync(HoldAfterWrites("ADDRESS.ANONYMISE"), Anonymise, Site);

        Assert.True(won.Status == 200, won.Body);
        Assert.Equal((422, "R-DOC-01", siteFirst ? "address_in_use" : "address_anonymised"), (lost.Status, lost.RuleId, lost.Code));
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.site s JOIN kernel.address a ON a.id = s.address_id WHERE a.is_anonymised", Ct));
    }

    // ---- helpers --------------------------------------------------------------------------------------------------------

    private async Task<Guid> PartyAsync(string name, string partyType = "Organisation") =>
        (await PartyBodies.CreateAsync(_host, $"party-{name.Replace(" ", "-", StringComparison.Ordinal)}", PartyBodies.Create(TestPersonalData.Name(name), partyType: partyType), Ct)).Id;

    /// <summary>A party with one Legal address in the postal code, valid from 2026-01-01 without an end.</summary>
    private async Task<(Guid Party, Guid Address)> PartyWithAddressAsync(string name, string postalCode, string partyType = "Organisation")
    {
        Guid party = await PartyAsync(name, partyType);
        return (party, await IdAsync(CreateAddressAsync(_host, Address(party, postalCode: postalCode), $"address-{name.Replace(" ", "-", StringComparison.Ordinal)}", Ct)));
    }

    private async Task RenameAsync(Guid party, string name, string key)
    {
        CommandReply reply = await _host.PostAsync(PartyBodies.Path(party, "update"), PartyBodies.Update(TestPersonalData.Name(name)), key, ifMatch: "\"1\"", cancellationToken: Ct);
        Assert.True(reply.Status == 200, reply.Body);
    }

    private async Task AssertErasedAsync(Guid party)
    {
        Assert.Equal(0L, await _host.ScalarAsync("SELECT (SELECT count(*) FROM kernel.address WHERE party_id = @id AND NOT is_anonymised) + (SELECT count(*) FROM kernel.contact WHERE party_id = @id AND NOT is_anonymised)", Ct, ("id", party)));
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.personal_data_value WHERE entity_type IN ('Address', 'Contact') AND value IS NOT NULL", Ct));
        Assert.Null(await PostalKeyAsync(_host, party, Ct));
    }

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

    private Hold HoldAfterClassZero(string verb)
    {
        Hold hold = new();
        _host.PartySeam.AfterAdvisoryLock = (seen, _, cancellationToken) => seen == verb ? hold.EnterAsync(cancellationToken) : Task.CompletedTask;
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
