using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.Extensions.Options;
using Protostar.Registry.Api.Configurations;
using Protostar.Registry.Api.Memory;
using Protostar.Registry.Api.Sessions;
using Protostar.Registry.Api.Skills;

namespace Protostar.Registry.Api.Infrastructure;

/// <summary>The largest request bodies the upload routes take, section <c>UploadLimits</c> (registry#254).</summary>
/// <remarks>
/// <para>
/// Each defaults to the bound the registry always had, so a registry that sets none behaves as before. A deployment behind a
/// smaller front door lowers them: AWS Lambda takes at most 6 MB a buffered request, and a binary body arrives base64-encoded,
/// so about 4.5 MB of raw bytes fit (ADR 0015, <c>docs/explanation/lambda-settings.md</c>). The served ones are advertised in
/// <c>/v1/meta</c>'s <c>limits</c>, so a client sizes its requests to fit.
/// </para>
/// <para>
/// A request whose <c>Content-Length</c> is over its route's limit is refused with <c>413</c> and a problem before its body is
/// read (<see cref="UploadLimitMiddleware"/>). One without a length (chunked) is cut off by the server's body size limit, which
/// follows these settings through <see cref="UploadLimit"/>.
/// </para>
/// </remarks>
public sealed class UploadLimitOptions
{
    public const string Section = "UploadLimits";

    /// <summary>
    /// The largest memory push body (<c>POST /v1/memory</c>), its files base64-encoded, in bytes: by default room for the most files
    /// a push may carry at the largest file size. Served as <c>memoryRequestBytes</c>.
    /// </summary>
    public long MemoryRequestBytes { get; set; } = MemoryLimits.MaxRequestBytes;

    /// <summary>
    /// The largest transcript chunk body as sent (<c>POST /v1/transcripts/.../content</c>), compressed or not, in bytes: 16 MiB by
    /// default, and never more, since a chunk is at most <see cref="Transcript.MaxChunkBytes"/> uncompressed whatever this says.
    /// Served as <c>transcriptChunkBytes</c>.
    /// </summary>
    public int TranscriptChunkBytes { get; set; } = Transcript.MaxChunkBytes;

    /// <summary>
    /// The largest skill push body (<c>POST /v1/skills</c>, multipart), in bytes: by default the largest skill version and 1 MiB of
    /// framing. Served as <c>skillRequestBytes</c>, the size a client keeps a bulk push under too.
    /// </summary>
    public long SkillRequestBytes { get; set; } = SkillSizePolicy.MaxVersionBytes + (1024 * 1024);

    /// <summary>The largest bulk skill push body (<c>POST /v1/skills/bulk</c>), in bytes: 100 MiB by default. Not served.</summary>
    public long SkillBulkRequestBytes { get; set; } = 100L * 1024 * 1024;

    /// <summary>
    /// The largest configuration document body (<c>POST /v1/configurations</c>, <c>/v1/snapshots</c> and <c>/v1/snapshots/diff</c>),
    /// its files base64-encoded, in bytes: by default the largest document and 1 MiB for the JSON around it. Served as
    /// <c>configurationRequestBytes</c>.
    /// </summary>
    public long ConfigurationRequestBytes { get; set; } = (ConfigurationSizePolicy.MaxDocumentBytes * 4 / 3) + (1024 * 1024);

    /// <summary>Why these settings cannot be served, or <c>null</c> when they can.</summary>
    public string? Problem() =>
        MemoryRequestBytes <= 0 || SkillRequestBytes <= 0 || SkillBulkRequestBytes <= 0 || ConfigurationRequestBytes <= 0
            ? "UploadLimits:MemoryRequestBytes, SkillRequestBytes, SkillBulkRequestBytes and ConfigurationRequestBytes must be positive."
            : TranscriptChunkBytes <= 0 || TranscriptChunkBytes > Transcript.MaxChunkBytes
                ? $"UploadLimits:TranscriptChunkBytes must be from 1 to {Transcript.MaxChunkBytes}."
                : null;
}

/// <summary>An upload route's limit, as endpoint metadata: what the route refuses above, and the problem it answers with.</summary>
/// <remarks>
/// It is also the route's <see cref="IRequestSizeLimitMetadata"/>, so the server's body size limit for the route follows the setting:
/// <see cref="MaxRequestBodySize"/> is the limit plus <paramref name="slack"/>, for a route that reads its body itself and refuses a
/// chunked one past the limit with its own problem.
/// </remarks>
/// <param name="maxBytes">The largest body, in bytes, as sent.</param>
/// <param name="problemType">The problem <c>type</c> of the route's own size refusal, or <c>null</c> for the default.</param>
/// <param name="what">What the body is, for the problem's title, such as <c>a memory push</c>.</param>
/// <param name="slack">Bytes the server's body size limit allows past <paramref name="maxBytes"/>.</param>
public sealed class UploadLimit(long maxBytes, string? problemType, string what, long slack = 0) : IRequestSizeLimitMetadata
{
    /// <summary>The largest body, in bytes, as sent.</summary>
    public long MaxBytes { get; } = maxBytes;

    /// <summary>The problem <c>type</c> of a refusal, or <c>null</c> for the default.</summary>
    public string? ProblemType { get; } = problemType;

    /// <inheritdoc />
    public long? MaxRequestBodySize { get; } = maxBytes + slack;

    /// <summary>The refusal's title for a body of <paramref name="length"/> bytes.</summary>
    public string Title(long length) => $"The body of {what} may be at most {MaxBytes} bytes; this one is {length}.";
}

/// <summary>Sets upload routes' limits from <see cref="UploadLimitOptions"/>.</summary>
public static class UploadLimitExtensions
{
    /// <summary>This registry's upload limits, read once as the routes are mapped.</summary>
    public static UploadLimitOptions UploadLimits(this IEndpointRouteBuilder endpoints) =>
        endpoints.ServiceProvider.GetRequiredService<IOptions<UploadLimitOptions>>().Value;

    /// <summary>Limits the route's request body to <paramref name="maxBytes"/>, refused with <c>413</c> and <paramref name="problemType"/>.</summary>
    public static TBuilder WithUploadLimit<TBuilder>(this TBuilder builder, long maxBytes, string? problemType, string what, long slack = 0)
        where TBuilder : IEndpointConventionBuilder =>
        builder.WithMetadata(new UploadLimit(maxBytes, problemType, what, slack));

    /// <summary>Refuses a request over its route's <see cref="UploadLimit"/> before its body is read (<see cref="UploadLimitMiddleware"/>).</summary>
    public static IApplicationBuilder UseUploadLimits(this IApplicationBuilder app) => app.Use(UploadLimitMiddleware.InvokeAsync);
}

/// <summary>Refuses a request whose <c>Content-Length</c> is over its route's <see cref="UploadLimit"/>, with <c>413</c> and the route's problem.</summary>
/// <remarks>
/// It runs after authorization, so a caller who may not use the route hears that first, and before the endpoint, so the body is
/// never read. A request without a length is left to the server's body size limit and the route's own checks.
/// </remarks>
public static class UploadLimitMiddleware
{
    public static Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        if (context.GetEndpoint()?.Metadata.GetMetadata<UploadLimit>() is { } limit &&
            context.Request.ContentLength is long length && length > limit.MaxBytes)
        {
            return Results.Problem(statusCode: StatusCodes.Status413PayloadTooLarge, title: limit.Title(length), type: limit.ProblemType)
                .ExecuteAsync(context);
        }

        return next(context);
    }
}
