using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Themis.Host;

namespace Themis.Kernel.Tests.Pipeline;

/// <summary>
/// The size of a request body on Themis.Host itself, on a real Kestrel listener because the in-memory test server has no limit (milestone 3
/// step 4; D-89): 400 request_body_too_large on every command route, a limit of its own for ATTACHMENT.CREATE, and the bound up to which the
/// server still takes what a refused client sends. No database: a body of an allowed size is a JSON array, which is refused once it was read.
/// </summary>
[Collection(HostTestGroup.Name)]
[Trait("Category", "Unit")]
public sealed class RequestBodyLimitTests : IDisposable
{
    private const string Attachments = "/v1/kernel/attachments";
    private const string Items = "/v1/kernel/items";
    private const string Issuer = "https://test-issuer.themis.local";
    private const string Key = "dGhpcy1pcy1hLXRlc3Qta2V5LW9mLWF0LWxlYXN0LTMyLWJ5dGVzLWxvbmc=";

    /// <summary>Kestrel's own default, which every route but one keeps.</summary>
    private const int HostLimit = 30_000_000;
    private const int AttachmentLimit = 33_554_432;
    private const int DiscardBound = 67_108_864;

    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;

    public RequestBodyLimitTests()
    {
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("ConnectionStrings:Themis", "Host=localhost;Port=1;Database=themis;Username=themis_app;Password=none");
            builder.UseSetting("Identity:TestIssuer:Issuer", Issuer);
            builder.UseSetting("Identity:TestIssuer:SigningKey", Key);
        });
        // A free port: Kestrel's default would be 5000.
        _factory.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        _client = _factory.CreateClient();
    }

    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public void Dispose()
    {
        _client.Dispose();
        _factory.Dispose();
    }

    [Theory]
    [InlineData(Items, HostLimit, false, "request_body_invalid")]
    [InlineData(Items, HostLimit + 1, false, "request_body_too_large")]
    [InlineData(Items, HostLimit + 1, true, "request_body_too_large")]
    [InlineData(Attachments, HostLimit + 1, false, "request_body_invalid")]
    [InlineData(Attachments, AttachmentLimit, false, "request_body_invalid")]
    [InlineData(Attachments, AttachmentLimit + 1, false, "request_body_too_large")]
    [InlineData(Attachments, AttachmentLimit + 1, true, "request_body_too_large")]
    public async Task D_89_a_body_above_the_limit_of_its_route_is_400_request_body_too_large_with_and_without_a_declared_length(string route, int length, bool chunked, string code)
    {
        using HttpRequestMessage request = new(HttpMethod.Post, route) { Content = new ByteArrayContent(JsonArray(length)) };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Token());
        request.Headers.Add("Idempotency-Key", "limit");
        request.Headers.TransferEncodingChunked = chunked;

        using HttpResponseMessage response = await _client.SendAsync(request, Ct);

        JsonNode body = JsonNode.Parse(await response.Content.ReadAsStringAsync(Ct))!;
        Assert.Equal((HttpStatusCode.BadRequest, code, null), (response.StatusCode, body["code"]!.GetValue<string>(), body["ruleId"]?.GetValue<string>()));
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType!.MediaType);
    }

    [Fact]
    public async Task D_89_up_to_64_MiB_the_server_takes_a_refused_body_from_a_client_that_sends_it_whole_and_the_connection_goes_on()
    {
        using TcpClient client = await ConnectAsync();
        NetworkStream stream = client.GetStream();

        await stream.WriteAsync(Head(DiscardBound), Ct);
        await SendZerosAsync(stream, DiscardBound);
        string refused = await ReadAnswerAsync(stream);
        await stream.WriteAsync(Head(2), Ct);
        await stream.WriteAsync("[]"u8.ToArray(), Ct);
        string next = await ReadAnswerAsync(stream);

        Assert.StartsWith("HTTP/1.1 400", refused, StringComparison.Ordinal);
        Assert.Contains("request_body_too_large", refused, StringComparison.Ordinal);
        Assert.StartsWith("HTTP/1.1 400", next, StringComparison.Ordinal);
        Assert.Contains("request_body_invalid", next, StringComparison.Ordinal);
    }

    [Fact]
    public async Task D_89_above_64_MiB_the_server_answers_at_once_and_closes_the_connection_without_taking_the_body()
    {
        using TcpClient client = await ConnectAsync();
        NetworkStream stream = client.GetStream();

        // Nothing of the body is sent: the answer and the end of the stream come from the declared length alone.
        await stream.WriteAsync(Head(DiscardBound + 1L), Ct);
        string refused = await ReadAnswerAsync(stream);
        Stopwatch waited = Stopwatch.StartNew();
        await AssertClosedAsync(stream);

        Assert.StartsWith("HTTP/1.1 400", refused, StringComparison.Ordinal);
        Assert.Contains("request_body_too_large", refused, StringComparison.Ordinal);
        Assert.True(waited.Elapsed < TimeSpan.FromSeconds(2), $"The connection was closed only after {waited.Elapsed}.");
    }

    [Fact]
    public async Task D_89_within_64_MiB_the_server_waits_only_some_seconds_for_a_refused_body_that_does_not_come()
    {
        using TcpClient client = await ConnectAsync();
        NetworkStream stream = client.GetStream();

        await stream.WriteAsync(Head(DiscardBound), Ct);
        string refused = await ReadAnswerAsync(stream);
        Stopwatch waited = Stopwatch.StartNew();
        await AssertClosedAsync(stream);

        Assert.Contains("request_body_too_large", refused, StringComparison.Ordinal);
        Assert.InRange(waited.Elapsed, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(20));
    }

    private static byte[] JsonArray(int length)
    {
        byte[] body = new byte[length];
        Array.Fill(body, (byte)' ');
        body[0] = (byte)'[';
        body[^1] = (byte)']';
        return body;
    }

    private static string Token() => new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
    {
        Issuer = Issuer,
        Audience = "themis-api",
        Subject = new ClaimsIdentity([new Claim("sub", "listener-test")]),
        Expires = TimeProvider.System.GetUtcNow().UtcDateTime.AddHours(1),
        SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(Convert.FromBase64String(Key)), SecurityAlgorithms.HmacSha256),
    });

    private async Task<TcpClient> ConnectAsync()
    {
        TcpClient client = new();
        await client.ConnectAsync(IPAddress.Loopback, _client.BaseAddress!.Port, Ct);
        return client;
    }

    private static byte[] Head(long length) => Encoding.ASCII.GetBytes(
        $"POST {Items} HTTP/1.1\r\nHost: localhost\r\nAuthorization: Bearer {Token()}\r\nIdempotency-Key: raw\r\nContent-Type: application/json\r\nContent-Length: {length.ToString(CultureInfo.InvariantCulture)}\r\n\r\n");

    private static async Task SendZerosAsync(NetworkStream stream, int length)
    {
        byte[] block = new byte[1_048_576];
        for (int sent = 0; sent < length; sent += block.Length)
        {
            await stream.WriteAsync(block.AsMemory(0, Math.Min(block.Length, length - sent)), Ct);
        }
    }

    /// <summary>The server ends the connection, in order or with a reset, and sends nothing more.</summary>
    private static async Task AssertClosedAsync(NetworkStream stream)
    {
        try
        {
            Assert.Equal(0, await stream.ReadAsync(new byte[1], Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(30), Ct));
        }
        catch (IOException exception) when (exception.InnerException is SocketException { SocketErrorCode: SocketError.ConnectionReset })
        {
        }
    }

    /// <summary>One answer with its body, by its Content-Length or its last chunk.</summary>
    private static async Task<string> ReadAnswerAsync(NetworkStream stream)
    {
        StringBuilder answer = new();
        byte[] buffer = new byte[4096];
        while (!IsWhole(answer.ToString()))
        {
            int read = await stream.ReadAsync(buffer, Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(30), Ct);
            Assert.True(read > 0, $"The connection ended inside an answer: {answer}");
            answer.Append(Encoding.UTF8.GetString(buffer, 0, read));
        }

        return answer.ToString();
    }

    private static bool IsWhole(string answer)
    {
        int end = answer.IndexOf("\r\n\r\n", StringComparison.Ordinal);
        if (end < 0)
        {
            return false;
        }

        string? declared = answer[..end].Split("\r\n").FirstOrDefault(line => line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase));
        return declared is null
            ? answer.EndsWith("0\r\n\r\n", StringComparison.Ordinal)
            : Encoding.UTF8.GetByteCount(answer[(end + 4)..]) >= int.Parse(declared.Split(':')[1], CultureInfo.InvariantCulture);
    }
}
