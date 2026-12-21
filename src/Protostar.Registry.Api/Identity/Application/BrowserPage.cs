using System.Net.Mime;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Encodings.Web;
using Microsoft.Net.Http.Headers;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Api.Identity;

/// <summary>The frame of every page the registry shows in a browser: its headers, its document and its style file (ADR 0017 section 9).</summary>
/// <remarks>
/// <para>
/// A page gives <see cref="Render"/> a title and a body. <see cref="Policy"/> refuses anything inline, so a body has no
/// <c>style</c> attribute, no <c>style</c> or <c>script</c> element with content, and no event handler attribute. Styles go in
/// <c>Identity/Assets/pages.css</c>. A page that needs a script gets it as a file: put it in <c>Identity/Assets</c>, name it in
/// <see cref="Assets"/>, and have the body load it with <c>&lt;script src="/assets/NAME" defer&gt;&lt;/script&gt;</c>. Every page works
/// without its script, or says what does.
/// </para>
/// <para>
/// The policy deliberately has no <c>form-action</c>: approving a client, and later a sign-in that ends in a form, redirects to
/// the client (claude.ai, or the CLI's loopback address), and browsers may apply <c>form-action</c> to that redirect.
/// </para>
/// </remarks>
public static class BrowserPage
{
    /// <summary>The Content-Security-Policy of every page.</summary>
    public const string Policy =
        "default-src 'none'; script-src 'self'; connect-src 'self'; style-src 'self'; base-uri 'none'; frame-ancestors 'none'";

    // The files the pages load, embedded from Identity/Assets, with their media types.
    private static readonly (string Name, string MediaType)[] Assets = [("pages.css", MediaTypeNames.Text.Css), ("pages.js", MediaTypeNames.Text.JavaScript)];

    // Where a browser can be shown something that Render did not make: OpenIddict's plain-text refusals, and empty answers.
    private static readonly PathString[] Paths =
        [
            "/connect/authorize", "/connect/logout", "/login", ConsentPageEndpoints.Path, GitHubCallback.Path, JoinPageEndpoints.Path, InvitePageEndpoints.Path,
            RecoveryEndpoints.Path, AccountPageEndpoints.Path,
        ];

    /// <summary>Puts the pages' headers on everything the sign-in addresses answer, whoever answers it.</summary>
    /// <remarks>Goes before authentication, which answers OpenIddict's refusals and the GitHub callback itself.</remarks>
    public static IApplicationBuilder UseBrowserPageHeaders(this IApplicationBuilder app) => app.Use((context, next) =>
    {
        if (Paths.Any(path => context.Request.Path.StartsWithSegments(path)))
            SetHeaders(context);
        return next(context);
    });

    /// <summary>Maps the files the pages load, at <c>/assets</c>.</summary>
    /// <remarks>A browser keeps them and asks each time whether they changed, so a page never gets the styles of the release before.</remarks>
    public static void MapBrowserPageAssets(this WebApplication app)
    {
        foreach (var (name, mediaType) in Assets)
        {
            var content = ReadAsset(name);
            var tag = new EntityTagHeaderValue($"\"{Convert.ToHexStringLower(SHA256.HashData(content))}\"");
            app.MapGet($"/assets/{name}", (HttpContext context) =>
                {
                    context.Response.Headers.CacheControl = "no-cache";
                    context.Response.Headers.XContentTypeOptions = "nosniff";
                    return Results.Bytes(content, mediaType, entityTag: tag);
                })
                .WithTags(ApiTags.SignIn)
                .ExcludeFromDescription();
        }
    }

    /// <summary>A page with <paramref name="title"/> and <paramref name="body"/>, never cached and never framed.</summary>
    /// <param name="context">The request.</param>
    /// <param name="title">The document's title, as text.</param>
    /// <param name="body">The content of <c>main</c>, as HTML: encode every value in it with <see cref="H"/>. It starts with an <c>h1</c>.</param>
    /// <param name="status">The status to answer with.</param>
    /// <param name="centered">Whether this is a short page, shown in the middle of the window.</param>
    public static IResult Render(HttpContext context, string title, string body, int status = StatusCodes.Status200OK, bool centered = false)
    {
        SetHeaders(context);
        return Results.Content($$"""
            <!doctype html>
            <html lang="en">
            <head>
              <meta charset="utf-8">
              <meta name="viewport" content="width=device-width, initial-scale=1">
              <title>{{H(title)}}</title>
              <link rel="stylesheet" href="/assets/pages.css">
            </head>
            <body{{(centered ? " class=\"centered\"" : "")}}><main>{{body}}</main></body>
            </html>
            """, "text/html; charset=utf-8", statusCode: status);
    }

    /// <summary>The element that loads the pages' script, <c>Identity/Assets/pages.js</c>, for the end of a body that needs it.</summary>
    public const string Script = "<script src=\"/assets/pages.js\" defer></script>";

    /// <summary>Encodes <paramref name="text"/> for an element's content or a quoted attribute.</summary>
    public static string H(string? text) => HtmlEncoder.Default.Encode(text ?? "");

    private static void SetHeaders(HttpContext context)
    {
        var headers = context.Response.Headers;
        headers.CacheControl = "no-store";
        headers.ContentSecurityPolicy = Policy;
        headers.XContentTypeOptions = "nosniff";
        headers.XFrameOptions = "DENY";
    }

    private static byte[] ReadAsset(string name)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream($"browser-page/{name}")
            ?? throw new InvalidOperationException($"The page asset {name} is not embedded.");
        using var content = new MemoryStream();
        stream.CopyTo(content);
        return content.ToArray();
    }
}
