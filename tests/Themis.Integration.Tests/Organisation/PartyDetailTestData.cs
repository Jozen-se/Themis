using Themis.Integration.Tests.Pipeline;

namespace Themis.Integration.Tests.Organisation;

/// <summary>
/// The request bodies of the address and contact commands (milestone 3 step 3, D-88). Every classified text but a postal code carries the
/// D-66 sentinel; a postal code is compared by its key, so the tests that need a match give it plainly.
/// </summary>
internal static class PartyDetailBodies
{
    public const string AddressesRoute = "/v1/kernel/addresses";
    public const string ContactsRoute = "/v1/kernel/contacts";

    public static readonly string Line1 = TestPersonalData.Name("Storgatan 1");
    public static readonly string ContactName = TestPersonalData.Name("Kim Berg");

    public static string[] Legal { get; } = ["Legal"];

    public static string[] ShipTo { get; } = ["ShipTo"];

    public static Dictionary<string, object?> Address(Guid? party, string[]? purposes = null, string postalCode = "111 22", string validFrom = "2026-01-01", string? validTo = null, bool overrideDuplicate = false, string? overrideReason = null)
    {
        Dictionary<string, object?> body = new(StringComparer.Ordinal)
        {
            ["purposes"] = purposes ?? Legal,
            ["attention"] = null,
            ["line1"] = Line1,
            ["line2"] = null,
            ["postalCode"] = postalCode,
            ["city"] = TestPersonalData.Name("Stockholm"),
            ["region"] = null,
            ["countryCode"] = "SE",
            ["validFrom"] = validFrom,
            ["validTo"] = validTo,
            ["overrideDuplicate"] = overrideDuplicate,
            ["overrideReason"] = overrideReason,
        };
        if (party is { } id)
        {
            body["partyId"] = id;
        }

        return body;
    }

    public static Dictionary<string, object?> Contact(Guid? party, string? name = null, string? email = null, string? phone = null, string? jobTitle = null, string[]? purposes = null)
    {
        Dictionary<string, object?> body = new(StringComparer.Ordinal) { ["name"] = name ?? ContactName, ["email"] = email, ["phone"] = phone, ["jobTitle"] = jobTitle, ["purposes"] = purposes };
        if (party is { } id)
        {
            body["partyId"] = id;
        }

        return body;
    }

    /// <summary>The body with one member replaced.</summary>
    public static Dictionary<string, object?> With(this Dictionary<string, object?> body, string member, object? value) => new(body, StringComparer.Ordinal) { [member] = value };

    public static Task<CommandReply> CreateAddressAsync(PipelineTestHost host, object body, string key, CancellationToken cancellationToken) =>
        host.PostAsync(AddressesRoute, body, key, cancellationToken: cancellationToken);

    public static Task<CommandReply> CreateContactAsync(PipelineTestHost host, object body, string key, CancellationToken cancellationToken) =>
        host.PostAsync(ContactsRoute, body, key, cancellationToken: cancellationToken);

    /// <summary>A command on an existing address or contact, on the version.</summary>
    public static Task<CommandReply> ChangeAsync(PipelineTestHost host, string route, Guid id, string verb, long version, object? body, string key, CancellationToken cancellationToken) =>
        host.PostAsync($"{route}/{id}/{verb}", body, key, ifMatch: $"\"{version}\"", cancellationToken: cancellationToken);

    /// <summary>The id of a record a CREATE answered with 200.</summary>
    public static async Task<Guid> IdAsync(Task<CommandReply> create)
    {
        CommandReply reply = await create;
        Assert.True(reply.Status == 200, reply.Body);
        return reply.Json!["id"]!.GetValue<Guid>();
    }

    /// <summary>The party's stored postal key (R-MD-01, D-88), or null.</summary>
    public static async Task<string?> PostalKeyAsync(PipelineTestHost host, Guid party, CancellationToken cancellationToken) =>
        await host.ScalarAsync("SELECT duplicate_key_postal FROM kernel.party WHERE id = @id", cancellationToken, ("id", party)) as string;
}
