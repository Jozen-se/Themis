using System.Text.Json;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Documents;
using Themis.Kernel.Contracts.MasterData;
using Themis.Kernel.Contracts.Organisation;
using Themis.Kernel.Contracts.Settings;
using Themis.Kernel.Pipeline.Dispatch;
using Themis.Kernel.Pipeline.Json;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Tests.Pipeline;

/// <summary>Command metadata (R-SEC-01, P-04), the request hash (R-API-04) and the advisory lock key (R-API-01).</summary>
[Trait("Category", "Unit")]
public sealed class DispatchSupportTests
{
    [Command("ITEM.CREATE")]
    private sealed record CreateItem(string Number, decimal Weight) : ICommand<Guid>;

    [Command("ITEM.UPDATE")]
    private sealed record UpdateItem(Guid Id, long ExpectedVersion, string Number) : ICommand<Guid>, IVersionedCommand;

    private sealed record Unnamed(string Number) : ICommand<Guid>;

    [Fact]
    public void R_SEC_01_the_command_attribute_is_the_permission_code_split_into_type_and_verb()
    {
        CommandMetadata metadata = CommandMetadata.For(typeof(CreateItem));

        Assert.Equal("ITEM.CREATE", metadata.Name);
        Assert.Equal("ITEM", metadata.TypeCode);
        Assert.Equal("CREATE", metadata.Verb);
        Assert.False(metadata.IsVersioned);
        Assert.True(CommandMetadata.For(typeof(UpdateItem)).IsVersioned);
    }

    [Fact]
    public void R_SEC_01_a_command_without_the_attribute_cannot_be_dispatched()
    {
        Assert.Throws<InvalidOperationException>(() => CommandMetadata.For(typeof(Unnamed)));
    }

    [Theory]
    [InlineData("item.create")]
    [InlineData("ITEM")]
    [InlineData("ITEM.CREATE.NOW")]
    [InlineData("Item.Create")]
    public void P_04_permission_codes_are_TYPE_dot_COMMAND(string code)
    {
        Assert.Throws<ArgumentException>(() => new CommandAttribute(code));
    }

    [Fact]
    public void R_API_04_the_request_hash_depends_on_the_values_and_the_command_type_only()
    {
        string first = RequestHash.Compute(new CreateItem("A-1", 1.5m), null);
        string same = RequestHash.Compute(new CreateItem("A-1", 1.50m), null);
        string other = RequestHash.Compute(new CreateItem("A-1", 1.51m), null);

        Assert.Equal(64, first.Length);
        Assert.NotEqual(first, same);
        Assert.NotEqual(first, other);
        Assert.Equal(first, RequestHash.Compute(new CreateItem("A-1", 1.5m), null));
        Assert.NotEqual(RequestHash.Compute(new UpdateItem(Guid.Empty, 1, "A-1"), 1), RequestHash.Compute(new CreateItem("A-1", 1.5m), null));
    }

    [Fact]
    public void R_API_04_D_89_the_content_of_a_file_counts_by_its_bytes_and_a_text_that_is_not_base64_as_one_value()
    {
        string first = RequestHash.Compute(Attachment("JVBERi0xLjcK"), null);

        Assert.Equal(first, RequestHash.Compute(Attachment("JVBE\\r\\n Ri0xLjcK"), null));
        Assert.Equal(first, RequestHash.Compute(Attachment("\\u004AVBERi0xLjcK"), null));
        Assert.NotEqual(first, RequestHash.Compute(Attachment("JVBERi0xLjYK"), null));
        Assert.NotEqual(first, RequestHash.Compute(Attachment("JVBERi0xLjcK=x"), null));
        Assert.Equal(RequestHash.Compute(Attachment("x"), null), RequestHash.Compute(Attachment("y"), null));

        static CreateAttachment Attachment(string content) =>
            JsonSerializer.Deserialize<CreateAttachment>($$"""{"ownerType": "Lot", "fileName": "a.pdf", "mediaType": "application/pdf", "classification": "Internal", "content": "{{content}}"}""", ThemisJson.Options)!;
    }

    /// <summary>
    /// The stored fingerprints of four fixed requests, computed by the code of main 022b6a7, before milestone 3 step 4. One that moves makes every
    /// stored idempotency record of its command a 422 for a client that repeats its request across an upgrade. A command that gains a member moves its
    /// own on purpose: say so in the operations notes of that release, and only then change the value here.
    /// </summary>
    [Fact]
    public void R_API_04_the_request_hash_of_an_existing_command_stays_what_an_earlier_release_stored()
    {
        Assert.Equal("88e396e7190bc444a66bfd90e0ef177c170ace7a64183d5dd4339ab519d923a1", Hash<SetSetting>("""{"key": "document.max_lines", "level": "Installation", "value": "50", "expectedVersion": 0}""", 0));
        Assert.Equal("c595147ec2a82d355d49fda64fca1b469a2a8f9b121d460fe1098caaa7661e5a", Hash<CreateParty>("""{"partyType": "Organisation", "name": "Skruv & Bult \u00e5", "countryCode": "SE", "isSoleTrader": false}""", null));
        Assert.Equal("646d438c534a9b059e3ed6c5076765bbd28ef5d03a006fe3c0b08658b47971f7", Hash<UpdateItemUnit>("""{"id": "11111111-1111-4111-8111-111111111111", "factorToBase": "12.50", "purposes": ["Purchase"], "expectedVersion": 3}""", 3));
        Assert.Equal("9e747caba0d4aff8d99abc85b2a47338e8e7883c9125b95c62b4105a3127c5d5", Hash<CreateInventoryAdjustment>("""{"companyId": "22222222-2222-4222-8222-222222222222", "documentDate": "2026-06-15", "reasonCode": "CountDifference", "lines": [{"lineNumber": 1, "itemId": "33333333-3333-4333-8333-333333333333", "quantity": "10.5", "stockStatus": "Available", "enteredUnitCost": "2.00"}]}""", null));

        static string Hash<TCommand>(string body, long? expectedVersion) => RequestHash.Compute(JsonSerializer.Deserialize<TCommand>(body, ThemisJson.Options)!, expectedVersion);
    }

    [Fact]
    public void R_API_04_the_request_hash_includes_the_If_Match_version()
    {
        UpdateItem command = new(Guid.Empty, 1, "A-1");

        Assert.NotEqual(RequestHash.Compute(command, 1), RequestHash.Compute(command, 2));
        Assert.Equal(RequestHash.Compute(command, 1), RequestHash.Compute(command, 1));
    }

    [Fact]
    public void R_API_01_the_advisory_lock_key_is_stable_per_user_and_key_and_differs_between_users()
    {
        UserId alice = new(Guid.Parse("11111111-1111-4111-8111-111111111111"));
        UserId bob = new(Guid.Parse("22222222-2222-4222-8222-222222222222"));
        IdempotencyKey key = IdempotencyKey.From("order-1");

        Assert.Equal(AdvisoryLockKey.For(alice, key), AdvisoryLockKey.For(alice, key));
        Assert.NotEqual(AdvisoryLockKey.For(alice, key), AdvisoryLockKey.For(bob, key));
        Assert.NotEqual(AdvisoryLockKey.For(alice, key), AdvisoryLockKey.For(alice, IdempotencyKey.From("order-2")));
    }
}
