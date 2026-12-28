using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using Themis.Integration.Tests.Pipeline;

namespace Themis.Integration.Tests.Hardening;

/// <summary>
/// A command sent with a content type that is not JSON (second retest, F2-4; R-API-03, D-77): 415 with the problem body every other
/// refusal has, after the 401 and before every 400. Routing refuses it; the pipeline writes the body, and for no other status.
/// </summary>
[Collection(PostgresTestGroup.Name)]
[Trait("Category", "Integration")]
public sealed class ContentTypeTests : IAsyncLifetime
{
    private const string Items = "/v1/kernel/items";
    private const string Correlation = "f2-4-content-type";

    private readonly PostgresFixture _db;
    private PipelineTestHost _host = null!;

    public ContentTypeTests(PostgresFixture db)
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
        await _db.TruncateAsync(CancellationToken.None);
        await _host.DisposeAsync();
    }

    [Theory]
    [InlineData("text/plain")]
    [InlineData("application/xml")]
    [InlineData("application/x-www-form-urlencoded")]
    [InlineData("nonsense")]
    public async Task R_API_03_D_77_a_command_with_a_content_type_other_than_JSON_is_415_unsupported_media_type_with_problem_details_and_nothing_is_stored(string contentType)
    {
        Answer answer = await SendAsync(HttpMethod.Post, Items, contentType);

        Assert.Equal((415, "application/problem+json"), (answer.Status, answer.ContentType));
        JsonNode expected = JsonNode.Parse(
            $$$"""
            {"type":"about:blank","title":"Unsupported Media Type","status":415,"detail":"The request body must be application/json.",
             "code":"unsupported_media_type","correlationId":"{{{Correlation}}}",
             "errors":[{"code":"unsupported_media_type","message":"The request body must be application/json.","details":{}}]}
            """)!;
        Assert.True(JsonNode.DeepEquals(expected, JsonNode.Parse(answer.Body)), answer.Body);
        Assert.Equal(0L, await _host.CountAsync("kernel.idempotency_record", Ct));
    }

    [Fact]
    public async Task R_API_03_D_77_the_415_comes_after_the_401_of_a_missing_token_and_before_the_400_of_a_missing_Idempotency_Key()
    {
        Answer anonymous = await SendAsync(HttpMethod.Post, Items, "text/plain", token: false);
        Assert.Equal((401, "authentication_required"), (anonymous.Status, anonymous.Code));

        Answer withoutKey = await SendAsync(HttpMethod.Post, Items, "text/plain", key: false);
        Assert.Equal((415, "unsupported_media_type"), (withoutKey.Status, withoutKey.Code));
    }

    [Fact]
    public async Task R_API_03_D_77_a_command_with_a_body_and_no_content_type_stays_400_request_body_invalid()
    {
        Answer answer = await SendAsync(HttpMethod.Post, Items, contentType: null);

        Assert.Equal((400, "request_body_invalid"), (answer.Status, answer.Code));
    }

    [Fact]
    public async Task R_API_03_the_404_of_an_unknown_path_and_the_405_of_another_method_keep_their_empty_bodies()
    {
        Answer unknown = await SendAsync(HttpMethod.Post, "/v1/kernel/no-such-path", "application/json");
        Assert.Equal((404, null, string.Empty), (unknown.Status, unknown.ContentType, unknown.Body));

        Answer method = await SendAsync(HttpMethod.Put, Items, "application/json");
        Assert.Equal((405, null, string.Empty), (method.Status, method.ContentType, method.Body));
    }

    private sealed record Answer(int Status, string? ContentType, string Body)
    {
        public string? Code => Body.Length == 0 ? null : JsonNode.Parse(Body)!["code"]?.GetValue<string>();
    }

    private async Task<Answer> SendAsync(HttpMethod method, string path, string? contentType, bool token = true, bool key = true)
    {
        using HttpRequestMessage request = new(method, path) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes("""{"itemNumber":"F2-4"}""")) };
        if (contentType is not null)
        {
            request.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
        }

        request.Headers.Add("X-Correlation-Id", Correlation);
        if (key)
        {
            request.Headers.Add("Idempotency-Key", "f2-4");
        }

        if (token)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", PipelineTestHost.TokenFor());
        }

        using HttpResponseMessage response = await _host.Client.SendAsync(request, Ct);
        return new((int)response.StatusCode, response.Content.Headers.ContentType?.MediaType, await response.Content.ReadAsStringAsync(Ct));
    }
}
