using System.Globalization;
using System.Text;
using Microsoft.AspNetCore.Antiforgery;
using static Protostar.Registry.Api.Identity.BrowserPage;

namespace Protostar.Registry.Api.Identity;

/// <summary>The HTML of the page where administrators invite people.</summary>
/// <remarks>Its forms post with an antiforgery token bound to the sign-in (<see cref="BrowserSession"/>), as the consent pages' do.</remarks>
public static class InvitePages
{
    /// <summary>The checkbox that makes the invite an administrator's.</summary>
    public const string AdministratorField = "administrator";

    /// <summary>The page: a form to make an invite, and the invites there are.</summary>
    /// <param name="context">The request.</param>
    /// <param name="antiforgery">Makes the forms' token.</param>
    /// <param name="account">The administrator.</param>
    /// <param name="settings">Who may join without an invite.</param>
    /// <param name="invites">What <see cref="InviteService.ListAsync"/> gave them.</param>
    /// <param name="made">An invite made just now, with its link, which is shown this once; <c>null</c> for none.</param>
    /// <param name="notice">What just happened, or <c>null</c>.</param>
    public static IResult List(
        HttpContext context, IAntiforgery antiforgery, BrowserAccount account, SignInSettings settings, IReadOnlyList<InviteView> invites,
        (string Link, DateTimeOffset ExpiresAt, bool ForAdministrator)? made = null, string? notice = null)
    {
        var tokens = antiforgery.GetAndStoreTokens(context);
        var token = $"<input type=\"hidden\" name=\"{H(tokens.FormFieldName)}\" value=\"{H(tokens.RequestToken)}\">";

        var link = made is not { } invite ? "" : $"""
            <section class="made" role="status">
              <h2>Your new invite</h2>
              <label for="link">Send this link to one person</label>
              <input type="text" id="link" value="{H(invite.Link)}" readonly>
              <button type="button" data-copies="link" hidden>Copy link</button>
              <span id="link-copied" role="status"></span>
              <p class="muted">It is shown only now. It makes one {(invite.ForAdministrator ? "administrator's account" : "account")}, until {When(invite.ExpiresAt)}.</p>
            </section>
            """;

        var waiting = new StringBuilder();
        var over = new StringBuilder();
        foreach (var view in invites)
        {
            var kind = view.ForAdministrator ? "Administrator" : "Person";
            var by = view.CreatedBy is { } maker ? $"by <strong>{H(maker)}</strong>" : "with the operator's command";
            var row = $"{kind}, made {When(view.CreatedAt)} {by}";
            if (view.Over is { } reason)
            {
                over.Append($"<li>{row}. {(reason switch
                {
                    JoinRefusal.InviteUsed => $"<strong>{H(view.UsedBy ?? "Someone")}</strong> joined with it.",
                    JoinRefusal.InviteRevoked => "Revoked.",
                    _ => "Expired.",
                })}</li>");
                continue;
            }

            waiting.Append($"""
                <li class="client">
                  {row}<br><span class="muted">Can be used until {When(view.ExpiresAt)}</span>
                  <form method="post" action="{InvitePageEndpoints.Path}/{view.Id}/revoke">
                    {token}
                    <button type="submit" aria-label="Revoke the invite made {When(view.CreatedAt)}">Revoke</button>
                  </form>
                </li>
                """);
        }

        return Render(context, "Invites", $"""
            <h1>Invites</h1>
            <p>You are signed in as <strong>{H(account.Login)}</strong>, an administrator. {(settings.InviteOnly
                ? "A new person needs an invite to join this registry."
                : settings.Passkeys is not null
                    ? "Anyone with a GitHub account can join this registry. Joining with a passkey, or as an administrator, needs an invite."
                    : "Anyone with a GitHub account can join this registry, so only a new administrator needs an invite.")}</p>
            {(notice is null ? "" : $"<p class=\"notice\" role=\"status\">{H(notice)}</p>")}
            {link}
            <h2>Invite someone</h2>
            <form method="post" action="{InvitePageEndpoints.Path}">
              {token}
              <label class="check"><input type="checkbox" name="{AdministratorField}" value="true"> Make them an administrator, who can invite others</label>
              <button type="submit" class="primary">Make an invite</button>
            </form>
            <p class="muted">You get a link to send them however you like. It works once, for 7 days. An administrator cannot see other people's data.</p>
            <h2>Not used yet</h2>
            {(waiting.Length == 0 ? "<p>No invite is waiting to be used.</p>" : $"<ul class=\"clients\">{waiting}</ul>")}
            {(over.Length == 0 ? "" : $"<h2>Used, revoked or expired</h2><ul class=\"past\">{over}</ul>")}
            {(made is null ? "" : Script)}
            """);
    }

    /// <summary>The answer to someone who may not invite.</summary>
    public static IResult NotAnAdministrator(HttpContext context) => Render(context, "Only administrators can invite", """
        <h1>Only administrators can invite</h1>
        <p>Your account on this registry is not an administrator's. The person who runs the registry can make it one.</p>
        """, StatusCodes.Status403Forbidden);

    /// <summary>The answer to a form that did not come from this browser's current sign-in.</summary>
    public static IResult Expired(HttpContext context) => Render(context, "Start again", $"""
        <h1>Start again</h1>
        <p>This form did not come from your current sign-in to the registry, or it has expired. No invite was made or revoked.</p>
        <p><a href="{InvitePageEndpoints.Path}">Open your invites again</a></p>
        """, StatusCodes.Status400BadRequest);

    private static string When(DateTimeOffset time) => time.UtcDateTime.ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture);
}
