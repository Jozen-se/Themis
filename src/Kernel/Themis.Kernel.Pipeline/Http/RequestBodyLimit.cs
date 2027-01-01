using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Http.Metadata;
using Themis.Kernel.Contracts.Commands;
using Themis.Kernel.Primitives;

namespace Themis.Kernel.Pipeline.Http;

/// <summary>The endpoint metadata that gives one route its own request limit (D-89); every other route keeps the host's.</summary>
internal sealed record RequestBodyLimit(long? MaxRequestBodySize) : IRequestSizeLimitMetadata
{
    internal const string TooLarge = "request_body_too_large";

    /// <summary>
    /// The largest declared body whose bytes the server still takes and throws away after it refused the request, 64 MiB. A client that
    /// sends the whole body before it reads the answer then gets the 400. Above it the server answers and closes the connection at once,
    /// and such a client may see a broken connection instead of the answer.
    /// </summary>
    internal const long MaxDiscardedBytes = 67_108_864;

    /// <summary>
    /// The 400 of a request whose declared length is above the limit in force, before anything is read; null when it is not. The limit is
    /// raised to the declared length for a body the server discards: this request reads nothing, so the server drains it when the answer is
    /// written, for a few seconds at most, and never keeps it. A server without limits, such as the in-memory one of the tests, has no such answer.
    /// </summary>
    public static CommandResponse? Refuse(HttpContext http, CorrelationId correlationId)
    {
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is not { MaxRequestBodySize: { } limit } feature || http.Request.ContentLength is not { } length || length <= limit)
        {
            return null;
        }

        if (length <= MaxDiscardedBytes && !feature.IsReadOnly)
        {
            feature.MaxRequestBodySize = length;
        }

        return Refusal(correlationId);
    }

    /// <summary>The same answer for a body without a declared length, which the server finds too large while it reads.</summary>
    public static CommandResponse Refusal(CorrelationId correlationId) =>
        ProblemDetailsBody.Http(StatusCodes.Status400BadRequest, TooLarge, null, "The request body is larger than this route accepts.", correlationId);
}
