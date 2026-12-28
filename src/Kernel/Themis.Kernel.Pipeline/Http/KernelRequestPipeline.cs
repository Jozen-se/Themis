using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Themis.Kernel.Contracts.Commands;

namespace Themis.Kernel.Pipeline.Http;

/// <summary>
/// The order every host applies to a request before its endpoints (RR-72): the correlation id first, so its logging
/// scope surrounds the exception handler, then the exception handler. The log line of an unhandled exception and the
/// 500 problem body therefore both carry the request's correlation id (D-25), as every other answer does. Then
/// authentication and authorization, in this fixed place for every host (RR-71): the fallback policy answers an
/// anonymous request with the shared 401 before the endpoint runs. Last, inside all of these, the body of a 415 (F2-4).
/// </summary>
internal static class KernelRequestPipeline
{
    internal const string UnsupportedMediaType = "unsupported_media_type";

    /// <summary>Problem details written by the framework (the 500 of an unhandled exception among them) carry correlationId like the pipeline's own (R-API-03).</summary>
    public static IServiceCollection AddKernelProblemDetails(this IServiceCollection services) =>
        services.AddProblemDetails(options => options.CustomizeProblemDetails = context =>
            context.ProblemDetails.Extensions["correlationId"] = CorrelationIdMiddleware.Of(context.HttpContext).Value);

    public static IApplicationBuilder UseKernelRequestPipeline(this IApplicationBuilder app)
    {
        app.UseCorrelationId();
        app.UseExceptionHandler();
        app.UseAuthentication();
        app.UseAuthorization();
        app.UseStatusCodePages(WriteUnsupportedMediaTypeAsync);
        return app;
    }

    /// <summary>
    /// The 415 of a command sent with a content type other than JSON (R-API-03, D-77, F2-4). Routing refuses it before the command's endpoint
    /// runs, because the endpoint accepts application/json only, and writes no body. Every other status is left as it is.
    /// </summary>
    private static async Task WriteUnsupportedMediaTypeAsync(StatusCodeContext context)
    {
        HttpContext http = context.HttpContext;
        if (http.Response.StatusCode != StatusCodes.Status415UnsupportedMediaType)
        {
            return;
        }

        CommandResponse response = ProblemDetailsBody.Http(StatusCodes.Status415UnsupportedMediaType, UnsupportedMediaType, null,
            $"The request body must be {CommandResponse.JsonContentType}.", CorrelationIdMiddleware.Of(http));
        http.Response.ContentType = response.ContentType + "; charset=utf-8";
        await http.Response.WriteAsync(response.Body, http.RequestAborted);
    }
}
