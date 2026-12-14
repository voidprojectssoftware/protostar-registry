using System.Text;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.Extensions.Primitives;

namespace Protostar.Registry.Api.Identity;

/// <summary>The HTML of the consent page and of the list of approved clients.</summary>
/// <remarks>
/// <para>
/// The consent page names the client by its host, the one thing about it that can be checked, and shows the name it gives itself
/// as its own claim. It says where the browser goes next, what each scope allows, and, for a client that is only ever sent to the
/// user's computer, that any program there could claim to be it (MCP authorization, "Localhost Redirect URI Risks").
/// </para>
/// <para>
/// Both pages answer with <c>Cache-Control: no-store</c> and may not be framed (<c>frame-ancestors 'none'</c>), so another site
/// cannot show them under its own buttons. Their forms post with an antiforgery token bound to the sign-in
/// (<see cref="BrowserSession"/>). The form deliberately has no <c>form-action</c> limit: approving redirects to the client.
/// </para>
/// </remarks>
public static class ConsentPages
{
    /// <summary>The form field that carries the user's answer: <c>approve</c> or <c>deny</c>.</summary>
    public const string DecisionField = "consent";

    /// <summary>The consent page for a sign-in to <paramref name="client"/>, repeating the request's parameters in its form.</summary>
    public static IResult Consent(
        HttpContext context, IAntiforgery antiforgery, ConsentClient client, string login, IReadOnlyCollection<string> scopes,
        string redirectUri, string resource, IEnumerable<KeyValuePair<string, StringValues>> parameters)
    {
        var tokens = antiforgery.GetAndStoreTokens(context);
        var hidden = new StringBuilder();
        foreach (var (name, values) in parameters)
        {
            if (name is DecisionField || name == tokens.FormFieldName)
                continue;
            foreach (var value in values)
                hidden.Append($"<input type=\"hidden\" name=\"{H(name)}\" value=\"{H(value)}\">");
        }

        hidden.Append($"<input type=\"hidden\" name=\"{H(tokens.FormFieldName)}\" value=\"{H(tokens.RequestToken)}\">");

        var scopeItems = new StringBuilder();
        foreach (var scope in scopes)
            scopeItems.Append($"<li><code>{H(scope)}</code>: {H(ClientConsent.Describe(scope))}</li>");

        var destination = Uri.TryCreate(redirectUri, UriKind.Absolute, out var redirect) ? redirect.IdnHost : redirectUri;
        var warning = client.LoopbackOnly
            ? """
              <p class="warn">This client is sent the sign-in on your own computer (<code>localhost</code>). Any program running
              there could claim to be it. Approve only if you started this sign-in yourself, just now.</p>
              """
            : "";

        var body = $"""
            <h1>Allow <span class="host">{H(client.Host)}</span> to use your registry?</h1>
            <p>A client at <strong>{H(client.Host)}</strong>, which calls itself <em>{H(client.Name)}</em>, asks to use your
            protostar registry as <strong>{H(login)}</strong>, through its MCP endpoint <code>{H(resource)}</code>.</p>
            {warning}
            <h2>It will be able to</h2>
            <ul>{scopeItems}</ul>
            <p>If you approve, your browser goes to <strong>{H(destination)}</strong> (<code>{H(redirectUri)}</code>).
            The registry remembers your answer for this client; you can revoke it at any time on
            <a href="/client-consents">your approved clients</a>.</p>
            <p class="muted">Client id: <code>{H(client.ClientId)}</code></p>
            <p class="warn">If you did not just add this registry to an app yourself, choose Deny.</p>
            <form method="post" action="/connect/authorize">
              {hidden}
              <button type="submit" name="{DecisionField}" value="deny">Deny</button>
              <button type="submit" name="{DecisionField}" value="approve" class="primary">Approve</button>
            </form>
            """;
        return Page(context, "Allow access to your protostar registry?", body);
    }

    /// <summary>The page listing the clients <paramref name="login"/> approved, each with a form that revokes it.</summary>
    public static IResult List(HttpContext context, IAntiforgery antiforgery, string login, IReadOnlyList<ClientConsentView> consents, string? notice)
    {
        var tokens = antiforgery.GetAndStoreTokens(context);
        var rows = new StringBuilder();
        foreach (var consent in consents)
        {
            rows.Append($"""
                <li class="client">
                  <strong>{H(consent.Host)}</strong> (calls itself <em>{H(consent.Name)}</em>)<br>
                  <span class="muted">{H(string.Join(", ", consent.Scopes))}; approved {H(consent.ApprovedAt?.ToString("yyyy-MM-dd HH:mm 'UTC'") ?? "")}</span>
                  <form method="post" action="/client-consents/{Uri.EscapeDataString(consent.Id)}/revoke">
                    <input type="hidden" name="{H(tokens.FormFieldName)}" value="{H(tokens.RequestToken)}">
                    <button type="submit">Revoke</button>
                  </form>
                </li>
                """);
        }

        var list = consents.Count == 0 ? "<p>You have not approved any client.</p>" : $"<ul class=\"clients\">{rows}</ul>";
        var body = $"""
            <h1>Approved clients</h1>
            <p>Clients you allowed to use your registry as <strong>{H(login)}</strong>. Revoking one signs it out at once; it has
            to ask you again to come back. The protostar CLI and clients you signed in with an access token are not listed here.</p>
            {(notice is null ? "" : $"<p class=\"notice\">{H(notice)}</p>")}
            {list}
            """;
        return Page(context, "Approved clients", body);
    }

    /// <summary>The answer to a consent or revoke form that did not come from this browser's current sign-in.</summary>
    public static IResult Expired(HttpContext context) =>
        Page(context, "Start again",
            "<h1>Start again</h1><p>This form did not come from your current sign-in to the registry, or it has expired. Nothing was " +
            "approved or revoked. Start again from the app you were connecting.</p>",
            StatusCodes.Status400BadRequest);

    private static IResult Page(HttpContext context, string title, string body, int status = StatusCodes.Status200OK)
    {
        context.Response.Headers.CacheControl = "no-store";
        context.Response.Headers.XFrameOptions = "DENY";
        context.Response.Headers.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'; frame-ancestors 'none'";
        return Results.Content($$"""
            <!doctype html>
            <html lang="en">
            <head>
              <meta charset="utf-8">
              <meta name="viewport" content="width=device-width, initial-scale=1">
              <title>{{H(title)}}</title>
              <style>
                :root { color-scheme: light dark; }
                body { font-family: system-ui, sans-serif; margin: 0; background: #0d1117; color: #e6edf3; }
                main { width: min(36rem, 92vw); margin: 3rem auto; line-height: 1.5; }
                h1 { font-size: 1.4rem; } h2 { font-size: 1.05rem; margin-top: 1.5rem; }
                .host { color: #79c0ff; } .muted { color: #9da7b3; font-size: .9rem; }
                .warn { border-left: 3px solid #d29922; padding-left: .75rem; }
                .notice { border-left: 3px solid #3fb950; padding-left: .75rem; }
                code { font-size: .9em; word-break: break-all; }
                ul.clients { list-style: none; padding: 0; } li.client { margin: 1rem 0; }
                button { padding: .55rem 1.1rem; border-radius: .4rem; border: 1px solid #30363d; background: #21262d; color: #e6edf3; font: inherit; }
                button.primary { background: #238636; border-color: #2ea043; }
                form { margin-top: 1rem; display: flex; gap: .75rem; }
              </style>
            </head>
            <body><main>{{body}}</main></body>
            </html>
            """, "text/html; charset=utf-8", statusCode: status);
    }

    private static string H(string? text) => HtmlEncoder.Default.Encode(text ?? "");
}
