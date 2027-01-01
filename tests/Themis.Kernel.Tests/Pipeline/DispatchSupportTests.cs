using System.Text.Json;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Contracts.Documents;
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
