using Themis.Integration.Tests.Pipeline;
using Themis.Kernel.Organisation;
using static Themis.Integration.Tests.Organisation.PartyDetailBodies;

namespace Themis.Integration.Tests.Organisation;

/// <summary>
/// The five contact commands and the reads end to end (milestone 3 step 3, D-88): the shape of a contact, its lifecycle (R-DOC-01), the
/// refusals by the party's status and the erasure of one contact, whose job title is classified too (D-66).
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class ContactCommandTests : IAsyncLifetime
{
    private static readonly string[] Purposes = ["Invoicing", "Ordering", "Invoicing"];
    private static readonly string Email = "kim@" + TestPersonalData.Sentinel + ".example";

    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;

    public ContactCommandTests(PostgresFixture db)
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

    private async Task<Guid> PartyAsync(string name, string partyType = "Organisation") =>
        (await PartyBodies.CreateAsync(_host, $"party-{name.Replace(" ", "-", StringComparison.Ordinal)}", PartyBodies.Create(TestPersonalData.Name(name), partyType: partyType), Ct)).Id;

    private Task<CommandReply> CreateAsync(object body, string key) => CreateContactAsync(_host, body, key, Ct);

    private Task<CommandReply> CommandAsync(Guid id, string verb, long version, string key, object? body = null) => ChangeAsync(_host, ContactsRoute, id, verb, version, body, key, Ct);

    [Fact]
    public async Task D_88_D_66_R_AUD_01_CREATE_stores_the_contact_with_references_in_the_audit_event_and_an_event_without_a_classified_field_and_the_reads_return_it()
    {
        Guid party = await PartyAsync("Reads");
        string phone = "+46 8 000 " + TestPersonalData.Sentinel;
        string jobTitle = TestPersonalData.Name("Head of purchasing");

        CommandReply created = await CreateAsync(Contact(party, email: $" {Email} ", phone: phone, jobTitle: jobTitle, purposes: Purposes), "create");
        Guid bare = await IdAsync(CreateAsync(Contact(party, TestPersonalData.Name("Alex Ek")), "create-bare"));

        Assert.True(created.Status == 200, created.Body);
        Guid id = created.Json!["id"]!.GetValue<Guid>();
        Assert.Equal(["Ordering", "Invoicing"], created.Json["purposes"]!.AsArray().Select(purpose => purpose!.GetValue<string>()));
        Assert.Equal((party, ContactName, Email, phone, jobTitle, "Active", false, 1L),
            (created.Json["partyId"]!.GetValue<Guid>(), created.Json["name"]!.GetValue<string>(), created.Json["email"]!.GetValue<string>(), created.Json["phone"]!.GetValue<string>(), created.Json["jobTitle"]!.GetValue<string>(), created.Json["status"]!.GetValue<string>(), created.Json["isAnonymised"]!.GetValue<bool>(), created.Json["version"]!.GetValue<long>()));

        foreach ((string field, string value) in new[] { ("name", ContactName), ("email", Email), ("phone", phone), ("jobTitle", jobTitle) })
        {
            Assert.Equal(value, await PartyBodies.ReferencedAsync(_host, "CONTACT.CREATE", id, field, "after", Ct));
        }

        Assert.Equal("CONTACT|true", await _host.ScalarAsync("SELECT concat_ws('|', aggregate_type, (company_id IS NULL)::text) FROM kernel.outbox_event WHERE event_type = 'CONTACT_CREATED' AND aggregate_id = @id", Ct, ("id", id)));
        Assert.Equal(["id", "isAnonymised", "partyId", "purposes", "status", "version"], (await PartyBodies.PayloadAsync(_host, "CONTACT_CREATED", id, Ct)).AsObject().Select(member => member.Key).Order(StringComparer.Ordinal));

        CommandReply read = await _host.GetAsync($"{ContactsRoute}/{id}", cancellationToken: Ct);
        CommandReply list = await _host.GetAsync($"{ContactsRoute}?partyId={party}", cancellationToken: Ct);
        CommandReply noParty = await _host.GetAsync($"{ContactsRoute}?partyId={Guid.Empty}", cancellationToken: Ct);
        CommandReply missing = await _host.GetAsync($"{ContactsRoute}/{Guid.NewGuid()}", cancellationToken: Ct);
        Assert.Equal((200, created.Body, "\"1\""), (read.Status, read.Body, read.ETag));
        // Ordered by name.
        Assert.Equal([bare, id], list.Json!.AsArray().Select(row => row!["id"]!.GetValue<Guid>()));
        Assert.Equal((400, "party_required"), (noParty.Status, noParty.Code));
        Assert.Equal((404, "contact_not_found"), (missing.Status, missing.Code));
    }

    [Theory]
    [InlineData("name", " ", "name_required")]
    [InlineData("name", 201, "name_too_long")]
    [InlineData("email", 255, "email_too_long")]
    [InlineData("phone", 51, "phone_too_long")]
    [InlineData("jobTitle", 101, "job_title_too_long")]
    [InlineData("email", "kim.example", "email_invalid")]
    [InlineData("email", "@example", "email_invalid")]
    [InlineData("email", "kim@", "email_invalid")]
    [InlineData("email", "kim@berg@example", "email_invalid")]
    [InlineData("email", "kim berg@example", "email_invalid")]
    public async Task D_88_a_missing_too_long_or_malformed_member_is_400_on_CREATE_and_UPDATE(string member, object value, string code)
    {
        Dictionary<string, object?> body = Contact(null).With(member, value is int length ? new string('x', length) : value);

        CommandReply create = await CreateAsync(body.With("partyId", Guid.NewGuid()), "create");
        CommandReply update = await CommandAsync(Guid.NewGuid(), "update", 1, "update", body);

        Assert.All([create, update], reply => Assert.Equal(400, reply.Status));
        Assert.All([create, update], reply => Assert.Contains(code, PartyBodies.Codes(reply)));
    }

    [Fact]
    public async Task R_DOC_01_R_API_02_R_AUD_01_D_88_a_contact_is_changed_while_Active_deactivated_and_reactivated_with_one_audit_event_and_one_event_each()
    {
        Guid party = await PartyAsync("Lifecycle");
        Guid id = await IdAsync(CreateAsync(Contact(party, email: Email), "create"));

        CommandReply updated = await CommandAsync(id, "update", 1, "update", Contact(null, jobTitle: TestPersonalData.Name("Buyer")));
        CommandReply stale = await CommandAsync(id, "deactivate", 1, "stale");
        CommandReply unversioned = await _host.PostAsync($"{ContactsRoute}/{id}/deactivate", null, "unversioned", cancellationToken: Ct);
        CommandReply otherParty = await CommandAsync(id, "update", 2, "other-party", Contact(party));
        CommandReply reactivateActive = await CommandAsync(id, "reactivate", 2, "reactivate-active");
        CommandReply anonymiseActive = await CommandAsync(id, "anonymise", 2, "anonymise-active");
        CommandReply deactivated = await CommandAsync(id, "deactivate", 2, "deactivate");
        CommandReply updateInactive = await CommandAsync(id, "update", 3, "update-inactive", Contact(null));
        CommandReply deactivateInactive = await CommandAsync(id, "deactivate", 3, "deactivate-inactive");
        CommandReply reactivated = await CommandAsync(id, "reactivate", 3, "reactivate");

        Assert.True(updated.Status == 200, updated.Body);
        // The e-mail address was left out, so it is cleared.
        Assert.Null(updated.Json!["email"]);
        Assert.Equal((412, "version_stale"), (stale.Status, stale.Code));
        Assert.Equal(428, unversioned.Status);
        Assert.Equal((400, "contact_party_fixed"), (otherParty.Status, otherParty.Code));
        Assert.All([reactivateActive, anonymiseActive, updateInactive, deactivateInactive], reply => Assert.Equal((422, "R-DOC-01", "transition_not_allowed"), (reply.Status, reply.RuleId, reply.Code)));
        Assert.Equal((200, "Inactive"), (deactivated.Status, deactivated.Json!["status"]!.GetValue<string>()));
        Assert.Equal((200, "Active", 4L), (reactivated.Status, reactivated.Json!["status"]!.GetValue<string>(), reactivated.Json["version"]!.GetValue<long>()));
        Assert.Equal("CONTACT.CREATE,CONTACT.UPDATE,CONTACT.DEACTIVATE,CONTACT.REACTIVATE", await _host.ScalarAsync("SELECT string_agg(command_name, ',' ORDER BY occurred_at) FROM kernel.audit_event WHERE entity_id = @id", Ct, ("id", id)));
        Assert.Equal("CONTACT_CREATED,CONTACT_UPDATED,CONTACT_DEACTIVATED,CONTACT_REACTIVATED", await _host.ScalarAsync("SELECT string_agg(event_type, ',' ORDER BY occurred_at) FROM kernel.outbox_event WHERE aggregate_id = @id", Ct, ("id", id)));
        foreach (string verb in new[] { "deactivate", "reactivate", "anonymise" })
        {
            CommandReply missing = await CommandAsync(Guid.NewGuid(), verb, 1, $"missing-{verb}");
            Assert.Equal((404, "contact_not_found"), (missing.Status, missing.Code));
        }
    }

    [Fact]
    public async Task R_DOC_01_D_88_an_Inactive_or_anonymised_party_takes_no_CREATE_or_UPDATE_of_a_contact_and_every_other_command_goes_on()
    {
        Guid person = await PartyAsync("Status", "Person");
        Guid id = await IdAsync(CreateAsync(Contact(person), "create"));
        Assert.Equal(200, (await PartyBodies.CommandAsync(_host, person, "block", 1, "block", Ct)).Status);
        CommandReply blocked = await CommandAsync(id, "update", 1, "blocked-update", Contact(null));
        Guid erased = await IdAsync(CreateAsync(Contact(person), "blocked-create"));
        Assert.Equal(200, (await PartyBodies.CommandAsync(_host, person, "deactivate", 2, "party-deactivate", Ct)).Status);

        CommandReply create = await CreateAsync(Contact(person), "inactive-create");
        CommandReply update = await CommandAsync(id, "update", 2, "inactive-update", Contact(null));
        CommandReply deactivate = await CommandAsync(id, "deactivate", 2, "inactive-deactivate");
        CommandReply reactivate = await CommandAsync(id, "reactivate", 3, "inactive-reactivate");
        CommandReply deactivateOther = await CommandAsync(erased, "deactivate", 1, "inactive-deactivate-other");
        CommandReply anonymise = await CommandAsync(erased, "anonymise", 2, "inactive-anonymise");
        Assert.Equal(200, (await PartyBodies.CommandAsync(_host, person, "anonymise", 3, "party-anonymise", Ct)).Status);
        CommandReply anonymisedCreate = await CreateAsync(Contact(person), "anonymised-create");
        CommandReply unknown = await CreateAsync(Contact(Guid.NewGuid()), "unknown-create");

        Assert.All([create, update], reply => Assert.Equal((422, "R-DOC-01", "party_inactive"), (reply.Status, reply.RuleId, reply.Code)));
        Assert.All([blocked, deactivate, reactivate, deactivateOther, anonymise], reply => Assert.True(reply.Status == 200, reply.Body));
        Assert.Equal((422, "R-DOC-01", "party_anonymised"), (anonymisedCreate.Status, anonymisedCreate.RuleId, anonymisedCreate.Code));
        Assert.Equal((400, "party_unknown"), (unknown.Status, unknown.Code));
    }

    [Fact]
    public async Task R_MD_03_D_66_D_88_ANONYMISE_erases_an_Inactive_contact_of_a_company_with_its_job_title_and_every_kept_value_and_it_can_only_be_read_after()
    {
        // A company's own party takes contacts, and its contact is a person all the same.
        Guid id = await IdAsync(CreateAsync(Contact(Milestone1OrganisationFixture.CompanyPartyId, email: Email, jobTitle: TestPersonalData.Name("Buyer")), "create"));
        Assert.Equal(200, (await CommandAsync(id, "update", 1, "update", Contact(null, email: Email, jobTitle: TestPersonalData.Name("Head buyer")))).Status);
        Assert.Equal(200, (await CommandAsync(id, "deactivate", 2, "deactivate")).Status);

        CommandReply erased = await CommandAsync(id, "anonymise", 3, "anonymise");

        Assert.True(erased.Status == 200, erased.Body);
        Assert.Equal((Contacts.AnonymisedName, "Inactive", true, 4L), (erased.Json!["name"]!.GetValue<string>(), erased.Json["status"]!.GetValue<string>(), erased.Json["isAnonymised"]!.GetValue<bool>(), erased.Json["version"]!.GetValue<long>()));
        Assert.All(["email", "phone", "jobTitle"], member => Assert.Null(erased.Json[member]));
        // Three values of CREATE and the job title before and after UPDATE.
        Assert.Equal(5L, await _host.ScalarAsync("SELECT count(*) FROM kernel.personal_data_value WHERE entity_type = 'Contact' AND entity_id = @id AND value IS NULL AND erased_at IS NOT NULL", Ct, ("id", id)));
        Assert.Equal(0L, await _host.ScalarAsync("SELECT count(*) FROM kernel.personal_data_value WHERE entity_type = 'Contact' AND value IS NOT NULL", Ct));
        Assert.Equal("name,email,jobTitle", await _host.ScalarAsync("SELECT changes->'erasedFields'->>'after' FROM kernel.audit_event WHERE command_name = 'CONTACT.ANONYMISE' AND entity_id = @id", Ct, ("id", id)));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.outbox_event WHERE event_type = 'CONTACT_ANONYMISED' AND aggregate_id = @id", Ct, ("id", id)));

        foreach (string verb in new[] { "update", "deactivate", "reactivate", "anonymise" })
        {
            CommandReply refused = await CommandAsync(id, verb, 4, $"after-{verb}", verb == "update" ? Contact(null) : null);
            Assert.Equal((422, "R-DOC-01", "contact_anonymised"), (refused.Status, refused.RuleId, refused.Code));
        }

        Assert.Equal(200, (await _host.GetAsync($"{ContactsRoute}/{id}", cancellationToken: Ct)).Status);
    }

    [Fact]
    public async Task R_SEC_01_D_88_a_user_without_the_permissions_is_refused_every_contact_command_and_read()
    {
        Guid party = await PartyAsync("Permissions");
        Guid id = await IdAsync(CreateAsync(Contact(party), "create"));
        string clerk = TestUsers.ClerkSubject;
        List<CommandReply> refused =
        [
            await _host.PostAsync(ContactsRoute, Contact(party), "clerk-create", subject: clerk, cancellationToken: Ct),
            await _host.PostAsync($"{ContactsRoute}/{id}/update", Contact(null), "clerk-update", ifMatch: "\"1\"", subject: clerk, cancellationToken: Ct),
            await _host.GetAsync($"{ContactsRoute}/{id}", subject: clerk, cancellationToken: Ct),
            await _host.GetAsync($"{ContactsRoute}?partyId={party}", subject: clerk, cancellationToken: Ct),
        ];
        foreach (string verb in new[] { "deactivate", "reactivate", "anonymise" })
        {
            refused.Add(await _host.PostAsync($"{ContactsRoute}/{id}/{verb}", null, $"clerk-{verb}", ifMatch: "\"1\"", subject: clerk, cancellationToken: Ct));
        }

        Assert.All(refused, reply => Assert.Equal(403, reply.Status));
        Assert.Equal(1L, await _host.ScalarAsync("SELECT count(*) FROM kernel.contact WHERE version = 1", Ct));
    }
}
